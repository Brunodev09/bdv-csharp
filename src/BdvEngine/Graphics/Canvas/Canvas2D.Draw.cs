using System.Numerics;
using BdvEngine.CanvasRaster;

namespace BdvEngine;

public sealed partial class Canvas2D
{
    private readonly Stroker _stroker = new();
    private readonly Dasher _dasher = new();
    private readonly PathData _tmpA = new(), _tmpB = new(), _tmpC = new(), _outH = new(), _outline = new();
    private readonly SolidSrcOverBlitter _solid = new();
    private readonly PipelineBlitter _pipe = new(), _pipeImg = new();
    private readonly SolidShader _solidShader = new(0, 0, 0, 0);   // [malleus-perf2] reused by the pipe for solid colours

    /// <summary>Rasterises geometry into a blitter; (ox, oy) is an extra device translation (layers with margins).</summary>
    private delegate void RasterFn(Blitter b, Scan scan, float ox, float oy);

    // ── paint → blitter ─────────────────────────────────────────────────────────

    private SampleFilter CurrentFilter(bool upscale = true) => !_s.Smoothing ? SampleFilter.Nearest
        : _s.SmoothingQuality == "high" && upscale ? SampleFilter.Bicubic : SampleFilter.Bilinear;

    private readonly List<(float t, float r, float g, float b, float a)> _gradStops = new();   // [malleus-perf2]
    private GradientShader? _gradShader;
    private PaintShader MakeShader(CanvasStyle style, float alpha, float ox, float oy)
    {
        var dev = _s.Dev;
        if (ox != 0 || oy != 0)
            dev = new Affine(1, 0, 0, 1, ox, oy).Multiply(dev);
        if (style.Gradient is { } g)
        {
            var inv = dev.Invert();
            // [malleus-perf2] the stop list and the shader are the canvas's own, re-initialised per draw (no garbage per fill)
            var stops = _gradStops;
            stops.Clear();
            for (int i = 0; i < g.Stops.Count; i++)
            {
                var (t, c) = g.Stops[i];
                stops.Add((t, c.R / 255f, c.G / 255f, c.B / 255f, c.A8 / 255f));
            }
            if (stops.Count == 0)
                return new SolidShader(0, 0, 0, 0);
            return (_gradShader ??= new GradientShader(g.Kind, g.X0, g.Y0, g.R0, g.X1, g.Y1, g.R1, g.Angle, stops, inv, alpha, dither: true))
                .Init(g.Kind, g.X0, g.Y0, g.R0, g.X1, g.Y1, g.R1, g.Angle, stops, inv, alpha, dither: true);
        }
        if (style.Pattern is { } p)
        {
            var inv = dev.Multiply(p.Transform).Invert();
            var flt = CurrentFilter();
            bool rx = p.TileX == TileMode.Repeat, ry = p.TileY == TileMode.Repeat;
            if (rx && ry)
            {
                if (flt != SampleFilter.Bicubic)
                    return new LegacyImageShader(p.Premul, p.W, p.H, inv, flt == SampleFilter.Bilinear, true, true, alpha);
                return new ImageShader(p.Premul, p.W, p.H, inv, flt, p.TileX, p.TileY, alpha);
            }
            // no-repeat / repeat-x / repeat-y: Blink pads the non-repeating axes with a transparent pixel and clamps;
            // sampled by the float pipeline, bilinear whenever smoothing is on (also for medium/high)
            var (bpx, bw, bh, bx, by) = p.Bordered();
            var binv = new Affine(1, 0, 0, 1, bx, by).Multiply(inv);
            return new ImageShader(bpx, bw, bh, binv, flt == SampleFilter.Nearest ? SampleFilter.Nearest : SampleFilter.Bilinear,
                                   rx ? TileMode.Repeat : TileMode.Clamp, ry ? TileMode.Repeat : TileMode.Clamp, alpha);
        }
        var col = style.Color;
        return new SolidShader(col.R / 255f, col.G / 255f, col.B / 255f, col.A8 / 255f * alpha);
    }

    /// <summary>A paint given directly as a shader factory (alpha, ox, oy) — drawImage.</summary>
    private sealed class ShaderPaint
    {
        public readonly Func<float, float, float, PaintShader> Make;
        public ShaderPaint(Func<float, float, float, PaintShader> make)
        {
            Make = make;
        }
    }

    /// <summary>Blitter for painting <paramref name="style"/> into <paramref name="target"/> (Skia's blitter choice:
    /// legacy integer src-over for solid colours, float pipeline otherwise).</summary>
    private Blitter MakeBlitter(Surface target, ClipMask? clip, CanvasStyle? style, ShaderPaint? sp, BlendOp op, double globalAlpha, int hairScale256, float ox, float oy)
    {
        if (sp != null)
        {
            // Chrome keeps an image draw's globalAlpha as the paint's 8-bit alpha (round(a·255)/255), then blends in float
            float a = Alpha8(globalAlpha);
            return _pipeImg.Set(target, clip, sp.Make(a, ox, oy), op, GpuBlend && ReferenceEquals(target, _surface));   // [wyrdmark-perf-ui] reused (its row buffer kept)
        }
        style ??= "#000";
        if (style.IsColor)
        {
            var c = style.Color;
            // Chrome's GPU canvas: a translucent colour blended in float (the drawing surface itself, not a shadow / filter layer)
            if (GpuBlend && op == BlendOp.SourceOver && hairScale256 >= 256 && ReferenceEquals(target, _surface) && (c.A8 < 255 || globalAlpha < 1))
                return _solid.SetGpu(target, clip, c.R, c.G, c.B, c.A8 / 255f * (float)globalAlpha);
            int a8 = (int)(c.A8 * globalAlpha + 0.5);
            if (hairScale256 < 256)
                a8 = (a8 * hairScale256) >> 8;
            if (op == BlendOp.SourceOver)
                return _solid.Set(target, clip, c.R, c.G, c.B, a8);
            if (GpuBlend && ReferenceEquals(target, _surface) && hairScale256 >= 256)
                return _pipe.Set(target, clip, _solidShader.Init(c.R / 255f, c.G / 255f, c.B / 255f, c.A8 / 255f * (float)globalAlpha), op, gpuStore: true);
            return _pipe.Set(target, clip, _solidShader.Init(c.R / 255f, c.G / 255f, c.B / 255f, a8 / 255f), op);   // [malleus-perf2] reused
        }
        float alpha = (float)globalAlpha;
        if (hairScale256 < 256)
            alpha = (((int)(globalAlpha * 255 + 0.5) * hairScale256) >> 8) / 255f;
        // [malleus-perf2] the canvas's pipeline blitter (its row buffer kept), as solid colours already used — one draw at a time
        return _pipe.Set(target, clip, MakeShader(style, alpha, ox, oy), op, GpuBlend && ReferenceEquals(target, _surface));
    }

