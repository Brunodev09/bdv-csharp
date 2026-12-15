namespace BdvEngine.WebAudio.Dev;

/// <summary>
/// Test vectors for <see cref="Fdlibm"/> / <see cref="V8Math"/> against V8's <c>Math</c> (node, Chrome): a
/// deterministic mix of edge cases and random arguments per function, spread over each function's interesting
/// range (huge arguments for the trig reduction, subnormals for the logs, negative bases for pow …), and the
/// bit-exact comparison (all NaNs equal, +0 ≠ −0). Used by sketches/fdlibm_vs_v8.cs and tools/check_webaudio.cs.
/// </summary>
public static class MathRef
{
    public sealed record Func(string Name, int Arity);

    public static readonly Func[] Functions =
    {
        new("sin", 1), new("cos", 1), new("tan", 1), new("asin", 1), new("acos", 1), new("atan", 1), new("atan2", 2),
        new("sinh", 1), new("cosh", 1), new("tanh", 1), new("asinh", 1), new("acosh", 1), new("atanh", 1),
        new("exp", 1), new("expm1", 1), new("log", 1), new("log1p", 1), new("log2", 1), new("log10", 1), new("cbrt", 1),
        new("pow", 2), new("powop", 2), new("hypot", 2), new("hypot3", 3), new("sqrt", 1), new("round", 1), new("fround", 1),
    };

    public enum Impl
    {
        Fdlibm, V8Math, SystemMath
    }

    private static readonly double[] Specials =
    {
        0.0, -0.0, double.PositiveInfinity, double.NegativeInfinity, double.NaN, 1, -1, 0.5, -0.5, 2, -2, 3, 10, 100, -100,
        double.Epsilon, -double.Epsilon, 2.2250738585072014e-308, 1e-300, -1e-300, 1e300, -1e300, double.MaxValue, -double.MaxValue,
        Math.PI / 4, Math.PI / 2, Math.PI, 3 * Math.PI / 2, 2 * Math.PI, -Math.PI / 2, 1e-8, 1e-20, 0.49999999999999994, 2.5, -2.5,
        709.782712893384, 710.4758600739439, -745.1332191019411, 22, 0.9999999999999999, 1.0000000000000002, 4503599627370497,
        1e22, 1048576 * Math.PI / 2, 1e6, 8.98846567431158e+307, 0.1, 0.3, 0.7, 1.5, 0.25, -0.25,
    };

