using System.Text;
using BdvEngine.Terminal;
using static BdvEngine.Dom.DOM;
using Event = BdvEngine.Three.Event;

namespace BdvEngine.Dom.Components;

// [lx-term] <TerminalView>: an xterm-compatible terminal in any element sized by CSS.
//
//   var term = new TerminalEmulator();
//   var pty = Pty.Spawn(new PtyOptions { File = "zsh", Args = ["-f"] });
//   pty.Data += d => term.Feed(d);  term.Data += d => pty.Write(d);  term.Resized += (c, r) => pty.Resize(c, r);
//   C(TerminalView, new TerminalViewProps { Terminal = term, Class = "my-term", FontSize = 13, AutoFocus = true })
//
// The element is a focusable <div class="bdv-term"> holding a GPU <canvas> (TerminalRenderer draws the model into its
// drawing buffer at device resolution, the ancestors' CSS transforms included). Columns × rows follow the element's box
// and the font (TerminalEmulator.Resize → its Resized event → the pty). Keyboard → TerminalEmulator.EncodeKey / typed text,
// mouse → selection (drag, double-click word, triple-click line, Alt-drag block, Shift-click extend) or mouse reports when
// the program asked (Shift bypasses), wheel → scrollback / reports / arrow keys on the alternate screen; Cmd+C / Ctrl+Shift+C
// copy, Cmd+V / Ctrl+Shift+V / Shift+Insert / middle click paste (bracketed when enabled); Shift+PageUp/PageDown scroll.
// Docs: docs/native/terminal.md.

/// <summary>Props of <see cref="Html.TerminalView"/>.</summary>
public sealed class TerminalViewProps
{
    /// <summary>The model to show (required). The view resizes it to fit and feeds it the user's input.</summary>
    public TerminalEmulator Terminal { get; set; } = null!;
    public string? Class
    {
        get; set;
    }
    public StyleMap? Style
    {
        get; set;
    }
    public TerminalTheme? Theme
    {
        get; set;
    }
    /// <summary>CSS font-family list (monospace).</summary>
    public string FontFamily { get; set; } = "Menlo, 'DejaVu Sans Mono', 'IBM Plex Mono', monospace";
    /// <summary>Font size in CSS px.</summary>
    public double FontSize { get; set; } = 13;
    /// <summary>Line height as a multiple of the font's height.</summary>
    public double LineHeight { get; set; } = 1.0;
    /// <summary>Space around the grid (CSS px).</summary>
    public double Padding { get; set; } = 4;
    /// <summary>Cursor shape / blink unless the program sets one (DECSCUSR).</summary>
    public CursorShape CursorShape { get; set; } = CursorShape.Block;
    public bool CursorBlink { get; set; } = true;
    /// <summary>Take keyboard focus when mounted.</summary>
    public bool AutoFocus
    {
        get; set;
    }
    /// <summary>Copy the selection to the clipboard as soon as it is made (X11 style).</summary>
    public bool CopyOnSelect
    {
        get; set;
    }
    /// <summary>Let programs set the clipboard with OSC 52 (default true; reading is never allowed).</summary>
    public bool AllowClipboardWrite { get; set; } = true;
    /// <summary>The grid size changed (after <see cref="TerminalEmulator.Resize"/>).</summary>
    public Action<int, int>? OnResize
    {
        get; set;
    }
    public Action<bool>? OnFocusChange
    {
        get; set;
    }
    /// <summary>Called first for every keydown: return true to take the key (the terminal ignores it).</summary>
    public Func<KeyboardEvent, bool>? OnKey
    {
        get; set;
    }
    /// <summary>Cmd / Ctrl + click on an OSC 8 hyperlink (or a plain http(s) URL in the text).</summary>
    public Action<string>? OnLinkClick
    {
        get; set;
    }
    /// <summary>Receives the view's handle (focus, copy / paste, selection, scrolling, renderer stats).</summary>
    public Ref<TerminalViewHandle>? Handle
    {
        get; set;
    }
}

