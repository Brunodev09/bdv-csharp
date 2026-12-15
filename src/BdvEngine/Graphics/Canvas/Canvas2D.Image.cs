using BdvEngine.CanvasRaster;

namespace BdvEngine;

public sealed partial class Canvas2D
{
    // ── image sources ───────────────────────────────────────────────────────────

    /// <summary>Premultiplied pixels of an image source (a copy when the source is this canvas).</summary>
    private (byte[] px, int w, int h) SourcePixels(object image)
    {
        switch (image)
        {
            case Canvas2D c:
                c.CpuRead();   // [perf-canvas] a GPU-mode source: its pixels come back first
                if (ReferenceEquals(c, this))
                    return ((byte[])_surface.Px.Clone(), _w, _h);
                return (c._surface.Px, c._w, c._h);
            case RgbaImage img:
                return (Premultiply(img.Pixels, img.Width, img.Height), img.Width, img.Height);
            case ImageData id:
                return (Premultiply(id.data.Bytes, id.width, id.height), id.width, id.height);
            case ICanvasImageSource source:   // [dom] canvas / image elements, three.js canvas textures
                return source.CurrentPixels() is { } pixels ? SourcePixels(pixels) : (new byte[4], 0, 0);
            default:
                throw new ArgumentException($"drawImage: unsupported image source {image?.GetType().Name ?? "null"} (use Canvas2D, RgbaImage or ImageData)");
        }
    }

    internal static byte[] Premultiply(byte[] rgba, int w, int h)
    {
        int n = w * h;
        var o = new byte[n * 4];
        for (int i = 0; i < n; i++)
        {
            int k = i * 4, a = rgba[k + 3];
            if (a == 255)
            {
                o[k] = rgba[k];
                o[k + 1] = rgba[k + 1];
                o[k + 2] = rgba[k + 2];
                o[k + 3] = 255;
                continue;
            }
            if (a == 0)
                continue;
            o[k] = (byte)Blend.MulDiv255Round(rgba[k], a);
            o[k + 1] = (byte)Blend.MulDiv255Round(rgba[k + 1], a);
            o[k + 2] = (byte)Blend.MulDiv255Round(rgba[k + 2], a);
            o[k + 3] = (byte)a;
        }
        return o;
    }

    /// <summary>Chrome's unpremultiply (getImageData / toDataURL): Skia's raster pipeline in float32,
    /// round_half_even((c/255f) · (1f / (a/255f)) · 255f) — matches Chrome 154 on all 65536 (c, a) pairs (the exact rational
    /// round_half_even(c·255/a) differs by 1 on 454 of them, e.g. c=3, a=10 → 77 in Chrome).</summary>
    internal static byte Unpremul(int c, int a)
    {
        if (a == 255)
            return (byte)c;
        if (a == 0)
            return 0;
        float scale = 1f / (a * (1 / 255f));
        float r = c * (1 / 255f) * scale;
        r = r < 0 ? 0 : r > 1 ? 1 : r;
        return (byte)MathF.Round(r * 255f, MidpointRounding.ToEven);
    }

    // [malleus-perf3] Straight-alpha rows from the premultiplied surface: a pixel at a time as one uint (an opaque pixel is
    // copied whole, a clear one is 0), the colour channels of the others through a 64 KB table of Unpremul itself (filled
    // from it, so every byte is the same) — no float maths per channel. Was a byte-at-a-time loop under a Parallel.For,
    // which on the main thread waited for busy pool threads (the hand bell's band texture: 1.6 s in a frame under load).
    private static byte[]? _unpremulLut;
    private static byte[] UnpremulLut => _unpremulLut ??= BuildUnpremulLut();
    private static byte[] BuildUnpremulLut()
    {
        var t = new byte[65536];
        for (int a = 0; a < 256; a++)
        for (int c = 0; c < 256; c++)
            t[(a << 8) | c] = Unpremul(c, a);
        return t;
    }

