using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;

namespace BdvEngine.Js;

/// <summary>
/// JS Number formatting and parsing, exactly as V8: <c>String(x)</c> (shortest round-trip digits, exponent form
/// outside [1e-7, 1e21)), <c>toFixed</c>, <c>toPrecision</c>, <c>toExponential</c>, <c>toString(radix)</c>,
/// <c>Number(s)</c>, <c>parseInt</c>, <c>parseFloat</c>.
/// </summary>
public static class JsNumber
{
    public const double MAX_SAFE_INTEGER = 9007199254740991, MIN_SAFE_INTEGER = -9007199254740991,
        EPSILON = 2.220446049250313e-16, MAX_VALUE = double.MaxValue, MIN_VALUE = 5e-324;

    private static readonly string[] SmallInts = Enumerable.Range(0, 1024).Select(i => i.ToString(CultureInfo.InvariantCulture)).ToArray();

    /// <summary>JS <c>String(x)</c> / <c>Number.prototype.toString()</c>.</summary>
    public static string ToString(double d)
    {
        if (d >= 0 && d < 1024 && d == (int)d)
            return (int)d == 0 ? "0" : SmallInts[(int)d];
        if (d == Math.Floor(d) && Math.Abs(d) < 1e15)
            return ((long)d).ToString(CultureInfo.InvariantCulture);   // -0 → "0"
        return Slow(d);
    }

    private static string Slow(double d)
    {
        if (double.IsNaN(d))
            return "NaN";
        if (double.IsInfinity(d))
            return d > 0 ? "Infinity" : "-Infinity";
        if (d == 0)
            return "0";
        bool neg = d < 0;
        if (neg)
            d = -d;
        Shortest(d, out var digits, out int n);
        int k = digits.Length;
        string s;
        if (k <= n && n <= 21)
            s = digits + new string('0', n - k);
        else if (0 < n && n <= 21)
            s = digits[..n] + "." + digits[n..];
        else if (-6 < n && n <= 0)
            s = "0." + new string('0', -n) + digits;
        else
        {
            int e = n - 1;
            s = (k == 1 ? digits : digits[..1] + "." + digits[1..]) + "e" + (e < 0 ? "-" : "+") + Math.Abs(e).ToString(CultureInfo.InvariantCulture);
        }
        return neg ? "-" + s : s;
    }

    /// <summary>Shortest round-trip decimal digits of a positive finite double: value = 0.digits × 10^n.</summary>
    internal static void Shortest(double d, out string digits, out int n)
    {
        // "R" is the shortest round-trip in .NET Core 3.0+, but may use either notation; normalise through it.
        var r = d.ToString("R", CultureInfo.InvariantCulture);
        int ei = r.IndexOf('E');
        int e10 = 0;
        var m = r;
        if (ei >= 0)
        {
            m = r[..ei];
            e10 = int.Parse(r[(ei + 1)..], CultureInfo.InvariantCulture);
        }
        int dot = m.IndexOf('.');
        string ip = dot < 0 ? m : m[..dot], fp = dot < 0 ? "" : m[(dot + 1)..], all = ip + fp;
        int lz = 0;
        while (lz < all.Length && all[lz] == '0')
            lz++;
        digits = all[lz..].TrimEnd('0');
        n = ip.Length + e10 - lz;
    }

    // ── exact decimal expansion ────────────────────────────────────────────────────────────────

    /// <summary>|d| = mant × 2^exp exactly.</summary>
    private static void Decompose(double d, out BigInteger mant, out int exp)
    {
        long bits = BitConverter.DoubleToInt64Bits(Math.Abs(d));
        int e = (int)((bits >> 52) & 0x7FF);
        long m = bits & 0xFFFFFFFFFFFFFL;
        if (e == 0)
            e = 1;
        else
            m |= 1L << 52;
        mant = m;
        exp = e - 1075;
    }

