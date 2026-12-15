using System.Runtime.CompilerServices;
using System.Text;

namespace BdvEngine.Terminal;

// [lx-term] An xterm-compatible terminal model: feed it the bytes a program writes, read the screen back.
//
//   var term = new TerminalEmulator(80, 24);
//   term.Data += bytes => pty.Write(bytes);      // what the terminal sends to the program: keys, paste, mouse, replies
//   pty.Data += bytes => term.Feed(bytes);       // what the program prints
//   term.Resized += (c, r) => pty.Resize(c, r);
//   term.Feed("\e[1;31mhello\e[m\r\n");          // a game's own shell writes straight into it
//
// Parsing is Paul Williams' VT500 state machine (vt100.net/emu/dec_ansi_parser) over UTF-8; the screen is cells in a
// ring (ScreenBuffer), with xterm's behaviours for wrapping, scroll regions, origin mode, the alternate screen and replies.
// A TerminalView (BdvEngine.Dom.Components) draws it; any other renderer reads Buffer / Line versions / Cursor.
// Docs: docs/native/terminal.md. Gate: tools/check_terminal.cs.

/// <summary>Mouse reporting the program asked for (DECSET 9 / 1000 / 1002 / 1003).</summary>
public enum MouseTracking
{
    None, X10, Normal, ButtonEvent, AnyEvent
}
/// <summary>How mouse reports are encoded (default X10 bytes, 1005 UTF-8, 1006 SGR, 1015 urxvt, 1016 SGR pixels).</summary>
public enum MouseEncoding
{
    Default, Utf8, Sgr, Urxvt, SgrPixels
}
/// <summary>DECSCUSR cursor shapes.</summary>
public enum CursorShape
{
    Block, Underline, Bar
}

/// <summary>The terminal model (see the file header and docs/native/terminal.md).</summary>
public sealed partial class TerminalEmulator
{
    public const string Version = "1.0";
    /// <summary>The name XTVERSION reports.</summary>
    public static string ProgramName = "BdvTerminal";

    // ── buffers & cursor ──
    public ScreenBuffer Main
    {
        get; private set;
    }
    public ScreenBuffer Alt
    {
        get; private set;
    }
    /// <summary>The screen shown now (main or alternate).</summary>
    public ScreenBuffer Buffer
    {
        get; private set;
    }
    public bool IsAltScreen => Buffer == Alt;
    public int Cols
    {
        get; private set;
    }
    public int Rows
    {
        get; private set;
    }
    /// <summary>Cursor column (0-based; stays on the last column while a wrap is pending).</summary>
    public int CursorX => _x;
    /// <summary>Cursor row (0-based screen row).</summary>
    public int CursorY => _y;
    /// <summary>The next printed character wraps first (the cursor sits past the last column).</summary>
    public bool PendingWrap => _wrapPending;
    private int _x, _y;
    private bool _wrapPending;
    private int _top, _bottom;                   // scroll region (inclusive)
    private bool[] _tabs = [];

    // ── current pen ──
    private uint _fg, _bg, _ul, _flags;          // _flags: CellAttr | link id << 16

