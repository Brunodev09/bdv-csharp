using System.Globalization;
using System.Text;

namespace BdvEngine.Terminal;

// [lx-term] ESC / CSI / OSC / DCS dispatch: SGR, modes (ANSI + DEC private), reports and queries.
public sealed partial class TerminalEmulator
{
    private const string ST = "\x1b\\";

    // ── ESC ─────────────────────────────────────────────────────────────────────

    private void EscDispatch(char f)
    {
        if (_interN > 0)
        {
            char i0 = _inter[0];
            switch (i0)
            {
                case '(' or ')' or '*' or '+':
                    _charset[i0 - '('] = (byte)(f == '0' ? '0' : 'B');   // DEC special graphics, else ASCII (UK / others ≈ ASCII)
                    return;
                case '-' or '.' or '/':
                    _charset[i0 == '-' ? 1 : i0 == '.' ? 2 : 3] = (byte)(f == '0' ? '0' : 'B');
                    return;
                case '#' when f == '8':                                    // DECALN: fill with E
                    for (int y = 0; y < Rows; y++)
                    {
                        var l = Buffer[y];
                        for (int x = 0; x < Cols; x++)
                            l.Cells[x] = new Cell { Ch = 'E', Flags = (uint)CellAttr.Written };
                        Stamp(l);
                    }
                    _top = 0;
                    _bottom = Rows - 1;
                    _x = _y = 0;
                    _wrapPending = false;
                    Touch();
                    return;
            }
            return;   // ESC % G (UTF-8), ESC SP F … : nothing to do
        }
        switch (f)
        {
            case '7':
                SaveCursor();
                break;
            case '8':
                RestoreCursor();
                break;
            case 'D':
                Index();
                Touch();
                break;
            case 'E':
                Index();
                _x = 0;
                Touch();
                break;
            case 'H':
                if (_x < _tabs.Length)
                    _tabs[_x] = true;
                break;
            case 'M':
                ReverseIndex();
                Touch();
                break;
            case 'c':
                FullReset();
                break;
            case '=':
                ApplicationKeypad = true;
                break;
            case '>':
                ApplicationKeypad = false;
                break;
            case 'n':
                _gl = 2;
                break;
            case 'o':
                _gl = 3;
                break;
            case 'Z':
                Reply(DeviceAttributes);
                break;
        }
        _lastCol = -1;
    }

    /// <summary>DA1 reply: a VT220-class terminal with ANSI colour (what xterm.js reports, minus sixel).</summary>
    public static string DeviceAttributes = "\x1b[?62;22c";
    /// <summary>DA2 reply (xterm.js's, so vim and friends take the xterm code paths they test against).</summary>
    public static string SecondaryDeviceAttributes = "\x1b[>0;276;0c";

    // ── CSI ─────────────────────────────────────────────────────────────────────

