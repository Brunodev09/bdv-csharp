using System.Text;
using BdvEngine.Dom.Css;

namespace BdvEngine.Dom.Layout;

/// <summary>Geometry queries of the DOM (getBoundingClientRect, offset*, client*, scroll*) on top of the layout tree.</summary>
internal static class Geometry
{
    /// <summary>Bumps on every scroll offset change (the painter's hit list depends on it).</summary>
    internal static int ScrollStamp;

    private static LayoutBox? Box(Element e)
    {
        if (!e._connected)
            return null;
        LayoutEngine.Flush(e.OwnerDocOrSelf());
        return RenderedBox(e);
    }

    /// <summary>The element's box when it is part of the rendered tree (not under a display:none ancestor, whose
    /// descendants keep their now-detached boxes for reuse).</summary>
    internal static LayoutBox? RenderedBox(Element e)
    {
        var b = e._box;
        if (b == null)
            return null;
        for (var p = b; p != null; p = p.Parent)
        {
            if (!p.Rendered)
                return null;
            if (p.Parent == null)
                return ReferenceEquals(p, e.OwnerDocOrSelf().documentElement?._box) ? b : null;
        }
        return null;
    }

    /// <summary>Matrix from a box's border-box coordinates to viewport coordinates (offsets, scrolling, transforms).</summary>
    internal static Affine2 ToViewport(LayoutBox b)
    {
        var chain = new List<LayoutBox>(16);
        bool oof = false;
        for (var p = b; p != null; p = p.Parent)
        {
            chain.Add(p);
            if (p.OutOfFlow)
                oof = true;
        }
        // [scroll] the scroll / sticky offsets that move b are those of the boxes on its containing-block chain: a scroller
        // between an absolutely positioned / fixed box and its containing block does not move it (null: every box is on it)
        HashSet<LayoutBox>? on = null;
        if (oof)
        {
            on = new HashSet<LayoutBox>();
            for (LayoutBox? a = b; a != null; a = LayoutEngine.ChainUp(a))
                on.Add(a);
        }
        var m = Affine2.Identity;
        for (int i = chain.Count - 1; i >= 0; i--)
        {
            var x = chain[i];
            var parent = i + 1 < chain.Count ? chain[i + 1] : null;
            float sx = 0, sy = 0, kx = x.StickyX, ky = x.StickyY;
            if (parent?.Element != null && parent.IsScroller && (on == null || on.Contains(parent)))
            {
                sx = parent.Element._scrollX;
                sy = parent.Element._scrollY;
            }
            if (on != null && !on.Contains(x))
            {
                kx = 0;
                ky = 0;
            }
            m = m * Affine2.Translation(x.X - sx + kx, x.Y - sy + ky);
            if (x.Style.HasTransform && x.Kind != BoxKind.Inline && x.Kind != BoxKind.Text && Transforms.Matrix(x.Style, x.W, x.H, out var t))
                m = m * t;
            if (i > 0 && x.Ortho is { } ortho)
                m = m * ortho;   // [dom-layout] a vertical flow root maps its descendants
        }
        return m;
    }

    /// <summary>The border-box rect(s) of an element's box in its own coordinates (inline boxes: one per fragment).</summary>
    private static List<(float x, float y, float w, float h)> LocalRects(LayoutBox b)
    {
        var r = new List<(float, float, float, float)>();
        if (b.Kind == BoxKind.Inline)
        {
            // fragments are in the IFC root's space: express them relative to the inline box's own (X, Y) = (0, 0)
            if (b.Fragments != null)
            {
                // [dom-layout] a line where the box holds nothing (it closes right after a <br>) adds no rect (Chrome)
                bool any = false;
                foreach (var f in b.Fragments)
                if (f.W > 0)
                {
                    any = true;
                    break;
                }
                foreach (var f in b.Fragments)
                if (any ? f.W > 0 : f.First)
                    r.Add((f.X, f.Y, f.W, f.H));
                if (r.Count == 0 && b.Fragments.Count > 0)
                {
                    var f0 = b.Fragments[0];
                    r.Add((f0.X, f0.Y, f0.W, f0.H));
                }
            }
            return r;
        }
        r.Add((0, 0, b.W, b.H));
        return r;
    }

