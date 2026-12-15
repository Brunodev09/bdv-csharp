using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using BdvEngine.Dom;
using BdvEngine.Dom.Css;
using BdvEngine.Dom.Layout;

namespace BdvEngine.Editor;

// ─────────────────────────────────────────────────────────────────────────────────────────────────────────────
//  The Elements view (web pages): DOM queries, selectors, box model, computed styles, matched rules, the
//  inspector's hit test, and the live edits (undoable, never written to the game's files).
//  UI: ElementsPanel.cs · HTTP: ElementsApi.cs.
// ─────────────────────────────────────────────────────────────────────────────────────────────────────────────

/// <summary>The element's boxes in page CSS px (= viewport logical px): the border box as drawn (getBoundingClientRect,
/// transforms applied) and the layout's margin / border / padding / content sizes (untransformed, as DevTools shows them);
/// <see cref="Sx"/> / <see cref="Sy"/> scale those onto the drawn box.</summary>
internal readonly record struct ElementBox(float X, float Y, float W, float H,
    float MT, float MR, float MB, float ML, float BT, float BR, float BB, float BL, float PT, float PR, float PB, float PL,
    float ContentW, float ContentH, bool Rendered, float Sx = 1, float Sy = 1);

/// <summary>A declaration of a matched rule (or of the inline style) as the Styles tab shows it.</summary>
internal sealed record RuleDecl(string Name, string Value, bool Important, bool Overridden);

/// <summary>A matched style rule (highest priority first), or the element's inline style.</summary>
internal sealed record RuleView(string Selector, bool UserAgent, bool Inline, List<RuleDecl> Decls);

/// <summary>
/// While the editor draws its UI (and between frames), <c>Gfx.WindowWidth</c> / <c>FramebufferWidth</c> are the editor
/// window's, but the page lives in the Viewport panel: a DOM query then would lay the page out (and resolve vw/vh, rebuild
/// the hit list) at the wrong size. This scope makes the DOM see the size it renders at — the Viewport's — and restores
/// the editor's after.
/// </summary>
internal readonly struct PageScope : IDisposable
{
    private readonly int _w, _h, _fw, _fh;
    private readonly bool _on;

    public PageScope(EditorShell s)
    {
        var vp = s.Viewport;
        var (lw, lh) = vp.LogicalSize;
        _w = Gfx.WindowWidth;
        _h = Gfx.WindowHeight;
        _fw = Gfx.FramebufferWidth;
        _fh = Gfx.FramebufferHeight;
        _on = s.Active && vp.FbW > 0 && vp.FbH > 0 && lw > 0 && lh > 0 && (lw != _w || lh != _h || vp.FbW != _fw || vp.FbH != _fh);
        if (!_on)
            return;
        Gfx.WindowWidth = lw;
        Gfx.WindowHeight = lh;
        Gfx.FramebufferWidth = vp.FbW;
        Gfx.FramebufferHeight = vp.FbH;
    }

    public void Dispose()
    {
        if (!_on)
            return;
        Gfx.WindowWidth = _w;
        Gfx.WindowHeight = _h;
        Gfx.FramebufferWidth = _fw;
        Gfx.FramebufferHeight = _fh;
    }
}

/// <summary>DOM queries for the Elements view. Everything here runs on the main thread, on the live page.</summary>
internal static class ElementsDom
{
    /// <summary>A web page runs (tsnet web game in <c>BdvEngine.Web.WebApp</c>).</summary>
    public static bool PageRunning => BdvEngine.Web.WebApp.IsRunning;

    /// <summary>The page's document, or null when no web page runs.</summary>
    public static Document? Doc
    {
        get
        {
            if (!PageRunning)
                return null;
            try
            {
                return DOM.document;
            }
            catch { return null; }
        }
    }

    // ── tree ─────────────────────────────────────────────────────────────────────────────────────────────

    public static bool IsBlank(string s)
    {
        foreach (var c in s)
        if (!char.IsWhiteSpace(c))
            return false;
        return true;
    }

    public static bool HasElementChild(Element e)
    {
        for (var n = e._first; n != null; n = n._next)
        if (n is Element)
            return true;
        return false;
    }

    /// <summary>Rows under an element in the tree: element children, plus non-blank text nodes when they sit among
    /// elements (a text-only element shows its text inline instead).</summary>
    public static IEnumerable<Node> TreeKids(Element e)
    {
        if (!HasElementChild(e))
            yield break;
        for (var n = e._first; n != null; n = n._next)
        {
            if (n is Element)
                yield return n;
            else if (n is Text t && !IsBlank(t._data))
                yield return n;
        }
    }

    public static int ElementChildCount(Element e)
    {
        int k = 0;
        for (var n = e._first; n != null; n = n._next)
        if (n is Element)
            k++;
        return k;
    }

    /// <summary>Whitespace collapsed, trimmed, cut at <paramref name="max"/> characters.</summary>
    public static string Preview(string s, int max)
    {
        var sb = new StringBuilder(Math.Min(s.Length, max + 8));
        bool space = false;
        foreach (var c in s)
        {
            if (char.IsWhiteSpace(c))
            {
                space = sb.Length > 0;
                continue;
            }
            if (space)
            {
                sb.Append(' ');
                space = false;
            }
            sb.Append(c);
            if (sb.Length > max)
            {
                sb.Length = max;
                sb.Append('…');
                break;
            }
        }
        return sb.ToString();
    }

    /// <summary>The text of a text-only element (no element children), previewed; null when it has element children or no text.</summary>
    public static string? OwnText(Element e, int max = 60)
    {
        if (HasElementChild(e) || e._first == null)
            return null;
        var sb = new StringBuilder();
        for (var n = e._first; n != null; n = n._next)
        if (n is Text t)
            sb.Append(t._data);
        var s = Preview(sb.ToString(), max);
        return s.Length > 0 ? s : null;
    }

    /// <summary>The text can be edited in place: no element children, not a script / style / replaced element.</summary>
    public static bool CanEditText(Element e)
        => !HasElementChild(e) && e.IsHtml && e._local is not ("script" or "style" or "html" or "head" or "img" or "input" or "canvas" or "br"
            or "hr" or "video" or "audio" or "iframe" or "select" or "textarea" or "svg" or "link" or "meta");

    /// <summary><c>tag#id.class.class</c>.</summary>
    public static string Label(Element e)
    {
        var sb = new StringBuilder(e._local);
        if (e._id.Length > 0)
            sb.Append('#').Append(e._id);
        foreach (var c in e._classes)
            sb.Append('.').Append(c);
        return sb.ToString();
    }

    /// <summary>The element's ancestors, root first, the element last.</summary>
    public static List<Element> PathOf(Element e)
    {
        var l = new List<Element>();
        for (Node? n = e; n is Element x; n = n._parent)
            l.Add(x);
        l.Reverse();
        return l;
    }

