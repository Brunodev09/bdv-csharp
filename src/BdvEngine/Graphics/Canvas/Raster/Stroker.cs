using System.Numerics;

namespace BdvEngine.CanvasRaster;

internal enum LineCapKind : byte
{
    Butt, Round, Square
}
internal enum LineJoinKind : byte
{
    Miter, Round, Bevel
}

/// <summary>
/// Port of Skia's <c>SkStroke</c>/<c>SkPathStroker</c>: turns a path into the outline of its stroke (outer offset
/// path + reversed inner offset path, joins on the outer side, caps), filled with the non-zero rule. Curves are
/// offset by quads within Skia's tolerance (¼ px / resScale) so the outline matches Chrome's.
/// </summary>
internal sealed class Stroker
{
    private enum StrokeType
    {
        Outer = 1, Inner = -1
    }
    private enum ResultType
    {
        Split, Degenerate, Quad
    }
    private enum ReductionType
    {
        Point, Line, Quad, Degenerate, Degenerate2, Degenerate3
    }
    private enum IntersectRayType
    {
        CtrlPt, ResultType
    }
    private enum AngleType
    {
        NearlyLine, Shallow, Sharp, Nearly180
    }

    private static readonly int[] RecursiveLimits = { 5 * 3, 26 * 3, 11 * 3, 11 * 3 }; // tangent, cubic, conic, quad
    private const int TangentLimit = 0, CubicLimit = 1, ConicLimit = 2, QuadLimit = 3;

    private struct QuadConstruct
    {
        public Vector2 Q0, Q1, Q2, TangentStart, TangentEnd;
        public float StartT, MidT, EndT;
        public bool StartSet, EndSet, OppositeTangents;

        public bool Init(float start, float end)
        {
            StartT = start;
            MidT = (start + end) * 0.5f;
            EndT = end;
            StartSet = EndSet = false;
            return StartT < MidT && MidT < EndT;
        }
        public bool InitWithStart(in QuadConstruct parent)
        {
            if (!Init(parent.StartT, parent.MidT))
                return false;
            Q0 = parent.Q0;
            TangentStart = parent.TangentStart;
            StartSet = true;
            return true;
        }
        public bool InitWithEnd(in QuadConstruct parent)
        {
            if (!Init(parent.MidT, parent.EndT))
                return false;
            Q2 = parent.Q2;
            TangentEnd = parent.TangentEnd;
            EndSet = true;
            return true;
        }
    }

    // configuration
    private float _radius, _invMiterLimit, _resScale, _invResScale, _invResScaleSquared;
    private LineCapKind _cap;
    private LineJoinKind _join;

    // state
    private Vector2 _firstNormal, _prevNormal, _firstUnitNormal, _prevUnitNormal;
    private Vector2 _firstPt, _prevPt, _firstOuterPt;
    private int _firstOuterPtIndexInContour, _segmentCount;
    private bool _prevIsLine, _joinCompleted, _foundTangents;
    private StrokeType _strokeType;
    private int _recursionDepth;
    private readonly PathData _outer = new(), _inner = new(), _cusper = new();

    // flattened segment list of the source (Skia's SkPath::Iter with auto-close lines)
    private struct Seg
    {
        public Verb V; public Vector2 P0, P1, P2, P3; public float W;
    }
    private Seg[] _segs = new Seg[64];
    private int _segCount;

    /// <summary>Stroke <paramref name="src"/> into <paramref name="dst"/> (reset first). Width is the full width.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    public void Stroke(PathData src, PathData dst, float width, LineCapKind cap, LineJoinKind join, float miterLimit, float resScale)
    {
        dst.Reset();
        float radius = width * 0.5f;
        if (!(radius > 0))
            return;

        if (src.IsRect(out float l, out float t, out float r, out float b) && IsClosedRect(src))
        {
            StrokeRect(src, dst, width, join, miterLimit);
            return;
        }

        _radius = radius;
        _resScale = resScale;
        _invMiterLimit = 0;
        _join = join;
        if (join == LineJoinKind.Miter)
        {
            if (miterLimit <= 1)
                _join = LineJoinKind.Bevel;
            else
                _invMiterLimit = 1f / miterLimit;
        }
        _cap = cap;
        _segmentCount = -1;
        _firstOuterPtIndexInContour = 0;
        _prevIsLine = false;
        _invResScale = 1f / (resScale * 4);
        _invResScaleSquared = _invResScale * _invResScale;
        _recursionDepth = 0;
        _outer.Reset();
        _inner.Reset();
        _cusper.Reset();

        BuildSegments(src);
        Verb lastSegment = Verb.Move;
        for (int i = 0; i < _segCount; i++)
        {
            ref var s = ref _segs[i];
            switch (s.V)
            {
                case Verb.Move:
                    MoveTo(s.P0);
                    break;
                case Verb.Line:
                    LineTo(s.P1, i);
                    lastSegment = Verb.Line;
                    break;
                case Verb.Quad:
                    QuadTo(s.P1, s.P2);
                    lastSegment = Verb.Quad;
                    break;
                case Verb.Conic:
                    ConicTo(s.P1, s.P2, s.W);
                    lastSegment = Verb.Conic;
                    break;
                case Verb.Cubic:
                    CubicTo(s.P1, s.P2, s.P3);
                    lastSegment = Verb.Cubic;
                    break;
                case Verb.Close:
                    if (_cap != LineCapKind.Butt)
                    {
                        if (_segmentCount == 0)
                        {
                            LineTo(_firstPt, -1);
                            lastSegment = Verb.Line;
                            break;
                        }
                        if (IsCurrentContourEmpty())
                        {
                            lastSegment = Verb.Line;
                            break;
                        }
                    }
                    FinishContour(true, lastSegment == Verb.Line);
                    break;
            }
        }
        FinishContour(false, lastSegment == Verb.Line);
        dst.CopyFrom(_outer);
    }

