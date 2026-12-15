using System.Globalization;
using System.Text;

namespace BdvEngine.Dom.Css;

/// <summary>
/// DOM <c>CSSStyleDeclaration</c>: an element's inline style (<c>el.style</c>) or a read-only computed style
/// (<c>getComputedStyle(el)</c>). Every CSS property is a camelCase string property (<c>style.backgroundColor</c>,
/// <c>style.gridTemplateColumns</c>, <c>style.cssFloat</c>…); <c>setProperty</c> / <c>getPropertyValue</c> /
/// <c>removeProperty</c> take CSS names incl. custom properties (<c>--f</c>). Setting <c>""</c> removes a property;
/// invalid values are ignored like in the browser.
/// </summary>
public sealed partial class CSSStyleDeclaration
{
    private readonly Element? _owner;
    private readonly bool _computed;
    private readonly string? _pseudo;
    // inline: declared entries in order (shorthands kept as written, for cssText / getPropertyValue)
    private readonly List<(string name, string value, bool important)> _entries = new();
    private List<Declaration>? _decls;      // expanded longhands for the cascade (cached)

    internal CSSStyleDeclaration(Element owner)
    {
        _owner = owner;
    }
    private CSSStyleDeclaration(Element owner, string? pseudo)
    {
        _owner = owner;
        _computed = true;
        _pseudo = pseudo;
    }

    internal static CSSStyleDeclaration Computed(Element e, string? pseudo) => new(e, pseudo);

    /// <summary>Expanded longhand declarations (what the cascade uses).</summary>
    internal List<Declaration>? Decls
    {
        get
        {
            if (_entries.Count == 0)
                return null;
            if (_decls != null)
                return _decls;
            var l = new List<Declaration>(_entries.Count);
            foreach (var (n, v, imp) in _entries)
                Shorthand.Expand(n, v, imp, l);
            foreach (var d in l)
                d.Inline = true;
            return _decls = l;
        }
    }

    // ── CSSOM ────────────────────────────────────────────────────────────────────

    public int length => _computed ? (int)P.COUNT : _entries.Count;
    public string item(int index) => _computed ? (index >= 0 && index < (int)P.COUNT ? Props.NameOf((P)index) : "") : (index >= 0 && index < _entries.Count ? _entries[index].name : "");

    /// <summary>The declarations as text (<c>"position: absolute; left: 10px;"</c>); setting replaces them all.</summary>
    public string cssText
    {
        get
        {
            if (_computed)
                return "";
            var sb = new StringBuilder();
            foreach (var (n, v, imp) in _entries)
            {
                if (sb.Length > 0)
                    sb.Append(' ');
                sb.Append(n).Append(": ").Append(v);
                if (imp)
                    sb.Append(" !important");
                sb.Append(';');
            }
            return sb.ToString();
        }
        set
        {
            if (_computed)
                throw new DOMException("Failed to set the 'cssText' property: these styles are computed, and therefore read-only.", "NoModificationAllowedError");
            _entries.Clear();
            ParseInto(value ?? "");
            Changed(syncAttr: true);
        }
    }

    internal void ParseAttribute(string? text)
    {
        _entries.Clear();
        if (!string.IsNullOrEmpty(text))
            ParseInto(text);
        _decls = null;
        if (_owner != null)
            StyleEngine.InlineChanged(_owner);
    }

    private void ParseInto(string text)
    {
        var t = Tokenizer.Tokenize(text);
        int depth = 0, s = 0;
        for (int i = 0; i <= t.Count; i++)
        {
            if (i < t.Count)
            {
                var ty = t[i].Type;
                if (ty is Tk.LParen or Tk.LBracket or Tk.LBrace or Tk.Function)
                {
                    depth++;
                    continue;
                }
                if (ty is Tk.RParen or Tk.RBracket or Tk.RBrace)
                {
                    depth--;
                    continue;
                }
                if (!(ty == Tk.Semicolon && depth == 0))
                    continue;
            }
            AddFromTokens(t, s, i);
            s = i + 1;
        }
    }

    private void AddFromTokens(List<Token> t, int s, int e)
    {
        while (s < e && t[s].Type == Tk.Whitespace)
            s++;
        if (s >= e || t[s].Type != Tk.Ident)
            return;
        string name = t[s].Text;
        int j = s + 1;
        while (j < e && t[j].Type == Tk.Whitespace)
            j++;
        if (j >= e || t[j].Type != Tk.Colon)
            return;
        int vs = j + 1, ve = e;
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
        Set(name, value, important, notify: false);
    }

