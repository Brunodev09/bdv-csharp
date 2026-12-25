using BdvEngine.Dom.Css;

namespace BdvEngine.Dom.Layout;

internal static partial class LayoutEngine
{
    /// <summary>LayoutUnit precision (1/64 px), floor like Blink's float → LayoutUnit conversion.</summary>
    internal static float LUFloor(float v) => MathF.Floor(v * 64f) / 64f;
    internal static float LURound(float v) => MathF.Round(v * 64f) / 64f;
    internal static float LUCeil(float v) => MathF.Ceiling(v * 64f - 1e-3f) / 64f;

    // ── box model helpers ────────────────────────────────────────────────────────

    private static void ResolveEdges(LayoutBox b, float cbW)
    {
        var cs = b.Style;
        b.BorderT = cs.BorderTopWidth;
        b.BorderR = cs.BorderRightWidth;
        b.BorderB = cs.BorderBottomWidth;
        b.BorderL = cs.BorderLeftWidth;
        if (b.CollapsedBorders)
        {
            b.BorderT = b.CBT;
            b.BorderR = b.CBR;
            b.BorderB = b.CBB;
            b.BorderL = b.CBL;
        }   // [dom-layout] border-collapse
        b.SbW = b.SbH = 0;
        b.PadT = LUFloor(cs.PaddingTop.Resolve(cbW));
        b.PadR = LUFloor(cs.PaddingRight.Resolve(cbW));
        b.PadB = LUFloor(cs.PaddingBottom.Resolve(cbW));
        b.PadL = LUFloor(cs.PaddingLeft.Resolve(cbW));
        b.MarginTop = cs.MarginTop.IsAuto ? 0 : LUFloor(cs.MarginTop.Resolve(cbW));
        b.MarginBottom = cs.MarginBottom.IsAuto ? 0 : LUFloor(cs.MarginBottom.Resolve(cbW));
        b.MarginLeft = cs.MarginLeft.IsAuto ? 0 : LUFloor(cs.MarginLeft.Resolve(cbW));
        b.MarginRight = cs.MarginRight.IsAuto ? 0 : LUFloor(cs.MarginRight.Resolve(cbW));
    }

    /// <summary>The <c>::-webkit-scrollbar</c> style of a scroll container (null when its scrollbars are not styled).</summary>
    internal static ComputedStyle? StyledScrollbar(LayoutBox b)
    {
        var st = b.Element?._st;
        if (st?.Pseudo == null || !b.Style.IsScrollContainer)
            return null;
        return st.Pseudo.TryGetValue("-webkit-scrollbar", out var sb) ? sb : null;
    }

    /// <summary>Gutters (CSS px) of the styled scrollbars this box shows now: overflow: scroll always, auto when the content
    /// overflows (decided by the previous layout pass), hidden never.</summary>
    internal static (float w, float h) ScrollbarGutter(LayoutBox b)
    {
        var sb = StyledScrollbar(b);
        if (sb == null || sb.Display == Display.None)
            return (0, 0);
        var cs = b.Style;
        float thick = sb.Width.IsLength && !sb.Width.HasPercent ? MathF.Max(0, sb.Width.Resolve(0)) : 0;
        float thickH = sb.Height.IsLength && !sb.Height.HasPercent ? MathF.Max(0, sb.Height.Resolve(0)) : 0;
        bool v = cs.OverflowY == Overflow.Scroll || (cs.OverflowY == Overflow.Auto && b.SbV);
        bool h = cs.OverflowX == Overflow.Scroll || (cs.OverflowX == Overflow.Auto && b.SbHz);
        return (v ? thick : 0, h ? thickH : 0);
    }

    private static float HorizEdges(LayoutBox b) => b.BorderL + b.BorderR + b.PadL + b.PadR;

    /// <summary>[dom-fixes] The resolved horizontal padding that the intrinsic sizes left out (percentages of the containing block).</summary>
    private static float PercentPaddingH(LayoutBox b) => (b.Style.PaddingLeft.IsPx ? 0 : b.PadL) + (b.Style.PaddingRight.IsPx ? 0 : b.PadR);
    private static float VertEdges(LayoutBox b) => b.BorderT + b.BorderB + b.PadT + b.PadB;

    /// <summary>A specified width / height (Len) → border-box size, or NaN when auto / indefinite.</summary>
    private static float SpecToBorder(LayoutBox b, Len l, float basis, bool horizontal)
    {
        if (!l.IsLength)
            return float.NaN;
        if (l.HasPercent && float.IsNaN(basis))
            return float.NaN;
        float v = LUFloor(l.Resolve(basis));
        float edges = horizontal ? HorizEdges(b) : VertEdges(b);
        return b.Style.BoxSizing == BoxSizing.BorderBox ? MathF.Max(v, edges) : v + edges;
    }

    /// <summary>Clamp a border-box size by min-/max-width (or height).</summary>
    private static float ClampSize(LayoutBox b, float size, float basis, bool horizontal, float autoMin = 0)
    {
        var cs = b.Style;
        var mn = horizontal ? cs.MinWidth : cs.MinHeight;
        var mx = horizontal ? cs.MaxWidth : cs.MaxHeight;
        float max = SpecToBorder(b, mx, basis, horizontal);
        if (!float.IsNaN(max))
            size = MathF.Min(size, max);
        float min = mn.IsAuto ? autoMin : SpecToBorder(b, mn, basis, horizontal);
        if (!float.IsNaN(min))
            size = MathF.Max(size, min);
        float edges = horizontal ? HorizEdges(b) : VertEdges(b);
        return MathF.Max(size, edges);
    }

    private static bool IsBfcRoot(LayoutBox b)
    {
        var cs = b.Style;
        if (b.Parent == null || b.Kind is BoxKind.Flex or BoxKind.Grid or BoxKind.Replaced or BoxKind.Table || b.Role is TableRole.Cell or TableRole.Caption)
            return true;
        if (b.Parent.Kind is BoxKind.Flex or BoxKind.Grid)
            return true;
        return cs.IsAbsOrFixed || cs.Float != Float.None || b.InlineLevel || cs.ClipsX || cs.ClipsY || cs.Display == Display.FlowRoot || cs.ContainerType != 0 || cs.ContainsLayout
            || b.Element is HTMLButtonElement || cs.Display is Display.TableCell || cs.IsMulticol;
    }

