namespace BdvEngine.Three;

/// <summary>Vector operations a <see cref="Curve{T}"/> needs, for its two point types (<see cref="Vector2"/>, <see cref="Vector3"/>).</summary>
internal static class CurveVec<T> where T : class
{
    public static readonly bool Is2 = typeof(T) == typeof(Vector2);
    public static T Create() => Is2 ? (T)(object)new Vector2() : (T)(object)new Vector3();
    public static double DistanceTo(T a, T b) => Is2 ? ((Vector2)(object)a).distanceTo((Vector2)(object)b) : ((Vector3)(object)a).distanceTo((Vector3)(object)b);
    public static bool Equal(T a, T b) => Is2 ? ((Vector2)(object)a).equals((Vector2)(object)b) : ((Vector3)(object)a).equals((Vector3)(object)b);
    public static T Clone(T a) => Is2 ? (T)(object)((Vector2)(object)a).clone() : (T)(object)((Vector3)(object)a).clone();
    /// <summary><c>target.copy(a).sub(b).normalize()</c>.</summary>
    public static T CopySubNormalize(T target, T a, T b)
    {
        if (Is2)
            ((Vector2)(object)target).copy((Vector2)(object)a).sub((Vector2)(object)b).normalize();
        else
            ((Vector3)(object)target).copy((Vector3)(object)a).sub((Vector3)(object)b).normalize();
        return target;
    }
    /// <summary>As a Vector3 (a 2D point gets z = 0).</summary>
    public static Vector3 ToVector3(T a) => Is2 ? new Vector3(((Vector2)(object)a).x, ((Vector2)(object)a).y, 0) : (Vector3)(object)a;
}

/// <summary>Result of <see cref="Curve{T}.computeFrenetFrames"/> (three's <c>{ tangents, normals, binormals }</c>).</summary>
public class FrenetFrames
{
    public List<Vector3> tangents = new(), normals = new(), binormals = new();
}

/// <summary>
/// three.js <c>Curve</c> — abstract base for curves. three's curves are untyped (2D curves return
/// <see cref="Vector2"/> points, 3D curves <see cref="Vector3"/>); here the point type is the type argument:
/// 2D curves derive from <c>Curve&lt;Vector2&gt;</c>, 3D curves from <c>Curve&lt;Vector3&gt;</c>. Subclass and
/// override <see cref="getPoint"/> for a custom curve (<c>class MyCurve : Curve&lt;Vector3&gt;</c>).
/// </summary>
public abstract class Curve<T> where T : class
{
    internal const double NumberEPSILON = 2.220446049250313e-16;

    public string type = "Curve";
    /// <summary>Number of samples used for arc-length computations (default 200).</summary>
    public double arcLengthDivisions = 200;
    public bool needsUpdate;
    public List<double>? cacheArcLengths;

    protected Curve()
    {
    }

    /// <summary>The point at parameter <paramref name="t"/> ∈ [0, 1] (written into <paramref name="optionalTarget"/> when given).</summary>
    public abstract T getPoint(double t, T? optionalTarget = null);

    /// <summary>The point at arc-length fraction <paramref name="u"/> ∈ [0, 1].</summary>
    public virtual T getPointAt(double u, T? optionalTarget = null)
    {
        double t = getUtoTmapping(u);
        return getPoint(t, optionalTarget);
    }

    /// <summary><c>divisions + 1</c> points sampled by parameter t (default divisions: 5, 12 for curve paths).</summary>
    public virtual List<T> getPoints(double? divisions = null)
    {
        double n = divisions ?? 5;
        var points = new List<T>();
        for (int d = 0; d <= n; d++)
            points.Add(getPoint(d / n));
        return points;
    }

    /// <summary><c>divisions + 1</c> points equally spaced by arc length (default divisions: 5, 40 for curve paths).</summary>
    public virtual List<T> getSpacedPoints(double? divisions = null)
    {
        double n = divisions ?? 5;
        var points = new List<T>();
        for (int d = 0; d <= n; d++)
            points.Add(getPointAt(d / n));
        return points;
    }

    public virtual double getLength()
    {
        var lengths = getLengths();
        return lengths[lengths.Count - 1];
    }

