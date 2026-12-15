using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text;

namespace BdvEngine.Dom.Paint;

/// <summary>A decoded image an <c>&lt;img&gt;</c> or a CSS <c>url()</c> shows: raster pixels (a canvas snapshot, a decoded
/// PNG / JPEG / GIF / BMP) or an SVG document rasterised per used size.</summary>
internal sealed class ImageResource
{
    public readonly string Url;
    public int Width, Height;
    public bool Failed;
    public Canvas2D? Canvas;            // raster pixels (premultiplied inside the canvas)
    public SvgDoc? Svg;
    private readonly List<(int w, int h, Canvas2D c)> _svgRasters = new();
    /// <summary>[perf-mem] The canvas snapshot these pixels decode (kept alive by them: its URL resolves while they are shown).</summary>
    internal ImageRegistry.Snap? Source;

    public ImageResource(string url)
    {
        Url = url;
    }
    public bool IsSvg => Svg != null;

    /// <summary>The pixels at a used size: raster images are size-independent; SVG is rasterised at <paramref name="w"/>×<paramref name="h"/>
    /// (cached for the last few sizes).</summary>
    public Canvas2D? CanvasFor(int w, int h)
    {
        if (Failed)
            return null;
        if (Svg == null)
            return Canvas;
        w = Math.Clamp(w, 1, 4096);
        h = Math.Clamp(h, 1, 4096);
        foreach (var r in _svgRasters)
        if (r.w == w && r.h == h)
            return r.c;
        var c = new Canvas2D(w, h);
        SvgSmil.Time = 0;
        SvgRaster.Render(Svg, c, w, h, null);
        if (_svgRasters.Count >= 4)
            _svgRasters.RemoveAt(0);
        _svgRasters.Add((w, h, c));
        return c;
    }
}

/// <summary>
/// Resolves image URLs: <c>canvas.toDataURL()</c> handles (<c>data:image/png;bdvcanvas,&lt;id&gt;</c>), real data URLs
/// (base64 PNG / JPEG / GIF / BMP, SVG text) and file paths (relative to the working directory). Decoded images are cached
/// by URL.
/// <para>[perf-mem] Canvas snapshots are kept the way Chrome keeps a data URL and its picture: the URL's bytes (here the
/// snapshot's pixels, packed losslessly — <see cref="SnapPack"/>) for as long as the URL can be used, the decoded pixels
/// (and their GPU texture) only while something shows them or for a few seconds after their last lookup (Blink's decoded
/// image cache). A snapshot is packed on a background thread once it is a few seconds old; when its decoded pixels are
/// gone (the page that showed them was closed), the next lookup decodes it again — bit-identical.</para>
/// </summary>
public static class ImageRegistry
{
    private const string CanvasPrefix = "data:image/png;bdvcanvas,";
    /// <summary>A canvas snapshot (one <c>toDataURL()</c> result): packed pixels + the decoded ones while in use.</summary>
    internal sealed class Snap
    {
        public readonly string Url;
        public readonly int W, H;
        /// <summary>Decoded pixels held strongly: a fresh snapshot (until packed) or one looked up in the last
        /// <see cref="HotMs"/> ms.</summary>
        public ImageResource? Hot;
        /// <summary>The decoded pixels while anything holds them (an element, a computed style, a display list's style).</summary>
        public readonly WeakReference<ImageResource?> Live = new(null);
        /// <summary>The packed pixels (<see cref="SnapPack"/>); null until packed.</summary>
        public byte[]? Packed;
        public long Touched;      // Environment.TickCount64 of the last lookup
        public bool Queued;       // waiting for / being packed
        public bool InHot;        // listed in _hot
        public Snap(string url, int w, int h)
        {
            Url = url;
            W = w;
            H = h;
        }
    }

