using System.Collections.Concurrent;
using System.Diagnostics;
using BdvEngine.CanvasRaster;
using Silk.NET.OpenGL;

namespace BdvEngine;

/// <summary>How a TTF face's glyphs reach the screen.</summary>
public enum GlyphRendering : byte
{
    /// <summary>One signed-distance-field atlas for every size (the engine default): outlines, glows and soft shadows for
    /// free, slightly soft at small sizes.</summary>
    Sdf = 0,
    /// <summary>[malleus-fonts] Coverage masks rasterised from the outlines at the exact device-pixel size (quarter-pixel
    /// horizontal positions, baselines on device pixels, macOS-style font smoothing, Skia's luminance contrast) — text drawn
    /// the way Chrome draws it. Cached in <see cref="GlyphCache"/>.</summary>
    Outline = 1,
}

/// <summary>
/// [malleus-fonts] The exact-size glyph cache of <see cref="GlyphRendering.Outline"/> faces. A glyph is rasterised from its
/// outline the first time it is drawn at a (face, glyph, device size quantised to 1/64 px, quarter-pixel x phase, synthetic
/// bold / italic, shadow blur) and kept as an A8 mask on an R8 page; the UI shader draws it 1:1 on device pixels (never
/// stretched) with Skia's luminance pre-blend for the text colour (a table in the page's first rows).
/// <list type="bullet">
/// <item>Masks come from the canvas rasteriser (<see cref="Canvas2D"/>'s outline path: Skia's analytic coverage at 1/16 px
/// rows, CoreText's font-smoothing dilation, Skia's fake bold / oblique): UI text, canvas text and the DOM's look the same.</item>
/// <item>Pages are <see cref="PageSize"/>² split into <see cref="PlotSize"/>² plots; when every page is full the least
/// recently drawn plot is emptied (never one drawn this frame): memory stays bounded (<see cref="MaxPages"/>).</item>
/// <item>New glyphs rasterise on the main thread within <see cref="FrameBudgetMs"/> per frame; past it they go to worker
/// threads and the glyph draws from its nearest cached size for the frame or two that takes. <see cref="Prewarm"/>
/// rasterises a face's sizes on workers ahead of time (a stylesheet's sizes at load).</item>
/// <item>Lookups, hits and drawing allocate nothing.</item>
/// </list>
/// </summary>
public static class GlyphCache
{
    /// <summary>Main-thread rasterisation per frame before misses go to worker threads (ms).</summary>
    public static float FrameBudgetMs = 2f;
    /// <summary>Side of a page texture (R8) and of the plots it is evicted by.</summary>
    public static int PageSize = 2048, PlotSize = 512;
    /// <summary>Pages before plots are recycled (4 × 2048² R8 = 16 MB).</summary>
    public static int MaxPages = 4;
    /// <summary>CoreText's font smoothing (stroke dilation, macOS default). Off = plain outline coverage (Windows/Linux Chrome).</summary>
    public static bool FontSmoothing = true;
    /// <summary>The smoothing dilation of UI text relative to <see cref="Canvas2D.TextDilation"/> (Chrome's CPU canvas): Chrome 157's
    /// DOM / GPU text measured ≈ 25 % heavier (tools/check_text_exact.cs).</summary>
    public static float SmoothingScale = 1.25f;
    /// <summary>Synthetic bold (a face without a bold cut asked for bold): the outline grows by
    /// <c>max(0, size − FakeBoldStart) × FakeBoldSlope × FakeBoldScale</c> device px in all (half per side) — Chrome 157 on macOS
    /// measured at 15–92 device px (tools/check_text_exact.cs): nothing at 15 px, ≈ 0.31 px at 30, ≈ 1.6 px at 92; lighter than Skia's
    /// path emboldening (kStdFakeBold, what canvas text uses).</summary>
    public static float FakeBoldStart = 15f, FakeBoldSlope = 0.0205f, FakeBoldScale = 1f;
    internal static float FakeBoldOutset(double devSize) => MathF.Max(0f, (float)devSize - FakeBoldStart) * FakeBoldSlope * FakeBoldScale;

    // ── stats ──────────────────────────────────────────────────────────────────
    public static long Rasterized => _rasterized;
    public static long RasterizedAsync => _rasterizedAsync;
    public static long Hits => _hits;
    public static long Misses => _misses;
    public static long Fallbacks => _fallbacks;
    /// <summary>Glyph draws skipped because nothing of the glyph was cached yet and the frame's budget was spent.</summary>
    public static long Deferred => _deferred;
    public static long Evictions => _evictions;
    public static double RasterMs => _rasterTicks * 1000.0 / Stopwatch.Frequency;
    public static int Entries => _map.Count;
    public static int PageCount => _pages.Count;
    /// <summary>GPU bytes held by the pages.</summary>
    public static long Bytes => (long)_pages.Count * PageSize * PageSize;
    private static long _rasterized, _rasterizedAsync, _hits, _misses, _fallbacks, _deferred, _evictions, _rasterTicks;

