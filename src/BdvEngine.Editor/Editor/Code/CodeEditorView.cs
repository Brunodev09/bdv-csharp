// [editor-save] The code editor widget: docs/EDITOR.md "The code editor".
using System.Numerics;
using System.Text;
using System.Text.Json.Nodes;
using ImGuiNET;

namespace BdvEngine.Editor;

/// <summary>
/// Draws a <see cref="CodeBuffer"/> and edits it: line numbers, highlighting, the selection, find matches, error and warning
/// squiggles (with gutter marks), a blinking caret; mouse (click, drag, double-click word, triple-click line, Shift+click,
/// Ctrl/Cmd+click definition, hover tooltips) and keyboard (typing, navigation, clipboard, undo/redo, indent, comment, move
/// and duplicate lines); completion (after <c>.</c>, while typing a name, Ctrl+Space) and signature help (after <c>(</c> and
/// <c>,</c>). Owned by the Source panel; one view draws whichever buffer is active.
/// </summary>
internal sealed class CodeEditorView
{
    private readonly EditorShell _s;
    private readonly SourcePanel _panel;
    public CodeEditorView(EditorShell s, SourcePanel panel)
    {
        _s = s;
        _panel = panel;
    }

    /// <summary>The code area has the keyboard (the shell leaves Ctrl+Z / Ctrl+S / … to it this frame).</summary>
    public bool Focused
    {
        get; private set;
    }
    private bool _focusNext;
    public void FocusNextFrame() => _focusNext = true;

    private float _cw = 7, _lh = 16, _gutter = 40;
    private Vector2 _origin, _viewPos, _viewSize;
    private double _blinkStart;
    private bool _dragging;
    private (int Line, int Col, double Since) _hover;

    // ── completion ──
    private sealed class Completion
    {
        public int Line, StartCol;
        public List<JsonObject> All = new();
        public List<JsonObject> Shown = new();
        public int Sel;
        public bool Member;
        public Task<JsonObject>? Pending;
        public bool Explicit;
    }
    private Completion? _comp;
    private Task<JsonObject>? _compTask;
    private (int Line, int Col, bool Explicit) _compReq;

    // ── signature help ──
    private Task<JsonObject>? _sigTask;
    private JsonObject? _sig;
    private TextPos _sigAt;
    private double _sigCheck;

    public bool CompletionOpen => _comp != null && _comp.Shown.Count > 0;
    public IReadOnlyList<string> CompletionLabels => _comp?.Shown.Select(i => i["label"]!.ToString()).ToList() ?? new List<string>();
    public JsonObject? SignatureShown => _sig;

    public void ClosePopups()
    {
        _comp = null;
        _compTask = null;
        _sig = null;
        _sigTask = null;
    }

    // ═════════════════════════════════════════════════════════════════════
    //  draw
    // ═════════════════════════════════════════════════════════════════════

    public void Draw(CodeBuffer b, Vector2 size, int targetLine, IReadOnlyList<(int Start, int Len)>? _ = null)
    {
        ImGui.PushFont(EditorTheme.Or(EditorTheme.MonoFont));
        _cw = ImGui.CalcTextSize("MMMMMMMMMM").X / 10f;
        _lh = MathF.Round(ImGui.GetTextLineHeight() + 3);
        var toks = b.Tokens();
        int digits = Math.Max(3, b.Lines.Count.ToString().Length);
        _gutter = digits * _cw + 22;
        if (_focusNext)
        {
            ImGui.SetNextWindowFocus();
            _focusNext = false;
        }
        ImGui.PushStyleColor(ImGuiCol.ChildBg, new Vector4(0.105f, 0.11f, 0.125f, 1));
        ImGui.BeginChild("##code", size, ImGuiChildFlags.Borders, ImGuiWindowFlags.HorizontalScrollbar | ImGuiWindowFlags.NoNav);
        Focused = ImGui.IsWindowFocused();
        _viewPos = ImGui.GetWindowPos();
        _viewSize = ImGui.GetWindowSize();
        // content size → ImGui's scrollbars
        int maxCols = MaxCols(b);
        _origin = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(_gutter + maxCols * _cw + 80, b.Lines.Count * _lh + MathF.Max(0, _viewSize.Y - _lh * 3)));
        // apply a restored scroll position once
        if (_restoreScroll is { } rs && ReferenceEquals(rs.B, b))
        {
            ImGui.SetScrollX(b.ScrollX);
            ImGui.SetScrollY(b.ScrollY);
            _restoreScroll = null;
        }
        float scrollY = ImGui.GetScrollY(), scrollX = ImGui.GetScrollX();
        b.ScrollX = scrollX;
        b.ScrollY = scrollY;
        // the whole visible area takes the mouse
        ImGui.SetCursorScreenPos(new Vector2(_viewPos.X + scrollX * 0, _origin.Y + scrollY));
        ImGui.SetCursorScreenPos(_origin + new Vector2(scrollX, scrollY));
        var avail = new Vector2(MathF.Max(10, _viewSize.X - 14), MathF.Max(10, _viewSize.Y - 14));
        ImGui.InvisibleButton("##hit", avail);
        bool hovered = ImGui.IsItemHovered(), active = ImGui.IsItemActive();
        if (ImGui.IsItemClicked(ImGuiMouseButton.Left) || ImGui.IsItemClicked(ImGuiMouseButton.Right))
            ImGui.SetWindowFocus();

