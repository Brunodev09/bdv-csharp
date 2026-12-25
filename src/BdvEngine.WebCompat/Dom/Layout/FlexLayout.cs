using BdvEngine.Dom.Css;

namespace BdvEngine.Dom.Layout;

internal static partial class LayoutEngine
{
    private sealed class FlexItem
    {
        public LayoutBox Box = null!;
        public float Base, Hypo, Target, MinMain, MaxMain;    // border-box main sizes
        public float MarginMainStart, MarginMainEnd, MarginCrossStart, MarginCrossEnd;
        public bool AutoMainStart, AutoMainEnd, AutoCrossStart, AutoCrossEnd;
        public float Grow, Shrink;
        public float MainEdges;                                // padding + border on the main axis
        public bool Frozen;
        public float Cross;                                    // border-box cross size
        public float MainPos, CrossPos;
        public Align AlignSelf;
        public float Baseline;                                 // from the item's border-box top (row)
        public float OuterMain => Target + MarginMainStart + MarginMainEnd;
        public float OuterHypo => Hypo + MarginMainStart + MarginMainEnd;
        public float OuterCross => Cross + MarginCrossStart + MarginCrossEnd;
    }

    private sealed class FlexLine
    {
        public List<FlexItem> Items = new();
        public float Cross, CrossPos, MaxBaseline;
    }

