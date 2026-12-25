using System.Text;

namespace BdvEngine.Dom.Css;

/// <summary>Per-element style state: matched rules, computed style (+ pseudo-elements), dirty flags, animations.</summary>
internal sealed class ElementState
{
    public ComputedStyle? Style;            // final (animations applied)
    public ComputedStyle? Base;             // cascade result (before animations / transitions)
    public bool Dirty = true, Rematch = true, ChildDirty;
    public List<MatchedRule>? Matched;      // the element's own rules
    public List<MatchedRule>? PseudoMatched; // rules with a pseudo-element
    public Dictionary<string, ComputedStyle>? Pseudo;
    public int Version;                     // bumps when Style changes
    public AnimState? Anim;
    /// <summary>[casino] Animating ::before / ::after (pseudo states: Base = cascade result, Anim, Style = shown), see Animations.OnPseudoComputed.</summary>
    public Dictionary<string, ElementState>? PseudoAnim;
    public bool PseudoFlag;
    /// <summary>Which pseudo-element boxes exist and what they generate (a change rebuilds the element's box children).</summary>
    public string PseudoSig = "";
}

internal readonly struct MatchedRule
{
    public readonly StyleRule Rule;
    public readonly int Specificity;
    public readonly long Order;
    public readonly string? Pseudo;
    public MatchedRule(StyleRule r, int spec, long order, string? pseudo)
    {
        Rule = r;
        Specificity = spec;
        Order = order;
        Pseudo = pseudo;
    }
}

/// <summary>An indexed set of rules (UA + author sheets of a document).</summary>
internal sealed class RuleSet
{
    public readonly Dictionary<string, List<(StyleRule r, ComplexSelector s, long order)>> ById = new(), ByClass = new(), ByTag = new();
    public readonly List<(StyleRule r, ComplexSelector s, long order)> Universal = new();
    public readonly Dictionary<string, KeyframesRule> Keyframes = new();
    public readonly List<FontFaceRule> FontFaces = new();
    public bool UsesSiblings, UsesStructural, UsesEmpty, UsesHas;
    public UiState AncestorStates, SubjectStates;
    public readonly HashSet<string> AttrNames = new();

    /// <summary>Invalidation sets (Blink-like): for a class / id in a non-subject compound, which descendants a change of
    /// it can affect (by their subject features), or the whole subtree / the following siblings.</summary>
    internal sealed class InvalSet
    {
        public readonly HashSet<string> Classes = new(), Ids = new(), Tags = new(); public bool Whole, Siblings;
    }
    public readonly Dictionary<string, InvalSet> ClassInval = new(), IdInval = new();
    /// <summary>Selectors the sets do not model (:has, nested complex arguments): class / id changes restyle subtrees.</summary>
    public bool InvalFallback;

    private static InvalSet Inval(Dictionary<string, InvalSet> d, string k)
    {
        if (!d.TryGetValue(k, out var v))
            d[k] = v = new InvalSet();
        return v;
    }

    private static bool ComplexArgs(Compound c)
    {
        foreach (var p in c.Pseudos)
        if (p.Args != null)
        foreach (var a in p.Args)
        if (a.Parts.Length > 1 || ComplexArgs(a.Parts[0]))
            return true;
        return false;
    }

    private static void Keys(Compound c, List<string> classes, List<string> ids)
    {
        classes.AddRange(c.Classes);
        if (c.Id != null)
            ids.Add(c.Id);
        foreach (var p in c.Pseudos)
        if (p.Args != null)
        foreach (var a in p.Args)
        foreach (var part in a.Parts)
            Keys(part, classes, ids);
    }

    private void AddInvalidation(ComplexSelector s)
    {
        if (s.HasHas)
        {
            InvalFallback = true;
            return;
        }
        foreach (var part in s.Parts)
        if (ComplexArgs(part))
        {
            InvalFallback = true;
            return;
        }
        var subj = s.Subject;
        var cls = new List<string>();
        var ids = new List<string>();
        for (int i = 0; i < s.Parts.Length - 1; i++)
        {
            cls.Clear();
            ids.Clear();
            Keys(s.Parts[i], cls, ids);
            if (cls.Count == 0 && ids.Count == 0)
                continue;
            bool sibling = false;
            for (int j = i + 1; j < s.Parts.Length; j++)
            if (s.Combs[j] is Combinator.NextSibling or Combinator.SubsequentSibling)
                sibling = true;
            void Apply(InvalSet set)
            {
                if (sibling)
                {
                    set.Siblings = true;
                    set.Whole = true;
                    return;
                }
                if (subj.Id != null)
                    set.Ids.Add(subj.Id);
                else if (subj.Classes.Length > 0)
                    set.Classes.Add(subj.Classes[0]);
                else if (subj.Tag != null)
                    set.Tags.Add(subj.Tag);
                else
                    set.Whole = true;
            }
            foreach (var c in cls)
                Apply(Inval(ClassInval, c));
            foreach (var id in ids)
                Apply(Inval(IdInval, id));
        }
    }

    public void Add(StyleSheet sheet, Origin origin, ref long seq)
    {
        foreach (var r in sheet.Rules)
        {
            long ord = seq++;
            foreach (var s in r.Selectors)
            {
                var subj = s.Subject;
                var entry = (r, s, ord + (origin == Origin.Author ? 1L << 40 : 0));
                if (subj.Id != null)
                    Bucket(ById, subj.Id).Add(entry);
                else if (subj.Classes.Length > 0)
                    Bucket(ByClass, subj.Classes[0]).Add(entry);
                else if (subj.Tag != null)
                    Bucket(ByTag, subj.Tag).Add(entry);
                else
                    Universal.Add(entry);
                UsesSiblings |= s.HasSiblingComb;
                UsesStructural |= s.HasStructural;
                UsesEmpty |= s.HasEmpty;
                UsesHas |= s.HasHas;
                AncestorStates |= s.AncestorStateDeps;
                SubjectStates |= s.StateDeps;
                foreach (var p in s.Parts)
                foreach (var a in p.Attrs)
                    AttrNames.Add(a.Name);
                AddInvalidation(s);
            }
        }
        foreach (var kv in sheet.Keyframes)
            Keyframes[kv.Key] = kv.Value;
        FontFaces.AddRange(sheet.FontFaces);
    }

    private static List<(StyleRule, ComplexSelector, long)> Bucket(Dictionary<string, List<(StyleRule, ComplexSelector, long)>> d, string k)
    {
        if (!d.TryGetValue(k, out var l))
            d[k] = l = new List<(StyleRule, ComplexSelector, long)>();
        return l;
    }
}

/// <summary>The cascade: stylesheets of a document, selector matching, computed styles, var(), invalidation.</summary>
internal static class StyleEngine
{
    internal static readonly StyleSheet UserAgentSheet = StyleSheet.Parse(UserAgent.Css, Origin.UserAgent);
    private static readonly StyleSheet NewerUserAgentSheet = StyleSheet.Parse("button { align-items: normal }", Origin.UserAgent);

    private sealed class DocSheets
    {
        public RuleSet Rules = new();
        public int Version;
        public bool Stale = true;
        public List<StyleSheet> Author = new();
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Document, DocSheets> _docs = new();
    internal static int MatchCount, StyleCount;   // stats (gate)

    private static DocSheets Sheets(Document d)
    {
        var ds = _docs.GetValue(d, _ => new DocSheets());
        if (ds.Stale)
            Rebuild(d, ds);
        return ds;
    }

    internal static RuleSet RulesOf(Document d) => Sheets(d).Rules;

