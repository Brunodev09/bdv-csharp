using System.Runtime.CompilerServices;

namespace BdvEngine.Terminal;

// [lx-term] Printing, cursor movement, erasing, scrolling, the alternate screen (xterm's rules).
public sealed partial class TerminalEmulator
{
    // DEC special graphics (ESC ( 0): 0x5F–0x7E
    private static readonly int[] DecGraphics =
    [
        0x00A0, 0x25C6, 0x2592, 0x2409, 0x240C, 0x240D, 0x240A, 0x00B0, 0x00B1, 0x2424, 0x240B, 0x2518, 0x2510, 0x250C, 0x2514,
        0x253C, 0x23BA, 0x23BB, 0x2500, 0x23BC, 0x23BD, 0x251C, 0x2524, 0x2534, 0x252C, 0x2502, 0x2264, 0x2265, 0x03C0, 0x2260,
        0x00A3, 0x00B7,
    ];

    private uint EraseBg => _bg;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Stamp(TermLine l)
    {
        l.Version = ++_ver;
    }

    // ── printing ────────────────────────────────────────────────────────────────

    /// <summary>The hot path: a run of printable ASCII.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void PrintAscii(ReadOnlySpan<byte> run)
    {
        if (_charset[_gl] == (byte)'0' || _joinNext || InsertMode)
        {
            foreach (var b in run)
                Print(b);
            return;
        }
        int cols = Cols;
        var buf = Buffer;
        var line = buf[_y];
        uint fg = _fg, bg = _bg, ul = _ul, flags = _flags | (uint)CellAttr.Written;
        int i = 0;
        while (i < run.Length)
        {
            if (_wrapPending)
            {
                if (AutoWrap)
                {
                    line.Wrapped = true;
                    Stamp(line);
                    _x = 0;
                    _wrapPending = false;
                    Index();
                    line = buf[_y];
                }
                else
                    _wrapPending = false;
            }
            var cells = line.Cells;
            // the cell being overwritten may be half of a wide character
            if (cells[_x].IsWideCont && _x > 0)
                cells[_x - 1] = new Cell { Bg = cells[_x - 1].Bg };
            int room = cols - _x;
            int take = Math.Min(room, run.Length - i);
            for (int k = 0; k < take; k++)
            {
                ref var c = ref cells[_x + k];
                c.Ch = run[i + k];
                c.Fg = fg;
                c.Bg = bg;
                c.Ul = ul;
                c.Flags = flags;
            }
            int end = _x + take;
            if (end < cols && cells[end].IsWideCont)
                cells[end] = new Cell { Bg = cells[end].Bg };
            i += take;
            _lastCol = end - 1;
            _lastRow = _y;
            _lastPrinted = run[i - 1];
            if (end >= cols)
            {
                _x = cols - 1;
                if (AutoWrap)
                    _wrapPending = true;
            }
            else
                _x = end;
            Stamp(line);
        }
        Touch();
    }

