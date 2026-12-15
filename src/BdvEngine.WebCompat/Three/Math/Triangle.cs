namespace BdvEngine.Three;

/// <summary>three.js <c>Triangle</c>.</summary>
public class Triangle
{
    public Vector3 a, b, c;
    public Triangle() : this(new Vector3(), new Vector3(), new Vector3()) { }
    public Triangle(Vector3 a, Vector3 b, Vector3 c)
    {
        this.a = a;
        this.b = b;
        this.c = c;
    }

    public static Vector3 getNormal(Vector3 a, Vector3 b, Vector3 c, Vector3 target)
    {
        target.subVectors(c, b);
        _v0.subVectors(a, b);
        target.cross(_v0);
        double l = target.lengthSq();
        return l > 0 ? target.multiplyScalar(1 / System.Math.Sqrt(l)) : target.set(0, 0, 0);
    }
    public static Vector3? getBarycoord(Vector3 point, Vector3 a, Vector3 b, Vector3 c, Vector3 target)
    {
        _v0.subVectors(c, a);
        _v1.subVectors(b, a);
        _v2.subVectors(point, a);
        double d00 = _v0.dot(_v0), d01 = _v0.dot(_v1), d02 = _v0.dot(_v2), d11 = _v1.dot(_v1), d12 = _v1.dot(_v2);
        double denom = d00 * d11 - d01 * d01;
        if (denom == 0)
        {
            target.set(0, 0, 0);
            return null;
        }
        double inv = 1 / denom, u = (d11 * d02 - d01 * d12) * inv, v = (d00 * d12 - d01 * d02) * inv;
        return target.set(1 - u - v, v, u);
    }
    public static bool containsPoint(Vector3 point, Vector3 a, Vector3 b, Vector3 c)
    {
        if (getBarycoord(point, a, b, c, _v3) == null)
            return false;
        return _v3.x >= 0 && _v3.y >= 0 && _v3.x + _v3.y <= 1;
    }
    public static Vector2? getInterpolation(Vector3 point, Vector3 p1, Vector3 p2, Vector3 p3, Vector2 v1, Vector2 v2, Vector2 v3, Vector2 target)
    {
        if (getBarycoord(point, p1, p2, p3, _v3) == null)
        {
            target.x = 0;
            target.y = 0;
            return null;
        }
        target.setScalar(0);
        target.addScaledVector(v1, _v3.x);
        target.addScaledVector(v2, _v3.y);
        target.addScaledVector(v3, _v3.z);
        return target;
    }
    public static Vector3? getInterpolation(Vector3 point, Vector3 p1, Vector3 p2, Vector3 p3, Vector3 v1, Vector3 v2, Vector3 v3, Vector3 target)
    {
        if (getBarycoord(point, p1, p2, p3, _v3) == null)
        {
            target.set(0, 0, 0);
            return null;
        }
        target.setScalar(0);
        target.addScaledVector(v1, _v3.x);
        target.addScaledVector(v2, _v3.y);
        target.addScaledVector(v3, _v3.z);
        return target;
    }
    public static Vector2 getInterpolatedAttribute(BufferAttribute attr, int i1, int i2, int i3, Vector3 bary, Vector2 target)
    {
        _v40.setScalar(0);
        _v41.setScalar(0);
        _v42.setScalar(0);
        Read(attr, i1, _v40);
        Read(attr, i2, _v41);
        Read(attr, i3, _v42);
        target.x = _v40.x * bary.x + _v41.x * bary.y + _v42.x * bary.z;
        target.y = _v40.y * bary.x + _v41.y * bary.y + _v42.y * bary.z;
        return target;
    }
    public static Vector3 getInterpolatedAttribute(BufferAttribute attr, int i1, int i2, int i3, Vector3 bary, Vector3 target)
    {
        _v40.setScalar(0);
        _v41.setScalar(0);
        _v42.setScalar(0);
        Read(attr, i1, _v40);
        Read(attr, i2, _v41);
        Read(attr, i3, _v42);
        target.x = _v40.x * bary.x + _v41.x * bary.y + _v42.x * bary.z;
        target.y = _v40.y * bary.x + _v41.y * bary.y + _v42.y * bary.z;
        target.z = _v40.z * bary.x + _v41.z * bary.y + _v42.z * bary.z;
        return target;
    }
    // components past itemSize stay 0 (JS reads past the item there; only the used components matter)
    private static void Read(BufferAttribute attr, int i, Vector4 v)
    {
        int n = attr.itemSize;
        v.x = attr.getX(i);
        if (n > 1)
            v.y = attr.getY(i);
        if (n > 2)
            v.z = attr.getZ(i);
        if (n > 3)
            v.w = attr.getW(i);
    }
    public static bool isFrontFacing(Vector3 a, Vector3 b, Vector3 c, Vector3 direction)
    {
        _v0.subVectors(c, b);
        _v1.subVectors(a, b);
        return _v0.cross(_v1).dot(direction) < 0;
    }
    public Triangle set(Vector3 a, Vector3 b, Vector3 c)
    {
        this.a.copy(a);
        this.b.copy(b);
        this.c.copy(c);
        return this;
    }
    public Triangle setFromPointsAndIndices(IList<Vector3> pts, int i0, int i1, int i2)
    {
        a.copy(pts[i0]);
        b.copy(pts[i1]);
        c.copy(pts[i2]);
        return this;
    }
    public Triangle setFromAttributeAndIndices(BufferAttribute attr, int i0, int i1, int i2)
    {
        a.fromBufferAttribute(attr, i0);
        b.fromBufferAttribute(attr, i1);
        c.fromBufferAttribute(attr, i2);
        return this;
    }
    public virtual Triangle clone() => new Triangle().copy(this);
    public Triangle copy(Triangle t)
    {
        a.copy(t.a);
        b.copy(t.b);
        c.copy(t.c);
        return this;
    }
    public double getArea()
    {
        _v0.subVectors(c, b);
        _v1.subVectors(a, b);
        return _v0.cross(_v1).length() * 0.5;
    }
    public Vector3 getMidpoint(Vector3 target) => target.addVectors(a, b).add(c).multiplyScalar(1.0 / 3);
    public Vector3 getNormal(Vector3 target) => getNormal(a, b, c, target);
    public Plane getPlane(Plane target) => target.setFromCoplanarPoints(a, b, c);
    public Vector3? getBarycoord(Vector3 point, Vector3 target) => getBarycoord(point, a, b, c, target);
    public bool containsPoint(Vector3 point) => containsPoint(point, a, b, c);
    public bool isFrontFacing(Vector3 direction) => isFrontFacing(a, b, c, direction);
    public bool intersectsBox(Box3 box) => box.intersectsTriangle(this);
    public Vector3 closestPointToPoint(Vector3 p, Vector3 target)
    {
        double v, w;
        _vab.subVectors(b, a);
        _vac.subVectors(c, a);
        _vap.subVectors(p, a);
        double d1 = _vab.dot(_vap), d2 = _vac.dot(_vap);
        if (d1 <= 0 && d2 <= 0)
            return target.copy(a);
        _vbp.subVectors(p, b);
        double d3 = _vab.dot(_vbp), d4 = _vac.dot(_vbp);
        if (d3 >= 0 && d4 <= d3)
            return target.copy(b);
        double vc = d1 * d4 - d3 * d2;
        if (vc <= 0 && d1 >= 0 && d3 <= 0)
        {
            v = d1 / (d1 - d3);
            return target.copy(a).addScaledVector(_vab, v);
        }
        _vcp.subVectors(p, c);
        double d5 = _vab.dot(_vcp), d6 = _vac.dot(_vcp);
        if (d6 >= 0 && d5 <= d6)
            return target.copy(c);
        double vb = d5 * d2 - d1 * d6;
        if (vb <= 0 && d2 >= 0 && d6 <= 0)
        {
            w = d2 / (d2 - d6);
            return target.copy(a).addScaledVector(_vac, w);
        }
        double va = d3 * d6 - d5 * d4;
        if (va <= 0 && d4 - d3 >= 0 && d5 - d6 >= 0)
        {
            _vbc.subVectors(c, b);
            w = (d4 - d3) / ((d4 - d3) + (d5 - d6));
            return target.copy(b).addScaledVector(_vbc, w);
        }
        double denom = 1 / (va + vb + vc);
        v = vb * denom;
        w = vc * denom;
        return target.copy(a).addScaledVector(_vab, v).addScaledVector(_vac, w);
    }
    public bool equals(Triangle t) => t.a.equals(a) && t.b.equals(b) && t.c.equals(c);