    private static void Rebuild(Document d, DocSheets ds)
    {
        ds.Stale = false;
        ds.Version++;
        ds.Author.Clear();
        foreach (var n in DOM.Walk(d))
            if (n is HTMLStyleElement st && !st.disabled)
            {
                var sh = SheetOf(st);
                if (sh != null && !sh.disabled && (string.IsNullOrEmpty(st.media) || MediaQuery.Evaluate(st.media)))
                    ds.Author.Add(sh);
            }
            else if (n is HTMLLinkElement lk && !lk.disabled && lk.IsStyleSheetLink)   // [dom-text] <link rel=stylesheet>
            {
                var sh = SheetOf(lk);
                if (sh != null && !sh.disabled && (string.IsNullOrEmpty(lk.media) || MediaQuery.Evaluate(lk.media)))
                    ds.Author.Add(sh);
            }
        foreach (var extra in AdoptedSheets)
            ds.Author.Add(extra);
        var rs = new RuleSet();
        long seq = 0;
        rs.Add(UserAgentSheet, Origin.UserAgent, ref seq);
        if (DOM.newerBrowserRules)
            rs.Add(NewerUserAgentSheet, Origin.UserAgent, ref seq);
        foreach (var sh in ds.Author)
            rs.Add(sh, Origin.Author, ref seq);
        ds.Rules = rs;
        Typography.FontRegistry.SetFontFaces(rs.FontFaces);
    }

    /// <summary>Sheets added from code (<c>document.adoptedStyleSheets</c>-like): applied after the &lt;style&gt; sheets.</summary>
    internal static readonly List<StyleSheet> AdoptedSheets = new();

    public static StyleSheet? SheetOf(HTMLStyleElement st)
    {
        int v = 0;
        for (var c = st._first; c != null; c = c._next)
        if (c is Text t)
            v += t.Version * 31 + t._data.Length;
        if (st._sheet == null || st._sheetTextVersion != v)
        {
            st._sheet = StyleSheet.Parse(st.textContent ?? "");
            st._sheetTextVersion = v;
        }
        return st._sheet;
    }

    /// <summary>[dom-text] A <c>&lt;link rel=stylesheet&gt;</c>'s sheet: the file its href names (read once per href), parsed with
    /// the href as its base URL; null when the file is missing.</summary>
    public static StyleSheet? SheetOf(HTMLLinkElement lk)
    {
        string href = lk.href;
        if (lk._sheet != null && lk._sheetFor == href)
            return lk._sheet;
        lk._sheetFor = href;
        lk._sheet = null;
        try
        {
            string u = href;
            int q = u.IndexOfAny(new[] { '?', '#' });
            if (q >= 0)
                u = u[..q];
            string path = DOM.urlResolver is { } resolve ? resolve(u) : u;
            if (path.StartsWith("file://"))
                path = new Uri(path).LocalPath;
            path = Uri.UnescapeDataString(path);
            string full = Path.IsPathRooted(path) && File.Exists(path) ? path : Path.Combine(Directory.GetCurrentDirectory(), path.StartsWith("./") ? path[2..] : path.TrimStart('/'));
            if (!File.Exists(full))
            {
                Console.Error.WriteLine($"[dom] stylesheet {href} not found ({full})");
                return null;
            }
            lk._sheet = StyleSheet.Parse(File.ReadAllText(full), Origin.Author, href);
        }
        catch (Exception ex) { Console.Error.WriteLine($"[dom] stylesheet {href}: {ex.Message}"); }
        return lk._sheet;
    }

    public static List<StyleSheet> SheetsOf(Document d) => new(Sheets(d).Author);

    // ── invalidation ─────────────────────────────────────────────────────────────

    internal static ElementState St(Element e) => e._st ??= new ElementState();

    /// <summary>Mark an element for restyle (optionally re-matching selectors, optionally its whole subtree).</summary>
    internal static void Mark(Element e, bool rematch, bool subtree)
    {
        var st = St(e);
        st.Dirty = true;
        if (rematch)
            st.Rematch = true;
        if (subtree)
            foreach (var n in DOM.Walk(e))
                if (n is Element c && c != e)
                {
                    var cs = St(c);
                    cs.Dirty = true;
                    if (rematch)
                        cs.Rematch = true;
                    cs.ChildDirty = c._first != null;
                }
        if (subtree && e._first != null)
            st.ChildDirty = true;
        for (var p = e._parent as Element; p != null; p = p._parent as Element)
        {
            var ps = St(p);
            if (ps.ChildDirty)
                break;
            ps.ChildDirty = true;
        }
        Layout.LayoutEngine.StyleInvalidated(e);
    }

    public static void SheetsChanged(Document d)
    {
        if (_docs.TryGetValue(d, out var ds))
            ds.Stale = true;
        Mark(d.documentElement, rematch: true, subtree: true);
    }

    public static void NodeInserted(Node parent, Node child)
    {
        var doc = parent.OwnerDocOrSelf();
        if (child is Element ce)
        {
            if (ContainsStyle(ce) && _docs.TryGetValue(doc, out var ds))
            {
                ds.Stale = true;
                Mark(doc.documentElement, true, true);
                return;
            }
            Mark(ce, rematch: true, subtree: true);
        }
        if (parent is Element pe)
        {
            var rs = _docs.TryGetValue(doc, out var d2) && !d2.Stale ? d2.Rules : null;
            // a text / comment child only matters to :empty (and :has); element children also to structural / sibling selectors
            if (child is not Element)
            {
                if (rs == null || rs.UsesEmpty || rs.UsesHas)
                    Mark(pe, rematch: true, subtree: false);
                return;
            }
            if (rs == null || rs.UsesStructural || rs.UsesSiblings)
                MarkSiblings(pe, rs?.UsesSiblings ?? true);
            else if (pe._st != null)
                Mark(pe, rematch: true, subtree: false);   // :empty
        }
    }

    public static void NodeRemoved(Node parent, Node child)
    {
        var doc = parent.OwnerDocOrSelf();
        if (child is Element ce && ContainsStyle(ce) && _docs.TryGetValue(doc, out var ds))
        {
            ds.Stale = true;
            Mark(doc.documentElement, true, true);
            return;
        }
        if (parent is Element pe)
        {
            var rs = _docs.TryGetValue(doc, out var d2) && !d2.Stale ? d2.Rules : null;
            if (child is not Element)
            {
                if (rs == null || rs.UsesEmpty || rs.UsesHas)
                    Mark(pe, rematch: true, subtree: false);
                return;
            }
            if (rs == null || rs.UsesStructural || rs.UsesSiblings)
                MarkSiblings(pe, rs?.UsesSiblings ?? true);
            else if (pe._first == null)
                Mark(pe, rematch: true, subtree: false);
        }
    }

    private static bool ContainsStyle(Element e)
    {
        if (e is HTMLStyleElement || e is HTMLLinkElement { IsStyleSheetLink: true })
            return true;
        if (e._first == null)
            return false;
        foreach (var n in DOM.Walk(e))
        if (n is HTMLStyleElement || n is HTMLLinkElement { IsStyleSheetLink: true })
            return true;
        return false;
    }

    private static void MarkSiblings(Element parent, bool subtrees)
    {
        Mark(parent, rematch: true, subtree: false);
        for (var n = parent._first; n != null; n = n._next)
            if (n is Element e)
                Mark(e, rematch: true, subtree: subtrees);
    }

    public static void AttributeChanged(Element el, string name, string? oldValue, string? newValue)
    {
        if (name == "style")
            return;   // the inline declaration notifies on its own
        if (el is SVGElement && (SvgPresentationAttrs.ContainsKey(name) || el is SVGSVGElement && name is "width" or "height") && el._connected)
            Mark(el, rematch: false, subtree: false);
        if (el is HTMLElement && HtmlHints.Affects(el, name) is int hint and > 0 && el._connected)
            Mark(el, rematch: false, subtree: hint == 2);
        var doc = el.OwnerDocOrSelf();
        var rs = Sheets(doc).Rules;
        bool relevant = name is "class" or "id" || rs.AttrNames.Contains(name) || name is "hidden" or "disabled" or "checked" or "selected"
            or "open" or "type" or "dir" or "lang" or "contenteditable" or "readonly" or "required" or "placeholder" or "value" or "draggable" or "tabindex";
        if (!relevant)
            return;
        if (name is "class" or "id" && !rs.InvalFallback && TargetedInvalidation(el, name == "class" ? rs.ClassInval : rs.IdInval, oldValue, newValue))
            return;
        Mark(el, rematch: true, subtree: el._first != null);
        if (rs.UsesSiblings)
            for (var n = el._next; n != null; n = n._next)
                if (n is Element s)
                    Mark(s, rematch: true, subtree: s._first != null);
        if (name is "disabled" or "checked")
            Layout.LayoutEngine.ContentChanged(el, sizeMayChange: false);
    }

