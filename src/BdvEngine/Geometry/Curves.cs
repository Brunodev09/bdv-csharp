using System.Numerics;

namespace BdvEngine;

/// <summary>Per-sample orientation along a curve: unit tangent, normal and binormal (three.js
/// <c>computeFrenetFrames</c> — really parallel-transport frames, so they don't flip at inflections).</summary>
public sealed record FrenetFrames(Vector3[] Tangents, Vector3[] Normals, Vector3[] Binormals);

/// <summary>
/// A parametric 3D curve, t in [0,1] (three.js <c>Curve</c> for Vector3). Subclasses implement
/// <see cref="GetPoint"/>; everything else — arc-length sampling, tangents, frames — comes free.
/// <c>GetPoint(t)</c> is uniform in the PARAMETER; <c>GetPointAt(u)</c> is uniform in DISTANCE.
/// </summary>
public abstract class Curve3
{
    /// <summary>Samples used to tabulate arc length (three.js default 200).</summary>
    public int ArcLengthDivisions { get; set; } = 200;
    private float[]? _lengths;

    /// <summary>Point at parameter t ∈ [0,1].</summary>
    public abstract Vector3 GetPoint(float t);

    /// <summary>Point at fraction u ∈ [0,1] of the curve's LENGTH.</summary>
    public virtual Vector3 GetPointAt(float u) => GetPoint(GetUtoTmapping(u));

    /// <summary><paramref name="divisions"/>+1 points uniform in t.</summary>
    public Vector3[] GetPoints(int divisions = 5)
    {
        var pts = new Vector3[divisions + 1];
        for (int d = 0; d <= divisions; d++)
            pts[d] = GetPoint((float)d / divisions);
        return pts;
    }

    /// <summary><paramref name="divisions"/>+1 points equally spaced along the length.</summary>
    public Vector3[] GetSpacedPoints(int divisions = 5)
    {
        var pts = new Vector3[divisions + 1];
        for (int d = 0; d <= divisions; d++)
            pts[d] = GetPointAt((float)d / divisions);
        return pts;
    }

    /// <summary>Approximate total length.</summary>
    public virtual float GetLength()
    {
        var l = GetLengths();
        return l[^1];
    }

    /// <summary>Cumulative lengths at <see cref="ArcLengthDivisions"/>+1 samples (cached).</summary>
    public float[] GetLengths()
    {
        if (_lengths != null && _lengths.Length == ArcLengthDivisions + 1)
            return _lengths;
        int div = Math.Max(1, ArcLengthDivisions);
        var cache = new float[div + 1];
        var last = GetPoint(0);
        float sum = 0;
        for (int p = 1; p <= div; p++)
        {
            var cur = GetPoint((float)p / div);
            sum += Vector3.Distance(cur, last);
            cache[p] = sum;
            last = cur;
        }
        return _lengths = cache;
    }

    /// <summary>Forget the cached arc-length table — call after editing a curve's control points.</summary>
    public void UpdateArcLengths() => _lengths = null;

    /// <summary>Map a length fraction u (or an absolute <paramref name="distance"/>) to parameter t.</summary>
    public float GetUtoTmapping(float u, float? distance = null)
    {
        var arc = GetLengths();
        int il = arc.Length;
        float target = distance ?? u * arc[il - 1];
        int low = 0, high = il - 1;
        while (low <= high)
        {
            int i = low + (high - low) / 2;
            float cmp = arc[i] - target;
            if (cmp < 0)
                low = i + 1;
            else if (cmp > 0)
                high = i - 1;
            else
            {
                high = i;
                break;
            }
        }
        int k = Math.Clamp(high, 0, il - 1);
        if (arc[k] == target || k >= il - 1)
            return (float)k / (il - 1);
        float before = arc[k], after = arc[k + 1], seg = after - before;
        float frac = seg > 0 ? (target - before) / seg : 0;
        return (k + frac) / (il - 1);
    }

