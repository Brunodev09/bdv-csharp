using System.Numerics;
using System.Runtime.CompilerServices;

namespace BdvEngine.CanvasRaster;

/// <summary>
/// Port of Skia's analytic anti-aliasing scan converter (SkScan_AAAPath.cpp + SkAnalyticEdge.cpp), the only path
/// rasteriser in current Chrome: fixed-point edges snapped to ¼ px vertically, lazy quadratic/cubic edges, the convex
/// walker (with its ¹⁄₁₆-px x snapping and smooth jumps) and the general walker (fractional rows at edge events and
/// intersections), and the trapezoid → alpha routines with their exact reduced-precision maths.
/// </summary>
internal sealed class Aaa
{
    private const int Fixed1 = 1 << 16;
    private const int Accuracy = 2;           // kDefaultAccuracy
    private const int MaxCoeffShift = 6;

    private sealed class Edge
    {
        public Edge? Prev, Next;
        public int X, DX, UpperX, Y, UpperY, LowerY, DY;
        public int Winding;
        public int CurveCount, CurveShift;    // >0 quad, <0 cubic
        public int Type;                      // 0 line, 1 quad, 2 cubic
        // quad state (SkQuadraticEdge, already >> 2)
        public int Qx, Qy, QDx, QDy, QDDx, QDDy, QLastX, QLastY;
        // cubic state
        public int Cx, Cy, CDx, CDy, CDDx, CDDy, CDDDx, CDDDy, CLastX, CLastY, CubicDShift;
        public int SnappedX, SnappedY;
    }

    private readonly List<Edge> _pool = new();
    private int _poolUsed;
    private readonly List<Edge> _list = new();
    private readonly Edge _head = new(), _tail = new();

    private Edge NewEdge()
    {
        if (_poolUsed == _pool.Count)
            _pool.Add(new Edge());
        var e = _pool[_poolUsed++];
        e.Prev = e.Next = null;
        e.CurveCount = 0;
        e.CurveShift = 0;
        e.Type = 0;
        return e;
    }

    // ── fixed-point helpers ──────────────────────────────────────────────────────

    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static int FixedMul(int a, int b) => (int)(((long)a * b) >> 16);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static int FixedToFDot6(int x) => x >> 10;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static int FDot6ToFixed(int x) => x << 10;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static int FixedCeilToFixed(int x) => (int)(((long)x + Fixed1 - 1) & ~(long)(Fixed1 - 1));
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static int FixedFloorToFixed(int x) => x & ~(Fixed1 - 1);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static int FixedCeilToInt(int x) => (int)(((long)x + Fixed1 - 1) >> 16);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static int FixedFloorToInt(int x) => x >> 16;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static int FixedRoundToInt(int x) => (int)(((long)x + (Fixed1 >> 1)) >> 16);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static int SnapY(int y) => (int)((((uint)y + (Fixed1 >> (Accuracy + 1))) >> (16 - Accuracy)) << (16 - Accuracy));

    private static int FDot6Div(int a, int b)
    {
        if (b == 0)
            return a >= 0 ? int.MaxValue : -int.MaxValue;
        if ((short)a == a)
            return (a << 16) / b;
        long v = ((long)a << 16) / b;
        return (int)Math.Clamp(v, -int.MaxValue, int.MaxValue);
    }

    private static int QuickDiv(int a, int b) => FDot6Div(a, b);

