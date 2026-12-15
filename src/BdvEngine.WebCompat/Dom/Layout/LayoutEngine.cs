using BdvEngine.Dom.Css;

namespace BdvEngine.Dom.Layout;

/// <summary>
/// CSS layout: box tree construction, block / inline / flex / grid / positioned layout, invalidation and caching.
/// Coordinates are CSS px; every box's (X, Y) is its border-box origin relative to its parent box's border box.
/// </summary>
internal static partial class LayoutEngine
{
    internal static int LayoutCount, BoxesLaidOut;   // stats
    private static bool _anyDirty = true;
    private static float _vw = -1, _vh = -1;

    // ── invalidation ─────────────────────────────────────────────────────────────
    //
    // A change flags its box (NeedsLayout / TreeDirty / IntrinsicDirty) and the ancestors (ChildNeedsLayout) up to the first
    // out-of-flow box: absolutely / fixed positioned boxes never affect their parent's layout, so they are RELAYOUT ROOTS
    // that Flush lays out on their own (with their containing block's current geometry). A HUD whose text changes inside
    // absolutely positioned panels therefore lays out only those panels.

    private static readonly List<LayoutBox> _roots = new(), _rootScratch = new();

    private static void RegisterRoot(LayoutBox b)
    {
        _anyDirty = true;
        if (b.IsRelayoutRoot)
            return;
        b.IsRelayoutRoot = true;
        _roots.Add(b);
    }

    /// <summary>Flag the ancestors of <paramref name="from"/> (whose own flags are set) as having a dirty descendant.</summary>
    private static void MarkUp(LayoutBox? from, bool intrinsic)
    {
        _anyDirty = true;
        for (var x = from; x != null; x = x.Parent)
        {
            if (x.OutOfFlow && x.Parent != null)
            {
                RegisterRoot(x);
                return;
            }
            var p = x.Parent;
            if (p == null)
                return;
            bool already = p.ChildNeedsLayout && (!intrinsic || p.IntrinsicDirty);
            p.ChildNeedsLayout = true;
            p.HasMeasure = false;
            if (intrinsic)
                p.IntrinsicDirty = true;
            if (already)
                return;
        }
    }

    /// <summary>The nearest box of the element or its ancestors.</summary>
    private static LayoutBox? BoxOf(Node? n)
    {
        for (; n != null; n = n._parent)
            if (n is Element e && e._box != null)
                return e._box;
        return null;
    }

    private static void Dirty(Element e, bool tree, bool intrinsic = true)
    {
        _anyDirty = true;
        var b = e._box;
        if (b != null)
        {
            b.NeedsLayout = true;
            b.HasMeasure = false;
            if (tree)
                b.TreeDirty = true;
            if (intrinsic)
                b.IntrinsicDirty = true;
            MarkUp(b, intrinsic);
        }
        else
        {
            var pb = BoxOf(e._parent);
            if (pb != null)
            {
                pb.NeedsLayout = true;
                pb.TreeDirty = true;
                pb.IntrinsicDirty = true;
                pb.HasMeasure = false;
                MarkUp(pb, true);
            }
        }
    }

    public static void ChildrenChanged(Node parent)
    {
        _anyDirty = true;
        Counters.Invalidate();   // [dom-layout]
        if (parent is Element e)
            Dirty(e, tree: true);
        else if (parent is Document d)
            Dirty(d.documentElement, tree: true);
    }

    public static void TextChanged(Text t)
    {
        _anyDirty = true;
        if (t.LayoutCache is LayoutBox tb && tb.Parent != null)
        {
            tb.NeedsLayout = true;
            tb.IntrinsicDirty = true;
            MarkUp(tb, true);
        }
        // (a ::first-letter box takes its letter from this text: rebuild the parent's boxes)
        if (t._parent is Element pe)
            Dirty(pe, tree: pe._st?.Pseudo?.ContainsKey("first-letter") == true);
    }

    public static void ContentChanged(Element el, bool sizeMayChange)
    {
        // [perf-dom] an inline <svg>'s content (not its size): its raster is refreshed in place before the next frame
        if (!sizeMayChange && el is SVGSVGElement && Paint.Painter.SvgContentChanged(el._box))
            return;
        _anyDirty = true;
        if (sizeMayChange)
            Dirty(el, tree: false);
        Paint.Painter.Invalidate(el._box);
    }

    /// <summary>A style recalc is pending for <paramref name="e"/>: layout must run after it (it decides how much).</summary>
    public static void StyleInvalidated(Element e) => _anyDirty = true;

