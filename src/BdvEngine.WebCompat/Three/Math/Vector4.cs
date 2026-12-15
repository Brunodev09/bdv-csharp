namespace BdvEngine.Three;

/// <summary>three.js <c>Vector4</c>.</summary>
public class Vector4
{
    public double x, y, z, w;
    public bool isVector4 => true;

    public Vector4(double x = 0, double y = 0, double z = 0, double w = 1)
    {
        this.x = x;
        this.y = y;
        this.z = z;
        this.w = w;
    }

    public double width
    {
        get => z; set => z = value;
    }
    public double height
    {
        get => w; set => w = value;
    }

    public Vector4 set(double x, double y, double z, double w)
    {
        this.x = x;
        this.y = y;
        this.z = z;
        this.w = w;
        return this;
    }
    public Vector4 setScalar(double s)
    {
        x = s;
        y = s;
        z = s;
        w = s;
        return this;
    }
    public Vector4 setX(double v)
    {
        x = v;
        return this;
    }
    public Vector4 setY(double v)
    {
        y = v;
        return this;
    }
    public Vector4 setZ(double v)
    {
        z = v;
        return this;
    }
    public Vector4 setW(double v)
    {
        w = v;
        return this;
    }
    public Vector4 setComponent(int index, double value)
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
            case 3:
                w = value;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(index));
        }
        return this;
    }
    public double getComponent(int index) => index switch { 0 => x, 1 => y, 2 => z, 3 => w, _ => throw new ArgumentOutOfRangeException(nameof(index)) };
    public virtual Vector4 clone() => new(x, y, z, w);
    public Vector4 copy(Vector4 v)
    {
        x = v.x;
        y = v.y;
        z = v.z;
        w = v.w;
        return this;
    }
    public Vector4 copy(Vector3 v)
    {
        x = v.x;
        y = v.y;
        z = v.z;
        w = 1;
        return this;
    }
    public Vector4 add(Vector4 v)
    {
        x += v.x;
        y += v.y;
        z += v.z;
        w += v.w;
        return this;
    }
    public Vector4 addScalar(double s)
    {
        x += s;
        y += s;
        z += s;
        w += s;
        return this;
    }
    public Vector4 addVectors(Vector4 a, Vector4 b)
    {
        x = a.x + b.x;
        y = a.y + b.y;
        z = a.z + b.z;
        w = a.w + b.w;
        return this;
    }
    public Vector4 addScaledVector(Vector4 v, double s)
    {
        x += v.x * s;
        y += v.y * s;
        z += v.z * s;
        w += v.w * s;
        return this;
    }
    public Vector4 sub(Vector4 v)
    {
        x -= v.x;
        y -= v.y;
        z -= v.z;
        w -= v.w;
        return this;
    }
    public Vector4 subScalar(double s)
    {
        x -= s;
        y -= s;
        z -= s;
        w -= s;
        return this;
    }
    public Vector4 subVectors(Vector4 a, Vector4 b)
    {
        x = a.x - b.x;
        y = a.y - b.y;
        z = a.z - b.z;
        w = a.w - b.w;
        return this;
    }
    public Vector4 multiply(Vector4 v)
    {
        x *= v.x;
        y *= v.y;
        z *= v.z;
        w *= v.w;
        return this;
    }
    public Vector4 multiplyScalar(double s)
    {
        x *= s;
        y *= s;
        z *= s;
        w *= s;
        return this;
    }
    public Vector4 applyMatrix4(Matrix4 m)
    {
        double x0 = x, y0 = y, z0 = z, w0 = w;
        var e = m.elements;
        x = e[0] * x0 + e[4] * y0 + e[8] * z0 + e[12] * w0;
        y = e[1] * x0 + e[5] * y0 + e[9] * z0 + e[13] * w0;
        z = e[2] * x0 + e[6] * y0 + e[10] * z0 + e[14] * w0;
        w = e[3] * x0 + e[7] * y0 + e[11] * z0 + e[15] * w0;
        return this;
    }
    public Vector4 divide(Vector4 v)
    {
        x /= v.x;
        y /= v.y;
        z /= v.z;
        w /= v.w;
        return this;
    }
    public Vector4 divideScalar(double s) => multiplyScalar(1 / s);
    public Vector4 setAxisAngleFromQuaternion(Quaternion q)
    {
        w = 2 * System.Math.Acos(q.w);
        double s = System.Math.Sqrt(1 - q.w * q.w);
        if (s < 0.0001)
        {
            x = 1;
            y = 0;
            z = 0;
        }
        else
        {
            x = q.x / s;
            y = q.y / s;
            z = q.z / s;
        }
        return this;
    }
    public Vector4 setAxisAngleFromRotationMatrix(Matrix4 m)
    {
        double angle, x0, y0, z0;
        const double epsilon = 0.01, epsilon2 = 0.1;
        var te = m.elements;
        double m11 = te[0], m12 = te[4], m13 = te[8], m21 = te[1], m22 = te[5], m23 = te[9], m31 = te[2], m32 = te[6], m33 = te[10];
        if (System.Math.Abs(m12 - m21) < epsilon && System.Math.Abs(m13 - m31) < epsilon && System.Math.Abs(m23 - m32) < epsilon)
        {
            if (System.Math.Abs(m12 + m21) < epsilon2 && System.Math.Abs(m13 + m31) < epsilon2 && System.Math.Abs(m23 + m32) < epsilon2 && System.Math.Abs(m11 + m22 + m33 - 3) < epsilon2)
            {
                set(1, 0, 0, 0);
                return this;
            }
            angle = System.Math.PI;
            double xx = (m11 + 1) / 2, yy = (m22 + 1) / 2, zz = (m33 + 1) / 2, xy = (m12 + m21) / 4, xz = (m13 + m31) / 4, yz = (m23 + m32) / 4;
            if (xx > yy && xx > zz)
            {
                if (xx < epsilon)
                {
                    x0 = 0;
                    y0 = 0.707106781;
                    z0 = 0.707106781;
                }
                else
                {
                    x0 = System.Math.Sqrt(xx);
                    y0 = xy / x0;
                    z0 = xz / x0;
                }
            }
            else if (yy > zz)
            {
                if (yy < epsilon)
                {
                    x0 = 0.707106781;
                    y0 = 0;
                    z0 = 0.707106781;
                }
                else
                {
                    y0 = System.Math.Sqrt(yy);
                    x0 = xy / y0;
                    z0 = yz / y0;
                }
            }
            else
            {
                if (zz < epsilon)
                {
                    x0 = 0.707106781;
                    y0 = 0.707106781;
                    z0 = 0;
                }
                else
                {
                    z0 = System.Math.Sqrt(zz);
                    x0 = xz / z0;
                    y0 = yz / z0;
                }
            }
            set(x0, y0, z0, angle);
            return this;
        }
        double s = System.Math.Sqrt((m32 - m23) * (m32 - m23) + (m13 - m31) * (m13 - m31) + (m21 - m12) * (m21 - m12));
        if (System.Math.Abs(s) < 0.001)
            s = 1;
        x = (m32 - m23) / s;
        y = (m13 - m31) / s;
        z = (m21 - m12) / s;
        w = System.Math.Acos((m11 + m22 + m33 - 1) / 2);
        return this;
    }
    public Vector4 setFromMatrixPosition(Matrix4 m)
    {
        var e = m.elements;
        x = e[12];
        y = e[13];
        z = e[14];
        w = e[15];
        return this;
    }
    public Vector4 min(Vector4 v)
    {
        x = System.Math.Min(x, v.x);
        y = System.Math.Min(y, v.y);
        z = System.Math.Min(z, v.z);
        w = System.Math.Min(w, v.w);
        return this;
    }
    public Vector4 max(Vector4 v)
    {
        x = System.Math.Max(x, v.x);
        y = System.Math.Max(y, v.y);
        z = System.Math.Max(z, v.z);
        w = System.Math.Max(w, v.w);
        return this;
    }
    public Vector4 clamp(Vector4 a, Vector4 b)
    {
        x = MathUtils.clamp(x, a.x, b.x);
        y = MathUtils.clamp(y, a.y, b.y);
        z = MathUtils.clamp(z, a.z, b.z);
        w = MathUtils.clamp(w, a.w, b.w);
        return this;
    }
    public Vector4 clampScalar(double a, double b)
    {
        x = MathUtils.clamp(x, a, b);
        y = MathUtils.clamp(y, a, b);
        z = MathUtils.clamp(z, a, b);
        w = MathUtils.clamp(w, a, b);
        return this;
    }
    public Vector4 clampLength(double min, double max)
    {
        double l = length();
        return divideScalar(l == 0 ? 1 : l).multiplyScalar(MathUtils.clamp(l, min, max));
    }
    public Vector4 floor()
    {
        x = System.Math.Floor(x);
        y = System.Math.Floor(y);
        z = System.Math.Floor(z);
        w = System.Math.Floor(w);
        return this;
    }
    public Vector4 ceil()
    {
        x = System.Math.Ceiling(x);
        y = System.Math.Ceiling(y);
        z = System.Math.Ceiling(z);
        w = System.Math.Ceiling(w);
        return this;
    }
    public Vector4 round()
    {
        x = JsMath.round(x);
        y = JsMath.round(y);
        z = JsMath.round(z);
        w = JsMath.round(w);
        return this;
    }
    public Vector4 roundToZero()
    {
        x = System.Math.Truncate(x);
        y = System.Math.Truncate(y);
        z = System.Math.Truncate(z);
        w = System.Math.Truncate(w);
        return this;
    }
    public Vector4 negate()
    {
        x = -x;
        y = -y;
        z = -z;
        w = -w;
        return this;
    }
    public double dot(Vector4 v) => x * v.x + y * v.y + z * v.z + w * v.w;
    public double lengthSq() => x * x + y * y + z * z + w * w;
    public double length() => System.Math.Sqrt(x * x + y * y + z * z + w * w);
    public double manhattanLength() => System.Math.Abs(x) + System.Math.Abs(y) + System.Math.Abs(z) + System.Math.Abs(w);
    public Vector4 normalize()
    {
        double l = length();
        return divideScalar(l == 0 ? 1 : l);
    }
    public Vector4 setLength(double l) => normalize().multiplyScalar(l);
    public Vector4 lerp(Vector4 v, double a)
    {
        x += (v.x - x) * a;
        y += (v.y - y) * a;
        z += (v.z - z) * a;
        w += (v.w - w) * a;
        return this;
    }
    public Vector4 lerpVectors(Vector4 a, Vector4 b, double t)
    {
        x = a.x + (b.x - a.x) * t;
        y = a.y + (b.y - a.y) * t;
        z = a.z + (b.z - a.z) * t;
        w = a.w + (b.w - a.w) * t;
        return this;
    }
    public bool equals(Vector4 v) => v.x == x && v.y == y && v.z == z && v.w == w;
    public Vector4 fromArray(IList<double> a, int o = 0)
    {
        x = a[o];
        y = a[o + 1];
        z = a[o + 2];
        w = a[o + 3];
        return this;
    }
    public Vector4 fromArray(IList<float> a, int o = 0)
    {
        x = a[o];
        y = a[o + 1];
        z = a[o + 2];
        w = a[o + 3];
        return this;
    }
    public Vector4 fromArray(TypedArray a, int o = 0)
    {
        x = a[o];
        y = a[o + 1];
        z = a[o + 2];
        w = a[o + 3];
        return this;
    }
    public double[] toArray() => new[] { x, y, z, w };
    public IList<double> toArray(IList<double> a, int o = 0)
    {
        JsArr.Set(a, o, x);
        JsArr.Set(a, o + 1, y);
        JsArr.Set(a, o + 2, z);
        JsArr.Set(a, o + 3, w);
        return a;
    }
    public IList<float> toArray(IList<float> a, int o = 0)
    {
        JsArr.Set(a, o, x);
        JsArr.Set(a, o + 1, y);
        JsArr.Set(a, o + 2, z);
        JsArr.Set(a, o + 3, w);
        return a;
    }
    public TypedArray toArray(TypedArray a, int o = 0)
    {
        a[o] = x;
        a[o + 1] = y;
        a[o + 2] = z;
        a[o + 3] = w;
        return a;
    }
    public Vector4 fromBufferAttribute(BufferAttribute attr, int i)
    {
        x = attr.getX(i);
        y = attr.getY(i);
        z = attr.getZ(i);
        w = attr.getW(i);
        return this;
    }
    public Vector4 random()
    {
        x = JsMath.random();
        y = JsMath.random();
        z = JsMath.random();
        w = JsMath.random();
        return this;
    }
    public IEnumerator<double> GetEnumerator()
    {
        yield return x;
        yield return y;
        yield return z;
        yield return w;
    }
    public override string ToString() => $"Vector4({JsMath.NumberToString(x)}, {JsMath.NumberToString(y)}, {JsMath.NumberToString(z)}, {JsMath.NumberToString(w)})";
    public System.Numerics.Vector4 ToNumerics() => new((float)x, (float)y, (float)z, (float)w);
}
