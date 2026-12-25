namespace BdvEngine.Dom.Css;

/// <summary>One longhand (or custom property) declaration after shorthand expansion.</summary>
internal sealed class Declaration
{
    public string Name = "";        // canonical longhand name, or "--custom"
    public P Id = (P)(-1);
    public bool IsCustom;
    public string Value = "";       // the value text (for a pending shorthand: the whole shorthand value)
    public bool Important;
    public bool HasVar;
    /// <summary>Set when the declaration comes from a shorthand whose value had <c>var()</c>: the longhand's value is
    /// extracted per element after substitution.</summary>
    public string? FromShorthand;
    /// <summary>From an element's style attribute / inline style (not cached: those values change freely).</summary>
    public bool Inline;
    /// <summary>[dom-layout] 0 not known yet, 1 no, 2 the value has ch / ex units (not cacheable per font size).</summary>
    internal sbyte FontRel;
    /// <summary>Computed-value cache of a stylesheet declaration: the applied value in a donor style, for one context
    /// (the substituted value text for var(), font size, root font size, viewport, DPR).</summary>
    internal ComputedStyle? CacheDonor;
    internal bool CacheValid, CacheOk;
    internal string? CacheValue;
    internal float CacheFs, CacheRfs, CacheVw, CacheVh, CacheDpr;

    public override string ToString() => Name + ": " + Value + (Important ? " !important" : "");
}

internal enum Origin : byte
{
    UserAgent, Author
}

internal sealed class StyleRule
{
    public ComplexSelector[] Selectors = Array.Empty<ComplexSelector>();
    public Declaration[] Decls = Array.Empty<Declaration>();
    public bool HasImportant;
    public int Order;               // source order within the cascade (sheet order × rule order)
    public string? Media;           // @media condition (evaluated at match time)
    public ContainerCond? Container; // [dom-layout] @container condition (evaluated at match time against the container's size)
    public StyleSheet Sheet = null!;
    public string SelectorText = "";
    /// <summary>CSSOM: <c>rule.selectorText</c> / <c>rule.style</c>.</summary>
    public string selectorText => SelectorText;
    public override string ToString() => SelectorText + " { " + string.Join("; ", Decls.Select(d => d.ToString())) + " }";
}

internal sealed class Keyframe
{
    public float[] Offsets = Array.Empty<float>();
    public Declaration[] Decls = Array.Empty<Declaration>();
    public string? TimingFunction;  // animation-timing-function inside the keyframe
}

internal sealed class KeyframesRule
{
    public string Name = "";
    public List<Keyframe> Frames = new();
}

internal sealed class FontFaceRule
{
    public string Family = "";
    public List<string> Sources = new();   // local(...) names / url(...) paths
    public int WeightMin = 400, WeightMax = 400;
    public bool Italic;
    /// <summary>[dom-text] <c>format()</c> hint of each source (null = none), parallel to <see cref="Sources"/>.</summary>
    public List<string?> Formats = new();
    /// <summary>[dom-text] <c>font-style: oblique</c> (Italic is set too: both match italic requests).</summary>
    public bool Oblique;
    /// <summary>[dom-text] <c>unicode-range</c> (null = all code points).</summary>
    public (int Lo, int Hi)[]? UnicodeRange;
    /// <summary>[underhock] <c>size-adjust</c>: every glyph and metric of the face times this (1 = 100%).</summary>
    public double SizeAdjust = 1;
    /// <summary>[dom-text] The URL of the stylesheet the rule is in (a <c>&lt;link rel=stylesheet&gt;</c> sheet): relative <c>url()</c>
    /// sources resolve against it; null = the document's base (the working directory / <see cref="DOM.urlResolver"/>).</summary>
    public string? BaseUrl;
}