    private static readonly List<RuleSet.InvalSet> _invScratch = new();

    /// <summary>A class / id change through the invalidation sets: the element itself, plus only the descendants whose
    /// subject features a selector with the changed token in an ancestor compound can reach (false: restyle the subtree).</summary>
    private static bool TargetedInvalidation(Element el, Dictionary<string, RuleSet.InvalSet> sets, string? oldValue, string? newValue)
    {
        Mark(el, rematch: true, subtree: false);
        var olds = Element.SplitTokens(oldValue ?? "");
        var news = Element.SplitTokens(newValue ?? "");
        _invScratch.Clear();
        bool sib = false;
        foreach (var t in olds)
        if (Array.IndexOf(news, t) < 0 && sets.TryGetValue(t, out var a))
        {
            if (a.Whole && !a.Siblings)
                return false;
            sib |= a.Siblings;
            _invScratch.Add(a);
        }
        foreach (var t in news)
        if (Array.IndexOf(olds, t) < 0 && sets.TryGetValue(t, out var a))
        {
            if (a.Whole && !a.Siblings)
                return false;
            sib |= a.Siblings;
            _invScratch.Add(a);
        }
        if (sib)
        {
            Mark(el, rematch: true, subtree: el._first != null);
            for (var n = el._next; n != null; n = n._next)
                if (n is Element s)
                    Mark(s, rematch: true, subtree: s._first != null);
            return true;
        }
        if (_invScratch.Count == 0 || el._first == null)
            return true;
        var sets2 = _invScratch.ToArray();
        foreach (var n in DOM.Walk(el))
        {
            if (n is not Element d || d == el)
                continue;
            foreach (var set in sets2)
            {
                bool hit = (d._id.Length > 0 && set.Ids.Contains(d._id)) || set.Tags.Contains(d._local);
                if (!hit)
                foreach (var c in d._classes)
                if (set.Classes.Contains(c))
                {
                    hit = true;
                    break;
                }
                if (hit)
                {
                    Mark(d, rematch: true, subtree: false);
                    break;
                }
            }
        }
        return true;
    }

    /// <summary>Form state changed (checked, value → :checked / :placeholder-shown …).</summary>
    public static void StateChanged(Element el) => Mark(el, rematch: true, subtree: el._first != null);

    /// <summary>The inline style of an element changed.</summary>
    public static void InlineChanged(Element el)
    {
        if (el._connected)
            Mark(el, rematch: false, subtree: false);
    }

    /// <summary>Interaction state bits changed (hover / active / focus …).</summary>
    public static void UiStateChanged(Element el, UiState changed)
    {
        if (!el._connected)
            return;
        var rs = Sheets(el.OwnerDocOrSelf()).Rules;
        bool subj = (rs.SubjectStates & changed) != 0, anc = (rs.AncestorStates & changed) != 0;
        if (!subj && !anc)
            return;
        Mark(el, rematch: true, subtree: anc && el._first != null);
        if (anc && rs.UsesSiblings)
            for (var n = el._next; n != null; n = n._next)
                if (n is Element s)
                    Mark(s, rematch: true, subtree: true);
    }

    // ── style recalc ─────────────────────────────────────────────────────────────

    /// <summary>Bring every dirty element's computed style up to date.</summary>
    public static void Update(Document doc)
    {
        var html = doc.documentElement;
        var st = St(html);
        if (!st.Dirty && !st.ChildDirty && st.Style != null)
            return;
        var ctx = new ComputeCtx
        {
            VpW = DOM.ViewportWidth,
            VpH = DOM.ViewportHeight,
            Dpr = DOM.DevicePixelRatio,
        };
        var rules = Sheets(doc).Rules;
        Recalc(html, null, rules, ctx, force: false);
    }

    private static void Recalc(Element e, ComputedStyle? parent, RuleSet rules, ComputeCtx ctx, bool force)
    {
        var st = St(e);
        Prof.Count("style.visits");
        bool changedInherited = false;
        if (st.Dirty || force || st.Style == null)
        {
            var old = st.Style;
            var oldBase = st.Base;
            var oldSig = st.PseudoSig;
            ComputedStyle? oldBefore = null, oldAfter = null;   // [casino] (pseudo-element transitions)
            if (st.Pseudo != null)
            {
                oldBefore = Animations.PseudoBase(st, "before");
                oldAfter = Animations.PseudoBase(st, "after");
            }
            ComputeElement(e, st, parent, rules, ctx);
            long an = Prof.T();
            Animations.OnStyleComputed(e, st, oldBase, rules);
            Animations.OnPseudoComputed(e, st, oldBefore, oldAfter, rules);   // [casino]
            Prof.Add("style.anim", an);
            if (!ReferenceEquals(old, st.Style))
            {
                long idf = Prof.T();
                if (old == null || InheritedDiffers(old, st.Style!) || CustomDiffers(old.Custom, st.Style!.Custom))
                    changedInherited = true;
                Prof.Add("style.inhDiff", idf);
                st.Version++;
                if (e is SVGElement svgEl)
                    svgEl.TouchSvg(false);   // SVG content is rasterised from its computed CSS
            }
            bool pseudoTree = oldSig != st.PseudoSig;
            long ld = Prof.T();
            if (old == null || pseudoTree || (!ReferenceEquals(old, st.Style) && LayoutDiffers(old, st.Style!)))
                Layout.LayoutEngine.StyleChanged(e, old == null, pseudoTree);
            Prof.Add("style.layoutDiff", ld);
            long sy = Prof.T();
            Layout.LayoutEngine.SyncStyle(e);
            Prof.Add("style.sync", sy);
            st.Dirty = false;
            st.Rematch = false;
        }
        var cs = st.Style!;
        if (st.ChildDirty || changedInherited)
        {
            st.ChildDirty = false;
            for (var n = e._first; n != null; n = n._next)
                if (n is Element c)
                {
                    var cst = St(c);
                    if (changedInherited)
                        cst.Dirty = true;
                    if (cst.Dirty || cst.ChildDirty || changedInherited)
                        Recalc(c, cs, rules, ctx, false);
                }
        }
    }

    private static bool PseudoChanged(ElementState st) => st.PseudoFlag;

