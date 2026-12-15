// [malleus-kernel] Chrome-exact JavaScript numerics as a general engine utility: a native port of a web game that must
// reproduce the browser's seeded worlds bit for bit (MALLEUS's valley, villages and people from a seed) needs JS's
// Math and Array.prototype.sort exactly as Chrome computes them — not the platform libm (last-bit differences on a few %
// of inputs) and not an unstable or differently ordered sort (comparators with side effects, e.g. an rng roll, see the
// calls in another order). The implementations already live in the engine (the three.js layer's correctly rounded
// JsMath, the tsnet runtime's V8 sort); this file is the neutral entry point for native code that uses neither layer.
// Doc: docs/native/determinism.md. Check: src/Examples/Malleus `--selftest determinism` (against a Chrome dump).
namespace BdvEngine
{
    /// <summary>
    /// JavaScript <c>Math</c> exactly as Chrome (V8 ≥ 15, Chrome ≥ 150) computes it, for deterministic native ports of web
    /// code. <list type="bullet">
    /// <item>sin cos tan asin acos atan atan2 exp expm1 log log1p log2 log10 cbrt — correctly rounded (Chrome uses
    /// LLVM libc's correctly rounded functions; .NET's libm differs in the last bit on 3–40 % of inputs).</item>
    /// <item>pow — V8's <c>math::pow</c>: NaN exponent → NaN, ±1 ** ±∞ → NaN, <c>x ** 2</c> → x·x, <c>x ** 0.5</c> → √(x+0),
    /// else the platform pow (what Chrome calls on the same OS).</item>
    /// <item>hypot — V8's builtin (scaled by the largest, Kahan-compensated); round — V8's Float64Round (half up, −0
    /// kept); sign — NaN and ±0 kept. The 2- and 3-argument forms allocate nothing.</item>
    /// <item>ToInt32 / ToUint32 / imul — the ECMAScript conversions (modulo 2³², any double).</item>
    /// </list>
    /// Arithmetic (+ − × ÷, sqrt, floor, ceil, trunc, min, max, abs) is IEEE-exact in both and needs no wrapper; .NET
    /// never contracts a·b + c into a fused multiply-add.
    /// </summary>
    public static class ChromeMath
    {
        public static double Sin(double x) => ChromeLibm.sin(x);
        public static double Cos(double x) => ChromeLibm.cos(x);
        public static double Tan(double x) => ChromeLibm.tan(x);
        public static double Asin(double x) => ChromeLibm.asin(x);
        public static double Acos(double x) => ChromeLibm.acos(x);
        public static double Atan(double x) => ChromeLibm.atan(x);
        public static double Atan2(double y, double x) => ChromeLibm.atan2(y, x);
        public static double Exp(double x) => ChromeLibm.exp(x);
        public static double Expm1(double x) => ChromeLibm.expm1(x);
        public static double Log(double x) => ChromeLibm.log(x);
        public static double Log1p(double x) => ChromeLibm.log1p(x);
        public static double Log2(double x) => ChromeLibm.log2(x);
        public static double Log10(double x) => ChromeLibm.log10(x);
        public static double Cbrt(double x) => ChromeLibm.cbrt(x);

        /// <summary><c>Math.pow(x, y)</c> / <c>x ** y</c>.</summary>
        public static double Pow(double x, double y)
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

        /// <summary><c>Math.hypot(a, b)</c>.</summary>
        public static double Hypot(double a, double b)
        {
            bool nan = double.IsNaN(a) || double.IsNaN(b);
            a = System.Math.Abs(a);
            b = System.Math.Abs(b);
            if (double.IsPositiveInfinity(a) || double.IsPositiveInfinity(b))
                return double.PositiveInfinity;
            if (nan)
                return double.NaN;
            double max = a > b ? a : b;
            if (max == 0)
                return 0;
            double sum = 0, comp = 0;
            Kahan(a / max, ref sum, ref comp);
            Kahan(b / max, ref sum, ref comp);
            return System.Math.Sqrt(sum) * max;
        }