    internal readonly struct Key : IEquatable<Key>
    {
        public readonly FontFace Face; public readonly int Glyph, SizeQ; public readonly short BlurQ; public readonly byte Sub, Flags;
        public Key(FontFace f, int g, int sizeQ, byte sub, byte flags, short blurQ)
        {
            Face = f;
            Glyph = g;
            SizeQ = sizeQ;
            Sub = sub;
            Flags = flags;
            BlurQ = blurQ;
        }
        public bool Equals(Key o) => ReferenceEquals(Face, o.Face) && Glyph == o.Glyph && SizeQ == o.SizeQ && Sub == o.Sub && Flags == o.Flags && BlurQ == o.BlurQ;
        public override bool Equals(object? obj) => obj is Key k && Equals(k);
        public override int GetHashCode() => HashCode.Combine(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(Face), Glyph, SizeQ, Sub, Flags, BlurQ);
        public Key WithSize(int sizeQ, byte sub) => new(Face, Glyph, sizeQ, sub, Flags, BlurQ);
    }
    /// <summary>Flags of a key: synthetic bold, synthetic oblique, no smoothing; bits 4–5 the pre-blend level baked into a
    /// blurred mask (shadows: Skia blurs the pre-blended mask).</summary>
    internal const byte FBold = 1, FItalic = 2, FNoSmooth = 4;

    /// <summary>Where a cached mask is: page texture, rect in texels, offset of its top-left from the pen on the baseline
    /// (device px).</summary>
    public struct Entry
    {
        public int Page; public short Plot; public short X, Y, W, H, Left, Top; public bool Empty;
        internal int LastFrame;
    }

    private sealed class Page
    {
        public uint Tex; public int Index;
        public Plot[] Plots = Array.Empty<Plot>();
    }
    private sealed class Plot
    {
        public int Page, Index, X0, Y0, Size;
        public int ShelfX, ShelfY, ShelfH;
        public long LastFrame = -1;
        public readonly List<Key> Keys = new();
        public bool Place(int w, int h, out int x, out int y)
        {
            x = y = 0;
            if (w + 1 > Size || h + 1 > Size)
                return false;
            if (ShelfX + w + 1 > Size)
            {
                ShelfY += ShelfH + 1;
                ShelfX = 0;
                ShelfH = 0;
            }
            if (ShelfY + h + 1 > Size)
                return false;
            x = X0 + ShelfX;
            y = Y0 + ShelfY;
            ShelfX += w + 1;
            ShelfH = Math.Max(ShelfH, h);
            return true;
        }
        public void Reset(int lutRows)
        {
            ShelfX = 0;
            ShelfY = Index == 0 ? lutRows : 0;
            ShelfH = 0;
            Keys.Clear();
        }
    }

    private static readonly Dictionary<Key, Entry> _map = new();
    /// <summary>The most recent size cached of a glyph (any size / phase): what a miss past the budget draws meanwhile.</summary>
    private static readonly Dictionary<Key, Key> _latest = new();
    private static readonly List<Page> _pages = new();
    private static readonly HashSet<Key> _pending = new();
    private static readonly ConcurrentQueue<(Key key, byte[]? mask, int w, int h, int left, int top)> _done = new();
    private static long _frame = -1;
    private static long _frameTicks;
    private const int LutRows = 3;

    /// <summary>Device size → cache key size (1/64 px).</summary>
    internal static int Quantize(float devSize) => (int)MathF.Round(devSize * 64f);

    private static void Tick()
    {
        long f = GLStats.Frames;
        if (f == _frame)
            return;
        _frame = f;
        _frameTicks = 0;
        // worker results: place and upload them on this (the GL) thread
        while (_done.TryDequeue(out var r))
        {
            _pending.Remove(r.key);
            if (_map.ContainsKey(r.key))
                continue;
            Store(r.key, r.mask, r.w, r.h, r.left, r.top);
        }
    }

