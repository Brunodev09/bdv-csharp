using System.Runtime.CompilerServices;

namespace BdvEngine;

// ─────────────────────────────────────────────────────────────────────────────────────────────────────────────
// Chrome-exact JS Math. Measured against Chrome 154 and a 200-bit reference (mpmath):
//  - sin cos tan asin acos atan2 exp expm1 log log1p log2 log10 cbrt are CORRECTLY ROUNDED in Chrome, so they are
//    correctly rounded here: a table-driven fast path (≈ 2^-70) with Ziv's rounding test, falling back to double-double
//    series (~2^-100) for the ≈ 0.05 % of inputs whose rounding is ambiguous (identical to Chrome unless the exact value
//    lies within ~2^-100 of a rounding midpoint). .NET's (Apple libm) differ from Chrome in the last bit on 3–40 % of inputs.
//  - atan, pow, sinh/cosh/tanh/asinh/acosh/atanh are not correctly rounded in Chrome (nor fdlibm): atan is the
//    correctly rounded one (closest: 0.5 % of inputs differ), pow is .NET's (0.06 % differ), the hyperbolics stay on .NET.
// (2026-11-17: BdvEngine.Core — a dedicated server's seeded worlds need the same bits; BdvEngine.Three.JsMath forwards here.)
// sin/cos/atan2/exp/log/hypot/round come from Delvehold's kernel (Kernel/KMath.cs, verified on 2 × 200k inputs).
// ─────────────────────────────────────────────────────────────────────────────────────────────────────────────
public static partial class ChromeLibm
{
    /// <summary>True (default): the transcendental functions return Chrome's exact bits (≈ 10–40 ns a call in Release,
    /// 60–150 ns in Debug builds; the rare ambiguous inputs ≈ 1–5 µs). False: .NET's libm (≈ 4–15 ns, last-bit differences
    /// from Chrome on a few % of inputs) — for hot loops that don't need bit-identical results. Environment:
    /// <c>BDV_JSMATH_FAST=1</c> starts with false.</summary>
    public static bool chromeExact = Environment.GetEnvironmentVariable("BDV_JSMATH_FAST") != "1";

    // ── fast paths ───────────────────────────────────────────────────────────────────────────────────────────
    // Table-driven evaluation in plain doubles (error-free products via FMA; tables in JsMath.Tables.cs), ≈ 2^-70
    // relative, then Ziv's rounding test: the result is returned only when the whole ±2^-64 error interval rounds to one
    // double. The rare ambiguous inputs (≈ 0.05 %) take the double-double series (…Slow). Plain locals, small methods and
    // no struct helpers, so Debug (unoptimised JIT) builds stay at ≈ 60–150 ns a call (Release ≈ 10–40 ns).

    private const double MAGIC = 6755399441055744.0;               // (v + MAGIC) − MAGIC = v rounded to an integer, |v| < 2^51
    private const double ZIV = 5.421010862427522E-20;             // 2^-64: error bound of the fast paths, relative (measured ≲ 2^-70)
    private const double TWO_M60 = 8.673617379884035E-19;           // 2^-60
    private const double L64_1 = 0.010830424696249145, L64_2 = 3.623510646634843E-19;    // ln2/64 in two parts (LN2_1/64, LN2_2/64)

    /// <summary>x − n·π/2 = rh + rl and n, for π/4 &lt; |x| ≤ 2^20 (three-part π/2, error-free products).</summary>
    private static int ReduceFast(double x, out double rh, out double rl)
    {
        double fn = (x * 0.6366197723675814 + MAGIC) - MAGIC;
        double p = fn * PIO2_1, pe = System.Math.FusedMultiplyAdd(fn, PIO2_1, -p);
        double a = x - p;                                            // exact (Sterbenz)
        if ((a >= 2.44140625E-04 || a <= -2.44140625E-04) && x <= 4096 && x >= -4096)
        {
            double c = pe + (fn * PIO2_2 + fn * PIO2_3);             // |c| ≤ 2^-40, rounding ≤ 2^-93 against |r| ≥ 2^-12
            rh = a - c;
            rl = (a - rh) - c;
        }
        else
        {
            double q = fn * PIO2_2, qe = System.Math.FusedMultiplyAdd(fn, PIO2_2, -q);
            double u = a - pe, bb = u - a, ue = (a - (u - bb)) + (-pe - bb);
            double v = u - q;
            bb = v - u;
            double ve = (u - (v - bb)) + (-q - bb);
            double lo = ue + ve - qe - fn * PIO2_3;
            rh = v + lo;
            rl = lo - (rh - v);
        }
        return (int)fn;
    }

    /// <summary>sin(r), r = rh + rl, |rh| ≤ π/4 (+ε), as hi + lo (≈ 2^-70 relative; lo not normalised): sin/cos(i/128) from
    /// the table and b = r − i/128 (|b| ≤ 1/256, exact) by short series: sin(c + b) = S + C·b + S·(cos b − 1) + C·(sin b − b).</summary>
    private static double SinR(double rh, double rl, out double lo)
    {
        double a = rh < 0 ? -rh : rh, al = rh < 0 ? -rl : rl;
        int i = (int)(a * 128 + 0.5);
        double hi;
        if (i == 0)
        {
            double a2 = a * a;
            hi = a;
            lo = al + a * a2 * (-1.0 / 6 + a2 * (1.0 / 120 + a2 * (-1.0 / 5040)));
        }
        else
        {
            var T = SC_TAB;
            int k = 4 * i;
            double b = a - i * 0.0078125, b2 = b * b, sh = T[k], ch = T[k + 2], p = ch * b;
            hi = sh + p;
            lo = (p - (hi - sh)) + System.Math.FusedMultiplyAdd(ch, b, -p) + T[k + 1] + ch * al + T[k + 3] * b
                + (sh * (b2 * (-0.5 + b2 * (1.0 / 24 + b2 * (-1.0 / 720))) - b * al)
                   + ch * (b * b2 * (-1.0 / 6 + b2 * (1.0 / 120 + b2 * (-1.0 / 5040))) - 0.5 * b2 * al));
        }
        if (rh < 0)
        {
            lo = -lo;
            return -hi;
        }
        return hi;
    }
    /// <summary>cos(r) like <see cref="SinR"/>: cos(c + b) = C − S·b + C·(cos b − 1) − S·(sin b − b).</summary>
    private static double CosR(double rh, double rl, out double lo)
    {
        double a = rh < 0 ? -rh : rh, al = rh < 0 ? -rl : rl;
        int i = (int)(a * 128 + 0.5);
        if (i == 0)
        {
            double a2 = a * a;
            lo = a2 * (-0.5 + a2 * (1.0 / 24 + a2 * (-1.0 / 720))) - a * al;
            return 1;
        }
        var T = SC_TAB;
        int k = 4 * i;
        double b = a - i * 0.0078125, b2 = b * b, sh = T[k], ch = T[k + 2], p = sh * b, hi = ch - p;
        lo = ((ch - hi) - p) - System.Math.FusedMultiplyAdd(sh, b, -p) + T[k + 3] - sh * al - T[k + 1] * b
            + (ch * (b2 * (-0.5 + b2 * (1.0 / 24 + b2 * (-1.0 / 720))) - b * al)
               - sh * (b * b2 * (-1.0 / 6 + b2 * (1.0 / 120 + b2 * (-1.0 / 5040))) - 0.5 * b2 * al));
        return hi;
    }
    /// <summary>sin(rh + rl) as a normalised double-double.</summary>
    private static double SinFast(double rh, double rl, out double lo)
    {
        double h = SinR(rh, rl, out double l), n = h + l;
        lo = l - (n - h);
        return n;
    }

