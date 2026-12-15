using System.Globalization;

namespace BdvEngine.Dom.Paint;

/// <summary>
/// SVG <c>&lt;filter&gt;</c> effects on SVG content for <see cref="SvgRaster"/> (an element with <c>filter="url(#id)"</c>): the
/// filter region (objectBoundingBox / userSpaceOnUse) is evaluated at device resolution in <c>color-interpolation-filters</c>
/// space (linearRGB by default, like Chrome) and composited as one image. Every Filter Effects 1 primitive, with the
/// semantics of the GPU executor for HTML elements ([dom-filter] <see cref="FilterExec"/>, compared with Chrome): primitive
/// subregions with Blink's defaults (not clipped to the filter region; the result is), primitiveUnits objectBoundingBox,
/// feTurbulence at the pixel centres, feDisplacementMap with the map unpremultiplied and a nearest read of the image, feImage
/// with Skia's high-quality sampling (Mitchell cubic when magnified), feComponentTransfer through Blink's 8-bit tables,
/// lighting with the spec's edge kernels and a surface depth that scales with the transform, Gaussian blurs (decal edges).
/// SVG content is rasterised on the CPU (into the canvas the &lt;svg&gt; image is uploaded from), so its filters run here.
/// </summary>
internal static class SvgFilter
{
    private static readonly HashSet<string> Supported = new(StringComparer.Ordinal)
    {
        "feTurbulence", "feColorMatrix", "feComponentTransfer", "feFlood", "feOffset", "feGaussianBlur", "feDropShadow",
        "feMerge", "feComposite", "feBlend", "feDisplacementMap", "feImage", "feTile", "feMorphology", "feConvolveMatrix",
        "feDiffuseLighting", "feSpecularLighting",
    };

    /// <summary>An RGBA image, premultiplied, in the filter's working colour space, over the filter region's pixels; its
    /// subregion (x0 y0 x1 y1 in image px) bounds where it may be non-transparent.</summary>
    private sealed class Img
    {
        public readonly int W, H;
        public readonly float[] P;
        public float R0, R1, R2, R3;
        public Img(int w, int h)
        {
            W = w;
            H = h;
            P = new float[w * h * 4];
            R0 = 0;
            R1 = 0;
            R2 = w;
            R3 = h;
        }
    }

    /// <summary>Draw <paramref name="n"/> through <paramref name="filter"/> into <paramref name="c"/>; false when the filter
    /// cannot be applied (the caller then draws the element unfiltered).</summary>
    public static bool Apply(SvgNode n, SvgNode filter, Canvas2D c, Action<Canvas2D> drawSource) => Apply(n, filter, c, drawSource, null);

    // [perf-dom] filter results kept per element node (snapshots reuse unchanged elements' nodes): reused while the node,
    // the filter node, the transform, the target canvas size, the viewport, the inherited paint state and the document's
    // referenceable nodes are what they were
    private sealed class Kept
    {
        public SvgNode? Filter; public Css.Affine2 M; public int CW, CH; public float VW, VH; public string? Key; public object? Ids; public double Time; public Canvas2D? Out; public int X, Y;
    }
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<SvgNode, Kept> _kept = new();
    /// <summary>Env BDV_DOM_SVGFILTER_NOCACHE=1: every SVG-content filter runs again (A/B).</summary>
    private static readonly bool _noKeep = Environment.GetEnvironmentVariable("BDV_DOM_SVGFILTER_NOCACHE") == "1";

    /// <summary>[perf-dom] The filter region of <paramref name="n"/> in its user space (null: nothing is rendered), or the
    /// geometry flag <c>unfiltered</c> when the filter has no primitive (the element is drawn as is).</summary>
    internal static (float x, float y, float w, float h)? Region(SvgNode n, SvgNode filter, out bool unfiltered)
    {
        unfiltered = true;
        foreach (var k in filter.Kids)
        if (Supported.Contains(k.Tag))
        {
            unfiltered = false;
            break;
        }
        if (unfiltered)
            return null;
        var bb = SvgRaster.LocalBoxOf(n);
        bool obb = (filter.Get("filterUnits") ?? "objectBoundingBox") != "userSpaceOnUse";
        bool pobb = filter.Get("primitiveUnits") == "objectBoundingBox";
        var (vw, vh) = SvgRaster.Viewport;
        float bx = 0, by = 0, bw = 0, bh = 0;
        if (bb is { } b0)
            (bx, by, bw, bh) = (b0.x0, b0.y0, b0.x1 - b0.x0, b0.y1 - b0.y0);
        if ((obb || pobb) && (bw <= 0 || bh <= 0))
            return null;
        float L(string? v, float def, float origin, float size, bool pos, bool fracUnits)
        {
            if (string.IsNullOrWhiteSpace(v))
                return (pos ? origin : 0) + def * size;
            v = v.Trim();
            bool pct = v.EndsWith('%');
            float f = pct ? SvgRaster.Num(v[..^1], 0) / 100 : SvgRaster.Num(v, 0);
            if (pct || fracUnits)
                return (pos ? origin : 0) + f * size;
            return f;
        }
        float fx = obb ? L(filter.Get("x"), -0.1f, bx, bw, true, true) : L(filter.Get("x"), -0.1f, 0, vw, true, false);
        float fy = obb ? L(filter.Get("y"), -0.1f, by, bh, true, true) : L(filter.Get("y"), -0.1f, 0, vh, true, false);
        float fw = obb ? L(filter.Get("width"), 1.2f, bx, bw, false, true) : L(filter.Get("width"), 1.2f, 0, vw, false, false);
        float fh = obb ? L(filter.Get("height"), 1.2f, by, bh, false, true) : L(filter.Get("height"), 1.2f, 0, vh, false, false);
        if (fw <= 0 || fh <= 0)
            return null;
        return (fx, fy, fw, fh);
    }

