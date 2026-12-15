using System.Globalization;

namespace BdvEngine.Dom.Css;

// ═══════════════════════════════════════════════════════════════════════════════
//  calc() / lengths
// ═══════════════════════════════════════════════════════════════════════════════

/// <summary>A specified numeric expression: a single dimension, or a calc()/min()/max()/clamp() tree.</summary>
internal abstract class CNode
{
    /// <summary>Single value fast path (most declarations: <c>12px</c>, <c>50%</c>, <c>1.5em</c>).</summary>
    public static CVal Val(double v, string unit) => new(v, unit);
}

internal sealed class CVal : CNode
{
    public readonly double V;
    public readonly string Unit;      // "" number, "%" percentage, "px", "em", "deg", "s", …
    public CVal(double v, string unit)
    {
        V = v;
        Unit = unit;
    }
}

internal sealed class COp : CNode
{
    public readonly char Op; public readonly CNode A, B;
    public COp(char op, CNode a, CNode b)
    {
        Op = op;
        A = a;
        B = b;
    }
}

internal sealed class CFn : CNode
{
    public readonly string Fn; public readonly CNode[] Args;
    public CFn(string fn, CNode[] args)
    {
        Fn = fn;
        Args = args;
    }
}

/// <summary>Context for resolving relative units.</summary>
internal readonly struct UnitCtx
{
    public readonly float FontSize, RootFontSize, VpW, VpH;
    /// <summary>[dom-layout] The element's (font-resolved) style for ch / ex; null: the 0.5em approximation.</summary>
    public readonly ComputedStyle? Font;
    public UnitCtx(float fs, float rfs, float vw, float vh, ComputedStyle? font = null)
    {
        FontSize = fs;
        RootFontSize = rfs;
        VpW = vw;
        VpH = vh;
        Font = font;
    }
}

/// <summary>A computed calc expression that still depends on the percentage basis (min(10px, 50%) …).</summary>
internal abstract class CalcTree
{
    public abstract float Eval(float basis);
}

internal sealed class CalcLeaf : CalcTree
{
    public readonly float Px, Pct;
    public CalcLeaf(float px, float pct)
    {
        Px = px;
        Pct = pct;
    }
    public override float Eval(float basis) => Px + basis * Pct / 100f;
}

internal sealed class CalcFn : CalcTree
{
    public readonly string Fn; public readonly CalcTree[] Args;
    public CalcFn(string fn, CalcTree[] args)
    {
        Fn = fn;
        Args = args;
    }
    public override float Eval(float basis)
    {
        switch (Fn)
        {
            case "min":
                {
                    float m = float.PositiveInfinity;
                    foreach (var a in Args)
                        m = MathF.Min(m, a.Eval(basis));
                    return m;
                }
            case "max":
                {
                    float m = float.NegativeInfinity;
                    foreach (var a in Args)
                        m = MathF.Max(m, a.Eval(basis));
                    return m;
                }
            case "clamp":
                return MathF.Max(Args[0].Eval(basis), MathF.Min(Args[1].Eval(basis), Args[2].Eval(basis)));
            case "+":
                return Args[0].Eval(basis) + Args[1].Eval(basis);
            case "-":
                return Args[0].Eval(basis) - Args[1].Eval(basis);
            case "abs":
                return MathF.Abs(Args[0].Eval(basis));
            default:
                return Args.Length > 0 ? Args[0].Eval(basis) : 0;
        }
    }
}

internal sealed class CalcScale : CalcTree
{
    public readonly CalcTree A; public readonly float K;
    public CalcScale(CalcTree a, float k)
    {
        A = a;
        K = k;
    }
    public override float Eval(float basis) => A.Eval(basis) * K;
}

internal enum LU : byte
{
    Px, Pct, Calc, Auto, None, MinContent, MaxContent, FitContent, Normal, Stretch, Content
}

/// <summary>A computed length-percentage (or a keyword): <c>Resolve(basis)</c> gives pixels.</summary>
internal readonly struct Len : IEquatable<Len>
{
    public readonly LU Unit;
    public readonly float Px, Pct;
    public readonly CalcTree? Tree;

    public Len(LU unit, float px = 0, float pct = 0, CalcTree? tree = null)
    {
        Unit = unit;
        Px = px;
        Pct = pct;
        Tree = tree;
    }

    public static readonly Len Zero = new(LU.Px, 0), Auto = new(LU.Auto), None = new(LU.None), Normal = new(LU.Normal);
    public static Len Pixels(float v) => new(LU.Px, v);
    public static Len Percent(float p) => new(LU.Pct, 0, p);

    public bool IsAuto => Unit == LU.Auto;
    public bool IsNone => Unit == LU.None;
    public bool IsPx => Unit == LU.Px;
    /// <summary>Has a percentage part (depends on the containing block).</summary>
    public bool HasPercent => Unit == LU.Pct || (Unit == LU.Calc && (Pct != 0 || Tree != null));
    public bool IsLength => Unit is LU.Px or LU.Pct or LU.Calc;
    public bool IsKeyword => !IsLength;

    /// <summary>Pixels for a percentage basis (an unknown / indefinite basis → percentages count 0).</summary>
    public float Resolve(float basis)
    {
        if (float.IsNaN(basis) || float.IsInfinity(basis))
            basis = 0;
        return Unit switch
        {
            LU.Px => Px,
            LU.Pct => basis * Pct / 100f,
            LU.Calc => Tree != null ? Tree.Eval(basis) : Px + basis * Pct / 100f,
            _ => 0,
        };
    }

    public bool Equals(Len o) => Unit == o.Unit && Px == o.Px && Pct == o.Pct && ReferenceEquals(Tree, o.Tree);
    public override bool Equals(object? obj) => obj is Len l && Equals(l);
    public override int GetHashCode() => HashCode.Combine(Unit, Px, Pct);
    public static bool operator ==(Len a, Len b) => a.Equals(b);
    public static bool operator !=(Len a, Len b) => !a.Equals(b);

    public override string ToString() => Unit switch
    {
        LU.Px => Fmt(Px) + "px",
        LU.Pct => Fmt(Pct) + "%",
        LU.Calc => Tree != null ? "calc(…)" : Pct == 0 ? Fmt(Px) + "px" : $"calc({Fmt(Pct)}% + {Fmt(Px)}px)",
        LU.Auto => "auto",
        LU.None => "none",
        LU.MinContent => "min-content",
        LU.MaxContent => "max-content",
        LU.FitContent => "fit-content",
        LU.Normal => "normal",
        LU.Stretch => "stretch",
        LU.Content => "content",
        _ => "",
    };

    /// <summary>A number the way Chrome serialises CSS values: 6 significant digits, exponent form below 1e-4
    /// (<c>0.672808</c>, <c>254.444</c>, <c>1.10902e-05</c>).</summary>
    internal static string Fmt(float v)
    {
        if (v == 0)
            return "0";
        var s = ((double)v).ToString("G6", CultureInfo.InvariantCulture);
        int e = s.IndexOf('E');
        if (e < 0)
            return s;
        // G6 → JS-style exponent ("1.10902E-05" → "1.10902e-05"); large values keep their digits like Chrome
        double d = v;
        if (Math.Abs(d) >= 1)
            return d.ToString("0.#####", CultureInfo.InvariantCulture);
        return s[..e] + "e" + s[(e + 1)..];
    }
}