    /// <summary>cos(rh + rl) as a normalised double-double.</summary>
    private static double CosFast(double rh, double rl, out double lo)
    {
        double h = CosR(rh, rl, out double l), n = h + l;
        lo = l - (n - h);
        return n;
    }

    /// <summary>atan(th + tl), |th| ≤ 1, as hi + lo: one Newton step on .NET's atan, with sin/cos from the tables.</summary>
    private static double AtanFast(double th, double tl, out double lo)
    {
        if (th < TWO_M60 && th > -TWO_M60)
        {
            lo = tl;
            return th;
        }  // atan t = t − t³/3
        double a0 = System.Math.Atan(th);
        double sh = SinFast(a0, 0, out double sl), ch = CosFast(a0, 0, out double cl);
        double num = System.Math.FusedMultiplyAdd(th, ch, -sh) + (th * cl + tl * ch - sl);
        lo = num * ch;                                               // tan(atan t − a0) = (t·c − s)/(c + t·s) ≈ (t·c − s)·c
        return a0;
    }

    /// <summary>Round hi + lo when the error interval (±2^-64·hi) cannot straddle a rounding boundary, else NaN.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double Ziv(double hi, double lo)
    {
        double e = hi * ZIV, r1 = hi + (lo + e), r2 = hi + (lo - e);
        return r1 == r2 ? r1 : double.NaN;
    }

    /// <summary>(K + s·(a + d)) for a constant K = kh + kl, |a| ≤ |kh|, rounded by Ziv's test (NaN when ambiguous).</summary>
    private static double ZivK(double kh, double kl, double a, double d)
    {
        double s = kh + a;
        return Ziv(s, (a - (s - kh)) + kl + d);
    }

    /// <summary>JS <c>Math.sin</c> (Chrome: correctly rounded).</summary>
    public static double sin(double x) => chromeExact ? Trig(x, 0) : System.Math.Sin(x);

    /// <summary>JS <c>Math.cos</c> (Chrome: correctly rounded).</summary>
    public static double cos(double x) => chromeExact ? Trig(x, 1) : System.Math.Cos(x);

    /// <summary>sin (q = 0) or cos (q = 1 = a quarter turn ahead) of x.</summary>
    private static double Trig(double x, int q)
    {
        if (!(x <= 1048576 && x >= -1048576))
            return q == 0 ? SinSlow(x) : CosSlow(x);   // NaN, ±Infinity, |x| > 2^20
        double rh, rl;
        int n = q;
        if (x <= 0.7853981633974483 && x >= -0.7853981633974483)
        {
            if (x < 1.4901161193847656E-08 && x > -1.4901161193847656E-08)
            {
                if (q == 0)
                    return x;                                // |x| < 2^-26: sin x = x − x³/6 rounds to x
                if (x < 7.450580596923828E-09 && x > -7.450580596923828E-09)
                    return 1;   // cos x = 1 − x²/2 rounds to 1
            }
            rh = x;
            rl = 0;
        }
        else
            n += ReduceFast(x, out rh, out rl);
        double lo, hi = (n & 1) == 0 ? SinR(rh, rl, out lo) : CosR(rh, rl, out lo);
        if ((n & 2) != 0)
        {
            hi = -hi;
            lo = -lo;
        }
        double e = hi * ZIV, r1 = hi + (lo + e), r2 = hi + (lo - e);
        if (r1 == r2)
            return r1;
        return q == 0 ? SinSlow(x) : CosSlow(x);
    }

    /// <summary>JS <c>Math.tan</c> (Chrome: correctly rounded).</summary>
    public static double tan(double x)
    {
        if (!chromeExact)
            return System.Math.Tan(x);
        if (!(x <= 1048576 && x >= -1048576))
            return TanSlow(x);
        if (x < 7.450580596923828E-09 && x > -7.450580596923828E-09)
            return x;     // |x| < 2^-27: tan x = x + x³/3 rounds to x
        double rh = x, rl = 0;
        int n = 0;
        if (!(x <= 0.7853981633974483 && x >= -0.7853981633974483))
            n = ReduceFast(x, out rh, out rl);
        double sh = SinFast(rh, rl, out double sl), ch = CosFast(rh, rl, out double cl);
        double nh = sh, nl = sl, dh = ch, dl = cl;
        if ((n & 1) != 0)
        {
            nh = -ch;
            nl = -cl;
            dh = sh;
            dl = sl;
        }  // −cot r
        double q = nh / dh;
        double ql = (System.Math.FusedMultiplyAdd(-q, dh, nh) + nl - q * dl) / dh;
        double e = q * (4 * ZIV), r1 = q + (ql + e), r2 = q + (ql - e);
        return r1 == r2 ? r1 : TanSlow(x);
    }