    private void CsiDispatch(char f)
    {
        char i0 = _interN > 0 ? _inter[0] : '\0';
        if (_prefix == '?')
        {
            switch (f)
            {
                case 'h' when i0 == 0:
                    for (int k = 0; k < Math.Max(1, _pn); k++)
                        SetDecMode(_pn == 0 ? -1 : _p[k], true);
                    return;
                case 'l' when i0 == 0:
                    for (int k = 0; k < Math.Max(1, _pn); k++)
                        SetDecMode(_pn == 0 ? -1 : _p[k], false);
                    return;
                case 'p' when i0 == '$':
                    Reply($"\x1b[?{P(0, 0, false)};{DecModeState(P(0, 0, false))}$y");
                    return;   // DECRQM
                case 'J':
                    EraseInDisplay(P(0, 0, false), selective: true);
                    return;   // DECSED
                case 'K':
                    EraseInLine(P(0, 0, false), selective: true);
                    return;      // DECSEL
                case 'n':                                                             // DSR (DEC)
                    switch (P(0, 0, false))
                    {
                        case 6:
                            Reply($"\x1b[?{_y - (OriginMode ? _top : 0) + 1};{_x + 1};1R");
                            break;   // DECXCPR
                        case 15:
                            Reply("\x1b[?13n");
                            break;                                               // no printer
                        case 25:
                            Reply("\x1b[?21n");
                            break;                                               // UDKs unlocked
                        case 26:
                            Reply("\x1b[?27;1;0;0n");
                            break;                                         // keyboard: North American
                        case 996:
                            Reply(IsDarkTheme ? "\x1b[?997;1n" : "\x1b[?997;2n");
                            break;            // colour-scheme query
                    }
                    return;
                case 'u':
                    return;                   // kitty keyboard protocol query: not supported → no answer (the app's DA1 follows)
                case 's':
                    return;                   // XTSAVE (modes): not kept
                case 'r':
                    return;                   // XTRESTORE
                case 'S':
                    return;                   // XTSMGRAPHICS
                case 'm':
                    return;                   // XTQMODKEYS
            }
            return;
        }
        if (_prefix == '>')
        {
            switch (f)
            {
                case 'c':
                    Reply(SecondaryDeviceAttributes);
                    return;                              // DA2
                case 'q':
                    Reply($"\x1bP>|{ProgramName}({Version}){ST}");
                    return;                 // XTVERSION
                case 'u':
                    return;                                                                 // kitty: push flags (unsupported)
                case 'm':
                    return;                                                                 // XTMODKEYS
                case 'n':
                    return;
                case 't' or 'T':
                    return;
            }
            return;
        }
        if (_prefix == '<')
            return;                                                               // kitty: pop flags
        if (_prefix == '=')
        {
            if (f == 'c')
                Reply($"\x1bP!|00000000{ST}");                                          // DA3
            return;                                                                               // kitty set flags
        }
        if (i0 == ' ')
        {
            if (f == 'q')
            {
                SetCursorStyle(P(0, 0, false));
                return;
            }                             // DECSCUSR
            if (f == '@' || f == 'A')
                return;                                                     // SL / SR (no left/right shift)
            return;
        }
        if (i0 == '!' && f == 'p')
        {
            SoftReset();
            return;
        }                                       // DECSTR
        if (i0 == '$' && f == 'p')
        {
            Reply($"\x1b[{P(0, 0, false)};{AnsiModeState(P(0, 0, false))}$y");
            return;
        }   // DECRQM (ANSI)
        if (i0 == '"' && f == 'q')                                                                // DECSCA
        {
            if (P(0, 0, false) == 1)
                _flags |= (uint)CellAttr.Protected;
            else
                _flags &= ~(uint)CellAttr.Protected;
            return;
        }
        if (i0 == '"' && f == 'p')
            return;                                                        // DECSCL
        if (i0 == '\'' || i0 == '*' || i0 == '#')
            return;
        if (i0 != '\0')
            return;

        switch (f)
        {
            case '@':
                InsertCells(Buffer[_y], _x, P(0, 1));
                _wrapPending = false;
                Touch();
                break;   // ICH
            case 'A':
                MoveVertical(-P(0, 1));
                break;                                                // CUU
            case 'B' or 'e':
                MoveVertical(P(0, 1));
                break;                                          // CUD / VPR
            case 'C' or 'a':
                MoveHorizontal(P(0, 1));
                break;                                        // CUF / HPR
            case 'D':
                MoveHorizontal(-P(0, 1));
                break;                                              // CUB
            case 'E':
                MoveVertical(P(0, 1));
                _x = 0;
                break;                                         // CNL
            case 'F':
                MoveVertical(-P(0, 1));
                _x = 0;
                break;                                        // CPL
            case 'G' or '`':
                _x = Math.Clamp(P(0, 1) - 1, 0, Cols - 1);
                _wrapPending = false;
                _lastCol = -1;
                Touch();
                break;   // CHA / HPA
            case 'H' or 'f':
                MoveTo(P(1, 1) - 1, P(0, 1) - 1);
                break;                               // CUP / HVP
            case 'I':
                Tab(P(0, 1));
                Touch();
                break;                                                 // CHT
            case 'J':
                EraseInDisplay(P(0, 0, false));
                break;                                        // ED
            case 'K':
                EraseInLine(P(0, 0, false));
                break;                                           // EL
            case 'L':
                InsertLines(P(0, 1));
                break;                                                  // IL
            case 'M':
                DeleteLines(P(0, 1));
                break;                                                  // DL
            case 'P':
                DeleteCells(P(0, 1));
                break;                                                  // DCH
            case 'S':
                ScrollUpCmd(P(0, 1));
                break;                                                  // SU
            case 'T':
                if (_pn <= 1)
                {
                    ScrollRegionDown(P(0, 1));
                }
                break;                           // SD
            case 'X':
                EraseCells(Buffer[_y], _x, _x + P(0, 1));
                break;                              // ECH
            case 'Z':
                Tab(-P(0, 1));
                Touch();
                break;                                                // CBT
            case 'b':                                                                               // REP
                if (_lastPrinted >= 0)
                {
                    int ch = _lastPrinted, n = Math.Min(P(0, 1), 65535);
                    for (int k = 0; k < n; k++)
                        Print(ch);
                }
                break;
            case 'c':
                if (P(0, 0, false) == 0)
                    Reply(DeviceAttributes);
                break;                      // DA1
            case 'd':
                {
                    int row = P(0, 1) - 1;
                    MoveTo(_x, row);
                    break;
                }                            // VPA
            case 'g':                                                                               // TBC
                if (P(0, 0, false) == 0)
                {
                    if (_x < _tabs.Length)
                        _tabs[_x] = false;
                }
                else if (P(0, 0, false) == 3)
                    Array.Clear(_tabs);
                break;
            case 'h':
                for (int k = 0; k < Math.Max(1, _pn); k++)
                    SetAnsiMode(P(k, 0, false), true);
                break;
            case 'l':
                for (int k = 0; k < Math.Max(1, _pn); k++)
                    SetAnsiMode(P(k, 0, false), false);
                break;
            case 'm':
                Sgr();
                break;
            case 'n':                                                                               // DSR
                if (P(0, 0, false) == 5)
                    Reply("\x1b[0n");
                else if (P(0, 0, false) == 6)
                    Reply($"\x1b[{_y - (OriginMode ? _top : 0) + 1};{_x + 1}R");
                break;
            case 'r':                                                                               // DECSTBM
                {
                    int top = P(0, 1) - 1, bottom = P(1, Rows) - 1;
                    bottom = Math.Min(bottom, Rows - 1);
                    if (top < bottom)
                    {
                        _top = top;
                        _bottom = bottom;
                        MoveTo(0, 0);
                    }
                    break;
                }
            case 's':
                SaveCursor();
                break;                                                          // SCOSC
            case 'u':
                RestoreCursor();
                break;                                                       // SCORC
            case 't':
                WindowOps();
                break;                                                           // XTWINOPS
        }
    }

