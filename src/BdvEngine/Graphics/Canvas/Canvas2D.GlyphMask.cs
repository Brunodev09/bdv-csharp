using System.Numerics;
using BdvEngine.CanvasRaster;
using StbTrueTypeSharp;

namespace BdvEngine;

// [perf-text] The DOM glyph atlas's rasteriser, split so that the coverage can be computed on any thread: the main thread
// prepares a glyph (its mask box and its outline, which read the shared font tables), a worker fills the outline into an A8
// mask (per-thread stroker / scan converter, no shared state). The coverage is exactly RasterizeGlyph's: the same box, the
// same outline, the same CoreText dilation / fake bold / -webkit-text-stroke outlines and the same text scan converter
// (Scan.FillPathText); only the target differs — the coverage bytes are written straight into the mask instead of
// source-over-blending opaque black into a cleared RGBA scratch canvas (which yields alpha = coverage for every pixel, each
// row being emitted once) and copying its alpha channel out under a process-wide lock.
public sealed partial class Canvas2D
{
    /// <summary>What a worker needs to fill a prepared glyph: its outline (mask coordinates) and how it grows.</summary>
    internal struct GlyphMaskSpec
    {
        public int W, H, Left, Top;
        /// <summary>What <see cref="GlyphPath"/> needs to put the outline in mask coordinates (read on the filling thread).</summary>
        public FontFace Face;
        public int Glyph;
        public double Size, OriginX, OriginY;
        public bool Italic;
        /// <summary>Stroke the outline by this (fake bold and / or CoreText's smoothing dilation) and fill the union.</summary>
        public bool Bold;
        public float BoldOutset;
        /// <summary>-webkit-text-stroke width (device px), 0 = none; with <see cref="StrokeOnly"/> the ring alone.</summary>
        public float StrokeWidth;
        public bool StrokeOnly;
    }

    /// <summary>
    /// The main-thread half of <see cref="RasterizeGlyph"/> for outline faces: the mask's box and placement relative to the pen
    /// (and, given <paramref name="path"/>, the glyph's outline in mask coordinates: <see cref="OutlineOf"/>). False where
    /// RasterizeGlyph returns null before filling (no glyph, empty or oversized box; with a path also no outline). Atlas faces are
    /// not prepared here.
    /// </summary>
    internal static unsafe bool PrepareGlyphMask(FontFace face, int glyph, double size, double subX, bool synthBold, bool synthItalic,
                                                 bool smooth, float strokeWidth, bool strokeOnly, PathData? path, out GlyphMaskSpec spec)
    {
        spec = default;
        path?.Reset();
        if (strokeWidth > 0)
            smooth = false;
        if (face is AtlasFontFace)
            return false;
        var info = Info(face);
        if (info == null && face is not CoreTextFace || glyph == 0 || size <= 0)
            return false;
        if (!GlyphBox(face, glyph, out float x0, out float y0, out float x1, out float y1))
            return false;
        double s = size / Metrics(face).UnitsPerEm;
        float dilate = smooth ? (float)SmoothingDilation(size) : 0;
        float boldOutset = (float)((synthBold ? size * BoldRatio(size) : 0) + dilate);
        double pad = Math.Ceiling(boldOutset + strokeWidth) + 2;
        double skewPad = synthItalic ? Math.Ceiling(0.25 * Math.Max(Math.Abs(y0), Math.Abs(y1)) * s) : 0;
        int bx0 = (int)Math.Floor(x0 * s - pad - skewPad), bx1 = (int)Math.Ceiling(x1 * s + pad + skewPad + 1);
        int by0 = (int)Math.Floor(-y1 * s - pad), by1 = (int)Math.Ceiling(-y0 * s + pad);
        int w = bx1 - bx0, h = by1 - by0;
        if (w <= 0 || h <= 0 || w > 2048 || h > 2048)
            return false;
        float lift = (float)(dilate / 2 * TextSmoothingLift);
        spec = new GlyphMaskSpec
        {
            W = w,
            H = h,
            Left = bx0,
            Top = by0,
            Face = face,
            Glyph = glyph,
            Size = size,
            OriginX = subX - bx0,
            OriginY = -by0 - lift,
            Italic = synthItalic,
            Bold = synthBold || dilate > 0,
            BoldOutset = boldOutset,
            StrokeWidth = strokeWidth,
            StrokeOnly = strokeOnly,
        };
        if (path != null && !OutlineOf(spec, path))
            return false;
        return true;
    }