    /// <summary>[malleus-perf3] <paramref name="n"/> premultiplied RGBA8 pixels → straight alpha, exactly as per-channel
    /// <see cref="Unpremul"/> (alpha kept; a = 0 → all four bytes 0).</summary>
    internal static void UnpremulRow(ReadOnlySpan<byte> src, Span<byte> dst, int n)
    {
        if (!BitConverter.IsLittleEndian)
        {
            for (int i = 0; i < n * 4; i += 4)
            {
                int a = src[i + 3];
                dst[i + 3] = (byte)a;
                dst[i] = Unpremul(src[i], a);
                dst[i + 1] = Unpremul(src[i + 1], a);
                dst[i + 2] = Unpremul(src[i + 2], a);
            }
            return;
        }
        var s32 = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(src.Slice(0, n * 4));
        var d32 = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(dst.Slice(0, n * 4));
        byte[]? lut = null;
        for (int i = 0; i < s32.Length; i++)
        {
            uint p = s32[i];
            uint a = p >> 24;
            if (a == 255)
            {
                d32[i] = p;
                continue;
            }
            if (a == 0)
            {
                d32[i] = 0;
                continue;
            }
            lut ??= UnpremulLut;
            int row = (int)(a << 8);
            d32[i] = lut[row | (int)(p & 255)] | ((uint)lut[row | (int)((p >> 8) & 255)] << 8) | ((uint)lut[row | (int)((p >> 16) & 255)] << 16) | (a << 24);
        }
    }

    // ── drawImage ───────────────────────────────────────────────────────────────

    /// <summary>JS <c>drawImage(image, dx, dy)</c>. Sources: <see cref="Canvas2D"/>, <see cref="RgbaImage"/>, <see
    /// cref="ImageData"/>, and the web plugin's images (<see cref="ICanvasImageSource"/>).</summary>
    public void drawImage(object image, double dx, double dy)
    {
        var (_, w, h) = Dims(image);
        drawImage(image, 0, 0, w, h, dx, dy, w, h);
    }

    /// <summary>JS <c>drawImage(image, dx, dy, dw, dh)</c>.</summary>
    public void drawImage(object image, double dx, double dy, double dw, double dh)
    {
        var (_, w, h) = Dims(image);
        drawImage(image, 0, 0, w, h, dx, dy, dw, dh);
    }

    private static (object img, int w, int h) Dims(object image) => image switch
    {
        Canvas2D c => (c, c._w, c._h),
        RgbaImage r => (r, r.Width, r.Height),
        ImageData d => (d, d.width, d.height),
        // [dom] elements and three textures (not loaded: 0 × 0)
        ICanvasImageSource source => (source, source.ImageSize.width, source.ImageSize.height),
        _ => throw new ArgumentException($"drawImage: unsupported image source {image?.GetType().Name ?? "null"}"),
    };

    /// <summary>JS <c>drawImage(image, sx, sy, sw, sh, dx, dy, dw, dh)</c>.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    public void drawImage(object image, double sx, double sy, double sw, double sh, double dx, double dy, double dw, double dh)
    {
        if (!(double.IsFinite(sx) && double.IsFinite(sy) && double.IsFinite(sw) && double.IsFinite(sh) &&
              double.IsFinite(dx) && double.IsFinite(dy) && double.IsFinite(dw) && double.IsFinite(dh)))
            return;
        if (!CtmInvertible)
            return;
        var (_, iw, ih) = Dims(image);
        if (iw == 0 || ih == 0)
            return;
        // Chrome: drawing an accelerated canvas into a software one makes it accelerated again
        bool sourceAccelerated = image is Canvas2D { GpuBlend: true }
            || image is ICanvasImageSource { ElementCanvas.GpuBlend: true };
        if (_modeChosen && !GpuBlend && EmulateChromeGpuCanvas && sourceAccelerated)
            GpuBlend = true;
        // normalise negative sizes
        if (sw < 0)
        {
            sx += sw;
            sw = -sw;
        }
        if (sh < 0)
        {
            sy += sh;
            sh = -sh;
        }
        if (dw < 0)
        {
            dx += dw;
            dw = -dw;
        }
        if (dh < 0)
        {
            dy += dh;
            dh = -dh;
        }
        if (sw == 0 || sh == 0 || dw == 0 || dh == 0)
            return;
        // clip source to the image, adjusting the destination proportionally (Blink ClipRectsToImageRect)
        double scaleX = dw / sw, scaleY = dh / sh;
        double csx0 = Math.Max(sx, 0), csy0 = Math.Max(sy, 0), csx1 = Math.Min(sx + sw, iw), csy1 = Math.Min(sy + sh, ih);
        if (csx1 <= csx0 || csy1 <= csy0)
            return;
        dx += (csx0 - sx) * scaleX;
        dy += (csy0 - sy) * scaleY;
        dw = (csx1 - csx0) * scaleX;
        dh = (csy1 - csy0) * scaleY;
        sx = csx0;
        sy = csy0;
        sw = csx1 - csx0;
        sh = csy1 - csy0;

        var m = _s.Dev;
        // image → device: CTM · translate(dx,dy) · scale(dw/sw, dh/sh) · translate(-sx,-sy)
        var imgToUser = new Affine(dw / sw, 0, 0, dh / sh, dx - sx * dw / sw, dy - sy * dh / sh);
        var imgToDev = m.Multiply(imgToUser);
        if (_gpu != null && _gpu.Active)   // [perf-canvas] GPU raster
        {
            bool pipe = _s.Smoothing && _s.SmoothingQuality != "low";
            if (GpuImage(image, sx, sy, sw, sh, dx, dy, dw, dh, imgToDev, (int)Math.Floor(sx), (int)Math.Floor(sy), (int)Math.Ceiling(sx + sw), (int)Math.Ceiling(sy + sh), pipe))
                return;
            CpuWrite();
        }
        // [perf-canvas] the CPU raster in methods of their own: the general path's lambdas allocate their closure at method
        // entry, which every drawImage paid (GPU draws and plain direct draws included)
        if (FastPaths && DirectDraw && DrawImageDirect(image, sx, sy, sw, sh, dx, dy, dw, dh, in m, in imgToDev))
            return;
        DrawImageGeneral(image, sx, sy, sw, sh, dx, dy, dw, dh, m, imgToDev);
    }