    private bool IsDarkTheme
    {
        get
        {
            int bg = BackgroundOverride ?? Theme.Background;
            int r = (bg >> 16) & 255, g = (bg >> 8) & 255, b = bg & 255;
            return 0.2126 * r + 0.7152 * g + 0.0722 * b < 128;
        }
    }

    private void WindowOps()
    {
        switch (P(0, 0, false))
        {
            case 14:
                Reply($"\x1b[4;{Rows * CellPixelHeight};{Cols * CellPixelWidth}t");
                break;   // text area in pixels
            case 16:
                Reply($"\x1b[6;{CellPixelHeight};{CellPixelWidth}t");
                break;                 // cell size
            case 18:
                Reply($"\x1b[8;{Rows};{Cols}t");
                break;                                       // text area in characters
            case 19:
                Reply($"\x1b[9;{Rows};{Cols}t");
                break;
            case 20:
                Reply($"\x1b]L{IconName}{ST}");
                break;
            case 21:
                Reply($"\x1b]l{Title}{ST}");
                break;
            case 22:
                if (_titleStack.Count < 10)
                    _titleStack.Push(Title);
                break;
            case 23:
                if (_titleStack.Count > 0)
                    SetTitle(_titleStack.Pop());
                break;
        }
    }

    private void SetCursorStyle(int ps)
    {
        // 0/1 blinking block, 2 steady block, 3/4 underline, 5/6 bar
        CursorStyleSet = ps != 0;
        CursorShape = ps switch
        {
            3 or 4 => CursorShape.Underline,
            5 or 6 => CursorShape.Bar,
            _ => CursorShape.Block
        };
        CursorBlink = ps is 0 or 1 or 3 or 5;
        Touch();
    }