    // the latest snapshot of every canvas (a URL string cached anywhere keeps working) and registered names
    private static readonly Dictionary<string, Snap> _strong = new();
    private static readonly Dictionary<string, ImageResource> _registered = new();
    private static readonly Dictionary<string, WeakReference<Snap>> _weak = new();
    private static readonly ConditionalWeakTable<Canvas2D, SnapInfo> _snaps = new();
    // snapshot URL string (the instance toDataURL returned) → its snapshot, alive while the page holds that string
    private static readonly ConditionalWeakTable<string, Snap> _byUrl = new();
    private static readonly Dictionary<string, ImageResource> _files = new();
    private static readonly Dictionary<string, WeakReference<ImageResource>> _dataUrls = new();
    // snapshots holding decoded pixels strongly (weakly listed: an unreachable snapshot goes with its pixels)
    private static readonly List<WeakReference<Snap>> _hot = new();
    private static int _nextId;
    private sealed class SnapInfo
    {
        public int Version = -1; public string Url = "";
    }

    // [perf-mem] a line in every memory census (BDV_MEM_CENSUS)
    static ImageRegistry()
    {
        lock (MemCensus.Notes)
            MemCensus.Notes.Add(() =>
        {
            var s = Stats();
            return $"images: {s.Snapshots} canvas snapshots ({s.RawBytes / 1048576.0:F1} MB raw) · packed {s.PackedBytes / 1048576.0:F1} MB · decoded {s.Decoded} ({s.DecodedBytes / 1048576.0:F1} MB) · packed so far {PackedCount} ({PackedIn / 1048576.0:F0} → {PackedOut / 1048576.0:F0} MB, {PackedMs} ms)";
        });
    }

    /// <summary>How long decoded snapshot pixels stay held after their last lookup (they stay longer while shown).</summary>
    public static int HotMs = 3000;
    /// <summary>Off (<c>BDV_IMG_PACK=0</c>): every snapshot keeps its decoded pixels (the old behaviour, A/B).</summary>
    public static readonly bool PackEnabled = Environment.GetEnvironmentVariable("BDV_IMG_PACK") != "0";

    /// <summary>Snapshot the canvas pixels and return a URL for them (same URL while the canvas is unchanged). The latest
    /// snapshot of every canvas stays resolvable (cached URL strings keep working after the canvas is gone); older snapshots
    /// live as long as an image uses them or the page still holds the URL string toDataURL returned (like a JS data URL).</summary>
    public static string Snapshot(Canvas2D c)
    {
        lock (_strong)
        {
            var info = _snaps.GetOrCreateValue(c);
            int v = c.ContentVersion;
            if (info.Version == v && info.Url.Length > 0 && LookupSnap(info.Url) != null)
                return info.Url;
            var copy = new Canvas2D(Math.Max(1, c.Width), Math.Max(1, c.Height));
            if (c.Width > 0 && c.Height > 0)
                Buffer.BlockCopy(c.PremultipliedPixels, 0, copy.PremultipliedPixels, 0, c.Width * c.Height * 4);
            copy.Invalidate();
            string url = CanvasPrefix + (++_nextId).ToString(System.Globalization.CultureInfo.InvariantCulture);
            var snap = new Snap(url, c.Width, c.Height);
            var res = new ImageResource(url) { Canvas = copy, Width = c.Width, Height = c.Height, Source = snap };
            snap.Live.SetTarget(res);
            MakeHot(snap, res);
            // (the weak table's key is a copy: it must not keep the page's URL string alive, see _byUrl)
            if (info.Url.Length > 0 && _strong.Remove(info.Url, out var old))
                _weak[new string(info.Url.AsSpan())] = new WeakReference<Snap>(old);
            _strong[url] = snap;
            // a JS data URL holds its pixels for as long as the string lives: an icon renderer that draws every icon into ONE
            // canvas and caches the URLs (Darker Below, Nova Roma) shows each one later — the returned string keeps its snapshot
            _byUrl.AddOrUpdate(url, snap);
            info.Version = v;
            info.Url = url;
            if (_weak.Count > 256)
            foreach (var k in _weak.Where(kv => !kv.Value.TryGetTarget(out _)).Select(kv => kv.Key).ToList())
                _weak.Remove(k);
            return url;
        }
    }

