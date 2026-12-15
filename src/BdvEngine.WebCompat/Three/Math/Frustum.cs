namespace BdvEngine.Three;

/// <summary>three.js <c>Frustum</c>.</summary>
public class Frustum
{
    public readonly Plane[] planes;
    public Frustum() : this(new Plane(), new Plane(), new Plane(), new Plane(), new Plane(), new Plane()) { }
    public Frustum(Plane p0, Plane p1, Plane p2, Plane p3, Plane p4, Plane p5) => planes = new[] { p0, p1, p2, p3, p4, p5 };

    public Frustum set(Plane p0, Plane p1, Plane p2, Plane p3, Plane p4, Plane p5)
    {
        planes[0].copy(p0);
        planes[1].copy(p1);
        planes[2].copy(p2);
        planes[3].copy(p3);
        planes[4].copy(p4);
        planes[5].copy(p5);
        return this;
    }
    public Frustum copy(Frustum f)
    {
        for (int i = 0; i < 6; i++)
            planes[i].copy(f.planes[i]);
        return this;
    }
    public Frustum setFromProjectionMatrix(Matrix4 m, int coordinateSystem = THREE.WebGLCoordinateSystem, bool reversedDepth = false)
    {
        var me = m.elements;
        double me0 = me[0], me1 = me[1], me2 = me[2], me3 = me[3], me4 = me[4], me5 = me[5], me6 = me[6], me7 = me[7];
        double me8 = me[8], me9 = me[9], me10 = me[10], me11 = me[11], me12 = me[12], me13 = me[13], me14 = me[14], me15 = me[15];
        planes[0].setComponents(me3 - me0, me7 - me4, me11 - me8, me15 - me12).normalize();
        planes[1].setComponents(me3 + me0, me7 + me4, me11 + me8, me15 + me12).normalize();
        planes[2].setComponents(me3 + me1, me7 + me5, me11 + me9, me15 + me13).normalize();
        planes[3].setComponents(me3 - me1, me7 - me5, me11 - me9, me15 - me13).normalize();
        if (reversedDepth)
        {
            planes[4].setComponents(me2, me6, me10, me14).normalize();
            planes[5].setComponents(me3 - me2, me7 - me6, me11 - me10, me15 - me14).normalize();
        }
        else
        {
            planes[4].setComponents(me3 - me2, me7 - me6, me11 - me10, me15 - me14).normalize();
            if (coordinateSystem == THREE.WebGLCoordinateSystem)
                planes[5].setComponents(me3 + me2, me7 + me6, me11 + me10, me15 + me14).normalize();
            else
                planes[5].setComponents(me2, me6, me10, me14).normalize();
        }
        return this;
    }
    public bool intersectsObject(Object3D obj)
    {
        var bs = obj.ObjectBoundingSphere;
        if (bs != null)
            _sphere.copy(bs).applyMatrix4(obj.matrixWorld);
        else
        {
            var g = obj.GeometryOrNull;
            if (g == null)
                return true;
            if (g.boundingSphere == null)
                g.computeBoundingSphere();
            _sphere.copy(g.boundingSphere!).applyMatrix4(obj.matrixWorld);
        }
        return intersectsSphere(_sphere);
    }
    public bool intersectsSprite(Sprite sprite)
    {
        _sphere.center.set(0, 0, 0);
        double offset = _defaultSpriteCenter.distanceTo(sprite.center);
        _sphere.radius = 0.7071067811865476 + offset;
        _sphere.applyMatrix4(sprite.matrixWorld);
        return intersectsSphere(_sphere);
    }
    public bool intersectsSphere(Sphere s)
    {
        double neg = -s.radius;
        for (int i = 0; i < 6; i++)
        if (planes[i].distanceToPoint(s.center) < neg)
            return false;
        return true;
    }
    public bool intersectsBox(Box3 box)
    {
        for (int i = 0; i < 6; i++)
        {
            var p = planes[i];
            _vector.x = p.normal.x > 0 ? box.max.x : box.min.x;
            _vector.y = p.normal.y > 0 ? box.max.y : box.min.y;
            _vector.z = p.normal.z > 0 ? box.max.z : box.min.z;
            if (p.distanceToPoint(_vector) < 0)
                return false;
        }
        return true;
    }
    public bool containsPoint(Vector3 p)
    {
        for (int i = 0; i < 6; i++)
        if (planes[i].distanceToPoint(p) < 0)
            return false;
        return true;
    }
    public virtual Frustum clone() => new Frustum().copy(this);