    private void SetTitle(string t)
    {
        if (t == Title)
            return;
        Title = t;
        TitleChanged?.Invoke(t);
    }

    // ── modes ───────────────────────────────────────────────────────────────────

    private void SetAnsiMode(int m, bool on)
    {
        switch (m)
        {
            case 4:
                InsertMode = on;
                break;
            case 20:
                NewLineMode = on;
                break;
        }
    }

    private int AnsiModeState(int m) => m switch
    {
        4 => InsertMode ? 1 : 2,
        20 => NewLineMode ? 1 : 2,
        2 or 12 => 4,      // KAM / SRM: permanently reset
        _ => 0,
    };

    private void SetDecMode(int m, bool on)
    {
        switch (m)
        {
            case 1:
                ApplicationCursorKeys = on;
                break;
            case 3:
                break;                                               // DECCOLM: the size belongs to the view
            case 5:
                ReverseVideo = on;
                ForceRedraw();
                break;
            case 6:
                OriginMode = on;
                MoveTo(0, 0);
                break;
            case 7:
                AutoWrap = on;
                if (!on)
                    _wrapPending = false;
                break;
            case 9:
                MouseTracking = on ? MouseTracking.X10 : MouseTracking.None;
                break;
            case 12:
                CursorBlink = on;
                break;
            case 25:
                CursorVisible = on;
                break;
            case 45:
                ReverseWraparound = on;
                break;
            case 47:
                UseAltScreen(on, clear: false, saveRestore: false);
                break;
            case 66:
                ApplicationKeypad = on;
                break;
            case 67:
                BackarrowSendsBs = on;
                break;
            case 1000:
                MouseTracking = on ? MouseTracking.Normal : MouseTracking.None;
                break;
            case 1002:
                MouseTracking = on ? MouseTracking.ButtonEvent : MouseTracking.None;
                break;
            case 1003:
                MouseTracking = on ? MouseTracking.AnyEvent : MouseTracking.None;
                break;
            case 1004:
                FocusEvents = on;
                break;
            case 1005:
                MouseEncoding = on ? MouseEncoding.Utf8 : MouseEncoding.Default;
                break;
            case 1006:
                MouseEncoding = on ? MouseEncoding.Sgr : MouseEncoding.Default;
                break;
            case 1007:
                AlternateScroll = on;
                break;
            case 1015:
                MouseEncoding = on ? MouseEncoding.Urxvt : MouseEncoding.Default;
                break;
            case 1016:
                MouseEncoding = on ? MouseEncoding.SgrPixels : MouseEncoding.Default;
                break;
            case 1047:
                UseAltScreen(on, clear: !on, saveRestore: false);
                break;
            case 1048:
                if (on)
                    SaveCursor();
                else
                    RestoreCursor();
                break;
            case 1049:
                UseAltScreen(on, clear: on, saveRestore: true);
                break;
            case 2004:
                BracketedPaste = on;
                break;
            case 2026:
                if (on)
                    _syncSince = Environment.TickCount64;
                else
                {
                    _syncSince = -1;
                }
                break;
        }
        Touch();
    }

    private int DecModeState(int m) => m switch
    {
        1 => ApplicationCursorKeys ? 1 : 2,
        3 => 4,
        5 => ReverseVideo ? 1 : 2,
        6 => OriginMode ? 1 : 2,
        7 => AutoWrap ? 1 : 2,
        9 => MouseTracking == MouseTracking.X10 ? 1 : 2,
        12 => CursorBlink ? 1 : 2,
        25 => CursorVisible ? 1 : 2,
        45 => ReverseWraparound ? 1 : 2,
        47 or 1047 or 1049 => IsAltScreen ? 1 : 2,
        66 => ApplicationKeypad ? 1 : 2,
        67 => BackarrowSendsBs ? 1 : 2,
        1000 => MouseTracking == MouseTracking.Normal ? 1 : 2,
        1002 => MouseTracking == MouseTracking.ButtonEvent ? 1 : 2,
        1003 => MouseTracking == MouseTracking.AnyEvent ? 1 : 2,
        1004 => FocusEvents ? 1 : 2,
        1005 => MouseEncoding == MouseEncoding.Utf8 ? 1 : 2,
        1006 => MouseEncoding == MouseEncoding.Sgr ? 1 : 2,
        1007 => AlternateScroll ? 1 : 2,
        1015 => MouseEncoding == MouseEncoding.Urxvt ? 1 : 2,
        1016 => MouseEncoding == MouseEncoding.SgrPixels ? 1 : 2,
        1048 => 2,
        2004 => BracketedPaste ? 1 : 2,
        2026 => _syncSince >= 0 ? 1 : 2,
        _ => 0,
    };

