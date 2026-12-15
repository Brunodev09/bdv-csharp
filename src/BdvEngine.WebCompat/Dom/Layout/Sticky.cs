using BdvEngine.Dom.Css;

namespace BdvEngine.Dom.Layout;

/// <summary>
/// [dom-layout] <c>position: sticky</c> as Blink computes it (StickyPositionScrollingConstraints::ComputeStickyOffset): the
/// box stays in flow; its offset follows the scroll position of its nearest scroll container (the viewport when none): the
/// inset edges keep it inside the container's content box (scrollport inset by its padding), and it never leaves its
/// containing block's content box shrunk by its own margins (a table part's containing block is its table). Offsets are
/// recomputed after every layout and every scroll change; geometry queries and the painter add them like a relative offset.
/// </summary>
internal static partial class LayoutEngine
{
    private static readonly HashSet<LayoutBox> _sticky = new();
    private static readonly List<LayoutBox> _stickyScratch = new();

    internal static void RegisterSticky(LayoutBox b)
    {
        if (b.Style.Position == Position.Sticky)
            _sticky.Add(b);
    }

    /// <summary>The nearest scroll container on its containing-block chain (null: the viewport) — [scroll] a sticky box in a
    /// fixed overlay inside a scrolled page sticks to the overlay's scroller, not to the page's.</summary>
    private static LayoutBox? StickyScroller(LayoutBox b)
    {
        for (var p = b.Parent; p != null; p = ChainUp(p))
            if (p.Kind is not (BoxKind.Inline or BoxKind.Text) && p.Style.IsScrollContainer && p.Parent != null)
                return p;
        return null;
    }

    private static LayoutBox? StickyContainingBlock(LayoutBox b)
    {
        if (b.Role is TableRole.Cell or TableRole.Row or TableRole.HeaderGroup or TableRole.RowGroup or TableRole.FooterGroup)
            for (var p = b.Parent; p != null; p = p.Parent)
            if (p.Kind == BoxKind.Table)
                return p;
        for (var p = b.Parent; p != null; p = p.Parent)
        if (p.Kind != BoxKind.Inline)
            return p;
        return null;
    }

    /// <summary>Offset of <paramref name="b"/>'s border box from <paramref name="anc"/>'s border box, ignoring scrolling and
    /// sticky offsets (null anc: the document).</summary>
    private static (float x, float y) FlowOffset(LayoutBox b, LayoutBox? anc)
    {
        float x = 0, y = 0;
        for (var p = b; p != null && p != anc; p = p.Parent)
        {
            x += p.X;
            y += p.Y;
        }
        return (x, y);
    }

    /// <summary>Recompute the offset of every sticky box (after layout, after a scroll).</summary>
    internal static void UpdateSticky()
    {
        if (_sticky.Count == 0)
            return;
        var html = DOM.document.documentElement?._box;
        _stickyScratch.Clear();
        _stickyScratch.AddRange(_sticky);
        foreach (var b in _stickyScratch)
        {
            // [perf-mem] an element removed from the document keeps its box, whose parent chain may still reach the root:
            // without the connected check the boxes of every closed page's sticky headers (and their subtrees) stayed here
            if (b.Style.Position != Position.Sticky || b.Element is not { _connected: true } || !Attached(b, html) || b.Kind is BoxKind.Text)
            {
                _sticky.Remove(b);
                if (b.StickyX != 0 || b.StickyY != 0)
                {
                    b.StickyX = b.StickyY = 0;
                    Paint.Painter.Invalidate(b);
                }
                continue;
            }
            var (dx, dy) = StickyOffset(b);
            dx = LUFloor(dx);
            dy = LUFloor(dy);
            if (dx != b.StickyX || dy != b.StickyY)
            {
                b.StickyX = dx;
                b.StickyY = dy;
                Paint.Painter.StickyMoved(b);   // [scroll] a sticky node moves; any other sticky box repaints
                Geometry.ScrollStamp++;
            }
        }
    }