    /// <summary>Unit tangent at parameter t (finite difference; subclasses override with exact derivatives).</summary>
    public virtual Vector3 GetTangent(float t)
    {
        const float delta = 1e-4f;
        float t1 = MathF.Max(0, t - delta), t2 = MathF.Min(1, t + delta);
        return Geometry.SafeNormalize(GetPoint(t2) - GetPoint(t1), Vector3.UnitZ);
    }

    /// <summary>Unit tangent at length fraction u.</summary>
    public Vector3 GetTangentAt(float u) => GetTangent(GetUtoTmapping(u));

    /// <summary>
    /// Orientation frames at <paramref name="segments"/>+1 points spaced by arc length (the frames a
    /// <see cref="Geometry.Tube"/> uses). The normal is parallel-transported from a start frame, so it
    /// never flips; on a <paramref name="closed"/> curve the residual twist is spread evenly so the
    /// end frame meets the start one.
    /// </summary>
    public FrenetFrames ComputeFrenetFrames(int segments, bool closed = false)
    {
        var tangents = new Vector3[segments + 1];
        var normals = new Vector3[segments + 1];
        var binormals = new Vector3[segments + 1];
        for (int i = 0; i <= segments; i++)
            tangents[i] = GetTangentAt((float)i / segments);

        // Initial normal: perpendicular to the tangent, built from its smallest component's axis.
        float min = float.MaxValue;
        Vector3 axis = Vector3.UnitX;
        float tx = MathF.Abs(tangents[0].X), ty = MathF.Abs(tangents[0].Y), tz = MathF.Abs(tangents[0].Z);
        if (tx <= min)
        {
            min = tx;
            axis = Vector3.UnitX;
        }
        if (ty <= min)
        {
            min = ty;
            axis = Vector3.UnitY;
        }
        if (tz <= min)
        {
            axis = Vector3.UnitZ;
        }
        var vec = Geometry.SafeNormalize(Vector3.Cross(tangents[0], axis), Vector3.UnitX);
        normals[0] = Vector3.Cross(tangents[0], vec);
        binormals[0] = Vector3.Cross(tangents[0], normals[0]);

        for (int i = 1; i <= segments; i++)
        {
            normals[i] = normals[i - 1];
            var c = Vector3.Cross(tangents[i - 1], tangents[i]);
            float cl = c.Length();
            if (cl > 1e-7f)
            {
                c /= cl;
                float theta = MathF.Acos(Math.Clamp(Vector3.Dot(tangents[i - 1], tangents[i]), -1f, 1f));
                normals[i] = Vector3.Transform(normals[i], Matrix4x4.CreateFromAxisAngle(c, theta));
            }
            binormals[i] = Vector3.Cross(tangents[i], normals[i]);
        }

        if (closed)
        {
            float theta = MathF.Acos(Math.Clamp(Vector3.Dot(normals[0], normals[segments]), -1f, 1f)) / segments;
            if (Vector3.Dot(tangents[0], Vector3.Cross(normals[0], normals[segments])) > 0)
                theta = -theta;
            for (int i = 1; i <= segments; i++)
            {
                normals[i] = Vector3.Transform(normals[i], Matrix4x4.CreateFromAxisAngle(tangents[i], theta * i));
                binormals[i] = Vector3.Cross(tangents[i], normals[i]);
            }
        }
        // keep them unit length against float drift
        for (int i = 0; i <= segments; i++)
        {
            normals[i] = Geometry.SafeNormalize(normals[i], Vector3.UnitY);
            binormals[i] = Geometry.SafeNormalize(binormals[i], Vector3.UnitX);
        }
        return new FrenetFrames(tangents, normals, binormals);
    }
}

/// <summary>Straight segment from <see cref="V1"/> to <see cref="V2"/> (three.js <c>LineCurve3</c>).</summary>
public sealed class LineCurve3 : Curve3
{
    public Vector3 V1, V2;
    public LineCurve3(Vector3 v1, Vector3 v2)
    {
        V1 = v1;
        V2 = v2;
    }
    public override Vector3 GetPoint(float t) => t >= 1 ? V2 : V1 + (V2 - V1) * t;
    public override Vector3 GetPointAt(float u) => GetPoint(u);
    public override Vector3 GetTangent(float t) => Geometry.SafeNormalize(V2 - V1, Vector3.UnitZ);
    public override float GetLength() => Vector3.Distance(V1, V2);
}