    /// <summary>Apply with a key of the paint state <paramref name="drawSource"/> inherits (<paramref name="stateKey"/>: the
    /// result may be kept and reused; null: never kept).</summary>
    public static bool Apply(SvgNode n, SvgNode filter, Canvas2D c, Action<Canvas2D> drawSource, string? stateKey)
    {
        var prims = new List<SvgNode>();
        foreach (var k in filter.Kids)
        if (Supported.Contains(k.Tag))
            prims.Add(k);
        if (prims.Count == 0)
            return false;   // (no primitives: Chrome draws the element as is)
        bool keep = stateKey != null && !_noKeep;
        if (keep)
        foreach (var p0 in prims)
        if (p0.Tag == "feImage")
        {
            keep = false;
            break;
        }   // (an image may still be loading)
        Kept? kept = null;
        if (keep)
        {
            var t0 = c.getTransform();
            var m0 = new Css.Affine2((float)t0.a, (float)t0.b, (float)t0.c, (float)t0.d, (float)t0.e, (float)t0.f);
            var (kvw, kvh) = SvgRaster.Viewport;
            kept = _kept.GetOrCreateValue(n);
            if (kept.Out != null && ReferenceEquals(kept.Filter, filter) && kept.CW == c.width && kept.CH == c.height && kept.VW == kvw && kept.VH == kvh
                && kept.Key == stateKey && ReferenceEquals(kept.Ids, SvgRaster.IdsIdentity) && kept.Time == SvgSmil.Time
                && kept.M.A == m0.A && kept.M.B == m0.B && kept.M.C == m0.C && kept.M.D == m0.D && kept.M.E == m0.E && kept.M.F == m0.F)
            {
                Prof.Count("svg.filterReused");
                c.save();
                c.setTransform(1, 0, 0, 1, 0, 0);
                c.drawImage(kept.Out, kept.X, kept.Y);
                c.restore();
                return true;
            }
            kept.Out = null;
            kept.Filter = filter;
            kept.M = m0;
            kept.CW = c.width;
            kept.CH = c.height;
            kept.VW = kvw;
            kept.VH = kvh;
            kept.Key = stateKey;
            kept.Ids = SvgRaster.IdsIdentity;
            kept.Time = SvgSmil.Time;
        }
        Prof.Count("svg.filterRuns");

        // the reference box and the filter region in user space
        var bb = SvgRaster.LocalBoxOf(n);
        bool obb = (filter.Get("filterUnits") ?? "objectBoundingBox") != "userSpaceOnUse";
        bool pobb = filter.Get("primitiveUnits") == "objectBoundingBox";
        var (vw, vh) = SvgRaster.Viewport;
        float bx = 0, by = 0, bw = 0, bh = 0;
        if (bb is { } b0)
            (bx, by, bw, bh) = (b0.x0, b0.y0, b0.x1 - b0.x0, b0.y1 - b0.y0);
        if ((obb || pobb) && (bw <= 0 || bh <= 0))
            return true;   // nothing rendered (spec)
        float L(string? v, float def, float origin, float size, bool pos, bool fracUnits)
        {
            if (string.IsNullOrWhiteSpace(v))
                return (pos ? origin : 0) + def * size;
            v = v.Trim();
            bool pct = v.EndsWith('%');
            float f = pct ? SvgRaster.Num(v[..^1], 0) / 100 : SvgRaster.Num(v, 0);
            if (pct || fracUnits)
                return (pos ? origin : 0) + f * size;
            return f;
        }
        float fx = obb ? L(filter.Get("x"), -0.1f, bx, bw, true, true) : L(filter.Get("x"), -0.1f, 0, vw, true, false);
        float fy = obb ? L(filter.Get("y"), -0.1f, by, bh, true, true) : L(filter.Get("y"), -0.1f, 0, vh, true, false);
        float fw = obb ? L(filter.Get("width"), 1.2f, bx, bw, false, true) : L(filter.Get("width"), 1.2f, 0, vw, false, false);
        float fh = obb ? L(filter.Get("height"), 1.2f, by, bh, false, true) : L(filter.Get("height"), 1.2f, 0, vh, false, false);
        if (fw <= 0 || fh <= 0)
            return true;

        var t = c.getTransform();
        var m = new Css.Affine2((float)t.a, (float)t.b, (float)t.c, (float)t.d, (float)t.e, (float)t.f);
        var (dx0, dy0, dx1, dy1) = m.MapRect(fx, fy, fw, fh);
        int ix0 = Math.Max(0, (int)MathF.Floor(dx0 + 1e-3f)), iy0 = Math.Max(0, (int)MathF.Floor(dy0 + 1e-3f));
        int ix1 = Math.Min(c.width, (int)MathF.Ceiling(dx1 - 1e-3f)), iy1 = Math.Min(c.height, (int)MathF.Ceiling(dy1 - 1e-3f));
        if (ix1 <= ix0 || iy1 <= iy0)
            return true;
        int W = ix1 - ix0, H = iy1 - iy0;
        if ((long)W * H > 16_000_000)
        {
            Console.Error.WriteLine($"[svg] filter: a {W}×{H} px filter region (element drawn unfiltered)");
            return false;
        }
        float sx = m.ScaleX, sy = m.ScaleY, sd = MathF.Sqrt(MathF.Abs(m.Det));
        bool linear = (filter.Get("color-interpolation-filters") ?? "linearRGB") != "sRGB";
        // the filter region in image px (the subregions default to it)
        float FR0 = dx0 - ix0, FR1 = dy0 - iy0, FR2 = dx1 - ix0, FR3 = dy1 - iy0;
        float LenX(float v) => pobb ? v * bw * sx : v * sx;
        float LenY(float v) => pobb ? v * bh * sy : v * sy;

        Img? source = null, sourceAlpha = null, last = null;
        var results = new Dictionary<string, Img>(StringComparer.Ordinal);
        Img Source()
        {
            if (source != null)
                return source;
            var off = new Canvas2D(W, H);
            off.setTransform(m.A, m.B, m.C, m.D, m.E - ix0, m.F - iy0);
            drawSource(off);
            source = FromCanvas(off, W, H, linear);
            source.R0 = MathF.Max(0, FR0);
            source.R1 = MathF.Max(0, FR1);
            source.R2 = MathF.Min(W, FR2);
            source.R3 = MathF.Min(H, FR3);
            return source;
        }
        Img In(string? name)
        {
            switch (name)
            {
                case "SourceGraphic":
                    return Source();
                case "SourceAlpha":
                    if (sourceAlpha == null)
                    {
                        var s = Source();
                        sourceAlpha = new Img(W, H) { R0 = s.R0, R1 = s.R1, R2 = s.R2, R3 = s.R3 };
                        for (int i = 3; i < s.P.Length; i += 4)
                            sourceAlpha.P[i] = s.P[i];
                    }
                    return sourceAlpha;
                default:
                    if (name != null && results.TryGetValue(name, out var r))
                        return r;
                    return last ?? Source();
            }
        }
        // a standard input: SourceGraphic / SourceAlpha, or an implicit input that resolves to the source
        bool StdInput(string? name) => name is "SourceGraphic" or "SourceAlpha" || ((name == null || !results.ContainsKey(name)) && last == null);

        foreach (var p in prims)
        {
            // Blink's default subregion: the union of the inputs' (the filter region with no input, a standard input, feTile)
            var inputs = new List<string?>();
            switch (p.Tag)
            {
                case "feFlood":
                case "feImage":
                case "feTurbulence":
                    break;
                case "feMerge":
                    foreach (var mn in p.Kids)
                    if (mn.Tag == "feMergeNode")
                        inputs.Add(mn.Get("in"));
                    break;
                case "feComposite":
                case "feBlend":
                case "feDisplacementMap":
                    inputs.Add(p.Get("in"));
                    inputs.Add(p.Get("in2"));
                    break;
                default:
                    inputs.Add(p.Get("in"));
                    break;
            }
            float r0 = FR0, r1 = FR1, r2 = FR2, r3 = FR3;
            if (p.Tag != "feTile" && inputs.Count > 0 && !inputs.Exists(StdInput))
            {
                bool any = false;
                foreach (var nm in inputs)
                {
                    var im = In(nm);
                    if (!any)
                    {
                        (r0, r1, r2, r3) = (im.R0, im.R1, im.R2, im.R3);
                        any = true;
                    }
                    else
                    {
                        r0 = MathF.Min(r0, im.R0);
                        r1 = MathF.Min(r1, im.R1);
                        r2 = MathF.Max(r2, im.R2);
                        r3 = MathF.Max(r3, im.R3);
                    }
                }
            }
            // x / y / width / height (primitive units; an axis-aligned transform is assumed for the subregion rect)
            string? px = p.Get("x"), py = p.Get("y"), pw = p.Get("width"), ph = p.Get("height");
            if (px != null || py != null || pw != null || ph != null)
            {
                var inv = m.Invert();
                var (u0x, u0y) = inv.Map(r0 + ix0, r1 + iy0);
                var (u1x, u1y) = inv.Map(r2 + ix0, r3 + iy0);
                float ux0 = MathF.Min(u0x, u1x), uy0 = MathF.Min(u0y, u1y), uw = MathF.Abs(u1x - u0x), uh = MathF.Abs(u1y - u0y);
                float Val(string v, out bool pct)
                {
                    v = v.Trim();
                    pct = v.EndsWith('%');
                    return pct ? SvgRaster.Num(v[..^1], 0) / 100 : SvgRaster.Num(v, 0);
                }
                float PosA(string v, float o, float size, float vp)
                {
                    float f = Val(v, out bool pct);
                    return pobb ? o + f * size : pct ? f * vp : f;
                }
                float LenA(string v, float size, float vp)
                {
                    float f = Val(v, out bool pct);
                    return pobb ? f * size : pct ? f * vp : f;
                }
                if (px != null)
                    ux0 = PosA(px, bx, bw, vw);
                if (py != null)
                    uy0 = PosA(py, by, bh, vh);
                if (pw != null)
                    uw = MathF.Max(0, LenA(pw, bw, vw));
                if (ph != null)
                    uh = MathF.Max(0, LenA(ph, bh, vh));
                var (q0, q1, q2, q3) = m.MapRect(ux0, uy0, uw, uh);
                (r0, r1, r2, r3) = (q0 - ix0, q1 - iy0, q2 - ix0, q3 - iy0);
            }

            Img res;
            switch (p.Tag)
            {
                case "feTurbulence":
                    {
                        var inv = m.Invert();
                        var (t0x, t0y) = inv.Map(r0 + ix0, r1 + iy0);
                        var (t1x, t1y) = inv.Map(r2 + ix0, r3 + iy0);
                        res = Turbulence(p, W, H, ix0, iy0, inv, (MathF.Min(t0x, t1x), MathF.Min(t0y, t1y), MathF.Abs(t1x - t0x), MathF.Abs(t1y - t0y)));
                        break;
                    }
                case "feColorMatrix":
                    res = ColorMatrix(p, In(p.Get("in")));
                    break;
                case "feComponentTransfer":
                    res = ComponentTransfer(p, In(p.Get("in")));
                    break;
                case "feFlood":
                    res = Flood(p, W, H, linear);
                    break;
                case "feOffset":
                    res = Offset(In(p.Get("in")), LenX(SvgRaster.Num(p.Get("dx"), 0)), LenY(SvgRaster.Num(p.Get("dy"), 0)));
                    break;
                case "feGaussianBlur":
                    {
                        var sdv = Nums(p.Get("stdDeviation"));
                        float sdx = sdv.Count > 0 ? sdv[0] : 0, sdy = sdv.Count > 1 ? sdv[1] : sdx;
                        res = sdx < 0 || sdy < 0 ? new Img(W, H) : Blur(In(p.Get("in")), LenX(sdx), LenY(sdy), false);
                        break;
                    }
                case "feDropShadow":
                    {
                        var src = In(p.Get("in"));
                        var sdv = Nums(p.Get("stdDeviation") ?? "2");
                        float sdx = sdv.Count > 0 ? sdv[0] : 2, sdy = sdv.Count > 1 ? sdv[1] : sdx;
                        var sh = Offset(Blur(src, LenX(sdx), LenY(sdy), true), LenX(SvgRaster.Num(p.Get("dx"), 2)), LenY(SvgRaster.Num(p.Get("dy"), 2)));
                        var (cr, cg, cb, ca) = FloodColor(p, linear);
                        for (int i = 0; i < sh.P.Length; i += 4)
                        {
                            float al = sh.P[i + 3] * ca;
                            sh.P[i] = cr * al;
                            sh.P[i + 1] = cg * al;
                            sh.P[i + 2] = cb * al;
                            sh.P[i + 3] = al;
                        }
                        res = Over(src, sh);
                        break;
                    }
                case "feMerge":
                    {
                        res = new Img(W, H);
                        foreach (var mn in p.Kids)
                        if (mn.Tag == "feMergeNode")
                            res = Over(In(mn.Get("in")), res);
                        break;
                    }
                case "feComposite":
                    res = Composite(p, In(p.Get("in")), In(p.Get("in2")));
                    break;
                case "feBlend":
                    res = Blend(BlendModes.Of(p.Get("mode") ?? "normal"), In(p.Get("in")), In(p.Get("in2")));
                    break;
                case "feDisplacementMap":
                    res = Displace(In(p.Get("in")), In(p.Get("in2")), LenX(SvgRaster.Num(p.Get("scale"), 0)), LenY(SvgRaster.Num(p.Get("scale"), 0)),
                                   Channel(p.Get("xChannelSelector")), Channel(p.Get("yChannelSelector")));
                    break;
                case "feImage":
                    res = Image(p, W, H, m, ix0, iy0, (r0, r1, r2, r3), linear);
                    break;
                case "feTile":
                    res = Tile(In(p.Get("in")), W, H);
                    break;
                case "feMorphology":
                    {
                        var rv = Nums(p.Get("radius"));
                        float rx = rv.Count > 0 ? rv[0] : 0, ry = rv.Count > 1 ? rv[1] : rx;
                        res = rx < 0 || ry < 0 ? new Img(W, H) : Morphology(In(p.Get("in")), (int)MathF.Round(LenX(rx)), (int)MathF.Round(LenY(ry)), p.Get("operator") == "dilate");
                        break;
                    }
                case "feConvolveMatrix":
                    res = Convolve(p, In(p.Get("in")), (r0, r1, r2, r3));
                    break;
                case "feDiffuseLighting":
                case "feSpecularLighting":
                    res = Lighting(p, In(p.Get("in")), m, ix0, iy0, sd, pobb, bx, by, bw, bh, linear);
                    break;
                default:
                    continue;
            }
            // the subregion as set (feTile's period, the union for later defaults); the result cropped to it ∩ the filter region
            res.R0 = r0;
            res.R1 = r1;
            res.R2 = r2;
            res.R3 = r3;
            Clip(res, MathF.Max(r0, FR0), MathF.Max(r1, FR1), MathF.Min(r2, FR2), MathF.Min(r3, FR3));
            if (p.Get("result") is { Length: > 0 } rn)
                results[rn] = res;
            last = res;
        }

        var outImg = last ?? Source();
        var outCanvas = new Canvas2D(W, H);
        ToCanvas(outImg, outCanvas, linear);
        if (kept != null)
        {
            kept.Out = outCanvas;
            kept.X = ix0;
            kept.Y = iy0;
        }
        c.save();
        c.setTransform(1, 0, 0, 1, 0, 0);
        c.drawImage(outCanvas, ix0, iy0);
        c.restore();
        return true;
    }

