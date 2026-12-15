using BdvEngine.CanvasRaster;
using StbTrueTypeSharp;

namespace BdvEngine;

// [dom] HTML DOM interop: toDataURL (a cheap registry handle, not a base64 PNG; toBlob: WebCompat's
// Canvas2DWebExtensions), and the text machinery the DOM's
// layout (metrics, advances, kerning) and glyph atlas (Chrome-like glyph coverage) share with fillText.
public sealed partial class Canvas2D
{
    /// <summary>Bumps every time the pixels change (any draw, putImageData, resize, Invalidate).</summary>
    internal int ContentVersion => _version;

    /// <summary>
    /// JS <c>canvas.toDataURL()</c>: a URL for the canvas pixels AT THIS MOMENT, usable as <c>img.src</c> (the DOM shows that
    /// snapshot) and accepted by <c>drawImage</c> through an image element. It is a registry handle
    /// (<c>data:image/png;bdvcanvas,&lt;id&gt;</c>): no PNG encoding, and calling it again on an unchanged canvas returns the
    /// same string. (<see cref="SavePng"/> writes a real PNG file.)
    /// </summary>
    public string toDataURL(string type = "image/png", double quality = 0.92)
    {
        // [perf-canvas] 'image/jpeg' (any case): the URL shows what Chrome's JPEG of the canvas decodes to (Raster/Jpeg.cs: alpha
        // on black, Blink's quality rounding, libjpeg-turbo's encoder and decoder maths). Other types: PNG (lossless) as before.
        if (type != null && type.Equals("image/jpeg", StringComparison.OrdinalIgnoreCase))
        {
            int q = CanvasRaster.Jpeg.ChromeQuality(quality);
            if (_jpegUrl != null && _jpegVersion == _version && _jpegQuality == q && _jpegW == _w && _jpegH == _h)
                return _jpegUrl;
            var shown = new Canvas2D(Math.Max(0, _w), Math.Max(0, _h));
            if (_w > 0 && _h > 0)
            {
                CpuRead();
                var rgba = CanvasRaster.Jpeg.RoundTrip(_surface.Px, _w, _h, q);   // opaque: premultiplied = straight
                Buffer.BlockCopy(rgba, 0, shown._surface.Px, 0, rgba.Length);
                shown.Invalidate();
            }
            _jpegUrl = SnapshotUrl(shown);
            _jpegVersion = _version;
            _jpegQuality = q;
            _jpegW = _w;
            _jpegH = _h;
            return _jpegUrl;
        }
        return SnapshotUrl(this);
    }

    private static string SnapshotUrl(Canvas2D pixels)
    {
        if (WebHooks.CanvasSnapshotUrl is not { } snapshot)
            throw new InvalidOperationException(
                "Canvas2D.toDataURL needs the BdvEngine.WebCompat plugin (reference it from the game project).");
        return snapshot(pixels);
    }
    private string? _jpegUrl;
    private int _jpegVersion, _jpegQuality, _jpegW, _jpegH;

    /// <summary>[perf-canvas] The pixels <c>toDataURL('image/jpeg', quality)</c> shows, as a new canvas (Chrome's JPEG round trip).</summary>
    public Canvas2D JpegRoundTrip(double quality = 0.92)
    {
        var shown = new Canvas2D(Math.Max(0, _w), Math.Max(0, _h));
        if (_w <= 0 || _h <= 0)
            return shown;
        CpuRead();
        var rgba = CanvasRaster.Jpeg.RoundTrip(_surface.Px, _w, _h, CanvasRaster.Jpeg.ChromeQuality(quality));
        Buffer.BlockCopy(rgba, 0, shown._surface.Px, 0, rgba.Length);
        shown.Invalidate();
        return shown;
    }

    // ── shared text machinery ───────────────────────────────────────────────────

    /// <summary>Resolve a CSS family list + weight + style like the canvas <c>font</c> does (generic families, exact
    /// family names, system fonts); returns the face and whether bold / italic must be synthesised.</summary>
    internal static (FontFace face, bool synthBold, bool synthItalic) ResolveFont(IReadOnlyList<string> families, int weight, bool italic, double sizePx = 16)
    {
        var spec = new FontSpec { Families = new List<string>(families), Weight = weight, Italic = italic, SizePx = sizePx };
        ResolveFace(spec);
        return (spec.Face!, spec.SyntheticBold, spec.SyntheticItalic);
    }