    /// <summary>JS <c>Math.atan2</c> (Chrome: correctly rounded).</summary>
    public static double atan2(double y, double x)
    {
        if (!chromeExact)
            return System.Math.Atan2(y, x);
        double ay = y < 0 ? -y : y, ax = x < 0 ? -x : x;
        // zeros, NaN, ±Infinity and extreme magnitudes (where the FMA remainder could underflow) take the slow path
        if (!(ay >= 1.0e-270 && ay <= 1.0e270 && ax >= 1.0e-270 && ax <= 1.0e270))
            return Atan2Slow(y, x);
        double r;
        if (ay <= ax)
        {
            double q = y / x, a, d;
            if (q < TWO_M60 && q > -TWO_M60)
            {
                a = q;
                d = 0;
            }
            else
                a = AtanFast(q, System.Math.FusedMultiplyAdd(-q, x, y) / x, out d);
            if (x > 0)
                r = Ziv(a, d);
            else
                r = y >= 0 ? ZivK(PI_DD.hi, PI_DD.lo, a, d) : ZivK(-PI_DD.hi, -PI_DD.lo, a, d);
        }
        else
        {
            double q = x / y, a, d;
            if (q < TWO_M60 && q > -TWO_M60)
            {
                a = q;
                d = 0;
            }
            else
                a = AtanFast(q, System.Math.FusedMultiplyAdd(-q, y, x) / y, out d);
            r = y > 0 ? ZivK(PIO2_DD.hi, PIO2_DD.lo, -a, -d) : ZivK(-PIO2_DD.hi, -PIO2_DD.lo, -a, -d);
        }
        return double.IsNaN(r) ? Atan2Slow(y, x) : r;
    }

    /// <summary>JS <c>Math.atan</c>: correctly rounded (Chrome's is not quite — it differs on ≈ 0.5 % of inputs).</summary>
    public static double atan(double x)
    {
        if (!chromeExact)
            return System.Math.Atan(x);
        if (!(x <= 1.0e270 && x >= -1.0e270))
            return AtanSlow(x);
        if (x < 7.450580596923828E-09 && x > -7.450580596923828E-09)
            return x;     // atan x = x − x³/3 rounds to x
        double r;
        if (x <= 1 && x >= -1)
        {
            double a = AtanFast(x, 0, out double d);
            r = Ziv(a, d);
        }
        else
        {
            double q = 1 / x, a, d;
            if (q < TWO_M60 && q > -TWO_M60)
            {
                a = q;
                d = 0;
            }
            else
                a = AtanFast(q, System.Math.FusedMultiplyAdd(-q, x, 1) / x, out d);
            r = x > 0 ? ZivK(PIO2_DD.hi, PIO2_DD.lo, -a, -d) : ZivK(-PIO2_DD.hi, -PIO2_DD.lo, -a, -d);
        }
        return double.IsNaN(r) ? AtanSlow(x) : r;
    }

    /// <summary>JS <c>Math.asin</c> (Chrome: correctly rounded): atan2(x, √(1 − x²)).</summary>
    public static double asin(double x)
    {
        if (!chromeExact)
            return System.Math.Asin(x);
        if (!(x < 1 && x > -1))
            return AsinSlow(x);
        if (x < 1.4901161193847656E-08 && x > -1.4901161193847656E-08)
            return x;   // asin x = x + x³/6 rounds to x
        Sqrt1mx2(x, out double ch, out double cl);
        double r, ax = x < 0 ? -x : x;
        if (ax <= ch)
        {
            double q = x / ch;
            double a = AtanFast(q, (System.Math.FusedMultiplyAdd(-q, ch, x) - q * cl) / ch, out double d);
            r = Ziv(a, d);
        }
        else
        {
            double q = ch / x;
            double a = AtanFast(q, (System.Math.FusedMultiplyAdd(-q, x, ch) + cl) / x, out double d);
            r = x > 0 ? ZivK(PIO2_DD.hi, PIO2_DD.lo, -a, -d) : ZivK(-PIO2_DD.hi, -PIO2_DD.lo, -a, -d);
        }
        return double.IsNaN(r) ? AsinSlow(x) : r;
    }

    /// <summary>JS <c>Math.acos</c> (Chrome: correctly rounded): atan2(√(1 − x²), x).</summary>
    public static double acos(double x)
    {
        if (!chromeExact)
            return System.Math.Acos(x);
        if (!(x < 1 && x > -1) || x == 0)
            return AcosSlow(x);
        Sqrt1mx2(x, out double ch, out double cl);
        double r, ax = x < 0 ? -x : x;
        if (ch <= ax)
        {
            double q = ch / x;                                       // atan(c/x), then + π when x < 0
            double a = AtanFast(q, (System.Math.FusedMultiplyAdd(-q, x, ch) + cl) / x, out double d);
            r = x > 0 ? Ziv(a, d) : ZivK(PI_DD.hi, PI_DD.lo, a, d);
        }
        else
        {
            double q = x / ch, a, d;                                 // π/2 − atan(x/c)
            if (q < TWO_M60 && q > -TWO_M60)
            {
                a = q;
                d = 0;
            }
            else
                a = AtanFast(q, (System.Math.FusedMultiplyAdd(-q, ch, x) - q * cl) / ch, out d);
            r = ZivK(PIO2_DD.hi, PIO2_DD.lo, -a, -d);
        }
        return double.IsNaN(r) ? AcosSlow(x) : r;
    }

    /// <summary>√(1 − x²) as ch + cl for |x| &lt; 1.</summary>
    private static void Sqrt1mx2(double x, out double ch, out double cl)
    {
        double p = x * x, pe = System.Math.FusedMultiplyAdd(x, x, -p);
        double d = 1 - p, dl = ((1 - d) - p) - pe;                   // 1 − x² = d + dl exactly
        double s = System.Math.Sqrt(d + dl);                         // then one Newton step: c = s + (d + dl − s²)/2s
        ch = s;
        cl = (System.Math.FusedMultiplyAdd(-s, s, d) + dl) / (2 * s);
    }

