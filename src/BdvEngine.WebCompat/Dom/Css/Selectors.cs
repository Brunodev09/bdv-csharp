namespace BdvEngine.Dom.Css;

/// <summary>Interaction state bits on an element (<c>Element._uiState</c>).</summary>
[Flags]
internal enum UiState
{
    None = 0, Hover = 1, Active = 2, Focus = 4, FocusVisible = 8, FocusWithin = 16, DragOver = 32,
}

internal enum Combinator : byte
{
    None, Descendant, Child, NextSibling, SubsequentSibling
}

internal enum PC : byte
{
    Hover, Active, Focus, FocusVisible, FocusWithin, Disabled, Enabled, Checked, Indeterminate,
    FirstChild, LastChild, OnlyChild, FirstOfType, LastOfType, OnlyOfType, NthChild, NthLastChild, NthOfType, NthLastOfType,
    Not, Is, Where, Has, Empty, Root, Scope, PlaceholderShown, ReadOnly, ReadWrite, Required, Optional, Link, AnyLink, Visited,
    Target, Defined, Default, Valid, Invalid, Never,
}

internal enum AttrOp : byte
{
    Exists, Equals, Includes, DashMatch, Prefix, Suffix, Substring
}

internal sealed class AttrSel
{
    public string Name = "";
    public AttrOp Op;
    public string Value = "";
    public bool IgnoreCase;
}

internal sealed class PseudoSel
{
    public PC Kind;
    public int A, B;                       // an+b
    public ComplexSelector[]? Args;        // :not / :is / :where / :has / nth-child(... of S)
    public Combinator[]? HasCombs;         // :has(> x): leading combinator per argument
}

/// <summary>A compound selector: <c>div#id.a.b[x]:hover</c> (plus a trailing pseudo-element on the subject).</summary>
internal sealed class Compound
{
    public string? Tag;                    // lower-case; null = universal
    public string? Id;
    public string[] Classes = Array.Empty<string>();
    public AttrSel[] Attrs = Array.Empty<AttrSel>();
    public PseudoSel[] Pseudos = Array.Empty<PseudoSel>();
    public string? PseudoElement;          // "before", "after", "placeholder", "-webkit-scrollbar-thumb" …
    public bool Never;                     // contains something that never matches (unknown pseudo)
}

/// <summary>A complex selector: compounds joined by combinators (left to right).</summary>
internal sealed class ComplexSelector
{
    public Compound[] Parts = Array.Empty<Compound>();
    public Combinator[] Combs = Array.Empty<Combinator>();   // Combs[i]: between Parts[i-1] and Parts[i]
    public int Specificity;                                  // (ids << 20) | (classes << 10) | types
    public string? PseudoElement => Parts.Length > 0 ? Parts[^1].PseudoElement : null;
    public Compound Subject => Parts[^1];
    /// <summary>Uses :hover / :active / :focus anywhere (subject or ancestors).</summary>
    public UiState StateDeps, AncestorStateDeps;
    public bool HasSiblingComb, HasStructural, HasEmpty, HasHas;
    public string Text = "";
    public override string ToString() => Text;
}

/// <summary>Selector parsing (Selectors Level 4 subset) and matching; the <c>querySelector</c> family.</summary>
internal static class SelectorEngine
{
    private static readonly Dictionary<string, ComplexSelector[]> _cache = new();

    /// <summary>Parse a selector list; throws <see cref="DOMException"/> (SyntaxError) when invalid.</summary>
    public static ComplexSelector[] Parse(string text)
    {
        lock (_cache)
        {
            if (_cache.TryGetValue(text, out var c))
                return c;
        }
        var toks = Tokenizer.Tokenize(text);
        var r = ParseList(toks, 0, toks.Count, allowPseudoElement: true);
        if (r == null)
            throw new DOMException($"'{text}' is not a valid selector.", "SyntaxError");
        lock (_cache)
        {
            if (_cache.Count > 4096)
                _cache.Clear();
            _cache[text] = r;
        }
        return r;
    }