    /// <summary>Flexbox (CSS Flexible Box Layout §9). Returns the content-box height.</summary>
    private static float FlexLayout(LayoutBox b, float contentW, float contentH, LayoutConstraint outer)
    {
        var cs = b.Style;
        bool row = !cs.IsColumnFlex;
        bool reverse = cs.FlexDirection is FlexDirection.RowReverse or FlexDirection.ColumnReverse;
        bool wrap = cs.FlexWrap != FlexWrap.NoWrap;
        bool wrapReverse = cs.FlexWrap == FlexWrap.WrapReverse;
        float mainAvail = row ? contentW : contentH;           // NaN: indefinite (column, auto height)
        float crossAvail = row ? contentH : contentW;
        float mainGap = GapPx(row ? cs.ColumnGap : cs.RowGap, row ? contentW : contentH);
        float crossGap = GapPx(row ? cs.RowGap : cs.ColumnGap, row ? contentH : contentW);
        float cx = b.ContentX, cy = b.ContentY;

        var items = new List<FlexItem>();
        var ordered = b.Children.Where(c => !c.OutOfFlow).OrderBy(c => c.Style.Order).ToList();   // stable
        foreach (var ch in b.Children)
            if (ch.OutOfFlow)
            {
                ch.StaticX = cx;
                ch.StaticY = cy;
                ch.StaticFromInline = false;
                // [dom-layout] CSS Flexbox §4.1: placed as if it were the sole flex item
                ch.StaticFlex = true;
                ch.StaticRow = row;
                ch.StaticMainEnd = reverse;
                ch.StaticAreaW = contentW;
                ch.StaticAreaH = float.IsNaN(contentH) ? float.NaN : contentH;
                ch.StaticJustify = cs.JustifyContent;
                var al = ch.Style.AlignSelf is Align.Auto ? cs.AlignItems : ch.Style.AlignSelf;
                ch.StaticAlign = wrapReverse && al is Align.FlexStart or Align.Start ? Align.FlexEnd : al;
            }

        foreach (var ch in ordered)
        {
            var ics = ch.Style;
            ResolveEdges(ch, contentW);
            var it = new FlexItem { Box = ch, Grow = ics.FlexGrow, Shrink = ics.FlexShrink };
            if (row)
            {
                it.MarginMainStart = ch.MarginLeft;
                it.MarginMainEnd = ch.MarginRight;
                it.MarginCrossStart = ch.MarginTop;
                it.MarginCrossEnd = ch.MarginBottom;
                it.AutoMainStart = ics.MarginLeft.IsAuto;
                it.AutoMainEnd = ics.MarginRight.IsAuto;
                it.AutoCrossStart = ics.MarginTop.IsAuto;
                it.AutoCrossEnd = ics.MarginBottom.IsAuto;
            }
            else
            {
                it.MarginMainStart = ch.MarginTop;
                it.MarginMainEnd = ch.MarginBottom;
                it.MarginCrossStart = ch.MarginLeft;
                it.MarginCrossEnd = ch.MarginRight;
                it.AutoMainStart = ics.MarginTop.IsAuto;
                it.AutoMainEnd = ics.MarginBottom.IsAuto;
                it.AutoCrossStart = ics.MarginLeft.IsAuto;
                it.AutoCrossEnd = ics.MarginRight.IsAuto;
            }
            it.AlignSelf = ics.AlignSelf is Align.Auto ? cs.AlignItems : ics.AlignSelf;
            if (it.AlignSelf is Align.Normal)
                it.AlignSelf = Align.Stretch;
            if (it.AlignSelf == Align.Baseline && !row)
                it.AlignSelf = Align.FlexStart;

            // ── flex base size ──
            float basis = float.NaN;
            var fb = ics.FlexBasis;
            if (fb.IsLength && !(fb.HasPercent && float.IsNaN(mainAvail)))
                basis = SpecToBorder(ch, fb, mainAvail, row);
            if (float.IsNaN(basis) && (fb.IsAuto))
            {
                var mainSpec = row ? ics.Width : ics.Height;
                if (ch.Kind == BoxKind.Replaced)
                {
                    var c0 = new LayoutConstraint(row ? contentW : crossAvail, contentW, contentH);
                    basis = row ? ReplacedWidth(ch, c0) : ReplacedHeight(ch, c0, ReplacedWidth(ch, c0));
                }
                else
                    basis = SpecToBorder(ch, mainSpec, row ? mainAvail : mainAvail, row);
            }
            if (float.IsNaN(basis))
            {
                // content size
                if (row)
                    basis = DOM.newerBrowserRules ? MaxContentBeforeLimits(ch) : Intrinsic(ch).max;
                else
                    basis = MeasureColumnItemHeight(ch, it, crossAvail, contentW, contentH, cs);
            }
            it.Base = basis;
            it.MainEdges = row ? HorizEdges(ch) : VertEdges(ch);
            // min / max main
            float autoMin = 0;
            var minSpec = row ? ics.MinWidth : ics.MinHeight;
            // [dom-layout] min-size: auto is 0 only for scroll containers (overflow: clip is not one — Chrome's img)
            bool scrollC = (row ? ics.OverflowX : ics.OverflowY) is Overflow.Hidden or Overflow.Scroll or Overflow.Auto;
            if (minSpec.IsAuto && !scrollC && ch.Kind != BoxKind.Replaced)
            {
                float contentMin = row ? ContentMinContent(ch) : MeasureColumnItemHeight(ch, it, crossAvail, contentW, contentH, cs);
                float specified = SpecToBorder(ch, row ? ics.Width : ics.Height, mainAvail, row);
                autoMin = float.IsNaN(specified) ? contentMin : MathF.Min(contentMin, specified);
                float mx = SpecToBorder(ch, row ? ics.MaxWidth : ics.MaxHeight, mainAvail, row);
                if (!float.IsNaN(mx))
                    autoMin = MathF.Min(autoMin, mx);
            }
            else if (minSpec.IsAuto && !scrollC && ch.Kind == BoxKind.Replaced)
            {
                // [dom-layout] content size suggestion: the natural size, or a definite cross size through the natural ratio
                var (iw, ih) = ReplacedIntrinsic(ch);
                float content = row ? iw : ih;
                float ratio = ch.Element is HTMLImageElement { _res: { Failed: false, Width: > 0, Height: > 0 } r } ? (float)r.Width / r.Height : ch.IntrinsicRatio;
                var crossSpec = row ? ics.Height : ics.Width;
                if (DOM.newerBrowserRules && IsFormControlBox(ch))
                {
                    // [underhock] a slider or a field has no ratio to keep, and one of a percentage of the row's width may
                    // be pressed down to nothing (CSS Sizing: compressible replaced elements)
                    ratio = 0;
                    if (row && ics.Width.HasPercent)
                        content = 0;
                }
                if (ratio > 0 && crossSpec.IsPx)
                {
                    float c = crossSpec.Px - (ics.BoxSizing == BoxSizing.BorderBox ? (row ? VertEdges(ch) : HorizEdges(ch)) : 0);
                    content = row ? c * ratio : c / ratio;
                }
                autoMin = MathF.Min(basis, content + (row ? HorizEdges(ch) : VertEdges(ch)));
            }
            it.MinMain = minSpec.IsAuto ? autoMin : SpecToBorder(ch, minSpec, mainAvail, row);
            if (float.IsNaN(it.MinMain))
                it.MinMain = 0;
            it.MinMain = MathF.Max(it.MinMain, row ? HorizEdges(ch) : VertEdges(ch));
            float maxM = SpecToBorder(ch, row ? ics.MaxWidth : ics.MaxHeight, mainAvail, row);
            it.MaxMain = float.IsNaN(maxM) ? float.PositiveInfinity : maxM;
            it.Hypo = Math.Clamp(it.Base, it.MinMain, MathF.Max(it.MinMain, it.MaxMain));
            items.Add(it);
        }

        // ── lines ──
        var lines = new List<FlexLine>();
        {
            var cur = new FlexLine();
            float used = 0;
            foreach (var it in items)
            {
                float add = it.OuterHypo + (cur.Items.Count > 0 ? mainGap : 0);
                if (wrap && cur.Items.Count > 0 && !float.IsNaN(mainAvail) && used + add > mainAvail + 0.01f)
                {
                    lines.Add(cur);
                    cur = new FlexLine();
                    used = 0;
                    add = it.OuterHypo;
                }
                cur.Items.Add(it);
                used += add;
            }
            lines.Add(cur);
        }

        // ── resolve flexible lengths ──
        // [dom-layout] a column container with an indefinite height: its main size is the sum of the hypothetical sizes
        // clamped by its min / max-height, and the items flex into that (CSS Flexbox §9.2 step 4, Blink)
        float flexAvail = mainAvail;
        if (float.IsNaN(mainAvail) && !row)
        {
            float hypo = 0;
            foreach (var line in lines)
                hypo = MathF.Max(hypo, line.Items.Sum(i => i.OuterHypo) + mainGap * Math.Max(0, line.Items.Count - 1));
            float clamped = ClampCrossContent(b, hypo, outer);
            if (MathF.Abs(clamped - hypo) > 0.001f)
                flexAvail = clamped;
        }
        float mainUsedMax = 0;
        foreach (var line in lines)
        {
            ResolveFlexibleLengths(line, flexAvail, mainGap);
            float sum = line.Items.Sum(i => i.OuterMain) + mainGap * Math.Max(0, line.Items.Count - 1);
            mainUsedMax = MathF.Max(mainUsedMax, sum);
        }
        float containerMain = !float.IsNaN(flexAvail) ? flexAvail : ClampMainContent(b, mainUsedMax, row, outer);

        // ── cross sizes ──
        bool singleDefinite = !wrap && !float.IsNaN(crossAvail);
        foreach (var line in lines)
        {
            float maxAbove = 0, maxBelow = 0;
            foreach (var it in line.Items)
            {
                var ics0 = it.Box.Style;
                bool willStretch = it.AlignSelf == Align.Stretch && (row ? ics0.Height.IsAuto : ics0.Width.IsAuto) && !it.AutoCrossStart && !it.AutoCrossEnd;
                LayoutItem(it, row, contentW, contentH, crossAvail, stretchTo: float.NaN, measure: willStretch);
                if (row && it.AlignSelf is Align.Baseline or Align.LastBaseline)
                {
                    float bl = float.IsNaN(it.Box.FirstBaseline) ? it.Cross : it.Box.FirstBaseline;
                    it.Baseline = bl;
                    maxAbove = MathF.Max(maxAbove, it.MarginCrossStart + bl);
                    maxBelow = MathF.Max(maxBelow, it.OuterCross - it.MarginCrossStart - bl);
                }
            }
            float lineCross = line.Items.Count == 0 ? 0 : line.Items.Max(i => i.OuterCross);
            if (maxAbove + maxBelow > 0)
                lineCross = MathF.Max(lineCross, maxAbove + maxBelow);
            line.MaxBaseline = maxAbove;
            line.Cross = singleDefinite ? crossAvail : lineCross;
        }
        float crossContent = lines.Sum(l => l.Cross) + crossGap * Math.Max(0, lines.Count - 1);
        float containerCross;
        if (!float.IsNaN(crossAvail))
            containerCross = crossAvail;
        else
        {
            containerCross = crossContent;
            // column flex in a shrink-to-fit / auto-width container: cross = the widest line
        }
        // single-line, indefinite cross: the line takes the container's (content-based, min/max clamped) cross size
        if (!wrap && float.IsNaN(crossAvail) && lines.Count == 1)
        {
            float clamped = row ? ClampCrossContent(b, crossContent, outer) : crossContent;
            lines[0].Cross = clamped;
            containerCross = clamped;
        }

        // ── align-content ──
        if (wrap || lines.Count > 1)
        {
            float freeCross = containerCross - crossContent;
            var ac = cs.AlignContent;
            float start = 0, between = crossGap;
            int n = lines.Count;
            if (ac is Align.Normal or Align.Stretch && freeCross > 0)
            {
                float extra = freeCross / n;
                foreach (var l in lines)
                    l.Cross += extra;
            }
            else
                switch (ac)
                {
                    case Align.FlexEnd:
                    case Align.End:
                        start = freeCross;
                        break;
                    case Align.Center:
                        start = freeCross / 2;
                        break;
                    case Align.SpaceBetween:
                        if (n > 1 && freeCross > 0)
                            between = crossGap + freeCross / (n - 1);
                        break;
                    case Align.SpaceAround:
                        if (freeCross > 0)
                        {
                            between = crossGap + freeCross / n;
                            start = freeCross / n / 2;
                        }
                        break;
                    case Align.SpaceEvenly:
                        if (freeCross > 0)
                        {
                            between = crossGap + freeCross / (n + 1);
                            start = freeCross / (n + 1);
                        }
                        break;
                }
            float pos = start;
            foreach (var l in lines)
            {
                l.CrossPos = pos;
                pos += l.Cross + between;
            }
        }
        else if (lines.Count == 1)
            lines[0].CrossPos = 0;

        // ── stretch + cross alignment + main alignment ──
        float firstBaseline = float.NaN;
        foreach (var line in lines)
        {
            foreach (var it in line.Items)
            {
                var ics = it.Box.Style;
                bool crossAuto = row ? ics.Height.IsAuto : ics.Width.IsAuto;
                if (it.AlignSelf == Align.Stretch && crossAuto && !it.AutoCrossStart && !it.AutoCrossEnd)
                {
                    float target = line.Cross - it.MarginCrossStart - it.MarginCrossEnd;
                    float clampedT = ClampSize(it.Box, MathF.Max(0, target), row ? contentH : contentW, !row);
                    if (Math.Abs(clampedT - it.Cross) > 0.001f || true)
                        LayoutItem(it, row, contentW, contentH, crossAvail, stretchTo: clampedT);
                }
                // cross position within the line
                float free = line.Cross - it.OuterCross;
                float cp;
                if (it.AutoCrossStart || it.AutoCrossEnd)
                    cp = it.AutoCrossStart && it.AutoCrossEnd ? MathF.Max(0, free) / 2 : it.AutoCrossStart ? MathF.Max(0, free) : 0;
                else
                    cp = it.AlignSelf switch
                    {
                        Align.FlexEnd or Align.End or Align.SelfEnd => free,
                        Align.Center => free / 2,
                        Align.Baseline or Align.LastBaseline when row => line.MaxBaseline - it.Baseline - it.MarginCrossStart,
                        _ => 0,
                    };
                if (wrapReverse && it.AlignSelf is Align.FlexStart or Align.Start)
                    cp = free;
                else if (wrapReverse && it.AlignSelf is Align.FlexEnd or Align.End)
                    cp = 0;
                it.CrossPos = line.CrossPos + cp + it.MarginCrossStart;
            }
            // main axis: auto margins, then justify-content
            float used = line.Items.Sum(i => i.OuterMain) + mainGap * Math.Max(0, line.Items.Count - 1);
            float freeMain = containerMain - used;
            int autoN = line.Items.Sum(i => (i.AutoMainStart ? 1 : 0) + (i.AutoMainEnd ? 1 : 0));
            float startM = 0, betweenM = mainGap, autoEach = 0;
            if (autoN > 0)
            {
                if (freeMain > 0)
                    autoEach = freeMain / autoN;
            }
            else
            {
                int n = line.Items.Count;
                var jc = cs.JustifyContent;
                switch (jc)
                {
                    case Align.FlexEnd:
                    case Align.End:
                        startM = freeMain;
                        break;
                    case Align.Center:
                        startM = freeMain / 2;
                        break;
                    case Align.SpaceBetween:
                        if (n > 1 && freeMain > 0)
                            betweenM = mainGap + freeMain / (n - 1);
                        else if (freeMain < 0)
                            startM = 0;
                        break;
                    case Align.SpaceAround:
                        if (freeMain > 0)
                        {
                            betweenM = mainGap + freeMain / n;
                            startM = freeMain / n / 2;
                        }
                        else
                            startM = freeMain / 2;
                        break;
                    case Align.SpaceEvenly:
                        if (freeMain > 0)
                        {
                            betweenM = mainGap + freeMain / (n + 1);
                            startM = freeMain / (n + 1);
                        }
                        else
                            startM = freeMain / 2;
                        break;
                    case Align.Left:
                        startM = reverse ? freeMain : 0;
                        break;
                    case Align.Right:
                        startM = reverse ? 0 : freeMain;
                        break;
                }
                if (reverse && jc is Align.Start or Align.End)
                    startM = jc == Align.Start ? freeMain : 0;
            }
            float pos = startM;
            foreach (var it in line.Items)
            {
                if (it.AutoMainStart)
                    pos += autoEach;
                pos += it.MarginMainStart;
                it.MainPos = pos;
                pos += it.Target + it.MarginMainEnd;
                if (it.AutoMainEnd)
                    pos += autoEach;
                pos += betweenM;
            }
            // place
            foreach (var it in line.Items)
            {
                var ch = it.Box;
                float mainPos = reverse ? containerMain - it.MainPos - it.Target : it.MainPos;
                float crossPos = wrapReverse ? containerCross - it.CrossPos - it.Cross : it.CrossPos;
                if (row)
                {
                    ch.X = LUFloor(cx + mainPos);
                    ch.Y = LUFloor(cy + crossPos);
                }
                else
                {
                    ch.X = LUFloor(cx + crossPos);
                    ch.Y = LUFloor(cy + mainPos);
                }
                ApplyRelativeInFlow(ch, contentW, contentH);
                if (float.IsNaN(firstBaseline) && line == lines[0])
                {
                    float bl = ch.FirstBaseline;
                    if (!float.IsNaN(bl))
                        firstBaseline = ch.Y + bl;
                }
            }
        }
        // container baseline: the first item that has one, else synthesized from the first item's border box bottom
        if (float.IsNaN(firstBaseline) && items.Count > 0)
        {
            var f0 = lines[0].Items.FirstOrDefault()?.Box;
            if (f0 != null)
                firstBaseline = f0.Y + f0.H;
        }
        b.FirstBaseline = firstBaseline;
        b.LastBaseline = firstBaseline;
        return row ? containerCross : containerMain;
    }

