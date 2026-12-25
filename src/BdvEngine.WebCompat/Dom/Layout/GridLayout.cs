using BdvEngine.Dom.Css;

namespace BdvEngine.Dom.Layout;

internal static partial class LayoutEngine
{
    private sealed class GridItem
    {
        public LayoutBox Box = null!;
        public int Row, Col, RowSpan = 1, ColSpan = 1;
    }

    /// <summary>The track list of a container axis with auto-repeat expanded for the available size.</summary>
    private static List<TrackSize> ExpandTracks(TrackList? tl, float avail, float gap)
    {
        var r = new List<TrackSize>();
        if (tl == null)
            return r;
        r.AddRange(tl.Before);
        if (tl.AutoRepeat != null)
        {
            int count = 1;
            if (!float.IsNaN(avail))
            {
                float fixedSum = 0;
                foreach (var t in tl.Before.Concat(tl.After))
                    fixedSum += TrackFixed(t, avail) + gap;
                float rep = 0;
                foreach (var t in tl.AutoRepeat)
                    rep += TrackFixed(t, avail) + gap;
                if (rep > 0)
                    count = Math.Max(1, (int)MathF.Floor((avail - fixedSum + gap) / rep));
            }
            for (int i = 0; i < count; i++)
                r.AddRange(tl.AutoRepeat);
        }
        r.AddRange(tl.After);
        return r;
    }

    private static float TrackFixed(TrackSize t, float basis)
    {
        switch (t.Kind)
        {
            case TrackKind.Fixed:
                return t.L.Resolve(float.IsNaN(basis) ? 0 : basis);
            case TrackKind.MinMax:
                float a = t.Min != null && t.Min.Kind == TrackKind.Fixed ? TrackFixed(t.Min, basis) : 0;
                float b = t.Max != null && t.Max.Kind == TrackKind.Fixed ? TrackFixed(t.Max, basis) : 0;
                return MathF.Max(a, b);
            case TrackKind.FitContent:
                return t.L.Resolve(float.IsNaN(basis) ? 0 : basis);
        }
        return 0;
    }

