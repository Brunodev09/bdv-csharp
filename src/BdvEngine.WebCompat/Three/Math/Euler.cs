namespace BdvEngine.Three;

/// <summary>three.js <c>Euler</c> — default order <b>XYZ</b> (intrinsic, matrix = Rx·Ry·Rz), radians.</summary>
public class Euler
{
    public static string DEFAULT_ORDER = "XYZ";
    internal double _x, _y, _z;
    internal string _order;
    internal Action? _onChangeCallback;
    public bool isEuler => true;

    public Euler(double x = 0, double y = 0, double z = 0, string? order = null)
    {
        _x = x;
        _y = y;
        _z = z;
        _order = order ?? DEFAULT_ORDER;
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
    public string order
    {
        get => _order; set
        {
            _order = value;
            _onChangeCallback?.Invoke();
        }
    }

    public Euler set(double x, double y, double z, string? order = null)
    {
        _x = x;
        _y = y;
        _z = z;
        _order = order ?? _order;
        _onChangeCallback?.Invoke();
        return this;
    }
    public virtual Euler clone() => new(_x, _y, _z, _order);
    public Euler copy(Euler e)
    {
        _x = e._x;
        _y = e._y;
        _z = e._z;
        _order = e._order;
        _onChangeCallback?.Invoke();
        return this;
    }

    public Euler setFromRotationMatrix(Matrix4 m, string? order = null, bool update = true)
    {
        order ??= _order;
        var te = m.elements;
        double m11 = te[0], m12 = te[4], m13 = te[8], m21 = te[1], m22 = te[5], m23 = te[9], m31 = te[2], m32 = te[6], m33 = te[10];
        switch (order)
        {
            case "XYZ":
                _y = System.Math.Asin(MathUtils.clamp(m13, -1, 1));
                if (System.Math.Abs(m13) < 0.9999999)
                {
                    _x = System.Math.Atan2(-m23, m33);
                    _z = System.Math.Atan2(-m12, m11);
                }
                else
                {
                    _x = System.Math.Atan2(m32, m22);
                    _z = 0;
                }
                break;
            case "YXZ":
                _x = System.Math.Asin(-MathUtils.clamp(m23, -1, 1));
                if (System.Math.Abs(m23) < 0.9999999)
                {
                    _y = System.Math.Atan2(m13, m33);
                    _z = System.Math.Atan2(m21, m22);
                }
                else
                {
                    _y = System.Math.Atan2(-m31, m11);
                    _z = 0;
                }
                break;
            case "ZXY":
                _x = System.Math.Asin(MathUtils.clamp(m32, -1, 1));
                if (System.Math.Abs(m32) < 0.9999999)
                {
                    _y = System.Math.Atan2(-m31, m33);
                    _z = System.Math.Atan2(-m12, m22);
                }
                else
                {
                    _y = 0;
                    _z = System.Math.Atan2(m21, m11);
                }
                break;
            case "ZYX":
                _y = System.Math.Asin(-MathUtils.clamp(m31, -1, 1));
                if (System.Math.Abs(m31) < 0.9999999)
                {
                    _x = System.Math.Atan2(m32, m33);
                    _z = System.Math.Atan2(m21, m11);
                }
                else
                {
                    _x = 0;
                    _z = System.Math.Atan2(-m12, m22);
                }
                break;
            case "YZX":
                _z = System.Math.Asin(MathUtils.clamp(m21, -1, 1));
                if (System.Math.Abs(m21) < 0.9999999)
                {
                    _x = System.Math.Atan2(-m23, m22);
                    _y = System.Math.Atan2(-m31, m11);
                }
                else
                {
                    _x = 0;
                    _y = System.Math.Atan2(m13, m33);
                }
                break;
            case "XZY":
                _z = System.Math.Asin(-MathUtils.clamp(m12, -1, 1));
                if (System.Math.Abs(m12) < 0.9999999)
                {
                    _x = System.Math.Atan2(m32, m22);
                    _y = System.Math.Atan2(m13, m11);
                }
                else
                {
                    _x = System.Math.Atan2(-m23, m33);
                    _y = 0;
                }
                break;
            default:
                System.Console.WriteLine("THREE.Euler: .setFromRotationMatrix() encountered an unknown order: " + order);
                break;
        }
        _order = order;
        if (update)
            _onChangeCallback?.Invoke();
        return this;
    }

    public Euler setFromQuaternion(Quaternion q, string? order = null, bool update = true)
    {
        _matrix.makeRotationFromQuaternion(q);
        return setFromRotationMatrix(_matrix, order, update);
    }
    public Euler setFromVector3(Vector3 v, string? order = null) => set(v.x, v.y, v.z, order ?? _order);
    public Euler reorder(string newOrder)
    {
        _quaternion.setFromEuler(this);
        return setFromQuaternion(_quaternion, newOrder);
    }
    public bool equals(Euler e) => e._x == _x && e._y == _y && e._z == _z && e._order == _order;
    public Euler fromArray(IList<double> a)
    {
        _x = a[0];
        _y = a[1];
        _z = a[2];
        _onChangeCallback?.Invoke();
        return this;
    }
    public Euler fromArray(IList<object> a)
    {
        _x = TypedArray.ToNumber(a[0]);
        _y = TypedArray.ToNumber(a[1]);
        _z = TypedArray.ToNumber(a[2]);
        if (a.Count > 3 && a[3] is string s)
            _order = s;
        _onChangeCallback?.Invoke();
        return this;
    }
    public object[] toArray() => new object[] { _x, _y, _z, _order };
    public Euler _onChange(Action callback)
    {
        _onChangeCallback = callback;
        return this;
    }
    public override string ToString() => $"Euler({JsMath.NumberToString(_x)}, {JsMath.NumberToString(_y)}, {JsMath.NumberToString(_z)}, {_order})";

    private static readonly Matrix4 _matrix = new();
    private static readonly Quaternion _quaternion = new();
}