    /// <summary>The prepared glyph's outline in mask coordinates (into <paramref name="path"/>, reset first); false when it has
    /// none (RasterizeGlyph's null). Reads only font tables: any thread.</summary>
    internal static bool OutlineOf(in GlyphMaskSpec g, PathData path)
    {
        path.Reset();
        bool ok = g.Face is VariationFace or CoreTextFace ? GlyphPath(g.Face, g.Glyph, g.Size, g.OriginX, g.OriginY, Affine.Identity, g.Italic, path)
                                          : TtfGlyphPath(g.Face, g.Glyph, g.Size, g.OriginX, g.OriginY, g.Italic, path);
        if (!ok || path.IsEmpty)
        {
            path.Reset();
            return false;
        }
        return true;
    }

    /// <summary><see cref="GlyphPath"/> of a TrueType / CFF face with the identity matrix, step for step (the same points), compiled
    /// fully optimised from the first call (see <see cref="GlyphFiller"/>).</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private static unsafe bool TtfGlyphPath(FontFace face, int glyph, double size, double originX, double originY, bool italic, PathData dst)
    {
        var info = face.TtfInfo;
        if (info == null || glyph == 0)
            return false;
        StbTrueType.stbtt_vertex* verts = null;
        int n = StbTrueType.stbtt_GetGlyphShape(info, glyph, &verts);
        if (n <= 0 || verts == null)
            return false;
        float s = (float)(size / Metrics(face).UnitsPerEm);
        float skew = italic ? -0.25f : 0;
        var mm = Affine.Identity;
        bool open = false;
        for (int i = 0; i < n; i++)
        {
            var v = verts[i];
            switch (v.type)
            {
                case 1:
                    if (open)
                        dst.Close();
                    dst.MoveTo(P(v.x, v.y));
                    open = true;
                    break;          // vmove
                case 2:
                    dst.LineTo(P(v.x, v.y));
                    break;                                                // vline
                case 3:
                    dst.QuadTo(P(v.cx, v.cy), P(v.x, v.y));
                    break;                                 // vcurve
                case 4:
                    dst.CubicTo(P(v.cx, v.cy), P(v.cx1, v.cy1), P(v.x, v.y));
                    break;               // vcubic
            }
        }
        if (open)
            dst.Close();
        StbTrueType.stbtt_FreeShape(info, verts);
        return true;

        Vector2 P(short x, short y)
        {
            float px = x * s, py = -y * s;
            px += skew * py;
            return mm.MapF(new Vector2((float)(originX + px), (float)(originY + py)));
        }
    }

    // a glyph's box in font units (y up): the glyph header's for TrueType / CFF faces, the varied points' for variable instances —
    // cached per (face, glyph) (CFF boxes run the charstring; variable ones decode and vary the whole outline)
    private static readonly Dictionary<(FontFace, int), (float x0, float y0, float x1, float y1, bool ok)> _glyphBoxes = new();

