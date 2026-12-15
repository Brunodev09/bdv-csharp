using BdvEngine.Dom.Css;

namespace BdvEngine.Dom.Layout;

/// <summary>[dom-layout] The grid of a table box and its layout results.</summary>
internal sealed class TableData
{
    public readonly List<LayoutBox> Captions = new();
    public readonly List<LayoutBox> Sections = new();       // display order: the first header group, bodies, the first footer group
    public readonly List<(int first, int count)> SectionRows = new();
    public readonly List<LayoutBox> Rows = new();           // every row, display order
    public readonly List<LayoutBox> Cells = new();          // every cell, row-major
    public readonly List<(LayoutBox col, LayoutBox? group)> Cols = new();   // one entry per grid column a <col> covers
    public readonly List<(LayoutBox group, int start, int span)> Groups = new();
    public int NCols;
    public bool Collapse;
    public float HS, VS;                                    // used border spacing
    public float[] ColX = Array.Empty<float>(), ColW = Array.Empty<float>();   // relative to the sections' x
    public float[] RowY = Array.Empty<float>(), RowH = Array.Empty<float>(), RowBase = Array.Empty<float>();   // relative to the section
    public float GridX, GridY, GridW, GridH;                // the grid's border box in the table box (captions are outside it)
    public float SecX;                                      // x of the sections in the table box
    // collapsed borders: H[(nrows + 1) * ncols], V[nrows * (ncols + 1)]
    public TableBorders.Seg[]? H, V;

    public void Clear()
    {
        Captions.Clear();
        Sections.Clear();
        SectionRows.Clear();
        Rows.Clear();
        Cells.Clear();
        Cols.Clear();
        Groups.Clear();
        NCols = 0;
        H = V = null;
    }
}

/// <summary>
/// [dom-layout] CSS tables as Blink's LayoutNG lays them out (table_layout_algorithm.cc / table_layout_utils.cc): the HTML
/// table model's slot allocation (colspan / rowspan, rowspan 0), column constraints from cells and &lt;col&gt;s (fixed /
/// percent / auto, spanning cells distributed by min / max), the table's inline size (fit-content, at least the grid's
/// min-content), the width distributed to the columns by Blink's guesses (min → percent → fixed → auto → max) or by fixed
/// layout, rows sized by their cells (baseline alignment, specified heights, rowspans), the table's extra height, cells
/// stretched to their rows with vertical-align applied to their content, captions above / below the grid, and the separated
/// (border-spacing) or collapsed (Layout/TableBorders.cs) border models.
/// </summary>
internal static partial class LayoutEngine
{
    // ── LayoutUnit arithmetic (Blink's 1/64 fixed point) ──
    private static int Raw(float v) => (int)(v * 64f);                       // LayoutUnit(float): truncation
    private static float FromRaw(long r) => r / 64f;
    private static float LUTrunc(float v) => FromRaw(Raw(v));
    private static float MulDiv(float a, float m, float d)
    {
        long ra = Raw(a), rm = Raw(m), rd = Raw(d);
        return rd == 0 ? 0 : FromRaw(ra * rm / rd);
    }
    private static float DivInt(float a, int n) => n == 0 ? 0 : FromRaw(Raw(a) / n);

    private struct TCol
    {
        public float Min, Max;          // NaN = no constraint yet
        public float Pct;               // NaN = none
        public float PctBP;             // border + padding added for percentages (fixed layout, content-box cells)
        public bool Constrained, Collapsed, Mergeable;
        public bool HasMinMax => !float.IsNaN(Min);
        public float ResolvePct(float target) => MathF.Max(float.IsNaN(Min) ? 0 : Min, LUTrunc(Pct * (target + PctBP) / 100f) - PctBP);
    }

    private struct CellC
    {
        public float Min, Max, Pct, PctBP; public bool Constrained;
    }

    /// <summary>colspan / rowspan of a cell box (HTML: td / th attributes; 0 rowspan = to the end of the row group).</summary>
    private static (int colspan, int rowspan) Spans(LayoutBox cell)
    {
        if (cell.Element is not HTMLElement { _local: "td" or "th" } e)
            return (1, 1);
        int cs = ParseSpan(e.getAttribute("colspan"), 1, 1000, 1);
        int rs = ParseSpan(e.getAttribute("rowspan"), 0, 65534, 1);
        return (cs, rs);
    }

    private static int ParseSpan(string? v, int min, int max, int def)
    {
        if (v == null)
            return def;
        v = v.Trim();
        int i = 0;
        while (i < v.Length && char.IsDigit(v[i]))
            i++;
        if (i == 0 || !int.TryParse(v[..i], out var n))
            return def;
        if (n < min)
            return min == 0 ? 0 : def;
        return Math.Min(n, max);
    }

    private static int ColSpanAttr(LayoutBox col)
    {
        if (col.Element is not HTMLElement { _local: "col" or "colgroup" } e)
            return 1;
        return Math.Max(1, ParseSpan(e.getAttribute("span"), 1, 1000, 1));
    }