    /// <summary>Forget cached lookups of <paramref name="family"/> (faces were registered for it after a lookup missed).</summary>
    internal static void ForgetFamily(string family)
    {
        lock (_faceCache)
            foreach (var k in _faceCache.Keys.Where(k => k.StartsWith(family + "|", StringComparison.OrdinalIgnoreCase)).ToList())
                _faceCache.Remove(k);
    }

    /// <summary>True when a family (non-generic) resolves to an installed face (not the default fallback).</summary>
    internal static bool FamilyExists(string family)
    {
        if (GenericFamilies.ContainsKey(family))
            return true;
        lock (_faceCache)
        {
            string key = $"{family}|400|False";
            if (!_faceCache.TryGetValue(key, out var face))
            {
                face = Fonts.Has(family) ? Fonts.Get(family) : FindExactFamily(family, 400, false) ?? Fonts.FindFamily(family, 400, false);
                _faceCache[key] = face;
            }
            return face != null;
        }
    }

    /// <summary>Font-unit metrics: (unitsPerEm, ascent, descent, lineGap) in em; typo ascent / descent fractions.</summary>
    internal static (float upm, float ascent, float descent, float lineGap) FaceMetricsEm(FontFace face)
    {
        var m = Metrics(face);
        return (m.UnitsPerEm, m.Ascent, m.Descent, m.LineGap);
    }

    /// <summary>Blink's rounded ascent / descent for a face at a size (macOS +15 % ascent hack for Times / Helvetica / Courier).</summary>
    internal static (double ascent, double descent, double lineGap) BlinkMetrics(FontFace face, double size)
    {
        var spec = new FontSpec { SizePx = size, Face = face };
        var (a, d) = BlinkAscentDescent(spec);
        var m = Metrics(face);
        double gap = Math.Floor(m.LineGap * size + 0.5);
        if (face.Family is "Times" or "Helvetica" or "Courier")
            gap = 0;
        return (a, d, gap);
    }

    /// <summary>x-height in em (OS/2 sxHeight, else the height of 'x').</summary>
    internal static unsafe float XHeightEm(FontFace face)
    {
        var info = Info(face);
        if (info == null)
            return 0.5f;
        int g = StbTrueType.stbtt_FindGlyphIndex(info, 'x');
        int x0, y0, x1, y1;
        if (g != 0 && StbTrueType.stbtt_GetGlyphBox(info, g, &x0, &y0, &x1, &y1) != 0)
            return y1 / Metrics(face).UnitsPerEm;
        return 0.5f;
    }

    /// <summary>The face that draws <paramref name="cp"/> (primary or a fallback) and its glyph index.</summary>
    internal static FontFace FaceFor(FontFace primary, int cp, out int glyph)
    {
        glyph = GlyphIndex(primary, cp);
        if (glyph != 0 || cp == ' ' || cp == 0xA0)
            return primary;
        if (ChromeFallback(primary, cp, out int cg) is { } cf)
        {
            glyph = cg;
            return cf;
        }
        foreach (var fb in Fonts.Fallbacks)
        {
            int g = GlyphIndex(fb, cp);
            if (g != 0)
            {
                glyph = g;
                return fb;
            }
        }
        return primary;
    }

    /// <summary>Advance of a glyph in em.</summary>
    internal static unsafe float AdvanceEm(FontFace face, int glyph, int cp)
    {
        if (face is VariationFace vf)
            return vf.AdvanceUnits(glyph) / Metrics(face).UnitsPerEm;
        if (face is CoreTextFace cf)
            return cf.AdvanceUnits(glyph) / cf.UnitsPerEm;
        var info = face.TtfInfo;
        if (info != null)
        {
            int a, lsb;
            StbTrueType.stbtt_GetGlyphHMetrics(info, glyph, &a, &lsb);
            return a / Metrics(face).UnitsPerEm;
        }
        if (face is AtlasFontFace af)
        {
            float em = af.AdvanceEm(cp);
            return float.IsNaN(em) ? 0.5f : em;
        }
        return 0.5f;
    }

