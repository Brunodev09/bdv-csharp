namespace BdvEngine.Three;

/// <summary>three.js <c>Quaternion</c> (x, y, z, w). Linked to an <see cref="Euler"/> through change callbacks
/// exactly like three (Object3D keeps <c>rotation</c> and <c>quaternion</c> in sync).</summary>
public class Quaternion
{
    internal double _x, _y, _z, _w;
    internal Action? _onChangeCallback;
    public bool isQuaternion => true;

    public Quaternion(double x = 0, double y = 0, double z = 0, double w = 1)
    {
        _x = x;
        _y = y;
        _z = z;
        _w = w;
    }

    public static void slerpFlat(IList<double> dst, int dstOffset, IList<double> src0, int srcOffset0, IList<double> src1, int srcOffset1, double t)
    {
        double x0 = src0[srcOffset0], y0 = src0[srcOffset0 + 1], z0 = src0[srcOffset0 + 2], w0 = src0[srcOffset0 + 3];
        double x1 = src1[srcOffset1], y1 = src1[srcOffset1 + 1], z1 = src1[srcOffset1 + 2], w1 = src1[srcOffset1 + 3];
        if (w0 != w1 || x0 != x1 || y0 != y1 || z0 != z1)
        {
            double dot = x0 * x1 + y0 * y1 + z0 * z1 + w0 * w1;
            if (dot < 0)
            {
                x1 = -x1;
                y1 = -y1;
                z1 = -z1;
                w1 = -w1;
                dot = -dot;
            }
            double s = 1 - t;
            if (dot < 0.9995)
            {
                double theta = System.Math.Acos(dot), sin = System.Math.Sin(theta);
                s = System.Math.Sin(s * theta) / sin;
                t = System.Math.Sin(t * theta) / sin;
                x0 = x0 * s + x1 * t;
                y0 = y0 * s + y1 * t;
                z0 = z0 * s + z1 * t;
                w0 = w0 * s + w1 * t;
            }
            else
            {
                x0 = x0 * s + x1 * t;
                y0 = y0 * s + y1 * t;
                z0 = z0 * s + z1 * t;
                w0 = w0 * s + w1 * t;
                double f = 1 / System.Math.Sqrt(x0 * x0 + y0 * y0 + z0 * z0 + w0 * w0);
                x0 *= f;
                y0 *= f;
                z0 *= f;
                w0 *= f;
            }
        }
        dst[dstOffset] = x0;
        dst[dstOffset + 1] = y0;
        dst[dstOffset + 2] = z0;
        dst[dstOffset + 3] = w0;
    }

    public static IList<double> multiplyQuaternionsFlat(IList<double> dst, int dstOffset, IList<double> src0, int srcOffset0, IList<double> src1, int srcOffset1)
    {
        double x0 = src0[srcOffset0], y0 = src0[srcOffset0 + 1], z0 = src0[srcOffset0 + 2], w0 = src0[srcOffset0 + 3];
        double x1 = src1[srcOffset1], y1 = src1[srcOffset1 + 1], z1 = src1[srcOffset1 + 2], w1 = src1[srcOffset1 + 3];
        dst[dstOffset] = x0 * w1 + w0 * x1 + y0 * z1 - z0 * y1;
        dst[dstOffset + 1] = y0 * w1 + w0 * y1 + z0 * x1 - x0 * z1;
        dst[dstOffset + 2] = z0 * w1 + w0 * z1 + x0 * y1 - y0 * x1;
        dst[dstOffset + 3] = w0 * w1 - x0 * x1 - y0 * y1 - z0 * z1;
        return dst;
    }

    public double x
    {
        get => _x; set
        {
            _x = value;
            _onChangeCallback?.Invoke();
        }
    }
    public double y
    {
        get => _y; set
        {
            _y = value;
            _onChangeCallback?.Invoke();
        }
    }
    public double z
    {
        get => _z; set
        {
            _z = value;
            _onChangeCallback?.Invoke();
        }
    }
    public double w
    {
        get => _w; set
        {
            _w = value;
            _onChangeCallback?.Invoke();
        }
    }