    /// <summary>The argument list for <paramref name="f"/> (interleaved for 2- and 3-argument functions).</summary>
    public static double[] Inputs(Func f, int n)
    {
        ulong s = 0x9E3779B97F4A7C15UL ^ Fnv(f.Name);
        double U()
        {
            s ^= s << 13;
            s ^= s >> 7;
            s ^= s << 17;
            return (s >> 11) * (1.0 / 9007199254740992.0);
        }
        double Mag(double lo, double hi) => Math.Pow(10, lo + (hi - lo) * U());
        double Sgn(double v) => U() < 0.5 ? v : -v;
        var a = new List<double>();
        int sp = 0;
        for (int i = 0; i < n; i++)
        {
            for (int k = 0; k < f.Arity; k++)
            {
                double v;
                if (i < Specials.Length && (f.Arity == 1 || U() < 0.5))
                    v = Specials[(i + k * 7 + sp++) % Specials.Length];
                else
                    v = f.Name switch
                    {
                        "sin" or "cos" or "tan" => U() < 0.9 ? Sgn(Mag(-9, 6.2)) : U() < 0.5 ? Sgn(Mag(6.2, 22)) : Sgn(Mag(22, 308)),
                        "asin" or "acos" or "atanh" => U() < 0.9 ? Sgn(U() < 0.5 ? Mag(-10, 0) : 1 - Mag(-16, -0.01)) : Sgn(Mag(0, 3)),
                        "acosh" => U() < 0.9 ? 1 + Mag(-12, 7) : U() < 0.5 ? Mag(7, 308) : U() * 2 - 1,
                        "exp" or "expm1" => U() < 0.7 ? Sgn(Mag(-12, 2)) : Sgn(Mag(2, 2.86)),
                        "sinh" or "cosh" or "tanh" or "asinh" or "atan" or "cbrt" => U() < 0.8 ? Sgn(Mag(-10, 3)) : Sgn(Mag(3, 308)),
                        "log" or "log2" or "log10" => U() < 0.95 ? (U() < 0.7 ? Mag(-8, 8) : Mag(-323, 308)) : -Mag(-3, 3),
                        "log1p" => U() < 0.4 ? -Mag(-16, -1e-9) : U() < 0.8 ? Sgn(Mag(-12, 0)) : Mag(0, 308),
                        "atan2" => Sgn(Mag(-6, 6)),
                        "pow" or "powop" => k == 0
                            ? (U() < 0.75 ? Mag(-3, 3) : U() < 0.5 ? -Mag(-2, 2) : Mag(-0.001, 0.001))
                            : (U() < 0.5 ? (U() - 0.5) * 40 : U() < 0.5 ? Math.Round((U() - 0.5) * 60) : Sgn(Mag(-3, 3))),
                        "hypot" or "hypot3" => Sgn(Mag(-6, 6)),
                        "sqrt" => Mag(-320, 308),
                        "round" => U() < 0.5 ? (U() - 0.5) * 2e6 : U() < 0.5 ? Math.Round((U() - 0.5) * 200) + 0.5 : Sgn(Mag(-3, 17)),
                        "fround" => Sgn(Mag(-46, 39)),
                        _ => Sgn(Mag(-6, 6)),
                    };
                a.Add(v);
            }
        }
        return a.ToArray();
    }

    private static ulong Fnv(string s)
    {
        ulong h = 1469598103934665603UL;
        foreach (char c in s)
        {
            h ^= c;
            h *= 1099511628211UL;
        }
        return h | 1;
    }