    /// <summary>Parse a selector list from tokens; null when invalid (the rule is dropped).</summary>
    public static ComplexSelector[]? ParseList(List<Token> t, int start, int end, bool allowPseudoElement, bool forgiving = false)
    {
        var parts = TokenStream.SplitCommas(t, start, end);
        var list = new List<ComplexSelector>(parts.Count);
        foreach (var (s, e) in parts)
        {
            var c = ParseComplex(t, s, e, allowPseudoElement);
            if (c == null)
            {
                if (forgiving)
                    continue;
                return null;
            }
            list.Add(c);
        }
        if (list.Count == 0)
            return forgiving ? Array.Empty<ComplexSelector>() : null;
        return list.ToArray();
    }

    private static ComplexSelector? ParseComplex(List<Token> t, int start, int end, bool allowPseudoElement, Combinator lead = Combinator.None)
    {
        var parts = new List<Compound>();
        var combs = new List<Combinator>();
        int i = start;
        while (i < end && t[i].Type == Tk.Whitespace)
            i++;
        while (end > i && t[end - 1].Type == Tk.Whitespace)
            end--;
        if (i >= end)
            return null;
        Combinator pending = lead;
        while (i < end)
        {
            // combinator?
            bool ws = false;
            while (i < end && t[i].Type == Tk.Whitespace)
            {
                ws = true;
                i++;
            }
            if (i >= end)
                break;
            Combinator comb = Combinator.None;
            if (t[i].IsDelim('>'))
            {
                comb = Combinator.Child;
                i++;
            }
            else if (t[i].IsDelim('+'))
            {
                comb = Combinator.NextSibling;
                i++;
            }
            else if (t[i].IsDelim('~'))
            {
                comb = Combinator.SubsequentSibling;
                i++;
            }
            else if (ws && parts.Count > 0)
                comb = Combinator.Descendant;
            while (i < end && t[i].Type == Tk.Whitespace)
                i++;
            if (comb != Combinator.None)
            {
                if (parts.Count == 0 && pending == Combinator.None)
                    return null;   // leading combinator (only allowed in :has)
                if (parts.Count == 0)
                {
                    pending = comb;
                }
            }
            if (i >= end)
                return null;
            var cp = ParseCompound(t, ref i, end, allowPseudoElement);
            if (cp == null)
                return null;
            if (parts.Count > 0 && parts[^1].PseudoElement != null)
                return null;   // nothing may follow a pseudo-element
            combs.Add(parts.Count == 0 ? pending : comb == Combinator.None ? Combinator.Descendant : comb);
            parts.Add(cp);
        }
        if (parts.Count == 0)
            return null;
        var c = new ComplexSelector { Parts = parts.ToArray(), Combs = combs.ToArray(), Text = Tokenizer.Serialize(t, start, end) };
        ComputeFlags(c);
        return c;
    }

    private static void ComputeFlags(ComplexSelector c)
    {
        int a = 0, b = 0, cc = 0;
        for (int k = 0; k < c.Parts.Length; k++)
        {
            var p = c.Parts[k];
            if (p.Id != null)
                a++;
            b += p.Classes.Length + p.Attrs.Length;
            if (p.Tag != null)
                cc++;
            if (p.PseudoElement != null)
                cc++;
            foreach (var ps in p.Pseudos)
            {
                var st = StateOf(ps.Kind);
                if (k == c.Parts.Length - 1)
                    c.StateDeps |= st;
                else
                    c.AncestorStateDeps |= st;
                if (ps.Kind is PC.FirstChild or PC.LastChild or PC.OnlyChild or PC.FirstOfType or PC.LastOfType or PC.OnlyOfType
                    or PC.NthChild or PC.NthLastChild or PC.NthOfType or PC.NthLastOfType or PC.Empty)
                    c.HasStructural = true;
                if (ps.Kind == PC.Empty)
                    c.HasEmpty = true;
                if (ps.Kind == PC.Has)
                    c.HasHas = true;
                switch (ps.Kind)
                {
                    case PC.Where:
                        break;
                    case PC.Not or PC.Is or PC.Has:
                        {
                            int best = 0;
                            if (ps.Args != null)
                                foreach (var arg in ps.Args)
                                {
                                    best = Math.Max(best, arg.Specificity);
                                    c.AncestorStateDeps |= arg.StateDeps | arg.AncestorStateDeps;
                                    if (k == c.Parts.Length - 1)
                                        c.StateDeps |= arg.StateDeps;
                                    c.HasSiblingComb |= arg.HasSiblingComb;
                                    c.HasStructural |= arg.HasStructural;
                                    c.HasEmpty |= arg.HasEmpty;
                                    c.HasHas |= arg.HasHas;
                                }
                            a += (best >> 20) & 0x3FF;
                            b += (best >> 10) & 0x3FF;
                            cc += best & 0x3FF;
                            break;
                        }
                    case PC.NthChild or PC.NthLastChild:
                        {
                            b++;
                            int best = 0;
                            if (ps.Args != null)
                            foreach (var arg in ps.Args)
                                best = Math.Max(best, arg.Specificity);
                            a += (best >> 20) & 0x3FF;
                            b += (best >> 10) & 0x3FF;
                            cc += best & 0x3FF;
                            break;
                        }
                    default:
                        b++;
                        break;
                }
            }
        }
        foreach (var cb in c.Combs)
        if (cb is Combinator.NextSibling or Combinator.SubsequentSibling)
            c.HasSiblingComb = true;
        c.Specificity = (Math.Min(a, 1023) << 20) | (Math.Min(b, 1023) << 10) | Math.Min(cc, 1023);
    }