    /// <summary>round(|d| × 10^f) to an integer, ties away from zero (the spec's "larger n").</summary>
    private static BigInteger ScaledRound(double d, int f)
    {
        Decompose(d, out var mant, out int exp);
        BigInteger num = mant, den = BigInteger.One;
        if (f >= 0)
            num *= BigInteger.Pow(10, f);
        else
            den *= BigInteger.Pow(10, -f);
        if (exp >= 0)
            num <<= exp;
        else
            den <<= -exp;
        var q = BigInteger.DivRem(num, den, out var rem);
        if (rem * 2 >= den)
            q += 1;
        return q;
    }

    /// <summary>JS <c>x.toFixed(f)</c>.</summary>
    public static string toFixed(double x, double fractionDigits = 0)
    {
        int f = (int)JsArray<double>.ToIntegerOrInfinity(fractionDigits);
        if (f < 0 || f > 100)
            throw new JsError.RangeError("toFixed() digits argument must be between 0 and 100");
        if (double.IsNaN(x))
            return "NaN";
        if (Math.Abs(x) >= 1e21)
            return ToString(x);
        bool neg = x < 0;
        var n = ScaledRound(x, f);
        var s = n.ToString(CultureInfo.InvariantCulture);
        if (f > 0)
        {
            if (s.Length <= f)
                s = new string('0', f - s.Length + 1) + s;
            s = s[..^f] + "." + s[^f..];
        }
        return neg && (n != 0 || x != 0) ? "-" + s : s;   // (-0.0001).toFixed(2) = "-0.00", (-0).toFixed(2) = "0.00"
    }

    /// <summary>Exactly p significant digits (rounded half up) and the decimal exponent e of the first digit.</summary>
    private static string Digits(double x, int p, out int e)
    {
        // estimate e = floor(log10(|x|)), then fix up
        Decompose(x, out var mant, out int exp);
        e = (int)Math.Floor(Math.Log10(Math.Abs(x)));
        for (int iter = 0; iter < 4; iter++)
        {
            var n = ScaledRound(x, p - 1 - e);
            var s = n.ToString(CultureInfo.InvariantCulture);
            if (s.Length == p)
                return s;
            if (s.Length > p)
            {
                if (s.Length == p + 1 && s.EndsWith('0') && IsPow10(s))
                {
                    e++;
                    return s[..p];
                }
                e++;
            }
            else
                e--;
        }
        var nn = ScaledRound(x, p - 1 - e);
        return nn.ToString(CultureInfo.InvariantCulture)[..p];
    }
    private static bool IsPow10(string s)
    {
        if (s[0] != '1')
            return false;
        for (int i = 1; i < s.Length; i++)
        if (s[i] != '0')
            return false;
        return true;
    }

    /// <summary>JS <c>x.toPrecision(p)</c>.</summary>
    public static string toPrecision(double x, double precision)
    {
        if (double.IsNaN(precision))
            return ToString(x);
        if (double.IsNaN(x))
            return "NaN";
        if (double.IsInfinity(x))
            return x > 0 ? "Infinity" : "-Infinity";
        int p = (int)JsArray<double>.ToIntegerOrInfinity(precision);
        if (p < 1 || p > 100)
            throw new JsError.RangeError("toPrecision() argument must be between 1 and 100");
        string sign = x < 0 ? "-" : "";
        if (x == 0)
        {
            var z = p == 1 ? "0" : "0." + new string('0', p - 1);
            return z;
        }
        var m = Digits(x, p, out int e);
        if (e < -6 || e >= p)
        {
            var a = m.Length == 1 ? m : m[..1] + "." + m[1..];
            return sign + a + "e" + (e >= 0 ? "+" : "-") + Math.Abs(e).ToString(CultureInfo.InvariantCulture);
        }
        if (e == p - 1)
            return sign + m;
        if (e >= 0)
            return sign + m[..(e + 1)] + "." + m[(e + 1)..];
        return sign + "0." + new string('0', -(e + 1)) + m;
    }