    /// <summary>[perf-canvas] drawImage straight into the canvas (no shadow / filter / unbounded mode) at "low" quality or with
    /// smoothing off — no closures, no paths allocated: the shader the general path would make, rasterised the way its
    /// <see cref="Draw"/> does it directly (the same bytes: tools/check_canvas_fast.cs). False = not this case.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private bool DrawImageDirect(object image, double sx, double sy, double sw, double sh, double dx, double dy, double dw, double dh, in Affine m, in Affine imgToDev)
    {
        var st = _s;
        bool pipeline = st.Smoothing && st.SmoothingQuality != "low";
        if (pipeline)
            return false;
        var (px, pw, ph) = SourcePixels(image);
        double devScale = Math.Sqrt(Math.Abs(imgToDev.Det));
        var filter = CurrentFilter(devScale >= 1);
        int bx0 = (int)Math.Floor(sx), by0 = (int)Math.Floor(sy), bx1 = (int)Math.Ceiling(sx + sw), by1 = (int)Math.Ceiling(sy + sh);
        bool sprite = imgToDev.A == 1 && imgToDev.D == 1 && imgToDev.B == 0 && imgToDev.C == 0
            && Math.Abs(imgToDev.E - Math.Round(imgToDev.E)) < 1.0 / 512 && Math.Abs(imgToDev.F - Math.Round(imgToDev.F)) < 1.0 / 512;
        if (sprite && BlitSprite(px, pw, ph, m, dx, dy, dw, dh, imgToDev))
            return true;
        float alpha = Alpha8(st.GlobalAlpha);
        var inv = imgToDev.Invert();
        PaintShader shader = sprite ? new ImageShader(px, pw, ph, inv, SampleFilter.Nearest, TileMode.Clamp, TileMode.Clamp, alpha, bx0, by0, bx1, by1)
            : filter != SampleFilter.Bicubic && !(GpuBlend && filter == SampleFilter.Nearest)
                ? new LegacyImageShader(px, pw, ph, inv, filter == SampleFilter.Bilinear, false, false, alpha, bx0, by0, bx1, by1)
                : new ImageShader(px, pw, ph, inv, filter, TileMode.Clamp, TileMode.Clamp, alpha, bx0, by0, bx1, by1);
        TouchTracked();
        _scan.ClipL = st.ClipL;
        _scan.ClipT = st.ClipT;
        _scan.ClipR = st.ClipR;
        _scan.ClipB = st.ClipB;
        _scan.ForceRle = st.Clip != null && st.ClipAA;
        var bl = _pipeImg.Set(_surface, st.Clip, shader, st.Op, GpuBlend);
        bool aa = !m.IsScaleTranslate || dw * Math.Abs(m.A) < 1 || dh * Math.Abs(m.D) < 1;
        if (!aa)
        {
            var (x0, y0) = m.Map(dx, dy);
            var (x1, y1) = m.Map(dx + dw, dy + dh);
            _scan.FillRectNoAA((float)Math.Min(x0, x1), (float)Math.Min(y0, y1), (float)Math.Max(x0, x1), (float)Math.Max(y0, y1), bl);
        }
        else
        {
            var p = _imgRect;
            p.Reset();
            PathOps.Rect(p, m, dx, dy, dw, dh);
            _scan.FillPath(p, false, bl);
        }
        EndDirect();
        return true;
    }
    private readonly PathData _imgRect = new();