    /// <summary>Does this block lay out its children in an inline formatting context?</summary>
    private static bool HasIfc(LayoutBox b)
    {
        if (b.Kind != BoxKind.Block)
            return false;
        foreach (var c in b.Children)
        if (!c.OutOfFlow && !c.InlineLevel && !c.IsFloat)
            return false;
        return true;
    }

    /// <summary>[underhock] A block without a height of any kind: the margins above and below it are one (CSS 2.1 §8.3.1).</summary>
    private static bool IsEmptyBlock(LayoutBox b)
    {
        bool hasLeastHeight = b.Style.MinHeight is not ({ IsAuto: true } or { Unit: LU.Px, Px: 0 });
        return VertEdges(b) == 0 && !hasLeastHeight && b.Style.Height.IsAuto && b.MarkerBox == null;
    }

    // ── the main entry ───────────────────────────────────────────────────────────

    /// <summary>
    /// Lay out a block-level (or atomic inline / flex / grid item / out-of-flow) box: margins, borders, padding, width,
    /// children, height. <paramref name="inFlowBlock"/>: a block in normal flow (auto width stretches, auto margins centre).
    /// Positions of the box itself are set by the caller.
    /// </summary>
    internal static void LayoutBlockLevel(LayoutBox b, LayoutConstraint c, bool inFlowBlock)
    {
        // [dom-layout] a box inside a block formatting context with floats lays out again (its lines / floats depend on the
        // exclusion space, which the layout cache does not key on); BFC roots are independent of the outer floats
        bool bfcRoot = IsBfcRoot(b);
        bool floaty = !bfcRoot && (FloatsActive || b.FloatLayout);
        if (!floaty && !b.NeedsLayout && !b.ChildNeedsLayout && b.HasLastConstraint && b.LastConstraint.Equals(c) && b.LastInFlowBlock == inFlowBlock)
            return;
        BoxesLaidOut++;
        Paint.Painter.Invalidate(b);
        b.LastInFlowBlock = inFlowBlock;
        Prof.Count("layout.boxes");
        var cs = b.Style;
        ResolveEdges(b, c.CbW);
        if (b.Kind == BoxKind.Table)
        {
            // [dom-layout] the table algorithm sizes and places everything (Layout/TableLayout.cs)
            long tpt = Prof.T();
            LayoutTable(b, c, inFlowBlock);
            Prof.Add("layout.table", tpt);
            ComputeScrollExtent(b);
            b.LastConstraint = c;
            b.HasLastConstraint = true;
            b.NeedsLayout = false;
            b.ChildNeedsLayout = false;
            b.LastW = b.W;
            b.LastH = b.H;
            if (b.Parent != null && IsContainingBlock(b))
                LayoutOutOfFlow(b, isRoot: false);
            return;
        }
        if (IsOrthogonalRoot(b))
        {
            // [dom-layout] vertical writing mode inside a horizontal parent (Layout/WritingModes.cs)
            LayoutOrthogonal(b, c);
            ComputeScrollExtent(b);
            b.LastConstraint = c;
            b.HasLastConstraint = true;
            b.NeedsLayout = false;
            b.ChildNeedsLayout = false;
            b.LastW = b.W;
            b.LastH = b.H;
            if (b.Parent != null && IsContainingBlock(b))
                LayoutOutOfFlow(b, isRoot: false);
            return;
        }
        b.Ortho = null;
        bool cell = b.Role == TableRole.Cell;
        bool shrink = !inFlowBlock || b.InlineLevel || cs.Float != Float.None;
        bool replaced = b.Kind == BoxKind.Replaced;

        // ── width ──
        float W;
        // [dom-layout] a replaced box given its width (a flex item with a definite basis and min-width: 0, a grid area): ReplacedHeight
        // still needs the natural size, which ReplacedWidth computes otherwise — a fresh text field's auto height was 0 (2px tall)
        if (!float.IsNaN(c.FixedW))
        {
            W = c.FixedW;
            if (replaced)
                ReplacedIntrinsic(b);
        }
        else
        {
            if (replaced)
                W = ReplacedWidth(b, c);
            else
            {
                float spec = cs.Width.Unit is LU.MinContent or LU.MaxContent or LU.FitContent ? float.NaN : SpecToBorder(b, cs.Width, c.CbW, true);
                if (!float.IsNaN(spec))
                    W = spec;
                else
                {
                    float avail = c.AvailW - b.MarginLeft - b.MarginRight;
                    if (cs.Width.Unit == LU.MinContent)
                        W = Intrinsic(b).min;
                    else if (cs.Width.Unit == LU.MaxContent)
                        W = Intrinsic(b).max;
                    else if (shrink || cs.Width.Unit == LU.FitContent)
                    {
                        var (mn, mx) = Intrinsic(b);
                        // [dom-fixes] percentage padding counts as 0 in the intrinsic sizes but is real here: shrink-to-fit
                        // sizes the content box, so the resolved percentage padding comes on top (an inline-block with
                        // padding-left: 100% is its text plus the container's width, like Chrome)
                        float pct = PercentPaddingH(b);
                        W = MathF.Min(MathF.Max(mn + pct, avail), mx + pct);
                    }
                    else
                        W = avail;
                }
            }
            W = ClampSize(b, W, c.CbW, true);
        }
        W = LUFloor(W);

        // ── auto margins (normal-flow blocks with a definite width) ──
        if (inFlowBlock && !b.InlineLevel && cs.Float == Float.None && float.IsNaN(c.FixedW))
        {
            bool la = cs.MarginLeft.IsAuto, ra = cs.MarginRight.IsAuto;
            float free = c.AvailW - W - b.MarginLeft - b.MarginRight;
            if (la && ra)
            {
                b.MarginLeft = LUFloor(MathF.Max(0, free / 2));
                b.MarginRight = MathF.Max(0, free - b.MarginLeft);
            }
            else if (la)
                b.MarginLeft = MathF.Max(0, free);
            else if (ra)
                b.MarginRight = free;
            else
                b.MarginRight = free + b.MarginRight;   // over-constrained (ltr): margin-right absorbs
            if (!ra && !la)
                b.MarginRight = cs.MarginRight.IsAuto ? 0 : LUFloor(cs.MarginRight.Resolve(c.CbW));   // keep the specified value for queries
        }

        // ── height known up front? ──
        float H = float.NaN;
        if (!float.IsNaN(c.FixedH))
            H = c.FixedH;
        else if (replaced)
            H = ReplacedHeight(b, c, W);
        else if (cell)
        {
        }   // [dom-layout] a cell's height is a minimum (applied after its content)
        else
        {
            float spec = SpecToBorder(b, cs.Height, c.CbH, false);
            if (!float.IsNaN(spec))
                H = ClampSize(b, spec, c.CbH, false);
            else if (!cs.AspectRatioAuto && cs.AspectRatio > 0)
            {
                // aspect-ratio: the content (or border) box keeps the ratio
                float cw = cs.BoxSizing == BoxSizing.BorderBox ? W : W - HorizEdges(b);
                float ch = cw / cs.AspectRatio;
                H = ClampSize(b, cs.BoxSizing == BoxSizing.BorderBox ? ch : ch + VertEdges(b), c.CbH, false);
            }
        }
        b.W = W;
        b.HeightDefinite = !float.IsNaN(H);
        // styled scrollbars take their room out of the content box (between the border and the padding box): the box keeps
        // its size, the content area shrinks (an auto height grows by a horizontal bar)
        var (sbw, sbh) = ScrollbarGutter(b);
        if (sbw > 0 || sbh > 0)
        {
            b.SbW = sbw;
            b.SbH = sbh;
            b.BorderR += sbw;
            b.BorderB += sbh;
        }
        float contentW = MathF.Max(0, W - HorizEdges(b));
        float cbHChildren = float.IsNaN(H) ? float.NaN : MathF.Max(0, H - VertEdges(b));

        // ── children ──
        float contentH = 0;
        b.Lines = null;
        b.FirstBaseline = b.LastBaseline = float.NaN;
        b.EscTop = default;
        b.EscBottom = default;
        b.CollapsesThrough = false;
        switch (b.Kind)
        {
            case BoxKind.Replaced:
                contentH = float.IsNaN(H) ? 0 : H - VertEdges(b);
                b.FirstBaseline = b.LastBaseline = float.NaN;
                ReplacedBaseline(b);
                break;
            case BoxKind.Flex:
                {
                    long pt = Prof.T();
                    contentH = FlexLayout(b, contentW, cbHChildren, c);
                    Prof.Add("layout.flex", pt);
                    break;
                }
            case BoxKind.Grid:
                {
                    long pt = Prof.T();
                    contentH = GridLayout(b, contentW, cbHChildren, c);
                    Prof.Add("layout.grid", pt);
                    break;
                }
            default:
                {
                    // [dom-layout] a block formatting context root starts an empty float context (floats inside it raise its
                    // auto height: CSS 2.1 §10.6.7)
                    FloatCtx? savedFc = _fc;
                    LayoutBox? savedRoot = _fcRoot;
                    if (bfcRoot)
                    {
                        _fc = null;
                        _fcRoot = b;
                    }
                    bool activeAtStart = FloatsActive;
                    b.HasFloats = false;
                    try
                    {
                        if (cs.IsMulticol)
                            contentH = LayoutMulticol(b, contentW, cbHChildren);   // [dom-layout] Layout/Multicol.cs
                        else if (HasIfc(b))
                        {
                            long pt = Prof.T();
                            contentH = InlineLayout(b, contentW, cbHChildren);
                            Prof.Add("layout.inline", pt);
                            if (DOM.newerBrowserRules && contentH == 0 && float.IsNaN(H) && !bfcRoot)
                                b.CollapsesThrough = IsEmptyBlock(b);
                        }
                        else
                            contentH = LayoutBlockChildren(b, contentW, cbHChildren, float.IsNaN(H));
                        if (bfcRoot && _fc != null && _fc.Count > 0)
                            contentH = MathF.Max(contentH, _fc.MaxBottom() - b.ContentY);
                    }
                    finally { if (bfcRoot) { _fc = savedFc; _fcRoot = savedRoot; } }
                    b.FloatLayout = !bfcRoot && (activeAtStart || b.HasFloats || FloatsActive);
                    break;
                }
        }
        if (b.Kind == BoxKind.Block && cs.WebkitBox && IsLineClampBox(cs))
            contentH = LineClamp(b, cs.LineClamp, contentH);
        if (cs.ContainerType == 2 || (cs.Contain & ComputedStyle.CtSize) != 0)
            contentH = 0;   // [dom-layout] container-type: size → size containment (an auto height ignores the content); [scroll] contain: size
        b.ContentBlockH = contentH;
        if (float.IsNaN(H))
        {
            H = contentH + VertEdges(b);
            if (cell)
            {
                float spec = SpecToBorder(b, cs.Height, float.NaN, false);
                if (!float.IsNaN(spec))
                    H = MathF.Max(H, spec);
            }
            else
                H = ClampSize(b, H, c.CbH, false);
        }
        b.H = LUFloor(H);
        // [dom-layout] a flex / grid container's out-of-flow children are aligned in its content box (StaticFlexShift); with an
        // auto height that box was unknown while the items were placed (flex: NaN → no cross shift: an absolutely positioned
        // counter in an align-items: center row sat at the top — Chrome 156 centres it), and min-height can still grow it
        if (b.Kind is BoxKind.Flex or BoxKind.Grid)
            foreach (var ch in b.Children)
            if (ch.OutOfFlow && ch.StaticFlex)
                ch.StaticAreaH = b.H - VertEdges(b);

        if (b.MarkerBox != null)
            PlaceOutsideMarker(b);   // [dom-layout] list item ::marker

        // buttons centre their content vertically (Chrome's anonymous inner box)
        if (b.Element is HTMLButtonElement && b.Kind == BoxKind.Block)
        {
            float extra = b.H - VertEdges(b) - contentH;
            if (extra > 0.01f)
                ShiftChildren(b, LUFloor(extra / 2));
        }

        // [underhock] a box that covers a scroller (inset: 0) has the scroller's old size until it is laid out again, and a
        // larger old size would call for a scroll bar
        if (DOM.newerBrowserRules && b.Parent != null && cs.IsScrollContainer && IsContainingBlock(b))
            LayoutOutOfFlow(b, isRoot: false);
        // relative offsets of in-flow children are applied by the container layouts; scroll extent:
        ComputeScrollExtent(b);
        // overflow: auto with a styled scrollbar: add / drop the gutter when the overflow changed, and lay out again
        if (b.IsScroller && StyledScrollbar(b) is { } sbs && sbs.Display != Display.None)
        {
            bool needV = cs.OverflowY == Overflow.Auto && b.ScrollH > b.H - b.BorderT - b.BorderB + 0.5f;
            bool needH = cs.OverflowX == Overflow.Auto && b.ScrollW > b.W - b.BorderL - b.BorderR + 0.5f;
            if ((needV && !b.SbV) || (needH && !b.SbHz) || (b.SbPass == 0 && ((!needV && b.SbV) || (!needH && b.SbHz))))
            {
                if (b.SbPass < 3)
                {
                    b.SbPass++;
                    b.SbV = needV || (b.SbV && b.SbPass > 1);
                    b.SbHz = needH || (b.SbHz && b.SbPass > 1);
                    b.NeedsLayout = true;
                    b.HasLastConstraint = false;
                    foreach (var ch in b.Children)
                    {
                        ch.NeedsLayout = true;
                    }
                    LayoutBlockLevel(b, c, inFlowBlock);
                    b.SbPass = 0;
                    return;
                }
            }
        }
        b.LastConstraint = c;
        b.HasLastConstraint = true;
        b.NeedsLayout = false;
        b.ChildNeedsLayout = false;
        b.LastW = b.W;
        b.LastH = b.H;

        // a positioned box is the containing block of its out-of-flow descendants
        if (b.Parent != null && IsContainingBlock(b))
        {
            long pt = Prof.T();
            LayoutOutOfFlow(b, isRoot: false);
            Prof.Add("layout.oof", pt);
        }
    }