    /// <summary>JS <c>x.toExponential(f)</c>; <paramref name="fractionDigits"/> NaN = as many digits as needed.</summary>
    public static string toExponential(double x, double fractionDigits = double.NaN)
    {
        if (double.IsNaN(x))
            return "NaN";
        if (double.IsInfinity(x))
            return x > 0 ? "Infinity" : "-Infinity";
        bool auto = double.IsNaN(fractionDigits);
        int f = auto ? 0 : (int)JsArray<double>.ToIntegerOrInfinity(fractionDigits);
        if (f < 0 || f > 100)
            throw new JsError.RangeError("toExponential() argument must be between 0 and 100");
        string sign = x < 0 ? "-" : "";
        string m;
        int e;
        if (x == 0)
        {
            m = new string('0', f + 1);
            e = 0;
        }
        else if (auto)
        {
            Shortest(Math.Abs(x), out m, out int n);
            e = n - 1;
        }
        else
            m = Digits(x, f + 1, out e);
        var a = m.Length == 1 ? m : m[..1] + "." + m[1..];
        return sign + a + "e" + (e >= 0 ? "+" : "-") + Math.Abs(e).ToString(CultureInfo.InvariantCulture);
    }

    private const string Chars = "0123456789abcdefghijklmnopqrstuvwxyz";
    [ThreadStatic] private static char[]? _radixBuf;

    /// <summary>JS <c>x.toString(radix)</c> — V8's DoubleToRadixCString.</summary>
    public static string ToString(double value, double radixD)
    {
        int radix = (int)JsArray<double>.ToIntegerOrInfinity(radixD);
        if (radix < 2 || radix > 36)
            throw new JsError.RangeError("toString() radix must be between 2 and 36");
        if (radix == 10)
            return ToString(value);
        if (double.IsNaN(value))
            return "NaN";
        if (double.IsInfinity(value))
            return value > 0 ? "Infinity" : "-Infinity";
        if (value == 0)
            return "0";
        // integers (colours as hex: `h.toString(16)`, every frame): digits of the exact integer, no 2200-char buffer
        if (Math.Abs(value) < 9007199254740992.0 && value == Math.Floor(value))
        {
            long iv = (long)Math.Abs(value);
            Span<char> digits = stackalloc char[66];
            int p = digits.Length;
            do
            {
                digits[--p] = Chars[(int)(iv % radix)];
                iv /= radix;
            } while (iv > 0);
            if (value < 0)
                digits[--p] = '-';
            return new string(digits[p..]);
        }
        const int size = 2200;
        var buffer = _radixBuf ??= new char[size];
        int integerCursor = size / 2, fractionCursor = integerCursor;
        bool negative = value < 0;
        if (negative)
            value = -value;
        double integer = Math.Floor(value);
        double fraction = value - integer;
        double delta = 0.5 * (Math.BitIncrement(value) - value);
        delta = Math.Max(Math.BitIncrement(0.0), delta);
        if (fraction >= delta)
        {
            buffer[fractionCursor++] = '.';
            do
            {
                fraction *= radix;
                delta *= radix;
                int digit = (int)fraction;
                buffer[fractionCursor++] = Chars[digit];
                fraction -= digit;
                if (fraction > 0.5 || (fraction == 0.5 && (digit & 1) != 0))
                {
                    if (fraction + delta > 1)
                    {
                        while (true)
                        {
                            fractionCursor--;
                            if (fractionCursor == size / 2)
                            {
                                integer += 1;
                                break;
                            }
                            char c = buffer[fractionCursor];
                            int dg = c > '9' ? (c - 'a' + 10) : (c - '0');
                            if (dg + 1 < radix)
                            {
                                buffer[fractionCursor++] = Chars[dg + 1];
                                break;
                            }
                        }
                        break;
                    }
                }
            } while (fraction >= delta);
        }
        while (Exponent(integer / radix) > 0)
        {
            integer /= radix;
            buffer[--integerCursor] = '0';
        }
        do
        {
            double remainder = integer % radix;
            buffer[--integerCursor] = Chars[(int)remainder];
            integer = (integer - remainder) / radix;
        } while (integer > 0);
        if (negative)
            buffer[--integerCursor] = '-';
        return new string(buffer, integerCursor, fractionCursor - integerCursor);
    }
    /// <summary>V8 Double::Exponent(): binary exponent of the 53-bit integer significand.</summary>
    private static int Exponent(double d)
    {
        long bits = BitConverter.DoubleToInt64Bits(d);
        int biased = (int)((bits >> 52) & 0x7FF);
        if (biased == 0)
            return -1074;
        return biased - 0x3FF - 52;
    }