    /// <summary>[qa-final] Diagnostics: the snapshots held strongly (the latest of every canvas, registered names) and the
    /// bytes they hold — packed pixels, plus decoded pixels while they are held (shown, fresh or just looked up).</summary>
    public static (int Count, long Bytes) StrongStats()
    {
        var s = Stats();
        return (s.Snapshots + s.Registered, s.PackedBytes + s.DecodedBytes + s.RegisteredBytes);
    }

    /// <summary>[perf-mem] Diagnostics: strong snapshots, their raw size (all decoded), packed bytes, decoded bytes held
    /// (strongly or alive through a user), registered images.</summary>
    public static (int Snapshots, long RawBytes, long PackedBytes, long DecodedBytes, int Decoded, int Registered, long RegisteredBytes) Stats()
    {
        lock (_strong)
        {
            long raw = 0, packed = 0, dec = 0, regB = 0;
            int nd = 0;
            foreach (var s in _strong.Values)
            {
                raw += 4L * s.W * s.H;
                packed += s.Packed?.Length ?? 0;
                if (s.Hot != null || s.Live.TryGetTarget(out _))
                {
                    dec += 4L * s.W * s.H;
                    nd++;
                }
            }
            foreach (var r in _registered.Values)
                regB += 4L * r.Width * r.Height;
            return (_strong.Count, raw, packed, dec, nd, _registered.Count, regB);
        }
    }

    private static Snap? LookupSnap(string url)
    {
        if (_strong.TryGetValue(url, out var s))
            return s;
        if (_weak.TryGetValue(url, out var w) && w.TryGetTarget(out s))
            return s;
        return null;
    }

    private static ImageResource? Lookup(string url)
    {
        if (_registered.TryGetValue(url, out var r))
            return r;
        var s = LookupSnap(url);
        return s != null ? Decoded(s) : null;
    }

    /// <summary>The decoded pixels of a snapshot: held, still alive (shown somewhere), or decoded from the packed bytes.</summary>
    private static ImageResource Decoded(Snap s)
    {
        s.Touched = Environment.TickCount64;
        if (s.Hot != null)
            return s.Hot;
        if (s.Live.TryGetTarget(out var r) && r != null)
        {
            MakeHot(s, r);
            return r;
        }
        var c = new Canvas2D(Math.Max(1, s.W), Math.Max(1, s.H));
        if (s.W > 0 && s.H > 0)
            SnapPack.Unpack(s.Packed!, c.PremultipliedPixels, s.W, s.H);
        c.Invalidate();
        Prof.Count("img.snapshotDecoded", 1);
        r = new ImageResource(s.Url) { Canvas = c, Width = s.W, Height = s.H, Source = s };
        s.Live.SetTarget(r);
        MakeHot(s, r);
        return r;
    }

    private static void MakeHot(Snap s, ImageResource r)
    {
        s.Hot = r;
        s.Touched = Environment.TickCount64;
        if (!s.InHot)
        {
            s.InHot = true;
            _hot.Add(new WeakReference<Snap>(s));
        }
    }

    private static long _nextTick;
    private static readonly ConcurrentQueue<Snap> _packQueue = new();
    private static int _packing;
    /// <summary>Packed so far (diagnostics): snapshots, raw bytes in, packed bytes out, ms spent (background).</summary>
    public static long PackedCount, PackedIn, PackedOut, PackedMs;