    /// <summary>
    /// Size of a box under constraint <paramref name="c"/> for a container's measuring pass (flex cross sizes, grid row
    /// heights) without disturbing its final layout: an unchanged box answers from its layout (same constraint) or from the
    /// measure cache; otherwise it is laid out and the result remembered.
    /// </summary>
    internal static (float w, float h, float firstBaseline, float lastBaseline) MeasureBlockLevel(LayoutBox b, LayoutConstraint c, bool inFlowBlock)
    {
        if (!b.NeedsLayout && !b.ChildNeedsLayout)
        {
            if (b.HasLastConstraint && b.LastConstraint.Equals(c) && b.LastInFlowBlock == inFlowBlock)
                return (b.W, b.H, b.FirstBaseline, b.LastBaseline);
            if (b.HasMeasure && b.MeasureConstraint.Equals(c))
                return (b.MeasureW, b.MeasureH, b.MeasureFirstBaseline, b.MeasureLastBaseline);
        }
        _measuring++;
        try
        {
            LayoutBlockLevel(b, c, inFlowBlock);
        }
        finally { _measuring--; }
        b.MeasureConstraint = c;
        b.HasMeasure = true;
        b.MeasureW = b.W;
        b.MeasureH = b.H;
        b.MeasureFirstBaseline = b.FirstBaseline;
        b.MeasureLastBaseline = b.LastBaseline;
        return (b.W, b.H, b.FirstBaseline, b.LastBaseline);
    }

