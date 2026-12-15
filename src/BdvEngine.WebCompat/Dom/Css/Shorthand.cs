namespace BdvEngine.Dom.Css;

/// <summary>Shorthand → longhand expansion (margin, border, background, font, flex, transition, animation, …).
/// A shorthand whose value contains <c>var()</c> expands into pending-substitution longhands.</summary>
internal static class Shorthand
{
    public static void Expand(string rawName, string value, bool important, List<Declaration> output)
    {
        if (rawName.StartsWith("--"))
        {
            output.Add(new Declaration { Name = rawName, IsCustom = true, Value = value, Important = important, HasVar = HasVar(value) });
            return;
        }
        string name = Props.Canonical(rawName);
        if (name.Length == 0)
            return;                      // accepted and ignored
        value = value.Trim();
        if (value.Length == 0)
            return;
        bool hasVar = HasVar(value);
        if (Props.Shorthands.TryGetValue(name, out var longs))
        {
            if (hasVar)
            {
                foreach (var l in longs)
                    output.Add(new Declaration { Name = Props.NameOf(l), Id = l, Value = value, Important = important, HasVar = true, FromShorthand = name });
                return;
            }
            var parts = ExpandValue(name, value);
            if (parts == null)
                return;                     // invalid: the declaration is dropped
            foreach (var (id, v) in parts)
                output.Add(new Declaration { Name = Props.NameOf(id), Id = id, Value = v, Important = important });
            return;
        }
        if (!Props.TryGet(name, out var pid))
            return;      // unknown property
        output.Add(new Declaration { Name = name, Id = pid, Value = value, Important = important, HasVar = hasVar });
    }

    internal static bool HasVar(string v) => v.Contains("var(", StringComparison.OrdinalIgnoreCase);

    internal static bool IsWideKeyword(string v) => v.Equals("inherit", StringComparison.OrdinalIgnoreCase) || v.Equals("initial", StringComparison.OrdinalIgnoreCase)
        || v.Equals("unset", StringComparison.OrdinalIgnoreCase) || v.Equals("revert", StringComparison.OrdinalIgnoreCase) || v.Equals("revert-layer", StringComparison.OrdinalIgnoreCase);