        var dl = ImGui.GetWindowDrawList();
        int first = Math.Max(0, (int)(scrollY / _lh) - 1);
        int last = Math.Min(b.Lines.Count - 1, first + (int)(_viewSize.Y / _lh) + 2);
        var (selA, selB) = b.Selection;
        float textX = _origin.X + _gutter;
        var find = _panel.FindOptions;

        for (int i = first; i <= last; i++)
        {
            float y = _origin.Y + i * _lh;
            var line = b.Lines[i];
            // current / target line
            if (i == b.Caret.Line && !b.HasSelection)
                dl.AddRectFilled(new Vector2(_viewPos.X, y), new Vector2(_viewPos.X + _viewSize.X, y + _lh), EditorTheme.U32(new Vector4(1, 1, 1, Focused ? 0.045f : 0.025f)));
            if (i + 1 == targetLine)
                dl.AddRectFilled(new Vector2(_viewPos.X, y), new Vector2(_viewPos.X + _viewSize.X, y + _lh), EditorTheme.U32(new Vector4(0.36f, 0.62f, 0.98f, 0.16f)));
            // selection
            if (b.HasSelection && i >= selA.Line && i <= selB.Line)
            {
                float x0 = textX + (i == selA.Line ? CodeBuffer.VisualCol(line, selA.Col) : 0) * _cw;
                float x1 = textX + (i == selB.Line ? CodeBuffer.VisualCol(line, selB.Col) : CodeBuffer.VisualCol(line, line.Length) + 1) * _cw;
                dl.AddRectFilled(new Vector2(x0, y), new Vector2(x1, y + _lh), EditorTheme.U32(new Vector4(0.30f, 0.50f, 0.85f, Focused ? 0.45f : 0.28f)));
            }
            // find matches
            if (find != null)
                foreach (var (ms, ml) in CodeBuffer.MatchesOnLine(line, find))
                {
                    float x0 = textX + CodeBuffer.VisualCol(line, ms) * _cw, x1 = textX + CodeBuffer.VisualCol(line, ms + ml) * _cw;
                    dl.AddRectFilled(new Vector2(x0, y + 1), new Vector2(x1, y + _lh - 1), EditorTheme.U32(new Vector4(0.98f, 0.78f, 0.35f, 0.22f)));
                    dl.AddRect(new Vector2(x0, y + 1), new Vector2(x1, y + _lh - 1), EditorTheme.U32(new Vector4(0.98f, 0.78f, 0.35f, 0.55f)));
                }
            // text
            float x = textX;
            if (i < toks.Length)
                foreach (var t in toks[i])
                {
                    if (t.Text.Length > 0 && t.Text.Trim().Length > 0)
                        dl.AddText(new Vector2(x, y + 1), EditorTheme.U32(t.Color), t.Text);
                    x += t.Text.Length * _cw;
                }
        }
        // squiggles
        foreach (var d in b.Diags)
        {
            if (d.EndLine - 1 < first || d.Line - 1 > last)
                continue;
            var col = d.Severity == "error" ? EditorTheme.Err : d.Severity == "warning" ? EditorTheme.Warn : EditorTheme.TextDim;
            for (int li = Math.Max(first, d.Line - 1); li <= Math.Min(last, Math.Min(b.Lines.Count - 1, d.EndLine - 1)); li++)
            {
                var line = b.Lines[li];
                int c0 = li == d.Line - 1 ? Math.Min(line.Length, d.Col - 1) : 0;
                int c1 = li == d.EndLine - 1 ? Math.Min(line.Length, d.EndCol - 1) : line.Length;
                if (c1 <= c0)
                {
                    c1 = Math.Min(line.Length, c0 + 1);
                    if (c1 <= c0)
                    {
                        c0 = Math.Max(0, line.Length - 1);
                        c1 = line.Length;
                    }
                }
                Squiggle(dl, textX + CodeBuffer.VisualCol(line, c0) * _cw, textX + Math.Max(CodeBuffer.VisualCol(line, c1), CodeBuffer.VisualCol(line, c0) + 1) * _cw, _origin.Y + (li + 1) * _lh - 2, EditorTheme.U32(col));
            }
        }
        // caret
        if (Focused || _comp != null)
        {
            var cl = b.Lines[b.Caret.Line];
            float cx = textX + CodeBuffer.VisualCol(cl, b.Caret.Col) * _cw, cy = _origin.Y + b.Caret.Line * _lh;
            bool on = ((ImGui.GetTime() - _blinkStart) % 1.0) < 0.6 || !Focused;
            if (on)
                dl.AddRectFilled(new Vector2(cx - 0.5f, cy + 1), new Vector2(cx + 1.5f, cy + _lh - 1), EditorTheme.U32(new Vector4(0.9f, 0.93f, 1f, 1f)));
        }
        // gutter (fixed when scrolled sideways)
        float gx = _viewPos.X;
        dl.AddRectFilled(new Vector2(gx, _viewPos.Y), new Vector2(gx + _gutter - 6, _viewPos.Y + _viewSize.Y), EditorTheme.U32(new Vector4(0.095f, 0.10f, 0.115f, 1)));
        var diagLines = new Dictionary<int, string>();
        foreach (var d in b.Diags)
            if (!diagLines.TryGetValue(d.Line, out var sev) || sev != "error")
                diagLines[d.Line] = d.Severity;
        for (int i = first; i <= last; i++)
        {
            float y = _origin.Y + i * _lh;
            var num = (i + 1).ToString();
            var c = i == b.Caret.Line ? EditorTheme.Text : EditorTheme.WithAlpha(EditorTheme.TextDim, 0.65f);
            dl.AddText(new Vector2(gx + _gutter - 12 - num.Length * _cw, y + 1), EditorTheme.U32(c), num);
            if (diagLines.TryGetValue(i + 1, out var sv))
                dl.AddCircleFilled(new Vector2(gx + 6, y + _lh * 0.5f), 3.2f, EditorTheme.U32(sv == "error" ? EditorTheme.Err : sv == "warning" ? EditorTheme.Warn : EditorTheme.TextDim));
        }

