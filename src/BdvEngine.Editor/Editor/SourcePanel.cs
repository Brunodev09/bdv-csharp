using System.Numerics;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ImGuiNET;

namespace BdvEngine.Editor;

/// <summary>A name under the mouse in the Source panel (1-based line and column).</summary>
internal readonly record struct SourceSpot(string File, int Line, int Column, string Word);

/// <summary>
/// [editor-save] The code editor: every file you open is a tab you can edit. C# gets completion, signature help, hover, go to
/// definition (F12 / Ctrl+click), find references (Shift+F12) and live error and warning squiggles with a Problems list, all
/// from Roslyn on the project's own compilation (<see cref="CodeIntel"/>); TypeScript, JSON, Markdown and CSS are highlighted
/// and editable. Ctrl+S writes the file and the editor host hot-reloads the game; selection, camera, layout and the open tabs
/// (unsaved text, caret, undo history) come back after the reload. A dirty tab shows ●, closing it asks; a file changed on
/// disk reloads (or asks, when you have unsaved edits). "Open in editor" still hands the file to VS Code / Cursor.
/// </summary>
internal sealed class SourcePanel : Panel
{
    protected override string Title => DockLayout.Source;
    protected override Vector2 Padding => new(4, 4);

    private readonly List<CodeBuffer> _tabs = new();
    private int _active = -1;
    private int _selectTab = -1;
    private readonly Dictionary<CodeBuffer, int> _target = new(ReferenceEqualityComparer.Instance);
    private readonly List<(string File, int Line)> _history = new();
    private readonly CodeEditorView _view;
    public readonly CodeIntel Intel;

    // find / replace / go to line
    private bool _findOpen, _replaceOpen, _focusFind, _gotoOpen, _focusGoto;
    private string _find = "", _replaceWith = "", _goto = "";
    private bool _matchCase, _wholeWord, _regex;
    private bool _problemsOpen;
    private CodeBuffer? _closing;
    private double _diskCheck;
    private JsonObject? _pendingState;
    private bool _stashChecked;

    public SourcePanel(EditorShell s) : base(s)
    {
        _view = new CodeEditorView(s, this);
        Intel = new CodeIntel(s);
        CodeEditorApi.Register();
    }

    public IReadOnlyList<CodeBuffer> Buffers => _tabs;
    public CodeBuffer? Active => _active >= 0 && _active < _tabs.Count ? _tabs[_active] : null;
    public CodeEditorView View => _view;

    public string? File => Active?.File;
    /// <summary>The line the panel was asked to show (highlighted in blue), else the caret's.</summary>
    public int Line => Active is { } b ? (_target.TryGetValue(b, out var t) && t > 0 ? t : b.Caret.Line + 1) : 0;
    /// <summary>The caret line (1-based).</summary>
    public int CursorLine
    {
        get => Active is { } b ? b.Caret.Line + 1 : 0;
        set
        {
            if (Active is { } b)
                b.MoveTo(new TextPos(Math.Max(0, value - 1), 0), false);
        }
    }

    /// <summary>The code area has the keyboard: the shell's own shortcuts stand aside (Ctrl+Z, Ctrl+S… are the editor's).</summary>
    public bool EditorFocused => Visible && (_view.Focused || _findFocused);
    private bool _findFocused;

    /// <summary>Tooltip text for a name the mouse rests on (null: none). Called every frame while it rests, so cache.</summary>
    public Func<SourceSpot, string?>? HoverInfo;
    /// <summary>Ctrl/Cmd+click on a name. Return true when handled.</summary>
    public Func<SourceSpot, bool>? CtrlClick;
    /// <summary>Shift+F12 on a name (the Code panel lists the references).</summary>
    public Action<SourceSpot>? References;

    public CodeBuffer.FindOptions? FindOptions => _findOpen && _find.Length > 0 ? new CodeBuffer.FindOptions(_find, _matchCase, _wholeWord, _regex) : null;

    // ═════════════════════════════════════════════════════════════════════
    //  open / show
    // ═════════════════════════════════════════════════════════════════════

    public void Show(string file, int line) => Show(file, line, 1);

    /// <summary>Open <paramref name="file"/> in a tab (or switch to it) with the caret at line:col (1-based) and bring the panel
    /// to the front.</summary>
    public void Show(string file, int line, int col)
    {
        file = S.ResolveSource(file) ?? file;
        if (Active is { } cur && (cur.File != Path.GetFullPath(file) || Line != line))
        {
            _history.Add((cur.File, cur.Caret.Line + 1));
            if (_history.Count > 50)
                _history.RemoveAt(0);
        }
        var b = OpenBuffer(file);
        if (b == null)
        {
            S.Notify($"Can't open {file}", EditorTheme.Err);
            return;
        }
        Activate(b);
        if (line > 0)
        {
            b.MoveTo(new TextPos(line - 1, Math.Max(0, col - 1)), false);
            _target[b] = line;
            _view.CenterOn(b, line - 1);
        }
        Focus();
        _view.FocusNextFrame();
        S.SaveStateSoon();
    }

    /// <summary>The buffer of a file, opened if needed (null: it can't be read).</summary>
    public CodeBuffer? OpenBuffer(string file)
    {
        var full = Path.GetFullPath(file);
        var b = _tabs.FirstOrDefault(t => t.File == full);
        if (b != null)
            return b;
        try
        {
            if (!System.IO.File.Exists(full))
                return null;
            b = CodeBuffer.Load(full);
            var rel = full.Replace('\\', '/');
            if (rel.Contains("/obj/") || rel.Contains("/bin/") || new FileInfo(full).Length > 8_000_000)
                b.ReadOnly = true;
        }
        catch { return null; }
        _tabs.Add(b);
        return b;
    }

    public CodeBuffer? Find(string file)
    {
        var full = Path.GetFullPath(S.ResolveSource(file) ?? file);
        return _tabs.FirstOrDefault(t => t.File == full);
    }

    private void Activate(CodeBuffer b)
    {
        int i = _tabs.IndexOf(b);
        if (i < 0)
            return;
        if (_active != i)
            _view.ClosePopups();
        _active = i;
        _selectTab = i;
    }

    /// <summary>Find where a type is declared (project sources, then the engine's) and show it.</summary>
    public void ShowType(Type t)
    {
        var hit = SourceIndex.FindType(S, t.Name);
        if (hit != null)
            Show(hit.Value.File, hit.Value.Line);
        else
            S.Notify($"No source found for {t.Name} (a framework type, or the engine's sources are not next to the project)", EditorTheme.Warn);
    }

    public void GoToDefinition(SourceSpot spot)
    {
        if (CtrlClick != null)
        {
            try
            {
                CtrlClick(spot);
            }
            catch (Exception e) { S.Notify($"Go to definition: {e.Message}", EditorTheme.Err); }
        }
    }

