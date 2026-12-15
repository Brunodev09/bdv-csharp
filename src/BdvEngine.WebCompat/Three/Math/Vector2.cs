namespace BdvEngine.Three;

/// <summary>Growable writes into JS-style arrays (a <c>List&lt;double&gt;</c> grows like a JS array).</summary>
internal static class JsArr
{
    public static void Set(IList<double> a, int i, double v)
    {
        if (a is List<double> l)
        {
            while (l.Count <= i)
                l.Add(0);
        }
        a[i] = v;
    }
    public static void Set(IList<float> a, int i, double v)
    {
        if (a is List<float> l)
        {
            while (l.Count <= i)
                l.Add(0);
        }
        a[i] = (float)v;
    }
}

/// <summary>three.js <c>Vector2</c> (mutable, chainable, double precision like JS numbers).</summary>
public class Vector2
{
    public double x, y;
    public bool isVector2 => true;

    public Vector2(double x = 0, double y = 0)
    {
        this.x = x;
        this.y = y;
    }

    public double width
    {
        get => x; set => x = value;
    }
    public double height
    {
        get => y; set => y = value;
    }

    public Vector2 set(double x, double y)
    {
        this.x = x;
        this.y = y;
        return this;
    }
    public Vector2 setScalar(double s)
    {
        x = s;
        y = s;
        return this;
    }
    public Vector2 setX(double v)
    {
        x = v;
        return this;
    }
    public Vector2 setY(double v)
    {
        y = v;
        return this;
    }
    public Vector2 setComponent(int index, double value)
    {
        switch (index)
        {
            case 0:
                x = value;
                break;
            case 1:
                y = value;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(index));
        }
        return this;
    }
    public double getComponent(int index) => index switch { 0 => x, 1 => y, _ => throw new ArgumentOutOfRangeException(nameof(index)) };
    public virtual Vector2 clone() => new(x, y);
    public Vector2 copy(Vector2 v)
    {
        x = v.x;
        y = v.y;
        return this;
    }
    public Vector2 add(Vector2 v)
    {
        x += v.x;
        y += v.y;
        return this;
    }
    public Vector2 addScalar(double s)
    {
        x += s;
        y += s;
        return this;
    }
    public Vector2 addVectors(Vector2 a, Vector2 b)
    {
        x = a.x + b.x;
        y = a.y + b.y;
        return this;
    }
    public Vector2 addScaledVector(Vector2 v, double s)
    {
        x += v.x * s;
        y += v.y * s;
        return this;
    }
    public Vector2 sub(Vector2 v)
    {
        x -= v.x;
        y -= v.y;
        return this;
    }
    public Vector2 subScalar(double s)
    {
        x -= s;
        y -= s;
        return this;
    }
    public Vector2 subVectors(Vector2 a, Vector2 b)
    {
        x = a.x - b.x;
        y = a.y - b.y;
        return this;
    }
    public Vector2 multiply(Vector2 v)
    {
        x *= v.x;
        y *= v.y;
        return this;
    }
    public Vector2 multiplyScalar(double s)
    {
        x *= s;
        y *= s;
        return this;
    }
    public Vector2 divide(Vector2 v)
    {
        x /= v.x;
        y /= v.y;
        return this;
    }
    public Vector2 divideScalar(double s) => multiplyScalar(1 / s);
    public Vector2 applyMatrix3(Matrix3 m)
    {
        double x0 = x, y0 = y;
        var e = m.elements;
        x = e[0] * x0 + e[3] * y0 + e[6];
        y = e[1] * x0 + e[4] * y0 + e[7];
        return this;
    }
    public Vector2 min(Vector2 v)
    {
        x = System.Math.Min(x, v.x);
        y = System.Math.Min(y, v.y);
        return this;
    }
    public Vector2 max(Vector2 v)
    {
        x = System.Math.Max(x, v.x);
        y = System.Math.Max(y, v.y);
        return this;
    }
    public Vector2 clamp(Vector2 min, Vector2 max)
    {
        x = MathUtils.clamp(x, min.x, max.x);
        y = MathUtils.clamp(y, min.y, max.y);
        return this;
    }
    public Vector2 clampScalar(double minVal, double maxVal)
    {
        x = MathUtils.clamp(x, minVal, maxVal);
        y = MathUtils.clamp(y, minVal, maxVal);
        return this;
    }
    public Vector2 clampLength(double min, double max)
    {
        double l = length();
        return divideScalar(l == 0 ? 1 : l).multiplyScalar(MathUtils.clamp(l, min, max));
    }
    public Vector2 floor()
    {
        x = System.Math.Floor(x);
        y = System.Math.Floor(y);
        return this;
    }
    public Vector2 ceil()
    {
        x = System.Math.Ceiling(x);
        y = System.Math.Ceiling(y);
        return this;
    }
    public Vector2 round()
    {
        x = JsMath.round(x);
        y = JsMath.round(y);
        return this;
    }
    public Vector2 roundToZero()
    {
        x = System.Math.Truncate(x);
        y = System.Math.Truncate(y);
        return this;
    }
    public Vector2 negate()
    {
        x = -x;
        y = -y;
        return this;
    }
    public double dot(Vector2 v) => x * v.x + y * v.y;
    public double cross(Vector2 v) => x * v.y - y * v.x;
    public double lengthSq() => x * x + y * y;
    public double length() => System.Math.Sqrt(x * x + y * y);
    public double manhattanLength() => System.Math.Abs(x) + System.Math.Abs(y);
    public Vector2 normalize()
    {
        double l = length();
        return divideScalar(l == 0 ? 1 : l);
    }
    public double angle() => System.Math.Atan2(-y, -x) + System.Math.PI;
    public double angleTo(Vector2 v)
    {
        double d = System.Math.Sqrt(lengthSq() * v.lengthSq());
        if (d == 0)
            return System.Math.PI / 2;
        return System.Math.Acos(MathUtils.clamp(dot(v) / d, -1, 1));
    }
    public double distanceTo(Vector2 v) => System.Math.Sqrt(distanceToSquared(v));
    public double distanceToSquared(Vector2 v)
    {
        double dx = x - v.x, dy = y - v.y;
        return dx * dx + dy * dy;
    }
    public double manhattanDistanceTo(Vector2 v) => System.Math.Abs(x - v.x) + System.Math.Abs(y - v.y);
    public Vector2 setLength(double l) => normalize().multiplyScalar(l);
    public Vector2 lerp(Vector2 v, double a)
    {
        x += (v.x - x) * a;
        y += (v.y - y) * a;
        return this;
    }
    public Vector2 lerpVectors(Vector2 v1, Vector2 v2, double a)
    {
        x = v1.x + (v2.x - v1.x) * a;
        y = v1.y + (v2.y - v1.y) * a;
        return this;
    }
    public bool equals(Vector2 v) => v.x == x && v.y == y;
    public Vector2 fromArray(IList<double> a, int offset = 0)
    {
        x = a[offset];
        y = a[offset + 1];
        return this;
    }
    public Vector2 fromArray(IList<float> a, int offset = 0)
    {
        x = a[offset];
        y = a[offset + 1];
        return this;
    }
    public Vector2 fromArray(TypedArray a, int offset = 0)
    {
        x = a[offset];
        y = a[offset + 1];
        return this;
    }
    public double[] toArray() => new[] { x, y };
    public IList<double> toArray(IList<double> a, int offset = 0)
    {
        JsArr.Set(a, offset, x);
        JsArr.Set(a, offset + 1, y);
        return a;
    }
    public IList<float> toArray(IList<float> a, int offset = 0)
    {
        JsArr.Set(a, offset, x);
        JsArr.Set(a, offset + 1, y);
        return a;
    }
    public TypedArray toArray(TypedArray a, int offset = 0)
    {
        a[offset] = x;
        a[offset + 1] = y;
        return a;
    }
    public Vector2 fromBufferAttribute(BufferAttribute attribute, int index)
    {
        x = attribute.getX(index);
        y = attribute.getY(index);
        return this;
    }
    public Vector2 rotateAround(Vector2 center, double angle)
    {
        double c = System.Math.Cos(angle), s = System.Math.Sin(angle);
        double x0 = x - center.x, y0 = y - center.y;
        x = x0 * c - y0 * s + center.x;
        y = x0 * s + y0 * c + center.y;
        return this;
    }
    public Vector2 random()
    {
        x = JsMath.random();
        y = JsMath.random();
        return this;
    }
    public IEnumerator<double> GetEnumerator()
    {
        yield return x;
        yield return y;
    }
    public override string ToString() => $"Vector2({JsMath.NumberToString(x)}, {JsMath.NumberToString(y)})";

    /// <summary>Engine bridge (float).</summary>
    public System.Numerics.Vector2 ToNumerics() => new((float)x, (float)y);
}