    /// <summary>Once per frame (the DOM's render): snapshots held past <see cref="HotMs"/> are packed (background thread)
    /// or, once packed, let go of their decoded pixels — those stay alive while something shows them.</summary>
    internal static void Tick()
    {
        if (!PackEnabled)
            return;
        long now = Environment.TickCount64;
        if (now < _nextTick)
            return;
        _nextTick = now + 250;
        lock (_strong)
        {
            for (int i = _hot.Count - 1; i >= 0; i--)
            {
                if (!_hot[i].TryGetTarget(out var s) || s.Hot == null)
                {
                    if (s != null)
                        s.InHot = false;
                    _hot.RemoveAt(i);
                    continue;
                }
                if (now - s.Touched < HotMs)
                    continue;
                if (s.Packed == null)
                {
                    if (!s.Queued)
                    {
                        s.Queued = true;
                        _packQueue.Enqueue(s);
                    }
                    continue;
                }
                s.Hot = null;
                s.InHot = false;
                _hot.RemoveAt(i);
            }
        }
        if (!_packQueue.IsEmpty && Interlocked.CompareExchange(ref _packing, 1, 0) == 0)
            ThreadPool.UnsafeQueueUserWorkItem(static _ => PackWorker(), null);
    }

    private static void PackWorker()
    {
        try
        {
            while (_packQueue.TryDequeue(out var s))
            {
                byte[]? px;
                lock (_strong)
                    px = s.Hot?.Canvas?.PremultipliedPixels;
                if (px == null)
                {
                    s.Queued = false;
                    continue;
                }
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var packed = SnapPack.Pack(px, s.W, s.H);
                lock (_strong)
                {
                    s.Packed = packed;
                    s.Queued = false;
                }
                Interlocked.Increment(ref PackedCount);
                Interlocked.Add(ref PackedIn, 4L * s.W * s.H);
                Interlocked.Add(ref PackedOut, packed.Length);
                Interlocked.Add(ref PackedMs, (long)sw.Elapsed.TotalMilliseconds);
            }
        }
        finally
        {
            Volatile.Write(ref _packing, 0);
            if (!_packQueue.IsEmpty && Interlocked.CompareExchange(ref _packing, 1, 0) == 0)
                ThreadPool.UnsafeQueueUserWorkItem(static _ => PackWorker(), null);
        }
    }

    /// <summary>Register pixels under a URL of your choice (e.g. an asset name) so <c>img.src = name</c> shows them.</summary>
    public static void Register(string url, Canvas2D pixels)
    {
        lock (_strong)
            _registered[url] = new ImageResource(url) { Canvas = pixels, Width = pixels.Width, Height = pixels.Height };
    }

    internal static ImageResource Resolve(string src, Document? doc = null)
    {
        src = src.Trim();
        lock (_strong)
        {
            var r = Lookup(src);
            if (r != null)
                return r;
            if (src.StartsWith(CanvasPrefix, StringComparison.Ordinal))
                return new ImageResource(src) { Failed = true };
            if (src.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                if (_dataUrls.TryGetValue(src, out var wr) && wr.TryGetTarget(out r))
                    return r;
                r = DecodeDataUrl(src);
                if (_dataUrls.Count > 512)
                foreach (var k in _dataUrls.Where(kv => !kv.Value.TryGetTarget(out _)).Select(kv => kv.Key).ToList())
                    _dataUrls.Remove(k);
                _dataUrls[src] = new WeakReference<ImageResource>(r);
                return r;
            }
            if (_files.TryGetValue(src, out r))
                return r;
            r = LoadFile(src);
            _files[src] = r;
            return r;
        }
    }

    private static ImageResource DecodeDataUrl(string src)
    {
        var res = new ImageResource(src);
        try
        {
            int comma = src.IndexOf(',');
            if (comma < 0)
            {
                res.Failed = true;
                return res;
            }
            string meta = src[5..comma];
            string payload = src[(comma + 1)..];
            bool b64 = meta.EndsWith(";base64", StringComparison.OrdinalIgnoreCase);
            string mime = meta.Split(';')[0].Trim().ToLowerInvariant();
            byte[] bytes = b64 ? Convert.FromBase64String(Uri.UnescapeDataString(payload)) : Encoding.UTF8.GetBytes(Uri.UnescapeDataString(payload));
            if (mime == "image/svg+xml" || (!b64 && payload.TrimStart().StartsWith('<')))
                return FromSvg(res, Encoding.UTF8.GetString(bytes));
            return FromBytes(res, bytes);
        }
        catch { res.Failed = true; return res; }
    }