    private void DrawImageGeneral(object image, double sx, double sy, double sw, double sh, double dx, double dy, double dw, double dh, Affine m, Affine imgToDev)
    {
        var (px, pw, ph) = SourcePixels(image);
        double devScale = Math.Sqrt(Math.Abs(imgToDev.Det));
        bool upscale = devScale >= 1;
        var filter = CurrentFilter(upscale);
        // Chrome: "low" (default) samples through the legacy 4-bit bilinear sampler; "medium"/"high" go through the
        // float pipeline — mipmapped (nearest level) when minifying, bicubic (high) when magnifying.
        bool pipeline = _s.Smoothing && _s.SmoothingQuality != "low";
        int bx0 = (int)Math.Floor(sx), by0 = (int)Math.Floor(sy), bx1 = (int)Math.Ceiling(sx + sw), by1 = (int)Math.Ceiling(sy + sh);
        ShaderPaint paint;
        // Chrome / Skia: a shrinking draw in the float pipeline ("medium" / "high") samples TRILINEAR mips
        // (kLinear filter + kLinear mipmaps): levels floor(L) and floor(L)+1 lerped by fract(L), L = max(0, log2(1/scale) − 0.5),
        // scale = the smaller axis scale. (Matches Chrome 154 bit-exact on Delvehold's portrait downscales.)
        float axisX = (float)Math.Sqrt(imgToDev.A * imgToDev.A + imgToDev.B * imgToDev.B);
        float axisY = (float)Math.Sqrt(imgToDev.C * imgToDev.C + imgToDev.D * imgToDev.D);
        float mipScale = Math.Min(axisX, axisY);
        if (pipeline && mipScale < 1f && mipScale > 0)
        {
            float level = Math.Max(-MathF.Log2(mipScale) - 0.5f, 0f);
            int levelNum = (int)MathF.Floor(level);
            float lowerWeight = level - levelNum;
            var (upPx, upW, upH, upMip) = MipLevel(px, pw, ph, levelNum);
            var (loPx, loW, loH, loMip) = lowerWeight > 0 ? MipLevel(upPx, upW, upH, 1) : (upPx, upW, upH, Affine.Identity);
            (int, int, int, int) Bounds(int w, int h)
            {
                if (w == pw && h == ph)
                    return (bx0, by0, bx1, by1);
                double fx = (double)w / pw, fy = (double)h / ph;
                int x0 = (int)Math.Floor(bx0 * fx), y0 = (int)Math.Floor(by0 * fy);
                return (x0, y0, Math.Max(x0 + 1, (int)Math.Ceiling(bx1 * fx)), Math.Max(y0 + 1, (int)Math.Ceiling(by1 * fy)));
            }
            var ub = Bounds(upW, upH);
            var lb = Bounds(loW, loH);
            var upDev = imgToDev.Multiply(new Affine((double)pw / upW, 0, 0, (double)ph / upH, 0, 0));
            var loDev = imgToDev.Multiply(new Affine((double)pw / loW, 0, 0, (double)ph / loH, 0, 0));
            paint = new ShaderPaint((alpha, ox, oy) =>
            {
                var shift = new Affine(1, 0, 0, 1, ox, oy);
                var u = new ImageShader(upPx, upW, upH, (ox == 0 && oy == 0 ? upDev : shift.Multiply(upDev)).Invert(), SampleFilter.Bilinear, TileMode.Clamp, TileMode.Clamp, alpha, ub.Item1, ub.Item2, ub.Item3, ub.Item4);
                if (lowerWeight <= 0)
                    return u;
                var l = new ImageShader(loPx, loW, loH, (ox == 0 && oy == 0 ? loDev : shift.Multiply(loDev)).Invert(), SampleFilter.Bilinear, TileMode.Clamp, TileMode.Clamp, alpha, lb.Item1, lb.Item2, lb.Item3, lb.Item4);
                return new TrilinearShader(u, l, lowerWeight);
            });
        }
        else
        {
            if (pipeline && devScale < 1)
                filter = SampleFilter.Bilinear;
            // Skia draws an unscaled image at an integer offset as a sprite (SkDraw::drawBitmap → SkTreatAsSprite →
            // the raster-pipeline sprite blitter): the paint alpha scales with rounding (div255), not the legacy sampler's
            // truncating SkAlphaMulQ — visible as ±1 on every `globalAlpha` / 'lighter' blit of pixel-art sprites
            bool sprite = imgToDev.A == 1 && imgToDev.D == 1 && imgToDev.B == 0 && imgToDev.C == 0
                && Math.Abs(imgToDev.E - Math.Round(imgToDev.E)) < 1.0 / 512 && Math.Abs(imgToDev.F - Math.Round(imgToDev.F)) < 1.0 / 512;
            if (sprite && BlitSprite(px, pw, ph, m, dx, dy, dw, dh, imgToDev))
                return;
            paint = new ShaderPaint((alpha, ox, oy) =>
            {
                var dev = ox == 0 && oy == 0 ? imgToDev : new Affine(1, 0, 0, 1, ox, oy).Multiply(imgToDev);
                if (sprite)
                    return new ImageShader(px, pw, ph, dev.Invert(), SampleFilter.Nearest, TileMode.Clamp, TileMode.Clamp, alpha, bx0, by0, bx1, by1);
                // Chrome: legacy SkBitmapProcState sampler (4-bit bilinear, 8-bit alpha scaling); its GPU canvas samples a
                // nearest-filtered image exactly and scales by the paint alpha in float
                if (!pipeline && filter != SampleFilter.Bicubic && !(GpuBlend && filter == SampleFilter.Nearest))
                    return new LegacyImageShader(px, pw, ph, dev.Invert(), filter == SampleFilter.Bilinear, false, false, alpha, bx0, by0, bx1, by1);
                return new ImageShader(px, pw, ph, dev.Invert(), filter, TileMode.Clamp, TileMode.Clamp, alpha, bx0, by0, bx1, by1);
            });
        }

        bool aa = !m.IsScaleTranslate || dw * Math.Abs(m.A) < 1 || dh * Math.Abs(m.D) < 1;
        if (!aa)
        {
            var (x0, y0) = m.Map(dx, dy);
            var (x1, y1) = m.Map(dx + dw, dy + dh);
            float l = (float)Math.Min(x0, x1), t = (float)Math.Min(y0, y1), r = (float)Math.Max(x0, x1), b = (float)Math.Max(y0, y1);
            Draw((bl, scan, ox, oy) => scan.FillRectNoAA(l + ox, t + oy, r + ox, b + oy, bl), paint);
        }
        else
        {
            var p = new PathData();
            PathOps.Rect(p, m, dx, dy, dw, dh);
            var tmp = new PathData();
            Draw((bl, scan, ox, oy) => scan.FillPath(Translated(p, tmp, ox, oy), false, bl), paint);
        }
    }

