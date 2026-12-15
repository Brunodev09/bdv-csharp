using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace BdvEngine.Editor;

internal enum ThumbState
{
    None, Queued, Working, Upload, NeedsRender, Ready, NoThumb, Failed
}

/// <summary>One asset's thumbnail: its state in the pipeline and, once ready, a GL texture for ImGui.</summary>
internal sealed class Thumb
{
    public required AssetEntry Entry;
    public volatile ThumbState State;
    public uint Gl;              // GL texture for ImGui (0 = none)
    /// <summary>The texture was rendered this session into a framebuffer: its rows run bottom-up (GL's origin), so it is
    /// drawn with flipped texture coordinates (<see cref="Uv0"/>/<see cref="Uv1"/>). Uploaded pixels run top-down.</summary>
    public bool FlipY;
    public System.Numerics.Vector2 Uv0 => FlipY ? new(0, 1) : new(0, 0);
    public System.Numerics.Vector2 Uv1 => FlipY ? new(1, 0) : new(1, 1);
    public int W, H;
    public string? Hash, File;
    public long Want;            // frame it was last asked for (priority + LRU)
    public string? Error;
    public double Ms;            // time to produce it (render / decode)
    public bool FromCache;
    public byte[]? Bytes;        // file bytes kept for the main-thread render
    public byte[]? Pixels;       // RGBA waiting for upload
    public List<(byte[] Px, int W, int H)>? Mips;   // its mip chain, built off the main thread
    public string? Info;         // "1024×1024", "2.4 s mono 44.1 kHz"
}

/// <summary>
/// Thumbnails for the asset browser, cached on disk in <c>~/.bdv-editor/thumbs/&lt;hash&gt;.png</c> keyed by the file's
/// content hash (+ kind, size and renderer version). Work is split so the editor never stalls:
/// <list type="bullet">
/// <item>background threads hash files, read cached PNGs, downscale textures and draw audio waveforms;</item>
/// <item>the main thread uploads finished pixels (≈0.1 ms each) and renders models (on a sphere for materials) with
/// <see cref="Snapshot"/>, one job per frame and only while the frame budget allows;</item>
/// <item>textures are evicted least-recently-shown first beyond <see cref="MaxTextures"/>.</item>
/// </list>
/// </summary>
internal sealed class ThumbCache : IDisposable
{
    public const int Size = 160;
    private const string RendererVersion = "t2";
    public const int MaxTextures = 900;

    private readonly EditorShell _s;
    private readonly GameConventions _game;
    public readonly string Dir;
    private readonly Dictionary<string, Thumb> _thumbs = new(StringComparer.Ordinal);
    private readonly object _qlock = new();
    private readonly List<Thumb> _queue = new();
    private int _workers;
    private readonly int _maxWorkers = Math.Clamp(Environment.ProcessorCount / 4, 1, 3);
    private readonly ConcurrentQueue<Thumb> _uploads = new();
    private readonly List<Thumb> _renders = new();
    private volatile bool _disposed;
    private readonly ConcurrentDictionary<string, string> _hashIndex = new(StringComparer.Ordinal);
    private bool _indexDirty;
    private double _indexSavedAt;
    private int _ids = -2_000_000_000;
    private Mesh? _sphere;
    private long _frame;

    // stats
    public int Generated, CacheHits, Failed;
    public double LastRenderMs, MaxRenderMs, TotalRenderMs, LastParseMs;
    public int Rendered;
    public int Live => _thumbs.Values.Count(t => t.Gl != 0);
    public double SumParse, SumStage, SumDraw, SumBlit, SumB1, SumRead, SumMip; public int Phases;
    public string PhaseSummary => Phases == 0 ? "" : $"parse {SumParse / Phases:0.0} · stage {SumStage / Phases:0.0} · draw {SumDraw / Phases:0.0} · blit {SumB1 / Phases:0.00} · read {SumRead / Phases:0.00} · mip {SumMip / Phases:0.00} ms";
    public int Pending
    {
        get
        {
            lock (_qlock)
                return _queue.Count + _renders.Count + _renderer.Pending + (_staged != null ? 1 : 0);
        }
    }
    private readonly ThumbRenderer _renderer = new(Size);