    private static List<GridItem> PlaceGridItems(LayoutBox b, int explicitCols, int explicitRows, out int colsOut, out int rowsOut)
    {
        int cols, rows;
        var cs = b.Style;
        bool colFlow = cs.GridAutoFlow is GridAutoFlow.Column or GridAutoFlow.ColumnDense;
        var items = new List<GridItem>();
        var occupied = new HashSet<(int r, int c)>();
        cols = Math.Max(1, explicitCols);
        rows = Math.Max(0, explicitRows);
        int ResolveLine(GridLine l, int explicitCount) => l.Line > 0 ? l.Line - 1 : l.Line < 0 ? explicitCount + 1 + l.Line : -1;
        var ordered = b.Children.Where(c => !c.OutOfFlow).OrderBy(c => c.Style.Order).ToList();
        foreach (var ch in b.Children)
        if (ch.OutOfFlow)
        {
            ch.StaticX = b.ContentX;
            ch.StaticY = b.ContentY;
            ch.StaticFlex = false;
        }
        // pass 1: resolve definite positions / spans
        foreach (var ch in ordered)
        {
            var ics = ch.Style;
            var gi = new GridItem { Box = ch, Row = -1, Col = -1 };
            (gi.Col, gi.ColSpan) = Span(ics.GridColumnStart, ics.GridColumnEnd, explicitCols);
            (gi.Row, gi.RowSpan) = Span(ics.GridRowStart, ics.GridRowEnd, explicitRows);
            items.Add(gi);
        }
        (int start, int span) Span(GridLine s, GridLine e, int count)
        {
            int a = ResolveLine(s, count), z = ResolveLine(e, count);
            if (a >= 0 && z >= 0)
            {
                if (z < a)
                    (a, z) = (z, a);
                return (a, Math.Max(1, z - a));
            }
            if (a >= 0)
                return (a, e.Span > 0 ? e.Span : 1);
            if (z >= 0)
            {
                int sp = s.Span > 0 ? s.Span : 1;
                return (Math.Max(0, z - sp), sp);
            }
            return (-1, Math.Max(1, Math.Max(s.Span, e.Span)));
        }
        foreach (var gi in items)
        if (gi.Col >= 0)
            cols = Math.Max(cols, gi.Col + gi.ColSpan);
        foreach (var gi in items)
        if (gi.Row >= 0)
            rows = Math.Max(rows, gi.Row + gi.RowSpan);
        void Occupy(GridItem gi)
        {
            for (int r = gi.Row; r < gi.Row + gi.RowSpan; r++)
            for (int c = gi.Col; c < gi.Col + gi.ColSpan; c++)
                occupied.Add((r, c));
        }
        bool Free(int r, int c, int rs, int csn)
        {
            if (!colFlow && c + csn > cols)
                return false;
            for (int y = r; y < r + rs; y++)
            for (int x = c; x < c + csn; x++)
            if (occupied.Contains((y, x)))
                return false;
            return true;
        }
        foreach (var gi in items)
        if (gi.Col >= 0 && gi.Row >= 0)
            Occupy(gi);
        // items locked to a row
        foreach (var gi in items.Where(i => i.Row >= 0 && i.Col < 0))
        {
            int c = 0;
            while (!Free(gi.Row, c, gi.RowSpan, gi.ColSpan))
                c++;
            gi.Col = c;
            cols = Math.Max(cols, c + gi.ColSpan);
            Occupy(gi);
        }
        // auto placement (sparse, row-major unless grid-auto-flow: column)
        int curR = 0, curC = 0;
        foreach (var gi in items)
        {
            if (gi.Row >= 0 && gi.Col >= 0)
                continue;
            if (!colFlow)
            {
                if (gi.Col >= 0)
                {
                    if (gi.Col < curC)
                        curR++;
                    curC = gi.Col;
                    while (!Free(curR, curC, gi.RowSpan, gi.ColSpan))
                        curR++;
                }
                else
                {
                    if (gi.ColSpan > cols)
                        cols = gi.ColSpan;
                    while (!Free(curR, curC, gi.RowSpan, gi.ColSpan))
                    {
                        curC++;
                        if (curC + gi.ColSpan > cols)
                        {
                            curC = 0;
                            curR++;
                        }
                    }
                }
                gi.Row = curR;
                gi.Col = curC;
                curC += gi.ColSpan;
                if (curC >= cols)
                {
                    curC = 0;
                    curR++;
                }
            }
            else
            {
                int rmax = Math.Max(1, rows);
                while (!Free(curR, curC, gi.RowSpan, gi.ColSpan))
                {
                    curR++;
                    if (curR + gi.RowSpan > rmax)
                    {
                        curR = 0;
                        curC++;
                    }
                }
                gi.Row = curR;
                gi.Col = curC;
                curR += gi.RowSpan;
                if (curR >= rmax)
                {
                    curR = 0;
                    curC++;
                }
            }
            Occupy(gi);
            rows = Math.Max(rows, gi.Row + gi.RowSpan);
            cols = Math.Max(cols, gi.Col + gi.ColSpan);
        }
        colsOut = cols;
        rowsOut = rows;
        return items;
    }

