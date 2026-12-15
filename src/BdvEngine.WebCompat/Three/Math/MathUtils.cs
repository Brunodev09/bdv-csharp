namespace BdvEngine.Three;

/// <summary>three.js <c>MathUtils</c> — same functions, same results (<see cref="seededRandom"/> is bit-exact
/// with three's mulberry32 including its JS int32 arithmetic).</summary>
public static class MathUtils
{
    public const double DEG2RAD = System.Math.PI / 180, RAD2DEG = 180 / System.Math.PI;

    private static readonly string[] _lut = Enumerable.Range(0, 256).Select(i => i.ToString("x2")).ToArray();
    private static double _seed = 1234567;

    /// <summary>When set, <see cref="generateUUID"/> draws from this instead of <c>Math.random</c> (deterministic harnesses
    /// keep three's uuid draws out of the game's random stream).</summary>
    public static Func<double>? uuidRandom;
    public static string generateUUID()
    {
        var rnd = uuidRandom ?? JsMath.random;
        int d0 = (int)(uint)(rnd() * 0xffffffff), d1 = (int)(uint)(rnd() * 0xffffffff),
            d2 = (int)(uint)(rnd() * 0xffffffff), d3 = (int)(uint)(rnd() * 0xffffffff);
        return _lut[d0 & 0xff] + _lut[d0 >> 8 & 0xff] + _lut[d0 >> 16 & 0xff] + _lut[d0 >> 24 & 0xff] + "-" +
               _lut[d1 & 0xff] + _lut[d1 >> 8 & 0xff] + "-" + _lut[d1 >> 16 & 0x0f | 0x40] + _lut[d1 >> 24 & 0xff] + "-" +
               _lut[d2 & 0x3f | 0x80] + _lut[d2 >> 8 & 0xff] + "-" + _lut[d2 >> 16 & 0xff] + _lut[d2 >> 24 & 0xff] +
               _lut[d3 & 0xff] + _lut[d3 >> 8 & 0xff] + _lut[d3 >> 16 & 0xff] + _lut[d3 >> 24 & 0xff];
    }

    public static double clamp(double value, double min, double max) => System.Math.Max(min, System.Math.Min(max, value));
    public static double euclideanModulo(double n, double m) => ((n % m) + m) % m;
    public static double mapLinear(double x, double a1, double a2, double b1, double b2) => b1 + (x - a1) * (b2 - b1) / (a2 - a1);
    public static double inverseLerp(double x, double y, double value) => x != y ? (value - x) / (y - x) : 0;
    public static double lerp(double x, double y, double t) => (1 - t) * x + t * y;
    public static double damp(double x, double y, double lambda, double dt) => lerp(x, y, 1 - System.Math.Exp(-lambda * dt));
    public static double pingpong(double x, double length = 1) => length - System.Math.Abs(euclideanModulo(x, length * 2) - length);
    public static double smoothstep(double x, double min, double max)
    {
        if (x <= min)
            return 0;
        if (x >= max)
            return 1;
        x = (x - min) / (max - min);
        return x * x * (3 - 2 * x);
    }
    public static double smootherstep(double x, double min, double max)
    {
        if (x <= min)
            return 0;
        if (x >= max)
            return 1;
        x = (x - min) / (max - min);
        return x * x * x * (x * (x * 6 - 15) + 10);
    }
    public static double randInt(double low, double high) => low + System.Math.Floor(JsMath.random() * (high - low + 1));
    public static double randFloat(double low, double high) => low + JsMath.random() * (high - low);
    public static double randFloatSpread(double range) => range * (0.5 - JsMath.random());

    private static int ToInt32(double d) => unchecked((int)(uint)(ulong)(long)d);

    /// <summary>Deterministic pseudo-random in [0, 1) (mulberry32). Pass a seed to restart the sequence.</summary>
    public static double seededRandom(double? s = null)
    {
        if (s.HasValue)
            _seed = s.Value;
        _seed += 0x6D2B79F5;
        int t = ToInt32(_seed);
        unchecked
        {
            t = (t ^ (int)((uint)t >> 15)) * (t | 1);
            t ^= t + (t ^ (int)((uint)t >> 7)) * (t | 61);
            return (uint)(t ^ (int)((uint)t >> 14)) / 4294967296.0;
        }
    }

    public static double degToRad(double degrees) => degrees * DEG2RAD;
    public static double radToDeg(double radians) => radians * RAD2DEG;
    public static bool isPowerOfTwo(double value) => value > 0 && value == System.Math.Floor(value) && System.Math.Pow(2, System.Math.Round(System.Math.Log2(value))) == value;
    public static double ceilPowerOfTwo(double value) => System.Math.Pow(2, System.Math.Ceiling(System.Math.Log(value) / JsMath.LN2));
    public static double floorPowerOfTwo(double value) => System.Math.Pow(2, System.Math.Floor(System.Math.Log(value) / JsMath.LN2));

    public static void setQuaternionFromProperEuler(Quaternion q, double a, double b, double c, string order)
    {
        double c2 = System.Math.Cos(b / 2), s2 = System.Math.Sin(b / 2);
        double c13 = System.Math.Cos((a + c) / 2), s13 = System.Math.Sin((a + c) / 2);
        double c1_3 = System.Math.Cos((a - c) / 2), s1_3 = System.Math.Sin((a - c) / 2);
        double c3_1 = System.Math.Cos((c - a) / 2), s3_1 = System.Math.Sin((c - a) / 2);
        switch (order)
        {
            case "XYX":
                q.set(c2 * s13, s2 * c1_3, s2 * s1_3, c2 * c13);
                break;
            case "YZY":
                q.set(s2 * s1_3, c2 * s13, s2 * c1_3, c2 * c13);
                break;
            case "ZXZ":
                q.set(s2 * c1_3, s2 * s1_3, c2 * s13, c2 * c13);
                break;
            case "XZX":
                q.set(c2 * s13, s2 * s3_1, s2 * c3_1, c2 * c13);
                break;
            case "YXY":
                q.set(s2 * c3_1, c2 * s13, s2 * s3_1, c2 * c13);
                break;
            case "ZYZ":
                q.set(s2 * s3_1, s2 * c3_1, c2 * s13, c2 * c13);
                break;
            default:
                System.Console.WriteLine("THREE.MathUtils: .setQuaternionFromProperEuler() encountered an unknown order: " + order);
                break;
        }
    }

    public static double denormalize(double value, TypedArray array) => array switch
    {
        Float32Array or Float64Array => value,
        Uint32Array => value / 4294967295.0,
        Uint16Array => value / 65535.0,
        Uint8Array or Uint8ClampedArray => value / 255.0,
        Int32Array => System.Math.Max(value / 2147483647.0, -1.0),
        Int16Array => System.Math.Max(value / 32767.0, -1.0),
        Int8Array => System.Math.Max(value / 127.0, -1.0),
        _ => throw new InvalidOperationException("THREE.MathUtils: Invalid component type."),
    };

    public static double normalize(double value, TypedArray array) => array switch
    {
        Float32Array or Float64Array => value,
        Uint32Array => JsMath.round(value * 4294967295.0),
        Uint16Array => JsMath.round(value * 65535.0),
        Uint8Array or Uint8ClampedArray => JsMath.round(value * 255.0),
        Int32Array => JsMath.round(value * 2147483647.0),
        Int16Array => JsMath.round(value * 32767.0),
        Int8Array => JsMath.round(value * 127.0),
        _ => throw new InvalidOperationException("THREE.MathUtils: Invalid component type."),
    };
}
