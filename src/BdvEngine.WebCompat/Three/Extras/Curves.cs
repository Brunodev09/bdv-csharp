namespace BdvEngine.Three;

/// <summary>three.js <c>EllipseCurve(aX, aY, xRadius, yRadius, aStartAngle, aEndAngle, aClockwise, aRotation)</c> (2D).</summary>
public class EllipseCurve : Curve<Vector2>
{
    public bool isEllipseCurve => true;
    public double aX, aY, xRadius, yRadius, aStartAngle, aEndAngle, aRotation;
    public bool aClockwise;

    public EllipseCurve(double aX = 0, double aY = 0, double xRadius = 1, double yRadius = 1, double aStartAngle = 0, double aEndAngle = Math.PI * 2, bool aClockwise = false, double aRotation = 0)
    {
        type = "EllipseCurve";
        this.aX = aX;
        this.aY = aY;
        this.xRadius = xRadius;
        this.yRadius = yRadius;
        this.aStartAngle = aStartAngle;
        this.aEndAngle = aEndAngle;
        this.aClockwise = aClockwise;
        this.aRotation = aRotation;
    }

    public override Vector2 getPoint(double t, Vector2? optionalTarget = null)
    {
        var point = optionalTarget ?? new Vector2();
        const double twoPi = Math.PI * 2;
        double deltaAngle = aEndAngle - aStartAngle;
        bool samePoints = Math.Abs(deltaAngle) < NumberEPSILON;
        while (deltaAngle < 0)
            deltaAngle += twoPi;
        while (deltaAngle > twoPi)
            deltaAngle -= twoPi;
        if (deltaAngle < NumberEPSILON)
            deltaAngle = samePoints ? 0 : twoPi;
        if (aClockwise && !samePoints)
        {
            if (deltaAngle == twoPi)
                deltaAngle = -twoPi;
            else
                deltaAngle = deltaAngle - twoPi;
        }
        double angle = aStartAngle + t * deltaAngle;
        double x = aX + xRadius * Math.Cos(angle);
        double y = aY + yRadius * Math.Sin(angle);
        if (aRotation != 0)
        {
            double cos = Math.Cos(aRotation), sin = Math.Sin(aRotation);
            double tx = x - aX, ty = y - aY;
            x = tx * cos - ty * sin + aX;
            y = tx * sin + ty * cos + aY;
        }
        return point.set(x, y);
    }

    public override Curve<Vector2> copy(Curve<Vector2> source)
    {
        base.copy(source);
        if (source is EllipseCurve s)
        {
            aX = s.aX;
            aY = s.aY;
            xRadius = s.xRadius;
            yRadius = s.yRadius;
            aStartAngle = s.aStartAngle;
            aEndAngle = s.aEndAngle;
            aClockwise = s.aClockwise;
            aRotation = s.aRotation;
        }
        return this;
    }
}

/// <summary>three.js <c>ArcCurve(aX, aY, aRadius, aStartAngle, aEndAngle, aClockwise)</c> — a circular <see cref="EllipseCurve"/>.</summary>
public class ArcCurve : EllipseCurve
{
    public bool isArcCurve => true;
    public ArcCurve(double aX = 0, double aY = 0, double aRadius = 1, double aStartAngle = 0, double aEndAngle = Math.PI * 2, bool aClockwise = false)
        : base(aX, aY, aRadius, aRadius, aStartAngle, aEndAngle, aClockwise)
    {
        type = "ArcCurve";
    }
}

/// <summary>three.js <c>LineCurve(v1, v2)</c> (2D segment).</summary>
public class LineCurve : Curve<Vector2>
{
    public bool isLineCurve => true;
    public Vector2 v1, v2;

    public LineCurve(Vector2? v1 = null, Vector2? v2 = null)
    {
        type = "LineCurve";
        this.v1 = v1 ?? new Vector2();
        this.v2 = v2 ?? new Vector2();
    }

    public override Vector2 getPoint(double t, Vector2? optionalTarget = null)
    {
        var point = optionalTarget ?? new Vector2();
        if (t == 1)
            point.copy(v2);
        else
        {
            point.copy(v2).sub(v1);
            point.multiplyScalar(t).add(v1);
        }
        return point;
    }
    public override Vector2 getPointAt(double u, Vector2? optionalTarget = null) => getPoint(u, optionalTarget);
    public override Vector2 getTangent(double t, Vector2? optionalTarget = null) => (optionalTarget ?? new Vector2()).subVectors(v2, v1).normalize();
    public override Vector2 getTangentAt(double u, Vector2? optionalTarget = null) => getTangent(u, optionalTarget);