    /// <summary>JS <c>Math.exp</c> (Chrome: correctly rounded).</summary>
    public static double exp(double x)
    {
        if (!chromeExact)
            return System.Math.Exp(x);
        if (!(x >= -708 && x <= 709))
            return ExpSlow(x);             // NaN, overflow, subnormal results
        if (x < 2.7755575615628914E-17 && x > -2.7755575615628914E-17)
            return 1;   // |x| < 2^-55
        double kd = (x * 92.33248261689366 + MAGIC) - MAGIC;         // round(x·64/ln2)
        long nk = (long)kd;
        int j = (int)(nk & 63), k = (int)(nk >> 6);
        double p = kd * L64_1, pe = System.Math.FusedMultiplyAdd(kd, L64_1, -p);
        double a = x - p;                                            // exact
        double rh = a - pe, bb = rh - a, rl = (a - (rh - bb)) + (-pe - bb) - kd * L64_2;
        double r2 = rh * rh;
        // exp(rh + rl) − 1 − rh, |rh| ≤ ln2/128
        double e2 = r2 * (0.5 + rh * (1.0 / 6 + rh * (1.0 / 24 + rh * (1.0 / 120 + rh * (1.0 / 720 + rh * (1.0 / 5040))))))
            + rl * (1 + rh + 0.5 * r2);
        var T = EXP_TAB;
        double th = T[2 * j], tl = T[2 * j + 1];
        double q = th * rh, qe = System.Math.FusedMultiplyAdd(th, rh, -q);
        double s = th + q;
        double r = Ziv(s, (q - (s - th)) + qe + tl + tl * rh + th * e2);
        if (double.IsNaN(r))
            return ExpSlow(x);
        return r * BitConverter.Int64BitsToDouble((long)(k + 1023) << 52);
    }

    /// <summary>log(m) for m in [√½, √2] as hi + lo.</summary>
    private static double LogFastM(double m, out double lo)
    {
        int i = (int)(m * 64 + 0.5);                                 // 45 … 91
        var T = LOG_TAB;
        int k = 3 * i;
        double ic = T[k], lch = T[k + 1], lcl = T[k + 2];
        double ph = m * ic, pl = System.Math.FusedMultiplyAdd(m, ic, -ph);
        double rh = ph - 1;                                          // exact: r = rh + pl = m·ic − 1, |r| < 0.0112
        double q = rh * rh, qe = System.Math.FusedMultiplyAdd(rh, rh, -q);
        // log(1 + r) = r − r²/2 + r³/3 − …
        double t = rh * q * (1.0 / 3 + rh * (-1.0 / 4 + rh * (1.0 / 5 + rh * (-1.0 / 6 + rh * (1.0 / 7 + rh * (-1.0 / 8
            + rh * (1.0 / 9 + rh * (-1.0 / 10 + rh * (1.0 / 11 + rh * (-1.0 / 12))))))))));
        double s1 = lch + rh, e1 = rh - (s1 - lch);
        double hq = -0.5 * q;
        double s2 = s1 + hq, e2 = hq - (s2 - s1);
        double l = e1 + e2 + lcl + pl * (1 - rh + q) - 0.5 * qe + t;   // pl·d/dr log(1 + r) = pl/(1 + r)
        double n = s2 + l;
        lo = l - (n - s2);
        return n;
    }

    /// <summary>ln x as hi + lo for normal positive finite x (x ≠ 1 not required).</summary>
    private static double LogFast(double x, out double lo)
    {
        long bits = BitConverter.DoubleToInt64Bits(x);
        int e = (int)(bits >> 52) - 1023;
        double m = BitConverter.Int64BitsToDouble((bits & 0x000FFFFFFFFFFFFFL) | 0x3FF0000000000000L);
        if (m > 1.4142135623730951)
        {
            m *= 0.5;
            e++;
        }
        double h = LogFastM(m, out double l);
        if (e == 0)
        {
            lo = l;
            return h;
        }
        double ah = e * LN2_1, ae = System.Math.FusedMultiplyAdd(e, LN2_1, -ah);
        double s = ah + h;
        lo = (h - (s - ah)) + ae + e * LN2_2 + l;
        return s;
    }

    /// <summary>JS <c>Math.log</c> (Chrome: correctly rounded).</summary>
    public static double log(double x)
    {
        if (!chromeExact)
            return System.Math.Log(x);
        if (!(x >= 2.2250738585072014E-308 && x <= double.MaxValue) || x == 1)
            return LogSlow(x);
        double h = LogFast(x, out double l);
        double r = Ziv(h, l);
        return double.IsNaN(r) ? LogSlow(x) : r;
    }

    /// <summary>JS <c>Math.log2</c> (Chrome: correctly rounded; exact powers of two exact).</summary>
    public static double log2(double x)
    {
        if (!chromeExact)
            return System.Math.Log2(x);
        if (!(x >= 2.2250738585072014E-308 && x <= double.MaxValue))
            return Log2Slow(x);
        long bits = BitConverter.DoubleToInt64Bits(x);
        int e = (int)(bits >> 52) - 1023;
        double m = BitConverter.Int64BitsToDouble((bits & 0x000FFFFFFFFFFFFFL) | 0x3FF0000000000000L);
        if (m == 1)
            return e;
        if (m > 1.4142135623730951)
        {
            m *= 0.5;
            e++;
        }
        double h = LogFastM(m, out double l);
        double ph = h * IL2H, pl = System.Math.FusedMultiplyAdd(h, IL2H, -ph) + h * IL2L + l * IL2H;
        double r;
        if (e == 0)
            r = Ziv(ph, pl);
        else
        {
            double s = e + ph;
            r = Ziv(s, (ph - (s - e)) + pl);
        }
        return double.IsNaN(r) ? Log2Slow(x) : r;
    }

    /// <summary>JS <c>Math.log10</c> (Chrome: correctly rounded; exact powers of ten exact).</summary>
    public static double log10(double x)
    {
        if (!chromeExact)
            return System.Math.Log10(x);
        if (!(x >= 2.2250738585072014E-308 && x <= double.MaxValue) || x == 1)
            return Log10Slow(x);
        double h = LogFast(x, out double l);
        double ph = h * IL10H, pl = System.Math.FusedMultiplyAdd(h, IL10H, -ph) + h * IL10L + l * IL10H;
        double r = Ziv(ph, pl);
        return double.IsNaN(r) ? Log10Slow(x) : r;
    }