/// <summary>Numeric expression parsing and evaluation.</summary>
internal static class Calc
{
    /// <summary>Parse one numeric component (dimension / percentage / number / calc-like function).</summary>
    public static CNode? Parse(List<Token> t, int s, int e)
    {
        while (s < e && t[s].Type == Tk.Whitespace)
            s++;
        while (e > s && t[e - 1].Type == Tk.Whitespace)
            e--;
        if (s >= e)
            return null;
        var tk = t[s];
        if (e - s == 1)
        {
            return tk.Type switch
            {
                Tk.Number => new CVal(tk.Num, ""),
                Tk.Percentage => new CVal(tk.Num, "%"),
                Tk.Dimension => new CVal(tk.Num, tk.Text),
                Tk.Ident => tk.Text.ToLowerInvariant() switch { "pi" => new CVal(Math.PI, ""), "e" => new CVal(Math.E, ""), "infinity" => new CVal(double.PositiveInfinity, ""), _ => null },
                _ => null,
            };
        }
        if (tk.Type == Tk.Function && TokenStream.SkipBlock(t, s, e) == e)
        {
            string fn = tk.Text;
            if (fn is "calc" or "-webkit-calc")
                return Sum(t, s + 1, e - 1);
            if (fn is "min" or "max" or "clamp" or "abs" or "sign" or "round" or "mod" or "rem" or "sqrt" or "pow" or "sin" or "cos" or "tan")
            {
                var args = new List<CNode>();
                foreach (var (a, b) in TokenStream.SplitCommas(t, s + 1, e - 1))
                {
                    var n = Sum(t, a, b);
                    if (n == null)
                        return null;
                    args.Add(n);
                }
                if (fn == "clamp" && args.Count != 3)
                    return null;
                return new CFn(fn, args.ToArray());
            }
        }
        if (tk.Type == Tk.LParen && TokenStream.SkipBlock(t, s, e) == e)
            return Sum(t, s + 1, e - 1);
        return null;
    }

    // sum := product (('+' | '-') product)*  — '+'/'-' must be surrounded by white space (CSS rule), but numbers like
    // "-2px" arrive as negative tokens so splitting on whitespace-separated delimiters is correct
    private static CNode? Sum(List<Token> t, int s, int e)
    {
        var terms = new List<(char op, int s, int e)>();
        int depth = 0, st = s;
        char pending = '+';
        for (int i = s; i < e; i++)
        {
            var ty = t[i].Type;
            if (ty is Tk.Function or Tk.LParen)
                depth++;
            else if (ty == Tk.RParen)
                depth--;
            else if (depth == 0 && (t[i].IsDelim('+') || t[i].IsDelim('-')))
            {
                terms.Add((pending, st, i));
                pending = t[i].Text[0];
                st = i + 1;
            }
        }
        terms.Add((pending, st, e));
        CNode? acc = null;
        foreach (var (op, a, b) in terms)
        {
            var p = Product(t, a, b);
            if (p == null)
                return null;
            acc = acc == null ? (op == '-' ? new COp('*', p, new CVal(-1, "")) : p) : new COp(op, acc, p);
        }
        return acc;
    }

    private static CNode? Product(List<Token> t, int s, int e)
    {
        var factors = new List<(char op, int s, int e)>();
        int depth = 0, st = s;
        char pending = '*';
        for (int i = s; i < e; i++)
        {
            var ty = t[i].Type;
            if (ty is Tk.Function or Tk.LParen)
                depth++;
            else if (ty == Tk.RParen)
                depth--;
            else if (depth == 0 && (t[i].IsDelim('*') || t[i].IsDelim('/')))
            {
                factors.Add((pending, st, i));
                pending = t[i].Text[0];
                st = i + 1;
            }
        }
        factors.Add((pending, st, e));
        CNode? acc = null;
        foreach (var (op, a, b) in factors)
        {
            var f = Parse(t, a, b);
            if (f == null)
                return null;
            acc = acc == null ? f : new COp(op, acc, f);
        }
        return acc;
    }

    // ── evaluation ──

    /// <summary>A linear value: px + pct% (+ angle degrees / time ms / plain number). Non-linear → Tree.</summary>
    internal struct Lin
    {
        public double Px, Pct, Deg, Ms, Num;
        public bool HasPx, HasPct, HasDeg, HasMs, HasNum;
        public CalcTree? Tree;   // when non-linear (min/max over %): the whole value
        public bool Bad;
    }

    public static Lin Eval(CNode n, in UnitCtx c)
    {
        switch (n)
        {
            case CVal v:
                return FromVal(v, c);
            case COp o:
                {
                    var a = Eval(o.A, c);
                    var b = Eval(o.B, c);
                    if (a.Bad || b.Bad)
                        return new Lin { Bad = true };
                    switch (o.Op)
                    {
                        case '+':
                        case '-':
                            {
                                double k = o.Op == '-' ? -1 : 1;
                                if (a.Tree != null || b.Tree != null)
                                    return new Lin { Tree = new CalcFn(o.Op.ToString(), new[] { ToTree(a), ToTree(b) }), HasPx = true, HasPct = true };
                                return new Lin
                                {
                                    Px = a.Px + k * b.Px,
                                    Pct = a.Pct + k * b.Pct,
                                    Deg = a.Deg + k * b.Deg,
                                    Ms = a.Ms + k * b.Ms,
                                    Num = a.Num + k * b.Num,
                                    HasPx = a.HasPx || b.HasPx,
                                    HasPct = a.HasPct || b.HasPct,
                                    HasDeg = a.HasDeg || b.HasDeg,
                                    HasMs = a.HasMs || b.HasMs,
                                    HasNum = a.HasNum || b.HasNum,
                                };
                            }
                        case '*':
                            {
                                // one side must be a plain number
                                if (IsPureNumber(b))
                                    return Scale(a, b.Num);
                                if (IsPureNumber(a))
                                    return Scale(b, a.Num);
                                return new Lin { Bad = true };
                            }
                        case '/':
                            if (!IsPureNumber(b) || b.Num == 0)
                                return new Lin { Bad = true };
                            return Scale(a, 1 / b.Num);
                    }
                    return new Lin { Bad = true };
                }
            case CFn f:
                {
                    var args = new Lin[f.Args.Length];
                    bool anyPct = false;
                    for (int i = 0; i < args.Length; i++)
                    {
                        args[i] = Eval(f.Args[i], c);
                        if (args[i].Bad)
                            return args[i];
                        anyPct |= args[i].HasPct || args[i].Tree != null;
                    }
                    if (f.Fn is "min" or "max" or "clamp")
                    {
                        if (!anyPct)
                        {
                            // fully resolvable now
                            double Pick(Func<Lin, double> sel)
                            {
                                if (f.Fn == "clamp")
                                    return Math.Max(sel(args[0]), Math.Min(sel(args[1]), sel(args[2])));
                                double m = sel(args[0]);
                                foreach (var a in args)
                                    m = f.Fn == "min" ? Math.Min(m, sel(a)) : Math.Max(m, sel(a));
                                return m;
                            }
                            var r = new Lin { HasPx = args.Any(a => a.HasPx), HasDeg = args.Any(a => a.HasDeg), HasMs = args.Any(a => a.HasMs), HasNum = args.All(a => a.HasNum && !a.HasPx && !a.HasDeg && !a.HasMs) };
                            if (r.HasPx)
                                r.Px = Pick(a => a.Px);
                            else if (r.HasDeg)
                                r.Deg = Pick(a => a.Deg);
                            else if (r.HasMs)
                                r.Ms = Pick(a => a.Ms);
                            else
                            {
                                r.Num = Pick(a => a.Num);
                                r.HasNum = true;
                            }
                            return r;
                        }
                        var trees = args.Select(ToTree).ToArray();
                        return new Lin { Tree = new CalcFn(f.Fn, trees), HasPx = true, HasPct = true };
                    }
                    if (args.Length == 0)
                        return new Lin { Bad = true };
                    var x = args[0];
                    switch (f.Fn)
                    {
                        case "abs":
                            return Map(x, Math.Abs);
                        case "sign":
                            return new Lin { Num = Math.Sign(x.HasPx ? x.Px : x.HasDeg ? x.Deg : x.Num), HasNum = true };
                        case "sqrt":
                            return IsPureNumber(x) ? new Lin { Num = Math.Sqrt(x.Num), HasNum = true } : new Lin { Bad = true };
                        case "pow":
                            return args.Length == 2 && IsPureNumber(x) && IsPureNumber(args[1]) ? new Lin { Num = Math.Pow(x.Num, args[1].Num), HasNum = true } : new Lin { Bad = true };
                        case "sin":
                            return new Lin { Num = Math.Sin((x.HasDeg ? x.Deg : x.Num * 180 / Math.PI) * Math.PI / 180), HasNum = true };
                        case "cos":
                            return new Lin { Num = Math.Cos((x.HasDeg ? x.Deg : x.Num * 180 / Math.PI) * Math.PI / 180), HasNum = true };
                        case "tan":
                            return new Lin { Num = Math.Tan((x.HasDeg ? x.Deg : x.Num * 180 / Math.PI) * Math.PI / 180), HasNum = true };
                        case "round":
                            {
                                if (args.Length >= 2 && x.HasPx && args[1].HasPx && args[1].Px != 0)
                                    return new Lin { Px = Math.Round(x.Px / args[1].Px) * args[1].Px, HasPx = true };
                                return Map(x, Math.Round);
                            }
                        case "mod":
                        case "rem":
                            {
                                if (args.Length < 2)
                                    return new Lin { Bad = true };
                                var y = args[1];
                                double a = x.HasPx ? x.Px : x.Num, b = y.HasPx ? y.Px : y.Num;
                                if (b == 0)
                                    return new Lin { Bad = true };
                                double r = f.Fn == "mod" ? a - b * Math.Floor(a / b) : a % b;
                                return x.HasPx ? new Lin { Px = r, HasPx = true } : new Lin { Num = r, HasNum = true };
                            }
                    }
                    return new Lin { Bad = true };
                }
        }
        return new Lin { Bad = true };
    }