/// <summary>Quadratic Bézier: start, one control point, end (three.js <c>QuadraticBezierCurve3</c>).</summary>
public sealed class QuadraticBezierCurve3 : Curve3
{
    public Vector3 V0, V1, V2;
    public QuadraticBezierCurve3(Vector3 v0, Vector3 v1, Vector3 v2)
    {
        V0 = v0;
        V1 = v1;
        V2 = v2;
    }
    public override Vector3 GetPoint(float t)
    {
        float k = 1 - t;
        return k * k * V0 + 2 * k * t * V1 + t * t * V2;
    }
    public override Vector3 GetTangent(float t)
        => Geometry.SafeNormalize(2 * (1 - t) * (V1 - V0) + 2 * t * (V2 - V1), Vector3.UnitZ);
}

/// <summary>Cubic Bézier: start, two control points, end (three.js <c>CubicBezierCurve3</c>).</summary>
public sealed class CubicBezierCurve3 : Curve3
{
    public Vector3 V0, V1, V2, V3;
    public CubicBezierCurve3(Vector3 v0, Vector3 v1, Vector3 v2, Vector3 v3)
    {
        V0 = v0;
        V1 = v1;
        V2 = v2;
        V3 = v3;
    }
    public override Vector3 GetPoint(float t)
    {
        float k = 1 - t;
        return k * k * k * V0 + 3 * k * k * t * V1 + 3 * k * t * t * V2 + t * t * t * V3;
    }
    public override Vector3 GetTangent(float t)
    {
        float k = 1 - t;
        var d = 3 * k * k * (V1 - V0) + 6 * k * t * (V2 - V1) + 3 * t * t * (V3 - V2);
        return Geometry.SafeNormalize(d, Vector3.UnitZ);
    }
}

/// <summary>Catmull-Rom parameterisation (three.js <c>curveType</c>).</summary>
public enum CatmullRomType
{
    /// <summary>Alpha 0.5 — no cusps or self-intersections on uneven spacing. The default.</summary>
    Centripetal,
    /// <summary>Alpha 1 — follows the control polygon more tightly.</summary>
    Chordal,
    /// <summary>Uniform with a <see cref="CatmullRomCurve3.Tension"/> parameter (0.5 = classic).</summary>
    CatmullRom,
}

/// <summary>
/// Smooth curve THROUGH a list of points (three.js <c>CatmullRomCurve3</c>) — the go-to for
/// ropes, rails, rivers, camera paths. Centripetal by default, which avoids loops and overshoot.
/// </summary>
public sealed class CatmullRomCurve3 : Curve3
{
    public List<Vector3> Points
    {
        get;
    }
    public bool Closed
    {
        get; set;
    }
    public CatmullRomType CurveType
    {
        get; set;
    }
    public float Tension
    {
        get; set;
    }

    public CatmullRomCurve3(IEnumerable<Vector3> points, bool closed = false,
                            CatmullRomType curveType = CatmullRomType.Centripetal, float tension = 0.5f)
    {
        Points = points.ToList();
        if (Points.Count < 2)
            throw new ArgumentException("CatmullRomCurve3 needs at least 2 points.");
        Closed = closed;
        CurveType = curveType;
        Tension = tension;
    }

    public override Vector3 GetPoint(float t) => Evaluate(t, out _);

    public override Vector3 GetTangent(float t)
    {
        Evaluate(t, out var d);
        return Geometry.SafeNormalize(d, base.GetTangent(t));
    }

