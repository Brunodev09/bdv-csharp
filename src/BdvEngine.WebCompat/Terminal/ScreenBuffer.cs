namespace BdvEngine.Terminal;

/// <summary>Cursor state saved by DECSC / CSI s / mode 1048 (per buffer, like xterm).</summary>
public struct SavedCursor
{
    public int X, Y;
    public uint Fg, Bg, Ul, Flags;
    public bool Origin, PendingWrap, Valid;
    public byte G0, G1, G2, G3, GL;
}

/// <summary>The lines of one screen (main or alternate) — the visible rows plus, for the main screen, the scrollback —
/// in a ring: scrolling the whole screen up moves the top row into the scrollback in O(1), and once the scrollback is full
/// the oldest line is recycled as the new bottom row (no allocation per line on the hot path).</summary>
public sealed class ScreenBuffer
{
    private TermLine?[] _ring;
    private int _start, _count;      // ring index of the oldest line; lines in use (scrollback + rows)
    public int Rows
    {
        get; private set;
    }
    public int Cols
    {
        get; private set;
    }
    /// <summary>Most lines kept above the screen (0 for the alternate screen).</summary>
    public int MaxScrollback
    {
        get; private set;
    }
    /// <summary>Lines dropped from the top of the scrollback since the buffer was made: absolute line numbers
    /// (<see cref="Trimmed"/> + index) stay valid while the ring turns (selections, search hits).</summary>
    public long Trimmed
    {
        get; private set;
    }
    public bool IsAlt
    {
        get;
    }
    public SavedCursor Saved;

    public ScreenBuffer(int cols, int rows, int maxScrollback, bool isAlt)
    {
        Cols = Math.Max(1, cols);
        Rows = Math.Max(1, rows);
        IsAlt = isAlt;
        MaxScrollback = isAlt ? 0 : Math.Max(0, maxScrollback);
        _ring = new TermLine?[Rows + MaxScrollback];
        for (int i = 0; i < Rows; i++)
            _ring[i] = new TermLine(Cols);
        _count = Rows;
    }

    /// <summary>Lines above the screen.</summary>
    public int ScrollbackCount => _count - Rows;
    /// <summary>All lines (scrollback + screen).</summary>
    public int LineCount => _count;

    /// <summary>Screen row <paramref name="y"/> (0 = top).</summary>
    public TermLine this[int y] => _ring[(_start + _count - Rows + y) % _ring.Length]!;

    /// <summary>Line <paramref name="i"/> of the whole buffer (0 = the oldest scrollback line; <see cref="ScrollbackCount"/> = screen row 0).</summary>
    public TermLine Line(int i) => _ring[(_start + i) % _ring.Length]!;

    /// <summary>Put a line object at screen row <paramref name="y"/> (rotations done by the emulator).</summary>
    public void SetRow(int y, TermLine l) => Slot(y) = l;

    private TermLine?[] _scratch = new TermLine?[64];
    private TermLine?[] Scratch(int n)
    {
        if (_scratch.Length < n)
            _scratch = new TermLine?[Math.Max(n, _scratch.Length * 2)];
        return _scratch;
    }

    private ref TermLine? Slot(int y) => ref _ring[(_start + _count - Rows + y) % _ring.Length];

    /// <summary>Change the scrollback limit (keeps the newest lines).</summary>
    public void SetMaxScrollback(int n)
    {
        if (IsAlt || n == MaxScrollback)
            return;
        var lines = new List<TermLine>(_count);
        for (int i = 0; i < _count; i++)
            lines.Add(Line(i));
        MaxScrollback = Math.Max(0, n);
        int drop = Math.Max(0, lines.Count - Rows - MaxScrollback);
        Trimmed += drop;
        Rebuild(lines.GetRange(drop, lines.Count - drop));
    }

    private void Rebuild(List<TermLine> lines)
    {
        _ring = new TermLine?[Rows + MaxScrollback];
        for (int i = 0; i < lines.Count; i++)
            _ring[i] = lines[i];
        _start = 0;
        _count = lines.Count;
    }

