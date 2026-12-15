using BdvEngine.Dom.Css;

namespace BdvEngine.Dom.Layout;

/// <summary>
/// [dom-layout] The collapsing border model (CSS 2.2 §17.6.2): every grid edge segment takes the winning border of the cells,
/// rows, row groups, columns, column groups and the table that meet on it — hidden wins, none loses, then the wider, then by
/// style (double, solid, dashed, dotted, ridge, outset, groove, inset), then cell &gt; row &gt; row group &gt; column &gt;
/// column group &gt; table, then the one further left / up. Cells take half of their edges' borders (the widest segment of a
/// side), the table half of its widest start / end / top / bottom segments (LayoutUnit halves, like Blink — not CSS 2.1's
/// first-row rule); its padding is ignored. Paint/TablePaint.cs draws the segments.
/// </summary>
internal static class TableBorders
{
    internal struct Seg
    {
        public float W;
        public BorderStyle Style;
        public CColor Color;
        public byte Src;            // 6 cell, 5 row, 4 row group, 3 column, 2 column group, 1 table, 0 none
        public bool Set;
    }

    private static int StyleRank(BorderStyle s) => s switch
    {
        BorderStyle.Double => 8,
        BorderStyle.Solid => 7,
        BorderStyle.Dashed => 6,
        BorderStyle.Dotted => 5,
        BorderStyle.Ridge => 4,
        BorderStyle.Outset => 3,
        BorderStyle.Groove => 2,
        BorderStyle.Inset => 1,
        _ => 0,
    };

    /// <summary>Does <paramref name="a"/> beat the current winner <paramref name="b"/>? (ties keep b: it came from further
    /// left / up, or from the same element type processed earlier)</summary>
    private static bool Beats(in Seg a, in Seg b)
    {
        if (!b.Set)
            return true;
        if (b.Style == BorderStyle.Hidden)
            return false;
        if (a.Style == BorderStyle.Hidden)
            return true;
        if (a.Style == BorderStyle.None)
            return false;
        if (b.Style == BorderStyle.None)
            return true;
        if (a.W != b.W)
            return a.W > b.W;
        int ra = StyleRank(a.Style), rb = StyleRank(b.Style);
        if (ra != rb)
            return ra > rb;
        return a.Src > b.Src;
    }

    private static Seg Side(ComputedStyle cs, int side, byte src)
    {
        // side: 0 top, 1 right, 2 bottom, 3 left (border widths of style none / hidden are 0 in the computed style)
        var (w, st, col) = side switch
        {
            0 => (cs.BorderTopWidth, cs.BorderTopStyle, cs.BorderTopColor),
            1 => (cs.BorderRightWidth, cs.BorderRightStyle, cs.BorderRightColor),
            2 => (cs.BorderBottomWidth, cs.BorderBottomStyle, cs.BorderBottomColor),
            _ => (cs.BorderLeftWidth, cs.BorderLeftStyle, cs.BorderLeftColor),
        };
        return new Seg { W = st is BorderStyle.None or BorderStyle.Hidden ? 0 : w, Style = st, Color = col.Current ? cs.Color : col, Src = src, Set = true };
    }

    private static void Offer(Seg[] arr, int i, in Seg s)
    {
        if (i >= 0 && i < arr.Length && Beats(s, arr[i]))
            arr[i] = s;
    }