    /// <summary>The mask of a glyph. False = nothing to draw (an empty glyph, or nothing cached yet past the budget).
    /// <paramref name="exact"/> is false when a nearby size stands in while the exact one rasterises on a worker.</summary>
    internal static bool TryGet(FontFace face, int glyph, float devSize, int sub, byte flags, float blurSigma, out Entry e, out float drawScale)
    {
        Tick();
        drawScale = 1f;
        int sizeQ = Quantize(devSize);
        var key = new Key(face, glyph, sizeQ, (byte)sub, flags, (short)MathF.Round(blurSigma * 16f));
        if (_map.TryGetValue(key, out e))
        {
            _hits++;
            Touch(ref e, key);
            return !e.Empty;
        }
        _misses++;
        bool budget = Gfx.Ctx == null || _frameTicks * 1000.0 / Stopwatch.Frequency < FrameBudgetMs;
        var latestKey = new Key(face, glyph, 0, 0, flags, key.BlurQ);
        if (!budget || _pending.Contains(key))
        {
            // past the budget (or already on a worker): the exact mask is rasterised off the main thread; meanwhile the nearest
            // cached size of the glyph stands in (a frame or two), else nothing is drawn yet
            Queue(key);
            if (_latest.TryGetValue(latestKey, out var near) && _map.TryGetValue(near, out e) && !e.Empty)
            {
                _fallbacks++;
                drawScale = sizeQ / (float)Math.Max(1, near.SizeQ);
                Touch(ref e, near);
                return true;
            }
            _deferred++;
            e = default;
            return false;
        }
        long t0 = Stopwatch.GetTimestamp();
        var mask = GlyphRasterizer.Rasterize(face, glyph, sizeQ / 64.0, sub * 0.25, flags, key.BlurQ / 16.0, out int w, out int h, out int left, out int top, scratch: true);
        long dt = Stopwatch.GetTimestamp() - t0;
        _frameTicks += dt;
        _rasterTicks += dt;
        _rasterized++;
        Store(key, mask, w, h, left, top);
        if (!_map.TryGetValue(key, out e))
            return false;
        Touch(ref e, key);
        return !e.Empty;
    }

    private static void Touch(ref Entry e, in Key key)
    {
        if (e.Empty)
            return;
        var plot = _pages[e.Page].Plots[e.Plot];
        plot.LastFrame = _frame;
    }

    private static void Queue(in Key key)
    {
        if (!_pending.Add(key))
            return;
        var k = key;
        ThreadPool.UnsafeQueueUserWorkItem(static k =>
        {
            byte[]? m = null;
            int w = 0, h = 0, l = 0, t = 0;
            try
            {
                long t0 = Stopwatch.GetTimestamp();
                m = GlyphRasterizer.Rasterize(k.Face, k.Glyph, k.SizeQ / 64.0, k.Sub * 0.25, k.Flags, k.BlurQ / 16.0, out w, out h, out l, out t, scratch: false);
                Interlocked.Add(ref _rasterTicks, Stopwatch.GetTimestamp() - t0);
                Interlocked.Increment(ref _rasterizedAsync);
            }
            catch (Exception ex) { Console.Error.WriteLine($"[fonts] glyph raster {k.Face} #{k.Glyph}: {ex.Message}"); }
            _done.Enqueue((k, m, w, h, l, t));
        }, k, preferLocal: false);
    }

    /// <summary>
    /// Rasterise a face's glyphs at the given CSS sizes × device pixel ratio on worker threads ahead of time (no hitch when the
    /// text first shows). Every quarter-pixel phase of each glyph is made; results are placed and uploaded at the next frames.
    /// </summary>
    public static void Prewarm(FontFace face, IEnumerable<float> cssSizes, float pixelRatio, string chars, bool bold = false)
    {
        if (face.Rendering != GlyphRendering.Outline)
            return;
        var ot = OpenTypeLayout.For(face);
        var glyphs = new List<int>();
        foreach (var r in chars.EnumerateRunes())
        {
            int g = ot?.GlyphOf(r.Value) ?? 0;
            if (g != 0 && !glyphs.Contains(g))
                glyphs.Add(g);
        }
        byte flags = (byte)(bold ? FBold : 0);
        foreach (float css in cssSizes)
        {
            int sizeQ = Quantize(css * pixelRatio);
            foreach (int g in glyphs)
                for (byte sub = 0; sub < 4; sub++)
                {
                    var key = new Key(face, g, sizeQ, sub, flags, 0);
                    if (_map.ContainsKey(key))
                        continue;
                    Queue(key);
                }
        }
    }

    /// <summary>Letters by frequency, digits and common punctuation: what <see cref="PrewarmStylesheet"/> warms first.</summary>
    public const string CommonChars = "etaoinshrdlucmfwypvbgkjqxzETAOINSHRDLUCMFWYPVBGKJQXZ0123456789.,;:’'-—!?()·“”";