    public static DOMRect BoundingClientRect(Element e)
    {
        var b = Box(e);
        if (b == null)
            return e is SVGElement and not SVGSVGElement || e is SVGSVGElement { _box: null } ? SvgRect(e) : new DOMRect();
        var m = ToViewport(b);
        float x0 = float.MaxValue, y0 = float.MaxValue, x1 = float.MinValue, y1 = float.MinValue;
        foreach (var (x, y, w, h) in LocalRects(b))
        {
            var (a, bb, c, d) = m.MapRect(x, y, w, h);
            x0 = MathF.Min(x0, a);
            y0 = MathF.Min(y0, bb);
            x1 = MathF.Max(x1, c);
            y1 = MathF.Max(y1, d);
        }
        if (x0 == float.MaxValue)
        {
            var (px, py) = m.Map(0, 0);
            return new DOMRect(px, py, 0, 0);
        }
        return new DOMRect(x0, y0, x1 - x0, y1 - y0);
    }

    /// <summary>getBoundingClientRect of SVG content (no boxes of its own): its geometry bounds through the transforms and
    /// the viewBox of the rendered <c>&lt;svg&gt;</c> that contains it.</summary>
    private static DOMRect SvgRect(Element e)
    {
        if (!e._connected)
            return new DOMRect();
        // [dom-layout] elements that render nothing themselves (Chrome: an empty rect at 0,0)
        if (e.localName is "defs" or "stop" or "linearGradient" or "radialGradient" or "pattern" or "clipPath" or "mask" or "filter" or "marker" or "symbol"
            or "animate" or "animateTransform" or "animateMotion" or "set" or "title" or "desc" or "metadata" or "style" or "script"
            || e.localName.StartsWith("fe", StringComparison.Ordinal) && e.localName.Length > 2 && char.IsUpper(e.localName[2]))
            return new DOMRect();
        for (var p = e._parent as Element; p != null; p = p._parent as Element)
        {
            if (p is not SVGElement)
                break;
            // [dom-layout] inside a resource (clip path, mask, defs …): not rendered → an empty rect
            if (p.localName is "defs" or "clipPath" or "mask" or "pattern" or "marker" or "symbol" or "linearGradient" or "radialGradient" or "filter")
                return new DOMRect();
            if (p is not SVGSVGElement)
                continue;
            var rb = Box(p);
            if (rb == null)
                continue;
            float cx = rb.BorderL + rb.PadL, cy = rb.BorderT + rb.PadT;
            float cw = rb.W - cx - rb.BorderR - rb.PadR, ch = rb.H - cy - rb.BorderB - rb.PadB;
            var m = ToViewport(rb) * Css.Affine2.Translation(cx, cy);
            var r = Paint.SvgRaster.ElementBounds(p, e, cw, ch, Paint.SvgRaster.ScaleOf(m));
            if (r == null)
                return new DOMRect();
            var (x0, y0, x1, y1) = m.MapRect(r.Value.x0, r.Value.y0, r.Value.x1 - r.Value.x0, r.Value.y1 - r.Value.y0);
            return new DOMRect(x0, y0, x1 - x0, y1 - y0);
        }
        return new DOMRect();
    }

    public static List<DOMRect> ClientRects(Element e)
    {
        var b = Box(e);
        var list = new List<DOMRect>();
        if (b == null)
            return list;
        var m = ToViewport(b);
        foreach (var (x, y, w, h) in LocalRects(b))
        {
            var (a, bb, c, d) = m.MapRect(x, y, w, h);
            list.Add(new DOMRect(a, bb, c - a, d - bb));
        }
        return list;
    }

    public static (double w, double h) ClientSize(Element e)
    {
        if (e._parent is Document)
            return (DOM.ViewportWidth, DOM.ViewportHeight);   // documentElement.clientWidth = viewport
        var b = Box(e);
        if (b == null || b.Kind is BoxKind.Inline)
            return (0, 0);
        return (Math.Max(0, b.W - b.BorderL - b.BorderR), Math.Max(0, b.H - b.BorderT - b.BorderB));
    }