    /// <summary>Expand a shorthand value (no var()) into (longhand, value) pairs; null when invalid.</summary>
    public static List<(P, string)>? ExpandValue(string name, string value)
    {
        var longs = Props.Shorthands[name];
        if (IsWideKeyword(value))
        {
            var r = new List<(P, string)>();
            foreach (var l in longs)
                r.Add((l, value.ToLowerInvariant()));
            return r;
        }
        var t = Tokenizer.Tokenize(value);
        var cv = Components(t, 0, t.Count);
        switch (name)
        {
            case "margin":
            case "padding":
            case "inset":
            case "border-width":
            case "border-style":
            case "border-color":
                return Box4(longs, t, cv);
            case "border-top":
            case "border-right":
            case "border-bottom":
            case "border-left":
            case "outline":
                return BorderSide(name, longs, t, cv);
            case "border":
                {
                    var side = BorderSide("border-top", new[] { P.BorderTopWidth, P.BorderTopStyle, P.BorderTopColor }, t, cv);
                    if (side == null)
                        return null;
                    var r = new List<(P, string)>();
                    string w = side[0].Item2, s = side[1].Item2, c = side[2].Item2;
                    r.Add((P.BorderTopWidth, w));
                    r.Add((P.BorderRightWidth, w));
                    r.Add((P.BorderBottomWidth, w));
                    r.Add((P.BorderLeftWidth, w));
                    r.Add((P.BorderTopStyle, s));
                    r.Add((P.BorderRightStyle, s));
                    r.Add((P.BorderBottomStyle, s));
                    r.Add((P.BorderLeftStyle, s));
                    r.Add((P.BorderTopColor, c));
                    r.Add((P.BorderRightColor, c));
                    r.Add((P.BorderBottomColor, c));
                    r.Add((P.BorderLeftColor, c));
                    return r;
                }
            case "border-radius":
                return BorderRadius(t, cv);
            case "background":
                return Background(t);
            case "background-position":
                return BackgroundPosition(t);
            case "mask":
                return Mask(t);
            case "mask-position":
                {
                    var bp = BackgroundPosition(t);
                    return bp == null ? null : new() { (P.MaskPositionX, bp[0].Item2), (P.MaskPositionY, bp[1].Item2) };
                }
            case "font":
                return Font(t, cv);
            case "flex":
                return Flex(t, cv);
            case "flex-flow":
                {
                    string dir = "row", wrap = "nowrap";
                    foreach (var (s, e) in cv)
                    {
                        var x = Text(t, s, e).ToLowerInvariant();
                        if (x is "row" or "row-reverse" or "column" or "column-reverse")
                            dir = x;
                        else if (x is "nowrap" or "wrap" or "wrap-reverse")
                            wrap = x;
                        else
                            return null;
                    }
                    return new() { (P.FlexDirection, dir), (P.FlexWrap, wrap) };
                }
            case "gap":
                if (cv.Count is < 1 or > 2)
                    return null;
                return new() { (P.RowGap, Text(t, cv[0])), (P.ColumnGap, Text(t, cv[^1])) };
            case "overflow":
                if (cv.Count is < 1 or > 2)
                    return null;
                return new() { (P.OverflowX, Text(t, cv[0])), (P.OverflowY, Text(t, cv[^1])) };
            case "grid-column":
            case "grid-row":
                {
                    var (a, b) = SlashPair(t, 0, t.Count);
                    if (a.Length == 0)
                        return null;
                    if (b.Length == 0)
                        b = IsCustomIdent(a) ? a : "auto";
                    return new() { (longs[0], a), (longs[1], b) };
                }
            case "grid-area":
                {
                    var parts = SplitSlash(t, 0, t.Count);
                    if (parts.Count == 0 || parts.Count > 4)
                        return null;
                    string rs = parts[0], cs = parts.Count > 1 ? parts[1] : (IsCustomIdent(rs) ? rs : "auto");
                    string re = parts.Count > 2 ? parts[2] : (IsCustomIdent(rs) ? rs : "auto");
                    string ce = parts.Count > 3 ? parts[3] : (IsCustomIdent(cs) ? cs : "auto");
                    return new() { (P.GridRowStart, rs), (P.GridColumnStart, cs), (P.GridRowEnd, re), (P.GridColumnEnd, ce) };
                }
            case "grid-template":
                {
                    if (value.Equals("none", StringComparison.OrdinalIgnoreCase))
                        return new() { (P.GridTemplateRows, "none"), (P.GridTemplateColumns, "none") };
                    var (rows, cols) = SlashPair(t, 0, t.Count);
                    if (rows.Length == 0 || cols.Length == 0)
                        return null;
                    return new() { (P.GridTemplateRows, rows), (P.GridTemplateColumns, cols) };
                }
            case "place-items":
            case "place-content":
            case "place-self":
                {
                    if (cv.Count < 1)
                        return null;
                    // "first last" / "safe center" … : first component(s) for align, the rest for justify
                    string a = Text(t, cv[0]), b = cv.Count > 1 ? Text(t, cv[^1]) : a;
                    if (name == "place-items" && cv.Count == 1 && a.Equals("baseline", StringComparison.OrdinalIgnoreCase))
                        b = "baseline";
                    return new() { (longs[0], a), (longs[1], b) };
                }
            case "border-image":
                return BorderImage(t, cv);
            case "transition":
                return Transition(t);
            case "animation":
                return Animation(t);
            case "text-decoration":
                {
                    var lines = new List<string>();
                    string style = "solid", color = "currentcolor", thick = "auto";
                    foreach (var (s, e) in cv)
                    {
                        var x = Text(t, s, e);
                        var xl = x.ToLowerInvariant();
                        if (xl is "underline" or "overline" or "line-through" or "blink" or "none")
                        {
                            if (xl != "none")
                                lines.Add(xl);
                        }
                        else if (xl is "solid" or "double" or "dotted" or "dashed" or "wavy")
                            style = xl;
                        else if (IsColor(t, s, e))
                            color = x;
                        else if (IsLength(t, s, e) || xl is "auto" or "from-font")
                            thick = x;
                        else
                            return null;
                    }
                    return new() { (P.TextDecorationLine, lines.Count == 0 ? "none" : string.Join(' ', lines)), (P.TextDecorationStyle, style), (P.TextDecorationColor, color), (P.TextDecorationThickness, thick) };
                }
            case "-webkit-text-stroke":
                {
                    string w = "0", c = "currentcolor";
                    foreach (var (s, e) in cv)
                    {
                        if (IsLength(t, s, e) || Text(t, s, e) is "thin" or "medium" or "thick")
                            w = Text(t, s, e);
                        else
                            c = Text(t, s, e);
                    }
                    return new() { (P.WebkitTextStrokeWidth, w), (P.WebkitTextStrokeColor, c) };
                }
            case "list-style":
                {
                    string type = "disc", pos = "outside";
                    foreach (var (s, e) in cv)
                    {
                        var x = Text(t, s, e).ToLowerInvariant();
                        if (x is "inside" or "outside")
                        {
                            pos = x;
                            continue;
                        }
                        if (t[s].Type is Tk.Url || x.StartsWith("url("))
                            continue;
                        type = x;
                    }
                    return new() { (P.ListStyleType, type), (P.ListStylePosition, pos) };
                }
            // [dom-layout] multi-column / container shorthands
            case "columns":
                {
                    string count = "auto", width = "auto";
                    if (cv.Count is < 1 or > 2)
                        return null;
                    foreach (var (s, e) in cv)
                    {
                        var x = Text(t, s, e).ToLowerInvariant();
                        if (x == "auto")
                            continue;
                        if (t[s].Type == Tk.Number && e == s + 1)
                            count = x;
                        else if (IsLength(t, s, e))
                            width = x;
                        else
                            return null;
                    }
                    return new() { (P.ColumnWidth, width), (P.ColumnCount, count) };
                }
            case "column-rule":
                {
                    var side = BorderSide("border-top", new[] { P.BorderTopWidth, P.BorderTopStyle, P.BorderTopColor }, t, cv);
                    if (side == null)
                        return null;
                    return new() { (P.ColumnRuleWidth, side[0].Item2), (P.ColumnRuleStyle, side[1].Item2), (P.ColumnRuleColor, side[2].Item2) };
                }
            case "container":
                {
                    int slash = -1;
                    for (int i = 0; i < t.Count; i++)
                    if (t[i].IsDelim('/'))
                        slash = i;
                    string names = slash < 0 ? Tokenizer.Serialize(t, 0, t.Count).Trim() : Tokenizer.Serialize(t, 0, slash).Trim();
                    string type = slash < 0 ? "normal" : Tokenizer.Serialize(t, slash + 1, t.Count).Trim();
                    return new() { (P.ContainerName, names.Length == 0 ? "none" : names), (P.ContainerType, type) };
                }
            case "font-variant":
                {
                    string caps = "normal", num = "normal";
                    var nums = new List<string>();
                    foreach (var (s, e) in cv)
                    {
                        var x = Text(t, s, e).ToLowerInvariant();
                        if (x is "small-caps" or "all-small-caps" or "petite-caps" or "all-petite-caps" or "unicase" or "titling-caps")
                            caps = x;
                        else if (x is "tabular-nums" or "proportional-nums" or "lining-nums" or "oldstyle-nums" or "slashed-zero" or "ordinal" or "diagonal-fractions" or "stacked-fractions")
                            nums.Add(x);
                        else if (x == "normal" || x == "none")
                        {
                        }
                    }
                    if (nums.Count > 0)
                        num = string.Join(' ', nums);
                    return new() { (P.FontVariantCaps, caps), (P.FontVariantNumeric, num) };
                }
        }
        return null;
    }