    /// <summary>A global alpha as an 8-bit paint alpha (Skia's SkPaint alpha: round(a·255)), back in 0..1.</summary>
    internal static float Alpha8(double globalAlpha) => (int)(globalAlpha * 255 + 0.5) / 255f;

    private bool ShadowActive => _s.ShadowColor.A8 > 0 && (_s.ShadowBlur > 0 || _s.ShadowOffsetX != 0 || _s.ShadowOffsetY != 0);

    /// <summary>Draw with the current state's compositing (direct, or through layers for shadows / filters /
    /// unbounded composite modes — Chrome's CompositedDraw).</summary>
    private void Draw(RasterFn raster, CanvasStyle style, int hairScale256 = 256) => DrawCore(raster, style, null, hairScale256);
    private void Draw(RasterFn raster, ShaderPaint paint) => DrawCore(raster, null, paint, 256);

    private void DrawCore(RasterFn raster, CanvasStyle? style, ShaderPaint? sp, int hairScale256)
    {
        var st = _s;
        if (_w == 0 || _h == 0)
            return;
        // [perf-canvas] GPU raster: a colour / gradient fill through coverage; anything else draws on the CPU after a sync
        if (_gpu != null && _gpu.Active)
        {
            if (sp == null && GpuCoverage(raster, style, hairScale256))
                return;
            CpuWrite();
        }
        bool shadow = ShadowActive;
        var filters = st.Filters;
        bool unbounded = Blend.IsUnbounded(st.Op);
        if (!shadow && filters == null && !unbounded)
            TouchTracked();
        else
            Touch();
        if (!shadow && filters == null && !unbounded)
        {
            _scan.ClipL = st.ClipL;
            _scan.ClipT = st.ClipT;
            _scan.ClipR = st.ClipR;
            _scan.ClipB = st.ClipB;
            _scan.ForceRle = st.Clip != null && st.ClipAA;
            raster(MakeBlitter(_surface, st.Clip, style, sp, st.Op, st.GlobalAlpha, hairScale256, 0, 0), _scan, 0, 0);
            _scan.ClipL = _scan.ClipT = 0;
            _scan.ClipR = _scan.ClipB = int.MaxValue;
            _scan.ForceRle = false;
            return;
        }
        // a filter (`ctx.filter = 'blur(8px)'`) on a bounded composite op: rasterize into a reused margined scratch layer,
        // then filter and composite only the region the geometry touched (+ the filter's reach). Blur pads with zeros, so
        // the pixels are exactly those of filtering the whole canvas-sized layer — without its cost per draw.
        if (!shadow && filters != null && !unbounded)
        {
            DrawFilteredRegion(raster, style, sp, hairScale256, filters);
            return;
        }
        if (shadow && filters == null && st.Op == BlendOp.SourceOver && FastPaths)
        {
            DrawShadowedRegion(raster, style, sp, hairScale256);
            return;
        }   // [wyrdmark-perf-ui]
        // margin so off-canvas geometry can blur / shift into view
        double reach = 0;
        if (shadow)
            reach = Math.Max(Math.Abs(st.ShadowOffsetX), Math.Abs(st.ShadowOffsetY)) + st.ShadowBlur * 1.5 + 2;
        if (filters != null)
            reach = Math.Max(reach, FilterOp.Reach(filters));
        int m = (int)Math.Min(1024, Math.Ceiling(reach));
        int lw = _w + 2 * m, lh = _h + 2 * m;
        // [wyrdmark-perf-ui] the layer, its scan and the shadow layer are the canvas's own (cleared per use): a destination-in /
        // shadowed draw allocated two canvas-sized surfaces and a scan converter per call
        var layerScan = _layerScan;
        layerScan.Width = lw;
        layerScan.Height = lh;
        layerScan.ClipL = layerScan.ClipT = 0;
        layerScan.ClipR = layerScan.ClipB = int.MaxValue;
        layerScan.ForceRle = false;
        _layerClean = _shadowClean = false;
        var layer = new Surface(Cleared(ref _layerPx, lw * lh * 4), lw, lh);
        raster(MakeBlitter(layer, null, style, sp, BlendOp.SourceOver, st.GlobalAlpha, hairScale256, m, m), layerScan, m, m);
        if (filters != null)
            FilterOp.Apply(filters, layer, this);

        if (shadow)
        {
            var sh = new Surface(Cleared(ref _shadowPx, lw * lh * 4), lw, lh);
            float sx = (float)st.ShadowOffsetX, sy = (float)st.ShadowOffsetY;
            if (filters == null)
                raster(MakeBlitter(sh, null, style, sp, BlendOp.SourceOver, st.GlobalAlpha, hairScale256, m + sx, m + sy), layerScan, m + sx, m + sy);
            else
                ShiftInto(layer, sh, (int)MathF.Round(sx), (int)MathF.Round(sy));
            ApplyShadow(sh, st.ShadowColor, st.ShadowBlur / 2);
            CompositeLayer(sh, m, st.Op, st.Clip, Blend.IsUnbounded(st.Op));
        }
        CompositeLayer(layer, m, st.Op, st.Clip, unbounded);
    }