/// <summary>Imperative access to a mounted <see cref="Html.TerminalView"/>.</summary>
public sealed class TerminalViewHandle
{
    internal TerminalViewController Ctl;
    internal TerminalViewHandle(TerminalViewController c)
    {
        Ctl = c;
    }
    public TerminalEmulator Terminal => Ctl.Term;
    public TerminalRenderer Renderer => Ctl.Renderer;
    public HTMLElement Element => Ctl.Host;
    public bool Focused => Ctl.Focused;
    public void Focus() => Ctl.Host.focus();
    public void Blur() => Ctl.Host.blur();
    public bool HasSelection => Ctl.Selection is { IsEmpty: false };
    public TerminalSelection? Selection
    {
        get => Ctl.Selection; set
        {
            Ctl.Selection = value;
            Ctl.Schedule();
        }
    }
    public string SelectionText => Ctl.SelectionText();
    public void Copy() => Ctl.Copy();
    /// <summary>Paste text (default: the clipboard) as the user would.</summary>
    public void Paste(string? text = null) => Ctl.PasteText(text ?? BdvEngine.Gui.Clipboard.GetText() ?? "");
    public void SelectAll() => Ctl.SelectAll();
    public void ClearSelection()
    {
        Ctl.Selection = null;
        Ctl.Schedule();
    }
    public void ScrollToBottom()
    {
        Ctl.Term.ViewportOffset = 0;
        Ctl.Schedule();
    }
    public void ScrollLines(int n)
    {
        Ctl.Term.ViewportOffset -= n;
        Ctl.Schedule();
    }
    /// <summary>Redraw now (normally automatic).</summary>
    public void Refresh()
    {
        Ctl.Renderer.Invalidate();
        Ctl.Schedule();
    }
    /// <summary>Device pixels per CSS pixel the view renders at (window scale × ancestor transforms).</summary>
    public double Scale => Ctl.DevScale;
}

public static partial class Html
{
    /// <summary>An xterm-compatible terminal view (see <see cref="TerminalViewProps"/>, docs/native/terminal.md).</summary>
    public static VNode? TerminalView(TerminalViewProps p)
    {
        var host = Hooks.UseRef<HTMLElement>();
        var canvas = Hooks.UseRef<HTMLCanvasElement>();
        var ctl = Hooks.UseRef<TerminalViewController>();
        Hooks.UseLayoutEffect(() =>
        {
            var c = new TerminalViewController(host.Current!, canvas.Current!, p);
            ctl.Current = c;
            return () => { c.Dispose(); ctl.Current = null; };
        }, []);
        Hooks.UseLayoutEffect(() => { ctl.Current?.SetProps(p); });
        return Div(new()
        {
            Ref = host,
            Class = "bdv-term" + (p.Class != null ? " " + p.Class : ""),
            TabIndex = 0,
            Style = p.Style
        },
            Canvas(new()
            {
                Ref = canvas,
                Class = "bdv-term-canvas"
            }));
    }
}

/// <summary>The view's machinery (one per mounted TerminalView).</summary>
internal sealed class TerminalViewController : IDisposable
{
    public readonly HTMLElement Host;
    private readonly HTMLCanvasElement _canvas;
    private GpuCanvasContext? _gpu;
    public readonly TerminalRenderer Renderer = new();
    public TerminalEmulator Term;
    private TerminalViewProps _p;
    private readonly TerminalViewHandle _handle;
    private readonly ResizeObserver _ro;
    private bool _rafPending, _disposed;
    private int? _blinkTimer;
    private bool _blinkOn = true;
    public bool Focused
    {
        get; private set;
    }
    public double DevScale { get; private set; } = 1;
    private int _bufW, _bufH;
    public TerminalSelection? Selection;
    private bool _selecting;
    private int _selMode;                  // 1 char, 2 word, 3 line
    private (long line, int col) _selAnchor;
    private int _mouseButton = -1;         // button held while reporting
    private double _wheelAcc;
    private readonly Action _scheduleAction;
    private readonly Action<double> _frame;
    private readonly Action _onWindowResize;

    private static bool _cssInstalled;