    // ── modes ──
    public bool ApplicationCursorKeys
    {
        get; private set;
    }
    public bool ApplicationKeypad
    {
        get; private set;
    }
    public bool BracketedPaste
    {
        get; private set;
    }
    public bool FocusEvents
    {
        get; private set;
    }
    public bool AutoWrap { get; private set; } = true;
    public bool OriginMode
    {
        get; private set;
    }
    public bool InsertMode
    {
        get; private set;
    }
    public bool NewLineMode
    {
        get; private set;
    }
    public bool ReverseVideo
    {
        get; private set;
    }
    public bool CursorVisible { get; private set; } = true;
    /// <summary>DECSCUSR shape (and blink): what the program asked for; <see cref="CursorStyleSet"/> is false until it does.</summary>
    public CursorShape CursorShape { get; private set; } = CursorShape.Block;
    public bool CursorBlink { get; private set; } = true;
    public bool CursorStyleSet
    {
        get; private set;
    }
    public MouseTracking MouseTracking
    {
        get; private set;
    }
    public MouseEncoding MouseEncoding
    {
        get; private set;
    }
    /// <summary>DECSET 1007: the wheel sends arrow keys on the alternate screen (on by default, like xterm.js).</summary>
    public bool AlternateScroll { get; private set; } = true;
    /// <summary>DECBKM (mode 67): Backspace sends BS instead of DEL.</summary>
    public bool BackarrowSendsBs
    {
        get; private set;
    }
    public bool ReverseWraparound
    {
        get; private set;
    }
    /// <summary>Synchronized output (DEC mode 2026) is on: renderers keep showing the last frame until it ends (or
    /// <see cref="SyncTimeoutMs"/> passes).</summary>
    public bool SynchronizedOutput => _syncSince >= 0 && Environment.TickCount64 - _syncSince < SyncTimeoutMs;
    /// <summary>How long a synchronized update may hold the picture before it is shown anyway (xterm.js / kitty: 1 s).</summary>
    public int SyncTimeoutMs { get; set; } = 1000;
    private long _syncSince = -1;

    // ── charsets (G0..G3, 'B' = ASCII, '0' = DEC special graphics) ──
    private readonly byte[] _charset = { (byte)'B', (byte)'B', (byte)'B', (byte)'B' };
    private byte _gl;

    // ── titles, colours, links ──
    public string Title { get; private set; } = "";
    public string IconName { get; private set; } = "";
    private readonly Stack<string> _titleStack = new();
    /// <summary>Palette entries changed by OSC 4 (index → 0xRRGGBB); renderers apply them over their theme.</summary>
    public Dictionary<int, int> PaletteOverrides { get; } = new();
    /// <summary>OSC 10 / 11 / 12 overrides (0xRRGGBB) or null: the theme's.</summary>
    public int? ForegroundOverride
    {
        get; private set;
    }
    public int? BackgroundOverride
    {
        get; private set;
    }
    public int? CursorColorOverride
    {
        get; private set;
    }
    /// <summary>The theme colours the model answers OSC 4 / 10 / 11 / 12 queries with (a view sets them from its theme).</summary>
    public TerminalTheme Theme { get; set; } = TerminalTheme.Default;
    private readonly List<(string Uri, string Id)> _links = new() { ("", "") };
    private readonly Dictionary<string, int> _linkIds = new();
    /// <summary>Last working directory reported with OSC 7 (a <c>file://host/path</c> URL), or null.</summary>
    public string? WorkingDirectory
    {
        get; private set;
    }

    // ── grapheme clusters ──
    private readonly List<string> _clusters = new();
    private readonly Dictionary<string, int> _clusterIds = new(StringComparer.Ordinal);
    private int _lastCol = -1, _lastRow = -1;    // the cell the last printed character went into (for combining marks)
    private bool _joinNext;                      // after a ZWJ: the next character joins the cluster
    private int _lastPrinted = -1;               // REP

    // ── versions / viewport ──
    private long _ver = 1;
    /// <summary>Increases with every change of the screen, cursor or modes: renderers compare it with the last one drawn.</summary>
    public long ContentVersion { get; private set; } = 1;
    /// <summary>Lines the view is scrolled back from the bottom (0 = following the output). Output does not move a
    /// scrolled-back view (it stays on the same lines); typing scrolls to the bottom (the view does that).</summary>
    public int ViewportOffset
    {
        get => _viewport; set
        {
            int v = Math.Clamp(value, 0, Buffer.ScrollbackCount);
            if (v != _viewport)
            {
                _viewport = v;
                Touch();
            }
        }
    }
    private int _viewport;
    /// <summary>Size of a cell in pixels (a view sets it; XTWINOPS 14 / 16 reports and SGR-pixel mouse use it).</summary>
    public int CellPixelWidth { get; set; } = 8;
    public int CellPixelHeight { get; set; } = 16;