    private static void ShiftChildren(LayoutBox b, float dy)
    {
        foreach (var ch in b.Children)
        if (!ch.OutOfFlow)
            ShiftBox(ch, dy);
        if (b.Lines != null)
        foreach (var l in b.Lines)
        {
            l.Top += dy;
            l.Baseline += dy;
        }
        if (!float.IsNaN(b.FirstBaseline))
            b.FirstBaseline += dy;
        if (!float.IsNaN(b.LastBaseline))
            b.LastBaseline += dy;
    }

    /// <summary>Move an in-flow child down: text / inline boxes through their fragments (IFC-root space, their own X / Y
    /// stay the relative offset), everything else by its Y.</summary>
    private static void ShiftBox(LayoutBox x, float dy)
    {
        if (x.Kind is BoxKind.Text or BoxKind.Inline)
        {
            ShiftFragments(x, dy);
            if (x.Kind == BoxKind.Inline)
            foreach (var c in x.Children)
            if (!c.OutOfFlow)
                ShiftBox(c, dy);
            return;
        }
        x.Y += dy;
    }

    private static void ShiftFragments(LayoutBox x, float dy)
    {
        if (x.Fragments != null)
            for (int i = 0; i < x.Fragments.Count; i++)
            {
                var f = x.Fragments[i];
                f.Y += dy;
                f.Baseline += dy;
                x.Fragments[i] = f;
            }
    }

    internal static bool IsContainingBlock(LayoutBox b) => b.Parent == null || b.Style.IsPositioned || b.Style.ContainsFixed;

    // ── block formatting context: block children with margin collapsing ─────────