    private Vector3 Evaluate(float t, out Vector3 derivative)
    {
        var pts = Points;
        int l = pts.Count;
        float p = (l - (Closed ? 0 : 1)) * t;
        int intPoint = (int)MathF.Floor(p);
        float weight = p - intPoint;
        if (Closed)
            intPoint += intPoint > 0 ? 0 : (Math.Abs(intPoint) / l + 1) * l;
        else if (weight == 0 && intPoint == l - 1)
        {
            intPoint = l - 2;
            weight = 1;
        }
        if (!Closed)
        {
            if (intPoint > l - 2)
            {
                intPoint = l - 2;
                weight = 1;
            }
            if (intPoint < 0)
            {
                intPoint = 0;
                weight = 0;
            }
        }

        Vector3 p0 = (Closed || intPoint > 0) ? pts[Mod(intPoint - 1, l)] : pts[0] - pts[1] + pts[0];
        Vector3 p1 = pts[intPoint % l];
        Vector3 p2 = pts[(intPoint + 1) % l];
        Vector3 p3 = (Closed || intPoint + 2 < l) ? pts[(intPoint + 2) % l] : pts[l - 1] - pts[l - 2] + pts[l - 1];

        Vector3 c0, c1, c2, c3;
        if (CurveType == CatmullRomType.CatmullRom)
            Coeffs(p1, p2, Tension * (p2 - p0), Tension * (p3 - p1), out c0, out c1, out c2, out c3);
        else
        {
            float pow = CurveType == CatmullRomType.Chordal ? 0.5f : 0.25f;
            float dt0 = MathF.Pow(Vector3.DistanceSquared(p0, p1), pow);
            float dt1 = MathF.Pow(Vector3.DistanceSquared(p1, p2), pow);
            float dt2 = MathF.Pow(Vector3.DistanceSquared(p2, p3), pow);
            if (dt1 < 1e-4f)
                dt1 = 1f;
            if (dt0 < 1e-4f)
                dt0 = dt1;
            if (dt2 < 1e-4f)
                dt2 = dt1;
            var t1 = ((p1 - p0) / dt0 - (p2 - p0) / (dt0 + dt1) + (p2 - p1) / dt1) * dt1;
            var t2 = ((p2 - p1) / dt1 - (p3 - p1) / (dt1 + dt2) + (p3 - p2) / dt2) * dt1;
            Coeffs(p1, p2, t1, t2, out c0, out c1, out c2, out c3);
        }
        float w = weight, w2 = w * w;
        derivative = (c1 + 2 * c2 * w + 3 * c3 * w2) * (l - (Closed ? 0 : 1));
        return c0 + c1 * w + c2 * w2 + c3 * w2 * w;
    }

    private static void Coeffs(Vector3 x0, Vector3 x1, Vector3 t0, Vector3 t1, out Vector3 c0, out Vector3 c1, out Vector3 c2, out Vector3 c3)
    {
        c0 = x0;
        c1 = t0;
        c2 = -3 * x0 + 3 * x1 - 2 * t0 - t1;
        c3 = 2 * x0 - 2 * x1 + t0 + t1;
    }

    private static int Mod(int a, int n) => ((a % n) + n) % n;
}

/// <summary>A curve from any function of t ∈ [0,1] — helices, Lissajous figures, anything
/// analytic: <c>new FuncCurve3(t =&gt; new Vector3(MathF.Cos(t * 20), t * 3, MathF.Sin(t * 20)))</c>.</summary>
public sealed class FuncCurve3 : Curve3
{
    private readonly Func<float, Vector3> _f;
    public FuncCurve3(Func<float, Vector3> f) => _f = f;
    public override Vector3 GetPoint(float t) => _f(t);
}

/// <summary>Several curves joined end to end, parameterised by length (three.js <c>CurvePath</c>).</summary>
public sealed class CurvePath3 : Curve3
{
    public List<Curve3> Curves { get; } = new();
    public CurvePath3 Add(Curve3 c)
    {
        Curves.Add(c);
        UpdateArcLengths();
        _cum = null;
        return this;
    }
    private float[]? _cum;

    private float[] Cumulative()
    {
        if (_cum != null && _cum.Length == Curves.Count)
            return _cum;
        _cum = new float[Curves.Count];
        float s = 0;
        for (int i = 0; i < Curves.Count; i++)
        {
            s += Curves[i].GetLength();
            _cum[i] = s;
        }
        return _cum;
    }

    public override float GetLength()
    {
        var c = Cumulative();
        return c.Length == 0 ? 0 : c[^1];
    }

