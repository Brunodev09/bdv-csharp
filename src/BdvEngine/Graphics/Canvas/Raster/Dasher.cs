using System.Numerics;

namespace BdvEngine.CanvasRaster;

/// <summary>
/// SkDashPathEffect + SkContourMeasure: splits each contour into dash pieces (sub-curves, not polylines), joins the
/// last and first dash of closed contours, and emits zero-length dashes as zero-length lines (so round/square caps show).
/// </summary>
internal sealed class Dasher
{
    private struct Seg
    {
        public float Distance; public float T; public int Pt; public Verb Type;
    }

    private readonly List<Seg> _segs = new();
    private readonly List<Vector2> _pts = new();
    private readonly List<float> _ws = new();
    private float _tolerance;

    public void Dash(PathData src, PathData dst, ReadOnlySpan<float> intervals, float phase, float resScale)
    {
        dst.Reset();
        int count = intervals.Length;
        float len = 0;
        foreach (var v in intervals)
            len += v;
        if (!(len > 0) || !float.IsFinite(len))
        {
            dst.CopyFrom(src);
            return;
        }
        // CalcDashParameters
        if (phase < 0)
        {
            phase = -phase;
            if (phase > len)
                phase %= len;
            phase = len - phase;
            if (phase == len)
                phase = 0;
        }
        else if (phase >= len)
            phase %= len;
        int initialIndex = 0;
        float initialLen = intervals[0];
        {
            float ph = phase;
            bool found = false;
            for (int i = 0; i < count; i++)
            {
                float gap = intervals[i];
                if (ph > gap || (ph == gap && gap != 0))
                    ph -= gap;
                else
                {
                    initialIndex = i;
                    initialLen = gap - ph;
                    found = true;
                    break;
                }
            }
            if (!found)
            {
                initialIndex = 0;
                initialLen = intervals[0];
            }
        }
        _tolerance = 0.5f / resScale;

        int pi = 0, wi = 0;
        for (int v = 0; v < src.VerbCount;)
        {
            // gather one contour
            if (src.Verbs[v] != Verb.Move)
            {
                v++;
                continue;
            }
            _segs.Clear();
            _pts.Clear();
            _ws.Clear();
            Vector2 start = src.Pts[pi++];
            v++;
            _pts.Add(start);
            float distance = 0;
            bool closed = false;
            Vector2 last = start;
            while (v < src.VerbCount && src.Verbs[v] != Verb.Move)
            {
                switch (src.Verbs[v])
                {
                    case Verb.Line:
                        {
                            var p = src.Pts[pi++];
                            float d = Vector2.Distance(last, p);
                            if (d > 0)
                            {
                                distance += d;
                                _segs.Add(new Seg { Distance = distance, T = 1, Pt = _pts.Count - 1, Type = Verb.Line });
                            }
                            _pts.Add(p);
                            last = p;
                            break;
                        }
                    case Verb.Quad:
                        {
                            int ptIndex = _pts.Count - 1;
                            Vector2 c1 = src.Pts[pi], p2 = src.Pts[pi + 1];
                            pi += 2;
                            distance = QuadSegs(last, c1, p2, distance, 0, 1, ptIndex, 0);
                            _pts.Add(c1);
                            _pts.Add(p2);
                            last = p2;
                            break;
                        }
                    case Verb.Conic:
                        {
                            int ptIndex = _pts.Count - 1;
                            Vector2 c1 = src.Pts[pi], p2 = src.Pts[pi + 1];
                            pi += 2;
                            float w = src.Weights[wi++];
                            _ws.Add(w);
                            distance = ConicSegs(last, c1, p2, w, distance, 0, 1, ptIndex, _ws.Count - 1, 0);
                            _pts.Add(c1);
                            _pts.Add(p2);
                            last = p2;
                            break;
                        }
                    case Verb.Cubic:
                        {
                            int ptIndex = _pts.Count - 1;
                            Vector2 c1 = src.Pts[pi], c2 = src.Pts[pi + 1], p3 = src.Pts[pi + 2];
                            pi += 3;
                            distance = CubicSegs(last, c1, c2, p3, distance, 0, 1, ptIndex, 0);
                            _pts.Add(c1);
                            _pts.Add(c2);
                            _pts.Add(p3);
                            last = p3;
                            break;
                        }
                    case Verb.Close:
                        {
                            closed = true;
                            float d = Vector2.Distance(last, start);
                            if (d > 0)
                            {
                                distance += d;
                                _segs.Add(new Seg { Distance = distance, T = 1, Pt = _pts.Count - 1, Type = Verb.Line });
                                _pts.Add(start);
                            }
                            last = start;
                            break;
                        }
                }
                v++;
            }
            float length = distance;
            if (_segs.Count == 0 || !(length > 0))
                continue;

            bool skipFirst = closed, added = false;
            int index = initialIndex;
            double dist = 0, dlen = initialLen;
            int guard = 0;
            while (dist < length && guard++ < 1_000_000)
            {
                added = false;
                if ((index & 1) == 0 && !skipFirst)
                {
                    added = true;
                    GetSegment((float)dist, (float)(dist + dlen), length, dst, true);
                }
                dist += dlen;
                skipFirst = false;
                index++;
                if (index == count)
                    index = 0;
                dlen = intervals[index];
            }
            if (closed && (initialIndex & 1) == 0 && initialLen >= 0)
                GetSegment(0, initialLen, length, dst, !added);
        }
    }