    /// <summary>[wyrdmark-perf-ui] A shadowed source-over draw over the region it touches: the same two margined layers as the general
    /// path, but the shadow is blurred / coloured over the drawn box grown by the blur's reach, and both layers are composited over
    /// their drawn boxes only. Exact: the blur pads with zeros, so inside the grown box its sums see what the canvas-sized blur saw
    /// and outside it the shadow is 0; source-over at full alpha skips a transparent layer pixel, so the composites outside the boxes
    /// changed nothing. (The general path blurred and composited the whole canvas per shadowed draw — the sailing wind rose's
    /// streamer, six times a frame in a fair wind.)</summary>
    private void DrawShadowedRegion(RasterFn raster, CanvasStyle? style, ShaderPaint? sp, int hairScale256)
    {
        var st = _s;
        double reach = Math.Max(Math.Abs(st.ShadowOffsetX), Math.Abs(st.ShadowOffsetY)) + st.ShadowBlur * 1.5 + 2;
        int m = (int)Math.Min(1024, Math.Ceiling(reach));
        int lw = _w + 2 * m, lh = _h + 2 * m;
        var layerScan = _layerScan;
        layerScan.Width = lw;
        layerScan.Height = lh;
        layerScan.ClipL = layerScan.ClipT = 0;
        layerScan.ClipR = layerScan.ClipB = int.MaxValue;
        layerScan.ForceRle = false;
        // [perf-canvas] the two canvas-sized scratch layers were left all-zero by the previous shadowed draw (only the rows it
        // touched were cleared): no whole-layer memset per draw — a seal's ring text clears 2 × 4 MB per glyph otherwise
        var layer = new Surface(Zeroed(ref _layerPx, lw * lh * 4, ref _layerClean), lw, lh) { DirtyT = lh, DirtyB = 0 };   // (rows the blitter touches get marked)
        raster(MakeBlitter(layer, null, style, sp, BlendOp.SourceOver, st.GlobalAlpha, hairScale256, m, m), layerScan, m, m);
        var sh = new Surface(Zeroed(ref _shadowPx, lw * lh * 4, ref _shadowClean), lw, lh) { DirtyT = lh, DirtyB = 0 };
        float sx = (float)st.ShadowOffsetX, sy = (float)st.ShadowOffsetY;
        raster(MakeBlitter(sh, null, style, sp, BlendOp.SourceOver, st.GlobalAlpha, hairScale256, m + sx, m + sy), layerScan, m + sx, m + sy);
        double sigma = st.ShadowBlur / 2;
        if (AlphaBox(sh, out int ax0, out int ay0, out int ax1, out int ay1))
        {
            int R = Blur.Reach(sigma) + 1;
            int rx0 = Math.Max(0, ax0 - R), ry0 = Math.Max(0, ay0 - R), rx1 = Math.Min(lw, ax1 + R), ry1 = Math.Min(lh, ay1 + R);
            int rw = rx1 - rx0, rh = ry1 - ry0;
            var sub = new Surface(Cleared(ref _shadowSubPx, rw * rh * 4), rw, rh);
            for (int y = 0; y < rh; y++)
                Buffer.BlockCopy(sh.Px, ((ry0 + y) * lw + rx0) * 4, sub.Px, y * rw * 4, rw * 4);
            ApplyShadow(sub, st.ShadowColor, sigma);
            int cx0 = Math.Max(0, rx0 - m), cy0 = Math.Max(0, ry0 - m), cx1 = Math.Min(_w, rx1 - m), cy1 = Math.Min(_h, ry1 - m);
            if (cx1 > cx0 && cy1 > cy0)
                Compositor.CompositeLayer(_surface, sub.Px, rw, m - rx0, m - ry0, BlendOp.SourceOver, 1f, st.Clip, cx0, cy0, cx1, cy1);
        }
        if (AlphaBox(layer, out int bx0, out int by0, out int bx1, out int by1))
        {
            int cx0 = Math.Max(0, bx0 - m), cy0 = Math.Max(0, by0 - m), cx1 = Math.Min(_w, bx1 - m), cy1 = Math.Min(_h, by1 - m);
            if (cx1 > cx0 && cy1 > cy0)
                Compositor.CompositeLayer(_surface, layer.Px, lw, m, m, BlendOp.SourceOver, 1f, st.Clip, cx0, cy0, cx1, cy1);
        }
        if (FastPaths)
        {
            ClearRows(layer);
            ClearRows(sh);
            _layerClean = _shadowClean = true;
        }
    }
    private bool _layerClean, _shadowClean;

    /// <summary>[perf-canvas] Zero the rows a scratch layer's blitters wrote (the rest of it is still zero).</summary>
    private static void ClearRows(Surface s)
    {
        int t = Math.Max(0, s.DirtyT), b = Math.Min(s.H, s.DirtyB);
        if (b > t)
            Array.Clear(s.Px, t * s.W * 4, (b - t) * s.W * 4);
    }

    /// <summary>[perf-canvas] A zeroed scratch of at least <paramref name="n"/> bytes: as it was left (all zero) when
    /// <paramref name="clean"/>, else cleared like <see cref="Cleared"/>.</summary>
    private static byte[] Zeroed(ref byte[]? buf, int n, ref bool clean)
    {
        if (clean && FastPaths && buf != null && buf.Length >= n)
        {
            clean = false;
            return buf;
        }
        clean = false;
        return Cleared(ref buf, n);
    }
    private byte[]? _shadowSubPx;