    private void ForceRedraw()
    {
        for (int y = 0; y < Rows; y++)
            Buffer[y].Version = ++_ver;
        Touch();
    }

    // ── SGR ─────────────────────────────────────────────────────────────────────

    private void Sgr()
    {
        if (_pn == 0)
        {
            _fg = _bg = _ul = 0;
            _flags &= 0xFFFF0000u | (uint)CellAttr.Protected;
            return;
        }
        for (int i = 0; i < _pn; i++)
        {
            if (_sub[i])
                continue;                    // stray sub-parameters are skipped with their main one
            int v = _p[i] < 0 ? 0 : _p[i];
            switch (v)
            {
                case 0:
                    _fg = _bg = _ul = 0;
                    _flags &= 0xFFFF0000u | (uint)CellAttr.Protected;
                    break;
                case 1:
                    _flags |= (uint)CellAttr.Bold;
                    break;
                case 2:
                    _flags |= (uint)CellAttr.Dim;
                    break;
                case 3:
                    _flags |= (uint)CellAttr.Italic;
                    break;
                case 4:
                    {
                        int style = 1;
                        if (i + 1 < _pn && _sub[i + 1])
                            style = Math.Clamp(_p[i + 1] < 0 ? 0 : _p[i + 1], 0, 5);
                        SetUnderline((UnderlineStyle)style);
                        break;
                    }
                case 5 or 6:
                    _flags |= (uint)CellAttr.Blink;
                    break;
                case 7:
                    _flags |= (uint)CellAttr.Inverse;
                    break;
                case 8:
                    _flags |= (uint)CellAttr.Invisible;
                    break;
                case 9:
                    _flags |= (uint)CellAttr.Strike;
                    break;
                case 21:
                    SetUnderline(UnderlineStyle.Double);
                    break;
                case 22:
                    _flags &= ~(uint)(CellAttr.Bold | CellAttr.Dim);
                    break;
                case 23:
                    _flags &= ~(uint)CellAttr.Italic;
                    break;
                case 24:
                    SetUnderline(UnderlineStyle.None);
                    break;
                case 25:
                    _flags &= ~(uint)CellAttr.Blink;
                    break;
                case 27:
                    _flags &= ~(uint)CellAttr.Inverse;
                    break;
                case 28:
                    _flags &= ~(uint)CellAttr.Invisible;
                    break;
                case 29:
                    _flags &= ~(uint)CellAttr.Strike;
                    break;
                case >= 30 and <= 37:
                    _fg = TermColor.Indexed(v - 30);
                    break;
                case 38:
                    _fg = ExtColor(ref i, _fg);
                    break;
                case 39:
                    _fg = 0;
                    break;
                case >= 40 and <= 47:
                    _bg = TermColor.Indexed(v - 40);
                    break;
                case 48:
                    _bg = ExtColor(ref i, _bg);
                    break;
                case 49:
                    _bg = 0;
                    break;
                case 53:
                    _flags |= (uint)CellAttr.Overline;
                    break;
                case 55:
                    _flags &= ~(uint)CellAttr.Overline;
                    break;
                case 58:
                    _ul = ExtColor(ref i, _ul);
                    break;
                case 59:
                    _ul = 0;
                    break;
                case >= 90 and <= 97:
                    _fg = TermColor.Indexed(v - 90 + 8);
                    break;
                case >= 100 and <= 107:
                    _bg = TermColor.Indexed(v - 100 + 8);
                    break;
            }
        }
    }