    public TerminalViewController(HTMLElement host, HTMLCanvasElement canvas, TerminalViewProps p)
    {
        Host = host;
        _canvas = canvas;
        _p = p;
        Term = p.Terminal ?? throw new ArgumentException("TerminalViewProps.Terminal is required");
        _handle = new TerminalViewHandle(this);
        InputDispatcher.KeyboardSinks.Add(host);   // focused, it takes the keyboard like a text field (DOM.wantsKeyboard)
        _scheduleAction = Schedule;
        _frame = _ => Frame();
        _onWindowResize = Schedule;
        InstallCss();
        Hook(Term);
        host.addEventListener<KeyboardEvent>("keydown", OnKeyDown);
        host.addEventListener<KeyboardEvent>("keypress", OnKeyPress);
        host.addEventListener<FocusEvent>("focus", _ => SetFocused(true));
        host.addEventListener<FocusEvent>("blur", _ => SetFocused(false));
        host.addEventListener<MouseEvent>("mousedown", OnMouseDown);
        host.addEventListener<MouseEvent>("mousemove", OnMouseMove);
        host.addEventListener<MouseEvent>("mouseup", OnMouseUp);
        host.addEventListener<WheelEvent>("wheel", OnWheel);
        host.addEventListener<MouseEvent>("contextmenu", e => e.preventDefault());
        window.addEventListener("resize", _onWindowResize);
        _ro = new ResizeObserver(_scheduleAction);
        _ro.observe(host);
        if (p.Handle != null)
            p.Handle.Current = _handle;
        ApplyProps();
        if (p.AutoFocus)
            host.focus();
        Schedule();
    }

    private static void InstallCss()
    {
        if (_cssInstalled && document.querySelector("style[data-bdv-term]") != null)
            return;
        _cssInstalled = true;
        var st = document.createElement("style");
        st.setAttribute("data-bdv-term", "");
        st.textContent = """
            .bdv-term { position: relative; overflow: hidden; outline: none; user-select: none; cursor: text; min-width: 0; min-height: 0; }
            .bdv-term > .bdv-term-canvas { position: absolute; left: 0; top: 0; display: block; image-rendering: pixelated; pointer-events: none; }
            """;
        var head = document.head;
        if (head.firstChild != null)
            head.insertBefore(st, head.firstChild);
        else
            head.appendChild(st);
    }

    private void Hook(TerminalEmulator t)
    {
        t.Changed += _scheduleAction;
        t.ClipboardWrite += OnClipboardWrite;
    }
    private void Unhook(TerminalEmulator t)
    {
        t.Changed -= _scheduleAction;
        t.ClipboardWrite -= OnClipboardWrite;
    }
    private void OnClipboardWrite(string s)
    {
        if (_p.AllowClipboardWrite)
            BdvEngine.Gui.Clipboard.SetText(s);
    }

    public void SetProps(TerminalViewProps p)
    {
        if (_disposed)
            return;
        if (!ReferenceEquals(p.Terminal, Term) && p.Terminal != null)
        {
            Unhook(Term);
            Term = p.Terminal;
            Hook(Term);
            Selection = null;
            Renderer.Invalidate();
        }
        _p = p;
        if (p.Handle != null)
            p.Handle.Current = _handle;
        ApplyProps();
        Schedule();
    }

    private void ApplyProps()
    {
        var theme = _p.Theme ?? TerminalTheme.Default;
        Renderer.Theme = theme;
        Term.Theme = theme;
        // the element's own background shows the theme's (covers sub-cell slack at the edges while resizing)
        Host.style.backgroundColor = theme.BackgroundAlpha >= 1 ? TerminalTheme.Css(theme.Background) : "transparent";
    }

    // ── frames ──────────────────────────────────────────────────────────────────

    public void Schedule()
    {
        if (_rafPending || _disposed)
            return;
        _rafPending = true;
        requestAnimationFrame(_frame);
    }

    private void Frame()
    {
        _rafPending = false;
        if (_disposed || !Host.isConnected)
            return;
        if (!Measure())
            return;
        if (Term.SynchronizedOutput)
        {
            Schedule();
            return;
        }   // keep the last frame until the update is complete
        _gpu ??= _canvas.getGpuContext();
        var st = new TerminalRenderState
        {
            Focused = Focused,
            CursorOn = _blinkOn || !BlinkWanted,
            DefaultCursorShape = _p.CursorShape,
            Selection = Selection,
        };
        Renderer.Render(Term, _gpu.target, st);
    }