    private static int Channel(string? s) => s switch { "R" => 0, "G" => 1, "B" => 2, _ => 3 };

    /// <summary>Zero the pixels whose centres lie outside (c0, c1)–(c2, c3).</summary>
    private static void Clip(Img img, float c0, float c1, float c2, float c3)
    {
        int x0 = Math.Clamp((int)MathF.Ceiling(c0 - 0.5f), 0, img.W), x1 = Math.Clamp((int)MathF.Ceiling(c2 - 0.5f), 0, img.W);
        int y0 = Math.Clamp((int)MathF.Ceiling(c1 - 0.5f), 0, img.H), y1 = Math.Clamp((int)MathF.Ceiling(c3 - 0.5f), 0, img.H);
        var p = img.P;
        for (int y = 0; y < img.H; y++)
        {
            int row = y * img.W * 4;
            if (y < y0 || y >= y1)
            {
                Array.Clear(p, row, img.W * 4);
                continue;
            }
            if (x0 > 0)
                Array.Clear(p, row, Math.Min(x0, img.W) * 4);
            if (x1 < img.W)
                Array.Clear(p, row + x1 * 4, (img.W - x1) * 4);
        }
    }

    // ── colour spaces ────────────────────────────────────────────────────────────────

    private static float ToSrgb(float v) => v <= 0.0031308f ? v * 12.92f : 1.055f * MathF.Pow(v, 1 / 2.4f) - 0.055f;
    private static float Lin(float srgb) => srgb <= 0.04045f ? srgb / 12.92f : MathF.Pow((srgb + 0.055f) / 1.055f, 2.4f);

    /// <summary>The canvas' premultiplied pixels as an image in the working space.</summary>
    private static Img FromCanvas(Canvas2D cv, int w, int h, bool linear)
    {
        var img = new Img(w, h);
        var b = cv.PremultipliedPixels;
        for (int i = 0; i < w * h * 4; i += 4)
        {
            float a = b[i + 3] / 255f;
            if (a == 0)
                continue;
            if (!linear)
            {
                img.P[i] = b[i] / 255f;
                img.P[i + 1] = b[i + 1] / 255f;
                img.P[i + 2] = b[i + 2] / 255f;
                img.P[i + 3] = a;
                continue;
            }
            for (int k = 0; k < 3; k++)
                img.P[i + k] = Lin(Math.Clamp(b[i + k] / 255f / a, 0, 1)) * a;
            img.P[i + 3] = a;
        }
        return img;
    }

    private static void ToCanvas(Img img, Canvas2D cv, bool linear)
    {
        var b = cv.PremultipliedPixels;
        var p = img.P;
        for (int i = 0; i < p.Length; i += 4)
        {
            float a = Math.Clamp(p[i + 3], 0, 1);
            if (a <= 0)
            {
                b[i] = b[i + 1] = b[i + 2] = b[i + 3] = 0;
                continue;
            }
            for (int k = 0; k < 3; k++)
            {
                float v = Math.Clamp(p[i + k] / a, 0, 1);
                if (linear)
                    v = ToSrgb(v);
                b[i + k] = (byte)(v * a * 255f + 0.5f);
            }
            b[i + 3] = (byte)(a * 255f + 0.5f);
        }
        cv.Invalidate();
    }

    // ── primitives ───────────────────────────────────────────────────────────────────

    private static (float r, float g, float b, float a) FloodColor(SvgNode p, bool linear, string colorAttr = "flood-color", string opacityAttr = "flood-opacity", string def = "black")
    {
        var style = Style(p);
        string col = Get(p, style, colorAttr) ?? def;
        if (!CssColor.TryParse(col, out var cc))
            cc = def == "white" ? new CssColor(255, 255, 255) : CssColor.Black;
        string? opv = Get(p, style, opacityAttr);
        float op = opv == null ? 1 : opv.TrimEnd().EndsWith('%') ? SvgRaster.Num(opv.Trim()[..^1], 100) / 100 : SvgRaster.Num(opv, 1);
        op = Math.Clamp(op, 0, 1);
        float r = cc.R / 255f, g = cc.G / 255f, b = cc.B / 255f;
        if (linear)
        {
            r = Lin(r);
            g = Lin(g);
            b = Lin(b);
        }
        return (r, g, b, cc.A * op);
    }