    public static bool Rendered(Element e) => e._connected && Dom.Layout.Geometry.RenderedBox(e) != null;

    // ── selectors ────────────────────────────────────────────────────────────────────────────────────────

    /// <summary><c>CSS.escape</c> for an identifier.</summary>
    public static string CssEscape(string s)
    {
        var sb = new StringBuilder(s.Length + 4);
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c == '\0')
            {
                sb.Append('�');
                continue;
            }
            if (c is >= '\x01' and <= '\x1f' or '\x7f' || (i == 0 && char.IsAsciiDigit(c)) || (i == 1 && char.IsAsciiDigit(c) && s[0] == '-'))
            {
                sb.Append('\\').Append(((int)c).ToString("x", CultureInfo.InvariantCulture)).Append(' ');
                continue;
            }
            if (i == 0 && c == '-' && s.Length == 1)
            {
                sb.Append("\\-");
                continue;
            }
            if (c >= 0x80 || c is '-' or '_' || char.IsAsciiLetterOrDigit(c))
            {
                sb.Append(c);
                continue;
            }
            sb.Append('\\').Append(c);
        }
        return sb.ToString();
    }

    private static bool IdUnique(Document doc, Element e, string id)
        => !doc._ids.TryGetValue(id, out var l) || l.All(x => ReferenceEquals(x, e));

    /// <summary>
    /// A CSS selector that finds <paramref name="el"/> again (like DevTools' "Copy selector", shortened): <c>#id</c> when
    /// unique, else a class unique in the page (<c>.hud-depth</c>), else the shortest unique tail (starting at a class or id)
    /// of a <c>tag.class:nth-child(n)</c> chain (child combinators) from the nearest element with a unique id, or from body.
    /// <paramref name="id"/> / <paramref name="classes"/> stand in for the element's own (the page's original values after an
    /// edit of id / class): then the full chain, unverified.
    /// </summary>
    public static string SelectorOf(Element el, string? id = null, string[]? classes = null)
    {
        var doc = el.OwnerDocOrSelf();
        var steps = Build(el, doc, id, classes, plain: false);
        if (id != null || classes != null)
        {
            // the page's own class, when the element still has it and it is unique
            foreach (var c in classes ?? Array.Empty<string>())
                if (c.Length > 0 && el.HasClass(c) && UniqueIs(doc, "." + CssEscape(c), el))
                    return "." + CssEscape(c);
            return string.Join(" > ", steps);
        }
        if (steps.Count > 1 || steps[0][0] != '#')
        {
            foreach (var c in el._classes)
            {
                if (c.Length == 0)
                    continue;
                var s = "." + CssEscape(c);
                if (UniqueIs(doc, s, el))
                    return s;
            }
            for (int k = 1; k < steps.Count && k <= 4; k++)
            {
                var head = steps[^k];
                if (head.IndexOf('.') < 0 && head[0] != '#')
                    continue;
                var s = string.Join(" > ", steps.Skip(steps.Count - k));
                if (UniqueIs(doc, s, el))
                    return s;
            }
        }
        var full = string.Join(" > ", steps);
        if (UniqueIs(doc, full, el))
            return full;
        return string.Join(" > ", Build(el, doc, null, null, plain: true));
    }

    private static bool UniqueIs(Document doc, string sel, Element el)
    {
        try
        {
            var l = doc.querySelectorAll(sel);
            return l.Count == 1 && ReferenceEquals(l[0], el);
        }
        catch { return false; }
    }

    private static List<string> Build(Element el, Document doc, string? idOverride, string[]? classOverride, bool plain)
    {
        var steps = new List<string>();
        for (Element? e = el; e != null; e = e._parent as Element)
        {
            bool self = ReferenceEquals(e, el);
            string id = self && idOverride != null ? idOverride : e._id;
            var classes = self && classOverride != null ? classOverride : e._classes;
            if (id.Length > 0 && IdUnique(doc, e, id))
            {
                steps.Add("#" + CssEscape(id));
                break;
            }
            string tag = e.IsHtml ? e._local : CssEscape(e._local);
            if (e._parent is not Element parent || e._local is "body" or "head" or "html")
            {
                steps.Add(tag);
                break;
            }
            steps.Add(Step(e, parent, tag, classes, plain));
        }
        steps.Reverse();
        return steps;
    }

    private static string Step(Element e, Element parent, string tag, string[] classes, bool plain)
    {
        int idx = 0, mine = 0;
        List<Element>? same = null;
        for (var n = parent._first; n != null; n = n._next)
        {
            if (n is not Element s)
                continue;
            idx++;
            if (ReferenceEquals(s, e))
                mine = idx;
            else if (s._local == e._local)
                (same ??= new()).Add(s);
        }
        if (plain)
            return same == null ? tag : $"{tag}:nth-child({mine})";
        if (same == null)
            return tag;
        // classes that tell it apart from its same-tag siblings
        var keep = new List<string>();
        var rest = same;
        foreach (var c in classes)
        {
            if (c.Length == 0 || !rest.Any(o => !o.HasClass(c)))
                continue;
            keep.Add(c);
            rest = rest.Where(o => o.HasClass(c)).ToList();
            if (rest.Count == 0)
                break;
        }
        if (rest.Count == 0 && keep.Count > 0)
            return tag + string.Concat(keep.Select(c => "." + CssEscape(c)));
        var first = classes.FirstOrDefault(c => c.Length > 0);
        return tag + (first != null ? "." + CssEscape(first) : "") + $":nth-child({mine})";
    }

    /// <summary>The first element matching <paramref name="selector"/>; throws <see cref="ArgumentException"/> for a bad selector.</summary>
    public static Element? Query(Document doc, string selector)
    {
        try
        {
            return doc.querySelector(selector);
        }
        catch (Exception e) when (e is not ArgumentException) { throw new ArgumentException($"bad selector '{selector}': {e.Message}"); }
    }

    // ── box model ────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>Border box (getBoundingClientRect) and margin / border / padding widths (scaled by the element's transform).</summary>
    public static ElementBox? BoxOf(Element e)
    {
        if (!e._connected)
            return null;
        var r = e.getBoundingClientRect();   // flushes style + layout
        float x = (float)r.x, y = (float)r.y, w = (float)r.width, h = (float)r.height;
        var b = Dom.Layout.Geometry.RenderedBox(e);
        if (b == null)
            return new ElementBox(x, y, w, h, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, w, h, w > 0 || h > 0);
        bool inline = b.Kind == BoxKind.Inline;
        float sx = !inline && b.W > 0 ? w / b.W : 1, sy = !inline && b.H > 0 ? h / b.H : 1;
        if (!float.IsFinite(sx) || sx <= 0)
            sx = 1;
        if (!float.IsFinite(sy) || sy <= 0)
            sy = 1;
        float cw = inline ? MathF.Max(0, w - (b.BorderL + b.BorderR + b.PadL + b.PadR)) : b.ContentW;
        float ch = inline ? MathF.Max(0, h - (b.BorderT + b.BorderB + b.PadT + b.PadB)) : b.ContentH;
        return new ElementBox(x, y, w, h,
            b.MarginTop, b.MarginRight, b.MarginBottom, b.MarginLeft,
            b.BorderT, b.BorderR, b.BorderB, b.BorderL,
            b.PadT, b.PadR, b.PadB, b.PadL, cw, ch, true, sx, sy);
    }

    // ── computed style ───────────────────────────────────────────────────────────────────────────────────

    /// <summary>The computed style, sorted by name (custom properties last). <paramref name="all"/> false hides what no
    /// rule sets (DevTools' "Show all" off): kept are properties declared on the element (rules incl. the UA sheet, inline)
    /// and inherited properties declared on an ancestor.</summary>
    public static List<(string Name, string Value)> Computed(Element e, bool all, ICollection<string>? only = null)
    {
        var list = new List<(string, string)>(only?.Count ?? (int)P.COUNT);
        var cs = DOM.getComputedStyle(e);
        HashSet<string>? declared = all || only != null ? null : DeclaredNames(e);
        for (int i = 0; i < (int)P.COUNT; i++)
        {
            var name = Props.NameOf((P)i);
            if (only != null && !only.Contains(name))
                continue;
            if (declared != null && !declared.Contains(name))
                continue;
            string v;
            try
            {
                v = cs.getPropertyValue(name);
            }
            catch (Exception ex) { v = $"(error: {ex.Message})"; }
            if (declared != null && v.Length == 0)
                continue;   // (getComputedStyle does not serialise it yet)
            list.Add((name, v));
        }
        list.Sort((a, b) => string.CompareOrdinal(a.Item1, b.Item1));
        // custom properties (inherited ones included), and shorthands asked for by name
        var style = StyleEngine.Of(e);
        if (only != null)
        {
            foreach (var n in only)
            {
                if (list.Any(x => x.Item1 == n))
                    continue;
                try
                {
                    list.Add((n, cs.getPropertyValue(n)));
                }
                catch { }
            }
        }
        else if (style?.Custom != null)
        {
            var custom = style.Custom.All().Select(kv => (kv.Key, kv.Value.Trim())).ToList();
            custom.Sort((a, b) => string.CompareOrdinal(a.Item1, b.Item1));
            list.AddRange(custom);
        }
        return list;
    }

    /// <summary>Longhand names declared on the element (matched rules incl. UA, inline) + inherited ones declared on ancestors.</summary>
    public static HashSet<string> DeclaredNames(Element e)
    {
        StyleEngine.Of(e);
        var set = new HashSet<string>(StringComparer.Ordinal);
        AddDeclared(e, set, inheritedOnly: false);
        for (var p = e._parent as Element; p != null; p = p._parent as Element)
            AddDeclared(p, set, inheritedOnly: true);
        return set;
    }

    private static void AddDeclared(Element e, HashSet<string> set, bool inheritedOnly)
    {
        void Add(Declaration d)
        {
            if (d.IsCustom)
                return;
            P id = (int)d.Id >= 0 ? d.Id : Props.TryGet(d.Name, out var x) ? x : (P)(-1);
            if ((int)id < 0 || (int)id >= (int)P.COUNT)
                return;
            if (inheritedOnly && !Props.Def(id).Inherited)
                return;
            set.Add(Props.NameOf(id));
        }
        if (e._st?.Matched is { } m)
        foreach (var mr in m)
        foreach (var d in mr.Rule.Decls)
            Add(d);
        if ((e as HTMLElement)?._style?.Decls is { } inl)
        foreach (var d in inl)
            Add(d);
    }

    /// <summary>The rules that set the element's style, highest priority first, with their declarations; those another
    /// declaration wins over are marked <see cref="RuleDecl.Overridden"/>. The inline style comes first when it has entries.</summary>
    public static List<RuleView> MatchedRules(Element e)
    {
        StyleEngine.Of(e);
        var matched = e._st?.Matched ?? new List<MatchedRule>();
        var inline = (e as HTMLElement)?._style?.Decls;
        // the winning declaration per longhand: (origin/importance rank, position in cascade order)
        //   UA normal 0 · author normal 1 · inline normal 2 · author !important 3 · inline !important 4 · UA !important 5
        var win = new Dictionary<string, (int Rank, int Pos, Declaration D)>(StringComparer.Ordinal);
        void Consider(Declaration d, bool ua, bool isInline, int pos)
        {
            int rank = d.Important ? (ua ? 5 : isInline ? 4 : 3) : (ua ? 0 : isInline ? 2 : 1);
            if (!win.TryGetValue(d.Name, out var w) || rank > w.Rank || (rank == w.Rank && pos >= w.Pos))
                win[d.Name] = (rank, pos, d);
        }
        for (int i = 0; i < matched.Count; i++)
        {
            bool ua = IsUa(matched[i]);
            foreach (var d in matched[i].Rule.Decls)
                Consider(d, ua, false, i);
        }
        if (inline != null)
        foreach (var d in inline)
            Consider(d, false, true, matched.Count);

        var res = new List<RuleView>();
        if (e is HTMLElement h && h._style is { length: > 0 } st)
        {
            var decls = new List<RuleDecl>();
            for (int i = 0; i < st.length; i++)
            {
                var n = st.item(i);
                bool over = inline != null && !inline.Any(d => (d.Name == n || Covers(n, d.Name)) && win.TryGetValue(d.Name, out var w) && ReferenceEquals(w.D, d));
                decls.Add(new RuleDecl(n, st.getPropertyValue(n), st.getPropertyPriority(n) == "important", over));
            }
            res.Add(new RuleView("element.style", false, true, decls));
        }
        for (int i = matched.Count - 1; i >= 0; i--)
        {
            var mr = matched[i];
            var decls = mr.Rule.Decls.Select(d => new RuleDecl(d.FromShorthand ?? d.Name, d.Value, d.Important,
                !(win.TryGetValue(d.Name, out var w) && ReferenceEquals(w.D, d)))).ToList();
            // a shorthand with var() is one declaration per longhand: show it once
            decls = decls.DistinctBy(d => (d.Name, d.Value)).ToList();
            res.Add(new RuleView(mr.Rule.SelectorText, IsUa(mr), false, decls));
        }
        return res;
    }

    private static bool IsUa(MatchedRule mr) => mr.Rule.Sheet?.Origin == Origin.UserAgent || mr.Order < (1L << 40);

    private static bool Covers(string shorthand, string longhand)
        => Props.Shorthands.TryGetValue(shorthand, out var l) && Props.TryGet(longhand, out var id) && l.Contains(id);

    /// <summary>Longhands a shorthand covers (just the name for a longhand / custom property).</summary>
    public static IEnumerable<string> Longhands(string name)
        => !name.StartsWith("--") && Props.Shorthands.TryGetValue(name, out var l) ? l.Select(Props.NameOf) : new[] { name };

    /// <summary>The inline style's entries as written (shorthands kept).</summary>
    public static List<(string Name, string Value, bool Important)> InlineEntries(Element e)
    {
        var l = new List<(string, string, bool)>();
        if (e is not HTMLElement { _style: { } st })
            return l;
        for (int i = 0; i < st.length; i++)
        {
            var n = st.item(i);
            l.Add((n, st.getPropertyValue(n), st.getPropertyPriority(n) == "important"));
        }
        return l;
    }

    /// <summary>CSS name for a property the user typed ("backgroundColor", "Background-Color" → "background-color"), or null
    /// when unknown.</summary>
    public static string? PropertyName(string raw)
    {
        raw = raw.Trim();
        if (raw.Length == 0)
            return null;
        if (raw.StartsWith("--"))
            return raw;
        string n = raw.Contains('-') ? raw : Props.FromCamel(raw);
        n = Props.Canonical(n);
        return n.Length > 0 && Props.IsKnown(n) ? n : null;
    }

    public static bool ValidValue(string name, string value) => name.StartsWith("--") || CSSStyleDeclaration.Valid(name, value);

    // ── the inspector's hit test ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// The element under a page point for the inspector: like <c>elementFromPoint</c> but, as in DevTools, it also finds
    /// elements with <c>pointer-events: none</c> (a game's HUD layer usually has it). Walks the layout tree in an
    /// approximation of the paint order (stacking contexts by z-index, positioned after in-flow, tree order), topmost
    /// first; overflow clips are honoured, visibility:hidden and opacity:0 boxes skipped. Boxes that paint something there
    /// (text, a background, a border, a shadow, an image / canvas) win over empty full-screen layers above them; when no
    /// such box is hit, the topmost box is returned.
    /// </summary>
    public static Element? InspectHit(Document doc, float x, float y)
    {
        LayoutEngine.Flush(doc);
        var root = doc.documentElement?._box;
        if (root == null)
            return null;
        var order = new List<LayoutBox>(256);
        Collect(root, order, 0);
        Element? firstEmpty = null;
        for (int i = order.Count - 1; i >= 0; i--)
        {
            var b = order[i];
            if (!b.Rendered || (b.Style != null && b.Style.Visibility != Visibility.Visible))
                continue;
            var el = ElementOf(b);
            if (el == null || !el._connected)
                continue;
            if (!Hits(b, x, y) || Clipped(b, x, y) || Transparent(b))
                continue;
            if (Paints(b))
                return el;
            firstEmpty ??= el;
        }
        return firstEmpty ?? doc.documentElement;
    }

    /// <summary>Every box under a page point, topmost first (the inspector's view; pointer-events ignored): the element,
    /// whether the box paints something, and why a box was passed over (clipped, transparent).</summary>
    public static List<(Element El, bool Paints, string? Skipped)> HitsAt(Document doc, float x, float y, int limit = 40)
    {
        var res = new List<(Element, bool, string?)>();
        LayoutEngine.Flush(doc);
        var root = doc.documentElement?._box;
        if (root == null)
            return res;
        var order = new List<LayoutBox>(256);
        Collect(root, order, 0);
        for (int i = order.Count - 1; i >= 0 && res.Count < limit; i--)
        {
            var b = order[i];
            if (!b.Rendered)
                continue;
            var el = ElementOf(b);
            if (el == null || !el._connected || !Hits(b, x, y))
                continue;
            string? why = b.Style != null && b.Style.Visibility != Visibility.Visible ? "hidden" : Clipped(b, x, y) ? "clipped" : Transparent(b) ? "opacity 0" : null;
            res.Add((el, Paints(b), why));
        }
        return res;
    }

    /// <summary>The box or an ancestor has opacity 0: nothing of it shows.</summary>
    private static bool Transparent(LayoutBox b)
    {
        for (var p = b; p != null; p = p.Parent)
        if (p.Style != null && p.Style.Opacity <= 0.001f)
            return true;
        return false;
    }

    /// <summary>The box paints something of its own: text, a background, a visible border, a shadow, replaced content
    /// (img, canvas, svg, input), generated content.</summary>
    private static bool Paints(LayoutBox b)
    {
        var s = b.Style;
        if (s == null)
            return b.Children.Any(c => c.TextNode != null && !IsBlank(c.TextNode._data));
        if (b.Kind == BoxKind.Replaced || b.Pseudo != null)
            return true;
        if (!s.BackgroundColor.IsTransparent || s.BoxShadow.Length > 0 || s.BorderImage != null || s.BackdropFilter.Length > 0)
            return true;
        foreach (var l in s.Background)
        if (l.Image != null)
            return true;
        if ((b.BorderT > 0 && s.BorderTopStyle > BorderStyle.Hidden && !s.BorderTopColor.IsTransparent)
            || (b.BorderB > 0 && s.BorderBottomStyle > BorderStyle.Hidden && !s.BorderBottomColor.IsTransparent)
            || (b.BorderL > 0 && s.BorderLeftStyle > BorderStyle.Hidden && !s.BorderLeftColor.IsTransparent)
            || (b.BorderR > 0 && s.BorderRightStyle > BorderStyle.Hidden && !s.BorderRightColor.IsTransparent))
            return true;
        foreach (var c in b.Children)
            if (c.TextNode != null && !IsBlank(c.TextNode._data))
                return true;
        if (b.Element is SVGElement)
            return true;
        return false;
    }

    private static Element? ElementOf(LayoutBox b)
    {
        for (var p = b; p != null; p = p.Parent)
        if (p.Element != null)
            return p.Element;
        return null;
    }

    private static void Collect(LayoutBox sc, List<LayoutBox> order, int depth)
    {
        order.Add(sc);
        if (depth > 200)
            return;
        List<(int Z, LayoutBox B)>? neg = null, pos = null;
        List<LayoutBox>? auto = null;
        void Scan(LayoutBox parent)
        {
            bool flexOrGrid = parent.Kind is BoxKind.Flex or BoxKind.Grid;
            foreach (var c in parent.Children)
            {
                if (c.TextNode != null)
                    continue;
                if (c.Style == null || (c.Anonymous && c.Element == null && c.Pseudo == null))
                {
                    order.Add(c);
                    Scan(c);
                    continue;
                }   // anonymous box: its kids are the parent's
                var s = c.Style;
                bool stacking = c.Element != null && c.Pseudo == null && s.StackingContext(flexOrGrid);
                if (stacking || s.IsPositioned)
                {
                    int z = stacking ? s.ZIndex ?? 0 : 0;
                    if (z < 0)
                        (neg ??= new()).Add((z, c));
                    else if (z > 0)
                        (pos ??= new()).Add((z, c));
                    else
                        (auto ??= new()).Add(c);
                    continue;
                }
                order.Add(c);
                Scan(c);
            }
        }
        int flowStart = order.Count;
        Scan(sc);
        if (neg != null)
        {
            // negative layers paint before the in-flow content: move that content after them
            var flow = order.GetRange(flowStart, order.Count - flowStart);
            order.RemoveRange(flowStart, order.Count - flowStart);
            foreach (var (_, b) in neg.OrderBy(t => t.Z))
                Collect(b, order, depth + 1);
            order.AddRange(flow);
        }
        if (auto != null)
        foreach (var b in auto)
            Collect(b, order, depth + 1);
        if (pos != null)
        foreach (var (_, b) in pos.OrderBy(t => t.Z))
            Collect(b, order, depth + 1);
    }

    private static bool Hits(LayoutBox b, float x, float y)
    {
        var inv = Dom.Layout.Geometry.ToViewport(b).Invert();
        var (lx, ly) = inv.Map(x, y);
        if (b.Kind == BoxKind.Inline)
        {
            if (b.Fragments == null)
                return false;
            foreach (var f in b.Fragments)
            if (lx >= f.X && ly >= f.Y && lx < f.X + f.W && ly < f.Y + f.H)
                return true;
            return false;
        }
        return b.W > 0 && b.H > 0 && lx >= 0 && ly >= 0 && lx < b.W && ly < b.H;
    }

    private static bool Clipped(LayoutBox b, float x, float y)
    {
        bool fixedPos = b.Style?.Position == Position.Fixed;
        for (var p = b.Parent; p != null; p = p.Parent)
        {
            if (p.Element is { _local: "html" or "body" })
                break;
            var s = p.Style;
            if (s == null || fixedPos && !s.HasTransform)
                continue;
            if (!s.ClipsX && !s.ClipsY)
                continue;
            var (lx, ly) = Dom.Layout.Geometry.ToViewport(p).Invert().Map(x, y);
            if (s.ClipsX && (lx < p.BorderL || lx >= p.W - p.BorderR))
                return true;
            if (s.ClipsY && (ly < p.BorderT || ly >= p.H - p.BorderB))
                return true;
        }
        return false;
    }

    // ── search ───────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>Elements matching a search, in document order: a CSS selector (when the text parses as one), and
    /// tag / id / class / attribute value / own text containing the text (case-insensitive).</summary>
    public static List<Element> Search(Document doc, string q, int limit = 5000)
    {
        q = q.Trim();
        var res = new List<Element>();
        if (q.Length == 0)
            return res;
        HashSet<Element>? bySel = null;
        try
        {
            var l = doc.querySelectorAll(q);
            if (l.Count > 0)
                bySel = new HashSet<Element>(l, ReferenceEqualityComparer.Instance);
        }
        catch { }
        string t = q.TrimStart('#', '.');
        foreach (var n in DOM.Walk(doc))
        {
            if (n is not Element e)
                continue;
            if ((bySel != null && bySel.Contains(e)) || TextMatch(e, t))
            {
                res.Add(e);
                if (res.Count >= limit)
                    break;
            }
        }
        return res;
    }

    private static bool TextMatch(Element e, string t)
    {
        if (t.Length == 0)
            return false;
        var cmp = StringComparison.OrdinalIgnoreCase;
        if (e._local.Equals(t, cmp) || e._id.Contains(t, cmp))
            return true;
        foreach (var c in e._classes)
        if (c.Contains(t, cmp))
            return true;
        foreach (var (n, v) in e._attrs)
        if (n is not ("id" or "class" or "style") && v.Contains(t, cmp))
            return true;
        for (var c = e._first; c != null; c = c._next)
        if (c is Text tx && tx._data.Contains(t, cmp))
            return true;
        return false;
    }

    // ── colours ──────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>An <c>rgb()</c> / <c>rgba()</c> / <c>#hex</c> colour at the start of a value, for a swatch.</summary>
    public static System.Numerics.Vector4? ColorOf(string v)
    {
        v = v.Trim();
        try
        {
            if (v.StartsWith("rgb", StringComparison.OrdinalIgnoreCase))
            {
                int a = v.IndexOf('('), b = v.IndexOf(')');
                if (a < 0 || b < a)
                    return null;
                var parts = v[(a + 1)..b].Split(new[] { ',', ' ', '/' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 3)
                    return null;
                float P(string s, float scale) => s.EndsWith('%') ? float.Parse(s[..^1], CultureInfo.InvariantCulture) / 100f : float.Parse(s, CultureInfo.InvariantCulture) / scale;
                return new(P(parts[0], 255), P(parts[1], 255), P(parts[2], 255), parts.Length > 3 ? P(parts[3], 1) : 1);
            }
            if (v.StartsWith('#') && v.Length is 4 or 7 or 9)
            {
                string hex = v.Length == 4 ? string.Concat(v[1..].Select(c => $"{c}{c}")) : v[1..];
                uint u = uint.Parse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                if (hex.Length == 6)
                    u = (u << 8) | 0xff;
                return new(((u >> 24) & 255) / 255f, ((u >> 16) & 255) / 255f, ((u >> 8) & 255) / 255f, (u & 255) / 255f);
            }
        }
        catch { }
        return null;
    }
}