/// <summary>A parsed stylesheet (<c>CSSStyleSheet</c>): style rules, @keyframes, @font-face; @media conditions kept
/// on the rules.</summary>
public sealed class StyleSheet
{
    internal readonly List<StyleRule> Rules = new();
    internal readonly Dictionary<string, KeyframesRule> Keyframes = new();
    internal readonly List<FontFaceRule> FontFaces = new();
    internal Origin Origin;
    internal int Version;
    /// <summary>[dom-text] The sheet's own URL (a <c>&lt;link rel=stylesheet href&gt;</c> sheet): its relative <c>url()</c>s resolve
    /// against it. Null for <c>&lt;style&gt;</c> sheets (the document's base).</summary>
    internal string? Href;
    [ThreadStatic] private static string? _parseText;
    public bool disabled
    {
        get; set;
    }
    /// <summary>Number of style rules (CSSOM <c>cssRules.length</c>).</summary>
    public int ruleCount => Rules.Count;
    public IEnumerable<string> cssRuleTexts => Rules.Select(r => r.ToString());

    internal static StyleSheet Parse(string text, Origin origin = Origin.Author, string? href = null)
    {
        var sheet = new StyleSheet { Origin = origin, Href = href };
        var toks = Tokenizer.Tokenize(text ?? "");
        if (href != null)
            ResolveAddresses(toks, href);
        int order = 0;
        _parseText = text ?? "";
        try
        {
            ParseRules(sheet, toks, 0, toks.Count, null, ref order);
        }
        finally { _parseText = null; }
        return sheet;
    }

    // [underhock] A picture's relative address in a linked file starts from that file's folder. Font faces keep theirs: they
    // carry the file's address with them (BaseUrl). "#name" is a filter or mask of the page itself.
    private static void ResolveAddresses(List<Token> tokens, string sheetAddress)
    {
        for (int i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (token.Type == Tk.AtKeyword && token.Text.Equals("font-face", StringComparison.OrdinalIgnoreCase))
            {
                while (i < tokens.Count && tokens[i].Type != Tk.LBrace)
                    i++;
                if (i < tokens.Count)
                    i = TokenStream.SkipBlock(tokens, i, tokens.Count) - 1;
                continue;
            }
            bool isAddress = token.Type == Tk.Url || (token.Type == Tk.String && IsQuotedAddress(tokens, i));
            if (!isAddress || token.Text.StartsWith('#'))
                continue;
            if (Typography.FontRegistry.ResolveUrl(sheetAddress, token.Text) is { } resolved)
                tokens[i] = new Token(token.Type, resolved, pos: token.Pos);
        }
    }

    // url("picture.png") is a function with a string in it
    private static bool IsQuotedAddress(List<Token> tokens, int at)
    {
        int before = at - 1;
        while (before >= 0 && tokens[before].Type == Tk.Whitespace)
            before--;
        return before >= 0 && tokens[before].Type == Tk.Function && tokens[before].Text == "url";
    }

    [ThreadStatic] private static ContainerCond? _container;   // [dom-layout] the @container rule being parsed