    /// <summary>The table's grid from its box tree (rebuilt on every table layout: cheap next to the cells' layout).</summary>
    private static TableData BuildGrid(LayoutBox t)
    {
        var g = t.Table ??= new TableData();
        g.Clear();
        LayoutBox? head = null, foot = null;
        var bodies = new List<LayoutBox>();
        int colCount = 0;
        foreach (var c in t.Children)
        {
            switch (c.Role)
            {
                case TableRole.Caption:
                    if (!c.OutOfFlow)
                        g.Captions.Add(c);
                    break;
                case TableRole.ColumnGroup:
                    {
                        int start = colCount;
                        bool anyCol = false;
                        foreach (var col in c.Children)
                            if (col.Role == TableRole.Column)
                            {
                                anyCol = true;
                                int sp = ColSpanAttr(col);
                                for (int k = 0; k < sp; k++)
                                    g.Cols.Add((col, c));
                                colCount += sp;
                            }
                        if (!anyCol)
                        {
                            int sp = ColSpanAttr(c);
                            for (int k = 0; k < sp; k++)
                                g.Cols.Add((c, null));
                            colCount += sp;
                            g.Groups.Add((c, start, sp));
                        }
                        else
                            g.Groups.Add((c, start, colCount - start));
                        break;
                    }
                case TableRole.Column:
                    {
                        int sp = ColSpanAttr(c);
                        for (int k = 0; k < sp; k++)
                            g.Cols.Add((c, null));
                        colCount += sp;
                        break;
                    }
                case TableRole.HeaderGroup:
                    if (head == null)
                        head = c;
                    else
                        bodies.Add(c);
                    break;
                case TableRole.FooterGroup:
                    if (foot == null)
                        foot = c;
                    else
                        bodies.Add(c);
                    break;
                case TableRole.RowGroup:
                    bodies.Add(c);
                    break;
            }
        }
        if (head != null)
            g.Sections.Add(head);
        g.Sections.AddRange(bodies);
        if (foot != null)
            g.Sections.Add(foot);
        int ncols = 0;
        var occ = new List<List<int>>();   // per row of the section: occupied-until column marks
        foreach (var sec in g.Sections)
        {
            int first = g.Rows.Count;
            occ.Clear();
            int secRows = 0;
            foreach (var r0 in sec.Children)
            if (r0.Role == TableRole.Row)
                secRows++;
            foreach (var row in sec.Children)
            {
                if (row.Role != TableRole.Row)
                    continue;
                int ri = g.Rows.Count - first;
                g.Rows.Add(row);
                while (occ.Count <= ri)
                    occ.Add(new List<int>());
                int col = 0;
                foreach (var cell in row.Children)
                {
                    if (cell.Role != TableRole.Cell)
                        continue;
                    while (Occupied(occ, ri, col))
                        col++;
                    var (cspan, rspan) = Spans(cell);
                    cell.CellRow = first + ri;
                    cell.CellCol = col;
                    cell.CellColSpan = cspan;
                    cell.CellRowSpan = rspan == 0 ? int.MaxValue : rspan;
                    int rows = rspan == 0 ? Math.Max(1, secRows - ri) : rspan;   // rowspan="0": to the end of the row group
                    for (int r = ri; r < ri + rows; r++)
                    {
                        while (occ.Count <= r)
                            occ.Add(new List<int>());
                        for (int k = col; k < col + cspan; k++)
                            occ[r].Add(k);
                    }
                    g.Cells.Add(cell);
                    col += cspan;
                    ncols = Math.Max(ncols, col);
                }
            }
            int count = g.Rows.Count - first;
            g.SectionRows.Add((first, count));
            // rowspans end with their row group
            foreach (var cell in g.Cells)
                if (cell.CellRow >= first && cell.CellRow < first + count)
                    cell.CellRowSpan = Math.Max(1, Math.Min(cell.CellRowSpan, first + count - cell.CellRow));
        }
        g.NCols = Math.Max(ncols, colCount);
        return g;
    }

    private static bool Occupied(List<List<int>> occ, int r, int c) => r < occ.Count && occ[r].Contains(c);

    private static bool IsFixedLayout(LayoutBox t) => t.Style.TableLayoutFixed && !t.Style.Width.IsAuto;

    // ── column constraints ───────────────────────────────────────────────────────

    /// <summary>Blink's InlineSizesFromStyle: px width / min-width / max-width as border-box sizes, the percentage.</summary>
    private static void InlineSizesFromStyle(ComputedStyle cs, float borderPadding, out float inl, out float minI, out float maxI, out float pct)
    {
        inl = minI = maxI = pct = float.NaN;
        bool content = cs.BoxSizing == BoxSizing.ContentBox;
        float Fix(float v) => content ? v + borderPadding : MathF.Max(v, borderPadding);
        if (cs.Width.IsPx)
            inl = Fix(cs.Width.Px);
        if (cs.MinWidth.IsPx)
            minI = Fix(cs.MinWidth.Px);
        if (cs.MaxWidth.IsPx)
            maxI = Fix(cs.MaxWidth.Px);
        if (cs.Width.Unit == LU.Pct)
            pct = cs.Width.Pct;
        if (!float.IsNaN(pct) && cs.MaxWidth.Unit == LU.Pct)
            pct = MathF.Min(pct, cs.MaxWidth.Pct);
        if (!float.IsNaN(minI) && !float.IsNaN(maxI) && maxI < minI)
            maxI = minI;
    }

    /// <summary>The border + padding (inline) of a cell: collapsed or style borders, px padding (percentages are 0 here).</summary>
    private static float CellInlineBP(LayoutBox cell)
    {
        var cs = cell.Style;
        float bl = cell.CollapsedBorders ? cell.CBL : cs.BorderLeftWidth, br = cell.CollapsedBorders ? cell.CBR : cs.BorderRightWidth;
        return bl + br + (cs.PaddingLeft.IsPx ? cs.PaddingLeft.Px : 0) + (cs.PaddingRight.IsPx ? cs.PaddingRight.Px : 0);
    }

    /// <summary>The min / max-content inline sizes of a cell's content (border-box with its padding + border).</summary>
    private static (float min, float max) CellMinMax(LayoutBox cell)
    {
        float bp = CellInlineBP(cell);
        var (mn, mx) = ContentIntrinsicCached(cell);
        return (LUCeil(mn + bp), LUCeil(mx + bp));
    }

    /// <summary>Content-only intrinsic sizes, cached on the box (MinContent / MaxContent hold them for cells: their own
    /// width never enters a cell's intrinsic sizes, the table applies it).</summary>
    private static (float min, float max) ContentIntrinsicCached(LayoutBox b)
    {
        if (!b.IntrinsicDirty)
            return (b.MinContent, b.MaxContent);
        b.ContentMinValid = false;
        var (mn, mx) = ContentIntrinsic(b);
        b.MinContent = mn;
        b.MaxContent = MathF.Max(mn, mx);
        b.IntrinsicDirty = false;
        return (b.MinContent, b.MaxContent);
    }

    private static CellC CellConstraint(LayoutBox cell, bool fixedLayout)
    {
        var cs = cell.Style;
        float bp = CellInlineBP(cell);
        InlineSizesFromStyle(cs, bp, out var inl, out var minI, out var maxI, out var pct);
        float rmin = 0;
        (float min, float max)? mm = null;
        (float min, float max) MM() => mm ??= CellMinMax(cell);
        if (!fixedLayout)
            rmin = MathF.Max(MM().min, float.IsNaN(minI) ? 0 : minI);
        float contentMax = !float.IsNaN(inl) ? inl : MM().max;
        if (!float.IsNaN(maxI))
        {
            contentMax = MathF.Min(contentMax, maxI);
            rmin = MathF.Min(rmin, maxI);
        }
        float rmax = MathF.Max(rmin, contentMax);
        float pbp = fixedLayout && !float.IsNaN(pct) && cs.BoxSizing == BoxSizing.ContentBox ? bp : 0;
        return new CellC { Min = rmin, Max = rmax, Pct = pct, PctBP = pbp, Constrained = !float.IsNaN(inl) };
    }

