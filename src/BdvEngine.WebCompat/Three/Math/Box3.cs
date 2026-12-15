namespace BdvEngine.Three;

/// <summary>three.js <c>Box3</c> (axis-aligned bounding box).</summary>
public class Box3
{
    public Vector3 min, max;
    public bool isBox3 => true;

    public Box3() : this(new Vector3(double.PositiveInfinity, double.PositiveInfinity, double.PositiveInfinity), new Vector3(double.NegativeInfinity, double.NegativeInfinity, double.NegativeInfinity)) { }
    public Box3(Vector3 min, Vector3 max)
    {
        this.min = min;
        this.max = max;
    }

    public Box3 set(Vector3 min, Vector3 max)
    {
        this.min.copy(min);
        this.max.copy(max);
        return this;
    }
    public Box3 setFromArray(IList<double> array)
    {
        makeEmpty();
        for (int i = 0; i < array.Count; i += 3)
            expandByPoint(_vector.fromArray(array, i));
        return this;
    }
    public Box3 setFromBufferAttribute(BufferAttribute attribute)
    {
        makeEmpty();
        for (int i = 0, il = attribute.count; i < il; i++)
            expandByPoint(_vector.fromBufferAttribute(attribute, i));
        return this;
    }
    public Box3 setFromPoints(IList<Vector3> points)
    {
        makeEmpty();
        for (int i = 0; i < points.Count; i++)
            expandByPoint(points[i]);
        return this;
    }
    public Box3 setFromCenterAndSize(Vector3 center, Vector3 size)
    {
        var half = _vector.copy(size).multiplyScalar(0.5);
        min.copy(center).sub(half);
        max.copy(center).add(half);
        return this;
    }
    public Box3 setFromObject(Object3D obj, bool precise = false)
    {
        makeEmpty();
        return expandByObject(obj, precise);
    }
    public virtual Box3 clone() => new Box3().copy(this);
    public Box3 copy(Box3 box)
    {
        min.copy(box.min);
        max.copy(box.max);
        return this;
    }
    public Box3 makeEmpty()
    {
        min.x = min.y = min.z = double.PositiveInfinity;
        max.x = max.y = max.z = double.NegativeInfinity;
        return this;
    }
    public bool isEmpty() => max.x < min.x || max.y < min.y || max.z < min.z;
    public Vector3 getCenter(Vector3 target) => isEmpty() ? target.set(0, 0, 0) : target.addVectors(min, max).multiplyScalar(0.5);
    public Vector3 getSize(Vector3 target) => isEmpty() ? target.set(0, 0, 0) : target.subVectors(max, min);
    public Box3 expandByPoint(Vector3 p)
    {
        min.min(p);
        max.max(p);
        return this;
    }
    public Box3 expandByVector(Vector3 v)
    {
        min.sub(v);
        max.add(v);
        return this;
    }
    public Box3 expandByScalar(double s)
    {
        min.addScalar(-s);
        max.addScalar(s);
        return this;
    }
    public Box3 expandByObject(Object3D obj, bool precise = false)
    {
        obj.updateWorldMatrix(false, false);
        var geometry = obj.GeometryOrNull;
        if (geometry != null)
        {
            var pos = geometry.getAttribute("position");
            if (precise && pos != null && obj is not InstancedMesh)
            {
                for (int i = 0, l = pos.count; i < l; i++)
                {
                    if (obj is Mesh mesh)
                        mesh.getVertexPosition(i, _vector);
                    else
                        _vector.fromBufferAttribute(pos, i);
                    _vector.applyMatrix4(obj.matrixWorld);
                    expandByPoint(_vector);
                }
            }
            else
            {
                var ob = obj.ObjectBoundingBox;
                if (ob != null)
                    _box.copy(ob);
                else
                {
                    if (geometry.boundingBox == null)
                        geometry.computeBoundingBox();
                    _box.copy(geometry.boundingBox!);
                }
                _box.applyMatrix4(obj.matrixWorld);
                union(_box);
            }
        }
        var children = obj.children;
        for (int i = 0; i < children.Count; i++)
            expandByObject(children[i], precise);
        return this;
    }
    public bool containsPoint(Vector3 p) => p.x >= min.x && p.x <= max.x && p.y >= min.y && p.y <= max.y && p.z >= min.z && p.z <= max.z;
    public bool containsBox(Box3 b) => min.x <= b.min.x && b.max.x <= max.x && min.y <= b.min.y && b.max.y <= max.y && min.z <= b.min.z && b.max.z <= max.z;
    public Vector3 getParameter(Vector3 p, Vector3 target) =>
        target.set((p.x - min.x) / (max.x - min.x), (p.y - min.y) / (max.y - min.y), (p.z - min.z) / (max.z - min.z));
    public bool intersectsBox(Box3 b) => b.max.x >= min.x && b.min.x <= max.x && b.max.y >= min.y && b.min.y <= max.y && b.max.z >= min.z && b.min.z <= max.z;
    public bool intersectsSphere(Sphere s)
    {
        clampPoint(s.center, _vector);
        return _vector.distanceToSquared(s.center) <= s.radius * s.radius;
    }
    public bool intersectsPlane(Plane plane)
    {
        double mn, mx;
        if (plane.normal.x > 0)
        {
            mn = plane.normal.x * min.x;
            mx = plane.normal.x * max.x;
        }
        else
        {
            mn = plane.normal.x * max.x;
            mx = plane.normal.x * min.x;
        }
        if (plane.normal.y > 0)
        {
            mn += plane.normal.y * min.y;
            mx += plane.normal.y * max.y;
        }
        else
        {
            mn += plane.normal.y * max.y;
            mx += plane.normal.y * min.y;
        }
        if (plane.normal.z > 0)
        {
            mn += plane.normal.z * min.z;
            mx += plane.normal.z * max.z;
        }
        else
        {
            mn += plane.normal.z * max.z;
            mx += plane.normal.z * min.z;
        }
        return mn <= -plane.constant && mx >= -plane.constant;
    }
    public bool intersectsTriangle(Triangle triangle)
    {
        if (isEmpty())
            return false;
        getCenter(_center);
        _extents.subVectors(max, _center);
        _v0.subVectors(triangle.a, _center);
        _v1.subVectors(triangle.b, _center);
        _v2.subVectors(triangle.c, _center);
        _f0.subVectors(_v1, _v0);
        _f1.subVectors(_v2, _v1);
        _f2.subVectors(_v0, _v2);
        double[] axes = { 0, -_f0.z, _f0.y, 0, -_f1.z, _f1.y, 0, -_f2.z, _f2.y, _f0.z, 0, -_f0.x, _f1.z, 0, -_f1.x, _f2.z, 0, -_f2.x, -_f0.y, _f0.x, 0, -_f1.y, _f1.x, 0, -_f2.y, _f2.x, 0 };
        if (!SatForAxes(axes, _v0, _v1, _v2, _extents))
            return false;
        if (!SatForAxes(new double[] { 1, 0, 0, 0, 1, 0, 0, 0, 1 }, _v0, _v1, _v2, _extents))
            return false;
        _triangleNormal.crossVectors(_f0, _f1);
        return SatForAxes(new[] { _triangleNormal.x, _triangleNormal.y, _triangleNormal.z }, _v0, _v1, _v2, _extents);
    }
    private static bool SatForAxes(double[] axes, Vector3 v0, Vector3 v1, Vector3 v2, Vector3 extents)
    {
        for (int i = 0, j = axes.Length - 3; i <= j; i += 3)
        {
            _testAxis.fromArray(axes, i);
            double r = extents.x * System.Math.Abs(_testAxis.x) + extents.y * System.Math.Abs(_testAxis.y) + extents.z * System.Math.Abs(_testAxis.z);
            double p0 = v0.dot(_testAxis), p1 = v1.dot(_testAxis), p2 = v2.dot(_testAxis);
            if (System.Math.Max(-JsMath.max(p0, p1, p2), JsMath.min(p0, p1, p2)) > r)
                return false;
        }
        return true;
    }
    public Vector3 clampPoint(Vector3 p, Vector3 target) => target.copy(p).clamp(min, max);
    public double distanceToPoint(Vector3 p) => clampPoint(p, _vector).distanceTo(p);
    public Sphere getBoundingSphere(Sphere target)
    {
        if (isEmpty())
            target.makeEmpty();
        else
        {
            getCenter(target.center);
            target.radius = getSize(_vector).length() * 0.5;
        }
        return target;
    }
    public Box3 intersect(Box3 b)
    {
        min.max(b.min);
        max.min(b.max);
        if (isEmpty())
            makeEmpty();
        return this;
    }
    public Box3 union(Box3 b)
    {
        min.min(b.min);
        max.max(b.max);
        return this;
    }
    public Box3 applyMatrix4(Matrix4 m)
    {
        if (isEmpty())
            return this;
        _points[0].set(min.x, min.y, min.z).applyMatrix4(m);
        _points[1].set(min.x, min.y, max.z).applyMatrix4(m);
        _points[2].set(min.x, max.y, min.z).applyMatrix4(m);
        _points[3].set(min.x, max.y, max.z).applyMatrix4(m);
        _points[4].set(max.x, min.y, min.z).applyMatrix4(m);
        _points[5].set(max.x, min.y, max.z).applyMatrix4(m);
        _points[6].set(max.x, max.y, min.z).applyMatrix4(m);
        _points[7].set(max.x, max.y, max.z).applyMatrix4(m);
        return setFromPoints(_points);
    }
    public Box3 translate(Vector3 offset)
    {
        min.add(offset);
        max.add(offset);
        return this;
    }
    public bool equals(Box3 b) => b.min.equals(min) && b.max.equals(max);
    public override string ToString() => $"Box3({min}, {max})";