    private static unsafe bool GlyphBox(FontFace face, int glyph, out float x0, out float y0, out float x1, out float y1)
    {
        lock (_glyphBoxes)
        {
            if (_glyphBoxes.TryGetValue((face, glyph), out var b))
            {
                x0 = b.x0;
                y0 = b.y0;
                x1 = b.x1;
                y1 = b.y1;
                return b.ok;
            }
        }
        bool ok;
        if (face is VariationFace vf)
            ok = VariedGlyphBox(vf, glyph, out x0, out y0, out x1, out y1);
        else if (face is CoreTextFace cf)
            ok = cf.Box(glyph, out x0, out y0, out x1, out y1);
        else
        {
            int ix0, iy0, ix1, iy1;
            var info = Info(face)!;
            ok = StbTrueType.stbtt_GetGlyphBox(info, glyph, &ix0, &iy0, &ix1, &iy1) != 0;
            x0 = ix0;
            y0 = iy0;
            x1 = ix1;
            y1 = iy1;
        }
        lock (_glyphBoxes)
        {
            if (_glyphBoxes.Count > 65536)
                _glyphBoxes.Clear();
            _glyphBoxes[(face, glyph)] = (x0, y0, x1, y1, ok);
        }
        return ok;
    }

    /// <summary>[perf-text] The glyph of <paramref name="cp"/> in <paramref name="face"/> (0 = none).</summary>
    internal static int GlyphIndexOf(FontFace face, int cp) => GlyphIndex(face, cp);

    /// <summary>A worker's tools for filling glyph outlines (one per thread: nothing is shared). Compiled fully optimised from
    /// the first call ([AggressiveOptimization]): glyph rasterisation is rare, hot code — under tiered compilation it stayed
    /// unoptimised (tier 0) for seconds of a game's life (a busy app keeps postponing the tier-up), 50–200× slower: the
    /// 5–15 ms glyphs of MOTHLIGHT's QA.</summary>
    internal sealed class GlyphFiller
    {
        private readonly Stroker _stroker = new();
        private readonly GlyphScan _scan = new();
        private readonly PathData _path = new(), _outline = new(), _both = new(), _o2 = new(), _body = new(), _ring = new();

        [ThreadStatic] private static GlyphFiller? _mine;
        public static GlyphFiller ForThread => _mine ??= new GlyphFiller();

        /// <summary>Fill a prepared glyph into <paramref name="mask"/> (W·H bytes, zeroed by the caller); its outline is
        /// <paramref name="path"/>, or read now when null. Returns whether any pixel is covered (RasterizeGlyph's null
        /// otherwise).</summary>
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public bool Fill(PathData? path, in GlyphMaskSpec g, byte[] mask)
        {
            if (path == null)
            {
                path = _path;
                if (!OutlineOf(g, path))
                    return false;
            }
            if (g.StrokeWidth > 0)
            {
                var body = path;
                if (g.Bold)
                {
                    _stroker.Stroke(path, _o2, g.BoldOutset, LineCapKind.Butt, LineJoinKind.Miter, 4, 1);
                    _body.CopyFrom(path);
                    _body.AddPath(_o2, Affine.Identity);
                    body = _body;
                }
                _stroker.Stroke(body, _ring, g.StrokeWidth, LineCapKind.Butt, LineJoinKind.Miter, 4, 1);
                if (!g.StrokeOnly)
                    _ring.AddPath(body, Affine.Identity);
                return _scan.Fill(_ring, mask, g.W, g.H);
            }
            if (g.Bold)
            {
                _stroker.Stroke(path, _outline, g.BoldOutset, LineCapKind.Butt, LineJoinKind.Miter, 4, 1);
                _both.CopyFrom(path);
                _both.AddPath(_outline, Affine.Identity);
                return _scan.Fill(_both, mask, g.W, g.H);
            }
            return _scan.Fill(path, mask, g.W, g.H);
        }
    }

}