    private void SetUnderline(UnderlineStyle s) => _flags = (_flags & ~(uint)CellAttr.UnderlineMask) | ((uint)s << 3);

    /// <summary>38 / 48 / 58: <c>;5;n</c>, <c>;2;r;g;b</c>, and the colon forms <c>:5:n</c>, <c>:2:r:g:b</c>, <c>:2::r:g:b</c>
    /// (ITU T.416, with an optional colour-space id).</summary>
    private uint ExtColor(ref int i, uint current)
    {
        if (i + 1 < _pn && _sub[i + 1])
        {
            // colon form: the sub-parameters after i
            int j = i + 1, count = 0;
            while (j + count < _pn && _sub[j + count])
                count++;
            int kind = _p[j] < 0 ? 0 : _p[j];
            uint result = current;
            if (kind == 5 && count >= 2)
                result = TermColor.Indexed(Math.Max(0, _p[j + 1]));
            else if (kind == 2 && count >= 4)
            {
                int o = count >= 5 ? j + 2 : j + 1;   // 2:cs:r:g:b or 2:r:g:b
                result = TermColor.FromRgb(Math.Max(0, _p[o]), Math.Max(0, _p[o + 1]), Math.Max(0, _p[o + 2]));
            }
            i = j + count - 1;
            return result;
        }
        if (i + 1 >= _pn)
            return current;
        int k = _p[i + 1];
        if (k == 5 && i + 2 < _pn)
        {
            i += 2;
            return TermColor.Indexed(Math.Max(0, _p[i]));
        }
        if (k == 2 && i + 4 < _pn)
        {
            var c = TermColor.FromRgb(Math.Max(0, _p[i + 2]), Math.Max(0, _p[i + 3]), Math.Max(0, _p[i + 4]));
            i += 4;
            return c;
        }
        i++;
        return current;
    }

    /// <summary>The current pen as an SGR parameter string (DECRQSS m).</summary>
    private string PenSgr()
    {
        var sb = new StringBuilder("0");
        var a = (CellAttr)(_flags & 0xFFFF);
        if (a.HasFlag(CellAttr.Bold))
            sb.Append(";1");
        if (a.HasFlag(CellAttr.Dim))
            sb.Append(";2");
        if (a.HasFlag(CellAttr.Italic))
            sb.Append(";3");
        int ul = (int)((_flags >> 3) & 7);
        if (ul == 1)
            sb.Append(";4");
        else if (ul > 1)
            sb.Append(";4:").Append(ul);
        if (a.HasFlag(CellAttr.Blink))
            sb.Append(";5");
        if (a.HasFlag(CellAttr.Inverse))
            sb.Append(";7");
        if (a.HasFlag(CellAttr.Invisible))
            sb.Append(";8");
        if (a.HasFlag(CellAttr.Strike))
            sb.Append(";9");
        void Col(uint c, int basic, int bright, int ext)
        {
            if (TermColor.IsPalette(c))
            {
                int ix = TermColor.Index(c);
                if (ix < 8)
                    sb.Append(';').Append(basic + ix);
                else if (ix < 16)
                    sb.Append(';').Append(bright + ix - 8);
                else
                    sb.Append($";{ext};5;{ix}");
            }
            else if (TermColor.IsRgb(c))
                sb.Append($";{ext};2;{(c >> 16) & 255};{(c >> 8) & 255};{c & 255}");
        }
        Col(_fg, 30, 90, 38);
        Col(_bg, 40, 100, 48);
        return sb.ToString();
    }

    // ── OSC ─────────────────────────────────────────────────────────────────────