    private static TCol ColumnFromStyle(ComputedStyle cs, bool fixedTable)
    {
        InlineSizesFromStyle(cs, 0, out var inl, out var minI, out _, out var pct);
        if (!float.IsNaN(minI) && !float.IsNaN(inl))
            inl = MathF.Max(inl, minI);
        if (!float.IsNaN(pct) && pct == 0)
            pct = float.NaN;
        bool constrained = !float.IsNaN(inl);
        return new TCol
        {
            Min = float.IsNaN(minI) ? 0 : minI,
            Max = inl,
            Pct = pct,
            Constrained = constrained,
            Collapsed = false,   // (visibility: collapse columns are not supported: the style engine maps collapse to hidden)
            Mergeable = !fixedTable && (float.IsNaN(inl) || inl == 0) && float.IsNaN(pct),
        };
    }

    private static void Encompass(ref TCol col, in CellC cell, bool fixedTable)
    {
        if (col.Constrained && fixedTable)
            return;
        if (!fixedTable)
            col.Mergeable = false;
        if (col.HasMinMax && !float.IsNaN(col.Max))
        {
            if (col.Min < cell.Min)
                col.Min = cell.Min;
            if (col.Constrained)
            {
                if (cell.Constrained)
                    col.Max = MathF.Max(col.Max, cell.Max);
            }
            else
                col.Max = cell.Constrained ? cell.Max : MathF.Max(col.Max, cell.Max);
        }
        else
        {
            col.Min = col.HasMinMax ? MathF.Max(col.Min, cell.Min) : cell.Min;
            col.Max = cell.Max;
        }
        if (!float.IsNaN(cell.Pct) && (float.IsNaN(col.Pct) || col.Pct < cell.Pct))
        {
            col.Pct = cell.Pct;
            col.PctBP = cell.PctBP;
        }
        col.Constrained |= cell.Constrained;
        col.Max = MathF.Max(col.Min, col.Max);
    }

    /// <summary>Column constraints: &lt;col&gt;s, then single-column cells, then spanning cells (by span, then start).</summary>
    private static TCol[] ColumnConstraints(LayoutBox t, TableData g, bool fixedLayout)
    {
        int n = g.NCols;
        var cols = new TCol[n];
        for (int i = 0; i < n; i++)
            cols[i] = new TCol { Min = float.NaN, Max = float.NaN, Pct = float.NaN, Mergeable = !fixedLayout };
        for (int i = 0; i < g.Cols.Count && i < n; i++)
        {
            var (col, group) = g.Cols[i];
            var c = ColumnFromStyle(col.Style, fixedLayout);
            // a column without its own width takes its group's
            if (!c.Constrained && float.IsNaN(c.Pct) && group != null)
                c = ColumnFromStyle(group.Style, fixedLayout);
            if (c.Constrained || !float.IsNaN(c.Pct))
            {
                cols[i] = c;
                if (float.IsNaN(cols[i].Max))
                    cols[i].Max = cols[i].Min;
            }
            else
                cols[i].Mergeable = c.Mergeable && cols[i].Mergeable;
        }
        // fixed layout: only the first row's cells
        int firstRow = g.Rows.Count > 0 ? 0 : -1;
        var spanning = new List<(LayoutBox cell, CellC c)>();
        foreach (var cell in g.Cells)
        {
            if (fixedLayout && cell.CellRow != firstRow)
                continue;
            var cc = CellConstraint(cell, fixedLayout);
            if (cell.CellColSpan == 1 || fixedLayout && cell.CellColSpan == 1)
            {
                if (cell.CellCol < n)
                    Encompass(ref cols[cell.CellCol], cc, fixedLayout);
            }
            else
                spanning.Add((cell, cc));
        }
        if (fixedLayout)
        {
            // fixed layout: a spanning first-row cell's width is split evenly over the columns that have none
            foreach (var (cell, cc) in spanning)
            {
                int s = cell.CellCol, e = Math.Min(n, s + cell.CellColSpan);
                int free = 0;
                for (int i = s; i < e; i++)
                if (!cols[i].Constrained && float.IsNaN(cols[i].Pct))
                    free++;
                if (free == 0)
                    continue;
                float inner = (e - s - 1) * g.HS;
                for (int i = s; i < e; i++)
                    if (!cols[i].Constrained && float.IsNaN(cols[i].Pct))
                    {
                        if (cc.Constrained)
                        {
                            cols[i].Max = DivInt(MathF.Max(0, cc.Max - inner), free);
                            cols[i].Min = 0;
                            cols[i].Constrained = true;
                        }
                        else if (!float.IsNaN(cc.Pct))
                            cols[i].Pct = cc.Pct / free;
                    }
            }
        }
        else
        {
            spanning.Sort((a, b) => a.cell.CellColSpan != b.cell.CellColSpan ? a.cell.CellColSpan.CompareTo(b.cell.CellColSpan) : a.cell.CellCol.CompareTo(b.cell.CellCol));
            foreach (var (cell, cc) in spanning)
                DistributeColspan(cols, cell.CellCol, cell.CellColSpan, cc, g.HS);
        }
        for (int i = 0; i < n; i++)
        {
            if (float.IsNaN(cols[i].Min))
                cols[i].Min = 0;
            if (float.IsNaN(cols[i].Max))
                cols[i].Max = cols[i].Min;
        }
        return cols;
    }