    public ThumbCache(EditorShell s, GameConventions game)
    {
        _s = s;
        _game = game;
        Dir = Path.Combine(EditorSettings.Dir, "thumbs");
        _renderer.TextureAlive = tex => _thumbs.Values.Any(t => t.Gl == tex);
        try
        {
            Directory.CreateDirectory(Dir);
        }
        catch { }
        _indexLoad = Task.Run(LoadIndex);   // off the frame that creates the editor
    }
    private readonly Task _indexLoad;

    public Thumb Get(AssetEntry e)
    {
        if (!_thumbs.TryGetValue(e.Path, out var t) || !ReferenceEquals(t.Entry, e) && (t.Entry.Size != e.Size || t.Entry.Mtime != e.Mtime))
        {
            if (t != null)
            {
                GlTex.Delete(t.Gl);
                t.Gl = 0;
            }
            t = new Thumb { Entry = e };
            _thumbs[e.Path] = t;
        }
        return t;
    }

    /// <summary>Ask for a thumbnail this frame (the grid calls it for visible tiles). Returns it when ready.</summary>
    public Thumb Request(AssetEntry e)
    {
        var t = Get(e);
        t.Want = _frame;
        if (t.State == ThumbState.None && HasThumbKind(e.Kind))
        {
            t.State = ThumbState.Queued;
            lock (_qlock)
                _queue.Add(t);
            Kick();
        }
        return t;
    }

    public static bool HasThumbKind(string kind) => kind is "model" or "texture" or "material" or "audio"
        || (kind is "scene" or "prefab" && global::BdvEngine.Project.IsLoaded);   // a standard project's scenes render like models

    /// <summary>A scene / prefab of a standard project, instanced for its picture with its scripts stripped (a
    /// thumbnail must not run game code: Ready would reach for autoloads that edit mode does not have).</summary>
    private static SimObject SceneSubject(AssetEntry e)
    {
        var node = PackedScene.Load(ProjectPaths.Canonical(e.Path)).Instantiate();
        static void Strip(SimObject n)
        {
            foreach (var sc in n.Scripts.ToArray())
                n.RemoveScript(sc);
            foreach (var c in n.Children)
                Strip(c);
        }
        Strip(node);
        static bool HasMesh(SimObject n) => n.Components.Any(c => c is MeshComponent or SkinnedMeshComponent or LodComponent or InstancedMeshComponent) || n.Children.Any(HasMesh);
        if (!HasMesh(node))
            throw new NoPictureException("nothing visible in this scene (UI or logic only)");
        return node;
    }

    /// <summary>The file is fine, there is just nothing to draw (a UI-only scene): the plain kind icon, no warning.</summary>
    private sealed class NoPictureException(string message) : Exception(message);

    /// <summary>Main thread, once per frame: upload finished pixels, run one render job within the budget, evict.</summary>
    public double TickMs, MaxTickMs;
    private readonly double[] _tickHist = new double[600];
    /// <summary>Worst main-thread cost of the thumbnail pipeline over the last 600 frames.</summary>
    public double RecentMaxTickMs => _tickHist.Max();
    public void ResetStats()
    {
        Array.Clear(_tickHist);
        MaxTickMs = 0;
        MaxRenderMs = 0;
        SumParse = SumStage = SumDraw = SumBlit = SumB1 = SumRead = SumMip = 0;
        Phases = 0;
        Rendered = 0;
        TotalRenderMs = 0;
    }

    public void Tick(double frameMs)
    {
        var tickClock = Stopwatch.StartNew();
        try
        {
            TickCore(frameMs);
        }
        finally
        {
            TickMs = tickClock.Elapsed.TotalMilliseconds;
            MaxTickMs = Math.Max(MaxTickMs, TickMs);
            _tickHist[_frame % _tickHist.Length] = TickMs;
        }
    }