    /// <summary>Size tracks: fixed, auto / min-content / max-content (item contributions), minmax, fit-content, fr.</summary>
    private static float[] SizeTracks(List<TrackSize> tracks, float avail, float gap, List<GridItem> items, bool columns,
                                      Func<GridItem, (float min, float max)> contrib, Align justify, bool stretchAuto,
                                      Func<GridItem, float, float>? minimumOf = null)
    {
        int n = tracks.Count;
        var size = new float[n];
        var limit = new float[n];
        var fr = new float[n];
        for (int i = 0; i < n; i++)
        {
            var t = tracks[i];
            var minT = t.Kind == TrackKind.MinMax ? t.Min! : t;
            var maxT = t.Kind == TrackKind.MinMax ? t.Max! : t;
            size[i] = minT.Kind is TrackKind.Fixed ? TrackFixed(minT, avail) : 0;
            if (maxT.Kind == TrackKind.Fr)
            {
                fr[i] = maxT.Fr;
                limit[i] = float.PositiveInfinity;
            }
            else if (maxT.Kind is TrackKind.Fixed)
                limit[i] = MathF.Max(size[i], TrackFixed(maxT, avail));
            else
                limit[i] = -1;   // content-based
        }
        // single-span item contributions to content-sized tracks
        var maxContent = new float[n];
        var minContent = new float[n];
        // [qa-final] the items' MINIMUM contributions (CSS Grid §12.3 + §6.6) — what an `auto` min sizing function (auto, 1fr,
        // minmax(auto, …), fit-content()) sizes from when the grid itself is not under a min-/max-content constraint: an item
        // with `min-width: 0` (or a scroll container) contributes its used minimum, not its min-content. Chrome: `1fr` beside
        // a wide table in a `min-width: 0` item takes the leftover space (the table overflows the item); before, the fr track
        // was blown out to the table's min-content and pushed the next column out of the grid.
        var minimum = new float[n];
        foreach (var gi in items)
        {
            int start = columns ? gi.Col : gi.Row, span = columns ? gi.ColSpan : gi.RowSpan;
            if (start < 0 || start >= n)
                continue;
            var (mn, mx) = contrib(gi);
            if (span == 1)
            {
                minContent[start] = MathF.Max(minContent[start], mn);
                maxContent[start] = MathF.Max(maxContent[start], mx);
                minimum[start] = MathF.Max(minimum[start], minimumOf != null ? minimumOf(gi, mn) : mn);
            }
        }
        // spanning items: distribute what the spanned content tracks lack, evenly
        foreach (var gi in items)
        {
            int start = columns ? gi.Col : gi.Row, span = columns ? gi.ColSpan : gi.RowSpan;
            if (span <= 1 || start < 0)
                continue;
            int end = Math.Min(n, start + span);
            // an item spanning a flexible track sizes the fr tracks only (CSS Grid §12.5 step 4): the auto tracks it crosses
            // keep their own content's size (`auto 1fr auto` with a full-width bottom row: Darker Below's paper doll)
            bool crossesFlex = false;
            float sumF = 0;
            for (int i = start; i < end; i++)
            if (fr[i] > 0)
            {
                crossesFlex = true;
                sumF += fr[i];
            }
            if (crossesFlex)
            {
                // the max-content the spanned tracks lack goes to the fr tracks, by flex factor (used when the available size
                // is indefinite: a max-content grid); their bases stay (such an item's automatic minimum size is zero, §6.6)
                var (_, mxF) = contrib(gi);
                float haveMax = gap * (end - start - 1);
                for (int i = start; i < end; i++)
                    haveMax += Math.Max(size[i], maxContent[i]);
                if (mxF > haveMax)
                for (int i = start; i < end; i++)
                if (fr[i] > 0)
                    maxContent[i] += (mxF - haveMax) * fr[i] / sumF;
                continue;
            }
            var (mn, mx) = contrib(gi);
            float have = 0;
            int contentTracks = 0;
            for (int i = start; i < end; i++)
            {
                have += Math.Max(size[i], maxContent[i]);
                if (limit[i] < 0 && fr[i] == 0)
                    contentTracks++;
            }
            have += gap * (end - start - 1);
            if (mx > have && contentTracks > 0)
                for (int i = start; i < end; i++)
                if (limit[i] < 0 && fr[i] == 0)
                    maxContent[i] += (mx - have) / contentTracks;
        }
        for (int i = 0; i < n; i++)
        {
            var t = tracks[i];
            var minT = t.Kind == TrackKind.MinMax ? t.Min! : t;
            var maxT = t.Kind == TrackKind.MinMax ? t.Max! : t;
            // base size from the min sizing function
            if (minT.Kind is TrackKind.MinContent)
                size[i] = MathF.Max(size[i], minContent[i]);
            else if (minT.Kind is TrackKind.Auto)
                size[i] = MathF.Max(size[i], minimum[i]);
            else if (minT.Kind is TrackKind.MaxContent)
                size[i] = MathF.Max(size[i], maxContent[i]);
            else if (minT.Kind == TrackKind.Fr)
                size[i] = MathF.Max(size[i], minimum[i]);
            else if (minT.Kind == TrackKind.FitContent)
                size[i] = MathF.Max(size[i], minimum[i]);
            // growth limit from the max sizing function
            if (limit[i] < 0)
            {
                limit[i] = maxT.Kind switch
                {
                    TrackKind.MinContent => minContent[i],
                    TrackKind.FitContent => MathF.Min(maxContent[i], MathF.Max(minContent[i], TrackFixed(maxT, avail))),
                    _ => maxContent[i],
                };
                limit[i] = MathF.Max(limit[i], size[i]);
            }
        }
        float gaps = gap * Math.Max(0, n - 1);
        // maximize: grow non-flexible tracks toward their limits with the free space
        if (!float.IsNaN(avail))
        {
            float free = avail - gaps - size.Sum();
            for (int guard = 0; guard < 8 && free > 0.01f; guard++)
            {
                var growable = Enumerable.Range(0, n).Where(i => fr[i] == 0 && size[i] < limit[i] - 0.001f).ToList();
                if (growable.Count == 0)
                    break;
                float share = free / growable.Count;
                foreach (var i in growable)
                {
                    float add = MathF.Min(share, limit[i] - size[i]);
                    size[i] += add;
                    free -= add;
                }
            }
        }
        else
        {
            for (int i = 0; i < n; i++)
            if (fr[i] == 0)
                size[i] = MathF.Max(size[i], limit[i]);
        }
        // flexible tracks
        float sumFr = fr.Sum();
        if (sumFr > 0)
        {
            if (!float.IsNaN(avail))
            {
                float leftover = avail - gaps - Enumerable.Range(0, n).Where(i => fr[i] == 0).Sum(i => size[i]);
                // the flex fraction, treating tracks whose base exceeds their share as inflexible
                var flex = Enumerable.Range(0, n).Where(i => fr[i] > 0).ToList();
                float frSize = 0;
                for (int guard = 0; guard < 8; guard++)
                {
                    float sf = MathF.Max(1, flex.Sum(i => fr[i]));
                    frSize = flex.Count == 0 ? 0 : MathF.Max(0, leftover) / sf;
                    var violating = flex.Where(i => size[i] > frSize * fr[i] + 0.001f).ToList();
                    if (violating.Count == 0)
                        break;
                    foreach (var v in violating)
                    {
                        leftover -= size[v];
                        flex.Remove(v);
                    }
                }
                foreach (var i in flex)
                    size[i] = MathF.Max(size[i], frSize * fr[i]);
            }
            else
            {
                // indefinite: fr tracks take their max-content contributions (scaled to the largest fraction)
                float frSize = 0;
                for (int i = 0; i < n; i++)
                if (fr[i] > 0)
                    frSize = MathF.Max(frSize, maxContent[i] / MathF.Max(fr[i], 1e-6f));
                for (int i = 0; i < n; i++)
                if (fr[i] > 0)
                    size[i] = MathF.Max(size[i], frSize * fr[i]);
            }
        }
        // stretch auto tracks (justify/align-content: normal / stretch)
        if (stretchAuto && !float.IsNaN(avail) && justify is Align.Normal or Align.Stretch && sumFr == 0)
        {
            float free = avail - gaps - size.Sum();
            var autos = Enumerable.Range(0, n).Where(i => (tracks[i].Kind == TrackKind.Auto) || (tracks[i].Kind == TrackKind.MinMax && tracks[i].Max!.Kind == TrackKind.Auto)).ToList();
            if (free > 0 && autos.Count > 0)
            foreach (var i in autos)
                size[i] += free / autos.Count;
        }
        for (int i = 0; i < n; i++)
            size[i] = LUFloor(size[i]);
        return size;
    }