    // ── events ──
    /// <summary>Bytes for the program: encoded keys / paste / mouse / focus (from the view) and replies to queries.</summary>
    public event PtyDataHandler? Data;
    /// <summary>The model's size changed (<see cref="Resize"/>): resize the pty.</summary>
    public event Action<int, int>? Resized;
    /// <summary>Something visible changed (once per <see cref="Feed(ReadOnlySpan{byte})"/> call at most).</summary>
    public event Action? Changed;
    public event Action<string>? TitleChanged;
    public event Action? Bell;
    /// <summary>OSC 52 clipboard write (the text, decoded). Null handler = ignored.</summary>
    public event Action<string>? ClipboardWrite;
    /// <summary>OSC 9 / OSC 777 notify: (title, body).</summary>
    public event Action<string, string>? Notification;
    /// <summary>OSC 7 working directory (the URL as sent).</summary>
    public event Action<string>? WorkingDirectoryChanged;

    /// <summary>Lines of scrollback kept for the main screen.</summary>
    public int Scrollback
    {
        get => Main.MaxScrollback; set => Main.SetMaxScrollback(value);
    }
    /// <summary>Re-wrap the main screen's lines on resize (default true).</summary>
    public bool Reflow { get; set; } = true;

    public TerminalEmulator(int cols = 80, int rows = 24, int scrollback = 5000)
    {
        Cols = Math.Max(1, cols);
        Rows = Math.Max(1, rows);
        Main = new ScreenBuffer(Cols, Rows, scrollback, false);
        Alt = new ScreenBuffer(Cols, Rows, 0, true);
        Buffer = Main;
        _top = 0;
        _bottom = Rows - 1;
        ResetTabs();
    }

    // ── public API ──────────────────────────────────────────────────────────────

    /// <summary>Process output of the program (UTF-8 bytes, escape sequences).</summary>
    public void Feed(ReadOnlySpan<byte> data)
    {
        long v0 = ContentVersion;
        Parse(data);
        if (ContentVersion != v0)
            Changed?.Invoke();
    }

    /// <summary>Process text (encoded as UTF-8): how a game's own shell writes.</summary>
    public void Feed(string text)
    {
        int n = Encoding.UTF8.GetMaxByteCount(text.Length);
        byte[]? rented = null;
        Span<byte> buf = n <= 4096 ? stackalloc byte[n] : (rented = System.Buffers.ArrayPool<byte>.Shared.Rent(n));
        int len = Encoding.UTF8.GetBytes(text, buf);
        Feed(buf[..len]);
        if (rented != null)
            System.Buffers.ArrayPool<byte>.Shared.Return(rented);
    }

    /// <summary>Send bytes to the program as if typed (raises <see cref="Data"/>).</summary>
    public void Input(ReadOnlySpan<byte> bytes)
    {
        if (!bytes.IsEmpty)
            Data?.Invoke(bytes);
    }
    public void Input(string text)
    {
        if (text.Length > 0)
            Input(Encoding.UTF8.GetBytes(text));
    }

    /// <summary>Resize the screen (re-wraps the main screen when <see cref="Reflow"/>); raises <see cref="Resized"/>.</summary>
    public void Resize(int cols, int rows)
    {
        cols = Math.Max(1, cols);
        rows = Math.Max(1, rows);
        if (cols == Cols && rows == Rows)
            return;
        _ver++;
        bool alt = IsAltScreen;
        // the cursor follows its text on the buffer shown; the other buffer keeps its saved cursor
        var (mx, my) = Main.Resize(cols, rows, alt ? Main.Saved.X : _x, alt ? Main.Saved.Y : _y, Reflow, _ver, !alt && _wrapPending);
        bool wrapAfter = !alt && Main.ReflowPendingWrap;
        var (ax, ay) = Alt.Resize(cols, rows, alt ? _x : 0, alt ? _y : 0, false, _ver);
        if (alt)
        {
            _x = ax;
            _y = ay;
            Main.Saved.X = mx;
            Main.Saved.Y = my;
        }
        else
        {
            _x = mx;
            _y = my;
        }
        Main.Saved.X = Math.Min(Main.Saved.X, cols - 1);
        Main.Saved.Y = Math.Min(Main.Saved.Y, rows - 1);
        Alt.Saved.X = Math.Min(Alt.Saved.X, cols - 1);
        Alt.Saved.Y = Math.Min(Alt.Saved.Y, rows - 1);
        Cols = cols;
        Rows = rows;
        _top = 0;
        _bottom = rows - 1;
        _wrapPending = wrapAfter && AutoWrap;
        var tabs = new bool[cols];
        for (int i = 0; i < cols; i++)
            tabs[i] = i < _tabs.Length ? _tabs[i] : i % 8 == 0;
        _tabs = tabs;
        _viewport = Math.Min(_viewport, Buffer.ScrollbackCount);
        _lastCol = -1;
        Touch();
        Resized?.Invoke(cols, rows);
        Changed?.Invoke();
    }