    private void OscDispatch()
    {
        if (_strTooLong)
            return;
        string s = _str.ToString();
        int semi = s.IndexOf(';');
        string cmd = semi < 0 ? s : s[..semi];
        string arg = semi < 0 ? "" : s[(semi + 1)..];
        string term = _oscBel ? "\x07" : ST;
        if (!int.TryParse(cmd, NumberStyles.None, CultureInfo.InvariantCulture, out int n))
            return;
        switch (n)
        {
            case 0:
                IconName = arg;
                SetTitle(arg);
                break;
            case 1:
                IconName = arg;
                break;
            case 2:
                SetTitle(arg);
                break;
            case 4:
                {
                    var parts = arg.Split(';');
                    for (int k = 0; k + 1 < parts.Length; k += 2)
                    {
                        if (!int.TryParse(parts[k], NumberStyles.None, CultureInfo.InvariantCulture, out int idx) || idx < 0 || idx > 255)
                            continue;
                        if (parts[k + 1] == "?")
                            Reply($"\x1b]4;{idx};{RgbSpec(PaletteColor(idx))}{term}");
                        else if (ParseColor(parts[k + 1]) is int c)
                        {
                            PaletteOverrides[idx] = c;
                            ForceRedraw();
                        }
                    }
                    break;
                }
            case 7:
                WorkingDirectory = arg;
                WorkingDirectoryChanged?.Invoke(arg);
                break;
            case 8:
                {
                    // OSC 8 ; params ; uri — empty uri ends the link
                    int s2 = arg.IndexOf(';');
                    string pars = s2 < 0 ? "" : arg[..s2], uri = s2 < 0 ? arg : arg[(s2 + 1)..];
                    if (uri.Length == 0)
                    {
                        _flags &= 0xFFFF;
                        break;
                    }
                    string id = "";
                    foreach (var kv in pars.Split(':'))
                    if (kv.StartsWith("id="))
                        id = kv[3..];
                    string key = id + "\u0001" + uri;
                    if (!_linkIds.TryGetValue(key, out int lid))
                    {
                        if (_links.Count >= 65535)
                        {
                            _links.RemoveRange(1, _links.Count - 1);
                            _linkIds.Clear();
                        }
                        lid = _links.Count;
                        _links.Add((uri, id));
                        _linkIds[key] = lid;
                    }
                    _flags = (_flags & 0xFFFF) | ((uint)lid << 16);
                    break;
                }
            case 9:
                if (arg.StartsWith("4;"))
                    break;                 // ConEmu progress (OSC 9;4): no notification
                Notification?.Invoke("", arg);
                break;
            case 777:
                {
                    var parts = arg.Split(';', 3);
                    if (parts.Length >= 2 && parts[0] == "notify")
                        Notification?.Invoke(parts[1], parts.Length > 2 ? parts[2] : "");
                    break;
                }
            case 10 or 11 or 12:
                {
                    // each ';'-separated item applies to the next dynamic colour (OSC 10;fg;bg)
                    int which = n;
                    foreach (var item in arg.Split(';'))
                    {
                        if (which > 12)
                            break;
                        if (item == "?")
                        {
                            int c = which switch
                            {
                                10 => ForegroundOverride ?? Theme.Foreground,
                                11 => BackgroundOverride ?? Theme.Background,
                                _ => CursorColorOverride ?? Theme.Cursor
                            };
                            Reply($"\x1b]{which};{RgbSpec(c)}{term}");
                        }
                        else if (ParseColor(item) is int c)
                        {
                            if (which == 10)
                                ForegroundOverride = c;
                            else if (which == 11)
                                BackgroundOverride = c;
                            else
                                CursorColorOverride = c;
                            ForceRedraw();
                        }
                        which++;
                    }
                    break;
                }
            case 52:
                {
                    int s2 = arg.IndexOf(';');
                    if (s2 < 0)
                        break;
                    string data = arg[(s2 + 1)..];
                    if (data == "?")
                        break;                          // reading the clipboard: refused (no answer)
                    try
                    {
                        ClipboardWrite?.Invoke(Encoding.UTF8.GetString(Convert.FromBase64String(data)));
                    }
                    catch (FormatException) { }
                    break;
                }
            case 104:
                if (arg.Length == 0)
                    PaletteOverrides.Clear();
                else
                foreach (var p in arg.Split(';'))
                if (int.TryParse(p, out int ix))
                    PaletteOverrides.Remove(ix);
                ForceRedraw();
                break;
            case 110:
                ForegroundOverride = null;
                ForceRedraw();
                break;
            case 111:
                BackgroundOverride = null;
                ForceRedraw();
                break;
            case 112:
                CursorColorOverride = null;
                ForceRedraw();
                break;
        }
    }