    /// <summary>Compute <paramref name="e"/>'s style now (used by getComputedStyle on a clean tree, and by Recalc).</summary>
    internal static void ComputeElement(Element e, ElementState st, ComputedStyle? parent, RuleSet rules, ComputeCtx ctx)
    {
        StyleCount++;
        Prof.Count("style.elements");
        long pt = Prof.T();
        if (st.Rematch || st.Matched == null)
        {
            Match(e, st, rules);
            Prof.Add("style.match", pt);
            pt = Prof.T();
        }
        ctx.Parent = parent;
        ctx.Element = e;
        ctx.Pseudo = null;
        ctx.UsedElement = false;
        ctx.RootFontSize = e._parent is Document ? 16 : (e.OwnerDocOrSelf().documentElement._st?.Style?.FontSize ?? 16);
        var inline = (e as HTMLElement)?._style?.Decls;   // (SVG elements are HTMLElements here)
        var pres = e is SVGElement ? SvgPresentation(e) : HtmlHints.Of(e);   // [dom-layout] table presentational hints
        // matched-properties cache: same rules + inline declarations + parent style → the very same computed style object
        var key = MpcKey.Make(st, inline, parent, ctx, e._parent is Document, rules, pres);
        Prof.Add("style.mpcKey", pt);
        pt = Prof.T();
        if (key != null && _mpc.TryGetValue(key, out var hit))
        {
            Prof.Count("style.mpcHit");
            hit.Used = ++_mpcClock;
            bool had = st.Pseudo != null && st.Pseudo.Count > 0;
            st.Base = hit.Style;
            st.Style = hit.Style;
            st.Pseudo?.Clear();
            if (hit.Pseudo != null)
            {
                st.Pseudo ??= new();
                foreach (var kv in hit.Pseudo)
                    st.Pseudo[kv.Key] = kv.Value;
            }
            st.PseudoFlag = had || (st.Pseudo != null && st.Pseudo.Count > 0);
            st.PseudoSig = hit.PseudoSig;
            return;
        }
        var cs = Cascade(st.Matched!, inline, parent, ctx, e, pres);
        Prof.Add("style.cascade", pt);
        FixUp(cs, parent, e, null);
        st.Base = cs;
        st.Style = cs;
        // pseudo-elements
        bool hadPseudo = st.Pseudo != null && st.Pseudo.Count > 0;
        st.Pseudo?.Clear();
        if (st.PseudoMatched != null && st.PseudoMatched.Count > 0)
        {
            foreach (var group in st.PseudoMatched.GroupBy(m => m.Pseudo!))
            {
                ctx.Pseudo = group.Key;
                ctx.Element = e;
                var pcs = Cascade(group.ToList(), null, cs, ctx, e);
                FixUp(pcs, cs, e, group.Key);
                if (group.Key is "before" or "after" && (pcs.Content == null || pcs.Content.None))
                    continue;
                (st.Pseudo ??= new())[group.Key] = pcs;
            }
        }
        st.PseudoFlag = hadPseudo || (st.Pseudo != null && st.Pseudo.Count > 0);
        st.PseudoSig = PseudoSignature(st);
        if (key != null && !ctx.UsedElement)
        {
            if (_mpc.Count >= MpcMax)
                TrimMpc();
            _mpc[key] = new MpcEntry { Style = cs, Pseudo = st.Pseudo is { Count: > 0 } ? st.Pseudo.ToArray() : null, PseudoSig = st.PseudoSig, Used = ++_mpcClock };
        }
    }

    /// <summary>Which ::before / ::after boxes the element generates, with their display and text.</summary>
    private static string PseudoSignature(ElementState st)
    {
        if (st.Pseudo == null || st.Pseudo.Count == 0)
            return "";
        var sb = new StringBuilder();
        foreach (var w in new[] { "before", "after" })
        {
            if (!st.Pseudo.TryGetValue(w, out var p) || p.Display == Display.None || p.Content == null || p.Content.None)
                continue;
            sb.Append(w).Append(':').Append((int)p.Display).Append(p.IsAbsOrFixed ? 'a' : 'f').Append(':');
            foreach (var part in p.Content.Parts)
                sb.Append(part as string ?? "?").Append('\u0001');
            sb.Append(';');
        }
        if (st.Pseudo.TryGetValue("first-letter", out var fl) && fl.Display != Display.None)
            sb.Append("first-letter;");
        return sb.ToString();
    }

    // ── matched-properties cache ────────────────────────────────────────────────

    private sealed class MpcEntry
    {
        public ComputedStyle Style = null!;
        public KeyValuePair<string, ComputedStyle>[]? Pseudo;
        public string PseudoSig = "";
        public long Used;   // [perf-mem] _mpcClock at the last hit / insert
    }

    private static readonly Dictionary<MpcKey, MpcEntry> _mpc = new();
    // [perf-mem] The cache holds whole computed styles (and, through its keys, their parents' styles): left to grow to 20,000
    // entries before a clear, it kept the styles of every page closed since — 31 MB after a winning session (Blink drops an
    // entry with the declaration set it was matched from). Now: at MpcMax entries the least recently used half goes, so the
    // styles of the pages in use stay shared (a mount's siblings hit within the same pass) and closed pages' are let go.
    private const int MpcMax = 4096;
    private static long _mpcClock;
    private static void TrimMpc()
    {
        var order = new long[_mpc.Count];
        int i = 0;
        foreach (var e in _mpc.Values)
            order[i++] = e.Used;
        Array.Sort(order);
        long cut = order[order.Length / 2];
        List<MpcKey>? dead = null;
        foreach (var (k, e) in _mpc)
        if (e.Used <= cut)
            (dead ??= new()).Add(k);
        if (dead != null)
        foreach (var k in dead)
            _mpc.Remove(k);
    }
    private static RuleSet? _mpcRules;

    private sealed class MpcKey : IEquatable<MpcKey>
    {
        private StyleRule[] _rules = Array.Empty<StyleRule>();
        private string?[] _pseudo = Array.Empty<string?>();
        private string _inline = "";
        private ComputedStyle? _parent;
        private float _rfs, _vw, _vh, _dpr;
        private bool _root;
        private int _hash;

        public static MpcKey? Make(ElementState st, List<Declaration>? inline, ComputedStyle? parent, ComputeCtx ctx, bool root, RuleSet rules, List<Declaration>? pres = null)
        {
            if (!ReferenceEquals(rules, _mpcRules))
            {
                _mpc.Clear();
                _mpcRules = rules;
            }
            var own = st.Matched!;
            var ps = st.PseudoMatched;
            int n = own.Count + (ps?.Count ?? 0);
            var k = new MpcKey { _rules = new StyleRule[n], _pseudo = new string?[n], _parent = parent, _rfs = ctx.RootFontSize, _vw = ctx.VpW, _vh = ctx.VpH, _dpr = ctx.Dpr, _root = root };
            var h = new HashCode();
            int i = 0;
            foreach (var m in own)
            {
                k._rules[i++] = m.Rule;
                h.Add(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(m.Rule));
            }
            if (ps != null)
            foreach (var m in ps)
            {
                k._pseudo[i] = m.Pseudo;
                k._rules[i++] = m.Rule;
                h.Add(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(m.Rule));
                h.Add(m.Pseudo);
            }
            if (inline != null && inline.Count > 0)
            {
                var sb = new StringBuilder();
                foreach (var d in inline)
                    sb.Append(d.Name).Append(':').Append(d.Value).Append(d.Important ? "!;" : ";");
                k._inline = sb.ToString();
            }
            if (pres != null)
            {
                var sb = new StringBuilder(k._inline).Append("\u0001");
                foreach (var d in pres)
                    sb.Append(d.Name).Append(':').Append(d.Value).Append(';');
                k._inline = sb.ToString();
            }
            h.Add(k._inline);
            h.Add(parent == null ? 0 : System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(parent));
            h.Add(k._rfs);
            h.Add(k._vw);
            h.Add(k._vh);
            h.Add(k._dpr);
            h.Add(root);
            k._hash = h.ToHashCode();
            return k;
        }

        public bool Equals(MpcKey? o)
        {
            if (o is null || o._hash != _hash || !ReferenceEquals(o._parent, _parent) || o._rules.Length != _rules.Length || o._inline != _inline
                || o._rfs != _rfs || o._vw != _vw || o._vh != _vh || o._dpr != _dpr || o._root != _root)
                return false;
            for (int i = 0; i < _rules.Length; i++)
            if (!ReferenceEquals(o._rules[i], _rules[i]) || o._pseudo[i] != _pseudo[i])
                return false;
            return true;
        }
        public override bool Equals(object? obj) => obj is MpcKey k && Equals(k);
        public override int GetHashCode() => _hash;
    }

    private static readonly List<MatchedRule> _scratch = new();