    private void TickCore(double frameMs)
    {
        _frame++;
        if (_workers == 0)
        {
            bool any;
            lock (_qlock)
                any = _queue.Count > 0;
            if (any)
                Kick();
        }
        var sw = Stopwatch.StartNew();
        _renderer.Poll();
        int up = 0;
        while (up < 12 && sw.Elapsed.TotalMilliseconds < 1.5 && _uploads.TryDequeue(out var t))
        {
            Upload(t);
            up++;
        }
        // one render per frame; skip when the editor is already slow (dragging, a heavy game frame)
        if (_staged != null)
            RenderStaged();   // the second half of last frame's job
        else if (sw.Elapsed.TotalMilliseconds < 1.0 && frameMs < 40)
        {
            Thumb? job = null;
            lock (_qlock)
            {
                if (_renders.Count > 0)
                {
                    int best = 0;
                    for (int i = 1; i < _renders.Count; i++)
                    if (_renders[i].Want > _renders[best].Want)
                        best = i;
                    job = _renders[best];
                    _renders.RemoveAt(best);
                }
            }
            if (job != null)
                StageRender(job);
        }
        if (_frame % 60 == 0)
            Evict();
        if (_indexDirty && Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency - _indexSavedAt > 5)
            SaveIndex();
    }

    private void Evict()
    {
        var live = _thumbs.Values.Where(t => t.Gl != 0).ToList();
        if (live.Count <= MaxTextures)
            return;
        foreach (var t in live.OrderBy(t => t.Want).Take(live.Count - MaxTextures * 3 / 4))
        {
            GlTex.Delete(t.Gl);
            t.Gl = 0;
            t.State = ThumbState.None;
        }
    }

    private void Upload(Thumb t)
    {
        var px = t.Pixels;
        if (px == null || t.W <= 0)
        {
            t.State = ThumbState.Failed;
            return;
        }
        try
        {
            GlTex.Delete(t.Gl);
            t.Gl = t.Mips != null ? GlTex.Create(t.Mips) : GlTex.Create(px, t.W, t.H);
            t.FlipY = false;
            t.State = ThumbState.Ready;
        }
        catch (Exception e) { t.State = ThumbState.Failed; t.Error = e.Message; }
        t.Pixels = null;
        t.Mips = null;
    }

    // ═════════════════════════════════════════════════════════════════════
    //  background: hash → cached PNG | texture downscale | waveform | → render queue
    // ═════════════════════════════════════════════════════════════════════

    /// <summary>Start a pool worker if fewer than the maximum run. Workers exit as soon as the queue is empty or the
    /// editor that owns them has shut down — no thread outlives a run (a hot reload must be able to unload it).</summary>
    private void Kick()
    {
        while (true)
        {
            int w = _workers;
            if (w >= _maxWorkers || _disposed)
                return;
            if (Interlocked.CompareExchange(ref _workers, w + 1, w) == w)
            {
                _ = Task.Run(Work);
                return;
            }
        }
    }

    private void Work()
    {
        try
        {
            while (!_disposed && ReferenceEquals(EditorShell.Current, _s))
            {
                Thumb? t;
                lock (_qlock)
                {
                    if (_queue.Count == 0)
                        return;
                    int best = 0;
                    for (int i = 1; i < _queue.Count; i++)
                    if (_queue[i].Want > _queue[best].Want)
                        best = i;
                    t = _queue[best];
                    _queue.RemoveAt(best);
                }
                try
                {
                    Prepare(t, forRender: true);
                }
                catch (Exception e) { t.State = ThumbState.Failed; t.Error = e.Message; Interlocked.Increment(ref Failed); }
            }
        }
        finally { Interlocked.Decrement(ref _workers); }
    }