    /// <summary>The box [x0, x1) × [y0, y1) of a layer's pixels with a non-zero alpha (false: none).</summary>
    private static bool AlphaBox(Surface s, out int x0, out int y0, out int x1, out int y1)
    {
        int w = s.W, h = s.H;
        var px = s.Px;
        x0 = w;
        y0 = h;
        x1 = 0;
        y1 = 0;
        int t = Math.Max(0, Math.Min(s.DirtyT, h)), b = Math.Max(0, Math.Min(s.DirtyB, h));
        if (b <= t)
        {
            t = 0;
            b = h;
        }   // (no row marked: look at all of them)
        for (int y = t; y < b; y++)
        {
            int row = y * w * 4, a = 0;
            while (a < w && px[row + a * 4 + 3] == 0)
                a++;
            if (a == w)
                continue;
            int e = w - 1;
            while (e > a && px[row + e * 4 + 3] == 0)
                e--;
            if (a < x0)
                x0 = a;
            if (e + 1 > x1)
                x1 = e + 1;
            if (y < y0)
                y0 = y;
            y1 = y + 1;
        }
        return x1 > x0 && y1 > y0;
    }

    private readonly Scan _layerScan = new();
    private byte[]? _layerPx, _shadowPx;
    /// <summary>A zeroed buffer of at least <paramref name="n"/> bytes (the canvas's own, grown when needed).</summary>
    private static byte[] Cleared(ref byte[]? buf, int n)
    {
        if (buf == null || buf.Length < n || !FastPaths)
            return buf = new byte[Math.Max(1, n)];
        Array.Clear(buf, 0, n);
        return buf;
    }

    private byte[]? _filterScratch;
    private void DrawFilteredRegion(RasterFn raster, CanvasStyle? style, ShaderPaint? sp, int hairScale256, List<FilterOp> filters)
    {
        var st = _s;
        int m = (int)Math.Min(1024, Math.Ceiling(FilterOp.Reach(filters)));
        int lw = _w + 2 * m, lh = _h + 2 * m;
        int need = lw * lh * 4;
        if (_filterScratch == null || _filterScratch.Length < need)
            _filterScratch = new byte[need];
        var layer = new Surface(_filterScratch, lw, lh) { DirtyT = lh, DirtyB = 0 };
        var layerScan = new Scan { Width = lw, Height = lh };
        raster(MakeBlitter(layer, null, style, sp, BlendOp.SourceOver, st.GlobalAlpha, hairScale256, m, m), layerScan, m, m);
        int ty = Math.Max(0, layer.DirtyT), by = Math.Min(lh, layer.DirtyB);
        var px = layer.Px;
        if (by <= ty)
        {
            ty = 0;
            by = lh;
        }   // no blitter marked its rows: scan everything (an empty draw ends below)
        // horizontal extent of what was drawn
        int x0 = lw, x1 = 0;
        for (int y = ty; y < by; y++)
        {
            int row = y * lw * 4;
            int a = 0;
            while (a < lw && px[row + a * 4 + 3] == 0 && px[row + a * 4] == 0 && px[row + a * 4 + 1] == 0 && px[row + a * 4 + 2] == 0)
                a++;
            if (a == lw)
                continue;
            int b = lw - 1;
            while (b > a && px[row + b * 4 + 3] == 0 && px[row + b * 4] == 0 && px[row + b * 4 + 1] == 0 && px[row + b * 4 + 2] == 0)
                b--;
            if (a < x0)
                x0 = a;
            if (b + 1 > x1)
                x1 = b + 1;
        }
        if (x1 <= x0)
        {
            for (int y = ty; y < by; y++)
                Array.Clear(px, y * lw * 4, lw * 4);
            return;
        }
        // the region the filter can reach: the drawn box + the margin
        int rx0 = Math.Max(0, x0 - m), rx1 = Math.Min(lw, x1 + m), ry0 = Math.Max(0, ty - m), ry1 = Math.Min(lh, by + m);
        int rw = rx1 - rx0, rh = ry1 - ry0;
        var sub = new Surface(rw, rh);
        for (int y = 0; y < rh; y++)
            Buffer.BlockCopy(px, ((ry0 + y) * lw + rx0) * 4, sub.Px, y * rw * 4, rw * 4);
        for (int y = ty; y < by; y++)
            Array.Clear(px, y * lw * 4, lw * 4);   // the scratch layer is transparent again
        FilterOp.Apply(filters, sub, this);
        // canvas rect covered by the region (layer coords − margin)
        int cx0 = Math.Max(0, rx0 - m), cy0 = Math.Max(0, ry0 - m), cx1 = Math.Min(_w, rx1 - m), cy1 = Math.Min(_h, ry1 - m);
        if (cx1 <= cx0 || cy1 <= cy0)
            return;
        Compositor.CompositeLayer(_surface, sub.Px, rw, m - rx0, m - ry0, st.Op, 1f, st.Clip, cx0, cy0, cx1, cy1);
    }

    private static void ShiftInto(Surface src, Surface dst, int dx, int dy)
    {
        int w = src.W, h = src.H;
        for (int y = 0; y < h; y++)
        {
            int sy = y - dy;
            if (sy < 0 || sy >= h)
                continue;
            for (int x = 0; x < w; x++)
            {
                int sx = x - dx;
                if (sx < 0 || sx >= w)
                    continue;
                int d = (y * w + x) * 4, s = (sy * w + sx) * 4;
                dst.Px[d] = src.Px[s];
                dst.Px[d + 1] = src.Px[s + 1];
                dst.Px[d + 2] = src.Px[s + 2];
                dst.Px[d + 3] = src.Px[s + 3];
            }
        }
    }