// ─────────────────────────────────────────────────────────────────────────────────────────────────────────────
//  live edits
// ─────────────────────────────────────────────────────────────────────────────────────────────────────────────

/// <summary>A property switched off in the Styles tab (kept so it can be switched back on).</summary>
internal sealed record DisabledProp(string Name, string Value, bool Important);

/// <summary>One undoable Elements edit.</summary>
internal sealed class ElementsCommand(string label, Action redo, Action undo) : IEditorCommand
{
    public string Label { get; } = label;
    public void Do() => redo();
    public void Undo() => undo();
}

/// <summary>
/// The live edits of one editor shell. Each goes through the editor's undo stack. What the user touched on an element
/// (attributes, inline style properties, its text) is remembered with the page's value from before the first edit of
/// it: Reset puts those back, Copy as CSS / TS emits only them, and the game's own later changes to other attributes /
/// properties are never mistaken for edits. Nothing is written to files.
/// </summary>
internal sealed class ElementsEdits
{
    /// <summary>What was touched on one element, with the page's original values.</summary>
    private sealed class Track
    {
        public readonly Dictionary<string, string?> Attrs = new();                                      // name → original (null: absent)
        public readonly Dictionary<string, List<(string N, string V, bool Imp)>> Style = new();         // property → original values
        public string? Text;                                                                            // original text (when touched)
        public readonly List<DisabledProp> Disabled = new();
    }

