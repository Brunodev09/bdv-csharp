using Silk.NET.OpenGL;
using BdvEngine.Dom.Css;

namespace BdvEngine.Dom.Paint;

/// <summary>
/// The DOM's glyph cache: A8 coverage masks rasterised with the canvas text machinery (Chrome-like CoreText-ish
/// coverage, synthetic bold / italic, 4 horizontal subpixel positions), optionally pre-blurred for text-shadow, packed in
/// shelves into one R8 texture (texture unit 0): 2048² at devicePixelRatio 1, its side × the ratio (rounded up to a power of
/// two) above it — a glyph's area grows with the square of the ratio. When full it is flushed and restarted; when it fills
/// up again within <see cref="ThrashFrames"/> frames of the last restart, the glyphs on screen do not fit, and it doubles
/// instead — up to 8192² or the device's limit — because restarting would rasterise and blur every glyph again in every
/// frame (Dive or Die's zone title, 154 px glyphs blurred for two text-shadows at dpr 2: 75 ms a frame).
/// </summary>
internal static class GlyphAtlas
{
    /// <summary>Side of the atlas texture in texels (UVs are slot / Size).</summary>
    public static int Size { get; private set; } = 2048;
    private const int MaxSize = 8192;
    /// <summary>Full again this soon (DOM frames) after a restart: grow instead of restarting.</summary>
    private const int ThrashFrames = 60;
    private static int _resetFrame = int.MinValue / 2;
    private static uint _texSize;
    private static bool _sized;
    internal readonly struct Key : IEquatable<Key>
    {
        public readonly FontFace Face; public readonly int Glyph, SizeQ, BlurQ, StrokeQ; public readonly byte Sub, Flags;
        public Key(FontFace f, int g, int sizeQ, byte sub, byte flags, int blurQ, int strokeQ = 0)
        {
            Face = f;
            Glyph = g;
            SizeQ = sizeQ;
            Sub = sub;
            Flags = flags;
            BlurQ = blurQ;
            StrokeQ = strokeQ;
        }
        public bool Equals(Key o) => ReferenceEquals(Face, o.Face) && Glyph == o.Glyph && SizeQ == o.SizeQ && Sub == o.Sub && Flags == o.Flags && BlurQ == o.BlurQ && StrokeQ == o.StrokeQ;
        public override bool Equals(object? obj) => obj is Key k && Equals(k);
        public override int GetHashCode() => HashCode.Combine(Face.GetHashCode(), Glyph, SizeQ, Sub, Flags, BlurQ, StrokeQ);
    }
    internal struct Slot
    {
        public short X, Y, W, H, Left, Top; public bool Empty;
    }

    private static readonly Dictionary<Key, Slot> _map = new();
    private static uint _tex;
    private static int _shelfX, _shelfY, _shelfH;
    public static int Generation;

    /// <summary>[perf-text] <c>BDV_GLYPH_LEGACY=1</c>: rasterise through <see cref="Canvas2D.RasterizeGlyph"/> on the main thread,
    /// uploaded per glyph (the path before the worker rasteriser; A/B).</summary>
    internal static readonly bool Legacy = Environment.GetEnvironmentVariable("BDV_GLYPH_LEGACY") == "1";