    /// <summary>The sprite draw (an unscaled image at a whole-pixel offset, see drawImage) without the general raster path:
    /// the same per-pixel arithmetic as the float pipeline (ImageShader nearest → Blend.Apply → ToByte), source-over at
    /// full alpha in exact integer form (s + round(d · (255 − sa) / 255)). Only plain draws: no clip mask, shadow, filter
    /// or unbounded composite op, and a destination rect on whole pixels. False = take the general path.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private bool BlitSprite(byte[] src, int pw, int ph, in Affine m, double dx, double dy, double dw, double dh, in Affine imgToDev)
    {
        var st = _s;
        if (st.Clip != null || ShadowActive || st.Filters != null || !(st.Op is BlendOp.SourceOver or BlendOp.Lighter) || !m.IsScaleTranslate)
            return false;
        if (DisableSpriteFastPath)
            return false;
        var (x0d, y0d) = m.Map(dx, dy);
        var (x1d, y1d) = m.Map(dx + dw, dy + dh);
        double l = Math.Min(x0d, x1d), t = Math.Min(y0d, y1d), r = Math.Max(x0d, x1d), b = Math.Max(y0d, y1d);
        // FillRectNoAA covers the pixels whose centres lie inside [l, r) × [t, b): on whole pixels that is l..r-1
        int L = (int)Math.Round(l), T = (int)Math.Round(t), R = (int)Math.Round(r), B = (int)Math.Round(b);
        if (Math.Abs(l - L) > 1e-6 || Math.Abs(t - T) > 1e-6 || Math.Abs(r - R) > 1e-6 || Math.Abs(b - B) > 1e-6)
            return false;
        int tx = (int)Math.Round(imgToDev.E), ty = (int)Math.Round(imgToDev.F);
        L = Math.Max(L, Math.Max(0, st.ClipL));
        T = Math.Max(T, Math.Max(0, st.ClipT));
        R = Math.Min(R, Math.Min(_w, st.ClipR));
        B = Math.Min(B, Math.Min(_h, st.ClipB));
        // texels outside the image clamp in the shader; the clipped rect never reaches them, but stay safe
        L = Math.Max(L, tx);
        T = Math.Max(T, ty);
        R = Math.Min(R, tx + pw);
        B = Math.Min(B, ty + ph);
        TouchTracked();
        if (R <= L || B <= T)
            return true;
        var dst = _surface;
        var px = dst.Px;
        int W = dst.W;
        float alpha = Alpha8(st.GlobalAlpha);
        var op = st.Op;
        var tf = Blend.ByteToFloat;
        bool plain = op == BlendOp.SourceOver && alpha >= 1f;
        for (int y = T; y < B; y++)
        {
            dst.MarkRow(y);
            int si = ((y - ty) * pw + (L - tx)) * 4, di = (y * W + L) * 4;
            if (plain)
            {
                // runs of opaque texels are copied as they are, transparent ones skipped (bytes = the blend's result)
                var sw = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(src.AsSpan(si, (R - L) * 4));
                var dws = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(px.AsSpan(di, (R - L) * 4));
                int n = sw.Length, k = 0;
                while (k < n)
                {
                    uint sv = sw[k], sa8 = sv >> 24;
                    if (sa8 == 255)
                    {
                        int k0 = k;
                        do
                            k++;
                        while (k < n && sw[k] >> 24 == 255);
                        sw[k0..k].CopyTo(dws[k0..k]);
                        continue;
                    }
                    if (sa8 != 0)
                    {
                        int inv = 255 - (int)sa8, o = di + k * 4;
                        px[o] = (byte)((sv & 0xFF) + (px[o] * inv + 127) / 255);
                        px[o + 1] = (byte)((sv >> 8 & 0xFF) + (px[o + 1] * inv + 127) / 255);
                        px[o + 2] = (byte)((sv >> 16 & 0xFF) + (px[o + 2] * inv + 127) / 255);
                        px[o + 3] = (byte)(sa8 + (px[o + 3] * inv + 127) / 255);
                    }
                    k++;
                }
                continue;
            }
            for (int x = L; x < R; x++, si += 4, di += 4)
            {
                int sa = src[si + 3];
                if (plain)
                {
                    if (sa == 255)
                    {
                        px[di] = src[si];
                        px[di + 1] = src[si + 1];
                        px[di + 2] = src[si + 2];
                        px[di + 3] = 255;
                        continue;
                    }
                    if (sa == 0)
                        continue;
                    int k = 255 - sa;
                    px[di] = (byte)(src[si] + (px[di] * k + 127) / 255);
                    px[di + 1] = (byte)(src[si + 1] + (px[di + 1] * k + 127) / 255);
                    px[di + 2] = (byte)(src[si + 2] + (px[di + 2] * k + 127) / 255);
                    px[di + 3] = (byte)(sa + (px[di + 3] * k + 127) / 255);
                    continue;
                }
                float cr = tf[src[si]] * alpha, cg = tf[src[si + 1]] * alpha, cb = tf[src[si + 2]] * alpha, ca = tf[sa] * alpha;
                Blend.Apply(op, ref cr, ref cg, ref cb, ref ca, tf[px[di]], tf[px[di + 1]], tf[px[di + 2]], tf[px[di + 3]]);
                px[di] = Blend.ToByte(cr);
                px[di + 1] = Blend.ToByte(cg);
                px[di + 2] = Blend.ToByte(cb);
                px[di + 3] = Blend.ToByte(ca);
            }
        }
        return true;
    }
    /// <summary>BDV_CANVAS_NO_SPRITE_FAST=1: sprite draws through the general raster path (A/B checks).</summary>
    private static readonly bool DisableSpriteFastPath = Environment.GetEnvironmentVariable("BDV_CANVAS_NO_SPRITE_FAST") == "1";