    // SkContourMeasure segment building: t values are 30-bit ints (kMaxTValue), curves subdivided while "too curvy"
    private const int MaxTValue = 0x3FFFFFFF;
    private static float TToScalar(int t) => t * (1f / MaxTValue);
    private static bool TSpanBigEnough(int tspan) => (tspan >> 10) != 0;

    private static bool QuadTooCurvy(Vector2 p0, Vector2 p1, Vector2 p2, float tol)
    {
        float dx = p1.X * 0.5f - (p0.X + p2.X) * 0.5f * 0.5f;
        float dy = p1.Y * 0.5f - (p0.Y + p2.Y) * 0.5f * 0.5f;
        return MathF.Max(MathF.Abs(dx), MathF.Abs(dy)) > tol;
    }

    private static bool CheapDistExceeds(Vector2 pt, float x, float y, float tol) => MathF.Max(MathF.Abs(x - pt.X), MathF.Abs(y - pt.Y)) > tol;

    private static bool CubicTooCurvy(ReadOnlySpan<Vector2> p, float tol)
        => CheapDistExceeds(p[1], p[0].X + (p[3].X - p[0].X) * (1f / 3), p[0].Y + (p[3].Y - p[0].Y) * (1f / 3), tol) ||
           CheapDistExceeds(p[2], p[0].X + (p[3].X - p[0].X) * (2f / 3), p[0].Y + (p[3].Y - p[0].Y) * (2f / 3), tol);

    private float QuadSegs(Vector2 p0, Vector2 p1, Vector2 p2, float distance, float minT, float maxT, int ptIndex, int depth)
        => QuadSegsI(p0, p1, p2, distance, 0, MaxTValue, ptIndex);

    private float QuadSegsI(Vector2 p0, Vector2 p1, Vector2 p2, float distance, int mint, int maxt, int ptIndex)
    {
        if (TSpanBigEnough(maxt - mint) && QuadTooCurvy(p0, p1, p2, _tolerance))
        {
            // SkChopQuadAtHalf
            Vector2 p01 = (p0 + p1) * 0.5f, p12 = (p1 + p2) * 0.5f, m = (p01 + p12) * 0.5f;
            int halft = (int)(((long)mint + maxt) >> 1);
            distance = QuadSegsI(p0, p01, m, distance, mint, halft, ptIndex);
            return QuadSegsI(m, p12, p2, distance, halft, maxt, ptIndex);
        }
        float d = Vector2.Distance(p0, p2);
        float prev = distance;
        distance += d;
        if (distance > prev)
            _segs.Add(new Seg { Distance = distance, T = TToScalar(maxt), Pt = ptIndex, Type = Verb.Quad });
        return distance;
    }

    private float ConicSegs(Vector2 p0, Vector2 p1, Vector2 p2, float w, float distance, float minT, float maxT, int ptIndex, int wIndex, int depth)
        => ConicSegsI(p0, p1, p2, w, distance, 0, p0, MaxTValue, p2, ptIndex, wIndex);

    private float ConicSegsI(Vector2 c0, Vector2 c1, Vector2 c2, float w, float distance, int mint, Vector2 minPt, int maxt, Vector2 maxPt, int ptIndex, int wIndex)
    {
        int halft = (int)(((long)mint + maxt) >> 1);
        var halfPt = Geom.EvalConic(c0, c1, c2, w, TToScalar(halft));
        if (!float.IsFinite(halfPt.X) || !float.IsFinite(halfPt.Y))
            return distance;
        var midEnds = (minPt + maxPt) * 0.5f;
        var dxy = halfPt - midEnds;
        if (TSpanBigEnough(maxt - mint) && MathF.Max(MathF.Abs(dxy.X), MathF.Abs(dxy.Y)) > _tolerance)
        {
            distance = ConicSegsI(c0, c1, c2, w, distance, mint, minPt, halft, halfPt, ptIndex, wIndex);
            return ConicSegsI(c0, c1, c2, w, distance, halft, halfPt, maxt, maxPt, ptIndex, wIndex);
        }
        float d = Vector2.Distance(minPt, maxPt);
        float prev = distance;
        distance += d;
        if (distance > prev)
            _segs.Add(new Seg { Distance = distance, T = TToScalar(maxt), Pt = ptIndex | (wIndex << 20), Type = Verb.Conic });
        return distance;
    }