    /// <summary>A glyph raster in the atlas. [stroke] <paramref name="strokePx"/> &gt; 0: -webkit-text-stroke of that width
    /// (device px) — <paramref name="band"/>: the stroke band centred on the outline (painted over the fill), else the
    /// whole stroked shape (paint-order: stroke, under the fill).
    /// [perf-text] A new outline glyph's slot is reserved here (box + outline on this thread) and its coverage filled on a worker
    /// (<see cref="GlyphJobs"/>); <see cref="Bind"/> — before the atlas is sampled — waits for it and uploads it, so the glyph shows
    /// in this frame with the same pixels.</summary>
    public static bool TryGet(FontFace face, int glyph, int cp, float sizePx, int sub, bool bold, bool italic, float blurSigma, out Slot slot,
                              float strokePx = 0, bool band = false, bool smooth = true)
    {
        int sizeQ = (int)MathF.Round(sizePx * 64);
        int blurQ = (int)MathF.Round(blurSigma * 16);
        int strokeQ = (int)MathF.Round(strokePx * 16);
        var key = new Key(face, glyph, sizeQ, (byte)sub, (byte)((bold ? 1 : 0) | (italic ? 2 : 0) | (strokeQ > 0 && band ? 4 : 0) | (smooth ? 0 : 8)), blurQ, strokeQ);
        if (_map.TryGetValue(key, out slot))
            return !slot.Empty;
        long m0 = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            return Miss(key, face, glyph, cp, sizeQ, blurQ, strokeQ, sub, bold, italic, band, smooth, out slot);
        }
        finally { GlyphJobs.AddMainTicks(System.Diagnostics.Stopwatch.GetTimestamp() - m0); }
    }

    /// <summary>Env BDV_DOM_GLYPHMISSLOG=1: frames with 20+ new glyphs list them by face / size / blur / stroke (what fills the
    /// atlas; debug).</summary>
    private static readonly bool _missLog = Environment.GetEnvironmentVariable("BDV_DOM_GLYPHMISSLOG") == "1";
    private static int _missFrame = -1;
    private static readonly Dictionary<string, int> _missBy = new();
    private static void NoteMiss(FontFace face, int sizeQ, int blurQ, int strokeQ)
    {
        if (_missFrame != DOM.Frame)
        {
            int n = 0;
            foreach (var v in _missBy.Values)
                n += v;
            if (n >= 20)
                Console.WriteLine($"[glyph misses] frame {_missFrame}: {n} — " + string.Join("; ", _missBy.OrderByDescending(kv => kv.Value).Take(8).Select(kv => $"{kv.Key} ×{kv.Value}")));
            _missBy.Clear();
            _missFrame = DOM.Frame;
        }
        string k = $"{face} {sizeQ / 64.0:0.###}px blur {blurQ / 16.0:0.##} stroke {strokeQ / 16.0:0.##}";
        _missBy[k] = _missBy.GetValueOrDefault(k) + 1;
    }

    private static bool Miss(in Key key, FontFace face, int glyph, int cp, int sizeQ, int blurQ, int strokeQ, int sub, bool bold, bool italic, bool band, bool smooth, out Slot slot)
    {
        if (_missLog)
            NoteMiss(face, sizeQ, blurQ, strokeQ);
        if (!_sized)
        {
            _sized = true;
            Size = Math.Min(StartSize(DOM.DevicePixelRatio), MaxTextureSize());
        }
        long pt = Prof.T();
        // [dom-text] strokes are stroked outlines (Skia strokes text paths), not a morphological band of the coverage
        bool outlineStroke = strokeQ > 0 && face is not AtlasFontFace;
        int w, h, left, top;
        byte[]? mask = null;
        GlyphJob? job = null;
        if (!Legacy && face is not AtlasFontFace && blurQ == 0 && strokeQ == 0 && GlyphJobs.TakePrewarmed(key, out var pw))
        {
            // [perf-text] rasterised ahead on a worker (GlyphJobs.NoteCombo)
            Prof.Add("glyph.prewarmHit", pt);
            if (pw.Mask == null)
            {
                slot = new Slot { Empty = true };
                _map[key] = slot;
                return false;
            }
            job = GlyphJobs.Rent();
            job.Mask = pw.Mask;
            job.Ready = true;
            job.Any = true;
            job.State = 2;
            w = pw.W;
            h = pw.H;
            left = pw.Left;
            top = pw.Top;
        }
        else if (!Legacy && face is not AtlasFontFace)
        {
            GlyphJobs.NoteCombo(key, smooth, _known);
            job = GlyphJobs.Rent();
            if (!Canvas2D.PrepareGlyphMask(face, glyph, sizeQ / 64.0, sub * 0.25, bold, italic, smooth, outlineStroke ? strokeQ / 16f : 0, band, null, out job.Spec))
            {
                GlyphJobs.Return(job);
                Prof.Add("glyph.prepare", pt);
                slot = new Slot { Empty = true };
                _map[key] = slot;
                return false;
            }
            w = job.Spec.W;
            h = job.Spec.H;
            left = job.Spec.Left;
            top = job.Spec.Top;
            if (blurQ > 0)
            {
                // (Canvas2D.BlurMask's growth, applied by the worker)
                job.Blur = blurQ / 16.0;
                int grow = job.Grow = (int)Math.Ceiling(job.Blur * 3) + 1;
                w += 2 * grow;
                h += 2 * grow;
                left -= grow;
                top -= grow;
            }
            Prof.Add("glyph.prepare", pt);
        }
        else
        {
            long c0 = Prof.SpikeMs > 0 ? GlyphJobs.ThreadCpuNs() : 0;
            var tt0 = Prof.SpikeMs > 0 ? GlyphJobs.ThreadTimes() : default;
            mask = Canvas2D.RasterizeGlyph(face, glyph, cp, sizeQ / 64.0, sub * 0.25, bold, italic, out w, out h, out left, out top, smooth,
                                           outlineStroke ? strokeQ / 16f : 0, band);
            Prof.Add("glyph.raster", pt);
            if (mask != null && strokeQ > 0 && !outlineStroke)
            {
                mask = StrokeMask(mask, w, h, strokeQ / 32.0f, band, out int nw, out int nh, out int grow);
                w = nw;
                h = nh;
                left -= grow;
                top -= grow;
            }
            if (Prof.SpikeMs > 0 && (System.Diagnostics.Stopwatch.GetTimestamp() - pt) * 1000.0 / System.Diagnostics.Stopwatch.Frequency > 1)
                Console.WriteLine($"[dom slow glyph] {face} glyph {glyph} U+{cp:X4} {sizeQ / 64.0:0.##}px bold {bold} {(System.Diagnostics.Stopwatch.GetTimestamp() - pt) * 1000.0 / System.Diagnostics.Stopwatch.Frequency:0.00} ms (cpu {(GlyphJobs.ThreadCpuNs() - c0) / 1e6:0.00} ms{SysFaults(tt0)})");
            if (mask != null && blurQ > 0)
            {
                pt = Prof.T();
                mask = Canvas2D.BlurMask(mask, w, h, blurQ / 16.0, out int nw, out int nh, out int grow);
                w = nw;
                h = nh;
                left -= grow;
                top -= grow;
                Prof.Add("glyph.blur", pt);
            }
        }
        if ((mask == null && job == null) || w <= 0 || h <= 0 || w > Size || h > Size)
        {
            if (job != null)
                GlyphJobs.Return(job);
            slot = new Slot { Empty = true };
            _map[key] = slot;
            return false;
        }
        if (!Place(w, h, out int x, out int y))
        {
            // full: start over (the painter notices the new generation and repaints everything once) — in a bigger atlas
            // when the last start was only a moment ago (what is on screen does not fit: restarting again would thrash)
            Reset(grow: DOM.Frame - _resetFrame <= ThrashFrames);
            if (!Place(w, h, out x, out y))
            {
                if (job != null)
                    GlyphJobs.Return(job);
                slot = new Slot { Empty = true };
                return false;
            }
        }
        slot = new Slot { X = (short)x, Y = (short)y, W = (short)w, H = (short)h, Left = (short)left, Top = (short)top };
        _map[key] = slot;
        if (job == null && Legacy)
        {
            pt = Prof.T();
            Upload(x, y, w, h, mask!);
            Prof.Add("glyph.upload", pt);
            return true;
        }
        if (job == null)
        {
            job = GlyphJobs.Rent();
            job.Mask = mask!;
            job.Ready = true;
            job.Any = true;
            job.State = 2;
        }
        job.X = x;
        job.Y = y;
        job.W = w;
        job.H = h;
        job.Key = key;
        job.Face = face;
        job.Glyph = glyph;
        job.Cp = cp;
        job.SizePx = sizeQ / 64f;
        if (GlyphJobs.PendingCount >= 4096)
            Flush();   // (a document painted without a GPU pass never binds the atlas)
        GlyphJobs.Submit(job);
        return true;
    }

    private static string SysFaults((long u, long s, long mi, long ma) t0)
    {
        var t1 = GlyphJobs.ThreadTimes();
        return $": user {(t1.userUs - t0.u) / 1000.0:0.00} sys {(t1.sysUs - t0.s) / 1000.0:0.00}, faults {t1.minflt - t0.mi}/{t1.majflt - t0.ma}";
    }

    /// <summary>[stroke] A glyph coverage mask grown by <paramref name="r"/> px (a disc max filter, soft at its rim): the
    /// stroked glyph; with <paramref name="band"/> minus the glyph shrunk by r (the band of a stroke centred on the outline).</summary>
    private static byte[] StrokeMask(byte[] m, int w, int h, float r, bool band, out int nw, out int nh, out int grow)
    {
        grow = (int)MathF.Ceiling(r) + 1;
        nw = w + grow * 2;
        nh = h + grow * 2;
        var src = new float[nw * nh];
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
            src[(y + grow) * nw + x + grow] = m[y * w + x] / 255f;
        int R = (int)MathF.Ceiling(r + 0.5f);
        var offs = new List<(int dx, int dy, float w)>();
        for (int dy = -R; dy <= R; dy++)
            for (int dx = -R; dx <= R; dx++)
            {
                float wgt = Math.Clamp(r + 0.5f - MathF.Sqrt(dx * dx + dy * dy), 0, 1);
                if (wgt > 0)
                    offs.Add((dx, dy, wgt));
            }
        var dil = new float[nw * nh];
        var ero = band ? new float[nw * nh] : null;
        for (int y = 0; y < nh; y++)
            for (int x = 0; x < nw; x++)
            {
                float mx = 0, mn = 1;
                foreach (var (dx, dy, wgt) in offs)
                {
                    int xx = x + dx, yy = y + dy;
                    float v = (uint)xx < (uint)nw && (uint)yy < (uint)nh ? src[yy * nw + xx] : 0;
                    float a = v * wgt;
                    if (a > mx)
                        mx = a;
                    if (ero != null)
                    {
                        float b = 1 - (1 - v) * wgt;
                        if (b < mn)
                            mn = b;
                    }
                }
                dil[y * nw + x] = mx;
                if (ero != null)
                    ero[y * nw + x] = mn;
            }
        var o = new byte[nw * nh];
        for (int i = 0; i < o.Length; i++)
        {
            float v = ero != null ? MathF.Max(0, dil[i] - ero[i]) : dil[i];
            o[i] = (byte)(int)(Math.Clamp(v, 0, 1) * 255 + 0.5f);
        }
        return o;
    }

    private static bool Place(int w, int h, out int x, out int y)
    {
        x = y = 0;
        if (_shelfX + w + 1 > Size)
        {
            _shelfY += _shelfH + 1;
            _shelfX = 0;
            _shelfH = 0;
        }
        if (_shelfY + h + 1 > Size)
            return false;
        x = _shelfX;
        y = _shelfY;
        _shelfX += w + 1;
        _shelfH = Math.Max(_shelfH, h);
        return true;
    }

    public static void Reset() => Reset(grow: false);

    private static void Reset(bool grow)
    {
        Prof.Count("glyph.atlasReset");
        GlyphJobs.Discard();   // [perf-text] the slots reserved since the last flush are gone with the old generation
        _map.Clear();
        _shelfX = _shelfY = _shelfH = 0;
        _resetFrame = DOM.Frame;
        Generation++;
        if (grow && Size * 2 <= MaxTextureSize())
        {
            Size *= 2;
            Prof.Count("glyph.atlasGrow");
        }
    }

    /// <summary>The first atlas's side: 2048 at devicePixelRatio ≤ 1, × the ratio rounded up to a power of two above it (the
    /// same room in CSS px²).</summary>
    private static int StartSize(float dpr)
    {
        int s = 2048;
        while (s < MaxSize && s < 2048 * dpr - 0.5f)
            s *= 2;
        return s;
    }

    /// <summary>The largest side allowed: 8192, or less when the device's textures cannot be that big.</summary>
    private static int MaxTextureSize()
    {
        int limit = MaxSize;
        if (Gfx.HasGpu)
        {
            Gfx.Ctx.GetInteger(GetPName.MaxTextureSize, out int max);
            if (max > 0)
                limit = Math.Min(limit, max);
        }
        return limit;
    }

    private static unsafe void Ensure()
    {
        if (_tex != 0 && _texSize == Size)
            return;
        var gl = Gfx.Ctx;
        if (_tex != 0)
            gl.DeleteTexture(_tex);
        _texSize = (uint)Size;
        _tex = gl.GenTexture();
        gl.ActiveTexture(TextureUnit.Texture15);   // scratch unit: never disturb the units a draw has bound
        gl.BindTexture(TextureTarget.Texture2D, _tex);
        gl.PixelStore(PixelStoreParameter.UnpackAlignment, 1);
        gl.TexImage2D(TextureTarget.Texture2D, 0, InternalFormat.R8, _texSize, _texSize, 0, PixelFormat.Red, PixelType.UnsignedByte, null);
        // clear (drivers may hand out garbage)
        var zero = new byte[Size * 64];
        fixed (byte* p = zero)
        for (int y = 0; y < Size; y += 64)
            gl.TexSubImage2D(TextureTarget.Texture2D, 0, 0, y, _texSize, 64, PixelFormat.Red, PixelType.UnsignedByte, p);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Linear);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
    }

    private static unsafe void Upload(int x, int y, int w, int h, byte[] mask)
    {
        var gl = Gfx.Ctx;
        if (gl == null)
            return;
        Ensure();
        gl.ActiveTexture(TextureUnit.Texture15);   // scratch unit: never disturb the units a draw has bound
        gl.BindTexture(TextureTarget.Texture2D, _tex);
        gl.PixelStore(PixelStoreParameter.UnpackAlignment, 1);
        fixed (byte* p = mask)
            gl.TexSubImage2DStreamed(TextureTarget.Texture2D, 0, x, y, (uint)w, (uint)h, PixelFormat.Red, PixelType.UnsignedByte, p, (long)w * h);   // (no wait: GfxContext)
    }

    public static void Bind(int unit)
    {
        var gl = Gfx.Ctx;
        Ensure();
        Flush();
        gl.ActiveTexture(TextureUnit.Texture0 + unit);
        gl.BindTexture(TextureTarget.Texture2D, _tex);
    }

    private static readonly Action<int, int, int, int, byte[]> _upload = Upload;
    private static readonly Func<Key, bool> _known = k => _map.ContainsKey(k);
    private static readonly Action<Key> _empty = k => _map[k] = new Slot { Empty = true };

    /// <summary>[perf-text] The glyphs reserved since the last flush, filled (waiting for the workers) and uploaded — before anything
    /// samples the atlas.</summary>
    public static void Flush() => GlyphJobs.Flush(_upload, _empty);

    private static uint _gammaTex;

    /// <summary>Chrome's text-contrast tables (coverage by text luminance level) as a 256×4 R8 texture.</summary>
    public static unsafe void BindGamma(int unit)
    {
        var gl = Gfx.Ctx;
        if (_gammaTex == 0)
        {
            var data = new byte[256 * 4];
            for (int l = 0; l < 4; l++)
            {
                var lut = BdvEngine.CanvasRaster.TextGamma.Lut(l);
                for (int i = 0; i < 256; i++)
                    data[l * 256 + i] = lut != null ? lut[i] : (byte)i;
            }
            _gammaTex = gl.GenTexture();
            gl.ActiveTexture(TextureUnit.Texture15);   // scratch unit: never disturb the units a draw has bound
            gl.BindTexture(TextureTarget.Texture2D, _gammaTex);
            gl.PixelStore(PixelStoreParameter.UnpackAlignment, 1);
            fixed (byte* p = data)
                gl.TexImage2D(TextureTarget.Texture2D, 0, InternalFormat.R8, 256, 4, 0, PixelFormat.Red, PixelType.UnsignedByte, p);
            gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Nearest);
            gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Nearest);
            gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
            gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
        }
        gl.ActiveTexture(TextureUnit.Texture0 + unit);
        gl.BindTexture(TextureTarget.Texture2D, _gammaTex);
    }
}

