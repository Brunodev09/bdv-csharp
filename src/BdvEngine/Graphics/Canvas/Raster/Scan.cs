using System.Numerics;
using System.Runtime.CompilerServices;

namespace BdvEngine.CanvasRaster;

/// <summary>
/// Anti-aliased scan conversion with Skia's semantics:
/// <list type="bullet">
/// <item>SAA — Skia's supersampler (SkScan_AntiPath): 4×4 samples, fixed-point edges (SkEdge forward differencing),
/// SuperBlitter alpha accumulation. Bit-exact port.</item>
/// <item>AAA — analytic coverage (SkScan_AAAPath): edges snapped to ¼ px vertically, exact trapezoid area per ¼-px band.</item>
/// <item>antifilldot8 (fillRect), AntiFrameRect (strokeRect), non-AA rects (drawImage), AA hairlines (width ≤ 1).</item>
/// </list>
/// Chrome picks AAA when <c>countPoints &lt; max(w, h)/2 − 10</c> or the path is a rect, else SAA.
/// </summary>
internal sealed class Scan
{
    private const int SHIFT = 2, SCALE = 1 << SHIFT, MASK = SCALE - 1;
    private const int MaxCoeffShift = 6;

    public int Width, Height;   // device bounds
    /// <summary>Clip rect for edge clipping (canvas bounds, or the AA clip's bounds) and SkAAClip drawing mode.</summary>
    public int ClipL, ClipT, ClipR = int.MaxValue, ClipB = int.MaxValue;
    public bool ForceRle;
    private readonly Aaa _analytic = new();

    // ── shared edge storage ─────────────────────────────────────────────────────

    private struct SEdge
    {
        public int X, DX, FirstY, LastY, Winding;
    }
    private SEdge[] _sedges = new SEdge[256];
    private int _sedgeCount;

    private struct AEdge
    {
        public float X0, Y0, X1, Y1, DxDy; public int B0, B1, Winding;
    }
    private int _bands = 4;   // AAA vertical resolution (bands per pixel): 4 like Skia, 16 for text
    private AEdge[] _aedges = new AEdge[256];
    private int _aedgeCount;

    private readonly Vector2[] _tmp = new Vector2[80];

    public static bool ShouldUseAAA(PathData path)
    {
        if (path.IsRect(out _, out _, out _, out _))
            return true;
        var (l, t, r, b) = path.Bounds();
        return path.PtCount < MathF.Max(r - l, b - t) / 2 - 10;
    }

    // ── fixed-point helpers (SkFixed / SkFDot6) ─────────────────────────────────

    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static int FDot6Round(int x) => (x + 32) >> 6;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static int FDot6ToFixed(int x) => x << 10;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static int FixedMul(int a, int b) => (int)(((long)a * b) >> 16);
    private static int FDot6Div(int a, int b)
    {
        if (b == 0)
            return a >= 0 ? int.MaxValue : int.MinValue;
        if ((short)a == a)
            return (a << 16) / b;
        long v = ((long)a << 16) / b;
        return (int)Math.Clamp(v, int.MinValue, int.MaxValue);
    }
    private static int CheapDistance(int dx, int dy)
    {
        dx = Math.Abs(dx);
        dy = Math.Abs(dy);
        return dx > dy ? dx + (dy >> 1) : dy + (dx >> 1);
    }
    private static int DiffToShift(int dx, int dy, int shiftAA)
    {
        int dist = CheapDistance(dx, dy);
        dist = (dist + (1 << 4)) >> (3 + shiftAA);
        return (32 - BitOperations.LeadingZeroCount((uint)dist)) >> 1;
    }
    private static int ToFDot6(float v, int shift) => (int)(v * (float)(1 << (shift + 6)));

    // ════════════════════════════════════════════════════════════════════════════
    //  Edge building (SkEdgeBuilder): lines, quads, conics (→ quads, tol ¼), cubics
    // ════════════════════════════════════════════════════════════════════════════

    private bool _aaa;

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private void BuildEdges(PathData path, bool aaa)
    {
        _aaa = aaa;
        _sedgeCount = 0;
        _aedgeCount = 0;
        int pi = 0, wi = 0;
        Vector2 moveTo = default, last = default;
        bool open = false;
        Span<Vector2> mono = stackalloc Vector2[10];
        for (int i = 0; i < path.VerbCount; i++)
        {
            switch (path.Verbs[i])
            {
                case Verb.Move:
                    if (open && last != moveTo)
                        AddLine(last, moveTo);
                    moveTo = last = path.Pts[pi++];
                    open = true;
                    break;
                case Verb.Line:
                    AddLine(last, path.Pts[pi]);
                    last = path.Pts[pi++];
                    break;
                case Verb.Quad:
                    {
                        Span<Vector2> q = stackalloc Vector2[3] { last, path.Pts[pi], path.Pts[pi + 1] };
                        int n = Geom.ChopQuadAtYExtrema(q, mono);
                        for (int k = 0; k <= n; k++)
                            AddQuad(mono.Slice(k * 2, 3));
                        last = path.Pts[pi + 1];
                        pi += 2;
                        break;
                    }
                case Verb.Conic:
                    {
                        var w = path.Weights[wi++];
                        int qn = Geom.ConicToQuads(last, path.Pts[pi], path.Pts[pi + 1], w, 0.25f, _tmp);
                        for (int qi = 0; qi < qn; qi++)
                        {
                            int n = Geom.ChopQuadAtYExtrema(_tmp.AsSpan(qi * 2, 3), mono);
                            for (int k = 0; k <= n; k++)
                                AddQuad(mono.Slice(k * 2, 3));
                        }
                        last = path.Pts[pi + 1];
                        pi += 2;
                        break;
                    }
                case Verb.Cubic:
                    {
                        Span<Vector2> c = stackalloc Vector2[4] { last, path.Pts[pi], path.Pts[pi + 1], path.Pts[pi + 2] };
                        int n = Geom.ChopCubicAtYExtrema(c, mono);
                        for (int k = 0; k <= n; k++)
                            AddCubic(mono.Slice(k * 3, 4));
                        last = path.Pts[pi + 2];
                        pi += 3;
                        break;
                    }
                case Verb.Close:
                    if (open && last != moveTo)
                        AddLine(last, moveTo);
                    last = moveTo;
                    open = false;
                    break;
            }
        }
        if (open && last != moveTo)
            AddLine(last, moveTo);
    }

    private void AddLine(Vector2 p0, Vector2 p1)
    {
        if (_aaa)
        {
            int x0 = (int)(p0.X * 256f), y0 = (int)(p0.Y * 256f), x1 = (int)(p1.X * 256f), y1 = (int)(p1.Y * 256f);
            AddAEdge(x0 / 256f, SnapQuarter(y0 / 256f), x1 / 256f, SnapQuarter(y1 / 256f));
            return;
        }
        int fx0 = ToFDot6(p0.X, SHIFT), fy0 = ToFDot6(p0.Y, SHIFT), fx1 = ToFDot6(p1.X, SHIFT), fy1 = ToFDot6(p1.Y, SHIFT);
        AddSEdgeFDot6(fx0, fy0, fx1, fy1);
    }