    // ── parsing ────────────────────────────────────────────────────────────────────────────────

    /// <summary>JS whitespace + line terminators (StrWhiteSpaceChar).</summary>
    public static bool IsJsSpace(char c) => c <= ' ' ? (c == ' ' || (c >= (char)9 && c <= (char)13)) : c >= (char)0xA0 && IsJsSpaceHigh(c);
    private static bool IsJsSpaceHigh(char c) => c == (char)0xA0 || c == (char)0x1680 || (c >= (char)0x2000 && c <= (char)0x200A)
        || c == (char)0x2028 || c == (char)0x2029 || c == (char)0x202F || c == (char)0x205F || c == (char)0x3000 || c == (char)0xFEFF;
    public static string TrimJs(string s)
    {
        int a = 0, b = s.Length;
        while (a < b && IsJsSpace(s[a]))
            a++;
        while (b > a && IsJsSpace(s[b - 1]))
            b--;
        return a == 0 && b == s.Length ? s : s[a..b];
    }

    /// <summary>JS <c>Number(s)</c> (StringToNumber).</summary>
    public static double StringToNumber(string? s)
    {
        if (s == null)
            return double.NaN;
        var t = TrimJs(s);
        if (t.Length == 0)
            return 0;
        if (t.Length > 2 && t[0] == '0')
        {
            int radix = t[1] switch
            {
                'x' or 'X' => 16,
                'o' or 'O' => 8,
                'b' or 'B' => 2,
                _ => 0
            };
            if (radix != 0)
            {
                double v = 0;
                for (int i = 2; i < t.Length; i++)
                {
                    int dg = DigitVal(t[i]);
                    if (dg >= radix)
                        return double.NaN;
                    v = v * radix + dg;
                }
                return radix == 16 && t.Length > 15 ? ParseBigRadix(t[2..], radix) : v;
            }
        }
        int p = 0;
        if (t[0] == '+' || t[0] == '-')
            p = 1;
        if (string.CompareOrdinal(t, p, "Infinity", 0, 8) == 0 && t.Length == p + 8)
            return t[0] == '-' ? double.NegativeInfinity : double.PositiveInfinity;
        int end = ScanDecimal(t, p);
        if (end != t.Length || end == p)
            return double.NaN;
        return double.Parse(t, NumberStyles.Float, CultureInfo.InvariantCulture);
    }
    private static double ParseBigRadix(string digits, int radix)
    {
        var bi = BigInteger.Zero;
        foreach (var c in digits)
            bi = bi * radix + DigitVal(c);
        return (double)bi;
    }
    private static int DigitVal(char c) => c >= '0' && c <= '9' ? c - '0' : c >= 'a' && c <= 'z' ? c - 'a' + 10 : c >= 'A' && c <= 'Z' ? c - 'A' + 10 : 99;

    /// <summary>Scan a StrUnsignedDecimalLiteral (without Infinity) from p; returns the end index (p when none).</summary>
    private static int ScanDecimal(string t, int p)
    {
        int i = p;
        bool digits = false;
        while (i < t.Length && char.IsAsciiDigit(t[i]))
        {
            i++;
            digits = true;
        }
        if (i < t.Length && t[i] == '.')
        {
            int j = i + 1;
            bool fd = false;
            while (j < t.Length && char.IsAsciiDigit(t[j]))
            {
                j++;
                fd = true;
            }
            if (digits || fd)
            {
                i = j;
                digits = true;
            }
        }
        if (!digits)
            return p;
        if (i < t.Length && (t[i] == 'e' || t[i] == 'E'))
        {
            int j = i + 1;
            if (j < t.Length && (t[j] == '+' || t[j] == '-'))
                j++;
            int k = j;
            while (k < t.Length && char.IsAsciiDigit(t[k]))
                k++;
            if (k > j)
                i = k;
        }
        return i;
    }