    private static void DistributeColspan(TCol[] cols, int start, int span, in CellC cell, float hs)
    {
        int end = Math.Min(cols.Length, start + span);
        if (start >= end)
            return;
        int live = 0;
        for (int i = start; i < end; i++)
        {
            if (float.IsNaN(cols[i].Min))
                cols[i].Min = 0;
            if (float.IsNaN(cols[i].Max))
                cols[i].Max = 0;
            if (!cols[i].Collapsed)
                live++;
        }
        float inner = hs * Math.Max(0, live - 1);
        float cmin = MathF.Max(0, cell.Min - inner), cmax = MathF.Max(0, cell.Max - inner);
        if (!float.IsNaN(cell.Pct))
        {
            float colsPct = 0;
            int all = 0, pctCols = 0, nonPct = 0;
            float nonPctMax = 0;
            for (int i = start; i < end; i++)
            {
                if (cols[i].Collapsed)
                    continue;
                all++;
                if (!float.IsNaN(cols[i].Pct))
                {
                    pctCols++;
                    colsPct += cols[i].Pct;
                }
                else
                {
                    nonPct++;
                    nonPctMax += cols[i].Max;
                }
            }
            float surplus = cell.Pct - colsPct;
            if (surplus > 0 && all > pctCols)
                for (int i = start; i < end; i++)
                {
                    if (!float.IsNaN(cols[i].Pct) || cols[i].Collapsed)
                        continue;
                    cols[i].Pct = nonPctMax != 0 ? surplus * cols[i].Max / nonPctMax : surplus / nonPct;
                }
        }
        var mins = DistributeAuto(cmin, cols, start, end, true, isMin: true);
        var maxs = DistributeAuto(cmax, cols, start, end, cell.Constrained, isMin: false);
        for (int i = start; i < end; i++)
        {
            cols[i].Min = MathF.Max(cols[i].Min, mins[i - start]);
            cols[i].Max = MathF.Max(MathF.Max(cols[i].Min, cols[i].Max), maxs[i - start]);
            cols[i].Mergeable = false;
            if (cell.Constrained)
                cols[i].Constrained = true;
        }
    }

    /// <summary>Blink's DistributeInlineSizeToComputedInlineSizeAuto: the first guess (all min, percent columns at their
    /// percentage, fixed at their max, auto at their max, everything at max) that reaches the target, interpolated toward it;
    /// past the max guess the excess goes to auto columns, else fixed, else percent ones (in proportion), else evenly.</summary>
    private static float[] DistributeAuto(float target, TCol[] cols, int start, int end, bool treatConstrained, bool isMin = false)
    {
        int count = end - start;
        var r = new float[count];
        int pctN = 0, fixN = 0, autoN = 0, liveN = 0;
        float gMin = 0, gPct = 0, gFix = 0, gAuto = 0, gMax = 0;
        float incPct = 0, incFix = 0, incAuto = 0, totPct = 0, totAutoMax = 0, totFixMax = 0;
        for (int i = start; i < end; i++)
        {
            ref var c = ref cols[i];
            if (c.Collapsed)
                continue;
            liveN++;
            if (c.Mergeable)
                continue;
            if (!float.IsNaN(c.Pct))
            {
                pctN++;
                totPct += c.Pct;
                float p = c.ResolvePct(target);
                gMin += c.Min;
                gPct += p;
                gFix += p;
                gAuto += p;
                gMax += p;
                incPct += p - c.Min;
            }
            else if (c.Constrained)
            {
                fixN++;
                totFixMax += c.Max;
                gMin += c.Min;
                gPct += c.Min;
                gFix += c.Max;
                gAuto += c.Max;
                gMax += c.Max;
                incFix += c.Max - c.Min;
            }
            else
            {
                autoN++;
                totAutoMax += c.Max;
                gMin += c.Min;
                gPct += c.Min;
                gFix += c.Min;
                gAuto += c.Max;
                gMax += c.Max;
                incAuto += c.Max - c.Min;
            }
        }
        target = MathF.Max(target, gMin);
        int guess = 4;
        float[] gs = { gMin, gPct, gFix, gAuto, gMax };
        for (int k = 0; k < 5; k++)
        if (gs[k] >= target)
        {
            guess = k;
            break;
        }
        int last = -1;
        switch (guess)
        {
            case 0:
                for (int i = start; i < end; i++)
                if (!cols[i].Collapsed)
                    r[i - start] = cols[i].Min;
                break;
            case 1:
                {
                    float dist = target - gMin, rem = dist;
                    for (int i = start; i < end; i++)
                    {
                        ref var c = ref cols[i];
                        if (c.Collapsed)
                            continue;
                        if (!c.Mergeable && !float.IsNaN(c.Pct))
                        {
                            float inc = c.ResolvePct(target) - c.Min;
                            float d = incPct > 0 ? MulDiv(dist, inc, incPct) : DivInt(dist, pctN);
                            rem -= d;
                            r[i - start] = c.Min + d;
                            last = i - start;
                        }
                        else
                            r[i - start] = c.Min;
                    }
                    if (rem != 0 && last >= 0)
                        r[last] += rem;
                    break;
                }
            case 2:
                {
                    float dist = target - gPct, rem = dist;
                    for (int i = start; i < end; i++)
                    {
                        ref var c = ref cols[i];
                        if (c.Collapsed)
                            continue;
                        if (c.Mergeable)
                        {
                            r[i - start] = c.Min;
                            continue;
                        }
                        if (!float.IsNaN(c.Pct))
                            r[i - start] = c.ResolvePct(target);
                        else if (c.Constrained)
                        {
                            float inc = c.Max - c.Min;
                            float d = incFix > 0 ? MulDiv(dist, inc, incFix) : DivInt(dist, fixN);
                            rem -= d;
                            r[i - start] = c.Min + d;
                            last = i - start;
                        }
                        else
                            r[i - start] = c.Min;
                    }
                    if (rem != 0 && last >= 0)
                        r[last] += rem;
                    break;
                }
            case 3:
                {
                    float dist = target - gFix, rem = dist;
                    for (int i = start; i < end; i++)
                    {
                        ref var c = ref cols[i];
                        if (c.Collapsed)
                            continue;
                        if (c.Mergeable)
                        {
                            r[i - start] = c.Min;
                            continue;
                        }
                        if (!float.IsNaN(c.Pct))
                            r[i - start] = c.ResolvePct(target);
                        else if (c.Constrained)
                            r[i - start] = c.Max;
                        else
                        {
                            float inc = c.Max - c.Min;
                            float d = incAuto > 0 ? MulDiv(dist, inc, incAuto) : DivInt(dist, autoN);
                            rem -= d;
                            r[i - start] = c.Min + d;
                            last = i - start;
                        }
                    }
                    if (rem != 0 && last >= 0)
                        r[last] += rem;
                    break;
                }
            default:
                {
                    float excess = target - gMax;
                    for (int i = start; i < end; i++)
                    {
                        ref var c = ref cols[i];
                        if (c.Collapsed)
                            continue;
                        r[i - start] = c.Mergeable ? 0 : !float.IsNaN(c.Pct) ? c.ResolvePct(target) : c.Max;
                    }
                    if (excess <= 0)
                        break;
                    float rem = excess;
                    if (autoN > 0)
                    {
                        for (int i = start; i < end; i++)
                        {
                            ref var c = ref cols[i];
                            if (c.Collapsed || c.Mergeable || !float.IsNaN(c.Pct) || c.Constrained)
                                continue;
                            float d = totAutoMax > 0 ? MulDiv(excess, c.Max, totAutoMax) : DivInt(excess, autoN);
                            r[i - start] += d;
                            rem -= d;
                            last = i - start;
                        }
                    }
                    else if (fixN > 0 && treatConstrained)
                    {
                        for (int i = start; i < end; i++)
                        {
                            ref var c = ref cols[i];
                            if (c.Collapsed || c.Mergeable || !float.IsNaN(c.Pct) || !c.Constrained)
                                continue;
                            float d = totFixMax > 0 ? MulDiv(excess, c.Max, totFixMax) : DivInt(excess, fixN);
                            r[i - start] += d;
                            rem -= d;
                            last = i - start;
                        }
                    }
                    else if (pctN > 0)
                    {
                        for (int i = start; i < end; i++)
                        {
                            ref var c = ref cols[i];
                            if (c.Collapsed || c.Mergeable || float.IsNaN(c.Pct))
                                continue;
                            float d = totPct > 0 ? MulDiv(excess, c.Pct, totPct) : DivInt(excess, pctN);
                            r[i - start] += d;
                            rem -= d;
                            last = i - start;
                        }
                    }
                    else if (fixN > 0)
                    {
                        for (int i = start; i < end; i++)
                        {
                            ref var c = ref cols[i];
                            if (c.Collapsed || c.Mergeable || !float.IsNaN(c.Pct) || !c.Constrained)
                                continue;
                            float d = totFixMax > 0 ? MulDiv(excess, c.Max, totFixMax) : DivInt(excess, fixN);
                            r[i - start] += d;
                            rem -= d;
                            last = i - start;
                        }
                    }
                    else
                    {
                        int m = 0;
                        for (int i = start; i < end; i++)
                        if (!cols[i].Collapsed)
                            m++;
                        for (int i = start; i < end; i++)
                        {
                            if (cols[i].Collapsed)
                                continue;
                            float d = DivInt(excess, m);
                            r[i - start] += d;
                            rem -= d;
                            last = i - start;
                        }
                    }
                    if (rem != 0 && last >= 0)
                        r[last] += rem;
                    break;
                }
        }
        return r;
    }

