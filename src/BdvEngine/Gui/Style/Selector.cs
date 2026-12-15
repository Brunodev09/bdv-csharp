using System.Text;

namespace BdvEngine.Gui;

/// <summary>[malleus-hud] A CSS pseudo-element. [malleus-glue] <c>::marker</c> (a list item's bullet / number) and the
/// <c>::-webkit-scrollbar</c> / <c>-thumb</c> / <c>-track</c> parts (used only while <c>scrollbar-width</c> and
/// <c>scrollbar-color</c> are <c>auto</c>, as in Chrome ≥ 121).</summary>
public enum PseudoElement : byte
{
    None, Before, After, FirstLetter, Marker, WebkitScrollbar, WebkitScrollbarThumb, WebkitScrollbarTrack
}

/// <summary>How two compounds of a selector relate.</summary>
internal enum Combinator : byte
{
    /// <summary><c>A B</c>: B is somewhere inside A.</summary>
    Descendant,
    /// <summary><c>A &gt; B</c>: B is a direct child of A.</summary>
    Child,
    /// <summary><c>A + B</c>: B immediately follows sibling A.</summary>
    Adjacent,
    /// <summary><c>A ~ B</c>: B follows sibling A.</summary>
    Sibling,
}

/// <summary>One compound selector: <c>Type#id.class.class:pseudo…</c> (all parts optional).</summary>
internal sealed class Compound
{
    public string? Type;
    public string? Id;
    public string[] Classes = Array.Empty<string>();
    /// <summary>Interactive states that must all hold.</summary>
    public UiState States;
    /// <summary><c>:enabled</c> (= not <c>:disabled</c>).</summary>
    public bool Enabled;
    public bool FirstChild, LastChild, OnlyChild, Empty;
    public int NthA, NthB;
    public bool HasNth, NthFromEnd;
    /// <summary><c>:not(…)</c> argument lists (each must NOT match).</summary>
    public List<Selector>? Not;
    /// <summary>[wyrdmark-ui] Attribute conditions <c>[name]</c>, <c>[name=v]</c>, <c>[name~=v]</c>, <c>[name^=v]</c>, <c>[name$=v]</c>,
    /// <c>[name*=v]</c>, <c>[name|=v]</c> (+ the <c> i</c> flag) on <see cref="Box.Attr"/>. A box that is not
    /// <see cref="Box.Enabled"/> has the <c>disabled</c> attribute (HTML: a disabled control). Matched per frame (attributes carry
    /// no change stamp), like the interactive states.</summary>
    public AttrCond[]? Attrs;

    public bool IsDynamic => States != 0 || Enabled || Attrs != null || (Not?.Any(n => n.Dynamic) ?? false);
    public bool IsStructural => FirstChild || LastChild || OnlyChild || Empty || HasNth || (Not?.Any(n => n.Structural) ?? false);
}

