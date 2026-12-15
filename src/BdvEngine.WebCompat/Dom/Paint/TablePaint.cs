using BdvEngine.Dom.Css;
using BdvEngine.Dom.Layout;

namespace BdvEngine.Dom.Paint;

/// <summary>
/// [dom-layout] Table painting as Blink's table painters do it: the table's background and (separated) border around its
/// grid only (captions are outside it); columns, column groups, row groups and rows paint nothing of their own — their
/// backgrounds are painted behind each of their cells (column group, column, row group, row, then the cell, each clipped
/// to the cell, images positioned in the part's own box); <c>empty-cells: hide</c> skips an empty cell's own background and
/// border; in the collapsing model cells and the table paint no borders, the table paints every resolved grid edge after its
/// descendants' backgrounds (weaker borders first, so the stronger one wins each joint).
/// </summary>
internal static partial class Painter
{
    private static LayoutBox? TableOf(LayoutBox b)
    {
        for (var p = b.Parent; p != null; p = p.Parent)
        if (p.Kind == BoxKind.Table)
            return p;
        return null;
    }

    /// <summary>Paint the box with its border widths zeroed (collapsed-border model: the table paints the borders).</summary>
    private static void PaintBoxNoBorders(LayoutBox b, float x, float y, float w, float h)
    {
        float t = b.BorderT, r = b.BorderR, bo = b.BorderB, l = b.BorderL, sw = b.SbW, sh = b.SbH;
        b.BorderT = b.BorderR = b.BorderB = b.BorderL = 0;
        b.SbW = b.SbH = 0;
        try
        {
            PaintBox(b, x, y, w, h, true, true);
        }
        finally { b.BorderT = t; b.BorderR = r; b.BorderB = bo; b.BorderL = l; b.SbW = sw; b.SbH = sh; }
    }

    private static bool TableDecorations(LayoutBox b)
    {
        var cs = b.Style;
        var el = ElementOf(b);
        switch (b.Kind)
        {
            case BoxKind.TableColumn:
                return true;
            case BoxKind.TableSection:
            case BoxKind.TableRow:
                if (cs.Visibility == Visibility.Visible && cs.PointerEvents != PointerEvents.None && el != null && !b.Anonymous)
                    HitTester.Add(b, el, Snap(b, 0, 0, b.W, b.H), default);
                return true;
            case BoxKind.Table:
                {
                    var g = b.Table;
                    if (g == null)
                        return false;
                    if (cs.Visibility != Visibility.Visible)
                        return true;
                    if (cs.PointerEvents != PointerEvents.None && el != null)
                        HitTester.Add(b, el, Snap(b, 0, 0, b.W, b.H), default);
                    if (Clipped(b))
                        return true;
                    if (g.Collapse)
                        PaintBoxNoBorders(b, g.GridX, g.GridY, g.GridW, g.GridH);
                    else
                        PaintBox(b, g.GridX, g.GridY, g.GridW, g.GridH, true, true);
                    return true;
                }
        }
        if (b.Role != TableRole.Cell)
            return false;
        if (cs.Visibility != Visibility.Visible)
            return true;
        if (cs.PointerEvents != PointerEvents.None && el != null)
            HitTester.Add(b, el, Snap(b, 0, 0, b.W, b.H), Radii(b, b.W, b.H));
        if (Clipped(b))
            return true;
        var t = TableOf(b);
        var tg = t?.Table;
        var row = b.Parent;
        var sec = row?.Parent;
        // the parts' backgrounds behind the cell
        if (tg != null && row != null && sec != null)
        {
            int n = tg.NCols;
            int c0 = Math.Min(b.CellCol, n), c1 = Math.Min(n, b.CellCol + b.CellColSpan);
            // column groups and columns: each spanned column's part of the cell
            for (int c = c0; c < c1 && c < tg.Cols.Count; c++)
            {
                var (col, group) = tg.Cols[c];
                float cx = tg.ColX[c] - b.X, cw = tg.ColW[c];
                var clip = (MathF.Max(0, cx), 0f, MathF.Min(b.W, cx + cw) - MathF.Max(0, cx), b.H);
                if (group != null)
                    PartBackground(b, group, (cx, -b.Y, cw, row.H), clip);
                else if (col.Role == TableRole.ColumnGroup)
                {
                    PartBackground(b, col, (cx, -b.Y, cw, row.H), clip);
                    continue;
                }
                PartBackground(b, col, (cx, -b.Y, cw, row.H), clip);
            }
            PartBackground(b, sec, (-b.X - row.X, -b.Y - row.Y, sec.W, sec.H), (0, 0, b.W, b.H));
            PartBackground(b, row, (-b.X, -b.Y, row.W, row.H), (0, 0, b.W, b.H));
        }
        if (tg != null && !tg.Collapse && cs.EmptyCellsHide && IsEmptyCell(b))
            return true;
        if (tg != null && tg.Collapse)
            PaintBoxNoBorders(b, 0, 0, b.W, b.H);
        else
            PaintBox(b, 0, 0, b.W, b.H, true, true);
        return true;
    }