/// <summary>Gradient colour ramps: one 1024-texel row of premultiplied RGBA per distinct stop list (CSS stop fix-up,
/// transition hints, premultiplied interpolation), in a 1024×256 texture (unit 1).</summary>
internal static class GradientLut
{
    public const int W = 1024, Rows = 256;
    public static int Generation;
    private static readonly Dictionary<string, int> _rows = new();
    private static uint _tex;
    private static readonly byte[] _row = new byte[W * 4];

    /// <summary>Row of a resolved stop list: (premultiplied-able colour, position in gradient-line units, hint flag).</summary>
    public static int RowFor(string key, List<(CColor c, float pos, bool hint)> stops, out float t0, out float t1)
    {
        t0 = stops[0].pos;
        t1 = stops[^1].pos;
        if (t1 - t0 < 1e-6f)
            t1 = t0 + 1e-6f;
        if (_rows.TryGetValue(key, out int r))
            return r;
        if (_rows.Count >= Rows)
        {
            _rows.Clear();
            Generation++;
        }
        r = _rows.Count;
        _rows[key] = r;
        Build(stops, t0, t1);
        Upload(r);
        return r;
    }

    private static void Build(List<(CColor c, float pos, bool hint)> stops, float t0, float t1)
    {
        for (int i = 0; i < W; i++)
        {
            // the first texel is the colour BEFORE t0 (what clamping shows left of the line's start): with a hard stop at the
            // start (`yellow 50%, blue 50%` — the range collapses to that point) the colour at t0 itself is the later stop's
            float t = i == 0 ? MathF.BitDecrement(t0) : t0 + (t1 - t0) * i / (W - 1);
            Eval(stops, t, out float r, out float g, out float b, out float a);
            _row[i * 4] = (byte)MathF.Round(r * 255);
            _row[i * 4 + 1] = (byte)MathF.Round(g * 255);
            _row[i * 4 + 2] = (byte)MathF.Round(b * 255);
            _row[i * 4 + 3] = (byte)MathF.Round(a * 255);
        }
    }

