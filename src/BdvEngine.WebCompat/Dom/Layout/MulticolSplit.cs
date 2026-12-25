using BdvEngine.Dom.Css;

namespace BdvEngine.Dom.Layout;

/// <summary>
/// [underhock] Blocks split between columns, as Blink's fragmentation does it for text: a paragraph may break after a line
/// (orphans / widows 2 / 2), an article between its blocks; break-inside: avoid, and boxes that are no plain blocks of text
/// (flex, grid, tables, pictures, scrollers), stay whole. Margins at a break are dropped, the first column keeps its first
/// margin. A split box reaches from the top of the columns to their end, over all the columns it is in.
/// </summary>
internal static partial class LayoutEngine
{
    /// <summary>The columns' number, width, gap and the place of the first one in the multi-column box.</summary>
    private readonly record struct Columns(int Count, float Width, float Gap, float X, float Y)
    {
        public float Step => Width + Gap;
    }

    /// <summary>What stays together: a line of a paragraph or a whole box. Its place is from the top of the content.</summary>
    private sealed class ColumnPiece
    {
        public required LayoutBox Box;
        public int Line = -1;
        public float Top;
        public float Bottom;
        public bool MayBreakBefore = true;
        public int Column;
        public float Shift;   // down or up, to its place in the column
    }

    /// <summary>Lays out the blocks one below the other, spreads them over the columns and gives the columns' height.</summary>
    private static float FillColumns(LayoutBox b, List<LayoutBox> blocks, Columns columns, float mostHeight, ref float firstBaseline)
    {
        var constraint = new LayoutConstraint(columns.Width, columns.Width, float.NaN);
        var margins = new Strut();
        float bottom = columns.Y;
        var pieces = new List<ColumnPiece>();
        foreach (var block in blocks)
        {
            ForgetColumns(block);
            LayoutBlockLevel(block, constraint, inFlowBlock: true);
            margins.Add(block.MarginTop);
            margins.Add(block.EscTop);
            block.X = columns.X + block.MarginLeft;
            block.Y = bottom + margins.Value;
            var after = Strut.Of(block.MarginBottom);
            after.Add(block.EscBottom);
            if (block.CollapsesThrough)
            {
                margins.Add(after);
                continue;
            }
            bottom = block.Y + block.H;
            margins = after;
            CollectPieces(block, block.Y - columns.Y, pieces);
            if (float.IsNaN(firstBaseline) && !float.IsNaN(block.FirstBaseline))
                firstBaseline = block.Y + block.FirstBaseline;
        }
        if (pieces.Count == 0)
            return margins.Value;
        float height = SpreadPieces(pieces, columns.Count, bottom + margins.Value - columns.Y, mostHeight);
        int next = 0;
        foreach (var block in blocks)
        {
            if (!block.CollapsesThrough)
                PlacePieces(block, (0, 0), (0, 0), pieces, ref next, columns, height);
            ApplyRelativeInFlow(block, columns.Width, float.NaN);
        }
        return height;
    }

    // an unchanged box answers from its last layout: one that was split has to be laid out again
    private static void ForgetColumns(LayoutBox box)
    {
        if (!box.IsSplitInColumns)
            return;
        box.IsSplitInColumns = false;
        box.NeedsLayout = true;
        box.HasLastConstraint = false;
        foreach (var child in box.Children)
            ForgetColumns(child);
    }

    private static bool IsSplitByLines(LayoutBox box)
        => HasIfc(box) && box.Lines != null && box.Lines.Count(line => line.Height > 0) >= 4;

    private static bool MayBeSplit(LayoutBox box)
        => box.Kind == BoxKind.Block && !box.Style.BreakInsideAvoid && !IsBfcRoot(box) && !box.HasFloats
            && box.Element is not HTMLButtonElement;

    private static void CollectPieces(LayoutBox box, float top, List<ColumnPiece> pieces)
    {
        int first = pieces.Count;
        if (MayBeSplit(box) && IsSplitByLines(box))
        {
            for (int i = 0; i < box.Lines!.Count; i++)
            {
                var line = box.Lines[i];
                if (line.Height > 0)
                    pieces.Add(new ColumnPiece { Box = box, Line = i, Top = top + line.Top, Bottom = top + line.Top + line.Height });
            }
            pieces[first + 1].MayBreakBefore = false;   // two lines at least before a break
            pieces[^1].MayBreakBefore = false;          // and two after it
        }
        else if (MayBeSplit(box) && !HasIfc(box))
        {
            foreach (var child in box.Children)
            {
                if (!child.OutOfFlow && !child.IsFloat && !child.CollapsesThrough)
                    CollectPieces(child, top + child.Y, pieces);
            }
        }
        if (pieces.Count == first)
            pieces.Add(new ColumnPiece { Box = box, Top = top, Bottom = top + box.H });
        // its borders and padding stay with what they are around
        pieces[first].Top = MathF.Min(pieces[first].Top, top);
        pieces[^1].Bottom = MathF.Max(pieces[^1].Bottom, top + box.H);
    }