    private static Lin Map(Lin x, Func<double, double> f) => new() { Px = f(x.Px), Pct = f(x.Pct), Deg = f(x.Deg), Ms = f(x.Ms), Num = f(x.Num), HasPx = x.HasPx, HasPct = x.HasPct, HasDeg = x.HasDeg, HasMs = x.HasMs, HasNum = x.HasNum };

    private static bool IsPureNumber(Lin l) => l.HasNum && !l.HasPx && !l.HasPct && !l.HasDeg && !l.HasMs && l.Tree == null;

    private static Lin Scale(Lin a, double k)
    {
        if (a.Tree != null)
            return new Lin { Tree = new CalcScale(a.Tree, (float)k), HasPx = true, HasPct = true };
        return new Lin { Px = a.Px * k, Pct = a.Pct * k, Deg = a.Deg * k, Ms = a.Ms * k, Num = a.Num * k, HasPx = a.HasPx, HasPct = a.HasPct, HasDeg = a.HasDeg, HasMs = a.HasMs, HasNum = a.HasNum };
    }

    private static CalcTree ToTree(Lin l) => l.Tree ?? new CalcLeaf((float)l.Px, (float)l.Pct);

    private static Lin FromVal(CVal v, in UnitCtx c)
    {
        double x = v.V;
        switch (v.Unit)
        {
            case "":
                return new Lin { Num = x, HasNum = true };
            case "%":
                return new Lin { Pct = x, HasPct = true };
            case "px":
                return new Lin { Px = x, HasPx = true };
            case "em":
                return new Lin { Px = x * c.FontSize, HasPx = true };
            case "rem":
                return new Lin { Px = x * c.RootFontSize, HasPx = true };
            case "ex":
                return new Lin { Px = x * (c.Font != null ? Layout.LayoutEngine.ExPx(c.Font) : c.FontSize * 0.5), HasPx = true };
            case "ch":
                return new Lin { Px = x * (c.Font != null ? Layout.LayoutEngine.ChPx(c.Font) : c.FontSize * 0.5), HasPx = true };
            case "cap":
                return new Lin { Px = x * c.FontSize * 0.7, HasPx = true };
            case "ic":
                return new Lin { Px = x * c.FontSize, HasPx = true };
            case "lh":
            case "rlh":
                return new Lin { Px = x * c.FontSize * 1.2, HasPx = true };
            case "vw":
            case "svw":
            case "lvw":
            case "dvw":
            case "cqw":
            case "cqi":
                return new Lin { Px = x * c.VpW / 100, HasPx = true };
            case "vh":
            case "svh":
            case "lvh":
            case "dvh":
            case "cqh":
            case "cqb":
                return new Lin { Px = x * c.VpH / 100, HasPx = true };
            case "vmin":
            case "cqmin":
                return new Lin { Px = x * Math.Min(c.VpW, c.VpH) / 100, HasPx = true };
            case "vmax":
            case "cqmax":
                return new Lin { Px = x * Math.Max(c.VpW, c.VpH) / 100, HasPx = true };
            case "in":
                return new Lin { Px = x * 96, HasPx = true };
            case "cm":
                return new Lin { Px = x * 96 / 2.54, HasPx = true };
            case "mm":
                return new Lin { Px = x * 96 / 25.4, HasPx = true };
            case "q":
                return new Lin { Px = x * 96 / 101.6, HasPx = true };
            case "pt":
                return new Lin { Px = x * 4.0 / 3, HasPx = true };
            case "pc":
                return new Lin { Px = x * 16, HasPx = true };
            case "deg":
                return new Lin { Deg = x, HasDeg = true };
            case "rad":
                return new Lin { Deg = x * 180 / Math.PI, HasDeg = true };
            case "grad":
                return new Lin { Deg = x * 0.9, HasDeg = true };
            case "turn":
                return new Lin { Deg = x * 360, HasDeg = true };
            case "s":
                return new Lin { Ms = x * 1000, HasMs = true };
            case "ms":
                return new Lin { Ms = x, HasMs = true };
            case "fr":
                return new Lin { Bad = true };
            case "x":
            case "dppx":
                return new Lin { Num = x, HasNum = true };
            default:
                return new Lin { Bad = true };
        }
    }