    /// <summary>Fixed table layout: specified columns get their width, percentages their share, the rest is split evenly;
    /// what is left over goes to the auto columns, else to all columns in proportion.</summary>
    private static float[] DistributeFixed(float target, TCol[] cols)
    {
        int n = cols.Length;
        var r = new float[n];
        float used = 0;
        int autoN = 0;
        for (int i = 0; i < n; i++)
        {
            if (!float.IsNaN(cols[i].Pct))
            {
                r[i] = cols[i].ResolvePct(target);
                used += r[i];
            }
            else if (cols[i].Constrained)
            {
                r[i] = cols[i].Max;
                used += r[i];
            }
            else
                autoN++;
        }
        float free = target - used;
        if (autoN > 0)
        {
            float each = free > 0 ? DivInt(free, autoN) : 0, rem = MathF.Max(0, free);
            int last = -1;
            for (int i = 0; i < n; i++)
            if (float.IsNaN(cols[i].Pct) && !cols[i].Constrained)
            {
                r[i] = each;
                rem -= each;
                last = i;
            }
            if (rem > 0 && last >= 0)
                r[last] += rem;
        }
        else if (free > 0 && used > 0)
        {
            float rem = free;
            int last = -1;
            for (int i = 0; i < n; i++)
            {
                float d = MulDiv(free, r[i], used);
                r[i] += d;
                rem -= d;
                last = i;
            }
            if (rem != 0 && last >= 0)
                r[last] += rem;
        }
        else if (free > 0 && n > 0)
        {
            float rem = free;
            for (int i = 0; i < n; i++)
            {
                float d = DivInt(free, n);
                r[i] += d;
                rem -= d;
            }
            r[n - 1] += rem;
        }
        return r;
    }

    /// <summary>The grid's min / max inline sizes (border-box of the table: + border, padding, spacing).</summary>
    private static (float min, float max) GridMinMax(TCol[] cols, float undistributable, bool fixedLayout)
    {
        float min = 0, maxNonPct = 0, pctEstimate = 0, totalPct = 0, pctMax = 0;
        foreach (var c in cols)
        {
            if (c.Collapsed)
                continue;
            min += c.Min;
            if (!float.IsNaN(c.Pct) && c.Pct > 0)
            {
                totalPct += c.Pct;
                if (c.Max > 0)
                    pctEstimate = MathF.Max(pctEstimate, LUTrunc(100f / c.Pct * c.Max));
                pctMax += c.Max;
            }
            else
                maxNonPct += c.Max;
        }
        float max = maxNonPct + pctMax;
        if (totalPct > 0 && !fixedLayout)
        {
            float remaining = 100 - totalPct;
            float fromPct = remaining > 0.0001f ? LUTrunc(maxNonPct * 100f / remaining) : maxNonPct > 0 ? 1e6f : 0;
            max = MathF.Max(max, MathF.Max(fromPct, pctEstimate));
        }
        max = MathF.Max(min, max);
        return (min + undistributable, max + undistributable);
    }