    private static void ParseRules(StyleSheet sheet, List<Token> t, int start, int end, string? media, ref int order)
    {
        int i = start;
        while (i < end)
        {
            var tk = t[i];
            if (tk.Type is Tk.Whitespace or Tk.Semicolon)
            {
                i++;
                continue;
            }
            if (tk.Type == Tk.AtKeyword)
            {
                string kw = tk.Text.ToLowerInvariant();
                // prelude up to { or ;
                int j = i + 1;
                while (j < end && t[j].Type != Tk.LBrace && t[j].Type != Tk.Semicolon)
                    j = t[j].Type is Tk.Function or Tk.LParen or Tk.LBracket ? TokenStream.SkipBlock(t, j, end) : j + 1;
                if (j >= end || t[j].Type == Tk.Semicolon)
                {
                    i = j + 1;
                    continue;
                }   // @import / @charset / @layer x; …
                int close = TokenStream.SkipBlock(t, j, end);
                string prelude = Tokenizer.Serialize(t, i + 1, j);
                switch (kw)
                {
                    case "media":
                        {
                            string m = media == null ? prelude : "(" + media + ") and (" + prelude + ")";
                            ParseRules(sheet, t, j + 1, close - 1, m, ref order);
                            break;
                        }
                    case "supports":
                        if (Supports(prelude))
                            ParseRules(sheet, t, j + 1, close - 1, media, ref order);
                        break;
                    case "container":
                        {
                            // [dom-layout] container queries (Css/ContainerQuery.cs)
                            var outer = _container;
                            _container = ContainerQuery.Parse(prelude, outer);
                            try
                            {
                                ParseRules(sheet, t, j + 1, close - 1, media, ref order);
                            }
                            finally { _container = outer; }
                            break;
                        }
                    case "layer":
                    case "scope":
                    case "document":
                        ParseRules(sheet, t, j + 1, close - 1, media, ref order);
                        break;
                    case "keyframes":
                    case "-webkit-keyframes":
                        ParseKeyframes(sheet, prelude.Trim().Trim('"', '\''), t, j + 1, close - 1);
                        break;
                    case "font-face":
                        ParseFontFace(sheet, t, j + 1, close - 1);
                        break;
                }
                i = close;
                continue;
            }
            // qualified rule: selector { declarations }
            int b = i;
            while (b < end && t[b].Type != Tk.LBrace)
                b = t[b].Type is Tk.Function or Tk.LParen or Tk.LBracket ? TokenStream.SkipBlock(t, b, end) : b + 1;
            if (b >= end)
                break;
            int cl = TokenStream.SkipBlock(t, b, end);
            var sels = SelectorEngine.ParseList(t, i, b, allowPseudoElement: true);
            if (sels != null)
            {
                var decls = ParseDeclarations(t, b + 1, cl - 1);
                if (decls.Count > 0)
                {
                    var rule = new StyleRule
                    {
                        Selectors = sels,
                        Decls = decls.ToArray(),
                        Order = order++,
                        Media = media,
                        Sheet = sheet,
                        Container = _container,
                        SelectorText = Tokenizer.Serialize(t, i, b),
                    };
                    foreach (var d in rule.Decls)
                    if (d.Important)
                        rule.HasImportant = true;
                    sheet.Rules.Add(rule);
                }
            }
            i = cl;
        }
    }

    private static bool Supports(string cond)
    {
        // optimistic: we support most of what game UIs feature-test; "not (…)" negates
        cond = cond.Trim();
        return !cond.StartsWith("not", StringComparison.OrdinalIgnoreCase);
    }

    private static void ParseKeyframes(StyleSheet sheet, string name, List<Token> t, int start, int end)
    {
        var kf = new KeyframesRule { Name = name };
        int i = start;
        while (i < end)
        {
            if (t[i].Type is Tk.Whitespace or Tk.Semicolon)
            {
                i++;
                continue;
            }
            int b = i;
            while (b < end && t[b].Type != Tk.LBrace)
                b++;
            if (b >= end)
                break;
            int cl = TokenStream.SkipBlock(t, b, end);
            var offs = new List<float>();
            foreach (var (s, e) in TokenStream.SplitCommas(t, i, b))
            {
                for (int k = s; k < e; k++)
                {
                    var tk = t[k];
                    if (tk.Type == Tk.Whitespace)
                        continue;
                    if (tk.IsIdent("from"))
                        offs.Add(0);
                    else if (tk.IsIdent("to"))
                        offs.Add(1);
                    else if (tk.Type == Tk.Percentage)
                        offs.Add((float)(tk.Num / 100));
                }
            }
            var decls = ParseDeclarations(t, b + 1, cl - 1);
            var frame = new Keyframe { Offsets = offs.ToArray() };
            var keep = new List<Declaration>();
            foreach (var d in decls)
            {
                if (d.Name == "animation-timing-function")
                {
                    frame.TimingFunction = d.Value;
                    continue;
                }
                if (d.Important)
                    continue;   // !important in keyframes is ignored
                keep.Add(d);
            }
            frame.Decls = keep.ToArray();
            if (offs.Count > 0)
                kf.Frames.Add(frame);
            i = cl;
        }
        sheet.Keyframes[name] = kf;   // a later @keyframes with the same name wins
    }