    /// <summary>Compute a length-percentage node; <paramref name="allowNumberZero"/>: unitless 0 is 0px.</summary>
    public static Len ToLen(CNode n, in UnitCtx c, bool allowUnitlessZero = true, bool allowUnitless = false)
    {
        if (n is CVal v)
        {
            if (v.Unit == "%")
                return Len.Percent((float)v.V);
            if (v.Unit == "")
                return (allowUnitless || (allowUnitlessZero && v.V == 0)) ? Len.Pixels((float)v.V) : new Len(LU.None);
        }
        var l = Eval(n, c);
        if (l.Bad || l.HasDeg || l.HasMs)
            return new Len(LU.None);
        if (l.Tree != null)
            return new Len(LU.Calc, 0, 0, l.Tree);
        if (l.HasNum && !l.HasPx && !l.HasPct)
            return (allowUnitless || l.Num == 0) ? Len.Pixels((float)l.Num) : new Len(LU.None);
        if (!l.HasPct)
            return Len.Pixels((float)l.Px);
        if (!l.HasPx && n is CVal)
            return Len.Percent((float)l.Pct);
        return new Len(LU.Calc, (float)l.Px, (float)l.Pct);
    }

    /// <summary>A number (unitless) — e.g. <c>scaleX(calc(.5 * 2))</c>, opacity, flex-grow; percentages / 100 when allowed.</summary>
    public static double? ToNumber(CNode n, in UnitCtx c, bool allowPercent = false)
    {
        var l = Eval(n, c);
        if (l.Bad || l.HasPx || l.HasDeg || l.HasMs || l.Tree != null)
            return null;
        if (l.HasPct)
            return allowPercent && !l.HasNum ? l.Pct / 100 : null;
        return l.Num;
    }

    public static double? ToAngle(CNode n, in UnitCtx c)
    {
        var l = Eval(n, c);
        if (l.Bad || l.HasPx || l.HasPct || l.Tree != null)
            return null;
        if (l.HasDeg)
            return l.Deg;
        if (l.HasNum && l.Num == 0)
            return 0;
        return null;
    }

    public static double? ToMs(CNode n, in UnitCtx c)
    {
        var l = Eval(n, c);
        if (l.Bad || !l.HasMs || l.HasPx || l.HasPct)
            return null;
        return l.Ms;
    }
}

// ═══════════════════════════════════════════════════════════════════════════════
//  colours
// ═══════════════════════════════════════════════════════════════════════════════

/// <summary>A computed colour: sRGB bytes + alpha, or <c>currentcolor</c> (resolved when used).</summary>
internal readonly struct CColor : IEquatable<CColor>
{
    public readonly byte R, G, B;
    public readonly float A;
    public readonly bool Current;
    public CColor(byte r, byte g, byte b, float a)
    {
        R = r;
        G = g;
        B = b;
        A = Math.Clamp(a, 0, 1);
        Current = false;
    }
    private CColor(bool current)
    {
        R = G = B = 0;
        A = 1;
        Current = current;
    }
    public static readonly CColor CurrentColor = new(true);
    public static readonly CColor Transparent = new(0, 0, 0, 0);
    public static readonly CColor Black = new(0, 0, 0, 1);
    public static readonly CColor White = new(255, 255, 255, 1);
    public bool IsTransparent => !Current && A <= 0;
    public CColor Resolve(CColor current) => Current ? current : this;
    /// <summary>From a parsed CSS colour; alpha is stored as an 8-bit value like Chrome (0.9 → 230/255).</summary>
    public static CColor From(CssColor c) => new(c.R, c.G, c.B, Q8(c.A));
    /// <summary>Alpha as Chrome's 8-bit colour stores it: roundf(a × 255) in float arithmetic.</summary>
    internal static float Q8(float a)
    {
        float x = Math.Clamp(a, 0f, 1f) * 255f;
        return MathF.Round(x, MidpointRounding.AwayFromZero) / 255f;
    }
    public bool Equals(CColor o) => R == o.R && G == o.G && B == o.B && A == o.A && Current == o.Current;
    public override bool Equals(object? obj) => obj is CColor c && Equals(c);
    public override int GetHashCode() => HashCode.Combine(R, G, B, A, Current);
    public static bool operator ==(CColor a, CColor b) => a.Equals(b);
    public static bool operator !=(CColor a, CColor b) => !a.Equals(b);
    public uint Packed(float alphaMul = 1)
    {
        int a = (int)MathF.Round(Math.Clamp(A * alphaMul, 0, 1) * 255);
        return (uint)(R | (G << 8) | (B << 16) | (a << 24));
    }
    public CColor WithAlpha(float a) => new(R, G, B, a);
    /// <summary>Chrome's serialisation: <c>rgb(r, g, b)</c> / <c>rgba(r, g, b, a)</c>.</summary>
    public override string ToString() => Current ? "currentcolor" : A >= 1 ? $"rgb({R}, {G}, {B})" : $"rgba({R}, {G}, {B}, {AlphaText(A)})";

    /// <summary>CSS Color 4 alpha serialisation (what Chrome prints): the 8-bit value as 2 decimals when that round-trips,
    /// else 3 decimals.</summary>
    internal static string AlphaText(float a)
    {
        // Blink: rounded = round(a × 100) / 100; keep it when round(rounded × 255) == round(a × 255), else 3 decimals
        float two = MathF.Round(a * 100f, MidpointRounding.AwayFromZero) / 100f;
        if (MathF.Round(two * 255f, MidpointRounding.AwayFromZero) == MathF.Round(a * 255f, MidpointRounding.AwayFromZero))
            return ((double)two).ToString("0.##", CultureInfo.InvariantCulture);
        return ((double)(MathF.Round(a * 1000f, MidpointRounding.AwayFromZero) / 1000f)).ToString("0.###", CultureInfo.InvariantCulture);
    }

    public static CColor Lerp(CColor a, CColor b, float t)
    {
        // premultiplied interpolation (CSS), in double like Blink's InterpolableColor; the result is an 8-bit colour
        double aa = a.A, ba = b.A;
        double A = aa + (ba - aa) * t;
        if (A <= 0)
            return Transparent;
        double r = (a.R * aa + (b.R * ba - a.R * aa) * t) / A;
        double g = (a.G * aa + (b.G * ba - a.G * aa) * t) / A;
        double bl = (a.B * aa + (b.B * ba - a.B * aa) * t) / A;
        return new CColor((byte)Math.Clamp(Math.Round(r), 0, 255), (byte)Math.Clamp(Math.Round(g), 0, 255), (byte)Math.Clamp(Math.Round(bl), 0, 255), Q8((float)A));
    }
}

