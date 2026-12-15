using System.Text;

namespace BdvEngine.Dom.Css;

/// <summary>
/// [dom-text] Chrome's serialisation of a specified value in a declaration block (<c>style.cssText</c>, <c>getPropertyValue</c>,
/// the reflected <c>style</c> attribute): numbers in their shortest form (<c>0.080</c> → <c>0.08</c>, <c>.5</c> → <c>0.5</c>, <c>010</c> → <c>10</c>),
/// zero lengths with their unit (<c>0</c> → <c>0px</c>; <c>rotate(0)</c> → <c>rotate(0deg)</c>), hex and functional colours as
/// <c>rgb()</c> / <c>rgba()</c> (named colours kept, lower-cased), one space after commas, shadows colour first, 4-side
/// shorthands shortened (<c>1px 0 0 0</c> → <c>1px 0px 0px</c>), <c>flex: 1</c> → <c>1 1 0%</c>. Custom properties keep their text.
/// </summary>
internal static class CssSerialize
{
    private static readonly HashSet<string> LengthProps = new(StringComparer.Ordinal)
    {
        "width", "height", "min-width", "min-height", "max-width", "max-height", "top", "right", "bottom", "left", "inset",
        "inset-block", "inset-inline", "margin", "margin-top", "margin-right", "margin-bottom", "margin-left", "padding", "padding-top",
        "padding-right", "padding-bottom", "padding-left", "border-width", "border-top-width", "border-right-width", "border-bottom-width",
        "border-left-width", "border-radius", "border-top-left-radius", "border-top-right-radius", "border-bottom-right-radius",
        "border-bottom-left-radius", "gap", "row-gap", "column-gap", "font-size", "letter-spacing", "word-spacing", "text-indent",
        "outline-offset", "outline-width", "flex-basis", "background-position", "background-size", "translate", "perspective",
        "border-spacing", "column-width", "border", "border-top", "border-right", "border-bottom", "border-left", "outline",
        "box-shadow", "text-shadow", "transform-origin", "text-underline-offset", "text-decoration-thickness",
        "-webkit-text-stroke-width", "-webkit-text-stroke", "background-position-x", "background-position-y", "object-position",
        "scroll-margin", "scroll-padding", "vertical-align", "grid-gap", "column-rule-width",
    };

    private static readonly HashSet<string> ColorProps = new(StringComparer.Ordinal)
    {
        "color", "background", "background-color", "border", "border-color", "border-top", "border-right", "border-bottom", "border-left",
        "border-top-color", "border-right-color", "border-bottom-color", "border-left-color", "outline", "outline-color", "box-shadow",
        "text-shadow", "fill", "stroke", "caret-color", "accent-color", "text-decoration", "text-decoration-color", "column-rule",
        "column-rule-color", "-webkit-text-stroke", "-webkit-text-stroke-color", "-webkit-text-fill-color", "background-image", "filter",
        "stop-color", "flood-color", "lighting-color", "scrollbar-color",
    };

    private static readonly Dictionary<(string, string), string> _cache = new();

    public static string Normalize(string prop, string value)
    {
        if (prop.StartsWith("--", StringComparison.Ordinal))
            return value.Trim();
        if (value.Length == 0)
            return value;
        // fastest path: a value already in Chrome's form — a lower-case keyword, or a number / dimension in its shortest form
        // (what code writes every frame: "8px", "0.5", "block"): returned as is, nothing allocated
        if (prop != "flex" && AlreadyCanonical(prop, value))
            return value;
        // fast path: a plain number / dimension
        if (prop != "flex" && SimpleNumber(prop, value) is { } fast)
            return fast;
        lock (_cache)
        {
            if (_cache.TryGetValue((prop, value), out var hit))
                return hit;
            string r;
            try
            {
                r = NormalizeCore(prop, value);
            }
            catch { r = value.Trim(); }
            if (_cache.Count > 4096)
                _cache.Clear();
            _cache[(prop, value)] = r;
            return r;
        }
    }