    private static readonly Vector3[] _points = { new(), new(), new(), new(), new(), new(), new(), new() };
    private static readonly Vector3 _vector = new(), _v0 = new(), _v1 = new(), _v2 = new(), _f0 = new(), _f1 = new(), _f2 = new(), _center = new(), _extents = new(), _triangleNormal = new(), _testAxis = new();
    private static readonly Box3 _box = new();
}

/// <summary>three.js <c>Sphere</c>.</summary>
public class Sphere
{
    public Vector3 center;
    public double radius;
    public bool isSphere => true;

    public Sphere() : this(new Vector3(), -1) { }
    public Sphere(Vector3 center, double radius = -1)
    {
        this.center = center;
        this.radius = radius;
    }

    public Sphere set(Vector3 center, double radius)
    {
        this.center.copy(center);
        this.radius = radius;
        return this;
    }
    public Sphere setFromPoints(IList<Vector3> points, Vector3? optionalCenter = null)
    {
        if (optionalCenter != null)
            center.copy(optionalCenter);
        else
            _box.setFromPoints(points).getCenter(center);
        double maxSq = 0;
        for (int i = 0; i < points.Count; i++)
            maxSq = System.Math.Max(maxSq, center.distanceToSquared(points[i]));
        radius = System.Math.Sqrt(maxSq);
        return this;
    }
    public Sphere copy(Sphere s)
    {
        center.copy(s.center);
        radius = s.radius;
        return this;
    }
    public bool isEmpty() => radius < 0;
    public Sphere makeEmpty()
    {
        center.set(0, 0, 0);
        radius = -1;
        return this;
    }
    public bool containsPoint(Vector3 p) => p.distanceToSquared(center) <= radius * radius;
    public double distanceToPoint(Vector3 p) => p.distanceTo(center) - radius;
    public bool intersectsSphere(Sphere s)
    {
        double rs = radius + s.radius;
        return s.center.distanceToSquared(center) <= rs * rs;
    }
    public bool intersectsBox(Box3 b) => b.intersectsSphere(this);
    public bool intersectsPlane(Plane p) => System.Math.Abs(p.distanceToPoint(center)) <= radius;
    public Vector3 clampPoint(Vector3 p, Vector3 target)
    {
        double d = center.distanceToSquared(p);
        target.copy(p);
        if (d > radius * radius)
        {
            target.sub(center).normalize();
            target.multiplyScalar(radius).add(center);
        }
        return target;
    }
    public Box3 getBoundingBox(Box3 target)
    {
        if (isEmpty())
        {
            target.makeEmpty();
            return target;
        }
        target.set(center, center);
        target.expandByScalar(radius);
        return target;
    }
    public Sphere applyMatrix4(Matrix4 m)
    {
        center.applyMatrix4(m);
        radius *= m.getMaxScaleOnAxis();
        return this;
    }
    public Sphere translate(Vector3 offset)
    {
        center.add(offset);
        return this;
    }
    public Sphere expandByPoint(Vector3 p)
    {
        if (isEmpty())
        {
            center.copy(p);
            radius = 0;
            return this;
        }
        _v1.subVectors(p, center);
        double lsq = _v1.lengthSq();
        if (lsq > radius * radius)
        {
            double l = System.Math.Sqrt(lsq), delta = (l - radius) * 0.5;
            center.addScaledVector(_v1, delta / l);
            radius += delta;
        }
        return this;
    }
    public Sphere union(Sphere s)
    {
        if (s.isEmpty())
            return this;
        if (isEmpty())
        {
            copy(s);
            return this;
        }
        if (center.equals(s.center))
            radius = System.Math.Max(radius, s.radius);
        else
        {
            _v2.subVectors(s.center, center).setLength(s.radius);
            expandByPoint(_v1.copy(s.center).add(_v2));
            expandByPoint(_v1.copy(s.center).sub(_v2));
        }
        return this;
    }
    public bool equals(Sphere s) => s.center.equals(center) && s.radius == radius;
    public virtual Sphere clone() => new Sphere().copy(this);
    public override string ToString() => $"Sphere({center}, {JsMath.NumberToString(radius)})";