    private static (float dx, float dy) StickyOffset(LayoutBox b)
    {
        var cs = b.Style;
        var sc = StickyScroller(b);
        // the constraining rect (scroll container content box, scrolled) and the box, in the scroll container's padding-box
        // coordinates (the viewport's when there is no scroll container)
        float cx0, cy0, cx1, cy1;
        float bx, by;
        if (sc != null)
        {
            var (ox, oy) = FlowOffset(b, sc);
            bx = ox - sc.BorderL;
            by = oy - sc.BorderT;
            float sx = sc.Element?._scrollX ?? 0, sy = sc.Element?._scrollY ?? 0;
            float cw = sc.W - sc.BorderL - sc.BorderR, ch = sc.H - sc.BorderT - sc.BorderB;
            cx0 = sx + sc.PadL;
            cy0 = sy + sc.PadT;
            cx1 = sx + cw - sc.PadR;
            cy1 = sy + ch - sc.PadB;
        }
        else
        {
            var (ox, oy) = FlowOffset(b, null);
            bx = ox;
            by = oy;
            cx0 = 0;
            cy0 = 0;
            cx1 = DOM.ViewportWidth;
            cy1 = DOM.ViewportHeight;
        }
        float bw = b.W, bh = b.H;
        if (b.Kind == BoxKind.Inline && b.Fragments is { Count: > 0 })
        {
            float fx0 = float.MaxValue, fy0 = float.MaxValue, fx1 = float.MinValue, fy1 = float.MinValue;
            foreach (var f in b.Fragments)
            {
                fx0 = MathF.Min(fx0, f.X);
                fy0 = MathF.Min(fy0, f.Y);
                fx1 = MathF.Max(fx1, f.X + f.W);
                fy1 = MathF.Max(fy1, f.Y + f.H);
            }
            bx += fx0;
            by += fy0;
            bw = fx1 - fx0;
            bh = fy1 - fy0;
        }
        // the containing block's content box (a table's grid content area) shrunk by the box's margins
        float kx0 = float.NegativeInfinity, ky0 = float.NegativeInfinity, kx1 = float.PositiveInfinity, ky1 = float.PositiveInfinity;
        var cb = StickyContainingBlock(b);
        if (cb != null)
        {
            var (qx, qy) = FlowOffset(cb, sc);
            if (sc != null)
            {
                qx -= sc.BorderL;
                qy -= sc.BorderT;
            }
            if (cb == sc)
            {
                qx = -sc.BorderL;
                qy = -sc.BorderT;
            }
            float top = cb.BorderT + cb.PadT, h = cb.ContentH;
            if (cb.Kind == BoxKind.Table && cb.Table is { } tg)
            {
                top = tg.GridY + cb.BorderT + cb.PadT;
                h = MathF.Max(0, tg.GridH - cb.BorderT - cb.BorderB - cb.PadT - cb.PadB);
            }
            float w = cb.ContentW;
            if (cb == sc)
            {
                w = MathF.Max(sc.ScrollW, sc.W - sc.BorderL - sc.BorderR) - sc.PadL - sc.PadR;
                h = MathF.Max(sc.ScrollH, sc.H - sc.BorderT - sc.BorderB) - sc.PadT - sc.PadB;
            }
            kx0 = qx + cb.BorderL + cb.PadL + b.MarginLeft;
            ky0 = qy + top + b.MarginTop;
            kx1 = qx + cb.BorderL + cb.PadL + w - b.MarginRight;
            ky1 = qy + top + h - b.MarginBottom;
        }
        float cbW = sc != null ? sc.ContentW : DOM.ViewportWidth, cbH = sc != null ? sc.ContentH : DOM.ViewportHeight;
        float dx = 0, dy = 0;
        // horizontal: right, then left (left wins)
        if (!cs.Right.IsAuto)
        {
            float limit = cx1 - cs.Right.Resolve(cbW);
            float d = limit - (bx + bw);
            float avail = MathF.Max(0, bx - kx0);
            d = MathF.Max(d, -avail);
            d = MathF.Min(d, 0);
            dx += d;
        }
        if (!cs.Left.IsAuto)
        {
            float limit = cx0 + cs.Left.Resolve(cbW);
            float d = limit - (bx + dx);
            float avail = MathF.Max(0, kx1 - (bx + dx + bw));
            d = MathF.Min(d, avail);
            d = MathF.Max(d, 0);
            dx += d;
        }
        // vertical: bottom, then top (top wins)
        if (!cs.Bottom.IsAuto)
        {
            float limit = cy1 - cs.Bottom.Resolve(cbH);
            float d = limit - (by + bh);
            float avail = MathF.Max(0, by - ky0);
            d = MathF.Max(d, -avail);
            d = MathF.Min(d, 0);
            dy += d;
        }
        if (!cs.Top.IsAuto)
        {
            float limit = cy0 + cs.Top.Resolve(cbH);
            float d = limit - (by + dy);
            float avail = MathF.Max(0, ky1 - (by + dy + bh));
            d = MathF.Min(d, avail);
            d = MathF.Max(d, 0);
            dy += d;
        }
        return (dx, dy);
    }
}