    private static readonly Vector3 _v0 = new(), _v1 = new(), _v2 = new(), _v3 = new(), _vab = new(), _vac = new(), _vbc = new(), _vap = new(), _vbp = new(), _vcp = new();
    private static readonly Vector4 _v40 = new(), _v41 = new(), _v42 = new();
}

/// <summary>three.js <c>Line3</c> (segment).</summary>
public class Line3
{
    public Vector3 start, end;
    public Line3() : this(new Vector3(), new Vector3()) { }
    public Line3(Vector3 start, Vector3 end)
    {
        this.start = start;
        this.end = end;
    }
    public Line3 set(Vector3 s, Vector3 e)
    {
        start.copy(s);
        end.copy(e);
        return this;
    }
    public Line3 copy(Line3 l)
    {
        start.copy(l.start);
        end.copy(l.end);
        return this;
    }
    public Vector3 getCenter(Vector3 target) => target.addVectors(start, end).multiplyScalar(0.5);
    public Vector3 delta(Vector3 target) => target.subVectors(end, start);
    public double distanceSq() => start.distanceToSquared(end);
    public double distance() => start.distanceTo(end);
    public Vector3 at(double t, Vector3 target) => delta(target).multiplyScalar(t).add(start);
    public double closestPointToPointParameter(Vector3 point, bool clampToLine)
    {
        _startP.subVectors(point, start);
        _startEnd.subVectors(end, start);
        double se2 = _startEnd.dot(_startEnd);
        if (se2 == 0)
            return 0;
        double t = _startEnd.dot(_startP) / se2;
        return clampToLine ? MathUtils.clamp(t, 0, 1) : t;
    }
    public Vector3 closestPointToPoint(Vector3 point, bool clampToLine, Vector3 target) => delta(target).multiplyScalar(closestPointToPointParameter(point, clampToLine)).add(start);
    public double distanceSqToLine3(Line3 line, Vector3? c1 = null, Vector3? c2 = null)
    {
        c1 ??= _c1;
        c2 ??= _c2;
        const double EPSILON = 1e-8 * 1e-8;
        double s, t;
        Vector3 p1 = start, p2 = line.start, q1 = end, q2 = line.end;
        _d1.subVectors(q1, p1);
        _d2.subVectors(q2, p2);
        _r.subVectors(p1, p2);
        double a = _d1.dot(_d1), e = _d2.dot(_d2), f = _d2.dot(_r);
        if (a <= EPSILON && e <= EPSILON)
        {
            c1.copy(p1);
            c2.copy(p2);
            c1.sub(c2);
            return c1.dot(c1);
        }
        if (a <= EPSILON)
        {
            s = 0;
            t = MathUtils.clamp(f / e, 0, 1);
        }
        else
        {
            double c = _d1.dot(_r);
            if (e <= EPSILON)
            {
                t = 0;
                s = MathUtils.clamp(-c / a, 0, 1);
            }
            else
            {
                double b = _d1.dot(_d2), denom = a * e - b * b;
                s = denom != 0 ? MathUtils.clamp((b * f - c * e) / denom, 0, 1) : 0;
                t = (b * s + f) / e;
                if (t < 0)
                {
                    t = 0;
                    s = MathUtils.clamp(-c / a, 0, 1);
                }
                else if (t > 1)
                {
                    t = 1;
                    s = MathUtils.clamp((b - c) / a, 0, 1);
                }
            }
        }
        c1.copy(p1).addScaledVector(_d1, s);
        c2.copy(p2).addScaledVector(_d2, t);
        return c1.distanceToSquared(c2);
    }
    public Line3 applyMatrix4(Matrix4 m)
    {
        start.applyMatrix4(m);
        end.applyMatrix4(m);
        return this;
    }
    public bool equals(Line3 l) => l.start.equals(start) && l.end.equals(end);
    public virtual Line3 clone() => new Line3().copy(this);

    private static readonly Vector3 _startP = new(), _startEnd = new(), _d1 = new(), _d2 = new(), _r = new(), _c1 = new(), _c2 = new();
}