    /// <summary>Hash, then a cached PNG or a CPU-made thumbnail; models and materials go to the render queue.</summary>
    private void Prepare(Thumb t, bool forRender)
    {
        t.State = ThumbState.Working;
        var e = t.Entry;
        var sw = Stopwatch.StartNew();
        byte[]? bytes = null;
        t.Hash = HashOf(e, ref bytes);
        t.File = Path.Combine(Dir, CacheKey(t.Hash, e.Kind) + ".png");
        if (System.IO.File.Exists(t.File))
        {
            var img = StbImageSharp.ImageResult.FromMemory(System.IO.File.ReadAllBytes(t.File), StbImageSharp.ColorComponents.RedGreenBlueAlpha);
            t.Pixels = img.Data;
            t.W = img.Width;
            t.H = img.Height;
            t.Mips = GlTex.Chain(img.Data, img.Width, img.Height);
            t.FromCache = true;
            t.Ms = sw.Elapsed.TotalMilliseconds;
            Interlocked.Increment(ref CacheHits);
            if (e.Kind == "texture" && t.Info == null)
                t.Info = TextureInfo(e.Path);
            if (e.Kind == "audio" && t.Info == null)
                try
                {
                    t.Info = Wav.Read(e.Path)?.Describe();
                }
                catch { }
            t.State = ThumbState.Upload;
            if (forRender)
                _uploads.Enqueue(t);
            return;
        }
        switch (e.Kind)
        {
            case "texture":
                {
                    bytes ??= System.IO.File.ReadAllBytes(e.Path);
                    var img = StbImageSharp.ImageResult.FromMemory(bytes, StbImageSharp.ColorComponents.RedGreenBlueAlpha);
                    t.Info = $"{img.Width}×{img.Height}";
                    var (px, w, h) = Downscale(img.Data, img.Width, img.Height, Size);
                    Finish(t, px, w, h, sw, forRender);
                    return;
                }
            case "audio":
                {
                    var wav = Wav.Read(e.Path) ?? throw new InvalidDataException("not a PCM/float WAV");
                    t.Info = wav.Describe();
                    var (px, w, h) = wav.Waveform(Size, Size / 2);
                    Finish(t, px, w, h, sw, forRender);
                    return;
                }
            case "model" or "material" or "scene" or "prefab":
                t.Bytes = e.Kind == "model" ? bytes ?? System.IO.File.ReadAllBytes(e.Path) : null;
                t.State = ThumbState.NeedsRender;
                if (forRender)
                lock (_qlock)
                    _renders.Add(t);
                return;
            default:
                t.State = ThumbState.NoThumb;
                return;
        }
    }

    private void Finish(Thumb t, byte[] px, int w, int h, Stopwatch sw, bool forRender)
    {
        t.Pixels = px;
        t.W = w;
        t.H = h;
        t.Mips = GlTex.Chain(px, w, h);
        t.Ms = sw.Elapsed.TotalMilliseconds;
        SavePng(t.File!, px, w, h);
        Interlocked.Increment(ref Generated);
        t.State = ThumbState.Upload;
        if (forRender)
            _uploads.Enqueue(t);
    }

    private static void SavePng(string file, byte[] px, int w, int h)
    {
        try
        {
            var tmp = file + $".{Environment.CurrentManagedThreadId}.tmp";
            PngWriter.SavePng(tmp, w, h, px);
            System.IO.File.Move(tmp, file, overwrite: true);
        }
        catch (Exception e) { Console.Error.WriteLine($"[editor] thumbnail cache write failed: {e.Message}"); }
    }

    private static string CacheKey(string hash, string kind)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{hash}|{kind}|{RendererVersion}|{Size}"))).ToLowerInvariant()[..32];

    /// <summary>Content hash (SHA-256, 32 hex), remembered per path+size+mtime so unchanged files are not re-read.</summary>
    private string HashOf(AssetEntry e, ref byte[]? bytes)
    {
        _indexLoad.Wait();
        var key = $"{e.Path}|{e.Size}|{e.Mtime.Ticks}";
        if (_hashIndex.TryGetValue(key, out var h))
            return h;
        bytes = System.IO.File.ReadAllBytes(e.Path);
        h = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant()[..32];
        _hashIndex[key] = h;
        _indexDirty = true;
        return h;
    }

    private void LoadIndex()
    {
        try
        {
            var f = Path.Combine(Dir, "index.json");
            if (!System.IO.File.Exists(f))
                return;
            if (JsonNode.Parse(System.IO.File.ReadAllText(f)) is JsonObject o)
                foreach (var (k, v) in o)
                if (v != null)
                    _hashIndex[k] = v.ToString();
        }
        catch { }
    }