    private static bool AlreadyCanonical(string prop, string v)
    {
        int n = v.Length, i = 0;
        char c0 = v[0];
        if (c0 is >= 'a' and <= 'z')
        {
            // a keyword: lower-case letters and inner hyphens
            for (; i < n; i++)
            {
                char c = v[i];
                if (!(c is >= 'a' and <= 'z' || (c == '-' && i > 0 && i < n - 1)))
                    return false;
            }
            return true;
        }
        if (c0 == '-')
            i = 1;
        int ds = i;
        if (i < n && v[i] == '0')
        {
            i++;
            if (i < n && char.IsAsciiDigit(v[i]))
                return false;
        }
        else
        while (i < n && char.IsAsciiDigit(v[i]))
            i++;
        if (i == ds)
            return false;
        bool zero = i == ds + 1 && v[ds] == '0';
        if (i < n && v[i] == '.')
        {
            int fs = ++i;
            while (i < n && char.IsAsciiDigit(v[i]))
                i++;
            if (i == fs || v[i - 1] == '0' || i - fs > 6)
                return false;
            for (int k = fs; k < i; k++)
            if (v[k] != '0')
            {
                zero = false;
                break;
            }
        }
        int us = i;
        while (i < n && (v[i] is >= 'a' and <= 'z' || v[i] == '%'))
            i++;
        if (i != n || (us < n && v[us] == 'e'))
            return false;
        if (zero && (c0 == '-' || (us == n && LengthProps.Contains(prop))))
            return false;
        return true;
    }

    private static string? SimpleNumber(string prop, string v)
    {
        int i = 0, n = v.Length;
        if (i < n && (v[i] == '-' || v[i] == '+'))
            i++;
        int ds = i;
        bool dot = false;
        while (i < n && (char.IsAsciiDigit(v[i]) || (v[i] == '.' && !dot)))
        {
            if (v[i] == '.')
                dot = true;
            i++;
        }
        if (i == ds || (i == ds + 1 && dot))
            return null;
        string unit = v[i..];
        foreach (var c in unit)
        if (!char.IsAsciiLetter(c) && c != '%')
            return null;
        if (!double.TryParse(v[..i], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d))
            return null;
        string num = Num(d);
        if (unit.Length == 0)
            return d == 0 && LengthProps.Contains(prop) ? "0px" : num;
        return num + unit.ToLowerInvariant();
    }

    private static string Num(double d)
    {
        if (d == 0)
            d = 0;
        return BdvEngine.Three.JsMath.NumberToString(Math.Round(d, 6));
    }

    private static string NormalizeCore(string prop, string value)
    {
        var t = Tokenizer.Tokenize(value);
        var sb = new StringBuilder();
        Emit(prop, t, 0, t.Count, sb, fn: null);
        string r = Collapse(sb.ToString());
        if (prop is "box-shadow" or "text-shadow")
            r = ShadowsColorFirst(r);
        if (prop is "margin" or "padding" or "inset" or "border-width" or "border-color" or "border-style" or "scroll-margin" or "scroll-padding")
            r = FourSides(r);
        if (prop == "flex")
            r = Flex(r);
        if (prop == "animation")
            r = Animation(r);
        return r;
    }

    private static readonly Dictionary<string, string> CanonicalFn = new()
    {
        ["translatex"] = "translateX",
        ["translatey"] = "translateY",
        ["translatez"] = "translateZ",
        ["rotatex"] = "rotateX",
        ["rotatey"] = "rotateY",
        ["rotatez"] = "rotateZ",
        ["scalex"] = "scaleX",
        ["scaley"] = "scaleY",
        ["scalez"] = "scaleZ",
        ["skewx"] = "skewX",
        ["skewy"] = "skewY",
    };