    private void Print(int cp)
    {
        if (cp < 0x80 && _charset[_gl] == (byte)'0' && cp >= 0x5F && cp <= 0x7E)
            cp = DecGraphics[cp - 0x5F];
        int w = TermUnicode.Width(cp);
        // grapheme clusters: combining marks, ZWJ sequences, VS16, skin tones and flag pairs join the previous cell
        if (_lastCol >= 0 && _lastRow < Rows && _lastCol < Cols)
        {
            if (_joinNext)
            {
                _joinNext = false;
                JoinCluster(cp, widen: false);
                return;
            }
            if (w == 0 && cp >= 0x300)
            {
                JoinCluster(cp, widen: cp == 0xFE0F);
                if (cp == 0x200D)
                    _joinNext = true;
                return;
            }
            if (TermUnicode.IsEmojiModifier(cp) && Buffer[_lastRow].Cells[_lastCol].IsWide)
            {
                JoinCluster(cp, widen: false);
                return;
            }
            if (TermUnicode.IsRegionalIndicator(cp))
            {
                var prev = Buffer[_lastRow].Cells[_lastCol];
                if (TermUnicode.IsRegionalIndicator(prev.Ch))
                {
                    JoinCluster(cp, widen: true);
                    _lastCol = -1;
                    return;
                }
            }
        }
        if (w == 0)
            return;
        _joinNext = false;
        int cols = Cols;
        var line = Buffer[_y];
        if (_wrapPending && AutoWrap)
        {
            line.Wrapped = true;
            Stamp(line);
            _x = 0;
            _wrapPending = false;
            Index();
            line = Buffer[_y];
        }
        _wrapPending = false;
        if (w == 2 && _x == cols - 1)
        {
            if (cols < 2)
                w = 1;
            else if (AutoWrap)
            {
                // no room for a wide character on this line: xterm leaves the last cell blank and wraps
                line.Cells[_x] = new Cell { Bg = EraseBg };
                line.Wrapped = true;
                Stamp(line);
                _x = 0;
                Index();
                line = Buffer[_y];
            }
            else
                _x = cols - 2;
        }
        if (InsertMode)
            InsertCells(line, _x, w);
        var cells = line.Cells;
        FixWideOverwrite(cells, _x, w);
        uint flags = _flags | (uint)CellAttr.Written;
        cells[_x] = new Cell { Ch = cp, Fg = _fg, Bg = _bg, Ul = _ul, Flags = w == 2 ? flags | (uint)CellAttr.Wide : flags };
        if (w == 2)
            cells[_x + 1] = new Cell { Fg = _fg, Bg = _bg, Ul = _ul, Flags = flags | (uint)CellAttr.WideCont };
        _lastCol = _x;
        _lastRow = _y;
        _lastPrinted = cp;
        _x += w;
        if (_x >= cols)
        {
            _x = cols - 1;
            if (AutoWrap)
                _wrapPending = true;
        }
        Stamp(line);
        Touch();
    }

    /// <summary>Writing <paramref name="w"/> cells at <paramref name="x"/>: a wide character cut in half by it becomes blank.</summary>
    private static void FixWideOverwrite(Cell[] cells, int x, int w)
    {
        if (cells[x].IsWideCont && x > 0)
            cells[x - 1] = new Cell { Bg = cells[x - 1].Bg };
        int end = x + w;
        if (end < cells.Length && cells[end].IsWideCont)
            cells[end] = new Cell { Bg = cells[end].Bg };
        if (w == 1 && cells[x].IsWide && x + 1 < cells.Length)
            cells[x + 1] = new Cell { Bg = cells[x + 1].Bg };
    }

    private void JoinCluster(int cp, bool widen)
    {
        var line = Buffer[_lastRow];
        ref var c = ref line.Cells[_lastCol];
        if (c.Ch == 0 || c.IsWideCont)
            return;
        string text = (c.Ch >= TermColor.ClusterBase ? ClusterText(c.Ch) : char.ConvertFromUtf32(c.Ch)) + char.ConvertFromUtf32(cp);
        if (!_clusterIds.TryGetValue(text, out int id))
        {
            if (_clusters.Count >= 1 << 20)
            {
                _clusters.Clear();
                _clusterIds.Clear();
            }
            id = _clusters.Count;
            _clusters.Add(text);
            _clusterIds[text] = id;
        }
        c.Ch = TermColor.ClusterBase + id;
        // VS16 / a flag pair: a narrow base becomes wide when the next cell is free on this line
        if (widen && !c.IsWide && _lastCol + 1 < Cols && _lastRow == _y && (_x == _lastCol + 1 || (_wrapPending && _x == _lastCol)) && !_wrapPending)
        {
            c.Flags |= (uint)CellAttr.Wide;
            var cells = line.Cells;
            if (_lastCol + 2 < Cols && cells[_lastCol + 2].IsWideCont)
                cells[_lastCol + 2] = new Cell { Bg = cells[_lastCol + 2].Bg };
            cells[_lastCol + 1] = new Cell { Fg = c.Fg, Bg = c.Bg, Ul = c.Ul, Flags = (c.Flags & ~(uint)CellAttr.Wide) | (uint)CellAttr.WideCont };
            _x = _lastCol + 2;
            if (_x >= Cols)
            {
                _x = Cols - 1;
                if (AutoWrap)
                    _wrapPending = true;
            }
        }
        Stamp(line);
        Touch();
    }

    // ── C0 ──────────────────────────────────────────────────────────────────────