    private static float GridLayout(LayoutBox b, float contentW, float contentH, LayoutConstraint outer)
    {
        var cs = b.Style;
        float colGap = GapPx(cs.ColumnGap, contentW), rowGap = GapPx(cs.RowGap, contentH);
        var colTracks = ExpandTracks(cs.GridTemplateColumns, contentW, colGap);
        var rowTracks = ExpandTracks(cs.GridTemplateRows, contentH, rowGap);
        var items = PlaceGridItems(b, colTracks.Count, rowTracks.Count, out int cols, out int rows);
        // implicit tracks
        for (int i = colTracks.Count; i < cols; i++)
            colTracks.Add(cs.GridAutoColumns[(i - colTracks.Count) % Math.Max(1, cs.GridAutoColumns.Count)]);
        for (int i = rowTracks.Count; i < rows; i++)
            rowTracks.Add(cs.GridAutoRows[(i - rowTracks.Count + cs.GridAutoRows.Count * 64) % Math.Max(1, cs.GridAutoRows.Count)]);
        foreach (var gi in items)
        {
            gi.Box.GridRow = gi.Row;
            gi.Box.GridCol = gi.Col;
            gi.Box.GridRowSpan = gi.RowSpan;
            gi.Box.GridColSpan = gi.ColSpan;
            ResolveEdges(gi.Box, contentW);
        }
        // columns
        var colW = SizeTracks(colTracks, contentW, colGap, items, columns: true, gi =>
        {
            var (mn, mx) = IntrinsicContribution(gi.Box);   // [dom-fixes] (compressible replaced boxes)
            float m = gi.Box.MarginLeft + gi.Box.MarginRight;
            return (mn + m, mx + m);
        }, cs.JustifyContent, stretchAuto: true, minimumOf: float.IsNaN(contentW) ? null : (gi, mn) => GridMinimum(gi.Box, mn, horizontal: true));
        float AreaW(GridItem gi)
        {
            float w = 0;
            for (int i = gi.Col; i < gi.Col + gi.ColSpan && i < colW.Length; i++)
                w += colW[i];
            return w + colGap * (gi.ColSpan - 1);
        }
        // item widths, then row heights from the laid-out items
        var widths = new Dictionary<GridItem, float>();
        foreach (var gi in items)
        {
            var ch = gi.Box;
            var ics = ch.Style;
            float area = AreaW(gi);
            var js = ics.JustifySelf is Align.Auto ? (cs.JustifyItems is Align.Legacy or Align.Normal ? Align.Stretch : cs.JustifyItems) : ics.JustifySelf;
            if (js == Align.Normal)
                js = Align.Stretch;
            float w;
            // [dom-fixes] form controls are not replaced for alignment (Chrome: an auto-width <input> / <select> / <textarea> /
            // checkbox stretches to its grid area like a block; images keep their natural size)
            bool sized = ch.Kind == BoxKind.Replaced && !(IsWidgetBox(ch) && ics.Width.IsAuto);
            float spec = sized ? ReplacedWidth(ch, new LayoutConstraint(area, area, float.NaN)) : SpecToBorder(ch, ics.Width, area, true);
            if (!float.IsNaN(spec))
                w = ClampSize(ch, spec, area, true);
            else if (js == Align.Stretch && !ics.MarginLeft.IsAuto && !ics.MarginRight.IsAuto)
                w = ClampSize(ch, MathF.Max(0, area - ch.MarginLeft - ch.MarginRight), area, true);
            else
            {
                var (mn, mx) = Intrinsic(ch);
                w = ClampSize(ch, MathF.Min(MathF.Max(mn, area - ch.MarginLeft - ch.MarginRight), mx), area, true);
            }
            widths[gi] = w;
        }
        // [dom-layout] baseline alignment in the block axis (CSS Box Alignment §9): the items of a row that align by their
        // first baseline share it; the shim above each one counts in the row's size
        Align BlockAlign(LayoutBox ch)
        {
            var a = ch.Style.AlignSelf is Align.Auto ? (cs.AlignItems is Align.Normal ? Align.Stretch : cs.AlignItems) : ch.Style.AlignSelf;
            return a == Align.Normal ? Align.Stretch : a;
        }
        Dictionary<GridItem, float>? blAsc = null;
        Dictionary<int, float>? rowAsc = null;
        foreach (var gi in items)
        {
            var ch = gi.Box;
            if (BlockAlign(ch) != Align.Baseline || ch.Style.MarginTop.IsAuto || ch.Style.MarginBottom.IsAuto)
                continue;
            float area = AreaW(gi);
            LayoutBlockLevel(ch, new LayoutConstraint(area, area, float.NaN, widths[gi], SpecToBorder(ch, ch.Style.Height, float.NaN, false)), inFlowBlock: false);
            float asc = ch.MarginTop + (float.IsNaN(ch.FirstBaseline) ? ch.H : ch.FirstBaseline);
            (blAsc ??= new())[gi] = asc;
            rowAsc ??= new();
            rowAsc[gi.Row] = rowAsc.TryGetValue(gi.Row, out var ra) ? MathF.Max(ra, asc) : asc;
        }
        var heights = new Dictionary<GridItem, float>();
        (float, float) RowContribution(GridItem gi)
        {
            var ch = gi.Box;
            float area = AreaW(gi);
            float hs = SpecToBorder(ch, ch.Style.Height, float.NaN, false);
            var (_, mh, _, _) = MeasureBlockLevel(ch, new LayoutConstraint(area, area, float.NaN, widths[gi], hs), inFlowBlock: false);
            float h = mh + ch.MarginTop + ch.MarginBottom;
            if (blAsc != null && blAsc.TryGetValue(gi, out var a0))
                h += rowAsc![gi.Row] - a0;
            heights[gi] = mh;
            return (h, h);
        }
        var rowH = SizeTracks(rowTracks, contentH, rowGap, items, columns: false, RowContribution, cs.AlignContent, stretchAuto: !float.IsNaN(contentH), minimumOf: float.IsNaN(contentH) ? null : (gi, h) => GridMinimum(gi.Box, h, horizontal: false));
        float gridW = colW.Sum() + colGap * Math.Max(0, colW.Length - 1);
        float gridH = rowH.Sum() + rowGap * Math.Max(0, rowH.Length - 1);
        float fillH = contentH;   // the height the rows are spread over
        if (DOM.newerBrowserRules && float.IsNaN(contentH))
        {
            // [underhock] an automatic height that min-height makes larger: its rows fill it (CSS Grid §11.5, §12.8)
            float least = SpecToBorder(b, cs.MinHeight, outer.CbH, false) - VertEdges(b);
            if (least > gridH + 0.01f)
            {
                rowH = SizeTracks(rowTracks, least, rowGap, items, columns: false, RowContribution, cs.AlignContent, stretchAuto: true);
                gridH = rowH.Sum() + rowGap * Math.Max(0, rowH.Length - 1);
                fillH = least;
            }
        }
        // content alignment
        float ox = Distribute(cs.JustifyContent, contentW - gridW, colW.Length, out float extraColGap);
        float oy = float.IsNaN(fillH) ? 0 : Distribute(cs.AlignContent, fillH - gridH, rowH.Length, out float extraRowGap0);
        float extraRowGap = float.IsNaN(fillH) ? 0 : (cs.AlignContent is Align.SpaceBetween or Align.SpaceAround or Align.SpaceEvenly ? ExtraGap(cs.AlignContent, fillH - gridH, rowH.Length) : 0);
        var colX = new float[colW.Length + 1];
        var rowY = new float[rowH.Length + 1];
        {
            float x = ox;
            for (int i = 0; i < colW.Length; i++)
            {
                colX[i] = x;
                x += colW[i] + colGap + extraColGap;
            }
            colX[^1] = x;
        }
        {
            float y = oy;
            for (int i = 0; i < rowH.Length; i++)
            {
                rowY[i] = y;
                y += rowH[i] + rowGap + extraRowGap;
            }
            rowY[^1] = y;
        }
        float firstBaseline = float.NaN;
        foreach (var gi in items)
        {
            var ch = gi.Box;
            var ics = ch.Style;
            float areaX = colX[Math.Min(gi.Col, colW.Length - 1)], areaY = rowY[Math.Min(gi.Row, rowH.Length - 1)];
            float areaW = AreaW(gi);
            float areaH = 0;
            for (int i = gi.Row; i < gi.Row + gi.RowSpan && i < rowH.Length; i++)
                areaH += rowH[i];
            areaH += rowGap * (gi.RowSpan - 1);
            var als = ics.AlignSelf is Align.Auto ? (cs.AlignItems is Align.Normal ? Align.Stretch : cs.AlignItems) : ics.AlignSelf;
            if (als == Align.Normal)
                als = Align.Stretch;
            var js = ics.JustifySelf is Align.Auto ? (cs.JustifyItems is Align.Legacy or Align.Normal ? Align.Stretch : cs.JustifyItems) : ics.JustifySelf;
            if (js == Align.Normal)
                js = Align.Stretch;
            float w = widths[gi];
            float h = float.NaN;
            bool widget = IsWidgetBox(ch);
            float hs = ch.Kind == BoxKind.Replaced && !widget ? float.NaN : SpecToBorder(ch, ics.Height, areaH, false);
            if (!float.IsNaN(hs))
                h = ClampSize(ch, hs, areaH, false);
            else if (als == Align.Stretch && !ics.MarginTop.IsAuto && !ics.MarginBottom.IsAuto && (ch.Kind != BoxKind.Replaced || widget))
                h = ClampSize(ch, MathF.Max(0, areaH - ch.MarginTop - ch.MarginBottom), areaH, false);
            LayoutBlockLevel(ch, new LayoutConstraint(areaW, areaW, areaH, w, h), inFlowBlock: false);
            float freeX = areaW - ch.W - ch.MarginLeft - ch.MarginRight, freeY = areaH - ch.H - ch.MarginTop - ch.MarginBottom;
            float dx = ics.MarginLeft.IsAuto && ics.MarginRight.IsAuto ? freeX / 2 : ics.MarginLeft.IsAuto ? freeX : ics.MarginRight.IsAuto ? 0
                : js switch
                {
                    Align.Center => freeX / 2,
                    Align.End or Align.FlexEnd or Align.SelfEnd or Align.Right => freeX,
                    _ => 0
                };
            float dy = ics.MarginTop.IsAuto && ics.MarginBottom.IsAuto ? freeY / 2 : ics.MarginTop.IsAuto ? freeY : ics.MarginBottom.IsAuto ? 0
                : als switch
                {
                    Align.Center => freeY / 2,
                    Align.End or Align.FlexEnd or Align.SelfEnd => freeY,
                    Align.Baseline when blAsc != null && blAsc.ContainsKey(gi) => rowAsc![gi.Row] - ch.MarginTop - (float.IsNaN(ch.FirstBaseline) ? ch.H : ch.FirstBaseline),
                    _ => 0,
                };
            ch.X = LUFloor(b.ContentX + areaX + ch.MarginLeft + dx);
            ch.Y = LUFloor(b.ContentY + areaY + ch.MarginTop + dy);
            ApplyRelativeInFlow(ch, contentW, contentH);
            if (float.IsNaN(firstBaseline) && gi.Row == 0 && !float.IsNaN(ch.FirstBaseline))
                firstBaseline = ch.Y + ch.FirstBaseline;
        }
        b.FirstBaseline = b.LastBaseline = firstBaseline;
        b.GridColumnSizes = colW;
        b.GridRowSizes = rowH;
        float usedH = float.IsNaN(fillH) ? gridH : fillH;
        // [casino] CSS Grid §9.2: an out-of-flow child with auto insets sits at its static position, placed as if it were the
        // sole grid item in an area that is the content box, aligned there by justify-self / align-self (auto → the
        // container's justify-items / align-items) — `place-items: center` on a positioned grid centres an absolute child
        // the way Chrome does (LayoutAbsolute applies the shift once the child's size is known, as for flex: StaticFlexShift)
        foreach (var ch in b.Children)
            if (ch.OutOfFlow)
            {
                ch.StaticFlex = true;
                ch.StaticRow = true;
                ch.StaticMainEnd = false;
                ch.StaticAreaW = contentW;
                ch.StaticAreaH = usedH;
                var ics = ch.Style;
                ch.StaticJustify = ics.JustifySelf is Align.Auto ? (cs.JustifyItems is Align.Legacy or Align.Normal ? Align.Start : cs.JustifyItems) : ics.JustifySelf;
                ch.StaticAlign = ics.AlignSelf is Align.Auto ? cs.AlignItems : ics.AlignSelf;
            }
        return usedH;
    }