    public override Vector3 GetPoint(float t)
    {
        if (Curves.Count == 0)
            return Vector3.Zero;
        var cum = Cumulative();
        float d = t * cum[^1];
        for (int i = 0; i < cum.Length; i++)
        {
            if (cum[i] >= d)
            {
                float start = i == 0 ? 0 : cum[i - 1];
                float len = cum[i] - start;
                float u = len <= 0 ? 0 : (d - start) / len;
                return Curves[i].GetPointAt(u);
            }
        }
        return Curves[^1].GetPoint(1);
    }
}

// ── 2D curves (the building blocks of Path2D / Shape) ──────────────────────────────────────

/// <summary>A parametric 2D curve, t ∈ [0,1] (three.js <c>Curve</c> for Vector2).</summary>
public abstract class Curve2
{
    public int ArcLengthDivisions { get; set; } = 200;
    private float[]? _lengths;

    public abstract Vector2 GetPoint(float t);
    public virtual Vector2 GetPointAt(float u) => GetPoint(GetUtoTmapping(u));

    /// <summary><paramref name="divisions"/>+1 points uniform in t.</summary>
    public virtual List<Vector2> GetPoints(int divisions = 5)
    {
        var pts = new List<Vector2>(divisions + 1);
        for (int d = 0; d <= divisions; d++)
            pts.Add(GetPoint((float)d / divisions));
        return pts;
    }

    /// <summary><paramref name="divisions"/>+1 points equally spaced by length.</summary>
    public List<Vector2> GetSpacedPoints(int divisions = 5)
    {
        var pts = new List<Vector2>(divisions + 1);
        for (int d = 0; d <= divisions; d++)
            pts.Add(GetPointAt((float)d / divisions));
        return pts;
    }

    public virtual float GetLength() => GetLengths()[^1];

    public float[] GetLengths()
    {
        if (_lengths != null && _lengths.Length == ArcLengthDivisions + 1)
            return _lengths;
        int div = Math.Max(1, ArcLengthDivisions);
        var cache = new float[div + 1];
        var last = GetPoint(0);
        float sum = 0;
        for (int p = 1; p <= div; p++)
        {
            var cur = GetPoint((float)p / div);
            sum += Vector2.Distance(cur, last);
            cache[p] = sum;
            last = cur;
        }
        return _lengths = cache;
    }

    public void UpdateArcLengths() => _lengths = null;

    public float GetUtoTmapping(float u)
    {
        var arc = GetLengths();
        int il = arc.Length;
        float target = u * arc[il - 1];
        int low = 0, high = il - 1;
        while (low <= high)
        {
            int i = low + (high - low) / 2;
            float cmp = arc[i] - target;
            if (cmp < 0)
                low = i + 1;
            else if (cmp > 0)
                high = i - 1;
            else
            {
                high = i;
                break;
            }
        }
        int k = Math.Clamp(high, 0, il - 1);
        if (arc[k] == target || k >= il - 1)
            return (float)k / (il - 1);
        float seg = arc[k + 1] - arc[k];
        return (k + (seg > 0 ? (target - arc[k]) / seg : 0)) / (il - 1);
    }

    public virtual Vector2 GetTangent(float t)
    {
        const float delta = 1e-4f;
        var d = GetPoint(MathF.Min(1, t + delta)) - GetPoint(MathF.Max(0, t - delta));
        float l = d.Length();
        return l > 1e-12f ? d / l : Vector2.UnitX;
    }
}

public sealed class LineCurve2 : Curve2
{
    public Vector2 V1, V2;
    public LineCurve2(Vector2 v1, Vector2 v2)
    {
        V1 = v1;
        V2 = v2;
    }
    public override Vector2 GetPoint(float t) => t >= 1 ? V2 : V1 + (V2 - V1) * t;
    public override Vector2 GetPointAt(float u) => GetPoint(u);
    public override float GetLength() => Vector2.Distance(V1, V2);
}