    /// <summary><c>border-image: source || slice [/ width | / width? / outset]? || repeat</c>.</summary>
    private static List<(P, string)>? BorderImage(List<Token> t, List<(int s, int e)> cv)
    {
        string? source = null, repeat = null;
        var slice = new List<string>();
        var width = new List<string>();
        var outset = new List<string>();
        int part = 0;   // 0 slice, 1 width, 2 outset
        bool sawSlice = false;
        for (int i = 0; i < cv.Count; i++)
        {
            var (s, e) = cv[i];
            var tk = t[s];
            if (tk.IsDelim('/'))
            {
                if (!sawSlice || part >= 2)
                    return null;
                part++;
                continue;
            }
            if (tk.Type == Tk.Ident)
            {
                var x = tk.Text.ToLowerInvariant();
                if (x is "stretch" or "repeat" or "round" or "space")
                {
                    if (part != 0 && !(sawSlice && part > 0))
                        return null;
                    repeat = repeat == null ? x : repeat + " " + x;
                    part = 3;
                    continue;
                }
                if (x == "none" && source == null)
                {
                    source = "none";
                    continue;
                }
                if (x == "fill" && part == 0)
                {
                    slice.Add("fill");
                    sawSlice = true;
                    continue;
                }
                if (x == "auto" && part == 1)
                {
                    width.Add("auto");
                    continue;
                }
                return null;
            }
            if (tk.Type is Tk.Url || (tk.Type == Tk.Function && (tk.Text.EndsWith("gradient") || tk.Text is "url" or "image-set" or "-webkit-image-set")))
            {
                if (source != null)
                    return null;
                source = Text(t, s, e);
                if (part > 0 && part < 3)
                    part = 3;
                continue;
            }
            if (part == 0)
            {
                if (tk.Type is not (Tk.Number or Tk.Percentage))
                    return null;
                slice.Add(Text(t, s, e));
                sawSlice = true;
            }
            else if (part == 1)
                width.Add(Text(t, s, e));
            else if (part == 2)
                outset.Add(Text(t, s, e));
            else
                return null;
        }
        return new()
        {
            (P.BorderImageSource, source ?? "none"),
            (P.BorderImageSlice, slice.Count == 0 ? "100%" : string.Join(' ', slice)),
            (P.BorderImageWidth, width.Count == 0 ? "1" : string.Join(' ', width)),
            (P.BorderImageOutset, outset.Count == 0 ? "0" : string.Join(' ', outset)),
            (P.BorderImageRepeat, repeat ?? "stretch"),
        };
    }

    // ── component values ─────────────────────────────────────────────────────────

    /// <summary>Top-level component values of [start, end) (functions / blocks as one), whitespace skipped.</summary>
    internal static List<(int s, int e)> Components(List<Token> t, int start, int end)
    {
        var r = new List<(int, int)>();
        int i = start;
        while (i < end)
        {
            var ty = t[i].Type;
            if (ty == Tk.Whitespace)
            {
                i++;
                continue;
            }
            int j = ty is Tk.Function or Tk.LParen or Tk.LBracket or Tk.LBrace ? TokenStream.SkipBlock(t, i, end) : i + 1;
            r.Add((i, j));
            i = j;
        }
        return r;
    }

    internal static string Text(List<Token> t, int s, int e) => Tokenizer.Serialize(t, s, e);
    internal static string Text(List<Token> t, (int s, int e) r) => Tokenizer.Serialize(t, r.s, r.e);

    private static readonly HashSet<string> LengthUnits = new(StringComparer.OrdinalIgnoreCase)
    {
        "px", "em", "rem", "ex", "ch", "vw", "vh", "vmin", "vmax", "cm", "mm", "in", "pt", "pc", "q", "lh", "rlh", "cap", "ic",
        "svw", "svh", "lvw", "lvh", "dvw", "dvh", "cqw", "cqh", "cqi", "cqb", "cqmin", "cqmax",
    };

    internal static bool IsLengthUnit(string u) => LengthUnits.Contains(u);

