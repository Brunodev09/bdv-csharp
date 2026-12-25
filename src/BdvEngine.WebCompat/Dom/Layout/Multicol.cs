using BdvEngine.Dom.Css;

namespace BdvEngine.Dom.Layout;

/// <summary>
/// [dom-layout] Multi-column layout (CSS Multicol 1, balanced like Blink's column balancer): the used column count and width
/// from column-count / column-width / column-gap (normal = 1em), the content laid out at the column width, then cut between
/// its in-flow blocks (and line boxes) into the shortest column height that fits it in the columns (margins at a break are
/// truncated; break-inside: avoid keeps a block whole — blocks are not split inside here, but with
/// <see cref="DOM.newerBrowserRules"/> they are: MulticolSplit.cs); column-span: all children span
/// every column and start a new row of columns. A definite height caps the columns (extra columns continue inline).
/// </summary>
internal static partial class LayoutEngine
{
    private static (int n, float w, float gap) ColumnGeometry(ComputedStyle cs, float avail)
    {
        float gap = cs.ColumnGap.Unit == LU.Normal ? cs.FontSize : LUFloor(cs.ColumnGap.Resolve(avail));
        int n;
        float w;
        if (cs.ColumnWidth.IsAuto)
        {
            n = Math.Max(1, cs.ColumnCount);
            w = MathF.Max(0, (avail - (n - 1) * gap) / n);
        }
        else
        {
            float cw = MathF.Max(1, cs.ColumnWidth.Resolve(avail));
            n = Math.Max(1, (int)MathF.Floor((avail + gap) / (cw + gap)));
            if (cs.ColumnCount > 0)
                n = Math.Min(n, cs.ColumnCount);
            w = MathF.Max(0, (avail + gap) / n - gap);
        }
        return (n, LUFloor(w), gap);
    }

    /// <summary>Lay out a multi-column container's content; returns its content height.</summary>
    private static float LayoutMulticol(LayoutBox b, float contentW, float cbH)
    {
        var cs = b.Style;
        var (n, colW, gap) = ColumnGeometry(cs, contentW);
        float cx = b.ContentX, cy = b.ContentY;
        float maxH = float.IsNaN(cbH) ? float.PositiveInfinity : cbH;
        if (HasIfc(b))
        {
            float h = InlineLayout(b, colW, float.NaN);
            var units = new List<(float top, float bottom, int line)>();
            for (int i = 0; i < b.Lines!.Count; i++)
            {
                var l = b.Lines[i];
                if (l.Height > 0)
                    units.Add((l.Top - cy, l.Top - cy + l.Height, i));
            }
            if (units.Count == 0)
                return h;
            var cols = Balance(units.Select(u => (u.top, u.bottom, false)).ToList(), n, maxH, out float colH, h, lines: true);
            for (int k = 0; k < units.Count; k++)
            {
                int c = cols[k].col;
                float dx = c * (colW + gap), dy = cols[k].dy;
                if (dx != 0 || dy != 0)
                    ShiftLine(b, units[k].line, dx, dy);
            }
            return colH;
        }
        // block children: rows of columns between column-span: all children
        float y = 0;
        var strut = new Strut();
        var seg = new List<LayoutBox>();
        float firstBase = float.NaN;
        void FlushSegment()
        {
            if (seg.Count == 0)
                return;
            if (DOM.newerBrowserRules)
            {
                float top = y + strut.Value;
                y = top + FillColumns(b, seg, new Columns(n, colW, gap, cx, cy + top), maxH, ref firstBase);
                strut = default;
                seg.Clear();
                return;
            }
            // stack the segment at the column width (margins collapse between siblings), then balance
            float sy = y + strut.Value;
            var units = new List<(float top, float bottom, bool avoid)>();
            var s2 = new Strut();
            float yy = sy;
            bool firstIn = true;
            foreach (var ch in seg)
            {
                LayoutBlockLevel(ch, new LayoutConstraint(colW, colW, float.NaN), inFlowBlock: true);
                var top = Strut.Of(ch.MarginTop);
                top.Add(ch.EscTop);
                if (!firstIn)
                    s2.Add(top);
                ch.X = cx + ch.MarginLeft;
                ch.Y = cy + yy + (firstIn ? 0 : s2.Value);
                yy = ch.Y - cy + ch.H;
                s2 = Strut.Of(ch.MarginBottom);
                s2.Add(ch.EscBottom);
                firstIn = false;
                units.Add((ch.Y - cy, ch.Y - cy + ch.H, ch.Style.BreakInsideAvoid));
                if (float.IsNaN(firstBase) && !float.IsNaN(ch.FirstBaseline))
                    firstBase = ch.Y + ch.FirstBaseline;
            }
            var cols = Balance(units, n, maxH, out float colH, yy + s2.Value - (units[0].top));
            for (int k = 0; k < seg.Count; k++)
            {
                var ch = seg[k];
                float dx = cols[k].col * (colW + gap), dy = cols[k].dy;
                ch.X += dx;
                ch.Y += dy;
                ApplyRelativeInFlow(ch, colW, float.NaN);
            }
            y = sy + colH;
            strut = default;
            seg.Clear();
        }
        foreach (var ch in b.Children)
        {
            if (ch.OutOfFlow)
            {
                ch.StaticX = cx;
                ch.StaticY = cy + y;
                ch.StaticFlex = false;
                continue;
            }
            if (ch.Style.ColumnSpanAll)
            {
                FlushSegment();
                LayoutBlockLevel(ch, new LayoutConstraint(contentW, contentW, float.NaN), inFlowBlock: true);
                strut.Add(ch.MarginTop);
                ch.X = cx + ch.MarginLeft;
                ch.Y = cy + y + strut.Value;
                y = ch.Y - cy + ch.H;
                strut = Strut.Of(ch.MarginBottom);
                ApplyRelativeInFlow(ch, contentW, float.NaN);
                continue;
            }
            seg.Add(ch);
        }
        FlushSegment();
        b.FirstBaseline = b.LastBaseline = firstBase;
        return y + strut.Value;
    }