    /// <summary>Size the drawing buffer to the element in device pixels and the grid to the font; false while not laid out.</summary>
    private bool Measure()
    {
        double cw = Host.clientWidth, ch = Host.clientHeight;
        if (cw < 1 || ch < 1)
            return false;
        var r = Host.getBoundingClientRect();
        double ow = Host.offsetWidth;
        double k = ow > 0 && r.width > 0 ? r.width / ow : 1;
        double s = k * devicePixelRatio;
        if (s <= 0 || double.IsNaN(s))
            s = 1;
        DevScale = s;
        int bw = Math.Max(1, (int)Math.Floor(cw * s + 1e-6)), bh = Math.Max(1, (int)Math.Floor(ch * s + 1e-6));
        Renderer.SetFont(_p.FontFamily, _p.FontSize * s, _p.LineHeight);
        Renderer.PadX = Renderer.PadY = (int)Math.Round(_p.Padding * s);
        if (bw != _bufW || bh != _bufH)
        {
            _bufW = bw;
            _bufH = bh;
            _canvas.width = bw;
            _canvas.height = bh;
            _canvas.style.width = Css(bw / s);
            _canvas.style.height = Css(bh / s);
            Renderer.Invalidate();
        }
        var (cols, rows) = Renderer.GridSize(bw, bh);
        Term.CellPixelWidth = Renderer.CellWidth;
        Term.CellPixelHeight = Renderer.CellHeight;
        if (cols != Term.Cols || rows != Term.Rows)
        {
            Term.Resize(cols, rows);
            Selection = null;
            _p.OnResize?.Invoke(cols, rows);
        }
        return true;
    }