    /// <summary>A length / percentage / number 0 / math function component.</summary>
    internal static bool IsLength(List<Token> t, int s, int e)
    {
        if (e - s < 1)
            return false;
        var tk = t[s];
        if (e - s == 1)
            return tk.Type == Tk.Percentage || (tk.Type == Tk.Dimension && IsLengthUnit(tk.Text)) || (tk.Type == Tk.Number && tk.Num == 0);
        return tk.Type == Tk.Function && tk.Text is "calc" or "min" or "max" or "clamp" or "-webkit-calc";
    }

    internal static bool IsColor(List<Token> t, int s, int e)
    {
        var tk = t[s];
        if (tk.Type == Tk.Hash)
            return true;
        if (tk.Type == Tk.Function)
            return tk.Text is "rgb" or "rgba" or "hsl" or "hsla" or "hwb" or "lab" or "lch" or "oklab" or "oklch" or "color" or "color-mix" or "light-dark";
        if (tk.Type == Tk.Ident)
        {
            var x = tk.Text.ToLowerInvariant();
            if (x is "transparent" or "currentcolor")
                return true;
            if (SystemColors.TryGet(x, out _))
                return true;
            return CssColor.TryParse(x, out _);
        }
        return false;
    }

    internal static bool IsImage(List<Token> t, int s, int e)
    {
        var tk = t[s];
        if (tk.Type == Tk.Url)
            return true;
        if (tk.Type == Tk.Function)
            return tk.Text is "url" or "linear-gradient" or "radial-gradient" or "conic-gradient" or "repeating-linear-gradient"
            or "repeating-radial-gradient" or "repeating-conic-gradient" or "-webkit-linear-gradient" or "-webkit-radial-gradient" or "image-set" or "-webkit-image-set" or "image";
        return false;
    }

    private static bool IsCustomIdent(string s) => s.Length > 0 && (char.IsLetter(s[0]) || s[0] == '_' || s[0] == '-') && !s.Equals("auto", StringComparison.OrdinalIgnoreCase) && !s.StartsWith("span", StringComparison.OrdinalIgnoreCase);

    private static List<(P, string)>? Box4(P[] longs, List<Token> t, List<(int s, int e)> cv)
    {
        if (cv.Count is < 1 or > 4)
            return null;
        string a = Text(t, cv[0]);
        string b = cv.Count > 1 ? Text(t, cv[1]) : a;
        string c = cv.Count > 2 ? Text(t, cv[2]) : a;
        string d = cv.Count > 3 ? Text(t, cv[3]) : b;
        return new() { (longs[0], a), (longs[1], b), (longs[2], c), (longs[3], d) };
    }

    private static readonly HashSet<string> BorderStyles = new(StringComparer.OrdinalIgnoreCase)
    { "none", "hidden", "dotted", "dashed", "solid", "double", "groove", "ridge", "inset", "outset", "auto" };

    private static List<(P, string)>? BorderSide(string name, P[] longs, List<Token> t, List<(int s, int e)> cv)
    {
        string? w = null, st = null, col = null;
        foreach (var (s, e) in cv)
        {
            var x = Text(t, s, e);
            var xl = x.ToLowerInvariant();
            if (w == null && (IsLength(t, s, e) || xl is "thin" or "medium" or "thick"))
                w = x;
            else if (st == null && BorderStyles.Contains(xl))
                st = xl;
            else if (col == null && (IsColor(t, s, e) || (name == "outline" && xl == "invert")))
                col = x;
            else
                return null;
        }
        if (name == "outline")
            return new() { (P.OutlineColor, col ?? "currentcolor"), (P.OutlineStyle, st ?? "none"), (P.OutlineWidth, w ?? "medium") };
        return new() { (longs[0], w ?? "medium"), (longs[1], st ?? "none"), (longs[2], col ?? "currentcolor") };
    }

    private static List<(P, string)>? BorderRadius(List<Token> t, List<(int s, int e)> cv)
    {
        var h = new List<string>();
        var v = new List<string>();
        bool slash = false;
        foreach (var (s, e) in cv)
        {
            if (t[s].IsDelim('/'))
            {
                if (slash)
                    return null;
                slash = true;
                continue;
            }
            (slash ? v : h).Add(Text(t, s, e));
        }
        if (h.Count is < 1 or > 4 || (slash && v.Count is < 1 or > 4))
            return null;
        static string[] Four(List<string> l) => new[] { l[0], l.Count > 1 ? l[1] : l[0], l.Count > 2 ? l[2] : l[0], l.Count > 3 ? l[3] : (l.Count > 1 ? l[1] : l[0]) };
        var H = Four(h);
        var V = slash ? Four(v) : H;
        return new()
        {
            (P.BorderTopLeftRadius, H[0] == V[0] ? H[0] : H[0] + " " + V[0]),
            (P.BorderTopRightRadius, H[1] == V[1] ? H[1] : H[1] + " " + V[1]),
            (P.BorderBottomRightRadius, H[2] == V[2] ? H[2] : H[2] + " " + V[2]),
            (P.BorderBottomLeftRadius, H[3] == V[3] ? H[3] : H[3] + " " + V[3]),
        };
    }

    private static readonly HashSet<string> RepeatWords = new(StringComparer.OrdinalIgnoreCase) { "repeat", "repeat-x", "repeat-y", "no-repeat", "space", "round" };
    private static readonly HashSet<string> BoxWords = new(StringComparer.OrdinalIgnoreCase) { "border-box", "padding-box", "content-box", "text" };
    private static readonly HashSet<string> PosWords = new(StringComparer.OrdinalIgnoreCase) { "left", "right", "top", "bottom", "center" };