    private static void ParseFontFace(StyleSheet sheet, List<Token> t, int start, int end)
    {
        var ff = new FontFaceRule { BaseUrl = sheet.Href };
        foreach (var (s, e) in SplitDecls(t, start, end))
        {
            int colon = -1;
            for (int k = s; k < e; k++)
            if (t[k].Type == Tk.Colon)
            {
                colon = k;
                break;
            }
            if (colon < 0)
                continue;
            string name = Tokenizer.Serialize(t, s, colon).Trim().ToLowerInvariant();
            switch (name)
            {
                case "font-family":
                    for (int k = colon + 1; k < e; k++)
                        if (t[k].Type is Tk.String or Tk.Ident)
                        {
                            ff.Family = t[k].Type == Tk.String ? t[k].Text : Tokenizer.Serialize(t, k, e).Trim();
                            break;
                        }
                    break;
                case "src":
                    foreach (var (ps, pe) in TokenStream.SplitCommas(t, colon + 1, e))
                    {
                        string? src = null, fmt = null;
                        for (int k = ps; k < pe; k++)
                        {
                            if (t[k].Type == Tk.Function && t[k].Text.Equals("local", StringComparison.OrdinalIgnoreCase))
                            {
                                int c2 = TokenStream.SkipBlock(t, k, pe);
                                src = "local:" + Tokenizer.Serialize(t, k + 1, c2 - 1).Trim().Trim('"', '\'');
                                k = c2 - 1;
                            }
                            else if (t[k].Type == Tk.Url)
                                src = "url:" + t[k].Text;
                            else if (t[k].Type == Tk.Function && t[k].Text.Equals("url", StringComparison.OrdinalIgnoreCase))
                            {
                                int c2 = TokenStream.SkipBlock(t, k, pe);
                                for (int q = k + 1; q < c2; q++)
                                if (t[q].Type == Tk.String)
                                    src = "url:" + t[q].Text;
                                k = c2 - 1;
                            }
                            else if (t[k].Type == Tk.Function && t[k].Text.Equals("format", StringComparison.OrdinalIgnoreCase))
                            {
                                int c2 = TokenStream.SkipBlock(t, k, pe);
                                for (int q = k + 1; q < c2; q++)
                                if (t[q].Type is Tk.String or Tk.Ident)
                                {
                                    fmt = t[q].Text.ToLowerInvariant();
                                    break;
                                }
                                k = c2 - 1;
                            }
                        }
                        if (src != null)
                        {
                            ff.Sources.Add(src);
                            ff.Formats.Add(fmt);
                        }
                    }
                    break;
                case "font-weight":
                    {
                        var nums = new List<int>();
                        for (int k = colon + 1; k < e; k++)
                        {
                            if (t[k].Type == Tk.Number)
                                nums.Add((int)t[k].Num);
                            else if (t[k].IsIdent("bold"))
                                nums.Add(700);
                            else if (t[k].IsIdent("normal"))
                                nums.Add(400);
                        }
                        if (nums.Count > 0)
                        {
                            ff.WeightMin = nums[0];
                            ff.WeightMax = nums.Count > 1 ? nums[1] : nums[0];
                        }
                        if (ff.WeightMax < ff.WeightMin)
                            (ff.WeightMin, ff.WeightMax) = (ff.WeightMax, ff.WeightMin);
                        break;
                    }
                case "font-style":
                    for (int k = colon + 1; k < e; k++)
                    {
                        if (t[k].IsIdent("italic"))
                            ff.Italic = true;
                        else if (t[k].IsIdent("oblique"))
                        {
                            ff.Italic = true;
                            ff.Oblique = true;
                        }
                    }
                    break;
                case "size-adjust":
                    for (int k = colon + 1; k < e; k++)
                    {
                        if (t[k].Type == Tk.Percentage && t[k].Num > 0)
                            ff.SizeAdjust = t[k].Num / 100;
                    }
                    break;
                case "unicode-range":
                    {
                        // the declaration's source text (the tokenizer has no unicode-range token: "U+0460-052F" splits oddly)
                        string? text = _parseText;
                        string val = text != null && colon + 1 < t.Count
                            ? text[t[colon + 1].Pos..(e < t.Count ? t[e].Pos : text.Length)]
                            : Tokenizer.Serialize(t, colon + 1, e);
                        ff.UnicodeRange = ParseUnicodeRange(val);
                        break;
                    }
            }
        }
        if (ff.Family.Length > 0)
            sheet.FontFaces.Add(ff);
    }