    private float CubicSegs(Vector2 p0, Vector2 p1, Vector2 p2, Vector2 p3, float distance, float minT, float maxT, int ptIndex, int depth)
    {
        Span<Vector2> c = stackalloc Vector2[4] { p0, p1, p2, p3 };
        return CubicSegsI(c, distance, 0, MaxTValue, ptIndex);
    }

    private float CubicSegsI(ReadOnlySpan<Vector2> p, float distance, int mint, int maxt, int ptIndex)
    {
        if (TSpanBigEnough(maxt - mint) && CubicTooCurvy(p, _tolerance))
        {
            Span<Vector2> tmp = stackalloc Vector2[7];
            Geom.ChopCubicAt(p, tmp, 0.5f);
            int halft = (int)(((long)mint + maxt) >> 1);
            distance = CubicSegsI(tmp[..4], distance, mint, halft, ptIndex);
            return CubicSegsI(tmp.Slice(3, 4), distance, halft, maxt, ptIndex);
        }
        float d = Vector2.Distance(p[0], p[3]);
        float prev = distance;
        distance += d;
        if (distance > prev)
            _segs.Add(new Seg { Distance = distance, T = TToScalar(maxt), Pt = ptIndex, Type = Verb.Cubic });
        return distance;
    }

    private int SegIndexFor(float d)
    {
        int lo = 0, hi = _segs.Count - 1;
        while (lo < hi)
        {
            int mid = (lo + hi) >> 1;
            if (_segs[mid].Distance < d)
                lo = mid + 1;
            else
                hi = mid;
        }
        return lo;
    }

    private (int seg, float t) DistanceToSegment(float d)
    {
        int index = SegIndexFor(d);
        var seg = _segs[index];
        float startT = 0, startD = 0;
        if (index > 0)
        {
            startD = _segs[index - 1].Distance;
            if (_segs[index - 1].Pt == seg.Pt)
                startT = _segs[index - 1].T;
        }
        float t = startT + (seg.T - startT) * (d - startD) / (seg.Distance - startD);
        return (index, t);
    }

    private Vector2 PosAt(int segIndex, float t)
    {
        var s = _segs[segIndex];
        int pt = s.Pt & 0xFFFFF;
        return s.Type switch
        {
            Verb.Line => Geom.Lerp(_pts[pt], _pts[pt + 1], t),
            Verb.Quad => Geom.EvalQuad(_pts[pt], _pts[pt + 1], _pts[pt + 2], t),
            Verb.Conic => Geom.EvalConic(_pts[pt], _pts[pt + 1], _pts[pt + 2], _ws[s.Pt >> 20], t),
            _ => Geom.EvalCubic(new[] { _pts[pt], _pts[pt + 1], _pts[pt + 2], _pts[pt + 3] }, t),
        };
    }

    private void GetSegment(float startD, float stopD, float length, PathData dst, bool startWithMoveTo)
    {
        if (startD < 0)
            startD = 0;
        if (stopD > length)
            stopD = length;
        if (!(startD <= stopD))
            return;
        var (si, st) = DistanceToSegment(startD);
        var (ei, et) = DistanceToSegment(stopD);
        var p = PosAt(si, st);
        if (startWithMoveTo)
            dst.MoveTo(p);
        if (si == ei || _segs[si].Pt == _segs[ei].Pt && _segs[si].Type == _segs[ei].Type && si <= ei && SameCurve(si, ei))
        {
            SegTo(si, st, et, dst);
            return;
        }
        // walk curves from si to ei
        SegTo(si, st, 1, dst);
        int cur = NextCurveSeg(si);
        while (cur >= 0 && cur < _segs.Count && !SameCurve(cur, ei))
        {
            SegTo(cur, 0, 1, dst);
            cur = NextCurveSeg(cur);
        }
        if (cur >= 0 && cur < _segs.Count)
            SegTo(cur, 0, et, dst);
    }

    private bool SameCurve(int a, int b) => _segs[a].Pt == _segs[b].Pt && _segs[a].Type == _segs[b].Type;