    private static List<(P, string)>? Background(List<Token> t)
    {
        var layers = TokenStream.SplitCommas(t, 0, t.Count);
        var img = new List<string>();
        var px = new List<string>();
        var py = new List<string>();
        var size = new List<string>();
        var rep = new List<string>();
        var att = new List<string>();
        var org = new List<string>();
        var clip = new List<string>();
        string color = "transparent";
        for (int li = 0; li < layers.Count; li++)
        {
            var (ls, le) = layers[li];
            var cv = Components(t, ls, le);
            string? image = null, repeat = null, attach = null, origin = null, clp = null, sz = null, col = null;
            string? posX = null, posY = null;
            for (int k = 0; k < cv.Count; k++)
            {
                var (s, e) = cv[k];
                var x = Text(t, s, e);
                var xl = x.ToLowerInvariant();
                if (image == null && (IsImage(t, s, e) || xl == "none"))
                {
                    image = x;
                    continue;
                }
                if (RepeatWords.Contains(xl))
                {
                    if (repeat != null && repeat.Contains(' '))
                        return null;
                    repeat = repeat == null ? xl : repeat + " " + xl;
                    continue;
                }
                if (xl is "scroll" or "fixed" or "local")
                {
                    attach = xl;
                    continue;
                }
                if (BoxWords.Contains(xl))
                {
                    if (origin == null)
                        origin = xl;
                    else
                        clp = xl;
                    continue;
                }
                if (PosWords.Contains(xl) || IsLength(t, s, e))
                {
                    if (posX != null)
                        return null;
                    // position: consume components until a non-position one or a '/'
                    int k2 = k;
                    var pc = new List<(int, int)>();
                    while (k2 < cv.Count)
                    {
                        var (s2, e2) = cv[k2];
                        var y = Text(t, s2, e2).ToLowerInvariant();
                        if (PosWords.Contains(y) || IsLength(t, s2, e2))
                        {
                            pc.Add(cv[k2]);
                            k2++;
                        }
                        else
                            break;
                    }
                    var pos = PositionXY(t, pc);
                    if (pos == null)
                        return null;
                    (posX, posY) = pos.Value;
                    k = k2 - 1;
                    // "/ size"
                    if (k2 < cv.Count && t[cv[k2].s].IsDelim('/'))
                    {
                        int k3 = k2 + 1;
                        var sc = new List<string>();
                        while (k3 < cv.Count && sc.Count < 2)
                        {
                            var (s3, e3) = cv[k3];
                            var z = Text(t, s3, e3).ToLowerInvariant();
                            if (z is "cover" or "contain" or "auto" || IsLength(t, s3, e3))
                            {
                                sc.Add(Text(t, s3, e3));
                                k3++;
                                if (z is "cover" or "contain")
                                    break;
                            }
                            else
                                break;
                        }
                        if (sc.Count == 0)
                            return null;
                        sz = string.Join(' ', sc);
                        k = k3 - 1;
                    }
                    continue;
                }
                if (li == layers.Count - 1 && col == null && IsColor(t, s, e))
                {
                    col = x;
                    continue;
                }
                return null;
            }
            img.Add(image ?? "none");
            px.Add(posX ?? "0%");
            py.Add(posY ?? "0%");
            size.Add(sz ?? "auto");
            rep.Add(repeat ?? "repeat");
            att.Add(attach ?? "scroll");
            org.Add(origin ?? "padding-box");
            clip.Add(clp ?? origin ?? "border-box");
            if (col != null)
                color = col;
        }
        return new()
        {
            (P.BackgroundImage, string.Join(", ", img)), (P.BackgroundPositionX, string.Join(", ", px)), (P.BackgroundPositionY, string.Join(", ", py)),
            (P.BackgroundSize, string.Join(", ", size)), (P.BackgroundRepeat, string.Join(", ", rep)), (P.BackgroundAttachment, string.Join(", ", att)),
            (P.BackgroundOrigin, string.Join(", ", org)), (P.BackgroundClip, string.Join(", ", clip)), (P.BackgroundColor, color),
        };
    }

    private static readonly HashSet<string> MaskBoxWords = new(StringComparer.OrdinalIgnoreCase)
        { "border-box", "padding-box", "content-box", "fill-box", "stroke-box", "view-box", "margin-box" };