    /// <summary>The table's min / max-content inline sizes (border box, captions included) — its intrinsic contribution.</summary>
    internal static (float min, float max) TableIntrinsic(LayoutBox t)
    {
        var g = BuildGrid(t);
        var cs = t.Style;
        g.Collapse = cs.BorderCollapse;
        PrepareTableBorders(t, g);
        bool fixedLayout = IsFixedLayout(t);
        var cols = ColumnConstraints(t, g, fixedLayout);
        float undist = TableUndistributable(t, g, cols);
        var (min, max) = GridMinMax(cols, undist, fixedLayout);
        if (fixedLayout)
            min = max = MathF.Max(undist, min);
        foreach (var cap in g.Captions)
        {
            var (cmn, _) = Intrinsic(cap);
            float m = MarginPx(cap.Style.MarginLeft) + MarginPx(cap.Style.MarginRight);
            min = MathF.Max(min, cmn + m);
            max = MathF.Max(max, cmn + m);
        }
        return (min, max);
    }

    private static float TableUndistributable(LayoutBox t, TableData g, TCol[] cols)
    {
        int live = 0;
        foreach (var c in cols)
        if (!c.Collapsed)
            live++;
        float bp = TableInlineBP(t, g);
        return bp + (live > 0 ? g.HS * (live + 1) : 0);
    }

    private static float TableInlineBP(LayoutBox t, TableData g)
    {
        var cs = t.Style;
        if (g.Collapse)
            return t.CBL + t.CBR;
        return cs.BorderLeftWidth + cs.BorderRightWidth + (cs.PaddingLeft.IsPx ? cs.PaddingLeft.Px : 0) + (cs.PaddingRight.IsPx ? cs.PaddingRight.Px : 0);
    }

    /// <summary>Border spacing + collapsed borders (and the cells' CollapsedBorders flags) for a table about to be measured.</summary>
    private static void PrepareTableBorders(LayoutBox t, TableData g)
    {
        var cs = t.Style;
        g.Collapse = cs.BorderCollapse;
        g.HS = g.Collapse ? 0 : LUFloor(cs.BorderSpacingH);
        g.VS = g.Collapse ? 0 : LUFloor(cs.BorderSpacingV);
        if (g.Collapse)
            TableBorders.Resolve(t, g);
        else
        {
            if (t.CollapsedBorders)
            {
                t.CollapsedBorders = false;
            }
            foreach (var cell in g.Cells)
            if (cell.CollapsedBorders)
            {
                cell.CollapsedBorders = false;
                cell.IntrinsicDirty = true;
                cell.NeedsLayout = true;
            }
        }
    }

    // ── the table box ────────────────────────────────────────────────────────────