    private static UiState StateOf(PC k) => k switch
    {
        PC.Hover => UiState.Hover,
        PC.Active => UiState.Active,
        PC.Focus => UiState.Focus,
        PC.FocusVisible => UiState.FocusVisible,
        PC.FocusWithin => UiState.FocusWithin,
        _ => UiState.None,
    };

    private static Compound? ParseCompound(List<Token> t, ref int i, int end, bool allowPseudoElement)
    {
        var c = new Compound();
        List<string>? classes = null;
        List<AttrSel>? attrs = null;
        List<PseudoSel>? pseudos = null;
        bool any = false;
        // type / universal
        if (i < end && t[i].Type == Tk.Ident)
        {
            c.Tag = t[i].Text.ToLowerInvariant();
            i++;
            any = true;
        }
        else if (i < end && t[i].IsDelim('*'))
        {
            i++;
            any = true;
        }
        // namespace prefix "ns|tag" / "*|tag": accept and ignore the namespace
        if (i + 1 < end && t[i].IsDelim('|'))
        {
            i++;
            if (t[i].Type == Tk.Ident)
            {
                c.Tag = t[i].Text.ToLowerInvariant();
                i++;
            }
            else if (t[i].IsDelim('*'))
            {
                c.Tag = null;
                i++;
            }
        }
        while (i < end)
        {
            var tk = t[i];
            if (tk.Type == Tk.Hash && tk.IdHash)
            {
                if (c.Id != null && c.Id != tk.Text)
                    c.Never = true;
                c.Id = tk.Text;
                i++;
                any = true;
                continue;
            }
            if (tk.IsDelim('.'))
            {
                if (i + 1 >= end || t[i + 1].Type != Tk.Ident)
                    return null;
                (classes ??= new()).Add(t[i + 1].Text);
                i += 2;
                any = true;
                continue;
            }
            if (tk.Type == Tk.LBracket)
            {
                int close = TokenStream.SkipBlock(t, i, end);
                var a = ParseAttr(t, i + 1, close - 1);
                if (a == null)
                    return null;
                (attrs ??= new()).Add(a);
                i = close;
                any = true;
                continue;
            }
            if (tk.Type == Tk.Colon)
            {
                bool element = i + 1 < end && t[i + 1].Type == Tk.Colon;
                int j = element ? i + 2 : i + 1;
                if (j >= end)
                    return null;
                var nt = t[j];
                string name = nt.Text.ToLowerInvariant();
                if (element || (nt.Type == Tk.Ident && name is "before" or "after" or "first-line" or "first-letter"))
                {
                    if (!allowPseudoElement || c.PseudoElement != null)
                        return null;
                    if (nt.Type == Tk.Ident)
                    {
                        if (!(name is "before" or "after" or "placeholder" or "selection" or "marker" or "first-line" or "first-letter" or "backdrop"
                              || name.StartsWith("-webkit-") || name.StartsWith("-moz-")))
                            return null;
                        c.PseudoElement = name;
                        i = j + 1;
                    }
                    else if (nt.Type == Tk.Function)
                    {
                        // ::part(x) / ::slotted(x) / ::highlight(x): never match here
                        c.PseudoElement = name;
                        i = TokenStream.SkipBlock(t, j, end);
                    }
                    else
                        return null;
                    any = true;
                    continue;
                }
                PseudoSel? ps;
                if (nt.Type == Tk.Ident)
                {
                    ps = SimplePseudo(name);
                    i = j + 1;
                }
                else if (nt.Type == Tk.Function)
                {
                    int close = TokenStream.SkipBlock(t, j, end);
                    ps = FunctionalPseudo(name, t, j + 1, close - 1);
                    i = close;
                }
                else
                    return null;
                if (ps == null)
                    return null;
                (pseudos ??= new()).Add(ps);
                any = true;
                continue;
            }
            break;
        }
        if (!any)
            return null;
        if (classes != null)
            c.Classes = classes.ToArray();
        if (attrs != null)
            c.Attrs = attrs.ToArray();
        if (pseudos != null)
            c.Pseudos = pseudos.ToArray();
        return c;
    }