    /// <summary>Text of a grapheme cluster stored in a cell (<see cref="Cell.Ch"/> ≥ <see cref="TermColor.ClusterBase"/>).</summary>
    public string ClusterText(int ch) => ch >= TermColor.ClusterBase && ch - TermColor.ClusterBase < _clusters.Count ? _clusters[ch - TermColor.ClusterBase] : "";

    /// <summary>The text of a cell's character ("" for an empty cell or the right half of a wide one).</summary>
    public string CellText(in Cell c) => c.Ch == 0 ? "" : c.Ch >= TermColor.ClusterBase ? ClusterText(c.Ch) : char.ConvertFromUtf32(c.Ch);

    /// <summary>OSC 8 hyperlink of a cell's link id (0 = none).</summary>
    public string? LinkUri(int id) => id > 0 && id < _links.Count ? _links[id].Uri : null;

    /// <summary>Text of screen row <paramref name="y"/> (trailing blanks trimmed).</summary>
    public string RowText(int y, bool trim = true) => LineText(Buffer[y], trim);

    /// <summary>Text of a line (wide characters once, clusters whole, empty cells as spaces).</summary>
    public string LineText(TermLine l, bool trim = true, int from = 0, int to = int.MaxValue)
    {
        var sb = new StringBuilder(l.Length);
        int end = Math.Min(to, trim ? l.TrimmedLength : l.Length);
        for (int x = Math.Max(0, from); x < end; x++)
        {
            ref var c = ref l.Cells[x];
            if (c.IsWideCont)
                continue;
            if (c.Ch == 0)
                sb.Append(' ');
            else if (c.Ch >= TermColor.ClusterBase)
                sb.Append(ClusterText(c.Ch));
            else if (c.Ch < 0x10000)
                sb.Append((char)c.Ch);
            else
                sb.Append(char.ConvertFromUtf32(c.Ch));
        }
        return sb.ToString();
    }

    /// <summary>The screen as text, one line per row (tests, screen dumps).</summary>
    public string ScreenText(bool trimLines = true)
    {
        var sb = new StringBuilder();
        for (int y = 0; y < Rows; y++)
        {
            if (y > 0)
                sb.Append('\n');
            sb.Append(RowText(y, trimLines));
        }
        return sb.ToString();
    }

    /// <summary>Every line (scrollback, then screen) as text, soft-wrapped lines joined.</summary>
    public string AllText()
    {
        var sb = new StringBuilder();
        var b = Buffer;
        for (int i = 0; i < b.LineCount; i++)
        {
            var l = b.Line(i);
            sb.Append(LineText(l, !l.Wrapped));
            if (!l.Wrapped && i < b.LineCount - 1)
                sb.Append('\n');
        }
        return sb.ToString();
    }

    /// <summary>The cell at screen (<paramref name="x"/>, <paramref name="y"/>).</summary>
    public ref Cell CellAt(int x, int y) => ref Buffer[y].Cells[x];