    private static string Css(double v) => v.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture) + "px";

    // ── focus & blink ───────────────────────────────────────────────────────────

    private bool BlinkWanted => Term.CursorStyleSet ? Term.CursorBlink : _p.CursorBlink;

    private void SetFocused(bool f)
    {
        if (Focused == f)
            return;
        Focused = f;
        Term.FocusChanged(f);
        _p.OnFocusChange?.Invoke(f);
        RestartBlink();
        Schedule();
    }

    private void RestartBlink()
    {
        _blinkOn = true;
        if (_blinkTimer != null)
        {
            clearInterval(_blinkTimer);
            _blinkTimer = null;
        }
        if (Focused && BlinkWanted)
            _blinkTimer = setInterval(() => { if (!BlinkWanted) { _blinkOn = true; return; } _blinkOn = !_blinkOn; Schedule(); }, 530);
    }

    // ── keyboard ────────────────────────────────────────────────────────────────

    private static readonly bool Mac = OperatingSystem.IsMacOS();

    private void OnKeyDown(KeyboardEvent e)
    {
        if (_p.OnKey?.Invoke(e) == true)
        {
            e.preventDefault();
            return;
        }
        string k = e.key;
        bool copyCombo = (Mac && e.metaKey && !e.ctrlKey && (k is "c" or "C")) || (e.ctrlKey && e.shiftKey && (k is "c" or "C"));
        bool pasteCombo = (Mac && e.metaKey && !e.ctrlKey && (k is "v" or "V")) || (e.ctrlKey && e.shiftKey && (k is "v" or "V")) || (e.shiftKey && k == "Insert");
        if (copyCombo)
        {
            if (Selection is { IsEmpty: false })
                Copy();
            e.preventDefault();
            return;
        }
        if (pasteCombo)
        {
            PasteText(BdvEngine.Gui.Clipboard.GetText() ?? "");
            e.preventDefault();
            return;
        }
        if (Mac && e.metaKey && (k is "a" or "A"))
        {
            SelectAll();
            e.preventDefault();
            return;
        }
        if (e.shiftKey && !e.ctrlKey && !e.altKey && !e.metaKey && !Term.IsAltScreen && (k is "PageUp" or "PageDown"))
        {
            Term.ViewportOffset += (k == "PageUp" ? 1 : -1) * Math.Max(1, Term.Rows - 1);
            Schedule();
            e.preventDefault();
            return;
        }
        var s = Term.EncodeKey(k, e.code, e.shiftKey, e.ctrlKey, e.altKey, e.metaKey, e.location);
        if (s == null)
            return;                                   // text comes as keypress; Cmd shortcuts belong to the host
        e.preventDefault();
        e.stopPropagation();
        SendInput(s);
    }

    private void OnKeyPress(KeyboardEvent e)
    {
        if (e.ctrlKey || e.metaKey)
            return;
        string k = e.key;
        if (k.Length == 0 || k.Length > 2 || k[0] < 0x20 || k == "\x7f")
            return;
        e.preventDefault();
        e.stopPropagation();
        SendInput(k);
    }

    private void SendInput(string s)
    {
        if (Term.ViewportOffset != 0)
        {
            Term.ViewportOffset = 0;
        }
        _blinkOn = true;
        if (_blinkTimer != null)
            RestartBlink();
        Term.Input(s);
        Schedule();
    }

    // ── clipboard ───────────────────────────────────────────────────────────────

    public void Copy()
    {
        var t = SelectionText();
        if (t.Length > 0)
            BdvEngine.Gui.Clipboard.SetText(t);
    }

    public void PasteText(string text)
    {
        if (text.Length == 0)
            return;
        Term.ViewportOffset = 0;
        Term.Paste(text);
        Schedule();
    }

    public void SelectAll()
    {
        var b = Term.Buffer;
        Selection = new TerminalSelection { StartLine = b.Trimmed, StartCol = 0, EndLine = b.Trimmed + b.LineCount - 1, EndCol = Term.Cols };
        Schedule();
    }

    /// <summary>The selected text: trailing blanks trimmed per line, soft-wrapped lines joined.</summary>
    public string SelectionText()
    {
        if (Selection is not { IsEmpty: false } s0)
            return "";
        var s = s0.Normalized();
        var b = Term.Buffer;
        var sb = new StringBuilder();
        long first = Math.Max(s.StartLine, b.Trimmed), last = Math.Min(s.EndLine, b.Trimmed + b.LineCount - 1);
        for (long al = first; al <= last; al++)
        {
            var line = b.Line((int)(al - b.Trimmed));
            int c0 = s.Block ? Math.Min(s.StartCol, s.EndCol) : al == s.StartLine ? s.StartCol : 0;
            int c1 = s.Block ? Math.Max(s.StartCol, s.EndCol) : al == s.EndLine ? s.EndCol : line.Length;
            string text = Term.LineText(line, trim: false, c0, c1);
            bool joinNext = !s.Block && line.Wrapped && al < last;
            sb.Append(joinNext ? text : text.TrimEnd(' '));
            if (al < last && !joinNext)
                sb.Append('\n');
        }
        return sb.ToString();
    }

    // ── mouse ───────────────────────────────────────────────────────────────────

    /// <summary>Event → (col, row on screen, device px x, y in the buffer), unclamped.</summary>
    private (int col, int row, double px, double py) Locate(MouseEvent e)
    {
        var r = Host.getBoundingClientRect();
        // client px → device px of the drawing buffer (the box may be scaled by ancestors' transforms)
        double px = (e.clientX - r.left) * (r.width > 0 ? Host.clientWidth * DevScale / r.width : 1);
        double py = (e.clientY - r.top) * (r.height > 0 ? Host.clientHeight * DevScale / r.height : 1);
        var (c, row) = Renderer.CellAt(px, py);
        return (c, row, px, py);
    }

    private bool Reporting(MouseEvent e) => Term.MouseTracking != MouseTracking.None && !e.shiftKey;

    private (long line, int col) Abs(int col, int row)
    {
        var b = Term.Buffer;
        long top = b.Trimmed + b.ScrollbackCount - Term.ViewportOffset;
        return (top + Math.Clamp(row, 0, Term.Rows - 1), Math.Clamp(col, 0, Term.Cols));
    }

    private void OnMouseDown(MouseEvent e)
    {
        e.preventDefault();
        if (!Focused)
            Host.focus();
        var (col, row, px, py) = Locate(e);
        if (Reporting(e))
        {
            Term.MouseReport(MouseAction.Press, e.button, Math.Clamp(col, 0, Term.Cols - 1), Math.Clamp(row, 0, Term.Rows - 1), e.shiftKey, e.altKey, e.ctrlKey, (int)px, (int)py);
            _mouseButton = e.button;
            Host.setPointerCapture(1);
            return;
        }
        if (e.button == 1)
        {
            PasteText(BdvEngine.Gui.Clipboard.GetText() ?? "");
            return;
        }
        if (e.button != 0)
            return;
        if ((e.metaKey || e.ctrlKey) && LinkAt(col, row) is { } link)
        {
            _p.OnLinkClick?.Invoke(link);
            return;
        }
        var a = Abs(col, row);
        int detail = Math.Max(1, e.detail);
        _selMode = detail >= 3 ? 3 : detail == 2 ? 2 : 1;
        if (e.shiftKey && Selection is { } cur && _selMode == 1)
        {
            Selection = cur with
            {
                EndLine = a.line,
                EndCol = a.col
            };
        }
        else
        {
            _selAnchor = a;
            Selection = new TerminalSelection { StartLine = a.line, StartCol = a.col, EndLine = a.line, EndCol = a.col, Block = e.altKey };
            if (_selMode > 1)
                ExpandSelection(a, a);
        }
        _selecting = true;
        Host.setPointerCapture(1);
        Schedule();
    }

    private void OnMouseMove(MouseEvent e)
    {
        var (col, row, px, py) = Locate(e);
        if (_mouseButton >= 0 || (Term.MouseTracking == MouseTracking.AnyEvent && !e.shiftKey && !_selecting))
        {
            if (Term.MouseTracking is MouseTracking.ButtonEvent or MouseTracking.AnyEvent)
            {
                var cell = (Math.Clamp(col, 0, Term.Cols - 1), Math.Clamp(row, 0, Term.Rows - 1));
                if (cell != _lastMoveCell)
                {
                    _lastMoveCell = cell;
                    Term.MouseReport(MouseAction.Move, _mouseButton, cell.Item1, cell.Item2, e.shiftKey, e.altKey, e.ctrlKey, (int)px, (int)py);
                }
            }
            return;
        }
        if (!_selecting)
            return;
        // dragging past the top / bottom scrolls the scrollback
        if (row < 0 && !Term.IsAltScreen)
            Term.ViewportOffset += 1;
        else if (row >= Term.Rows && Term.ViewportOffset > 0)
            Term.ViewportOffset -= 1;
        var h = Abs(col, row);
        if (_selMode == 1)
        {
            if (Selection is { } s)
                Selection = s with
                {
                    EndLine = h.line,
                    EndCol = h.col
                };
        }
        else
            ExpandSelection(_selAnchor, h);
        Schedule();
    }
    private (int, int) _lastMoveCell = (-1, -1);

    private void OnMouseUp(MouseEvent e)
    {
        if (_mouseButton >= 0)
        {
            var (col, row, px, py) = Locate(e);
            Term.MouseReport(MouseAction.Release, _mouseButton, Math.Clamp(col, 0, Term.Cols - 1), Math.Clamp(row, 0, Term.Rows - 1), e.shiftKey, e.altKey, e.ctrlKey, (int)px, (int)py);
            _mouseButton = -1;
            Host.releasePointerCapture(1);
            return;
        }
        if (!_selecting)
            return;
        _selecting = false;
        Host.releasePointerCapture(1);
        if (Selection is { IsEmpty: true })
            Selection = null;
        else if (_p.CopyOnSelect)
            Copy();
        Schedule();
    }

    private void ExpandSelection((long line, int col) a, (long line, int col) b)
    {
        bool fwd = a.line < b.line || (a.line == b.line && a.col <= b.col);
        var (s, e) = fwd ? (a, b) : (b, a);
        if (_selMode == 3)
        {
            // whole logical lines (soft wraps followed)
            var buf = Term.Buffer;
            long sl = s.line, el = e.line;
            while (sl > buf.Trimmed && LineAt(sl - 1)?.Wrapped == true)
                sl--;
            while (LineAt(el)?.Wrapped == true && el < buf.Trimmed + buf.LineCount - 1)
                el++;
            Selection = new TerminalSelection { StartLine = sl, StartCol = 0, EndLine = el, EndCol = Term.Cols };
            return;
        }
        int ws = WordStart(s.line, s.col), we = WordEnd(e.line, e.col);
        Selection = new TerminalSelection { StartLine = s.line, StartCol = ws, EndLine = e.line, EndCol = we };
    }

    private TermLine? LineAt(long abs)
    {
        var b = Term.Buffer;
        long i = abs - b.Trimmed;
        return i >= 0 && i < b.LineCount ? b.Line((int)i) : null;
    }

    private const string WordSeparators = " \t()[]{}'\"`,;<>|│";
    private bool IsWordCell(TermLine l, int x)
    {
        if (x < 0 || x >= l.Length)
            return false;
        var c = l.Cells[x];
        if (c.IsWideCont)
            return x > 0 && IsWordCell(l, x - 1);
        if (c.Ch == 0)
            return false;
        if (c.Ch >= TermColor.ClusterBase || c.Ch > 0xFFFF)
            return true;
        return WordSeparators.IndexOf((char)c.Ch) < 0;
    }
    private int WordStart(long line, int col)
    {
        var l = LineAt(line);
        if (l == null)
            return col;
        col = Math.Min(col, l.Length - 1);
        if (!IsWordCell(l, col))
            return col;
        while (col > 0 && IsWordCell(l, col - 1))
            col--;
        return col;
    }
    private int WordEnd(long line, int col)
    {
        var l = LineAt(line);
        if (l == null)
            return col;
        col = Math.Min(col, l.Length - 1);
        if (!IsWordCell(l, col))
            return col + 1;
        while (col < l.Length && IsWordCell(l, col))
            col++;
        return col;
    }

    private string? LinkAt(int col, int row)
    {
        if (row < 0 || row >= Term.Rows || col < 0 || col >= Term.Cols)
            return null;
        var l = LineAt(Abs(col, row).line);
        if (l == null)
            return null;
        int id = l.Cells[col].LinkId;
        if (id > 0)
            return Term.LinkUri(id);
        // a plain URL under the pointer
        string text = Term.LineText(l, trim: false);
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(text, @"https?://[^\s'""<>()\[\]{}│]+"))
            if (col >= m.Index && col < m.Index + m.Length)
                return m.Value;
        return null;
    }

    private void OnWheel(WheelEvent e)
    {
        e.preventDefault();
        e.stopPropagation();
        // a wheel notch (Chrome: 100 px) = 3 lines, like xterm / VTE; trackpads scroll in proportion
        double lines = e.deltaMode switch
        {
            1 => e.deltaY,
            2 => e.deltaY * Term.Rows,
            _ => e.deltaY * 3 / 100
        };
        _wheelAcc += lines;
        int n = (int)Math.Truncate(_wheelAcc);
        if (n == 0)
            return;
        _wheelAcc -= n;
        if (Reporting(e))
        {
            var (col, row, px, py) = Locate(e);
            for (int i = 0; i < Math.Min(Math.Abs(n), 10); i++)
                Term.MouseReport(n < 0 ? MouseAction.WheelUp : MouseAction.WheelDown, 0, Math.Clamp(col, 0, Term.Cols - 1), Math.Clamp(row, 0, Term.Rows - 1), e.shiftKey, e.altKey, e.ctrlKey, (int)px, (int)py);
            return;
        }
        if (Term.IsAltScreen)
        {
            if (Term.AlternateScroll)
            {
                string key = Term.EncodeKey(n < 0 ? "ArrowUp" : "ArrowDown", "", false, false, false, false)!;
                var sb = new StringBuilder();
                for (int i = 0; i < Math.Min(Math.Abs(n), 30); i++)
                    sb.Append(key);
                Term.Input(sb.ToString());
            }
            return;
        }
        Term.ViewportOffset -= n;
        Schedule();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        InputDispatcher.KeyboardSinks.Remove(Host);
        Unhook(Term);
        _ro.disconnect();
        window.removeEventListener("resize", _onWindowResize);
        if (_blinkTimer != null)
            clearInterval(_blinkTimer);
        Renderer.Dispose();
        _gpu?.Dispose();
    }
}