    private static ImageResource LoadFile(string src)
    {
        var res = new ImageResource(src);
        try
        {
            string path = src;
            if (DOM.urlResolver is { } resolve && !src.StartsWith("file://"))
                path = resolve(src);   // [web] the page's URL rules
            if (path.StartsWith("file://"))
                path = new Uri(path).LocalPath;
            int q = path.IndexOfAny(new[] { '?', '#' });
            if (q >= 0)
                path = path[..q];
            path = Uri.UnescapeDataString(path);
            string rel = path.StartsWith("./") ? path[2..] : path.TrimStart('/');
            string full = Path.IsPathRooted(path) && File.Exists(path) ? path : Path.Combine(Directory.GetCurrentDirectory(), rel);
            if (!File.Exists(full))
            {
                res.Failed = true;
                return res;
            }
            if (full.EndsWith(".svg", StringComparison.OrdinalIgnoreCase))
                return FromSvg(res, File.ReadAllText(full));
            return FromBytes(res, File.ReadAllBytes(full));
        }
        catch { res.Failed = true; return res; }
    }

    private static ImageResource FromBytes(ImageResource res, byte[] bytes)
    {
        var img = RgbaImage.FromBytes(bytes);
        res.Canvas = Canvas2D.FromImage(img);
        res.Width = img.Width;
        res.Height = img.Height;
        return res;
    }

    private static ImageResource FromSvg(ImageResource res, string text)
    {
        var doc = SvgDoc.Parse(text);
        if (doc == null)
        {
            res.Failed = true;
            return res;
        }
        res.Svg = doc;
        res.Width = (int)MathF.Round(doc.Width);
        res.Height = (int)MathF.Round(doc.Height);
        return res;
    }
}

/// <summary>GPU textures of canvases (premultiplied RGBA8, linear — never sRGB-decoded — so pixels show exactly as stored;
/// trilinear mipmaps with Chrome's −0.5 LOD bias). Re-uploaded in place when the canvas changes: only the rows drawn since
/// the last upload (the canvas' dirty rows, like three's CanvasTexture), nothing when no pixel was written. The mip chain
/// is rebuilt only when a draw samples it (minified): glGenerateMipmap makes the GL driver wait for the GPU (~6 ms a call
/// on Apple), so a HUD canvas redrawn at 10 Hz and shown 1:1 does not pay it.</summary>
internal static class TextureCache
{
    private sealed class Entry
    {
        public Texture? Tex;
        public int Version = int.MinValue, W, H;
        public int Consumer = -1;   // the canvas' dirty-row consumer of this texture
        public bool MipsStale;      // level 0 was updated without rebuilding the mip chain
        public bool HasMips;        // [perf-mem] the mip chain exists (made the first time a draw samples it)
        ~Entry()
        {
            if (Tex != null)
                _dead.Enqueue(Tex);
        }
    }
    private static readonly ConditionalWeakTable<Canvas2D, Entry> _map = new();
    private static readonly ConcurrentQueue<Texture> _dead = new();
    private static int _n;
    private static readonly ConditionalWeakTable<Texture, StrongBox<long>> _stamps = new();
    private static long _stamp;

    /// <summary>Upload stamp of a texture made here: changes whenever its pixels are (re)uploaded. −1 for any other texture
    /// (its pixels may change without the DOM knowing — kept layers must not show it).</summary>
    public static long StampOf(Texture t) => _stamps.TryGetValue(t, out var b) ? b.Value : _external.TryGetValue(t, out var e) ? e.Value : -1;