    private static Img Flood(SvgNode p, int w, int h, bool linear)
    {
        var (r, g, b, a) = FloodColor(p, linear);
        var img = new Img(w, h);
        for (int i = 0; i < img.P.Length; i += 4)
        {
            img.P[i] = r * a;
            img.P[i + 1] = g * a;
            img.P[i + 2] = b * a;
            img.P[i + 3] = a;
        }
        return img;
    }

    private static Img ColorMatrix(SvgNode p, Img src)
    {
        string type = p.Get("type") ?? "matrix";
        var v = Nums(p.Get("values"));
        float[] mx;
        switch (type)
        {
            case "saturate":
                {
                    float s = v.Count > 0 ? v[0] : 1;
                    mx = new[] { .213f + .787f * s, .715f - .715f * s, .072f - .072f * s, 0, 0,  .213f - .213f * s, .715f + .285f * s, .072f - .072f * s, 0, 0,
                             .213f - .213f * s, .715f - .715f * s, .072f + .928f * s, 0, 0,  0, 0, 0, 1, 0 };
                    break;
                }
            case "hueRotate":
                {
                    float a = (v.Count > 0 ? v[0] : 0) * MathF.PI / 180, cs = MathF.Cos(a), sn = MathF.Sin(a);
                    mx = new[] { .213f + cs * .787f - sn * .213f, .715f - cs * .715f - sn * .715f, .072f - cs * .072f + sn * .928f, 0, 0,
                             .213f - cs * .213f + sn * .143f, .715f + cs * .285f + sn * .140f, .072f - cs * .072f - sn * .283f, 0, 0,
                             .213f - cs * .213f - sn * .787f, .715f - cs * .715f + sn * .715f, .072f + cs * .928f + sn * .072f, 0, 0,  0, 0, 0, 1, 0 };
                    break;
                }
            case "luminanceToAlpha":
                mx = new[] { 0f, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, .2125f, .7154f, .0721f, 0, 0 };
                break;
            default:
                mx = v.Count == 20 ? v.ToArray() : new[] { 1f, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 1, 0 };
                break;
        }
        var img = new Img(src.W, src.H);
        var s0 = src.P;
        var d = img.P;
        for (int i = 0; i < s0.Length; i += 4)
        {
            float a = s0[i + 3];
            float r = a > 0 ? Math.Min(1, s0[i] / a) : 0, g = a > 0 ? Math.Min(1, s0[i + 1] / a) : 0, b = a > 0 ? Math.Min(1, s0[i + 2] / a) : 0;
            float nr = Math.Clamp(mx[0] * r + mx[1] * g + mx[2] * b + mx[3] * a + mx[4], 0, 1);
            float ng = Math.Clamp(mx[5] * r + mx[6] * g + mx[7] * b + mx[8] * a + mx[9], 0, 1);
            float nb = Math.Clamp(mx[10] * r + mx[11] * g + mx[12] * b + mx[13] * a + mx[14], 0, 1);
            float na = Math.Clamp(mx[15] * r + mx[16] * g + mx[17] * b + mx[18] * a + mx[19], 0, 1);
            d[i] = nr * na;
            d[i + 1] = ng * na;
            d[i + 2] = nb * na;
            d[i + 3] = na;
        }
        return img;
    }

    /// <summary>Blink's 8-bit tables (one per channel, on unpremultiplied values, truncated like Blink).</summary>
    private static Img ComponentTransfer(SvgNode p, Img src)
    {
        var lut = new byte[4, 256];
        for (int ch = 0; ch < 4; ch++)
        for (int i = 0; i < 256; i++)
            lut[ch, i] = (byte)i;
        foreach (var f in p.Kids)
        {
            int ch = f.Tag switch
            {
                "feFuncR" => 0,
                "feFuncG" => 1,
                "feFuncB" => 2,
                "feFuncA" => 3,
                _ => -1
            };
            if (ch < 0)
                continue;
            var tv = Nums(f.Get("tableValues"));
            int nt = tv.Count;
            float slope = SvgRaster.Num(f.Get("slope"), 1), intercept = SvgRaster.Num(f.Get("intercept"), 0);
            float amp = SvgRaster.Num(f.Get("amplitude"), 1), exp = SvgRaster.Num(f.Get("exponent"), 1), off = SvgRaster.Num(f.Get("offset"), 0);
            string type = f.Get("type") ?? "identity";
            for (int i = 0; i < 256; i++)
            {
                double val = i;
                switch (type)
                {
                    case "table" when nt > 0:
                        {
                            double c = i / 255.0;
                            int k = (int)(c * (nt - 1));
                            double v1 = tv[k], v2 = tv[Math.Min(k + 1, nt - 1)];
                            val = 255.0 * (v1 + (c * (nt - 1) - k) * (v2 - v1));
                            break;
                        }
                    case "discrete" when nt > 0:
                        {
                            int k = Math.Min((int)(i * nt / 255.0), nt - 1);
                            val = 255.0 * tv[k];
                            break;
                        }
                    case "linear":
                        val = slope * i + 255.0 * intercept;
                        break;
                    case "gamma":
                        val = 255.0 * (amp * Math.Pow(i / 255.0, exp) + off);
                        break;
                }
                lut[ch, i] = (byte)Math.Clamp(val, 0, 255);
            }
        }
        var img = new Img(src.W, src.H);
        var s0 = src.P;
        var d = img.P;
        for (int i = 0; i < s0.Length; i += 4)
        {
            float a = s0[i + 3];
            int ri = a > 0 ? (int)(Math.Clamp(s0[i] / a, 0, 1) * 255 + 0.5f) : 0, gi = a > 0 ? (int)(Math.Clamp(s0[i + 1] / a, 0, 1) * 255 + 0.5f) : 0;
            int bi = a > 0 ? (int)(Math.Clamp(s0[i + 2] / a, 0, 1) * 255 + 0.5f) : 0, ai = (int)(Math.Clamp(a, 0, 1) * 255 + 0.5f);
            float na = lut[3, ai] / 255f;
            d[i] = lut[0, ri] / 255f * na;
            d[i + 1] = lut[1, gi] / 255f * na;
            d[i + 2] = lut[2, bi] / 255f * na;
            d[i + 3] = na;
        }
        return img;
    }

    /// <summary>Nearest read at the shifted pixel centre (Skia draws a fractionally translated input with nearest sampling).</summary>
    private static Img Offset(Img src, float dx, float dy)
    {
        var img = new Img(src.W, src.H);
        for (int y = 0; y < src.H; y++)
        {
            int sy = (int)MathF.Floor(y + 0.5f - dy);
            if ((uint)sy >= (uint)src.H)
                continue;
            for (int x = 0; x < src.W; x++)
            {
                int sx = (int)MathF.Floor(x + 0.5f - dx);
                if ((uint)sx >= (uint)src.W)
                    continue;
                Array.Copy(src.P, (sy * src.W + sx) * 4, img.P, (y * src.W + x) * 4, 4);
            }
        }
        return img;
    }

    /// <summary>Gaussian blur (kernel radius 3σ, like Skia's; transparent outside the image). <paramref name="alphaOnly"/>:
    /// the input's alpha only.</summary>
    private static Img Blur(Img src, float sdx, float sdy, bool alphaOnly)
    {
        var img = new Img(src.W, src.H);
        if (alphaOnly)
        for (int i = 3; i < src.P.Length; i += 4)
            img.P[i] = src.P[i];
        else
            Array.Copy(src.P, img.P, src.P.Length);
        if (sdx > 0.01f)
            Pass(img, sdx, true);
        if (sdy > 0.01f)
            Pass(img, sdy, false);
        return img;
    }

    private static void Pass(Img img, float sigma, bool horizontal)
    {
        int r = (int)MathF.Ceiling(sigma * 3);
        var k = new float[2 * r + 1];
        float sum = 0;
        for (int i = -r; i <= r; i++)
        {
            k[i + r] = MathF.Exp(-i * i / (2 * sigma * sigma));
            sum += k[i + r];
        }
        for (int i = 0; i < k.Length; i++)
            k[i] /= sum;
        int len = horizontal ? img.W : img.H, lines = horizontal ? img.H : img.W;
        var src = (float[])img.P.Clone();
        System.Threading.Tasks.Parallel.For(0, lines, line =>
        {
            for (int i = 0; i < len; i++)
            {
                float a0 = 0, a1 = 0, a2 = 0, a3 = 0;
                int j0 = Math.Max(-r, -i), j1 = Math.Min(r, len - 1 - i);
                for (int j = j0; j <= j1; j++)
                {
                    int q = horizontal ? (line * img.W + i + j) * 4 : ((i + j) * img.W + line) * 4;
                    float w = k[j + r];
                    a0 += src[q] * w;
                    a1 += src[q + 1] * w;
                    a2 += src[q + 2] * w;
                    a3 += src[q + 3] * w;
                }
                int o = horizontal ? (line * img.W + i) * 4 : (i * img.W + line) * 4;
                img.P[o] = a0;
                img.P[o + 1] = a1;
                img.P[o + 2] = a2;
                img.P[o + 3] = a3;
            }
        });
    }