    /// <summary>JS <c>Math.log1p</c> (Chrome: correctly rounded).</summary>
    public static double log1p(double x)
    {
        if (!chromeExact)
            return System.Math.Log(1 + x);
        if (!(x > -1 && x <= 1.0e300))
            return Log1pSlow(x);
        if (x < 5.551115123125783E-17 && x > -5.551115123125783E-17)
            return x;     // |x| < 2^-54: log1p x = x − x²/2 rounds to x
        double r;
        if (x < 0.0009765625 && x > -0.0009765625)
        {
            // |x| < 2^-10: x − x²/2 + x³/3 − … with x² exact
            double q = x * x, qe = System.Math.FusedMultiplyAdd(x, x, -q), hq = -0.5 * q, s = x + hq;
            double t = x * q * (1.0 / 3 + x * (-1.0 / 4 + x * (1.0 / 5 + x * (-1.0 / 6 + x * (1.0 / 7)))));
            r = Ziv(s, (hq - (s - x)) - 0.5 * qe + t);
            return double.IsNaN(r) ? Log1pSlow(x) : r;
        }
        double uh = 1 + x, bb = uh - 1, ul = (1 - (uh - bb)) + (x - bb);  // 1 + x = uh + ul exactly
        double h = LogFast(uh, out double l);
        r = Ziv(h, l + ul / uh);
        return double.IsNaN(r) ? Log1pSlow(x) : r;
    }

    /// <summary>JS <c>Math.cbrt</c> (Chrome: correctly rounded): a Newton step on .NET's cbrt with an exact residual.</summary>
    public static double cbrt(double x)
    {
        if (!chromeExact)
            return System.Math.Cbrt(x);
        double ax = x < 0 ? -x : x;
        if (!(ax >= 1e-290 && ax <= 1e290))
            return CbrtSlow(x);
        double y = System.Math.Cbrt(ax);
        double y2 = y * y, y2e = System.Math.FusedMultiplyAdd(y, y, -y2);
        double y3 = y2 * y, y3e = System.Math.FusedMultiplyAdd(y2, y, -y3);
        double d = ((ax - y3) - y3e) - y2e * y;                     // x − y³ (ax − y3 exact)
        double c = d / (3 * y2);
        double e = y * 1.2924697071141057E-26, r1 = y + (c + e), r2 = y + (c - e);   // 2^-86
        if (r1 != r2)
            return CbrtSlow(x);
        return x < 0 ? -r1 : r1;
    }