/// <summary>CSS system colours (Chrome's light-scheme values).</summary>
internal static class SystemColors
{
    private static readonly Dictionary<string, CColor> Map = new(StringComparer.OrdinalIgnoreCase)
    {
        ["canvas"] = new(255, 255, 255, 1),
        ["canvastext"] = new(0, 0, 0, 1),
        ["linktext"] = new(0, 0, 238, 1),
        ["visitedtext"] = new(85, 26, 139, 1),
        ["activetext"] = new(255, 0, 0, 1),
        ["buttonface"] = new(239, 239, 239, 1),
        ["buttontext"] = new(0, 0, 0, 1),
        ["buttonborder"] = new(118, 118, 118, 1),
        ["field"] = new(255, 255, 255, 1),
        ["fieldtext"] = new(0, 0, 0, 1),
        ["highlight"] = new(181, 213, 255, 1),
        ["highlighttext"] = new(0, 0, 0, 1),
        ["selecteditem"] = new(0, 117, 255, 1),
        ["selecteditemtext"] = new(255, 255, 255, 1),
        ["mark"] = new(255, 255, 0, 1),
        ["marktext"] = new(0, 0, 0, 1),
        ["graytext"] = new(128, 128, 128, 1),
        ["accentcolor"] = new(0, 117, 255, 1),
        ["accentcolortext"] = new(255, 255, 255, 1),
        ["-webkit-link"] = new(0, 0, 238, 1),
        ["-internal-light-dark"] = new(0, 0, 0, 1),
        ["buttonhighlight"] = new(239, 239, 239, 1),
        ["buttonshadow"] = new(118, 118, 118, 1),
        ["windowtext"] = new(0, 0, 0, 1),
        ["window"] = new(255, 255, 255, 1),
        ["menu"] = new(255, 255, 255, 1),
        ["menutext"] = new(0, 0, 0, 1),
    };
    public static bool TryGet(string name, out CColor c) => Map.TryGetValue(name, out c);
}

internal static class ColorParser
{
    /// <summary>Parse a colour component (hash / name / rgb() / hsl() / hwb() / currentcolor / system colours / color-mix()).</summary>
    public static CColor? Parse(List<Token> t, int s, int e)
    {
        while (s < e && t[s].Type == Tk.Whitespace)
            s++;
        while (e > s && t[e - 1].Type == Tk.Whitespace)
            e--;
        if (s >= e)
            return null;
        var tk = t[s];
        if (tk.Type == Tk.Ident)
        {
            if (e - s != 1)
                return null;
            var x = tk.Text.ToLowerInvariant();
            if (x == "currentcolor")
                return CColor.CurrentColor;
            if (x == "transparent")
                return CColor.Transparent;
            if (SystemColors.TryGet(x, out var sc))
                return sc;
            return CssColor.TryParse(x, out var c) ? CColor.From(c) : null;
        }
        if (tk.Type == Tk.Hash)
            return e - s == 1 && CssColor.TryParse("#" + tk.Text, out var h) ? CColor.From(h) : null;
        if (tk.Type == Tk.Function)
        {
            if (tk.Text == "light-dark")
            {
                var parts = TokenStream.SplitCommas(t, s + 1, e - 1);
                return parts.Count == 2 ? Parse(t, parts[0].s, parts[0].e) : null;
            }
            if (tk.Text == "color-mix")
                return ColorMix(t, s + 1, e - 1);
            var text = Tokenizer.Serialize(t, s, e);
            return CssColor.TryParse(text, out var f) ? CColor.From(f) : null;
        }
        return null;
    }

    public static CColor? Parse(string text)
    {
        var t = Tokenizer.Tokenize(text);
        return Parse(t, 0, t.Count);
    }

    private static CColor? ColorMix(List<Token> t, int s, int e)
    {
        // color-mix(in srgb, A p%, B q%)
        var parts = TokenStream.SplitCommas(t, s, e);
        if (parts.Count != 3)
            return null;
        (CColor c, double? p)? Item((int s, int e) r)
        {
            var cv = Shorthand.Components(t, r.s, r.e);
            CColor? col = null;
            double? pct = null;
            foreach (var (a, b) in cv)
            {
                if (t[a].Type == Tk.Percentage)
                    pct = t[a].Num / 100;
                else
                    col = Parse(t, a, b);
            }
            return col is { } cc ? (cc, pct) : null;
        }
        var A = Item(parts[1]);
        var B = Item(parts[2]);
        if (A == null || B == null)
            return null;
        double pa = A.Value.p ?? (B.Value.p is { } pb ? 1 - pb : 0.5);
        double pbb = B.Value.p ?? 1 - pa;
        double sum = pa + pbb;
        if (sum <= 0)
            return null;
        var r = CColor.Lerp(A.Value.c, B.Value.c, (float)(pbb / sum));
        return sum < 1 ? r.WithAlpha((float)(r.A * sum)) : r;
    }
}

// ═══════════════════════════════════════════════════════════════════════════════
//  images & gradients
// ═══════════════════════════════════════════════════════════════════════════════

internal enum GradKind : byte
{
    Linear, Radial, Conic
}

internal sealed class GradStop
{
    public CColor Color;
    public CNode? Pos, Pos2;        // length-percentage (linear/radial) or angle/percentage (conic); Pos2: "red 10% 20%"
    public bool Hint;               // a transition hint (position only)
}

/// <summary>A specified &lt;image&gt;: url, gradient, or none.</summary>
internal abstract class CssImage
{
}

internal sealed class UrlImage : CssImage
{
    public readonly string Url;
    /// <summary>The decoded image, held for as long as the style that uses it (the registry keeps data URLs weakly: a
    /// collected resource would take its GPU texture with it while a retained display list still draws it).</summary>
    internal Paint.ImageResource? Res;
    public UrlImage(string url)
    {
        Url = url;
    }
    public override string ToString() => "url(\"" + Url + "\")";
}

internal sealed class Gradient : CssImage
{
    public GradKind Kind;
    public bool Repeating;
    // linear
    public double AngleDeg = 180;           // CSS angle (0 = to top, clockwise)
    public int SideX, SideY;                // "to right bottom": +1/-1 per axis (corner angles depend on the box)
    // radial
    public bool Circle;
    public string SizeKeyword = "farthest-corner";
    public CNode? RadiusX, RadiusY;
    public CNode? PosX, PosY;               // centre (radial / conic), default 50% 50%
    // conic
    public double FromDeg;
    public List<GradStop> Stops = new();
    public string Text = "";
    public override string ToString() => Text;
}

internal static class ImageParser
{
    public static CssImage? Parse(List<Token> t, int s, int e)
    {
        while (s < e && t[s].Type == Tk.Whitespace)
            s++;
        if (s >= e)
            return null;
        var tk = t[s];
        if (tk.Type == Tk.Url)
            return new UrlImage(tk.Text);
        if (tk.Type != Tk.Function)
            return null;
        int close = TokenStream.SkipBlock(t, s, e);
        switch (tk.Text)
        {
            case "url":
                for (int i = s + 1; i < close; i++)
                if (t[i].Type == Tk.String)
                    return new UrlImage(t[i].Text);
                return null;
            case "image-set":
            case "-webkit-image-set":
                foreach (var (a, b) in TokenStream.SplitCommas(t, s + 1, close - 1))
                {
                    var cv = Shorthand.Components(t, a, b);
                    if (cv.Count == 0)
                        continue;
                    if (t[cv[0].s].Type == Tk.String)
                        return new UrlImage(t[cv[0].s].Text);
                    var img = Parse(t, cv[0].s, cv[0].e);
                    if (img != null)
                        return img;
                }
                return null;
            case "linear-gradient":
            case "repeating-linear-gradient":
            case "-webkit-linear-gradient":
                return Linear(t, s + 1, close - 1, tk.Text.StartsWith("repeating"), tk.Text.StartsWith("-webkit"), Tokenizer.Serialize(t, s, close));
            case "radial-gradient":
            case "repeating-radial-gradient":
            case "-webkit-radial-gradient":
                return Radial(t, s + 1, close - 1, tk.Text.StartsWith("repeating"), Tokenizer.Serialize(t, s, close));
            case "conic-gradient":
            case "repeating-conic-gradient":
                return Conic(t, s + 1, close - 1, tk.Text.StartsWith("repeating"), Tokenizer.Serialize(t, s, close));
        }
        return null;
    }