    public override Curve<Vector2> copy(Curve<Vector2> source)
    {
        base.copy(source);
        if (source is LineCurve s)
        {
            v1.copy(s.v1);
            v2.copy(s.v2);
        }
        return this;
    }
}

/// <summary>three.js <c>LineCurve3(v1, v2)</c> (3D segment).</summary>
public class LineCurve3 : Curve<Vector3>
{
    public bool isLineCurve3 => true;
    public Vector3 v1, v2;

    public LineCurve3(Vector3? v1 = null, Vector3? v2 = null)
    {
        type = "LineCurve3";
        this.v1 = v1 ?? new Vector3();
        this.v2 = v2 ?? new Vector3();
    }

    public override Vector3 getPoint(double t, Vector3? optionalTarget = null)
    {
        var point = optionalTarget ?? new Vector3();
        if (t == 1)
            point.copy(v2);
        else
        {
            point.copy(v2).sub(v1);
            point.multiplyScalar(t).add(v1);
        }
        return point;
    }
    public override Vector3 getPointAt(double u, Vector3? optionalTarget = null) => getPoint(u, optionalTarget);
    public override Vector3 getTangent(double t, Vector3? optionalTarget = null) => (optionalTarget ?? new Vector3()).subVectors(v2, v1).normalize();
    public override Vector3 getTangentAt(double u, Vector3? optionalTarget = null) => getTangent(u, optionalTarget);

    public override Curve<Vector3> copy(Curve<Vector3> source)
    {
        base.copy(source);
        if (source is LineCurve3 s)
        {
            v1.copy(s.v1);
            v2.copy(s.v2);
        }
        return this;
    }
}

/// <summary>three.js <c>QuadraticBezierCurve(v0, v1, v2)</c> (2D).</summary>
public class QuadraticBezierCurve : Curve<Vector2>
{
    public bool isQuadraticBezierCurve => true;
    public Vector2 v0, v1, v2;

    public QuadraticBezierCurve(Vector2? v0 = null, Vector2? v1 = null, Vector2? v2 = null)
    {
        type = "QuadraticBezierCurve";
        this.v0 = v0 ?? new Vector2();
        this.v1 = v1 ?? new Vector2();
        this.v2 = v2 ?? new Vector2();
    }

    public override Vector2 getPoint(double t, Vector2? optionalTarget = null)
    {
        var point = optionalTarget ?? new Vector2();
        point.set(Interpolations.QuadraticBezier(t, v0.x, v1.x, v2.x), Interpolations.QuadraticBezier(t, v0.y, v1.y, v2.y));
        return point;
    }

    public override Curve<Vector2> copy(Curve<Vector2> source)
    {
        base.copy(source);
        if (source is QuadraticBezierCurve s)
        {
            v0.copy(s.v0);
            v1.copy(s.v1);
            v2.copy(s.v2);
        }
        return this;
    }
}

/// <summary>three.js <c>QuadraticBezierCurve3(v0, v1, v2)</c> (3D).</summary>
public class QuadraticBezierCurve3 : Curve<Vector3>
{
    public bool isQuadraticBezierCurve3 => true;
    public Vector3 v0, v1, v2;

    public QuadraticBezierCurve3(Vector3? v0 = null, Vector3? v1 = null, Vector3? v2 = null)
    {
        type = "QuadraticBezierCurve3";
        this.v0 = v0 ?? new Vector3();
        this.v1 = v1 ?? new Vector3();
        this.v2 = v2 ?? new Vector3();
    }

    public override Vector3 getPoint(double t, Vector3? optionalTarget = null)
    {
        var point = optionalTarget ?? new Vector3();
        point.set(Interpolations.QuadraticBezier(t, v0.x, v1.x, v2.x), Interpolations.QuadraticBezier(t, v0.y, v1.y, v2.y), Interpolations.QuadraticBezier(t, v0.z, v1.z, v2.z));
        return point;
    }

    public override Curve<Vector3> copy(Curve<Vector3> source)
    {
        base.copy(source);
        if (source is QuadraticBezierCurve3 s)
        {
            v0.copy(s.v0);
            v1.copy(s.v1);
            v2.copy(s.v2);
        }
        return this;
    }
}

/// <summary>three.js <c>CubicBezierCurve(v0, v1, v2, v3)</c> (2D).</summary>
public class CubicBezierCurve : Curve<Vector2>
{
    public bool isCubicBezierCurve => true;
    public Vector2 v0, v1, v2, v3;