    /// <summary>Undo what a program may have left behind when it ended without cleaning up (killed, crashed): leave the
    /// alternate screen, show the cursor, stop mouse / focus reports, bracketed paste and synchronized output, normal cursor
    /// and keypad keys, autowrap on, origin mode and insert mode off, the whole screen as scroll region, default pen and cursor
    /// shape. The screen's content and the scrollback stay. A game's shell calls it when a program it started exits.</summary>
    public void ResetInputModes()
    {
        if (IsAltScreen)
            UseAltScreen(false, clear: false, saveRestore: true);
        CursorVisible = true;
        ApplicationCursorKeys = false;
        ApplicationKeypad = false;
        BracketedPaste = false;
        FocusEvents = false;
        MouseTracking = MouseTracking.None;
        MouseEncoding = MouseEncoding.Default;
        _syncSince = -1;
        AutoWrap = true;
        OriginMode = false;
        InsertMode = false;
        NewLineMode = false;
        ReverseVideo = false;
        BackarrowSendsBs = false;
        CursorShape = CursorShape.Block;
        CursorBlink = true;
        CursorStyleSet = false;
        _top = 0;
        _bottom = Rows - 1;
        _fg = _bg = _ul = 0;
        _flags = 0;
        _charset[0] = _charset[1] = _charset[2] = _charset[3] = (byte)'B';
        _gl = 0;
        ForceRedraw();
        Changed?.Invoke();
    }