    public static (double l, double t) ClientOffset(Element e)
    {
        var b = Box(e);
        if (b == null || b.Kind is BoxKind.Inline)
            return (0, 0);
        return (b.BorderL, b.BorderT);
    }

    public static (double w, double h) ScrollSize(Element e)
    {
        var b = Box(e);
        if (b == null || b.Kind is BoxKind.Inline)
            return (0, 0);
        return (Math.Round(Math.Max(b.ScrollW, b.W - b.BorderL - b.BorderR)), Math.Round(Math.Max(b.ScrollH, b.H - b.BorderT - b.BorderB)));
    }

    public static (double x, double y) GetScroll(Element e)
    {
        if (e._box != null && !LayoutEngine.IsClean)
            Box(e);
        if (e is HTMLInputElement { IsTextLike: true } ti)
            return (ti._textScroll, 0);   // (a text field: its text's offset, as Chrome's inner editor)
        return (e._scrollX, e._scrollY);
    }

    public static void SetScroll(Element e, double? x, double? y)
    {
        var b = Box(e);
        float nx = x.HasValue && double.IsFinite(x.Value) ? (float)x.Value : e._scrollX;
        float ny = y.HasValue && double.IsFinite(y.Value) ? (float)y.Value : e._scrollY;
        if (b != null && b.IsScroller)
        {
            nx = Math.Clamp(nx, 0, MathF.Max(0, b.ScrollW - (b.W - b.BorderL - b.BorderR)));
            ny = Math.Clamp(ny, 0, MathF.Max(0, b.ScrollH - (b.H - b.BorderT - b.BorderB)));
        }
        else if (b != null)
        {
            nx = 0;
            ny = 0;
        }
        // Chrome snaps scroll offsets to device pixels
        float dpr = DOM.DevicePixelRatio;
        nx = MathF.Round(nx * dpr) / dpr;
        ny = MathF.Round(ny * dpr) / dpr;
        if (nx == e._scrollX && ny == e._scrollY)
            return;
        e._scrollX = nx;
        e._scrollY = ny;
        ScrollStamp++;
        LayoutEngine.UpdateSticky();   // [dom-layout] sticky boxes follow the scroll
        Paint.Painter.Scrolled(e._box);   // [scroll] a composited scroller moves its node; any other repaints
        DOM.Input.OnScrolled(e);
        DOM.Timers.Queue(() => e.dispatchEvent(new DomEvent("scroll")));
    }

    public static void ScrollIntoView(Element e, object? arg)
    {
        var b = Box(e);
        if (b == null)
            return;
        string block = "start";
        if (arg is bool bv)
            block = bv ? "start" : "end";
        else if (EventInitReader.Get(arg, "block") is string bs)
            block = bs;
        var r = BoundingClientRect(e);
        for (var p = LayoutEngine.ChainUp(b); p != null; p = LayoutEngine.ChainUp(p))   // [scroll] the scrollers whose content it is in
        {
            if (!p.IsScroller || p.Element == null)
                continue;
            var pr = BoundingClientRect(p.Element);
            // the rectangles are on the screen, the scroller's own sizes and its scroll are not: a scaled page (transform) counts
            float scale = p.H > 0 ? (float)(pr.height / p.H) : 1;
            if (scale <= 0 || Math.Abs(scale - 1) < 1e-3f)
                scale = 1;
            float top = (float)pr.y + p.BorderT * scale, h = (p.H - p.BorderT - p.BorderB) * scale;
            float dy = block switch
            {
                "end" => (float)(r.bottom - (top + h)),
                "center" => (float)(r.y + r.height / 2 - (top + h / 2)),
                "nearest" => r.y < top ? (float)(r.y - top) : r.bottom > top + h ? (float)(r.bottom - (top + h)) : 0,
                _ => (float)(r.y - top),
            };
            if (dy != 0)
                SetScroll(p.Element, null, p.Element._scrollY + dy / scale);
            r = BoundingClientRect(e);
        }
    }