        Mouse(b, hovered, active, scrollX, scrollY);
        if (Focused)
            Keyboard(b);
        if (b.WantScrollToCaret)
        {
            ScrollToCaret(b, scrollX, scrollY);
            b.WantScrollToCaret = false;
        }
        ImGui.EndChild();
        ImGui.PopStyleColor();
        Popups(b);
        ImGui.PopFont();
    }

    private (CodeBuffer B, int _)? _restoreScroll;
    public void RestoreScroll(CodeBuffer b) => _restoreScroll = (b, 0);

    private int _maxColsVersion = -1, _maxCols;
    private CodeBuffer? _maxColsBuffer;
    private int MaxCols(CodeBuffer b)
    {
        if (_maxColsVersion == b.Version && ReferenceEquals(_maxColsBuffer, b))
            return _maxCols;
        _maxCols = 0;
        foreach (var l in b.Lines)
            _maxCols = Math.Max(_maxCols, CodeBuffer.VisualCol(l, l.Length));
        _maxColsVersion = b.Version;
        _maxColsBuffer = b;
        return _maxCols;
    }

    private static void Squiggle(ImDrawListPtr dl, float x0, float x1, float y, uint col)
    {
        const float step = 2.5f, amp = 1.4f;
        var prev = new Vector2(x0, y);
        int k = 0;
        for (float x = x0 + step; x <= x1 + 0.01f; x += step, k++)
        {
            var p = new Vector2(x, y + ((k & 1) == 0 ? -amp : amp));
            dl.AddLine(prev, p, col, 1.1f);
            prev = p;
        }
    }

    private void ScrollToCaret(CodeBuffer b, float scrollX, float scrollY)
    {
        float cy = b.Caret.Line * _lh;
        float h = _viewSize.Y - 14;
        if (cy < scrollY + _lh)
            ImGui.SetScrollY(MathF.Max(0, cy - _lh * 2));
        else if (cy + _lh * 2 > scrollY + h)
            ImGui.SetScrollY(cy - h + _lh * 3);
        float cx = CodeBuffer.VisualCol(b.Lines[b.Caret.Line], b.Caret.Col) * _cw;
        float w = _viewSize.X - _gutter - 20;
        if (cx < scrollX)
            ImGui.SetScrollX(MathF.Max(0, cx - _cw * 8));
        else if (cx > scrollX + w)
            ImGui.SetScrollX(cx - w + _cw * 8);
    }

    /// <summary>Scroll so that <paramref name="line"/> (0-based) sits a third of the way down.</summary>
    public void CenterOn(CodeBuffer b, int line)
    {
        b.ScrollY = MathF.Max(0, line * _lh - _viewSize.Y * 0.35f);
        _restoreScroll = (b, 0);
    }

    private TextPos PosAt(CodeBuffer b, Vector2 mouse)
    {
        var local = mouse - _origin;
        int line = Math.Clamp((int)MathF.Floor(local.Y / _lh), 0, b.Lines.Count - 1);
        float vx = (local.X - _gutter) / _cw;
        return new TextPos(line, CodeBuffer.ColFromX(b.Lines[line], vx));
    }

    // ═════════════════════════════════════════════════════════════════════
    //  mouse
    // ═════════════════════════════════════════════════════════════════════

    private void Mouse(CodeBuffer b, bool hovered, bool active, float scrollX, float scrollY)
    {
        var io = ImGui.GetIO();
        var mouse = io.MousePos;
        bool inGutter = mouse.X < _viewPos.X + _gutter - 4;
        bool ctrl = io.KeyCtrl || io.KeySuper;
        if (hovered)
            ImGui.SetMouseCursor(inGutter ? ImGuiMouseCursor.Arrow : ImGuiMouseCursor.TextInput);
        if (hovered && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
        {
            var p = PosAt(b, mouse);
            int clicks = ImGui.GetMouseClickedCount(ImGuiMouseButton.Left);
            _comp = null;
            _sig = null;
            if (inGutter)
            {
                b.SelectLine(p.Line);
                _dragging = false;
            }
            else if (ctrl && b.WordAt(p) is var (ws, we) && ws < we)
            {
                b.MoveTo(p, false);
                _panel.GoToDefinition(new SourceSpot(b.File, p.Line + 1, ws + 1, b.Lines[p.Line][ws..we]));
                _dragging = false;
            }
            else if (clicks == 2)
            {
                b.SelectWordAt(p);
                _dragging = false;
            }
            else if (clicks >= 3)
            {
                b.SelectLine(p.Line);
                _dragging = false;
            }
            else
            {
                b.MoveTo(p, io.KeyShift);
                _dragging = true;
            }
            b.GoalX = -1;
            _blinkStart = ImGui.GetTime();
        }
        if (_dragging && active && ImGui.IsMouseDragging(ImGuiMouseButton.Left, 1))
        {
            b.Caret = PosAt(b, mouse);
            // drag past the edge: scroll
            if (mouse.Y < _viewPos.Y + 4)
                ImGui.SetScrollY(MathF.Max(0, scrollY - _lh));
            else if (mouse.Y > _viewPos.Y + _viewSize.Y - 18)
                ImGui.SetScrollY(scrollY + _lh);
        }
        if (!ImGui.IsMouseDown(ImGuiMouseButton.Left))
            _dragging = false;
        if (hovered && ImGui.IsMouseClicked(ImGuiMouseButton.Right))
        {
            var p = PosAt(b, mouse);
            if (!b.HasSelection || p < b.Selection.Start || p > b.Selection.End)
                b.MoveTo(p, false);
            ImGui.OpenPopup("##codectx");
        }
        if (ImGui.BeginPopup("##codectx"))
        {
            var w = b.WordAt(b.Caret);
            var word = w.Start < w.End ? b.Lines[b.Caret.Line][w.Start..w.End] : null;
            if (ImGui.MenuItem("Go to definition", "F12", false, word != null))
                _panel.GoToDefinition(new SourceSpot(b.File, b.Caret.Line + 1, w.Start + 1, word!));
            if (ImGui.MenuItem("Find references", "Shift+F12", false, word != null && b.Language == "cs"))
                _panel.FindReferences(new SourceSpot(b.File, b.Caret.Line + 1, w.Start + 1, word!));
            ImGui.Separator();
            if (ImGui.MenuItem("Cut", "Ctrl+X", false, !b.ReadOnly))
                Cut(b);
            if (ImGui.MenuItem("Copy", "Ctrl+C"))
                Copy(b);
            if (ImGui.MenuItem("Paste", "Ctrl+V", false, !b.ReadOnly))
                Paste(b);
            ImGui.Separator();
            if (ImGui.MenuItem("Toggle comment", "Ctrl+/", false, !b.ReadOnly))
                b.ToggleComment();
            if (ImGui.MenuItem("Duplicate line", "Ctrl+D", false, !b.ReadOnly))
                b.DuplicateLines();
            if (ImGui.MenuItem("Select all", "Ctrl+A"))
                b.SelectAll();
            ImGui.Separator();
            if (ImGui.MenuItem("Open in code editor"))
                _s.OpenInEditor(b.File, b.Caret.Line + 1, b.Caret.Col + 1);
            ImGui.EndPopup();
        }
        // hover: a diagnostic, else what the name is
        if (hovered && !inGutter && !_dragging && ImGui.IsWindowHovered())
        {
            var p = PosAt(b, mouse);
            var lineText = b.Lines[p.Line];
            float vx = (mouse.X - _origin.X - _gutter) / _cw;
            bool past = vx > CodeBuffer.VisualCol(lineText, lineText.Length) + 0.5f;
            if (_hover.Line != p.Line || _hover.Col != p.Col)
                _hover = (p.Line, p.Col, ImGui.GetTime());
            if (!past && ImGui.GetTime() - _hover.Since > 0.4)
            {
                var sb = new StringBuilder();
                foreach (var d in b.Diags)
                    if (Covers(d, p))
                        sb.Append(d.Severity == "error" ? "error " : d.Severity == "warning" ? "warning " : "").Append(d.Id).Append(": ").Append(d.Message).Append('\n');
                var (ws, we) = b.WordAt(p);
                if (ws < we && _panel.HoverInfo is { } hi && !b.Dirty)
                {
                    string? tip = null;
                    try
                    {
                        tip = hi(new SourceSpot(b.File, p.Line + 1, ws + 1, lineText[ws..we]));
                    }
                    catch { }
                    if (!string.IsNullOrEmpty(tip))
                    {
                        if (sb.Length > 0)
                            sb.Append('\n');
                        sb.Append(tip);
                    }
                }
                else if (ws < we && _panel.HoverInfo is { } hi2 && b.Language == "cs")
                {
                    string? tip = null;
                    try
                    {
                        tip = hi2(new SourceSpot(b.File, p.Line + 1, ws + 1, lineText[ws..we]));
                    }
                    catch { }
                    if (!string.IsNullOrEmpty(tip))
                    {
                        if (sb.Length > 0)
                            sb.Append('\n');
                        sb.Append(tip);
                    }
                }
                if (ctrl && ws < we)
                {
                    float y = _origin.Y + (p.Line + 1) * _lh - 1;
                    ImGui.GetWindowDrawList().AddLine(new Vector2(_origin.X + _gutter + CodeBuffer.VisualCol(lineText, ws) * _cw, y),
                        new Vector2(_origin.X + _gutter + CodeBuffer.VisualCol(lineText, we) * _cw, y), EditorTheme.U32(EditorTheme.Link));
                    ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
                }
                if (sb.Length > 0)
                {
                    ImGui.PushFont(EditorTheme.Or(EditorTheme.UiFont));
                    EditorTheme.TipNow(sb.ToString().TrimEnd() + (ws < we ? "\n\nCtrl/Cmd+click: go to definition" : ""));
                    ImGui.PopFont();
                }
            }
        }
    }

    private static bool Covers(CodeDiag d, TextPos p)
    {
        var a = new TextPos(d.Line - 1, d.Col - 1);
        var e = new TextPos(d.EndLine - 1, Math.Max(d.EndCol - 1, d.Line == d.EndLine ? d.Col : 0));
        return p >= a && p <= e;
    }

    // ═════════════════════════════════════════════════════════════════════
    //  keyboard
    // ═════════════════════════════════════════════════════════════════════

    private static bool P(ImGuiKey k) => ImGui.IsKeyPressed(k, true);

    private void Keyboard(CodeBuffer b)
    {
        var io = ImGui.GetIO();
        bool ctrl = io.KeyCtrl || io.KeySuper, shift = io.KeyShift, alt = io.KeyAlt;
        bool mac = OperatingSystem.IsMacOS();
        var before = (b.Caret, b.Anchor, b.Version);

        // completion list keys first
        if (CompletionOpen)
        {
            var c = _comp!;
            if (P(ImGuiKey.DownArrow))
            {
                c.Sel = Math.Min(c.Shown.Count - 1, c.Sel + 1);
                return;
            }
            if (P(ImGuiKey.UpArrow))
            {
                c.Sel = Math.Max(0, c.Sel - 1);
                return;
            }
            if (P(ImGuiKey.PageDown))
            {
                c.Sel = Math.Min(c.Shown.Count - 1, c.Sel + 10);
                return;
            }
            if (P(ImGuiKey.PageUp))
            {
                c.Sel = Math.Max(0, c.Sel - 10);
                return;
            }
            if (P(ImGuiKey.Enter) || P(ImGuiKey.KeypadEnter) || P(ImGuiKey.Tab))
            {
                Accept(b, c.Shown[c.Sel]);
                return;
            }
            if (P(ImGuiKey.Escape))
            {
                _comp = null;
                return;
            }
        }
        if (_sig != null && P(ImGuiKey.Escape))
        {
            _sig = null;
            return;
        }

        // ── shortcuts ──
        if (ctrl && !alt)
        {
            if (P(ImGuiKey.A))
            {
                b.SelectAll();
                return;
            }
            if (P(ImGuiKey.C))
            {
                Copy(b);
                return;
            }
            if (P(ImGuiKey.X))
            {
                Cut(b);
                return;
            }
            if (P(ImGuiKey.V))
            {
                Paste(b);
                return;
            }
            if (P(ImGuiKey.Z))
            {
                if (shift)
                    b.Redo();
                else
                    b.Undo();
                ClosePopups();
                return;
            }
            if (P(ImGuiKey.Y))
            {
                b.Redo();
                ClosePopups();
                return;
            }
            if (P(ImGuiKey.S))
            {
                if (shift)
                    _panel.SaveAll();
                else
                    _panel.SaveBuffer(b);
                return;
            }
            if (P(ImGuiKey.D))
            {
                b.DuplicateLines();
                return;
            }
            if (shift && P(ImGuiKey.K))
            {
                b.DeleteLines();
                return;
            }
            if (P(ImGuiKey.Slash) || P(ImGuiKey.KeypadDivide))
            {
                b.ToggleComment();
                return;
            }
            if (P(ImGuiKey.F))
            {
                _panel.OpenFind(false);
                return;
            }
            if (P(ImGuiKey.H) || (mac && alt && P(ImGuiKey.F)))
            {
                _panel.OpenFind(true);
                return;
            }
            if (P(ImGuiKey.G))
            {
                _panel.OpenGoToLine();
                return;
            }
            if (P(ImGuiKey.W))
            {
                _panel.CloseTab(b);
                return;
            }
            if (P(ImGuiKey.Space))
            {
                if (shift)
                    RequestSignature(b);
                else
                    RequestCompletion(b, true);
                return;
            }
            if (P(ImGuiKey.Home))
            {
                b.MoveTo(new TextPos(0, 0), shift);
                return;
            }
            if (P(ImGuiKey.End))
            {
                b.MoveTo(b.EndPos, shift);
                return;
            }
        }
        if (P(ImGuiKey.F12))
        {
            var (ws, we) = b.WordAt(b.Caret);
            if (ws < we)
            {
                var spot = new SourceSpot(b.File, b.Caret.Line + 1, ws + 1, b.Lines[b.Caret.Line][ws..we]);
                if (shift)
                    _panel.FindReferences(spot);
                else
                    _panel.GoToDefinition(spot);
            }
            return;
        }
        if (P(ImGuiKey.F3))
        {
            _panel.FindNext(shift);
            return;
        }
        if (alt && !ctrl && P(ImGuiKey.UpArrow))
        {
            b.MoveLines(-1);
            return;
        }
        if (alt && !ctrl && P(ImGuiKey.DownArrow))
        {
            b.MoveLines(1);
            return;
        }

        // ── navigation ──
        bool word = alt || (ctrl && !mac);
        bool lineEdge = mac && io.KeySuper;
        if (P(ImGuiKey.LeftArrow))
        {
            if (!shift && b.HasSelection && !word && !lineEdge)
                b.MoveTo(b.Selection.Start, false);
            else
                b.MoveTo(lineEdge ? b.Home(b.Caret) : word ? b.WordLeft(b.Caret) : b.Left(b.Caret), shift);
            b.GoalX = -1;
        }
        else if (P(ImGuiKey.RightArrow))
        {
            if (!shift && b.HasSelection && !word && !lineEdge)
                b.MoveTo(b.Selection.End, false);
            else
                b.MoveTo(lineEdge ? b.End(b.Caret) : word ? b.WordRight(b.Caret) : b.Right(b.Caret), shift);
            b.GoalX = -1;
        }
        else if (P(ImGuiKey.UpArrow) && !CompletionOpen)
        {
            var g = b.GoalX;
            b.MoveTo(lineEdge ? new TextPos(0, 0) : b.Vertical(b.Caret, -1), shift);
            if (!lineEdge)
                b.GoalX = g < 0 ? b.GoalX : g;
        }
        else if (P(ImGuiKey.DownArrow) && !CompletionOpen)
        {
            var g = b.GoalX;
            b.MoveTo(lineEdge ? b.EndPos : b.Vertical(b.Caret, 1), shift);
            if (!lineEdge)
                b.GoalX = g < 0 ? b.GoalX : g;
        }
        else if (P(ImGuiKey.PageUp))
        {
            int n = Math.Max(1, (int)(_viewSize.Y / _lh) - 2);
            b.MoveTo(b.Vertical(b.Caret, -n), shift);
            ImGui.SetScrollY(MathF.Max(0, ImGui.GetScrollY() - n * _lh));
        }
        else if (P(ImGuiKey.PageDown))
        {
            int n = Math.Max(1, (int)(_viewSize.Y / _lh) - 2);
            b.MoveTo(b.Vertical(b.Caret, n), shift);
            ImGui.SetScrollY(ImGui.GetScrollY() + n * _lh);
        }
        else if (P(ImGuiKey.Home))
        {
            b.MoveTo(b.Home(b.Caret), shift);
            b.GoalX = -1;
        }
        else if (P(ImGuiKey.End))
        {
            b.MoveTo(b.End(b.Caret), shift);
            b.GoalX = -1;
        }
        // ── editing keys ──
        else if (!b.ReadOnly)
        {
            if (P(ImGuiKey.Backspace))
            {
                if (word)
                    b.DeleteWord(false);
                else
                    b.Backspace();
                AfterEdit(b, '\b');
            }
            else if (P(ImGuiKey.Delete))
            {
                if (word)
                    b.DeleteWord(true);
                else
                    b.Delete();
            }
            else if (P(ImGuiKey.Enter) || P(ImGuiKey.KeypadEnter))
            {
                b.NewLine();
                _comp = null;
            }
            else if (P(ImGuiKey.Tab))
                b.Indent(shift);
            else if (P(ImGuiKey.Escape))
            {
                if (b.HasSelection)
                    b.MoveTo(b.Caret, false);
                ClosePopups();
            }
        }
        // ── typed characters ──
        if (!ctrl && !b.ReadOnly)
        {
            var q = io.InputQueueCharacters;
            var sb = new StringBuilder();
            for (int i = 0; i < q.Size; i++)
            {
                char ch = (char)q[i];
                if (ch == '\r' || ch == '\n' || ch == '\t')
                    continue;   // (Enter / Tab are keys)
                if (ch < 32 || ch == 127)
                    continue;
                sb.Append(ch);
            }
            if (sb.Length > 0)
            {
                foreach (var ch in sb.ToString())
                {
                    b.Type(ch.ToString());
                    AfterEdit(b, ch);
                }
            }
        }
        if (before.Caret != b.Caret || before.Version != b.Version)
            _blinkStart = ImGui.GetTime();
        if (_comp != null && (b.Caret.Line != _comp.Line || b.Caret.Col < _comp.StartCol))
            _comp = null;
        else if (_comp != null && before.Version != b.Version)
            Filter(b);
        if (_sig != null && ImGui.GetTime() - _sigCheck > 0.25 && before.Caret != b.Caret)
        {
            _sigCheck = ImGui.GetTime();
            RequestSignature(b);
        }
    }

    /// <summary>What a typed character triggers: completion after '.' or while typing a name, signature help on '(' and ','.</summary>
    public void AfterEdit(CodeBuffer b, char ch)
    {
        if (!CodeIntel.Supports(b))
            return;
        if (ch == '.')
        {
            _comp = null;
            RequestCompletion(b, false);
        }
        else if (CodeBuffer.IsWordChar(ch))
        {
            if (_comp == null && _compTask == null)
            {
                var (ws, _) = b.WordAt(b.Caret);
                if (b.Caret.Col - ws == 1 && !char.IsDigit(b.Lines[b.Caret.Line][ws]))
                    RequestCompletion(b, false);
            }
        }
        else if (ch is '(' or ',')
        {
            _comp = null;
            RequestSignature(b);
        }
        else if (ch == ')')
        {
            _sig = null;
            _comp = null;
        }
        else if (ch != '\b')
            _comp = null;
        if (ch == ';')
            _sig = null;
    }

    // ═════════════════════════════════════════════════════════════════════
    //  completion + signature help
    // ═════════════════════════════════════════════════════════════════════

    public void RequestCompletion(CodeBuffer b, bool explicitly)
    {
        if (!CodeIntel.Supports(b))
            return;
        _compReq = (b.Caret.Line, b.Caret.Col, explicitly);
        _compTask = _panel.Intel.Complete(b, b.Caret);
    }

    public void RequestSignature(CodeBuffer b)
    {
        if (!CodeIntel.Supports(b))
            return;
        _sigAt = b.Caret;
        _sigTask = _panel.Intel.Signature(b, b.Caret);
    }

    /// <summary>Wait for the pending completion (HTTP API) and show it.</summary>
    public void SettleCompletion(CodeBuffer b, int waitMs = 30000)
    {
        _compTask?.Wait(waitMs);
        _sigTask?.Wait(waitMs);
        Collect(b);
    }

    private void Collect(CodeBuffer b)
    {
        if (_compTask is { IsCompleted: true } ct)
        {
            _compTask = null;
            var r = ct.Result;
            if (r["ok"]?.GetValue<bool>() == true && b.Caret.Line == _compReq.Line && r["items"] is JsonArray items)
            {
                _comp = new Completion
                {
                    Line = _compReq.Line,
                    StartCol = (r["start"]?.GetValue<int>() ?? (_compReq.Col + 1)) - 1,
                    All = items.OfType<JsonObject>().ToList(),
                    Member = r["member"]?.GetValue<bool>() == true,
                    Explicit = _compReq.Explicit,
                };
                Filter(b);
            }
        }
        if (_sigTask is { IsCompleted: true } st)
        {
            _sigTask = null;
            var r = st.Result;
            _sig = r["found"]?.GetValue<bool>() == true ? r : null;
        }
    }

    private void Filter(CodeBuffer b)
    {
        var c = _comp!;
        if (b.Caret.Line != c.Line || b.Caret.Col < c.StartCol)
        {
            _comp = null;
            return;
        }
        var line = b.Lines[c.Line];
        var prefix = line[c.StartCol..b.Caret.Col];
        if (prefix.Any(ch => !CodeBuffer.IsWordChar(ch)))
        {
            _comp = null;
            return;
        }
        int Rank(string name)
        {
            if (prefix.Length == 0)
                return 1;
            if (name.StartsWith(prefix, StringComparison.Ordinal))
                return 4;
            if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return 3;
            if (Humps(name, prefix))
                return 2;
            return name.Contains(prefix, StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        }
        var prevSel = c.Shown.Count > 0 && c.Sel < c.Shown.Count ? c.Shown[c.Sel]["label"]?.ToString() : null;
        c.Shown = c.All.Select(i => (I: i, R: Rank(i["label"]!.ToString()))).Where(x => x.R > 0)
            .OrderByDescending(x => x.R).ThenBy(x => x.I["kind"]?.ToString() == "keyword" ? 1 : 0).ThenBy(x => x.I["label"]!.ToString(), StringComparer.OrdinalIgnoreCase).Select(x => x.I).Take(200).ToList();
        c.Sel = Math.Max(0, prevSel != null ? c.Shown.FindIndex(i => i["label"]!.ToString() == prevSel) : 0);
        // a name typed in full: nothing left to offer
        if (c.Shown.Count == 1 && c.Shown[0]["label"]!.ToString() == prefix && !c.Explicit)
            c.Shown.Clear();
    }

    private static bool Humps(string name, string q)
    {
        int k = 0;
        for (int i = 0; i < name.Length && k < q.Length; i++)
            if ((i == 0 || char.IsUpper(name[i]) || name[i - 1] == '_') && char.ToUpperInvariant(name[i]) == char.ToUpperInvariant(q[k]))
                k++;
        return k == q.Length && q.Length > 1;
    }

    /// <summary>Insert the chosen item over the name being typed.</summary>
    public void Accept(CodeBuffer b, JsonObject item)
    {
        var c = _comp;
        if (c == null)
            return;
        var label = item["label"]!.ToString();
        var line = b.Lines[c.Line];
        int end = b.Caret.Col;
        while (end < line.Length && CodeBuffer.IsWordChar(line[end]))
            end++;   // replace the rest of the name too
        b.Replace(new TextPos(c.Line, c.StartCol), new TextPos(c.Line, end), label, "complete");
        _comp = null;
    }

    /// <summary>Accept a completion item by label (HTTP API).</summary>
    public bool AcceptLabel(CodeBuffer b, string label)
    {
        if (_comp == null)
            return false;
        var item = _comp.Shown.FirstOrDefault(i => i["label"]!.ToString() == label) ?? _comp.All.FirstOrDefault(i => i["label"]!.ToString() == label);
        if (item == null)
            return false;
        Accept(b, item);
        return true;
    }

    private void Popups(CodeBuffer b)
    {
        Collect(b);
        var caretLine = b.Lines[b.Caret.Line];
        var at = new Vector2(_origin.X + _gutter + CodeBuffer.VisualCol(caretLine, _comp?.StartCol ?? b.Caret.Col) * _cw - 4, _origin.Y + (b.Caret.Line + 1) * _lh + 2);
        if (CompletionOpen)
        {
            var c = _comp!;
            ImGui.SetNextWindowPos(at);
            float h = MathF.Min(12, c.Shown.Count) * (ImGui.GetTextLineHeightWithSpacing() + 1) + 10;
            ImGui.SetNextWindowSize(new Vector2(MathF.Max(380, _cw * 60), h));
            ImGui.PushStyleColor(ImGuiCol.WindowBg, new Vector4(0.14f, 0.15f, 0.17f, 0.98f));
            if (ImGui.Begin("##completion", ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoSavedSettings
                                          | ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoNav | ImGuiWindowFlags.Tooltip))
            {
                for (int i = 0; i < c.Shown.Count; i++)
                {
                    var it = c.Shown[i];
                    var kind = it["kind"]?.ToString() ?? "";
                    var icon = kind switch
                    {
                        "method" or "extension" => "ƒ",
                        "property" => "◆",
                        "field" => "◇",
                        "local" or "parameter" => "∘",
                        "class" or "record" => "C",
                        "struct" or "record struct" => "S",
                        "interface" => "I",
                        "enum" => "E",
                        "enum member" or "const" => "#",
                        "namespace" => "{}",
                        "event" => "↯",
                        "keyword" => "k",
                        _ => "·"
                    };
                    bool sel = i == c.Sel;
                    if (sel)
                        ImGui.SetScrollHereY(0.5f);
                    ImGui.PushStyleColor(ImGuiCol.Text, kind == "keyword" ? EditorTheme.SynKeyword : kind is "method" or "extension" ? EditorTheme.SynMethod : kind is "class" or "struct" or "interface" or "enum" or "record" ? EditorTheme.SynType : EditorTheme.Text);
                    if (ImGui.Selectable($"{icon}  {it["label"]}##ci{i}", sel))
                    {
                        Accept(b, it);
                        ImGui.PopStyleColor();
                        break;
                    }
                    ImGui.PopStyleColor();
                    if (sel || ImGui.IsItemHovered())
                    {
                        ImGui.SameLine();
                        var detail = it["detail"]?.ToString() ?? "";
                        if (detail.Length > 70)
                            detail = detail[..70] + "…";
                        EditorTheme.Dim("  " + detail);
                    }
                }
            }
            ImGui.End();
            ImGui.PopStyleColor();
        }
        else if (_sig != null && _sig["signatures"] is JsonArray sigs && sigs.Count > 0)
        {
            int active = Math.Clamp(_sig["active"]?.GetValue<int>() ?? 0, 0, sigs.Count - 1);
            int param = _sig["param"]?.GetValue<int>() ?? 0;
            var s = sigs[active]!.AsObject();
            var label = s["label"]!.ToString();
            var ps = s["params"] as JsonArray;
            var sigPos = new Vector2(_origin.X + _gutter + CodeBuffer.VisualCol(caretLine, b.Caret.Col) * _cw - 20, _origin.Y + b.Caret.Line * _lh - _lh * 2.4f);
            if (sigPos.Y < _viewPos.Y)
                sigPos.Y = _origin.Y + (b.Caret.Line + 1) * _lh + 4;
            ImGui.SetNextWindowPos(sigPos);
            if (ImGui.Begin("##signature", ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoSavedSettings
                                         | ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoNav | ImGuiWindowFlags.Tooltip | ImGuiWindowFlags.AlwaysAutoResize))
            {
                if (sigs.Count > 1)
                {
                    EditorTheme.Dim($"{active + 1}/{sigs.Count}");
                    ImGui.SameLine();
                }
                // the current parameter in the accent colour
                if (ps != null && param < ps.Count && ps[param] is JsonObject pp)
                {
                    int a = pp["start"]!.GetValue<int>(), e = pp["end"]!.GetValue<int>();
                    ImGui.TextUnformatted(label[..a]);
                    ImGui.SameLine(0, 0);
                    EditorTheme.Colored(EditorTheme.Accent, label[a..e]);
                    ImGui.SameLine(0, 0);
                    ImGui.TextUnformatted(label[e..]);
                }
                else
                    ImGui.TextUnformatted(label);
                if (s["doc"] is { } doc)
                {
                    ImGui.PushFont(EditorTheme.Or(EditorTheme.UiFont));
                    ImGui.PushTextWrapPos(560);
                    EditorTheme.Dim(doc.ToString());
                    ImGui.PopTextWrapPos();
                    ImGui.PopFont();
                }
            }
            ImGui.End();
        }
    }

    // ═════════════════════════════════════════════════════════════════════
    //  clipboard
    // ═════════════════════════════════════════════════════════════════════

    public static void Copy(CodeBuffer b)
    {
        // nothing selected: the whole line (with its newline), like VS Code
        var text = b.HasSelection ? b.SelectedText : b.Lines[b.Caret.Line] + "\n";
        ImGui.SetClipboardText(text);
    }

    public static void Cut(CodeBuffer b)
    {
        Copy(b);
        if (b.HasSelection)
            b.Replace(b.Selection.Start, b.Selection.End, "", "cut");
        else
            b.DeleteLines();
    }

    public static void Paste(CodeBuffer b)
    {
        string text;
        try
        {
            text = ImGui.GetClipboardText() ?? "";
        }
        catch { text = ""; }
        if (text.Length == 0)
            return;
        b.Type(text.Replace("\r\n", "\n"));
    }
}
