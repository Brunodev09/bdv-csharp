using System.Globalization;

namespace BdvEngine.Gui;

/// <summary>[malleus-hud] Browser-parity CSS values: viewport units, <c>calc()</c> / <c>min()</c> / <c>max()</c> / <c>clamp()</c>.</summary>
public static partial class CssParser
{
    /// <summary>[malleus-hud] The viewport (logical UI px) that <c>vw</c> / <c>vh</c> / <c>vmin</c> / <c>vmax</c> resolve against.
    /// A <see cref="UiStyleSheet"/> sets it to its Root's size before parsing, and re-parses its rules when the size changes
    /// (<see cref="UiStyleSheet.SetViewport"/>), so viewport-relative rules and <c>@media</c> blocks follow the window.</summary>
    public static float ViewportW = 1600, ViewportH = 900;
    /// <summary>[malleus-hud] Set when a parsed value used a viewport unit (vw/vh/vmin/vmax) or a media condition.</summary>
    [ThreadStatic] public static bool UsedViewport;

    /// <summary>[malleus-hud] True for a length that needs the evaluator (a function or a viewport unit).</summary>
    internal static bool NeedsEval(string s)
    {
        if (s.IndexOf('(') >= 0)
            return s.StartsWith("calc(", StringComparison.OrdinalIgnoreCase) || s.StartsWith("min(", StringComparison.OrdinalIgnoreCase)
            || s.StartsWith("max(", StringComparison.OrdinalIgnoreCase) || s.StartsWith("clamp(", StringComparison.OrdinalIgnoreCase);
        return s.EndsWith("vw") || s.EndsWith("vh") || s.EndsWith("vmin") || s.EndsWith("vmax");
    }

    internal static Sizing EvalSizing(string s)
    {
        if (!TryEvalLength(s, out float px, out float pct))
            throw new FormatException($"bad length '{s}'");
        return pct != 0 ? Sizing.PercentPlus(pct, px) : Sizing.Fixed(px);
    }

    /// <summary>[malleus-hud] Evaluate a CSS length expression: numbers with px / em / rem (×16) / vw / vh / vmin / vmax / %
    /// (a unitless 0), <c>calc()</c> with + − × ÷, <c>min()</c>, <c>max()</c>, <c>clamp()</c>, nested. The result is
    /// <paramref name="px"/> + <paramref name="pct"/>% of the reference length (min / max / clamp need comparable terms:
    /// their arguments must share the same percentage, usually none).</summary>
    public static bool TryEvalLength(string s, out float px, out float pct)
    {
        px = 0;
        pct = 0;
        var e = new Eval(s.Trim().ToLowerInvariant());
        try
        {
            var v = e.Expr();
            e.Ws();
            if (!e.End || v.Num)
            {
                if (v.Num && v.Px == 0 && e.End)
                {
                    px = 0;
                    return true;
                }
                return false;
            }
            px = v.Px;
            pct = v.Pct;
            return true;
        }
        catch (FormatException) { return false; }
    }

    private struct LenVal
    {
        public float Px, Pct; public bool Num;
    }

    private sealed class Eval
    {
        private readonly string _s; private int _i;
        public Eval(string s)
        {
            _s = s;
        }
        public bool End => _i >= _s.Length;
        public void Ws()
        {
            while (_i < _s.Length && char.IsWhiteSpace(_s[_i]))
                _i++;
        }
        private bool Eat(char c)
        {
            Ws();
            if (_i < _s.Length && _s[_i] == c)
            {
                _i++;
                return true;
            }
            return false;
        }