    private void SaveIndex()
    {
        _indexDirty = false;
        _indexSavedAt = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
        var snapshot = _hashIndex.ToArray();
        _ = Task.Run(() =>
        {
            try
            {
                var o = new JsonObject();
                foreach (var (k, v) in snapshot)
                    o[k] = v;
                var f = Path.Combine(Dir, "index.json");
                System.IO.File.WriteAllText(f + ".tmp", o.ToJsonString());
                System.IO.File.Move(f + ".tmp", f, overwrite: true);
            }
            catch { }
        });
    }

    private static string? TextureInfo(string path)
    {
        try
        {
            using var fs = System.IO.File.OpenRead(path);
            var info = StbImageSharp.ImageInfo.FromStream(fs);
            return info is { } i ? $"{i.Width}×{i.Height}" : null;
        }
        catch { return null; }
    }

    /// <summary>Box-filter an RGBA image down to fit a <paramref name="box"/>² square (alpha-weighted colour).</summary>
    public static (byte[] Px, int W, int H) Downscale(byte[] src, int sw, int sh, int box)
    {
        float s = MathF.Min(1f, box / (float)Math.Max(sw, sh));
        int w = Math.Max(1, (int)MathF.Round(sw * s)), h = Math.Max(1, (int)MathF.Round(sh * s));
        if (w == sw && h == sh)
            return (src, sw, sh);
        var dst = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            int y0 = y * sh / h, y1 = Math.Max(y0 + 1, (y + 1) * sh / h);
            for (int x = 0; x < w; x++)
            {
                int x0 = x * sw / w, x1 = Math.Max(x0 + 1, (x + 1) * sw / w);
                long r = 0, g = 0, b = 0, a = 0;
                int n = 0;
                for (int yy = y0; yy < y1; yy++)
                {
                    int o = (yy * sw + x0) * 4;
                    for (int xx = x0; xx < x1; xx++, o += 4)
                    {
                        int al = src[o + 3];
                        r += src[o] * al;
                        g += src[o + 1] * al;
                        b += src[o + 2] * al;
                        a += al;
                        n++;
                    }
                }
                int d = (y * w + x) * 4;
                if (a > 0)
                {
                    dst[d] = (byte)(r / a);
                    dst[d + 1] = (byte)(g / a);
                    dst[d + 2] = (byte)(b / a);
                }
                dst[d + 3] = (byte)(a / Math.Max(1, n));
            }
        }
        return (dst, w, h);
    }

    // ═════════════════════════════════════════════════════════════════════
    //  main thread: model / material renders
    // ═════════════════════════════════════════════════════════════════════

    private static readonly SnapshotOptions Opts = new() { Tonemap = TonemapMode.Neutral, Supersample = 2 };

    /// <summary>A model parsed (or a material on its sphere) last frame, rendered this frame: the two halves of a
    /// thumbnail never land in the same frame.</summary>
    private (Thumb T, SimObject Subject, bool OwnsMeshes, Vector3 View, float Fill, double PrepMs)? _staged;

    /// <summary>Frame 1 of a render: parse the model / build the material (main thread: GL resources).</summary>
    private void StageRender(Thumb t)
    {
        var e = t.Entry;
        var sw = Stopwatch.StartNew();
        try
        {
            SimObject subject;
            bool owns;
            Vector3 view;
            float fill;
            if (e.Kind == "model")
            {
                var bytes = t.Bytes ?? System.IO.File.ReadAllBytes(e.Path);
                subject = GlbLoader.Parse(bytes, e.Name, () => _ids--, _game.GltfMaterialResolver);
                owns = true;
                view = new Vector3(0.55f, 0.42f, 1f);
                fill = 0.9f;
            }
            else if (e.Kind is "scene" or "prefab")
            {
                subject = SceneSubject(e);
                owns = false;
                view = new Vector3(0.55f, 0.7f, 1f);
                fill = 0.9f;   // meshes may be shared: never disposed here
            }
            else
            {
                var mat = _game.MaterialFor(e) ?? throw new InvalidDataException("no material in this file");
                _sphere ??= Mesh.Sphere(48, 32);
                subject = new SimObject(_ids--, "__thumb_sphere");
                subject.AddComponent(new MeshComponent(_sphere, mat));
                owns = false;
                view = new Vector3(0.3f, 0.45f, 1f);
                fill = 0.92f;
            }
            t.Bytes = null;
            LastParseMs = sw.Elapsed.TotalMilliseconds;
            _staged = (t, subject, owns, view, fill, LastParseMs);
        }
        catch (Exception ex) { Fail(t, ex); }
    }

    /// <summary>Frame 2: draw into the thumbnail's texture now; the PNG is saved when the GPU is done.</summary>
    private void RenderStaged()
    {
        if (_staged is not { } st)
            return;
        _staged = null;
        var t = st.T;
        var sw = Stopwatch.StartNew();
        try
        {
            var file = t.File!;
            uint tex;
            try
            {
                tex = _renderer.Render(st.Subject, st.View, st.Fill, px => SavePng(file, px, Size, Size));
            }
            finally { if (st.OwnsMeshes) DisposeMeshes(st.Subject); }
            SumParse += st.PrepMs;
            SumStage += _renderer.StageMs;
            SumDraw += _renderer.DrawMs;
            SumBlit += _renderer.BlitMs;
            Phases++;
            SumB1 += _renderer.BlitOnlyMs;
            SumRead += _renderer.ReadMs;
            SumMip += _renderer.MipMs;
            GlTex.Delete(t.Gl);
            t.Gl = tex;
            t.W = Size;
            t.H = Size;
            t.FlipY = true;   // rendered into a framebuffer: bottom-up rows (the wolf drew legs-up without this)
            t.State = ThumbState.Ready;
            double ms = sw.Elapsed.TotalMilliseconds;
            t.Ms = ms + st.PrepMs;
            Rendered++;
            Generated++;
            // the worst single-frame share of a thumbnail (prepare and draw run in different frames)
            LastRenderMs = Math.Max(ms, st.PrepMs);
            MaxRenderMs = Math.Max(MaxRenderMs, LastRenderMs);
            TotalRenderMs += LastRenderMs;
        }
        catch (Exception ex) { if (st.OwnsMeshes) try { DisposeMeshes(st.Subject); } catch { } Fail(t, ex); }
    }

    private void Fail(Thumb t, Exception ex)
    {
        t.Bytes = null;
        if (ex is NoPictureException)
        {
            t.State = ThumbState.NoThumb;
            t.Error = ex.Message;
            return;
        }
        t.State = ThumbState.Failed;
        t.Error = (ex.InnerException ?? ex).Message;
        Failed++;
    }

    private void RenderJob(Thumb t, bool async)
    {
        var e = t.Entry;
        var sw = Stopwatch.StartNew();
        try
        {
            byte[] px;
            if (e.Kind == "model")
            {
                var bytes = t.Bytes ?? System.IO.File.ReadAllBytes(e.Path);
                var node = GlbLoader.Parse(bytes, e.Name, () => _ids--, _game.GltfMaterialResolver);
                LastParseMs = sw.Elapsed.TotalMilliseconds;
                try
                {
                    px = Snapshot.Icon(node, Size, Size, new Vector3(0.55f, 0.42f, 1f), 0.9f, options: Opts);
                }
                finally { DisposeMeshes(node); }
            }
            else if (e.Kind is "scene" or "prefab")
                px = Snapshot.Icon(SceneSubject(e), Size, Size, new Vector3(0.55f, 0.7f, 1f), 0.9f, options: Opts);
            else
            {
                var mat = _game.MaterialFor(e) ?? throw new InvalidDataException("no material in this file");
                _sphere ??= Mesh.Sphere(48, 32);
                var ball = new SimObject(_ids--, "__thumb_sphere");
                ball.AddComponent(new MeshComponent(_sphere, mat));
                px = Snapshot.Icon(ball, Size, Size, new Vector3(0.3f, 0.45f, 1f), 0.92f, options: Opts);
            }
            t.Bytes = null;
            t.Pixels = px;
            t.W = Size;
            t.H = Size;
            t.Ms = sw.Elapsed.TotalMilliseconds;
            Rendered++;
            Generated++;
            LastRenderMs = t.Ms;
            MaxRenderMs = Math.Max(MaxRenderMs, t.Ms);
            TotalRenderMs += t.Ms;
            var file = t.File!;
            if (async)
                _ = Task.Run(() => SavePng(file, px, Size, Size));
            else
                SavePng(file, px, Size, Size);
            Upload(t);
        }
        catch (Exception ex) { Fail(t, ex); }
    }

    private static void DisposeMeshes(SimObject n)
    {
        foreach (var c in n.Components)
        {
            if (c is MeshComponent mc)
                mc.Mesh.Dispose();
            else if (c is SkinnedMeshComponent sk)
                sk.Mesh.Dispose();
        }
        foreach (var ch in n.Children)
            DisposeMeshes(ch);
    }

    /// <summary>Make the thumbnail now (HTTP): cached PNG path, whether it came from the cache, and the pixels.</summary>
    public Thumb GenerateNow(AssetEntry e)
    {
        var t = Get(e);
        if (t.State is ThumbState.Ready && t.File != null && System.IO.File.Exists(t.File))
        {
            t.FromCache = true;
            return t;
        }
        if (t.State is ThumbState.Ready && t.File != null)
        {
            // rendered asynchronously a moment ago: its PNG lands when the GPU is done
            for (int i = 0; i < 60 && !System.IO.File.Exists(t.File); i++)
            {
                _renderer.Poll();
                Thread.Sleep(5);
            }
            if (System.IO.File.Exists(t.File))
            {
                t.FromCache = true;
                return t;
            }
        }
        if (!HasThumbKind(e.Kind))
        {
            t.State = ThumbState.NoThumb;
            return t;
        }
        lock (_qlock)
        {
            _queue.Remove(t);
            _renders.Remove(t);
        }
        t.FromCache = false;
        Prepare(t, forRender: false);
        if (t.State == ThumbState.NeedsRender)
            RenderJob(t, async: false);
        else if (t.State == ThumbState.Upload)
            Upload(t);
        return t;
    }

    /// <summary>Drop one thumbnail (memory and disk) so the next request renders it again ("Regenerate thumbnail").</summary>
    public void Forget(AssetEntry e)
    {
        var t = Get(e);
        lock (_qlock)
        {
            _queue.Remove(t);
            _renders.Remove(t);
        }
        if (t.File != null)
            try
            {
                System.IO.File.Delete(t.File);
            }
            catch { }
        GlTex.Delete(t.Gl);
        t.Gl = 0;
        t.State = ThumbState.None;
    }

    /// <summary>Forget every thumbnail in memory (the disk cache stays) — after a rescan or a game reload.</summary>
    public void Clear()
    {
        foreach (var t in _thumbs.Values)
        {
            GlTex.Delete(t.Gl);
            t.Gl = 0;
        }
        _thumbs.Clear();
        lock (_qlock)
        {
            _queue.Clear();
            _renders.Clear();
        }
    }

    public void Dispose()
    {
        _disposed = true;
        if (_indexDirty)
            SaveIndex();
        foreach (var t in _thumbs.Values)
            GlTex.Delete(t.Gl);
        _sphere?.Dispose();
        _renderer.Dispose();
    }
}