    private readonly EditorShell _s;
    private readonly ConditionalWeakTable<Element, Track> _tracks = new();
    private readonly List<WeakReference<Element>> _edited = new();
    /// <summary>Bumped on every edit, undo and redo (the panel refreshes its caches).</summary>
    public int Version;

    public ElementsEdits(EditorShell s)
    {
        _s = s;
    }

    /// <summary>The element was edited in this view at some point (it has originals to reset to).</summary>
    public bool Tracked(Element e) => _tracks.TryGetValue(e, out _);
    public IReadOnlyList<DisabledProp> DisabledOf(Element e) => _tracks.TryGetValue(e, out var t) ? t.Disabled : Array.Empty<DisabledProp>();

    /// <summary>Something the user touched differs from the page's original value (or a property is switched off).</summary>
    public bool IsEdited(Element e)
    {
        if (!_tracks.TryGetValue(e, out var t))
            return false;
        if (t.Disabled.Count > 0)
            return true;
        foreach (var (n, v) in t.Attrs)
        if (AttrValue(e, n) != v)
            return true;
        if (e is HTMLElement h)
        foreach (var (n, v) in t.Style)
        if (!Saved(h, n).SequenceEqual(v))
            return true;
        return t.Text != null && (e.textContent ?? "") != t.Text;
    }