    /// <summary>Blink's column balancer: starts at the content's height divided by the columns and makes them taller by the
    /// smallest lack seen, until everything fits.</summary>
    private static float SpreadPieces(List<ColumnPiece> pieces, int count, float total, float mostHeight)
    {
        float height = MathF.Min(mostHeight, FromRaw(Raw(MathF.Max(0, total)) / count));
        for (int guard = 0; guard < 200; guard++)
        {
            float lack = Spread(pieces, height, out int used, out bool isTooTall);
            bool fits = used <= count && !isTooTall;
            if (fits || height >= mostHeight || float.IsPositiveInfinity(lack))
                break;
            height = MathF.Min(mostHeight, height + LUCeil(lack));
        }
        return height;
    }

    /// <summary>Fills the columns one after the other; gives the smallest height by which a piece did not fit.
    /// <paramref name="isTooTall"/>: one is higher than a whole column.</summary>
    private static float Spread(List<ColumnPiece> pieces, float height, out int used, out bool isTooTall)
    {
        isTooTall = false;
        int column = 0;
        int firstInColumn = 0;
        float start = 0;
        float lack = float.PositiveInfinity;
        for (int i = 0; i < pieces.Count; i++)
        {
            float tooMuch = pieces[i].Bottom - start - height;
            if (tooMuch > 0.001f)
                lack = MathF.Min(lack, tooMuch);
            if (tooMuch > 0.001f && i > firstInColumn)
            {
                int at = i;
                while (at > firstInColumn && !pieces[at].MayBreakBefore)
                    at--;
                if (at == firstInColumn)
                    at = i;   // nowhere else: the rule about two lines gives way
                i = at;
                column++;
                firstInColumn = at;
                start = pieces[at].Top;
            }
            float stillTooMuch = pieces[i].Bottom - start - height;
            if (i == firstInColumn && stillTooMuch > 0.001f)
            {
                isTooTall = true;
                lack = MathF.Min(lack, stillTooMuch);
            }
            pieces[i].Column = column;
            pieces[i].Shift = -start;
        }
        used = column + 1;
        return lack;
    }

    /// <summary>Moves a box, or its parts, into their columns. <paramref name="was"/> and <paramref name="now"/>: where the box
    /// around it stood and stands, from the multi-column box.</summary>
    private static void PlacePieces(LayoutBox box, (float X, float Y) was, (float X, float Y) now, List<ColumnPiece> pieces,
                                    ref int next, Columns columns, float height)
    {
        int first = next;
        while (next < pieces.Count && IsWithin(pieces[next].Box, box))
            next++;
        if (next == first)
            return;
        var (x, y) = (was.X + box.X, was.Y + box.Y);
        int from = pieces[first].Column;
        int to = pieces[next - 1].Column;
        if (from == to)
        {
            box.X = x + from * columns.Step - now.X;
            box.Y = y + pieces[first].Shift - now.Y;
            return;
        }
        var place = (X: x + from * columns.Step, columns.Y);
        box.X = place.X - now.X;
        box.Y = place.Y - now.Y;
        box.W += (to - from) * columns.Step;
        box.H = height;
        box.IsSplitInColumns = true;
        int piece = first;
        if (pieces[first].Box == box)
        {
            for (; piece < next; piece++)
                ShiftLine(box, pieces[piece].Line, x + pieces[piece].Column * columns.Step - place.X, y + pieces[piece].Shift - place.Y);
            return;
        }
        foreach (var child in box.Children)
        {
            if (!child.OutOfFlow && !child.IsFloat && !child.CollapsesThrough)
                PlacePieces(child, (x, y), place, pieces, ref piece, columns, height);
        }
    }

    private static bool IsWithin(LayoutBox? box, LayoutBox outer)
    {
        while (box != null && box != outer)
            box = box.Parent;
        return box != null;
    }
}