    private void Execute(int c)
    {
        switch (c)
        {
            case 0x07:
                Bell?.Invoke();
                break;
            case 0x08:                                           // BS
                if (_wrapPending)
                    _wrapPending = false;
                else if (_x > 0)
                    _x--;
                else if (ReverseWraparound && _y > 0 && Buffer[_y - 1].Wrapped)
                {
                    _y--;
                    _x = Cols - 1;
                }
                break;
            case 0x09:
                Tab(1);
                break;
            case 0x0A or 0x0B or 0x0C:
                Index();
                if (NewLineMode)
                    _x = 0;
                break;
            case 0x0D:
                _x = 0;
                _wrapPending = false;
                break;
            case 0x0E:
                _gl = 1;
                break;                           // SO
            case 0x0F:
                _gl = 0;
                break;                           // SI
            default:
                return;
        }
        _lastCol = -1;
        _joinNext = false;
        Touch();
    }

    // ── cursor ──────────────────────────────────────────────────────────────────

    /// <summary>IND / LF: down one row, scrolling the region at its bottom.</summary>
    private void Index()
    {
        _wrapPending = false;
        if (_y == _bottom)
            ScrollRegionUp(1);
        else if (_y < Rows - 1)
            _y++;
    }

    private void ReverseIndex()
    {
        _wrapPending = false;
        if (_y == _top)
            ScrollRegionDown(1);
        else if (_y > 0)
            _y--;
    }

    private void ScrollRegionUp(int n)
    {
        int pushed = Buffer.ScrollUp(_top, _bottom, n, EraseBg, ++_ver);
        // a view scrolled back stays on the same lines
        if (_viewport > 0 && pushed > 0)
            _viewport = Math.Min(_viewport + pushed, Buffer.ScrollbackCount);
        _lastRow -= n;
        if (_lastRow < 0)
            _lastCol = -1;
        Touch();
    }

    private void ScrollRegionDown(int n)
    {
        Buffer.ScrollDown(_top, _bottom, n, EraseBg, ++_ver);
        _lastCol = -1;
        Touch();
    }

    private void MoveTo(int x, int y)
    {
        _x = Math.Clamp(x, 0, Cols - 1);
        int top = OriginMode ? _top : 0, bottom = OriginMode ? _bottom : Rows - 1;
        _y = Math.Clamp(y + (OriginMode ? _top : 0), top, bottom);
        _wrapPending = false;
        _lastCol = -1;
        Touch();
    }

    /// <summary>Relative move that stops at the scroll margins when the cursor is inside them (CUU / CUD).</summary>
    private void MoveVertical(int dy)
    {
        int top = _y >= _top ? _top : 0, bottom = _y <= _bottom ? _bottom : Rows - 1;
        _y = Math.Clamp(_y + dy, top, bottom);
        _wrapPending = false;
        _lastCol = -1;
        Touch();
    }

    private void MoveHorizontal(int dx)
    {
        _x = Math.Clamp(_x + dx, 0, Cols - 1);
        _wrapPending = false;
        _lastCol = -1;
        Touch();
    }

    private void Tab(int n)
    {
        if (n > 0)
            for (int k = 0; k < n; k++)
            {
                int x = _x + 1;
                while (x < Cols - 1 && !_tabs[x])
                    x++;
                _x = Math.Min(x, Cols - 1);
            }
        else
            for (int k = 0; k < -n; k++)
            {
                int x = _x - 1;
                while (x > 0 && !_tabs[x])
                    x--;
                _x = Math.Max(x, 0);
            }
        _wrapPending = false;
    }

    private void ResetTabs()
    {
        _tabs = new bool[Cols];
        for (int i = 0; i < Cols; i += 8)
            _tabs[i] = true;
    }

    // ── erase / insert / delete ─────────────────────────────────────────────────

    private void EraseCells(TermLine line, int from, int to, bool selective = false)
    {
        from = Math.Max(0, from);
        to = Math.Min(Cols, to);
        if (from >= to)
            return;
        var cells = line.Cells;
        // a wide character cut by the range goes entirely
        if (cells[from].IsWideCont && from > 0)
            from--;
        if (to < Cols && cells[to].IsWideCont)
            to++;
        var blank = new Cell { Bg = EraseBg };
        for (int x = from; x < to; x++)
        {
            if (selective && (cells[x].Flags & (uint)CellAttr.Protected) != 0)
                continue;
            cells[x] = blank;
        }
        if (to >= Cols)
            line.Wrapped = false;
        Stamp(line);
        Touch();
    }