    /// <summary>Turn a rendered layer into its shadow: alpha → blur(σ) → × shadow colour (premul).</summary>
    [ThreadStatic] private static byte[]? _shadowMask;
    internal static void ApplyShadow(Surface layer, CssColor color, double sigma, bool imageFilter = false)
    {
        int n = layer.W * layer.H;
        // [wyrdmark-perf-ui] the alpha plane is a per-thread scratch (a shadowed draw allocated a canvas-sized array per call)
        var mask = FastPaths && _shadowMask is { } sm && sm.Length >= n ? sm : _shadowMask = new byte[n];
        for (int i = 0; i < n; i++)
            mask[i] = layer.Px[i * 4 + 3];
        // [perf-canvas] filter: drop-shadow() blurs through Skia's blur image filter; shadowBlur through its mask filter
        if (sigma > 0)
        {
            if (imageFilter)
                Blur.BlurImageFilterInPlace(mask, layer.W, layer.H, 1, sigma, sigma);
            else
                Blur.BlurInPlace(mask, layer.W, layer.H, 1, sigma, sigma);
        }
        int ca = color.A8;
        float r = color.R / 255f * ca / 255f, g = color.G / 255f * ca / 255f, b = color.B / 255f * ca / 255f, a = ca / 255f;
        for (int i = 0; i < n; i++)
        {
            float k = mask[i] * (1f / 255f);
            int o = i * 4;
            layer.Px[o] = Blend.ToByte(r * k);
            layer.Px[o + 1] = Blend.ToByte(g * k);
            layer.Px[o + 2] = Blend.ToByte(b * k);
            layer.Px[o + 3] = Blend.ToByte(a * k);
        }
    }

    private void CompositeLayer(Surface layer, int m, BlendOp op, ClipMask? clip, bool unbounded)
    {
        if (m == 0)
        {
            Compositor.CompositeLayer(_surface, layer.Px, op, 1f, clip, 0, 0, _w, _h);
            return;
        }
        // [wyrdmark-perf-ui] read the margined layer in place (the same texels the canvas-sized crop held — no copy per draw)
        Compositor.CompositeLayer(_surface, layer.Px, layer.W, m, m, op, 1f, clip, 0, 0, _w, _h);
    }

    // ── fill / stroke / clip ────────────────────────────────────────────────────

    private static bool EvenOdd(string? fillRule) => fillRule == "evenodd";

    public void fill() => FillDevice(ToDevice(_path), false);
    public void fill(string fillRule) => FillDevice(ToDevice(_path), EvenOdd(fillRule));
    public void fill(CanvasPath path, string fillRule = "nonzero") => FillDevice(ToDevice(path.Data), EvenOdd(fillRule));

    public void stroke() => StrokeUser(_path);
    public void stroke(CanvasPath path) => StrokeUser(path.Data);

    public void clip() => ClipDevice(ToDevice(_path), false);
    public void clip(string fillRule) => ClipDevice(ToDevice(_path), EvenOdd(fillRule));
    public void clip(CanvasPath path, string fillRule = "nonzero") => ClipDevice(ToDevice(path.Data), EvenOdd(fillRule));

    /// <summary>User-space path → device space through the SkCanvas (float) matrix.</summary>
    private PathData ToDevice(PathData user)
    {
        _tmpC.CopyFrom(user);
        _tmpC.Transform(_s.Dev);
        return _tmpC;
    }

    private static PathData Translated(PathData src, PathData dst, float ox, float oy)
    {
        if (ox == 0 && oy == 0)
            return src;
        dst.CopyFrom(src);
        for (int i = 0; i < dst.PtCount; i++)
            dst.Pts[i] += new Vector2(ox, oy);
        return dst;
    }

    /// <summary>True when the current state draws straight into the canvas (no shadow / filter / full-canvas mode).</summary>
    private bool DirectDraw => _w > 0 && _h > 0 && !ShadowActive && _s.Filters == null && !Blend.IsUnbounded(_s.Op);

    private Blitter BeginDirect(CanvasStyle style, int hairScale256 = 256)
    {
        var st = _s;
        TouchTracked();
        _scan.ClipL = st.ClipL;
        _scan.ClipT = st.ClipT;
        _scan.ClipR = st.ClipR;
        _scan.ClipB = st.ClipB;
        _scan.ForceRle = st.Clip != null && st.ClipAA;
        return MakeBlitter(_surface, st.Clip, style, null, st.Op, st.GlobalAlpha, hairScale256, 0, 0);
    }

    private void EndDirect()
    {
        _scan.ClipL = _scan.ClipT = 0;
        _scan.ClipR = _scan.ClipB = int.MaxValue;
        _scan.ForceRle = false;
    }

    private void FillDevice(PathData dev, bool evenOdd)
    {
        if (dev.IsEmpty || !CtmInvertible)
            return;
        if (DirectDraw)
        {
            if (_gpu != null && _gpu.Active)   // [perf-canvas]
            {
                if (GpuCoverage((b0, scan, ox, oy) => scan.FillPath(dev, evenOdd, b0), _s.Fill, 256))
                    return;
                CpuWrite();
            }
            var b = BeginDirect(_s.Fill);
            _scan.FillPath(dev, evenOdd, b);
            EndDirect();
            return;
        }
        var snapshot = dev.Clone();
        var tmp = new PathData();
        Draw((b, scan, ox, oy) => scan.FillPath(Translated(snapshot, tmp, ox, oy), evenOdd, b), _s.Fill);
    }

    /// <summary>Skia's SkDrawTreatAAStrokeAsHairline: device width ≤ 1 px draws an AA hairline with alpha × width.</summary>
    private bool TreatAsHairline(double width, out double coverage)
    {
        var m = _s.Dev;
        static float FastLen(float x, float y)
        {
            x = MathF.Abs(x);
            y = MathF.Abs(y);
            if (x < y)
                (x, y) = (y, x);
            return x + y * 0.5f;
        }
        float w = (float)width;
        float l0 = FastLen((float)m.A * w, (float)m.B * w), l1 = FastLen((float)m.C * w, (float)m.D * w);
        coverage = (l0 + l1) * 0.5f;
        return l0 <= 1 && l1 <= 1;
    }

    private static float ResScale(in Affine m)
    {
        float sx = MathF.Sqrt((float)(m.A * m.A + m.B * m.B)), sy = MathF.Sqrt((float)(m.C * m.C + m.D * m.D));
        float s = MathF.Max(sx, sy);
        return float.IsFinite(s) && s > 0 ? MathF.Min(s, 1e5f) : 1f;
    }