    private static Gradient? Linear(List<Token> t, int s, int e, bool repeating, bool webkit, string text)
    {
        var g = new Gradient { Kind = GradKind.Linear, Repeating = repeating, Text = text };
        var args = TokenStream.SplitCommas(t, s, e);
        int first = 0;
        var cv0 = Shorthand.Components(t, args[0].s, args[0].e);
        if (cv0.Count > 0)
        {
            var t0 = t[cv0[0].s];
            if (t0.IsIdent("to") || (webkit && t0.Type == Tk.Ident && t0.Text.ToLowerInvariant() is "top" or "bottom" or "left" or "right"))
            {
                int sx = 0, sy = 0;
                foreach (var (a, b) in cv0)
                {
                    var w = Tokenizer.Serialize(t, a, b).ToLowerInvariant();
                    switch (w)
                    {
                        case "left":
                            sx = -1;
                            break;
                        case "right":
                            sx = 1;
                            break;
                        case "top":
                            sy = -1;
                            break;
                        case "bottom":
                            sy = 1;
                            break;
                        case "to":
                            break;
                        default:
                            return null;
                    }
                }
                if (webkit)
                {
                    sx = -sx;
                    sy = -sy;
                }   // -webkit-linear-gradient(top, …) starts AT the side
                g.SideX = sx;
                g.SideY = sy;
                g.AngleDeg = sx == 0 ? (sy < 0 ? 0 : 180) : sy == 0 ? (sx > 0 ? 90 : 270) : double.NaN;   // corners: resolved with the box
                first = 1;
            }
            else if (cv0.Count == 1 && Calc.Parse(t, cv0[0].s, cv0[0].e) is { } an && Calc.ToAngle(an, default) is double deg)
            {
                g.AngleDeg = webkit ? 90 - deg : deg;
                first = 1;
            }
        }
        return ParseStops(g, t, args, first) ? g : null;
    }

    private static Gradient? Radial(List<Token> t, int s, int e, bool repeating, string text)
    {
        var g = new Gradient { Kind = GradKind.Radial, Repeating = repeating, Text = text };
        var args = TokenStream.SplitCommas(t, s, e);
        int first = 0;
        var cv0 = Shorthand.Components(t, args[0].s, args[0].e);
        bool isShape = false;
        var radii = new List<CNode>();
        int atIdx = -1;
        for (int k = 0; k < cv0.Count; k++)
        {
            var (a, b) = cv0[k];
            var w = Tokenizer.Serialize(t, a, b).ToLowerInvariant();
            if (w == "at")
            {
                atIdx = k;
                isShape = true;
                break;
            }
            if (w is "circle")
            {
                g.Circle = true;
                isShape = true;
            }
            else if (w is "ellipse")
            {
                isShape = true;
            }
            else if (w is "closest-side" or "closest-corner" or "farthest-side" or "farthest-corner" or "contain" or "cover")
            {
                g.SizeKeyword = w == "contain" ? "closest-side" : w == "cover" ? "farthest-corner" : w;
                isShape = true;
            }
            else if (Calc.Parse(t, a, b) is { } n && Shorthand.IsLength(t, a, b))
            {
                radii.Add(n);
                isShape = true;
            }
            else
            {
                isShape = false;
                break;
            }
        }
        if (isShape)
        {
            if (radii.Count == 1)
            {
                g.RadiusX = g.RadiusY = radii[0];
                if (!g.Circle && cv0.Count == 1)
                    g.Circle = true;
                g.SizeKeyword = "";
            }
            else if (radii.Count == 2)
            {
                g.RadiusX = radii[0];
                g.RadiusY = radii[1];
                g.SizeKeyword = "";
            }
            if (atIdx >= 0)
            {
                var pos = Shorthand.PositionXY(t, cv0.GetRange(atIdx + 1, cv0.Count - atIdx - 1));
                if (pos == null)
                    return null;
                g.PosX = PosNode(pos.Value.x);
                g.PosY = PosNode(pos.Value.y);
            }
            first = 1;
        }
        return ParseStops(g, t, args, first) ? g : null;
    }

    private static Gradient? Conic(List<Token> t, int s, int e, bool repeating, string text)
    {
        var g = new Gradient { Kind = GradKind.Conic, Repeating = repeating, Text = text };
        var args = TokenStream.SplitCommas(t, s, e);
        int first = 0;
        var cv0 = Shorthand.Components(t, args[0].s, args[0].e);
        if (cv0.Count > 0 && (t[cv0[0].s].IsIdent("from") || t[cv0[0].s].IsIdent("at")))
        {
            for (int k = 0; k < cv0.Count; k++)
            {
                var w = Tokenizer.Serialize(t, cv0[k].s, cv0[k].e).ToLowerInvariant();
                if (w == "from" && k + 1 < cv0.Count && Calc.Parse(t, cv0[k + 1].s, cv0[k + 1].e) is { } an && Calc.ToAngle(an, default) is double d)
                {
                    g.FromDeg = d;
                    k++;
                }
                else if (w == "at")
                {
                    var pos = Shorthand.PositionXY(t, cv0.GetRange(k + 1, cv0.Count - k - 1));
                    if (pos == null)
                        return null;
                    g.PosX = PosNode(pos.Value.x);
                    g.PosY = PosNode(pos.Value.y);
                    break;
                }
            }
            first = 1;
        }
        return ParseStops(g, t, args, first) ? g : null;
    }

    /// <summary>Position keyword / length text → node (left=0%, center=50%, right=100%; "right 10px" = calc(100% - 10px)).</summary>
    internal static CNode? PosNode(string text)
    {
        var tt = Tokenizer.Tokenize(text);
        var cv = Shorthand.Components(tt, 0, tt.Count);
        if (cv.Count == 1)
        {
            var w = Tokenizer.Serialize(tt, cv[0].s, cv[0].e).ToLowerInvariant();
            switch (w)
            {
                case "left":
                case "top":
                    return new CVal(0, "%");
                case "center":
                    return new CVal(50, "%");
                case "right":
                case "bottom":
                    return new CVal(100, "%");
            }
            return Calc.Parse(tt, cv[0].s, cv[0].e);
        }
        if (cv.Count == 2)
        {
            var w = Tokenizer.Serialize(tt, cv[0].s, cv[0].e).ToLowerInvariant();
            var off = Calc.Parse(tt, cv[1].s, cv[1].e);
            if (off == null)
                return null;
            if (w is "left" or "top")
                return off;
            if (w is "right" or "bottom")
                return new COp('-', new CVal(100, "%"), off);
        }
        return null;
    }