    /// <summary>Premultiplied colour at <paramref name="t"/>.</summary>
    private static void Eval(List<(CColor c, float pos, bool hint)> s, float t, out float r, out float g, out float b, out float a)
    {
        // colour stops only, with optional hint between two of them
        int prev = -1;
        for (int i = 0; i < s.Count; i++)
        {
            if (s[i].hint)
                continue;
            if (s[i].pos > t)
                break;
            prev = i;
        }
        if (prev < 0)
        {
            Pm(s[FirstColor(s)].c, out r, out g, out b, out a);
            return;
        }
        int next = -1;
        float hint = float.NaN;
        for (int i = prev + 1; i < s.Count; i++)
        {
            if (s[i].hint)
            {
                hint = s[i].pos;
                continue;
            }
            next = i;
            break;
        }
        if (next < 0)
        {
            Pm(s[prev].c, out r, out g, out b, out a);
            return;
        }
        float p0 = s[prev].pos, p1 = s[next].pos;
        float f = p1 - p0 <= 1e-9f ? 1 : (t - p0) / (p1 - p0);
        if (!float.IsNaN(hint) && p1 > p0)
        {
            float h = (hint - p0) / (p1 - p0);
            if (h <= 0)
                f = 1;
            else if (h >= 1)
                f = 0;
            else
                f = MathF.Pow(f, MathF.Log(0.5f) / MathF.Log(h));
        }
        Pm(s[prev].c, out float r0, out float g0, out float b0, out float a0);
        Pm(s[next].c, out float r1, out float g1, out float b1, out float a1);
        r = r0 + (r1 - r0) * f;
        g = g0 + (g1 - g0) * f;
        b = b0 + (b1 - b0) * f;
        a = a0 + (a1 - a0) * f;
    }