    /// <summary>JS <c>parseFloat(s)</c>.</summary>
    public static double parseFloat(string? s)
    {
        if (s == null)
            return double.NaN;
        int a = 0;
        while (a < s.Length && IsJsSpace(s[a]))
            a++;
        int p = a;
        if (p < s.Length && (s[p] == '+' || s[p] == '-'))
            p++;
        if (string.CompareOrdinal(s, p, "Infinity", 0, 8) == 0)
            return s[a] == '-' ? double.NegativeInfinity : double.PositiveInfinity;
        int end = ScanDecimal(s, p);
        if (end == p)
            return double.NaN;
        return double.Parse(s.AsSpan(a, end - a), NumberStyles.Float, CultureInfo.InvariantCulture);
    }

    /// <summary>JS <c>parseInt(s, radix)</c>.</summary>
    public static double parseInt(string? s, double radixD = double.NaN)
    {
        if (s == null)
            s = "undefined";
        int i = 0;
        while (i < s.Length && IsJsSpace(s[i]))
            i++;
        bool neg = false;
        if (i < s.Length && (s[i] == '+' || s[i] == '-'))
        {
            neg = s[i] == '-';
            i++;
        }
        int radix = double.IsNaN(radixD) ? 0 : Js.ToInt32(radixD);
        bool strip = true;
        if (radix != 0)
        {
            if (radix < 2 || radix > 36)
                return double.NaN;
            if (radix != 16)
                strip = false;
        }
        else
            radix = 10;
        if (strip && i + 1 < s.Length && s[i] == '0' && (s[i + 1] == 'x' || s[i + 1] == 'X'))
        {
            i += 2;
            radix = 16;
        }
        int start = i;
        while (i < s.Length && DigitVal(s[i]) < radix)
            i++;
        if (i == start)
            return double.NaN;
        var digits = s.AsSpan(start, i - start);
        double v;
        if (radix == 10)
            v = double.Parse(digits, NumberStyles.None, CultureInfo.InvariantCulture);
        else if ((radix & (radix - 1)) == 0 || digits.Length <= 10)
        {
            if ((radix & (radix - 1)) == 0 && digits.Length > 13)
                v = ParseBigRadix(digits.ToString(), radix);
            else
            {
                v = 0;
                foreach (var c in digits)
                    v = v * radix + DigitVal(c);
            }
        }
        else
            v = ParseBigRadix(digits.ToString(), radix);
        return neg ? -v : v;
    }

    public static bool isFinite(double d) => double.IsFinite(d);
    public static bool isNaN(double d) => double.IsNaN(d);
    public static bool isInteger(double d) => double.IsFinite(d) && Math.Floor(d) == d;
    public static bool isSafeInteger(double d) => isInteger(d) && Math.Abs(d) <= MAX_SAFE_INTEGER;
    /// <summary>Global <c>isNaN(x)</c> / <c>isFinite(x)</c> on dynamic values (coerce first).</summary>
    public static bool isNaNAny(object? o) => double.IsNaN(Js.ToNumber(o));
    public static bool isFiniteAny(object? o) => double.IsFinite(Js.ToNumber(o));

    /// <summary><c>toLocaleString()</c> in en-US: grouping, at most 3 fraction digits (half-even like ICU).</summary>
    public static string toLocaleString(double d)
    {
        if (double.IsNaN(d))
            return "NaN";
        if (double.IsInfinity(d))
            return d > 0 ? "∞" : "-∞";
        var r = Math.Round(d, 3, MidpointRounding.ToEven);
        var s = r.ToString("#,##0.###", CultureInfo.InvariantCulture);
        return s == "-0" ? "-0" : s;
    }
}