public sealed partial class Canvas2D
{
    /// <summary>[perf-text] Diagnostics (sketches call it by reflection): every glyph of <paramref name="glyphs"/> at each size,
    /// quarter-pixel position and style rasterised both ways — <see cref="RasterizeGlyph"/> and prepare + <see cref="GlyphFiller"/>
    /// — compared byte for byte (box and coverage). Returns "cases mismatches oldMs newMs" and the first mismatches.</summary>
    internal static string GlyphMaskSelfTest(FontFace face, int[] glyphs, double[] sizes, bool styles)
    {
        int cases = 0, bad = 0;
        double oldMs = 0, newMs = 0;
        var sb = new System.Text.StringBuilder();
        var styleList = styles
            ? new (bool b, bool i, bool sm, float st, bool so)[] { (false, false, true, 0, false), (true, false, true, 0, false), (false, true, true, 0, false), (true, true, false, 0, false), (false, false, false, 0, false), (false, false, true, 1.5f, false), (true, false, true, 2f, true) }
            : new (bool b, bool i, bool sm, float st, bool so)[] { (false, false, true, 0, false) };
        foreach (double size in sizes)
            foreach (var (b, it, sm, st, so) in styleList)
                foreach (int g in glyphs)
                    for (int sub = 0; sub < 4; sub++)
                    {
                        cases++;
                        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                        var m0 = RasterizeGlyph(face, g, 'x', size, sub * 0.25, b, it, out int w0, out int h0, out int l0, out int tp0, sm, st, so);
                        long t1 = System.Diagnostics.Stopwatch.GetTimestamp();
                        byte[]? m1 = null;
                        int w1 = 0, h1 = 0, l1 = 0, tp1 = 0;
                        if (PrepareGlyphMask(face, g, size, sub * 0.25, b, it, sm, st, so, null, out var spec))
                        {
                            m1 = new byte[spec.W * spec.H];
                            bool any = GlyphFiller.ForThread.Fill(null, spec, m1);   // (the outline read by the filler, as the workers do)
                            w1 = spec.W;
                            h1 = spec.H;
                            l1 = spec.Left;
                            tp1 = spec.Top;
                            if (!any)
                                m1 = null;
                        }
                        long t2 = System.Diagnostics.Stopwatch.GetTimestamp();
                        oldMs += (t1 - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                        newMs += (t2 - t1) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                        bool same = (m0 == null) == (m1 == null) && (m0 == null || (w0 == w1 && h0 == h1 && l0 == l1 && tp0 == tp1 && m0.AsSpan().SequenceEqual(m1)));
                        if (!same)
                        {
                            bad++;
                            if (bad <= 8)
                            {
                                int diff = 0, maxd = 0;
                                if (m0 != null && m1 != null && m0.Length == m1.Length)
                                for (int k = 0; k < m0.Length; k++)
                                {
                                    int d = Math.Abs(m0[k] - m1[k]);
                                    if (d > 0)
                                        diff++;
                                    maxd = Math.Max(maxd, d);
                                }
                                sb.Append($"\n  MISMATCH glyph {g} {size}px sub {sub} bold {b} italic {it} smooth {sm} stroke {st}/{so}: old {(m0 == null ? "null" : $"{w0}x{h0}@{l0},{tp0}")} new {(m1 == null ? "null" : $"{w1}x{h1}@{l1},{tp1}")} px differing {diff} max {maxd}");
                            }
                        }
                    }
        return $"{cases} {bad} {oldMs:0.000} {newMs:0.000}" + sb;
    }
}

/// <summary>
/// [perf-text] The glyph scan converter: <see cref="Scan.FillPathText"/> (analytic coverage at 1/16 px vertical resolution on
/// finely flattened outlines, non-zero) operation for operation — the same flattening, band snapping, edge order (the same
/// introsort over the same comparisons), span accumulation and rounding, so the same bytes — writing the coverage straight
/// into an A8 mask, with no per-call garbage, compiled fully optimised from the first call.
/// </summary>
internal sealed class GlyphScan
{
    private struct AEdge
    {
        public float X0, Y0, X1, Y1, DxDy; public int B0, B1, Winding;
    }
    private AEdge[] _edges = new AEdge[256];
    private int _count;
    private int[] _order = new int[256];
    private int[] _active = new int[64];
    private float[] _cov = new float[64];
    private float[] _bandX = new float[64];
    private readonly ByB0 _byB0 = new();
    private byte[] _mask = Array.Empty<byte>();
    private int _w, _h;
    private bool _any;
    private const int Bands = 16;