    private static AttrSel? ParseAttr(List<Token> t, int s, int e)
    {
        while (s < e && t[s].Type == Tk.Whitespace)
            s++;
        while (e > s && t[e - 1].Type == Tk.Whitespace)
            e--;
        if (s >= e || t[s].Type != Tk.Ident)
            return null;
        var a = new AttrSel { Name = t[s].Text.ToLowerInvariant() };
        int i = s + 1;
        if (i + 1 < e && t[i].IsDelim('|') && t[i + 1].Type == Tk.Ident)
        {
            a.Name = t[i + 1].Text.ToLowerInvariant();
            i += 2;
        }
        while (i < e && t[i].Type == Tk.Whitespace)
            i++;
        if (i >= e)
        {
            a.Op = AttrOp.Exists;
            return a;
        }
        if (t[i].IsDelim('='))
        {
            a.Op = AttrOp.Equals;
            i++;
        }
        else if (i + 1 < e && t[i + 1].IsDelim('='))
        {
            a.Op = t[i].Text switch
            {
                "~" => AttrOp.Includes,
                "|" => AttrOp.DashMatch,
                "^" => AttrOp.Prefix,
                "$" => AttrOp.Suffix,
                "*" => AttrOp.Substring,
                _ => (AttrOp)255
            };
            if ((int)a.Op == 255)
                return null;
            i += 2;
        }
        else
            return null;
        while (i < e && t[i].Type == Tk.Whitespace)
            i++;
        if (i >= e || (t[i].Type != Tk.Ident && t[i].Type != Tk.String && t[i].Type != Tk.Number))
            return null;
        a.Value = t[i].Type == Tk.Number ? Token.Fmt(t[i].Num) : t[i].Text;
        i++;
        while (i < e && t[i].Type == Tk.Whitespace)
            i++;
        if (i < e && t[i].Type == Tk.Ident)
        {
            if (t[i].Text.Equals("i", StringComparison.OrdinalIgnoreCase))
                a.IgnoreCase = true;
            else if (!t[i].Text.Equals("s", StringComparison.OrdinalIgnoreCase))
                return null;
            i++;
        }
        return i >= e ? a : null;
    }