    private int NextCurveSeg(int i)
    {
        int j = i + 1;
        while (j < _segs.Count && SameCurve(j, i))
            j++;
        return j < _segs.Count ? j : -1;
    }

    private void SegTo(int segIndex, float startT, float stopT, PathData dst)
    {
        var s = _segs[segIndex];
        int pt = s.Pt & 0xFFFFF;
        if (startT == stopT)
        {
            if (!dst.IsEmpty)
                dst.LineTo(dst.LastPoint);
            return;
        }
        switch (s.Type)
        {
            case Verb.Line:
                dst.LineTo(stopT == 1 ? _pts[pt + 1] : Geom.Lerp(_pts[pt], _pts[pt + 1], stopT));
                break;
            case Verb.Quad:
                {
                    Span<Vector2> q = stackalloc Vector2[3] { _pts[pt], _pts[pt + 1], _pts[pt + 2] };
                    Span<Vector2> tmp = stackalloc Vector2[5];
                    if (startT == 0)
                    {
                        if (stopT == 1)
                            dst.QuadTo(q[1], q[2]);
                        else
                        {
                            Geom.ChopQuadAt(q, tmp, stopT);
                            dst.QuadTo(tmp[1], tmp[2]);
                        }
                    }
                    else
                    {
                        Geom.ChopQuadAt(q, tmp, startT);
                        if (stopT == 1)
                            dst.QuadTo(tmp[3], tmp[4]);
                        else
                        {
                            Span<Vector2> q2 = stackalloc Vector2[3] { tmp[2], tmp[3], tmp[4] };
                            Geom.ChopQuadAt(q2, tmp, (stopT - startT) / (1 - startT));
                            dst.QuadTo(tmp[1], tmp[2]);
                        }
                    }
                    break;
                }
            case Verb.Conic:
                {
                    float w = _ws[s.Pt >> 20];
                    ConicSub(_pts[pt], _pts[pt + 1], _pts[pt + 2], w, startT, stopT, out var c1, out var e, out var nw);
                    dst.ConicTo(c1, e, nw);
                    break;
                }
            default:
                {
                    Span<Vector2> c = stackalloc Vector2[4] { _pts[pt], _pts[pt + 1], _pts[pt + 2], _pts[pt + 3] };
                    Span<Vector2> tmp = stackalloc Vector2[7];
                    if (startT == 0)
                    {
                        if (stopT == 1)
                            dst.CubicTo(c[1], c[2], c[3]);
                        else
                        {
                            Geom.ChopCubicAt(c, tmp, stopT);
                            dst.CubicTo(tmp[1], tmp[2], tmp[3]);
                        }
                    }
                    else
                    {
                        Geom.ChopCubicAt(c, tmp, startT);
                        if (stopT == 1)
                            dst.CubicTo(tmp[4], tmp[5], tmp[6]);
                        else
                        {
                            Span<Vector2> c2 = stackalloc Vector2[4] { tmp[3], tmp[4], tmp[5], tmp[6] };
                            Geom.ChopCubicAt(c2, tmp, (stopT - startT) / (1 - startT));
                            dst.CubicTo(tmp[1], tmp[2], tmp[3]);
                        }
                    }
                    break;
                }
        }
    }

    /// <summary>Sub-conic between t0 and t1 (rational de Casteljau in homogeneous coordinates).</summary>
    private static void ConicSub(Vector2 p0, Vector2 p1, Vector2 p2, float w, float t0, float t1, out Vector2 ctrl, out Vector2 end, out float nw)
    {
        // homogeneous points
        Vector3 P0 = new(p0, 1), P1 = new(p1 * w, w), P2 = new(p2, 1);
        Vector3 Eval(float t)
        {
            float u = 1 - t;
            return P0 * (u * u) + P1 * (2 * u * t) + P2 * (t * t);
        }
        Vector3 Tan(float t)
        {
            float u = 1 - t;
            return (P1 - P0) * u + (P2 - P1) * t;
        }   // half derivative
        Vector3 A = Eval(t0), C = Eval(t1);
        float dt = t1 - t0;
        // control in homogeneous form: A + tangentA * dt (for quadratic rational Bezier blossom)
        Vector3 B = A + Tan(t0) * dt;
        // normalise weights so ends have w = 1
        float wa = A.Z, wc = C.Z;
        float scale = 1f / MathF.Sqrt(wa * wc);
        nw = B.Z * scale;
        ctrl = new Vector2(B.X, B.Y) / B.Z;
        end = new Vector2(C.X, C.Y) / C.Z;
    }
}