    private static float GapPx(Len g, float basis) => g.Unit == LU.Normal ? 0 : LUFloor(g.Resolve(float.IsNaN(basis) ? 0 : basis));

    private static float ClampMainContent(LayoutBox b, float content, bool row, LayoutConstraint outer)
    {
        // a column flex container with auto height: its content height (min/max-height applied by the caller)
        return content;
    }

    private static float ClampCrossContent(LayoutBox b, float content, LayoutConstraint outer)
    {
        // row container with auto height: the content cross size, clamped by min/max-height of the container's content box
        var cs = b.Style;
        float edges = VertEdges(b);
        float mn = SpecToBorder(b, cs.MinHeight, outer.CbH, false), mx = SpecToBorder(b, cs.MaxHeight, outer.CbH, false);
        float v = content + edges;
        if (!float.IsNaN(mx))
            v = MathF.Min(v, mx);
        if (!float.IsNaN(mn))
            v = MathF.Max(v, mn);
        return MathF.Max(0, v - edges);
    }

    /// <summary>Height of a column-flex item laid out at its cross size (for its flex base size / min-height: auto).</summary>
    private static float MeasureColumnItemHeight(LayoutBox ch, FlexItem it, float crossAvail, float contentW, float contentH, ComputedStyle container)
    {
        var ics = ch.Style;
        float w;
        bool stretch = it.AlignSelf == Align.Stretch && ics.Width.IsAuto && !it.AutoCrossStart && !it.AutoCrossEnd;
        if (stretch)
            w = MathF.Max(0, crossAvail - it.MarginCrossStart - it.MarginCrossEnd);
        else
        {
            float spec = SpecToBorder(ch, ics.Width, contentW, true);
            if (!float.IsNaN(spec))
                w = spec;
            else
            {
                var (mn, mx) = Intrinsic(ch);
                w = MathF.Min(MathF.Max(mn, crossAvail - it.MarginCrossStart - it.MarginCrossEnd), mx);
            }
        }
        w = ClampSize(ch, w, contentW, true);
        float hs = SpecToBorder(ch, ics.Height, contentH, false);
        return MeasureBlockLevel(ch, new LayoutConstraint(contentW, contentW, contentH, w, float.IsNaN(hs) ? float.NaN : hs), inFlowBlock: false).h;
    }