    /// <summary>The results of <paramref name="impl"/> (null when it has no such function — Fdlibm covers only
    /// what V8 computes with fdlibm).</summary>
    public static double[]? Eval(Func f, double[] x, Impl impl)
    {
        Func<double, double>? f1 = null;
        Func<double, double, double>? f2 = null;
        Func<double, double, double, double>? f3 = null;
        switch (impl)
        {
            case Impl.Fdlibm:
                f1 = f.Name switch
                {
                    "sin" => Fdlibm.sin,
                    "cos" => Fdlibm.cos,
                    "tan" => Fdlibm.tan,
                    "asin" => Fdlibm.asin,
                    "acos" => Fdlibm.acos,
                    "atan" => Fdlibm.atan,
                    "sinh" => Fdlibm.sinh,
                    "cosh" => Fdlibm.cosh,
                    "tanh" => Fdlibm.tanh,
                    "asinh" => Fdlibm.asinh,
                    "acosh" => Fdlibm.acosh,
                    "atanh" => Fdlibm.atanh,
                    "exp" => Fdlibm.exp,
                    "expm1" => Fdlibm.expm1,
                    "log" => Fdlibm.log,
                    "log1p" => Fdlibm.log1p,
                    "log2" => Fdlibm.log2,
                    "log10" => Fdlibm.log10,
                    "cbrt" => Fdlibm.cbrt,
                    _ => null,
                };
                if (f.Name == "atan2")
                    f2 = Fdlibm.atan2;
                break;
            case Impl.V8Math:
                f1 = f.Name switch
                {
                    "sin" => V8Math.sin,
                    "cos" => V8Math.cos,
                    "tan" => V8Math.tan,
                    "asin" => V8Math.asin,
                    "acos" => V8Math.acos,
                    "atan" => V8Math.atan,
                    "sinh" => V8Math.sinh,
                    "cosh" => V8Math.cosh,
                    "tanh" => V8Math.tanh,
                    "asinh" => V8Math.asinh,
                    "acosh" => V8Math.acosh,
                    "atanh" => V8Math.atanh,
                    "exp" => V8Math.exp,
                    "expm1" => V8Math.expm1,
                    "log" => V8Math.log,
                    "log1p" => V8Math.log1p,
                    "log2" => V8Math.log2,
                    "log10" => V8Math.log10,
                    "cbrt" => V8Math.cbrt,
                    "sqrt" => V8Math.sqrt,
                    "round" => V8Math.round,
                    "fround" => V8Math.fround,
                    _ => null,
                };
                if (f.Name == "atan2")
                    f2 = V8Math.atan2;
                if (f.Name is "pow" or "powop")
                    f2 = V8Math.pow;
                if (f.Name == "hypot")
                    f2 = V8Math.hypot;
                if (f.Name == "hypot3")
                    f3 = V8Math.hypot;
                break;
            case Impl.SystemMath:
                f1 = f.Name switch
                {
                    "sin" => Math.Sin,
                    "cos" => Math.Cos,
                    "tan" => Math.Tan,
                    "asin" => Math.Asin,
                    "acos" => Math.Acos,
                    "atan" => Math.Atan,
                    "sinh" => Math.Sinh,
                    "cosh" => Math.Cosh,
                    "tanh" => Math.Tanh,
                    "asinh" => Math.Asinh,
                    "acosh" => Math.Acosh,
                    "atanh" => Math.Atanh,
                    "exp" => Math.Exp,
                    "expm1" => v => Math.Exp(v) - 1,
                    "log" => Math.Log,
                    "log1p" => v => Math.Log(1 + v),
                    "log2" => Math.Log2,
                    "log10" => Math.Log10,
                    "cbrt" => Math.Cbrt,
                    "sqrt" => Math.Sqrt,
                    "round" => v => Math.Floor(v + 0.5),
                    "fround" => v => (float)v,
                    _ => null,
                };
                if (f.Name == "atan2")
                    f2 = Math.Atan2;
                if (f.Name is "pow" or "powop")
                    f2 = Math.Pow;
                if (f.Name == "hypot")
                    f2 = (p, q) => Math.Sqrt(p * p + q * q);
                if (f.Name == "hypot3")
                    f3 = (p, q, r) => Math.Sqrt(p * p + q * q + r * r);
                break;
        }
        int n = x.Length / f.Arity;
        var o = new double[n];
        if (f.Arity == 1 && f1 != null)
        for (int i = 0; i < n; i++)
            o[i] = f1(x[i]);
        else if (f.Arity == 2 && f2 != null)
        for (int i = 0; i < n; i++)
            o[i] = f2(x[2 * i], x[2 * i + 1]);
        else if (f.Arity == 3 && f3 != null)
        for (int i = 0; i < n; i++)
            o[i] = f3(x[3 * i], x[3 * i + 1], x[3 * i + 2]);
        else
            return null;
        return o;
    }

    /// <summary>Bit-identical, or both NaN (JavaScript can't tell NaNs apart).</summary>
    public static bool Same(double a, double b) =>
        BitConverter.DoubleToInt64Bits(a) == BitConverter.DoubleToInt64Bits(b) || (double.IsNaN(a) && double.IsNaN(b));

    /// <summary>FNV-1a of the arguments' bits (the stored run records it, so changed inputs are caught).</summary>
    public static string Hash(double[] v)
    {
        ulong h = 1469598103934665603UL;
        foreach (var d in v)
        {
            ulong b = (ulong)BitConverter.DoubleToInt64Bits(d);
            for (int i = 0; i < 8; i++)
            {
                h ^= (b >> (8 * i)) & 0xFF;
                h *= 1099511628211UL;
            }
        }
        return h.ToString("X16");
    }

    public static byte[] Bytes(double[] v)
    {
        var b = new byte[v.Length * 8];
        Buffer.BlockCopy(v, 0, b, 0, b.Length);
        return b;
    }

    public static double[] Doubles(byte[] b)
    {
        var v = new double[b.Length / 8];
        Buffer.BlockCopy(b, 0, v, 0, v.Length * 8);
        return v;
    }
}