    private static readonly Box3 _box = new();
    private static readonly Vector3 _v1 = new(), _v2 = new();
}

/// <summary>three.js <c>Plane</c> (normal · p + constant = 0).</summary>
public class Plane
{
    public Vector3 normal;
    public double constant;
    public bool isPlane => true;

    public Plane() : this(new Vector3(1, 0, 0), 0) { }
    public Plane(Vector3 normal, double constant = 0)
    {
        this.normal = normal;
        this.constant = constant;
    }

    public Plane set(Vector3 normal, double constant)
    {
        this.normal.copy(normal);
        this.constant = constant;
        return this;
    }
    public Plane setComponents(double x, double y, double z, double w)
    {
        normal.set(x, y, z);
        constant = w;
        return this;
    }
    public Plane setFromNormalAndCoplanarPoint(Vector3 n, Vector3 p)
    {
        normal.copy(n);
        constant = -p.dot(normal);
        return this;
    }
    public Plane setFromCoplanarPoints(Vector3 a, Vector3 b, Vector3 c)
    {
        var n = _vector1.subVectors(c, b).cross(_vector2.subVectors(a, b)).normalize();
        return setFromNormalAndCoplanarPoint(n, a);
    }
    public Plane copy(Plane p)
    {
        normal.copy(p.normal);
        constant = p.constant;
        return this;
    }
    public Plane normalize()
    {
        double inv = 1.0 / normal.length();
        normal.multiplyScalar(inv);
        constant *= inv;
        return this;
    }
    public Plane negate()
    {
        constant *= -1;
        normal.negate();
        return this;
    }
    public double distanceToPoint(Vector3 p) => normal.dot(p) + constant;
    public double distanceToSphere(Sphere s) => distanceToPoint(s.center) - s.radius;
    public Vector3 projectPoint(Vector3 p, Vector3 target) => target.copy(p).addScaledVector(normal, -distanceToPoint(p));
    public Vector3? intersectLine(Line3 line, Vector3 target, bool clampToLine = true)
    {
        var dir = line.delta(_vector1);
        double den = normal.dot(dir);
        if (den == 0)
            return distanceToPoint(line.start) == 0 ? target.copy(line.start) : null;
        double t = -(line.start.dot(normal) + constant) / den;
        if (clampToLine && (t < 0 || t > 1))
            return null;
        return target.copy(line.start).addScaledVector(dir, t);
    }
    public bool intersectsLine(Line3 line)
    {
        double a = distanceToPoint(line.start), b = distanceToPoint(line.end);
        return (a < 0 && b > 0) || (b < 0 && a > 0);
    }
    public bool intersectsBox(Box3 b) => b.intersectsPlane(this);
    public bool intersectsSphere(Sphere s) => s.intersectsPlane(this);
    public Vector3 coplanarPoint(Vector3 target) => target.copy(normal).multiplyScalar(-constant);
    public Plane applyMatrix4(Matrix4 m, Matrix3? optionalNormalMatrix = null)
    {
        var nm = optionalNormalMatrix ?? _normalMatrix.getNormalMatrix(m);
        var refPoint = coplanarPoint(_vector1).applyMatrix4(m);
        var n = normal.applyMatrix3(nm).normalize();
        constant = -refPoint.dot(n);
        return this;
    }
    public Plane translate(Vector3 offset)
    {
        constant -= offset.dot(normal);
        return this;
    }
    public bool equals(Plane p) => p.normal.equals(normal) && p.constant == constant;
    public virtual Plane clone() => new Plane().copy(this);