    /// <summary>Pair kerning in em (kern table / GPOS via stb).</summary>
    internal static float KerningEm(FontFace face, int g1, int g2, int cp1, int cp2)
    {
        if (Info(face) != null)
            return KernUnits(face, g1, g2) / Metrics(face).UnitsPerEm;
        if (face is AtlasFontFace af)
            return af.KerningEm(cp1, cp2);
        return 0;
    }

    /// <summary>An atlas (pre-rendered) glyph as an A8 coverage mask at device size <paramref name="size"/>, the pen at
    /// sub-pixel x <paramref name="subX"/>: the atlas size <see cref="AtlasFontFace.SizeFor"/> picks, copied exactly when it
    /// is the requested size on a whole pixel (Chrome's own raster, for Chrome-exported atlases), else resampled
    /// bilinearly (coverage) or thresholded (SDF / MSDF). Synthetic bold / italic are not applied to atlas faces.</summary>
    /// <summary>[smoothing] Strength multiplier of the font-smoothing thickening of atlas glyphs.</summary>
    public static double AtlasSmoothing = 1.0;

    /// <summary>[smoothing] The per-edge gain (<see cref="SmoothAtlasMask"/>) matching Chrome's auto vs antialiased ink on macOS:
    /// fitted on Alegreya 400 13 / 18 px and Alegreya SC 500 28 px (+24 % / +21 % / +16 % ink), close to constant in px.</summary>
    internal static double AtlasSmoothingPx(double size) => (0.2 + 0.0012 * Math.Min(size, 100)) * Math.Clamp((size - 4) / 8, 0.3, 1);

    /// <summary>[smoothing] Thicken a coverage mask by about <paramref name="r"/> px per edge: each pixel gains r × the largest
    /// neighbouring coverage (a first-order outset; the mask grows by one pixel on every side).</summary>
    private static byte[] SmoothAtlasMask(byte[] m, ref int w, ref int h, ref int left, ref int top, double r)
    {
        int ow = w, oh = h, nw = w + 2, nh = h + 2;
        float C(int x, int y) => (uint)(x - 1) < (uint)ow && (uint)(y - 1) < (uint)oh ? m[(y - 1) * ow + x - 1] / 255f : 0;
        var o = new byte[nw * nh];
        for (int y = 0; y < nh; y++)
            for (int x = 0; x < nw; x++)
            {
                float c = C(x, y);
                float n = MathF.Max(MathF.Max(C(x - 1, y), C(x + 1, y)), MathF.Max(C(x, y - 1), C(x, y + 1)));
                float v = MathF.Min(1, c + (float)r * n);
                o[y * nw + x] = (byte)(int)(v * 255 + 0.5f);
            }
        w = nw;
        h = nh;
        left -= 1;
        top -= 1;
        return o;
    }