    /// <summary>[mask] CSS Masking 1 <c>mask</c> shorthand: per layer &lt;mask-reference&gt; || &lt;position&gt; [ / &lt;bg-size&gt; ]? ||
    /// &lt;repeat-style&gt; || &lt;geometry-box&gt; || [ &lt;geometry-box&gt; | no-clip ] || &lt;compositing-operator&gt; || &lt;masking-mode&gt;
    /// (one box sets origin and clip, two set origin then clip).</summary>
    private static List<(P, string)>? Mask(List<Token> t)
    {
        var layers = TokenStream.SplitCommas(t, 0, t.Count);
        var img = new List<string>();
        var px = new List<string>();
        var py = new List<string>();
        var size = new List<string>();
        var rep = new List<string>();
        var org = new List<string>();
        var clip = new List<string>();
        var mode = new List<string>();
        var comp = new List<string>();
        for (int li = 0; li < layers.Count; li++)
        {
            var (ls, le) = layers[li];
            var cv = Components(t, ls, le);
            string? image = null, repeat = null, origin = null, clp = null, sz = null, md = null, cp = null, posX = null, posY = null;
            for (int k = 0; k < cv.Count; k++)
            {
                var (s, e) = cv[k];
                var x = Text(t, s, e);
                var xl = x.ToLowerInvariant();
                if (image == null && (IsImage(t, s, e) || xl == "none"))
                {
                    image = x;
                    continue;
                }
                if (RepeatWords.Contains(xl))
                {
                    if (repeat != null && repeat.Contains(' '))
                        return null;
                    repeat = repeat == null ? xl : repeat + " " + xl;
                    continue;
                }
                if (MaskBoxWords.Contains(xl))
                {
                    if (origin == null)
                        origin = xl;
                    else if (clp == null)
                        clp = xl;
                    else
                        return null;
                    continue;
                }
                if (xl == "no-clip")
                {
                    if (clp != null)
                        return null;
                    clp = xl;
                    continue;
                }
                if (xl is "add" or "subtract" or "intersect" or "exclude")
                {
                    if (cp != null)
                        return null;
                    cp = xl;
                    continue;
                }
                if (xl is "alpha" or "luminance" or "match-source")
                {
                    if (md != null)
                        return null;
                    md = xl;
                    continue;
                }
                if (PosWords.Contains(xl) || IsLength(t, s, e))
                {
                    if (posX != null)
                        return null;
                    int k2 = k;
                    var pc = new List<(int, int)>();
                    while (k2 < cv.Count)
                    {
                        var (s2, e2) = cv[k2];
                        var y = Text(t, s2, e2).ToLowerInvariant();
                        if (PosWords.Contains(y) || IsLength(t, s2, e2))
                        {
                            pc.Add(cv[k2]);
                            k2++;
                        }
                        else
                            break;
                    }
                    var pos = PositionXY(t, pc);
                    if (pos == null)
                        return null;
                    (posX, posY) = pos.Value;
                    k = k2 - 1;
                    if (k2 < cv.Count && t[cv[k2].s].IsDelim('/'))
                    {
                        int k3 = k2 + 1;
                        var sc = new List<string>();
                        while (k3 < cv.Count && sc.Count < 2)
                        {
                            var (s3, e3) = cv[k3];
                            var z = Text(t, s3, e3).ToLowerInvariant();
                            if (z is "cover" or "contain" or "auto" || IsLength(t, s3, e3))
                            {
                                sc.Add(Text(t, s3, e3));
                                k3++;
                                if (z is "cover" or "contain")
                                    break;
                            }
                            else
                                break;
                        }
                        if (sc.Count == 0)
                            return null;
                        sz = string.Join(' ', sc);
                        k = k3 - 1;
                    }
                    continue;
                }
                return null;
            }
            img.Add(image ?? "none");
            px.Add(posX ?? "0%");
            py.Add(posY ?? "0%");
            size.Add(sz ?? "auto");
            rep.Add(repeat ?? "repeat");
            org.Add(origin ?? "border-box");
            clip.Add(clp ?? origin ?? "border-box");
            mode.Add(md ?? "match-source");
            comp.Add(cp ?? "add");
        }
        return new()
        {
            (P.MaskImage, string.Join(", ", img)), (P.MaskPositionX, string.Join(", ", px)), (P.MaskPositionY, string.Join(", ", py)),
            (P.MaskSize, string.Join(", ", size)), (P.MaskRepeat, string.Join(", ", rep)), (P.MaskOrigin, string.Join(", ", org)),
            (P.MaskClip, string.Join(", ", clip)), (P.MaskMode, string.Join(", ", mode)), (P.MaskComposite, string.Join(", ", comp)),
        };
    }

    private static List<(P, string)>? BackgroundPosition(List<Token> t)
    {
        var xs = new List<string>();
        var ys = new List<string>();
        foreach (var (s, e) in TokenStream.SplitCommas(t, 0, t.Count))
        {
            var pos = PositionXY(t, Components(t, s, e));
            if (pos == null)
                return null;
            xs.Add(pos.Value.x);
            ys.Add(pos.Value.y);
        }
        return new() { (P.BackgroundPositionX, string.Join(", ", xs)), (P.BackgroundPositionY, string.Join(", ", ys)) };
    }

    /// <summary>CSS &lt;position&gt; (1–4 components) → (x, y) texts usable as background-position-x / -y.</summary>
    internal static (string x, string y)? PositionXY(List<Token> t, List<(int s, int e)> pc)
    {
        if (pc.Count == 0 || pc.Count > 4)
            return null;
        string Tx((int s, int e) r) => Text(t, r);
        string L((int s, int e) r) => Tx(r).ToLowerInvariant();
        if (pc.Count == 1)
        {
            var a = L(pc[0]);
            if (a is "top" or "bottom")
                return ("center", a);
            if (a is "left" or "right" or "center")
                return (a, "center");
            return (Tx(pc[0]), "center");
        }
        if (pc.Count == 2)
        {
            var a = L(pc[0]);
            var b = L(pc[1]);
            bool aV = a is "top" or "bottom", bH = b is "left" or "right";
            if (aV || bH)
                return (Tx(pc[1]), Tx(pc[0]));   // "top left" / "center left"
            return (Tx(pc[0]), Tx(pc[1]));
        }
        // 3/4 values: keyword offset pairs ("right 10px top 5px", "left 4px center")
        string? x = null, y = null;
        int i = 0;
        while (i < pc.Count)
        {
            var k = L(pc[i]);
            string part = Tx(pc[i]);
            if (i + 1 < pc.Count && !PosWords.Contains(L(pc[i + 1])))
            {
                part += " " + Tx(pc[i + 1]);
                i += 2;
            }
            else
                i++;
            if (k is "left" or "right")
                x = part;
            else if (k is "top" or "bottom")
                y = part;
            else if (k == "center")
            {
                if (x == null)
                    x = "center";
                else
                    y = "center";
            }
            else
                return null;
        }
        return (x ?? "center", y ?? "center");
    }