        /// <summary><c>Math.hypot(a, b, c)</c>.</summary>
        public static double Hypot(double a, double b, double c)
        {
            bool nan = double.IsNaN(a) || double.IsNaN(b) || double.IsNaN(c);
            a = System.Math.Abs(a);
            b = System.Math.Abs(b);
            c = System.Math.Abs(c);
            if (double.IsPositiveInfinity(a) || double.IsPositiveInfinity(b) || double.IsPositiveInfinity(c))
                return double.PositiveInfinity;
            if (nan)
                return double.NaN;
            double max = a;
            if (b > max)
                max = b;
            if (c > max)
                max = c;
            if (max == 0)
                return 0;
            double sum = 0, comp = 0;
            Kahan(a / max, ref sum, ref comp);
            Kahan(b / max, ref sum, ref comp);
            Kahan(c / max, ref sum, ref comp);
            return System.Math.Sqrt(sum) * max;
        }

        private static void Kahan(double v, ref double sum, ref double comp)
        {
            double summand = v * v - comp;
            double pre = sum + summand;
            comp = (pre - sum) - summand;
            sum = pre;
        }

        /// <summary><c>Math.round(x)</c> (V8 Float64Round).</summary>
        public static double Round(double x)
        {
            if (double.IsNaN(x) || double.IsInfinity(x))
                return x;
            double c = System.Math.Ceiling(x);
            return c - 0.5 > x ? c - 1 : c;
        }

        /// <summary><c>Math.sign(x)</c> (NaN, +0 and −0 returned as they are).</summary>
        public static double Sign(double x) => double.IsNaN(x) ? double.NaN : x > 0 ? 1 : x < 0 ? -1 : x;

        /// <summary>ECMAScript ToInt32 of any double (<c>x | 0</c>).</summary>
        public static int ToInt32(double x)
        {
            if (x >= int.MinValue && x <= int.MaxValue)
                return (int)x;          // fast path: truncation is the conversion
            if (double.IsNaN(x) || double.IsInfinity(x))
                return 0;
            double t = System.Math.Truncate(x) % 4294967296.0;                  // exact (fmod)
            if (t < 0)
                t += 4294967296.0;
            return unchecked((int)(uint)t);
        }

        /// <summary>ECMAScript ToUint32 of any double (<c>x &gt;&gt;&gt; 0</c>).</summary>
        public static uint ToUint32(double x) => unchecked((uint)ToInt32(x));

        /// <summary><c>Math.imul(a, b)</c>.</summary>
        public static int Imul(int a, int b) => unchecked(a * b);
    }

    /// <summary>
    /// <c>Array.prototype.sort</c> exactly as Chrome runs it (V8 ≥ ~15: binary insertion sort up to 15 elements, powersort
    /// with galloping merges above): the comparator is called with the same pairs in the same order, so a comparator with
    /// side effects (an rng roll, <c>() =&gt; r() - 0.5</c>) gives the browser's result; NaN from the comparator counts as 0.
    /// Stable. Sorts <c>a[0..n)</c> in place and returns the number of comparator calls.
    /// </summary>
    public static class ChromeSort
    {
        public static int Sort<T>(T[] a, int n, System.Func<T, T, double> cmp) => BdvEngine.Js.JsSort.SortChrome(a, n, cmp);

        /// <summary>Sort a list in place (copies through a pooled array; the list keeps its capacity).</summary>
        public static int Sort<T>(System.Collections.Generic.List<T> list, System.Func<T, T, double> cmp)
        {
            int n = list.Count;
            if (n < 2)
                return 0;
            var arr = System.Buffers.ArrayPool<T>.Shared.Rent(n);
            try
            {
                list.CopyTo(arr, 0);
                int calls = BdvEngine.Js.JsSort.SortChrome(arr, n, cmp);
                for (int i = 0; i < n; i++)
                    list[i] = arr[i];
                return calls;
            }
            finally { System.Array.Clear(arr, 0, n); System.Buffers.ArrayPool<T>.Shared.Return(arr); }
        }
    }
}