    public Quaternion set(double x, double y, double z, double w)
    {
        _x = x;
        _y = y;
        _z = z;
        _w = w;
        _onChangeCallback?.Invoke();
        return this;
    }
    public virtual Quaternion clone() => new(_x, _y, _z, _w);
    public Quaternion copy(Quaternion q)
    {
        _x = q._x;
        _y = q._y;
        _z = q._z;
        _w = q._w;
        _onChangeCallback?.Invoke();
        return this;
    }

    public Quaternion setFromEuler(Euler euler, bool update = true)
    {
        double x = euler._x, y = euler._y, z = euler._z;
        double c1 = System.Math.Cos(x / 2), c2 = System.Math.Cos(y / 2), c3 = System.Math.Cos(z / 2);
        double s1 = System.Math.Sin(x / 2), s2 = System.Math.Sin(y / 2), s3 = System.Math.Sin(z / 2);
        switch (euler._order)
        {
            case "XYZ":
                _x = s1 * c2 * c3 + c1 * s2 * s3;
                _y = c1 * s2 * c3 - s1 * c2 * s3;
                _z = c1 * c2 * s3 + s1 * s2 * c3;
                _w = c1 * c2 * c3 - s1 * s2 * s3;
                break;
            case "YXZ":
                _x = s1 * c2 * c3 + c1 * s2 * s3;
                _y = c1 * s2 * c3 - s1 * c2 * s3;
                _z = c1 * c2 * s3 - s1 * s2 * c3;
                _w = c1 * c2 * c3 + s1 * s2 * s3;
                break;
            case "ZXY":
                _x = s1 * c2 * c3 - c1 * s2 * s3;
                _y = c1 * s2 * c3 + s1 * c2 * s3;
                _z = c1 * c2 * s3 + s1 * s2 * c3;
                _w = c1 * c2 * c3 - s1 * s2 * s3;
                break;
            case "ZYX":
                _x = s1 * c2 * c3 - c1 * s2 * s3;
                _y = c1 * s2 * c3 + s1 * c2 * s3;
                _z = c1 * c2 * s3 - s1 * s2 * c3;
                _w = c1 * c2 * c3 + s1 * s2 * s3;
                break;
            case "YZX":
                _x = s1 * c2 * c3 + c1 * s2 * s3;
                _y = c1 * s2 * c3 + s1 * c2 * s3;
                _z = c1 * c2 * s3 - s1 * s2 * c3;
                _w = c1 * c2 * c3 - s1 * s2 * s3;
                break;
            case "XZY":
                _x = s1 * c2 * c3 - c1 * s2 * s3;
                _y = c1 * s2 * c3 - s1 * c2 * s3;
                _z = c1 * c2 * s3 + s1 * s2 * c3;
                _w = c1 * c2 * c3 + s1 * s2 * s3;
                break;
            default:
                System.Console.WriteLine("THREE.Quaternion: .setFromEuler() encountered an unknown order: " + euler._order);
                break;
        }
        if (update)
            _onChangeCallback?.Invoke();
        return this;
    }

    public Quaternion setFromAxisAngle(Vector3 axis, double angle)
    {
        double h = angle / 2, s = System.Math.Sin(h);
        _x = axis.x * s;
        _y = axis.y * s;
        _z = axis.z * s;
        _w = System.Math.Cos(h);
        _onChangeCallback?.Invoke();
        return this;
    }