    private static bool IsClosedRect(PathData p) => p.VerbCount > 0 && p.Verbs[p.VerbCount - 1] == Verb.Close;

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]   // [perf-text] rare hot code: never tier 0
    private void BuildSegments(PathData src)
    {
        _segCount = 0;
        int pi = 0, wi = 0;
        Vector2 moveTo = default, last = default;
        bool open = false;
        for (int i = 0; i < src.VerbCount; i++)
        {
            switch (src.Verbs[i])
            {
                case Verb.Move:
                    moveTo = last = src.Pts[pi++];
                    open = true;
                    Add(new Seg { V = Verb.Move, P0 = moveTo });
                    break;
                case Verb.Line:
                    Add(new Seg { V = Verb.Line, P0 = last, P1 = src.Pts[pi] });
                    last = src.Pts[pi++];
                    break;
                case Verb.Quad:
                    Add(new Seg { V = Verb.Quad, P0 = last, P1 = src.Pts[pi], P2 = src.Pts[pi + 1] });
                    last = src.Pts[pi + 1];
                    pi += 2;
                    break;
                case Verb.Conic:
                    Add(new Seg { V = Verb.Conic, P0 = last, P1 = src.Pts[pi], P2 = src.Pts[pi + 1], W = src.Weights[wi++] });
                    last = src.Pts[pi + 1];
                    pi += 2;
                    break;
                case Verb.Cubic:
                    Add(new Seg { V = Verb.Cubic, P0 = last, P1 = src.Pts[pi], P2 = src.Pts[pi + 1], P3 = src.Pts[pi + 2] });
                    last = src.Pts[pi + 2];
                    pi += 3;
                    break;
                case Verb.Close:
                    if (!open)
                        break;
                    if (last != moveTo)
                        Add(new Seg { V = Verb.Line, P0 = last, P1 = moveTo });
                    Add(new Seg { V = Verb.Close });
                    last = moveTo;
                    break;
            }
        }
    }

    private void Add(Seg s)
    {
        if (_segCount == _segs.Length)
            Array.Resize(ref _segs, _segCount * 2);
        _segs[_segCount++] = s;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]   // [perf-text] rare hot code: never tier 0
    private bool HasValidTangent(int segIndex)
    {
        if (segIndex < 0)
            return false;
        for (int i = segIndex + 1; i < _segCount; i++)
        {
            ref var s = ref _segs[i];
            switch (s.V)
            {
                case Verb.Move:
                    return false;
                case Verb.Line:
                    if (s.P0 == s.P1)
                        continue;
                    return true;
                case Verb.Quad:
                case Verb.Conic:
                    if (s.P0 == s.P1 && s.P0 == s.P2)
                        continue;
                    return true;
                case Verb.Cubic:
                    if (s.P0 == s.P1 && s.P0 == s.P2 && s.P0 == s.P3)
                        continue;
                    return true;
                case Verb.Close:
                    return false;
            }
        }
        return false;
    }

    // ── SkStroke::strokeRect ────────────────────────────────────────────────────

    private static void StrokeRect(PathData src, PathData dst, float width, LineJoinKind join, float miterLimit)
    {
        float radius = width * 0.5f;
        src.IsRect(out float l, out float t, out float r, out float b);
        // direction of the source rect: first edge (p0→p1) and second edge orientation
        Vector2 p0 = src.Pts[0], p1 = src.Pts[1], p2 = src.Pts[2];
        float cross = Geom.Cross(p1 - p0, p2 - p1);
        bool cw = cross > 0;   // y-down: positive cross = clockwise on screen
        float rw = r - l, rh = b - t;
        float ol = l - radius, ot = t - radius, or = r + radius, ob = b + radius;
        if (join == LineJoinKind.Miter && miterLimit < MathF.Sqrt(2))
            join = LineJoinKind.Bevel;
        switch (join)
        {
            case LineJoinKind.Miter:
                AddRect(dst, ol, ot, or, ob, cw);
                break;
            case LineJoinKind.Bevel:
                AddBevel(dst, l, t, r, b, radius, cw);
                break;
            case LineJoinKind.Round:
                AddRoundRect(dst, ol, ot, or, ob, radius, cw);
                break;
        }
        if (width < MathF.Min(rw, rh))
            AddRect(dst, l + radius, t + radius, r - radius, b - radius, !cw);
    }

    private static void AddRect(PathData p, float l, float t, float r, float b, bool cw)
    {
        p.MoveTo(new Vector2(l, t));
        if (cw)
        {
            p.LineTo(new Vector2(r, t));
            p.LineTo(new Vector2(r, b));
            p.LineTo(new Vector2(l, b));
        }
        else
        {
            p.LineTo(new Vector2(l, b));
            p.LineTo(new Vector2(r, b));
            p.LineTo(new Vector2(r, t));
        }
        p.Close();
    }

    private static void AddBevel(PathData p, float l, float t, float r, float b, float radius, bool cw)
    {
        // SkStroke addBevel: octagon around the rect
        Span<Vector2> pts = stackalloc Vector2[8];
        pts[0] = new(l, t - radius);
        pts[1] = new(r, t - radius);
        pts[2] = new(r + radius, t);
        pts[3] = new(r + radius, b);
        pts[4] = new(r, b + radius);
        pts[5] = new(l, b + radius);
        pts[6] = new(l - radius, b);
        pts[7] = new(l - radius, t);
        p.MoveTo(pts[0]);
        if (cw)
        for (int i = 1; i < 8; i++)
            p.LineTo(pts[i]);
        else
        for (int i = 7; i >= 1; i--)
            p.LineTo(pts[i]);
        p.Close();
    }

    private static void AddRoundRect(PathData p, float l, float t, float r, float b, float rad, bool cw)
    {
        const float k = Geom.Root2Over2;
        if (cw)
        {
            p.MoveTo(new(l + rad, t));
            p.LineTo(new(r - rad, t));
            p.ConicTo(new(r, t), new(r, t + rad), k);
            p.LineTo(new(r, b - rad));
            p.ConicTo(new(r, b), new(r - rad, b), k);
            p.LineTo(new(l + rad, b));
            p.ConicTo(new(l, b), new(l, b - rad), k);
            p.LineTo(new(l, t + rad));
            p.ConicTo(new(l, t), new(l + rad, t), k);
        }
        else
        {
            p.MoveTo(new(l + rad, t));
            p.ConicTo(new(l, t), new(l, t + rad), k);
            p.LineTo(new(l, b - rad));
            p.ConicTo(new(l, b), new(l + rad, b), k);
            p.LineTo(new(r - rad, b));
            p.ConicTo(new(r, b), new(r, b - rad), k);
            p.LineTo(new(r, t + rad));
            p.ConicTo(new(r, t), new(r - rad, t), k);
        }
        p.Close();
    }

    // ── contour bookkeeping ──────────────────────────────────────────────────────

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]   // [perf-text] rare hot code: never tier 0
    private void MoveTo(Vector2 pt)
    {
        if (_segmentCount > 0)
            FinishContour(false, false);
        _segmentCount = 0;
        _firstPt = _prevPt = pt;
        _joinCompleted = false;
    }

    private bool IsCurrentContourEmpty()
        => IsZeroLengthSincePoint(_inner, 0) && IsZeroLengthSincePoint(_outer, _firstOuterPtIndexInContour);

    private static bool IsZeroLengthSincePoint(PathData p, int start)
    {
        int count = p.PtCount - start;
        if (count < 2)
            return true;
        var first = p.Pts[start];
        for (int i = 1; i < count; i++)
        if (p.Pts[start + i] != first)
            return false;
        return true;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]   // [perf-text] rare hot code: never tier 0
    private void FinishContour(bool close, bool currIsLine)
    {
        if (_segmentCount > 0)
        {
            if (close)
            {
                Join(_outer, _inner, _prevUnitNormal, _prevPt, _firstUnitNormal, _prevIsLine, currIsLine);
                _outer.Close();
                // now add fInner as its own contour
                var pt = _inner.LastPoint;
                _outer.MoveTo(pt);
                _outer.ReversePathTo(_inner);
                _outer.Close();
            }
            else
            {
                // cap the end
                var pt = _inner.LastPoint;
                Cap(_outer, _prevPt, _prevNormal, pt, currIsLine ? _inner : null);
                _outer.ReversePathTo(_inner);
                // cap the start
                Cap(_outer, _firstPt, -_firstNormal, _firstOuterPt, _prevIsLine ? _inner : null);
                _outer.Close();
            }
            if (!_cusper.IsEmpty)
            {
                _outer.AddPath(_cusper, Affine.Identity);
                _cusper.Reset();
            }
        }
        _inner.Reset();
        _segmentCount = -1;
        _firstOuterPtIndexInContour = _outer.PtCount;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]   // [perf-text] rare hot code: never tier 0
    private static bool SetNormalUnitNormal(Vector2 before, Vector2 after, float scale, float radius, out Vector2 normal, out Vector2 unitNormal)
        => SetNormalUnitNormal(new Vector2((after.X - before.X) * scale, (after.Y - before.Y) * scale), radius, out normal, out unitNormal);

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]   // [perf-text] rare hot code: never tier 0
    private static bool SetNormalUnitNormal(Vector2 vec, float radius, out Vector2 normal, out Vector2 unitNormal)
    {
        normal = unitNormal = default;
        var u = vec;
        if (!Geom.SetLength(ref u, 1f))
            return false;
        u = new Vector2(u.Y, -u.X);   // RotateCCW
        unitNormal = u;
        normal = u * radius;
        return true;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]   // [perf-text] rare hot code: never tier 0
    private bool PreJoinTo(Vector2 currPt, out Vector2 normal, out Vector2 unitNormal, bool currIsLine)
    {
        float prevX = _prevPt.X, prevY = _prevPt.Y;
        if (!SetNormalUnitNormal(_prevPt, currPt, _resScale, _radius, out normal, out unitNormal))
        {
            if (_cap == LineCapKind.Butt)
                return false;
            normal = new Vector2(_radius, 0);
            unitNormal = new Vector2(1, 0);
        }
        if (_segmentCount == 0)
        {
            _firstNormal = normal;
            _firstUnitNormal = unitNormal;
            _firstOuterPt = new Vector2(prevX + normal.X, prevY + normal.Y);
            _outer.MoveTo(_firstOuterPt);
            _inner.MoveTo(new Vector2(prevX - normal.X, prevY - normal.Y));
        }
        else
        {
            Join(_outer, _inner, _prevUnitNormal, _prevPt, unitNormal, _prevIsLine, currIsLine);
        }
        _prevIsLine = currIsLine;
        return true;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]   // [perf-text] rare hot code: never tier 0
    private void PostJoinTo(Vector2 currPt, Vector2 normal, Vector2 unitNormal)
    {
        _joinCompleted = true;
        _prevPt = currPt;
        _prevUnitNormal = unitNormal;
        _prevNormal = normal;
        _segmentCount += 1;
    }

    // ── lines ───────────────────────────────────────────────────────────────────

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]   // [perf-text] rare hot code: never tier 0
    private void LineTo(Vector2 currPt, int segIndex)
    {
        bool teenyLine = Geom.EqualsWithinTolerance(_prevPt, currPt, Geom.NearlyZero * _invResScale);
        if (_cap == LineCapKind.Butt && teenyLine)
            return;
        if (teenyLine && (_joinCompleted || HasValidTangent(segIndex)))
            return;
        if (!PreJoinTo(currPt, out var normal, out var unitNormal, true))
            return;
        _outer.LineTo(currPt + normal);
        _inner.LineTo(currPt - normal);
        PostJoinTo(currPt, normal, unitNormal);
    }

    // ── joins and caps (SkStrokerPriv) ────────────────────────────────────────────

    private static AngleType Dot2AngleType(float dot)
    {
        if (dot >= 0)
            return Geom.NearlyZeroF(1 - dot) ? AngleType.NearlyLine : AngleType.Shallow;
        return Geom.NearlyZeroF(1 + dot) ? AngleType.Nearly180 : AngleType.Sharp;
    }

    private static bool IsClockwise(Vector2 before, Vector2 after) => before.X * after.Y > before.Y * after.X;

    private static void HandleInnerJoin(PathData inner, Vector2 pivot, Vector2 after)
    {
        inner.LineTo(pivot);
        inner.LineTo(pivot - after);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]   // [perf-text] rare hot code: never tier 0
    private void Join(PathData outer, PathData inner, Vector2 beforeUnitNormal, Vector2 pivot, Vector2 afterUnitNormal, bool prevIsLine, bool currIsLine)
    {
        switch (_join)
        {
            case LineJoinKind.Bevel:
                BluntJoiner(outer, inner, beforeUnitNormal, pivot, afterUnitNormal);
                break;
            case LineJoinKind.Round:
                RoundJoiner(outer, inner, beforeUnitNormal, pivot, afterUnitNormal);
                break;
            default:
                MiterJoiner(outer, inner, beforeUnitNormal, pivot, afterUnitNormal, prevIsLine, currIsLine);
                break;
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]   // [perf-text] rare hot code: never tier 0
    private void BluntJoiner(PathData outer, PathData inner, Vector2 beforeUnitNormal, Vector2 pivot, Vector2 afterUnitNormal)
    {
        Vector2 after = afterUnitNormal * _radius;
        if (!IsClockwise(beforeUnitNormal, afterUnitNormal))
        {
            (outer, inner) = (inner, outer);
            after = -after;
        }
        outer.LineTo(pivot + after);
        HandleInnerJoin(inner, pivot, after);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]   // [perf-text] rare hot code: never tier 0
    private void RoundJoiner(PathData outer, PathData inner, Vector2 beforeUnitNormal, Vector2 pivot, Vector2 afterUnitNormal)
    {
        float dotProd = Geom.Dot(beforeUnitNormal, afterUnitNormal);
        if (Dot2AngleType(dotProd) == AngleType.NearlyLine)
            return;
        Vector2 before = beforeUnitNormal, after = afterUnitNormal;
        bool ccw = false;
        if (!IsClockwise(before, after))
        {
            (outer, inner) = (inner, outer);
            before = -before;
            after = -after;
            ccw = true;
        }
        Span<Geom.Conic> conics = stackalloc Geom.Conic[5];
        int count = Geom.BuildUnitArc(before, after, ccw, _radius, 0, 0, _radius, pivot.X, pivot.Y, conics);
        if (count > 0)
        {
            for (int i = 0; i < count; i++)
                outer.ConicTo(conics[i].P1, conics[i].P2, conics[i].W);
            after *= _radius;
            HandleInnerJoin(inner, pivot, after);
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]   // [perf-text] rare hot code: never tier 0
    private void MiterJoiner(PathData outer, PathData inner, Vector2 beforeUnitNormal, Vector2 pivot, Vector2 afterUnitNormal, bool prevIsLine, bool currIsLine)
    {
        const float OneOverSqrt2 = 0.707106781f;
        float dotProd = Geom.Dot(beforeUnitNormal, afterUnitNormal);
        AngleType angleType = Dot2AngleType(dotProd);
        Vector2 before = beforeUnitNormal, after = afterUnitNormal, mid;
        if (angleType == AngleType.NearlyLine)
            return;
        if (angleType == AngleType.Nearly180)
        {
            currIsLine = false;
            goto DO_BLUNT;
        }
        {
            bool ccw = !IsClockwise(before, after);
            if (ccw)
            {
                (outer, inner) = (inner, outer);
                before = -before;
                after = -after;
            }
            if (dotProd == 0 && _invMiterLimit <= OneOverSqrt2)
            {
                mid = (before + after) * _radius;
                goto DO_MITER;
            }
            float sinHalfAngle = MathF.Sqrt((1 + dotProd) * 0.5f);
            if (sinHalfAngle < _invMiterLimit)
            {
                currIsLine = false;
                goto DO_BLUNT;
            }
            if (angleType == AngleType.Sharp)
            {
                mid = new Vector2(after.Y - before.Y, before.X - after.X);
                if (ccw)
                    mid = -mid;
            }
            else
                mid = before + after;
            Geom.SetLength(ref mid, _radius / sinHalfAngle);
        }
    DO_MITER:
        if (prevIsLine)
            outer.SetLastPt(pivot + mid);
        else
            outer.LineTo(pivot + mid);
    DO_BLUNT:
        after *= _radius;
        if (!currIsLine)
            outer.LineTo(pivot + after);
        HandleInnerJoin(inner, pivot, after);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]   // [perf-text] rare hot code: never tier 0
    private void Cap(PathData path, Vector2 pivot, Vector2 normal, Vector2 stop, PathData? otherPath)
    {
        switch (_cap)
        {
            case LineCapKind.Butt:
                path.LineTo(stop);
                break;
            case LineCapKind.Round:
                {
                    var parallel = new Vector2(-normal.Y, normal.X);   // RotateCW
                    var projectedCenter = pivot + parallel;
                    path.ConicTo(projectedCenter + normal, projectedCenter, Geom.Root2Over2);
                    path.ConicTo(projectedCenter - normal, stop, Geom.Root2Over2);
                    break;
                }
            case LineCapKind.Square:
                {
                    var parallel = new Vector2(-normal.Y, normal.X);
                    if (otherPath != null)
                    {
                        path.SetLastPt(new Vector2(pivot.X + normal.X + parallel.X, pivot.Y + normal.Y + parallel.Y));
                        path.LineTo(new Vector2(pivot.X - normal.X + parallel.X, pivot.Y - normal.Y + parallel.Y));
                    }
                    else
                    {
                        path.LineTo(new Vector2(pivot.X + normal.X + parallel.X, pivot.Y + normal.Y + parallel.Y));
                        path.LineTo(new Vector2(pivot.X - normal.X + parallel.X, pivot.Y - normal.Y + parallel.Y));
                        path.LineTo(stop);
                    }
                    break;
                }
        }
    }

    // ── curve stroking helpers ────────────────────────────────────────────────────

    private static bool DegenerateVector(Vector2 v) => !(float.IsFinite(v.X) && float.IsFinite(v.Y) && (v.X != 0 || v.Y != 0));

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]   // [perf-text] rare hot code: never tier 0
    private static float PtToLine(Vector2 pt, Vector2 lineStart, Vector2 lineEnd)
    {
        Vector2 dxy = lineEnd - lineStart, ab0 = pt - lineStart;
        float numer = Geom.Dot(dxy, ab0), denom = Geom.Dot(dxy, dxy);
        float t = numer / denom;
        if (t >= 0 && t <= 1)
        {
            var hit = new Vector2(lineStart.X * (1 - t) + lineEnd.X * t, lineStart.Y * (1 - t) + lineEnd.Y * t);
            return Vector2.DistanceSquared(hit, pt);
        }
        return Vector2.DistanceSquared(pt, lineStart);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]   // [perf-text] rare hot code: never tier 0
    private static bool QuadInLine(Vector2 q0, Vector2 q1, Vector2 q2)
    {
        Span<Vector2> q = stackalloc Vector2[3] { q0, q1, q2 };
        float ptMax = -1;
        int outer1 = 0, outer2 = 1;
        for (int index = 0; index < 2; ++index)
            for (int inner = index + 1; inner < 3; ++inner)
            {
                var d = q[inner] - q[index];
                float testMax = MathF.Max(MathF.Abs(d.X), MathF.Abs(d.Y));
                if (ptMax < testMax)
                {
                    outer1 = index;
                    outer2 = inner;
                    ptMax = testMax;
                }
            }
        int mid = outer1 ^ outer2 ^ 3;
        const float CurvatureSlop = 0.000005f;
        float lineSlop = ptMax * ptMax * CurvatureSlop;
        return PtToLine(q[mid], q[outer1], q[outer2]) <= lineSlop;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]   // [perf-text] rare hot code: never tier 0
    private static bool CubicInLine(ReadOnlySpan<Vector2> c)
    {
        float ptMax = -1;
        int outer1 = 0, outer2 = 1;
        for (int index = 0; index < 3; ++index)
            for (int inner = index + 1; inner < 4; ++inner)
            {
                var d = c[inner] - c[index];
                float testMax = MathF.Max(MathF.Abs(d.X), MathF.Abs(d.Y));
                if (ptMax < testMax)
                {
                    outer1 = index;
                    outer2 = inner;
                    ptMax = testMax;
                }
            }
        int mid1 = (1 + (2 >> outer2)) >> outer1;
        int mid2 = outer1 ^ outer2 ^ mid1;
        float lineSlop = ptMax * ptMax * 0.00001f;
        return PtToLine(c[mid1], c[outer1], c[outer2]) <= lineSlop && PtToLine(c[mid2], c[outer1], c[outer2]) <= lineSlop;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]   // [perf-text] rare hot code: never tier 0
    private static float FindQuadMaxCurvature(Vector2 p0, Vector2 p1, Vector2 p2)
    {
        float Ax = p1.X - p0.X, Ay = p1.Y - p0.Y;
        float Bx = p0.X - p1.X - p1.X + p2.X, By = p0.Y - p1.Y - p1.Y + p2.Y;
        float numer = -(Ax * Bx + Ay * By), denom = Bx * Bx + By * By;
        if (denom < 0)
        {
            numer = -numer;
            denom = -denom;
        }
        if (numer <= 0)
            return 0;
        if (numer >= denom)
            return 1;
        return numer / denom;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]   // [perf-text] rare hot code: never tier 0
    private ReductionType CheckQuadLinear(Vector2 q0, Vector2 q1, Vector2 q2, out Vector2 reduction)
    {
        reduction = default;
        bool degenerateAB = DegenerateVector(q1 - q0), degenerateBC = DegenerateVector(q2 - q1);
        if (degenerateAB & degenerateBC)
            return ReductionType.Point;
        if (degenerateAB | degenerateBC)
            return ReductionType.Line;
        if (!QuadInLine(q0, q1, q2))
            return ReductionType.Quad;
        float t = FindQuadMaxCurvature(q0, q1, q2);
        if (t == 0 || t == 1)
            return ReductionType.Line;
        reduction = Geom.EvalQuad(q0, q1, q2, t);
        return ReductionType.Degenerate;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]   // [perf-text] rare hot code: never tier 0
    private void SetRayPts(Vector2 tPt, Vector2 dxy, out Vector2 onPt, out Vector2 tangent)
    {
        if (!Geom.SetLength(ref dxy, _radius))
            dxy = new Vector2(_radius, 0);
        float axisFlip = (int)_strokeType;
        onPt = new Vector2(tPt.X + axisFlip * dxy.Y, tPt.Y - axisFlip * dxy.X);
        tangent = new Vector2(onPt.X + dxy.X, onPt.Y + dxy.Y);
    }

    private static bool PointsWithinDist(Vector2 a, Vector2 b, float dist) => Vector2.DistanceSquared(a, b) <= dist * dist;

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]   // [perf-text] rare hot code: never tier 0
    private static bool SharpAngle(in QuadConstruct q)
    {
        Vector2 smaller = q.Q1 - q.Q0, larger = q.Q1 - q.Q2;
        float smallerLen = smaller.LengthSquared(), largerLen = larger.LengthSquared();
        if (smallerLen > largerLen)
        {
            (smaller, larger) = (larger, smaller);
            largerLen = smallerLen;
        }
        if (!Geom.SetLength(ref smaller, largerLen))
            return false;
        return Geom.Dot(smaller, larger) > 0;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]   // [perf-text] rare hot code: never tier 0
    private bool PtInQuadBounds(in QuadConstruct q, Vector2 pt)
    {
        float xMin = MathF.Min(MathF.Min(q.Q0.X, q.Q1.X), q.Q2.X);
        if (pt.X + _invResScale < xMin)
            return false;
        float xMax = MathF.Max(MathF.Max(q.Q0.X, q.Q1.X), q.Q2.X);
        if (pt.X - _invResScale > xMax)
            return false;
        float yMin = MathF.Min(MathF.Min(q.Q0.Y, q.Q1.Y), q.Q2.Y);
        if (pt.Y + _invResScale < yMin)
            return false;
        float yMax = MathF.Max(MathF.Max(q.Q0.Y, q.Q1.Y), q.Q2.Y);
        if (pt.Y - _invResScale > yMax)
            return false;
        return true;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]   // [perf-text] rare hot code: never tier 0
    private static int IntersectQuadRay(Vector2 l0, Vector2 l1, in QuadConstruct q, Span<float> roots)
    {
        Vector2 vec = l1 - l0;
        float r0 = (q.Q0.Y - l0.Y) * vec.X - (q.Q0.X - l0.X) * vec.Y;
        float r1 = (q.Q1.Y - l0.Y) * vec.X - (q.Q1.X - l0.X) * vec.Y;
        float r2 = (q.Q2.Y - l0.Y) * vec.X - (q.Q2.X - l0.X) * vec.Y;
        float A = r2, B = r1, C = r0;
        A += C - 2 * B;
        B -= C;
        return Geom.FindUnitQuadRoots(A, 2 * B, C, roots);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]   // [perf-text] rare hot code: never tier 0
    private ResultType IntersectRay(ref QuadConstruct q, IntersectRayType type)
    {
        Vector2 start = q.Q0, end = q.Q2;
        Vector2 aLen = q.TangentStart - start, bLen = q.TangentEnd - end;
        float denom = Geom.Cross(aLen, bLen);
        if (denom == 0 || !float.IsFinite(denom))
        {
            q.OppositeTangents = Geom.Dot(aLen, bLen) < 0;
            return ResultType.Degenerate;
        }
        q.OppositeTangents = false;
        Vector2 ab0 = start - end;
        float numerA = Geom.Cross(bLen, ab0), numerB = Geom.Cross(aLen, ab0);
        if ((numerA >= 0) == (numerB >= 0))
        {
            float dist1 = PtToLine(start, end, q.TangentEnd);
            float dist2 = PtToLine(end, start, q.TangentStart);
            if (MathF.Max(dist1, dist2) <= _invResScaleSquared)
                return ResultType.Degenerate;
            return ResultType.Split;
        }
        numerA /= denom;
        bool validDivide = numerA > numerA - 1;
        if (validDivide)
        {
            if (type == IntersectRayType.CtrlPt)
                q.Q1 = new Vector2(start.X * (1 - numerA) + q.TangentStart.X * numerA, start.Y * (1 - numerA) + q.TangentStart.Y * numerA);
            return ResultType.Quad;
        }
        q.OppositeTangents = Geom.Dot(aLen, bLen) < 0;
        return ResultType.Degenerate;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]   // [perf-text] rare hot code: never tier 0
    private ResultType StrokeCloseEnough(in QuadConstruct q, Vector2 ray0, Vector2 ray1)
    {
        Vector2 strokeMid = Geom.EvalQuad(q.Q0, q.Q1, q.Q2, 0.5f);
        if (PointsWithinDist(ray0, strokeMid, _invResScale))
            return SharpAngle(q) ? ResultType.Split : ResultType.Quad;
        if (!PtInQuadBounds(q, ray0))
            return ResultType.Split;
        Span<float> roots = stackalloc float[2];
        int rootCount = IntersectQuadRay(ray0, ray1, q, roots);
        if (rootCount != 1)
            return ResultType.Split;
        Vector2 quadPt = Geom.EvalQuad(q.Q0, q.Q1, q.Q2, roots[0]);
        float error = _invResScale * (1 - MathF.Abs(roots[0] - 0.5f) * 2);
        if (PointsWithinDist(ray0, quadPt, error))
            return SharpAngle(q) ? ResultType.Split : ResultType.Quad;
        return ResultType.Split;
    }

    private PathData CurrentPath => _strokeType == StrokeType.Outer ? _outer : _inner;

    private void AddDegenerateLine(in QuadConstruct q) => CurrentPath.LineTo(q.Q2);

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]   // [perf-text] rare hot code: never tier 0
    private void InitStroke(StrokeType type, ref QuadConstruct q, float tStart, float tEnd)
    {
        _strokeType = type;
        _foundTangents = false;
        q.Init(tStart, tEnd);
    }

    // ── quads ───────────────────────────────────────────────────────────────────

    private Vector2 _cq0, _cq1, _cq2;   // the quad being stroked

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]   // [perf-text] rare hot code: never tier 0
    private void QuadPerpRay(float t, out Vector2 tPt, out Vector2 onPt, out Vector2 tangent)
    {
        tPt = Geom.EvalQuad(_cq0, _cq1, _cq2, t);
        Vector2 dxy = Geom.EvalQuadTangent(_cq0, _cq1, _cq2, t);
        if (dxy.X == 0 && dxy.Y == 0)
            dxy = _cq2 - _cq0;
        SetRayPts(tPt, dxy, out onPt, out tangent);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]   // [perf-text] rare hot code: never tier 0
    private ResultType CompareQuadQuad(ref QuadConstruct q)
    {
        if (!q.StartSet)
        {
            QuadPerpRay(q.StartT, out _, out q.Q0, out q.TangentStart);
            q.StartSet = true;
        }
        if (!q.EndSet)
        {
            QuadPerpRay(q.EndT, out _, out q.Q2, out q.TangentEnd);
            q.EndSet = true;
        }
        var r = IntersectRay(ref q, IntersectRayType.CtrlPt);
        if (r != ResultType.Quad)
            return r;
        QuadPerpRay(q.MidT, out var ray1, out var ray0, out _);
        return StrokeCloseEnough(q, ray0, ray1);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]   // [perf-text] rare hot code: never tier 0
    private bool QuadStroke(ref QuadConstruct q)
    {
        var r = CompareQuadQuad(ref q);
        if (r == ResultType.Quad)
        {
            CurrentPath.QuadTo(q.Q1, q.Q2);
            return true;
        }
        if (r == ResultType.Degenerate)
        {
            AddDegenerateLine(q);
            return true;
        }
        if (++_recursionDepth > RecursiveLimits[QuadLimit])
            return false;
        var half = new QuadConstruct();
        half.InitWithStart(q);
        if (!QuadStroke(ref half))
            return false;
        half.InitWithEnd(q);
        if (!QuadStroke(ref half))
            return false;
        --_recursionDepth;
        return true;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]   // [perf-text] rare hot code: never tier 0
    private void QuadTo(Vector2 pt1, Vector2 pt2)
    {
        Vector2 q0 = _prevPt;
        var reductionType = CheckQuadLinear(q0, pt1, pt2, out var reduction);
        if (reductionType == ReductionType.Point || reductionType == ReductionType.Line)
        {
            LineTo(pt2, -1);
            return;
        }
        if (reductionType == ReductionType.Degenerate)
        {
            LineTo(reduction, -1);
            var save = _join;
            _join = LineJoinKind.Round;
            LineTo(pt2, -1);
            _join = save;
            return;
        }
        if (!PreJoinTo(pt1, out var normalAB, out var unitAB, false))
        {
            LineTo(pt2, -1);
            return;
        }
        _cq0 = q0;
        _cq1 = pt1;
        _cq2 = pt2;
        var qc = new QuadConstruct();
        InitStroke(StrokeType.Outer, ref qc, 0, 1);
        QuadStroke(ref qc);
        InitStroke(StrokeType.Inner, ref qc, 0, 1);
        QuadStroke(ref qc);
        if (!SetNormalUnitNormal(pt1, pt2, _resScale, _radius, out var normalBC, out var unitBC))
        {
            normalBC = normalAB;
            unitBC = unitAB;
        }
        PostJoinTo(pt2, normalBC, unitBC);
    }

    // ── conics ──────────────────────────────────────────────────────────────────

    private float _cw;

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]   // [perf-text] rare hot code: never tier 0
    private void ConicPerpRay(float t, out Vector2 tPt, out Vector2 onPt, out Vector2 tangent)
    {
        tPt = Geom.EvalConic(_cq0, _cq1, _cq2, _cw, t);
        Vector2 dxy = Geom.EvalConicTangent(_cq0, _cq1, _cq2, _cw, t);
        if (dxy.X == 0 && dxy.Y == 0)
            dxy = _cq2 - _cq0;
        SetRayPts(tPt, dxy, out onPt, out tangent);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]   // [perf-text] rare hot code: never tier 0
    private ResultType CompareQuadConic(ref QuadConstruct q)
    {
        if (!q.StartSet)
        {
            ConicPerpRay(q.StartT, out _, out q.Q0, out q.TangentStart);
            q.StartSet = true;
        }
        if (!q.EndSet)
        {
            ConicPerpRay(q.EndT, out _, out q.Q2, out q.TangentEnd);
            q.EndSet = true;
        }
        var r = IntersectRay(ref q, IntersectRayType.CtrlPt);
        if (r != ResultType.Quad)
            return r;
        ConicPerpRay(q.MidT, out var ray1, out var ray0, out _);
        return StrokeCloseEnough(q, ray0, ray1);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]   // [perf-text] rare hot code: never tier 0
    private bool ConicStroke(ref QuadConstruct q)
    {
        var r = CompareQuadConic(ref q);
        if (r == ResultType.Quad)
        {
            CurrentPath.QuadTo(q.Q1, q.Q2);
            return true;
        }
        if (r == ResultType.Degenerate)
        {
            AddDegenerateLine(q);
            return true;
        }
        if (++_recursionDepth > RecursiveLimits[ConicLimit])
            return false;
        var half = new QuadConstruct();
        half.InitWithStart(q);
        if (!ConicStroke(ref half))
            return false;
        half.InitWithEnd(q);
        if (!ConicStroke(ref half))
            return false;
        --_recursionDepth;
        return true;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]   // [perf-text] rare hot code: never tier 0
    private void ConicTo(Vector2 pt1, Vector2 pt2, float weight)
    {
        Vector2 c0 = _prevPt;
        bool degenerateAB = DegenerateVector(pt1 - c0), degenerateBC = DegenerateVector(pt2 - pt1);
        if ((degenerateAB & degenerateBC) || (degenerateAB | degenerateBC))
        {
            LineTo(pt2, -1);
            return;
        }
        if (QuadInLine(c0, pt1, pt2))
        {
            float t = FindQuadMaxCurvature(c0, pt1, pt2);
            if (t == 0 || t == 1)
            {
                LineTo(pt2, -1);
                return;
            }
            var reduction = Geom.EvalConic(c0, pt1, pt2, weight, t);
            LineTo(reduction, -1);
            var save = _join;
            _join = LineJoinKind.Round;
            LineTo(pt2, -1);
            _join = save;
            return;
        }
        if (!PreJoinTo(pt1, out var normalAB, out var unitAB, false))
        {
            LineTo(pt2, -1);
            return;
        }
        _cq0 = c0;
        _cq1 = pt1;
        _cq2 = pt2;
        _cw = weight;
        var qc = new QuadConstruct();
        InitStroke(StrokeType.Outer, ref qc, 0, 1);
        ConicStroke(ref qc);
        InitStroke(StrokeType.Inner, ref qc, 0, 1);
        ConicStroke(ref qc);
        if (!SetNormalUnitNormal(pt1, pt2, _resScale, _radius, out var normalBC, out var unitBC))
        {
            normalBC = normalAB;
            unitBC = unitAB;
        }
        PostJoinTo(pt2, normalBC, unitBC);
    }

    // ── cubics ──────────────────────────────────────────────────────────────────

    private readonly Vector2[] _cc = new Vector2[4];

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]   // [perf-text] rare hot code: never tier 0
    private void CubicPerpRay(float t, out Vector2 tPt, out Vector2 onPt, out Vector2 tangent)
    {
        ReadOnlySpan<Vector2> cubic = _cc;
        tPt = Geom.EvalCubic(cubic, t);
        Vector2 dxy = Geom.EvalCubicTangent(cubic, t);
        if (dxy.X == 0 && dxy.Y == 0)
        {
            Span<Vector2> chopped = stackalloc Vector2[7];
            bool useChopped = false;
            if (Geom.NearlyZeroF(t))
                dxy = cubic[2] - cubic[0];
            else if (Geom.NearlyZeroF(1 - t))
                dxy = cubic[3] - cubic[1];
            else
            {
                Geom.ChopCubicAt(cubic, chopped, t);
                dxy = chopped[3] - chopped[2];
                if (dxy.X == 0 && dxy.Y == 0)
                {
                    dxy = chopped[3] - chopped[1];
                    useChopped = true;
                }
            }
            if (dxy.X == 0 && dxy.Y == 0)
                dxy = useChopped ? chopped[3] - chopped[0] : cubic[3] - cubic[0];
        }
        SetRayPts(tPt, dxy, out onPt, out tangent);
    }

    private void CubicQuadEnds(ref QuadConstruct q)
    {
        if (!q.StartSet)
        {
            CubicPerpRay(q.StartT, out _, out q.Q0, out q.TangentStart);
            q.StartSet = true;
        }
        if (!q.EndSet)
        {
            CubicPerpRay(q.EndT, out _, out q.Q2, out q.TangentEnd);
            q.EndSet = true;
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]   // [perf-text] rare hot code: never tier 0
    private ResultType CompareQuadCubic(ref QuadConstruct q)
    {
        CubicQuadEnds(ref q);
        var r = IntersectRay(ref q, IntersectRayType.CtrlPt);
        if (r != ResultType.Quad)
            return r;
        CubicPerpRay(q.MidT, out var ray1, out var ray0, out _);
        return StrokeCloseEnough(q, ray0, ray1);
    }

    private bool CubicMidOnLine(in QuadConstruct q)
    {
        CubicPerpRay(q.MidT, out _, out var strokeMid, out _);
        return PtToLine(strokeMid, q.Q0, q.Q2) < _invResScaleSquared;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]   // [perf-text] rare hot code: never tier 0
    private bool CubicStroke(ref QuadConstruct q)
    {
        if (!_foundTangents)
        {
            CubicQuadEnds(ref q);
            var r0 = IntersectRay(ref q, IntersectRayType.ResultType);
            if (r0 != ResultType.Quad)
            {
                if ((r0 == ResultType.Degenerate || PointsWithinDist(q.Q0, q.Q2, _invResScale)) && CubicMidOnLine(q))
                {
                    AddDegenerateLine(q);
                    return true;
                }
            }
            else
                _foundTangents = true;
        }
        if (_foundTangents)
        {
            var r = CompareQuadCubic(ref q);
            if (r == ResultType.Quad)
            {
                CurrentPath.QuadTo(q.Q1, q.Q2);
                return true;
            }
            if (r == ResultType.Degenerate && !q.OppositeTangents)
            {
                AddDegenerateLine(q);
                return true;
            }
        }
        if (!float.IsFinite(q.Q2.X) || !float.IsFinite(q.Q2.Y))
            return false;
        if (++_recursionDepth > RecursiveLimits[_foundTangents ? CubicLimit : TangentLimit])
            return false;
        var half = new QuadConstruct();
        if (!half.InitWithStart(q))
        {
            AddDegenerateLine(q);
            --_recursionDepth;
            return true;
        }
        if (!CubicStroke(ref half))
            return false;
        if (!half.InitWithEnd(q))
        {
            AddDegenerateLine(q);
            --_recursionDepth;
            return true;
        }
        if (!CubicStroke(ref half))
            return false;
        --_recursionDepth;
        return true;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]   // [perf-text] rare hot code: never tier 0
    private static int FindCubicInflections(ReadOnlySpan<Vector2> s, Span<float> t)
    {
        float Ax = s[1].X - s[0].X, Ay = s[1].Y - s[0].Y;
        float Bx = s[2].X - 2 * s[1].X + s[0].X, By = s[2].Y - 2 * s[1].Y + s[0].Y;
        float Cx = s[3].X + 3 * (s[1].X - s[2].X) - s[0].X, Cy = s[3].Y + 3 * (s[1].Y - s[2].Y) - s[0].Y;
        return Geom.FindUnitQuadRoots(Bx * Cy - By * Cx, Ax * Cy - Ay * Cx, Ax * By - Ay * Bx, t);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]   // [perf-text] rare hot code: never tier 0
    private void CubicTo(Vector2 pt1, Vector2 pt2, Vector2 pt3)
    {
        _cc[0] = _prevPt;
        _cc[1] = pt1;
        _cc[2] = pt2;
        _cc[3] = pt3;
        ReadOnlySpan<Vector2> cubic = _cc;
        bool dAB = DegenerateVector(cubic[1] - cubic[0]), dBC = DegenerateVector(cubic[2] - cubic[1]), dCD = DegenerateVector(cubic[3] - cubic[2]);
        if (dAB & dBC & dCD)
        {
            LineTo(pt3, -1);
            return;
        }
        if ((dAB ? 1 : 0) + (dBC ? 1 : 0) + (dCD ? 1 : 0) == 2)
        {
            LineTo(pt3, -1);
            return;
        }
        if (CubicInLine(cubic))
        {
            // degenerate (collinear) cubic: line through its turning points with round joins
            Vector2 dir = cubic[3] - cubic[0];
            if (dir == Vector2.Zero)
                dir = cubic[1] - cubic[0];
            Span<float> tv = stackalloc float[2];
            int n = Geom.FindCubicExtrema(Geom.Dot(cubic[0], dir), Geom.Dot(cubic[1], dir), Geom.Dot(cubic[2], dir), Geom.Dot(cubic[3], dir), tv);
            Span<Vector2> red = stackalloc Vector2[2];
            int rc = 0;
            for (int i = 0; i < n; i++)
            {
                if (tv[i] <= 0 || tv[i] >= 1)
                    continue;
                var p = Geom.EvalCubic(cubic, tv[i]);
                if (p != cubic[0] && p != cubic[3])
                    red[rc++] = p;
            }
            if (rc == 0)
            {
                LineTo(pt3, -1);
                return;
            }
            LineTo(red[0], -1);
            var save = _join;
            _join = LineJoinKind.Round;
            if (rc > 1)
                LineTo(red[1], -1);
            LineTo(pt3, -1);
            _join = save;
            return;
        }
        Vector2 tangentPt = dAB ? cubic[2] : cubic[1];
        if (!PreJoinTo(tangentPt, out var normalAB, out var unitAB, false))
        {
            LineTo(pt3, -1);
            return;
        }
        Span<float> tValues = stackalloc float[2];
        int count = FindCubicInflections(cubic, tValues);
        float lastT = 0;
        for (int index = 0; index <= count; ++index)
        {
            float nextT = index < count ? tValues[index] : 1;
            var qc = new QuadConstruct();
            InitStroke(StrokeType.Outer, ref qc, lastT, nextT);
            CubicStroke(ref qc);
            InitStroke(StrokeType.Inner, ref qc, lastT, nextT);
            CubicStroke(ref qc);
            lastT = nextT;
        }
        // end normal (setCubicEndNormal)
        Vector2 ab = cubic[1] - cubic[0], cd = cubic[3] - cubic[2];
        bool degAB = DegenerateVector(ab), degCD = DegenerateVector(cd);
        Vector2 normalCD = normalAB, unitCD = unitAB;
        if (!(degAB && degCD))
        {
            if (degAB)
            {
                ab = cubic[2] - cubic[0];
                degAB = DegenerateVector(ab);
            }
            if (degCD)
            {
                cd = cubic[3] - cubic[1];
                degCD = DegenerateVector(cd);
            }
            if (!degAB && !degCD)
                SetNormalUnitNormal(cd, _radius, out normalCD, out unitCD);
        }
        PostJoinTo(pt3, normalCD, unitCD);
    }
}