    /// <summary>Scroll rows [top, bottom] up by <paramref name="n"/>: the rows leaving at the top go into the scrollback
    /// when the region starts at the top of the main screen, else they are dropped; blank rows (erase colour
    /// <paramref name="bg"/>) come in at the bottom. Returns how many lines went into the scrollback.</summary>
    public int ScrollUp(int top, int bottom, int n, uint bg, long version)
    {
        n = Math.Min(n, bottom - top + 1);
        if (n <= 0)
            return 0;
        if (top == 0 && MaxScrollback > 0)
        {
            for (int k = 0; k < n; k++)
            {
                TermLine line;
                if (_count < _ring.Length)
                {
                    ref var s = ref _ring[(_start + _count) % _ring.Length];
                    if (s == null || s.Length != Cols)
                        s = new TermLine(Cols);
                    line = s;
                    _count++;
                }
                else
                {
                    line = _ring[_start]!;                       // recycle the oldest scrollback line
                    if (line.Length != Cols)
                        _ring[_start] = line = new TermLine(Cols);
                    _start = (_start + 1) % _ring.Length;
                    Trimmed++;
                }
                line.Clear(bg);
                line.Version = version;
                // the new line is the last screen row; a region ending above the bottom keeps the rows below it in place
                if (bottom < Rows - 1)
                {
                    var blank = Slot(Rows - 1);
                    for (int y = Rows - 1; y > bottom; y--)
                        Slot(y) = Slot(y - 1);
                    Slot(bottom) = blank;
                }
            }
            return n;
        }
        // inside the screen only: rotate the region's rows, clear the ones that come in
        var tmp = Scratch(n);
        for (int k = 0; k < n; k++)
            tmp[k] = Slot(top + k);
        for (int y = top; y <= bottom - n; y++)
            Slot(y) = Slot(y + n);
        for (int k = 0; k < n; k++)
        {
            var l = tmp[k]!;
            l.Clear(bg);
            l.Version = version;
            Slot(bottom - n + 1 + k) = l;
        }
        return 0;
    }

    /// <summary>Scroll rows [top, bottom] down by <paramref name="n"/> (blank rows come in at the top).</summary>
    public void ScrollDown(int top, int bottom, int n, uint bg, long version)
    {
        n = Math.Min(n, bottom - top + 1);
        if (n <= 0)
            return;
        var tmp = Scratch(n);
        for (int k = 0; k < n; k++)
            tmp[k] = Slot(bottom - k);
        for (int y = bottom; y >= top + n; y--)
            Slot(y) = Slot(y - n);
        for (int k = 0; k < n; k++)
        {
            var l = tmp[k]!;
            l.Clear(bg);
            l.Version = version;
            Slot(top + k) = l;
        }
    }

    /// <summary>Drop the scrollback (ED 3).</summary>
    public void ClearScrollback()
    {
        int sb = ScrollbackCount;
        if (sb == 0)
            return;
        _start = (_start + sb) % _ring.Length;
        _count = Rows;
        Trimmed += sb;
    }

    /// <summary>Resize. The main screen re-wraps its lines to the new width (soft-wrapped lines join and split again,
    /// the cursor follows its character; blank rows below the cursor go first when the screen gets shorter, then rows move
    /// into the scrollback); the alternate screen is cut / extended at the right and bottom. Returns the new cursor
    /// position.</summary>
    public (int x, int y) Resize(int cols, int rows, int cx, int cy, bool reflow, long version, bool pendingWrap = false)
    {
        cols = Math.Max(1, cols);
        rows = Math.Max(1, rows);
        ReflowPendingWrap = false;
        if (pendingWrap && cx < Cols)
            cx++;   // a pending wrap is the column after the last one
        if (cols == Cols && rows == Rows)
            return (cx, cy);
        if (!reflow || IsAlt)
            return ResizePlain(cols, rows, cx, cy, version);
        return ResizeReflow(cols, rows, cx, cy, version);
    }

    private (int, int) ResizePlain(int cols, int rows, int cx, int cy, long version)
    {
        var lines = new List<TermLine>(_count);
        for (int i = 0; i < _count; i++)
        {
            var l = Line(i);
            l.Resize(cols);
            l.Version = version;
            lines.Add(l);
        }
        int sb = ScrollbackCount;
        if (rows < Rows)
        {
            // blank rows below the cursor go first, then the top rows move into the scrollback
            int cut = Rows - rows;
            int below = Rows - 1 - cy;
            int dropBottom = Math.Min(cut, below);
            lines.RemoveRange(lines.Count - dropBottom, dropBottom);
            int push = cut - dropBottom;
            cy -= push;
            sb += push;
        }
        else if (rows > Rows)
        {
            int add = rows - Rows;
            int pull = Math.Min(add, sb);             // lines come back from the scrollback first
            sb -= pull;
            cy += pull;
            for (int k = 0; k < add - pull; k++)
                lines.Add(new TermLine(cols) { Version = version });
        }
        Cols = cols;
        Rows = rows;
        if (IsAlt)
        {
            while (lines.Count > rows)
                lines.RemoveAt(0);
            sb = 0;
        }
        int keep = Math.Min(sb, MaxScrollback);
        int drop = lines.Count - rows - keep;
        if (drop > 0)
        {
            lines.RemoveRange(0, drop);
            Trimmed += drop;
        }
        Rebuild(lines);
        return (Math.Min(cx, cols - 1), Math.Clamp(cy, 0, rows - 1));
    }

    /// <summary>The last reflow left the cursor in the pending-wrap state (after text filling its last line).</summary>
    public bool ReflowPendingWrap
    {
        get; private set;
    }