    /// <summary>Lay out an item with its resolved main size (and a stretched cross size when given).</summary>
    private static void LayoutItem(FlexItem it, bool row, float contentW, float contentH, float crossAvail, float stretchTo, bool measure = false)
    {
        var ch = it.Box;
        var ics = ch.Style;
        float fixedW, fixedH;
        if (row)
        {
            fixedW = it.Target;
            fixedH = !float.IsNaN(stretchTo) ? stretchTo : float.NaN;
            if (float.IsNaN(fixedH))
            {
                float hs = ch.Kind == BoxKind.Replaced ? float.NaN : SpecToBorder(ch, ics.Height, contentH, false);
                if (!float.IsNaN(hs))
                    fixedH = DOM.newerBrowserRules ? ClampSize(ch, hs, contentH, false) : hs;
            }
        }
        else
        {
            fixedH = it.Target;
            if (!float.IsNaN(stretchTo))
                fixedW = stretchTo;
            else
            {
                float spec = SpecToBorder(ch, ics.Width, contentW, true);
                if (!float.IsNaN(spec))
                    fixedW = ClampSize(ch, spec, contentW, true);
                else if (ch.Kind == BoxKind.Replaced)
                    fixedW = ReplacedWidth(ch, new LayoutConstraint(contentW, contentW, contentH));
                else
                {
                    var (mn, mx) = Intrinsic(ch);
                    fixedW = ClampSize(ch, MathF.Min(MathF.Max(mn, crossAvail - it.MarginCrossStart - it.MarginCrossEnd), mx), contentW, true);
                    if (float.IsNaN(crossAvail))
                        fixedW = ClampSize(ch, mx, contentW, true);
                }
            }
        }
        var lc = new LayoutConstraint(row ? it.Target : contentW, contentW, contentH, fixedW, fixedH);
        if (measure)
        {
            // the item will be stretched (laid out again at the line's cross size): this pass only sizes it
            var (mw, mh, _, _) = MeasureBlockLevel(ch, lc, inFlowBlock: false);
            it.Cross = row ? mh : mw;
            return;
        }
        LayoutBlockLevel(ch, lc, inFlowBlock: false);
        it.Cross = row ? ch.H : ch.W;
    }