    private static PseudoSel? SimplePseudo(string name) => name switch
    {
        "hover" => P(PC.Hover),
        "active" => P(PC.Active),
        "focus" => P(PC.Focus),
        "focus-visible" => P(PC.FocusVisible),
        "focus-within" => P(PC.FocusWithin),
        "disabled" => P(PC.Disabled),
        "enabled" => P(PC.Enabled),
        "checked" => P(PC.Checked),
        "indeterminate" => P(PC.Indeterminate),
        "first-child" => P(PC.FirstChild),
        "last-child" => P(PC.LastChild),
        "only-child" => P(PC.OnlyChild),
        "first-of-type" => P(PC.FirstOfType),
        "last-of-type" => P(PC.LastOfType),
        "only-of-type" => P(PC.OnlyOfType),
        "empty" => P(PC.Empty),
        "root" => P(PC.Root),
        "scope" => P(PC.Scope),
        "placeholder-shown" => P(PC.PlaceholderShown),
        "read-only" => P(PC.ReadOnly),
        "read-write" => P(PC.ReadWrite),
        "required" => P(PC.Required),
        "optional" => P(PC.Optional),
        "link" => P(PC.Link),
        "any-link" => P(PC.AnyLink),
        "visited" => P(PC.Visited),
        "target" => P(PC.Target),
        "defined" => P(PC.Defined),
        "default" => P(PC.Default),
        "valid" => P(PC.Valid),
        "invalid" => P(PC.Invalid),
        _ => name.StartsWith("-webkit-") || name.StartsWith("-moz-") ? P(PC.Never) : null,
    };

    private static PseudoSel P(PC k) => new() { Kind = k };

    private static PseudoSel? FunctionalPseudo(string name, List<Token> t, int s, int e)
    {
        switch (name)
        {
            case "not":
            case "is":
            case "matches":
            case "-webkit-any":
            case "where":
                {
                    var args = ParseList(t, s, e, allowPseudoElement: false, forgiving: name is "is" or "where" or "matches" or "-webkit-any");
                    if (args == null)
                        return null;
                    return new PseudoSel { Kind = name == "not" ? PC.Not : name == "where" ? PC.Where : PC.Is, Args = args };
                }
            case "has":
                {
                    var parts = TokenStream.SplitCommas(t, s, e);
                    var list = new List<ComplexSelector>();
                    var combs = new List<Combinator>();
                    foreach (var (ps, pe) in parts)
                    {
                        int k = ps;
                        while (k < pe && t[k].Type == Tk.Whitespace)
                            k++;
                        Combinator lead = Combinator.Descendant;
                        if (k < pe && t[k].IsDelim('>'))
                        {
                            lead = Combinator.Child;
                            k++;
                        }
                        else if (k < pe && t[k].IsDelim('+'))
                        {
                            lead = Combinator.NextSibling;
                            k++;
                        }
                        else if (k < pe && t[k].IsDelim('~'))
                        {
                            lead = Combinator.SubsequentSibling;
                            k++;
                        }
                        var c = ParseComplex(t, k, pe, false);
                        if (c == null)
                            return null;
                        list.Add(c);
                        combs.Add(lead);
                    }
                    return new PseudoSel { Kind = PC.Has, Args = list.ToArray(), HasCombs = combs.ToArray() };
                }
            case "nth-child":
            case "nth-last-child":
            case "nth-of-type":
            case "nth-last-of-type":
                {
                    // an+b [of S]
                    int ofAt = -1;
                    for (int k = s; k < e; k++)
                    if (t[k].IsIdent("of"))
                    {
                        ofAt = k;
                        break;
                    }
                    if (!ParseNth(t, s, ofAt >= 0 ? ofAt : e, out int a, out int b))
                        return null;
                    var ps = new PseudoSel
                    {
                        Kind = name switch { "nth-child" => PC.NthChild, "nth-last-child" => PC.NthLastChild, "nth-of-type" => PC.NthOfType, _ => PC.NthLastOfType },
                        A = a,
                        B = b,
                    };
                    if (ofAt >= 0)
                    {
                        if (ps.Kind is not (PC.NthChild or PC.NthLastChild))
                            return null;
                        ps.Args = ParseList(t, ofAt + 1, e, allowPseudoElement: false);
                        if (ps.Args == null)
                            return null;
                    }
                    return ps;
                }
            case "dir":
            case "lang":
                return P(PC.Never);
            default:
                return name.StartsWith("-webkit-") ? P(PC.Never) : null;
        }
    }