    private static (byte[] px, int w, int h, Affine toMip) MipLevel(byte[] px, int w, int h, int level)
    {
        int levels = 0;
        while (levels < level && (w > 1 || h > 1))
        {
            levels++;
            (px, w, h) = HalfSize(px, w, h);
        }
        double f = 1.0 / (1 << levels);
        return (px, w, h, new Affine(f, 0, 0, f, 0, 0));
    }

    /// <summary>One SkMipmap level down: floor-halved size; per axis a 2-tap box (even), 1-2-1 (odd) or 1 tap (size 1), summed in
    /// integers and truncated (SkMipmap downsample_{1,2,3}_{1,2,3} for RGBA8888).</summary>
    private static (byte[] px, int w, int h) HalfSize(byte[] px, int w, int h)
    {
        int nw = Math.Max(1, w / 2), nh = Math.Max(1, h / 2);
        int tx = w == 1 ? 1 : (w & 1) == 1 ? 3 : 2, ty = h == 1 ? 1 : (h & 1) == 1 ? 3 : 2;
        int shift = (tx == 1 ? 0 : tx == 2 ? 1 : 2) + (ty == 1 ? 0 : ty == 2 ? 1 : 2);
        Span<int> wx = stackalloc int[3], wy = stackalloc int[3];
        static void W(int taps, Span<int> wt)
        {
            if (taps == 1)
            {
                wt[0] = 1;
            }
            else if (taps == 2)
            {
                wt[0] = 1;
                wt[1] = 1;
            }
            else
            {
                wt[0] = 1;
                wt[1] = 2;
                wt[2] = 1;
            }
        }
        W(tx, wx);
        W(ty, wy);
        var o = new byte[nw * nh * 4];
        for (int y = 0; y < nh; y++)
            for (int x = 0; x < nw; x++)
                for (int c = 0; c < 4; c++)
                {
                    int sum = 0;
                    for (int j = 0; j < ty; j++)
                    {
                        int sy = Math.Min(h - 1, (h == 1 ? 0 : y * 2) + j);
                        for (int i = 0; i < tx; i++)
                        {
                            int sx = Math.Min(w - 1, (w == 1 ? 0 : x * 2) + i);
                            sum += px[(sy * w + sx) * 4 + c] * wx[i] * wy[j];
                        }
                    }
                    o[(y * nw + x) * 4 + c] = (byte)(sum >> shift);
                }
        return (o, nw, nh);
    }