        public LenVal Expr()
        {
            var a = Term();
            while (true)
            {
                Ws();
                if (_i < _s.Length && (_s[_i] == '+' || _s[_i] == '-') && (_i + 1 < _s.Length && char.IsWhiteSpace(_s[_i + 1]) || _i > 0 && char.IsWhiteSpace(_s[_i - 1])))
                {
                    char op = _s[_i++];
                    var b = Term();
                    if (a.Num != b.Num)
                        throw new FormatException("mixed number and length");
                    float k = op == '+' ? 1 : -1;
                    a = new LenVal { Px = a.Px + k * b.Px, Pct = a.Pct + k * b.Pct, Num = a.Num };
                }
                else
                    return a;
            }
        }
        private LenVal Term()
        {
            var a = Factor();
            while (true)
            {
                Ws();
                if (_i < _s.Length && (_s[_i] == '*' || _s[_i] == '/'))
                {
                    char op = _s[_i++];
                    var b = Factor();
                    if (op == '*')
                    {
                        if (a.Num)
                            a = new LenVal { Px = b.Px * a.Px, Pct = b.Pct * a.Px, Num = b.Num };
                        else if (b.Num)
                            a = new LenVal { Px = a.Px * b.Px, Pct = a.Pct * b.Px };
                        else
                            throw new FormatException("length × length");
                    }
                    else
                    {
                        if (!b.Num || b.Px == 0)
                            throw new FormatException("divide by a length / zero");
                        a = new LenVal { Px = a.Px / b.Px, Pct = a.Pct / b.Px, Num = a.Num };
                    }
                }
                else
                    return a;
            }
        }
        private LenVal Factor()
        {
            Ws();
            if (End)
                throw new FormatException("unexpected end");
            if (_s[_i] == '(')
            {
                _i++;
                var v = Expr();
                if (!Eat(')'))
                    throw new FormatException("missing )");
                return v;
            }
            if (_s[_i] == '-' && _i + 1 < _s.Length && !char.IsDigit(_s[_i + 1]) && _s[_i + 1] != '.')
            {
                _i++;
                var v = Factor();
                return new LenVal { Px = -v.Px, Pct = -v.Pct, Num = v.Num };
            }
            if (char.IsLetter(_s[_i]))
            {
                int st = _i;
                while (_i < _s.Length && (char.IsLetter(_s[_i]) || _s[_i] == '-'))
                    _i++;
                string fn = _s[st.._i];
                if (!Eat('('))
                    throw new FormatException($"unknown word '{fn}'");
                var args = new List<LenVal> { Expr() };
                while (Eat(','))
                    args.Add(Expr());
                if (!Eat(')'))
                    throw new FormatException("missing )");
                switch (fn)
                {
                    case "calc":
                        if (args.Count != 1)
                            throw new FormatException("calc arity");
                        return args[0];
                    case "min":
                    case "max":
                        {
                            var best = args[0];
                            for (int k = 1; k < args.Count; k++)
                            {
                                if (args[k].Pct != best.Pct)
                                    throw new FormatException($"{fn}() over mixed percentages");
                                if (fn == "min" ? args[k].Px < best.Px : args[k].Px > best.Px)
                                    best = args[k];
                            }
                            return best;
                        }
                    case "clamp":
                        {
                            if (args.Count != 3 || args[0].Pct != args[1].Pct || args[1].Pct != args[2].Pct)
                                throw new FormatException("clamp()");
                            return new LenVal { Px = Math.Max(args[0].Px, Math.Min(args[1].Px, args[2].Px)), Pct = args[1].Pct, Num = args[1].Num };
                        }
                    default:
                        throw new FormatException($"unknown function {fn}()");
                }
            }
            // number + unit
            int s0 = _i;
            if (_i < _s.Length && (_s[_i] == '-' || _s[_i] == '+'))
                _i++;
            while (_i < _s.Length && (char.IsDigit(_s[_i]) || _s[_i] == '.'))
                _i++;
            if (_i < _s.Length && (_s[_i] == 'e' || _s[_i] == 'E') && _i + 1 < _s.Length && (char.IsDigit(_s[_i + 1]) || _s[_i + 1] == '-'))
            {
                _i++;
                if (_s[_i] == '-')
                    _i++;
                while (_i < _s.Length && char.IsDigit(_s[_i]))
                    _i++;
            }
            if (!float.TryParse(_s[s0.._i], NumberStyles.Float, CultureInfo.InvariantCulture, out float n))
                throw new FormatException("number");
            int u0 = _i;
            while (_i < _s.Length && (char.IsLetter(_s[_i]) || _s[_i] == '%'))
                _i++;
            string unit = _s[u0.._i];
            switch (unit)
            {
                case "":
                    return new LenVal { Px = n, Num = true };
                case "px":
                    return new LenVal { Px = n };
                case "em":
                case "rem":
                    return new LenVal { Px = n * 16 };
                case "%":
                    return new LenVal { Pct = n };
                case "vw":
                    UsedViewport = true;
                    return new LenVal { Px = n * ViewportW / 100 };
                case "vh":
                    UsedViewport = true;
                    return new LenVal { Px = n * ViewportH / 100 };
                case "vmin":
                    UsedViewport = true;
                    return new LenVal { Px = n * MathF.Min(ViewportW, ViewportH) / 100 };
                case "vmax":
                    UsedViewport = true;
                    return new LenVal { Px = n * MathF.Max(ViewportW, ViewportH) / 100 };
                case "pt":
                    return new LenVal { Px = n * 4f / 3f };
                default:
                    throw new FormatException($"unit '{unit}'");
            }
        }
    }
}

