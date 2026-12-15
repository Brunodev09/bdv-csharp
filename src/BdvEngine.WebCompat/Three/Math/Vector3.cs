namespace BdvEngine.Three;

/// <summary>three.js <c>Vector3</c> (mutable, chainable, double precision like JS numbers).</summary>
public class Vector3
{
    public double x, y, z;
    public bool isVector3 => true;

    public Vector3(double x = 0, double y = 0, double z = 0)
    {
        this.x = x;
        this.y = y;
        this.z = z;
    }

    public Vector3 set(double x, double y, double z)
    {
        this.x = x;
        this.y = y;
        this.z = z;
        return this;
    }
    /// <summary>three's <c>set(x, y)</c> keeps z (sprite.scale.set(x, y)).</summary>
    public Vector3 set(double x, double y)
    {
        this.x = x;
        this.y = y;
        return this;
    }
    public Vector3 setScalar(double s)
    {
        x = s;
        y = s;
        z = s;
        return this;
    }
    public Vector3 setX(double v)
    {
        x = v;
        return this;
    }
    public Vector3 setY(double v)
    {
        y = v;
        return this;
    }
    public Vector3 setZ(double v)
    {
        z = v;
        return this;
    }
    public Vector3 setComponent(int index, double value)
    {
        switch (index)
        {
            case 0:
                x = value;
                break;
            case 1:
                y = value;
                break;
            case 2:
                z = value;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(index));
        }
        return this;
    }
    public double getComponent(int index) => index switch { 0 => x, 1 => y, 2 => z, _ => throw new ArgumentOutOfRangeException(nameof(index)) };
    public virtual Vector3 clone() => new(x, y, z);
    public Vector3 copy(Vector3 v)
    {
        x = v.x;
        y = v.y;
        z = v.z;
        return this;
    }
    public Vector3 add(Vector3 v)
    {
        x += v.x;
        y += v.y;
        z += v.z;
        return this;
    }
    public Vector3 addScalar(double s)
    {
        x += s;
        y += s;
        z += s;
        return this;
    }
    public Vector3 addVectors(Vector3 a, Vector3 b)
    {
        x = a.x + b.x;
        y = a.y + b.y;
        z = a.z + b.z;
        return this;
    }
    public Vector3 addScaledVector(Vector3 v, double s)
    {
        x += v.x * s;
        y += v.y * s;
        z += v.z * s;
        return this;
    }
    public Vector3 sub(Vector3 v)
    {
        x -= v.x;
        y -= v.y;
        z -= v.z;
        return this;
    }
    public Vector3 subScalar(double s)
    {
        x -= s;
        y -= s;
        z -= s;
        return this;
    }
    public Vector3 subVectors(Vector3 a, Vector3 b)
    {
        x = a.x - b.x;
        y = a.y - b.y;
        z = a.z - b.z;
        return this;
    }
    public Vector3 multiply(Vector3 v)
    {
        x *= v.x;
        y *= v.y;
        z *= v.z;
        return this;
    }
    public Vector3 multiplyScalar(double s)
    {
        x *= s;
        y *= s;
        z *= s;
        return this;
    }
    public Vector3 multiplyVectors(Vector3 a, Vector3 b)
    {
        x = a.x * b.x;
        y = a.y * b.y;
        z = a.z * b.z;
        return this;
    }
    public Vector3 applyEuler(Euler euler) => applyQuaternion(_quaternion.setFromEuler(euler));
    public Vector3 applyAxisAngle(Vector3 axis, double angle) => applyQuaternion(_quaternion.setFromAxisAngle(axis, angle));
    public Vector3 applyMatrix3(Matrix3 m)
    {
        double x0 = x, y0 = y, z0 = z;
        var e = m.elements;
        x = e[0] * x0 + e[3] * y0 + e[6] * z0;
        y = e[1] * x0 + e[4] * y0 + e[7] * z0;
        z = e[2] * x0 + e[5] * y0 + e[8] * z0;
        return this;
    }
    public Vector3 applyNormalMatrix(Matrix3 m) => applyMatrix3(m).normalize();
    public Vector3 applyMatrix4(Matrix4 m)
    {
        double x0 = x, y0 = y, z0 = z;
        var e = m.elements;
        double w = 1 / (e[3] * x0 + e[7] * y0 + e[11] * z0 + e[15]);
        x = (e[0] * x0 + e[4] * y0 + e[8] * z0 + e[12]) * w;
        y = (e[1] * x0 + e[5] * y0 + e[9] * z0 + e[13]) * w;
        z = (e[2] * x0 + e[6] * y0 + e[10] * z0 + e[14]) * w;
        return this;
    }
    public Vector3 applyQuaternion(Quaternion q)
    {
        double vx = x, vy = y, vz = z, qx = q.x, qy = q.y, qz = q.z, qw = q.w;
        double tx = 2 * (qy * vz - qz * vy), ty = 2 * (qz * vx - qx * vz), tz = 2 * (qx * vy - qy * vx);
        x = vx + qw * tx + qy * tz - qz * ty;
        y = vy + qw * ty + qz * tx - qx * tz;
        z = vz + qw * tz + qx * ty - qy * tx;
        return this;
    }
    public Vector3 project(Camera camera) => applyMatrix4(camera.matrixWorldInverse).applyMatrix4(camera.projectionMatrix);
    public Vector3 unproject(Camera camera) => applyMatrix4(camera.projectionMatrixInverse).applyMatrix4(camera.matrixWorld);
    public Vector3 transformDirection(Matrix4 m)
    {
        double x0 = x, y0 = y, z0 = z;
        var e = m.elements;
        x = e[0] * x0 + e[4] * y0 + e[8] * z0;
        y = e[1] * x0 + e[5] * y0 + e[9] * z0;
        z = e[2] * x0 + e[6] * y0 + e[10] * z0;
        return normalize();
    }
    public Vector3 divide(Vector3 v)
    {
        x /= v.x;
        y /= v.y;
        z /= v.z;
        return this;
    }
    public Vector3 divideScalar(double s) => multiplyScalar(1 / s);
    public Vector3 min(Vector3 v)
    {
        x = System.Math.Min(x, v.x);
        y = System.Math.Min(y, v.y);
        z = System.Math.Min(z, v.z);
        return this;
    }
    public Vector3 max(Vector3 v)
    {
        x = System.Math.Max(x, v.x);
        y = System.Math.Max(y, v.y);
        z = System.Math.Max(z, v.z);
        return this;
    }
    public Vector3 clamp(Vector3 min, Vector3 max)
    {
        x = MathUtils.clamp(x, min.x, max.x);
        y = MathUtils.clamp(y, min.y, max.y);
        z = MathUtils.clamp(z, min.z, max.z);
        return this;
    }
    public Vector3 clampScalar(double a, double b)
    {
        x = MathUtils.clamp(x, a, b);
        y = MathUtils.clamp(y, a, b);
        z = MathUtils.clamp(z, a, b);
        return this;
    }
    public Vector3 clampLength(double min, double max)
    {
        double l = length();
        return divideScalar(l == 0 ? 1 : l).multiplyScalar(MathUtils.clamp(l, min, max));
    }
    public Vector3 floor()
    {
        x = System.Math.Floor(x);
        y = System.Math.Floor(y);
        z = System.Math.Floor(z);
        return this;
    }
    public Vector3 ceil()
    {
        x = System.Math.Ceiling(x);
        y = System.Math.Ceiling(y);
        z = System.Math.Ceiling(z);
        return this;
    }
    public Vector3 round()
    {
        x = JsMath.round(x);
        y = JsMath.round(y);
        z = JsMath.round(z);
        return this;
    }
    public Vector3 roundToZero()
    {
        x = System.Math.Truncate(x);
        y = System.Math.Truncate(y);
        z = System.Math.Truncate(z);
        return this;
    }
    public Vector3 negate()
    {
        x = -x;
        y = -y;
        z = -z;
        return this;
    }
    public double dot(Vector3 v) => x * v.x + y * v.y + z * v.z;
    public double lengthSq() => x * x + y * y + z * z;
    public double length() => System.Math.Sqrt(x * x + y * y + z * z);
    public double manhattanLength() => System.Math.Abs(x) + System.Math.Abs(y) + System.Math.Abs(z);
    public Vector3 normalize()
    {
        double l = length();
        return divideScalar(l == 0 ? 1 : l);
    }
    public Vector3 setLength(double l) => normalize().multiplyScalar(l);
    public Vector3 lerp(Vector3 v, double a)
    {
        x += (v.x - x) * a;
        y += (v.y - y) * a;
        z += (v.z - z) * a;
        return this;
    }
    public Vector3 lerpVectors(Vector3 v1, Vector3 v2, double a)
    {
        x = v1.x + (v2.x - v1.x) * a;
        y = v1.y + (v2.y - v1.y) * a;
        z = v1.z + (v2.z - v1.z) * a;
        return this;
    }
    public Vector3 cross(Vector3 v) => crossVectors(this, v);
    public Vector3 crossVectors(Vector3 a, Vector3 b)
    {
        double ax = a.x, ay = a.y, az = a.z, bx = b.x, by = b.y, bz = b.z;
        x = ay * bz - az * by;
        y = az * bx - ax * bz;
        z = ax * by - ay * bx;
        return this;
    }
    public Vector3 projectOnVector(Vector3 v)
    {
        double d = v.lengthSq();
        if (d == 0)
            return set(0, 0, 0);
        double s = v.dot(this) / d;
        return copy(v).multiplyScalar(s);
    }
    public Vector3 projectOnPlane(Vector3 planeNormal)
    {
        _vector.copy(this).projectOnVector(planeNormal);
        return sub(_vector);
    }
    public Vector3 reflect(Vector3 normal) => sub(_vector.copy(normal).multiplyScalar(2 * dot(normal)));
    public double angleTo(Vector3 v)
    {
        double d = System.Math.Sqrt(lengthSq() * v.lengthSq());
        if (d == 0)
            return System.Math.PI / 2;
        return System.Math.Acos(MathUtils.clamp(dot(v) / d, -1, 1));
    }
    public double distanceTo(Vector3 v) => System.Math.Sqrt(distanceToSquared(v));
    public double distanceToSquared(Vector3 v)
    {
        double dx = x - v.x, dy = y - v.y, dz = z - v.z;
        return dx * dx + dy * dy + dz * dz;
    }
    public double manhattanDistanceTo(Vector3 v) => System.Math.Abs(x - v.x) + System.Math.Abs(y - v.y) + System.Math.Abs(z - v.z);
    public Vector3 setFromSpherical(Spherical s) => setFromSphericalCoords(s.radius, s.phi, s.theta);
    public Vector3 setFromSphericalCoords(double radius, double phi, double theta)
    {
        double sp = System.Math.Sin(phi) * radius;
        x = sp * System.Math.Sin(theta);
        y = System.Math.Cos(phi) * radius;
        z = sp * System.Math.Cos(theta);
        return this;
    }
    public Vector3 setFromCylindrical(Cylindrical c) => setFromCylindricalCoords(c.radius, c.theta, c.y);
    public Vector3 setFromCylindricalCoords(double radius, double theta, double y)
    {
        x = radius * System.Math.Sin(theta);
        this.y = y;
        z = radius * System.Math.Cos(theta);
        return this;
    }
    public Vector3 setFromMatrixPosition(Matrix4 m)
    {
        var e = m.elements;
        x = e[12];
        y = e[13];
        z = e[14];
        return this;
    }
    public Vector3 setFromMatrixScale(Matrix4 m)
    {
        double sx = setFromMatrixColumn(m, 0).length(), sy = setFromMatrixColumn(m, 1).length(), sz = setFromMatrixColumn(m, 2).length();
        x = sx;
        y = sy;
        z = sz;
        return this;
    }
    public Vector3 setFromMatrixColumn(Matrix4 m, int index) => fromArray(m.elements, index * 4);
    public Vector3 setFromMatrix3Column(Matrix3 m, int index) => fromArray(m.elements, index * 3);
    public Vector3 setFromEuler(Euler e)
    {
        x = e._x;
        y = e._y;
        z = e._z;
        return this;
    }
    public Vector3 setFromColor(Color c)
    {
        x = c.r;
        y = c.g;
        z = c.b;
        return this;
    }
    public bool equals(Vector3 v) => v.x == x && v.y == y && v.z == z;
    public Vector3 fromArray(IList<double> a, int offset = 0)
    {
        x = a[offset];
        y = a[offset + 1];
        z = a[offset + 2];
        return this;
    }
    public Vector3 fromArray(IList<float> a, int offset = 0)
    {
        x = a[offset];
        y = a[offset + 1];
        z = a[offset + 2];
        return this;
    }
    public Vector3 fromArray(TypedArray a, int offset = 0)
    {
        x = a[offset];
        y = a[offset + 1];
        z = a[offset + 2];
        return this;
    }
    public double[] toArray() => new[] { x, y, z };
    public IList<double> toArray(IList<double> a, int offset = 0)
    {
        JsArr.Set(a, offset, x);
        JsArr.Set(a, offset + 1, y);
        JsArr.Set(a, offset + 2, z);
        return a;
    }
    public IList<float> toArray(IList<float> a, int offset = 0)
    {
        JsArr.Set(a, offset, x);
        JsArr.Set(a, offset + 1, y);
        JsArr.Set(a, offset + 2, z);
        return a;
    }
    public TypedArray toArray(TypedArray a, int offset = 0)
    {
        a[offset] = x;
        a[offset + 1] = y;
        a[offset + 2] = z;
        return a;
    }
    public Vector3 fromBufferAttribute(BufferAttribute attribute, int index)
    {
        x = attribute.getX(index);
        y = attribute.getY(index);
        z = attribute.getZ(index);
        return this;
    }
    public Vector3 random()
    {
        x = JsMath.random();
        y = JsMath.random();
        z = JsMath.random();
        return this;
    }
    public Vector3 randomDirection()
    {
        double theta = JsMath.random() * System.Math.PI * 2, u = JsMath.random() * 2 - 1, c = System.Math.Sqrt(1 - u * u);
        x = c * System.Math.Cos(theta);
        y = u;
        z = c * System.Math.Sin(theta);
        return this;
    }
    public IEnumerator<double> GetEnumerator()
    {
        yield return x;
        yield return y;
        yield return z;
    }
    public override string ToString() => $"Vector3({JsMath.NumberToString(x)}, {JsMath.NumberToString(y)}, {JsMath.NumberToString(z)})";

    /// <summary>Engine bridge (float).</summary>
    public System.Numerics.Vector3 ToNumerics() => new((float)x, (float)y, (float)z);
    public Vector3 FromNumerics(System.Numerics.Vector3 v)
    {
        x = v.X;
        y = v.Y;
        z = v.Z;
        return this;
    }

    private static readonly Vector3 _vector = new();
    private static readonly Quaternion _quaternion = new();
}