    private static List<(P, string)>? Font(List<Token> t, List<(int s, int e)> cv)
    {
        if (cv.Count == 1 && t[cv[0].s].Type == Tk.Ident)
        {
            // system fonts: caption, menu, status-bar, … → Chrome's system-ui 13px
            var x = Text(t, cv[0]).ToLowerInvariant();
            if (x is "caption" or "icon" or "menu" or "message-box" or "small-caption" or "status-bar" or "-webkit-small-control")
                return new() { (P.FontStyle, "normal"), (P.FontVariantCaps, "normal"), (P.FontWeight, "normal"), (P.FontStretch, "normal"),
                    (P.FontSize, "13.333333px"), (P.LineHeight, "normal"), (P.FontFamily, "system-ui"), (P.FontVariantNumeric, "normal"), (P.FontKerning, "auto") };
        }
        string style = "normal", variant = "normal", weight = "normal", stretch = "normal";
        int i = 0;
        for (; i < cv.Count; i++)
        {
            var (s, e) = cv[i];
            var x = Text(t, s, e).ToLowerInvariant();
            if (x == "normal")
                continue;
            if (x is "italic" or "oblique")
            {
                style = x;
                continue;
            }
            if (x == "small-caps")
            {
                variant = x;
                continue;
            }
            if (x is "bold" or "bolder" or "lighter")
            {
                weight = x;
                continue;
            }
            if (t[s].Type == Tk.Number && e - s == 1 && t[s].Num >= 1 && t[s].Num <= 1000)
            {
                weight = Text(t, s, e);
                continue;
            }
            if (x is "ultra-condensed" or "extra-condensed" or "condensed" or "semi-condensed" or "semi-expanded" or "expanded" or "extra-expanded" or "ultra-expanded")
            {
                stretch = x;
                continue;
            }
            break;
        }
        if (i >= cv.Count)
            return null;
        // size [/ line-height]
        var (ss, se) = cv[i];
        string size = Text(t, ss, se);
        if (!(IsLength(t, ss, se) || size.ToLowerInvariant() is "xx-small" or "x-small" or "small" or "medium" or "large" or "x-large" or "xx-large" or "xxx-large" or "larger" or "smaller"))
            return null;
        i++;
        string lh = "normal";
        if (i < cv.Count && t[cv[i].s].IsDelim('/'))
        {
            if (i + 1 >= cv.Count)
                return null;
            lh = Text(t, cv[i + 1]);
            i += 2;
        }
        if (i >= cv.Count)
            return null;
        string family = Tokenizer.Serialize(t, cv[i].s, cv[^1].e);
        return new()
        {
            (P.FontStyle, style), (P.FontVariantCaps, variant), (P.FontWeight, weight), (P.FontStretch, stretch),
            (P.FontSize, size), (P.LineHeight, lh), (P.FontFamily, family), (P.FontVariantNumeric, "normal"), (P.FontKerning, "auto"),
        };
    }

    private static List<(P, string)>? Flex(List<Token> t, List<(int s, int e)> cv)
    {
        if (cv.Count == 1)
        {
            var x = Text(t, cv[0]).ToLowerInvariant();
            if (x == "none")
                return new() { (P.FlexGrow, "0"), (P.FlexShrink, "0"), (P.FlexBasis, "auto") };
            if (x == "auto")
                return new() { (P.FlexGrow, "1"), (P.FlexShrink, "1"), (P.FlexBasis, "auto") };
        }
        string? grow = null, shrink = null, basis = null;
        foreach (var (s, e) in cv)
        {
            var tk = t[s];
            if (e - s == 1 && tk.Type == Tk.Number && !(grow != null && shrink != null))
            {
                if (grow == null)
                    grow = Text(t, s, e);
                else if (shrink == null)
                    shrink = Text(t, s, e);
                else
                    return null;
                continue;
            }
            var x = Text(t, s, e);
            if (basis == null && (IsLength(t, s, e) || x.ToLowerInvariant() is "auto" or "content" or "min-content" or "max-content" or "fit-content"))
            {
                basis = x;
                continue;
            }
            return null;
        }
        // `flex: <number>` → basis 0%; `flex: <basis>` → 1 1 basis
        return new() { (P.FlexGrow, grow ?? "1"), (P.FlexShrink, shrink ?? "1"), (P.FlexBasis, basis ?? (grow != null ? "0%" : "auto")) };
    }