    /// <summary>[qa-final] A grid item's minimum contribution in one axis (CSS Grid §12.3 "minimum contribution" + §6.6
    /// "automatic minimum size"): with a preferred size that behaves as auto (auto or a percentage), the outer size its used
    /// minimum size gives — `min-width: 0` → its padding + border + margins; `min-width: auto` → the content-based minimum (its
    /// min-content contribution) unless it is a scroll container (then zero). A definite preferred size: the min-content
    /// contribution. <paramref name="minContent"/> is the item's min-content contribution (margins included).</summary>
    private static float GridMinimum(LayoutBox ch, float minContent, bool horizontal)
    {
        var cs = ch.Style;
        var pref = horizontal ? cs.Width : cs.Height;
        if (!(pref.IsAuto || pref.HasPercent))
            return minContent;
        var mn = horizontal ? cs.MinWidth : cs.MinHeight;
        if (mn.IsAuto && !cs.IsScrollContainer)
            return minContent;
        float margins = horizontal ? ch.MarginLeft + ch.MarginRight : ch.MarginTop + ch.MarginBottom;
        float v = mn.IsAuto ? float.NaN : SpecToBorder(ch, mn, float.NaN, horizontal);   // a percentage of the unknown area: 0
        if (float.IsNaN(v))
            v = horizontal ? HorizEdges(ch) : VertEdges(ch);
        return v + margins;
    }