    /// <summary>
    /// Pre-rasterise, on worker threads, the text a stylesheet will draw: every (font-family, font-size, bold) its rules declare
    /// together (a size alone takes <paramref name="defaultFamily"/>), at <paramref name="pixelRatio"/>, for faces drawn as
    /// outlines — <see cref="CommonChars"/> in every quarter-pixel phase, most frequent first, until half the cache would be
    /// used. Returns how many masks were queued.
    /// </summary>
    public static int PrewarmStylesheet(Gui.UiStyleSheet sheet, float pixelRatio, string? defaultFamily = null)
    {
        var pairs = new HashSet<(FontFace Face, float Size, bool Bold)>();
        foreach (var r in sheet.AllRules)
        {
            var st = r.Style;
            if (st.FontSize is not float size || size <= 0)
                continue;
            string? fam = st.FontFamily ?? defaultFamily;
            if (fam == null || !Fonts.Has(fam))
                continue;
            int w = st.FontWeight ?? 400;
            var face = Fonts.Get(fam, w, st.Italic ?? false);
            if (!face.DrawsMasks)
                continue;
            pairs.Add((face, size, w >= 600 && face.Weight < 600));
        }
        long budget = (long)MaxPages * PageSize * PageSize / 2, used = 0;
        int queued = 0, cap = PrewarmMax;
        var ordered = pairs.OrderBy(p => p.Size).ToList();
        foreach (char ch in CommonChars)
            foreach (var (face, css, bold) in ordered)
            {
                int g = OpenTypeLayout.For(face)?.GlyphOf(ch) ?? 0;
                if (g == 0)
                    continue;
                float dev = css * pixelRatio;
                long bytes = (long)((dev * 0.7f + 4) * (dev * 1.1f + 4));
                if (used + 4 * bytes > budget || queued + 4 > cap)
                {
                    StartPrewarm();
                    return queued;
                }
                int sizeQ = Quantize(dev);
                for (byte sub = 0; sub < 4; sub++)
                {
                    var key = new Key(face, g, sizeQ, sub, (byte)(bold ? FBold : 0), 0);
                    if (_map.ContainsKey(key) || !_pending.Add(key))
                        continue;
                    _prewarm.Enqueue(key);
                    queued++;
                    used += bytes;
                }
            }
        StartPrewarm();
        return queued;
    }

    /// <summary>Most masks <see cref="PrewarmStylesheet"/> queues (they rasterise on one low-priority thread, never in the way of
    /// the game's own workers or of on-demand misses).</summary>
    public static int PrewarmMax = 4000;
    private static readonly ConcurrentQueue<Key> _prewarm = new();
    private static int _prewarmRunning;

    private static void StartPrewarm()
    {
        if (_prewarm.IsEmpty || Interlocked.Exchange(ref _prewarmRunning, 1) == 1)
            return;
        var t = new Thread(() =>
        {
            try
            {
                while (_prewarm.TryDequeue(out var k))
                {
                    byte[]? m = null;
                    int w = 0, h = 0, l = 0, tp = 0;
                    try
                    {
                        long t0 = Stopwatch.GetTimestamp();
                        m = GlyphRasterizer.Rasterize(k.Face, k.Glyph, k.SizeQ / 64.0, k.Sub * 0.25, k.Flags, k.BlurQ / 16.0, out w, out h, out l, out tp, scratch: false);
                        Interlocked.Add(ref _rasterTicks, Stopwatch.GetTimestamp() - t0);
                        Interlocked.Increment(ref _rasterizedAsync);
                    }
                    catch (Exception ex) { Console.Error.WriteLine($"[fonts] prewarm {k.Face} #{k.Glyph}: {ex.Message}"); }
                    _done.Enqueue((k, m, w, h, l, tp));
                }
            }
            finally { Volatile.Write(ref _prewarmRunning, 0); }
            if (!_prewarm.IsEmpty)
                StartPrewarm();
        })
        {
            IsBackground = true,
            Priority = ThreadPriority.BelowNormal,
            Name = "glyph prewarm"
        };
        t.Start();
    }

    /// <summary>True when no prewarm / async rasterisation is outstanding.</summary>
    public static bool Idle => _pending.Count == 0 && _done.IsEmpty;

    /// <summary>Place and upload whatever the workers finished (the engine does it each frame; tests call it to settle).</summary>
    public static void Drain()
    {
        _frame = -2;
        Tick();
    }

    private static void Store(in Key key, byte[]? mask, int w, int h, int left, int top)
    {
        var src = mask ?? GlyphRasterizer.ScratchMask(w, h);
        if (w <= 0 || h <= 0 || (mask == null && src == null))
        {
            _map[key] = new Entry { Empty = true };
            return;
        }
        if (w + 1 > PlotSize || h + 1 > PlotSize)
        {
            _map[key] = new Entry { Empty = true };
            return;
        }   // larger than a plot: not drawn
        if (!Allocate(w, h, out var page, out var plot, out int x, out int y))
            return;   // every plot in use this frame: try again next frame
        Upload(page, x, y, w, h, src!);
        var e = new Entry { Page = page.Index, Plot = (short)plot.Index, X = (short)x, Y = (short)y, W = (short)w, H = (short)h, Left = (short)left, Top = (short)top };
        _map[key] = e;
        plot.Keys.Add(key);
        _latest[new Key(key.Face, key.Glyph, 0, 0, key.Flags, key.BlurQ)] = key;
    }