    private static bool IsEmptyCell(LayoutBox cell)
    {
        foreach (var c in cell.Children)
        {
            if (c.OutOfFlow)
                continue;
            if (c.Kind == BoxKind.Text)
            {
                var s = c.TextNode?._data ?? c.GeneratedText ?? "";
                foreach (var ch in s)
                if (!(ch is ' ' or '\t' or '\n' or '\r' or '\f'))
                    return false;
                continue;
            }
            return false;
        }
        return true;
    }

    /// <summary>A table part's background (colour + image layers) behind cell <paramref name="cell"/>: positioned in the
    /// part's box <paramref name="area"/>, clipped to <paramref name="clip"/> (both in the cell's border-box coordinates).</summary>
    private static void PartBackground(LayoutBox cell, LayoutBox part, (float x, float y, float w, float h) area, (float x, float y, float w, float h) clip)
    {
        var pcs = part.Style;
        if (pcs.Visibility != Visibility.Visible || clip.w <= 0 || clip.h <= 0)
            return;
        var bg = Col(pcs.BackgroundColor, pcs);
        bool any = !bg.IsTransparent;
        foreach (var l in pcs.Background)
        if (l.Image != null)
            any = true;
        if (!any)
            return;
        var c = Snap(cell, clip.x, clip.y, clip.w, clip.h);
        if (!bg.IsTransparent)
            FillRect(cell, c.x, c.y, c.w, c.h, bg);
        var a = Snap(cell, area.x, area.y, area.w, area.h);
        var layers = pcs.Background;
        for (int k = layers.Length - 1; k >= 0; k--)
        {
            var L = layers[k];
            if (L.Image == null || L.Clip == BgBox.Text)
                continue;
            PaintBgLayer(cell, pcs, L, a, c, default);
        }
    }

    /// <summary>[dom-layout] A symbol ::marker as Blink's ListMarkerPainter draws it: a filled disc, a 1px circle or a
    /// filled square in the (ascent·2/3 + 1)/2 bullet square 1px in and 3·(ascent − ascent·2/3)/2 down from the marker box
    /// top; a disclosure triangle (down when open, right when closed) in the box.</summary>
    private static void MarkerSymbol(LayoutBox b)
    {
        var cs = b.Style;
        if (cs.Visibility != Visibility.Visible || Clipped(b))
            return;
        var col = cs.Color;
        int asc = (int)MathF.Round(LayoutEngine.FontFor(cs).Ascent);
        int bw = (asc * 2 / 3 + 1) / 2;
        float by = 3 * (asc - asc * 2 / 3) / 2;
        switch (b.MarkerSymbol)
        {
            case 1:
                {
                    var (x, y, w, h) = NoSnap(b, 1, by, bw, bw);
                    FillRect(b, x, y, w, h, col, w / 2);
                    break;
                }
            case 2:
                {
                    var (x, y, w, h) = NoSnap(b, 1 - 0.5f, by - 0.5f, bw + 1, bw + 1);
                    StrokeRect(b, x, y, w, h, _dpr, col, w / 2);
                    break;
                }
            case 3:
                {
                    var (x, y, w, h) = NoSnap(b, 1, by, bw, bw);
                    FillRect(b, x, y, w, h, col);
                    break;
                }
            default:
                {
                    // a CSS-border triangle: the open one points down (top border), the closed one right (left border)
                    float tw = asc * 2 / 3 + 1, th = asc * 2 / 3;
                    var (x, y, w, h) = NoSnap(b, 0, asc - th - 1, tw, th);
                    ref var i = ref Inst(b, DomGpu.KBorder, 0, x, y, w, h);
                    i.Rx0 = i.Rx1 = i.Rx2 = i.Rx3 = i.Ry0 = i.Ry1 = i.Ry2 = i.Ry3 = 0;
                    uint c = DomGpu.Pack(col), none = DomGpu.Pack(CColor.Transparent);
                    if (b.MarkerSymbol == 4)
                    {
                        i.P0 = h;
                        i.P1 = w / 2;
                        i.P2 = 0;
                        i.P3 = w / 2;
                        i.C0 = c;
                        i.C1 = none;
                        i.C2 = none;
                        i.C3 = none;
                    }
                    else
                    {
                        i.P0 = h / 2;
                        i.P1 = 0;
                        i.P2 = h / 2;
                        i.P3 = w;
                        i.C0 = none;
                        i.C1 = none;
                        i.C2 = none;
                        i.C3 = c;
                    }
                    break;
                }
        }
    }