    /// <summary>Parse <c>an+b</c> / <c>odd</c> / <c>even</c> from the tokens.</summary>
    internal static bool ParseNth(List<Token> t, int s, int e, out int a, out int b)
    {
        a = 0;
        b = 0;
        var sb = new System.Text.StringBuilder();
        for (int k = s; k < e; k++)
        if (t[k].Type != Tk.Whitespace)
            sb.Append(t[k].ToString());
        var str = sb.ToString().ToLowerInvariant();
        if (str == "odd")
        {
            a = 2;
            b = 1;
            return true;
        }
        if (str == "even")
        {
            a = 2;
            b = 0;
            return true;
        }
        int n = str.IndexOf('n');
        if (n < 0)
            return int.TryParse(str, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out b);
        var ap = str[..n];
        a = ap switch
        {
            "" or "+" => 1,
            "-" => -1,
            _ => int.TryParse(ap, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out var av) ? av : int.MinValue
        };
        if (a == int.MinValue)
            return false;
        var bp = str[(n + 1)..];
        if (bp.Length == 0)
        {
            b = 0;
            return true;
        }
        return int.TryParse(bp, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out b);
    }

    // ── matching ─────────────────────────────────────────────────────────────────

    public static bool Matches(Element e, string selectors) => Matches(e, Parse(selectors));

    public static bool Matches(Element e, ComplexSelector[] list, Element? scope = null)
    {
        foreach (var c in list)
        if (c.PseudoElement == null && MatchComplex(e, c, c.Parts.Length - 1, scope))
            return true;
        return false;
    }

    /// <summary>Does <paramref name="c"/> match <paramref name="e"/> (as the originating element when the selector has a
    /// pseudo-element)?</summary>
    public static bool MatchComplex(Element e, ComplexSelector c, int idx, Element? scope = null)
    {
        while (true)
        {
            if (!MatchCompound(e, c.Parts[idx], scope))
                return false;
            if (idx == 0)
                return true;
            switch (c.Combs[idx])
            {
                case Combinator.Child:
                    {
                        var p = e._parent as Element;
                        if (p == null)
                            return false;
                        e = p;
                        idx--;
                        continue;
                    }
                case Combinator.Descendant:
                    {
                        for (var p = e._parent as Element; p != null; p = p._parent as Element)
                            if (MatchComplex(p, c, idx - 1, scope))
                                return true;
                        return false;
                    }
                case Combinator.NextSibling:
                    {
                        var s = PrevElement(e);
                        if (s == null)
                            return false;
                        e = s;
                        idx--;
                        continue;
                    }
                case Combinator.SubsequentSibling:
                    {
                        for (var s = PrevElement(e); s != null; s = PrevElement(s))
                            if (MatchComplex(s, c, idx - 1, scope))
                                return true;
                        return false;
                    }
                default:
                    return true;
            }
        }
    }

    private static Element? PrevElement(Node n)
    {
        for (var p = n._prev; p != null; p = p._prev)
        if (p is Element e)
            return e;
        return null;
    }
    private static Element? NextElement(Node n)
    {
        for (var p = n._next; p != null; p = p._next)
        if (p is Element e)
            return e;
        return null;
    }

    public static bool MatchCompound(Element e, Compound c, Element? scope)
    {
        if (c.Never)
            return false;
        if (c.Tag != null)
        {
            if (e.IsHtml ? !string.Equals(e._local, c.Tag, StringComparison.Ordinal) : !string.Equals(e._local, c.Tag, StringComparison.OrdinalIgnoreCase))
                return false;
        }
        if (c.Id != null && e._id != c.Id)
            return false;
        foreach (var cl in c.Classes)
        if (!e.HasClass(cl))
            return false;
        foreach (var a in c.Attrs)
        if (!MatchAttr(e, a))
            return false;
        foreach (var p in c.Pseudos)
        if (!MatchPseudo(e, p, scope))
            return false;
        return true;
    }