    /// <summary>Resolve every edge of the table's grid and set the collapsed border halves of the table and its cells.</summary>
    internal static void Resolve(LayoutBox t, TableData g)
    {
        int nr = g.Rows.Count, nc = g.NCols;
        var H = new Seg[(nr + 1) * Math.Max(1, nc)];
        var V = new Seg[Math.Max(1, nr) * (nc + 1)];
        int Hi(int line, int col) => line * nc + col;
        int Vi(int row, int line) => row * (nc + 1) + line;
        // cells, row-major (ties keep the earlier = further up / left)
        foreach (var cell in g.Cells)
        {
            var cs = cell.Style;
            int r0 = cell.CellRow, r1 = Math.Min(nr, r0 + cell.CellRowSpan), c0 = Math.Min(cell.CellCol, nc), c1 = Math.Min(nc, cell.CellCol + cell.CellColSpan);
            var top = Side(cs, 0, 6);
            var right = Side(cs, 1, 6);
            var bottom = Side(cs, 2, 6);
            var left = Side(cs, 3, 6);
            for (int c = c0; c < c1; c++)
            {
                Offer(H, Hi(r0, c), top);
                Offer(H, Hi(r1, c), bottom);
            }
            for (int r = r0; r < r1; r++)
            {
                Offer(V, Vi(r, c0), left);
                Offer(V, Vi(r, c1), right);
            }
        }
        // rows
        for (int r = 0; r < nr; r++)
        {
            var cs = g.Rows[r].Style;
            var top = Side(cs, 0, 5);
            var bottom = Side(cs, 2, 5);
            for (int c = 0; c < nc; c++)
            {
                Offer(H, Hi(r, c), top);
                Offer(H, Hi(r + 1, c), bottom);
            }
            Offer(V, Vi(r, 0), Side(cs, 3, 5));
            Offer(V, Vi(r, nc), Side(cs, 1, 5));
        }
        // row groups
        for (int si = 0; si < g.Sections.Count; si++)
        {
            var (first, count) = g.SectionRows[si];
            if (count == 0)
                continue;
            var cs = g.Sections[si].Style;
            var top = Side(cs, 0, 4);
            var bottom = Side(cs, 2, 4);
            var left = Side(cs, 3, 4);
            var right = Side(cs, 1, 4);
            for (int c = 0; c < nc; c++)
            {
                Offer(H, Hi(first, c), top);
                Offer(H, Hi(first + count, c), bottom);
            }
            for (int r = first; r < first + count; r++)
            {
                Offer(V, Vi(r, 0), left);
                Offer(V, Vi(r, nc), right);
            }
        }
        // columns, column groups
        for (int c = 0; c < g.Cols.Count && c < nc; c++)
        {
            var (col, group) = g.Cols[c];
            if (col.Role != TableRole.Column)
                continue;
            var cs = col.Style;
            Offer(H, Hi(0, c), Side(cs, 0, 3));
            Offer(H, Hi(nr, c), Side(cs, 2, 3));
            for (int r = 0; r < nr; r++)
            {
                Offer(V, Vi(r, c), Side(cs, 3, 3));
                Offer(V, Vi(r, c + 1), Side(cs, 1, 3));
            }
        }
        foreach (var (group, start, span) in g.Groups)
        {
            var cs = group.Style;
            int e = Math.Min(nc, start + span);
            for (int c = start; c < e; c++)
            {
                Offer(H, Hi(0, c), Side(cs, 0, 2));
                Offer(H, Hi(nr, c), Side(cs, 2, 2));
            }
            for (int r = 0; r < nr; r++)
            {
                Offer(V, Vi(r, start), Side(cs, 3, 2));
                Offer(V, Vi(r, e), Side(cs, 1, 2));
            }
        }
        // the table
        {
            var cs = t.Style;
            for (int c = 0; c < nc; c++)
            {
                Offer(H, Hi(0, c), Side(cs, 0, 1));
                Offer(H, Hi(nr, c), Side(cs, 2, 1));
            }
            for (int r = 0; r < nr; r++)
            {
                Offer(V, Vi(r, 0), Side(cs, 3, 1));
                Offer(V, Vi(r, nc), Side(cs, 1, 1));
            }
        }
        g.H = H;
        g.V = V;
        static float W(in Seg s) => s.Set && s.Style is not (BorderStyle.None or BorderStyle.Hidden) ? s.W : 0;
        static float Half(float w) => MathF.Floor(w * 64f / 2f) / 64f;
        // the cells' halves (a side spanning several segments takes the widest)
        foreach (var cell in g.Cells)
        {
            int r0 = cell.CellRow, r1 = Math.Min(nr, r0 + cell.CellRowSpan), c0 = Math.Min(cell.CellCol, nc), c1 = Math.Min(nc, cell.CellCol + cell.CellColSpan);
            float top = 0, bottom = 0, left = 0, right = 0;
            for (int c = c0; c < c1; c++)
            {
                top = MathF.Max(top, W(H[Hi(r0, c)]));
                bottom = MathF.Max(bottom, W(H[Hi(r1, c)]));
            }
            for (int r = r0; r < r1; r++)
            {
                left = MathF.Max(left, W(V[Vi(r, c0)]));
                right = MathF.Max(right, W(V[Vi(r, c1)]));
            }
            float nt = Half(top), nb = Half(bottom), nl = Half(left), nrt = Half(right);
            if (!cell.CollapsedBorders || cell.CBT != nt || cell.CBB != nb || cell.CBL != nl || cell.CBR != nrt)
            {
                cell.CollapsedBorders = true;
                cell.CBT = nt;
                cell.CBB = nb;
                cell.CBL = nl;
                cell.CBR = nrt;
                cell.IntrinsicDirty = true;
                cell.NeedsLayout = true;
                cell.HasMeasure = false;
            }
        }
        // the table's: half of the widest segment of each outer edge
        float tt = 0, tb = 0;
        for (int c = 0; c < nc; c++)
        {
            tt = MathF.Max(tt, W(H[Hi(0, c)]));
            tb = MathF.Max(tb, W(H[Hi(nr, c)]));
        }
        float tl = 0, tr = 0;
        for (int r = 0; r < nr; r++)
        {
            tl = MathF.Max(tl, W(V[Vi(r, 0)]));
            tr = MathF.Max(tr, W(V[Vi(r, nc)]));
        }
        t.CollapsedBorders = true;
        t.CBT = Half(tt);
        t.CBB = Half(tb);
        t.CBL = Half(tl);
        t.CBR = Half(tr);
    }
}