    public Quaternion setFromRotationMatrix(Matrix4 m)
    {
        var te = m.elements;
        double m11 = te[0], m12 = te[4], m13 = te[8], m21 = te[1], m22 = te[5], m23 = te[9], m31 = te[2], m32 = te[6], m33 = te[10];
        double trace = m11 + m22 + m33;
        if (trace > 0)
        {
            double s = 0.5 / System.Math.Sqrt(trace + 1.0);
            _w = 0.25 / s;
            _x = (m32 - m23) * s;
            _y = (m13 - m31) * s;
            _z = (m21 - m12) * s;
        }
        else if (m11 > m22 && m11 > m33)
        {
            double s = 2.0 * System.Math.Sqrt(1.0 + m11 - m22 - m33);
            _w = (m32 - m23) / s;
            _x = 0.25 * s;
            _y = (m12 + m21) / s;
            _z = (m13 + m31) / s;
        }
        else if (m22 > m33)
        {
            double s = 2.0 * System.Math.Sqrt(1.0 + m22 - m11 - m33);
            _w = (m13 - m31) / s;
            _x = (m12 + m21) / s;
            _y = 0.25 * s;
            _z = (m23 + m32) / s;
        }
        else
        {
            double s = 2.0 * System.Math.Sqrt(1.0 + m33 - m11 - m22);
            _w = (m21 - m12) / s;
            _x = (m13 + m31) / s;
            _y = (m23 + m32) / s;
            _z = 0.25 * s;
        }
        _onChangeCallback?.Invoke();
        return this;
    }

    public Quaternion setFromUnitVectors(Vector3 vFrom, Vector3 vTo)
    {
        double r = vFrom.dot(vTo) + 1;
        if (r < 1e-8)
        {
            r = 0;
            if (System.Math.Abs(vFrom.x) > System.Math.Abs(vFrom.z))
            {
                _x = -vFrom.y;
                _y = vFrom.x;
                _z = 0;
                _w = r;
            }
            else
            {
                _x = 0;
                _y = -vFrom.z;
                _z = vFrom.y;
                _w = r;
            }
        }
        else
        {
            _x = vFrom.y * vTo.z - vFrom.z * vTo.y;
            _y = vFrom.z * vTo.x - vFrom.x * vTo.z;
            _z = vFrom.x * vTo.y - vFrom.y * vTo.x;
            _w = r;
        }
        return normalize();
    }