    private static float LayoutBlockChildren(LayoutBox b, float contentW, float cbH, bool heightAuto)
    {
        bool bfc = IsBfcRoot(b);
        bool collapseTop = !bfc && b.BorderT == 0 && b.PadT == 0;
        bool collapseBottom = !bfc && heightAuto && b.BorderB == 0 && b.PadB == 0;
        var strut = new Strut();
        float y = 0;                // content-box y of the bottom of the last placed in-flow box (margins pending in strut)
        bool first = true;
        float cx = b.ContentX, cy = b.ContentY;
        float firstBase = float.NaN, lastBase = float.NaN;
        var (ox, oy) = BfcOrigin(b);   // [dom-layout] b's border box in its block formatting context (floats)
        foreach (var ch in b.Children)
        {
            if (ch.OutOfFlow)
            {
                ch.StaticX = cx;
                ch.StaticY = cy + y + (first && collapseTop ? 0 : strut.Value);
                ch.StaticFromInline = false;
                ch.StaticFlex = false;
                continue;
            }
            if (ch.IsFloat)
            {
                // [dom-layout] a float in block flow: at the current position after the margins collected so far (Chrome)
                PlaceFloat(ch, contentW, cbH, oy + cy + y + (first && collapseTop ? 0 : strut.Value), ox + cx, ox + cx + contentW, ox, oy);
                continue;
            }
            var cc = new LayoutConstraint(contentW, contentW, cbH);
            // [dom-layout] where the child will be (its BFC offset, for floats): from the margins it collapsed last time
            float mt = ch.Style.MarginTop.IsAuto ? 0 : LUFloor(ch.Style.MarginTop.Resolve(contentW));
            float ml = ch.Style.MarginLeft.IsAuto ? 0 : LUFloor(ch.Style.MarginLeft.Resolve(contentW));
            var est = Strut.Of(mt);
            est.Add(ch.EscTop);
            var withEst = strut;
            withEst.Add(est);
            float estY = first && collapseTop ? cy + y : cy + y + withEst.Value;
            // clearance (CSS 2.1 §9.5.2): the border edge goes down to the cleared floats' bottom, margins stop collapsing
            float clearY = float.NaN;
            if (ch.Style.Clear != Clear.None && FloatsActive)
            {
                float cl = _fc!.ClearY(ch.Style.Clear) - oy;
                if (estY < cl - 0.001f)
                    clearY = cl;
            }
            // a block formatting context root does not overlap the floats: it narrows (auto width) or moves down
            float avoidX = float.NaN;
            if (IsBfcRoot(ch) && FloatsActive)
            {
                float hy = oy + (float.IsNaN(clearY) ? estY : clearY);
                var (ax, ay, ac) = AvoidFloats(ch, contentW, cbH, ox + cx, hy);
                avoidX = ax - ox;
                cc = ac;
                if (ay > hy + 0.001f)
                    clearY = ay - oy;
            }
            ch.BfcX = ox + cx + ml;
            ch.BfcY = oy + (float.IsNaN(clearY) ? estY : clearY);
            int mark = _fc?.Count ?? 0;
            var saveStrut = strut;
            float saveY = y;
            bool saveFirst = first;
            var saveEsc = b.EscTop;
            for (int pass = 0; ; pass++)
            {
                LayoutBlockLevel(ch, cc, inFlowBlock: true);
                var top = Strut.Of(ch.MarginTop);
                top.Add(ch.EscTop);
                ch.X = float.IsNaN(avoidX) ? cx + ch.MarginLeft : avoidX;
                if (ch.CollapsesThrough && float.IsNaN(clearY))
                {
                    strut.Add(top);
                    var through = Strut.Of(ch.MarginBottom);
                    through.Add(ch.EscBottom);
                    ch.Y = cy + y + (first && collapseTop ? 0 : strut.Value);
                    strut.Add(through);
                }
                else
                {
                    if (!float.IsNaN(clearY))
                    {
                        // the margins collected above stay with what precedes (they escape if nothing came before)
                        if (first && collapseTop)
                            b.EscTop = strut;
                        ch.Y = clearY;
                    }
                    else
                    {
                        strut.Add(top);
                        if (first && collapseTop)
                        {
                            b.EscTop = strut;
                            ch.Y = cy + y;
                        }
                        else
                            ch.Y = cy + y + strut.Value;
                    }
                    y = ch.Y - cy + ch.H;
                    strut = Strut.Of(ch.MarginBottom);
                    strut.Add(ch.EscBottom);
                    first = false;
                }
                // [dom-layout] floats: a wrong estimate of the child's BFC offset placed its lines / floats wrongly — redo once
                bool sensitive = FloatsActive || (_fc != null && _fc.Count > mark);
                if (pass > 0 || !sensitive || MathF.Abs(oy + ch.Y - ch.BfcY) < 0.01f || IsBfcRoot(ch))
                    break;
                _fc?.Truncate(mark);
                ch.BfcY = oy + ch.Y;
                ch.NeedsLayout = true;
                strut = saveStrut;
                y = saveY;
                first = saveFirst;
                b.EscTop = saveEsc;
            }
            if (ch.CollapsesThrough && float.IsNaN(clearY))
            {
                ApplyRelativeInFlow(ch, contentW, cbH);
                continue;
            }
            if (float.IsNaN(firstBase) && !float.IsNaN(ch.FirstBaseline))
                firstBase = ch.Y + ch.FirstBaseline;
            if (!float.IsNaN(ch.LastBaseline))
                lastBase = ch.Y + ch.LastBaseline;
            ApplyRelativeInFlow(ch, contentW, cbH);
        }
        b.FirstBaseline = firstBase;
        b.LastBaseline = lastBase;
        if (first)
        {
            // no in-flow content: the box may collapse through
            if (collapseTop && collapseBottom && b.Style.Height.IsAuto && b.Style.MinHeight is { IsAuto: true } or { Unit: LU.Px, Px: 0 })
            {
                b.CollapsesThrough = true;
                b.EscTop = strut;
                b.EscBottom = default;
                return 0;
            }
            if (collapseBottom)
            {
                b.EscBottom = strut;
                return 0;
            }
            return collapseTop ? 0 : strut.Value;
        }
        if (collapseBottom)
        {
            b.EscBottom = strut;
            return y;
        }
        return y + strut.Value;
    }

