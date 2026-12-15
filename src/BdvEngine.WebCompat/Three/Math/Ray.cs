namespace BdvEngine.Three;

/// <summary>three.js <c>Ray</c> (r186: watertight ray–triangle test).</summary>
public class Ray
{
    public Vector3 origin, direction;

    public Ray() : this(new Vector3(), new Vector3(0, 0, -1)) { }
    public Ray(Vector3 origin, Vector3 direction)
    {
        this.origin = origin;
        this.direction = direction;
    }

    public Ray set(Vector3 origin, Vector3 direction)
    {
        this.origin.copy(origin);
        this.direction.copy(direction);
        return this;
    }
    public Ray copy(Ray r)
    {
        origin.copy(r.origin);
        direction.copy(r.direction);
        return this;
    }
    public Vector3 at(double t, Vector3 target) => target.copy(origin).addScaledVector(direction, t);
    public Ray lookAt(Vector3 v)
    {
        direction.copy(v).sub(origin).normalize();
        return this;
    }
    public Ray recast(double t)
    {
        origin.copy(at(t, _vector));
        return this;
    }
    public Vector3 closestPointToPoint(Vector3 point, Vector3 target)
    {
        target.subVectors(point, origin);
        double d = target.dot(direction);
        if (d < 0)
            return target.copy(origin);
        return target.copy(origin).addScaledVector(direction, d);
    }
    public double distanceToPoint(Vector3 p) => System.Math.Sqrt(distanceSqToPoint(p));
    public double distanceSqToPoint(Vector3 p)
    {
        double d = _vector.subVectors(p, origin).dot(direction);
        if (d < 0)
            return origin.distanceToSquared(p);
        _vector.copy(origin).addScaledVector(direction, d);
        return _vector.distanceToSquared(p);
    }
    public double distanceSqToSegment(Vector3 v0, Vector3 v1, Vector3? optionalPointOnRay = null, Vector3? optionalPointOnSegment = null)
    {
        _segCenter.copy(v0).add(v1).multiplyScalar(0.5);
        _segDir.copy(v1).sub(v0).normalize();
        _diff.copy(origin).sub(_segCenter);
        double segExtent = v0.distanceTo(v1) * 0.5, a01 = -direction.dot(_segDir), b0 = _diff.dot(direction), b1 = -_diff.dot(_segDir), c = _diff.lengthSq();
        double det = System.Math.Abs(1 - a01 * a01), s0, s1, sqrDist, extDet;
        if (det > 0)
        {
            s0 = a01 * b1 - b0;
            s1 = a01 * b0 - b1;
            extDet = segExtent * det;
            if (s0 >= 0)
            {
                if (s1 >= -extDet)
                {
                    if (s1 <= extDet)
                    {
                        double invDet = 1 / det;
                        s0 *= invDet;
                        s1 *= invDet;
                        sqrDist = s0 * (s0 + a01 * s1 + 2 * b0) + s1 * (a01 * s0 + s1 + 2 * b1) + c;
                    }
                    else
                    {
                        s1 = segExtent;
                        s0 = System.Math.Max(0, -(a01 * s1 + b0));
                        sqrDist = -s0 * s0 + s1 * (s1 + 2 * b1) + c;
                    }
                }
                else
                {
                    s1 = -segExtent;
                    s0 = System.Math.Max(0, -(a01 * s1 + b0));
                    sqrDist = -s0 * s0 + s1 * (s1 + 2 * b1) + c;
                }
            }
            else
            {
                if (s1 <= -extDet)
                {
                    s0 = System.Math.Max(0, -(-a01 * segExtent + b0));
                    s1 = s0 > 0 ? -segExtent : System.Math.Min(System.Math.Max(-segExtent, -b1), segExtent);
                    sqrDist = -s0 * s0 + s1 * (s1 + 2 * b1) + c;
                }
                else if (s1 <= extDet)
                {
                    s0 = 0;
                    s1 = System.Math.Min(System.Math.Max(-segExtent, -b1), segExtent);
                    sqrDist = s1 * (s1 + 2 * b1) + c;
                }
                else
                {
                    s0 = System.Math.Max(0, -(a01 * segExtent + b0));
                    s1 = s0 > 0 ? segExtent : System.Math.Min(System.Math.Max(-segExtent, -b1), segExtent);
                    sqrDist = -s0 * s0 + s1 * (s1 + 2 * b1) + c;
                }
            }
        }
        else
        {
            s1 = a01 > 0 ? -segExtent : segExtent;
            s0 = System.Math.Max(0, -(a01 * s1 + b0));
            sqrDist = -s0 * s0 + s1 * (s1 + 2 * b1) + c;
        }
        optionalPointOnRay?.copy(origin).addScaledVector(direction, s0);
        optionalPointOnSegment?.copy(_segCenter).addScaledVector(_segDir, s1);
        return sqrDist;
    }
    public Vector3? intersectSphere(Sphere sphere, Vector3 target)
    {
        if (sphere.radius < 0)
            return null;
        _vector.subVectors(sphere.center, origin);
        double tca = _vector.dot(direction), d2 = _vector.dot(_vector) - tca * tca, r2 = sphere.radius * sphere.radius;
        if (d2 > r2)
            return null;
        double thc = System.Math.Sqrt(r2 - d2), t0 = tca - thc, t1 = tca + thc;
        if (t1 < 0)
            return null;
        if (t0 < 0)
            return at(t1, target);
        return at(t0, target);
    }
    public bool intersectsSphere(Sphere sphere) => sphere.radius >= 0 && distanceSqToPoint(sphere.center) <= sphere.radius * sphere.radius;
    public double? distanceToPlane(Plane plane)
    {
        double den = plane.normal.dot(direction);
        if (den == 0)
            return plane.distanceToPoint(origin) == 0 ? 0 : null;
        double t = -(origin.dot(plane.normal) + plane.constant) / den;
        return t >= 0 ? t : null;
    }
    public Vector3? intersectPlane(Plane plane, Vector3 target)
    {
        var t = distanceToPlane(plane);
        return t == null ? null : at(t.Value, target);
    }
    public bool intersectsPlane(Plane plane)
    {
        double d = plane.distanceToPoint(origin);
        if (d == 0)
            return true;
        return plane.normal.dot(direction) * d < 0;
    }
    public Vector3? intersectBox(Box3 box, Vector3 target)
    {
        double tmin, tmax, tymin, tymax, tzmin, tzmax;
        double ix = 1 / direction.x, iy = 1 / direction.y, iz = 1 / direction.z;
        if (ix >= 0)
        {
            tmin = (box.min.x - origin.x) * ix;
            tmax = (box.max.x - origin.x) * ix;
        }
        else
        {
            tmin = (box.max.x - origin.x) * ix;
            tmax = (box.min.x - origin.x) * ix;
        }
        if (iy >= 0)
        {
            tymin = (box.min.y - origin.y) * iy;
            tymax = (box.max.y - origin.y) * iy;
        }
        else
        {
            tymin = (box.max.y - origin.y) * iy;
            tymax = (box.min.y - origin.y) * iy;
        }
        if (tmin > tymax || tymin > tmax)
            return null;
        if (tymin > tmin || double.IsNaN(tmin))
            tmin = tymin;
        if (tymax < tmax || double.IsNaN(tmax))
            tmax = tymax;
        if (iz >= 0)
        {
            tzmin = (box.min.z - origin.z) * iz;
            tzmax = (box.max.z - origin.z) * iz;
        }
        else
        {
            tzmin = (box.max.z - origin.z) * iz;
            tzmax = (box.min.z - origin.z) * iz;
        }
        if (tmin > tzmax || tzmin > tmax)
            return null;
        if (tzmin > tmin || double.IsNaN(tmin))
            tmin = tzmin;
        if (tzmax < tmax || double.IsNaN(tmax))
            tmax = tzmax;
        if (tmax < 0)
            return null;
        return at(tmin >= 0 ? tmin : tmax, target);
    }
    public bool intersectsBox(Box3 box) => intersectBox(box, _vector) != null;
    public Vector3? intersectTriangle(Vector3 a, Vector3 b, Vector3 c, bool backfaceCulling, Vector3 target)
    {
        double dx = direction.x, dy = direction.y, dz = direction.z;
        double aox = a.x - origin.x, aoy = a.y - origin.y, aoz = a.z - origin.z;
        double box = b.x - origin.x, boy = b.y - origin.y, boz = b.z - origin.z;
        double cox = c.x - origin.x, coy = c.y - origin.y, coz = c.z - origin.z;
        double adx = System.Math.Abs(dx), ady = System.Math.Abs(dy), adz = System.Math.Abs(dz);
        double dkx, dky, dkz, akx, aky, akz, bkx, bky, bkz, ckx, cky, ckz;
        if (adx >= ady && adx >= adz)
        {
            dkz = dx;
            akz = aox;
            bkz = box;
            ckz = cox;
            if (dx >= 0)
            {
                dkx = dy;
                dky = dz;
                akx = aoy;
                aky = aoz;
                bkx = boy;
                bky = boz;
                ckx = coy;
                cky = coz;
            }
            else
            {
                dkx = dz;
                dky = dy;
                akx = aoz;
                aky = aoy;
                bkx = boz;
                bky = boy;
                ckx = coz;
                cky = coy;
            }
        }
        else if (ady >= adz)
        {
            dkz = dy;
            akz = aoy;
            bkz = boy;
            ckz = coy;
            if (dy >= 0)
            {
                dkx = dz;
                dky = dx;
                akx = aoz;
                aky = aox;
                bkx = boz;
                bky = box;
                ckx = coz;
                cky = cox;
            }
            else
            {
                dkx = dx;
                dky = dz;
                akx = aox;
                aky = aoz;
                bkx = box;
                bky = boz;
                ckx = cox;
                cky = coz;
            }
        }
        else
        {
            dkz = dz;
            akz = aoz;
            bkz = boz;
            ckz = coz;
            if (dz >= 0)
            {
                dkx = dx;
                dky = dy;
                akx = aox;
                aky = aoy;
                bkx = box;
                bky = boy;
                ckx = cox;
                cky = coy;
            }
            else
            {
                dkx = dy;
                dky = dx;
                akx = aoy;
                aky = aox;
                bkx = boy;
                bky = box;
                ckx = coy;
                cky = cox;
            }
        }
        if (dkz == 0)
            return null;
        double sx = dkx / dkz, sy = dky / dkz, sz = 1 / dkz;
        double ax = akx - sx * akz, ay = aky - sy * akz, bx = bkx - sx * bkz, by = bky - sy * bkz, cx = ckx - sx * ckz, cy = cky - sy * ckz;
        double u = cx * by - cy * bx, v = ax * cy - ay * cx, w = bx * ay - by * ax;
        if (backfaceCulling)
        {
            if (u < 0 || v < 0 || w < 0)
                return null;
        }
        else if ((u < 0 || v < 0 || w < 0) && (u > 0 || v > 0 || w > 0))
            return null;
        double det = u + v + w;
        if (det == 0)
            return null;
        double tScaled = sz * (u * akz + v * bkz + w * ckz);
        if (det > 0 ? tScaled < 0 : tScaled > 0)
            return null;
        return at(tScaled / det, target);
    }
    public Ray applyMatrix4(Matrix4 m)
    {
        origin.applyMatrix4(m);
        direction.transformDirection(m);
        return this;
    }
    public bool equals(Ray r) => r.origin.equals(origin) && r.direction.equals(direction);
    public virtual Ray clone() => new Ray().copy(this);

    private static readonly Vector3 _vector = new(), _segCenter = new(), _segDir = new(), _diff = new();
}