    /// <summary>Blink's column balancer: start at the flow's height / the column count (<paramref name="total"/>), fill the
    /// columns in order (a column starts at its first unit's top: margins at breaks are truncated; a unit too tall for a column
    /// overflows it), and while the content needs more columns stretch the height by the smallest shortage seen. Line units
    /// of one block keep orphans / widows (2 / 2). Returns each unit's column and vertical shift.</summary>
    private static List<(int col, float dy)> Balance(List<(float top, float bottom, bool avoid)> units, int n, float maxH, out float colH,
                                                     float total = float.NaN, bool lines = false)
    {
        float y0 = units[0].top;
        if (float.IsNaN(total))
            total = units[^1].bottom - y0;
        float h = FromRaw(Raw(MathF.Max(0, total)) / n);
        if (h > maxH)
            h = maxH;
        var r = new List<(int, float)>();
        for (int guard = 0; guard < 200; guard++)
        {
            r.Clear();
            int col = 0, colFirst = 0;
            float start = units[0].top, shortage = float.PositiveInfinity;
            for (int k = 0; k < units.Count; k++)
            {
                if (k > colFirst && units[k].bottom - start > h + 0.001f)
                {
                    shortage = MathF.Min(shortage, units[k].bottom - start - h);
                    int brk = k;
                    if (lines)
                    {
                        // widows: at least two lines after the break; orphans: at least two before it
                        if (units.Count - brk < 2 && brk - colFirst > 2)
                            brk = units.Count - 2;
                        if (brk - colFirst < 2 && k - colFirst >= 2)
                            brk = k;
                    }
                    // re-assign the units moved to the next column
                    while (r.Count > brk)
                        r.RemoveAt(r.Count - 1);
                    k = brk;
                    col++;
                    colFirst = k;
                    start = units[k].top;
                }
                if (k == colFirst && units[k].bottom - units[k].top > h + 0.001f)
                    shortage = MathF.Min(shortage, units[k].bottom - units[k].top - h);
                r.Add((col, y0 - start));
            }
            bool fits = col + 1 <= n && !(units.Any(u => u.bottom - u.top > h + 0.001f));
            if (fits || h >= maxH || float.IsPositiveInfinity(shortage))
                break;
            h = MathF.Min(maxH, h + LUCeil(shortage));
        }
        colH = h;
        return r;
    }

    private static void ShiftLine(LayoutBox b, int line, float dx, float dy)
    {
        var lb = b.Lines![line];
        lb.Top += dy;
        lb.Baseline += dy;
        lb.Left += dx;
        foreach (var (box, fi) in lb.Items)
        {
            if (fi < 0)
            {
                box.X += dx;
                box.Y += dy;
                continue;
            }
            var f = box.Fragments![fi];
            f.X += dx;
            f.Y += dy;
            f.Baseline += dy;
            box.Fragments[fi] = f;
        }
        void Inline(LayoutBox p)
        {
            foreach (var c in p.Children)
            {
                if (c.Kind != BoxKind.Inline)
                    continue;
                if (c.Fragments != null)
                    for (int i = 0; i < c.Fragments.Count; i++)
                        if (c.Fragments[i].Line == line)
                        {
                            var f = c.Fragments[i];
                            f.X += dx;
                            f.Y += dy;
                            f.Baseline += dy;
                            c.Fragments[i] = f;
                        }
                Inline(c);
            }
        }
        Inline(b);
    }
}
