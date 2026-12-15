namespace BdvEngine.WebAudio;

/// <summary>
/// JavaScript's <c>Math</c>, computed the way V8 computes it, so a ported game's numbers (procedural audio,
/// noise, animation curves) come out the same as the browser's — camelCase like JS:
/// <code>using Math = BdvEngine.WebAudio.V8Math;   // Math.sin(x), Math.pow(a, b), Math.hypot(x, y), Math.round(v)</code>
/// <list type="bullet">
/// <item><b>pow</b> (and <c>**</c>) — V8's <c>math::pow</c> with <c>--use-std-math-pow</c> (default since V8 12):
/// NaN exponent → NaN, ±1 ** ±∞ → NaN, <c>x ** 2</c> → x·x, <c>x ** 0.5</c> → √(x+0) (+∞ for −∞), otherwise the
/// platform's <c>std::pow</c> — what <see cref="System.Math.Pow"/> calls, so it is the browser's on the same OS.</item>
/// <item><b>hypot</b> — V8's builtin (NaN/∞ rules, Kahan-compensated sum of squares scaled by the largest).
/// <b>round</b> — V8's Float64Round (−0 stays −0, 0.49999999999999994 → 0, odd integers ≥ 2^52 stay put).
/// <b>tanh</b> — <c>std::tanh</c>, as V8 ≥ 15 (Chrome ≥ 150).
/// <b>sqrt fround abs floor ceil trunc sign min max</b> — exact operations.</item>
/// <item><b>sin cos tan asin acos atan atan2 sinh cosh asinh acosh atanh exp expm1 log log1p log2 log10 cbrt</b> —
/// V8's fdlibm (<see cref="Fdlibm"/>, strict IEEE evaluation): bit-identical to V8 ≤ 14.9 as Chrome builds it
/// (≤ Chrome 149, <c>-ffp-contract=off</c>) and to node on x86-64. node on arm64 lets clang fuse multiply-adds and
/// differs by 1 ulp on ~0.1–0.6% of arguments; V8 ≥ 15 (Chrome ≥ 150) computes most of these with LLVM libc's
/// correctly-rounded functions and differs from fdlibm by 1 ulp on ~1–2% of arguments (|Δ| ≤ 2.2e-16 relative —
/// invisible once a sample is stored as float32).</item>
/// </list>
/// Verified with sketches/fdlibm_vs_v8.cs (node, headless Chrome, and V8's ieee754.cc compiled by clang); the gate
/// keeps a stored run.
/// </summary>
public static class V8Math
{
    public const double E = 2.718281828459045, LN10 = 2.302585092994046, LN2 = 0.6931471805599453,
        LOG10E = 0.4342944819032518, LOG2E = 1.4426950408889634, PI = 3.141592653589793,
        SQRT1_2 = 0.7071067811865476, SQRT2 = 1.4142135623730951;

    public static double sin(double x) => Fdlibm.sin(x);
    public static double cos(double x) => Fdlibm.cos(x);
    public static double tan(double x) => Fdlibm.tan(x);
    public static double asin(double x) => Fdlibm.asin(x);
    public static double acos(double x) => Fdlibm.acos(x);
    public static double atan(double x) => Fdlibm.atan(x);
    public static double atan2(double y, double x) => Fdlibm.atan2(y, x);
    public static double sinh(double x) => Fdlibm.sinh(x);
    public static double cosh(double x) => Fdlibm.cosh(x);
    /// <summary><c>Math.tanh</c>: <c>std::tanh</c> (V8 ≥ 15) — <see cref="Fdlibm.tanh"/> is V8 ≤ 14's.</summary>
    public static double tanh(double x) => System.Math.Tanh(x);
    public static double asinh(double x) => Fdlibm.asinh(x);
    public static double acosh(double x) => Fdlibm.acosh(x);
    public static double atanh(double x) => Fdlibm.atanh(x);
    public static double exp(double x) => Fdlibm.exp(x);
    public static double expm1(double x) => Fdlibm.expm1(x);
    public static double log(double x) => Fdlibm.log(x);
    public static double log1p(double x) => Fdlibm.log1p(x);
    public static double log2(double x) => Fdlibm.log2(x);
    public static double log10(double x) => Fdlibm.log10(x);
    public static double cbrt(double x) => Fdlibm.cbrt(x);