    private static void LayoutTable(LayoutBox t, LayoutConstraint c, bool inFlowBlock)
    {
        var cs = t.Style;
        var g = BuildGrid(t);
        PrepareTableBorders(t, g);
        ResolveEdges(t, c.CbW);
        if (g.Collapse)
        {
            t.PadT = t.PadR = t.PadB = t.PadL = 0;
        }
        bool fixedLayout = IsFixedLayout(t);
        var cols = ColumnConstraints(t, g, fixedLayout);
        float undist = TableUndistributable(t, g, cols);
        var (gmin, gmax) = GridMinMax(cols, undist, fixedLayout);
        float capMin = 0;
        foreach (var cap in g.Captions)
        {
            var (cmn, _) = Intrinsic(cap);
            capMin = MathF.Max(capMin, cmn + MarginPx(cap.Style.MarginLeft) + MarginPx(cap.Style.MarginRight));
        }
        float tmin = MathF.Max(gmin, capMin), tmax = MathF.Max(gmax, capMin);

        // ── the table's inline size ──
        float avail = c.AvailW - t.MarginLeft - t.MarginRight;
        float W;
        if (!float.IsNaN(c.FixedW))
            W = c.FixedW;
        else
        {
            float spec = cs.Width.IsAuto || cs.Width.Unit is LU.MinContent or LU.MaxContent or LU.FitContent ? float.NaN : SpecToBorder(t, cs.Width, c.CbW, true);
            if (g.Collapse && !float.IsNaN(spec) && cs.BoxSizing == BoxSizing.ContentBox)
                spec = spec - HorizEdges(t) + t.CBL + t.CBR;
            if (cs.Width.Unit == LU.MinContent)
                W = tmin;
            else if (cs.Width.Unit == LU.MaxContent)
                W = tmax;
            else if (!float.IsNaN(spec))
                W = spec;
            else
                W = MathF.Min(MathF.Max(tmin, avail), tmax);
            float mx = SpecToBorder(t, cs.MaxWidth, c.CbW, true), mn = SpecToBorder(t, cs.MinWidth, c.CbW, true);
            if (!float.IsNaN(mx))
                W = MathF.Min(W, mx);
            if (!float.IsNaN(mn))
                W = MathF.Max(W, mn);
        }
        W = LUFloor(MathF.Max(W, tmin));
        t.W = W;
        // auto margins of an in-flow block table centre it
        if (inFlowBlock && !t.InlineLevel && cs.Float == Float.None && float.IsNaN(c.FixedW))
        {
            bool la = cs.MarginLeft.IsAuto, ra = cs.MarginRight.IsAuto;
            float free = c.AvailW - W - t.MarginLeft - t.MarginRight;
            if (la && ra)
            {
                t.MarginLeft = LUFloor(MathF.Max(0, free / 2));
                t.MarginRight = MathF.Max(0, free - t.MarginLeft);
            }
            else if (la)
                t.MarginLeft = MathF.Max(0, free);
            else if (ra)
                t.MarginRight = free;
        }

        // ── columns ──
        int n = g.NCols;
        float bpL = t.BorderL + t.PadL, bpR = t.BorderR + t.PadR;
        int live = 0;
        foreach (var cc in cols)
        if (!cc.Collapsed)
            live++;
        float assignable = MathF.Max(0, W - bpL - bpR - (live > 0 ? g.HS * (live + 1) : 0));
        float[] colW = n == 0 ? Array.Empty<float>() : fixedLayout ? DistributeFixed(assignable, cols) : DistributeAuto(assignable, cols, 0, n, true);
        g.ColW = colW;
        g.ColX = new float[n + 1];
        {
            float x = 0;
            for (int i = 0; i < n; i++)
            {
                g.ColX[i] = x;
                x += colW[i] + (cols[i].Collapsed ? 0 : g.HS);
            }
            g.ColX[n] = n > 0 ? x - g.HS : 0;
        }
        float secW = n > 0 ? g.ColX[n] : 0;

        // ── captions (top ones are stacked above the grid) ──
        float y = 0;
        var top = new List<LayoutBox>();
        var bottom = new List<LayoutBox>();
        foreach (var cap in g.Captions)
            (cap.Style.CaptionBottom ? bottom : top).Add(cap);
        foreach (var cap in top)
            y = PlaceCaption(cap, W, c.CbH, y);
        g.GridY = y;
        float gridTop = y;

        // ── rows ──
        float contentW = MathF.Max(0, W - bpL - bpR);
        int nr = g.Rows.Count;
        var rowH = new float[nr];
        var rowBase = new float[nr];   // baseline from the row top (NaN: none)
        var rowDesc = new float[nr];
        for (int r = 0; r < nr; r++)
        {
            rowBase[r] = float.NaN;
            var rs = g.Rows[r].Style;
            rowH[r] = rs.Height.IsPx ? LUFloor(rs.Height.Px) : 0;
        }
        float CellWidth(LayoutBox cell)
        {
            int s = Math.Min(cell.CellCol, n), e = Math.Min(n, cell.CellCol + cell.CellColSpan);
            if (e <= s)
                return 0;
            return g.ColX[e - 1] + colW[e - 1] - g.ColX[s];
        }
        var measured = new Dictionary<LayoutBox, (float h, float bl)>();
        foreach (var cell in g.Cells)
        {
            float cw = CellWidth(cell);
            var mc = new LayoutConstraint(cw, contentW, float.NaN, cw, float.NaN);
            var (_, mh, fb, _) = MeasureBlockLevel(cell, mc, inFlowBlock: false);
            // a cell without a first line box has its baseline at the bottom of its content box
            float bl = !float.IsNaN(fb) ? fb : mh - cell.PadB - cell.BorderB;
            measured[cell] = (mh, bl);
            if (cell.CellRowSpan != 1)
                continue;
            int r = cell.CellRow;
            rowH[r] = MathF.Max(rowH[r], mh);
            if (IsBaselineCell(cell))
            {
                rowBase[r] = float.IsNaN(rowBase[r]) ? bl : MathF.Max(rowBase[r], bl);
                rowDesc[r] = MathF.Max(rowDesc[r], mh - bl);
            }
        }
        for (int r = 0; r < nr; r++)
        if (!float.IsNaN(rowBase[r]))
            rowH[r] = MathF.Max(rowH[r], rowBase[r] + rowDesc[r]);
        // rowspanning cells: what the spanned rows lack goes to them in proportion to their heights (else the last one)
        foreach (var cell in g.Cells)
        {
            if (cell.CellRowSpan <= 1)
                continue;
            int r0 = cell.CellRow, r1 = Math.Min(nr, r0 + cell.CellRowSpan);
            float have = g.VS * (r1 - r0 - 1);
            for (int r = r0; r < r1; r++)
                have += rowH[r];
            float need = measured[cell].h - have;
            if (need <= 0)
                continue;
            float sum = 0;
            for (int r = r0; r < r1; r++)
                sum += rowH[r];
            if (sum > 0)
            {
                float rem = need;
                for (int r = r0; r < r1; r++)
                {
                    float d = r == r1 - 1 ? rem : MulDiv(need, rowH[r], sum);
                    rowH[r] += d;
                    rem -= d;
                }
            }
            else
                rowH[r1 - 1] += need;
        }

        // ── the grid's height, the table's specified height ──
        float gridInner = 0;
        var secTop = new float[g.Sections.Count];
        var secH = new float[g.Sections.Count];
        float GridContentH()
        {
            float h = 0;
            bool anyRow = false;
            for (int si = 0; si < g.Sections.Count; si++)
            {
                var (first, count) = g.SectionRows[si];
                float sh = 0;
                for (int r = first; r < first + count; r++)
                    sh += rowH[r] + (r > first ? g.VS : 0);
                secH[si] = sh;
                if (count > 0)
                {
                    h += (anyRow ? g.VS : 0) + sh;
                    anyRow = true;
                }
            }
            return anyRow ? h + 2 * g.VS : 0;
        }
        gridInner = GridContentH();
        float vbp = t.BorderT + t.PadT + t.BorderB + t.PadB;
        float specH = SpecToBorder(t, cs.Height, c.CbH, false);
        if (!float.IsNaN(c.FixedH))
            specH = c.FixedH - y;   // (a stretched flex / grid item: the grid takes what the captions leave)
        if (!float.IsNaN(specH) && specH - vbp > gridInner && nr > 0)
        {
            float extra = specH - vbp - gridInner;
            float sum = 0;
            for (int r = 0; r < nr; r++)
                sum += rowH[r];
            float rem = extra;
            for (int r = 0; r < nr; r++)
            {
                float d = r == nr - 1 ? rem : sum > 0 ? MulDiv(extra, rowH[r], sum) : DivInt(extra, nr);
                rowH[r] += d;
                rem -= d;
            }
            gridInner = GridContentH();
        }
        for (int r = 0; r < nr; r++)
            rowH[r] = LUFloor(rowH[r]);
        gridInner = GridContentH();

        // ── place sections, rows, cells ──
        g.SecX = bpL + g.HS;
        g.GridX = 0;
        g.RowY = new float[nr];
        g.RowH = rowH;
        g.RowBase = rowBase;
        float sy = gridTop + t.BorderT + t.PadT + g.VS;
        bool firstSec = true;
        float firstBaseline = float.NaN;
        for (int si = 0; si < g.Sections.Count; si++)
        {
            var sec = g.Sections[si];
            var (first, count) = g.SectionRows[si];
            if (count > 0 && !firstSec)
                sy += g.VS;
            sec.X = g.SecX;
            sec.Y = sy;
            sec.W = secW;
            sec.H = secH[si];
            ApplyRelativeInFlow(sec, contentW, float.NaN);
            sec.NeedsLayout = false;
            sec.ChildNeedsLayout = false;
            sec.TreeDirty = false;
            Paint.Painter.Invalidate(sec);
            float ry = 0;
            for (int r = first; r < first + count; r++)
            {
                var row = g.Rows[r];
                if (r > first)
                    ry += g.VS;
                g.RowY[r] = ry;
                row.X = 0;
                row.Y = ry;
                row.W = secW;
                row.H = rowH[r];
                ApplyRelativeInFlow(row, contentW, float.NaN);
                row.NeedsLayout = false;
                row.ChildNeedsLayout = false;
                Paint.Painter.Invalidate(row);
                ry += rowH[r];
            }
            if (count > 0)
            {
                sy += secH[si];
                firstSec = false;
            }
        }
        // cells: final layout at their row heights, content aligned by vertical-align
        foreach (var cell in g.Cells)
        {
            int r0 = cell.CellRow, r1 = Math.Min(nr, r0 + cell.CellRowSpan);
            float ch = 0;
            for (int r = r0; r < r1; r++)
                ch += rowH[r];
            ch += g.VS * (r1 - r0 - 1);
            ch = LUFloor(ch);
            float cw = CellWidth(cell);
            var fc = new LayoutConstraint(cw, contentW, float.NaN, cw, ch);
            int before = BoxesLaidOut;
            LayoutBlockLevel(cell, fc, inFlowBlock: false);
            if (BoxesLaidOut != before)
                cell.CellShift = 0;
            float shift = 0;
            float free = ch - VertEdges(cell) - cell.ContentBlockH;
            switch (CellAlign(cell))
            {
                case VAlign.Middle:
                    shift = MathF.Max(0, DivInt(free, 2));
                    break;
                case VAlign.Bottom:
                    shift = MathF.Max(0, free);
                    break;
                case VAlign.Top:
                    shift = 0;
                    break;
                default:
                    if (cell.CellRowSpan == 1 && !float.IsNaN(rowBase[r0]))
                        shift = MathF.Max(0, rowBase[r0] - measured[cell].bl);
                    break;
            }
            if (shift != cell.CellShift)
            {
                ShiftChildren(cell, shift - cell.CellShift);
                cell.CellShift = shift;
                Paint.Painter.Invalidate(cell);
            }
            // position in the row
            var row = cell.Parent!;
            cell.X = g.ColX[Math.Min(cell.CellCol, n)];   // (rows span the sections' width from x = 0)
            cell.Y = 0;
            ApplyRelativeInFlow(cell, contentW, float.NaN);
        }
        // the table's baseline: its first row's
        if (nr > 0)
        {
            var row0 = g.Rows[0];
            float bl0 = rowBase[0];
            if (float.IsNaN(bl0))
            {
                // no baseline-aligned cell (Chrome): the bottom of the cells' content boxes
                foreach (var cell in row0.Children)
                    if (cell.Role == TableRole.Cell)
                        bl0 = float.IsNaN(bl0) ? cell.H - cell.PadB - cell.BorderB : MathF.Max(bl0, cell.H - cell.PadB - cell.BorderB);
                if (float.IsNaN(bl0))
                    bl0 = rowH[0];
            }
            if (!float.IsNaN(bl0))
                firstBaseline = row0.Parent!.Y + row0.Y + bl0;
        }

        float gridH = nr > 0 || g.Sections.Count > 0 ? gridInner : 0;
        float gridBox = gridH + vbp;
        if (!float.IsNaN(specH))
            gridBox = MathF.Max(gridBox, specH);
        g.GridH = LUFloor(gridBox);
        g.GridW = W;
        y = gridTop + g.GridH;
        foreach (var cap in bottom)
            y = PlaceCaption(cap, W, c.CbH, y);
        t.H = LUFloor(y);
        t.FirstBaseline = t.LastBaseline = firstBaseline;
        t.ContentBlockH = gridInner;
        // columns and column groups: boxes over their columns, from the first row group's top to the last one's bottom
        {
            float colTop = float.NaN, bottomY = 0;
            foreach (var sec in g.Sections)
            {
                if (float.IsNaN(colTop))
                    colTop = sec.Y;
                bottomY = MathF.Max(bottomY, sec.Y + sec.H);
            }
            if (float.IsNaN(colTop))
                colTop = gridTop + t.BorderT + t.PadT;
            float colH = MathF.Max(0, bottomY - colTop);
            void Place(LayoutBox box, int start, int span, float ox, float oy)
            {
                int s0 = Math.Min(start, n), e0 = Math.Min(n, start + span);
                box.X = (e0 > s0 ? g.SecX + g.ColX[s0] : g.SecX) - ox;
                box.Y = colTop - oy;
                box.W = e0 > s0 ? g.ColX[e0 - 1] + colW[e0 - 1] - g.ColX[s0] : 0;
                box.H = colH;
                box.NeedsLayout = false;
                box.ChildNeedsLayout = false;
                Paint.Painter.Invalidate(box);
            }
            foreach (var (group, start, span) in g.Groups)
                Place(group, start, span, 0, 0);
            for (int i = 0; i < g.Cols.Count;)
            {
                var (col, group) = g.Cols[i];
                int j = i;
                while (j < g.Cols.Count && ReferenceEquals(g.Cols[j].col, col))
                    j++;
                if (col.Role == TableRole.Column)
                {
                    float ox = group != null ? group.X : 0, oy = group != null ? group.Y : 0;
                    Place(col, i, j - i, ox, oy);
                }
                i = j;
            }
        }
        // out-of-flow children of table parts: their static position is the part's origin
        foreach (var sec in g.Sections)
            StaticOrigins(sec);
    }