    /// <summary>A CSS <c>unicode-range</c> value: <c>U+26</c>, <c>U+0025-00FF</c>, wildcards <c>U+4??</c>; null when nothing parses.</summary>
    internal static (int Lo, int Hi)[]? ParseUnicodeRange(string value)
    {
        var list = new List<(int, int)>();
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(value, @"[uU]\+([0-9a-fA-F?]{1,6})(?:-([0-9a-fA-F]{1,6}))?"))
        {
            string a = m.Groups[1].Value;
            int lo, hi;
            if (a.Contains('?'))
            {
                lo = Convert.ToInt32(a.Replace('?', '0'), 16);
                hi = Convert.ToInt32(a.Replace('?', 'F'), 16);
            }
            else
            {
                lo = Convert.ToInt32(a, 16);
                hi = m.Groups[2].Success ? Convert.ToInt32(m.Groups[2].Value, 16) : lo;
            }
            if (hi > 0x10FFFF)
                hi = 0x10FFFF;
            if (lo <= hi)
                list.Add((lo, hi));
        }
        return list.Count > 0 ? list.ToArray() : null;
    }

    private static IEnumerable<(int s, int e)> SplitDecls(List<Token> t, int start, int end)
    {
        int depth = 0, s = start;
        for (int i = start; i < end; i++)
        {
            var ty = t[i].Type;
            if (ty is Tk.LParen or Tk.LBracket or Tk.LBrace or Tk.Function)
                depth++;
            else if (ty is Tk.RParen or Tk.RBracket or Tk.RBrace)
                depth--;
            else if (ty == Tk.Semicolon && depth == 0)
            {
                yield return (s, i);
                s = i + 1;
            }
        }
        if (s < end)
            yield return (s, end);
    }

    /// <summary>Parse a declaration block's contents (or an inline <c>style</c> attribute) into longhand declarations.</summary>
    internal static List<Declaration> ParseDeclarations(List<Token> t, int start, int end)
    {
        var list = new List<Declaration>();
        foreach (var (s, e) in SplitDecls(t, start, end))
        {
            int i = s;
            while (i < e && t[i].Type == Tk.Whitespace)
                i++;
            if (i >= e)
                continue;
            if (t[i].Type != Tk.Ident)
                continue;
            string name = t[i].Text;
            int j = i + 1;
            while (j < e && t[j].Type == Tk.Whitespace)
                j++;
            if (j >= e || t[j].Type != Tk.Colon)
                continue;
            int vs = j + 1, ve = e;
            // !important
            bool important = false;
            int k = ve - 1;
            while (k >= vs && t[k].Type == Tk.Whitespace)
                k--;
            if (k >= vs && t[k].IsIdent("important"))
            {
                int m = k - 1;
                while (m >= vs && t[m].Type == Tk.Whitespace)
                    m--;
                if (m >= vs && t[m].IsDelim('!'))
                {
                    important = true;
                    ve = m;
                }
            }
            string value = name.StartsWith("--") ? RawText(t, vs, ve) : Tokenizer.Serialize(t, vs, ve);
            int before = list.Count;
            Shorthand.Expand(name, value, important, list);
            // invalid values drop the whole declaration (so a lower-priority valid one keeps applying)
            for (int q = before; q < list.Count; q++)
            {
                var d = list[q];
                if (d.IsCustom || d.HasVar || Shorthand.IsWideKeyword(d.Value))
                    continue;
                if (!CSSStyleDeclaration.ValidLonghand(d.Id, d.Value))
                {
                    list.RemoveRange(before, list.Count - before);
                    break;
                }
            }
        }
        return list;
    }

    /// <summary>Custom property values keep their text (trimmed) — tokens serialised without normalising spacing.</summary>
    private static string RawText(List<Token> t, int s, int e)
    {
        while (s < e && t[s].Type == Tk.Whitespace)
            s++;
        while (e > s && t[e - 1].Type == Tk.Whitespace)
            e--;
        var sb = new System.Text.StringBuilder();
        for (int i = s; i < e; i++)
            sb.Append(t[i].Type == Tk.Whitespace ? " " : t[i].ToString());
        return sb.ToString();
    }

    /// <summary>Parse a <c>style=""</c> attribute / <c>cssText</c>.</summary>
    internal static List<Declaration> ParseInline(string text)
    {
        var toks = Tokenizer.Tokenize(text ?? "");
        return ParseDeclarations(toks, 0, toks.Count);
    }
}