    public double angleTo(Quaternion q) => 2 * System.Math.Acos(System.Math.Abs(MathUtils.clamp(dot(q), -1, 1)));
    public Quaternion rotateTowards(Quaternion q, double step)
    {
        double angle = angleTo(q);
        if (angle == 0)
            return this;
        slerp(q, System.Math.Min(1, step / angle));
        return this;
    }
    public Quaternion identity() => set(0, 0, 0, 1);
    public Quaternion invert() => conjugate();
    public Quaternion conjugate()
    {
        _x *= -1;
        _y *= -1;
        _z *= -1;
        _onChangeCallback?.Invoke();
        return this;
    }
    public double dot(Quaternion v) => _x * v._x + _y * v._y + _z * v._z + _w * v._w;
    public double lengthSq() => _x * _x + _y * _y + _z * _z + _w * _w;
    public double length() => System.Math.Sqrt(_x * _x + _y * _y + _z * _z + _w * _w);
    public Quaternion normalize()
    {
        double l = length();
        if (l == 0)
        {
            _x = 0;
            _y = 0;
            _z = 0;
            _w = 1;
        }
        else
        {
            l = 1 / l;
            _x *= l;
            _y *= l;
            _z *= l;
            _w *= l;
        }
        _onChangeCallback?.Invoke();
        return this;
    }
    public Quaternion multiply(Quaternion q) => multiplyQuaternions(this, q);
    public Quaternion premultiply(Quaternion q) => multiplyQuaternions(q, this);
    public Quaternion multiplyQuaternions(Quaternion a, Quaternion b)
    {
        double qax = a._x, qay = a._y, qaz = a._z, qaw = a._w, qbx = b._x, qby = b._y, qbz = b._z, qbw = b._w;
        _x = qax * qbw + qaw * qbx + qay * qbz - qaz * qby;
        _y = qay * qbw + qaw * qby + qaz * qbx - qax * qbz;
        _z = qaz * qbw + qaw * qbz + qax * qby - qay * qbx;
        _w = qaw * qbw - qax * qbx - qay * qby - qaz * qbz;
        _onChangeCallback?.Invoke();
        return this;
    }
    public Quaternion slerp(Quaternion qb, double t)
    {
        double x = qb._x, y = qb._y, z = qb._z, w = qb._w;
        double dot = this.dot(qb);
        if (dot < 0)
        {
            x = -x;
            y = -y;
            z = -z;
            w = -w;
            dot = -dot;
        }
        double s = 1 - t;
        if (dot < 0.9995)
        {
            double theta = System.Math.Acos(dot), sin = System.Math.Sin(theta);
            s = System.Math.Sin(s * theta) / sin;
            t = System.Math.Sin(t * theta) / sin;
            _x = _x * s + x * t;
            _y = _y * s + y * t;
            _z = _z * s + z * t;
            _w = _w * s + w * t;
            _onChangeCallback?.Invoke();
        }
        else
        {
            _x = _x * s + x * t;
            _y = _y * s + y * t;
            _z = _z * s + z * t;
            _w = _w * s + w * t;
            normalize();
        }
        return this;
    }
    public Quaternion slerpQuaternions(Quaternion qa, Quaternion qb, double t) => copy(qa).slerp(qb, t);
    public Quaternion random()
    {
        double t1 = 2 * System.Math.PI * JsMath.random(), t2 = 2 * System.Math.PI * JsMath.random(), x0 = JsMath.random();
        double r1 = System.Math.Sqrt(1 - x0), r2 = System.Math.Sqrt(x0);
        return set(r1 * System.Math.Sin(t1), r1 * System.Math.Cos(t1), r2 * System.Math.Sin(t2), r2 * System.Math.Cos(t2));
    }
    public bool equals(Quaternion q) => q._x == _x && q._y == _y && q._z == _z && q._w == _w;
    public Quaternion fromArray(IList<double> a, int o = 0)
    {
        _x = a[o];
        _y = a[o + 1];
        _z = a[o + 2];
        _w = a[o + 3];
        _onChangeCallback?.Invoke();
        return this;
    }
    public Quaternion fromArray(IList<float> a, int o = 0)
    {
        _x = a[o];
        _y = a[o + 1];
        _z = a[o + 2];
        _w = a[o + 3];
        _onChangeCallback?.Invoke();
        return this;
    }
    public Quaternion fromArray(TypedArray a, int o = 0)
    {
        _x = a[o];
        _y = a[o + 1];
        _z = a[o + 2];
        _w = a[o + 3];
        _onChangeCallback?.Invoke();
        return this;
    }
    public double[] toArray() => new[] { _x, _y, _z, _w };
    public IList<double> toArray(IList<double> a, int o = 0)
    {
        JsArr.Set(a, o, _x);
        JsArr.Set(a, o + 1, _y);
        JsArr.Set(a, o + 2, _z);
        JsArr.Set(a, o + 3, _w);
        return a;
    }
    public TypedArray toArray(TypedArray a, int o = 0)
    {
        a[o] = _x;
        a[o + 1] = _y;
        a[o + 2] = _z;
        a[o + 3] = _w;
        return a;
    }
    public Quaternion fromBufferAttribute(BufferAttribute attr, int i)
    {
        _x = attr.getX(i);
        _y = attr.getY(i);
        _z = attr.getZ(i);
        _w = attr.getW(i);
        _onChangeCallback?.Invoke();
        return this;
    }
    public Quaternion _onChange(Action callback)
    {
        _onChangeCallback = callback;
        return this;
    }
    public IEnumerator<double> GetEnumerator()
    {
        yield return _x;
        yield return _y;
        yield return _z;
        yield return _w;
    }
    public override string ToString() => $"Quaternion({JsMath.NumberToString(_x)}, {JsMath.NumberToString(_y)}, {JsMath.NumberToString(_z)}, {JsMath.NumberToString(_w)})";
    public System.Numerics.Quaternion ToNumerics() => new((float)_x, (float)_y, (float)_z, (float)_w);
}
