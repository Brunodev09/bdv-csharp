using System.Text;
using BdvEngine.Dom.Css;

namespace BdvEngine.Dom.Layout;

/// <summary>[dom-layout] <c>counter(name[, style])</c> / <c>counters(name, sep[, style])</c> in generated content.</summary>
internal sealed record CounterRef(string Name, string? Separator, string Style);

/// <summary>
/// [dom-layout] CSS counters and list markers (CSS Lists 3, as Chrome computes them): a walk of the rendered elements in tree
/// order applies counter-reset (a new counter scoped to the element, its following siblings and their descendants), then
/// counter-increment (instantiating one when none is in scope), then counter-set; list items increment the implicit
/// <c>list-item</c> counter (ol / ul / menu reset it: <c>start</c>, <c>reversed</c>, <c>li value</c>); ::before content
/// is evaluated before the children, ::after after them. The values feed generated content and the ::marker boxes.
/// </summary>
internal static class Counters
{
    private static bool _dirty = true;
    internal static bool Used;                                     // some element uses counters / list items (else no walk)
    private static readonly Dictionary<Element, string> _marker = new();     // list item → marker text
    private static readonly Dictionary<(Element, string), string> _content = new();   // (element, before/after) → text

    internal static void Invalidate() => _dirty = true;
    internal static bool Pending => _dirty && Used;

    private sealed class Inst
    {
        public string Name = ""; public int Value; public Element? ScopeParent;
    }

    /// <summary>Recompute when the tree or a counter-related style changed; elements whose generated text changed get their
    /// boxes rebuilt.</summary>
    internal static void Ensure(Document doc)
    {
        if (!_dirty || !Used)
            return;
        _dirty = false;
        var oldMarker = new Dictionary<Element, string>(_marker);
        var oldContent = new Dictionary<(Element, string), string>(_content);
        _marker.Clear();
        _content.Clear();
        var stack = new List<Inst>();
        Walk(doc.documentElement, stack);
        // boxes whose text changed regenerate
        foreach (var (el, txt) in _marker)
        if (!oldMarker.TryGetValue(el, out var o) || o != txt)
            Rebuild(el);
        foreach (var (el, _) in oldMarker)
        if (!_marker.ContainsKey(el))
            Rebuild(el);
        foreach (var (k, txt) in _content)
        if (!oldContent.TryGetValue(k, out var o) || o != txt)
            Rebuild(k.Item1);
        foreach (var (k, _) in oldContent)
        if (!_content.ContainsKey(k))
            Rebuild(k.Item1);
    }

    private static void Rebuild(Element e)
    {
        if (e._box is not { } b)
            return;
        LayoutEngine.MarkAnyDirty();   // [dom-fixes] (rebuilt from an out-of-flow root's pass: the next flush lays it out)
        b.TreeDirty = true;
        b.NeedsLayout = true;
        b.IntrinsicDirty = true;
        b.HasMeasure = false;
        for (var p = b.Parent; p != null; p = p.Parent)
        {
            p.ChildNeedsLayout = true;
            p.IntrinsicDirty = true;
            p.HasMeasure = false;
        }
    }

    private static Inst? Find(List<Inst> stack, string name)
    {
        for (int i = stack.Count - 1; i >= 0; i--)
        if (stack[i].Name == name)
            return stack[i];
        return null;
    }

    private static void Walk(Element? e, List<Inst> stack)
    {
        if (e == null)
            return;
        var st = e._st;
        var cs = st?.Style;
        if (cs == null || cs.Display == Display.None)
            return;
        var parent = e._parent as Element;
        bool listItem = cs.Display == Display.ListItem;
        // implicit list-item handling (HTML: ol start / reversed, li value)
        (string, int)[]? reset = cs.CounterReset, incr = cs.CounterIncrement, set = cs.CounterSet;
        if (e is HTMLElement { _local: "ol" or "ul" or "menu" or "dir" } list && (reset == null || Array.FindIndex(reset, r => r.Item1 == "list-item") < 0))
        {
            int start;
            if (list._local == "ol" && list.hasAttribute("reversed"))
            {
                int items = 0;
                for (var c = list._first; c != null; c = c._next)
                if (c is Element ce && ce._st?.Style?.Display == Display.ListItem)
                    items++;
                start = int.TryParse(list.getAttribute("start"), out var sr) ? sr + 1 : items + 1;
            }
            else
                start = list._local == "ol" && int.TryParse(list.getAttribute("start"), out var s0) ? s0 - 1 : 0;
            reset = Append(reset, ("list-item", start));
        }
        if (listItem && (incr == null || Array.FindIndex(incr, r => r.Item1 == "list-item") < 0))
        {
            bool reversed = parent is HTMLElement { _local: "ol" } po && po.hasAttribute("reversed");
            incr = Append(incr, ("list-item", reversed ? -1 : 1));
        }
        if (listItem && e is HTMLElement { _local: "li" } li && int.TryParse(li.getAttribute("value"), out var lv) && (set == null || Array.FindIndex(set, r => r.Item1 == "list-item") < 0))
            set = Append(set, ("list-item", lv));
        if (reset != null)
        foreach (var (n, v) in reset)
            stack.Add(new Inst { Name = n, Value = v, ScopeParent = parent });
        if (incr != null)
            foreach (var (n, v) in incr)
            {
                var c = Find(stack, n);
                if (c == null)
                {
                    c = new Inst { Name = n, Value = 0, ScopeParent = parent };
                    stack.Add(c);
                }
                c.Value += v;
            }
        if (set != null)
            foreach (var (n, v) in set)
            {
                var c = Find(stack, n);
                if (c == null)
                {
                    c = new Inst { Name = n, ScopeParent = parent };
                    stack.Add(c);
                }
                c.Value = v;
            }
        if (listItem)
            _marker[e] = MarkerText(cs, Find(stack, "list-item")?.Value ?? 0, e);
        if (st!.Pseudo != null && st.Pseudo.TryGetValue("before", out var bcs) && HasCounters(bcs))
            _content[(e, "before")] = Text(bcs, stack);
        int depth = stack.Count;
        for (var n = e._first; n != null; n = n._next)
        if (n is Element ce)
            Walk(ce, stack);
        // the children's counters scoped to this element end here
        for (int i = stack.Count - 1; i >= 0; i--)
        if (ReferenceEquals(stack[i].ScopeParent, e))
            stack.RemoveAt(i);
        if (st.Pseudo != null && st.Pseudo.TryGetValue("after", out var acs) && HasCounters(acs))
            _content[(e, "after")] = Text(acs, stack);
    }