    /// <summary><paramref name="top"/> source-over <paramref name="bottom"/>.</summary>
    private static Img Over(Img top, Img bottom)
    {
        var img = new Img(top.W, top.H);
        for (int i = 0; i < img.P.Length; i += 4)
        {
            float ia = 1 - top.P[i + 3];
            for (int ch = 0; ch < 4; ch++)
                img.P[i + ch] = top.P[i + ch] + bottom.P[i + ch] * ia;
        }
        return img;
    }

    private static Img Composite(SvgNode p, Img a, Img b)
    {
        string op = p.Get("operator") ?? "over";
        float k1 = SvgRaster.Num(p.Get("k1"), 0), k2 = SvgRaster.Num(p.Get("k2"), 0), k3 = SvgRaster.Num(p.Get("k3"), 0), k4 = SvgRaster.Num(p.Get("k4"), 0);
        var img = new Img(a.W, a.H);
        for (int i = 0; i < img.P.Length; i += 4)
        {
            float aa = a.P[i + 3], ba = b.P[i + 3];
            for (int ch = 0; ch < 4; ch++)
            {
                float x = a.P[i + ch], y = b.P[i + ch];
                img.P[i + ch] = op switch
                {
                    "in" => x * ba,
                    "out" => x * (1 - ba),
                    "atop" => x * ba + y * (1 - aa),
                    "xor" => x * (1 - ba) + y * (1 - aa),
                    "lighter" => Math.Min(1, x + y),
                    "arithmetic" => Math.Clamp(k1 * x * y + k2 * x + k3 * y + k4, 0, 1),
                    _ => x + y * (1 - aa),
                };
            }
            if (op == "arithmetic")
            for (int ch = 0; ch < 3; ch++)
                img.P[i + ch] = Math.Min(img.P[i + ch], img.P[i + 3]);
        }
        return img;
    }

    /// <summary>feBlend: <paramref name="s"/> (in) over <paramref name="d"/> (in2) with any of the 16 CSS blend modes.</summary>
    private static Img Blend(int mode, Img s, Img d)
    {
        if (mode is 16 or 17)
            mode = 0;
        var img = new Img(s.W, s.H);
        Span<float> cs = stackalloc float[3], cb = stackalloc float[3], B = stackalloc float[3];
        for (int i = 0; i < img.P.Length; i += 4)
        {
            float sa = s.P[i + 3], da = d.P[i + 3];
            if (mode == 0)
            {
                for (int ch = 0; ch < 4; ch++)
                    img.P[i + ch] = s.P[i + ch] + d.P[i + ch] * (1 - sa);
                continue;
            }
            for (int ch = 0; ch < 3; ch++)
            {
                cs[ch] = sa > 0 ? s.P[i + ch] / sa : 0;
                cb[ch] = da > 0 ? d.P[i + ch] / da : 0;
            }
            BlendFn(cb, cs, mode, B);
            for (int ch = 0; ch < 3; ch++)
                img.P[i + ch] = s.P[i + ch] * (1 - da) + d.P[i + ch] * (1 - sa) + sa * da * Math.Clamp(B[ch], 0, 1);
            img.P[i + 3] = sa + da - sa * da;
        }
        return img;
    }

    private static float Lum3(ReadOnlySpan<float> c) => 0.3f * c[0] + 0.59f * c[1] + 0.11f * c[2];
    private static void ClipColor(Span<float> c)
    {
        float l = Lum3(c), n = MathF.Min(c[0], MathF.Min(c[1], c[2])), x = MathF.Max(c[0], MathF.Max(c[1], c[2]));
        if (n < 0)
        for (int k = 0; k < 3; k++)
            c[k] = l + (c[k] - l) * l / (l - n);
        if (x > 1)
        for (int k = 0; k < 3; k++)
            c[k] = l + (c[k] - l) * (1 - l) / (x - l);
    }
    private static void SetLum(Span<float> c, float l)
    {
        float d = l - Lum3(c);
        for (int k = 0; k < 3; k++)
            c[k] += d;
        ClipColor(c);
    }
    private static float Sat3(ReadOnlySpan<float> c) => MathF.Max(c[0], MathF.Max(c[1], c[2])) - MathF.Min(c[0], MathF.Min(c[1], c[2]));
    private static void SetSat(Span<float> c, float s)
    {
        float mx = MathF.Max(c[0], MathF.Max(c[1], c[2])), mn = MathF.Min(c[0], MathF.Min(c[1], c[2]));
        for (int k = 0; k < 3; k++)
            c[k] = mx > mn ? (c[k] - mn) * s / (mx - mn) : 0;
    }
    private static float Hard(float b, float s) => s <= 0.5f ? b * 2 * s : b + (2 * s - 1) - b * (2 * s - 1);
    private static float Soft(float b, float s)
    {
        if (s <= 0.5f)
            return b - (1 - 2 * s) * b * (1 - b);
        float d = b <= 0.25f ? ((16 * b - 12) * b + 4) * b : MathF.Sqrt(b);
        return b + (2 * s - 1) * (d - b);
    }

    /// <summary>B(Cb, Cs) of Compositing and Blending Level 1 (the modes as <see cref="BlendModes"/> numbers them).</summary>
    private static void BlendFn(ReadOnlySpan<float> b, ReadOnlySpan<float> s, int m, Span<float> o)
    {
        if (m >= 12)
        {
            Span<float> t = stackalloc float[3];
            switch (m)
            {
                case 12:
                    s.CopyTo(t);
                    SetSat(t, Sat3(b));
                    SetLum(t, Lum3(b));
                    break;
                case 13:
                    b.CopyTo(t);
                    SetSat(t, Sat3(s));
                    SetLum(t, Lum3(b));
                    break;
                case 14:
                    s.CopyTo(t);
                    SetLum(t, Lum3(b));
                    break;
                default:
                    b.CopyTo(t);
                    SetLum(t, Lum3(s));
                    break;
            }
            t.CopyTo(o);
            return;
        }
        for (int k = 0; k < 3; k++)
        {
            float bb = b[k], ss = s[k];
            o[k] = m switch
            {
                1 => bb * ss,
                2 => bb + ss - bb * ss,
                3 => Hard(ss, bb),
                4 => MathF.Min(bb, ss),
                5 => MathF.Max(bb, ss),
                6 => bb == 0 ? 0 : ss >= 1 ? 1 : MathF.Min(1, bb / (1 - ss)),
                7 => bb >= 1 ? 1 : ss <= 0 ? 0 : 1 - MathF.Min(1, (1 - bb) / ss),
                8 => Hard(bb, ss),
                9 => Soft(bb, ss),
                10 => MathF.Abs(bb - ss),
                11 => bb + ss - 2 * bb * ss,
                _ => ss,
            };
        }
    }

    /// <summary>Skia's displacement: the map unpremultiplied, the image read nearest at the displaced pixel centre.</summary>
    private static Img Displace(Img src, Img map, float scaleX, float scaleY, int xc, int yc)
    {
        var img = new Img(src.W, src.H);
        int w = src.W, h = src.H;
        System.Threading.Tasks.Parallel.For(0, h, y =>
        {
            for (int x = 0; x < w; x++)
            {
                int i = (y * w + x) * 4;
                float a = map.P[i + 3];
                float mx = xc == 3 ? a : a > 0 ? Math.Min(1, map.P[i + xc] / a) : 0, my = yc == 3 ? a : a > 0 ? Math.Min(1, map.P[i + yc] / a) : 0;
                int qx = (int)MathF.Floor(x + 0.5f + scaleX * (mx - 0.5f)), qy = (int)MathF.Floor(y + 0.5f + scaleY * (my - 0.5f));
                if ((uint)qx >= (uint)w || (uint)qy >= (uint)h)
                    continue;
                Array.Copy(src.P, (qy * w + qx) * 4, img.P, i, 4);
            }
        });
        return img;
    }