    private static int DyFromSlope(int dx, int dy, int slopeFixed)
    {
        if (dx == 0 || slopeFixed == 0)
            return int.MaxValue;
        int absSlope = Math.Abs(FixedToFDot6(slopeFixed));
        if (absSlope != 0 && absSlope < 1024)
            return (1 << 22) / absSlope;     // QuickFDot6Inverse::Lookup
        return Math.Abs(QuickDiv(dy, dx));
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

    // ── edges (SkAnalyticEdge) ───────────────────────────────────────────────────

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private bool SetLine(Edge e, Vector2 p0, Vector2 p1)
    {
        const float mul = 1 << Accuracy;
        int x0 = FDot6ToFixed((int)(p0.X * mul * 64)) >> Accuracy;
        int y0 = SnapY(FDot6ToFixed((int)(p0.Y * mul * 64)) >> Accuracy);
        int x1 = FDot6ToFixed((int)(p1.X * mul * 64)) >> Accuracy;
        int y1 = SnapY(FDot6ToFixed((int)(p1.Y * mul * 64)) >> Accuracy);
        int winding = 1;
        if (y0 > y1)
        {
            (x0, x1) = (x1, x0);
            (y0, y1) = (y1, y0);
            winding = -1;
        }
        int dy = FixedToFDot6(y1 - y0);
        if (dy == 0)
            return false;
        int dx = FixedToFDot6(x1 - x0);
        int slope = QuickDiv(dx, dy);
        e.X = x0;
        e.DX = slope;
        e.UpperX = x0;
        e.Y = y0;
        e.UpperY = y0;
        e.LowerY = y1;
        e.DY = DyFromSlope(dx, dy, slope);
        e.Type = 0;
        e.CurveCount = 0;
        e.Winding = winding;
        e.CurveShift = 0;
        return true;
    }

    private static bool UpdateLine(Edge e, int x0, int y0, int x1, int y1, int slope)
    {
        if (y0 > y1)
        {
            (x0, x1) = (x1, x0);
            (y0, y1) = (y1, y0);
            e.Winding = -e.Winding;
        }
        int dx = FixedToFDot6(x1 - x0), dy = FixedToFDot6(y1 - y0);
        if (dy == 0)
            return false;
        e.X = x0;
        e.DX = slope;
        e.UpperX = x0;
        e.Y = y0;
        e.UpperY = y0;
        e.LowerY = y1;
        e.DY = DyFromSlope(dx, dy, slope);
        return true;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private bool SetQuadratic(Edge e, ReadOnlySpan<Vector2> pts)
    {
        // SkQuadraticEdge::setQuadraticWithoutUpdate(pts, kDefaultAccuracy)
        float scale = 1 << (Accuracy + 6);
        int x0 = (int)(pts[0].X * scale), y0 = (int)(pts[0].Y * scale);
        int x1 = (int)(pts[1].X * scale), y1 = (int)(pts[1].Y * scale);
        int x2 = (int)(pts[2].X * scale), y2 = (int)(pts[2].Y * scale);
        int winding = 1;
        if (y0 > y2)
        {
            (x0, x2) = (x2, x0);
            (y0, y2) = (y2, y0);
            winding = -1;
        }
        int top = (y0 + 32) >> 6, bot = (y2 + 32) >> 6;
        if (top == bot)
            return false;
        int ddx = ((x1 << 1) - x0 - x2) >> 2, ddy = ((y1 << 1) - y0 - y2) >> 2;
        int shift = DiffToShift(ddx, ddy, Accuracy);
        if (shift == 0)
            shift = 1;
        else if (shift > MaxCoeffShift)
            shift = MaxCoeffShift;
        e.Winding = winding;
        e.Type = 1;
        e.CurveCount = 1 << shift;
        e.CurveShift = shift - 1;
        int A = FDot6ToFixed(x0 - x1 - x1 + x2) >> 1, B = FDot6ToFixed(x1 - x0);
        e.Qx = FDot6ToFixed(x0);
        e.QDx = B + (A >> shift);
        e.QDDx = A >> (shift - 1);
        A = FDot6ToFixed(y0 - y1 - y1 + y2) >> 1;
        B = FDot6ToFixed(y1 - y0);
        e.Qy = FDot6ToFixed(y0);
        e.QDy = B + (A >> shift);
        e.QDDy = A >> (shift - 1);
        e.QLastX = FDot6ToFixed(x2);
        e.QLastY = FDot6ToFixed(y2);
        // SkAnalyticQuadraticEdge::setQuadratic: down to pixel space, snap
        e.Qx >>= Accuracy;
        e.Qy >>= Accuracy;
        e.QDx >>= Accuracy;
        e.QDy >>= Accuracy;
        e.QDDx >>= Accuracy;
        e.QDDy >>= Accuracy;
        e.QLastX >>= Accuracy;
        e.QLastY >>= Accuracy;
        e.Qy = SnapY(e.Qy);
        e.QLastY = SnapY(e.QLastY);
        e.SnappedX = e.Qx;
        e.SnappedY = e.Qy;
        return UpdateQuadratic(e);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private static bool UpdateQuadratic(Edge e)
    {
        int success = 0;
        int count = e.CurveCount;
        int oldx = e.Qx, oldy = e.Qy, dx = e.QDx, dy = e.QDy;
        int newx = 0, newy = 0, nsx = 0, nsy = 0;
        int shift = e.CurveShift;
        do
        {
            int slope;
            if (--count > 0)
            {
                newx = oldx + (dx >> shift);
                newy = oldy + (dy >> shift);
                if (Math.Abs(dy >> shift) >= Fixed1 * 2)
                {
                    int diffY = FixedToFDot6(newy - e.SnappedY);
                    slope = diffY != 0 ? QuickDiv(FixedToFDot6(newx - e.SnappedX), diffY) : int.MaxValue;
                    nsy = Math.Min(e.QLastY, (int)(((long)newy + (Fixed1 >> 1)) & ~(long)(Fixed1 - 1)));
                    nsx = newx - FixedMul(slope, newy - nsy);
                }
                else
                {
                    nsy = Math.Min(e.QLastY, SnapY(newy));
                    nsx = newx;
                    int diffY = FixedToFDot6(nsy - e.SnappedY);
                    slope = diffY != 0 ? QuickDiv(FixedToFDot6(newx - e.SnappedX), diffY) : int.MaxValue;
                }
                dx += e.QDDx;
                dy += e.QDDy;
            }
            else
            {
                newx = e.QLastX;
                newy = e.QLastY;
                nsy = newy;
                nsx = newx;
                int diffY = (newy - e.SnappedY) >> 10;
                slope = diffY != 0 ? QuickDiv((newx - e.SnappedX) >> 10, diffY) : int.MaxValue;
            }
            if (slope < int.MaxValue)
                success = UpdateLine(e, e.SnappedX, e.SnappedY, nsx, nsy, slope) ? 1 : 0;
            oldx = newx;
            oldy = newy;
        } while (count > 0 && success == 0);
        e.Qx = newx;
        e.Qy = newy;
        e.QDx = dx;
        e.QDy = dy;
        e.SnappedX = nsx;
        e.SnappedY = nsy;
        e.CurveCount = count;
        return success != 0;
    }

    private static int CubicDeltaFromLine(int a, int b, int c, int d)
    {
        int oneThird = ((a * 8 - b * 15 + 6 * c + d) * 19) >> 9;
        int twoThird = ((a + 6 * b - c * 15 + d * 8) * 19) >> 9;
        return Math.Max(Math.Abs(oneThird), Math.Abs(twoThird));
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private bool SetCubic(Edge e, ReadOnlySpan<Vector2> pts)
    {
        float scale = 1 << (Accuracy + 6);
        int x0 = (int)(pts[0].X * scale), y0 = (int)(pts[0].Y * scale);
        int x1 = (int)(pts[1].X * scale), y1 = (int)(pts[1].Y * scale);
        int x2 = (int)(pts[2].X * scale), y2 = (int)(pts[2].Y * scale);
        int x3 = (int)(pts[3].X * scale), y3 = (int)(pts[3].Y * scale);
        int winding = 1;
        if (y0 > y3)
        {
            (x0, x3) = (x3, x0);
            (x1, x2) = (x2, x1);
            (y0, y3) = (y3, y0);
            (y1, y2) = (y2, y1);
            winding = -1;
        }
        int top = (y0 + 32) >> 6, bot = (y3 + 32) >> 6;
        if (top == bot)
            return false;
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
        e.Winding = winding;
        e.Type = 2;
        e.CurveCount = -(1 << shift);
        e.CurveShift = shift;
        e.CubicDShift = downShift;
        int B = (3 * (x1 - x0)) << upShift, C = (3 * (x0 - x1 - x1 + x2)) << upShift, D = (x3 + 3 * (x1 - x2) - x0) << upShift;
        e.Cx = FDot6ToFixed(x0);
        e.CDx = B + (C >> shift) + (D >> 2 * shift);
        e.CDDx = 2 * C + ((3 * D) >> (shift - 1));
        e.CDDDx = (3 * D) >> (shift - 1);
        B = (3 * (y1 - y0)) << upShift;
        C = (3 * (y0 - y1 - y1 + y2)) << upShift;
        D = (y3 + 3 * (y1 - y2) - y0) << upShift;
        e.Cy = FDot6ToFixed(y0);
        e.CDy = B + (C >> shift) + (D >> 2 * shift);
        e.CDDy = 2 * C + ((3 * D) >> (shift - 1));
        e.CDDDy = (3 * D) >> (shift - 1);
        e.CLastX = FDot6ToFixed(x3);
        e.CLastY = FDot6ToFixed(y3);
        // SkAnalyticCubicEdge::setCubic
        e.Cx >>= Accuracy;
        e.Cy >>= Accuracy;
        e.CDx >>= Accuracy;
        e.CDy >>= Accuracy;
        e.CDDx >>= Accuracy;
        e.CDDy >>= Accuracy;
        e.CDDDx >>= Accuracy;
        e.CDDDy >>= Accuracy;
        e.CLastX >>= Accuracy;
        e.CLastY >>= Accuracy;
        e.Cy = SnapY(e.Cy);
        e.CLastY = SnapY(e.CLastY);
        e.SnappedY = e.Cy;
        return UpdateCubic(e);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private static bool UpdateCubic(Edge e)
    {
        bool success;
        int count = e.CurveCount;
        int oldx = e.Cx, oldy = e.Cy, newx, newy;
        int ddshift = e.CurveShift, dshift = e.CubicDShift;
        do
        {
            if (++count < 0)
            {
                newx = oldx + (e.CDx >> dshift);
                e.CDx += e.CDDx >> ddshift;
                e.CDDx += e.CDDDx;
                newy = oldy + (e.CDy >> dshift);
                e.CDy += e.CDDy >> ddshift;
                e.CDDy += e.CDDDy;
            }
            else
            {
                newx = e.CLastX;
                newy = e.CLastY;
            }
            if (newy < oldy)
                newy = oldy;
            int nsy = SnapY(newy);
            if (e.CLastY < nsy)
            {
                nsy = e.CLastY;
                count = 0;
            }
            int slope = FixedToFDot6(nsy - e.SnappedY) == 0 ? int.MaxValue
                      : FDot6Div(FixedToFDot6(newx - oldx), FixedToFDot6(nsy - e.SnappedY));
            success = UpdateLine(e, oldx, e.SnappedY, newx, nsy, slope);
            oldx = newx;
            oldy = newy;
            e.SnappedY = nsy;
        } while (count < 0 && !success);
        e.Cx = newx;
        e.Cy = newy;
        e.CurveCount = count;
        return success;
    }

    private static bool UpdateEdge(Edge e)
    {
        // returns true when the edge is finished (should be removed)
        if (e.CurveCount < 0)
        {
            if (UpdateCubic(e))
                return false;
        }
        else if (e.CurveCount > 0)
        {
            if (UpdateQuadratic(e))
                return false;
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void GoY(Edge e, int y)
    {
        if (y == e.Y + Fixed1)
        {
            e.X += e.DX;
            e.Y = y;
        }
        else if (y != e.Y)
        {
            e.X = e.UpperX + FixedMul(e.DX, y - e.UpperY);
            e.Y = y;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void GoY(Edge e, int y, int yShift)
    {
        e.Y = y;
        e.X += e.DX >> yShift;
    }

    private static void KeepContinuous(Edge e)
    {
        e.SnappedX = e.X;
        e.SnappedY = e.Y;
    }

    // ── edge builder ─────────────────────────────────────────────────────────────

    private readonly Vector2[] _tmp = new Vector2[80];

    private void AddLine(Vector2 a, Vector2 b)
    {
        var e = NewEdge();
        if (!SetLine(e, a, b))
        {
            _poolUsed--;
            return;
        }
        if (e.DX == 0 && _list.Count > 0)
        {
            var last = _list[^1];
            int combine = CombineVertical(e, last);
            if (combine == 2)
            {
                _list.RemoveAt(_list.Count - 1);
                _poolUsed--;
                return;
            }
            if (combine == 1)
            {
                _poolUsed--;
                return;
            }
        }
        _list.Add(e);
    }

    /// <summary>0 = no combine, 1 = partial (edge absorbed into last), 2 = total (both cancel).</summary>
    private static int CombineVertical(Edge edge, Edge last)
    {
        static bool Approx(int a, int b) => Math.Abs(a - b) < 0x100;
        if (last.Type != 0 || last.DX != 0 || edge.X != last.X)
            return 0;
        if (edge.Winding == last.Winding)
        {
            if (edge.LowerY == last.UpperY)
            {
                last.UpperY = edge.UpperY;
                last.Y = last.UpperY;
                return 1;
            }
            if (Approx(edge.UpperY, last.LowerY))
            {
                last.LowerY = edge.LowerY;
                return 1;
            }
            return 0;
        }
        if (Approx(edge.UpperY, last.UpperY))
        {
            if (Approx(edge.LowerY, last.LowerY))
                return 2;
            if (edge.LowerY < last.LowerY)
            {
                last.UpperY = edge.LowerY;
                last.Y = last.UpperY;
                return 1;
            }
            last.UpperY = last.LowerY;
            last.Y = last.UpperY;
            last.LowerY = edge.LowerY;
            last.Winding = edge.Winding;
            return 1;
        }
        if (Approx(edge.LowerY, last.LowerY))
        {
            if (edge.UpperY > last.UpperY)
            {
                last.LowerY = edge.UpperY;
                return 1;
            }
            last.LowerY = last.UpperY;
            last.UpperY = edge.UpperY;
            last.Y = last.UpperY;
            last.Winding = edge.Winding;
            return 1;
        }
        return 0;
    }

    private void AddQuad(ReadOnlySpan<Vector2> pts)
    {
        var e = NewEdge();
        if (SetQuadratic(e, pts))
            _list.Add(e);
        else
            _poolUsed--;
    }

    private void AddCubic(ReadOnlySpan<Vector2> pts)
    {
        var e = NewEdge();
        if (SetCubic(e, pts))
            _list.Add(e);
        else
            _poolUsed--;
    }

    private EdgeClipper? _clipper;

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private void BuildEdges(PathData path, bool clip, float clipL, float clipT, float clipR, float clipB)
    {
        _list.Clear();
        _poolUsed = 0;
        _clipper ??= new EdgeClipper();
        if (clip)
            _clipper.Begin(clipL, clipT, clipR, clipB);
        int pi = 0, wi = 0;
        Vector2 moveTo = default, last = default;
        bool open = false;
        Span<Vector2> mono = stackalloc Vector2[10];
        Span<Vector2> q = stackalloc Vector2[3];
        Span<Vector2> c = stackalloc Vector2[4];
        for (int i = 0; i < path.VerbCount; i++)
        {
            switch (path.Verbs[i])
            {
                case Verb.Move:
                    if (open && last != moveTo)
                        Line(last, moveTo, clip);
                    moveTo = last = path.Pts[pi++];
                    open = true;
                    break;
                case Verb.Line:
                    Line(last, path.Pts[pi], clip);
                    last = path.Pts[pi++];
                    break;
                case Verb.Quad:
                    q[0] = last;
                    q[1] = path.Pts[pi];
                    q[2] = path.Pts[pi + 1];
                    Quad(q, clip, mono);
                    last = path.Pts[pi + 1];
                    pi += 2;
                    break;
                case Verb.Conic:
                    {
                        int qn = Geom.ConicToQuads(last, path.Pts[pi], path.Pts[pi + 1], path.Weights[wi++], 0.25f, _tmp);
                        for (int k = 0; k < qn; k++)
                            Quad(_tmp.AsSpan(k * 2, 3), clip, mono);
                        last = path.Pts[pi + 1];
                        pi += 2;
                        break;
                    }
                case Verb.Cubic:
                    c[0] = last;
                    c[1] = path.Pts[pi];
                    c[2] = path.Pts[pi + 1];
                    c[3] = path.Pts[pi + 2];
                    Cubic(c, clip, mono);
                    last = path.Pts[pi + 2];
                    pi += 3;
                    break;
                case Verb.Close:
                    if (open && last != moveTo)
                        Line(last, moveTo, clip);
                    last = moveTo;
                    open = false;
                    break;
            }
        }
        if (open && last != moveTo)
            Line(last, moveTo, clip);
    }

    private void Line(Vector2 a, Vector2 b, bool clip)
    {
        if (!clip)
        {
            AddLine(a, b);
            return;
        }
        _clipper!.ClipLine(a, b);
        Emit();
    }

    private void Quad(ReadOnlySpan<Vector2> pts, bool clip, Span<Vector2> mono)
    {
        if (!clip)
        {
            int n = Geom.ChopQuadAtYExtrema(pts, mono);
            for (int k = 0; k <= n; k++)
                AddQuad(mono.Slice(k * 2, 3));
            return;
        }
        _clipper!.ClipQuad(pts);
        Emit();
    }

    private void Cubic(ReadOnlySpan<Vector2> pts, bool clip, Span<Vector2> mono)
    {
        if (!clip)
        {
            int n = Geom.ChopCubicAtYExtrema(pts, mono);
            for (int k = 0; k <= n; k++)
                AddCubic(mono.Slice(k * 3, 4));
            return;
        }
        _clipper!.ClipCubic(pts);
        Emit();
    }

    private void Emit()
    {
        var cl = _clipper!;
        for (int i = 0; i < cl.Count; i++)
        {
            var s = cl.Segs[i];
            switch (s.N)
            {
                case 2:
                    AddLine(s.P0, s.P1);
                    break;
                case 3:
                    {
                        Span<Vector2> p = stackalloc Vector2[3] { s.P0, s.P1, s.P2 };
                        AddQuad(p);
                        break;
                    }
                default:
                    {
                        Span<Vector2> p = stackalloc Vector2[4] { s.P0, s.P1, s.P2, s.P3 };
                        AddCubic(p);
                        break;
                    }
            }
        }
    }

    // ── convexity (SkPathPriv::ComputeConvexity, simplified) ───────────────────────

    private static bool IsConvex(PathData p)
    {
        int moves = 0;
        for (int i = 0; i < p.VerbCount; i++)
        {
            if (p.Verbs[i] == Verb.Move)
            {
                moves++;
                if (moves > 1)
                { // allow trailing empty moves
                    for (int j = i + 1; j < p.VerbCount; j++)
                    if (p.Verbs[j] != Verb.Move)
                        return false;
                    break;
                }
            }
        }
        // points of the first contour only (a trailing moveTo — e.g. after roundRect — is ignored)
        int n = p.PtCount;
        if (p.VerbCount > 0 && p.Verbs[p.VerbCount - 1] == Verb.Move)
            n--;
        if (n < 3)
            return true;
        while (n > 1 && p.Pts[n - 1] == p.Pts[0])
            n--;
        float sign = 0;
        int dxChanges = 0, dyChanges = 0;
        float lastDx = 0, lastDy = 0;
        Vector2 prevVec = default;
        bool havePrev = false;
        for (int i = 0; i <= n; i++)
        {
            var a = p.Pts[i % n];
            var b = p.Pts[(i + 1) % n];
            var v = b - a;
            if (v == Vector2.Zero)
                continue;
            if (havePrev)
            {
                float cross = prevVec.X * v.Y - prevVec.Y * v.X;
                if (MathF.Abs(cross) > 1e-6f * (MathF.Abs(prevVec.X) + MathF.Abs(prevVec.Y)) * (MathF.Abs(v.X) + MathF.Abs(v.Y)))
                {
                    float s = MathF.Sign(cross);
                    if (sign == 0)
                        sign = s;
                    else if (s != sign)
                        return false;
                }
                else if (prevVec.X * v.X + prevVec.Y * v.Y < 0)
                    return false;   // backtrack
            }
            if (i < n)
            {
                if (v.X != 0)
                {
                    if (lastDx != 0 && MathF.Sign(v.X) != MathF.Sign(lastDx))
                        dxChanges++;
                    lastDx = v.X;
                }
                if (v.Y != 0)
                {
                    if (lastDy != 0 && MathF.Sign(v.Y) != MathF.Sign(lastDy))
                        dyChanges++;
                    lastDy = v.Y;
                }
            }
            prevVec = v;
            havePrev = true;
        }
        return dxChanges <= 3 && dyChanges <= 3;
    }

    // ── accumulation (MaskAdditiveBlitter / RLE blitters folded into one mask) ─────

    private byte[] _mask = new byte[1024];
    private byte[] _direct = new byte[1024];   // 1 = pixel written by a direct real-blitter blit (RLE mode: not snapped)
    private bool _rle;                         // RunBased/SafeRLE blitter (paths larger than the 32-px mask)
    private bool _forceRle;                    // SkAAClip drawing: noRealBlitter everywhere
    private int _mx0, _my0, _mw, _mh;
    private bool _safe;   // SafeRLE (clamp) vs CatchOverflow
    private int[] _rowMin = new int[64], _rowMax = new int[64];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Add(int x, int y, int alpha)
    {
        int lx = x - _mx0, ly = y - _my0;
        if ((uint)lx >= (uint)_mw || (uint)ly >= (uint)_mh || alpha == 0)
            return;
        int i = ly * _mw + lx;
        int v = _mask[i] + alpha;
        _mask[i] = (byte)(_safe ? Math.Min(255, v) : v - (v >> 8));
        _direct[i] = 0;
        Touch(lx, ly);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Set(int x, int y, int alpha)
    {
        int lx = x - _mx0, ly = y - _my0;
        if ((uint)lx >= (uint)_mw || (uint)ly >= (uint)_mh)
            return;
        _mask[ly * _mw + lx] = (byte)alpha;
        _direct[ly * _mw + lx] = 1;
        Touch(lx, ly);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Touch(int lx, int ly)
    {
        if (lx < _rowMin[ly])
            _rowMin[ly] = lx;
        if (lx > _rowMax[ly])
            _rowMax[ly] = lx;
    }

    private void AddRun(int x, int y, int len, int alpha)
    {
        for (int i = 0; i < len; i++)
            Add(x + i, y, alpha);
    }

    private static int TrapezoidToAlpha(int l1, int l2)
    {
        int area = (l1 + l2) / 2;
        return (area >> 8) & 0xFF;
    }
    private static int PartialTriangleToAlpha(int a, int b) => ((a >> 11) * (a >> 11) * (b >> 11)) >> 8 & 0xFF;
    private static int GetPartialAlpha(int alpha, int fullAlpha) => (alpha * fullAlpha) >> 8;
    private static int FixedToAlpha(int f) => FixedRoundToInt(0xFF * f) & 0xFF;   // get_partial_alpha(0xFF, f)
    private static int PartialAlphaHeight(int alpha, int partialHeight) => FixedRoundToInt(alpha * partialHeight);

    private void BlitSingleAlpha(int y, int x, int alpha, int fullAlpha, bool noRealBlitter, bool needSafeCheck)
    {
        if (fullAlpha == 0xFF && !noRealBlitter)
            Set(x, y, alpha);
        else
            AddSafe(x, y, GetPartialAlpha(alpha, fullAlpha), needSafeCheck);
    }

    private void BlitTwoAlphas(int y, int x, int a1, int a2, int fullAlpha, bool noRealBlitter, bool needSafeCheck)
    {
        if (fullAlpha == 0xFF && !noRealBlitter)
        {
            Set(x, y, a1);
            Set(x + 1, y, a2);
        }
        else
        {
            AddSafe(x, y, a1, needSafeCheck);
            AddSafe(x + 1, y, a2, needSafeCheck);
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private void BlitFullAlpha(int y, int x, int len, int fullAlpha, bool noRealBlitter, bool needSafeCheck)
    {
        if (fullAlpha == 0xFF && !noRealBlitter)
        {
            for (int i = 0; i < len; i++)
                Set(x + i, y, 0xFF);
        }
        else
        for (int i = 0; i < len; i++)
            AddSafe(x + i, y, fullAlpha, needSafeCheck);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private void AddSafe(int x, int y, int alpha, bool safe)
    {
        if (!safe)
        {
            Add(x, y, alpha);
            return;
        }
        int lx = x - _mx0, ly = y - _my0;
        if ((uint)lx >= (uint)_mw || (uint)ly >= (uint)_mh || alpha == 0)
            return;
        int i = ly * _mw + lx;
        _mask[i] = (byte)Math.Min(255, _mask[i] + alpha);
        _direct[i] = 0;
        Touch(lx, ly);
    }

    private readonly byte[] _quickAlphas = new byte[64];
    private byte[] _alphas = new byte[64], _tempAlphas = new byte[64];

    private void ComputeAlphaAboveLine(byte[] alphas, int off, int l, int r, int dY, int fullAlpha)
    {
        int R = FixedCeilToInt(r);
        if (R == 0)
            return;
        if (R == 1)
        {
            alphas[off] = (byte)GetPartialAlpha(((R << 17) - l - r) >> 9, fullAlpha);
            return;
        }
        int first = Fixed1 - l, last = r - ((R - 1) << 16);
        int firstH = FixedMul(first, dY);
        alphas[off] = (byte)(FixedMul(first, firstH) >> 9);
        int alpha16 = firstH + (dY >> 1);
        for (int i = 1; i < R - 1; ++i)
        {
            alphas[off + i] = (byte)(alpha16 >> 8);
            alpha16 += dY;
        }
        alphas[off + R - 1] = (byte)(fullAlpha - PartialTriangleToAlpha(last, dY));
    }

    private void ComputeAlphaBelowLine(byte[] alphas, int off, int l, int r, int dY, int fullAlpha)
    {
        int R = FixedCeilToInt(r);
        if (R == 0)
            return;
        if (R == 1)
        {
            alphas[off] = (byte)GetPartialAlpha(TrapezoidToAlpha(l, r), fullAlpha);
            return;
        }
        int first = Fixed1 - l, last = r - ((R - 1) << 16);
        int lastH = FixedMul(last, dY);
        alphas[off + R - 1] = (byte)(FixedMul(last, lastH) >> 9);
        int alpha16 = lastH + (dY >> 1);
        for (int i = R - 2; i > 0; i--)
        {
            alphas[off + i] = (byte)((alpha16 >> 8) & 0xFF);
            alpha16 += dY;
        }
        alphas[off] = (byte)(fullAlpha - PartialTriangleToAlpha(first, dY));
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private void BlitAaaTrapezoidRow(int y, int ul, int ur, int ll, int lr, int lDY, int rDY, int fullAlpha, bool noRealBlitter, bool needSafeCheck)
    {
        int L = FixedFloorToInt(ul), R = FixedCeilToInt(lr);
        int len = R - L;
        if (len == 1)
        {
            int alpha = TrapezoidToAlpha(ur - ul, lr - ll);
            BlitSingleAlpha(y, L, alpha, fullAlpha, noRealBlitter, needSafeCheck);
            return;
        }
        if (len <= 0)
            return;
        if (_alphas.Length < len + 1)
        {
            _alphas = new byte[(len + 1) * 2];
            _tempAlphas = new byte[(len + 1) * 2];
        }
        var alphas = _alphas;
        var temp = _tempAlphas;
        for (int i = 0; i < len; ++i)
            alphas[i] = (byte)fullAlpha;
        int uL = FixedFloorToInt(ul), lL = FixedCeilToInt(ll);
        if (uL + 2 == lL)
        {
            int first = (uL << 16) + Fixed1 - ul, second = ll - ul - first;
            int a1 = fullAlpha - PartialTriangleToAlpha(first, lDY), a2 = PartialTriangleToAlpha(second, lDY);
            alphas[0] = (byte)(alphas[0] > a1 ? alphas[0] - a1 : 0);
            alphas[1] = (byte)(alphas[1] > a2 ? alphas[1] - a2 : 0);
        }
        else
        {
            ComputeAlphaBelowLine(temp, uL - L, ul - (uL << 16), ll - (uL << 16), lDY, fullAlpha);
            for (int i = uL; i < lL; ++i)
                alphas[i - L] = (byte)(alphas[i - L] > temp[i - L] ? alphas[i - L] - temp[i - L] : 0);
        }
        int uR = FixedFloorToInt(ur), lR = FixedCeilToInt(lr);
        if (uR + 2 == lR)
        {
            int first = (uR << 16) + Fixed1 - ur, second = lr - ur - first;
            int a1 = PartialTriangleToAlpha(first, rDY), a2 = fullAlpha - PartialTriangleToAlpha(second, rDY);
            alphas[len - 2] = (byte)(alphas[len - 2] > a1 ? alphas[len - 2] - a1 : 0);
            alphas[len - 1] = (byte)(alphas[len - 1] > a2 ? alphas[len - 1] - a2 : 0);
        }
        else
        {
            ComputeAlphaAboveLine(temp, uR - L, ur - (uR << 16), lr - (uR << 16), rDY, fullAlpha);
            for (int i = uR; i < lR; ++i)
                alphas[i - L] = (byte)(alphas[i - L] > temp[i - L] ? alphas[i - L] - temp[i - L] : 0);
        }
        if (fullAlpha == 0xFF && !noRealBlitter)
        {
            for (int i = 0; i < len; i++)
                Set(L + i, y, alphas[i]);
        }
        else
        for (int i = 0; i < len; i++)
            AddSafe(L + i, y, alphas[i], needSafeCheck);
    }

    private static int ApproximateIntersection(int l1, int r1, int l2, int r2)
    {
        if (l1 > r1)
            (l1, r1) = (r1, l1);
        if (l2 > r2)
            (l2, r2) = (r2, l2);
        return (Math.Max(l1, l2) + Math.Min(r1, r2)) / 2;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private void BlitTrapezoidRow(int y, int ul, int ur, int ll, int lr, int lDY, int rDY, int fullAlpha, bool noRealBlitter = false, bool needSafeCheck = false)
    {
        if (ul > ur)
            return;
        if (ll > lr)
            ll = lr = ApproximateIntersection(ul, ll, ur, lr);
        if (ul == ur && ll == lr)
            return;
        if (ul > ll)
            (ul, ll) = (ll, ul);
        if (ur > lr)
            (ur, lr) = (lr, ur);
        int joinLeft = FixedCeilToFixed(ll), joinRite = FixedFloorToFixed(ur);
        if (joinLeft <= joinRite)
        {
            if (ul < joinLeft)
            {
                int len = FixedCeilToInt(joinLeft - ul);
                if (len == 1)
                {
                    int alpha = TrapezoidToAlpha(joinLeft - ul, joinLeft - ll);
                    BlitSingleAlpha(y, ul >> 16, alpha, fullAlpha, noRealBlitter, needSafeCheck);
                }
                else if (len == 2)
                {
                    int first = joinLeft - Fixed1 - ul, second = ll - ul - first;
                    int a1 = PartialTriangleToAlpha(first, lDY), a2 = fullAlpha - PartialTriangleToAlpha(second, lDY);
                    BlitTwoAlphas(y, ul >> 16, a1, a2, fullAlpha, noRealBlitter, needSafeCheck);
                }
                else
                    BlitAaaTrapezoidRow(y, ul, joinLeft, ll, joinLeft, lDY, int.MaxValue, fullAlpha, noRealBlitter, needSafeCheck);
            }
            if (joinLeft < joinRite)
                BlitFullAlpha(y, FixedFloorToInt(joinLeft), FixedFloorToInt(joinRite - joinLeft), fullAlpha, noRealBlitter, needSafeCheck);
            if (lr > joinRite)
            {
                int len = FixedCeilToInt(lr - joinRite);
                if (len == 1)
                {
                    int alpha = TrapezoidToAlpha(ur - joinRite, lr - joinRite);
                    BlitSingleAlpha(y, joinRite >> 16, alpha, fullAlpha, noRealBlitter, needSafeCheck);
                }
                else if (len == 2)
                {
                    int first = joinRite + Fixed1 - ur, second = lr - ur - first;
                    int a1 = fullAlpha - PartialTriangleToAlpha(first, rDY), a2 = PartialTriangleToAlpha(second, rDY);
                    BlitTwoAlphas(y, joinRite >> 16, a1, a2, fullAlpha, noRealBlitter, needSafeCheck);
                }
                else
                    BlitAaaTrapezoidRow(y, joinRite, ur, joinRite, lr, int.MaxValue, rDY, fullAlpha, noRealBlitter, needSafeCheck);
            }
        }
        else
            BlitAaaTrapezoidRow(y, ul, ur, ll, lr, lDY, rDY, fullAlpha, noRealBlitter, needSafeCheck);
    }

    // ── fill entry ───────────────────────────────────────────────────────────────

    /// <summary>Fill a device path with Skia AAA coverage into <paramref name="blitter"/> (device [0,w)×[0,h)).</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    public void Fill(PathData path, bool evenOdd, int devW, int devH, Blitter blitter) => Fill(path, evenOdd, 0, 0, devW, devH, false, blitter);

    /// <summary>Fill with the clip rect [cl,cr)×[ct,cb) (canvas bounds, or the AA clip's bounds) — Skia AAAFillPath.
    /// <paramref name="forceRLE"/> = drawing through an AA clip (SkAAClip): no mask blitter, all coverage accumulated.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    public void Fill(PathData path, bool evenOdd, int cl, int ct, int cr, int cb, bool forceRLE, Blitter blitter)
    {
        var (bl, bt, br, bb) = path.Bounds();
        int irL = (int)MathF.Floor(bl), irT = (int)MathF.Floor(bt), irR = (int)MathF.Ceiling(br), irB = (int)MathF.Ceiling(bb);
        if (irR <= irL || irB <= irT)
            return;
        if (irR <= cl || irB <= ct || irL >= cr || irT >= cb)
            return;
        bool contained = irL >= cl && irT >= ct && irR <= cr && irB <= cb;
        // mask covers ir ∩ clip
        _mx0 = Math.Max(irL, cl);
        _my0 = Math.Max(irT, ct);
        int mx1 = Math.Min(irR, cr), my1 = Math.Min(irB, cb);
        _mw = mx1 - _mx0;
        _mh = my1 - _my0;
        if (_mw <= 0 || _mh <= 0)
            return;
        if (_mask.Length < _mw * _mh)
        {
            _mask = new byte[Math.Max(_mw * _mh, _mask.Length * 2)];
            _direct = new byte[_mask.Length];
        }
        if (_rowMin.Length < _mh)
        {
            _rowMin = new int[_mh * 2];
            _rowMax = new int[_mh * 2];
        }
        for (int i = 0; i < _mh; i++)
        {
            _rowMin[i] = int.MaxValue;
            _rowMax[i] = -1;
        }

        bool convex = IsConvex(path);
        bool smallMask = !forceRLE && (irR - irL) <= 32 && ((irR - irL + 3) & ~3) * (irB - irT) <= 1024;
        _safe = !smallMask && !convex;
        _rle = !smallMask;
        _forceRle = forceRLE;

        if (smallMask && path.IsRect(out float rl, out float rt, out float rr, out float rb))
        {
            // TryBlitFatAntiRect
            rl = MathF.Max(rl, cl);
            rt = MathF.Max(rt, ct);
            rr = MathF.Min(rr, cr);
            rb = MathF.Min(rb, cb);
            if (!(rl < rr && rt < rb))
                return;
            int fl = (int)MathF.Floor(rl), fr = (int)MathF.Ceiling(rr);
            if (fr - fl >= 3)
            {
                BlitFatAntiRect(rl, rt, rr, rb, blitter);
                return;
            }
        }

        BuildEdges(path, !contained, cl, ct, cr, cb);
        int count = _list.Count;
        if (count == 0)
            return;
        // sort (fUpperY, fX, fDX) and link
        _list.Sort((a, b) =>
        {
            int c = a.UpperY.CompareTo(b.UpperY);
            if (c != 0)
                return c;
            c = a.X.CompareTo(b.X);
            return c != 0 ? c : a.DX.CompareTo(b.DX);
        });
        for (int i = 0; i < count; i++)
        {
            _list[i].Prev = i > 0 ? _list[i - 1] : _head;
            _list[i].Next = i + 1 < count ? _list[i + 1] : _tail;
        }
        _head.Prev = null;
        _head.Next = _list[0];
        _head.UpperY = _head.LowerY = int.MinValue;
        _head.X = int.MinValue;
        _head.DX = 0;
        _head.DY = int.MaxValue;
        _head.UpperX = int.MinValue;
        _tail.Prev = _list[count - 1];
        _tail.Next = null;
        _tail.UpperY = _tail.LowerY = int.MaxValue;
        _tail.X = int.MaxValue;
        _tail.DX = 0;
        _tail.DY = int.MaxValue;
        _tail.UpperX = int.MaxValue;
        _head.CurveCount = _tail.CurveCount = 0;

        int startY = irT, stopY = irB;
        if (!contained)
        {
            startY = Math.Max(startY, ct);
            stopY = Math.Min(stopY, cb);
        }
        int leftBound = cl << 16, rightBound = cr << 16;
        if (smallMask)
        {
            leftBound = Math.Max(leftBound, irL << 16);
            rightBound = Math.Min(rightBound, irR << 16);
        }
        if (convex && count >= 2)
            WalkConvexEdges(startY, stopY, leftBound, rightBound);
        else
        {
            bool skipIntersect = path.PtCount > (stopY - startY) * 2;
            WalkEdges(evenOdd, startY, stopY, leftBound, rightBound, skipIntersect);
        }
        // [perf-canvas] a large shape whose blitter shades rows independently: its rows in parallel (the same coverage and the
        // same per-pixel maths for every pixel — the same bytes as one row after another)
        if ((long)_mw * _mh >= ParallelMaskPixels && _mh >= 32 && blitter.ConcurrentRows && Environment.ProcessorCount > 1)
        {
            int first = -1, last = -1;
            for (int ly = 0; ly < _mh; ly++)
            if (_rowMax[ly] >= _rowMin[ly])
            {
                if (first < 0)
                    first = ly;
                last = ly;
            }
            if (first < 0)
                return;
            blitter.PrepareRows(_my0 + first, _my0 + last + 1);
            _pb = blitter;
            _pFirst = first;
            _pRows = last - first + 1;
            _pChunks = Math.Min(Environment.ProcessorCount, (_pRows + 15) / 16);
            Parallel.For(0, _pChunks, _rowChunk ??= BlitRowChunk);
            _pb = null;
            return;
        }
        // blit the mask row by row
        for (int ly = 0; ly < _mh; ly++)
            BlitMaskRow(blitter, ly, concurrent: false);
    }

    /// <summary>[perf-canvas] Masks of at least this many pixels blit their rows in parallel.</summary>
    private const int ParallelMaskPixels = 1 << 16;
    private Blitter? _pb;
    private int _pFirst, _pRows, _pChunks;
    private Action<int>? _rowChunk;
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private void BlitRowChunk(int c)
    {
        int a = _pFirst + (int)((long)_pRows * c / _pChunks), b = _pFirst + (int)((long)_pRows * (c + 1) / _pChunks);
        for (int ly = a; ly < b; ly++)
            BlitMaskRow(_pb!, ly, concurrent: true);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private void BlitMaskRow(Blitter blitter, int ly, bool concurrent)
    {
        int a = _rowMin[ly], b = _rowMax[ly];
        if (b < a)
            return;
        int row = ly * _mw;
        if (_rle)
        {
            // RunBasedAdditiveBlitter::flush → snapAlpha (>247 → 255, <8 → 0) for accumulated runs
            for (int i = row + a; i <= row + b; i++)
            {
                if (_direct[i] != 0)
                    continue;
                int v = _mask[i];
                _mask[i] = (byte)(v > 247 ? 255 : v < 8 ? 0 : v);
            }
        }
        if (concurrent)
            blitter.BlitAntiRowConcurrent(_my0 + ly, _mx0 + a, b - a + 1, _mask.AsSpan(row + a, b - a + 1));
        else
            blitter.BlitAntiRow(_my0 + ly, _mx0 + a, b - a + 1, _mask.AsSpan(row + a, b - a + 1));
        Array.Clear(_mask, row + a, b - a + 1);
        Array.Clear(_direct, row + a, b - a + 1);
    }

    private byte[] _fatRow = new byte[64];

    private static int ScalarToAlphaSnap(float a)
    {
        int alpha = (int)(byte)(int)(a * 255);
        return alpha > 247 ? 0xFF : alpha < 8 ? 0 : alpha;
    }

    /// <summary>SkBlitter::blitFatAntiRect (small rect paths ≥ 3 px wide; no y snapping).</summary>
    private void BlitFatAntiRect(float l, float t, float r, float b, Blitter blitter)
    {
        int bl = (int)MathF.Floor(l), bt = (int)MathF.Floor(t), br = (int)MathF.Ceiling(r), bb = (int)MathF.Ceiling(b);
        int w = br - bl, h = bb - bt;
        if (h == 0)
            return;
        float partialL = bl + 1 - l, partialR = r - (br - 1), partialT = bt + 1 - t, partialB = b - (bb - 1);
        if (h == 1)
            partialT = b - t;
        if (_fatRow.Length < w)
            _fatRow = new byte[w * 2];
        var row = _fatRow;
        void Row(int y, float pt)
        {
            int mid = ScalarToAlphaSnap(pt);
            row[0] = (byte)ScalarToAlphaSnap(partialL * pt);
            for (int i = 1; i < w - 1; i++)
                row[i] = (byte)mid;
            row[w - 1] = (byte)ScalarToAlphaSnap(partialR * pt);
        }
        Row(bt, partialT);
        blitter.BlitAntiRow(bt, bl, w, row.AsSpan(0, w));
        if (h > 2)
        {
            int la = ScalarToAlphaSnap(partialL), ra = ScalarToAlphaSnap(partialR);
            blitter.BlitV(bl, bt + 1, h - 2, la);
            blitter.BlitRect(bl + 1, bt + 1, w - 2, h - 2);
            blitter.BlitV(br - 1, bt + 1, h - 2, ra);
        }
        if (h > 1)
        {
            Row(bb - 1, partialB);
            blitter.BlitAntiRow(bb - 1, bl, w, row.AsSpan(0, w));
        }
    }

    // ── convex walker ────────────────────────────────────────────────────────────

    private static bool IsSmoothEnough(Edge thisEdge, Edge nextEdge)
    {
        if (thisEdge.CurveCount < 0)
        {
            int ddshift = thisEdge.CurveShift;
            return Math.Abs(thisEdge.CDx) >> 1 >= Math.Abs(thisEdge.CDDx) >> ddshift &&
                   Math.Abs(thisEdge.CDy) >> 1 >= Math.Abs(thisEdge.CDDy) >> ddshift &&
                   (thisEdge.CDy - (thisEdge.CDDy >> ddshift)) >> thisEdge.CubicDShift >= Fixed1;
        }
        if (thisEdge.CurveCount > 0)
        {
            return Math.Abs(thisEdge.QDx) >> 1 >= Math.Abs(thisEdge.QDDx) &&
                   Math.Abs(thisEdge.QDy) >> 1 >= Math.Abs(thisEdge.QDDy) &&
                   (thisEdge.QDy - thisEdge.QDDy) >> thisEdge.CurveShift >= Fixed1;
        }
        return Math.Abs(nextEdge.DX - thisEdge.DX) <= Fixed1 && nextEdge.LowerY - nextEdge.UpperY >= Fixed1;
    }

    private static bool IsSmoothEnough(Edge leftE, Edge riteE, Edge currE, int stopY)
    {
        if (currE.UpperY >= stopY << 16)
            return false;
        if (leftE.LowerY + Fixed1 < riteE.LowerY)
            return IsSmoothEnough(leftE, currE);
        if (leftE.LowerY > riteE.LowerY + Fixed1)
            return IsSmoothEnough(riteE, currE);
        var nextCurrE = currE.Next!;
        if (nextCurrE.UpperY >= stopY << 16)
            return false;
        if (nextCurrE.UpperX < currE.UpperX)
            (currE, nextCurrE) = (nextCurrE, currE);
        return IsSmoothEnough(leftE, currE) && IsSmoothEnough(riteE, nextCurrE);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private void WalkConvexEdges(int startY, int stopY, int leftBound, int riteBound)
    {
        var leftE = _head.Next!;
        var riteE = leftE.Next!;
        var currE = riteE.Next!;
        int y = Math.Max(leftE.UpperY, riteE.UpperY);
        int guard = 0;
        while (guard++ < 10_000_000)
        {
            if (leftE.LowerY <= y)
            {
                if (UpdateEdge(leftE))
                {
                    if (FixedFloorToInt(currE.UpperY) >= stopY)
                        return;
                    leftE = currE;
                    currE = currE.Next!;
                    if (leftE == _tail)
                        return;
                }
                continue;
            }
            if (riteE.LowerY <= y)
            {
                if (UpdateEdge(riteE))
                {
                    if (FixedFloorToInt(currE.UpperY) >= stopY)
                        return;
                    riteE = currE;
                    currE = currE.Next!;
                    if (riteE == _tail)
                        return;
                }
                continue;
            }
            if (FixedFloorToInt(y) >= stopY)
                break;
            GoY(leftE, y);
            GoY(riteE, y);
            if (leftE.X > riteE.X || (leftE.X == riteE.X && leftE.DX > riteE.DX))
                (leftE, riteE) = (riteE, leftE);
            int localBot = Math.Min(leftE.LowerY, riteE.LowerY);
            if (IsSmoothEnough(leftE, riteE, currE, stopY))
                localBot = FixedCeilToFixed(localBot);
            localBot = Math.Min(localBot, stopY << 16);
            int left = Math.Max(leftBound, leftE.X), dLeft = leftE.DX;
            int rite = Math.Min(riteBound, riteE.X), dRite = riteE.DX;
            if ((dLeft | dRite) == 0)
            {
                int fullLeft = FixedCeilToInt(left), fullRite = FixedFloorToInt(rite);
                int partialLeft = (fullLeft << 16) - left, partialRite = rite - (fullRite << 16);
                int fullTop = FixedCeilToInt(y), fullBot = FixedFloorToInt(localBot);
                int partialTop = (fullTop << 16) - y, partialBot = localBot - (fullBot << 16);
                if (fullTop > fullBot)
                {
                    partialTop -= Fixed1 - partialBot;
                    partialBot = 0;
                }
                if (fullRite >= fullLeft)
                {
                    if (partialTop > 0)
                    {
                        if (partialLeft > 0)
                            Add(fullLeft - 1, fullTop - 1, FixedToAlpha(FixedMul(partialTop, partialLeft)));
                        AddRun(fullLeft, fullTop - 1, fullRite - fullLeft, FixedToAlpha(partialTop));
                        if (partialRite > 0)
                            Add(fullRite, fullTop - 1, FixedToAlpha(FixedMul(partialTop, partialRite)));
                    }
                    if (fullBot > fullTop && (fullRite > fullLeft || FixedToAlpha(partialLeft) > 0 || FixedToAlpha(partialRite) > 0))
                    {
                        int la = FixedToAlpha(partialLeft), ra = FixedToAlpha(partialRite);
                        for (int yy = fullTop; yy < fullBot; yy++)
                        {
                            if (la > 0)
                                Add(fullLeft - 1, yy, la);
                            AddRun(fullLeft, yy, fullRite - fullLeft, 0xFF);
                            if (ra > 0)
                                Add(fullRite, yy, ra);
                        }
                    }
                    if (partialBot > 0)
                    {
                        if (partialLeft > 0)
                            Add(fullLeft - 1, fullBot, FixedToAlpha(FixedMul(partialBot, partialLeft)));
                        AddRun(fullLeft, fullBot, fullRite - fullLeft, FixedToAlpha(partialBot));
                        if (partialRite > 0)
                            Add(fullRite, fullBot, FixedToAlpha(FixedMul(partialBot, partialRite)));
                    }
                }
                else
                {
                    if (partialTop > 0)
                        Add(fullLeft - 1, fullTop - 1, FixedToAlpha(FixedMul(partialTop, rite - left)));
                    if (fullBot > fullTop)
                    {
                        int a = FixedToAlpha(rite - left);
                        for (int yy = fullTop; yy < fullBot; yy++)
                            Add(fullLeft - 1, yy, a);
                    }
                    if (partialBot > 0)
                        Add(fullLeft - 1, fullBot, FixedToAlpha(FixedMul(partialBot, rite - left)));
                }
                y = localBot;
            }
            else
            {
                const int SnapDigit = Fixed1 >> 4, SnapHalf = SnapDigit >> 1, SnapMask = -1 ^ (SnapDigit - 1);
                left += SnapHalf;
                rite += SnapHalf;
                int count = FixedCeilToInt(localBot) - FixedFloorToInt(y);
                if (count > 1)
                {
                    if ((int)(y & 0xFFFF0000) != y)
                    {
                        count--;
                        int nextY = FixedCeilToFixed(y + 1);
                        int dY = nextY - y;
                        int nextLeft = left + FixedMul(dLeft, dY), nextRite = rite + FixedMul(dRite, dY);
                        BlitTrapezoidRow(y >> 16, left & SnapMask, rite & SnapMask, nextLeft & SnapMask, nextRite & SnapMask,
                                         leftE.DY, riteE.DY, PartialAlphaHeight(0xFF, dY));
                        left = nextLeft;
                        rite = nextRite;
                        y = nextY;
                    }
                    while (count > 1)
                    {
                        count--;
                        int nextY = y + Fixed1, nextLeft = left + dLeft, nextRite = rite + dRite;
                        BlitTrapezoidRow(y >> 16, left & SnapMask, rite & SnapMask, nextLeft & SnapMask, nextRite & SnapMask,
                                         leftE.DY, riteE.DY, 0xFF);
                        left = nextLeft;
                        rite = nextRite;
                        y = nextY;
                    }
                }
                {
                    int dY = localBot - y;
                    int nextLeft = Math.Max(left + FixedMul(dLeft, dY), leftBound + SnapHalf);
                    int nextRite = Math.Min(rite + FixedMul(dRite, dY), riteBound + SnapHalf);
                    BlitTrapezoidRow(y >> 16, left & SnapMask, rite & SnapMask, nextLeft & SnapMask, nextRite & SnapMask,
                                     leftE.DY, riteE.DY, PartialAlphaHeight(0xFF, dY));
                    left = nextLeft;
                    rite = nextRite;
                    y = localBot;
                    left -= SnapHalf;
                    rite -= SnapHalf;
                }
            }
            leftE.X = left;
            riteE.X = rite;
            leftE.Y = riteE.Y = y;
        }
    }

    // ── general walker ───────────────────────────────────────────────────────────

    private static void UpdateNextNextY(int y, int nextY, ref int nextNextY)
    {
        if (y > nextY && y < nextNextY)
            nextNextY = y;
    }

    private static void CheckIntersection(Edge edge, int nextY, ref int nextNextY)
    {
        if (edge.Prev!.Prev != null && edge.Prev.X + edge.Prev.DX > edge.X + edge.DX)
            nextNextY = nextY + (Fixed1 >> Accuracy);
    }

    private static void RemoveEdge(Edge e)
    {
        e.Prev!.Next = e.Next;
        e.Next!.Prev = e.Prev;
    }

    private static void InsertEdgeAfter(Edge e, Edge afterMe)
    {
        e.Prev = afterMe;
        e.Next = afterMe.Next;
        afterMe.Next!.Prev = e;
        afterMe.Next = e;
    }

    private static void BackwardInsertEdgeBasedOnX(Edge e)
    {
        int x = e.X;
        var prev = e.Prev!;
        while (prev.Prev != null && prev.X > x)
            prev = prev.Prev;
        if (prev.Next != e)
        {
            RemoveEdge(e);
            InsertEdgeAfter(e, prev);
        }
    }

    private static Edge BackwardInsertStart(Edge prev, int x)
    {
        while (prev.Prev != null && prev.X > x)
            prev = prev.Prev;
        return prev;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private static void InsertNewEdges(Edge newEdge, int y, ref int nextNextY)
    {
        if (newEdge.UpperY > y)
        {
            UpdateNextNextY(newEdge.UpperY, y, ref nextNextY);
            return;
        }
        var prev = newEdge.Prev!;
        if (prev.X <= newEdge.X)
        {
            while (newEdge.UpperY <= y)
            {
                CheckIntersection(newEdge, y, ref nextNextY);
                UpdateNextNextY(newEdge.LowerY, y, ref nextNextY);
                newEdge = newEdge.Next!;
            }
            UpdateNextNextY(newEdge.UpperY, y, ref nextNextY);
            return;
        }
        var start = BackwardInsertStart(prev, newEdge.X);
        do
        {
            var next = newEdge.Next!;
            bool skip = false;
            while (true)
            {
                if (start.Next == newEdge)
                {
                    skip = true;
                    break;
                }
                var after = start.Next!;
                if (after.X >= newEdge.X)
                    break;
                start = after;
            }
            if (!skip)
            {
                RemoveEdge(newEdge);
                InsertEdgeAfter(newEdge, start);
            }
            CheckIntersection(newEdge, y, ref nextNextY);
            UpdateNextNextY(newEdge.LowerY, y, ref nextNextY);
            start = newEdge;
            newEdge = next;
        } while (newEdge.UpperY <= y);
        UpdateNextNextY(newEdge.UpperY, y, ref nextNextY);
    }

    private static bool EdgesTooClose(Edge? prev, Edge? next, int lowerY)
        => next != null && prev != null && next.UpperY < lowerY && prev.X + Fixed1 >= next.X - Math.Abs(next.DX);

    private static bool EdgesTooClose(int prevRite, int ul, int ll)
        => prevRite > FixedFloorToInt(ul) || prevRite > FixedFloorToInt(ll);

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private void WalkEdges(bool evenOdd, int startY, int stopY, int leftClip, int rightClip, bool skipIntersect)
    {
        _head.X = _head.UpperX = leftClip;
        _tail.X = _tail.UpperX = rightClip;
        int y = Math.Max(_head.Next!.UpperY & ~(Fixed1 - 1), startY << 16);
        int nextNextY = int.MaxValue;
        {
            Edge edge;
            for (edge = _head.Next!; edge.UpperY <= y; edge = edge.Next!)
            {
                GoY(edge, y);
                UpdateNextNextY(edge.LowerY, y, ref nextNextY);
            }
            UpdateNextNextY(edge.UpperY, y, ref nextNextY);
        }
        int windingMask = evenOdd ? 1 : -1;
        int guard = 0;
        while (guard++ < 50_000_000)
        {
            int w = 0;
            bool inInterval = false;
            int prevX = _head.X;
            int nextY = Math.Min(nextNextY, FixedCeilToFixed(y + 1));
            var currE = _head.Next!;
            Edge leftE = _head;
            int left = leftClip;
            int leftDY = 0;
            int prevRite = FixedFloorToInt(leftClip);
            nextNextY = int.MaxValue;
            int yShift = 0;
            if (((nextY - y) & (Fixed1 >> 2)) != 0)
            {
                yShift = 2;
                nextY = y + (Fixed1 >> 2);
            }
            else if (((nextY - y) & (Fixed1 >> 1)) != 0)
            {
                yShift = 1;
            }
            int fullAlpha = FixedToAlpha(nextY - y);
            while (currE.UpperY <= y)
            {
                w += currE.Winding;
                bool prevIn = inInterval;
                inInterval = (w & windingMask) != 0;
                bool isLeft = inInterval && !prevIn;
                bool isRite = !inInterval && prevIn;
                if (isRite)
                {
                    int rite = currE.X;
                    GoY(currE, nextY, yShift);
                    int nextLeft = Math.Max(leftClip, leftE.X);
                    rite = Math.Min(rightClip, rite);
                    int nextRite = Math.Min(rightClip, currE.X);
                    BlitTrapezoidRow(y >> 16, left, rite, nextLeft, nextRite, leftDY, currE.DY, fullAlpha,
                                     _forceRle || (fullAlpha == 0xFF && (EdgesTooClose(prevRite, left, leftE.X) || EdgesTooClose(currE, currE.Next, nextY))), true);
                    prevRite = FixedCeilToInt(Math.Max(rite, currE.X));
                }
                else
                {
                    if (isLeft)
                    {
                        left = Math.Max(currE.X, leftClip);
                        leftDY = currE.DY;
                        leftE = currE;
                    }
                    GoY(currE, nextY, yShift);
                }
                var next = currE.Next!;
                while (currE.LowerY <= nextY)
                {
                    if (currE.CurveCount < 0)
                    {
                        KeepContinuous(currE);
                        if (!UpdateCubic(currE))
                            break;
                    }
                    else if (currE.CurveCount > 0)
                    {
                        KeepContinuous(currE);
                        if (!UpdateQuadratic(currE))
                            break;
                    }
                    else
                        break;
                }
                if (currE.LowerY <= nextY)
                    RemoveEdge(currE);
                else
                {
                    UpdateNextNextY(currE.LowerY, nextY, ref nextNextY);
                    int newX = currE.X;
                    if (newX < prevX)
                        BackwardInsertEdgeBasedOnX(currE);
                    else
                        prevX = newX;
                    if (!skipIntersect)
                        CheckIntersection(currE, nextY, ref nextNextY);
                }
                currE = next;
            }
            if (inInterval)
                BlitTrapezoidRow(y >> 16, left, rightClip, Math.Max(leftClip, leftE.X), rightClip, leftDY, 0, fullAlpha,
                                 _forceRle || (fullAlpha == 0xFF && EdgesTooClose(prevRite, left, leftE.X)), true);
            y = nextY;
            if (y >= stopY << 16)
                break;
            InsertNewEdges(currE, y, ref nextNextY);
        }
    }
}