    private static byte[]? RasterizeAtlasGlyph(AtlasFontFace af, int cp, double size, double subX, out int w, out int h, out int left, out int top)
    {
        w = h = left = top = 0;
        var s = af.SizeFor((float)size);
        if (s == null || size <= 0 || !s.TryGetGlyph(cp, out var r) || r.W == 0 || r.H == 0 || r.Page >= s.Pages.Count)
            return null;
        var page = s.Pages[r.Page];
        var rgba = page.Rgba;
        int pw = page.Width;
        if (rgba.Length == 0)
            return null;
        double k = size / s.EmPx;
        double gx0 = r.OffsetX * k + subX, gy0 = r.OffsetY * k;   // the glyph rectangle relative to the pen on the baseline
        int x0 = (int)Math.Floor(gx0), y0 = (int)Math.Floor(gy0);
        int x1 = (int)Math.Ceiling(gx0 + r.W * k), y1 = (int)Math.Ceiling(gy0 + r.H * k);
        w = x1 - x0;
        h = y1 - y0;
        left = x0;
        top = y0;
        if (w <= 0 || h <= 0 || w > 2048 || h > 2048)
            return null;
        var mask = new byte[w * h];
        bool any = false;
        bool sdf = af.Encoding != GlyphEncoding.Coverage;
        float range = s.DistanceRange > 0 ? s.DistanceRange : 4;
        bool exact = !sdf && k == 1 && gx0 == x0 && gy0 == y0;
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                double v;
                if (exact)
                {
                    int px = r.X + x, py = r.Y + y;
                    v = px < r.X + r.W && py < r.Y + r.H ? rgba[(py * pw + px) * 4 + 3] : 0;
                }
                else
                {
                    double fx = (x0 + x + 0.5 - gx0) / k + r.X - 0.5, fy = (y0 + y + 0.5 - gy0) / k + r.Y - 0.5;
                    int ix = (int)Math.Floor(fx), iy = (int)Math.Floor(fy);
                    double tx = fx - ix, ty = fy - iy;
                    v = 0;
                    for (int q = 0; q < 4; q++)
                    {
                        int px = ix + (q & 1), py = iy + (q >> 1);
                        if (px < r.X || py < r.Y || px >= r.X + r.W || py >= r.Y + r.H)
                            continue;
                        int idx = (py * pw + px) * 4;
                        double sample = af.Encoding switch
                        {
                            GlyphEncoding.Msdf => Median(rgba[idx], rgba[idx + 1], rgba[idx + 2]),
                            GlyphEncoding.Sdf => rgba[idx],
                            _ => rgba[idx + 3],
                        };
                        v += sample * ((q & 1) == 1 ? tx : 1 - tx) * ((q >> 1) == 1 ? ty : 1 - ty);
                    }
                    if (sdf)
                        v = Math.Clamp((v / 255 - 0.5) * range / k + 0.5, 0, 1) * 255;
                }
                byte b = (byte)Math.Clamp((int)(v + 0.5), 0, 255);
                mask[y * w + x] = b;
                any |= b != 0;
            }
        return any ? mask : null;
    }

    private static Canvas2D? _glyphScratch;
    private static readonly object _glyphLock = new();

    /// <summary>
    /// Rasterise one glyph like <c>fillText</c> does (Skia AAA outline coverage, CoreText-like dilation, fake bold / italic) at
    /// device size <paramref name="size"/> with the pen at sub-pixel x <paramref name="subX"/> (0..1) on an integer baseline.
    /// Returns the A8 coverage mask and its placement relative to the pen (left, top), or null for empty glyphs.
    /// </summary>
    internal static unsafe byte[]? RasterizeGlyph(FontFace face, int glyph, int cp, double size, double subX, bool synthBold, bool synthItalic,
                                                 out int w, out int h, out int left, out int top, bool smooth = true, float strokeWidth = 0, bool strokeOnly = false)
    {
        // [dom-text] -webkit-text-stroke: the outline stroked like Skia strokes text paths (centred, miter joins, no font smoothing);
        // strokeOnly = the stroke ring alone (painted over the fill), else fill ∪ stroke (paint-order: stroke)
        if (strokeWidth > 0)
            smooth = false;
        w = h = left = top = 0;
        if (face is AtlasFontFace af)
        {
            var am = RasterizeAtlasGlyph(af, cp, size, subX, out w, out h, out left, out top);
            // [smoothing] atlases hold Chrome's grayscale (antialiased) coverage; font smoothing thickens it
            if (am != null && smooth && af.Encoding == GlyphEncoding.Coverage && AtlasSmoothing > 0)
                am = SmoothAtlasMask(am, ref w, ref h, ref left, ref top, AtlasSmoothing * AtlasSmoothingPx(size));
            return am;
        }
        var info = Info(face);
        if (info == null && face is not CoreTextFace || glyph == 0 || size <= 0)
            return null;
        float x0, y0, x1, y1;
        if (face is VariationFace vf)
        {
            if (!VariedGlyphBox(vf, glyph, out x0, out y0, out x1, out y1))
                return null;
        }
        else if (face is CoreTextFace cface)
        {
            if (!cface.Box(glyph, out x0, out y0, out x1, out y1))
                return null;
        }
        else
        {
            int ix0, iy0, ix1, iy1;
            if (StbTrueType.stbtt_GetGlyphBox(info!, glyph, &ix0, &iy0, &ix1, &iy1) == 0)
                return null;
            x0 = ix0;
            y0 = iy0;
            x1 = ix1;
            y1 = iy1;
        }
        double s = size / Metrics(face).UnitsPerEm;
        float dilate = smooth ? (float)SmoothingDilation(size) : 0;   // [smoothing] antialiased: no CoreText dilation
        float boldOutset = (float)((synthBold ? size * BoldRatio(size) : 0) + dilate);
        double pad = Math.Ceiling(boldOutset + strokeWidth) + 2;
        double skewPad = synthItalic ? Math.Ceiling(0.25 * Math.Max(Math.Abs(y0), Math.Abs(y1)) * s) : 0;
        int bx0 = (int)Math.Floor(x0 * s - pad - skewPad), bx1 = (int)Math.Ceiling(x1 * s + pad + skewPad + 1);
        int by0 = (int)Math.Floor(-y1 * s - pad), by1 = (int)Math.Ceiling(-y0 * s + pad);
        w = bx1 - bx0;
        h = by1 - by0;
        if (w <= 0 || h <= 0 || w > 2048 || h > 2048)
            return null;
        left = bx0;
        top = by0;
        lock (_glyphLock)
        {
            var c = _glyphScratch;
            if (c == null || c._w < w || c._h < h)
                c = _glyphScratch = new Canvas2D(Math.Max(w, c?._w ?? 64), Math.Max(h, c?._h ?? 64));
            else
                c.clearRect(0, 0, w, h);
            c.fillStyle = "#000";
            var path = new PathData();
            float lift = (float)(dilate / 2 * TextSmoothingLift);   // see fillText
            long pt = Dom.Prof.T();
            if (!GlyphPath(face, glyph, size, subX - bx0, -by0 - lift, Affine.Identity, synthItalic, path) || path.IsEmpty)
                return null;
            Dom.Prof.Add("gr.path", pt);
            bool bold = synthBold || dilate > 0;
            c.Draw((b, scan, ox, oy) =>
            {
                var tmp = new PathData();
                var dp = Translated(path, tmp, ox, oy);
                if (strokeWidth > 0)
                {
                    var body = dp;
                    if (bold)
                    {
                        var o2 = new PathData();
                        c._stroker.Stroke(dp, o2, boldOutset, LineCapKind.Butt, LineJoinKind.Miter, 4, 1);
                        body = new PathData();
                        body.CopyFrom(dp);
                        body.AddPath(o2, Affine.Identity);
                    }
                    var ring = new PathData();
                    c._stroker.Stroke(body, ring, strokeWidth, LineCapKind.Butt, LineJoinKind.Miter, 4, 1);
                    if (!strokeOnly)
                        ring.AddPath(body, Affine.Identity);
                    scan.FillPathText(ring, b);
                }
                else if (bold)
                {
                    long p1 = Dom.Prof.T();
                    var outline = new PathData();
                    c._stroker.Stroke(dp, outline, boldOutset, LineCapKind.Butt, LineJoinKind.Miter, 4, 1);
                    var both = new PathData();
                    both.CopyFrom(dp);
                    both.AddPath(outline, Affine.Identity);
                    Dom.Prof.Add("gr.stroke", p1);
                    p1 = Dom.Prof.T();
                    scan.FillPathText(both, b);
                    Dom.Prof.Add("gr.fill", p1);
                    Dom.Prof.Count("gr.verbs", both.VerbCount);
                }
                else
                    scan.FillPathText(dp, b);
            }, c._s.Fill);
            pt = Dom.Prof.T();
            var px = c._surface.Px;
            int cw = c._w;
            var mask = new byte[w * h];
            bool any = false;
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    byte a = px[(y * cw + x) * 4 + 3];
                    mask[y * w + x] = a;
                    any |= a != 0;
                }
            Dom.Prof.Add("gr.copy", pt);
            return any ? mask : null;
        }
    }

    /// <summary>Gaussian-blur an A8 mask the way Skia blurs shadows (σ given), growing it by the blur reach.</summary>
    internal static byte[] BlurMask(byte[] mask, int w, int h, double sigma, out int nw, out int nh, out int grow)
    {
        grow = (int)Math.Ceiling(sigma * 3) + 1;
        nw = w + 2 * grow;
        nh = h + 2 * grow;
        var big = new byte[nw * nh];
        for (int y = 0; y < h; y++)
            Buffer.BlockCopy(mask, y * w, big, (y + grow) * nw + grow, w);
        Blur.BlurInPlace(big, nw, nh, 1, sigma, sigma);
        return big;
    }
}