    // ── patterns ────────────────────────────────────────────────────────────────

    /// <summary>JS <c>createPattern(image, repetition)</c>: "repeat" (or "" / null), "repeat-x", "repeat-y", "no-repeat".</summary>
    public CanvasPattern createPattern(object image, string? repetition = "repeat")
    {
        var (px, w, h) = SourcePixels(image);
        if (ReferenceEquals(px, (image as Canvas2D)?._surface.Px))
            px = (byte[])px.Clone();
        var (tx, ty) = (repetition ?? "repeat") switch
        {
            "repeat" or "" => (TileMode.Repeat, TileMode.Repeat),
            "repeat-x" => (TileMode.Repeat, TileMode.Decal),
            "repeat-y" => (TileMode.Decal, TileMode.Repeat),
            "no-repeat" => (TileMode.Decal, TileMode.Decal),
            _ => throw new FormatException($"SyntaxError: The provided type ('{repetition}') is not one of 'repeat', 'no-repeat', 'repeat-x', or 'repeat-y'."),
        };
        return new CanvasPattern(px, w, h, tx, ty);
    }

    public CanvasGradient createLinearGradient(double x0, double y0, double x1, double y1)
        => new(GradientKind.Linear, x0, y0, 0, x1, y1, 0, 0);

    public CanvasGradient createRadialGradient(double x0, double y0, double r0, double x1, double y1, double r1)
    {
        if (r0 < 0 || r1 < 0)
            throw new ArgumentOutOfRangeException(nameof(r0), "IndexSizeError: The radius provided is negative.");
        return new(GradientKind.Radial, x0, y0, r0, x1, y1, r1, 0);
    }

    public CanvasGradient createConicGradient(double startAngle, double x, double y)
        => new(GradientKind.Conic, x, y, 0, 0, 0, 0, startAngle);

    // ── ImageData ───────────────────────────────────────────────────────────────

    public ImageData createImageData(int sw, int sh) => new(Math.Abs(sw), Math.Abs(sh));
    public ImageData createImageData(ImageData imagedata) => new(imagedata.width, imagedata.height);