    /// <summary>The element's computed style changed in a layout-affecting way (or appeared, or its pseudo-element boxes
    /// changed shape).</summary>
    public static void StyleChanged(Element e, bool created, bool pseudoTree = false)
    {
        _anyDirty = true;
        if (Counters.Used)
            Counters.Invalidate();   // [dom-layout]
        var b = e._box;
        var cs = e._st?.Style;
        if (b != null && cs != null)
        {
            bool treeChange = b.Style == null || b.Style.Display != cs.Display || b.Style.Position != cs.Position || b.Style.Float != cs.Float || pseudoTree;
            bool parentTree = b.Style == null || b.Style.Display != cs.Display || b.Style.Position != cs.Position || b.Style.Float != cs.Float;
            Dirty(e, tree: treeChange);
            if (parentTree)
            {
                var pb = BoxOf(e._parent);
                if (pb != null)
                {
                    pb.TreeDirty = true;
                    pb.NeedsLayout = true;
                    pb.HasMeasure = false;
                    MarkUp(pb, true);
                }
            }
        }
        else
            Dirty(e, tree: true);
    }

    /// <summary>The element's computed style object changed: point its boxes (and the text / anonymous / pseudo-element
    /// boxes that take their style from it) at the new style, and repaint. Layout-affecting changes were flagged by
    /// <see cref="StyleChanged"/>.</summary>
    internal static void SyncStyle(Element e) => SyncStyle(e, paint: true);

    /// <summary>[perf-dom] <paramref name="paint"/> false: the caller updates the painted output itself (a composited
    /// opacity change patched into the display list, <see cref="Paint.Painter.PatchOpacity"/>).</summary>
    internal static void SyncStyle(Element e, bool paint)
    {
        var b = e._box;
        var st = e._st;
        if (b == null || st?.Style == null || !b.Rendered)
            return;
        var cs = st.Style;
        if (!ReferenceEquals(b.Style, cs))
        {
            var old = b.Style;
            b.Style = cs;
            if (old != null && Paint.Painter.StructureDiffers(old, cs))
                Paint.Painter.StructureChanged(b);
            foreach (var c in b.Children)
                SyncInheritingChild(c, cs);
        }
        SyncPseudo(b.BeforeBox, st, "before");
        SyncPseudo(b.AfterBox, st, "after");
        SyncPseudo(b.FirstLetterBox, st, "first-letter");
        if (paint)
            Paint.Painter.Invalidate(b);
    }

    private static void SyncInheritingChild(LayoutBox c, ComputedStyle cs)
    {
        if (c.TextNode != null || (c.GeneratedText != null && c.Kind == BoxKind.Text))
        {
            c.Style = cs;
            return;
        }
        if (!c.Anonymous || c.Element != null || c.Pseudo != null)
            return;
        var old = c.Style;
        var a = AnonStyle(cs);
        if (c.Role != TableRole.None && old != null)
        {
            a.Display = old.Display;
            a.OriginalDisplay = old.Display;
        }   // [dom-layout] anonymous table parts
        c.Style = a;
        if (old == null || StyleEngine.LayoutDiffers(old, a))
        {
            c.NeedsLayout = true;
            c.IntrinsicDirty = true;
            c.HasMeasure = false;
        }
        foreach (var k in c.Children)
            if (k.TextNode != null || (k.GeneratedText != null && k.Kind == BoxKind.Text))
                k.Style = a;
            else if (c.Role != TableRole.None)
                SyncInheritingChild(k, a);
        Paint.Painter.Invalidate(c);
    }

    private static void SyncPseudo(LayoutBox? pb, ElementState st, string which)
    {
        if (pb == null || st.Pseudo == null || !st.Pseudo.TryGetValue(which, out var pcs) || ReferenceEquals(pb.Style, pcs))
            return;
        var old = pb.Style;
        pb.Style = pcs;
        foreach (var c in pb.Children)
            SyncInheritingChild(c, pcs);
        if (old != null && StyleEngine.LayoutDiffers(old, pcs))
        {
            pb.NeedsLayout = true;
            pb.IntrinsicDirty = true;
            pb.HasMeasure = false;
            MarkUp(pb, true);
        }
        if (old != null && Paint.Painter.StructureDiffers(old, pcs))
            Paint.Painter.StructureChanged(pb);
        Paint.Painter.Invalidate(pb);
    }

    /// <summary>[dom-fixes] Something outside the current layout pass needs layout (Counters rebuilt boxes elsewhere).</summary>
    internal static void MarkAnyDirty() => _anyDirty = true;

    public static void ViewportChanged(Document d)
    {
        _anyDirty = true;
        Dirty(d.documentElement, tree: false);
        Paint.Painter.InvalidateAll();
    }
    public static void FontsChanged()
    {
        _anyDirty = true;
        Typography.TextShaper.Clear();
        Dirty(DOM.document.documentElement, tree: true);
        MarkAllDirty(DOM.document.documentElement._box);
    }