public sealed class QuadraticBezierCurve2 : Curve2
{
    public Vector2 V0, V1, V2;
    public QuadraticBezierCurve2(Vector2 v0, Vector2 v1, Vector2 v2)
    {
        V0 = v0;
        V1 = v1;
        V2 = v2;
    }
    public override Vector2 GetPoint(float t)
    {
        float k = 1 - t;
        return k * k * V0 + 2 * k * t * V1 + t * t * V2;
    }
}

public sealed class CubicBezierCurve2 : Curve2
{
    public Vector2 V0, V1, V2, V3;
    public CubicBezierCurve2(Vector2 v0, Vector2 v1, Vector2 v2, Vector2 v3)
    {
        V0 = v0;
        V1 = v1;
        V2 = v2;
        V3 = v3;
    }
    public override Vector2 GetPoint(float t)
    {
        float k = 1 - t;
        return k * k * k * V0 + 3 * k * k * t * V1 + 3 * k * t * t * V2 + t * t * t * V3;
    }
}

/// <summary>Ellipse or circular arc (three.js <c>EllipseCurve</c> / <c>ArcCurve</c>).</summary>
public sealed class EllipseCurve : Curve2
{
    public float X, Y, XRadius, YRadius, StartAngle, EndAngle, Rotation;
    public bool Clockwise;

    public EllipseCurve(float x, float y, float xRadius, float yRadius, float startAngle = 0, float endAngle = MathF.PI * 2,
                        bool clockwise = false, float rotation = 0)
    {
        X = x;
        Y = y;
        XRadius = xRadius;
        YRadius = yRadius;
        StartAngle = startAngle;
        EndAngle = endAngle;
        Clockwise = clockwise;
        Rotation = rotation;
    }

    public override Vector2 GetPoint(float t)
    {
        const float twoPi = MathF.PI * 2;
        float delta = EndAngle - StartAngle;
        bool same = MathF.Abs(delta) < 1e-7f;
        while (delta < 0)
            delta += twoPi;
        while (delta > twoPi)
            delta -= twoPi;
        if (delta < 1e-7f)
            delta = same ? 0 : twoPi;
        if (Clockwise && !same)
            delta = delta == twoPi ? -twoPi : delta - twoPi;
        float angle = StartAngle + t * delta;
        float x = X + XRadius * MathF.Cos(angle), y = Y + YRadius * MathF.Sin(angle);
        if (Rotation != 0)
        {
            float c = MathF.Cos(Rotation), s = MathF.Sin(Rotation);
            float tx = x - X, ty = y - Y;
            x = tx * c - ty * s + X;
            y = tx * s + ty * c + Y;
        }
        return new Vector2(x, y);
    }
}

/// <summary>Smooth uniform Catmull-Rom spline through 2D points (three.js <c>SplineCurve</c>).</summary>
public sealed class SplineCurve2 : Curve2
{
    public List<Vector2> Points
    {
        get;
    }
    public SplineCurve2(IEnumerable<Vector2> points) => Points = points.ToList();

    public override Vector2 GetPoint(float t)
    {
        var pts = Points;
        if (pts.Count == 1)
            return pts[0];
        float p = (pts.Count - 1) * t;
        int ip = (int)MathF.Floor(p);
        float w = p - ip;
        ip = Math.Clamp(ip, 0, pts.Count - 1);
        var p0 = pts[ip == 0 ? ip : ip - 1];
        var p1 = pts[ip];
        var p2 = pts[ip > pts.Count - 2 ? pts.Count - 1 : ip + 1];
        var p3 = pts[ip > pts.Count - 3 ? pts.Count - 1 : ip + 2];
        return new Vector2(CR(w, p0.X, p1.X, p2.X, p3.X), CR(w, p0.Y, p1.Y, p2.Y, p3.Y));

        static float CR(float t, float p0, float p1, float p2, float p3)
        {
            float v0 = (p2 - p0) * 0.5f, v1 = (p3 - p1) * 0.5f, t2 = t * t, t3 = t * t2;
            return (2 * p1 - 2 * p2 + v0 + v1) * t3 + (-3 * p1 + 3 * p2 - 2 * v0 - v1) * t2 + v0 * t + p1;
        }
    }
}