    public CubicBezierCurve(Vector2? v0 = null, Vector2? v1 = null, Vector2? v2 = null, Vector2? v3 = null)
    {
        type = "CubicBezierCurve";
        this.v0 = v0 ?? new Vector2();
        this.v1 = v1 ?? new Vector2();
        this.v2 = v2 ?? new Vector2();
        this.v3 = v3 ?? new Vector2();
    }

    public override Vector2 getPoint(double t, Vector2? optionalTarget = null)
    {
        var point = optionalTarget ?? new Vector2();
        point.set(Interpolations.CubicBezier(t, v0.x, v1.x, v2.x, v3.x), Interpolations.CubicBezier(t, v0.y, v1.y, v2.y, v3.y));
        return point;
    }

    public override Curve<Vector2> copy(Curve<Vector2> source)
    {
        base.copy(source);
        if (source is CubicBezierCurve s)
        {
            v0.copy(s.v0);
            v1.copy(s.v1);
            v2.copy(s.v2);
            v3.copy(s.v3);
        }
        return this;
    }
}

/// <summary>three.js <c>CubicBezierCurve3(v0, v1, v2, v3)</c> (3D).</summary>
public class CubicBezierCurve3 : Curve<Vector3>
{
    public bool isCubicBezierCurve3 => true;
    public Vector3 v0, v1, v2, v3;

    public CubicBezierCurve3(Vector3? v0 = null, Vector3? v1 = null, Vector3? v2 = null, Vector3? v3 = null)
    {
        type = "CubicBezierCurve3";
        this.v0 = v0 ?? new Vector3();
        this.v1 = v1 ?? new Vector3();
        this.v2 = v2 ?? new Vector3();
        this.v3 = v3 ?? new Vector3();
    }

    public override Vector3 getPoint(double t, Vector3? optionalTarget = null)
    {
        var point = optionalTarget ?? new Vector3();
        point.set(Interpolations.CubicBezier(t, v0.x, v1.x, v2.x, v3.x), Interpolations.CubicBezier(t, v0.y, v1.y, v2.y, v3.y), Interpolations.CubicBezier(t, v0.z, v1.z, v2.z, v3.z));
        return point;
    }

    public override Curve<Vector3> copy(Curve<Vector3> source)
    {
        base.copy(source);
        if (source is CubicBezierCurve3 s)
        {
            v0.copy(s.v0);
            v1.copy(s.v1);
            v2.copy(s.v2);
            v3.copy(s.v3);
        }
        return this;
    }
}

/// <summary>three.js <c>SplineCurve(points)</c> — a 2D Catmull-Rom spline through the points.</summary>
public class SplineCurve : Curve<Vector2>
{
    public bool isSplineCurve => true;
    public List<Vector2> points;

    public SplineCurve(IList<Vector2>? points = null)
    {
        type = "SplineCurve";
        this.points = points as List<Vector2> ?? (points != null ? new List<Vector2>(points) : new List<Vector2>());
    }

    public override Vector2 getPoint(double t, Vector2? optionalTarget = null)
    {
        var point = optionalTarget ?? new Vector2();
        var pts = points;
        double p = (pts.Count - 1) * t;
        int intPoint = (int)Math.Floor(p);
        double weight = p - intPoint;
        var p0 = pts[intPoint == 0 ? intPoint : intPoint - 1];
        var p1 = pts[intPoint];
        var p2 = pts[intPoint > pts.Count - 2 ? pts.Count - 1 : intPoint + 1];
        var p3 = pts[intPoint > pts.Count - 3 ? pts.Count - 1 : intPoint + 2];
        point.set(Interpolations.CatmullRom(weight, p0.x, p1.x, p2.x, p3.x), Interpolations.CatmullRom(weight, p0.y, p1.y, p2.y, p3.y));
        return point;
    }

    public override Curve<Vector2> copy(Curve<Vector2> source)
    {
        base.copy(source);
        if (source is SplineCurve s)
        {
            points = new List<Vector2>();
            foreach (var pt in s.points)
                points.Add(pt.clone());
        }
        return this;
    }
}

/// <summary>three.js <c>CatmullRomCurve3(points, closed, curveType, tension)</c>; curveType is
/// <c>"centripetal"</c> (default), <c>"chordal"</c> or <c>"catmullrom"</c>.</summary>
public class CatmullRomCurve3 : Curve<Vector3>
{
    public bool isCatmullRomCurve3 => true;
    public List<Vector3> points;
    public bool closed;
    public string curveType;
    public double tension;