    /// <summary>[dom-layout] Where a block formatting context root goes beside the current floats: the first position at or
    /// below <paramref name="y"/> (BFC coordinates) where its border box fits between them for its whole height (its margins
    /// may overlap them, like Chrome); an auto width takes the space there. Returns its border-box x, y and the constraint
    /// to lay it out with.</summary>
    private static (float x, float y, LayoutConstraint c) AvoidFloats(LayoutBox ch, float contentW, float cbH, float cLeft, float y)
    {
        var fc = _fc!;
        var cs = ch.Style;
        float mL = cs.MarginLeft.IsAuto ? 0 : LUFloor(cs.MarginLeft.Resolve(contentW)), mR = cs.MarginRight.IsAuto ? 0 : LUFloor(cs.MarginRight.Resolve(contentW));
        bool autoW = cs.Width.IsAuto && ch.Kind is not (BoxKind.Replaced or BoxKind.Table);
        float cRight = cLeft + contentW;
        var c0 = new LayoutConstraint(contentW, contentW, cbH);
        for (int guard = 0; guard < 1000; guard++)
        {
            var (l, r) = fc.Range(y, 0.001f, cLeft, cRight);
            float left = MathF.Max(cLeft + mL, l), right = MathF.Min(cRight - mR, r);
            var c = autoW ? new LayoutConstraint(contentW, contentW, cbH, MathF.Max(0, right - left), float.NaN) : c0;
            LayoutBlockLevel(ch, c, inFlowBlock: true);
            var (l2, r2) = fc.Range(y, ch.H, cLeft, cRight);
            float left2 = MathF.Max(cLeft + mL, l2), right2 = MathF.Min(cRight - mR, r2);
            float nb = fc.NextBottom(y);
            if ((right2 - left2 >= ch.W - 0.01f && (!autoW || right2 - left2 >= right - left - 0.01f)) || float.IsPositiveInfinity(nb))
                return (left2, y, c);
            y = nb;
        }
        return (cLeft + mL, y, c0);
    }

    // ── relative positioning ─────────────────────────────────────────────────────

    /// <summary>Offset an in-flow box by its relative insets (CSS 9.4.3).</summary>
    internal static void ApplyRelativeInFlow(LayoutBox ch, float cbW, float cbH)
    {
        ApplyRelative(ch, cbW, cbH);
        ch.X += ch.RelX;
        ch.Y += ch.RelY;
    }

    internal static void ApplyRelative(LayoutBox b, float cbW, float cbH)
    {
        b.RelX = b.RelY = 0;
        var cs = b.Style;
        if (cs.Position is not (Position.Relative or Position.Sticky))
            return;
        if (cs.Position == Position.Sticky)
            return;
        if (!cs.Left.IsAuto)
            b.RelX = cs.Left.Resolve(cbW);
        else if (!cs.Right.IsAuto)
            b.RelX = -cs.Right.Resolve(cbW);
        if (!cs.Top.IsAuto && !(cs.Top.HasPercent && float.IsNaN(cbH)))
            b.RelY = cs.Top.Resolve(cbH);
        else if (!cs.Bottom.IsAuto && !(cs.Bottom.HasPercent && float.IsNaN(cbH)))
            b.RelY = -cs.Bottom.Resolve(cbH);
        b.RelX = LUFloor(b.RelX);
        b.RelY = LUFloor(b.RelY);
    }

    // ── out-of-flow (absolute / fixed) ───────────────────────────────────────────

    private static readonly List<LayoutBox> _absScratch = new();

    /// <summary>Lay out the out-of-flow boxes whose containing block is <paramref name="cb"/> (the root: the viewport).</summary>
    internal static void LayoutOutOfFlow(LayoutBox cb, bool isRoot)
    {
        var list = new List<LayoutBox>();
        Collect(cb, cb, list, isRoot);
        if (list.Count == 0)
            return;
        foreach (var ab in list)
            LayoutAbsolute(ab, cb, isRoot);
    }

    private static void Collect(LayoutBox cb, LayoutBox b, List<LayoutBox> list, bool isRoot)
    {
        foreach (var ch in b.Children)
        {
            if (ch.OutOfFlow)
            {
                // fixed boxes belong to the viewport (unless a transformed / filtered ancestor contains them): they are
                // laid out once every ancestor has its final position (see FlushDeferredFixed)
                if (ch.Style.Position == Position.Fixed && !isRoot && !cb.Style.ContainsFixed)
                {
                    DeferFixed(ch);
                    continue;
                }
                list.Add(ch);
                continue;   // its own descendants are handled when it is laid out (it is a containing block)
            }
            if (ch.Kind == BoxKind.Text)
                continue;
            if (IsContainingBlock(ch) && ch.Kind != BoxKind.Inline)
                continue;
            Collect(cb, ch, list, isRoot);
        }
    }

    private static readonly List<LayoutBox> _deferredFixed = new();

    private static void DeferFixed(LayoutBox b)
    {
        if (b.FixedDeferred)
            return;
        b.FixedDeferred = true;
        _deferredFixed.Add(b);
    }

    /// <summary>Lay out the fixed boxes found under non-root containing blocks during this layout, against their real
    /// containing block (the viewport, or the nearest transformed / filtered ancestor), now that the ancestors are placed.</summary>
    internal static void FlushDeferredFixed(LayoutBox? root)
    {
        for (int i = 0; i < _deferredFixed.Count; i++)   // laying one out may defer nested ones (appended)
        {
            var f = _deferredFixed[i];
            f.FixedDeferred = false;
            if (!f.Rendered || !f.OutOfFlow || f.Style.Position != Position.Fixed || !LayoutEngine.AttachedTo(f, root))
                continue;
            var (cb, isRoot) = LayoutEngine.ContainingBlockOf(f);
            LayoutAbsolute(f, cb, isRoot);
        }
        _deferredFixed.Clear();
    }

    /// <summary>Offset of box <paramref name="b"/>'s border box from <paramref name="anc"/>'s border box (summing the parents).</summary>
    internal static (float x, float y) OffsetTo(LayoutBox b, LayoutBox anc)
    {
        float x = 0, y = 0;
        for (var p = b; p != null && p != anc; p = p.Parent)
        {
            x += p.X;
            y += p.Y;
        }
        return (x, y);
    }