    private static float Distribute(Align a, float free, int n, out float extraGap)
    {
        extraGap = 0;
        if (n == 0)
            return 0;
        switch (a)
        {
            case Align.Center:
                return free / 2;
            case Align.End:
            case Align.FlexEnd:
            case Align.Right:
                return free;
            case Align.SpaceBetween:
                if (free > 0 && n > 1)
                    extraGap = free / (n - 1);
                return 0;
            case Align.SpaceAround:
                if (free > 0)
                {
                    extraGap = free / n;
                    return free / n / 2;
                }
                return free / 2;
            case Align.SpaceEvenly:
                if (free > 0)
                {
                    extraGap = free / (n + 1);
                    return free / (n + 1);
                }
                return free / 2;
        }
        return 0;
    }

    private static float ExtraGap(Align a, float free, int n)
    {
        Distribute(a, free, n, out float g);
        return g;
    }

    /// <summary>[underhock] What an item asks of its column when the grid itself is as narrow as it can be (Chrome): nothing of a
    /// column with a fixed smallest width (<c>minmax(0, 1fr)</c>); of an <c>auto</c> or <c>fr</c> column its own smallest width,
    /// which is not its content's when it scrolls or has a <c>min-width</c>.</summary>
    private static float SmallestInTrack(LayoutBox item, TrackSize track, float minContent)
    {
        var least = track.Kind == TrackKind.MinMax ? track.Min! : track;
        if (least.Kind == TrackKind.Fixed)
            return 0;
        var style = item.Style;
        if (least.Kind is not (TrackKind.Auto or TrackKind.Fr) || !(style.Width.IsAuto || style.Width.HasPercent)
            || (style.MinWidth.IsAuto && !style.IsScrollContainer))
            return minContent;
        float edges = style.BorderLeftWidth + style.BorderRightWidth + MarginPx(style.PaddingLeft) + MarginPx(style.PaddingRight);
        float width = edges;
        if (style.MinWidth.IsPx)
            width = style.BoxSizing == BoxSizing.BorderBox ? MathF.Max(edges, style.MinWidth.Px) : style.MinWidth.Px + edges;
        return width + MarginPx(style.MarginLeft) + MarginPx(style.MarginRight);
    }