    /// <summary>Full reset (RIS): modes, pen, screen; the scrollback is kept.</summary>
    public void Reset()
    {
        FullReset();
        Changed?.Invoke();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Touch() => ContentVersion++;

    private void Reply(string s)
    {
        if (Data == null)
            return;
        var b = Encoding.UTF8.GetBytes(s);
        Data.Invoke(b);
    }

    // ── parser (VT500) ──────────────────────────────────────────────────────────

    private enum PState : byte
    {
        Ground, Escape, EscInter, CsiEntry, CsiParam, CsiInter, CsiIgnore, DcsEntry, DcsParam, DcsInter, DcsPass, DcsIgnore, Osc, SosPmApc
    }
    private PState _st;
    private int _u8Need, _u8Cp, _u8Min;
    private const int MaxParams = 32;
    private readonly int[] _p = new int[MaxParams];
    private readonly bool[] _sub = new bool[MaxParams];   // param i is a ':' sub-parameter of the one before
    private int _pn;                                       // params in use (0 = none yet)
    private bool _pStarted;
    private char _prefix;                                  // '?', '>', '<', '=' (or 0)
    private readonly char[] _inter = new char[2];
    private int _interN;
    private readonly StringBuilder _str = new();          // OSC / DCS payload
    private char _dcsFinal;
    private bool _strTooLong;
    private const int MaxStringLength = 1 << 20;
    private bool _oscBel;                                  // the OSC ended with BEL (replies use the same terminator)

    private void Parse(ReadOnlySpan<byte> data)
    {
        int i = 0, n = data.Length;
        while (i < n)
        {
            if (_st == PState.Ground && _u8Need == 0)
            {
                int s = i;
                while (i < n && data[i] >= 0x20 && data[i] < 0x7F)
                    i++;
                if (i > s)
                    PrintAscii(data.Slice(s, i - s));
                if (i >= n)
                    break;
            }
            byte b = data[i++];
            if (_u8Need > 0)
            {
                if ((b & 0xC0) == 0x80)
                {
                    _u8Cp = (_u8Cp << 6) | (b & 0x3F);
                    if (--_u8Need == 0)
                    {
                        int cp = _u8Cp;
                        if (cp < _u8Min || cp > 0x10FFFF || (cp >= 0xD800 && cp <= 0xDFFF))
                            cp = 0xFFFD;
                        Codepoint(cp);
                    }
                    continue;
                }
                _u8Need = 0;
                Codepoint(0xFFFD);       // a truncated sequence; then this byte starts over
            }
            if (b < 0x80)
            {
                Codepoint(b);
                continue;
            }
            if ((b & 0xE0) == 0xC0)
            {
                _u8Need = 1;
                _u8Cp = b & 0x1F;
                _u8Min = 0x80;
            }
            else if ((b & 0xF0) == 0xE0)
            {
                _u8Need = 2;
                _u8Cp = b & 0x0F;
                _u8Min = 0x800;
            }
            else if ((b & 0xF8) == 0xF0)
            {
                _u8Need = 3;
                _u8Cp = b & 0x07;
                _u8Min = 0x10000;
            }
            else
                Codepoint(0xFFFD);
        }
    }

    private void Clear()
    {
        _pn = 0;
        _pStarted = false;
        _prefix = '\0';
        _interN = 0;
        _p[0] = -1;
        _sub[0] = false;
    }

    private void Collect(char c)
    {
        if (_interN < _inter.Length)
            _inter[_interN++] = c;
    }

    private void Param(int c)
    {
        if (!_pStarted)
        {
            _pStarted = true;
            _pn = 1;
            _p[0] = -1;
            _sub[0] = false;
        }
        if (c == ';' || c == ':')
        {
            if (_pn < MaxParams)
            {
                _p[_pn] = -1;
                _sub[_pn] = c == ':';
                _pn++;
            }
            return;
        }
        int d = c - '0';
        ref int v = ref _p[_pn - 1];
        v = v < 0 ? d : Math.Min(v * 10 + d, 1 << 30);
    }

    private void Codepoint(int c)
    {
        // "anywhere" transitions
        if (c == 0x1B)
        {
            LeaveString();
            _st = PState.Escape;
            Clear();
            return;
        }
        if (c == 0x18 || c == 0x1A)
        {
            LeaveString(cancel: true);
            _st = PState.Ground;
            if (c == 0x1A)
                Print('?');
            return;
        }
        switch (_st)
        {
            case PState.Ground:
                if (c < 0x20)
                    Execute(c);
                else if (c == 0x7F || (c >= 0x80 && c < 0xA0))
                {
                }
                else
                    Print(c);
                return;

            case PState.Escape:
                if (c < 0x20)
                {
                    Execute(c);
                    return;
                }
                if (c == 0x7F)
                    return;
                if (c >= 0x20 && c <= 0x2F)
                {
                    Collect((char)c);
                    _st = PState.EscInter;
                    return;
                }
                switch (c)
                {
                    case '[':
                        _st = PState.CsiEntry;
                        Clear();
                        return;
                    case ']':
                        _st = PState.Osc;
                        _str.Clear();
                        _strTooLong = false;
                        return;
                    case 'P':
                        _st = PState.DcsEntry;
                        Clear();
                        _str.Clear();
                        _strTooLong = false;
                        return;
                    case 'X' or '^' or '_':
                        _st = PState.SosPmApc;
                        return;
                }
                if (c >= 0x30 && c <= 0x7E)
                    EscDispatch((char)c);
                _st = PState.Ground;
                return;

            case PState.EscInter:
                if (c < 0x20)
                {
                    Execute(c);
                    return;
                }
                if (c >= 0x20 && c <= 0x2F)
                {
                    Collect((char)c);
                    return;
                }
                if (c >= 0x30 && c <= 0x7E)
                    EscDispatch((char)c);
                _st = PState.Ground;
                return;

            case PState.CsiEntry:
            case PState.CsiParam:
                if (c < 0x20)
                {
                    Execute(c);
                    return;
                }
                if ((c >= '0' && c <= '9') || c == ';' || c == ':')
                {
                    Param(c);
                    _st = PState.CsiParam;
                    return;
                }
                if (c >= 0x3C && c <= 0x3F)
                {
                    if (_st == PState.CsiEntry)
                    {
                        _prefix = (char)c;
                        _st = PState.CsiParam;
                    }
                    else
                        _st = PState.CsiIgnore;
                    return;
                }
                if (c >= 0x20 && c <= 0x2F)
                {
                    Collect((char)c);
                    _st = PState.CsiInter;
                    return;
                }
                if (c >= 0x40 && c <= 0x7E)
                {
                    CsiDispatch((char)c);
                    _st = PState.Ground;
                    return;
                }
                if (c == 0x7F)
                    return;
                _st = PState.CsiIgnore;
                return;

            case PState.CsiInter:
                if (c < 0x20)
                {
                    Execute(c);
                    return;
                }
                if (c >= 0x20 && c <= 0x2F)
                {
                    Collect((char)c);
                    return;
                }
                if (c >= 0x30 && c <= 0x3F)
                {
                    _st = PState.CsiIgnore;
                    return;
                }
                if (c >= 0x40 && c <= 0x7E)
                {
                    CsiDispatch((char)c);
                    _st = PState.Ground;
                    return;
                }
                return;

            case PState.CsiIgnore:
                if (c < 0x20)
                {
                    Execute(c);
                    return;
                }
                if (c >= 0x40 && c <= 0x7E)
                    _st = PState.Ground;
                return;

            case PState.DcsEntry:
            case PState.DcsParam:
                if (c < 0x20 || c == 0x7F)
                    return;
                if ((c >= '0' && c <= '9') || c == ';' || c == ':')
                {
                    Param(c);
                    _st = PState.DcsParam;
                    return;
                }
                if (c >= 0x3C && c <= 0x3F)
                {
                    if (_st == PState.DcsEntry)
                    {
                        _prefix = (char)c;
                        _st = PState.DcsParam;
                    }
                    else
                        _st = PState.DcsIgnore;
                    return;
                }
                if (c >= 0x20 && c <= 0x2F)
                {
                    Collect((char)c);
                    _st = PState.DcsInter;
                    return;
                }
                if (c >= 0x40 && c <= 0x7E)
                {
                    _dcsFinal = (char)c;
                    _str.Clear();
                    _st = PState.DcsPass;
                    return;
                }
                _st = PState.DcsIgnore;
                return;

            case PState.DcsInter:
                if (c < 0x20 || c == 0x7F)
                    return;
                if (c >= 0x20 && c <= 0x2F)
                {
                    Collect((char)c);
                    return;
                }
                if (c >= 0x30 && c <= 0x3F)
                {
                    _st = PState.DcsIgnore;
                    return;
                }
                if (c >= 0x40 && c <= 0x7E)
                {
                    _dcsFinal = (char)c;
                    _str.Clear();
                    _st = PState.DcsPass;
                    return;
                }
                return;

            case PState.DcsPass:
                if (c == 0x7F)
                    return;
                if (c == 0x9C)
                {
                    LeaveString();
                    _st = PState.Ground;
                    return;
                }
                AppendString(c);
                return;

            case PState.DcsIgnore:
            case PState.SosPmApc:
                if (c == 0x9C)
                    _st = PState.Ground;
                return;

            case PState.Osc:
                if (c == 0x07)
                {
                    _oscBel = true;
                    OscDispatch();
                    _st = PState.Ground;
                    _oscBel = false;
                    return;
                }
                if (c == 0x9C)
                {
                    OscDispatch();
                    _st = PState.Ground;
                    return;
                }
                if (c < 0x20)
                    return;
                AppendString(c);
                return;
        }
    }

    private void AppendString(int c)
    {
        if (_strTooLong)
            return;
        if (_str.Length >= MaxStringLength)
        {
            _strTooLong = true;
            return;
        }
        if (c < 0x10000)
            _str.Append((char)c);
        else
            _str.Append(char.ConvertFromUtf32(c));
    }

    /// <summary>ESC / CAN / SUB inside a string: an OSC ends (ESC \ is its terminator), a DCS unhooks.</summary>
    private void LeaveString(bool cancel = false)
    {
        if (_st == PState.Osc)
        {
            if (!cancel)
                OscDispatch();
        }
        else if (_st == PState.DcsPass)
        {
            if (!cancel)
                DcsDispatch();
        }
        else
            return;
        _st = PState.Ground;
    }

    /// <summary>Param <paramref name="i"/> or <paramref name="def"/> when missing / empty (0 counts as default when
    /// <paramref name="zeroIsDefault"/>, as for cursor movement).</summary>
    private int P(int i, int def, bool zeroIsDefault = true)
    {
        if (i >= _pn)
            return def;
        int v = _p[i];
        if (v < 0 || (zeroIsDefault && v == 0))
            return def;
        return v;
    }
}