    public void FindReferences(SourceSpot spot)
    {
        if (References != null)
            References(spot);
        else
            S.Notify("Find references needs the Code panel (View ▸ Code)", EditorTheme.Warn);
    }

    // ═════════════════════════════════════════════════════════════════════
    //  save / close
    // ═════════════════════════════════════════════════════════════════════

    /// <summary>Ctrl+S in the code editor: write the file. A project source then hot-reloads the game (the editor host watches it).</summary>
    public bool SaveBuffer(CodeBuffer b)
    {
        try
        {
            if (b.Conflict && b.ExistsOnDisk && System.IO.File.ReadAllText(b.File) is var disk && disk != b.DiskText)
                S.Notify($"{Path.GetFileName(b.File)} had changed on disk: your version replaced it", EditorTheme.Warn);
            b.Save();
            Intel.DropOverlay(b);
            bool code = b.Language is "cs" or "ts" || b.File.EndsWith(".css", StringComparison.OrdinalIgnoreCase) || b.File.EndsWith(".json", StringComparison.OrdinalIgnoreCase);
            S.Notify($"Saved {CreationSites.Relative(b.File, S.ProjectRoot)}" + (code && S.Host != null ? " — the game reloads" : ""), EditorTheme.Ok);
            StashForReload();
            Saved?.Invoke(b);
            return true;
        }
        catch (Exception e) { S.Notify($"Can't save {Path.GetFileName(b.File)}: {e.Message}", EditorTheme.Err); return false; }
    }

    /// <summary>A buffer was written (the save ledger waits for its reload).</summary>
    public event Action<CodeBuffer>? Saved;

    public int SaveAll()
    {
        int n = 0;
        foreach (var b in _tabs.Where(t => t.Dirty).ToList())
        if (SaveBuffer(b))
            n++;
        if (n == 0)
            S.Notify("Nothing to save in the open files");
        return n;
    }

    public bool AnyDirty => _tabs.Any(t => t.Dirty);

    /// <summary>Close a tab; a dirty one asks first (Save / Don't save / Cancel) unless <paramref name="force"/>.</summary>
    public bool CloseTab(CodeBuffer b, bool force = false)
    {
        if (b.Dirty && !force)
        {
            _closing = b;
            return false;
        }
        int i = _tabs.IndexOf(b);
        if (ReferenceEquals(_closing, b))
            _closing = null;
        if (i < 0)
            return true;
        if (b.Dirty || b.DiagsVersion >= 0)
            Intel.DropOverlay(b);
        _tabs.RemoveAt(i);
        _target.Remove(b);
        if (_active >= _tabs.Count)
            _active = _tabs.Count - 1;
        else if (i < _active)
            _active--;
        _selectTab = _active;
        _view.ClosePopups();
        S.SaveStateSoon();
        return true;
    }

    // ═════════════════════════════════════════════════════════════════════
    //  find / go to line
    // ═════════════════════════════════════════════════════════════════════

    public void OpenFind(bool replace)
    {
        _findOpen = true;
        _replaceOpen |= replace;
        _focusFind = true;
        if (Active is { HasSelection: true } b && b.Selection.Start.Line == b.Selection.End.Line)
            _find = b.SelectedText;
    }

    public void FindNext(bool backward)
    {
        if (Active is not { } b || FindOptions is not { } o)
            return;
        if (!b.FindNext(o, backward))
            S.Notify($"'{_find}' not found", EditorTheme.Warn);
    }

    public void OpenGoToLine()
    {
        _gotoOpen = true;
        _focusGoto = true;
        _goto = "";
    }

    // ═════════════════════════════════════════════════════════════════════
    //  frame
    // ═════════════════════════════════════════════════════════════════════

    protected override void Tick()
    {
        if (!_stashChecked)
        {
            _stashChecked = true;
            RestoreStash();
        }
        Intel.Tick(_tabs);
        var now = ImGui.GetTime();
        if (now - _diskCheck > 1.0)
        {
            _diskCheck = now;
            foreach (var b in _tabs.ToList())
                if (b.CheckDisk())
                {
                    if (!b.Conflict)
                        Intel.DropOverlay(b);
                    else
                        S.Notify($"{Path.GetFileName(b.File)} changed on disk while you have unsaved edits", EditorTheme.Warn);
                }
        }
    }