    /// <summary>Chrome serialises every longhand of each animation: duration timing-function delay iteration-count direction
    /// fill-mode play-state name.</summary>
    private static string Animation(string s)
    {
        if (s is "none" or "initial" or "inherit" or "unset")
            return s;
        var outList = new List<string>();
        foreach (var one in SplitTop(s, ','))
        {
            string? dur = null, delay = null, timing = null, count = null, dir = null, fill = null, play = null, name = null;
            foreach (var p in SplitTop(one, ' '))
            {
                bool time = (p.EndsWith("ms") || p.EndsWith('s')) && double.TryParse(p.TrimEnd('m', 's'), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _);
                if (time)
                {
                    if (dur == null)
                        dur = p;
                    else
                        delay ??= p;
                    continue;
                }
                if (p is "ease" or "linear" or "ease-in" or "ease-out" or "ease-in-out" or "step-start" or "step-end" || p.StartsWith("steps(") || p.StartsWith("cubic-bezier(") || p.StartsWith("linear("))
                {
                    timing ??= p;
                    continue;
                }
                if (p == "infinite" || double.TryParse(p, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _))
                {
                    count ??= p;
                    continue;
                }
                if (p is "normal" or "reverse" or "alternate" or "alternate-reverse" && dir == null)
                {
                    dir = p;
                    continue;
                }
                if (p is "none" or "forwards" or "backwards" or "both" && fill == null)
                {
                    fill = p;
                    continue;
                }
                if (p is "running" or "paused" && play == null)
                {
                    play = p;
                    continue;
                }
                name ??= p;
            }
            outList.Add($"{dur ?? "0s"} {timing ?? "ease"} {delay ?? "0s"} {count ?? "1"} {dir ?? "normal"} {fill ?? "none"} {play ?? "running"} {name ?? "none"}");
        }
        return string.Join(", ", outList);
    }

    private static void Emit(string prop, List<Token> t, int s, int e, StringBuilder sb, string? fn)
    {
        bool lengths = LengthProps.Contains(prop) || fn is "translate" or "translatex" or "translatey" or "translatez" or "translate3d";
        bool angles = fn is "rotate" or "rotatex" or "rotatey" or "rotatez" or "skew" or "skewx" or "skewy" or "hue-rotate";
        bool colors = ColorProps.Contains(prop) || fn is "linear-gradient" or "radial-gradient" or "conic-gradient" or "repeating-linear-gradient"
            or "repeating-radial-gradient" or "repeating-conic-gradient" or "drop-shadow";
        for (int i = s; i < e; i++)
        {
            var tk = t[i];
            switch (tk.Type)
            {
                case Tk.Whitespace:
                    sb.Append(' ');
                    break;
                case Tk.Comma:
                    sb.Append(", ");
                    break;
                case Tk.Number:
                    if (tk.Num == 0 && angles)
                        sb.Append("0deg");
                    else if (tk.Num == 0 && lengths && fn is not ("scale" or "scalex" or "scaley" or "scale3d" or "matrix" or "matrix3d" or "cubic-bezier" or "steps" or "repeat" or "rgb" or "rgba"))
                        sb.Append("0px");
                    else
                        sb.Append(Num(tk.Num));
                    break;
                case Tk.Dimension:
                    sb.Append(Num(tk.Num)).Append(tk.Text);
                    break;
                case Tk.Percentage:
                    sb.Append(Num(tk.Num)).Append('%');
                    break;
                case Tk.Hash when colors:
                    sb.Append(ColorText("#" + tk.Text) ?? "#" + tk.Text);
                    break;
                case Tk.Ident:
                    if (tk.Text.Equals("currentColor", StringComparison.OrdinalIgnoreCase))
                        sb.Append("currentcolor");
                    else if (colors && BdvEngine.CssColor.TryParse(tk.Text, out _))
                        sb.Append(tk.Text.ToLowerInvariant());
                    else
                        sb.Append(tk.Text);
                    break;
                case Tk.Function:
                    {
                        int close = TokenStream.SkipBlock(t, i, e);
                        string name = tk.Text.ToLowerInvariant();
                        if (name is "rgb" or "rgba" or "hsl" or "hsla" or "hwb" or "lab" or "lch" or "oklab" or "oklch" or "color")
                        {
                            string raw = Tokenizer.Serialize(t, i, close);
                            if (ColorText(raw) is { } c)
                            {
                                sb.Append(c);
                                i = close - 1;
                                break;
                            }
                        }
                        sb.Append(CanonicalFn.TryGetValue(name, out var cf) ? cf : tk.Text).Append('(');
                        if (name is "var" or "env")
                            sb.Append(Tokenizer.Serialize(t, i + 1, close - 1).Trim());
                        else
                            Emit(prop, t, i + 1, close - 1, sb, name);
                        sb.Append(')');
                        i = close - 1;
                        break;
                    }
                default:
                    sb.Append(tk.ToString());
                    break;
            }
        }
    }