    public IEnumerable<Element> Edited()
    {
        _edited.RemoveAll(w => !w.TryGetTarget(out _));
        foreach (var w in _edited)
        if (w.TryGetTarget(out var e) && IsEdited(e))
            yield return e;
    }

    private Track TrackOf(Element e)
    {
        if (_tracks.TryGetValue(e, out var t))
            return t;
        t = new Track();
        _tracks.Add(e, t);
        _edited.Add(new WeakReference<Element>(e));
        return t;
    }

    private void TouchAttr(Element e, string name) => TrackOf(e).Attrs.TryAdd(name, AttrValue(e, name));
    private void TouchStyle(HTMLElement h, string name) => TrackOf(h).Style.TryAdd(name, Saved(h, name));
    private void TouchText(Element e)
    {
        var t = TrackOf(e);
        t.Text ??= e.textContent ?? "";
    }

    private void Push(string label, Action redo, Action undo)
        => _s.Undo.Push(new ElementsCommand(label, () => { redo(); Version++; }, () => { undo(); Version++; }));

    private List<DisabledProp> Disabled(Element e) => TrackOf(e).Disabled;

    // ── style ──

    private static HTMLElement Html(Element e) => e as HTMLElement ?? throw new ArgumentException($"{ElementsDom.Label(e)} has no inline style");