    private static void StaticOrigins(LayoutBox b)
    {
        foreach (var ch in b.Children)
        {
            if (ch.OutOfFlow)
            {
                ch.StaticX = 0;
                ch.StaticY = 0;
                ch.StaticFromInline = false;
                ch.StaticFlex = false;
                continue;
            }
            if (ch.Kind == BoxKind.TableRow)
                StaticOrigins(ch);
        }
    }

    private static float PlaceCaption(LayoutBox cap, float tableW, float cbH, float y)
    {
        LayoutBlockLevel(cap, new LayoutConstraint(tableW, tableW, float.NaN), inFlowBlock: true);
        cap.X = cap.MarginLeft;
        cap.Y = y + cap.MarginTop;
        ApplyRelativeInFlow(cap, tableW, float.NaN);
        return y + cap.MarginTop + cap.H + cap.MarginBottom;
    }

    private static VAlign CellAlign(LayoutBox cell) => cell.Style.VerticalAlign switch
    {
        VAlign.Middle => VAlign.Middle,
        VAlign.Top => VAlign.Top,
        VAlign.Bottom => VAlign.Bottom,
        _ => VAlign.Baseline,
    };

    private static bool IsBaselineCell(LayoutBox cell) => CellAlign(cell) == VAlign.Baseline;
}