    private static bool MatchAttr(Element e, AttrSel a)
    {
        string? v = a.Name == "class" ? (e.hasAttribute("class") ? e._className : null) : a.Name == "id" ? (e.hasAttribute("id") ? e._id : null) : e.getAttribute(a.Name);
        if (v == null)
            return false;
        var cmp = a.IgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        switch (a.Op)
        {
            case AttrOp.Exists:
                return true;
            case AttrOp.Equals:
                return string.Equals(v, a.Value, cmp);
            case AttrOp.Includes:
                foreach (var w in v.Split(new[] { ' ', '\t', '\n', '\r', '\f' }, StringSplitOptions.RemoveEmptyEntries))
                if (string.Equals(w, a.Value, cmp))
                    return true;
                return false;
            case AttrOp.DashMatch:
                return string.Equals(v, a.Value, cmp) || v.StartsWith(a.Value + "-", cmp);
            case AttrOp.Prefix:
                return a.Value.Length > 0 && v.StartsWith(a.Value, cmp);
            case AttrOp.Suffix:
                return a.Value.Length > 0 && v.EndsWith(a.Value, cmp);
            case AttrOp.Substring:
                return a.Value.Length > 0 && v.Contains(a.Value, cmp);
        }
        return false;
    }

    private static bool MatchPseudo(Element e, PseudoSel p, Element? scope)
    {
        var st = (UiState)e._uiState;
        switch (p.Kind)
        {
            case PC.Hover:
                return (st & UiState.Hover) != 0;
            case PC.Active:
                return (st & UiState.Active) != 0;
            case PC.Focus:
                return (st & UiState.Focus) != 0;
            case PC.FocusVisible:
                return (st & UiState.FocusVisible) != 0;
            case PC.FocusWithin:
                return (st & (UiState.FocusWithin | UiState.Focus)) != 0;
            case PC.Disabled:
                return IsDisabled(e);
            case PC.Enabled:
                return IsFormControl(e) && !IsDisabled(e);
            case PC.Checked:
                return e is HTMLInputElement i ? (i.type is "checkbox" or "radio") && i.@checked : e is HTMLOptionElement o && o.selected;
            case PC.Indeterminate:
                return e is HTMLInputElement ii && ii.type == "checkbox" && ii.indeterminate;
            case PC.FirstChild:
                return PrevElement(e) == null && e._parent is Element or DocumentFragment;
            case PC.LastChild:
                return NextElement(e) == null && e._parent is Element or DocumentFragment;
            case PC.OnlyChild:
                return PrevElement(e) == null && NextElement(e) == null && e._parent is Element or DocumentFragment;
            case PC.FirstOfType:
                {
                    for (var s = PrevElement(e); s != null; s = PrevElement(s))
                    if (s._local == e._local)
                        return false;
                    return e._parent != null;
                }
            case PC.LastOfType:
                {
                    for (var s = NextElement(e); s != null; s = NextElement(s))
                    if (s._local == e._local)
                        return false;
                    return e._parent != null;
                }
            case PC.OnlyOfType:
                {
                    for (var s = PrevElement(e); s != null; s = PrevElement(s))
                    if (s._local == e._local)
                        return false;
                    for (var s = NextElement(e); s != null; s = NextElement(s))
                    if (s._local == e._local)
                        return false;
                    return e._parent != null;
                }
            case PC.NthChild:
            case PC.NthLastChild:
            case PC.NthOfType:
            case PC.NthLastOfType:
                {
                    if (e._parent == null)
                        return false;
                    if (p.Args != null && !Matches(e, p.Args, scope))
                        return false;
                    int idx = 1;
                    bool last = p.Kind is PC.NthLastChild or PC.NthLastOfType, ofType = p.Kind is PC.NthOfType or PC.NthLastOfType;
                    for (var s = last ? NextElement(e) : PrevElement(e); s != null; s = last ? NextElement(s) : PrevElement(s))
                    {
                        if (ofType && s._local != e._local)
                            continue;
                        if (p.Args != null && !Matches(s, p.Args, scope))
                            continue;
                        idx++;
                    }
                    return NthMatches(p.A, p.B, idx);
                }
            case PC.Not:
                return !Matches(e, p.Args!, scope);
            case PC.Is:
            case PC.Where:
                return Matches(e, p.Args!, scope);
            case PC.Has:
                return MatchHas(e, p, scope);
            case PC.Empty:
                for (var n = e._first; n != null; n = n._next)
                    if (n is Element || (n is Text t && t._data.Length > 0))
                        return false;
                return true;
            case PC.Root:
                return e._parent is Document;
            case PC.Scope:
                return scope != null ? e == scope : e._parent is Document;
            case PC.PlaceholderShown:
                return (e is HTMLInputElement pi && pi.hasAttribute("placeholder") && pi.value.Length == 0)
                    || (e is HTMLTextAreaElement pt && pt.hasAttribute("placeholder") && pt.value.Length == 0);
            case PC.ReadOnly:
                return !IsReadWrite(e);
            case PC.ReadWrite:
                return IsReadWrite(e);
            case PC.Required:
                return (e is HTMLInputElement ri && ri.required) || (e is HTMLElement && e.hasAttribute("required") && IsFormControl(e));
            case PC.Optional:
                return IsFormControl(e) && !e.hasAttribute("required");
            case PC.Link:
            case PC.AnyLink:
                return e is HTMLAnchorElement a && a.hasAttribute("href");
            case PC.Defined:
                return true;
            case PC.Default:
                return e is HTMLOptionElement od && od.defaultSelected || (e is HTMLInputElement di && di.defaultChecked);
            case PC.Valid:
                return IsFormControl(e);
            default:
                return false;
        }
    }