    private static bool Allocate(int w, int h, out Page page, out Plot plot, out int x, out int y)
    {
        // the most recently used plots first (they are filling), then any with room
        foreach (var p in _pages)
            foreach (var pl in p.Plots)
                if (pl.Place(w, h, out x, out y))
                {
                    page = p;
                    plot = pl;
                    return true;
                }
        if (_pages.Count < Math.Max(1, MaxPages))
        {
            page = NewPage();
            foreach (var pl in page.Plots)
                if (pl.Place(w, h, out x, out y))
                {
                    plot = pl;
                    return true;
                }
        }
        // full: empty the least recently drawn plot that this frame has not drawn from
        Plot? lru = null;
        Page? lruPage = null;
        foreach (var p in _pages)
            foreach (var pl in p.Plots)
                if (pl.LastFrame < _frame && (lru == null || pl.LastFrame < lru.LastFrame))
                {
                    lru = pl;
                    lruPage = p;
                }
        if (lru != null)
        {
            foreach (var k in lru.Keys)
            {
                _map.Remove(k);
                var lk = new Key(k.Face, k.Glyph, 0, 0, k.Flags, k.BlurQ);
                if (_latest.TryGetValue(lk, out var cur) && cur.Equals(k))
                    _latest.Remove(lk);
            }
            lru.Reset(LutRows);
            _evictions++;
            if (lru.Place(w, h, out x, out y))
            {
                page = lruPage!;
                plot = lru;
                return true;
            }
        }
        page = null!;
        plot = null!;
        x = y = 0;
        return false;
    }

    private static unsafe Page NewPage()
    {
        var p = new Page { Index = _pages.Count };
        int n = Math.Max(1, PageSize / PlotSize);
        p.Plots = new Plot[n * n];
        for (int i = 0; i < n * n; i++)
        {
            p.Plots[i] = new Plot { Page = p.Index, Index = i, X0 = (i % n) * PlotSize, Y0 = (i / n) * PlotSize, Size = PlotSize };
            p.Plots[i].Reset(LutRows);
        }
        _pages.Add(p);
        var gl = Gfx.Ctx;
        if (gl == null)
            return p;
        p.Tex = gl.GenTexture();
        gl.ActiveTexture(TextureUnit.Texture15);   // a scratch unit: never disturb what a draw has bound
        gl.BindTexture(TextureTarget.Texture2D, p.Tex);
        gl.PixelStore(PixelStoreParameter.UnpackAlignment, 1);
        gl.TexImage2D(TextureTarget.Texture2D, 0, InternalFormat.R8, (uint)PageSize, (uint)PageSize, 0, PixelFormat.Red, PixelType.UnsignedByte, null);
        var zero = new byte[PageSize * 16];
        fixed (byte* z = zero)
        for (int y = 0; y < PageSize; y += 16)
            gl.TexSubImage2D(TextureTarget.Texture2D, 0, 0, y, (uint)PageSize, 16, PixelFormat.Red, PixelType.UnsignedByte, z);
        // Skia's pre-blend tables (levels 1..3) in the first rows of plot 0
        var lut = new byte[256 * LutRows];
        for (int lv = 1; lv <= LutRows; lv++)
            TextGamma.Lut(lv)!.CopyTo(lut, (lv - 1) * 256);
        fixed (byte* l = lut)
            gl.TexSubImage2D(TextureTarget.Texture2D, 0, 0, 0, 256, LutRows, PixelFormat.Red, PixelType.UnsignedByte, l);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Linear);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
        return p;
    }

    private static unsafe void Upload(Page page, int x, int y, int w, int h, byte[] mask)
    {
        var gl = Gfx.Ctx;
        if (gl == null || page.Tex == 0)
            return;
        gl.ActiveTexture(TextureUnit.Texture15);
        gl.BindTexture(TextureTarget.Texture2D, page.Tex);
        gl.PixelStore(PixelStoreParameter.UnpackAlignment, 1);
        fixed (byte* p = mask)
            gl.TexSubImage2DStreamed(TextureTarget.Texture2D, 0, x, y, (uint)w, (uint)h, PixelFormat.Red, PixelType.UnsignedByte, p, (long)w * h);
    }

    /// <summary>The GL texture of a page (UiDraw binds it).</summary>
    internal static uint PageTexture(int page) => page < _pages.Count ? _pages[page].Tex : 0;
    internal static float InvPageSize => 1f / PageSize;

    /// <summary>The CPU copy of a cached mask (gates): null when not cached.</summary>
    public static byte[]? Peek(FontFace face, int glyph, float devSize, int sub, bool bold, out int w, out int h, out int left, out int top)
    {
        w = h = left = top = 0;
        var key = new Key(face, glyph, Quantize(devSize), (byte)sub, (byte)(bold ? FBold : 0), 0);
        if (!_map.TryGetValue(key, out var e) || e.Empty)
            return null;
        w = e.W;
        h = e.H;
        left = e.Left;
        top = e.Top;
        return GlyphRasterizer.Rasterize(face, glyph, key.SizeQ / 64.0, sub * 0.25, key.Flags, 0, out w, out h, out left, out top, scratch: false);
    }

    /// <summary>Forget every cached glyph (pages stay allocated).</summary>
    public static void Clear()
    {
        _map.Clear();
        _latest.Clear();
        foreach (var p in _pages)
        foreach (var pl in p.Plots)
            pl.Reset(LutRows);
    }

    /// <summary>One line for perf reports.</summary>
    public static string Report()
        => $"glyph cache: {Entries} masks, {PageCount} page(s) {Bytes / 1048576.0:0.0} MB, rasterised {Rasterized} + {RasterizedAsync} async in {RasterMs:0.0} ms, hits {Hits}, misses {Misses}, stand-ins {Fallbacks}, deferred {Deferred}, evictions {Evictions}";
}