/// <summary>[wyrdmark-ui] One attribute condition of a compound: Op 0 present, '=' equals, '~' word, '^' prefix, '$' suffix, '*' contains,
/// '|' equals or "v-" prefix.</summary>
internal readonly record struct AttrCond(string Name, char Op, string Value, bool IgnoreCase)
{
    public bool Test(string? v)
    {
        if (v == null)
            return false;
        if (Op == '\0')
            return true;
        var cmp = IgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        switch (Op)
        {
            case '=':
                return string.Equals(v, Value, cmp);
            case '~':
                foreach (var w in v.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
                if (string.Equals(w, Value, cmp))
                    return true;
                return false;
            case '^':
                return Value.Length > 0 && v.StartsWith(Value, cmp);
            case '$':
                return Value.Length > 0 && v.EndsWith(Value, cmp);
            case '*':
                return Value.Length > 0 && v.Contains(Value, cmp);
            case '|':
                return string.Equals(v, Value, cmp) || v.StartsWith(Value + "-", cmp);
        }
        return false;
    }
    public override string ToString() => Op == '\0' ? $"[{Name}]" : $"[{Name}{(Op == '=' ? "" : Op.ToString())}=\"{Value}\"{(IgnoreCase ? " i" : "")}]";
}

/// <summary>
/// A parsed CSS complex selector (<c>.panel &gt; .row:hover .icon</c>, <c>Box.btn.primary</c>,
/// <c>.list .row:nth-child(2n+1)</c>, <c>.tab + .tab</c>, <c>*</c>, <c>:not(.a, .b)</c>). Matching walks
/// right to left from the subject; interactive pseudo-classes may appear on any compound.
/// </summary>
public sealed class Selector
{
    internal Compound[] Parts = Array.Empty<Compound>();     // left → right
    internal Combinator[] Combs = Array.Empty<Combinator>(); // Combs[i] joins Parts[i] and Parts[i+1]

    /// <summary>The selector as written (normalised whitespace).</summary>
    public string Text { get; private set; } = "";
    /// <summary>[malleus-hud] The pseudo-element it styles (<c>::before</c>, <c>::after</c>, <c>::first-letter</c>), or none.</summary>
    public PseudoElement Pseudo
    {
        get; private set;
    }
    [ThreadStatic] private static PseudoElement _pendingPseudo;
    /// <summary>CSS specificity (ids, classes + attributes + pseudo-classes, types) packed as
    /// a·10⁶ + b·10³ + c.</summary>
    public int Specificity
    {
        get; private set;
    }
    /// <summary>Specificity without interactive pseudo-classes (the legacy cascade's layer order).</summary>
    internal int StaticSpecificity
    {
        get; private set;
    }
    /// <summary>Uses interactive pseudo-classes anywhere (must be re-checked every frame).</summary>
    public bool Dynamic
    {
        get; private set;
    }
    /// <summary>Uses sibling combinators or structural pseudo-classes.</summary>
    public bool Structural
    {
        get; private set;
    }
    /// <summary>Has more than one compound (depends on ancestors / siblings).</summary>
    public bool Complex => Parts.Length > 1;
    /// <summary>Interactive states on the subject compound.</summary>
    internal UiState SubjectStates => Parts[^1].States;
    internal bool SubjectHasState => Parts[^1].States != 0 || Parts[^1].Enabled;
    /// <summary>A single class and nothing else on the subject (legacy tie-break by class order).</summary>
    internal string? SingleClass;
    /// <summary>The rule index key of the subject: <c>#id</c>, its first <c>.class</c>, its <c>Type</c>, or
    /// <c>*</c> — index rules by it and look elements up by their id, classes, type and <c>*</c>.</summary>
    public string IndexKey { get; private set; } = "*";

    public override string ToString() => Text;

    // ── parsing ────────────────────────────────────────────────────────────────

    /// <summary>Parse a comma-separated selector list. Unsupported forms (pseudo-elements, attribute
    /// selectors, unknown pseudo-classes) report an error and are skipped.</summary>
    public static List<Selector> ParseList(string text, Action<string>? onError = null)
    {
        var list = new List<Selector>();
        foreach (var part in CssParser.SplitTopLevel(text, ','))
        {
            var s = Parse(part, out var err);
            if (s != null)
                list.Add(s);
            else
                onError?.Invoke($"[css] selector '{part.Trim()}' skipped: {err}");
        }
        return list;
    }

    /// <summary>Parse one complex selector; null (with a reason) when unsupported.</summary>
    public static Selector? Parse(string text, out string? error)
    {
        error = null;
        var p = new P(text.Trim());
        var parts = new List<Compound>();
        var combs = new List<Combinator>();
        int a = 0, b = 0, c = 0, sa = 0, sb = 0, sc = 0;
        p.Ws();
        _pendingPseudo = PseudoElement.None;
        var pseudo = PseudoElement.None;
        while (!p.End)
        {
            var cp = ParseCompound(ref p, ref a, ref b, ref c, ref sa, ref sb, ref sc, out error);
            if (cp == null)
            {
                _pendingPseudo = PseudoElement.None;
                return null;
            }
            parts.Add(cp);
            if (_pendingPseudo != PseudoElement.None)
            {
                pseudo = _pendingPseudo;
                _pendingPseudo = PseudoElement.None;
            }
            bool ws = p.Ws();
            if (p.End)
                break;
            if (pseudo != PseudoElement.None)
            {
                error = "a pseudo-element must end the selector";
                return null;
            }
            char ch = p.Peek;
            Combinator comb;
            if (ch == '>')
            {
                comb = Combinator.Child;
                p.I++;
            }
            else if (ch == '+')
            {
                comb = Combinator.Adjacent;
                p.I++;
            }
            else if (ch == '~')
            {
                comb = Combinator.Sibling;
                p.I++;
            }
            else if (ws)
                comb = Combinator.Descendant;
            else
            {
                error = $"unexpected '{ch}'";
                return null;
            }
            p.Ws();
            if (p.End)
            {
                error = "dangling combinator";
                return null;
            }
            combs.Add(comb);
        }
        if (parts.Count == 0)
        {
            error = "empty selector";
            return null;
        }
        var sel = new Selector
        {
            Parts = parts.ToArray(),
            Combs = combs.ToArray(),
            Specificity = a * 1_000_000 + b * 1000 + c,
            StaticSpecificity = sa * 1_000_000 + sb * 1000 + sc,
        };
        sel.Pseudo = pseudo;   // [malleus-hud]
        sel.Dynamic = parts.Any(x => x.IsDynamic);
        sel.Structural = parts.Any(x => x.IsStructural) || combs.Any(x => x is Combinator.Adjacent or Combinator.Sibling);
        var subj = parts[^1];
        sel.IndexKey = subj.Id != null ? "#" + subj.Id : subj.Classes.Length > 0 ? "." + subj.Classes[0] : subj.Type ?? "*";
        if (parts.Count == 1 && subj.Classes.Length == 1 && subj.Type == null && subj.Id == null && !subj.IsStructural && subj.Not == null)
            sel.SingleClass = subj.Classes[0];
        var sb2 = new StringBuilder();
        for (int i = 0; i < parts.Count; i++)
        {
            if (i > 0)
                sb2.Append(combs[i - 1] switch
                {
                    Combinator.Child => " > ",
                    Combinator.Adjacent => " + ",
                    Combinator.Sibling => " ~ ",
                    _ => " "
                });
            sb2.Append(CompoundText(parts[i]));
        }
        if (pseudo != PseudoElement.None)
            sb2.Append(pseudo switch
            {
                PseudoElement.Before => "::before",
                PseudoElement.After => "::after",
                PseudoElement.FirstLetter => "::first-letter",
                PseudoElement.Marker => "::marker",
                PseudoElement.WebkitScrollbar => "::-webkit-scrollbar",   // [malleus-glue]
                PseudoElement.WebkitScrollbarThumb => "::-webkit-scrollbar-thumb",
                _ => "::-webkit-scrollbar-track",
            });
        sel.Text = sb2.ToString();
        return sel;
    }

    private static string CompoundText(Compound c)
    {
        var sb = new StringBuilder();
        sb.Append(c.Type ?? (c.Id == null && c.Classes.Length == 0 && c.States == 0 && !c.Enabled && c.Attrs == null ? "*" : ""));
        if (c.Id != null)
            sb.Append('#').Append(c.Id);
        foreach (var cl in c.Classes)
            sb.Append('.').Append(cl);
        foreach (UiState st in Enum.GetValues<UiState>())
            if (st != UiState.None && (c.States & st) != 0)
                sb.Append(':').Append(StateName(st));
        if (c.Enabled)
            sb.Append(":enabled");
        if (c.FirstChild)
            sb.Append(":first-child");
        if (c.LastChild)
            sb.Append(":last-child");
        if (c.OnlyChild)
            sb.Append(":only-child");
        if (c.Empty)
            sb.Append(":empty");
        if (c.HasNth)
            sb.Append(c.NthFromEnd ? ":nth-last-child(" : ":nth-child(").Append(c.NthA).Append("n+").Append(c.NthB).Append(')');
        if (c.Not != null)
            sb.Append(":not(").Append(string.Join(", ", c.Not.Select(n => n.Text))).Append(')');
        if (c.Attrs != null)
        foreach (var at in c.Attrs)
            sb.Append(at.ToString());   // [wyrdmark-ui]
        return sb.ToString();
    }

    internal static string StateName(UiState s) => s switch
    {
        UiState.Hover => "hover",
        UiState.Active => "active",
        UiState.Focus => "focus",
        UiState.Disabled => "disabled",
        UiState.Selected => "selected",
        UiState.DropOk => "drop-ok",
        UiState.DropBad => "drop-bad",
        _ => "?",
    };

    internal static UiState StateOf(string pseudo) => pseudo switch
    {
        "hover" => UiState.Hover,
        "active" or "pressed" => UiState.Active,
        "focus" or "focus-visible" => UiState.Focus,
        "disabled" => UiState.Disabled,
        "selected" or "checked" => UiState.Selected,
        "drop-ok" or "dropok" => UiState.DropOk,
        "drop-bad" or "dropbad" => UiState.DropBad,
        _ => UiState.None,
    };

    private static Compound? ParseCompound(ref P p, ref int a, ref int b, ref int c, ref int sa, ref int sb, ref int sc, out string? error)
    {
        error = null;
        var cp = new Compound();
        var classes = new List<string>();
        bool any = false;
        if (p.Peek == '*')
        {
            p.I++;
            any = true;
        }
        else if (IsIdentStart(p.Peek))
        {
            cp.Type = p.Ident();
            c++;
            sc++;
            any = true;
        }
        while (!p.End)
        {
            char ch = p.Peek;
            if (ch == '.')
            {
                p.I++;
                var id = p.Ident();
                if (id.Length == 0)
                {
                    error = "empty class";
                    return null;
                }
                classes.Add(id);
                b++;
                sb++;
                any = true;
            }
            else if (ch == '#')
            {
                p.I++;
                var id = p.Ident();
                if (id.Length == 0)
                {
                    error = "empty id";
                    return null;
                }
                cp.Id = id;
                a++;
                sa++;
                any = true;
            }
            else if (ch == ':')
            {
                p.I++;
                bool dbl = p.Peek == ':';   // [malleus-hud] pseudo-elements
                if (dbl)
                    p.I++;
                var name = p.Ident().ToLowerInvariant();
                if (dbl || name is "before" or "after" or "first-letter")
                {
                    var pe = name switch
                    {
                        "before" => PseudoElement.Before,
                        "after" => PseudoElement.After,
                        "first-letter" => PseudoElement.FirstLetter,
                        // [malleus-glue]
                        "marker" when dbl => PseudoElement.Marker,
                        "-webkit-scrollbar" when dbl => PseudoElement.WebkitScrollbar,
                        "-webkit-scrollbar-thumb" when dbl => PseudoElement.WebkitScrollbarThumb,
                        "-webkit-scrollbar-track" when dbl => PseudoElement.WebkitScrollbarTrack,
                        _ => PseudoElement.None,
                    };
                    if (pe == PseudoElement.None)
                    {
                        error = $"pseudo-element ::{name} is not supported";
                        return null;
                    }
                    _pendingPseudo = pe;
                    c++;
                    sc++;
                    any = true;
                    continue;
                }
                string? arg = null;
                if (p.Peek == '(')
                {
                    int depth = 0, start = p.I + 1;
                    for (; p.I < p.S.Length; p.I++)
                    {
                        if (p.S[p.I] == '(')
                            depth++;
                        else if (p.S[p.I] == ')')
                        {
                            depth--;
                            if (depth == 0)
                                break;
                        }
                    }
                    if (p.End)
                    {
                        error = "unclosed (";
                        return null;
                    }
                    arg = p.S[start..p.I].Trim();
                    p.I++;
                }
                any = true;
                var st = StateOf(name);
                if (st != UiState.None && arg == null)
                {
                    cp.States |= st;
                    b++;
                    continue;
                }
                switch (name)
                {
                    case "enabled":
                        cp.Enabled = true;
                        b++;
                        break;
                    case "first-child":
                        cp.FirstChild = true;
                        b++;
                        sb++;
                        break;
                    case "last-child":
                        cp.LastChild = true;
                        b++;
                        sb++;
                        break;
                    case "only-child":
                        cp.OnlyChild = true;
                        b++;
                        sb++;
                        break;
                    case "empty":
                        cp.Empty = true;
                        b++;
                        sb++;
                        break;
                    case "nth-child":
                    case "nth-last-child":
                        if (arg == null || !ParseNth(arg, out cp.NthA, out cp.NthB))
                        {
                            error = $"bad :{name}({arg})";
                            return null;
                        }
                        cp.HasNth = true;
                        cp.NthFromEnd = name == "nth-last-child";
                        b++;
                        sb++;
                        break;
                    case "not":
                        {
                            if (arg == null)
                            {
                                error = ":not needs an argument";
                                return null;
                            }
                            var inner = new List<Selector>();
                            int best = 0, bestStatic = 0;
                            foreach (var part in CssParser.SplitTopLevel(arg, ','))
                            {
                                var s = Parse(part, out var e2);
                                if (s == null)
                                {
                                    error = $":not({part}): {e2}";
                                    return null;
                                }
                                inner.Add(s);
                                best = Math.Max(best, s.Specificity);
                                bestStatic = Math.Max(bestStatic, s.StaticSpecificity);
                            }
                            (cp.Not ??= new()).AddRange(inner);
                            a += best / 1_000_000;
                            b += best / 1000 % 1000;
                            c += best % 1000;
                            sa += bestStatic / 1_000_000;
                            sb += bestStatic / 1000 % 1000;
                            sc += bestStatic % 1000;
                            break;
                        }
                    case "is":
                    case "where":
                        error = $":{name}() is not supported";
                        return null;
                    default:
                        error = $"unknown pseudo-class ':{name}'";
                        return null;
                }
            }
            else if (ch == '[')
            {
                // [wyrdmark-ui] attribute selectors: [name], [name=v], [name~=v], [name^=v], [name$=v], [name*=v], [name|=v] [i]
                int close = p.S.IndexOf(']', p.I);
                if (close < 0)
                {
                    error = "unclosed [";
                    return null;
                }
                var body = p.S[(p.I + 1)..close].Trim();
                p.I = close + 1;
                if (!ParseAttr(body, out var cond))
                {
                    error = $"bad attribute selector [{body}]";
                    return null;
                }
                var list = cp.Attrs == null ? new List<AttrCond>() : new List<AttrCond>(cp.Attrs);
                list.Add(cond);
                cp.Attrs = list.ToArray();
                b++;
                sb++;
                any = true;
            }
            else
                break;
        }
        if (!any)
        {
            error = $"expected a selector at '{p.Rest}'";
            return null;
        }
        cp.Classes = classes.ToArray();
        return cp;
    }

    private static bool ParseAttr(string body, out AttrCond cond)
    {
        cond = default;
        int i = 0;
        while (i < body.Length && (char.IsLetterOrDigit(body[i]) || body[i] is '-' or '_' or ':'))
            i++;
        var name = body[..i];
        if (name.Length == 0)
            return false;
        var rest = body[i..].Trim();
        if (rest.Length == 0)
        {
            cond = new AttrCond(name, '\0', "", false);
            return true;
        }
        char op;
        if (rest[0] == '=')
        {
            op = '=';
            rest = rest[1..];
        }
        else if (rest.Length >= 2 && rest[1] == '=' && rest[0] is '~' or '^' or '$' or '*' or '|')
        {
            op = rest[0];
            rest = rest[2..];
        }
        else
            return false;
        rest = rest.Trim();
        bool ci = false;
        if (rest.EndsWith(" i", StringComparison.OrdinalIgnoreCase))
        {
            ci = true;
            rest = rest[..^2].TrimEnd();
        }
        if (rest.Length >= 2 && (rest[0] == '"' || rest[0] == '\'') && rest[^1] == rest[0])
            rest = rest[1..^1];
        cond = new AttrCond(name, op, rest, ci);
        return true;
    }

    /// <summary><c>an+b</c>, <c>odd</c>, <c>even</c>, <c>3</c>, <c>-n+3</c>.</summary>
    public static bool ParseNth(string s, out int a, out int b)
    {
        a = 0;
        b = 0;
        s = s.Replace(" ", "").ToLowerInvariant();
        if (s == "odd")
        {
            a = 2;
            b = 1;
            return true;
        }
        if (s == "even")
        {
            a = 2;
            b = 0;
            return true;
        }
        int n = s.IndexOf('n');
        if (n < 0)
            return int.TryParse(s, out b);
        string aa = s[..n];
        a = aa switch
        {
            "" or "+" => 1,
            "-" => -1,
            _ => int.TryParse(aa, out var av) ? av : int.MinValue
        };
        if (a == int.MinValue)
            return false;
        string bb = s[(n + 1)..];
        if (bb.Length == 0)
        {
            b = 0;
            return true;
        }
        return int.TryParse(bb, out b);
    }

    private static bool IsIdentStart(char c) => char.IsLetter(c) || c == '_' || c == '-';

    private struct P
    {
        public readonly string S;
        public int I;
        public P(string s)
        {
            S = s;
            I = 0;
        }
        public bool End => I >= S.Length;
        public char Peek => I < S.Length ? S[I] : '\0';
        public string Rest => S[I..];
        public bool Ws()
        {
            int s = I;
            while (I < S.Length && char.IsWhiteSpace(S[I]))
                I++;
            return I > s;
        }
        public string Ident()
        {
            int s = I;
            while (I < S.Length && (char.IsLetterOrDigit(S[I]) || S[I] is '-' or '_' || S[I] == '\\'))
            {
                if (S[I] == '\\' && I + 1 < S.Length)
                    I++;
                I++;
            }
            return S[s..I].Replace("\\", "");
        }
    }

    // ── matching ───────────────────────────────────────────────────────────────

    /// <summary>Does the selector match <paramref name="e"/>? With <paramref name="ignoreStates"/>,
    /// interactive pseudo-classes are assumed to hold (the static half of the match, cached per element).</summary>
    public bool Matches(Element e, bool ignoreStates = false, int frame = int.MinValue)
        => MatchFrom(e, Parts.Length - 1, ignoreStates, frame);

    private bool MatchFrom(Element e, int k, bool ignoreStates, int frame)
    {
        if (!MatchCompound(Parts[k], e, ignoreStates, frame))
            return false;
        if (k == 0)
            return true;
        switch (Combs[k - 1])
        {
            case Combinator.Child:
                return e.Parent != null && MatchFrom(e.Parent, k - 1, ignoreStates, frame);
            case Combinator.Descendant:
                for (var p = e.Parent; p != null; p = p.Parent)
                    if (MatchFrom(p, k - 1, ignoreStates, frame))
                        return true;
                return false;
            case Combinator.Adjacent:
                {
                    var prev = PrevSibling(e);
                    return prev != null && MatchFrom(prev, k - 1, ignoreStates, frame);
                }
            default:
                {
                    var par = e.Parent;
                    if (par == null)
                        return false;
                    foreach (var s in par.Children)
                    {
                        if (s == e)
                            break;
                        if (MatchFrom(s, k - 1, ignoreStates, frame))
                            return true;
                    }
                    return false;
                }
        }
    }

    private static Element? PrevSibling(Element e)
    {
        var par = e.Parent;
        if (par == null)
            return null;
        Element? prev = null;
        foreach (var s in par.Children)
        {
            if (s == e)
                return prev;
            prev = s;
        }
        return null;
    }

    internal static string TypeOf(Element e) => e is Box b ? b.TypeTag : e.GetType().Name;

    private static bool MatchCompound(Compound c, Element e, bool ignoreStates, int frame)
    {
        if (c.Type != null && !string.Equals(c.Type, TypeOf(e), StringComparison.Ordinal))
            return false;
        if (c.Id != null && !string.Equals(c.Id, e.Name, StringComparison.Ordinal))
            return false;
        if (c.Classes.Length > 0)
        {
            if (e is not Box b)
                return false;
            foreach (var cl in c.Classes)
            if (!b.HasClass(cl))
                return false;
        }
        if (!ignoreStates && (c.States != 0 || c.Enabled))
        {
            var st = CurrentState(e, frame);
            if ((st & c.States) != c.States)
                return false;
            if (c.Enabled && (st & UiState.Disabled) != 0)
                return false;
        }
        if (!ignoreStates && c.Attrs != null)   // [wyrdmark-ui]
        {
            if (e is not Box ab)
                return false;
            foreach (var at in c.Attrs)
                if (!at.Test(ab.Attr(at.Name) ?? (at.Name == "disabled" && !ab.Enabled ? "" : null)))
                    return false;
        }
        if (c.FirstChild || c.LastChild || c.OnlyChild || c.HasNth)
        {
            var par = e.Parent;
            if (par == null)
                return false;
            int idx = par.Children.IndexOf(e), n = par.Children.Count;
            if (c.FirstChild && idx != 0)
                return false;
            if (c.LastChild && idx != n - 1)
                return false;
            if (c.OnlyChild && n != 1)
                return false;
            if (c.HasNth)
            {
                int pos = c.NthFromEnd ? n - idx : idx + 1;
                if (!NthMatches(c.NthA, c.NthB, pos))
                    return false;
            }
        }
        if (c.Empty && (e.Children.Count > 0 || (e is Box eb && !string.IsNullOrEmpty(eb.Text))))
            return false;
        if (c.Not != null)
            foreach (var n in c.Not)
            {
                if (ignoreStates && n.Dynamic)
                    continue;   // decided per frame
                if (n.Matches(e, ignoreStates, frame))
                    return false;
            }
        return true;
    }

    internal static bool NthMatches(int a, int b, int pos)
    {
        if (a == 0)
            return pos == b;
        int d = pos - b;
        return d % a == 0 && d / a >= 0;
    }

    /// <summary>The interactive state of any element this frame (hover / press / drop from the root's
    /// stamps, focus, disabled, selected).</summary>
    internal static UiState CurrentState(Element e, int frame)
    {
        var st = UiState.None;
        if (frame == int.MinValue)
            frame = e.FindRoot()?.Frame ?? 0;
        if (e.HoverStamp == frame)
            st |= UiState.Hover;
        if (e.PressStamp == frame)
            st |= UiState.Active;
        if (!e.Enabled)
            st |= UiState.Disabled;
        if (e is Box b)
        {
            if (b.Selected)
                st |= UiState.Selected;
            if (b.IsFocusedBox)
                st |= UiState.Focus;
        }
        if (e.DropStamp == frame)
            st |= e.DropAccepted ? UiState.DropOk : UiState.DropBad;
        return st;
    }
}