    /// <summary>[mask] Alpha of the gradient at <paramref name="t"/> (stops resolved by Painter.GradientSetup), clamped at the ends.</summary>
    internal static float AlphaAt(List<(CColor c, float pos, bool hint)> s, float t)
    {
        Eval(s, t, out _, out _, out _, out float a);
        return a;
    }

    private static int FirstColor(List<(CColor c, float pos, bool hint)> s)
    {
        for (int i = 0; i < s.Count; i++)
        if (!s[i].hint)
            return i;
        return 0;
    }

    private static void Pm(CColor c, out float r, out float g, out float b, out float a)
    {
        a = c.A;
        r = c.R / 255f * a;
        g = c.G / 255f * a;
        b = c.B / 255f * a;
    }

    private static unsafe void Ensure()
    {
        if (_tex != 0)
            return;
        var gl = Gfx.Ctx;
        _tex = gl.GenTexture();
        gl.ActiveTexture(TextureUnit.Texture15);   // scratch unit: never disturb the units a draw has bound
        gl.BindTexture(TextureTarget.Texture2D, _tex);
        gl.TexImage2D(TextureTarget.Texture2D, 0, InternalFormat.Rgba8, W, Rows, 0, PixelFormat.Rgba, PixelType.UnsignedByte, null);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Nearest);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Nearest);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
    }

    private static unsafe void Upload(int row)
    {
        var gl = Gfx.Ctx;
        if (gl == null)
            return;
        Ensure();
        gl.ActiveTexture(TextureUnit.Texture15);   // scratch unit: never disturb the units a draw has bound
        gl.BindTexture(TextureTarget.Texture2D, _tex);
        gl.PixelStore(PixelStoreParameter.UnpackAlignment, 1);
        fixed (byte* p = _row)
            gl.TexSubImage2D(TextureTarget.Texture2D, 0, 0, row, W, 1, PixelFormat.Rgba, PixelType.UnsignedByte, p);
    }

    public static void Bind(int unit)
    {
        var gl = Gfx.Ctx;
        Ensure();
        gl.ActiveTexture(TextureUnit.Texture0 + unit);
        gl.BindTexture(TextureTarget.Texture2D, _tex);
    }
}