    /// <summary>Cumulative segment lengths (cached until <see cref="needsUpdate"/>).</summary>
    public virtual List<double> getLengths(double? divisions = null)
    {
        double div = divisions ?? arcLengthDivisions;
        if (cacheArcLengths != null && cacheArcLengths.Count == div + 1 && !needsUpdate)
            return cacheArcLengths;
        needsUpdate = false;
        var cache = new List<double>();
        T current, last = getPoint(0);
        double sum = 0;
        cache.Add(0);
        for (int p = 1; p <= div; p++)
        {
            current = getPoint(p / div);
            sum += CurveVec<T>.DistanceTo(current, last);
            cache.Add(sum);
            last = current;
        }
        cacheArcLengths = cache;
        return cache;
    }

    public virtual void updateArcLengths()
    {
        needsUpdate = true;
        getLengths();
    }

    /// <summary>Maps an arc-length fraction u (or an absolute <paramref name="distance"/>) to the curve parameter t.</summary>
    public virtual double getUtoTmapping(double u, double? distance = null)
    {
        var arcLengths = getLengths();
        int i = 0;
        int il = arcLengths.Count;
        double targetArcLength;
        if (distance is double dist && dist != 0 && !double.IsNaN(dist))
            targetArcLength = dist;   // JS `if ( distance )`
        else
            targetArcLength = u * arcLengths[il - 1];
        int low = 0, high = il - 1;
        double comparison;
        while (low <= high)
        {
            i = (int)Math.Floor(low + (high - low) / 2.0);
            comparison = arcLengths[i] - targetArcLength;
            if (comparison < 0)
                low = i + 1;
            else if (comparison > 0)
                high = i - 1;
            else
            {
                high = i;
                break;
            }
        }
        i = high;
        if (i < 0 || i >= il)
            return double.NaN;   // JS reads undefined → NaN
        if (arcLengths[i] == targetArcLength)
            return (double)i / (il - 1);
        if (i + 1 >= il)
            return double.NaN;
        double lengthBefore = arcLengths[i];
        double lengthAfter = arcLengths[i + 1];
        double segmentLength = lengthAfter - lengthBefore;
        double segmentFraction = (targetArcLength - lengthBefore) / segmentLength;
        return (i + segmentFraction) / (il - 1);
    }

    /// <summary>Unit tangent at parameter t (finite difference).</summary>
    public virtual T getTangent(double t, T? optionalTarget = null)
    {
        const double delta = 0.0001;
        double t1 = t - delta, t2 = t + delta;
        if (t1 < 0)
            t1 = 0;
        if (t2 > 1)
            t2 = 1;
        var pt1 = getPoint(t1);
        var pt2 = getPoint(t2);
        var tangent = optionalTarget ?? CurveVec<T>.Create();
        return CurveVec<T>.CopySubNormalize(tangent, pt2, pt1);
    }

    public virtual T getTangentAt(double u, T? optionalTarget = null)
    {
        double t = getUtoTmapping(u);
        return getTangent(t, optionalTarget);
    }