    /// <summary>feImage: an image URL (data URL, file, canvas snapshot) fitted into the subregion by preserveAspectRatio and
    /// sampled like Chrome (Mitchell cubic when magnified); <c>href="#id"</c> renders that element of the document.</summary>
    private static Img Image(SvgNode p, int w, int h, Css.Affine2 m, int ix0, int iy0, (float r0, float r1, float r2, float r3) reg, bool linear)
    {
        var img = new Img(w, h);
        string? href = p.Get("href") ?? p.Get("xlink:href");
        if (href == null)
            return img;
        if (href.StartsWith('#'))
        {
            if (SvgRaster.Ref(href) is not { } target)
                return img;
            var cv = new Canvas2D(w, h);
            cv.setTransform(m.A, m.B, m.C, m.D, m.E - ix0, m.F - iy0);
            SvgRaster.DrawRef(target, cv);
            return FromCanvas(cv, w, h, linear);
        }
        var res = ImageRegistry.Resolve(href);
        if (res.Failed || res.Width <= 0 || res.Height <= 0)
            return img;
        float rw = reg.r2 - reg.r0, rh = reg.r3 - reg.r1;
        if (rw <= 0 || rh <= 0)
            return img;
        string par = (p.Get("preserveAspectRatio") ?? "xMidYMid meet").Trim();
        if (par.StartsWith("defer"))
            par = par[5..].Trim();
        float x0 = reg.r0, y0 = reg.r1, iw = rw, ih = rh;
        if (!par.StartsWith("none"))
        {
            float s = par.Contains("slice") ? MathF.Max(rw / res.Width, rh / res.Height) : MathF.Min(rw / res.Width, rh / res.Height);
            iw = res.Width * s;
            ih = res.Height * s;
            int ax = par.StartsWith("xMin") ? 0 : par.StartsWith("xMax") ? 2 : 1, ay = par.Contains("YMin") ? 0 : par.Contains("YMax") ? 2 : 1;
            x0 += ax * (rw - iw) / 2;
            y0 += ay * (rh - ih) / 2;
        }
        var canvas = res.Svg != null ? res.CanvasFor((int)MathF.Ceiling(iw), (int)MathF.Ceiling(ih)) : res.Canvas;
        if (canvas == null)
            return img;
        int cw = canvas.Width, ch = canvas.Height;
        var px = canvas.PremultipliedPixels;
        float mag = MathF.Min(iw / cw, ih / ch);
        System.Threading.Tasks.Parallel.For(0, h, y =>
        {
            Span<float> c = stackalloc float[4];
            for (int x = 0; x < w; x++)
            {
                float u = (x + 0.5f - x0) / iw, v = (y + 0.5f - y0) / ih;
                if (u < 0 || v < 0 || u >= 1 || v >= 1)
                    continue;
                float tx = u * cw - 0.5f, ty = v * ch - 0.5f;
                c.Clear();
                if (mag > 1.001f)
                {
                    int fx = (int)MathF.Floor(tx), fy = (int)MathF.Floor(ty);
                    float rx = tx - fx, ry = ty - fy;
                    for (int j = -1; j <= 2; j++)
                    {
                        float wy = Mitchell(j - ry);
                        int yy = Math.Clamp(fy + j, 0, ch - 1);
                        for (int i = -1; i <= 2; i++)
                        {
                            float wgt = wy * Mitchell(i - rx);
                            int q = (yy * cw + Math.Clamp(fx + i, 0, cw - 1)) * 4;
                            for (int k = 0; k < 4; k++)
                                c[k] += wgt * px[q + k] / 255f;
                        }
                    }
                }
                else
                {
                    int q = (Math.Clamp((int)MathF.Floor(v * ch), 0, ch - 1) * cw + Math.Clamp((int)MathF.Floor(u * cw), 0, cw - 1)) * 4;
                    for (int k = 0; k < 4; k++)
                        c[k] = px[q + k] / 255f;
                }
                float a = Math.Clamp(c[3], 0, 1);
                int o = (y * w + x) * 4;
                for (int k = 0; k < 3; k++)
                {
                    float vv = Math.Clamp(c[k], 0, a);
                    img.P[o + k] = linear && a > 0 ? Lin(vv / a) * a : vv;
                }
                img.P[o + 3] = a;
            }
        });
        return img;
    }

    private static float Mitchell(float x)
    {
        x = MathF.Abs(x);
        if (x < 1)
            return ((7 * x - 12) * x * x + 16f / 3) / 6;
        if (x < 2)
            return (((-7f / 3 * x + 12) * x - 20) * x + 32f / 3) / 6;
        return 0;
    }

    /// <summary>feTile: the input's subregion repeated over the image.</summary>
    private static Img Tile(Img src, int w, int h)
    {
        var img = new Img(w, h);
        float tx = src.R0, ty = src.R1, tw = src.R2 - src.R0, th = src.R3 - src.R1;
        if (tw <= 0 || th <= 0)
            return img;
        for (int y = 0; y < h; y++)
        {
            int sy = (int)MathF.Floor(ty + Mod(y + 0.5f - ty, th));
            if ((uint)sy >= (uint)h)
                continue;
            for (int x = 0; x < w; x++)
            {
                int sx = (int)MathF.Floor(tx + Mod(x + 0.5f - tx, tw));
                if ((uint)sx >= (uint)w)
                    continue;
                Array.Copy(src.P, (sy * w + sx) * 4, img.P, (y * w + x) * 4, 4);
            }
        }
        return img;
    }

    private static float Mod(float a, float b) => a - b * MathF.Floor(a / b);

    private static Img Morphology(Img src, int rx, int ry, bool dilate)
    {
        var a = new Img(src.W, src.H);
        Array.Copy(src.P, a.P, src.P.Length);
        void Pass1(int r, bool horizontal)
        {
            if (r <= 0)
                return;
            var s = (float[])a.P.Clone();
            int len = horizontal ? a.W : a.H, lines = horizontal ? a.H : a.W;
            for (int line = 0; line < lines; line++)
                for (int i = 0; i < len; i++)
                {
                    int o = horizontal ? (line * a.W + i) * 4 : (i * a.W + line) * 4;
                    for (int ch = 0; ch < 4; ch++)
                    {
                        float v = dilate ? 0 : 1;
                        for (int j = -r; j <= r; j++)
                        {
                            int q = i + j;
                            float t = (uint)q < (uint)len ? s[horizontal ? (line * a.W + q) * 4 + ch : (q * a.W + line) * 4 + ch] : 0;
                            v = dilate ? MathF.Max(v, t) : MathF.Min(v, t);
                        }
                        a.P[o + ch] = v;
                    }
                }
        }
        Pass1(Math.Min(rx, 256), true);
        Pass1(Math.Min(ry, 256), false);
        return a;
    }