/// <summary>
/// [malleus-fonts] One glyph's A8 coverage mask from its outline, as <see cref="Canvas2D"/> fillText rasterises it (Skia's
/// analytic coverage at 1/16 px rows; CoreText's font-smoothing dilation, grown upward; Skia's fake bold and oblique), pen at
/// sub-pixel x on an integer baseline. Thread-safe: each thread has its own scratch.
/// </summary>
internal static class GlyphRasterizer
{
    private sealed class MaskBlitter : Blitter
    {
        public byte[] M = Array.Empty<byte>(); public int W, H;
        public override void BlitAntiRow(int y, int x, int count, ReadOnlySpan<byte> alpha)
        {
            if ((uint)y >= (uint)H)
                return;
            int row = y * W;
            for (int i = 0; i < count; i++)
            {
                int xx = x + i;
                if ((uint)xx >= (uint)W)
                    continue;
                int a = alpha[i];
                if (a == 0)
                    continue;
                ref byte m = ref M[row + xx];
                m = (byte)(m + a - (m * a + 127) / 255);
            }
        }
        public override void BlitRun(int y, int x, int count, int alpha)
        {
            if ((uint)y >= (uint)H || alpha <= 0)
                return;
            if (alpha > 255)
                alpha = 255;
            int row = y * W;
            for (int i = 0; i < count; i++)
            {
                int xx = x + i;
                if ((uint)xx >= (uint)W)
                    continue;
                ref byte m = ref M[row + xx];
                m = (byte)(m + alpha - (m * alpha + 127) / 255);
            }
        }
    }

    private sealed class Scratch
    {
        public readonly Scan Scan = new();
        public readonly GlyphScan Glyph = new();   // [perf-text] Scan.FillPathText's bytes, compiled optimised from the first call
        public readonly PathData Path = new(), Both = new();
        public readonly MaskBlitter Blit = new();
        public byte[] Mask = new byte[64 * 64];
        public System.Numerics.Vector2[] Pts = new System.Numerics.Vector2[256];
        public int[] Ends = new int[16];
    }