    private static string RawText(List<Token> t, int s, int e)
    {
        while (s < e && t[s].Type == Tk.Whitespace)
            s++;
        while (e > s && t[e - 1].Type == Tk.Whitespace)
            e--;
        var sb = new StringBuilder();
        for (int i = s; i < e; i++)
            sb.Append(t[i].Type == Tk.Whitespace ? " " : t[i].ToString());
        return sb.ToString();
    }

    /// <summary><c>style.setProperty('--f', '0.5')</c>, <c>style.setProperty('background-color', 'red', 'important')</c>.</summary>
    public void setProperty(string name, object? value, string? priority = null)
    {
        if (_computed)
            throw new DOMException("Failed to execute 'setProperty': these styles are computed, and therefore read-only.", "NoModificationAllowedError");
        string v = value switch
        {
            null => "",
            string str => str,
            double d => BdvEngine.Three.JsMath.NumberToString(d),
            float f => BdvEngine.Three.JsMath.NumberToString(f),
            int i => i.ToString(CultureInfo.InvariantCulture),
            IConvertible c => Convert.ToString(c, CultureInfo.InvariantCulture) ?? "",
            _ => value.ToString() ?? "",
        };
        if (Set(name, v, string.Equals(priority, "important", StringComparison.OrdinalIgnoreCase), notify: true))
        {
        }
    }

    /// <summary>Set one property; returns whether anything changed.</summary>
    private bool Set(string rawName, string value, bool important, bool notify)
    {
        bool custom = rawName.StartsWith("--");
        string name = custom ? rawName : Props.Canonical(rawName);
        if (name.Length == 0)
            return false;
        string v = custom ? value : value.Trim();
        if (!custom && v.Length == 0)
            return Remove(name, notify);
        if (!custom && !Props.IsKnown(name))
            return false;
        if (!custom && !Valid(name, v))
            return false;
        v = CssSerialize.Normalize(name, v);   // [dom-text] Chrome's specified-value serialisation (cssText / getPropertyValue / style attribute)
        // replace in place, or append; a shorthand removes the longhands it covers (and vice versa)
        int idx = _entries.FindIndex(x => x.name == name);
        if (idx >= 0)
        {
            if (_entries[idx].value == v && _entries[idx].important == important)
                return false;
            _entries[idx] = (name, v, important);
        }
        else
        {
            if (!custom)
                RemoveOverlapping(name);
            _entries.Add((name, v, important));
        }
        if (notify)
            Changed(syncAttr: true);
        return true;
    }

    private void RemoveOverlapping(string name)
    {
        if (Props.Shorthands.TryGetValue(name, out var longs))
        {
            var names = longs.Select(Props.NameOf).ToHashSet();
            _entries.RemoveAll(e => names.Contains(e.name) || (Props.Shorthands.TryGetValue(e.name, out var l2) && l2.All(x => names.Contains(Props.NameOf(x)))));
        }
        else if (Props.TryGet(name, out var id))
        {
            // a longhand set after a shorthand: the shorthand entry stays (its other longhands still apply) — CSSOM expands it
            for (int i = 0; i < _entries.Count; i++)
            {
                var (n, v, imp) = _entries[i];
                if (!Props.Shorthands.TryGetValue(n, out var l) || !l.Contains(id))
                    continue;
                // expand the shorthand into its longhands so the new longhand can replace its part
                var parts = Shorthand.HasVar(v) ? null : Shorthand.ExpandValue(n, v);
                _entries.RemoveAt(i);
                if (parts != null)
                {
                    int k = i;
                    foreach (var (pid, pv) in parts)
                    if (pid != id)
                        _entries.Insert(k++, (Props.NameOf(pid), pv, imp));
                }
                break;
            }
        }
    }

    private static readonly Dictionary<(string, string), bool> _valid = new();

    /// <summary>Does the value parse for that property? (var() values are accepted; validated at computed-value time.)</summary>
    internal static bool Valid(string name, string value)
    {
        if (Shorthand.HasVar(value) || Shorthand.IsWideKeyword(value))
            return true;
        lock (_valid)
        {
            if (_valid.TryGetValue((name, value), out var ok))
                return ok;
            if (_valid.Count > 20000)
                _valid.Clear();
            if (Props.Shorthands.ContainsKey(name))
            {
                var parts = Shorthand.ExpandValue(name, value);
                ok = parts != null && parts.All(p => ValidLonghand(p.Item1, p.Item2));
            }
            else
                ok = Props.TryGet(name, out var id) && ValidLonghand(id, value);
            _valid[(name, value)] = ok;
            return ok;
        }
    }

    private static readonly ComputedStyle _scratch = new();
    private static readonly ComputeCtx _scratchCtx = new();
    internal static bool ValidLonghand(P id, string value)
    {
        lock (_scratch)
            return StyleCompute.Apply(_scratch, id, value, _scratchCtx);
    }