    /// <summary>feConvolveMatrix like Skia (the kernel flipped by Blink, gain = 1 / divisor, the edge mode tiling the
    /// primitive's subregion, preserveAlpha on unpremultiplied colour).</summary>
    private static Img Convolve(SvgNode p, Img src, (float r0, float r1, float r2, float r3) reg)
    {
        var img = new Img(src.W, src.H);
        var ord = Nums(p.Get("order"));
        int ox = ord.Count > 0 ? (int)ord[0] : 3, oy = ord.Count > 1 ? (int)ord[1] : ox;
        var km = Nums(p.Get("kernelMatrix"));
        if (ox < 1 || oy < 1 || km.Count != ox * oy)
            return img;
        float sum = 0;
        foreach (var k in km)
            sum += k;
        float divisor = p.Get("divisor") is { } dv ? SvgRaster.Num(dv, 0) : sum == 0 ? 1 : sum;
        if (divisor == 0)
            return img;
        float bias = SvgRaster.Num(p.Get("bias"), 0);
        int tx = p.Get("targetX") is { } txs ? (int)SvgRaster.Num(txs, -1) : ox / 2, ty = p.Get("targetY") is { } tys ? (int)SvgRaster.Num(tys, -1) : oy / 2;
        if (tx < 0 || tx >= ox || ty < 0 || ty >= oy)
            return img;
        int edge = p.Get("edgeMode") switch
        {
            "wrap" => 1,
            "none" => 2,
            _ => 0
        };
        bool pa = p.Get("preserveAlpha") == "true";
        int bx0 = Math.Clamp((int)MathF.Ceiling(reg.r0 - 0.5f), 0, src.W), bx1 = Math.Clamp((int)MathF.Ceiling(reg.r2 - 0.5f), 0, src.W);
        int by0 = Math.Clamp((int)MathF.Ceiling(reg.r1 - 0.5f), 0, src.H), by1 = Math.Clamp((int)MathF.Ceiling(reg.r3 - 0.5f), 0, src.H);
        if (bx1 <= bx0 || by1 <= by0)
            return img;
        int bw = bx1 - bx0, bh = by1 - by0;
        Span<float> t = stackalloc float[4], acc = stackalloc float[4];
        for (int y = by0; y < by1; y++)
            for (int x = bx0; x < bx1; x++)
            {
                acc.Clear();
                for (int i = 0; i < oy; i++)
                    for (int j = 0; j < ox; j++)
                    {
                        int qx = x - tx + j, qy = y - ty + i;
                        if (qx < bx0 || qx >= bx1 || qy < by0 || qy >= by1)
                        {
                            if (edge == 2)
                                continue;
                            if (edge == 0)
                            {
                                qx = Math.Clamp(qx, bx0, bx1 - 1);
                                qy = Math.Clamp(qy, by0, by1 - 1);
                            }
                            else
                            {
                                qx = bx0 + (int)Mod(qx - bx0, bw);
                                qy = by0 + (int)Mod(qy - by0, bh);
                            }
                        }
                        int q = (qy * src.W + qx) * 4;
                        for (int k = 0; k < 4; k++)
                            t[k] = src.P[q + k];
                        if (pa)
                        {
                            float a = t[3];
                            for (int k = 0; k < 3; k++)
                                t[k] = a > 0 ? t[k] / a : 0;
                        }
                        float kv = km[(oy - 1 - i) * ox + (ox - 1 - j)];
                        for (int k = 0; k < 4; k++)
                            acc[k] += t[k] * kv;
                    }
                int o = (y * src.W + x) * 4;
                if (pa)
                {
                    float a = src.P[o + 3];
                    for (int k = 0; k < 3; k++)
                        img.P[o + k] = Math.Clamp(acc[k] / divisor + bias, 0, 1) * a;
                    img.P[o + 3] = a;
                }
                else
                {
                    float a = Math.Clamp(acc[3] / divisor + bias, 0, 1);
                    for (int k = 0; k < 3; k++)
                        img.P[o + k] = Math.Clamp(acc[k] / divisor + bias, 0, a);
                    img.P[o + 3] = a;
                }
            }
        return img;
    }

    /// <summary>feDiffuseLighting / feSpecularLighting: the spec's surface normals (Sobel, edge kernels at the image's
    /// bounds), the surface depth scaled with the transform (Skia maps it into device space), distant / point / spot light.</summary>
    private static Img Lighting(SvgNode p, Img src, Css.Affine2 m, int ix0, int iy0, float scale, bool pobb, float bx, float by, float bw, float bh, bool linear)
    {
        var img = new Img(src.W, src.H);
        bool spec = p.Tag == "feSpecularLighting";
        float ss = SvgRaster.Num(p.Get("surfaceScale"), 1) * scale;
        float kc = SvgRaster.Num(p.Get(spec ? "specularConstant" : "diffuseConstant"), 1);
        float se = Math.Clamp(SvgRaster.Num(p.Get("specularExponent"), 1), 1, 128);
        var (lr, lg, lb, _) = FloodColor(p, linear, "lighting-color", "-", "white");
        SvgNode? light = null;
        foreach (var k in p.Kids)
        if (k.Tag is "feDistantLight" or "fePointLight" or "feSpotLight")
        {
            light = k;
            break;
        }
        int type = light?.Tag switch
        {
            "feDistantLight" => 0,
            "fePointLight" => 1,
            "feSpotLight" => 2,
            _ => 3
        };
        System.Numerics.Vector3 Pt(string xa, string ya, string za)
        {
            float ux = SvgRaster.Num(light!.Get(xa), 0), uy = SvgRaster.Num(light.Get(ya), 0), uz = SvgRaster.Num(light.Get(za), 0);
            if (pobb)
            {
                ux = bx + ux * bw;
                uy = by + uy * bh;
                uz *= MathF.Sqrt((bw * bw + bh * bh) / 2);
            }
            var (dx, dy) = m.Map(ux, uy);
            return new System.Numerics.Vector3(dx - ix0, dy - iy0, uz * scale);
        }
        var Ld = System.Numerics.Vector3.Zero;
        var Lp = Ld;
        var S = Ld;
        float spotExp = 1, cosOuter = -1;
        bool cone = false;
        if (type == 0)
        {
            float az = SvgRaster.Num(light!.Get("azimuth"), 0) * MathF.PI / 180, el = SvgRaster.Num(light.Get("elevation"), 0) * MathF.PI / 180;
            Ld = new(MathF.Cos(az) * MathF.Cos(el), MathF.Sin(az) * MathF.Cos(el), MathF.Sin(el));
        }
        else if (type != 3)
        {
            Lp = Pt("x", "y", "z");
            if (type == 2)
            {
                var at = Pt("pointsAtX", "pointsAtY", "pointsAtZ");
                S = at - Lp;
                if (S.LengthSquared() > 0)
                    S = System.Numerics.Vector3.Normalize(S);
                spotExp = SvgRaster.Num(light!.Get("specularExponent"), 1);
                if (light.Get("limitingConeAngle") is { } lca)
                {
                    cone = true;
                    cosOuter = MathF.Cos(MathF.Abs(SvgRaster.Num(lca, 90)) * MathF.PI / 180);
                }
            }
        }
        int W = src.W, H = src.H;
        float A(int x, int y) => src.P[(y * W + x) * 4 + 3];
        System.Threading.Tasks.Parallel.For(0, H, y =>
        {
            for (int x = 0; x < W; x++)
            {
                bool l = x > 0, r = x < W - 1, t = y > 0, b = y < H - 1;
                float acc = 0, ws = 0;
                for (int dy = -1; dy <= 1; dy++)
                {
                    if ((dy < 0 && !t) || (dy > 0 && !b))
                        continue;
                    float w = dy == 0 ? 2 : 1;
                    acc += w * ((r ? A(x + 1, y + dy) : A(x, y + dy)) - (l ? A(x - 1, y + dy) : A(x, y + dy)));
                    ws += w;
                }
                float nx = W > 1 ? -ss * (l && r ? 1 : 2) * acc / ws : 0;
                acc = 0;
                ws = 0;
                for (int dx = -1; dx <= 1; dx++)
                {
                    if ((dx < 0 && !l) || (dx > 0 && !r))
                        continue;
                    float w = dx == 0 ? 2 : 1;
                    acc += w * ((b ? A(x + dx, y + 1) : A(x + dx, y)) - (t ? A(x + dx, y - 1) : A(x + dx, y)));
                    ws += w;
                }
                float ny = H > 1 ? -ss * (t && b ? 1 : 2) * acc / ws : 0;
                var N = System.Numerics.Vector3.Normalize(new(nx, ny, 1));
                int o = (y * W + x) * 4;
                if (type == 3)
                {
                    if (!spec)
                        img.P[o + 3] = 1;
                    continue;
                }
                float cr = lr, cg = lg, cb = lb;
                System.Numerics.Vector3 L;
                if (type == 0)
                    L = Ld;
                else
                {
                    L = System.Numerics.Vector3.Normalize(Lp - new System.Numerics.Vector3(x + 0.5f, y + 0.5f, ss * A(x, y)));
                    if (type == 2)
                    {
                        float c = -System.Numerics.Vector3.Dot(L, S), s = 0;
                        if (!cone || c >= cosOuter)
                        {
                            s = c > 0 ? MathF.Pow(c, spotExp) : 0;
                            if (cone && c < cosOuter + 0.016f)
                                s *= (c - cosOuter) / 0.016f;
                        }
                        cr *= s;
                        cg *= s;
                        cb *= s;
                    }
                }
                if (spec)
                {
                    var hv = System.Numerics.Vector3.Normalize(L + new System.Numerics.Vector3(0, 0, 1));
                    float f = kc * MathF.Pow(MathF.Max(System.Numerics.Vector3.Dot(N, hv), 0), se);
                    float vr = Math.Clamp(f * cr, 0, 1), vg = Math.Clamp(f * cg, 0, 1), vb = Math.Clamp(f * cb, 0, 1);
                    img.P[o] = vr;
                    img.P[o + 1] = vg;
                    img.P[o + 2] = vb;
                    img.P[o + 3] = MathF.Max(vr, MathF.Max(vg, vb));
                }
                else
                {
                    float f = kc * MathF.Max(System.Numerics.Vector3.Dot(N, L), 0);
                    img.P[o] = Math.Clamp(f * cr, 0, 1);
                    img.P[o + 1] = Math.Clamp(f * cg, 0, 1);
                    img.P[o + 2] = Math.Clamp(f * cb, 0, 1);
                    img.P[o + 3] = 1;
                }
            }
        });
        return img;
    }