    internal static bool NthMatches(int a, int b, int idx)
    {
        if (a == 0)
            return idx == b;
        int d = idx - b;
        return d / a >= 0 && d % a == 0;
    }

    private static bool MatchHas(Element e, PseudoSel p, Element? scope)
    {
        for (int k = 0; k < p.Args!.Length; k++)
        {
            var sel = p.Args[k];
            var comb = p.HasCombs![k];
            switch (comb)
            {
                case Combinator.Child:
                    for (var n = e._first; n != null; n = n._next)
                    if (n is Element c && MatchComplex(c, sel, sel.Parts.Length - 1, scope) && RootedAt(c, sel, e))
                        return true;
                    break;
                case Combinator.NextSibling:
                    {
                        var s = NextElement(e);
                        if (s != null && MatchComplex(s, sel, sel.Parts.Length - 1, scope))
                            return true;
                    }
                    break;
                case Combinator.SubsequentSibling:
                    for (var s = NextElement(e); s != null; s = NextElement(s))
                    if (MatchComplex(s, sel, sel.Parts.Length - 1, scope))
                        return true;
                    break;
                default:
                    foreach (var n in DOM.Walk(e))
                    if (n != e && n is Element d && MatchComplex(d, sel, sel.Parts.Length - 1, scope) && RootedAt(d, sel, e))
                        return true;
                    break;
            }
        }
        return false;
    }

    // a relative selector "> .a .b" must have its leftmost compound inside the anchor: approximate by requiring the
    // match to start below the anchor (true for single-compound arguments, the common case)
    private static bool RootedAt(Element match, ComplexSelector sel, Element anchor) => sel.Parts.Length == 1 || anchor.contains(match);

    private static bool IsFormControl(Element e) => e is HTMLInputElement or HTMLButtonElement or HTMLSelectElement or HTMLTextAreaElement or HTMLOptionElement
        || (e is HTMLElement && e._local is "fieldset" or "optgroup");

    internal static bool IsDisabled(Element e) => IsFormControl(e) && FormControls.Disabled(e);   // [dom-fixes] (a disabled fieldset's first legend stays enabled)

    private static bool IsReadWrite(Element e)
    {
        if (e is HTMLInputElement i)
            return i.IsTextLike && !i.readOnly && !i.disabled;
        if (e is HTMLTextAreaElement t)
            return !t.readOnly && !t.disabled;
        return e is HTMLElement h && h.isContentEditable;
    }

    // ── querySelector ────────────────────────────────────────────────────────────

    public static Element? QueryFirst(Node root, string selectors)
    {
        var list = Parse(selectors);
        var scope = root as Element;
        foreach (var n in DOM.Walk(root))
            if (n != root && n is Element e && Matches(e, list, scope))
                return e;
        return null;
    }

    public static NodeList<Element> QueryAll(Node root, string selectors)
    {
        var list = Parse(selectors);
        var scope = root as Element;
        var r = new NodeList<Element>();
        foreach (var n in DOM.Walk(root))
            if (n != root && n is Element e && Matches(e, list, scope))
                r.Add(e);
        return r;
    }
}