    private static void Stamp(Texture t) => _stamps.GetValue(t, static _ => new StrongBox<long>()).Value = ++_stamp;

    // [dom-gpu] GPU canvases: their textures get a stamp that changes with their content (kept layers showing one stay valid
    // while it is unchanged); Forget makes one volatile again (−1: drawn live, never kept)
    private static readonly ConditionalWeakTable<Texture, StrongBox<long>> _external = new();
    internal static void StampExternal(Texture t) => _external.GetValue(t, static _ => new StrongBox<long>()).Value = ++_stamp;
    internal static void ForgetExternal(Texture t) => _external.Remove(t);

    /// <summary>Chrome's LOD bias for images (sharper minification).</summary>
    private const float LodBias = -0.5f;

    private static readonly TextureOptions Opts = new()
    {
        Srgb = false,
        Wrap = TextureWrap.Clamp,
        Smooth = true,
        Mipmaps = true,
        Anisotropy = 1,
        LodBias = LodBias,
    };
    /// <summary>[webgpu] The same without the sampler LOD bias (WebGPU has none): the DOM image shader applies
    /// <see cref="LodBiasOf"/> to its sampling gradients instead.</summary>
    private static readonly TextureOptions OptsRhi = new()
    {
        Srgb = false,
        Wrap = TextureWrap.Clamp,
        Smooth = true,
        Mipmaps = true,
        Anisotropy = 1,
    };
    private static TextureOptions O => Gfx.IsRhi ? OptsRhi : Opts;
    // [perf-mem] level 0 only, until a draw samples the texture minified (then O: the chain is made). A non-minified draw reads
    // level 0 either way (λ ≤ 0: the magnification filter), so the pixels are the same; the chain is a third more memory, and
    // most images (art, portraits, flyers) are drawn at or above their size.
    private static readonly TextureOptions OptsFlat = new()
    {
        Srgb = false,
        Wrap = TextureWrap.Clamp,
        Smooth = true,
        Mipmaps = false,
        Anisotropy = 1,
        LodBias = LodBias,
    };
    private static readonly TextureOptions OptsRhiFlat = new()
    {
        Srgb = false,
        Wrap = TextureWrap.Clamp,
        Smooth = true,
        Mipmaps = false,
        Anisotropy = 1,
    };
    private static TextureOptions OFlat => Gfx.IsRhi ? OptsRhiFlat : OptsFlat;

    /// <summary>[webgpu] The LOD bias a texture is meant to be sampled with: <see cref="LodBias"/> for the textures made
    /// here, else its options' (what GL's sampler applies).</summary>
    public static float LodBiasOf(Texture t) => _stamps.TryGetValue(t, out _) ? LodBias : t.Options?.LodBias ?? 0;

    /// <summary>Below this draw scale (device px per texel, along the most shrunk direction) sampling reads mip level 1:
    /// λ = log2(1 / scale) + LOD bias &gt; 0 from 2^bias = 0.707 on, with 6 % margin for the GPU's λ approximation.</summary>
    public static readonly float MipScale = MathF.Pow(2, LodBias) * 1.06f;