    /// <summary>The resolved collapsed borders of a table, centred on its grid lines.</summary>
    private static void TableCollapsedBorders(LayoutBox t)
    {
        var g = t.Table;
        if (g == null || !g.Collapse || g.H == null || g.V == null || t.Style.Visibility != Visibility.Visible)
            return;
        int nr = g.Rows.Count, nc = g.NCols;
        if (nr == 0 || nc == 0)
            return;
        // grid lines in the table's coordinates
        var ys = new float[nr + 1];
        for (int r = 0; r < nr; r++)
        {
            var row = g.Rows[r];
            ys[r] = row.Parent!.Y + row.Y;
        }
        ys[nr] = ys[nr - 1] + g.Rows[nr - 1].H;
        var xs = new float[nc + 1];
        for (int c = 0; c <= nc; c++)
            xs[c] = g.SecX + g.ColX[c];
        float Wd(in TableBorders.Seg s) => s.Set && s.Style is not (BorderStyle.None or BorderStyle.Hidden) ? s.W : 0;
        // the widest border meeting each joint, per axis (horizontal segments extend over the joint by half the widest
        // vertical one and vice versa)
        float VAt(int line, int c)
        {
            float m = 0;
            if (line > 0)
                m = MathF.Max(m, Wd(g.V[(line - 1) * (nc + 1) + c]));
            if (line < nr)
                m = MathF.Max(m, Wd(g.V[line * (nc + 1) + c]));
            return m;
        }
        float HAt(int r, int line)
        {
            float m = 0;
            if (line > 0)
                m = MathF.Max(m, Wd(g.H[r * nc + line - 1]));
            if (line < nc)
                m = MathF.Max(m, Wd(g.H[r * nc + line]));
            return m;
        }
        var segs = new List<(TableBorders.Seg s, float x, float y, float w, float h, bool horiz)>();
        for (int line = 0; line <= nr; line++)
            for (int c = 0; c < nc; c++)
            {
                var s = g.H[line * nc + c];
                float w = Wd(s);
                if (w <= 0)
                    continue;
                float x0 = xs[c] - VAt(line, c) / 2, x1 = xs[c + 1] + VAt(line, c + 1) / 2;
                segs.Add((s, x0, ys[line] - w / 2, x1 - x0, w, true));
            }
        for (int r = 0; r < nr; r++)
            for (int line = 0; line <= nc; line++)
            {
                var s = g.V[r * (nc + 1) + line];
                float w = Wd(s);
                if (w <= 0)
                    continue;
                float y0 = ys[r] - HAt(r, line) / 2, y1 = ys[r + 1] + HAt(r + 1, line) / 2;
                segs.Add((s, xs[line] - w / 2, y0, w, y1 - y0, false));
            }
        int Rank(BorderStyle st) => st switch
        {
            BorderStyle.Double => 8,
            BorderStyle.Solid => 7,
            BorderStyle.Dashed => 6,
            BorderStyle.Dotted => 5,
            BorderStyle.Ridge => 4,
            BorderStyle.Outset => 3,
            BorderStyle.Groove => 2,
            BorderStyle.Inset => 1,
            _ => 0
        };
        segs.Sort((a, b) => a.s.W != b.s.W ? a.s.W.CompareTo(b.s.W) : Rank(a.s.Style) != Rank(b.s.Style) ? Rank(a.s.Style).CompareTo(Rank(b.s.Style)) : a.s.Src.CompareTo(b.s.Src));
        foreach (var (s, x, y, w, h, horiz) in segs)
        {
            var (rx, ry, rw, rh) = Snap(t, x, y, w, h);
            if (rw <= 0 || rh <= 0)
                continue;
            var col = s.Color;
            if (col.IsTransparent)
                continue;
            if (s.Style is BorderStyle.Dashed or BorderStyle.Dotted or BorderStyle.Double)
            {
                int flags = s.Style == BorderStyle.Dashed ? DomGpu.FDashed : s.Style == BorderStyle.Dotted ? DomGpu.FDotted : 0;
                ref var i = ref Inst(t, DomGpu.KBorder, flags, rx, ry, rw, rh);
                i.Rx0 = i.Rx1 = i.Rx2 = i.Rx3 = i.Ry0 = i.Ry1 = i.Ry2 = i.Ry3 = 0;
                if (horiz)
                {
                    i.P0 = rh;
                    i.P1 = 0;
                    i.P2 = 0;
                    i.P3 = 0;
                }
                else
                {
                    i.P0 = 0;
                    i.P1 = 0;
                    i.P2 = 0;
                    i.P3 = rw;
                }
                uint pc = DomGpu.Pack(col);
                i.C0 = i.C1 = i.C2 = i.C3 = pc;
                continue;
            }
            FillRect(t, rx, ry, rw, rh, col);
        }
    }
}