    protected override void DrawContent()
    {
        _findFocused = false;
        if (_tabs.Count == 0)
        {
            EditorTheme.Hint("Select a node and click its creation site, a console error, or a .cs / .ts file in Files. Every file opens as an editable tab: Ctrl+S saves it and the game reloads.");
            return;
        }
        // ── tabs ──
        ImGui.BeginDisabled(_history.Count == 0);
        if (ImGui.ArrowButton("##sback", ImGuiDir.Left))
        {
            var (f, l) = _history[^1];
            _history.RemoveAt(_history.Count - 1);
            Show(f, l);
            if (_history.Count > 0)
                _history.RemoveAt(_history.Count - 1);
        }
        ImGui.EndDisabled();
        EditorTheme.Tooltip("Back");
        ImGui.SameLine();
        if (ImGui.BeginTabBar("##srctabs", ImGuiTabBarFlags.Reorderable | ImGuiTabBarFlags.FittingPolicyScroll | ImGuiTabBarFlags.TabListPopupButton))
        {
            for (int i = 0; i < _tabs.Count; i++)
            {
                var b = _tabs[i];
                bool open = true;
                var flags = (b.Dirty ? ImGuiTabItemFlags.UnsavedDocument : ImGuiTabItemFlags.None) | (i == _selectTab ? ImGuiTabItemFlags.SetSelected : ImGuiTabItemFlags.None);
                int errs = b.Diags.Count(d => d.Severity == "error");
                var label = Path.GetFileName(b.File) + (errs > 0 ? $" ({errs})" : "") + "###tab" + b.File;
                if (errs > 0)
                    ImGui.PushStyleColor(ImGuiCol.Text, EditorTheme.Err);
                bool sel = ImGui.BeginTabItem(label, ref open, flags);
                if (errs > 0)
                    ImGui.PopStyleColor();
                if (ImGui.IsItemHovered())
                    EditorTheme.TipNow(CreationSites.Relative(b.File, S.ProjectRoot) + (b.Dirty ? "\nunsaved edits (Ctrl+S)" : "") + (b.ReadOnly ? "\nread-only" : ""));
                if (ImGui.BeginPopupContextItem($"##tabctx{i}"))
                {
                    if (ImGui.MenuItem("Save", "Ctrl+S", false, b.Dirty))
                        SaveBuffer(b);
                    if (ImGui.MenuItem("Close", "Ctrl+W"))
                        CloseTab(b);
                    if (ImGui.MenuItem("Close others"))
                    foreach (var o in _tabs.Where(t => !ReferenceEquals(t, b) && !t.Dirty).ToList())
                        CloseTab(o);
                    if (ImGui.MenuItem("Revert to the file", null, false, b.Dirty))
                    {
                        b.ReloadFromDisk();
                        Intel.DropOverlay(b);
                    }
                    if (ImGui.MenuItem("Copy path"))
                        ImGui.SetClipboardText(b.File);
                    if (ImGui.MenuItem("Open in code editor"))
                        S.OpenInEditor(b.File, b.Caret.Line + 1, b.Caret.Col + 1);
                    ImGui.EndPopup();
                }
                if (sel)
                {
                    if (_active != i)
                    {
                        _active = i;
                        _view.ClosePopups();
                    }
                    ImGui.EndTabItem();
                }
                if (!open)
                    CloseTab(b);
            }
            _selectTab = -1;
            ImGui.EndTabBar();
        }
        var cur = Active;
        if (cur == null)
            return;

        // ── info row ──
        ImGui.TextUnformatted(CreationSites.Relative(cur.File, S.ProjectRoot));
        ImGui.SameLine();
        EditorTheme.Dim($":{cur.Caret.Line + 1}:{cur.Caret.Col + 1}{(cur.HasSelection ? $"  ({cur.SelectedText.Length} selected)" : "")}{(cur.ReadOnly ? "  read-only" : "")}");
        ImGui.SameLine();
        ImGui.BeginDisabled(!cur.Dirty || cur.ReadOnly);
        if (ImGui.SmallButton("Save"))
            SaveBuffer(cur);
        ImGui.EndDisabled();
        EditorTheme.Tooltip("Ctrl+S (Ctrl+Shift+S: every open file). A project file hot-reloads the game.");
        ImGui.SameLine();
        if (ImGui.SmallButton($"{Icons.Code} Open in editor"))
            S.OpenInEditor(cur.File, cur.Caret.Line + 1, cur.Caret.Col + 1);
        EditorTheme.Tooltip(S.Settings.OpenCommand);
        ImGui.SameLine();
        if (ImGui.SmallButton("Copy ±20"))
        {
            ImGui.SetClipboardText(Excerpt(cur.File, cur.Caret.Line + 1, 20));
            S.Notify("Code excerpt copied");
        }
        ImGui.SameLine();
        if (ImGui.SmallButton($"{Icons.Search} Find"))
            OpenFind(false);
        ImGui.SameLine();
        if (ImGui.SmallButton("⤢"))
            DockWith(DockLayout.Viewport);
        EditorTheme.Tooltip("Room to write: move the code editor next to the Viewport (drag its tab back to dock it elsewhere)");
        EditorTheme.Tooltip("Ctrl+F find · Ctrl+H replace · F3 / Shift+F3 next / previous · Ctrl+G go to line");
        ImGui.SameLine();
        int e = 0, w = 0;
        foreach (var b in _tabs)
        foreach (var d in b.Diags)
        {
            if (d.Severity == "error")
                e++;
            else if (d.Severity == "warning")
                w++;
        }
        int buildErrs = BuildErrors().Count;
        ImGui.PushStyleColor(ImGuiCol.Text, e + buildErrs > 0 ? EditorTheme.Err : w > 0 ? EditorTheme.Warn : EditorTheme.TextDim);
        if (ImGui.SmallButton($"{Icons.Error} {e}  {Icons.Warning} {w}  Problems"))
            _problemsOpen = !_problemsOpen;
        ImGui.PopStyleColor();
        EditorTheme.Tooltip("Errors and warnings of the open files (live, as you type) and the last build's errors");
        if (CodeIntel.Supports(cur))
        {
            ImGui.SameLine();
            if (!RoslynBridge.Ready)
                EditorTheme.Dim(RoslynBridge.Error != null ? "C#: unavailable" : $"C#: loading {FeatureUi.Spinner}");
            else if (cur.DiagsVersion != cur.Version)
                EditorTheme.Dim($"checking {FeatureUi.Spinner}");
            else
                EditorTheme.Dim("C# ✓");
        }

        // ── conflict ──
        if (cur.Conflict)
        {
            EditorTheme.Colored(EditorTheme.Warn, $"{Icons.Warning} {Path.GetFileName(cur.File)} changed on disk, and you have unsaved edits.");
            ImGui.SameLine();
            if (ImGui.SmallButton("Take the file"))
            {
                cur.ReloadFromDisk();
                Intel.DropOverlay(cur);
            }
            EditorTheme.Tooltip("Replace your text with the file's (Ctrl+Z gets yours back)");
            ImGui.SameLine();
            if (ImGui.SmallButton("Keep mine"))
                cur.Conflict = false;
            EditorTheme.Tooltip("Keep editing; Ctrl+S writes your version over the file");
        }

        // ── find / replace / go to line ──
        if (_findOpen)
            DrawFindBar(cur);
        if (_gotoOpen)
            DrawGoTo(cur);

        // ── the code ──
        var avail = ImGui.GetContentRegionAvail();
        float probH = _problemsOpen ? MathF.Min(180, avail.Y * 0.4f) : 0;
        _target.TryGetValue(cur, out var target);
        _view.Draw(cur, new Vector2(avail.X, MathF.Max(60, avail.Y - probH - (probH > 0 ? 4 : 0))), target);
        if (_view.Focused && cur.Version > 0 && target > 0 && cur.Caret.Line + 1 != target && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
            _target.Remove(cur);
        if (_problemsOpen)
            DrawProblems(probH);
    }

    private void DrawFindBar(CodeBuffer b)
    {
        ImGui.SetNextItemWidth(220);
        if (_focusFind)
        {
            ImGui.SetKeyboardFocusHere();
            _focusFind = false;
        }
        bool enter = ImGui.InputTextWithHint("##find", "find", ref _find, 400, ImGuiInputTextFlags.EnterReturnsTrue);
        _findFocused |= ImGui.IsItemActive();
        if (enter)
        {
            FindNext(ImGui.GetIO().KeyShift);
            _focusFind = true;
        }
        ImGui.SameLine();
        if (EditorTheme.Toggle("Aa", _matchCase, "Match case"))
            _matchCase = !_matchCase;
        ImGui.SameLine();
        if (EditorTheme.Toggle("W", _wholeWord, "Whole word"))
            _wholeWord = !_wholeWord;
        ImGui.SameLine();
        if (EditorTheme.Toggle(".*", _regex, "Regular expression"))
            _regex = !_regex;
        ImGui.SameLine();
        if (ImGui.ArrowButton("##fprev", ImGuiDir.Up))
            FindNext(true);
        ImGui.SameLine();
        if (ImGui.ArrowButton("##fnext", ImGuiDir.Down))
            FindNext(false);
        ImGui.SameLine();
        if (FindOptions is { } o)
            EditorTheme.Dim($"{b.CountMatches(o)} found");
        ImGui.SameLine();
        if (!_replaceOpen && ImGui.SmallButton("Replace…"))
            _replaceOpen = true;
        ImGui.SameLine();
        if (ImGui.SmallButton("×##fclose") || (_findFocused && ImGui.IsKeyPressed(ImGuiKey.Escape)))
        {
            _findOpen = _replaceOpen = false;
            _view.FocusNextFrame();
        }
        if (_replaceOpen)
        {
            ImGui.SetNextItemWidth(220);
            ImGui.InputTextWithHint("##replace", "replace with", ref _replaceWith, 400);
            _findFocused |= ImGui.IsItemActive();
            ImGui.SameLine();
            ImGui.BeginDisabled(b.ReadOnly || FindOptions == null);
            if (ImGui.SmallButton("Replace") && FindOptions is { } ro)
                b.ReplaceNext(ro, _replaceWith);
            ImGui.SameLine();
            if (ImGui.SmallButton("Replace all") && FindOptions is { } ra)
                S.Notify($"Replaced {b.ReplaceAll(ra, _replaceWith)} (Ctrl+Z undoes)");
            ImGui.EndDisabled();
        }
    }

    private void DrawGoTo(CodeBuffer b)
    {
        ImGui.SetNextItemWidth(120);
        if (_focusGoto)
        {
            ImGui.SetKeyboardFocusHere();
            _focusGoto = false;
        }
        if (ImGui.InputTextWithHint("##goto", $"line (1–{b.Lines.Count})", ref _goto, 16, ImGuiInputTextFlags.EnterReturnsTrue | ImGuiInputTextFlags.CharsDecimal))
        {
            if (int.TryParse(_goto, out var l))
            {
                b.MoveTo(new TextPos(Math.Clamp(l, 1, b.Lines.Count) - 1, 0), false);
                _view.CenterOn(b, l - 1);
            }
            _gotoOpen = false;
            _view.FocusNextFrame();
        }
        _findFocused |= ImGui.IsItemActive();
        if (ImGui.IsItemActive() && ImGui.IsKeyPressed(ImGuiKey.Escape))
        {
            _gotoOpen = false;
            _view.FocusNextFrame();
        }
        ImGui.SameLine();
        EditorTheme.Dim("Enter: go");
    }

    private static readonly Regex BuildErr = new(@"^(?<file>.+?)\((?<line>\d+),(?<col>\d+)\): (?<sev>error|warning) (?<id>\w+): (?<msg>.*)$");

    private List<(string File, int Line, int Col, string Sev, string Text)> BuildErrors()
    {
        var list = new List<(string, int, int, string, string)>();
        if (S.Host?.BuildInfo() is not { } bi || bi["errors"] is not JsonArray errs)
            return list;
        foreach (var e in errs)
        {
            var t = e?.ToString() ?? "";
            var m = BuildErr.Match(t);
            if (m.Success)
                list.Add((S.ResolveSource(m.Groups["file"].Value) ?? m.Groups["file"].Value, int.Parse(m.Groups["line"].Value), int.Parse(m.Groups["col"].Value), m.Groups["sev"].Value, $"{m.Groups["id"].Value}: {m.Groups["msg"].Value}"));
            else if (t.Length > 0)
                list.Add(("", 0, 0, "error", t));
        }
        return list;
    }

    private void DrawProblems(float h)
    {
        ImGui.BeginChild("##problems", new Vector2(0, h), ImGuiChildFlags.Borders);
        var rows = new List<(string File, int Line, int Col, string Sev, string Text, bool Build)>();
        foreach (var b in _tabs)
        foreach (var d in b.Diags)
            rows.Add((b.File, d.Line, d.Col, d.Severity, $"{d.Id}: {d.Message}", false));
        foreach (var (f, l, c, sev, t) in BuildErrors())
            if (!rows.Any(r => r.File == f && r.Line == l && r.Text == t))
                rows.Add((f, l, c, sev, t, true));
        if (rows.Count == 0)
            EditorTheme.Dim("No problems in the open files.");
        int i = 0;
        foreach (var r in rows.OrderBy(r => r.Sev == "error" ? 0 : r.Sev == "warning" ? 1 : 2).ThenBy(r => r.File).ThenBy(r => r.Line))
        {
            var col = r.Sev == "error" ? EditorTheme.Err : r.Sev == "warning" ? EditorTheme.Warn : EditorTheme.TextDim;
            ImGui.PushStyleColor(ImGuiCol.Text, col);
            var where = r.File.Length > 0 ? $"{CreationSites.Relative(r.File, S.ProjectRoot)}:{r.Line}:{r.Col}" : "";
            if (ImGui.Selectable($"{(r.Sev == "error" ? Icons.Error : Icons.Warning)} {where}  {r.Text}{(r.Build ? "  (build)" : "")}##p{i++}") && r.File.Length > 0)
                Show(r.File, r.Line, r.Col);
            ImGui.PopStyleColor();
            if (i > 600)
            {
                EditorTheme.Dim("…");
                break;
            }
        }
        ImGui.EndChild();
    }

    /// <summary>The close prompt: drawn by the shell every frame (also while this panel's tab is hidden — it is modal).</summary>
    internal void DrawPopups() => DrawClosePrompt();

    private void DrawClosePrompt()
    {
        if (_closing != null && !ImGui.IsPopupOpen("Unsaved changes##close"))
            ImGui.OpenPopup("Unsaved changes##close");
        bool open = true;
        if (ImGui.BeginPopupModal("Unsaved changes##close", ref open, ImGuiWindowFlags.AlwaysAutoResize))
        {
            var b = _closing;
            if (b == null)
            {
                ImGui.CloseCurrentPopup();
                ImGui.EndPopup();
                return;
            }
            ImGui.TextUnformatted($"Save the changes to {Path.GetFileName(b.File)} before closing?");
            EditorTheme.Dim("Your edits are lost if you don't save them.");
            if (ImGui.Button("Save"))
            {
                if (SaveBuffer(b))
                    CloseTab(b, force: true);
                _closing = null;
                ImGui.CloseCurrentPopup();
            }
            ImGui.SameLine();
            if (ImGui.Button("Don't save"))
            {
                CloseTab(b, force: true);
                _closing = null;
                ImGui.CloseCurrentPopup();
            }
            ImGui.SameLine();
            if (ImGui.Button("Cancel") || ImGui.IsKeyPressed(ImGuiKey.Escape))
            {
                _closing = null;
                ImGui.CloseCurrentPopup();
            }
            ImGui.EndPopup();
        }
        if (!open)
            _closing = null;
    }

    /// <summary>The close prompt is showing for this buffer (HTTP API).</summary>
    public CodeBuffer? Closing => _closing;

    // ═════════════════════════════════════════════════════════════════════
    //  state: across sessions (open tabs) and across hot reloads (everything)
    // ═════════════════════════════════════════════════════════════════════

    internal JsonObject Save() => new()
    {
        ["file"] = Active?.File,
        ["line"] = Active != null ? Active.Caret.Line + 1 : 0,
        ["tabs"] = new JsonArray(_tabs.Select(t => (JsonNode)new JsonObject { ["file"] = t.File, ["line"] = t.Caret.Line + 1 }).ToArray()),
    };

    internal void Restore(JsonObject o) => _pendingState = o;

    private string StashKey => "code:" + S.ProjectRoot;

    /// <summary>Before the program restarts (a save, Ctrl+R): keep every tab — unsaved text, caret, scroll, undo — in the host.</summary>
    internal void StashForReload()
    {
        if (S.Host?.Store is not { } store)
            return;
        try
        {
            var j = new JsonObject
            {
                ["tabs"] = new JsonArray(_tabs.Select(t => (JsonNode)t.Stash()).ToArray()),
                ["active"] = _active,
                ["find"] = _find,
                ["findOpen"] = _findOpen,
                ["problems"] = _problemsOpen,
                ["targets"] = new JsonObject(_target.Select(kv => KeyValuePair.Create(kv.Key.File, (JsonNode?)kv.Value))),
            };
            store[StashKey] = j.ToJsonString();
        }
        catch (Exception e) { System.Console.Error.WriteLine($"[editor] could not keep the open files: {e.Message}"); }
    }

    private void RestoreStash()
    {
        if (S.Host?.Store is { } store && store.TryGetValue(StashKey, out var s))
        {
            try
            {
                var j = JsonNode.Parse(s)!.AsObject();
                var targets = j["targets"] as JsonObject;
                foreach (var t in (j["tabs"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
                    if (CodeBuffer.FromStash(t) is { } b)
                    {
                        _tabs.Add(b);
                        _view.RestoreScroll(b);
                        if (targets?[b.File] is JsonValue tv)
                            _target[b] = tv.GetValue<int>();
                    }
                _active = Math.Clamp(j["active"]?.GetValue<int>() ?? 0, -1, _tabs.Count - 1);
                _selectTab = _active;
                _find = j["find"]?.GetValue<string>() ?? "";
                _findOpen = j["findOpen"]?.GetValue<bool>() == true;
                _problemsOpen = j["problems"]?.GetValue<bool>() == true;
                if (Active is { } a)
                    _view.RestoreScroll(a);
                _pendingState = null;
                return;
            }
            catch (Exception e) { System.Console.Error.WriteLine($"[editor] could not restore the open files: {e.Message}"); }
        }
        if (_pendingState is { } o)
        {
            _pendingState = null;
            foreach (var t in (o["tabs"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
                if (t["file"]?.GetValue<string>() is { } f && OpenBuffer(f) is { } b)
                    b.MoveTo(new TextPos(Math.Max(0, (t["line"]?.GetValue<int>() ?? 1) - 1), 0), false);
            if (o["file"]?.GetValue<string>() is { } af && OpenBuffer(af) is { } ab)
            {
                Activate(ab);
                int line = o["line"]?.GetValue<int>() ?? 1;
                ab.MoveTo(new TextPos(Math.Max(0, line - 1), 0), false);
                _view.CenterOn(ab, line - 1);
            }
        }
    }

    // ═════════════════════════════════════════════════════════════════════
    //  helpers used elsewhere
    // ═════════════════════════════════════════════════════════════════════

    /// <summary>The lines of a file (an open buffer's unsaved text counts) — for the context export and /editor/source.</summary>
    public static string[]? ReadLines(string file)
    {
        try
        {
            if (EditorShell.Current?.Source is { } p && p.Find(file) is { Dirty: true } b)
                return b.Lines.ToArray();
            return System.IO.File.ReadAllLines(file);
        }
        catch { return null; }
    }

    public static string Excerpt(string file, int line, int radius)
    {
        var lines = ReadLines(file);
        if (lines == null)
            return "";
        int a = Math.Max(1, line - radius), b = Math.Min(lines.Length, line + radius);
        var sb = new System.Text.StringBuilder();
        for (int i = a; i <= b; i++)
            sb.Append(i == line ? ">" : " ").Append(i.ToString().PadLeft(5)).Append("  ").AppendLine(lines[i - 1]);
        return sb.ToString();
    }

    /// <summary>Plain text with markdown cues: headings bright, code spans and fences in the code colour, quotes dim.</summary>
    internal static List<Tok>[] MarkdownTokens(string[] lines)
    {
        var res = new List<Tok>[lines.Length];
        bool fence = false;
        for (int i = 0; i < lines.Length; i++)
        {
            var l = lines[i].Replace("\t", "    ");
            var t = new List<Tok>();
            if (l.TrimStart().StartsWith("```"))
            {
                fence = !fence;
                t.Add(new Tok(l, EditorTheme.TextDim));
            }
            else if (fence)
                t.Add(new Tok(l, EditorTheme.SynString));
            else if (l.StartsWith('#'))
                t.Add(new Tok(l, EditorTheme.Accent));
            else if (l.TrimStart().StartsWith('>'))
                t.Add(new Tok(l, EditorTheme.TextDim));
            else
            {
                var parts = l.Split('`');
                for (int k = 0; k < parts.Length; k++)
                    if (parts[k].Length > 0 || k == 0 || k % 2 == 1)
                        t.Add(new Tok(k % 2 == 1 ? (k == parts.Length - 1 ? "`" + parts[k] : $"`{parts[k]}`") : parts[k], k % 2 == 1 ? EditorTheme.SynType : EditorTheme.Text));
            }
            res[i] = t;
        }
        return res;
    }
}

internal readonly record struct Tok(string Text, Vector4 Color);

/// <summary>A small C# (and JSON) lexer for the source viewer: keywords, types, methods, strings (incl. verbatim and
/// raw), comments (incl. block), numbers, preprocessor. Tabs become 4 spaces.</summary>
internal static class CSharpHighlighter
{
    private static readonly HashSet<string> Keywords = new(StringComparer.Ordinal)
    {
        "abstract","as","base","bool","break","byte","case","catch","char","checked","class","const","continue","decimal","default","delegate","do",
        "double","else","enum","event","explicit","extern","false","finally","fixed","float","for","foreach","goto","if","implicit","in","int",
        "interface","internal","is","lock","long","namespace","new","null","object","operator","out","override","params","private","protected",
        "public","readonly","ref","return","sbyte","sealed","short","sizeof","stackalloc","static","string","struct","switch","this","throw","true",
        "try","typeof","uint","ulong","unchecked","unsafe","ushort","using","virtual","void","volatile","while","var","record","init","required",
        "get","set","value","async","await","yield","partial","where","when","and","or","not","with","nameof","dynamic","global","file","scoped",
    };

    public static List<Tok>[] Tokenize(string[] lines, bool json)
    {
        var result = new List<Tok>[lines.Length];
        bool inBlock = false, inRaw = false, inVerbatim = false;
        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Replace("\t", "    ");
            var toks = new List<Tok>();
            int p = 0;
            void Emit(int end, Vector4 c)
            {
                if (end > p)
                    toks.Add(new Tok(line[p..end], c));
                p = end;
            }
            while (p < line.Length)
            {
                if (inBlock)
                {
                    int e = line.IndexOf("*/", p, StringComparison.Ordinal);
                    if (e < 0)
                    {
                        Emit(line.Length, EditorTheme.SynComment);
                        break;
                    }
                    Emit(e + 2, EditorTheme.SynComment);
                    inBlock = false;
                    continue;
                }
                if (inRaw || inVerbatim)
                {
                    int e = inRaw ? line.IndexOf("\"\"\"", p, StringComparison.Ordinal) : FindVerbatimEnd(line, p);
                    if (e < 0)
                    {
                        Emit(line.Length, EditorTheme.SynString);
                        break;
                    }
                    Emit(e + (inRaw ? 3 : 1), EditorTheme.SynString);
                    inRaw = inVerbatim = false;
                    continue;
                }
                char c = line[p];
                if (char.IsWhiteSpace(c))
                {
                    int e = p;
                    while (e < line.Length && char.IsWhiteSpace(line[e]))
                        e++;
                    Emit(e, EditorTheme.Text);
                    continue;
                }
                if (!json && c == '/' && p + 1 < line.Length && line[p + 1] == '/')
                {
                    Emit(line.Length, EditorTheme.SynComment);
                    break;
                }
                if (!json && c == '/' && p + 1 < line.Length && line[p + 1] == '*')
                {
                    inBlock = true;
                    int e = line.IndexOf("*/", p + 2, StringComparison.Ordinal);
                    if (e >= 0)
                    {
                        Emit(e + 2, EditorTheme.SynComment);
                        inBlock = false;
                    }
                    else
                    {
                        Emit(line.Length, EditorTheme.SynComment);
                        break;
                    }
                    continue;
                }
                if (!json && c == '#' && line.AsSpan(0, p).Trim().Length == 0)
                {
                    Emit(line.Length, EditorTheme.SynPre);
                    break;
                }
                if (c == '"' || ((c == '$' || c == '@') && p + 1 < line.Length && (line[p + 1] == '"' || line[p + 1] == '$' || line[p + 1] == '@')))
                {
                    int q = p;
                    bool verb = false;
                    while (q < line.Length && (line[q] == '$' || line[q] == '@'))
                    {
                        if (line[q] == '@')
                            verb = true;
                        q++;
                    }
                    if (q + 2 < line.Length && line[q] == '"' && line[q + 1] == '"' && line[q + 2] == '"')
                    {
                        int e = line.IndexOf("\"\"\"", q + 3, StringComparison.Ordinal);
                        if (e < 0)
                        {
                            inRaw = true;
                            Emit(line.Length, EditorTheme.SynString);
                            break;
                        }
                        Emit(e + 3, EditorTheme.SynString);
                        continue;
                    }
                    if (q < line.Length && line[q] == '"')
                    {
                        int e = verb ? FindVerbatimEnd(line, q + 1) : FindStringEnd(line, q + 1);
                        if (e < 0)
                        {
                            if (verb)
                                inVerbatim = true;
                            Emit(line.Length, EditorTheme.SynString);
                            break;
                        }
                        Emit(e + 1, EditorTheme.SynString);
                        continue;
                    }
                }
                if (c == '\'' && !json)
                {
                    int e = FindCharEnd(line, p + 1);
                    Emit(e < 0 ? line.Length : e + 1, EditorTheme.SynString);
                    continue;
                }
                if (char.IsDigit(c) || (c == '.' && p + 1 < line.Length && char.IsDigit(line[p + 1])))
                {
                    int e = p + 1;
                    while (e < line.Length && (char.IsLetterOrDigit(line[e]) || line[e] == '.' || line[e] == '_'))
                        e++;
                    Emit(e, EditorTheme.SynNumber);
                    continue;
                }
                if (char.IsLetter(c) || c == '_' || c == '@')
                {
                    int e = p + 1;
                    while (e < line.Length && (char.IsLetterOrDigit(line[e]) || line[e] == '_'))
                        e++;
                    var word = line[p..e];
                    int n = e;
                    while (n < line.Length && line[n] == ' ')
                        n++;
                    bool call = n < line.Length && (line[n] == '(' || line[n] == '<' && char.IsUpper(word[0]) && LooksGenericCall(line, n));
                    Vector4 col = json ? (word is "true" or "false" or "null" ? EditorTheme.SynKeyword : EditorTheme.Text)
                        : Keywords.Contains(word) ? EditorTheme.SynKeyword
                        : call ? EditorTheme.SynMethod
                        : char.IsUpper(word[0]) ? EditorTheme.SynType : EditorTheme.Text;
                    Emit(e, col);
                    continue;
                }
                Emit(p + 1, EditorTheme.TextDim);
            }
            result[i] = toks;
        }
        return result;
    }

    private static readonly HashSet<string> TsKeywords = new(StringComparer.Ordinal)
    {
        "abstract","any","as","async","await","bigint","boolean","break","case","catch","class","const","constructor","continue","debugger",
        "declare","default","delete","do","else","enum","export","extends","false","finally","for","from","function","get","if","implements",
        "import","in","infer","instanceof","interface","is","keyof","let","module","namespace","never","new","null","number","object","of",
        "override","private","protected","public","readonly","return","satisfies","set","static","string","super","switch","symbol","this",
        "throw","true","try","type","typeof","undefined","unique","unknown","var","void","while","with","yield","accessor",
    };

    /// <summary>TypeScript (and JavaScript): keywords, types, calls, '…' "…" and `…` strings (template literals may span
    /// lines), comments, numbers, <c>@Decorator</c>s. Tabs become 4 spaces.</summary>
    public static List<Tok>[] TokenizeTs(string[] lines)
    {
        var result = new List<Tok>[lines.Length];
        bool inBlock = false, inTemplate = false;
        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Replace("\t", "    ");
            var toks = new List<Tok>();
            int p = 0;
            void Emit(int end, Vector4 c)
            {
                if (end > p)
                    toks.Add(new Tok(line[p..end], c));
                p = end;
            }
            while (p < line.Length)
            {
                if (inBlock)
                {
                    int e = line.IndexOf("*/", p, StringComparison.Ordinal);
                    if (e < 0)
                    {
                        Emit(line.Length, EditorTheme.SynComment);
                        break;
                    }
                    Emit(e + 2, EditorTheme.SynComment);
                    inBlock = false;
                    continue;
                }
                if (inTemplate)
                {
                    int e = FindQuoteEnd(line, p, '`');
                    if (e < 0)
                    {
                        Emit(line.Length, EditorTheme.SynString);
                        break;
                    }
                    Emit(e + 1, EditorTheme.SynString);
                    inTemplate = false;
                    continue;
                }
                char c = line[p];
                if (char.IsWhiteSpace(c))
                {
                    int e = p;
                    while (e < line.Length && char.IsWhiteSpace(line[e]))
                        e++;
                    Emit(e, EditorTheme.Text);
                    continue;
                }
                if (c == '/' && p + 1 < line.Length && line[p + 1] == '/')
                {
                    Emit(line.Length, EditorTheme.SynComment);
                    break;
                }
                if (c == '/' && p + 1 < line.Length && line[p + 1] == '*')
                {
                    inBlock = true;
                    int e = line.IndexOf("*/", p + 2, StringComparison.Ordinal);
                    if (e >= 0)
                    {
                        Emit(e + 2, EditorTheme.SynComment);
                        inBlock = false;
                    }
                    else
                    {
                        Emit(line.Length, EditorTheme.SynComment);
                        break;
                    }
                    continue;
                }
                if (c is '"' or '\'')
                {
                    int e = FindQuoteEnd(line, p + 1, c);
                    Emit(e < 0 ? line.Length : e + 1, EditorTheme.SynString);
                    continue;
                }
                if (c == '`')
                {
                    int e = FindQuoteEnd(line, p + 1, '`');
                    if (e < 0)
                    {
                        inTemplate = true;
                        Emit(line.Length, EditorTheme.SynString);
                        break;
                    }
                    Emit(e + 1, EditorTheme.SynString);
                    continue;
                }
                if (char.IsDigit(c) || (c == '.' && p + 1 < line.Length && char.IsDigit(line[p + 1])))
                {
                    int e = p + 1;
                    while (e < line.Length && (char.IsLetterOrDigit(line[e]) || line[e] == '.' || line[e] == '_'))
                        e++;
                    Emit(e, EditorTheme.SynNumber);
                    continue;
                }
                if (c == '@' && p + 1 < line.Length && (char.IsLetter(line[p + 1]) || line[p + 1] == '_'))
                {
                    int e = p + 1;
                    while (e < line.Length && (char.IsLetterOrDigit(line[e]) || line[e] is '_' or '.'))
                        e++;
                    Emit(e, EditorTheme.SynType);
                    continue;   // a decorator: an engine attribute (@Export, @Tool)
                }
                if (char.IsLetter(c) || c is '_' or '$' or '#')
                {
                    int e = p + 1;
                    while (e < line.Length && (char.IsLetterOrDigit(line[e]) || line[e] is '_' or '$'))
                        e++;
                    var word = line[p..e];
                    int n = e;
                    while (n < line.Length && line[n] == ' ')
                        n++;
                    bool call = n < line.Length && (line[n] == '(' || line[n] == '<' && char.IsUpper(word[0]) && LooksGenericCall(line, n));
                    Vector4 col = TsKeywords.Contains(word) ? EditorTheme.SynKeyword
                        : call ? EditorTheme.SynMethod
                        : char.IsUpper(word[0]) ? EditorTheme.SynType : EditorTheme.Text;
                    Emit(e, col);
                    continue;
                }
                Emit(p + 1, EditorTheme.TextDim);
            }
            result[i] = toks;
        }
        return result;
    }

    private static int FindQuoteEnd(string s, int i, char q)
    {
        for (; i < s.Length; i++)
        {
            if (s[i] == '\\')
            {
                i++;
                continue;
            }
            if (s[i] == q)
                return i;
        }
        return -1;
    }

    private static bool LooksGenericCall(string line, int lt)
    {
        int depth = 0;
        for (int i = lt; i < line.Length && i < lt + 80; i++)
        {
            if (line[i] == '<')
                depth++;
            else if (line[i] == '>')
            {
                depth--;
                if (depth == 0)
                    return i + 1 < line.Length && line[i + 1] == '(';
            }
            else if (!(char.IsLetterOrDigit(line[i]) || line[i] is ',' or ' ' or '.' or '?' or '[' or ']' or '_'))
                return false;
        }
        return false;
    }

    private static int FindStringEnd(string s, int i)
    {
        for (; i < s.Length; i++)
        {
            if (s[i] == '\\')
            {
                i++;
                continue;
            }
            if (s[i] == '"')
                return i;
        }
        return -1;
    }

    private static int FindVerbatimEnd(string s, int i)
    {
        for (; i < s.Length; i++)
        {
            if (s[i] == '"')
            {
                if (i + 1 < s.Length && s[i + 1] == '"')
                {
                    i++;
                    continue;
                }
                return i;
            }
        }
        return -1;
    }

    private static int FindCharEnd(string s, int i)
    {
        for (; i < s.Length && i < s.Length; i++)
        {
            if (s[i] == '\\')
            {
                i++;
                continue;
            }
            if (s[i] == '\'')
                return i;
        }
        return -1;
    }
}

/// <summary>Where types are declared: a lazy scan of the project's .cs and .ts files (TypeScript scripts compile to real
/// C# classes of the same name; their generated C# under <c>obj/</c> is never indexed) and of the engine's sources when
/// the repository is next to the project. Rebuilt when a lookup misses or hits a moved declaration (at most every 2 s),
/// and after the editor creates a script.</summary>
internal static partial class SourceIndex
{
    private static Dictionary<string, (string File, int Line)>? _types;
    private static string? _root;
    private static DateTime _built;

    [GeneratedRegex(@"\b(?:class|struct|record|interface|enum)\s+(?<name>[A-Za-z_][A-Za-z0-9_]*)")]
    private static partial Regex DeclRx();
    /// <summary>A TypeScript declaration: <c>export class Door</c>, <c>export abstract class Base</c>, <c>export enum Kind</c>,
    /// <c>export default class</c>, <c>interface</c>, <c>type X =</c>, <c>declare class</c> (decorators such as
    /// <c>@Tool</c> sit on the line above, or before it on the same line).</summary>
    [GeneratedRegex(@"^\s*(?:@[A-Za-z_][\w.]*(?:\([^)]*\))?\s+)*(?:export\s+)?(?:default\s+)?(?:declare\s+)?(?:abstract\s+)?(?:const\s+)?(?:class|interface|enum|type)\s+(?<name>[A-Za-z_$][\w$]*)")]
    private static partial Regex TsDeclRx();

    /// <summary>Forget the index (a script was created, renamed or deleted): the next lookup rescans.</summary>
    public static void Invalidate() => _types = null;

    public static (string File, int Line)? FindType(EditorShell s, string name)
    {
        int tick = name.IndexOf('`');
        if (tick > 0)
            name = name[..tick];
        if (_types == null || _root != s.ProjectRoot)
            Build(s);
        bool found = _types!.TryGetValue(name, out var hit);
        if (found && Fresh(hit, name))
            return hit;
        if (MaybeRebuild(s))
            found = _types!.TryGetValue(name, out hit);   // a script saved since the scan
        return found && File.Exists(hit.File) ? hit : null;
    }

    /// <summary>Is the type declared in a TypeScript file of the project (a <c>.ts</c> script)?</summary>
    public static bool IsTypeScript(EditorShell s, Type t) => FindType(s, t.Name) is { } at && at.File.EndsWith(".ts", StringComparison.OrdinalIgnoreCase);

    /// <summary>The indexed line still declares the name (only re-read when the file changed since the scan).</summary>
    private static bool Fresh((string File, int Line) at, string name)
    {
        try
        {
            if (!File.Exists(at.File))
                return false;
            if (File.GetLastWriteTimeUtc(at.File) <= _built)
                return true;
            var line = File.ReadLines(at.File).Skip(at.Line - 1).FirstOrDefault();
            return line != null && line.Contains(name, StringComparison.Ordinal);
        }
        catch { return false; }
    }

    private static DateTime _checked;
    /// <summary>Rescan when some project code file is newer than the index (checked at most every 2 s).</summary>
    private static bool MaybeRebuild(EditorShell s)
    {
        var now = DateTime.UtcNow;
        if ((now - _checked).TotalSeconds < 2)
            return false;
        _checked = now;
        bool changed;
        try
        {
            changed = EnumerateCode(s.ProjectRoot).Any(f => File.GetLastWriteTimeUtc(f) > _built);
        }
        catch { changed = false; }
        if (!changed)
            return false;
        Build(s);
        return true;
    }

    public static IEnumerable<string> SourceRoots(EditorShell s)
    {
        yield return s.ProjectRoot;
        // the engine's sources, when the project lives inside the engine repository (src/Examples/X → src/BdvEngine)
        for (var d = new DirectoryInfo(s.ProjectRoot); d != null; d = d.Parent)
        {
            // (2026-12-14: and its plugins' sources beside it, BdvEngine.WebCompat and BdvEngine.Editor)
            var eng = Path.Combine(d.FullName, "src", "BdvEngine");
            if (Directory.Exists(eng) && eng != s.ProjectRoot)
            {
                foreach (var folder in EngineSourcePaths.FoldersBeside(eng))
                    yield return folder;
                break;
            }
            var eng2 = Path.Combine(d.FullName, "BdvEngine");
            if (File.Exists(Path.Combine(eng2, "BdvEngine.csproj")) && eng2 != s.ProjectRoot)
            {
                foreach (var folder in EngineSourcePaths.FoldersBeside(eng2))
                    yield return folder;
                break;
            }
        }
    }

    private static void Build(EditorShell s)
    {
        _root = s.ProjectRoot;
        _built = DateTime.UtcNow;
        var types = new Dictionary<string, (string, int)>();
        bool project = true;
        foreach (var root in SourceRoots(s))
        {
            // the project's TypeScript scripts first: a TS class's C# twin lives in obj/ (skipped), so the .ts is its source
            if (project)
                foreach (var f in EnumerateTs(root))
                {
                    string[] lines;
                    try
                    {
                        lines = File.ReadAllLines(f);
                    }
                    catch { continue; }
                    for (int i = 0; i < lines.Length; i++)
                    {
                        var l = lines[i];
                        if (!l.Contains("class ") && !l.Contains("interface ") && !l.Contains("enum ") && !l.Contains("type "))
                            continue;
                        if (TsDeclRx().Match(l) is { Success: true } m)
                            types.TryAdd(m.Groups["name"].Value, (f, i + 1));
                    }
                }
            project = false;
            foreach (var f in EnumerateCs(root))
            {
                string[] lines;
                try
                {
                    lines = File.ReadAllLines(f);
                }
                catch { continue; }
                for (int i = 0; i < lines.Length; i++)
                {
                    var l = lines[i];
                    if (!l.Contains("class ") && !l.Contains("struct ") && !l.Contains("record ") && !l.Contains("interface ") && !l.Contains("enum "))
                        continue;
                    var tl = l.TrimStart();
                    if (tl.StartsWith("//") || tl.StartsWith("*") || tl.StartsWith("///"))
                        continue;
                    foreach (Match m in DeclRx().Matches(l))
                        types.TryAdd(m.Groups["name"].Value, (f, i + 1));
                }
            }
        }
        _types = types;
    }

    /// <summary>The project's TypeScript sources (<c>.ts</c>, not <c>.d.ts</c>; bin / obj / node_modules skipped).</summary>
    public static IEnumerable<string> EnumerateTs(string root) => Enumerate(root, "*.ts").Where(f => !f.EndsWith(".d.ts", StringComparison.OrdinalIgnoreCase));

    /// <summary>The project's code: .cs and .ts files (the Files panel's search, asset usages).</summary>
    public static IEnumerable<string> EnumerateCode(string root) => EnumerateCs(root).Concat(EnumerateTs(root));

    public static IEnumerable<string> EnumerateCs(string root) => Enumerate(root, "*.cs");

    private static IEnumerable<string> Enumerate(string root, string pattern)
    {
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var d = stack.Pop();
            string[] files, dirs;
            try
            {
                files = Directory.GetFiles(d, pattern);
                dirs = Directory.GetDirectories(d);
            }
            catch { continue; }
            foreach (var f in files)
                yield return f;
            foreach (var sub in dirs)
            {
                var n = Path.GetFileName(sub);
                if (n.StartsWith('.') || n is "bin" or "obj" or "assets" or "shots" or "node_modules")
                    continue;
                try
                {
                    if (new DirectoryInfo(sub).LinkTarget != null)
                        continue;
                }
                catch { continue; }
                stack.Push(sub);
            }
        }
    }
}