    private static float SnapQuarter(float y) => MathF.Floor(y * 4f + 0.5f) * 0.25f;

    private void AddSEdgeFDot6(int x0, int y0, int x1, int y1)
    {
        int winding = 1;
        if (y0 > y1)
        {
            (x0, x1) = (x1, x0);
            (y0, y1) = (y1, y0);
            winding = -1;
        }
        int top = FDot6Round(y0), bot = FDot6Round(y1);
        if (top == bot)
            return;
        int slope = FDot6Div(x1 - x0, y1 - y0);
        int dy = (top << 6) + 32 - y0;
        if (_sedgeCount == _sedges.Length)
            Array.Resize(ref _sedges, _sedgeCount * 2);
        _sedges[_sedgeCount++] = new SEdge { X = FDot6ToFixed(x0 + FixedMul(slope, dy)), DX = slope, FirstY = top, LastY = bot - 1, Winding = winding };
    }

    /// <summary>SkEdge::updateLine from 16.16 fixed (super-res) coordinates.</summary>
    private void AddSEdgeFixed(int x0, int y0, int x1, int y1, int winding)
    {
        y0 >>= 10;
        y1 >>= 10;
        int top = FDot6Round(y0), bot = FDot6Round(y1);
        if (top == bot)
            return;
        x0 >>= 10;
        x1 >>= 10;
        int slope = FDot6Div(x1 - x0, y1 - y0);
        int dy = (top << 6) + 32 - y0;
        if (_sedgeCount == _sedges.Length)
            Array.Resize(ref _sedges, _sedgeCount * 2);
        _sedges[_sedgeCount++] = new SEdge { X = FDot6ToFixed(x0 + FixedMul(slope, dy)), DX = slope, FirstY = top, LastY = bot - 1, Winding = winding };
    }