    /// <summary>Offset every contour of <paramref name="src"/> outward (away from the filled side, holes included) by
    /// <paramref name="d"/> px: curves flattened as the text scan converter flattens them, each vertex moved along the bisector of
    /// its edges' normals by d / cos(half the turn), at most 4 d (a miter limit of 4, as the stroke it replaces).</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]   // [perf-text] rare hot code: never tier 0
    private static void Embolden(PathData src, PathData dst, float d, Scratch s)
    {
        int n = 0, contours = 0;
        System.Numerics.Vector2 last = default, move = default;
        bool open = false;
        void Add(Scratch sc, System.Numerics.Vector2 p, ref int count)
        {
            if (count > 0 && sc.Pts[count - 1] == p)
                return;
            if (count >= sc.Pts.Length)
                Array.Resize(ref sc.Pts, sc.Pts.Length * 2);
            sc.Pts[count++] = p;
        }
        void End(Scratch sc, ref int count, ref int cs, int start)
        {
            if (count - start >= 2 && sc.Pts[count - 1] == sc.Pts[start])
                count--;   // closing point = first point
            if (count - start < 3)
            {
                count = start;
                return;
            }
            if (cs >= sc.Ends.Length)
                Array.Resize(ref sc.Ends, sc.Ends.Length * 2);
            sc.Ends[cs++] = count;
        }
        int start = 0, pi = 0, wi = 0;
        for (int i = 0; i < src.VerbCount; i++)
        {
            switch (src.Verbs[i])
            {
                case Verb.Move:
                    if (open)
                        End(s, ref n, ref contours, start);
                    start = n;
                    move = last = src.Pts[pi++];
                    Add(s, last, ref n);
                    open = true;
                    break;
                case Verb.Line:
                    last = src.Pts[pi++];
                    Add(s, last, ref n);
                    break;
                case Verb.Quad:
                case Verb.Conic:
                    {
                        var c = src.Pts[pi];
                        var e = src.Pts[pi + 1];
                        float w = src.Verbs[i] == Verb.Conic ? src.Weights[wi++] : 1f;
                        float dev = (last - 2 * c + e).Length();
                        int k = Math.Clamp((int)MathF.Ceiling(MathF.Sqrt(dev * 4)), 1, 64);
                        for (int j = 1; j <= k; j++)
                        {
                            float t = j / (float)k;
                            Add(s, j == k ? e : (src.Verbs[i] == Verb.Conic ? Geom.EvalConic(last, c, e, w, t) : Geom.EvalQuad(last, c, e, t)), ref n);
                        }
                        last = e;
                        pi += 2;
                        break;
                    }
                case Verb.Cubic:
                    {
                        var p0 = last;
                        var p1 = src.Pts[pi];
                        var p2 = src.Pts[pi + 1];
                        var p3 = src.Pts[pi + 2];
                        float dev = MathF.Max((p0 - 2 * p1 + p2).Length(), (p1 - 2 * p2 + p3).Length());
                        int k = Math.Clamp((int)MathF.Ceiling(MathF.Sqrt(dev * 6)), 1, 64);
                        for (int j = 1; j <= k; j++)
                        {
                            float t = j / (float)k, u = 1 - t;
                            Add(s, j == k ? p3 : u * u * u * p0 + 3 * u * u * t * p1 + 3 * u * t * t * p2 + t * t * t * p3, ref n);
                        }
                        last = p3;
                        pi += 3;
                        break;
                    }
                case Verb.Close:
                    if (open)
                    {
                        End(s, ref n, ref contours, start);
                        open = false;
                        start = n;
                    }
                    last = move;
                    break;
            }
        }
        if (open)
            End(s, ref n, ref contours, start);
        // the filled side: TrueType contours run clockwise around ink (on screen, y down), CFF the other way — the sign of the
        // total area tells (holes run against it)
        double area = 0;
        int cs0 = 0;
        for (int c = 0; c < contours; c++)
        {
            int ce = s.Ends[c];
            for (int a = cs0; a < ce; a++)
            {
                var p = s.Pts[a];
                var q = s.Pts[a + 1 < ce ? a + 1 : cs0];
                area += (double)p.X * q.Y - (double)q.X * p.Y;
            }
            cs0 = ce;
        }
        float sgn = area >= 0 ? 1f : -1f;
        cs0 = 0;
        for (int c = 0; c < contours; c++)
        {
            int ce = s.Ends[c], m = ce - cs0;
            for (int a = 0; a < m; a++)
            {
                var prev = s.Pts[cs0 + (a + m - 1) % m];
                var cur = s.Pts[cs0 + a];
                var next = s.Pts[cs0 + (a + 1) % m];
                var ea = cur - prev;
                var eb = next - cur;
                float la = ea.Length(), lb = eb.Length();
                ea = la > 1e-9f ? ea / la : eb;
                eb = lb > 1e-9f ? eb / lb : ea;
                // outward normal of a clockwise (positive-area, y-down) contour: the left of travel = (dy, −dx)
                var na = new System.Numerics.Vector2(ea.Y, -ea.X) * sgn;
                var nb = new System.Numerics.Vector2(eb.Y, -eb.X) * sgn;
                var bis = na + nb;
                float bl = bis.Length();
                System.Numerics.Vector2 off;
                if (bl < 1e-6f)
                    off = na * d;
                else
                {
                    bis /= bl;
                    float cosh = System.Numerics.Vector2.Dot(bis, na);
                    off = bis * (d / MathF.Max(cosh, 0.25f));
                }
                var q = cur + off;
                if (a == 0)
                    dst.MoveTo(q);
                else
                    dst.LineTo(q);
            }
            dst.Close();
            cs0 = ce;
        }
    }
    [ThreadStatic] private static Scratch? _s;