    // ── feTurbulence: the Filter Effects spec's reference implementation ───────────────

    private const int BSize = 0x100, BM = 0xff, PerlinN = 0x1000;

    private sealed class Lattice
    {
        public readonly int[] Sel = new int[BSize + BSize + 2];
        public readonly double[,,] Grad = new double[4, BSize + BSize + 2, 2];
    }
    private static readonly Dictionary<long, Lattice> _lattices = new();

    private static long Random(long seed)
    {
        const long m = 2147483647, a = 16807, q = 127773, r = 2836;
        long result = a * (seed % q) - r * (seed / q);
        if (result <= 0)
            result += m;
        return result;
    }

    private static Lattice Init(long seed)
    {
        lock (_lattices)
        {
            if (_lattices.TryGetValue(seed, out var cached))
                return cached;
            var l = new Lattice();
            const long RandM = 2147483647;
            long s = seed;
            if (s <= 0)
                s = -(s % (RandM - 1)) + 1;
            if (s > RandM - 1)
                s = RandM - 1;
            int i, j, k;
            for (k = 0; k < 4; k++)
                for (i = 0; i < BSize; i++)
                {
                    l.Sel[i] = i;
                    for (j = 0; j < 2; j++)
                        l.Grad[k, i, j] = (double)(((s = Random(s)) % (BSize + BSize)) - BSize) / BSize;
                    double len = Math.Sqrt(l.Grad[k, i, 0] * l.Grad[k, i, 0] + l.Grad[k, i, 1] * l.Grad[k, i, 1]);
                    l.Grad[k, i, 0] /= len;
                    l.Grad[k, i, 1] /= len;
                }
            for (i = BSize - 1; i > 0; i--)
            {
                k = l.Sel[i];
                l.Sel[i] = l.Sel[j = (int)((s = Random(s)) % BSize)];
                l.Sel[j] = k;
            }
            for (i = 0; i < BSize + 2; i++)
            {
                l.Sel[BSize + i] = l.Sel[i];
                for (k = 0; k < 4; k++)
                for (j = 0; j < 2; j++)
                    l.Grad[k, BSize + i, j] = l.Grad[k, i, j];
            }
            return _lattices[seed] = l;
        }
    }

    private struct Stitch
    {
        public int Width, Height, WrapX, WrapY;
    }

    private static double Noise2(Lattice l, int ch, double vx, double vy, bool stitching, in Stitch st)
    {
        double t = vx + PerlinN;
        int bx0 = (int)t, bx1 = bx0 + 1;
        double rx0 = t - (int)t, rx1 = rx0 - 1.0;
        t = vy + PerlinN;
        int by0 = (int)t, by1 = by0 + 1;
        double ry0 = t - (int)t, ry1 = ry0 - 1.0;
        if (stitching)
        {
            if (bx0 >= st.WrapX)
                bx0 -= st.Width;
            if (bx1 >= st.WrapX)
                bx1 -= st.Width;
            if (by0 >= st.WrapY)
                by0 -= st.Height;
            if (by1 >= st.WrapY)
                by1 -= st.Height;
        }
        bx0 &= BM;
        bx1 &= BM;
        by0 &= BM;
        by1 &= BM;
        int i = l.Sel[bx0], j = l.Sel[bx1];
        int b00 = l.Sel[i + by0], b10 = l.Sel[j + by0], b01 = l.Sel[i + by1], b11 = l.Sel[j + by1];
        double sx = rx0 * rx0 * (3.0 - 2.0 * rx0), sy = ry0 * ry0 * (3.0 - 2.0 * ry0);
        double u = rx0 * l.Grad[ch, b00, 0] + ry0 * l.Grad[ch, b00, 1];
        double v = rx1 * l.Grad[ch, b10, 0] + ry0 * l.Grad[ch, b10, 1];
        double a = u + sx * (v - u);
        u = rx0 * l.Grad[ch, b01, 0] + ry1 * l.Grad[ch, b01, 1];
        v = rx1 * l.Grad[ch, b11, 0] + ry1 * l.Grad[ch, b11, 1];
        double b = u + sx * (v - u);
        return a + sy * (b - a);
    }

    /// <summary>The noise at every pixel centre mapped to user space, plus Skia's half-unit shift (what Chrome samples:
    /// under a scaling transform — the sigil's viewBox is 3.2 units across — the noise varies within a user unit).</summary>
    private static Img Turbulence(SvgNode p, int w, int h, int ox, int oy, Css.Affine2 inv, (float x, float y, float w, float h) tile)
    {
        var bf = Nums(p.Get("baseFrequency"));
        double fx = bf.Count > 0 ? bf[0] : 0, fy = bf.Count > 1 ? bf[1] : fx;
        int octaves = Math.Clamp((int)SvgRaster.Num(p.Get("numOctaves"), 1), 0, 24);
        long seed = (long)Math.Truncate(SvgRaster.Num(p.Get("seed"), 0));
        bool fractal = (p.Get("type") ?? "turbulence") == "fractalNoise";
        bool stitching = p.Get("stitchTiles") == "stitch";
        var l = Init(seed);
        var st0 = new Stitch();
        if (stitching)
        {
            if (fx != 0)
            {
                double lo = Math.Floor(tile.w * fx) / tile.w, hi = Math.Ceiling(tile.w * fx) / tile.w;
                fx = fx / lo < hi / fx ? lo : hi;
            }
            if (fy != 0)
            {
                double lo = Math.Floor(tile.h * fy) / tile.h, hi = Math.Ceiling(tile.h * fy) / tile.h;
                fy = fy / lo < hi / fy ? lo : hi;
            }
            st0.Width = (int)(tile.w * fx + 0.5);
            st0.WrapX = (int)(tile.x * fx + PerlinN + st0.Width);
            st0.Height = (int)(tile.h * fy + 0.5);
            st0.WrapY = (int)(tile.y * fy + PerlinN + st0.Height);
        }
        var img = new Img(w, h);
        var px = img.P;
        System.Threading.Tasks.Parallel.For(0, h, y =>
        {
            Span<float> col = stackalloc float[4];
            for (int x = 0; x < w; x++)
            {
                var (ux, uy) = inv.Map(ox + x + 0.5f, oy + y + 0.5f);
                ux += FilterExec.TurbulenceShift;
                uy += FilterExec.TurbulenceShift;
                for (int ch = 0; ch < 4; ch++)
                {
                    var st = st0;
                    double sum = 0, vx = ux * fx, vy = uy * fy, ratio = 1;
                    for (int o = 0; o < octaves; o++)
                    {
                        double nz = Noise2(l, ch, vx, vy, stitching, st);
                        sum += (fractal ? nz : Math.Abs(nz)) / ratio;
                        vx *= 2;
                        vy *= 2;
                        ratio *= 2;
                        if (stitching)
                        {
                            st.Width *= 2;
                            st.WrapX = 2 * st.WrapX - PerlinN;
                            st.Height *= 2;
                            st.WrapY = 2 * st.WrapY - PerlinN;
                        }
                    }
                    col[ch] = (float)Math.Clamp(fractal ? (sum + 1) / 2 : sum, 0, 1);
                }
                int i = (y * w + x) * 4;
                float a = col[3];
                px[i] = col[0] * a;
                px[i + 1] = col[1] * a;
                px[i + 2] = col[2] * a;
                px[i + 3] = a;
            }
        });
        return img;
    }

    // ── helpers ──────────────────────────────────────────────────────────────────────

    private static Dictionary<string, string>? Style(SvgNode n)
    {
        var s = n.Get("style");
        if (string.IsNullOrWhiteSpace(s))
            return null;
        var d = new Dictionary<string, string>();
        foreach (var part in s.Split(';'))
        {
            int i = part.IndexOf(':');
            if (i > 0)
                d[part[..i].Trim()] = part[(i + 1)..].Trim();
        }
        return d;
    }

    private static string? Get(SvgNode n, Dictionary<string, string>? style, string name) => style != null && style.TryGetValue(name, out var v) ? v : n.Get(name);

    private static List<float> Nums(string? s)
    {
        var r = new List<float>();
        if (s == null)
            return r;
        foreach (var part in s.Split(new[] { ' ', ',', '\t', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries))
            if (float.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out var v))
                r.Add(v);
        return r;
    }
}