    public static (double w, double h) OffsetSize(Element e)
    {
        var b = Box(e);
        if (b == null)
            return (0, 0);
        if (b.Kind == BoxKind.Inline)
        {
            if (b.Fragments == null || b.Fragments.Count == 0)
                return (0, 0);
            float x0 = b.Fragments.Min(f => f.X), x1 = b.Fragments.Max(f => f.X + f.W), y0 = b.Fragments.Min(f => f.Y), y1 = b.Fragments.Max(f => f.Y + f.H);
            return (Math.Round(x1 - x0), Math.Round(y1 - y0));
        }
        // offsetWidth / offsetHeight are integers (rounded snapped border box)
        return (SnapSize(b.W, OffsetXInDoc(b)), SnapSize(b.H, OffsetYInDoc(b)));
    }

    private static double SnapSize(float size, float pos) => Math.Round(pos + size) - Math.Round(pos);
    private static float OffsetXInDoc(LayoutBox b)
    {
        float x = 0;
        for (var p = b; p != null; p = p.Parent)
            x += p.X;
        return x;
    }
    private static float OffsetYInDoc(LayoutBox b)
    {
        float y = 0;
        for (var p = b; p != null; p = p.Parent)
            y += p.Y;
        return y;
    }

    public static (double w, double h) ContentSize(Element e)
    {
        var b = Box(e);
        if (b == null)
            return (0, 0);
        return (b.ContentW, b.ContentH);
    }

    public static Element? OffsetParent(Element e)
    {
        var b = Box(e);
        if (b == null || e is HTMLBodyElement || e._parent is Document)
            return null;
        if (b.Style.Position == Css.Position.Fixed)
            return null;
        for (var p = e._parent as Element; p != null; p = p._parent as Element)
        {
            var ps = p._st?.Style;
            if (ps == null)
                continue;
            if (ps.Position != Css.Position.Static || ps.HasTransform || p is HTMLBodyElement || p._local is "td" or "th" or "table")
                return p;
        }
        return null;
    }

    public static (double x, double y) OffsetPosition(Element e)
    {
        var b = Box(e);
        if (b == null)
            return (0, 0);
        var op = OffsetParent(e);
        float x = 0, y = 0;
        if (b.Kind == BoxKind.Inline && b.Fragments is { Count: > 0 })
        {
            x = b.Fragments[0].X;
            y = b.Fragments[0].Y;
        }
        for (var p = b; p != null; p = p.Parent)
        {
            if (op != null && p.Element == op)
            {
                x -= p.BorderL;
                y -= p.BorderT;
                break;
            }
            x += p.X + p.StickyX;
            y += p.Y + p.StickyY;
        }
        return (Math.Round(x), Math.Round(y));
    }

    public static float? ResolvedInset(Element e, int side)
    {
        var b = RenderedBox(e);
        if (b == null)
            return null;
        var cs = b.Style;
        var l = side switch
        {
            0 => cs.Top,
            1 => cs.Right,
            2 => cs.Bottom,
            _ => cs.Left
        };
        if (cs.Position == Css.Position.Relative)
            return side switch
            {
                0 => b.RelY,
                1 => -b.RelX,
                2 => -b.RelY,
                _ => b.RelX
            };
        if (!l.IsAuto && l.IsPx)
            return l.Px;
        return null;
    }

    public static string? GridTracks(Element e, bool columns)
    {
        var b = Box(e);
        var sizes = columns ? b?.GridColumnSizes : b?.GridRowSizes;
        if (sizes == null || sizes.Length == 0)
            return null;
        return string.Join(' ', sizes.Select(s => Len.Fmt(s) + "px"));
    }