    /// <summary>The texture showing <paramref name="c"/>; <paramref name="mips"/>: the draw samples the mip chain (drawn
    /// below <see cref="MipScale"/>), which is then brought up to date.</summary>
    public static Texture? For(Canvas2D c, bool mips = true)
    {
        if (Gfx.Ctx == null || c.Width <= 0 || c.Height <= 0)
            return null;
        var e = _map.GetOrCreateValue(c);
        int v = c.ContentVersion;
        if (e.Tex == null)
        {
            if (e.Consumer < 0)
                e.Consumer = c.RegisterDirtyConsumer();
            c.TakeDirtyRows(e.Consumer);   // everything is uploaded now
            e.Tex = Texture.Create("dom:img" + (++_n), c.Width, c.Height, c.PremultipliedPixels, mips ? O : OFlat, register: false);
            e.HasMips = mips;
            e.Version = v;
            e.W = c.Width;
            e.H = c.Height;
            Stamp(e.Tex);
        }
        else if (e.Version != v)
        {
            var (top, bottom) = c.TakeDirtyRows(e.Consumer);
            if (e.W != c.Width || e.H != c.Height)
            {
                e.Tex.Upload(c.Width, c.Height, c.PremultipliedPixels, e.HasMips ? O : OFlat);
                e.MipsStale = false;
                Stamp(e.Tex);
            }
            else if (bottom > top)
            {
                e.Tex.UpdateFrom(0, top, c.Width, bottom - top, c.PremultipliedPixels, c.Width, regenerateMipmaps: false);
                e.MipsStale = true;
                Stamp(e.Tex);
                Prof.Count("gpu.canvasRowsUploaded", bottom - top);
            }
            // else: drawing that wrote no pixel (clipped away, empty path): the texture already shows the canvas
            e.Version = v;
            e.W = c.Width;
            e.H = c.Height;
        }
        if (mips && !e.HasMips)
        {
            e.Tex.ApplySampling(O);
            e.HasMips = true;
            e.MipsStale = false;
        }   // makes the chain from level 0
        else if (mips && e.MipsStale)
        {
            e.Tex.GenerateMipmaps();
            e.MipsStale = false;
        }
        return e.Tex;
    }

    /// <summary>Delete textures of collected canvases (GL thread).</summary>
    public static void Collect()
    {
        ImageRegistry.Tick();   // [perf-mem] decoded snapshot pixels no longer held: packed, then let go
        while (_dead.TryDequeue(out var t))
        {
            try
            {
                t.Dispose();
            }
            catch { }
        }
    }
}

/// <summary>[perf-mem] Lossless packing of a premultiplied RGBA8 snapshot (what a PNG data URL is to Chrome): each byte minus
/// its left neighbour's (PNG's Sub filter, per channel), then Deflate (zlib-ng, "optimal"). Bit-exact both ways. MOTHLIGHT's
/// snapshots (portraits, flyers, noise tiles): 18 % of the raw size over a 30-minute session (241 snapshots, 33 → 6 MB; 36 % on
/// photo-heavy pages — a PNG data URL is ~48 %: PNG ≈ 36 % + base64), packing ~70 MB/s on a background thread, unpacking
/// ~550 MB/s (a 256×256 snapshot: 0.5 ms).</summary>
internal static class SnapPack
{
    public static byte[] Pack(byte[] px, int w, int h)
    {
        int n = w * h * 4, stride = w * 4;
        var f = System.Buffers.ArrayPool<byte>.Shared.Rent(Math.Max(1, n));
        try
        {
            for (int y = 0; y < h; y++)
            {
                int r = y * stride;
                var src = px.AsSpan(r, stride);
                var dst = f.AsSpan(r, stride);
                src[..Math.Min(4, stride)].CopyTo(dst);
                for (int i = 4; i < stride; i++)
                    dst[i] = (byte)(src[i] - src[i - 4]);
            }
            using var ms = new MemoryStream(n / 2 + 64);   // (packed ≈ 36 %: no regrowth)
            using (var z = new System.IO.Compression.DeflateStream(ms, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true))
                z.Write(f, 0, n);
            return ms.ToArray();
        }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(f); }
    }

    public static void Unpack(byte[] packed, byte[] px, int w, int h)
    {
        int n = w * h * 4, stride = w * 4;
        using (var z = new System.IO.Compression.DeflateStream(new MemoryStream(packed), System.IO.Compression.CompressionMode.Decompress))
        {
            int o = 0, r;
            while (o < n && (r = z.Read(px, o, n - o)) > 0)
                o += r;
        }
        for (int y = 0; y < h; y++)
        {
            var row = px.AsSpan(y * stride, stride);
            for (int i = 4; i < stride; i++)
                row[i] = (byte)(row[i] + row[i - 4]);
        }
    }
}