/// <summary>A tiny WAV reader (PCM 8/16/24/32-bit and float) for previews and waveform thumbnails.</summary>
internal sealed class Wav
{
    public int Channels, Rate, Bits;
    public bool Float;
    public float[] Samples = Array.Empty<float>();   // interleaved
    public double Seconds => Rate > 0 && Channels > 0 ? Samples.Length / (double)Channels / Rate : 0;
    public string Describe() => $"{Seconds:0.00} s · {(Channels == 1 ? "mono" : Channels == 2 ? "stereo" : $"{Channels} ch")} · {Rate / 1000.0:0.#} kHz · {Bits}-bit{(Float ? " float" : "")}";

    public static Wav? Read(string path)
    {
        var b = System.IO.File.ReadAllBytes(path);
        if (b.Length < 44 || Encoding.ASCII.GetString(b, 0, 4) != "RIFF" || Encoding.ASCII.GetString(b, 8, 4) != "WAVE")
            return null;
        var w = new Wav();
        int p = 12, fmt = 0;
        while (p + 8 <= b.Length)
        {
            var id = Encoding.ASCII.GetString(b, p, 4);
            int len = BitConverter.ToInt32(b, p + 4);
            int body = p + 8;
            if (id == "fmt ")
            {
                fmt = BitConverter.ToUInt16(b, body);
                w.Channels = BitConverter.ToUInt16(b, body + 2);
                w.Rate = BitConverter.ToInt32(b, body + 4);
                w.Bits = BitConverter.ToUInt16(b, body + 14);
                if (fmt == 0xFFFE && len >= 26)
                    fmt = BitConverter.ToUInt16(b, body + 24);   // WAVE_FORMAT_EXTENSIBLE
                w.Float = fmt == 3;
            }
            else if (id == "data" && w.Channels > 0)
            {
                int bps = w.Bits / 8;
                int n = Math.Min(len, b.Length - body) / Math.Max(1, bps);
                var s = new float[n];
                for (int i = 0; i < n; i++)
                {
                    int o = body + i * bps;
                    s[i] = (w.Bits, w.Float) switch
                    {
                        (32, true) => BitConverter.ToSingle(b, o),
                        (16, _) => BitConverter.ToInt16(b, o) / 32768f,
                        (8, _) => (b[o] - 128) / 128f,
                        (24, _) => ((b[o] | (b[o + 1] << 8) | ((sbyte)b[o + 2] << 16))) / 8388608f,
                        (32, false) => BitConverter.ToInt32(b, o) / 2147483648f,
                        _ => 0,
                    };
                }
                w.Samples = s;
                return w;
            }
            p = body + len + (len & 1);
        }
        return w.Samples.Length > 0 ? w : null;
    }