    /// <summary>The main thread's last mask (when <c>scratch</c> was true): valid until the next main-thread raster.</summary>
    [ThreadStatic] private static byte[]? _lastScratch;
    internal static byte[]? ScratchMask(int w, int h) => _lastScratch;

    /// <summary>Rasterise. <paramref name="scratch"/>: return null and leave the mask in a per-thread buffer
    /// (<see cref="ScratchMask"/>) instead of a new array — the main thread's allocation-free path.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]   // [perf-text] rare hot code: never tier 0
    internal static byte[]? Rasterize(FontFace face, int glyph, double size, double subX, byte flags, double blurSigma,
                                      out int w, out int h, out int left, out int top, bool scratch)
    {
        w = h = left = top = 0;
        _lastScratch = null;
        if (glyph == 0 || size <= 0 || face.TtfInfo == null && face is not (VariationFace or CoreTextFace))
            return null;
        var s = _s ??= new Scratch();
        bool bold = (flags & GlyphCache.FBold) != 0, italic = (flags & GlyphCache.FItalic) != 0;
        bool smooth = GlyphCache.FontSmoothing && (flags & GlyphCache.FNoSmooth) == 0;
        float dilate = smooth ? (float)Canvas2D.SmoothingDilation(size) * GlyphCache.SmoothingScale : 0f;
        float boldOutset = (bold ? GlyphCache.FakeBoldOutset(size) : 0f) + dilate;
        float lift = (float)(dilate / 2 * Canvas2D.TextSmoothingLift);
        var path = s.Path;
        path.Reset();
        if (!Canvas2D.GlyphPath(face, glyph, size, subX, -lift, Affine.Identity, italic, path) || path.IsEmpty)
            return null;
        PathData fill = path;
        if (boldOutset > 0)
        {
            // the outline grown by half the outset on every side (miter joins, limit 4): what filling the path together with its
            // stroke (canvas fillText's way) covers, offset on the flattened contours directly — 5–8× cheaper than stroking
            s.Both.Reset();
            Embolden(path, s.Both, boldOutset * 0.5f, s);
            fill = s.Both;
        }
        var (l, t, r, b) = fill.Bounds();
        if (!float.IsFinite(l) || r <= l || b <= t)
            return null;
        int pad = 1;
        int bx0 = (int)MathF.Floor(l) - pad, by0 = (int)MathF.Floor(t) - pad;
        int bx1 = (int)MathF.Ceiling(r) + pad, by1 = (int)MathF.Ceiling(b) + pad;
        int mw = bx1 - bx0, mh = by1 - by0;
        if (mw <= 0 || mh <= 0 || mw > 4096 || mh > 4096)
            return null;
        fill.Transform(new Affine(1, 0, 0, 1, -bx0, -by0));
        int need = mw * mh;
        if (s.Mask.Length < need)
            s.Mask = new byte[Math.Max(need, s.Mask.Length * 2)];
        Array.Clear(s.Mask, 0, need);
        s.Blit.M = s.Mask;
        s.Blit.W = mw;
        s.Blit.H = mh;
        // [perf-text] the glyph scan converter (Scan.FillPathText operation for operation; every pixel written once, so the same
        // mask as blending into the cleared one) — optimised code from the first glyph instead of tier 0 for seconds
        s.Glyph.Fill(fill, s.Mask, mw, mh);
        left = bx0;
        top = by0;
        w = mw;
        h = mh;
        int level = (flags >> 4) & 3;
        if (blurSigma > 0)
        {
            // shadows: Skia pre-blends the mask for the shadow colour, then blurs it
            var lut = TextGamma.Lut(level);
            var m = new byte[need];
            System.Buffer.BlockCopy(s.Mask, 0, m, 0, need);
            if (lut != null)
            for (int i = 0; i < need; i++)
                m[i] = lut[m[i]];
            var blurred = Canvas2D.BlurMask(m, mw, mh, blurSigma, out int nw, out int nh, out int grow);
            w = nw;
            h = nh;
            left -= grow;
            top -= grow;
            return blurred;
        }
        bool any = false;
        for (int i = 0; i < need; i++)
        if (s.Mask[i] != 0)
        {
            any = true;
            break;
        }
        if (!any)
        {
            w = h = 0;
            return null;
        }
        if (scratch)
        {
            // the main thread uploads straight from the scratch buffer (tight rows: the buffer starts with this mask)
            _lastScratch = s.Mask;
            return null;
        }
        var o = new byte[need];
        System.Buffer.BlockCopy(s.Mask, 0, o, 0, need);
        return o;
    }
}