    private static void MarkAllDirty(LayoutBox? b)
    {
        if (b == null)
            return;
        b.NeedsLayout = true;
        b.ChildNeedsLayout = true;
        b.IntrinsicDirty = true;
        b.TreeDirty = true;
        b.HasMeasure = false;
        foreach (var c in b.Children)
            MarkAllDirty(c);
    }

    // ── flush ────────────────────────────────────────────────────────────────────

    /// <summary>Style + layout now (geometry queries and the painter call this).</summary>
    public static void Flush(Document doc)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        long st0 = Prof.T();
        StyleEngine.Update(doc);
        Prof.Add("style.update", st0);
        DOM.lastStyleMs = sw.Elapsed.TotalMilliseconds;
        float vw = DOM.ViewportWidth, vh = DOM.ViewportHeight;
        if (vw != _vw || vh != _vh)
        {
            _vw = vw;
            _vh = vh;
            _anyDirty = true;
            var hb = doc.documentElement._box;
            if (hb != null)
            {
                hb.NeedsLayout = true;
                hb.ChildNeedsLayout = true;
            }
        }
        if (!_anyDirty && doc.documentElement._box != null)
        {
            DOM.lastLayoutMs = 0;
            return;
        }
        var t1 = sw.Elapsed.TotalMilliseconds;
        _anyDirty = false;
        LayoutCount++;
        long pt = Prof.T();
        LayoutRoot(doc, vw, vh);
        ProcessRoots(doc, vw, vh);
        // [dom-layout] container queries: containers whose size changed restyle their subtree and the document lays out
        // again (Chrome interleaves style and layout the same way within a frame)
        for (int cq = 0; cq < 4 && ContainerQuery.Revalidate(); cq++)
        {
            StyleEngine.Update(doc);
            LayoutRoot(doc, vw, vh);
            ProcessRoots(doc, vw, vh);
        }
        ClampDeferredScroll();   // [dom-layout] scrollers laid out while measuring keep their offset until now
        UpdateSticky();   // [dom-layout] sticky offsets follow the new geometry
        Prof.Add("layout.total", pt);
        DOM.lastLayoutMs = sw.Elapsed.TotalMilliseconds - t1;
    }

    private static void LayoutRoot(Document doc, float vw, float vh)
    {
        // [dom-layout] a new pass: out-of-flow boxes walked by an earlier BuildTree may have been marked since. Cleared again
        // after the pass so the set never keeps a removed tree alive for the GC to trace (the _parked lesson).
        _builtOof.Clear();
        try
        {
            LayoutRootPass(doc, vw, vh);
        }
        finally { _builtOof.Clear(); }
    }

    private static void LayoutRootPass(Document doc, float vw, float vh)
    {
        var html = doc.documentElement;
        var root = BuildBox(html, null);
        if (root == null)
            return;
        root.Parent = null;
        Counters.Ensure(doc);   // [dom-layout] counter values first: they shape generated text and markers
        if (!(root.TreeDirty || root.NeedsLayout || root.ChildNeedsLayout))
            return;
        long pt = Prof.T();
        BuildTree(root);
        // [dom-layout] the tree just met its first counters / list items: compute them and regenerate what they shape
        if (Counters.Pending)
        {
            Counters.Ensure(doc);
            BuildTree(root);
        }
        Prof.Add("layout.buildTree", pt);
        // the root box: the initial containing block is the viewport
        var c = new LayoutConstraint(vw, vw, vh);
        int before = BoxesLaidOut;
        LayoutBlockLevel(root, c, inFlowBlock: true);
        root.X = root.MarginLeft;
        root.Y = root.MarginTop;
        ApplyRelative(root, vw, vh);
        root.X += root.RelX;
        root.Y += root.RelY;
        if (BoxesLaidOut != before)
            LayoutOutOfFlow(root, isRoot: true);
        FlushDeferredFixed(root);
    }

    /// <summary>Lay out the dirty out-of-flow boxes whose containing block did not need layout (outermost first).</summary>
    private static void ProcessRoots(Document doc, float vw, float vh)
    {
        for (int pass = 0; pass < 4; pass++)
        {
            if (_parked.Count > 0)
                Unpark(doc);
            if (_roots.Count == 0)
                break;
            _rootScratch.Clear();
            _rootScratch.AddRange(_roots);
            _roots.Clear();
            foreach (var r in _rootScratch)
                r.IsRelayoutRoot = false;
            if (_rootScratch.Count > 1)
                _rootScratch.Sort((a, b) => Depth(a).CompareTo(Depth(b)));
            var html = doc.documentElement._box;
            bool full = false;
            foreach (var r in _rootScratch)
            {
                if (!(r.NeedsLayout || r.ChildNeedsLayout || r.TreeDirty))
                    continue;   // an outer layout already did it
                // (inside a display: none subtree: kept for when it shows again — its flags stay set, so a later change below
                // stops marking at it and would never register it again: a window restored from minimised kept its old boxes)
                // only boxes still in this document: a removed tree parked here stayed reachable from this static set until the
                // next layout, so every GC in between traced the whole dead tree (list2k mount 2.1 → 2.7 ms in check_dom_components)
                if (!Attached(r, html))
                {
                    var pe = r.Element ?? r.PseudoOwner;
                    if (pe is { _connected: true } && ReferenceEquals(pe.ownerDocument, doc))
                        _parked.Add(r);
                    continue;
                }
                if (!r.OutOfFlow)
                {
                    MarkUpAll(r);
                    full = true;
                    continue;
                }   // no longer out of flow: its parent must lay out
                BuildTree(r);
                // [dom-fixes] the subtree just met the document's first list items / counters (Counters.Used turned on while
                // building it): compute them and rebuild what they shape — the out-of-flow root (a Veil window) is laid out
                // here, not by LayoutRoot, so without this its new lists had no ::marker until a later full layout
                if (Counters.Pending)
                {
                    Counters.Ensure(doc);
                    BuildTree(r);
                }
                var (cb, isRoot) = ContainingBlockOf(r);
                float ox = r.X, oy = r.Y, ow = r.W, oh = r.H;
                LayoutAbsolute(r, cb, isRoot);
                if (r.X != ox || r.Y != oy || r.W != ow || r.H != oh)
                    for (var a = ChainUp(r); a != null; a = ChainUp(a))   // [scroll] the scroller whose content it is in
                        if (a.IsScroller)
                        {
                            ComputeScrollExtent(a);
                            break;
                        }
            }
            FlushDeferredFixed(html);
            if (full)
                LayoutRoot(doc, vw, vh);
        }
    }

    /// <summary>Dirty relayout roots met inside a hidden (display: none) subtree, laid out once it is rendered again.</summary>
    private static readonly HashSet<LayoutBox> _parked = new();
    private static readonly List<LayoutBox> _parkScratch = new();

    private static void Unpark(Document doc)
    {
        var html = doc.documentElement._box;
        _parkScratch.Clear();
        _parkScratch.AddRange(_parked);
        foreach (var b in _parkScratch)
        {
            var el = b.Element ?? b.PseudoOwner;
            bool live = el is { _connected: true } && ReferenceEquals(el.ownerDocument, doc) && (b.Element == null || ReferenceEquals(b.Element._box, b));
            if (!live || !(b.NeedsLayout || b.ChildNeedsLayout || b.TreeDirty))
            {
                _parked.Remove(b);
                continue;
            }
            if (!Attached(b, html))
                continue;
            _parked.Remove(b);
            RegisterRoot(b);
        }
    }

    private static int Depth(LayoutBox b)
    {
        int d = 0;
        for (var p = b.Parent; p != null; p = p.Parent)
            d++;
        return d;
    }

    internal static bool AttachedTo(LayoutBox b, LayoutBox? root) => Attached(b, root);

    private static bool Attached(LayoutBox b, LayoutBox? root)
    {
        for (var p = b; p != null; p = p.Parent)
        {
            if (!p.Rendered)
                return false;
            if (p.Parent == null)
                return ReferenceEquals(p, root);
        }
        return false;
    }

    private static void MarkUpAll(LayoutBox b)
    {
        for (var p = b.Parent; p != null; p = p.Parent)
        {
            p.ChildNeedsLayout = true;
            p.IntrinsicDirty = true;
            p.HasMeasure = false;
        }
    }

    /// <summary>The box an out-of-flow box is positioned against (as <see cref="LayoutOutOfFlow"/> assigns them).</summary>
    internal static (LayoutBox cb, bool isRoot) ContainingBlockOf(LayoutBox ab)
    {
        bool fixedPos = ab.Style.Position == Position.Fixed;
        LayoutBox? last = ab;
        for (var a = ab.Parent; a != null; a = a.Parent)
        {
            last = a;
            if (a.Parent == null)
                return (a, true);
            if (fixedPos)
            {
                if (a.Style.ContainsFixed)
                    return (a, false);
                continue;
            }
            if (IsContainingBlock(a) && a.Kind != BoxKind.Inline)
                return (a, false);
        }
        return (last!, true);
    }

    /// <summary>[scroll] The next box up <paramref name="b"/>'s containing-block chain — the chain whose scroll offsets and
    /// sticky offsets move it (Blink's containing-block chain, which scroll chaining and the scroll-container lookup follow
    /// too): the parent of an in-flow box, the containing block of an absolutely positioned / fixed box (skipping the boxes
    /// between), null for a fixed box on the viewport (no scroller moves it).</summary>
    internal static LayoutBox? ChainUp(LayoutBox b)
    {
        if (!b.OutOfFlow || b.Parent == null || b.Kind is BoxKind.Text or BoxKind.Break)
            return b.Parent;
        var (cb, isRoot) = ContainingBlockOf(b);
        return isRoot && b.Style.Position == Position.Fixed ? null : cb;
    }

    /// <summary>[scroll] Is <paramref name="b"/> in the scrolled content of <paramref name="sc"/> (an ancestor box): does
    /// <paramref name="sc"/> lie on b's containing-block chain? An absolutely positioned box whose containing block is above the
    /// scroller, or a fixed box contained above it, is not (Chrome: it neither scrolls with it nor adds to its overflow).</summary>
    internal static bool InScrolledContent(LayoutBox b, LayoutBox sc)
    {
        var a = b;
        while (a != null && a != sc)
        {
            if (!a.OutOfFlow || a.Kind is BoxKind.Text or BoxKind.Break)
            {
                a = a.Parent;
                continue;
            }
            var up = ChainUp(a);
            if (up == null)
                return false;
            for (var q = a.Parent; q != up; q = q.Parent)   // (the boxes the chain skips: sc among them → outside its content)
                if (q == null || q == sc)
                    return false;
            a = up;
        }
        return a != null;
    }

    /// <summary>Is the document's layout up to date?</summary>
    internal static bool IsClean => !_anyDirty;

    // ── box tree construction ────────────────────────────────────────────────────

    private static ComputedStyle? StyleOf(Element e) => e._st?.Style;

    /// <summary>The element's principal box (created / refreshed), or null when it generates none.</summary>
    private static LayoutBox? BuildBox(Element e, LayoutBox? parent)
    {
        var cs = StyleOf(e);
        if (cs == null || cs.Display == Display.None || (e is HTMLElement h && h._local is "script" or "style" or "head" or "template"))
        {
            if (e._box != null)
            {
                e._box.Rendered = false;
                e._box = null;
                // [restart] display: none cancels the subtree's CSS animations (they restart when it is rendered again)
                if (cs != null && cs.Display == Display.None)
                    Css.Animations.StoppedRendering(e);
            }
            return null;
        }
        var b = e._box ??= new LayoutBox { Element = e };
        b.Rendered = true;
        if (cs.Display == Display.ListItem || cs.CounterReset != null || cs.CounterIncrement != null || cs.CounterSet != null
            || e._st?.Pseudo != null && (e._st.Pseudo.TryGetValue("before", out var pb0) && Counters.HasCounters(pb0) || e._st.Pseudo.TryGetValue("after", out var pa0) && Counters.HasCounters(pa0)))
        {
            if (!Counters.Used)
            {
                Counters.Used = true;
                Counters.Invalidate();
            }
        }   // [dom-layout] counters / list markers
        if (!ReferenceEquals(b.Style, cs))
        {
            var old = b.Style;
            b.Style = cs;
            if (old == null || StyleEngine.LayoutDiffers(old, cs))
            {
                b.NeedsLayout = true;
                b.IntrinsicDirty = true;
            }
        }
        b.Kind = KindOf(e, cs);
        b.Role = b.Kind == BoxKind.Replaced ? TableRole.None : RoleOf(cs.Display);
        b.InlineLevel = cs.IsInlineLevel && !cs.IsAbsOrFixed;
        b.OutOfFlow = cs.IsAbsOrFixed;
        b.Parent = parent;
        if (cs.Position == Position.Sticky)
            RegisterSticky(b);   // [dom-layout]
        return b;
    }

    private static BoxKind KindOf(Element e, ComputedStyle cs)
    {
        if (IsReplaced(e))
            return BoxKind.Replaced;
        if (e is HTMLBRElement)
            return BoxKind.Break;
        switch (cs.Display)
        {
            case Display.Inline:
                return e is HTMLButtonElement ? BoxKind.Block : BoxKind.Inline;
            case Display.Flex:
            case Display.InlineFlex:
                return cs.WebkitBox && IsLineClampBox(cs) ? BoxKind.Block : BoxKind.Flex;
            case Display.Grid:
            case Display.InlineGrid:
                return BoxKind.Grid;
            default:
                return KindOfDisplay(cs.Display);
        }
    }

    /// <summary>[dom-layout] Box kinds of the table displays (cells and captions are block containers).</summary>
    private static BoxKind KindOfDisplay(Display d) => d switch
    {
        Display.Table or Display.InlineTable => BoxKind.Table,
        Display.TableRowGroup or Display.TableHeaderGroup or Display.TableFooterGroup => BoxKind.TableSection,
        Display.TableRow => BoxKind.TableRow,
        Display.TableColumn or Display.TableColumnGroup => BoxKind.TableColumn,
        _ => BoxKind.Block,
    };

    /// <summary>[dom-layout] display: -webkit-box with -webkit-box-orient: vertical and -webkit-line-clamp lays out as a
    /// block container whose lines are clamped (Blink's IsDeprecatedWebkitBoxWithVerticalLineClamp).</summary>
    internal static bool IsLineClampBox(ComputedStyle cs) => cs.WebkitBox && cs.WebkitBoxVertical && cs.LineClamp > 0;

    internal static bool IsReplaced(Element e) => e is HTMLImageElement or HTMLCanvasElement or HTMLWebViewElement or SVGSVGElement or HTMLSelectElement or HTMLTextAreaElement
        || (e is HTMLInputElement i && i.type != "hidden");

    private static LayoutBox TextBox(Text t, LayoutBox parent)
    {
        var tb = t.LayoutCache as LayoutBox;
        if (tb == null)
        {
            tb = new LayoutBox { TextNode = t, Kind = BoxKind.Text, InlineLevel = true };
            t.LayoutCache = tb;
        }
        tb.Style = parent.Style;
        tb.Parent = parent;
        tb.TextSkip = 0;
        return tb;
    }

    private static LayoutBox? PseudoBox(Element e, LayoutBox owner, string which)
    {
        var st = e._st;
        if (st?.Pseudo == null || !st.Pseudo.TryGetValue(which, out var pcs) || pcs.Display == Display.None)
            return null;
        if (pcs.Content == null || pcs.Content.None)
            return null;
        var key = which == "before" ? owner.BeforeBox : owner.AfterBox;
        var pb = key ?? new LayoutBox { Element = null, Pseudo = which, PseudoOwner = e };
        if (which == "before")
            owner.BeforeBox = pb;
        else
            owner.AfterBox = pb;
        if (!ReferenceEquals(pb.Style, pcs))
        {
            pb.NeedsLayout = true;
            pb.IntrinsicDirty = true;
        }
        pb.Style = pcs;
        pb.Kind = pcs.Display switch
        {
            Display.Flex or Display.InlineFlex => pcs.WebkitBox && IsLineClampBox(pcs) ? BoxKind.Block : BoxKind.Flex,
            Display.Grid or Display.InlineGrid => BoxKind.Grid,
            Display.Inline => BoxKind.Inline,
            var d => KindOfDisplay(d)
        };
        pb.Role = RoleOf(pcs.Display);
        pb.InlineLevel = pcs.IsInlineLevel && !pcs.IsAbsOrFixed;
        pb.OutOfFlow = pcs.IsAbsOrFixed;
        pb.Parent = owner;
        // generated content: one text child (images in content are not supported yet); [dom-layout] counters resolved
        var text = Counters.ContentText(e, pcs, which);
        pb.Children.Clear();
        if (text.Length > 0)
        {
            var gt = pb.GeneratedTextBox ??= new LayoutBox { Kind = BoxKind.Text, InlineLevel = true, Anonymous = true };
            if (gt.GeneratedText != text)
            {
                gt.GeneratedText = text;
                gt.NeedsLayout = true;
                gt.IntrinsicDirty = true;
                pb.NeedsLayout = true;
                pb.IntrinsicDirty = true;
            }
            gt.Style = pcs;
            gt.Parent = pb;
            if (pb.Kind is BoxKind.Flex or BoxKind.Grid)
                pb.Children.Add(Anon(pb, new List<LayoutBox> { gt }));
            else
                pb.Children.Add(gt);
        }
        pb.TreeDirty = false;
        return pb;
    }

    /// <summary>[css] ::first-letter of a block container: the first letter (with the punctuation before it) of its first
    /// in-flow text goes into an inline box styled by the pseudo-element (a drop cap: `.who::first-letter { font-family:
    /// 'UnifrakturMaguntia'; font-size: 34px }`); the text box starts after it. Only the container's own first text is
    /// split (not text inside a first inline child element).</summary>
    private static void FirstLetter(LayoutBox b, List<LayoutBox> raw)
    {
        var st = b.Element?._st;
        if (b.Kind != BoxKind.Block || st?.Pseudo == null || !st.Pseudo.TryGetValue("first-letter", out var pcs) || pcs.Display == Display.None)
        {
            b.FirstLetterBox = null;
            return;
        }
        for (int i = 0; i < raw.Count; i++)
        {
            var c = raw[i];
            if (c.OutOfFlow)
                continue;
            if (c.TextNode == null)
                break;
            string s = c.TextNode._data;
            int k = 0;
            while (k < s.Length && s[k] is ' ' or '\t' or '\n' or '\r' or '\f')
                k++;
            if (k == s.Length)
                continue;
            int j = k;
            while (j < s.Length && char.IsPunctuation(s[j]))
                j++;
            if (j < s.Length)
                j += char.IsSurrogatePair(s, j) ? 2 : 1;
            var fl = b.FirstLetterBox ??= new LayoutBox { Element = null, Pseudo = "first-letter", PseudoOwner = b.Element };
            if (!ReferenceEquals(fl.Style, pcs))
            {
                fl.NeedsLayout = true;
                fl.IntrinsicDirty = true;
            }
            fl.Style = pcs;
            fl.OutOfFlow = false;
            fl.Parent = b;
            // [dom-layout] a floated ::first-letter (a drop cap) is a float block holding the letter
            if (pcs.Float != Float.None)
            {
                fl.Kind = BoxKind.Block;
                fl.InlineLevel = false;
            }
            else
            {
                fl.Kind = BoxKind.Inline;
                fl.InlineLevel = true;
            }
            string letter = s[k..j];
            var gt = fl.GeneratedTextBox ??= new LayoutBox { Kind = BoxKind.Text, InlineLevel = true, Anonymous = true };
            if (gt.GeneratedText != letter)
            {
                gt.GeneratedText = letter;
                gt.NeedsLayout = true;
                gt.IntrinsicDirty = true;
                fl.NeedsLayout = true;
                fl.IntrinsicDirty = true;
            }
            gt.Style = pcs;
            gt.Parent = fl;
            fl.Children.Clear();
            fl.Children.Add(gt);
            fl.TreeDirty = false;
            c.TextSkip = j;
            raw.Insert(i, fl);
            return;
        }
        b.FirstLetterBox = null;
    }

    /// <summary>[dom-layout] The out-of-flow boxes this layout pass's <see cref="BuildTree"/> has walked, so one laid out without
    /// having been walked builds its boxes first (see LayoutAbsolute). A set of the (few) out-of-flow boxes, not a stamp on
    /// every box: a field on LayoutBox put check_dom_components' list2k mount into its slow GC mode (2.8 → 3.5–4.4 ms).</summary>
    private static readonly HashSet<LayoutBox> _builtOof = new(ReferenceEqualityComparer.Instance);

    /// <summary>[dom-layout] Build the boxes of an out-of-flow box an outer layout reached before this pass's BuildTree did
    /// (as <see cref="ProcessRoots"/> would).</summary>
    internal static void BuildRelayoutRoot(LayoutBox r)
    {
        BuildTree(r);
        if (Counters.Pending && r.Element?.ownerDocument is Document d)
        {
            Counters.Ensure(d);
            BuildTree(r);
        }
    }

    /// <summary>Rebuild the children of dirty boxes (recursively).</summary>
    private static void BuildTree(LayoutBox b)
    {
        if (b.OutOfFlow)
            _builtOof.Add(b);
        if (b.TreeDirty && b.Element != null)
        {
            b.TreeDirty = false;
            b.NeedsLayout = true;
            b.IntrinsicDirty = true;
            b.HasMeasure = false;
            bool hadBoxes = HasElementBoxes(b);
            var raw = new List<LayoutBox>();
            if (PseudoBox(b.Element, b, "before") is { } bb)
                raw.Add(bb);
            else
                b.BeforeBox = null;
            MarkerFor(b, raw);   // [dom-layout] ::marker (Layout/Markers.cs)
            if (!(b.Kind == BoxKind.Replaced))
                CollectChildren(b.Element, b, raw);
            FirstLetter(b, raw);
            if (PseudoBox(b.Element, b, "after") is { } ab)
                raw.Add(ab);
            else
                b.AfterBox = null;
            b.Children.Clear();
            Arrange(b, raw);
            // the painter's stacking lists only change when element / pseudo boxes come or go
            if (hadBoxes || HasElementBoxes(b))
                Paint.Painter.StructureChanged(b);
            else
                Paint.Painter.Invalidate(b);
        }
        foreach (var c in b.Children)
        {
            c.Parent = b;
            if (c.Element != null)
            {
                // refresh style / kind of children whose box is reused
                var cs = StyleOf(c.Element);
                if (cs != null && !ReferenceEquals(cs, c.Style))
                {
                    var old = c.Style;
                    c.Style = cs;
                    c.Kind = KindOf(c.Element, cs);
                    c.Role = c.Kind == BoxKind.Replaced ? TableRole.None : RoleOf(cs.Display);
                    if (old == null || StyleEngine.LayoutDiffers(old, cs))
                    {
                        c.NeedsLayout = true;
                        c.IntrinsicDirty = true;
                    }
                }
            }
            else if (c.TextNode != null)
                c.Style = b.Style;
            if (c.TreeDirty || c.ChildNeedsLayout || c.NeedsLayout)
                BuildTree(c);
        }
    }

    private static bool HasElementBoxes(LayoutBox b)
    {
        foreach (var c in b.Children)
            if (c.Kind != BoxKind.Text && (!c.Anonymous || HasElementBoxes(c)))
                return true;
        return false;
    }

    private static void CollectChildren(Element e, LayoutBox owner, List<LayoutBox> raw)
    {
        for (var n = e._first; n != null; n = n._next)
        {
            if (n is Element ce)
            {
                var cs = StyleOf(ce);
                if (cs == null)
                    continue;
                if (cs.Display == Display.Contents)
                {
                    if (ce._box != null)
                    {
                        ce._box = null;
                    }
                    if (PseudoBox(ce, owner, "before") is { } cb)
                        raw.Add(cb);
                    CollectChildren(ce, owner, raw);
                    continue;
                }
                var cbx = BuildBox(ce, owner);
                if (cbx != null)
                    raw.Add(cbx);
            }
            else if (n is Text t)
                raw.Add(TextBox(t, owner));
        }
    }

    /// <summary>Wrap children per the container's formatting context (anonymous blocks / anonymous flex items).</summary>
    private static void Arrange(LayoutBox b, List<LayoutBox> raw)
    {
        // [dom-layout] CSS 2.2 §17.2.1 anonymous table objects (Layout/TableBoxes.cs)
        if (b.Kind is BoxKind.Table or BoxKind.TableSection or BoxKind.TableRow or BoxKind.TableColumn)
        {
            ArrangeTablePart(b, raw);
            return;
        }
        WrapMisparentedTableParts(b, raw);
        if (b.Kind is BoxKind.Flex or BoxKind.Grid)
        {
            var run = new List<LayoutBox>();
            void FlushRun()
            {
                if (run.Count == 0)
                    return;
                if (!run.All(IsCollapsibleWhitespace))
                    b.Children.Add(Anon(b, new List<LayoutBox>(run)));
                run.Clear();
            }
            bool legacyBox = b.Style.WebkitBox;   // [dom-layout] -webkit-box: a run of inline content is one anonymous item
            foreach (var c in raw)
            {
                if (c.Kind == BoxKind.Text || legacyBox && (c.InlineLevel || c.OutOfFlow && run.Count > 0))
                {
                    run.Add(c);
                    continue;
                }
                FlushRun();
                b.Children.Add(c);
            }
            FlushRun();
            return;
        }
        if (b.Kind is BoxKind.Inline)
        {
            b.Children.AddRange(raw);
            return;
        }
        // block container: inline formatting context when every in-flow child is inline-level (floats join the inline
        // content around them, like Blink's GetInlineRun: a run of inlines with its floats goes into one anonymous block)
        bool anyBlock = raw.Any(c => !c.OutOfFlow && !c.IsFloat && !c.InlineLevel);
        if (!anyBlock)
        {
            b.Children.AddRange(raw);
            return;
        }
        var inl = new List<LayoutBox>();
        void FlushInline()
        {
            if (inl.Count == 0)
                return;
            if (inl.All(c => c.OutOfFlow || c.IsFloat || IsCollapsibleWhitespace(c)))
            {
                foreach (var c in inl)
                if (c.OutOfFlow || c.IsFloat)
                    b.Children.Add(c);
            }
            else
                b.Children.Add(Anon(b, new List<LayoutBox>(inl)));
            inl.Clear();
        }
        foreach (var c in raw)
        {
            if (c.InlineLevel || c.IsFloat || (c.OutOfFlow && inl.Count > 0))
            {
                inl.Add(c);
                continue;
            }
            FlushInline();
            b.Children.Add(c);
        }
        FlushInline();
    }

    private static bool IsCollapsibleWhitespace(LayoutBox c)
    {
        if (c.Kind != BoxKind.Text)
            return false;
        if (c.Style.PreservesSpaces || c.Style.PreservesNewlines)
            return (c.TextNode?._data ?? c.GeneratedText ?? "").Length == 0;
        foreach (var ch in c.TextNode?._data ?? c.GeneratedText ?? "")
        if (!(ch is ' ' or '\t' or '\n' or '\r' or '\f'))
            return false;
        return true;
    }

    private static ComputedStyle AnonStyle(ComputedStyle parent)
    {
        var cs = StyleCompute.Initial.Clone();
        cs.InheritFrom(parent);
        // a unitless line-height inherits as the number (InheritFrom leaves the -2 sentinel the style engine resolves)
        if (cs.LineHeight == -2)
            cs.LineHeight = cs.LineHeightNumber >= 0 ? cs.LineHeightNumber * cs.FontSize : -1;
        cs.Display = Display.Block;
        return cs;
    }

    private static LayoutBox Anon(LayoutBox parent, List<LayoutBox> kids)
    {
        var cs = AnonStyle(parent.Style);
        var a = new LayoutBox { Anonymous = true, Style = cs, Kind = BoxKind.Block, Parent = parent };
        foreach (var k in kids)
        {
            k.Parent = a;
            a.Children.Add(k);
        }
        a.TreeDirty = false;
        return a;
    }
}