    /// <summary><c>innerText</c> as the HTML standard's rendered-text collection steps compute it: the text of each text
    /// node's line boxes after white-space processing (collapsed spaces at line starts / ends and whitespace-only runs
    /// between blocks produce nothing), <c>br</c> → "\n", a table cell followed by another → "\t", a table row followed by
    /// another → "\n"; block-level boxes (absolutely positioned ones are blockified) ask for 1 line break around them, a
    /// <c>p</c> for 2; runs of such requests become max(count) new lines, and none at the start or end. A subtree that is
    /// not rendered contributes nothing; an element that is not rendered itself returns its <c>textContent</c>.</summary>
    public static string InnerText(HTMLElement e)
    {
        var b = Box(e);
        if (b == null)
            return e.textContent ?? "";
        // items: text (collapsible = its white-space collapses) or a required line break count
        var items = new List<(string? Text, int Breaks, bool Collapsible)>();
        void Walk(Node n)
        {
            for (var c = n._first; c != null; c = c._next)
            {
                if (c is Text t)
                {
                    if (c._parent is not Element pe || RenderedBox(pe) is not { } pb)
                        continue;
                    var tb = t.LayoutCache as LayoutBox;
                    var st = tb?.Style ?? pb.Style;
                    // [dom-text] invisible text still takes its place: the white space on either side is not merged across it
                    if (st.Visibility != Visibility.Visible)
                    {
                        if (tb?.Fragments is { Count: > 0 })
                            items.Add(("\u0000", 0, false));
                        continue;
                    }
                    bool collapsible = !st.PreservesSpaces;
                    if (tb?.Fragments != null && tb.Fragments.Count > 0)
                    {
                        var sb = new StringBuilder();
                        // [dom-text] the whole rendered text: what text-overflow / overflow clip is still in it (Chrome); the white
                        // space line breaking hangs is trimmed below like the other collapsible spaces at breaks
                        var whole = TextPositions.ShapedOf(tb);
                        int from = int.MaxValue;
                        foreach (var f in tb.Fragments)
                        if (f.Shaped != null)
                            from = Math.Min(from, f.Start);
                        if (whole != null && from < whole.Count)
                            sb.Append(whole.Text, from, whole.Count - from);
                        items.Add((sb.ToString(), 0, collapsible));
                    }
                    else if (tb == null && !collapsible)
                        items.Add((t._data, 0, false));
                    else if (tb == null)
                    {
                        // no text box: whitespace between blocks (collapsed away), or text the layout did not place
                        var s = System.Text.RegularExpressions.Regex.Replace(t._data, "[ \\t\\n\\r\\f]+", " ");
                        if (s.Trim(' ').Length > 0)
                            items.Add((s, 0, true));
                    }
                }
                else if (c is Element ce)
                {
                    if (ce is HTMLBRElement)
                    {
                        items.Add(("\n", 0, false));
                        continue;
                    }
                    var cb = RenderedBox(ce);
                    if (cb == null)
                        continue;
                    // [dom-text] form controls: a <select>'s options one per line (Chrome lays them out as blocks); inputs and
                    // textareas contribute nothing — all of them keep the white space around them apart
                    if (ce is HTMLSelectElement sel)
                    {
                        // each option a block (a required line break around it, merged with the neighbours' — a select that
                        // is a flex item adds no blank line), the white space next to the select itself kept
                        items.Add(("\u0000", 0, false));
                        foreach (var o in DOM.Walk(sel))
                            if (o is HTMLOptionElement op)
                            {
                                items.Add((null, 1, false));
                                items.Add((System.Text.RegularExpressions.Regex.Replace(op.text, "[ \\t\\n\\r\\f]+", " ").Trim(), 0, false));
                            }
                        items.Add((null, 1, false));
                        items.Add(("\u0000", 0, false));
                        continue;
                    }
                    if (ce is HTMLInputElement or HTMLTextAreaElement or HTMLImageElement or HTMLCanvasElement or HTMLWebViewElement or SVGSVGElement)
                    {
                        items.Add(("\u0000", 0, false));
                        continue;
                    }
                    // (the specified display: tables are laid out as blocks here; their rows, cells and groups are internal
                    // table boxes, not block-level; a blockified one — absolutely positioned, a flex item — is a block)
                    var d = cb.Style.OriginalDisplay;
                    if (cb.OutOfFlow || ce._parent is Element pp && RenderedBox(pp)?.Style.OriginalDisplay is Display.Flex or Display.InlineFlex or Display.Grid or Display.InlineGrid)
                        d = cb.Style.Display;
                    bool tableInternal = d is Display.TableRow or Display.TableCell or Display.TableRowGroup or Display.TableHeaderGroup
                        or Display.TableFooterGroup or Display.TableColumn or Display.TableColumnGroup;
                    int br = tableInternal ? 0 : string.Equals(ce.localName, "p", StringComparison.OrdinalIgnoreCase) ? 2
                        : !cb.InlineLevel || cb.OutOfFlow || d == Display.TableCaption ? 1 : 0;
                    if (br > 0)
                        items.Add((null, br, false));
                    Walk(ce);
                    if (d == Display.TableCell && NextRendered(ce, Display.TableCell))
                        items.Add(("\t", 0, false));
                    if (d == Display.TableRow && !LastRowOfTable(ce))
                        items.Add(("\n", 0, false));
                    if (br > 0)
                        items.Add((null, br, false));
                }
            }
        }
        // [dom-text] a row is followed by "\n" unless it is the last rendered row of its table (across thead / tbody / tfoot)
        static bool LastRowOfTable(Element row)
        {
            Element? table = null;
            for (var p = row._parent as Element; p != null; p = p._parent as Element)
                if (RenderedBox(p)?.Style.OriginalDisplay is Display.Table or Display.InlineTable)
                {
                    table = p;
                    break;
                }
            if (table == null)
                return !NextRendered(row, Display.TableRow);
            bool after = false;
            foreach (var n in DOM.Walk(table))
            {
                if (ReferenceEquals(n, row))
                {
                    after = true;
                    continue;
                }
                if (!after || n is not Element x || RenderedBox(x) is not { } xb || xb.Style.OriginalDisplay != Display.TableRow)
                    continue;
                Element? xt = null;
                for (var p = x._parent as Element; p != null; p = p._parent as Element)
                    if (RenderedBox(p)?.Style.OriginalDisplay is Display.Table or Display.InlineTable)
                    {
                        xt = p;
                        break;
                    }
                if (ReferenceEquals(xt, table))
                    return false;
            }
            return true;
        }
        static bool NextRendered(Element el, Display want)
        {
            for (var x = el.nextElementSibling; x != null; x = x.nextElementSibling)
                if (RenderedBox(x) is { } xb && xb.Style.OriginalDisplay == want)
                    return true;
            return false;
        }
        Walk(e);
        // collapsible spaces next to a line break (or the start / end) go, as the line boxes drop them
        for (int i = 0; i < items.Count; i++)
        {
            var (txt, _, coll) = items[i];
            if (txt == null || !coll)
                continue;
            int pi = i - 1;
            while (pi >= 0 && items[pi].Text is { Length: 0 })
                pi--;
            int ni = i + 1;
            while (ni < items.Count && items[ni].Text is { Length: 0 })
                ni++;
            bool prevBreak = pi < 0 || items[pi].Text == null || items[pi].Text!.EndsWith('\n') || items[pi].Collapsible && items[pi].Text!.EndsWith(' ');
            bool nextBreak = ni >= items.Count || items[ni].Text == null || items[ni].Text!.StartsWith('\n');
            if (prevBreak)
                txt = txt.TrimStart(' ');
            if (nextBreak)
                txt = txt.TrimEnd(' ');
            items[i] = (txt, 0, coll);
        }
        for (int i = 0; i < items.Count; i++)
        if (items[i].Text is { } x && x.Contains('\u0000'))
            items[i] = (x.Replace("\u0000", ""), items[i].Breaks, items[i].Collapsible);
        var o = new StringBuilder();
        int pending = 0;
        bool any = false;
        foreach (var (txt, brk, _) in items)
        {
            if (txt == null)
            {
                if (any)
                    pending = Math.Max(pending, brk);
                continue;
            }
            if (txt.Length == 0)
                continue;
            if (pending > 0)
            {
                o.Append('\n', pending);
                pending = 0;
            }
            o.Append(txt);
            any = true;
        }
        return o.ToString();
    }
}