    private (int, int) ResizeReflow(int cols, int rows, int cx, int cy, long version)
    {
        ReflowPendingWrap = false;
        int sb = ScrollbackCount;
        int cursorLine = sb + cy;
        // 1. logical lines (soft-wrapped runs joined), the cursor as (logical index, offset)
        var logical = new List<List<Cell>>();
        int curLogical = 0, curOffset = 0;
        var cur = new List<Cell>(Cols);
        int lastContent = -1;
        for (int i = 0; i < _count; i++)
        {
            var l = Line(i);
            int segStart = cur.Count;
            if (i == cursorLine)
            {
                curLogical = logical.Count;
                curOffset = segStart + cx;
            }
            int len = l.Wrapped ? l.Length : l.TrimmedLength;
            if (i == cursorLine)
                len = Math.Max(len, Math.Min(cx, l.Length));
            for (int x = 0; x < len; x++)
                cur.Add(l.Cells[x]);
            if (l.TrimmedLength > 0 || i == cursorLine)
                lastContent = logical.Count;
            if (!l.Wrapped)
            {
                logical.Add(cur);
                cur = new List<Cell>(Cols);
            }
        }
        if (cur.Count > 0)
            logical.Add(cur);
        // blank logical lines after both the cursor and the last content are dropped (the screen is padded again below)
        int keepLogical = Math.Max(lastContent, curLogical) + 1;
        if (logical.Count > keepLogical)
            logical.RemoveRange(keepLogical, logical.Count - keepLogical);

        // 2. re-wrap at the new width
        var outLines = new List<TermLine>();
        int newCurLine = 0, newCx = 0;
        for (int li = 0; li < logical.Count; li++)
        {
            var cells = logical[li];
            int first = outLines.Count;
            var line = new TermLine(cols) { Version = version };
            int x = 0;
            for (int k = 0; k < cells.Count; k++)
            {
                var c = cells[k];
                bool wide = c.IsWide;
                if (li == curLogical && k == curOffset)
                {
                    newCurLine = outLines.Count;
                    newCx = x;
                }
                if (c.IsWideCont)
                    continue;                              // re-made with its wide cell
                int w = wide ? 2 : 1;
                if (x + w > cols)
                {
                    line.Wrapped = true;
                    outLines.Add(line);
                    line = new TermLine(cols) { Version = version };
                    x = 0;
                    if (li == curLogical && k == curOffset)
                    {
                        newCurLine = outLines.Count;
                        newCx = 0;
                    }
                }
                if (w == 2 && cols < 2)
                {
                    c.Flags &= ~(uint)CellAttr.Wide;
                    w = 1;
                }
                line.Cells[x] = c;
                if (w == 2)
                    line.Cells[x + 1] = new Cell { Fg = c.Fg, Bg = c.Bg, Ul = c.Ul, Flags = (c.Flags & ~(uint)CellAttr.Wide) | (uint)CellAttr.WideCont };
                x += w;
            }
            if (li == curLogical && curOffset == cells.Count && x == cols && cells.Count > 0)
            {
                // the cursor right after text that fills its last line: xterm's pending wrap on the last column
                newCurLine = outLines.Count;
                newCx = cols - 1;
                ReflowPendingWrap = true;
            }
            else if (li == curLogical && curOffset >= cells.Count)
            {
                // the cursor sits past the text (after a prompt): same distance into blank space
                int off = curOffset - cells.Count + x;
                int extra = off / cols;
                for (int e = 0; e < extra; e++)
                {
                    line.Wrapped = true;
                    outLines.Add(line);
                    line = new TermLine(cols) { Version = version };
                }
                newCurLine = outLines.Count;
                newCx = Math.Min(off % cols, cols - 1);
            }
            outLines.Add(line);
            _ = first;
        }
        if (outLines.Count == 0)
            outLines.Add(new TermLine(cols) { Version = version });

        // 3. the screen: the last `rows` lines up to the cursor / content, padded with blank rows below
        int contentLines = Math.Max(outLines.Count, newCurLine + 1);
        while (outLines.Count < contentLines)
            outLines.Add(new TermLine(cols) { Version = version });
        int screenTop = Math.Max(0, outLines.Count - rows);
        while (outLines.Count - screenTop < rows)
            outLines.Add(new TermLine(cols) { Version = version });
        int drop = Math.Max(0, screenTop - MaxScrollback);
        if (drop > 0)
        {
            outLines.RemoveRange(0, drop);
            Trimmed += drop;
            screenTop -= drop;
            newCurLine -= drop;
        }
        Cols = cols;
        Rows = rows;
        Rebuild(outLines);
        return (Math.Min(newCx, cols - 1), Math.Clamp(newCurLine - screenTop, 0, rows - 1));
    }

    /// <summary>Blank every row of the screen (and drop the scrollback when <paramref name="scrollback"/>).</summary>
    public void Reset(bool scrollback, long version)
    {
        if (scrollback)
            ClearScrollback();
        for (int y = 0; y < Rows; y++)
        {
            this[y].Clear();
            this[y].Version = version;
        }
        Saved = default;
    }
}