    /// <summary>Device-space stroke outline (or hairline path) of a user-space path: Skia strokes in source space,
    /// then maps by the matrix.</summary>
    private PathData? StrokeOutline(PathData user, out bool hairline, out int hairScale)
    {
        hairline = false;
        hairScale = 256;
        if (user.IsEmpty || !CtmInvertible)
            return null;
        var m = _s.Dev;
        float resScale = ResScale(m);
        PathData src = user;
        if (_s.Dash.Length > 0)
        {
            var iv = new float[_s.Dash.Length];
            bool any = false;
            for (int i = 0; i < iv.Length; i++)
            {
                iv[i] = (float)_s.Dash[i];
                if (iv[i] > 0)
                    any = true;
            }
            if (any)
            {
                _dasher.Dash(user, _tmpB, iv, (float)_s.DashOffset, resScale);
                src = _tmpB;
            }
        }
        if (TreatAsHairline(_s.LineWidth, out double cov))
        {
            hairline = true;
            hairScale = cov >= 1 ? 256 : (int)(cov * 256);
            var outH = _outH;
            outH.CopyFrom(src);
            outH.Transform(m);
            return outH;
        }
        var outline = _outline;
        _stroker.Stroke(src, outline, (float)_s.LineWidth, _s.Cap, _s.Join, (float)_s.MiterLimit, resScale);
        outline.Transform(m);
        return outline;
    }

    private void StrokeUser(PathData user)
    {
        var outline = StrokeOutline(user, out bool hair, out int hairScale);
        if (outline == null || outline.IsEmpty)
            return;
        var cap = _s.Cap;
        if (DirectDraw)
        {
            if (_gpu != null && _gpu.Active)   // [perf-canvas]
            {
                var o0 = outline;
                if (GpuCoverage((b0, scan, ox, oy) => { if (hair) scan.AntiHairPath(o0, cap, b0); else scan.FillPath(o0, false, b0); }, _s.Stroke, hair ? hairScale : 256))
                    return;
                CpuWrite();
            }
            var b = BeginDirect(_s.Stroke, hair ? hairScale : 256);
            if (hair)
                _scan.AntiHairPath(outline, cap, b);
            else
                _scan.FillPath(outline, false, b);
            EndDirect();
            return;
        }
        outline = outline.Clone();
        var tmp = new PathData();
        if (hair)
            Draw((b, scan, ox, oy) => scan.AntiHairPath(Translated(outline, tmp, ox, oy), cap, b), _s.Stroke, hairScale);
        else
            Draw((b, scan, ox, oy) => scan.FillPath(Translated(outline, tmp, ox, oy), false, b), _s.Stroke);
    }

    private void ClipDevice(PathData dev, bool evenOdd)
    {
        if (!CtmInvertible)
            return;
        var st = _s;
        // region = path bounds ∩ canvas ∩ current clip (SkRasterClip::op rasterises within the current clip's bounds)
        var (pl, pt, pr, pb) = dev.Bounds();
        int rl = Math.Max(0, (int)MathF.Floor(pl)), rt = Math.Max(0, (int)MathF.Floor(pt));
        int rr = Math.Min(_w, (int)MathF.Ceiling(pr)), rb = Math.Min(_h, (int)MathF.Ceiling(pb));
        var old = st.Clip;
        if (old != null)
        {
            rl = Math.Max(rl, old.L);
            rt = Math.Max(rt, old.T);
            rr = Math.Min(rr, old.R);
            rb = Math.Min(rb, old.B);
        }
        if (dev.IsEmpty || rr <= rl || rb <= rt || !dev.IsFinite())
        {
            st.Clip = new ClipMask(0, 0, 0, 0, Array.Empty<byte>(), false);
            return;
        }
        int w = rr - rl, h = rb - rt;
        // [wyrdmark-perf-ui] the uncropped mask is the canvas's scratch (cleared), the crop a recycled buffer (RentClip): a clip()
        // allocated both per call — two canvas-sized arrays per minimap sheet clip
        if (!FastPaths)
            _clipScratch = new byte[w * h];
        else if (_clipScratch.Length < w * h)
            _clipScratch = new byte[Math.Max(w * h, _clipScratch.Length * 2)];
        var mask = _clipScratch;
        Array.Clear(mask, 0, w * h);
        var mb = _clipBlitter;
        mb.Mask = mask;
        mb.X0 = rl;
        mb.Y0 = rt;
        mb.W = w;
        mb.H = h;
        _scan.ClipL = old?.L ?? 0;
        _scan.ClipT = old?.T ?? 0;
        _scan.ClipR = old?.R ?? int.MaxValue;
        _scan.ClipB = old?.B ?? int.MaxValue;
        _scan.ForceRle = true;   // SkAAClip::setPath → AntiFillPath(..., forceRLE = true)
        if (dev.IsRect(out float l, out float t, out float r, out float b))
            _scan.AntiFillRect(l, t, r, b, mb);
        else
            _scan.FillPath(dev, evenOdd, mb);
        EndDirect();
        // intersect with the previous clip, find the tight bounds and whether any coverage is partial
        int bl = int.MaxValue, bt = int.MaxValue, br = -1, bb = -1;
        bool aa = false;
        for (int y = 0; y < h; y++)
        {
            int row = y * w;
            for (int x = 0; x < w; x++)
            {
                int v = mask[row + x];
                if (v == 0)
                    continue;
                if (old != null)
                {
                    v = Blend.MulDiv255Round(v, old.Get(rl + x, rt + y));
                    mask[row + x] = (byte)v;
                    if (v == 0)
                        continue;
                }
                if (v != 255)
                    aa = true;
                if (x < bl)
                    bl = x;
                if (x > br)
                    br = x;
                if (y < bt)
                    bt = y;
                if (y > bb)
                    bb = y;
            }
        }
        if (br < 0)
        {
            st.Clip = new ClipMask(0, 0, 0, 0, Array.Empty<byte>(), false);
            RecycleClip(old);
            return;
        }
        int cw = br - bl + 1, ch = bb - bt + 1;
        var crop = RentClip(cw * ch);
        for (int y = 0; y < ch; y++)
            Array.Copy(mask, (bt + y) * w + bl, crop, y * cw, cw);
        st.Clip = new ClipMask(rl + bl, rt + bt, rl + bl + cw, rt + bt + ch, crop, aa);
        RecycleClip(old);
    }