    private readonly struct DD
    {
        public readonly double hi, lo;
        public DD(double hi, double lo)
        {
            this.hi = hi;
            this.lo = lo;
        }
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static DD D(double a) => new(a, 0);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static DD H(ulong hi, ulong lo) => new(BitConverter.UInt64BitsToDouble(hi), BitConverter.UInt64BitsToDouble(lo));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static DD TwoSum(double a, double b)
    {
        double s = a + b, bb = s - a, e = (a - (s - bb)) + (b - bb);
        return new(s, e);
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static DD QuickTwoSum(double a, double b)
    {
        double s = a + b;
        return new(s, b - (s - a));
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static DD TwoProd(double a, double b)
    {
        double p = a * b;
        return new(p, System.Math.FusedMultiplyAdd(a, b, -p));
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static DD Add(DD a, DD b)
    {
        var s = TwoSum(a.hi, b.hi);
        var t = TwoSum(a.lo, b.lo);
        var u = QuickTwoSum(s.hi, s.lo + t.hi);
        return QuickTwoSum(u.hi, u.lo + t.lo);
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static DD Add(DD a, double b)
    {
        var s = TwoSum(a.hi, b);
        return QuickTwoSum(s.hi, s.lo + a.lo);
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static DD Neg(DD a) => new(-a.hi, -a.lo);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static DD Sub(DD a, DD b) => Add(a, Neg(b));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static DD Mul(DD a, DD b)
    {
        var p = TwoProd(a.hi, b.hi);
        return QuickTwoSum(p.hi, p.lo + (a.hi * b.lo + a.lo * b.hi));
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static DD Mul(DD a, double b)
    {
        var p = TwoProd(a.hi, b);
        return QuickTwoSum(p.hi, p.lo + a.lo * b);
    }
    private static DD Div(DD a, DD b)
    {
        double q1 = a.hi / b.hi;
        var r = Sub(a, Mul(b, q1));
        double q2 = r.hi / b.hi;
        r = Sub(r, Mul(b, q2));
        double q3 = r.hi / b.hi;
        return Add(QuickTwoSum(q1, q2), q3);
    }
    /// <summary>√a in double-double (one Newton step on the libm estimate).</summary>
    private static DD Sqrt(DD a)
    {
        if (a.hi <= 0)
            return D(0);
        double s = System.Math.Sqrt(a.hi);
        var e = Sub(a, TwoProd(s, s));
        return QuickTwoSum(s, e.hi / (2 * s));
    }

    // π/2 in four parts (212 bits), π and π/2 as double-doubles, ln2 in three parts, 1/k! (k = 0..40) as double-doubles
    private static readonly double PIO2_1 = BitConverter.UInt64BitsToDouble(0x3FF921FB54442D18), PIO2_2 = BitConverter.UInt64BitsToDouble(0x3C91A62633145C07),
        PIO2_3 = BitConverter.UInt64BitsToDouble(0xB91F1976B7ED8FBC), PIO2_4 = BitConverter.UInt64BitsToDouble(0x35B4CF98E804177D);
    private static readonly DD PI_DD = H(0x400921FB54442D18, 0x3CA1A62633145C07), PIO2_DD = H(0x3FF921FB54442D18, 0x3C91A62633145C07);
    private static readonly double LN2_1 = BitConverter.UInt64BitsToDouble(0x3FE62E42FEFA39EF), LN2_2 = BitConverter.UInt64BitsToDouble(0x3C7ABC9E3B39803F),
        LN2_3 = BitConverter.UInt64BitsToDouble(0x3907B57A079A1934);
    private static readonly DD LN2_DD = H(0x3FE62E42FEFA39EF, 0x3C7ABC9E3B39803F);
    private static readonly DD LN10_DD = H(0x40026BB1BBB55516, 0xBCAF48AD494EA3E9);
    private static readonly DD[] INVFACT =
    {
        H(0x3FF0000000000000, 0x0000000000000000), H(0x3FF0000000000000, 0x0000000000000000), H(0x3FE0000000000000, 0x0000000000000000),
        H(0x3FC5555555555555, 0x3C65555555555555), H(0x3FA5555555555555, 0x3C45555555555555), H(0x3F81111111111111, 0x3C01111111111111),
        H(0x3F56C16C16C16C17, 0xBBEF49F49F49F49F), H(0x3F2A01A01A01A01A, 0x3B6A01A01A01A01A), H(0x3EFA01A01A01A01A, 0x3B3A01A01A01A01A),
        H(0x3EC71DE3A556C734, 0xBB6C154F8DDC6C00), H(0x3E927E4FB7789F5C, 0x3B3CBBC05B4FA99A), H(0x3E5AE64567F544E4, 0xBAFC062E06D1F209),
        H(0x3E21EED8EFF8D898, 0xBAC2AEC959E14C06), H(0x3DE6124613A86D09, 0x3A8F28E0CC748EBE), H(0x3DA93974A8C07C9D, 0x3A305D6F8A2EFD1F),
        H(0x3D6AE7F3E733B81F, 0x39E1D8656B0EE8CB), H(0x3D2AE7F3E733B81F, 0x39A1D8656B0EE8CB), H(0x3CE952C77030AD4A, 0x398AC981465DDC6C),
        H(0x3CA6827863B97D97, 0x394EEC01221A8B0B), H(0x3C62F49B46814157, 0x38F2650F61DBDCB4), H(0x3C1E542BA4020225, 0x387EA72B4AFE3C2F),
        H(0x3BD71B8EF6DCF572, 0xB87D043AE40C4647), H(0x3B90CE396DB7F853, 0xB83AEBCDBD20331C), H(0x3B4761B41316381A, 0xB7D3423C7D91404F),
        H(0x3AFF2CF01972F578, 0xB789ADA5FCC1AB14), H(0x3AB3F3CCDD165FA9, 0xB7458DDADF344487), H(0x3A688E85FC6A4E5A, 0xB7071C37EBD16540),
        H(0x3A1D1AB1C2DCCEA3, 0x36A054D0C78AEA14), H(0x39D0A18A2635085D, 0x366B9E2E28E1AA54), H(0x398259F98B4358AD, 0x362EAF8C39DD9BC5),
        H(0x3933932C5047D60E, 0x35D832B7B530A627), H(0x38E434D2E783F5BC, 0x3580B87B91BE9AFF), H(0x389434D2E783F5BC, 0x3530B87B91BE9AFF),
        H(0x3843981254DD0D52, 0xB4E2B1F4C8015A2F), H(0x37F2710231C0FD7A, 0x3473F8A2B4AF9D6B), H(0x37A0DC59C716D91F, 0x343419E3FAD3F031),
        H(0x374DF983290C2CA9, 0x33D5835C6895393B), H(0x36F9EC8D1C94E85B, 0xB36670E9D4784EC6), H(0x36A5D4ACB9C0C3AB, 0xB326EC2C8F5B13B2),
        H(0x3651E99449A4BACE, 0xB2DFEFBB89514B3C), H(0x35FCA8ED42A12AE3, 0x31FA07244ABAD2AB),
    };
    /// <summary>1/(2k+1) as double-doubles (log series).</summary>
    private static readonly DD[] INVODD = Enumerable.Range(0, 40).Select(k => Div(D(1), D(2 * k + 1))).ToArray();

    /// <summary>sin(r), cos(r) for |r| ≲ 0.8 (Taylor in double-double).</summary>
    private static void SinCosDD(DD r, out DD sn, out DD cs)
    {
        var r2 = Mul(r, r);
        var s = INVFACT[31];
        s = Neg(s);
        for (int k = 14; k >= 0; k--)
        {
            var c = INVFACT[2 * k + 1];
            s = Add(Mul(s, r2), (k & 1) == 1 ? Neg(c) : c);
        }
        sn = Mul(s, r);
        var t = INVFACT[32];
        for (int k = 15; k >= 0; k--)
        {
            var c = INVFACT[2 * k];
            t = Add(Mul(t, r2), (k & 1) == 1 ? Neg(c) : c);
        }
        cs = t;
    }

    /// <summary>x − n·π/2 in double-double and n mod 4, for |x| ≤ 2^40.</summary>
    private static int ReducePio2(double x, out DD r)
    {
        if (System.Math.Abs(x) <= 0.7853981633974483)
        {
            r = D(x);
            return 0;
        }
        double fn = System.Math.Round(x * 0.6366197723675814);
        r = Add(D(x), Neg(TwoProd(fn, PIO2_1)));
        r = Sub(r, TwoProd(fn, PIO2_2));
        r = Sub(r, TwoProd(fn, PIO2_3));
        r = Add(r, -fn * PIO2_4);
        return (int)((long)fn & 3);
    }

    /// <summary>JS <c>Math.sin</c> (Chrome: correctly rounded).</summary>
    private static double SinSlow(double x)
    {
        if (!chromeExact)
            return System.Math.Sin(x);
        if (double.IsNaN(x) || double.IsInfinity(x))
            return double.NaN;
        if (x == 0)
            return x;
        if (System.Math.Abs(x) > 1e12)
            return System.Math.Sin(x);
        int n = ReducePio2(x, out var r);
        SinCosDD(r, out var s, out var c);
        return n switch
        {
            0 => s.hi,
            1 => c.hi,
            2 => -s.hi,
            _ => -c.hi
        };
    }

    /// <summary>JS <c>Math.cos</c> (Chrome: correctly rounded).</summary>
    private static double CosSlow(double x)
    {
        if (!chromeExact)
            return System.Math.Cos(x);
        if (double.IsNaN(x) || double.IsInfinity(x))
            return double.NaN;
        if (System.Math.Abs(x) > 1e12)
            return System.Math.Cos(x);
        int n = ReducePio2(x, out var r);
        SinCosDD(r, out var s, out var c);
        return n switch
        {
            0 => c.hi,
            1 => -s.hi,
            2 => -c.hi,
            _ => s.hi
        };
    }

    /// <summary>JS <c>Math.tan</c> (Chrome: correctly rounded).</summary>
    private static double TanSlow(double x)
    {
        if (!chromeExact)
            return System.Math.Tan(x);
        if (double.IsNaN(x) || double.IsInfinity(x))
            return double.NaN;
        if (x == 0)
            return x;
        if (System.Math.Abs(x) > 1e12)
            return System.Math.Tan(x);
        int n = ReducePio2(x, out var r);
        SinCosDD(r, out var s, out var c);
        return ((n & 1) == 0 ? Div(s, c) : Neg(Div(c, s))).hi;
    }

    /// <summary>atan(t) for |t| ≤ 1 (+ε) in double-double: one Newton step on tan from the libm estimate.</summary>
    private static DD AtanDD(DD t)
    {
        double a0 = System.Math.Atan(t.hi);
        SinCosDD(D(a0), out var s, out var c);
        var num = Sub(Mul(t, c), s);
        return Add(D(a0), Mul(num, c));
    }

    /// <summary>atan2 of double-double arguments (finite, not both zero), in double-double.</summary>
    private static DD Atan2DD(DD y, DD x)
    {
        DD r;
        if (System.Math.Abs(y.hi) <= System.Math.Abs(x.hi))
        {
            r = AtanDD(Div(y, x));
            if (x.hi < 0)
                r = y.hi >= 0 ? Add(r, PI_DD) : Sub(r, PI_DD);
        }
        else
        {
            var a = AtanDD(Div(x, y));
            r = y.hi > 0 ? Sub(PIO2_DD, a) : Sub(Neg(PIO2_DD), a);
        }
        return r;
    }

    /// <summary>JS <c>Math.atan2</c> (Chrome: correctly rounded).</summary>
    private static double Atan2Slow(double y, double x)
    {
        if (!chromeExact)
            return System.Math.Atan2(y, x);
        if (double.IsNaN(x) || double.IsNaN(y))
            return double.NaN;
        double pi = PI_DD.hi, pio2 = PIO2_DD.hi;
        if (y == 0)
        {
            if (x > 0 || (x == 0 && !double.IsNegative(x)))
                return y;
            return double.IsNegative(y) ? -pi : pi;
        }
        if (x == 0)
            return y > 0 ? pio2 : -pio2;
        if (double.IsInfinity(x))
        {
            if (double.IsInfinity(y))
                return x > 0 ? (y > 0 ? pio2 / 2 : -pio2 / 2) : (y > 0 ? 3 * pio2 / 2 : -3 * pio2 / 2);
            return x > 0 ? (y > 0 ? 0.0 : -0.0) : (y > 0 ? pi : -pi);
        }
        if (double.IsInfinity(y))
            return y > 0 ? pio2 : -pio2;
        return Atan2DD(D(y), D(x)).hi;
    }

    /// <summary>JS <c>Math.asin</c> (Chrome: correctly rounded): atan2(x, √(1 − x²)) in double-double.</summary>
    private static double AsinSlow(double x)
    {
        if (!chromeExact)
            return System.Math.Asin(x);
        if (double.IsNaN(x) || x > 1 || x < -1)
            return double.NaN;
        if (x == 0)
            return x;
        if (x == 1)
            return PIO2_DD.hi;
        if (x == -1)
            return -PIO2_DD.hi;
        var c = Sqrt(Sub(D(1), TwoProd(x, x)));
        return Atan2DD(D(x), c).hi;
    }

    /// <summary>JS <c>Math.acos</c> (Chrome: correctly rounded): atan2(√(1 − x²), x) in double-double.</summary>
    private static double AcosSlow(double x)
    {
        if (!chromeExact)
            return System.Math.Acos(x);
        if (double.IsNaN(x) || x > 1 || x < -1)
            return double.NaN;
        if (x == 1)
            return 0;
        if (x == -1)
            return PI_DD.hi;
        if (x == 0)
            return PIO2_DD.hi;
        var s = Sqrt(Sub(D(1), TwoProd(x, x)));
        return Atan2DD(s, D(x)).hi;
    }

    /// <summary>exp(x) as a double-double (normal range).</summary>
    private static DD ExpDD(double x)
    {
        double fk = System.Math.Round(x * 1.4426950408889634);
        var r = Add(D(x), Neg(TwoProd(fk, LN2_1)));
        r = Sub(r, TwoProd(fk, LN2_2));
        r = Add(r, -fk * LN2_3);
        var s = INVFACT[27];
        for (int i = 26; i >= 0; i--)
            s = Add(Mul(s, r), INVFACT[i]);
        int k = (int)fk;
        return new DD(System.Math.ScaleB(s.hi, k), System.Math.ScaleB(s.lo, k));
    }

    /// <summary>JS <c>Math.exp</c> (Chrome: correctly rounded; subnormal results may double-round).</summary>
    private static double ExpSlow(double x)
    {
        if (!chromeExact)
            return System.Math.Exp(x);
        if (double.IsNaN(x))
            return x;
        if (x > 709.782712893384)
            return double.PositiveInfinity;
        if (x < -745.1332191019412)
            return 0;
        if (x == 0)
            return 1;
        return ExpDD(x).hi;
    }

    /// <summary>JS <c>Math.expm1</c> (Chrome: correctly rounded).</summary>
    public static double expm1(double x)
    {
        if (!chromeExact)
            return System.Math.Exp(x) - 1;
        if (double.IsNaN(x))
            return x;
        if (x == 0)
            return x;
        if (x > 709.782712893384)
            return double.PositiveInfinity;
        if (x < -40)
            return -1;
        if (System.Math.Abs(x) < 0.5)
        {
            // Σ_{k≥1} x^k / k! directly (no cancellation)
            var dx = D(x);
            var s = INVFACT[27];
            for (int i = 26; i >= 1; i--)
                s = Add(Mul(s, dx), INVFACT[i]);
            return Mul(s, dx).hi;
        }
        return Add(ExpDD(x), -1.0).hi;
    }

    /// <summary>log(x) for normal positive x, in double-double.</summary>
    private static DD LogDD(double x)
    {
        if (x >= 0.5 && x <= 2)
        {
            double f = x - 1.0;                                 // exact (Sterbenz)
            var s = Div(D(f), TwoSum(2.0, f));                 // f / (2 + f)
            var s2 = Mul(s, s);
            var acc = INVODD[39];
            for (int k = 38; k >= 0; k--)
                acc = Add(Mul(acc, s2), INVODD[k]);
            return Mul(Mul(acc, s), 2.0);                       // 2·atanh(s)
        }
        double y0 = System.Math.Log(x);
        var e = ExpDD(y0);
        var d = Div(Sub(D(x), e), e);
        return Add(D(y0), d);
    }

    /// <summary>JS <c>Math.log</c> (Chrome: correctly rounded).</summary>
    private static double LogSlow(double x)
    {
        if (!chromeExact)
            return System.Math.Log(x);
        if (double.IsNaN(x) || x < 0)
            return double.NaN;
        if (x == 0)
            return double.NegativeInfinity;
        if (double.IsPositiveInfinity(x))
            return x;
        if (x == 1)
            return 0;
        if (x < 2.2250738585072014E-308)
            return System.Math.Log(x);   // subnormal
        return LogDD(x).hi;
    }

    /// <summary>JS <c>Math.log2</c> (Chrome: correctly rounded; exact powers of two exact).</summary>
    private static double Log2Slow(double x)
    {
        if (!chromeExact)
            return System.Math.Log2(x);
        if (double.IsNaN(x) || x < 0)
            return double.NaN;
        if (x == 0)
            return double.NegativeInfinity;
        if (double.IsPositiveInfinity(x))
            return x;
        if (x < 2.2250738585072014E-308)
            return System.Math.Log2(x);
        int e = System.Math.ILogB(x);
        double m = System.Math.ScaleB(x, -e);                  // [1, 2)
        if (m == 1)
            return e;
        if (m > 1.4142135623730951)
        {
            m *= 0.5;
            e++;
        }          // m in (0.7, 1.41]: log(m) small
        return Add(Div(LogDD(m), LN2_DD), (double)e).hi;
    }

    /// <summary>JS <c>Math.log10</c> (Chrome: correctly rounded).</summary>
    private static double Log10Slow(double x)
    {
        if (!chromeExact)
            return System.Math.Log10(x);
        if (double.IsNaN(x) || x < 0)
            return double.NaN;
        if (x == 0)
            return double.NegativeInfinity;
        if (double.IsPositiveInfinity(x))
            return x;
        if (x < 2.2250738585072014E-308)
            return System.Math.Log10(x);
        int e = System.Math.ILogB(x);
        double m = System.Math.ScaleB(x, -e);
        if (m > 1.4142135623730951)
        {
            m *= 0.5;
            e++;
        }
        var l = Add(LogDD(m), Mul(LN2_DD, (double)e));          // ln x
        var r = Div(l, LN10_DD);
        // exact powers of ten come out exact
        double rr = r.hi, ri = System.Math.Round(rr);
        if (rr != ri && System.Math.Abs(rr - ri) < 1e-14 && ri >= 0 && ri <= 22 && x == System.Math.Pow(10, ri))
            return ri;
        return rr;
    }

    /// <summary>JS <c>Math.log1p</c> (Chrome: correctly rounded).</summary>
    private static double Log1pSlow(double x)
    {
        if (!chromeExact)
            return System.Math.Log(1 + x);
        if (double.IsNaN(x) || x < -1)
            return double.NaN;
        if (x == -1)
            return double.NegativeInfinity;
        if (double.IsPositiveInfinity(x))
            return x;
        if (x == 0)
            return x;
        if (System.Math.Abs(x) < 0.25)
        {
            // 2·atanh(x / (2 + x)) with the quotient in double-double (no rounding of 1 + x)
            var s = Div(D(x), TwoSum(2.0, x));
            var s2 = Mul(s, s);
            var acc = INVODD[39];
            for (int k = 38; k >= 0; k--)
                acc = Add(Mul(acc, s2), INVODD[k]);
            return Mul(Mul(acc, s), 2.0).hi;
        }
        var u = TwoSum(1.0, x);                                 // 1 + x exactly as a double-double
        var l = LogDD(u.hi);
        return Add(l, u.lo / u.hi).hi;                          // log(hi + lo) = log(hi) + lo/hi (+ O(2^-106))
    }

    /// <summary>JS <c>Math.cbrt</c> (Chrome: correctly rounded): a double-double Newton step on the libm estimate.</summary>
    private static double CbrtSlow(double x)
    {
        if (!chromeExact)
            return System.Math.Cbrt(x);
        if (double.IsNaN(x) || double.IsInfinity(x) || x == 0)
            return x;
        double ax = System.Math.Abs(x);
        if (ax < 1e-290 || ax > 1e290)
            return System.Math.Cbrt(x);
        double y = System.Math.Cbrt(ax);
        var y3 = Mul(TwoProd(y, y), y);
        var corr = Div(Sub(D(ax), y3), Mul(TwoProd(y, y), 3.0));   // (x − y³) / 3y²
        var r = Add(D(y), corr);
        return x < 0 ? -r.hi : r.hi;
    }

    /// <summary>JS <c>Math.atan</c>: double-double, correctly rounded (Chrome's atan is not quite — it differs from this on
    /// ≈ 0.5 % of inputs, from .NET's on ≈ 1.7 %).</summary>
    private static double AtanSlow(double x)
    {
        if (!chromeExact)
            return System.Math.Atan(x);
        if (double.IsNaN(x))
            return x;
        if (x == 0)
            return x;
        if (double.IsInfinity(x))
            return x > 0 ? PIO2_DD.hi : -PIO2_DD.hi;
        if (System.Math.Abs(x) <= 1)
            return AtanDD(D(x)).hi;
        var a = AtanDD(Div(D(1), D(x)));
        return (x > 0 ? Sub(PIO2_DD, a) : Sub(Neg(PIO2_DD), a)).hi;
    }

    /// <summary>JS <c>Math.pow</c> / <c>**</c>: .NET's (Apple libm) is the closest to Chrome's (≈ 0.06 % of inputs differ in
    /// the last bit), with JS's NaN rules (<c>1 ** ±Infinity</c> and <c>(±1) ** NaN</c> are NaN in JS).</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public static double pow(double x, double y) => y == 2 ? x * x : PowSlow(x, y);   // y = 2: the correctly rounded square (V8's fdlibm pow special-cases it the same way)
    private static double PowSlow(double x, double y)
    {
        // fdlibm's (V8's) other exact special cases: y = ±1 and y = 0.5 for x ≥ +0
        if (y == 1)
            return x;
        if (y == -1)
            return 1 / x;
        if (y == 0.5 && x >= 0 && !double.IsNegative(x))
            return System.Math.Sqrt(x);
        if (double.IsNaN(y))
            return double.NaN;
        if (double.IsInfinity(y) && (x == 1 || x == -1))
            return double.NaN;
        return System.Math.Pow(x, y);
    }
}