    private static void Match(Element e, ElementState st, RuleSet rs)
    {
        MatchCount++;
        var own = st.Matched ?? new List<MatchedRule>();
        own.Clear();
        List<MatchedRule>? pseudo = st.PseudoMatched;
        pseudo?.Clear();
        void Try(List<(StyleRule r, ComplexSelector s, long order)> list)
        {
            foreach (var (r, s, ord) in list)
            {
                if (r.Media != null && !MediaQuery.Evaluate(r.Media))
                    continue;
                if (!SelectorEngine.MatchComplex(e, s, s.Parts.Length - 1))
                    continue;
                if (r.Container != null && !ContainerQuery.Matches(e, r.Container, s.PseudoElement != null))
                    continue;   // [dom-layout]
                var mr = new MatchedRule(r, s.Specificity, ord, s.PseudoElement);
                if (s.PseudoElement == null)
                    own.Add(mr);
                else
                    (pseudo ??= new List<MatchedRule>()).Add(mr);
            }
        }
        if (e._id.Length > 0 && rs.ById.TryGetValue(e._id, out var byId))
            Try(byId);
        foreach (var c in e._classes)
        if (rs.ByClass.TryGetValue(c, out var byC))
            Try(byC);
        if (rs.ByTag.TryGetValue(e._local, out var byT))
            Try(byT);
        Try(rs.Universal);
        // a rule can be found through several of the element's classes only once (bucketed by its first class),
        // but the same rule may match through several selectors of its list: keep the most specific
        own.Sort(Compare);
        Dedupe(own);
        if (pseudo != null)
        {
            pseudo.Sort(Compare);
            Dedupe(pseudo);
        }
        st.Matched = own;
        st.PseudoMatched = pseudo;
    }

    private static int Compare(MatchedRule a, MatchedRule b)
    {
        // origin first (UA order values are < 2^40), then specificity, then order
        bool ua = a.Order < (1L << 40), ub = b.Order < (1L << 40);
        if (ua != ub)
            return ua ? -1 : 1;
        int c = a.Specificity.CompareTo(b.Specificity);
        return c != 0 ? c : a.Order.CompareTo(b.Order);
    }

    private static void Dedupe(List<MatchedRule> l)
    {
        // the same rule matched through two selectors (".a, .b"): keep the later (highest specificity) entry only
        if (l.Count < 2)
            return;
        var seen = new HashSet<(StyleRule, string?)>();
        for (int i = l.Count - 1; i >= 0; i--)
            if (!seen.Add((l[i].Rule, l[i].Pseudo)))
                l.RemoveAt(i);
    }

    // ── the cascade proper ───────────────────────────────────────────────────────

    [ThreadStatic] private static Declaration?[]? _winners;
    [ThreadStatic] private static Dictionary<string, Declaration>? _customWinners;

    // ── SVG presentation attributes ───────────────────────────────────────────────

    /// <summary>SVG presentation attributes taken into the cascade (author level, specificity 0, before every author rule —
    /// SVG 2 §6.6): the text properties and opacity, so CSS rules / inline styles / animations beat them and they beat
    /// inheritance. (The paint
    /// attributes — fill, stroke… — are still read by the SVG rasteriser, with CSS overriding them through SvgOwn.)</summary>
    internal static readonly Dictionary<string, P> SvgPresentationAttrs = new()
    {
        ["font-family"] = P.FontFamily,
        ["font-size"] = P.FontSize,
        ["font-weight"] = P.FontWeight,
        ["font-style"] = P.FontStyle,
        ["letter-spacing"] = P.LetterSpacing,
        ["word-spacing"] = P.WordSpacing,
        ["text-anchor"] = P.TextAnchor,
        ["dominant-baseline"] = P.DominantBaseline,
        ["opacity"] = P.Opacity,
    };
    private static readonly Dictionary<(P, string), Declaration> _presDecls = new();

    private static List<Declaration>? SvgPresentation(Element e)
    {
        List<Declaration>? list = null;
        foreach (var (name, raw) in e._attrs)
        {
            if (!SvgPresentationAttrs.TryGetValue(name, out var id))
            {
                // [dom-layout] an outer <svg>'s width / height attributes are CSS width / height (SVG 2, Chrome)
                if (name is not ("width" or "height") || e is not SVGSVGElement || e._parent is SVGElement)
                    continue;
                id = name == "width" ? P.Width : P.Height;
            }
            var v = raw.Trim();
            if (v.Length == 0)
                continue;
            Declaration? d;
            lock (_presDecls)
            {
                if (!_presDecls.TryGetValue((id, v), out d))
                {
                    // presentation attributes take SVG's unitless user units for lengths
                    string css = v;
                    if (id is P.FontSize or P.LetterSpacing or P.WordSpacing or P.Width or P.Height && double.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _))
                        css = v + "px";
                    d = new Declaration { Name = Props.NameOf(id), Id = id, Value = css };
                    if (_presDecls.Count > 4096)
                        _presDecls.Clear();
                    _presDecls[(id, v)] = d;
                }
            }
            (list ??= new()).Add(d);
        }
        return list;
    }

    private static ComputedStyle Cascade(List<MatchedRule> matched, List<Declaration>? inline, ComputedStyle? parent, ComputeCtx ctx, Element e, List<Declaration>? pres = null)
    {
        var win = _winners ??= new Declaration?[(int)P.COUNT];
        Array.Clear(win);
        var cust = _customWinners ??= new Dictionary<string, Declaration>();
        cust.Clear();

        void Take(Declaration d)
        {
            if (d.IsCustom)
                cust[d.Name] = d;
            else
                win[(int)d.Id] = d;
        }
        // normal: UA < SVG presentation attributes < author (matched is sorted UA first, then specificity/order) < inline
        bool presDone = pres == null;
        foreach (var m in matched)
        {
            if (!presDone && m.Order >= (1L << 40))
            {
                foreach (var d in pres!)
                    Take(d);
                presDone = true;
            }
            foreach (var d in m.Rule.Decls)
            if (!d.Important)
                Take(d);
        }
        if (!presDone)
        foreach (var d in pres!)
            Take(d);
        if (inline != null)
        foreach (var d in inline)
        if (!d.Important)
            Take(d);
        // important: author < inline < UA
        foreach (var m in matched)
        if (m.Order >= (1L << 40) && m.Rule.HasImportant)
        foreach (var d in m.Rule.Decls)
        if (d.Important)
            Take(d);
        if (inline != null)
        foreach (var d in inline)
        if (d.Important)
            Take(d);
        foreach (var m in matched)
        if (m.Order < (1L << 40) && m.Rule.HasImportant)
        foreach (var d in m.Rule.Decls)
        if (d.Important)
            Take(d);

        long pc0 = Prof.T();
        var cs = StyleCompute.Initial.Clone();
        if (parent != null)
            cs.InheritFrom(parent);
        else
            cs.Custom = null;
        Prof.Add("style.c.clone", pc0);
        pc0 = Prof.T();

        // custom properties
        if (cust.Count > 0)
        {
            var own = new Dictionary<string, string>(cust.Count);
            var parentMap = parent?.Custom;
            var resolving = new HashSet<string>();
            string? Resolve(string name)
            {
                if (own.TryGetValue(name, out var done))
                    return done;
                if (!cust.TryGetValue(name, out var d))
                    return parentMap != null && parentMap.TryGet(name, out var pv) ? pv : null;
                if (!resolving.Add(name))
                    return null;   // cycle → invalid
                string v = d.Value;
                if (Shorthand.IsWideKeyword(v.Trim()))
                {
                    var kw = v.Trim().ToLowerInvariant();
                    v = kw is "initial" ? "" : (parentMap != null && parentMap.TryGet(name, out var iv) ? iv : "");
                }
                else if (d.HasVar)
                {
                    var r = Substitute(v, Resolve, out bool ok);
                    v = ok ? r : "";
                }
                resolving.Remove(name);
                own[name] = v;
                return v;
            }
            foreach (var name in cust.Keys.ToList())
                Resolve(name);
            // empty (invalid / initial) values remove the property
            foreach (var k in own.Where(kv => kv.Value.Length == 0 && !cust[kv.Key].Value.Trim().Equals("", StringComparison.Ordinal)).Select(kv => kv.Key).ToList())
                if (Shorthand.IsWideKeyword(cust[k].Value.Trim()) && cust[k].Value.Trim().ToLowerInvariant() == "initial")
                    own.Remove(k);
            cs.Custom = new CustomProps(parentMap, own);
        }

        Prof.Add("style.c.custom", pc0);
        pc0 = Prof.T();
        var custom = cs.Custom;
        string? Lookup(string name) => custom != null && custom.TryGet(name, out var v) ? v : null;

        // font-size first (em units of every other property depend on it), then the rest in declaration-id order
        ctx._fontSize = parent?.FontSize ?? 16;
        ApplyOne(cs, P.FontSize, win[(int)P.FontSize], ctx, Lookup);
        ctx._fontSize = cs.FontSize;
        // [dom-layout] then the font itself: ch / ex units measure the element's own font
        ApplyOne(cs, P.FontFamily, win[(int)P.FontFamily], ctx, Lookup);
        ApplyOne(cs, P.FontWeight, win[(int)P.FontWeight], ctx, Lookup);
        ApplyOne(cs, P.FontStyle, win[(int)P.FontStyle], ctx, Lookup);
        ctx._font = cs;
        for (int i = 0; i < (int)P.COUNT; i++)
        {
            if (i is (int)P.FontSize or (int)P.FontFamily or (int)P.FontWeight or (int)P.FontStyle)
                continue;
            var d = win[i];
            if (d == null)
                continue;
            ApplyOne(cs, (P)i, d, ctx, Lookup);
        }
        ctx._font = null;
        Prof.Add("style.c.applyAll", pc0);
        return cs;
    }