    // ── [wyrdmark-perf-ui] clip mask buffers: a mask no state can reach any more (replaced by a clip(), or dropped by restore())
    // gives its array back; the next clip() takes the smallest one that fits (ClipMask indexes rows by its own width, so a
    // longer array is fine) ──
    private byte[] _clipScratch = Array.Empty<byte>();
    private readonly MaskBlitter _clipBlitter = new();
    private readonly List<byte[]> _clipFree = new();
    private byte[] RentClip(int n)
    {
        if (!FastPaths)
            return new byte[n];
        int best = -1;
        for (int i = 0; i < _clipFree.Count; i++)
            if (_clipFree[i].Length >= n && (best < 0 || _clipFree[i].Length < _clipFree[best].Length))
                best = i;
        if (best < 0)
            return new byte[n];
        var b = _clipFree[best];
        _clipFree.RemoveAt(best);
        return b;
    }
    /// <summary>Give <paramref name="c"/>'s array back unless the current state or a saved one still holds the mask.</summary>
    private void RecycleClip(ClipMask? c)
    {
        if (!FastPaths || c == null || c.A.Length == 0 || ReferenceEquals(_s.Clip, c))
            return;
        foreach (var st in _stack)
        if (ReferenceEquals(st.Clip, c))
            return;
        if (_clipFree.Count >= 8)
            _clipFree.RemoveAt(0);
        _clipFree.Add(c.A);
    }

    // ── rects ───────────────────────────────────────────────────────────────────

    private static bool Finite4(double a, double b, double c, double d) => double.IsFinite(a) && double.IsFinite(b) && double.IsFinite(c) && double.IsFinite(d);

    private void RectRaster(double x, double y, double w, double h, out RasterFn fn)
    {
        var m = _s.Dev;
        if (m.IsScaleTranslate)
        {
            var (x0, y0) = m.Map(x, y);
            var (x1, y1) = m.Map(x + w, y + h);
            float l = (float)Math.Min(x0, x1), t = (float)Math.Min(y0, y1), r = (float)Math.Max(x0, x1), b = (float)Math.Max(y0, y1);
            fn = (bl, scan, ox, oy) => scan.AntiFillRect(l + ox, t + oy, r + ox, b + oy, bl);
            return;
        }
        var p = new PathData();
        PathOps.Rect(p, m, x, y, w, h);
        var tmp = new PathData();
        fn = (bl, scan, ox, oy) => scan.FillPath(Translated(p, tmp, ox, oy), false, bl);
    }

    public void fillRect(double x, double y, double w, double h)
    {
        if (!Finite4(x, y, w, h) || w == 0 || h == 0 || !CtmInvertible)
            return;
        if (_gpu != null && _gpu.Active && GpuFillRect(x, y, w, h))
            return;   // [perf-canvas]
        RectRaster(x, y, w, h, out var fn);
        Draw(fn, _s.Fill);
    }

    public void strokeRect(double x, double y, double w, double h)
    {
        if (!Finite4(x, y, w, h) || !CtmInvertible)
            return;
        var m = _s.Dev;
        if (_s.Dash.Length == 0 && m.IsScaleTranslate && _s.Join == LineJoinKind.Miter && _s.MiterLimit >= Math.Sqrt(2) && w != 0 && h != 0)
        {
            // SkDraw::drawRect kStroke_RectType → SkScan::AntiFrameRect (no hairline special case)
            var (x0, y0) = m.Map(x, y);
            var (x1, y1) = m.Map(x + w, y + h);
            float l = (float)Math.Min(x0, x1), t = (float)Math.Min(y0, y1), r = (float)Math.Max(x0, x1), b = (float)Math.Max(y0, y1);
            float sw = (float)Math.Abs(_s.LineWidth * m.A), shh = (float)Math.Abs(_s.LineWidth * m.D);
            Draw((bl, scan, ox, oy) => scan.AntiFrameRect(l + ox, t + oy, r + ox, b + oy, sw, shh, bl), _s.Stroke);
            return;
        }
        var p = new PathData();
        if ((w != 0) != (h != 0))
        {
            // Blink StrokeRectOnCanvas: a zero-dimension rect strokes as a closed line
            PathOps.MoveTo(p, Affine.Identity, x, y);
            PathOps.LineTo(p, Affine.Identity, x + w, y + h);
            p.Close();
        }
        else
            PathOps.Rect(p, Affine.Identity, x, y, w, h);
        StrokeUser(p);
    }

    public void clearRect(double x, double y, double w, double h)
    {
        if (!Finite4(x, y, w, h) || w == 0 || h == 0 || !CtmInvertible)
            return;
        if (_gpu != null && _gpu.Active)
        {
            if (GpuClearRect(x, y, w, h))
                return;
            CpuWrite();
        }   // [perf-canvas]
        if (ClearWholePixels(x, y, w, h))
            return;   // [wyrdmark-perf-ui]
        RectRaster(x, y, w, h, out var fn);
        TouchTracked();
        fn(_pipe.Set(_surface, _s.Clip, new SolidShader(0, 0, 0, 0), BlendOp.Clear), _scan, 0, 0);
    }