    private static readonly Vector3 _vector1 = new(), _vector2 = new();
    private static readonly Matrix3 _normalMatrix = new();
}

/// <summary>three.js <c>Spherical</c> (radius, phi from +Y, theta around Y from +Z).</summary>
public class Spherical
{
    public double radius, phi, theta;
    public Spherical(double radius = 1, double phi = 0, double theta = 0)
    {
        this.radius = radius;
        this.phi = phi;
        this.theta = theta;
    }
    public Spherical set(double radius, double phi, double theta)
    {
        this.radius = radius;
        this.phi = phi;
        this.theta = theta;
        return this;
    }
    public Spherical copy(Spherical o)
    {
        radius = o.radius;
        phi = o.phi;
        theta = o.theta;
        return this;
    }
    public Spherical makeSafe()
    {
        const double EPS = 0.000001;
        phi = MathUtils.clamp(phi, EPS, System.Math.PI - EPS);
        return this;
    }
    public Spherical setFromVector3(Vector3 v) => setFromCartesianCoords(v.x, v.y, v.z);
    public Spherical setFromCartesianCoords(double x, double y, double z)
    {
        radius = System.Math.Sqrt(x * x + y * y + z * z);
        if (radius == 0)
        {
            theta = 0;
            phi = 0;
        }
        else
        {
            theta = System.Math.Atan2(x, z);
            phi = System.Math.Acos(MathUtils.clamp(y / radius, -1, 1));
        }
        return this;
    }
    public virtual Spherical clone() => new Spherical().copy(this);
}

/// <summary>three.js <c>Cylindrical</c>.</summary>
public class Cylindrical
{
    public double radius, theta, y;
    public Cylindrical(double radius = 1, double theta = 0, double y = 0)
    {
        this.radius = radius;
        this.theta = theta;
        this.y = y;
    }
    public Cylindrical set(double radius, double theta, double y)
    {
        this.radius = radius;
        this.theta = theta;
        this.y = y;
        return this;
    }
    public Cylindrical copy(Cylindrical o)
    {
        radius = o.radius;
        theta = o.theta;
        y = o.y;
        return this;
    }
    public Cylindrical setFromVector3(Vector3 v) => setFromCartesianCoords(v.x, v.y, v.z);
    public Cylindrical setFromCartesianCoords(double x, double y, double z)
    {
        radius = System.Math.Sqrt(x * x + z * z);
        theta = System.Math.Atan2(x, z);
        this.y = y;
        return this;
    }
    public virtual Cylindrical clone() => new Cylindrical().copy(this);
}