    /// <summary>Parallel-transport frames along the curve (three's <c>computeFrenetFrames</c>; meaningful for 3D curves —
    /// a 2D curve's tangents are lifted to z = 0).</summary>
    public FrenetFrames computeFrenetFrames(double segments, bool closed = false)
    {
        var normal = new Vector3();
        var frames = new FrenetFrames();
        var tangents = frames.tangents;
        var normals = frames.normals;
        var binormals = frames.binormals;
        var vec = new Vector3();
        var mat = new Matrix4();
        for (int i = 0; i <= segments; i++)
        {
            double u = i / segments;
            if (CurveVec<T>.Is2)
                tangents.Add(CurveVec<T>.ToVector3(getTangentAt(u)));
            else
                tangents.Add((Vector3)(object)getTangentAt(u, (T)(object)new Vector3()));
        }
        normals.Add(new Vector3());
        binormals.Add(new Vector3());
        double min = double.MaxValue;
        double tx = Math.Abs(tangents[0].x), ty = Math.Abs(tangents[0].y), tz = Math.Abs(tangents[0].z);
        if (tx <= min)
        {
            min = tx;
            normal.set(1, 0, 0);
        }
        if (ty <= min)
        {
            min = ty;
            normal.set(0, 1, 0);
        }
        if (tz <= min)
            normal.set(0, 0, 1);
        vec.crossVectors(tangents[0], normal).normalize();
        normals[0].crossVectors(tangents[0], vec);
        binormals[0].crossVectors(tangents[0], normals[0]);
        for (int i = 1; i <= segments; i++)
        {
            normals.Add(normals[i - 1].clone());
            binormals.Add(binormals[i - 1].clone());
            vec.crossVectors(tangents[i - 1], tangents[i]);
            if (vec.length() > NumberEPSILON)
            {
                vec.normalize();
                double theta = Math.Acos(MathUtils.clamp(tangents[i - 1].dot(tangents[i]), -1, 1));
                normals[i].applyMatrix4(mat.makeRotationAxis(vec, theta));
            }
            binormals[i].crossVectors(tangents[i], normals[i]);
        }
        if (closed)
        {
            int last = normals.Count - 1;   // == segments for integer segments
            double theta = Math.Acos(MathUtils.clamp(normals[0].dot(normals[last]), -1, 1));
            theta /= segments;
            if (tangents[0].dot(vec.crossVectors(normals[0], normals[last])) > 0)
                theta = -theta;
            for (int i = 1; i <= segments; i++)
            {
                normals[i].applyMatrix4(mat.makeRotationAxis(tangents[i], theta * i));
                binormals[i].crossVectors(tangents[i], normals[i]);
            }
        }
        return frames;
    }

    /// <summary>three's <c>new this.constructor().copy( this )</c>: needs a constructor callable without arguments
    /// (parameterless or all-optional parameters, invoked with their defaults).</summary>
    public virtual Curve<T> clone()
    {
        var ctor = GetType().GetConstructors()
            .Where(c => c.GetParameters().All(p => p.IsOptional))
            .OrderBy(c => c.GetParameters().Length)
            .FirstOrDefault() ?? throw new InvalidOperationException(GetType().Name + ".clone(): no constructor callable without arguments; override clone()");
        var args = ctor.GetParameters().Select(p => p.HasDefaultValue ? p.DefaultValue : null).ToArray();
        return ((Curve<T>)ctor.Invoke(args)).copy(this);
    }

    public virtual Curve<T> copy(Curve<T> source)
    {
        arcLengthDivisions = source.arcLengthDivisions;
        return this;
    }
}

/// <summary>three.js <c>Interpolations</c> (<c>extras/core/Interpolations.js</c>): scalar Catmull-Rom and Bézier evaluation.</summary>
public static class Interpolations
{
    public static double CatmullRom(double t, double p0, double p1, double p2, double p3)
    {
        double v0 = (p2 - p0) * 0.5;
        double v1 = (p3 - p1) * 0.5;
        double t2 = t * t;
        double t3 = t * t2;
        return (2 * p1 - 2 * p2 + v0 + v1) * t3 + (-3 * p1 + 3 * p2 - 2 * v0 - v1) * t2 + v0 * t + p1;
    }

    static double QuadraticBezierP0(double t, double p)
    {
        double k = 1 - t;
        return k * k * p;
    }
    static double QuadraticBezierP1(double t, double p) => 2 * (1 - t) * t * p;
    static double QuadraticBezierP2(double t, double p) => t * t * p;
    public static double QuadraticBezier(double t, double p0, double p1, double p2) =>
        QuadraticBezierP0(t, p0) + QuadraticBezierP1(t, p1) + QuadraticBezierP2(t, p2);

    static double CubicBezierP0(double t, double p)
    {
        double k = 1 - t;
        return k * k * k * p;
    }
    static double CubicBezierP1(double t, double p)
    {
        double k = 1 - t;
        return 3 * k * k * t * p;
    }
    static double CubicBezierP2(double t, double p) => 3 * (1 - t) * t * t * p;
    static double CubicBezierP3(double t, double p) => t * t * t * p;
    public static double CubicBezier(double t, double p0, double p1, double p2, double p3) =>
        CubicBezierP0(t, p0) + CubicBezierP1(t, p1) + CubicBezierP2(t, p2) + CubicBezierP3(t, p3);
}