/// <summary>[malleus-hud] A CSS <c>@keyframes</c> block: offsets 0..1 with the declarations at each (parsed as UiStyles).</summary>
public sealed class UiKeyframes
{
    public readonly string Name;
    public readonly List<(float At, UiStyle Style)> Frames = new();
    public UiKeyframes(string name)
    {
        Name = name;
    }

    public static UiKeyframes Parse(string name, string body)
    {
        var k = new UiKeyframes(name);
        int i = 0;
        while (i < body.Length)
        {
            int open = body.IndexOf('{', i);
            if (open < 0)
                break;
            int close = body.IndexOf('}', open);
            if (close < 0)
                break;
            var sels = body[i..open].Trim();
            var decl = body[(open + 1)..close];
            var st = UiStyle.Css(decl);
            foreach (var part in sels.Split(','))
            {
                var p = part.Trim().ToLowerInvariant();
                float at = p == "from" ? 0 : p == "to" ? 1 : p.EndsWith('%') && float.TryParse(p[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v / 100f : -1;
                if (at >= 0)
                    k.Frames.Add((at, st));
            }
            i = close + 1;
        }
        k.Frames.Sort((a, b) => a.At.CompareTo(b.At));
        return k;
    }
}

public static partial class CssParser
{
    /// <summary>[malleus-hud] An <c>@media</c> condition against the viewport: <c>(max-height: 860px)</c>, <c>(min-width: …)</c>,
    /// <c>(orientation: landscape)</c>, joined with <c>and</c>; comma = or; <c>screen</c> / <c>all</c> hold, <c>print</c> doesn't.</summary>
    public static bool MediaMatches(string cond)
    {
        foreach (var alt in SplitTopLevel(cond, ','))
        {
            bool ok = true;
            foreach (var raw in alt.ToLowerInvariant().Split(" and ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var t = raw.Trim();
                if (t is "screen" or "all" or "only screen")
                    continue;
                if (t is "print")
                {
                    ok = false;
                    break;
                }
                if (t.StartsWith("not "))
                {
                    ok = false;
                    break;
                }
                t = t.Trim('(', ')').Trim();
                int c = t.IndexOf(':');
                if (c < 0)
                    continue;
                string f = t[..c].Trim(), v = t[(c + 1)..].Trim();
                if (f == "orientation")
                {
                    ok &= v == (ViewportW >= ViewportH ? "landscape" : "portrait");
                    continue;
                }
                if (!TryParseLength(v, out float px))
                {
                    ok = false;
                    break;
                }
                ok &= f switch
                {
                    "max-height" => ViewportH <= px,
                    "min-height" => ViewportH >= px,
                    "max-width" => ViewportW <= px,
                    "min-width" => ViewportW >= px,
                    "height" => MathF.Abs(ViewportH - px) < 0.5f,
                    "width" => MathF.Abs(ViewportW - px) < 0.5f,
                    _ => true,
                };
                if (!ok)
                    break;
            }
            if (ok)
                return true;
        }
        return false;
    }
}