    /// <summary>A property's inline values: the property itself and the longhands it covers.</summary>
    private static List<(string N, string V, bool Imp)> Saved(HTMLElement h, string name)
        => ElementsDom.Longhands(name).Append(name).Distinct().Select(n => (n, h.style.getPropertyValue(n), h.style.getPropertyPriority(n) == "important")).ToList();

    private static void Restore(HTMLElement h, string name, List<(string N, string V, bool Imp)> saved)
    {
        h.style.removeProperty(name);
        // the property as written (a shorthand) if it was there, else its longhands
        var whole = saved.FirstOrDefault(x => x.N == name);
        if (whole.V is { Length: > 0 })
        {
            h.style.setProperty(name, whole.V, whole.Imp ? "important" : null);
            return;
        }
        foreach (var (n, v, imp) in saved)
        if (n != name && v.Length > 0)
            h.style.setProperty(n, v, imp ? "important" : null);
    }

    private static string ValueOf(List<(string N, string V, bool Imp)> saved, string name)
    {
        var whole = saved.FirstOrDefault(x => x.N == name);
        if (whole.V is { Length: > 0 })
            return whole.V + (whole.Imp ? " !important" : "");
        return string.Join(" ", saved.Where(x => x.N != name && x.V.Length > 0).Select(x => x.V));
    }

    private static void SetProp(HTMLElement h, string name, string value, bool important)
    {
        if (value.Length == 0)
            h.style.removeProperty(name);
        else
            h.style.setProperty(name, value, important ? "important" : null);
    }

    /// <summary>Split "red !important" into ("red", true).</summary>
    public static (string Value, bool Important) SplitImportant(string v)
    {
        v = v.Trim().TrimEnd(';').Trim();
        int i = v.LastIndexOf('!');
        if (i >= 0 && v[(i + 1)..].Trim().Equals("important", StringComparison.OrdinalIgnoreCase))
            return (v[..i].Trim(), true);
        return (v, false);
    }

    /// <summary>Set (empty value: remove) an inline style property. Returns false (nothing changed) for an unknown property
    /// or a value the property does not accept; <paramref name="error"/> says why.</summary>
    public bool SetStyle(Element e, string rawName, string rawValue, bool? important, out string? error)
    {
        error = null;
        var h = Html(e);
        var name = ElementsDom.PropertyName(rawName);
        if (name == null)
        {
            error = $"unknown CSS property '{rawName.Trim()}'";
            return false;
        }
        var (value, imp) = SplitImportant(rawValue);
        if (important is bool ib)
            imp = ib;
        if (value.Length > 0 && !ElementsDom.ValidValue(name, value))
        {
            error = $"invalid value for {name}: '{value}'";
            return false;
        }
        // setting a switched-off property: it is on again
        var dis = DisabledOf(e).FirstOrDefault(d => d.Name == name);
        string old = h.style.getPropertyValue(name);
        bool oldImp = h.style.getPropertyPriority(name) == "important";
        if (dis == null && old == value && (value.Length == 0 || oldImp == imp))
            return true;
        TouchStyle(h, name);
        var saved = Saved(h, name);
        Push(value.Length == 0 ? $"Remove style {name}" : $"Style {name}: {value}",
            () => { SetProp(h, name, value, imp); if (dis != null) Disabled(e).Remove(dis); },
            () => { Restore(h, name, saved); if (dis != null && !Disabled(e).Contains(dis)) Disabled(e).Add(dis); });
        return true;
    }

    /// <summary>Remove a property (an active one, or a switched-off one).</summary>
    public bool RemoveStyle(Element e, string rawName, out string? error)
    {
        var name = ElementsDom.PropertyName(rawName) ?? rawName.Trim();
        var dis = DisabledOf(e).FirstOrDefault(d => d.Name == name);
        if (dis != null && Html(e).style.getPropertyValue(name).Length == 0)
        {
            error = null;
            int at = Disabled(e).IndexOf(dis);
            Push($"Remove style {name}", () => Disabled(e).Remove(dis), () => { var l = Disabled(e); if (!l.Contains(dis)) l.Insert(Math.Min(at, l.Count), dis); });
            return true;
        }
        return SetStyle(e, name, "", null, out error);
    }