    private static string? ColorText(string css)
    {
        if (!BdvEngine.CssColor.TryParse(css, out var c))
            return null;
        return CColor.From(c).ToString();
    }

    /// <summary>Single spaces; none just inside parentheses or before commas; one after commas.</summary>
    private static string Collapse(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (char ch in s)
        {
            if (ch == ' ' && (sb.Length == 0 || sb[^1] is ' ' or '('))
                continue;
            if (ch is ')' or ',' && sb.Length > 0 && sb[^1] == ' ')
                sb.Length--;
            sb.Append(ch);
        }
        while (sb.Length > 0 && sb[^1] == ' ')
            sb.Length--;
        return sb.ToString();
    }

    private static List<string> SplitTop(string s, char sep)
    {
        var parts = new List<string>();
        int depth = 0, st = 0;
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] == '(')
                depth++;
            else if (s[i] == ')')
                depth--;
            else if (s[i] == sep && depth == 0)
            {
                parts.Add(s[st..i]);
                st = i + 1;
            }
        }
        parts.Add(s[st..]);
        return parts.Select(p => p.Trim()).Where(p => p.Length > 0).ToList();
    }

    private static bool IsColorPart(string p) => p.StartsWith("rgb", StringComparison.Ordinal) || p.StartsWith("#", StringComparison.Ordinal)
        || p == "currentcolor" || (char.IsAsciiLetter(p[0]) && p != "inset" && BdvEngine.CssColor.TryParse(p, out _));

    private static string ShadowsColorFirst(string s)
    {
        if (s == "none")
            return s;
        var shadows = SplitTop(s, ',');
        for (int k = 0; k < shadows.Count; k++)
        {
            var parts = SplitTop(shadows[k], ' ');
            int ci = parts.FindIndex(IsColorPart);
            if (ci > 0)
            {
                var c = parts[ci];
                parts.RemoveAt(ci);
                parts.Insert(0, c);
            }
            shadows[k] = string.Join(' ', parts);
        }
        return string.Join(", ", shadows);
    }

    private static string FourSides(string s)
    {
        var p = SplitTop(s, ' ');
        if (p.Count == 4 && p[1] == p[3])
            p.RemoveAt(3);
        if (p.Count == 3 && p[0] == p[2])
            p.RemoveAt(2);
        if (p.Count == 2 && p[0] == p[1])
            p.RemoveAt(1);
        return string.Join(' ', p);
    }

    private static string Flex(string s)
    {
        var p = SplitTop(s, ' ');
        bool IsNum(string x) => double.TryParse(x, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _);
        if (p.Count == 1)
        {
            if (p[0] == "auto")
                return "1 1 auto";
            if (p[0] == "none")
                return "0 0 auto";
            if (IsNum(p[0]))
                return p[0] + " 1 0%";
            if (p[0] is not ("initial" or "inherit" or "unset" or "revert"))
                return "1 1 " + p[0];
        }
        if (p.Count == 2 && IsNum(p[0]))
            return IsNum(p[1]) ? $"{p[0]} {p[1]} 0%" : $"{p[0]} 1 {p[1]}";
        return s;
    }
}