    private sealed class ByB0 : IComparer<int>
    {
        public AEdge[] E = Array.Empty<AEdge>();
        public int Compare(int a, int b) => E[a].B0.CompareTo(E[b].B0);
    }

    /// <summary>Fill <paramref name="path"/> (non-zero) into <paramref name="mask"/> ([0, w) × [0, h), zeroed). Returns whether
    /// any pixel is covered.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    public bool Fill(PathData path, byte[] mask, int w, int h)
    {
        _mask = mask;
        _w = w;
        _h = h;
        _any = false;
        if (path.VerbCount == 0 || !path.IsFinite())
            return false;
        var (l, t, r, b) = path.Bounds();
        if (r < 0 || b < 0 || l > w || t > h)
            return false;
        _count = 0;
        int pi = 0, wi = 0;
        Vector2 moveTo = default, last = default;
        bool open = false;
        Span<Vector2> cb = stackalloc Vector2[4];
        var pts = path.Pts;
        for (int i = 0; i < path.VerbCount; i++)
        {
            switch (path.Verbs[i])
            {
                case Verb.Move:
                    if (open && last != moveTo)
                        L(last, moveTo);
                    moveTo = last = pts[pi++];
                    open = true;
                    break;
                case Verb.Line:
                    L(last, pts[pi]);
                    last = pts[pi++];
                    break;
                case Verb.Quad:
                    {
                        Vector2 c = pts[pi], e = pts[pi + 1];
                        float dev = (last - 2 * c + e).Length();
                        int n = Math.Clamp((int)MathF.Ceiling(MathF.Sqrt(dev * 4)), 1, 64);
                        var prev = last;
                        for (int k = 1; k <= n; k++)
                        {
                            var p = k == n ? e : Geom.EvalQuad(last, c, e, k / (float)n);
                            L(prev, p);
                            prev = p;
                        }
                        last = e;
                        pi += 2;
                        break;
                    }
                case Verb.Conic:
                    {
                        Vector2 c = pts[pi], e = pts[pi + 1];
                        float wt = path.Weights[wi++];
                        float dev = (last - 2 * c + e).Length();
                        int n = Math.Clamp((int)MathF.Ceiling(MathF.Sqrt(dev * 4)), 1, 64);
                        var prev = last;
                        for (int k = 1; k <= n; k++)
                        {
                            var p = k == n ? e : Geom.EvalConic(last, c, e, wt, k / (float)n);
                            L(prev, p);
                            prev = p;
                        }
                        last = e;
                        pi += 2;
                        break;
                    }
                case Verb.Cubic:
                    {
                        cb[0] = last;
                        cb[1] = pts[pi];
                        cb[2] = pts[pi + 1];
                        cb[3] = pts[pi + 2];
                        float dev = MathF.Max((cb[0] - 2 * cb[1] + cb[2]).Length(), (cb[1] - 2 * cb[2] + cb[3]).Length());
                        int n = Math.Clamp((int)MathF.Ceiling(MathF.Sqrt(dev * 6)), 1, 64);
                        var prev = last;
                        for (int k = 1; k <= n; k++)
                        {
                            var p = k == n ? cb[3] : Geom.EvalCubic(cb, k / (float)n);
                            L(prev, p);
                            prev = p;
                        }
                        last = cb[3];
                        pi += 3;
                        break;
                    }
                case Verb.Close:
                    if (open && last != moveTo)
                        L(last, moveTo);
                    last = moveTo;
                    open = false;
                    break;
            }
        }
        if (open && last != moveTo)
            L(last, moveTo);
        Walk();
        return _any;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private void L(Vector2 a, Vector2 c) => AddEdge(a.X, MathF.Floor(a.Y * 16 + 0.5f) / 16, c.X, MathF.Floor(c.Y * 16 + 0.5f) / 16);

    private void AddEdge(float x0, float y0, float x1, float y1)
    {
        int winding = 1;
        if (y0 > y1)
        {
            (x0, x1) = (x1, x0);
            (y0, y1) = (y1, y0);
            winding = -1;
        }
        float bp = Bands, inv = 1f / bp;
        int b0 = (int)MathF.Round(y0 * bp), b1 = (int)MathF.Round(y1 * bp);
        if (b0 >= b1)
            return;
        if (_count == _edges.Length)
            Array.Resize(ref _edges, _count * 2);
        _edges[_count++] = new AEdge { X0 = x0, Y0 = b0 * inv, X1 = x1, Y1 = b1 * inv, DxDy = (x1 - x0) / ((b1 - b0) * inv), B0 = b0, B1 = b1, Winding = winding };
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private void Walk()
    {
        int n = _count;
        if (n == 0)
            return;
        if (_order.Length < n)
            _order = new int[Math.Max(n, _order.Length * 2)];
        for (int i = 0; i < n; i++)
            _order[i] = i;
        var edges = _edges;
        _byB0.E = edges;
        Array.Sort(_order, 0, n, _byB0);
        if (_cov.Length < _w + 3)
            _cov = new float[_w + 3];
        const int bp = Bands;
        float bh = 1f / bp;
        int bandStart = Math.Max(0, edges[_order[0]].B0);
        int bandEnd = int.MinValue;
        for (int i = 0; i < n; i++)
            bandEnd = Math.Max(bandEnd, edges[i].B1);
        bandEnd = Math.Min(bandEnd, _h * bp);
        int next = 0, activeCount = 0;
        int rowMin = int.MaxValue, rowMax = -1;
        int curRow = bandStart / bp;
        float W = _w;
        for (int band = bandStart; band < bandEnd; band++)
        {
            int row = band / bp;
            if (row != curRow)
            {
                EmitRow(curRow, ref rowMin, ref rowMax);
                curRow = row;
            }
            while (next < n && edges[_order[next]].B0 <= band)
            {
                int ei = _order[next++];
                if (edges[ei].B1 <= band)
                    continue;
                if (activeCount == _active.Length)
                    Array.Resize(ref _active, activeCount * 2);
                _active[activeCount++] = ei;
            }
            int k = 0;
            for (int i = 0; i < activeCount; i++)
            if (edges[_active[i]].B1 > band)
                _active[k++] = _active[i];
            activeCount = k;
            if (activeCount == 0)
            {
                if (next >= n)
                    break;
                continue;
            }
            float yTop = band * bh, yBot = yTop + bh;
            if (_bandX.Length < activeCount * 2)
                _bandX = new float[activeCount * 4];
            var bx = _bandX;
            for (int i = 0; i < activeCount; i++)
            {
                ref var e = ref edges[_active[i]];
                bx[i * 2] = e.X0 + (yTop - e.Y0) * e.DxDy;
                bx[i * 2 + 1] = e.X0 + (yBot - e.Y0) * e.DxDy;
            }
            for (int i = 1; i < activeCount; i++)
            {
                int v = _active[i];
                float xt = bx[i * 2], xb = bx[i * 2 + 1];
                float m = xt + xb;
                int j = i - 1;
                while (j >= 0 && bx[j * 2] + bx[j * 2 + 1] > m)
                {
                    _active[j + 1] = _active[j];
                    bx[(j + 1) * 2] = bx[j * 2];
                    bx[(j + 1) * 2 + 1] = bx[j * 2 + 1];
                    j--;
                }
                _active[j + 1] = v;
                bx[(j + 1) * 2] = xt;
                bx[(j + 1) * 2 + 1] = xb;
            }
            int w = 0;
            int li = -1;
            for (int i = 0; i < activeCount; i++)
            {
                bool wasIn = w != 0;
                w += edges[_active[i]].Winding;
                bool isIn = w != 0;
                if (!wasIn && isIn)
                    li = i;
                else if (wasIn && !isIn)
                {
                    Span(bx[li * 2], bx[li * 2 + 1], bx[i * 2], bx[i * 2 + 1], W, bh, ref rowMin, ref rowMax);
                    li = -1;
                }
            }
            if (li >= 0)
                Span(bx[li * 2], bx[li * 2 + 1], W, W, W, bh, ref rowMin, ref rowMax);
        }
        EmitRow(curRow, ref rowMin, ref rowMax);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private void Span(float lt, float lb, float rt, float rb, float W, float bh, ref int rowMin, ref int rowMax)
    {
        lt = Math.Clamp(lt, 0, W);
        lb = Math.Clamp(lb, 0, W);
        rt = Math.Clamp(rt, 0, W);
        rb = Math.Clamp(rb, 0, W);
        Accum(lt, lb, bh, ref rowMin, ref rowMax);
        Accum(rt, rb, -bh, ref rowMin, ref rowMax);
    }

    /// <summary>font-rs style signed-area accumulation of one band-edge (x from xa at band top to xb at bottom).</summary>
    private void Accum(float xa, float xb, float d, ref int rowMin, ref int rowMax)
    {
        var a = _cov;
        float x0 = MathF.Min(xa, xb), x1 = MathF.Max(xa, xb);
        float x0floor = MathF.Floor(x0);
        int x0i = (int)x0floor;
        float x1ceil = MathF.Ceiling(x1);
        int x1i = (int)x1ceil;
        if (x0i < rowMin)
            rowMin = x0i;
        if (x1i + 1 > rowMax)
            rowMax = x1i + 1;
        if (x1i <= x0i + 1)
        {
            float xmf = 0.5f * (xa + xb) - x0floor;
            a[x0i] += d - d * xmf;
            a[x0i + 1] += d * xmf;
        }
        else
        {
            float s = 1f / (x1 - x0);
            float x0f = x0 - x0floor;
            float a0 = 0.5f * s * (1 - x0f) * (1 - x0f);
            float x1f = x1 - x1ceil + 1;
            float am = 0.5f * s * x1f * x1f;
            a[x0i] += d * a0;
            if (x1i == x0i + 2)
                a[x0i + 1] += d * (1 - a0 - am);
            else
            {
                float a1 = s * (1.5f - x0f);
                a[x0i + 1] += d * (a1 - a0);
                for (int xi = x0i + 2; xi < x1i - 1; xi++)
                    a[xi] += d * s;
                float a2 = a1 + (x1i - x0i - 3) * s;
                a[x1i - 1] += d * (1 - a2 - am);
            }
            a[x1i] += d * am;
        }
    }

    private void EmitRow(int row, ref int rowMin, ref int rowMax)
    {
        if (rowMax < rowMin)
            return;
        int x0 = Math.Max(0, rowMin), x1 = Math.Min(_w, rowMax);
        float acc = 0;
        var cov = _cov;
        for (int x = rowMin; x < x0; x++)
        {
            acc += cov[x];
            cov[x] = 0;
        }
        int count = x1 - x0;
        bool inside = count > 0 && row >= 0 && row < _h;
        int o = row * _w + x0;
        for (int i = 0; i < count; i++)
        {
            acc += cov[x0 + i];
            cov[x0 + i] = 0;
            float c = MathF.Abs(acc);
            if (c > 1)
                c = 1;
            byte v = (byte)(int)(c * 255f + 0.5f);
            if (inside && v != 0)
            {
                _mask[o + i] = v;
                _any = true;
            }
        }
        for (int x = x1; x <= rowMax && x < cov.Length; x++)
            cov[x] = 0;
        rowMin = int.MaxValue;
        rowMax = -1;
    }
}