    /// <summary>Switch an inline property off (removed from the style, kept in the list) or back on.</summary>
    public bool ToggleStyle(Element e, string rawName, bool enable, out string? error)
    {
        error = null;
        var h = Html(e);
        var name = ElementsDom.PropertyName(rawName) ?? rawName.Trim();
        if (enable)
        {
            var dis = DisabledOf(e).FirstOrDefault(d => d.Name == name);
            if (dis == null)
            {
                error = $"{name} is not switched off";
                return h.style.getPropertyValue(name).Length > 0;
            }
            TouchStyle(h, name);
            var saved = Saved(h, name);
            int at = Disabled(e).IndexOf(dis);
            Push($"Enable style {name}",
                () => { SetProp(h, name, dis.Value, dis.Important); Disabled(e).Remove(dis); },
                () => { Restore(h, name, saved); var l = Disabled(e); if (!l.Contains(dis)) l.Insert(Math.Min(at, l.Count), dis); });
            return true;
        }
        string v = h.style.getPropertyValue(name);
        if (v.Length == 0)
        {
            error = DisabledOf(e).Any(d => d.Name == name) ? null : $"{name} is not set inline";
            return error == null;
        }
        TouchStyle(h, name);
        var off = new DisabledProp(name, v, h.style.getPropertyPriority(name) == "important");
        var before = Saved(h, name);
        Push($"Disable style {name}",
            () => { h.style.removeProperty(name); Disabled(e).RemoveAll(d => d.Name == name); Disabled(e).Add(off); },
            () => { Restore(h, name, before); Disabled(e).Remove(off); });
        return true;
    }

    /// <summary>Several "name: value" declarations ("color: red; margin: 0") as one undo step. Returns how many applied.</summary>
    public int AddDeclarations(Element e, string text, out string? error)
    {
        error = null;
        var h = Html(e);
        var decls = new List<(string Name, string Value, bool Imp)>();
        foreach (var part in text.Split(';'))
        {
            int c = part.IndexOf(':');
            if (c <= 0)
            {
                if (part.Trim().Length > 0)
                    error = $"'{part.Trim()}' is not 'name: value'";
                continue;
            }
            var name = ElementsDom.PropertyName(part[..c]);
            if (name == null)
            {
                error = $"unknown CSS property '{part[..c].Trim()}'";
                continue;
            }
            var (v, imp) = SplitImportant(part[(c + 1)..]);
            if (v.Length == 0)
                continue;
            if (!ElementsDom.ValidValue(name, v))
            {
                error = $"invalid value for {name}: '{v}'";
                continue;
            }
            decls.Add((name, v, imp));
        }
        if (decls.Count == 0)
            return 0;
        if (decls.Count == 1)
            return SetStyle(e, decls[0].Name, decls[0].Value, decls[0].Imp, out _) ? 1 : 0;
        foreach (var d in decls)
            TouchStyle(h, d.Name);
        var saved = decls.Select(d => (d.Name, Saved(h, d.Name))).ToList();
        Push($"Style {string.Join(", ", decls.Select(d => d.Name))}",
            () => { foreach (var (n, v, imp) in decls) SetProp(h, n, v, imp); },
            () => { for (int i = saved.Count - 1; i >= 0; i--) Restore(h, saved[i].Name, saved[i].Item2); });
        return decls.Count;
    }

    // ── attributes ──

    public static bool ValidAttrName(string n)
        => n.Length > 0 && n.All(c => !char.IsWhiteSpace(c) && c is not ('"' or '\'' or '>' or '/' or '=' or '<' or '\0'));

    /// <summary>The attribute's current value (the style attribute: the live inline style), null when absent.</summary>
    public static string? AttrValue(Element e, string name)
    {
        if (name == "style" && e is HTMLElement h)
            return h.hasAttribute("style") || (h._style?.length ?? 0) > 0 ? h.style.cssText : null;
        return e.getAttribute(name);
    }

    private static void ApplyAttr(Element e, string name, string? v)
    {
        if (v == null)
            e.removeAttribute(name);
        else
            e.setAttribute(name, v);
    }

    /// <summary>Set an attribute (<paramref name="value"/> null: remove it).</summary>
    public bool SetAttr(Element e, string rawName, string? value, out string? error)
    {
        error = null;
        var name = e.IsHtml ? rawName.Trim().ToLowerInvariant() : rawName.Trim();
        if (!ValidAttrName(name))
        {
            error = $"invalid attribute name '{rawName}'";
            return false;
        }
        var old = AttrValue(e, name);
        if (old == value)
            return true;
        TouchAttr(e, name);
        Push(value == null ? $"Remove attribute {name}" : $"Attribute {name}=\"{ElementsDom.Preview(value, 30)}\"", () => ApplyAttr(e, name, value), () => ApplyAttr(e, name, old));
        return true;
    }

    /// <summary>Rename an attribute (one undo step).</summary>
    public bool RenameAttr(Element e, string from, string to, out string? error)
    {
        error = null;
        to = e.IsHtml ? to.Trim().ToLowerInvariant() : to.Trim();
        if (!ValidAttrName(to))
        {
            error = $"invalid attribute name '{to}'";
            return false;
        }
        if (from == to)
            return true;
        var v = AttrValue(e, from);
        if (v == null)
        {
            error = $"no attribute '{from}'";
            return false;
        }
        var oldTo = AttrValue(e, to);
        TouchAttr(e, from);
        TouchAttr(e, to);
        Push($"Rename attribute {from} → {to}",
            () => { e.removeAttribute(from); e.setAttribute(to, v); },
            () => { ApplyAttr(e, to, oldTo); e.setAttribute(from, v); });
        return true;
    }

    // ── text ──

    /// <summary>Set the text of a text-only element, keeping its text node when it has exactly one (the game may hold it).</summary>
    internal static void SetText(Element e, string v)
    {
        if (e._first is Text t && t._next == null)
        {
            t.data = v;
            return;
        }
        e.textContent = v;
    }

    public bool SetTextContent(Element e, string value, out string? error)
    {
        error = null;
        if (!ElementsDom.CanEditText(e))
        {
            error = $"{ElementsDom.Label(e)} is not a text-only element";
            return false;
        }
        var old = e.textContent ?? "";
        if (old == value)
            return true;
        TouchText(e);
        Push($"Text \"{ElementsDom.Preview(value, 30)}\"", () => SetText(e, value), () => SetText(e, old));
        return true;
    }

    // ── reset ──