    private static void LayoutAbsolute(LayoutBox ab, LayoutBox cb, bool isRoot)
    {
        // [dom-layout] an out-of-flow box with marks below it that this pass's BuildTree never walked down to: marks stop at
        // an out-of-flow box (it is a relayout root), but an outer layout — its containing block laid out again, an earlier
        // root in ProcessRoots, the deferred fixed boxes — can reach it first; ProcessRoots then finds it clean and skips it.
        // Build its boxes now, or it lays out its old child list (a label hidden by a container query kept its width).
        if (!_builtOof.Contains(ab) && (ab.TreeDirty || ab.ChildNeedsLayout || ab.NeedsLayout) && ab.Element != null)
            BuildRelayoutRoot(ab);
        var cs = ab.Style;
        bool viewport = isRoot || (cs.Position == Position.Fixed && !cb.Style.ContainsFixed);
        // the containing block: the padding box of cb (the viewport for the root / fixed)
        float cbX, cbY, cbW, cbH;
        if (viewport)
        {
            cbX = 0;
            cbY = 0;
            cbW = DOM.ViewportWidth;
            cbH = DOM.ViewportHeight;
        }
        else
        {
            cbX = cb.BorderL;
            cbY = cb.BorderT;
            cbW = MathF.Max(0, cb.W - cb.BorderL - cb.BorderR);
            cbH = MathF.Max(0, cb.H - cb.BorderT - cb.BorderB);
        }
        // the abs box's parent offset relative to cb (the box is attached to its DOM parent box)
        var parent = ab.Parent!;
        var (px, py) = viewport && isRoot ? OffsetTo(parent, null!) : OffsetTo(parent, cb);
        if (viewport && !isRoot)
            (px, py) = OffsetTo(parent, null!);
        if (viewport && !isRoot && cb.Parent != null)
        { /* fixed under a non-root cb: viewport space */
        }
        // static position (parent space → cb space)
        float sx = ab.StaticX + px - cbX, sy = ab.StaticY + py - cbY;

        ResolveEdges(ab, cbW);
        bool lA = cs.Left.IsAuto, rA = cs.Right.IsAuto, tA = cs.Top.IsAuto, bA = cs.Bottom.IsAuto;
        float left = lA ? 0 : LUFloor(cs.Left.Resolve(cbW)), right = rA ? 0 : LUFloor(cs.Right.Resolve(cbW));
        float top = tA ? 0 : LUFloor(cs.Top.Resolve(cbH)), bottom = bA ? 0 : LUFloor(cs.Bottom.Resolve(cbH));

        // ── horizontal (CSS 2.1 §10.3.7) ──
        float fixedW = float.NaN;
        bool wAuto = cs.Width.IsAuto && ab.Kind != BoxKind.Replaced;
        if (wAuto && !lA && !rA)
        {
            float avail = cbW - left - right - ab.MarginLeft - ab.MarginRight;
            fixedW = ClampSize(ab, MathF.Max(0, avail), cbW, true);
        }
        float availW = cbW - (lA ? 0 : left) - (rA ? 0 : right);
        if (lA && rA)
            availW = cbW - sx;
        var c = new LayoutConstraint(MathF.Max(0, availW), cbW, cbH, fixedW, float.NaN);
        // height: top + bottom set and auto height → stretch
        bool hAuto = cs.Height.IsAuto && ab.Kind != BoxKind.Replaced;
        if (hAuto && !tA && !bA)
        {
            float availH = cbH - top - bottom - ab.MarginTop - ab.MarginBottom;
            c = new LayoutConstraint(c.AvailW, cbW, cbH, fixedW, ClampSize(ab, MathF.Max(0, availH), cbH, false));
        }
        LayoutBlockLevel(ab, c, inFlowBlock: false);

        float x;
        if (!lA && !rA && !wAuto && (cs.MarginLeft.IsAuto || cs.MarginRight.IsAuto))
        {
            float free = cbW - left - right - ab.W;
            if (cs.MarginLeft.IsAuto && cs.MarginRight.IsAuto)
            {
                ab.MarginLeft = MathF.Max(0, free / 2);
                ab.MarginRight = free - ab.MarginLeft;
            }
            else if (cs.MarginLeft.IsAuto)
                ab.MarginLeft = free - ab.MarginRight;
            else
                ab.MarginRight = free - ab.MarginLeft;
            x = left + ab.MarginLeft;
        }
        else if (!lA)
            x = left + ab.MarginLeft;
        else if (!rA)
            x = cbW - right - ab.MarginRight - ab.W;
        else
            x = sx + ab.MarginLeft + StaticFlexShift(ab, horizontal: true);

        float y;
        if (!tA && !bA && !hAuto && (cs.MarginTop.IsAuto || cs.MarginBottom.IsAuto))
        {
            float free = cbH - top - bottom - ab.H;
            if (cs.MarginTop.IsAuto && cs.MarginBottom.IsAuto)
            {
                ab.MarginTop = MathF.Max(0, free / 2);
                ab.MarginBottom = free - ab.MarginTop;
            }
            else if (cs.MarginTop.IsAuto)
                ab.MarginTop = free - ab.MarginBottom;
            else
                ab.MarginBottom = free - ab.MarginTop;
            y = top + ab.MarginTop;
        }
        else if (!tA)
            y = top + ab.MarginTop;
        else if (!bA)
            y = cbH - bottom - ab.MarginBottom - ab.H;
        else
            y = sy + ab.MarginTop + StaticFlexShift(ab, horizontal: false);

        // into the parent's space
        float nx = LUFloor(x + cbX - px), ny = LUFloor(y + cbY - py);
        if (nx != ab.X || ny != ab.Y)
            Paint.Painter.Invalidate(ab);
        ab.X = nx;
        ab.Y = ny;
        ab.RelX = ab.RelY = 0;
    }