    /// <summary>The palette colour <paramref name="i"/> (0xRRGGBB) with OSC 4 overrides applied.</summary>
    public int PaletteColor(int i) => PaletteOverrides.TryGetValue(i, out int c) ? c : Theme.PaletteColor(i);

    private static string RgbSpec(int c)
    {
        int r = (c >> 16) & 255, g = (c >> 8) & 255, b = c & 255;
        return $"rgb:{r:x2}{r:x2}/{g:x2}{g:x2}/{b:x2}{b:x2}";
    }

    /// <summary>X11 colour specs: <c>rgb:R/G/B</c> (1–4 hex digits each), <c>#RGB</c> / <c>#RRGGBB</c> / <c>#RRRRGGGGBBBB</c>, a few names.</summary>
    public static int? ParseColor(string s)
    {
        s = s.Trim();
        if (s.StartsWith("rgb:", StringComparison.OrdinalIgnoreCase))
        {
            var parts = s[4..].Split('/');
            if (parts.Length != 3)
                return null;
            int v = 0;
            foreach (var p in parts)
            {
                if (p.Length is < 1 or > 4 || !int.TryParse(p, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int x))
                    return null;
                int max = (1 << (4 * p.Length)) - 1;
                v = (v << 8) | (int)Math.Round(x * 255.0 / max);
            }
            return v;
        }
        if (s.StartsWith('#'))
        {
            string h = s[1..];
            if (h.Length % 3 != 0 || h.Length == 0 || h.Length > 12)
                return null;
            int k = h.Length / 3, v = 0;
            for (int c = 0; c < 3; c++)
            {
                if (!int.TryParse(h.AsSpan(c * k, k), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int x))
                    return null;
                v = (v << 8) | (k == 1 ? x * 17 : k == 2 ? x : x >> (4 * (k - 2)));
            }
            return v;
        }
        return s.ToLowerInvariant() switch
        {
            "black" => 0x000000,
            "white" => 0xFFFFFF,
            "red" => 0xFF0000,
            "green" => 0x00FF00,
            "blue" => 0x0000FF,
            "yellow" => 0xFFFF00,
            "cyan" => 0x00FFFF,
            "magenta" => 0xFF00FF,
            "gray" or "grey" => 0xBEBEBE,
            _ => null,
        };
    }

    // ── DCS ─────────────────────────────────────────────────────────────────────

    private void DcsDispatch()
    {
        if (_strTooLong)
            return;
        char i0 = _interN > 0 ? _inter[0] : '\0';
        string s = _str.ToString();
        if (i0 == '$' && _dcsFinal == 'q')                                   // DECRQSS
        {
            string? r = s switch
            {
                "m" => PenSgr() + "m",
                "r" => $"{_top + 1};{_bottom + 1}r",
                " q" => $"{CursorStyleCode()} q",
                "\"q" => ((_flags & (uint)CellAttr.Protected) != 0 ? "1" : "0") + "\"q",
                "\"p" => "62;1\"p",
                _ => null,
            };
            Reply(r != null ? $"\x1bP1$r{r}{ST}" : $"\x1bP0$r{ST}");
            return;
        }
        if (i0 == '+' && _dcsFinal == 'q')                                   // XTGETTCAP
        {
            foreach (var name in s.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                string? val = HexDecode(name) switch
                {
                    "TN" or "name" => "xterm-256color",
                    "Co" or "colors" => "256",
                    "RGB" => "8/8/8",
                    _ => null,
                };
                Reply(val != null ? $"\x1bP1+r{name}={HexEncode(val)}{ST}" : $"\x1bP0+r{name}{ST}");
            }
        }
        // sixel (DCS q), tmux passthrough and the rest: ignored
    }

    private int CursorStyleCode() => CursorShape switch
    {
        CursorShape.Underline => CursorBlink ? 3 : 4,
        CursorShape.Bar => CursorBlink ? 5 : 6,
        _ => CursorBlink ? 1 : 2,
    };

    private static string HexDecode(string h)
    {
        try
        {
            return Encoding.ASCII.GetString(Convert.FromHexString(h));
        }
        catch { return ""; }
    }
    private static string HexEncode(string s) => Convert.ToHexString(Encoding.ASCII.GetBytes(s));
}