    private static bool ParseStops(Gradient g, List<Token> t, List<(int s, int e)> args, int first)
    {
        for (int i = first; i < args.Count; i++)
        {
            var cv = Shorthand.Components(t, args[i].s, args[i].e);
            if (cv.Count == 0)
                return false;
            var stop = new GradStop();
            int k = 0;
            var col = ColorParser.Parse(t, cv[0].s, cv[0].e);
            if (col != null)
            {
                stop.Color = col.Value;
                k = 1;
            }
            else
            {
                // transition hint: a lone position
                if (cv.Count != 1)
                    return false;
                stop.Hint = true;
                stop.Pos = Calc.Parse(t, cv[0].s, cv[0].e);
                if (stop.Pos == null)
                    return false;
                g.Stops.Add(stop);
                continue;
            }
            if (k < cv.Count)
            {
                stop.Pos = Calc.Parse(t, cv[k].s, cv[k].e);
                if (stop.Pos == null)
                    return false;
                k++;
            }
            if (k < cv.Count)
            {
                stop.Pos2 = Calc.Parse(t, cv[k].s, cv[k].e);
                if (stop.Pos2 == null)
                    return false;
                k++;
            }
            if (k < cv.Count)
                return false;
            g.Stops.Add(stop);
        }
        return g.Stops.Count(s => !s.Hint) >= 1;
    }
}

// ═══════════════════════════════════════════════════════════════════════════════
//  shadows, transforms, filters, clip-path, timing, grid
// ═══════════════════════════════════════════════════════════════════════════════

/// <summary>A computed box-shadow / text-shadow (px).</summary>
internal readonly struct Shadow
{
    public readonly float X, Y, Blur, Spread;
    public readonly CColor Color;
    public readonly bool Inset;
    public Shadow(float x, float y, float blur, float spread, CColor color, bool inset)
    {
        X = x;
        Y = y;
        Blur = blur;
        Spread = spread;
        Color = color;
        Inset = inset;
    }
    public override string ToString() => $"{Color} {Len.Fmt(X)}px {Len.Fmt(Y)}px {Len.Fmt(Blur)}px" + (Spread != 0 ? $" {Len.Fmt(Spread)}px" : "") + (Inset ? " inset" : "");
}

internal static class ShadowParser
{
    public static List<(CNode[] lens, CColor color, bool inset)>? Parse(List<Token> t, int s, int e, bool text)
    {
        var r = new List<(CNode[], CColor, bool)>();
        foreach (var (a, b) in TokenStream.SplitCommas(t, s, e))
        {
            var cv = Shorthand.Components(t, a, b);
            var lens = new List<CNode>();
            CColor? col = null;
            bool inset = false;
            foreach (var (x, y) in cv)
            {
                if (t[x].IsIdent("inset") && !text)
                {
                    inset = true;
                    continue;
                }
                if (Shorthand.IsLength(t, x, y) || (t[x].Type == Tk.Number && t[x].Num == 0))
                {
                    var n = Calc.Parse(t, x, y);
                    if (n == null)
                        return null;
                    lens.Add(n);
                    continue;
                }
                var c = ColorParser.Parse(t, x, y);
                if (c == null || col != null)
                    return null;
                col = c;
            }
            if (lens.Count < 2 || lens.Count > (text ? 3 : 4))
                return null;
            r.Add((lens.ToArray(), col ?? CColor.CurrentColor, inset));
        }
        return r;
    }
}

internal enum TfKind : byte
{
    Matrix, Translate, TranslateX, TranslateY, Scale, ScaleX, ScaleY, Rotate, Skew, SkewX, SkewY, Translate3d, TranslateZ, Scale3d, ScaleZ,
    Rotate3d, RotateX, RotateY, RotateZ, Perspective, Matrix3d,
}

/// <summary>A specified transform function (arguments as nodes; % translates resolve against the box).</summary>
internal sealed class TfSpec
{
    public TfKind Kind;
    public CNode[] Args = Array.Empty<CNode>();
}

/// <summary>A computed transform function.</summary>
internal readonly struct TfFn
{
    public readonly TfKind Kind;
    public readonly float A, B, C, D, E, F;     // numbers / degrees / px
    public readonly Len LX, LY;                // translate (may be %)
    public TfFn(TfKind k, float a = 0, float b = 0, float c = 0, float d = 0, float e = 0, float f = 0, Len lx = default, Len ly = default)
    {
        Kind = k;
        A = a;
        B = b;
        C = c;
        D = d;
        E = e;
        F = f;
        LX = lx;
        LY = ly;
    }
}

internal static class TransformParser
{
    public static List<TfSpec>? Parse(List<Token> t, int s, int e)
    {
        var r = new List<TfSpec>();
        foreach (var (a, b) in Shorthand.Components(t, s, e))
        {
            var tk = t[a];
            if (tk.Type != Tk.Function)
                return null;
            TfKind? kind = tk.Text switch
            {
                "matrix" => TfKind.Matrix,
                "translate" => TfKind.Translate,
                "translatex" => TfKind.TranslateX,
                "translatey" => TfKind.TranslateY,
                "scale" => TfKind.Scale,
                "scalex" => TfKind.ScaleX,
                "scaley" => TfKind.ScaleY,
                "rotate" => TfKind.Rotate,
                "skew" => TfKind.Skew,
                "skewx" => TfKind.SkewX,
                "skewy" => TfKind.SkewY,
                "translate3d" => TfKind.Translate3d,
                "translatez" => TfKind.TranslateZ,
                "scale3d" => TfKind.Scale3d,
                "scalez" => TfKind.ScaleZ,
                "rotate3d" => TfKind.Rotate3d,
                "rotatex" => TfKind.RotateX,
                "rotatey" => TfKind.RotateY,
                "rotatez" => TfKind.RotateZ,
                "perspective" => TfKind.Perspective,
                "matrix3d" => TfKind.Matrix3d,
                _ => null,
            };
            if (kind == null)
                return null;
            var args = new List<CNode>();
            foreach (var (x, y) in TokenStream.SplitCommas(t, a + 1, b - 1))
            {
                // translate(10px 20px) without commas is invalid CSS, but be lenient: split on spaces too
                var parts = Shorthand.Components(t, x, y);
                foreach (var (p, q) in parts)
                {
                    var n = Calc.Parse(t, p, q);
                    if (n == null)
                        return null;
                    args.Add(n);
                }
            }
            r.Add(new TfSpec { Kind = kind.Value, Args = args.ToArray() });
        }
        return r;
    }
}

internal enum FilterKind : byte
{
    Blur, Brightness, Contrast, Grayscale, HueRotate, Invert, Opacity, Saturate, Sepia, DropShadow, Url
}

internal readonly struct FilterFn
{
    public readonly FilterKind Kind;
    public readonly float Amount;     // numbers (1 = 100%), degrees for hue-rotate, px for blur
    public readonly Shadow Shadow;    // drop-shadow
    public readonly string? Url;      // [dom-filter] url(): the reference ("#id")
    public FilterFn(FilterKind k, float amount, Shadow shadow = default, string? url = null)
    {
        Kind = k;
        Amount = amount;
        Shadow = shadow;
        Url = url;
    }
}

/// <summary>A computed clip-path basic shape.</summary>
internal sealed class ClipShape
{
    public string Kind = "";             // polygon | inset | circle | ellipse
    public List<(Len x, Len y)> Points = new();
    public Len[] Insets = Array.Empty<Len>();
    public Len Rx, Ry, Cx, Cy;
    public string RadiusKeyword = "";    // closest-side / farthest-side
    public bool EvenOdd;
    public string? Url;                  // [dom-filter] Kind "url": an SVG <clipPath> reference ("#id")
}

/// <summary>Easing (cubic-bezier / steps / linear()).</summary>
internal sealed class Timing
{
    public float X1, Y1, X2, Y2;
    public int Steps;                     // > 0: steps(n, Position)
    public string StepPos = "end";
    public List<(float x, float y)>? LinearPts;