    /// <summary>Put back the page's values of everything edited on the element (one undo step). False when it was never edited.</summary>
    public bool Reset(Element e)
    {
        if (!_tracks.TryGetValue(e, out var t))
            return false;
        if (!IsEdited(e))
            return true;
        var h = e as HTMLElement;
        var attrs = t.Attrs.ToList();
        var curAttrs = attrs.Select(a => (a.Key, AttrValue(e, a.Key))).ToList();
        var style = t.Style.ToList();
        var curStyle = h == null ? new() : style.Select(s => (s.Key, Saved(h, s.Key))).ToList();
        var text = t.Text;
        var curText = text != null ? e.textContent ?? "" : null;
        var dis = t.Disabled.ToList();
        Push($"Reset {ElementsDom.Label(e)}",
            () =>
            {
                foreach (var (n, v) in attrs)
                if (AttrValue(e, n) != v)
                    ApplyAttr(e, n, v);
                if (h != null)
                foreach (var (n, v) in style)
                    Restore(h, n, v);
                if (text != null && ElementsDom.CanEditText(e))
                    SetText(e, text);
                t.Disabled.Clear();
            },
            () =>
            {
                foreach (var (n, v) in curAttrs)
                if (AttrValue(e, n) != v)
                    ApplyAttr(e, n, v);
                if (h != null)
                foreach (var (n, v) in curStyle)
                    Restore(h, n, v);
                if (curText != null && ElementsDom.CanEditText(e))
                    SetText(e, curText);
                t.Disabled.Clear();
                t.Disabled.AddRange(dis);
            });
        return true;
    }

    // ── copy ──

    /// <summary>The selector to paste into the game's code: computed with the element's original id / classes.</summary>
    public string SelectorFor(Element e)
    {
        if (!_tracks.TryGetValue(e, out var t) || !(t.Attrs.ContainsKey("id") || t.Attrs.ContainsKey("class")))
            return ElementsDom.SelectorOf(e);
        var id = t.Attrs.TryGetValue("id", out var oid) ? oid ?? "" : e._id;
        var cls = t.Attrs.TryGetValue("class", out var oc) ? Element.SplitTokens(oc ?? "") : e._classes;
        if (id == e._id && cls.SequenceEqual(e._classes))
            return ElementsDom.SelectorOf(e);
        return ElementsDom.SelectorOf(e, id, cls);
    }

    /// <summary>The touched inline properties whose value changed: (name, current value, important, original value).</summary>
    private static IEnumerable<(string Name, string Value, bool Imp, string Orig)> StyleChanges(HTMLElement h, Track t)
    {
        foreach (var (n, orig) in t.Style)
        {
            var now = Saved(h, n);
            if (now.SequenceEqual(orig))
                continue;
            var whole = now.FirstOrDefault(x => x.N == n);
            yield return (n, ValueOf(now, n).Replace(" !important", ""), whole.Imp, ValueOf(orig, n));
        }
    }

    /// <summary><c>selector { prop: value; … }</c>: the inline properties changed in this view (all inline declarations
    /// when nothing was edited).</summary>
    public string CopyCss(Element e)
    {
        var sb = new StringBuilder();
        sb.Append(SelectorFor(e)).Append(" {\n");
        int n = 0;
        if (e is HTMLElement h && _tracks.TryGetValue(e, out var t) && (t.Style.Count > 0 || t.Disabled.Count > 0))
        {
            foreach (var (name, v, imp, orig) in StyleChanges(h, t))
            {
                if (v.Length > 0)
                    sb.Append("  ").Append(name).Append(": ").Append(v).Append(imp ? " !important" : "").Append(";\n");
                else
                    sb.Append("  /* removed: ").Append(name).Append(": ").Append(orig).Append("; */\n");
                n++;
            }
            if (n == 0)
                sb.Append("  /* no inline style changes */\n");
        }
        else
        {
            foreach (var (name, v, imp) in ElementsDom.InlineEntries(e))
            {
                sb.Append("  ").Append(name).Append(": ").Append(v).Append(imp ? " !important" : "").Append(";\n");
                n++;
            }
            if (n == 0)
                sb.Append("  /* no inline style */\n");
        }
        sb.Append('}');
        return sb.ToString();
    }

    /// <summary>TypeScript that makes the same changes in the game (<c>document.querySelector&lt;HTMLElement&gt;('…')!.style.color = 'red';</c>):
    /// the edited attributes, inline properties and text (the inline style when nothing was edited).</summary>
    public string CopyTs(Element e)
    {
        var lines = new List<string>();
        if (_tracks.TryGetValue(e, out var t))
        {
            foreach (var (n, orig) in t.Attrs)
            {
                var cur = AttrValue(e, n);
                if (cur == orig)
                    continue;
                lines.Add(cur == null ? $"el.removeAttribute({Q(n)});" : $"el.setAttribute({Q(n)}, {Q(cur)});");
            }
            if (e is HTMLElement h)
                foreach (var (name, v, imp, _) in StyleChanges(h, t))
                    lines.Add(v.Length > 0 ? StyleLine(name, v, imp) : $"el.style.removeProperty({Q(name)});");
            if (t.Text != null && (e.textContent ?? "") != t.Text)
                lines.Add($"el.textContent = {Q(e.textContent ?? "")};");
        }
        else
        foreach (var (name, v, imp) in ElementsDom.InlineEntries(e))
            lines.Add(StyleLine(name, v, imp));
        var q = $"document.querySelector<HTMLElement>({Q(SelectorFor(e))})!";
        if (lines.Count == 0)
            return $"// {ElementsDom.Label(e)}: no changes\n// {q}";
        if (lines.Count == 1)
            return q + lines[0][2..];
        return $"const el = {q};\n" + string.Join("\n", lines);
    }

    private static string StyleLine(string name, string v, bool imp)
    {
        if (imp || name.StartsWith("-"))
            return $"el.style.setProperty({Q(name)}, {Q(v)}{(imp ? ", 'important'" : "")});";
        return $"el.style.{Camel(name)} = {Q(v)};";
    }

    public static string Camel(string kebab)
    {
        if (kebab == "float")
            return "cssFloat";
        var sb = new StringBuilder(kebab.Length);
        bool up = false;
        foreach (var c in kebab)
        {
            if (c == '-')
            {
                up = sb.Length > 0;
                continue;
            }
            sb.Append(up ? char.ToUpperInvariant(c) : c);
            up = false;
        }
        return sb.ToString();
    }

    /// <summary>A single-quoted TS string literal.</summary>
    public static string Q(string s)
    {
        var sb = new StringBuilder(s.Length + 2).Append('\'');
        foreach (var c in s)
        {
            switch (c)
            {
                case '\\':
                    sb.Append("\\\\");
                    break;
                case '\'':
                    sb.Append("\\'");
                    break;
                case '\n':
                    sb.Append("\\n");
                    break;
                case '\r':
                    sb.Append("\\r");
                    break;
                case '\t':
                    sb.Append("\\t");
                    break;
                default:
                    if (c < ' ')
                        sb.Append($"\\u{(int)c:x4}");
                    else
                        sb.Append(c);
                    break;
            }
        }
        return sb.Append('\'').ToString();
    }
}