    /// <summary>JS <c>getImageData</c>: straight-alpha copy; outside the canvas reads transparent black.</summary>
    public ImageData getImageData(int sx, int sy, int sw, int sh)
    {
        if (sw == 0 || sh == 0)
            throw new ArgumentOutOfRangeException(nameof(sw), "IndexSizeError: The source width/height is 0.");
        NoteReadback();
        CpuRead();   // [perf-canvas]
        if (sw < 0)
        {
            sx += sw;
            sw = -sw;
        }
        if (sh < 0)
        {
            sy += sh;
            sh = -sh;
        }
        var id = new ImageData(sw, sh);
        var d = id.data.Bytes;
        var px = _surface.Px;
        // [malleus-perf3] the inside of the canvas row by row (UnpremulRow: the same bytes; outside stays 0)
        int x0 = Math.Max(0, -sx), x1 = Math.Min(sw, _w - sx);
        for (int y = 0; y < sh && x1 > x0; y++)
        {
            int cy = sy + y;
            if (cy < 0 || cy >= _h)
                continue;
            int s = (cy * _w + sx + x0) * 4, o = (y * sw + x0) * 4, n = x1 - x0;
            UnpremulRow(px.AsSpan(s, n * 4), d.AsSpan(o, n * 4), n);
        }
        return id;
    }

    public ImageData getImageData(double sx, double sy, double sw, double sh) => getImageData((int)sx, (int)sy, (int)sw, (int)sh);

    /// <summary>JS <c>putImageData</c>: writes pixels directly (no transform, alpha, compositing or clip).</summary>
    public void putImageData(ImageData imagedata, int dx, int dy) => putImageData(imagedata, dx, dy, 0, 0, imagedata.width, imagedata.height);

    public void putImageData(ImageData imagedata, int dx, int dy, int dirtyX, int dirtyY, int dirtyWidth, int dirtyHeight)
    {
        if (dirtyWidth < 0)
        {
            dirtyX += dirtyWidth;
            dirtyWidth = -dirtyWidth;
        }
        if (dirtyHeight < 0)
        {
            dirtyY += dirtyHeight;
            dirtyHeight = -dirtyHeight;
        }
        if (dirtyX < 0)
        {
            dirtyWidth += dirtyX;
            dirtyX = 0;
        }
        if (dirtyY < 0)
        {
            dirtyHeight += dirtyY;
            dirtyY = 0;
        }
        if (dirtyX + dirtyWidth > imagedata.width)
            dirtyWidth = imagedata.width - dirtyX;
        if (dirtyY + dirtyHeight > imagedata.height)
            dirtyHeight = imagedata.height - dirtyY;
        if (dirtyWidth <= 0 || dirtyHeight <= 0)
            return;
        CpuWrite();   // [perf-canvas]
        var src = imagedata.data.Bytes;
        var px = _surface.Px;
        int iw = imagedata.width;
        int y0 = Math.Max(dirtyY, -dy), y1 = Math.Min(dirtyY + dirtyHeight, _h - dy);
        int x0 = Math.Max(dirtyX, -dx), x1 = Math.Min(dirtyX + dirtyWidth, _w - dx);
        if (x0 >= x1 || y0 >= y1)
            return;
        TouchTracked();
        _surface.MarkRows(y0 + dy, y1 + dy);
        Parallel.For(y0, y1, new ParallelOptions { MaxDegreeOfParallelism = (y1 - y0) * (x1 - x0) > 65536 ? -1 : 1 }, y =>
        {
            for (int x = x0; x < x1; x++)
            {
                int s = (y * iw + x) * 4, o = ((y + dy) * _w + (x + dx)) * 4;
                int a = src[s + 3];
                if (a == 255)
                {
                    px[o] = src[s];
                    px[o + 1] = src[s + 1];
                    px[o + 2] = src[s + 2];
                    px[o + 3] = 255;
                }
                else if (a == 0)
                {
                    px[o] = px[o + 1] = px[o + 2] = px[o + 3] = 0;
                }
                else
                {
                    px[o] = (byte)Blend.MulDiv255Round(src[s], a);
                    px[o + 1] = (byte)Blend.MulDiv255Round(src[s + 1], a);
                    px[o + 2] = (byte)Blend.MulDiv255Round(src[s + 2], a);
                    px[o + 3] = (byte)a;
                }
            }
        });
    }

    public void putImageData(ImageData imagedata, double dx, double dy) => putImageData(imagedata, (int)dx, (int)dy);
}