    private static (float min, float max) GridIntrinsic(LayoutBox b)
    {
        var cs = b.Style;
        float colGap = cs.ColumnGap.IsPx ? cs.ColumnGap.Px : 0;
        var colTracks = ExpandTracks(cs.GridTemplateColumns, float.NaN, colGap);
        var items = PlaceGridItems(b, colTracks.Count, (cs.GridTemplateRows?.Before.Count ?? 0), out int cols, out _);
        for (int i = colTracks.Count; i < cols; i++)
            colTracks.Add(cs.GridAutoColumns[0]);
        var mx = SizeTracks(colTracks, float.NaN, colGap, items, true, gi => { var (a, c) = IntrinsicContribution(gi.Box); float m = MarginPx(gi.Box.Style.MarginLeft) + MarginPx(gi.Box.Style.MarginRight); return (a + m, c + m); }, Align.Start, false);
        float max = mx.Sum() + colGap * Math.Max(0, mx.Length - 1);
        (float, float) Smallest(GridItem gi)
        {
            var (a, _) = IntrinsicContribution(gi.Box);
            float smallest = a + MarginPx(gi.Box.Style.MarginLeft) + MarginPx(gi.Box.Style.MarginRight);
            if (DOM.newerBrowserRules && gi.ColSpan == 1 && gi.Col >= 0 && gi.Col < colTracks.Count)
                smallest = SmallestInTrack(gi.Box, colTracks[gi.Col], smallest);
            return (smallest, smallest);
        }
        var mn = SizeTracks(colTracks, float.NaN, colGap, items, true, Smallest, Align.Start, false);
        float min = mn.Sum() + colGap * Math.Max(0, mn.Length - 1);
        return (MathF.Min(min, max), max);
    }
}