    private void EraseInDisplay(int mode, bool selective = false)
    {
        switch (mode)
        {
            case 0:
                EraseCells(Buffer[_y], _x, Cols, selective);
                for (int y = _y + 1; y < Rows; y++)
                    EraseCells(Buffer[y], 0, Cols, selective);
                break;
            case 1:
                for (int y = 0; y < _y; y++)
                    EraseCells(Buffer[y], 0, Cols, selective);
                EraseCells(Buffer[_y], 0, _x + 1, selective);
                break;
            case 2:
                for (int y = 0; y < Rows; y++)
                    EraseCells(Buffer[y], 0, Cols, selective);
                break;
            case 3:
                Buffer.ClearScrollback();
                _viewport = 0;
                Touch();
                break;
        }
        _wrapPending = false;
    }

    private void EraseInLine(int mode, bool selective = false)
    {
        var line = Buffer[_y];
        switch (mode)
        {
            case 0:
                EraseCells(line, _x, Cols, selective);
                break;
            case 1:
                EraseCells(line, 0, _x + 1, selective);
                break;
            case 2:
                EraseCells(line, 0, Cols, selective);
                break;
        }
        _wrapPending = false;
    }

    private void InsertCells(TermLine line, int at, int n)
    {
        var cells = line.Cells;
        n = Math.Min(n, Cols - at);
        if (n <= 0)
            return;
        if (cells[at].IsWideCont && at > 0)
            cells[at - 1] = new Cell { Bg = cells[at - 1].Bg };
        Array.Copy(cells, at, cells, at + n, Cols - at - n);
        var blank = new Cell { Bg = EraseBg };
        for (int x = at; x < at + n; x++)
            cells[x] = blank;
        if (cells[Cols - 1].IsWide)
            cells[Cols - 1] = new Cell { Bg = cells[Cols - 1].Bg };
        Stamp(line);
    }

    private void DeleteCells(int n)
    {
        var line = Buffer[_y];
        var cells = line.Cells;
        n = Math.Min(n, Cols - _x);
        if (n <= 0)
            return;
        if (cells[_x].IsWideCont && _x > 0)
            cells[_x - 1] = new Cell { Bg = cells[_x - 1].Bg };
        if (_x + n < Cols && cells[_x + n].IsWideCont)
            cells[_x + n] = new Cell { Bg = cells[_x + n].Bg };
        Array.Copy(cells, _x + n, cells, _x, Cols - _x - n);
        var blank = new Cell { Bg = EraseBg };
        for (int x = Cols - n; x < Cols; x++)
            cells[x] = blank;
        line.Wrapped = false;
        _wrapPending = false;
        Stamp(line);
        Touch();
    }

    private void InsertLines(int n)
    {
        if (_y < _top || _y > _bottom)
            return;
        Buffer.ScrollDown(_y, _bottom, n, EraseBg, ++_ver);
        _x = 0;
        _wrapPending = false;
        _lastCol = -1;
        Touch();
    }

    private void DeleteLines(int n)
    {
        if (_y < _top || _y > _bottom)
            return;
        RotateUpNoHistory(_y, _bottom, n);   // (never into the scrollback)
        _x = 0;
        _wrapPending = false;
        _lastCol = -1;
        Touch();
    }

    private TermLine[] _rot = new TermLine[64];

    /// <summary>Scroll [top, bottom] up without moving rows into the scrollback (DL / SU on a region at the top).</summary>
    private void RotateUpNoHistory(int top, int bottom, int n)
    {
        n = Math.Min(n, bottom - top + 1);
        // ScrollDown with n = region height - n, then clear: a rotation the other way round keeps the history out
        int h = bottom - top + 1;
        var b = Buffer;
        if (_rot.Length < h)
            _rot = new TermLine[Math.Max(h, _rot.Length * 2)];
        var tmp = _rot;
        for (int k = 0; k < h; k++)
            tmp[k] = b[top + k];
        // rows top..bottom become tmp[n..] followed by tmp[0..n) cleared
        for (int k = 0; k < h; k++)
        {
            var l = tmp[(k + n) % h];
            SetRow(top + k, l);
            if (k >= h - n)
                l.Clear(EraseBg);
            l.Version = ++_ver;
        }
    }