    /// <summary>[wyrdmark-perf-ui] clearRect of a rect on whole device pixels without a clip mask: every covered pixel gets full
    /// coverage, and the Clear blend at full coverage stores 0 — a memset of those rows is the same result (the general path
    /// rasterises the rect and blends every pixel to zero).</summary>
    private bool ClearWholePixels(double x, double y, double w, double h)
    {
        var m = _s.Dev;
        if (_s.Clip != null || !m.IsScaleTranslate || !FastPaths)
            return false;
        var (x0, y0) = m.Map(x, y);
        var (x1, y1) = m.Map(x + w, y + h);
        // the same float rect RectRaster hands AntiFillRect
        float l = (float)Math.Min(x0, x1), t = (float)Math.Min(y0, y1), r = (float)Math.Max(x0, x1), b = (float)Math.Max(y0, y1);
        if (l != MathF.Floor(l) || t != MathF.Floor(t) || r != MathF.Floor(r) || b != MathF.Floor(b))
            return false;
        int L = (int)Math.Max(0, l), T = (int)Math.Max(0, t), R = (int)Math.Min(_w, r), B = (int)Math.Min(_h, b);
        TouchTracked();
        if (R <= L || B <= T)
            return true;
        var px = _surface.Px;
        int W = _surface.W;
        if (L == 0 && R == W)
            Array.Clear(px, T * W * 4, (B - T) * W * 4);
        else
        for (int yy = T; yy < B; yy++)
            Array.Clear(px, (yy * W + L) * 4, (R - L) * 4);
        _surface.MarkRows(T, B);
        return true;
    }
    /// <summary>[wyrdmark-perf-ui] The raster fast paths and buffer reuse of the performance pass (exact clearRect memset, the bicubic
    /// sampler's SIMD loop, pooled clip masks / layers / shadow planes). On by default; off = the general code and a fresh buffer per
    /// call, as before — tools/check_canvas_fast.cs compares the two byte for byte.</summary>
    public static bool FastPaths = true;

    // ── hit testing ─────────────────────────────────────────────────────────────

    public bool isPointInPath(double x, double y, string fillRule = "nonzero") => PointInUser(_path, x, y, EvenOdd(fillRule));
    public bool isPointInPath(CanvasPath path, double x, double y, string fillRule = "nonzero") => PointInUser(path.Data, x, y, EvenOdd(fillRule));
    public bool isPointInStroke(double x, double y) => PointInStroke(_path, x, y);
    public bool isPointInStroke(CanvasPath path, double x, double y) => PointInStroke(path.Data, x, y);

    private bool PointInUser(PathData user, double x, double y, bool evenOdd)
    {
        if (!CtmInvertible)
            return false;
        var (ux, uy) = _s.Ctm.Invert().Map(x, y);
        return PointIn(user, ux, uy, evenOdd);
    }

    private bool PointInStroke(PathData user, double x, double y)
    {
        if (user.IsEmpty || !CtmInvertible)
            return false;
        var (ux, uy) = _s.Ctm.Invert().Map(x, y);
        var o2 = new PathData();
        _stroker.Stroke(user, o2, (float)_s.LineWidth, _s.Cap, _s.Join, (float)_s.MiterLimit, 1);
        return PointIn(o2, ux, uy, false);
    }

    private static bool PointIn(PathData p, double x, double y, bool evenOdd)
    {
        if (p.IsEmpty || !double.IsFinite(x) || !double.IsFinite(y))
            return false;
        int winding = 0;
        var px = new Vector2((float)x, (float)y);
        int pi = 0, wi = 0;
        Vector2 moveTo = default, last = default;
        Span<Vector2> tmp = stackalloc Vector2[257];
        void Edge(Vector2 a, Vector2 b)
        {
            if (a.Y == b.Y)
                return;
            int dir = 1;
            if (a.Y > b.Y)
            {
                (a, b) = (b, a);
                dir = -1;
            }
            if (px.Y < a.Y || px.Y >= b.Y)
                return;
            float xi = a.X + (px.Y - a.Y) * (b.X - a.X) / (b.Y - a.Y);
            if (xi > px.X)
                winding += dir;
            else if (xi == px.X)
                winding += 0;
        }
        void Curve(ReadOnlySpan<Vector2> pts, int n)
        {
            for (int i = 0; i < n; i++)
                Edge(pts[i], pts[i + 1]);
        }
        for (int i = 0; i < p.VerbCount; i++)
        {
            switch (p.Verbs[i])
            {
                case Verb.Move:
                    if (last != moveTo)
                        Edge(last, moveTo);
                    moveTo = last = p.Pts[pi++];
                    break;
                case Verb.Line:
                    Edge(last, p.Pts[pi]);
                    last = p.Pts[pi++];
                    break;
                case Verb.Quad:
                    for (int k = 0; k <= 256; k++)
                        tmp[k] = Geom.EvalQuad(last, p.Pts[pi], p.Pts[pi + 1], k / 256f);
                    Curve(tmp, 256);
                    last = p.Pts[pi + 1];
                    pi += 2;
                    break;
                case Verb.Conic:
                    {
                        float w = p.Weights[wi++];
                        for (int k = 0; k <= 256; k++)
                            tmp[k] = Geom.EvalConic(last, p.Pts[pi], p.Pts[pi + 1], w, k / 256f);
                        Curve(tmp, 256);
                        last = p.Pts[pi + 1];
                        pi += 2;
                        break;
                    }
                case Verb.Cubic:
                    {
                        Span<Vector2> c = stackalloc Vector2[4] { last, p.Pts[pi], p.Pts[pi + 1], p.Pts[pi + 2] };
                        for (int k = 0; k <= 256; k++)
                            tmp[k] = Geom.EvalCubic(c, k / 256f);
                        Curve(tmp, 256);
                        last = p.Pts[pi + 2];
                        pi += 3;
                        break;
                    }
                case Verb.Close:
                    Edge(last, moveTo);
                    last = moveTo;
                    break;
            }
        }
        if (last != moveTo)
            Edge(last, moveTo);
        return evenOdd ? (winding & 1) != 0 : winding != 0;
    }
}