    public static readonly Timing Ease = Bezier(0.25f, 0.1f, 0.25f, 1), Linear = Bezier(0, 0, 1, 1), EaseIn = Bezier(0.42f, 0, 1, 1),
        EaseOut = Bezier(0, 0, 0.58f, 1), EaseInOut = Bezier(0.42f, 0, 0.58f, 1);
    public static Timing Bezier(float x1, float y1, float x2, float y2) => new() { X1 = x1, Y1 = y1, X2 = x2, Y2 = y2 };

    public float Apply(float x)
    {
        x = Math.Clamp(x, 0, 1);
        if (Steps > 0)
        {
            int n = Steps;
            float step = StepPos switch
            {
                "start" or "jump-start" => MathF.Ceiling(x * n) / n,
                "jump-both" => MathF.Floor(x * n + 1) / (n + 1),
                "jump-none" => n > 1 ? MathF.Min(MathF.Floor(x * n), n - 1) / (n - 1) : 1,
                _ => MathF.Floor(x * n) / n,
            };
            return Math.Clamp(step, 0, 1);
        }
        if (LinearPts != null)
        {
            var p = LinearPts;
            if (x <= p[0].x)
                return p[0].y;
            for (int i = 1; i < p.Count; i++)
                if (x <= p[i].x)
                {
                    float k = (x - p[i - 1].x) / MathF.Max(1e-6f, p[i].x - p[i - 1].x);
                    return p[i - 1].y + (p[i].y - p[i - 1].y) * k;
                }
            return p[^1].y;
        }
        if (X1 == Y1 && X2 == Y2)
            return x;
        // solve bezier x(t) = x with Newton + bisection
        float t = x;
        for (int i = 0; i < 8; i++)
        {
            float cx = Bz(t, X1, X2) - x;
            if (MathF.Abs(cx) < 1e-6f)
                return Bz(t, Y1, Y2);
            float d = BzD(t, X1, X2);
            if (MathF.Abs(d) < 1e-6f)
                break;
            t -= cx / d;
        }
        float lo = 0, hi = 1;
        t = x;
        for (int i = 0; i < 30; i++)
        {
            float cx = Bz(t, X1, X2);
            if (MathF.Abs(cx - x) < 1e-6f)
                break;
            if (cx < x)
                lo = t;
            else
                hi = t;
            t = (lo + hi) / 2;
        }
        return Bz(t, Y1, Y2);
    }
    private static float Bz(float t, float p1, float p2)
    {
        float u = 1 - t;
        return 3 * u * u * t * p1 + 3 * u * t * t * p2 + t * t * t;
    }
    private static float BzD(float t, float p1, float p2)
    {
        float u = 1 - t;
        return 3 * u * u * p1 + 6 * u * t * (p2 - p1) + 3 * t * t * (1 - p2);
    }

    public static Timing? Parse(List<Token> t, int s, int e)
    {
        var cv = Shorthand.Components(t, s, e);
        if (cv.Count != 1)
            return null;
        var tk = t[cv[0].s];
        if (tk.Type == Tk.Ident)
            return tk.Text.ToLowerInvariant() switch
            {
                "ease" => Ease,
                "linear" => Linear,
                "ease-in" => EaseIn,
                "ease-out" => EaseOut,
                "ease-in-out" => EaseInOut,
                "step-start" => new Timing { Steps = 1, StepPos = "start" },
                "step-end" => new Timing { Steps = 1, StepPos = "end" },
                _ => null,
            };
        if (tk.Type != Tk.Function)
            return null;
        var args = TokenStream.SplitCommas(t, cv[0].s + 1, cv[0].e - 1);
        switch (tk.Text)
        {
            case "cubic-bezier":
                {
                    if (args.Count != 4)
                        return null;
                    var v = new float[4];
                    for (int i = 0; i < 4; i++)
                    {
                        var n = Calc.Parse(t, args[i].s, args[i].e);
                        if (n == null || Calc.ToNumber(n, default) is not double d)
                            return null;
                        v[i] = (float)d;
                    }
                    return Bezier(v[0], v[1], v[2], v[3]);
                }
            case "steps":
                {
                    var n = Calc.Parse(t, args[0].s, args[0].e);
                    if (n == null || Calc.ToNumber(n, default) is not double d || d < 1)
                        return null;
                    return new Timing { Steps = (int)d, StepPos = args.Count > 1 ? Tokenizer.Serialize(t, args[1].s, args[1].e).ToLowerInvariant() : "end" };
                }
            case "linear":
                {
                    var pts = new List<(float, float)>();
                    foreach (var (a, b) in args)
                    {
                        var c = Shorthand.Components(t, a, b);
                        if (c.Count == 0)
                            continue;
                        var yn = Calc.Parse(t, c[0].s, c[0].e);
                        if (yn == null || Calc.ToNumber(yn, default) is not double y)
                            return null;
                        float? x = null;
                        if (c.Count > 1 && t[c[1].s].Type == Tk.Percentage)
                            x = (float)(t[c[1].s].Num / 100);
                        pts.Add((x ?? float.NaN, (float)y));
                    }
                    if (pts.Count < 2)
                        return null;
                    // fill missing inputs evenly
                    if (float.IsNaN(pts[0].Item1))
                        pts[0] = (0, pts[0].Item2);
                    if (float.IsNaN(pts[^1].Item1))
                        pts[^1] = (1, pts[^1].Item2);
                    for (int i = 1; i < pts.Count - 1; i++)
                        if (float.IsNaN(pts[i].Item1))
                        {
                            int j = i;
                            while (j < pts.Count && float.IsNaN(pts[j].Item1))
                                j++;
                            float x0 = pts[i - 1].Item1, x1 = pts[j].Item1;
                            for (int k = i; k < j; k++)
                                pts[k] = (x0 + (x1 - x0) * (k - i + 1) / (j - i + 1), pts[k].Item2);
                        }
                    return new Timing { LinearPts = pts };
                }
        }
        return null;
    }
}

internal enum TrackKind : byte
{
    Fixed, Fr, Auto, MinContent, MaxContent, FitContent, MinMax
}

/// <summary>A computed grid track size.</summary>
internal sealed class TrackSize
{
    public TrackKind Kind;
    public Len L;                  // Fixed / FitContent limit
    public float Fr;
    public TrackSize? Min, Max;    // MinMax
    public static TrackSize AutoTrack => new() { Kind = TrackKind.Auto };
}

/// <summary>A computed track list: sizes, with at most one auto-fill/auto-fit repeat.</summary>
internal sealed class TrackList
{
    public List<TrackSize> Before = new();
    public List<TrackSize>? AutoRepeat;     // repeat(auto-fill | auto-fit, …)
    public bool AutoFit;
    public List<TrackSize> After = new();
    public bool IsEmpty => Before.Count == 0 && AutoRepeat == null && After.Count == 0;
}

/// <summary>A grid placement line (grid-column-start …).</summary>
internal readonly struct GridLine
{
    public readonly int Line;       // 0 = auto
    public readonly int Span;       // > 0: span n
    public readonly string? Name;
    public GridLine(int line, int span, string? name = null)
    {
        Line = line;
        Span = span;
        Name = name;
    }
    public bool IsAuto => Line == 0 && Span == 0 && Name == null;
}