    /// <summary>Min/max envelope per column drawn into a transparent RGBA image (rows top-down).</summary>
    public (byte[] Px, int W, int H) Waveform(int width, int height, Vector4? color = null)
    {
        var c = color ?? new Vector4(0.55f, 0.85f, 0.95f, 1f);
        var px = new byte[width * height * 4];
        int frames = Samples.Length / Math.Max(1, Channels);
        float mid = (height - 1) / 2f;
        for (int x = 0; x < width; x++)
        {
            int a = (int)((long)x * frames / width), bnd = Math.Max(a + 1, (int)((long)(x + 1) * frames / width));
            float mn = 0, mx = 0, rms = 0;
            int k = 0;
            for (int f = a; f < bnd && f < frames; f++)
            {
                float v = 0;
                for (int ch = 0; ch < Channels; ch++)
                    v += Samples[f * Channels + ch];
                v /= Math.Max(1, Channels);
                mn = MathF.Min(mn, v);
                mx = MathF.Max(mx, v);
                rms += v * v;
                k++;
            }
            rms = k > 0 ? MathF.Sqrt(rms / k) : 0;
            int y0 = (int)MathF.Round(mid - mx * mid), y1 = (int)MathF.Round(mid - mn * mid);
            int r0 = (int)MathF.Round(mid - rms * mid), r1 = (int)MathF.Round(mid + rms * mid);
            for (int y = Math.Clamp(y0, 0, height - 1); y <= Math.Clamp(y1, 0, height - 1); y++)
            {
                bool core = y >= r0 && y <= r1;
                int o = (y * width + x) * 4;
                px[o] = (byte)(c.X * 255);
                px[o + 1] = (byte)(c.Y * 255);
                px[o + 2] = (byte)(c.Z * 255);
                px[o + 3] = (byte)(core ? 255 : 150);
            }
            int om = ((int)mid * width + x) * 4;   // centre line
            if (px[om + 3] == 0)
            {
                px[om] = px[om + 1] = px[om + 2] = 140;
                px[om + 3] = 90;
            }
        }
        return (px, width, height);
    }
}