    private static (string, int)[] Append((string, int)[]? a, (string, int) x) => a == null ? new[] { x } : a.Append(x).ToArray();

    internal static bool HasCounters(ComputedStyle pcs)
    {
        if (pcs.Content == null || pcs.Content.None)
            return false;
        foreach (var p in pcs.Content.Parts)
        if (p is CounterRef)
            return true;
        return false;
    }

    private static string Text(ComputedStyle pcs, List<Inst> stack)
    {
        var sb = new StringBuilder();
        foreach (var p in pcs.Content!.Parts)
        {
            if (p is string s)
                sb.Append(s);
            else if (p is CounterRef r)
            {
                if (r.Separator == null)
                    sb.Append(Format(Find(stack, r.Name)?.Value ?? 0, r.Style));
                else
                {
                    var vals = stack.Where(x => x.Name == r.Name).Select(x => Format(x.Value, r.Style)).ToList();
                    sb.Append(vals.Count == 0 ? Format(0, r.Style) : string.Join(r.Separator, vals));
                }
            }
        }
        return sb.ToString();
    }

    /// <summary>Generated text of a pseudo-element (counters resolved).</summary>
    internal static string ContentText(Element owner, ComputedStyle pcs, string which)
    {
        if (HasCounters(pcs) && _content.TryGetValue((owner, which), out var t))
            return t;
        var sb = new StringBuilder();
        foreach (var p in pcs.Content!.Parts)
        if (p is string s)
            sb.Append(s);
        else if (p is CounterRef r)
            sb.Append(Format(0, r.Style));
        return sb.ToString();
    }

    internal static string? Marker(Element li) => _marker.TryGetValue(li, out var t) ? t : null;

    /// <summary>The ::marker text of a list item (Chrome: symbols + space, ordinals + ". ", disclosure triangles).</summary>
    private static string MarkerText(ComputedStyle cs, int value, Element e)
    {
        var type = cs.ListStyleType;
        if (e._st?.Pseudo != null && e._st.Pseudo.TryGetValue("marker", out var mcs) && mcs.Content is { None: false } mc && mc.Parts.Count > 0)
            return string.Concat(mc.Parts.Select(p => p as string ?? (p is CounterRef r ? Format(value, r.Style) : "")));
        return type switch
        {
            "none" => "",
            "disc" => "• ",
            "circle" => "◦ ",
            "square" => "▪ ",
            "disclosure-closed" => "▸ ",
            "disclosure-open" => "▾ ",
            _ when type.StartsWith('"') || type.StartsWith('\'') => type.Trim('"', '\''),
            _ => Format(value, type) + ". ",
        };
    }

    internal static string Format(int v, string style)
    {
        switch (style)
        {
            case "none":
                return "";
            case "disc":
                return "•";
            case "circle":
                return "◦";
            case "square":
                return "▪";
            case "decimal-leading-zero":
                return v is >= 0 and < 10 ? "0" + v : v is < 0 and > -10 ? "-0" + (-v) : v.ToString();
            case "lower-alpha":
            case "lower-latin":
                return v > 0 ? Alpha(v, 'a') : v.ToString();
            case "upper-alpha":
            case "upper-latin":
                return v > 0 ? Alpha(v, 'A') : v.ToString();
            case "lower-roman":
                return v is > 0 and < 4000 ? Roman(v).ToLowerInvariant() : v.ToString();
            case "upper-roman":
                return v is > 0 and < 4000 ? Roman(v) : v.ToString();
            case "lower-greek":
                return v > 0 ? Greek(v) : v.ToString();
            default:
                return v.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    private static string Alpha(int v, char a)
    {
        var sb = new StringBuilder();
        while (v > 0)
        {
            v--;
            sb.Insert(0, (char)(a + v % 26));
            v /= 26;
        }
        return sb.ToString();
    }

    private static string Greek(int v)
    {
        const string g = "αβγδεζηθικλμνξοπρστυφχψω";
        var sb = new StringBuilder();
        while (v > 0)
        {
            v--;
            sb.Insert(0, g[v % g.Length]);
            v /= g.Length;
        }
        return sb.ToString();
    }

    private static string Roman(int v)
    {
        var map = new (int, string)[] { (1000, "M"), (900, "CM"), (500, "D"), (400, "CD"), (100, "C"), (90, "XC"), (50, "L"), (40, "XL"), (10, "X"), (9, "IX"), (5, "V"), (4, "IV"), (1, "I") };
        var sb = new StringBuilder();
        foreach (var (n, s) in map)
        while (v >= n)
        {
            sb.Append(s);
            v -= n;
        }
        return sb.ToString();
    }
}