    public string getPropertyValue(string name)
    {
        if (_computed)
            return ComputedValue(name);
        bool custom = name.StartsWith("--");
        string n = custom ? name : Props.Canonical(name);
        foreach (var (en, ev, _) in _entries)
        if (en == n)
            return ev;
        if (custom)
            return "";
        // a longhand set through a shorthand
        if (Props.TryGet(n, out var id))
            foreach (var (en, ev, _) in _entries)
                if (Props.Shorthands.TryGetValue(en, out var l) && l.Contains(id))
                {
                    if (Shorthand.HasVar(ev))
                        return "";
                    var parts = Shorthand.ExpandValue(en, ev);
                    if (parts != null)
                    foreach (var (pid, pv) in parts)
                    if (pid == id)
                        return pv;
                }
        // a shorthand from longhands: serialise when every longhand is present (simple space join)
        if (Props.Shorthands.TryGetValue(n, out var longs))
        {
            var vals = new List<string>();
            foreach (var l in longs)
            {
                var lv = getPropertyValue(Props.NameOf(l));
                if (lv.Length == 0)
                    return "";
                vals.Add(lv);
            }
            if (n is "margin" or "padding" or "inset" or "border-width" or "border-style" or "border-color" or "border-radius")
            {
                if (vals.Distinct().Count() == 1)
                    return vals[0];
                if (vals[1] == vals[3])
                    return vals[0] == vals[2] ? vals[0] + " " + vals[1] : vals[0] + " " + vals[1] + " " + vals[2];
            }
            return string.Join(' ', vals.Distinct());
        }
        return "";
    }

    public string getPropertyPriority(string name)
    {
        string n = name.StartsWith("--") ? name : Props.Canonical(name);
        foreach (var (en, _, imp) in _entries)
        if (en == n)
            return imp ? "important" : "";
        return "";
    }

    /// <summary>Remove a property; returns its old value.</summary>
    public string removeProperty(string name)
    {
        if (_computed)
            throw new DOMException("Failed to execute 'removeProperty': these styles are computed, and therefore read-only.", "NoModificationAllowedError");
        string n = name.StartsWith("--") ? name : Props.Canonical(name);
        var old = getPropertyValue(n);
        Remove(n, notify: true);
        return old;
    }

    private bool Remove(string name, bool notify)
    {
        int removed = _entries.RemoveAll(e => e.name == name);
        if (Props.Shorthands.TryGetValue(name, out var longs))
        {
            var names = longs.Select(Props.NameOf).ToHashSet();
            removed += _entries.RemoveAll(e => names.Contains(e.name));
        }
        else if (Props.TryGet(name, out var id))
        {
            // remove the longhand's part of a shorthand
            for (int i = 0; i < _entries.Count; i++)
            {
                var (n, v, imp) = _entries[i];
                if (!Props.Shorthands.TryGetValue(n, out var l) || !l.Contains(id))
                    continue;
                var parts = Shorthand.HasVar(v) ? null : Shorthand.ExpandValue(n, v);
                _entries.RemoveAt(i);
                if (parts != null)
                {
                    int k = i;
                    foreach (var (pid, pv) in parts)
                    if (pid != id)
                        _entries.Insert(k++, (Props.NameOf(pid), pv, imp));
                }
                removed++;
                break;
            }
        }
        if (removed == 0)
            return false;
        if (notify)
            Changed(syncAttr: true);
        return true;
    }

    private void Changed(bool syncAttr)
    {
        _decls = null;
        if (_owner == null)
            return;
        StyleEngine.InlineChanged(_owner);
        if (_owner is HTMLElement h)
            h.StyleDeclChanged();
    }

    /// <summary><c>style["background-color"]</c> or <c>style["backgroundColor"]</c>.</summary>
    public string this[string name]
    {
        get => getPropertyValue(name.Contains('-') || name.StartsWith("--") ? name : Props.FromCamel(name));
        set => setProperty(name.Contains('-') || name.StartsWith("--") ? name : Props.FromCamel(name), value);
    }

    public override string ToString() => cssText;

    // ── computed values (getComputedStyle) ───────────────────────────────────────

    private string ComputedValue(string name)
    {
        var e = _owner!;
        if (name.StartsWith("--"))
        {
            var csv = StyleEngine.Of(e, _pseudo);
            return csv?.Custom != null && csv.Custom.TryGet(name, out var cv) ? cv : "";
        }
        string n = Props.Canonical(name);
        var cs = StyleEngine.Of(e, _pseudo);
        if (cs == null)
            return "";
        return Resolved.Serialize(e, cs, n, _pseudo);
    }
}