    private void SetRow(int y, TermLine l) => Buffer.SetRow(y, l);

    private void ScrollUpCmd(int n)
    {
        // SU never adds to the scrollback in xterm unless the region is the full screen; keep it out (Ink redraws use it rarely)
        if (_top == 0 && Buffer.MaxScrollback > 0)
            RotateUpNoHistory(_top, _bottom, n);
        else
            Buffer.ScrollUp(_top, _bottom, n, EraseBg, ++_ver);
        _lastCol = -1;
        Touch();
    }

    // ── screens & state ─────────────────────────────────────────────────────────

    private void SaveCursor()
    {
        Buffer.Saved = new SavedCursor
        {
            X = _x,
            Y = _y,
            Fg = _fg,
            Bg = _bg,
            Ul = _ul,
            Flags = _flags,
            Origin = OriginMode,
            PendingWrap = _wrapPending,
            Valid = true,
            G0 = _charset[0],
            G1 = _charset[1],
            G2 = _charset[2],
            G3 = _charset[3],
            GL = _gl,
        };
    }

    private void RestoreCursor()
    {
        var s = Buffer.Saved;
        if (!s.Valid)
        {
            _x = 0;
            _y = 0;
            _fg = _bg = _ul = _flags = 0;
            OriginMode = false;
            _wrapPending = false;
            Touch();
            return;
        }
        _x = Math.Min(s.X, Cols - 1);
        _y = Math.Min(s.Y, Rows - 1);
        _fg = s.Fg;
        _bg = s.Bg;
        _ul = s.Ul;
        _flags = s.Flags;
        OriginMode = s.Origin;
        _wrapPending = s.PendingWrap && _x == Cols - 1;
        _charset[0] = s.G0;
        _charset[1] = s.G1;
        _charset[2] = s.G2;
        _charset[3] = s.G3;
        _gl = s.GL;
        _lastCol = -1;
        Touch();
    }

    private void UseAltScreen(bool on, bool clear, bool saveRestore)
    {
        if (on == IsAltScreen)
        {
            if (on && clear)
                Alt.Reset(false, ++_ver);
            return;
        }
        if (on)
        {
            if (saveRestore)
                SaveCursor();
            Buffer = Alt;
            if (clear)
                Alt.Reset(false, ++_ver);
            if (saveRestore)
                Alt.Saved = Main.Saved;
        }
        else
        {
            if (clear)
                Alt.Reset(false, ++_ver);
            Buffer = Main;
            if (saveRestore)
                RestoreCursor();
        }
        _viewport = 0;
        _lastCol = -1;
        // every row of the screen shown changed
        for (int y = 0; y < Rows; y++)
            Buffer[y].Version = ++_ver;
        Touch();
    }

    private void SoftReset()
    {
        CursorVisible = true;
        OriginMode = false;
        AutoWrap = true;
        InsertMode = false;
        ApplicationCursorKeys = false;
        ApplicationKeypad = false;
        BackarrowSendsBs = false;
        _top = 0;
        _bottom = Rows - 1;
        _fg = _bg = _ul = _flags = 0;
        _charset[0] = _charset[1] = _charset[2] = _charset[3] = (byte)'B';
        _gl = 0;
        Main.Saved = default;
        Alt.Saved = default;
        _wrapPending = false;
        Touch();
    }

    private void FullReset()
    {
        if (IsAltScreen)
            Buffer = Main;
        SoftReset();
        Main.Reset(false, ++_ver);
        Alt.Reset(false, ++_ver);
        _x = _y = 0;
        ReverseVideo = false;
        NewLineMode = false;
        BracketedPaste = false;
        FocusEvents = false;
        MouseTracking = MouseTracking.None;
        MouseEncoding = MouseEncoding.Default;
        AlternateScroll = true;
        ReverseWraparound = false;
        CursorShape = CursorShape.Block;
        CursorBlink = true;
        CursorStyleSet = false;
        _syncSince = -1;
        Title = "";
        IconName = "";
        PaletteOverrides.Clear();
        ForegroundOverride = BackgroundOverride = CursorColorOverride = null;
        ResetTabs();
        _viewport = 0;
        _lastCol = -1;
        _joinNext = false;
        Touch();
    }
}