    private void AddAEdge(float x0, float y0, float x1, float y1)
    {
        int winding = 1;
        if (y0 > y1)
        {
            (x0, x1) = (x1, x0);
            (y0, y1) = (y1, y0);
            winding = -1;
        }
        AddAEdgeOriented(x0, y0, x1, y1, winding);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private void AddQuad(ReadOnlySpan<Vector2> pts)
    {
        // SkQuadraticEdge::setQuadraticWithoutUpdate(pts, shift = 2)
        const int shiftIn = SHIFT;
        int x0 = ToFDot6(pts[0].X, shiftIn), y0 = ToFDot6(pts[0].Y, shiftIn);
        int x1 = ToFDot6(pts[1].X, shiftIn), y1 = ToFDot6(pts[1].Y, shiftIn);
        int x2 = ToFDot6(pts[2].X, shiftIn), y2 = ToFDot6(pts[2].Y, shiftIn);
        int winding = 1;
        if (y0 > y2)
        {
            (x0, x2) = (x2, x0);
            (y0, y2) = (y2, y0);
            winding = -1;
        }
        int top = FDot6Round(y0), bot = FDot6Round(y2);
        if (top == bot)
            return;
        int dx = ((x1 << 1) - x0 - x2) >> 2;
        int dy = ((y1 << 1) - y0 - y2) >> 2;
        int shift = DiffToShift(dx, dy, shiftIn);
        if (shift == 0)
            shift = 1;
        else if (shift > MaxCoeffShift)
            shift = MaxCoeffShift;
        int count = 1 << shift;
        int curveShift = shift - 1;
        int A = FDot6ToFixed(x0 - x1 - x1 + x2) >> 1, B = FDot6ToFixed(x1 - x0);
        int qx = FDot6ToFixed(x0), qdx = B + (A >> shift), qddx = A >> (shift - 1);
        A = FDot6ToFixed(y0 - y1 - y1 + y2) >> 1;
        B = FDot6ToFixed(y1 - y0);
        int qy = FDot6ToFixed(y0), qdy = B + (A >> shift), qddy = A >> (shift - 1);
        int lastX = FDot6ToFixed(x2), lastY = FDot6ToFixed(y2);

        if (!_aaa)
        {
            int oldx = qx, oldy = qy;
            while (count > 0)
            {
                int newx, newy;
                if (--count > 0)
                {
                    newx = oldx + (qdx >> curveShift);
                    qdx += qddx;
                    newy = oldy + (qdy >> curveShift);
                    qdy += qddy;
                }
                else
                {
                    newx = lastX;
                    newy = lastY;
                }
                AddSEdgeFixed(oldx, oldy, newx, newy, winding);
                oldx = newx;
                oldy = newy;
            }
            return;
        }
        // AAA: values >> 2 into pixel space, snapped like SkAnalyticQuadraticEdge::updateQuadratic.
        qx >>= SHIFT;
        qy >>= SHIFT;
        qdx >>= SHIFT;
        qdy >>= SHIFT;
        qddx >>= SHIFT;
        qddy >>= SHIFT;
        lastX >>= SHIFT;
        lastY >>= SHIFT;
        qy = SnapYFixed(qy);
        lastY = SnapYFixed(lastY);
        int snappedX = qx, snappedY = qy;
        int ox = qx, oy = qy;
        while (count > 0)
        {
            int newx, newy, nsx, nsy;
            if (--count > 0)
            {
                newx = ox + (qdx >> curveShift);
                newy = oy + (qdy >> curveShift);
                if (Math.Abs(qdy >> curveShift) >= (1 << 16) * 2)
                {
                    int diffY = (newy - snappedY) >> 10;
                    int slope = diffY != 0 ? FDot6Div((newx - snappedX) >> 10, diffY) : int.MaxValue;
                    nsy = Math.Min(lastY, (newy + 0x8000) & ~0xFFFF);
                    nsx = slope == int.MaxValue ? newx : newx - FixedMul(slope, newy - nsy);
                }
                else
                {
                    nsy = Math.Min(lastY, SnapYFixed(newy));
                    nsx = newx;
                }
                qdx += qddx;
                qdy += qddy;
            }
            else
            {
                newx = lastX;
                newy = lastY;
                nsy = newy;
                nsx = newx;
            }
            if (nsy != snappedY)
                AddAEdgeOriented(snappedX / 65536f, snappedY / 65536f, nsx / 65536f, nsy / 65536f, winding);
            snappedX = nsx;
            snappedY = nsy;
            ox = newx;
            oy = newy;
        }
    }

    private static int SnapYFixed(int y) => (int)(((uint)y + (0x10000 >> (SHIFT + 1))) >> (16 - SHIFT) << (16 - SHIFT));

    private void AddAEdgeOriented(float x0, float y0, float x1, float y1, int winding)
    {
        // y0 <= y1 already (monotonic, snapped to the band grid); winding carries the original direction
        float bp = _bands, inv = 1f / bp;
        int b0 = (int)MathF.Round(y0 * bp), b1 = (int)MathF.Round(y1 * bp);
        if (b0 >= b1)
            return;
        if (_aedgeCount == _aedges.Length)
            Array.Resize(ref _aedges, _aedgeCount * 2);
        // keep the true line through (x0,y0)-(x1,y1) evaluated on the snapped band rows
        _aedges[_aedgeCount++] = new AEdge { X0 = x0, Y0 = b0 * inv, X1 = x1, Y1 = b1 * inv, DxDy = (x1 - x0) / ((b1 - b0) * inv), B0 = b0, B1 = b1, Winding = winding };
    }

    /// <summary>Text glyphs: analytic coverage at 1/16 px vertical resolution on finely flattened outlines (close to
    /// CoreText/FreeType exact-area glyph masks). Non-zero fill.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    public void FillPathText(PathData path, Blitter blitter)
    {
        if (path.VerbCount == 0 || !path.IsFinite())
            return;
        var (l, t, r, b) = path.Bounds();
        if (r < 0 || b < 0 || l > Width || t > Height)
            return;
        _aaa = true;
        _bands = 16;
        _sedgeCount = 0;
        _aedgeCount = 0;
        int pi = 0, wi = 0;
        Vector2 moveTo = default, last = default;
        bool open = false;
        void L(Vector2 a, Vector2 c) => AddAEdge(a.X, MathF.Floor(a.Y * 16 + 0.5f) / 16, c.X, MathF.Floor(c.Y * 16 + 0.5f) / 16);
        Span<Vector2> cb = stackalloc Vector2[4];
        for (int i = 0; i < path.VerbCount; i++)
        {
            switch (path.Verbs[i])
            {
                case Verb.Move:
                    if (open && last != moveTo)
                        L(last, moveTo);
                    moveTo = last = path.Pts[pi++];
                    open = true;
                    break;
                case Verb.Line:
                    L(last, path.Pts[pi]);
                    last = path.Pts[pi++];
                    break;
                case Verb.Quad:
                    {
                        Vector2 c = path.Pts[pi], e = path.Pts[pi + 1];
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
                        Vector2 c = path.Pts[pi], e = path.Pts[pi + 1];
                        float w = path.Weights[wi++];
                        float dev = (last - 2 * c + e).Length();
                        int n = Math.Clamp((int)MathF.Ceiling(MathF.Sqrt(dev * 4)), 1, 64);
                        var prev = last;
                        for (int k = 1; k <= n; k++)
                        {
                            var p = k == n ? e : Geom.EvalConic(last, c, e, w, k / (float)n);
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
                        cb[1] = path.Pts[pi];
                        cb[2] = path.Pts[pi + 1];
                        cb[3] = path.Pts[pi + 2];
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
        WalkAAA(false, blitter);
        _bands = 4;
    }

    private static int CubicDeltaFromLine(int a, int b, int c, int d)
    {
        int oneThird = ((a * 8 - b * 15 + 6 * c + d) * 19) >> 9;
        int twoThird = ((a + 6 * b - c * 15 + d * 8) * 19) >> 9;
        return Math.Max(Math.Abs(oneThird), Math.Abs(twoThird));
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private void AddCubic(ReadOnlySpan<Vector2> pts)
    {
        const int shiftIn = SHIFT;
        int x0 = ToFDot6(pts[0].X, shiftIn), y0 = ToFDot6(pts[0].Y, shiftIn);
        int x1 = ToFDot6(pts[1].X, shiftIn), y1 = ToFDot6(pts[1].Y, shiftIn);
        int x2 = ToFDot6(pts[2].X, shiftIn), y2 = ToFDot6(pts[2].Y, shiftIn);
        int x3 = ToFDot6(pts[3].X, shiftIn), y3 = ToFDot6(pts[3].Y, shiftIn);
        int winding = 1;
        if (y0 > y3)
        {
            (x0, x3) = (x3, x0);
            (x1, x2) = (x2, x1);
            (y0, y3) = (y3, y0);
            (y1, y2) = (y2, y1);
            winding = -1;
        }
        int top = FDot6Round(y0), bot = FDot6Round(y3);
        if (top == bot)
            return;
        int ddx = CubicDeltaFromLine(x0, x1, x2, x3), ddy = CubicDeltaFromLine(y0, y1, y2, y3);
        int shift = DiffToShift(ddx, ddy, 2) + 1;
        if (shift > MaxCoeffShift)
            shift = MaxCoeffShift;
        int upShift = 6, downShift = shift + upShift - 10;
        if (downShift < 0)
        {
            downShift = 0;
            upShift = 10 - shift;
        }
        int count = -(1 << shift);   // SkLeftShift(-1, shift)
        int B = (3 * (x1 - x0)) << upShift, C = (3 * (x0 - x1 - x1 + x2)) << upShift, D = (x3 + 3 * (x1 - x2) - x0) << upShift;
        int cx = FDot6ToFixed(x0), cdx = B + (C >> shift) + (D >> 2 * shift), cddx = 2 * C + ((3 * D) >> (shift - 1)), cdddx = (3 * D) >> (shift - 1);
        B = (3 * (y1 - y0)) << upShift;
        C = (3 * (y0 - y1 - y1 + y2)) << upShift;
        D = (y3 + 3 * (y1 - y2) - y0) << upShift;
        int cy = FDot6ToFixed(y0), cdy = B + (C >> shift) + (D >> 2 * shift), cddy = 2 * C + ((3 * D) >> (shift - 1)), cdddy = (3 * D) >> (shift - 1);
        int lastX = FDot6ToFixed(x3), lastY = FDot6ToFixed(y3);
        int ddshift = shift, dshift = downShift;

        if (_aaa)
        {
            cx >>= SHIFT;
            cy >>= SHIFT;
            cdx >>= SHIFT;
            cdy >>= SHIFT;
            cddx >>= SHIFT;
            cddy >>= SHIFT;
            cdddx >>= SHIFT;
            cdddy >>= SHIFT;
            lastX >>= SHIFT;
            lastY >>= SHIFT;
            cy = SnapYFixed(cy);
            lastY = SnapYFixed(lastY);
        }
        int oldx = cx, oldy = cy, snappedY = cy;
        while (count < 0)
        {
            int newx, newy;
            if (++count < 0)
            {
                newx = oldx + (cdx >> dshift);
                cdx += cddx >> ddshift;
                cddx += cdddx;
                newy = oldy + (cdy >> dshift);
                cdy += cddy >> ddshift;
                cddy += cdddy;
            }
            else
            {
                newx = lastX;
                newy = lastY;
            }
            if (newy < oldy)
                newy = oldy;
            if (!_aaa)
                AddSEdgeFixed(oldx, oldy, newx, newy, winding);
            else
            {
                int nsy = SnapYFixed(newy);
                if (lastY < nsy)
                {
                    nsy = lastY;
                    count = 0;
                }
                if (nsy != snappedY)
                    AddAEdgeOriented(oldx / 65536f, snappedY / 65536f, newx / 65536f, nsy / 65536f, winding);
                snappedY = nsy;
            }
            oldx = newx;
            oldy = newy;
        }
    }

    // ════════════════════════════════════════════════════════════════════════════
    //  Path fill entry
    // ════════════════════════════════════════════════════════════════════════════

    /// <summary>Fill a device-space path with AA (AAA or SAA per Skia's heuristic).</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    public void FillPath(PathData path, bool evenOdd, Blitter blitter, bool forceSaa = false)
    {
        if (path.VerbCount == 0 || !path.IsFinite())
            return;
        var (l, t, r, b) = path.Bounds();
        if (r < 0 || b < 0 || l > Width || t > Height)
            return;
        if (forceSaa)
        {
            BuildEdges(path, false);
            WalkSAA(evenOdd, blitter);
            return;
        }
        // Current Skia (Chrome) has a single AA path rasteriser: analytic AA.
        _analytic.Fill(path, evenOdd, Math.Max(0, ClipL), Math.Max(0, ClipT), Math.Min(Width, ClipR), Math.Min(Height, ClipB), ForceRle, blitter);
    }

    // ════════════════════════════════════════════════════════════════════════════
    //  SAA: walk edges at 4× resolution, SuperBlitter accumulation
    // ════════════════════════════════════════════════════════════════════════════

    private int[] _order = new int[256];
    private int[] _active = new int[64];
    private int[] _rowAcc = new int[64];
    private byte[] _rowAlpha = new byte[64];
    private int _rowMin, _rowMax, _rowY;

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private void WalkSAA(bool evenOdd, Blitter blitter)
    {
        int n = _sedgeCount;
        if (n == 0)
            return;
        if (_order.Length < n)
            _order = new int[Math.Max(n, _order.Length * 2)];
        for (int i = 0; i < n; i++)
            _order[i] = i;
        var edges = _sedges;
        Array.Sort(_order, 0, n, Comparer<int>.Create((a, b) =>
        {
            int c = edges[a].FirstY.CompareTo(edges[b].FirstY);
            return c != 0 ? c : edges[a].X.CompareTo(edges[b].X);
        }));
        int superH = Height << SHIFT, superW = Width << SHIFT;
        if (_rowAcc.Length < Width + 2)
        {
            _rowAcc = new int[Width + 2];
            _rowAlpha = new byte[Width + 2];
        }
        _rowY = int.MinValue;
        _rowMin = int.MaxValue;
        _rowMax = -1;

        int startY = Math.Max(0, edges[_order[0]].FirstY);
        int maxY = int.MinValue;
        for (int i = 0; i < n; i++)
            maxY = Math.Max(maxY, edges[i].LastY);
        maxY = Math.Min(maxY, superH - 1);
        int next = 0, activeCount = 0;
        int windingMask = evenOdd ? 1 : -1;
        // edges starting above the clip: advance them to startY
        for (int y = startY; y <= maxY; y++)
        {
            while (next < n && edges[_order[next]].FirstY <= y)
            {
                int ei = _order[next++];
                ref var e = ref edges[ei];
                if (e.LastY < y)
                    continue;
                if (e.FirstY < y)
                {
                    e.X += e.DX * (y - e.FirstY);
                    e.FirstY = y;
                }
                if (activeCount == _active.Length)
                    Array.Resize(ref _active, activeCount * 2);
                _active[activeCount++] = ei;
            }
            if (activeCount == 0)
            {
                if (next >= n)
                    break;
                continue;
            }
            // insertion sort active edges by X
            for (int i = 1; i < activeCount; i++)
            {
                int v = _active[i];
                int x = edges[v].X;
                int j = i - 1;
                while (j >= 0 && edges[_active[j]].X > x)
                {
                    _active[j + 1] = _active[j];
                    j--;
                }
                _active[j + 1] = v;
            }
            int w = 0, left = 0;
            for (int i = 0; i < activeCount; i++)
            {
                ref var e = ref edges[_active[i]];
                int x = (e.X + 0x8000) >> 16;
                if ((w & windingMask) == 0)
                    left = x;
                w += e.Winding;
                if ((w & windingMask) == 0)
                {
                    int l = Math.Max(left, 0), r = Math.Min(x, superW);
                    if (r > l)
                        SuperBlitH(l, y, r - l, blitter);
                }
            }
            if ((w & windingMask) != 0)
            {
                int l = Math.Max(left, 0), r = superW;
                if (r > l)
                    SuperBlitH(l, y, r - l, blitter);
            }
            // advance / retire
            int k = 0;
            for (int i = 0; i < activeCount; i++)
            {
                int ei = _active[i];
                ref var e = ref edges[ei];
                if (e.LastY == y)
                    continue;
                e.X += e.DX;
                _active[k++] = ei;
            }
            activeCount = k;
        }
        FlushRow(blitter);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private void SuperBlitH(int x, int y, int width, Blitter blitter)
    {
        int iy = y >> SHIFT;
        if (iy != _rowY)
        {
            FlushRow(blitter);
            _rowY = iy;
        }
        int start = x, stop = x + width;
        int fb = start & MASK, fe = stop & MASK;
        int n = (stop >> SHIFT) - (start >> SHIFT) - 1;
        if (n < 0)
        {
            fb = fe - fb;
            n = 0;
            fe = 0;
        }
        else
        {
            if (fb == 0)
                n += 1;
            else
                fb = SCALE - fb;
        }
        int maxValue = (1 << (8 - SHIFT)) - (((y & MASK) + 1) >> SHIFT);
        int px = x >> SHIFT;
        int startAlpha = fb << (8 - 2 * SHIFT), stopAlpha = fe << (8 - 2 * SHIFT);
        int first = px, last = px;
        var acc = _rowAcc;
        if (startAlpha != 0)
        {
            int tmp = acc[px] + startAlpha;
            acc[px] = tmp - (tmp >> 8);
            px++;
        }
        for (int i = 0; i < n; i++, px++)
        {
            int a = acc[px] + maxValue;
            acc[px] = a - (a >> 8);
        }
        if (stopAlpha != 0)
        {
            acc[px] += stopAlpha;
            last = px;
        }
        else
            last = px - 1;
        if (first < _rowMin)
            _rowMin = first;
        if (last > _rowMax)
            _rowMax = last;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private void FlushRow(Blitter blitter)
    {
        if (_rowMax >= _rowMin && _rowY >= 0)
        {
            int count = _rowMax - _rowMin + 1;
            for (int i = 0; i < count; i++)
            {
                int v = _rowAcc[_rowMin + i];
                _rowAlpha[i] = (byte)(v > 255 ? 255 : v);
                _rowAcc[_rowMin + i] = 0;
            }
            blitter.BlitAntiRow(_rowY, _rowMin, count, _rowAlpha.AsSpan(0, count));
        }
        else if (_rowMax >= _rowMin)
        {
            for (int i = _rowMin; i <= _rowMax; i++)
                _rowAcc[i] = 0;
        }
        _rowMin = int.MaxValue;
        _rowMax = -1;
    }

    // ════════════════════════════════════════════════════════════════════════════
    //  AAA: exact area per ¼-px band of the snapped edges
    // ════════════════════════════════════════════════════════════════════════════

    private float[] _cov = new float[64];
    private float[] _bandX = new float[64];

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private void WalkAAA(bool evenOdd, Blitter blitter)
    {
        int n = _aedgeCount;
        if (n == 0)
            return;
        if (_order.Length < n)
            _order = new int[Math.Max(n, _order.Length * 2)];
        for (int i = 0; i < n; i++)
            _order[i] = i;
        var edges = _aedges;
        Array.Sort(_order, 0, n, Comparer<int>.Create((a, b) => edges[a].B0.CompareTo(edges[b].B0)));
        if (_cov.Length < Width + 3)
        {
            _cov = new float[Width + 3];
            _rowAlpha = new byte[Width + 3];
        }
        int bp = _bands;
        float bh = 1f / bp;
        int bandStart = Math.Max(0, edges[_order[0]].B0);
        int bandEnd = int.MinValue;
        for (int i = 0; i < n; i++)
            bandEnd = Math.Max(bandEnd, edges[i].B1);
        bandEnd = Math.Min(bandEnd, Height * bp);
        int next = 0, activeCount = 0;
        int rowMin = int.MaxValue, rowMax = -1;
        int curRow = bandStart / bp;
        float W = Width;
        for (int band = bandStart; band < bandEnd; band++)
        {
            int row = band / bp;
            if (row != curRow)
            {
                EmitCoverageRow(curRow, ref rowMin, ref rowMax, blitter);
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
            // drop finished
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
            for (int i = 0; i < activeCount; i++)
            {
                ref var e = ref edges[_active[i]];
                _bandX[i * 2] = e.X0 + (yTop - e.Y0) * e.DxDy;
                _bandX[i * 2 + 1] = e.X0 + (yBot - e.Y0) * e.DxDy;
            }
            // insertion sort by mid-x (keeps _bandX in step)
            for (int i = 1; i < activeCount; i++)
            {
                int v = _active[i];
                float xt = _bandX[i * 2], xb = _bandX[i * 2 + 1];
                float m = xt + xb;
                int j = i - 1;
                while (j >= 0 && _bandX[j * 2] + _bandX[j * 2 + 1] > m)
                {
                    _active[j + 1] = _active[j];
                    _bandX[(j + 1) * 2] = _bandX[j * 2];
                    _bandX[(j + 1) * 2 + 1] = _bandX[j * 2 + 1];
                    j--;
                }
                _active[j + 1] = v;
                _bandX[(j + 1) * 2] = xt;
                _bandX[(j + 1) * 2 + 1] = xb;
            }
            int w = 0;
            int li = -1;
            for (int i = 0; i < activeCount; i++)
            {
                bool wasIn = evenOdd ? (w & 1) != 0 : w != 0;
                w += edges[_active[i]].Winding;
                bool isIn = evenOdd ? (w & 1) != 0 : w != 0;
                if (!wasIn && isIn)
                    li = i;
                else if (wasIn && !isIn)
                {
                    AccumulateSpan(_bandX[li * 2], _bandX[li * 2 + 1], _bandX[i * 2], _bandX[i * 2 + 1], W, bh, ref rowMin, ref rowMax);
                    li = -1;
                }
            }
            if (li >= 0)
                AccumulateSpan(_bandX[li * 2], _bandX[li * 2 + 1], W, W, W, bh, ref rowMin, ref rowMax);
        }
        EmitCoverageRow(curRow, ref rowMin, ref rowMax, blitter);
    }

    private void AccumulateSpan(float lt, float lb, float rt, float rb, float W, float bh, ref int rowMin, ref int rowMax)
    {
        lt = Math.Clamp(lt, 0, W);
        lb = Math.Clamp(lb, 0, W);
        rt = Math.Clamp(rt, 0, W);
        rb = Math.Clamp(rb, 0, W);
        AccumLine(lt, lb, bh, ref rowMin, ref rowMax);
        AccumLine(rt, rb, -bh, ref rowMin, ref rowMax);
    }

    /// <summary>font-rs style signed-area accumulation of one band-edge (x from xa at band top to xb at bottom).</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private void AccumLine(float xa, float xb, float d, ref int rowMin, ref int rowMax)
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

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private void EmitCoverageRow(int row, ref int rowMin, ref int rowMax, Blitter blitter)
    {
        if (rowMax < rowMin)
            return;
        int x0 = Math.Max(0, rowMin), x1 = Math.Min(Width, rowMax);
        float acc = 0;
        for (int x = rowMin; x < x0; x++)
        {
            acc += _cov[x];
            _cov[x] = 0;
        }
        int count = x1 - x0;
        for (int i = 0; i < count; i++)
        {
            acc += _cov[x0 + i];
            _cov[x0 + i] = 0;
            float c = MathF.Abs(acc);
            if (c > 1)
                c = 1;
            _rowAlpha[i] = (byte)(int)(c * 255f + 0.5f);
        }
        for (int x = x1; x <= rowMax && x < _cov.Length; x++)
            _cov[x] = 0;
        if (count > 0 && row >= 0 && row < Height)
            blitter.BlitAntiRow(row, x0, count, _rowAlpha.AsSpan(0, count));
        rowMin = int.MaxValue;
        rowMax = -1;
    }

    // ════════════════════════════════════════════════════════════════════════════
    //  Rects: antifilldot8 (AntiFillRect), AntiFrameRect, non-AA FillRect
    // ════════════════════════════════════════════════════════════════════════════

    private static int ToFDot8(float x) => (int)(x * 256f);
    private static int AlphaMul(int value, int alpha256) => (value * alpha256) >> 8;

    private static void CallHline(Blitter b, int x, int y, int count, int alpha)
    {
        if (count > 0 && alpha > 0)
            b.BlitRun(y, x, count, alpha);
    }

    private static void DoScanline(int L, int top, int R, int alpha, Blitter b)
    {
        if ((L >> 8) == ((R - 1) >> 8))
        {
            b.BlitV(L >> 8, top, 1, AlphaMul(alpha, R - L));
            return;
        }
        int left = L >> 8;
        if ((L & 0xFF) != 0)
        {
            b.BlitV(left, top, 1, AlphaMul(alpha, 256 - (L & 0xFF)));
            left += 1;
        }
        int rite = R >> 8;
        int width = rite - left;
        if (width > 0)
            CallHline(b, left, top, width, alpha);
        if ((R & 0xFF) != 0)
            b.BlitV(rite, top, 1, AlphaMul(alpha, R & 0xFF));
    }

    private static void AntiFillDot8(int L, int T, int R, int B, Blitter b, bool fillInner)
    {
        if (L >= R || T >= B)
            return;
        int top = T >> 8;
        if (top == ((B - 1) >> 8))
        {
            DoScanline(L, top, R, B - T - 1, b);
            return;
        }
        if ((T & 0xFF) != 0)
        {
            DoScanline(L, top, R, 256 - (T & 0xFF), b);
            top += 1;
        }
        int bot = B >> 8;
        int height = bot - top;
        if (height > 0)
        {
            int left = L >> 8;
            if (left == ((R - 1) >> 8))
                b.BlitV(left, top, height, R - L - 1);
            else
            {
                if ((L & 0xFF) != 0)
                {
                    b.BlitV(left, top, height, 256 - (L & 0xFF));
                    left += 1;
                }
                int rite = R >> 8;
                int width = rite - left;
                if (width > 0 && fillInner)
                    b.BlitRect(left, top, width, height);
                if ((R & 0xFF) != 0)
                    b.BlitV(rite, top, height, R & 0xFF);
            }
        }
        if ((B & 0xFF) != 0)
            DoScanline(L, bot, R, B & 0xFF, b);
    }

    private (float l, float t, float r, float b) ClampRect(float l, float t, float r, float b)
    {
        float lo = -2, hx = Width + 2, hy = Height + 2;
        return (Math.Clamp(l, lo, hx), Math.Clamp(t, lo, hy), Math.Clamp(r, lo, hx), Math.Clamp(b, lo, hy));
    }

    private readonly RectClipBlitter _rectClip = new();

    /// <summary>Wrap a blitter so it never writes outside the device / clip rect.</summary>
    private Blitter Clipped(Blitter b)
        => _rectClip.Set(b, Math.Max(0, ClipL), Math.Max(0, ClipT), Math.Min(Width, ClipR), Math.Min(Height, ClipB));

    /// <summary>SkScan::AntiFillRect.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    public void AntiFillRect(float l, float t, float r, float b, Blitter blitter)
    {
        if (!(l < r && t < b))
            return;
        (l, t, r, b) = ClampRect(l, t, r, b);
        AntiFillDot8(ToFDot8(l), ToFDot8(t), ToFDot8(r), ToFDot8(b), Clipped(blitter), true);
    }

    /// <summary>Coverage of the union of two partial covers (frame corner): 255 − ((255 − a)(255 − b) >> 8).</summary>
    private static int InvAlphaMul(int a, int b) => 255 - (((255 - a) * (255 - b)) >> 8);

    private static void InnerScanline(int L, int top, int R, int alpha, Blitter b)
    {
        if ((L >> 8) == ((R - 1) >> 8))
        {
            int widClamp = R - L;
            widClamp -= widClamp >> 8;
            b.BlitV(L >> 8, top, 1, InvAlphaMul(alpha, widClamp));
            return;
        }
        int left = L >> 8;
        if ((L & 0xFF) != 0)
        {
            b.BlitV(left, top, 1, InvAlphaMul(alpha, L & 0xFF));
            left += 1;
        }
        int rite = R >> 8;
        int width = rite - left;
        if (width > 0)
            CallHline(b, left, top, width, alpha);
        if ((R & 0xFF) != 0)
            b.BlitV(rite, top, 1, InvAlphaMul(alpha, ~R & 0xFF));
    }

    private static void InnerStrokeDot8(int L, int T, int R, int B, Blitter b)
    {
        int top = T >> 8;
        if (top == ((B - 1) >> 8))
        {
            int alpha = 256 - (B - T);
            if (alpha != 0)
                InnerScanline(L, top, R, alpha, b);
            return;
        }
        if ((T & 0xFF) != 0)
        {
            InnerScanline(L, top, R, T & 0xFF, b);
            top += 1;
        }
        int bot = B >> 8;
        int height = bot - top;
        if (height > 0)
        {
            if ((L & 0xFF) != 0)
                b.BlitV(L >> 8, top, height, L & 0xFF);
            if ((R & 0xFF) != 0)
                b.BlitV(R >> 8, top, height, ~R & 0xFF);
        }
        if ((B & 0xFF) != 0)
            InnerScanline(L, bot, R, ~B & 0xFF, b);
    }

    private static void AlignThinStroke(ref int edge1, ref int edge2)
    {
        if ((edge1 >> 8) == (edge2 >> 8))
        {
            edge2 -= edge1 & 0xFF;
            edge1 &= ~0xFF;
        }
    }

    private static void FillCheckRect(int L, int T, int R, int B, Blitter b)
    {
        if (L < R && T < B)
            b.BlitRect(L, T, R - L, B - T);
    }

    /// <summary>SkScan::AntiFrameRect (strokeRect with miter joins under a scale/translate matrix).</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    public void AntiFrameRect(float l, float t, float r, float b, float strokeX, float strokeY, Blitter blitter)
    {
        float rx = strokeX * 0.5f, ry = strokeY * 0.5f;
        var (ol, ot, or, ob) = ClampRect(l - rx, t - ry, r + rx, b + ry);
        int outerL = ToFDot8(ol), outerT = ToFDot8(ot), outerR = ToFDot8(or), outerB = ToFDot8(ob);
        rx = strokeX - rx;
        ry = strokeY - ry;
        int innerL = ToFDot8(l + rx), innerT = ToFDot8(t + ry), innerR = ToFDot8(r - rx), innerB = ToFDot8(b - ry);
        if (strokeX < 1 || strokeY < 1)
        {
            AlignThinStroke(ref outerL, ref innerL);
            AlignThinStroke(ref outerT, ref innerT);
            AlignThinStroke(ref innerR, ref outerR);
            AlignThinStroke(ref innerB, ref outerB);
        }
        blitter = Clipped(blitter);
        AntiFillDot8(outerL, outerT, outerR, outerB, blitter, false);
        int oL = (outerL + 0xFF) >> 8, oT = (outerT + 0xFF) >> 8, oR = outerR >> 8, oB = outerB >> 8;
        if (innerL >= innerR || innerT >= innerB)
            FillCheckRect(oL, oT, oR, oB, blitter);
        else
        {
            int iL = innerL >> 8, iT = innerT >> 8, iR = (innerR + 0xFF) >> 8, iB = (innerB + 0xFF) >> 8;
            FillCheckRect(oL, oT, oR, iT, blitter);
            FillCheckRect(oL, iT, iL, iB, blitter);
            FillCheckRect(iR, iT, oR, iB, blitter);
            FillCheckRect(oL, iB, oR, oB, blitter);
            InnerStrokeDot8(innerL, innerT, innerR, innerB, blitter);
        }
    }

    /// <summary>Non-AA rect fill (pixel centres): SkRect::round → FillIRect.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    public void FillRectNoAA(float l, float t, float r, float b, Blitter blitter)
    {
        int il = (int)MathF.Floor(l + 0.5f), it = (int)MathF.Floor(t + 0.5f), ir = (int)MathF.Floor(r + 0.5f), ib = (int)MathF.Floor(b + 0.5f);
        il = Math.Max(il, Math.Max(0, ClipL));
        it = Math.Max(it, Math.Max(0, ClipT));
        ir = Math.Min(ir, Math.Min(Width, ClipR));
        ib = Math.Min(ib, Math.Min(Height, ClipB));
        if (il < ir && it < ib)
            blitter.BlitRect(il, it, ir - il, ib - it);
    }

    // ════════════════════════════════════════════════════════════════════════════
    //  AA hairlines (SkScan_Antihair)
    // ════════════════════════════════════════════════════════════════════════════

    private static int SmallDot6Scale(int value, int dot6) => (value * dot6) >> 6;

    private abstract class HairBlitter
    {
        public Blitter B = null!;
        public abstract int DrawCap(int x, int fy, int slope, int mod64);
        public abstract int DrawLine(int x, int stopx, int fy, int slope);
    }

    private sealed class HLineHair : HairBlitter
    {
        public override int DrawCap(int x, int fy, int slope, int mod64)
        {
            fy += 1 << 15;
            int y = fy >> 16;
            int a = (fy >> 8) & 0xFF;
            int ma = SmallDot6Scale(a, mod64);
            if (ma != 0)
                B.BlitRun(y, x, 1, ma);
            ma = SmallDot6Scale(255 - a, mod64);
            if (ma != 0)
                B.BlitRun(y - 1, x, 1, ma);
            return fy - (1 << 15);
        }
        public override int DrawLine(int x, int stopx, int fy, int slope)
        {
            int count = stopx - x;
            fy += 1 << 15;
            int y = fy >> 16;
            int a = (fy >> 8) & 0xFF;
            if (a != 0)
                B.BlitRun(y, x, count, a);
            a = 255 - a;
            if (a != 0)
                B.BlitRun(y - 1, x, count, a);
            return fy - (1 << 15);
        }
    }

    private sealed class HorishHair : HairBlitter
    {
        public override int DrawCap(int x, int fy, int dy, int mod64)
        {
            fy += 1 << 15;
            int lowerY = fy >> 16;
            int a = (fy >> 8) & 0xFF;
            B.BlitAntiV2(x, lowerY - 1, SmallDot6Scale(255 - a, mod64), SmallDot6Scale(a, mod64));
            return fy + dy - (1 << 15);
        }
        public override int DrawLine(int x, int stopx, int fy, int dy)
        {
            fy += 1 << 15;
            do
            {
                int lowerY = fy >> 16;
                int a = (fy >> 8) & 0xFF;
                B.BlitAntiV2(x, lowerY - 1, 255 - a, a);
                fy += dy;
            } while (++x < stopx);
            return fy - (1 << 15);
        }
    }

    private sealed class VLineHair : HairBlitter
    {
        public override int DrawCap(int y, int fx, int dx, int mod64)
        {
            fx += 1 << 15;
            int x = fx >> 16;
            int a = (fx >> 8) & 0xFF;
            int ma = SmallDot6Scale(a, mod64);
            if (ma != 0)
                B.BlitV(x, y, 1, ma);
            ma = SmallDot6Scale(255 - a, mod64);
            if (ma != 0)
                B.BlitV(x - 1, y, 1, ma);
            return fx - (1 << 15);
        }
        public override int DrawLine(int y, int stopy, int fx, int dx)
        {
            fx += 1 << 15;
            int x = fx >> 16;
            int a = (fx >> 8) & 0xFF;
            if (a != 0)
                B.BlitV(x, y, stopy - y, a);
            a = 255 - a;
            if (a != 0)
                B.BlitV(x - 1, y, stopy - y, a);
            return fx - (1 << 15);
        }
    }

    private sealed class VertishHair : HairBlitter
    {
        public override int DrawCap(int y, int fx, int dx, int mod64)
        {
            fx += 1 << 15;
            int x = fx >> 16;
            int a = (fx >> 8) & 0xFF;
            B.BlitAntiH2(x - 1, y, SmallDot6Scale(255 - a, mod64), SmallDot6Scale(a, mod64));
            return fx + dx - (1 << 15);
        }
        public override int DrawLine(int y, int stopy, int fx, int dx)
        {
            fx += 1 << 15;
            do
            {
                int x = fx >> 16;
                int a = (fx >> 8) & 0xFF;
                B.BlitAntiH2(x - 1, y, 255 - a, a);
                fx += dx;
            } while (++y < stopy);
            return fx - (1 << 15);
        }
    }

    private readonly HLineHair _hline = new();
    private readonly HorishHair _horish = new();
    private readonly VLineHair _vline = new();
    private readonly VertishHair _vertish = new();

    private static int FastFixDiv(int a, int b) => (int)(((long)a << 16) / b);

    private void DoAntiHairline(int x0, int y0, int x1, int y1, Blitter blitter)
    {
        if (Math.Abs(x1 - x0) > (511 << 6) || Math.Abs(y1 - y0) > (511 << 6))
        {
            int hx = (x0 >> 1) + (x1 >> 1), hy = (y0 >> 1) + (y1 >> 1);
            DoAntiHairline(x0, y0, hx, hy, blitter);
            DoAntiHairline(hx, hy, x1, y1, blitter);
            return;
        }
        int scaleStart, scaleStop, istart, istop, fstart, slope;
        HairBlitter hb;
        if (Math.Abs(x1 - x0) > Math.Abs(y1 - y0))
        {
            if (x0 > x1)
            {
                (x0, x1) = (x1, x0);
                (y0, y1) = (y1, y0);
            }
            istart = x0 >> 6;
            istop = (x1 + 63) >> 6;
            fstart = y0 << 10;
            if (y0 == y1)
            {
                slope = 0;
                hb = _hline;
            }
            else
            {
                slope = FastFixDiv(y1 - y0, x1 - x0);
                fstart += (slope * (32 - (x0 & 63)) + 32) >> 6;
                hb = _horish;
            }
            if (istop - istart == 1)
            {
                scaleStart = x1 - x0;
                scaleStop = 0;
            }
            else
            {
                scaleStart = 64 - (x0 & 63);
                scaleStop = x1 & 63;
            }
        }
        else
        {
            if (y0 > y1)
            {
                (x0, x1) = (x1, x0);
                (y0, y1) = (y1, y0);
            }
            istart = y0 >> 6;
            istop = (y1 + 63) >> 6;
            fstart = x0 << 10;
            if (x0 == x1)
            {
                if (y0 == y1)
                    return;
                slope = 0;
                hb = _vline;
            }
            else
            {
                slope = FastFixDiv(x1 - x0, y1 - y0);
                fstart += (slope * (32 - (y0 & 63)) + 32) >> 6;
                hb = _vertish;
            }
            if (istop - istart == 1)
            {
                scaleStart = y1 - y0;
                scaleStop = 0;
            }
            else
            {
                scaleStart = 64 - (y0 & 63);
                scaleStop = y1 & 63;
            }
        }
        hb.B = blitter;
        fstart = hb.DrawCap(istart, fstart, slope, scaleStart);
        istart += 1;
        int fullSpans = istop - istart - (scaleStop > 0 ? 1 : 0);
        if (fullSpans > 0)
            fstart = hb.DrawLine(istart, istart + fullSpans, fstart, slope);
        if (scaleStop > 0)
            hb.DrawCap(istop - 1, fstart, slope, scaleStop);
    }

    private readonly RectClipBlitter _hairClip = new();

    /// <summary>AA hairline through consecutive points (SkScan::AntiHairLineRgn), clipped to the device.</summary>
    public void AntiHairLine(Vector2 a, Vector2 b, Blitter blitter)
    {
        const float max = 32767f;
        if (!ClipLine(ref a, ref b, -max, -max, max, max))
            return;
        if (!ClipLine(ref a, ref b, -1, -1, Width + 1, Height + 1))
            return;
        var clip = _hairClip.Set(blitter, 0, 0, Width, Height);
        DoAntiHairline((int)(a.X * 64), (int)(a.Y * 64), (int)(b.X * 64), (int)(b.Y * 64), clip);
    }

    private static bool ClipLine(ref Vector2 a, ref Vector2 b, float l, float t, float r, float bt)
    {
        // Liang–Barsky
        float t0 = 0, t1 = 1, dx = b.X - a.X, dy = b.Y - a.Y;
        bool Clip(float p, float q, ref float lo, ref float hi)
        {
            if (p == 0)
                return q >= 0;
            float u = q / p;
            if (p < 0)
            {
                if (u > hi)
                    return false;
                if (u > lo)
                    lo = u;
            }
            else
            {
                if (u < lo)
                    return false;
                if (u < hi)
                    hi = u;
            }
            return true;
        }
        if (!Clip(-dx, a.X - l, ref t0, ref t1) || !Clip(dx, r - a.X, ref t0, ref t1) ||
            !Clip(-dy, a.Y - t, ref t0, ref t1) || !Clip(dy, bt - a.Y, ref t0, ref t1))
            return false;
        var a0 = a;
        if (t1 < 1)
            b = new Vector2(a0.X + t1 * dx, a0.Y + t1 * dy);
        if (t0 > 0)
            a = new Vector2(a0.X + t0 * dx, a0.Y + t0 * dy);
        return true;
    }

    private static int ComputeQuadLevel(Vector2 p0, Vector2 p1, Vector2 p2)
    {
        float dx = MathF.Abs((p0.X + p2.X) * 0.5f - p1.X), dy = MathF.Abs((p0.Y + p2.Y) * 0.5f - p1.Y);
        uint idx = (uint)(int)MathF.Ceiling(dx), idy = (uint)(int)MathF.Ceiling(dy);
        uint d = idx > idy ? idx + (idy >> 1) : idy + (idx >> 1);
        int level = (33 - BitOperations.LeadingZeroCount(d)) >> 1;
        return Math.Min(level, 5);
    }

    private static int ComputeCubicSegs(ReadOnlySpan<Vector2> p)
    {
        // SkScan_Hairline compute_cubic_segs: max distance of the control points from the chord's ⅓/⅔ points
        Vector2 a = p[0] + (p[3] - p[0]) * (1f / 3), b = p[0] + (p[3] - p[0]) * (2f / 3);
        float d = MathF.Max(MathF.Max(MathF.Abs(p[1].X - a.X), MathF.Abs(p[1].Y - a.Y)), MathF.Max(MathF.Abs(p[2].X - b.X), MathF.Abs(p[2].Y - b.Y)));
        int n = (int)MathF.Ceiling(MathF.Sqrt(d * 4)) + 1;
        return Math.Clamp(n, 1, 1 << 5);
    }

    /// <summary>Stroke a path as AA hairlines (SkScan::AntiHairPath), with cap extension for round/square caps.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    public void AntiHairPath(PathData path, LineCapKind cap, Blitter blitter)
    {
        int pi = 0, wi = 0;
        Vector2 moveTo = default, last = default;
        Span<Vector2> q = stackalloc Vector2[3];
        Span<Vector2> c = stackalloc Vector2[4];
        // collect segments per contour to apply cap extension at contour ends
        var segs = _hairSegs;
        segs.Clear();
        void FlushContour(Scan scan, List<(Vector2, Vector2)> list)
        {
            if (list.Count == 0)
                return;
            if (cap != LineCapKind.Butt)
            {
                float outset = cap == LineCapKind.Square ? 0.5f : MathF.PI / 8;
                var (a0, b0) = list[0];
                var tan = a0 - b0;
                if (tan == Vector2.Zero)
                    tan = new Vector2(1, 0);
                else
                    tan = Vector2.Normalize(tan);
                list[0] = (a0 + tan * outset, b0);
                var (a1, b1) = list[^1];
                tan = b1 - a1;
                if (tan == Vector2.Zero)
                    tan = new Vector2(1, 0);
                else
                    tan = Vector2.Normalize(tan);
                list[^1] = (a1, b1 + tan * outset);
            }
            foreach (var (a, b) in list)
                scan.AntiHairLine(a, b, blitter);
            list.Clear();
        }
        bool closedContour = false;
        for (int i = 0; i < path.VerbCount; i++)
        {
            switch (path.Verbs[i])
            {
                case Verb.Move:
                    FlushContour(this, segs);
                    moveTo = last = path.Pts[pi++];
                    closedContour = false;
                    break;
                case Verb.Line:
                    segs.Add((last, path.Pts[pi]));
                    last = path.Pts[pi++];
                    break;
                case Verb.Quad:
                    HairQuad(last, path.Pts[pi], path.Pts[pi + 1], segs);
                    last = path.Pts[pi + 1];
                    pi += 2;
                    break;
                case Verb.Conic:
                    {
                        int qn = Geom.ConicToQuads(last, path.Pts[pi], path.Pts[pi + 1], path.Weights[wi++], 0.25f, _tmp);
                        for (int k = 0; k < qn; k++)
                            HairQuad(_tmp[k * 2], _tmp[k * 2 + 1], _tmp[k * 2 + 2], segs);
                        last = path.Pts[pi + 1];
                        pi += 2;
                        break;
                    }
                case Verb.Cubic:
                    {
                        c[0] = last;
                        c[1] = path.Pts[pi];
                        c[2] = path.Pts[pi + 1];
                        c[3] = path.Pts[pi + 2];
                        int n = ComputeCubicSegs(c);
                        Vector2 prev = c[0];
                        for (int k = 1; k <= n; k++)
                        {
                            var p = k == n ? c[3] : Geom.EvalCubic(c, k / (float)n);
                            segs.Add((prev, p));
                            prev = p;
                        }
                        last = c[3];
                        pi += 3;
                        break;
                    }
                case Verb.Close:
                    if (last != moveTo || segs.Count == 0)
                        segs.Add((last, moveTo));
                    closedContour = true;
                    // closed contours get no caps
                    foreach (var (a, b) in segs)
                        AntiHairLine(a, b, blitter);
                    segs.Clear();
                    last = moveTo;
                    break;
            }
        }
        _ = closedContour;
        FlushContour(this, segs);
    }

    private readonly List<(Vector2, Vector2)> _hairSegs = new();

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private static void HairQuad(Vector2 p0, Vector2 p1, Vector2 p2, List<(Vector2, Vector2)> segs)
    {
        int level = ComputeQuadLevel(p0, p1, p2);
        int lines = 1 << level;
        if (lines == 1)
        {
            segs.Add((p0, p2));
            return;
        }
        Vector2 A = p2 - 2 * p1 + p0, B = 2 * (p1 - p0);
        float dt = 1f / lines, t = 0;
        Vector2 prev = p0;
        for (int i = 1; i < lines; i++)
        {
            t += dt;
            var p = (A * t + B) * t + p0;
            segs.Add((prev, p));
            prev = p;
        }
        segs.Add((prev, p2));
    }
}