    /// <summary><c>Math.pow(x, y)</c> / <c>x ** y</c> (V8's <c>math::pow</c> with <c>--use-std-math-pow</c>).</summary>
    public static double pow(double x, double y)
    {
        if (double.IsNaN(y))
            return double.NaN;
        if (double.IsInfinity(y) && (x == 1 || x == -1))
            return double.NaN;
        if (y == 2)
            return x * x;
        if (y == 0.5)
            return double.IsInfinity(x) ? double.PositiveInfinity : System.Math.Sqrt(x + 0);
        return System.Math.Pow(x, y);
    }

    /// <summary><c>Math.hypot(a, b)</c> (V8's builtin).</summary>
    public static double hypot(double a, double b)
    {
        bool nan = double.IsNaN(a) || double.IsNaN(b);
        double aa = nan && double.IsNaN(a) ? 0 : System.Math.Abs(a), ab = nan && double.IsNaN(b) ? 0 : System.Math.Abs(b);
        double max = 0;
        if (!double.IsNaN(a) && aa > max)
            max = aa;
        if (!double.IsNaN(b) && ab > max)
            max = ab;
        if (max == double.PositiveInfinity)
            return double.PositiveInfinity;
        if (nan)
            return double.NaN;
        if (max == 0)
            return 0;
        double sum = 0, compensation = 0;
        Kahan(aa / max, ref sum, ref compensation);
        Kahan(ab / max, ref sum, ref compensation);
        return System.Math.Sqrt(sum) * max;
    }

    /// <summary><c>Math.hypot(a, b, c)</c>.</summary>
    public static double hypot(double a, double b, double c) => hypot(new[] { a, b, c });

    /// <summary><c>Math.hypot(...values)</c> (0 for no arguments).</summary>
    public static double hypot(params double[] values)
    {
        int n = values.Length;
        if (n == 0)
            return 0;
        bool nan = false;
        double max = 0;
        var abs = new double[n];
        for (int i = 0; i < n; i++)
        {
            double v = values[i];
            if (double.IsNaN(v))
            {
                nan = true;
                continue;
            }
            abs[i] = System.Math.Abs(v);
            if (abs[i] > max)
                max = abs[i];
        }
        if (max == double.PositiveInfinity)
            return double.PositiveInfinity;
        if (nan)
            return double.NaN;
        if (max == 0)
            return 0;
        double sum = 0, compensation = 0;
        for (int i = 0; i < n; i++)
            Kahan(abs[i] / max, ref sum, ref compensation);
        return System.Math.Sqrt(sum) * max;
    }

    private static void Kahan(double v, ref double sum, ref double compensation)
    {
        double summand = v * v - compensation;
        double preliminary = sum + summand;
        compensation = (preliminary - sum) - summand;
        sum = preliminary;
    }

    /// <summary><c>Math.round(x)</c> (V8's Float64Round).</summary>
    public static double round(double x)
    {
        double c = System.Math.Ceiling(x);
        return c - 0.5 <= x ? c : c - 1.0;
    }

    public static double sqrt(double x) => System.Math.Sqrt(x);
    public static double fround(double x) => (float)x;
    public static double abs(double x) => System.Math.Abs(x);
    public static double floor(double x) => System.Math.Floor(x);
    public static double ceil(double x) => System.Math.Ceiling(x);
    public static double trunc(double x) => System.Math.Truncate(x);
    /// <summary><c>Math.sign(x)</c>: −1, +1, or x itself for ±0 and NaN.</summary>
    public static double sign(double x) => x > 0 ? 1 : x < 0 ? -1 : x;
    /// <summary><c>Math.min(a, b)</c>: NaN wins, −0 &lt; +0.</summary>
    public static double min(double a, double b) => System.Math.Min(a, b);
    /// <summary><c>Math.max(a, b)</c>: NaN wins, +0 &gt; −0.</summary>
    public static double max(double a, double b) => System.Math.Max(a, b);
    public static double min(params double[] v)
    {
        double m = double.PositiveInfinity;
        foreach (var d in v)
            m = System.Math.Min(m, d);
        return m;
    }
    public static double max(params double[] v)
    {
        double m = double.NegativeInfinity;
        foreach (var d in v)
            m = System.Math.Max(m, d);
        return m;
    }
}