    private static readonly Dictionary<(string sh, string val), List<(P, string)>?> _shCache = new();

    private static void ApplyOne(ComputedStyle cs, P id, Declaration? d, ComputeCtx ctx, Func<string, string?> lookup)
    {
        if (d == null)
            return;
        string value = d.Value;
        bool viaVar = false;
        if (d.HasVar)
        {
            viaVar = true;
            value = Substitute(value, lookup, out bool ok);
            if (!ok)
            {
                Unset(cs, id, ctx);
                return;
            }
            if (d.FromShorthand != null)
            {
                List<(P, string)>? parts;
                lock (_shCache)
                {
                    if (!_shCache.TryGetValue((d.FromShorthand, value), out parts))
                    {
                        if (_shCache.Count > 8000)
                            _shCache.Clear();
                        parts = Props.Shorthands.ContainsKey(d.FromShorthand) ? Shorthand.ExpandValue(d.FromShorthand, value) : null;
                        _shCache[(d.FromShorthand, value)] = parts;
                    }
                }
                if (parts == null)
                {
                    Unset(cs, id, ctx);
                    return;
                }
                string? mine = null;
                foreach (var (pid, v) in parts)
                if (pid == id)
                {
                    mine = v;
                    break;
                }
                if (mine == null)
                {
                    Unset(cs, id, ctx);
                    return;
                }
                value = mine;
            }
        }
        if (!d.Inline && CacheableProp(id) && !(value.Length <= 12 && Shorthand.IsWideKeyword(value.Trim())) && !(viaVar ? FontRelative(value) : (d.FontRel != 0 ? d.FontRel == 2 : (d.FontRel = (sbyte)(FontRelative(value) ? 2 : 1)) == 2)))
        {
            // stylesheet declarations: parse once per context, then copy the computed value
            if (!(d.CacheValid && d.CacheFs == ctx._fontSize && d.CacheRfs == ctx.RootFontSize && d.CacheVw == ctx.VpW && d.CacheVh == ctx.VpH
                  && d.CacheDpr == ctx.Dpr && (!viaVar || d.CacheValue == value)))
            {
                var donor = d.CacheDonor ?? StyleCompute.Initial.Clone();
                donor.FontSize = ctx._fontSize;
                d.CacheOk = StyleCompute.Apply(donor, id, value, ctx);
                d.CacheDonor = donor;
                d.CacheValid = true;
                d.CacheValue = viaVar ? value : null;
                d.CacheFs = ctx._fontSize;
                d.CacheRfs = ctx.RootFontSize;
                d.CacheVw = ctx.VpW;
                d.CacheVh = ctx.VpH;
                d.CacheDpr = ctx.Dpr;
                Prof.Count("style.declMiss");
            }
            if (d.CacheOk)
                StyleCompute.Copy(id, d.CacheDonor!, cs, ctx);
            else if (viaVar)
                Unset(cs, id, ctx);
            return;
        }
        if (!StyleCompute.Apply(cs, id, value, ctx))
        {
            // invalid at computed-value time (var() result) → unset; a plain invalid value was dropped at parse time
            if (viaVar)
                Unset(cs, id, ctx);
        }
    }

    /// <summary>[dom-layout] The value has a ch / ex length (depends on the element's font, not just its size).</summary>
    private static bool FontRelative(string v)
    {
        for (int i = v.IndexOfAny(_chEx); i >= 0 && i + 1 < v.Length; i = v.IndexOfAny(_chEx, i + 1))
            if (i >= 1 && (v[i] == 'c' && v[i + 1] == 'h' || v[i] == 'e' && v[i + 1] == 'x') && (char.IsAsciiDigit(v[i - 1]) || v[i - 1] == '.')
                && (i + 2 == v.Length || !char.IsAsciiLetter(v[i + 2])))
                return true;
        return false;
    }
    private static readonly char[] _chEx = { 'c', 'e' };

    /// <summary>Properties whose computed value depends only on the value text and the unit context (not on the parent or
    /// on other properties of the element) — safe to cache per declaration.</summary>
    private static bool CacheableProp(P id) => id switch
    {
        P.FontSize or P.FontWeight or P.Color or P.TextAlign or P.Content or P.Translate or P.Rotate or P.Scale
            or P.BackgroundImage or P.BackgroundPositionX or P.BackgroundPositionY or P.BackgroundSize or P.BackgroundRepeat
            or P.BackgroundClip or P.BackgroundOrigin or P.ScrollbarColor or P.CaretColor or P.AccentColor
            or P.MaskImage or P.MaskPositionX or P.MaskPositionY or P.MaskSize or P.MaskRepeat or P.MaskOrigin or P.MaskClip
            or P.TransitionProperty or P.TransitionDuration or P.TransitionTimingFunction or P.TransitionDelay
            or P.AnimationName or P.AnimationDuration or P.AnimationTimingFunction or P.AnimationDelay or P.AnimationIterationCount
            or P.AnimationDirection or P.AnimationFillMode or P.AnimationPlayState
            or P.Fill or P.FillOpacity or P.FillRule or P.Stroke or P.StrokeWidth or P.StrokeOpacity or P.StrokeDasharray or P.StrokeDashoffset
            or P.StrokeLinecap or P.StrokeLinejoin or P.StrokeMiterlimit or P.PaintOrder => false,
        _ => true,
    };

    private static void Unset(ComputedStyle cs, P id, ComputeCtx ctx)
    {
        var from = Props.Def(id).Inherited && ctx.Parent != null ? ctx.Parent : StyleCompute.Initial;
        StyleCompute.Copy(id, from, cs, ctx);
    }