    private static (string a, string b) SlashPair(List<Token> t, int s, int e)
    {
        var parts = SplitSlash(t, s, e);
        return (parts.Count > 0 ? parts[0] : "", parts.Count > 1 ? parts[1] : "");
    }

    private static List<string> SplitSlash(List<Token> t, int s, int e)
    {
        var r = new List<string>();
        int depth = 0, st = s;
        for (int i = s; i < e; i++)
        {
            var ty = t[i].Type;
            if (ty is Tk.Function or Tk.LParen or Tk.LBracket)
                depth++;
            else if (ty is Tk.RParen or Tk.RBracket)
                depth--;
            else if (depth == 0 && t[i].IsDelim('/'))
            {
                r.Add(Text(t, st, i));
                st = i + 1;
            }
        }
        r.Add(Text(t, st, e));
        return r;
    }

    private static bool IsTime(List<Token> t, int s, int e) => e - s == 1 && t[s].Type == Tk.Dimension && t[s].Text is "s" or "ms";
    private static bool IsTiming(List<Token> t, int s, int e)
    {
        var tk = t[s];
        if (tk.Type == Tk.Function)
            return tk.Text is "cubic-bezier" or "steps" or "linear";
        return tk.Type == Tk.Ident && tk.Text.ToLowerInvariant() is "ease" or "linear" or "ease-in" or "ease-out" or "ease-in-out" or "step-start" or "step-end";
    }

    private static List<(P, string)>? Transition(List<Token> t)
    {
        var props = new List<string>();
        var durs = new List<string>();
        var tfs = new List<string>();
        var dels = new List<string>();
        foreach (var (ls, le) in TokenStream.SplitCommas(t, 0, t.Count))
        {
            string? prop = null, dur = null, tf = null, del = null;
            foreach (var (s, e) in Components(t, ls, le))
            {
                if (IsTime(t, s, e))
                {
                    if (dur == null)
                        dur = Text(t, s, e);
                    else if (del == null)
                        del = Text(t, s, e);
                    else
                        return null;
                    continue;
                }
                if (tf == null && IsTiming(t, s, e))
                {
                    tf = Text(t, s, e);
                    continue;
                }
                if (prop == null && t[s].Type == Tk.Ident)
                {
                    prop = Text(t, s, e).ToLowerInvariant();
                    continue;
                }
                if (t[s].Type == Tk.Ident && t[s].Text.Equals("allow-discrete", StringComparison.OrdinalIgnoreCase))
                    continue;
                return null;
            }
            props.Add(prop ?? "all");
            durs.Add(dur ?? "0s");
            tfs.Add(tf ?? "ease");
            dels.Add(del ?? "0s");
        }
        return new() { (P.TransitionProperty, string.Join(", ", props)), (P.TransitionDuration, string.Join(", ", durs)),
            (P.TransitionTimingFunction, string.Join(", ", tfs)), (P.TransitionDelay, string.Join(", ", dels)) };
    }

    private static List<(P, string)>? Animation(List<Token> t)
    {
        var names = new List<string>();
        var durs = new List<string>();
        var tfs = new List<string>();
        var dels = new List<string>();
        var iters = new List<string>();
        var dirs = new List<string>();
        var fills = new List<string>();
        var plays = new List<string>();
        foreach (var (ls, le) in TokenStream.SplitCommas(t, 0, t.Count))
        {
            string? name = null, dur = null, tf = null, del = null, it = null, dir = null, fill = null, play = null;
            foreach (var (s, e) in Components(t, ls, le))
            {
                var x = Text(t, s, e);
                var xl = x.ToLowerInvariant();
                if (IsTime(t, s, e))
                {
                    if (dur == null)
                        dur = x;
                    else if (del == null)
                        del = x;
                    else
                        return null;
                    continue;
                }
                if (tf == null && IsTiming(t, s, e))
                {
                    tf = x;
                    continue;
                }
                if (it == null && (xl == "infinite" || (e - s == 1 && t[s].Type == Tk.Number)))
                {
                    it = xl;
                    continue;
                }
                if (dir == null && xl is "normal" or "reverse" or "alternate" or "alternate-reverse")
                {
                    dir = xl;
                    continue;
                }
                if (fill == null && xl is "none" or "forwards" or "backwards" or "both")
                {
                    fill = xl;
                    continue;
                }
                if (play == null && xl is "running" or "paused")
                {
                    play = xl;
                    continue;
                }
                if (name == null && (t[s].Type is Tk.Ident or Tk.String))
                {
                    name = t[s].Type == Tk.String ? t[s].Text : x;
                    continue;
                }
                return null;
            }
            names.Add(name ?? "none");
            durs.Add(dur ?? "0s");
            tfs.Add(tf ?? "ease");
            dels.Add(del ?? "0s");
            iters.Add(it ?? "1");
            dirs.Add(dir ?? "normal");
            fills.Add(fill ?? "none");
            plays.Add(play ?? "running");
        }
        return new()
        {
            (P.AnimationName, string.Join(", ", names)), (P.AnimationDuration, string.Join(", ", durs)), (P.AnimationTimingFunction, string.Join(", ", tfs)),
            (P.AnimationDelay, string.Join(", ", dels)), (P.AnimationIterationCount, string.Join(", ", iters)), (P.AnimationDirection, string.Join(", ", dirs)),
            (P.AnimationFillMode, string.Join(", ", fills)), (P.AnimationPlayState, string.Join(", ", plays)),
        };
    }
}