    /// <summary>[dom-layout] The offset of a flex container's out-of-flow child from the content-box start along one axis:
    /// justify-content on the main axis, align-self on the cross axis, as if it were the container's only item.</summary>
    private static float StaticFlexShift(LayoutBox ab, bool horizontal)
    {
        if (!ab.StaticFlex)
            return 0;
        bool main = horizontal == ab.StaticRow;
        float area = horizontal ? ab.StaticAreaW : ab.StaticAreaH;
        if (float.IsNaN(area))
            return 0;
        float free = area - (horizontal ? ab.MarginLeft + ab.W + ab.MarginRight : ab.MarginTop + ab.H + ab.MarginBottom);
        if (main)
        {
            var j = ab.StaticJustify;
            float f = j switch
            {
                Align.Center or Align.SpaceAround or Align.SpaceEvenly => free / 2,
                Align.FlexEnd or Align.End or Align.Right => free,
                _ => 0,
            };
            if (ab.StaticMainEnd && j is Align.Normal or Align.FlexStart or Align.SpaceBetween or Align.Stretch)
                f = free;
            else if (ab.StaticMainEnd && j is Align.FlexEnd)
                f = 0;
            return LUFloor(f);
        }
        return LUFloor(ab.StaticAlign switch
        {
            Align.Center => free / 2,
            Align.FlexEnd or Align.End or Align.SelfEnd => free,
            _ => 0,
        });
    }

    // ── scroll extent ────────────────────────────────────────────────────────────

    /// <summary>Scrollable overflow of a box (relative to its padding box): content + descendants' border boxes (not
    /// through other clipping boxes).</summary>
    private static void ComputeScrollExtent(LayoutBox b)
    {
        b.IsScroller = b.Style.IsScrollContainer;
        float pw = b.W - b.BorderL - b.BorderR, ph = b.H - b.BorderT - b.BorderB;
        float maxX = pw, maxY = ph;
        if (b.IsScroller)
        {
            // Margins and the end padding belong to the scroller's own content. With the newer rules a box further in,
            // which hangs out of its parent, counts as it is (a page that fitted got a scroll bar as long as the page).
            void Visit(LayoutBox p, float ox, float oy, bool isOwn)
            {
                foreach (var ch in p.Children)
                {
                    if (ch.Kind == BoxKind.Text)
                    {
                        if (ch.Fragments != null)
                        foreach (var f in ch.Fragments)
                        {
                            maxX = MathF.Max(maxX, ox + f.X + f.W - b.BorderL);
                            maxY = MathF.Max(maxY, oy + f.Y + f.H - b.BorderT);
                        }
                        continue;
                    }
                    if (ch.Kind == BoxKind.Inline)
                    {
                        if (ch.Fragments != null)
                        foreach (var f in ch.Fragments)
                        {
                            maxX = MathF.Max(maxX, ox + f.X + f.W - b.BorderL);
                            maxY = MathF.Max(maxY, oy + f.Y + f.H - b.BorderT);
                        }
                        Visit(ch, ox, oy, isOwn);
                        continue;
                    }
                    if (ch.Kind == BoxKind.Break)
                        continue;
                    // [scroll] an absolutely positioned / fixed box adds to the scroller's overflow only when it is in its
                    // scrolled content (its containing block is the scroller or inside it — Chrome)
                    if (ch.OutOfFlow && !InScrolledContent(ch, b))
                        continue;
                    float x1 = ox + ch.X + ch.W - b.BorderL, y1 = oy + ch.Y + ch.H - b.BorderT;
                    if (isOwn)
                    {
                        x1 += ch.MarginRight;
                        y1 += EndMargin(ch);
                    }
                    // in-flow content also extends by the container's end padding
                    if (!ch.OutOfFlow && isOwn)
                    {
                        x1 += b.PadR;
                        y1 += b.PadB;
                    }
                    maxX = MathF.Max(maxX, x1);
                    maxY = MathF.Max(maxY, y1);
                    if (!ch.ClipsOverflow)
                        Visit(ch, ox + ch.X, oy + ch.Y, !DOM.newerBrowserRules);
                }
            }
            Visit(b, 0, 0, true);
            // the end padding also comes after the last line of text that stands in the scroller itself
            if (DOM.newerBrowserRules && b.Kind == BoxKind.Block && HasIfc(b))
                maxY = MathF.Max(maxY, b.PadT + b.ContentBlockH + b.PadB);
            // [dom-fixes] a textarea scrolls its text (its wrapped lines)
            if (b.Element is HTMLTextAreaElement ta)
                maxY = MathF.Max(maxY, Paint.Controls.TextAreaContentHeight(b, ta));
        }
        b.ScrollW = maxX;
        b.ScrollH = maxY;
        if (b.Element != null && b.IsScroller)
        {
            if (_measuring > 0)
                _clampLater.Add(b);
            else
                ClampScroll(b);
        }
    }

    /// <summary>The margin below a box in a scroller; with the newer rules also the one of its last child that goes through
    /// it.</summary>
    private static float EndMargin(LayoutBox box)
    {
        if (!DOM.newerBrowserRules || box.OutOfFlow)
            return box.MarginBottom;
        var margin = Strut.Of(box.MarginBottom);
        margin.Add(box.EscBottom);
        return margin.Value;
    }

    // [dom-layout] a measuring pass (a flex item sized before it is stretched, a grid / table cell measured first) lays boxes
    // out at sizes they may not keep — a stretched scroller at its whole content height: clamping its scroll offset there
    // dropped it to 0, so a scrolled pane jumped to the top whenever something inside it changed. Scrollers met while
    // measuring are clamped once the layout is done (ClampDeferredScroll), at the size they kept.
    private static int _measuring;
    private static readonly List<LayoutBox> _clampLater = new();

    private static void ClampScroll(LayoutBox b)
    {
        var e = b.Element!;
        float pw = b.W - b.BorderL - b.BorderR, ph = b.H - b.BorderT - b.BorderB;
        e._scrollX = Math.Clamp(e._scrollX, 0, MathF.Max(0, b.ScrollW - pw));
        e._scrollY = Math.Clamp(e._scrollY, 0, MathF.Max(0, b.ScrollH - ph));
    }

    private static void ClampDeferredScroll()
    {
        if (_clampLater.Count == 0)
            return;
        foreach (var b in _clampLater)
            if (b.IsScroller && b.Element is { } e && ReferenceEquals(e._box, b))
                ClampScroll(b);
        _clampLater.Clear();
    }
}