    public CatmullRomCurve3(IList<Vector3>? points = null, bool closed = false, string curveType = "centripetal", double tension = 0.5)
    {
        type = "CatmullRomCurve3";
        this.points = points as List<Vector3> ?? (points != null ? new List<Vector3>(points) : new List<Vector3>());
        this.closed = closed;
        this.curveType = curveType;
        this.tension = tension;
    }

    private struct CubicPoly
    {
        double c0, c1, c2, c3;
        void init(double x0, double x1, double t0, double t1)
        {
            c0 = x0;
            c1 = t0;
            c2 = -3 * x0 + 3 * x1 - 2 * t0 - t1;
            c3 = 2 * x0 - 2 * x1 + t0 + t1;
        }
        public void initCatmullRom(double x0, double x1, double x2, double x3, double tension) => init(x1, x2, tension * (x2 - x0), tension * (x3 - x1));
        public void initNonuniformCatmullRom(double x0, double x1, double x2, double x3, double dt0, double dt1, double dt2)
        {
            double t1 = (x1 - x0) / dt0 - (x2 - x0) / (dt0 + dt1) + (x2 - x1) / dt1;
            double t2 = (x2 - x1) / dt1 - (x3 - x1) / (dt1 + dt2) + (x3 - x2) / dt2;
            t1 *= dt1;
            t2 *= dt1;
            init(x1, x2, t1, t2);
        }
        public double calc(double t)
        {
            double t2 = t * t, t3 = t2 * t;
            return c0 + c1 * t + c2 * t2 + c3 * t3;
        }
    }

    public override Vector3 getPoint(double t, Vector3? optionalTarget = null)
    {
        var point = optionalTarget ?? new Vector3();
        var pts = points;
        int l = pts.Count;
        double p = (l - (closed ? 0 : 1)) * t;
        int intPoint = (int)Math.Floor(p);
        double weight = p - intPoint;
        if (closed)
            intPoint += intPoint > 0 ? 0 : ((int)Math.Floor((double)Math.Abs(intPoint) / l) + 1) * l;
        else if (weight == 0 && intPoint == l - 1)
        {
            intPoint = l - 2;
            weight = 1;
        }
        Vector3 p0, p3;
        if (closed || intPoint > 0)
            p0 = pts[(intPoint - 1) % l];
        else
        {
            p0 = new Vector3().subVectors(pts[0], pts[1]).add(pts[0]);
        }
        var p1 = pts[intPoint % l];
        var p2 = pts[(intPoint + 1) % l];
        if (closed || intPoint + 2 < l)
            p3 = pts[(intPoint + 2) % l];
        else
        {
            p3 = new Vector3().subVectors(pts[l - 1], pts[l - 2]).add(pts[l - 1]);
        }
        CubicPoly px = default, py = default, pz = default;
        if (curveType == "centripetal" || curveType == "chordal")
        {
            double pow = curveType == "chordal" ? 0.5 : 0.25;
            double dt0 = Math.Pow(p0.distanceToSquared(p1), pow);
            double dt1 = Math.Pow(p1.distanceToSquared(p2), pow);
            double dt2 = Math.Pow(p2.distanceToSquared(p3), pow);
            if (dt1 < 1e-4)
                dt1 = 1.0;
            if (dt0 < 1e-4)
                dt0 = dt1;
            if (dt2 < 1e-4)
                dt2 = dt1;
            px.initNonuniformCatmullRom(p0.x, p1.x, p2.x, p3.x, dt0, dt1, dt2);
            py.initNonuniformCatmullRom(p0.y, p1.y, p2.y, p3.y, dt0, dt1, dt2);
            pz.initNonuniformCatmullRom(p0.z, p1.z, p2.z, p3.z, dt0, dt1, dt2);
        }
        else if (curveType == "catmullrom")
        {
            px.initCatmullRom(p0.x, p1.x, p2.x, p3.x, tension);
            py.initCatmullRom(p0.y, p1.y, p2.y, p3.y, tension);
            pz.initCatmullRom(p0.z, p1.z, p2.z, p3.z, tension);
        }
        point.set(px.calc(weight), py.calc(weight), pz.calc(weight));
        return point;
    }

    public override Curve<Vector3> copy(Curve<Vector3> source)
    {
        base.copy(source);
        if (source is CatmullRomCurve3 s)
        {
            points = new List<Vector3>();
            foreach (var pt in s.points)
                points.Add(pt.clone());
            closed = s.closed;
            curveType = s.curveType;
            tension = s.tension;
        }
        return this;
    }
}