    /// <summary>Replace every <c>var(--x[, fallback])</c> in <paramref name="v"/>; ok=false when a reference can't resolve.</summary>
    internal static string Substitute(string v, Func<string, string?> lookup, out bool ok)
    {
        ok = true;
        int idx = v.IndexOf("var(", StringComparison.OrdinalIgnoreCase);
        if (idx < 0)
            return v;
        var sb = new StringBuilder(v.Length + 32);
        int i = 0;
        while (idx >= 0)
        {
            // make sure "var(" is a function start (not part of an identifier like "--avar(")
            if (idx > 0 && (char.IsLetterOrDigit(v[idx - 1]) || v[idx - 1] == '-' || v[idx - 1] == '_'))
            {
                sb.Append(v, i, idx + 4 - i);
                i = idx + 4;
                idx = v.IndexOf("var(", i, StringComparison.OrdinalIgnoreCase);
                continue;
            }
            sb.Append(v, i, idx - i);
            int depth = 1, j = idx + 4;
            char q = '\0';
            for (; j < v.Length && depth > 0; j++)
            {
                char c = v[j];
                if (q != '\0')
                {
                    if (c == '\\')
                        j++;
                    else if (c == q)
                        q = '\0';
                    continue;
                }
                if (c == '"' || c == '\'')
                    q = c;
                else if (c == '(')
                    depth++;
                else if (c == ')')
                    depth--;
            }
            string inner = v.Substring(idx + 4, Math.Max(0, j - idx - 5));
            int comma = TopComma(inner);
            string name = (comma < 0 ? inner : inner[..comma]).Trim();
            string? fallback = comma < 0 ? null : inner[(comma + 1)..];
            string? val = lookup(name);
            if (val == null || val.Length == 0)
            {
                if (fallback == null)
                {
                    ok = false;
                    return "";
                }
                val = Substitute(fallback.Trim(), lookup, out bool fok);
                if (!fok)
                {
                    ok = false;
                    return "";
                }
            }
            else if (val.Contains("var(", StringComparison.OrdinalIgnoreCase))
            {
                val = Substitute(val, lookup, out bool vok);
                if (!vok)
                {
                    ok = false;
                    return "";
                }
            }
            sb.Append(val);
            i = j;
            idx = v.IndexOf("var(", i, StringComparison.OrdinalIgnoreCase);
        }
        sb.Append(v, i, v.Length - i);
        return sb.ToString();
    }