    private static readonly Sphere _sphere = new();
    private static readonly Vector2 _defaultSpriteCenter = new(0.5, 0.5);
    private static readonly Vector3 _vector = new();
}

/// <summary>three.js <c>Box2</c>.</summary>
public class Box2
{
    public Vector2 min, max;
    public Box2() : this(new Vector2(double.PositiveInfinity, double.PositiveInfinity), new Vector2(double.NegativeInfinity, double.NegativeInfinity)) { }
    public Box2(Vector2 min, Vector2 max)
    {
        this.min = min;
        this.max = max;
    }
    public Box2 set(Vector2 a, Vector2 b)
    {
        min.copy(a);
        max.copy(b);
        return this;
    }
    public Box2 setFromPoints(IList<Vector2> pts)
    {
        makeEmpty();
        foreach (var p in pts)
            expandByPoint(p);
        return this;
    }
    public Box2 setFromCenterAndSize(Vector2 center, Vector2 size)
    {
        var h = _v.copy(size).multiplyScalar(0.5);
        min.copy(center).sub(h);
        max.copy(center).add(h);
        return this;
    }
    public virtual Box2 clone() => new Box2().copy(this);
    public Box2 copy(Box2 b)
    {
        min.copy(b.min);
        max.copy(b.max);
        return this;
    }
    public Box2 makeEmpty()
    {
        min.x = min.y = double.PositiveInfinity;
        max.x = max.y = double.NegativeInfinity;
        return this;
    }
    public bool isEmpty() => max.x < min.x || max.y < min.y;
    public Vector2 getCenter(Vector2 t) => isEmpty() ? t.set(0, 0) : t.addVectors(min, max).multiplyScalar(0.5);
    public Vector2 getSize(Vector2 t) => isEmpty() ? t.set(0, 0) : t.subVectors(max, min);
    public Box2 expandByPoint(Vector2 p)
    {
        min.min(p);
        max.max(p);
        return this;
    }
    public Box2 expandByVector(Vector2 v)
    {
        min.sub(v);
        max.add(v);
        return this;
    }
    public Box2 expandByScalar(double s)
    {
        min.addScalar(-s);
        max.addScalar(s);
        return this;
    }
    public bool containsPoint(Vector2 p) => p.x >= min.x && p.x <= max.x && p.y >= min.y && p.y <= max.y;
    public bool containsBox(Box2 b) => min.x <= b.min.x && b.max.x <= max.x && min.y <= b.min.y && b.max.y <= max.y;
    public Vector2 getParameter(Vector2 p, Vector2 t) => t.set((p.x - min.x) / (max.x - min.x), (p.y - min.y) / (max.y - min.y));
    public bool intersectsBox(Box2 b) => b.max.x >= min.x && b.min.x <= max.x && b.max.y >= min.y && b.min.y <= max.y;
    public Vector2 clampPoint(Vector2 p, Vector2 t) => t.copy(p).clamp(min, max);
    public double distanceToPoint(Vector2 p) => clampPoint(p, _v).distanceTo(p);
    public Box2 intersect(Box2 b)
    {
        min.max(b.min);
        max.min(b.max);
        if (isEmpty())
            makeEmpty();
        return this;
    }
    public Box2 union(Box2 b)
    {
        min.min(b.min);
        max.max(b.max);
        return this;
    }
    public Box2 translate(Vector2 o)
    {
        min.add(o);
        max.add(o);
        return this;
    }
    public bool equals(Box2 b) => b.min.equals(min) && b.max.equals(max);
    private static readonly Vector2 _v = new();
}