    /// <summary>CSS Flexbox §9.7 "Resolving Flexible Lengths".</summary>
    private static void ResolveFlexibleLengths(FlexLine line, float avail, float gap)
    {
        var its = line.Items;
        foreach (var it in its)
        {
            it.Frozen = false;
            it.Target = it.Hypo;
        }
        if (float.IsNaN(avail))
        {
            foreach (var it in its)
                it.Frozen = true;
            return;
        }
        float gaps = gap * Math.Max(0, its.Count - 1);
        float sumHypo = its.Sum(i => i.OuterHypo) + gaps;
        bool grow = sumHypo < avail;
        // freeze inflexible items
        foreach (var it in its)
        {
            float factor = grow ? it.Grow : it.Shrink;
            if (factor == 0 || (grow && it.Base > it.Hypo) || (!grow && it.Base < it.Hypo))
            {
                it.Frozen = true;
                it.Target = it.Hypo;
            }
        }
        float initialFree = avail - gaps - its.Sum(i => i.Frozen ? i.Target + i.MarginMainStart + i.MarginMainEnd : i.Base + i.MarginMainStart + i.MarginMainEnd);
        for (int guard = 0; guard < its.Count + 2; guard++)
        {
            var unfrozen = its.Where(i => !i.Frozen).ToList();
            if (unfrozen.Count == 0)
                break;
            float free = avail - gaps - its.Sum(i => i.Frozen ? i.Target + i.MarginMainStart + i.MarginMainEnd : i.Base + i.MarginMainStart + i.MarginMainEnd);
            float sumFactors = unfrozen.Sum(i => grow ? i.Grow : i.Shrink);
            if (sumFactors < 1)
            {
                float scaled = initialFree * sumFactors;
                if (MathF.Abs(scaled) < MathF.Abs(free))
                    free = scaled;
            }
            // Blink: each item's share is rounded to a LayoutUnit, taken from what is left (last item first), weights by
            // the content-box flex base size when shrinking
            double rem = free, wsum = 0;
            foreach (var it in unfrozen)
                wsum += grow ? it.Grow : it.Shrink * MathF.Max(0, it.Base - it.MainEdges);
            for (int k = unfrozen.Count - 1; k >= 0; k--)
            {
                var it = unfrozen[k];
                double w = grow ? it.Grow : it.Shrink * MathF.Max(0, it.Base - it.MainEdges);
                double extra = wsum > 0 ? rem * w / wsum : 0;
                float share = (float)(Math.Round(extra * 64, MidpointRounding.AwayFromZero) / 64);
                it.Target = it.Base + share;
                rem -= share;
                wsum -= w;
            }
            // clamp + violations
            float totalViolation = 0;
            var minV = new List<FlexItem>();
            var maxV = new List<FlexItem>();
            foreach (var it in unfrozen)
            {
                float clamped = Math.Clamp(it.Target, it.MinMain, MathF.Max(it.MinMain, it.MaxMain));
                float v = clamped - it.Target;
                if (v > 0)
                    minV.Add(it);
                else if (v < 0)
                    maxV.Add(it);
                totalViolation += v;
                it.Target = clamped;
            }
            if (MathF.Abs(totalViolation) < 0.001f)
            {
                foreach (var it in unfrozen)
                    it.Frozen = true;
                break;
            }
            if (totalViolation > 0)
            foreach (var it in minV)
                it.Frozen = true;
            else
            foreach (var it in maxV)
                it.Frozen = true;
        }
        foreach (var it in its)
            it.Target = LUFloor(it.Target);
    }
}