    private static int TopComma(string s)
    {
        int depth = 0;
        char q = '\0';
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (q != '\0')
            {
                if (c == '\\')
                    i++;
                else if (c == q)
                    q = '\0';
                continue;
            }
            if (c == '"' || c == '\'')
                q = c;
            else if (c == '(')
                depth++;
            else if (c == ')')
                depth--;
            else if (c == ',' && depth == 0)
                return i;
        }
        return -1;
    }

    /// <summary>Computed-value fix-ups: blockification, border widths of style none, overflow pairs, line-height numbers.</summary>
    private static void FixUp(ComputedStyle cs, ComputedStyle? parent, Element e, string? pseudo)
    {
        cs.OriginalDisplay = cs.Display;
        if (cs.BorderTopStyle is BorderStyle.None or BorderStyle.Hidden)
            cs.BorderTopWidth = 0;
        if (cs.BorderRightStyle is BorderStyle.None or BorderStyle.Hidden)
            cs.BorderRightWidth = 0;
        if (cs.BorderBottomStyle is BorderStyle.None or BorderStyle.Hidden)
            cs.BorderBottomWidth = 0;
        if (cs.BorderLeftStyle is BorderStyle.None or BorderStyle.Hidden)
            cs.BorderLeftWidth = 0;
        if (cs.OutlineStyle == BorderStyle.None)
            cs.OutlineWidth = 0;
        if (cs.LineHeight == -2)
            cs.LineHeight = cs.LineHeightNumber >= 0 ? cs.LineHeightNumber * cs.FontSize : -1;
        // overflow: visible/clip pairs with a scrolling axis
        bool xs = cs.OverflowX is Overflow.Hidden or Overflow.Scroll or Overflow.Auto, ys = cs.OverflowY is Overflow.Hidden or Overflow.Scroll or Overflow.Auto;
        if (xs && !ys)
            cs.OverflowY = cs.OverflowY == Overflow.Clip ? Overflow.Hidden : Overflow.Auto;
        else if (ys && !xs)
            cs.OverflowX = cs.OverflowX == Overflow.Clip ? Overflow.Hidden : Overflow.Auto;
        if (cs.Visibility == Visibility.Collapse)
            cs.Visibility = Visibility.Hidden;
        // blockification
        bool blockify = cs.IsAbsOrFixed || cs.Float != Float.None || (pseudo == null && e._parent is Document);
        if (!blockify && parent != null && pseudo is null or "before" or "after" && !cs.IsAbsOrFixed)
            blockify = parent.Display is Display.Flex or Display.InlineFlex or Display.Grid or Display.InlineGrid && !parent.WebkitBox;   // [dom-layout] -webkit-box does not blockify (Chrome)
        if (cs.IsAbsOrFixed)
            cs.Float = Float.None;
        if (blockify && cs.Display != Display.None)
            cs.Display = cs.Display switch
            {
                Display.Inline or Display.InlineBlock or Display.TableRow or Display.TableCell or Display.TableRowGroup or Display.TableHeaderGroup
                    or Display.TableFooterGroup or Display.TableCaption or Display.TableColumn or Display.TableColumnGroup => Display.Block,
                Display.InlineFlex => Display.Flex,
                Display.InlineGrid => Display.Grid,
                Display.InlineTable => Display.Table,
                Display.Contents when e._parent is Document => Display.Block,
                var d => d,
            };
        // a flex / grid container's z-index applies to its items even unpositioned (StackingContext handles it)
        // [dom-layout] list items keep display: list-item (a block container with a ::marker); tables keep their table
        // displays (Layout/TableLayout.cs); -webkit-box blockifies like flex
        if (cs.Display != Display.Flex && cs.Display != Display.InlineFlex)
            cs.WebkitBox = false;
    }

    // ── diffs ───────────────────────────────────────────────────────────────────

    internal static bool InheritedDiffers(ComputedStyle a, ComputedStyle b) =>
        a.Visibility != b.Visibility || a.Rtl != b.Rtl || a.Color != b.Color || !ReferenceEquals(a.TextShadow, b.TextShadow) && !ShadowsEqual(a.TextShadow, b.TextShadow)
        || a.Cursor != b.Cursor || a.PointerEvents != b.PointerEvents || a.ImageRendering != b.ImageRendering || a.UserSelect != b.UserSelect
        || !ReferenceEquals(a.FontFamily, b.FontFamily) && !a.FontFamily.SequenceEqual(b.FontFamily)
        || a.FontSize != b.FontSize || a.FontWeight != b.FontWeight || a.FontStyle != b.FontStyle || a.SmallCaps != b.SmallCaps || a.AllSmallCaps != b.AllSmallCaps || a.FontSmoothingAA != b.FontSmoothingAA || a.TabularNums != b.TabularNums
        || a.KerningNone != b.KerningNone || a.LineHeight != b.LineHeight || a.LineHeightNumber != b.LineHeightNumber || a.LetterSpacing != b.LetterSpacing
        || a.WordSpacing != b.WordSpacing || a.TextAlign != b.TextAlign || a.TextIndent != b.TextIndent || a.TextTransform != b.TextTransform
        || a.WhiteSpace != b.WhiteSpace || a.WordBreak != b.WordBreak || a.OverflowWrap != b.OverflowWrap || a.TextStrokeWidth != b.TextStrokeWidth
        || a.TextStrokeColor != b.TextStrokeColor || a.TextFillColor != b.TextFillColor || !a.TextUnderlineOffset.Equals(b.TextUnderlineOffset) || a.TabSize != b.TabSize || a.ListStyleType != b.ListStyleType
        || a.ScrollbarThumb != b.ScrollbarThumb || a.ScrollbarTrack != b.ScrollbarTrack || a.CaretColor != b.CaretColor || a.AccentColor != b.AccentColor
        // decorations and display (flex/grid parent → blockification) also propagate to children
        || a.TextDecorationLine != b.TextDecorationLine || a.Display != b.Display || !ReferenceEquals(a.Svg, b.Svg)
        || a.TextAnchor != b.TextAnchor || a.DominantBaseline != b.DominantBaseline
        // [dom-layout]
        || a.BorderCollapse != b.BorderCollapse || a.BorderSpacingH != b.BorderSpacingH || a.BorderSpacingV != b.BorderSpacingV
        || a.CaptionBottom != b.CaptionBottom || a.EmptyCellsHide != b.EmptyCellsHide || a.WritingMode != b.WritingMode || a.ListStyleInside != b.ListStyleInside;

    private static bool ShadowsEqual(Shadow[] a, Shadow[] b)
    {
        if (a.Length != b.Length)
            return false;
        for (int i = 0; i < a.Length; i++)
            if (a[i].X != b[i].X || a[i].Y != b[i].Y || a[i].Blur != b[i].Blur || a[i].Spread != b[i].Spread || a[i].Color != b[i].Color || a[i].Inset != b[i].Inset)
                return false;
        return true;
    }

    internal static bool CustomDiffers(CustomProps? a, CustomProps? b)
    {
        if (ReferenceEquals(a, b))
            return false;
        if (a == null || b == null)
            return true;
        if (ReferenceEquals(a.Parent, b.Parent))
        {
            if (a.Own.Count != b.Own.Count)
                return true;
            foreach (var kv in a.Own)
            if (!b.Own.TryGetValue(kv.Key, out var v) || v != kv.Value)
                return true;
            return false;
        }
        var da = a.All().ToDictionary(k => k.Key, k => k.Value);
        int n = 0;
        foreach (var kv in b.All())
        {
            n++;
            if (!da.TryGetValue(kv.Key, out var v) || v != kv.Value)
                return true;
        }
        return n != da.Count;
    }

    internal static bool LayoutDiffers(ComputedStyle a, ComputedStyle b) =>
        a.Display != b.Display || a.Position != b.Position || a.Top != b.Top || a.Right != b.Right || a.Bottom != b.Bottom || a.Left != b.Left
        || a.Width != b.Width || a.Height != b.Height || a.MinWidth != b.MinWidth || a.MinHeight != b.MinHeight || a.MaxWidth != b.MaxWidth || a.MaxHeight != b.MaxHeight
        || a.MarginTop != b.MarginTop || a.MarginRight != b.MarginRight || a.MarginBottom != b.MarginBottom || a.MarginLeft != b.MarginLeft
        || a.PaddingTop != b.PaddingTop || a.PaddingRight != b.PaddingRight || a.PaddingBottom != b.PaddingBottom || a.PaddingLeft != b.PaddingLeft
        || a.BorderTopWidth != b.BorderTopWidth || a.BorderRightWidth != b.BorderRightWidth || a.BorderBottomWidth != b.BorderBottomWidth || a.BorderLeftWidth != b.BorderLeftWidth
        || a.BoxSizing != b.BoxSizing || a.Float != b.Float || a.OverflowX != b.OverflowX || a.OverflowY != b.OverflowY
        || a.FlexDirection != b.FlexDirection || a.FlexWrap != b.FlexWrap || a.JustifyContent != b.JustifyContent || a.AlignItems != b.AlignItems
        || a.AlignSelf != b.AlignSelf || a.AlignContent != b.AlignContent || a.JustifyItems != b.JustifyItems || a.JustifySelf != b.JustifySelf
        || a.FlexGrow != b.FlexGrow || a.FlexShrink != b.FlexShrink || a.FlexBasis != b.FlexBasis || a.Order != b.Order || a.RowGap != b.RowGap || a.ColumnGap != b.ColumnGap
        || !ReferenceEquals(a.GridTemplateColumns, b.GridTemplateColumns) || !ReferenceEquals(a.GridTemplateRows, b.GridTemplateRows)
        || !ReferenceEquals(a.GridAutoColumns, b.GridAutoColumns) || !ReferenceEquals(a.GridAutoRows, b.GridAutoRows) || a.GridAutoFlow != b.GridAutoFlow
        || !a.GridColumnStart.Equals(b.GridColumnStart) || !a.GridColumnEnd.Equals(b.GridColumnEnd) || !a.GridRowStart.Equals(b.GridRowStart) || !a.GridRowEnd.Equals(b.GridRowEnd)
        || a.VerticalAlign != b.VerticalAlign || a.VerticalAlignLen != b.VerticalAlignLen || a.AspectRatio != b.AspectRatio || a.AspectRatioAuto != b.AspectRatioAuto
        || InheritedDiffers(a, b) && (a.FontSize != b.FontSize || !a.FontFamily.SequenceEqual(b.FontFamily) || a.FontWeight != b.FontWeight || a.FontStyle != b.FontStyle
            || a.LineHeight != b.LineHeight || a.LetterSpacing != b.LetterSpacing || a.WordSpacing != b.WordSpacing || a.TextAlign != b.TextAlign
            || a.TextTransform != b.TextTransform || a.WhiteSpace != b.WhiteSpace || a.TextIndent != b.TextIndent || a.SmallCaps != b.SmallCaps || a.AllSmallCaps != b.AllSmallCaps
            || a.TabularNums != b.TabularNums || a.BalancesLines != b.BalancesLines || a.WordBreak != b.WordBreak || a.OverflowWrap != b.OverflowWrap)
        || a.LineClamp != b.LineClamp || a.TextOverflow != b.TextOverflow || a.ScrollbarWidth != b.ScrollbarWidth || a.ObjectFit != b.ObjectFit
        || !ReferenceEquals(a.Content, b.Content) && (a.Content == null || b.Content == null || !ContentEquals(a.Content, b.Content))
        || a.Appearance != b.Appearance
        // [dom-layout] tables, floats, multi-column, containers, writing modes, lists, counters, -webkit-box
        || a.BorderCollapse != b.BorderCollapse || a.BorderSpacingH != b.BorderSpacingH || a.BorderSpacingV != b.BorderSpacingV || a.CaptionBottom != b.CaptionBottom
        || a.TableLayoutFixed != b.TableLayoutFixed || a.Clear != b.Clear || a.ColumnCount != b.ColumnCount || a.ColumnWidth != b.ColumnWidth
        || a.ColumnSpanAll != b.ColumnSpanAll || a.ColumnFillAuto != b.ColumnFillAuto || a.BreakInsideAvoid != b.BreakInsideAvoid
        || a.ContainerType != b.ContainerType || a.Contain != b.Contain || a.WritingMode != b.WritingMode || a.ListStyleInside != b.ListStyleInside || a.ListStyleType != b.ListStyleType
        || a.BoxDecorationClone != b.BoxDecorationClone || a.WebkitBox != b.WebkitBox || a.WebkitBoxVertical != b.WebkitBoxVertical
        || !ReferenceEquals(a.CounterReset, b.CounterReset) || !ReferenceEquals(a.CounterIncrement, b.CounterIncrement) || !ReferenceEquals(a.CounterSet, b.CounterSet);

    private static bool ContentEquals(ContentValue a, ContentValue b) => a.None == b.None && a.Parts.Count == b.Parts.Count && a.Parts.Zip(b.Parts).All(p => Equals(p.First, p.Second));

    // ── computed style access (getComputedStyle, layout) ─────────────────────────

    /// <summary>The up-to-date computed style of a connected element (flushes pending restyles).</summary>
    internal static ComputedStyle? Of(Element e, string? pseudo = null)
    {
        var doc = e.OwnerDocOrSelf();
        if (e._connected)
            Update(doc);
        var st = e._st;
        if (st?.Style == null)
        {
            // detached element: compute standalone (parent chain styles if any)
            st = St(e);
            var rules = RulesOf(doc);
            ComputedStyle? parent = e._parent is Element pe ? Of(pe) : null;
            ComputeElement(e, st, parent, rules, new ComputeCtx { VpW = DOM.ViewportWidth, VpH = DOM.ViewportHeight, Dpr = DOM.DevicePixelRatio });
        }
        if (pseudo == null)
            return st.Style;
        var key = pseudo.TrimStart(':');
        return st.Pseudo != null && st.Pseudo.TryGetValue(key, out var p) ? p : null;
    }
}
