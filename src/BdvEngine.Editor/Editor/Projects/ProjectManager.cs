using System.Diagnostics;
using System.Numerics;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ImGuiNET;
using Silk.NET.OpenGL;

namespace BdvEngine.Editor;

/// <summary>
/// The Project Manager (Godot's): the editor's start screen when no project is open (<c>tools/bdv-editor</c> with no
/// target), and File ▸ Open Project… inside one. Lists the projects you opened before and the ones found in the scan
/// folders, each with a picture from its last session; opens one with its game arguments, creates one from a template
/// (<c>tools/bdv new</c>), and shows a project's compile errors when it doesn't build. HTTP: <c>/editor/projects/…</c>.
/// The list lives in <c>~/.bdv-editor/projects.json</c> (<see cref="ProjectRegistry"/>).
/// </summary>
internal sealed class ProjectManager
{
    private readonly EditorShell S;

    // list
    private List<ProjectEntry> _list = new();
    private double _listAt = -1;
    private int _scanGen = -1;
    private string _filter = "";
    private int _sort;   // 0 recent, 1 name, 2 kind
    private static readonly string[] SortNames = { "Last opened", "Name", "Kind" };
    private string? _selected;
    private string _args = "";
    private string? _argsFor;
    private bool _scrollToSelected;

    // modal (inside a project)
    private bool _modalRequest;

    // opening (Project Manager run)
    private string? _openingPath, _openingName;
    private readonly Stopwatch _openingClock = new();
    private string? _curName, _curNameFor;

    // dialogs
    private enum Sub
    {
        None, NewProject, OpenPath, ScanFolders, ImportWeb
    }
    private Sub _sub, _subRequest;
    private string _newName = "", _newTemplate = "topdown", _newDir = "", _subError = "", _pathInput = "";
    private Task<string>? _creating;
    // Import web game…: the game's folder, a name, how (link / copy / in-place), where, the URL arguments
    private string _impGame = "", _impName = "", _impDir = "", _impArgs = "";
    private int _impMode;   // 0 link (points at the game), 1 copy into the project, 2 in the game's folder
    private static readonly string[] ImportModes = { "Point at the game's folder (recommended)", "Copy the game into the project", "Inside the game's folder" };
    private Task<string?>? _picking;
    private Action<string>? _onPicked;
    private ProjectEntry? _confirm;
    private string _confirmArgs = "";

    // pictures
    private readonly Dictionary<string, (long Stamp, Texture? Tex)> _thumbs = new(StringComparer.Ordinal);
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    public ProjectManager(EditorShell shell)
    {
        S = shell;
        EditorApiRoutes.Register("projects", (_, cmd, q) => Api(cmd, q),
            "list?filter= | state | open?path=&args= | close | new?name=&template=topdown|3d|2d&dir=&open=0 | " +
            "import?game=&name=&dir=&mode=link|copy|in-place&args=&open=0 | show?dialog=new|open|scan|import | " +
            "scan?add=|remove=|rescan=1 | forget?path= | args?path=&args= | favorite?path=&on=1 | thumbnail?out=");
    }

    // ═════════════════════════════════════════════════════════════════════
    //  actions
    // ═════════════════════════════════════════════════════════════════════

    /// <summary>File ▸ Open Project… inside a project: the Project Manager as a window over the editor.</summary>
    public void Show()
    {
        _modalRequest = true;
        Refresh();
    }

    /// <summary>Open <paramref name="e"/> (with <paramref name="args"/>, else its saved arguments). Inside a project with
    /// unsaved scene edits, asks first unless <paramref name="force"/>.</summary>
    public string? Open(ProjectEntry e, string? args = null, bool force = false)
    {
        args ??= e.Args;
        if (e.Missing)
            return Fail($"{ProjectRegistry.Pretty(e.Path)} is gone (moved or deleted?)");
        if (S.Host == null)
            return Fail("Opening another project needs the editor host: tools/bdv-editor");
        if (!S.NoProject && S.SceneDirty && !force)
        {
            _confirm = e;
            _confirmArgs = args;
            return "unsaved scene edits";
        }
        _confirm = null;
        ProjectRegistry.Touch(e.Path, args);
        if (!S.NoProject)
        {
            CaptureThumbnail();
            S.SaveState();
        }
        _openingPath = e.Path;
        _openingName = e.Name;
        _openingClock.Restart();
        S.Host.OpenProject(e.Path, args);
        S.Notify($"Opening {e.Name}…");
        ImGui.CloseCurrentPopup();
        return null;
    }

    /// <summary>Close the project: back to the Project Manager.</summary>
    public string? Close()
    {
        if (S.Host == null)
            return Fail("Closing the project needs the editor host: tools/bdv-editor");
        if (!S.NoProject)
        {
            CaptureThumbnail();
            S.SaveState();
        }
        _openingPath = null;
        S.Host.CloseProject();
        return null;
    }

    private string Fail(string msg)
    {
        S.Notify(msg, EditorTheme.Err);
        return msg;
    }

    private void Refresh()
    {
        _listAt = -1;
    }

    private List<ProjectEntry> Projects()
    {
        double now = _clock.Elapsed.TotalSeconds;
        if (_listAt < 0 || now - _listAt > 5 || _scanGen != ProjectRegistry.ScanGeneration)
        {
            _scanGen = ProjectRegistry.ScanGeneration;
            _listAt = now;
            _list = ProjectRegistry.List();
            if (_selected == null || _list.All(p => p.Path != _selected))
                _selected = _list.Where(p => p.Path != CurrentProject).OrderByDescending(p => p.LastOpened ?? DateTime.MinValue).FirstOrDefault()?.Path;
        }
        return _list;
    }

    /// <summary>The project open in this editor (null in the Project Manager).</summary>
    private string? CurrentProject => S.NoProject ? null : S.ProjectKey;

    private List<ProjectEntry> Sorted(List<ProjectEntry> all)
    {
        IEnumerable<ProjectEntry> l = all;
        if (_filter.Length > 0)
            l = l.Where(p => p.Name.Contains(_filter, StringComparison.OrdinalIgnoreCase) || p.Path.Contains(_filter, StringComparison.OrdinalIgnoreCase)
                             || (p.Description?.Contains(_filter, StringComparison.OrdinalIgnoreCase) ?? false));
        var fav = l.OrderByDescending(p => p.Favorite);
        return (_sort switch
        {
            1 => fav.ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase),
            2 => fav.ThenBy(p => p.Kind).ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase),
            _ => fav.ThenByDescending(p => p.LastOpened ?? DateTime.MinValue).ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase),
        }).ToList();
    }

    // ═════════════════════════════════════════════════════════════════════
    //  drawing
    // ═════════════════════════════════════════════════════════════════════

    /// <summary>No project open: the whole window.</summary>
    public void DrawFullscreen()
    {
        float menuH = 0;
        if (ImGui.BeginMainMenuBar())
        {
            menuH = ImGui.GetWindowSize().Y;
            EditorTheme.Colored(EditorTheme.Accent, "BdvEditor");
            EditorTheme.Dim("Project Manager");
            if (ImGui.BeginMenu("Project"))
            {
                if (ImGui.MenuItem("New Project…", "Ctrl+N"))
                    OpenSub(Sub.NewProject);
                if (ImGui.MenuItem("Open Folder or File…", "Ctrl+O"))
                    OpenSub(Sub.OpenPath);
                if (ImGui.MenuItem("Import Web Game…", "Ctrl+I"))
                    OpenSub(Sub.ImportWeb);
                if (ImGui.MenuItem("Scan Folders…"))
                    OpenSub(Sub.ScanFolders);
                if (ImGui.MenuItem("Rescan", "F5"))
                {
                    ProjectRegistry.Rescan();
                    Refresh();
                }
                ImGui.Separator();
                if (ImGui.MenuItem("Preferences…"))
                    Dialogs.Open(DialogKind.Preferences, S);
                ImGui.EndMenu();
            }
            if (ImGui.BeginMenu("Help"))
            {
                foreach (var (label, file) in Docs())
                    if (ImGui.MenuItem(label))
                        OpenDoc(file);
                EditorTheme.Tooltip("Opens in your code editor (Preferences)");
                ImGui.EndMenu();
            }
            if (ProjectRegistry.EngineRoot is { } er)
            {
                var t = $"engine {ProjectRegistry.Pretty(er)}";
                float tw = ImGui.CalcTextSize(t).X + 16;
                ImGui.SameLine(MathF.Max(ImGui.GetCursorPosX() + 10, ImGui.GetWindowWidth() - tw));
                EditorTheme.Dim(t);
            }
            ImGui.EndMainMenuBar();
        }
        var vp = ImGui.GetMainViewport();
        ImGui.SetNextWindowPos(vp.WorkPos);
        ImGui.SetNextWindowSize(vp.WorkSize);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(18, 14));
        ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, 0);
        ImGui.Begin("##bdv_project_manager", ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoSavedSettings
                                             | ImGuiWindowFlags.NoBringToFrontOnFocus | ImGuiWindowFlags.NoDocking);
        ImGui.PopStyleVar(2);
        if (Opening() is { } op)
            DrawOpening(op.Path, op.Name);
        else
            DrawBody(modal: false);
        DrawSubDialogs();
        ImGui.End();
        _ = menuH;
    }

    /// <summary>Inside a project: the Project Manager window (File ▸ Open Project…), when asked for.</summary>
    public void DrawModal()
    {
        const string title = "Project Manager###bdv_pm";
        if (_modalRequest)
        {
            _modalRequest = false;
            ImGui.OpenPopup(title);
        }
        var vp = ImGui.GetMainViewport();
        ImGui.SetNextWindowSize(new Vector2(MathF.Min(1300, vp.WorkSize.X * 0.86f), MathF.Min(860, vp.WorkSize.Y * 0.86f)), ImGuiCond.Appearing);
        ImGui.SetNextWindowPos(vp.WorkPos + vp.WorkSize * 0.5f, ImGuiCond.Appearing, new Vector2(0.5f, 0.5f));
        bool open = true;
        if (!ImGui.BeginPopupModal(title, ref open, ImGuiWindowFlags.NoSavedSettings))
            return;
        DrawBody(modal: true);
        DrawSubDialogs();
        if (ImGui.IsKeyPressed(ImGuiKey.Escape, false) && _sub == Sub.None && !ImGui.GetIO().WantTextInput)
            ImGui.CloseCurrentPopup();
        ImGui.EndPopup();
    }

    private void DrawBody(bool modal)
    {
        var all = Projects();
        var shown = Sorted(all);
        float fs = ImGui.GetFontSize();

        // ── toolbar ──
        float right = ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X;
        ImGui.SetNextItemWidth(MathF.Min(360, ImGui.GetContentRegionAvail().X * 0.35f));
        ImGui.InputTextWithHint("##pm_filter", $"{Icons.Search}  Filter projects", ref _filter, 128);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(fs * 9);
        ImGui.Combo("##pm_sort", ref _sort, SortNames, SortNames.Length);
        EditorTheme.Tooltip("Sort (favourites stay on top)");
        string[] buttons = { "+ New Project", "Import web game…", "Open…", "Scan Folders…", Icons.Reload };
        float bw = buttons.Sum(b => ImGui.CalcTextSize(b).X + ImGui.GetStyle().FramePadding.X * 2) + ImGui.GetStyle().ItemSpacing.X * (buttons.Length - 1);
        ImGui.SameLine(MathF.Max(ImGui.GetCursorPosX() + 10, right - bw));
        ImGui.PushStyleColor(ImGuiCol.Button, EditorTheme.WithAlpha(EditorTheme.Accent, 0.55f));
        if (ImGui.Button(buttons[0]))
            OpenSub(Sub.NewProject);
        ImGui.PopStyleColor();
        EditorTheme.Tooltip("A new standard project from a template (scenes, scripts, resources — Godot-style)");
        ImGui.SameLine();
        if (ImGui.Button(buttons[1]))
            OpenSub(Sub.ImportWeb);
        EditorTheme.Tooltip("A web game (a Vite project: index.html + TypeScript, three.js / DOM) as an engine project. The game's folder stays\nthe source of truth: it keeps running in Chrome, and the editor recompiles and reloads it on every save.");
        ImGui.SameLine();
        if (ImGui.Button(buttons[2]))
            OpenSub(Sub.OpenPath);
        EditorTheme.Tooltip("Open a project folder (with a .csproj) or a sketch .cs file that is not in the list");
        ImGui.SameLine();
        if (ImGui.Button(buttons[3]))
            OpenSub(Sub.ScanFolders);
        EditorTheme.Tooltip("Folders the list looks through for projects");
        ImGui.SameLine();
        if (ImGui.Button(buttons[4]))
        {
            ProjectRegistry.Rescan();
            Refresh();
        }
        EditorTheme.Tooltip("Look through the scan folders again");
        ImGui.Spacing();

        // ── list | details ──
        var avail = ImGui.GetContentRegionAvail();
        float footer = ImGui.GetFrameHeightWithSpacing();
        float detailsW = Math.Clamp(avail.X * 0.32f, 280, 440);
        float listW = avail.X - detailsW - ImGui.GetStyle().ItemSpacing.X;
        ImGui.BeginChild("##pm_list", new Vector2(listW, avail.Y - footer), ImGuiChildFlags.Borders);
        DrawList(shown, all.Count);
        ImGui.EndChild();
        ImGui.SameLine();
        ImGui.BeginChild("##pm_details", new Vector2(detailsW, avail.Y - footer), ImGuiChildFlags.Borders);
        var sel = all.FirstOrDefault(p => p.Path == _selected);
        if (sel != null)
            DrawDetails(sel, modal);
        else
            DrawNoSelection(all.Count);
        ImGui.EndChild();

        // ── footer ──
        var folders = ProjectRegistry.DefaultScanFolders.Concat(ProjectRegistry.ScanFolders).Distinct().ToList();
        EditorTheme.Dim($"{all.Count} project{(all.Count == 1 ? "" : "s")}{(ProjectRegistry.Scanning ? "  ·  scanning…" : "")}  ·  {folders.Count} scan folder{(folders.Count == 1 ? "" : "s")}");
        if (ImGui.IsItemClicked())
            OpenSub(Sub.ScanFolders);
        EditorTheme.Tooltip("Projects are found in:\n" + string.Join("\n", folders.Select(ProjectRegistry.Pretty)) + "\n\nClick to change the scan folders");
        if (modal)
        {
            ImGui.SameLine(MathF.Max(ImGui.GetCursorPosX() + 10, right - fs * 13));
            if (ImGui.SmallButton("Close Project"))
                Close();
            EditorTheme.Tooltip("Back to the Project Manager (the window without a project)");
            ImGui.SameLine();
            if (ImGui.SmallButton("Cancel"))
                ImGui.CloseCurrentPopup();
        }
        Keys(shown, modal);
    }

    private void Keys(List<ProjectEntry> shown, bool modal)
    {
        var io = ImGui.GetIO();
        if (_sub != Sub.None || io.WantTextInput || shown.Count == 0)
            return;
        bool ctrl = io.KeyCtrl || io.KeySuper;
        if (ctrl && ImGui.IsKeyPressed(ImGuiKey.N, false))
        {
            OpenSub(Sub.NewProject);
            return;
        }
        if (ctrl && ImGui.IsKeyPressed(ImGuiKey.O, false))
        {
            OpenSub(Sub.OpenPath);
            return;
        }
        if (ctrl && ImGui.IsKeyPressed(ImGuiKey.I, false))
        {
            OpenSub(Sub.ImportWeb);
            return;
        }
        if (!modal && ImGui.IsKeyPressed(ImGuiKey.F5, false))
        {
            ProjectRegistry.Rescan();
            Refresh();
            return;
        }
        int i = shown.FindIndex(p => p.Path == _selected);
        if (ImGui.IsKeyPressed(ImGuiKey.DownArrow))
        {
            _selected = shown[Math.Min(shown.Count - 1, i + 1)].Path;
            _scrollToSelected = true;
        }
        else if (ImGui.IsKeyPressed(ImGuiKey.UpArrow))
        {
            _selected = shown[Math.Max(0, i - 1)].Path;
            _scrollToSelected = true;
        }
        else if ((ImGui.IsKeyPressed(ImGuiKey.Enter, false) || ImGui.IsKeyPressed(ImGuiKey.KeypadEnter, false)) && i >= 0 && _confirm == null)
            Open(shown[i], ArgsFor(shown[i]));
    }

    private string ArgsFor(ProjectEntry e) => _argsFor == e.Path ? _args : e.Args;

    private void DrawList(List<ProjectEntry> shown, int total)
    {
        if (total == 0)
        {
            ImGui.Spacing();
            EditorTheme.Dim(ProjectRegistry.Scanning ? "Looking for projects…" : "No projects yet.");
            EditorTheme.Dim("Create one with + New Project, or Open… a folder with a .csproj.");
            return;
        }
        if (shown.Count == 0)
        {
            EditorTheme.Dim($"Nothing matches \"{_filter}\".");
            return;
        }
        bool sections = _sort == 0 && _filter.Length == 0;
        int lastSection = -1;
        foreach (var e in shown)
        {
            int section = e.Favorite ? 0 : e.Known ? 1 : 2;
            if (sections && section != lastSection)
            {
                lastSection = section;
                if (ImGui.GetCursorPosY() > 10)
                    ImGui.Spacing();
                EditorTheme.Dim(section switch
                {
                    0 => $"{Icons.Star}  Favourites",
                    1 => "Recent",
                    _ => "In your folders"
                });
            }
            DrawRow(e);
        }
    }

    private void DrawRow(ProjectEntry e)
    {
        float fs = ImGui.GetFontSize();
        float rowH = MathF.Round(fs * 5.4f);
        float thumbH = rowH - 10, thumbW = MathF.Round(thumbH * 16f / 9f);
        var p = ImGui.GetCursorScreenPos();
        float w = ImGui.GetContentRegionAvail().X;
        bool sel = e.Path == _selected;
        bool current = e.Path == CurrentProject;
        ImGui.PushID(e.Path);
        if (ImGui.Selectable("##row", sel, ImGuiSelectableFlags.AllowDoubleClick, new Vector2(w, rowH)))
        {
            _selected = e.Path;
            if (ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left))
                Open(e, ArgsFor(e));
        }
        if (sel && _scrollToSelected)
        {
            ImGui.SetScrollHereY(0.5f);
            _scrollToSelected = false;
        }
        if (ImGui.BeginPopupContextItem("##ctx"))
        {
            _selected = e.Path;
            RowMenu(e);
            ImGui.EndPopup();
        }
        var dl = ImGui.GetWindowDrawList();
        var a = p + new Vector2(5, 5);
        DrawThumb(dl, e, a, new Vector2(thumbW, thumbH), rounding: 4);

        float x = a.X + thumbW + 14, y = p.Y + 6;
        dl.PushClipRect(new Vector2(x, p.Y), new Vector2(p.X + w - 6, p.Y + rowH), true);
        var head = EditorTheme.Or(EditorTheme.HeadFont);
        ImGui.PushFont(head);
        var nameSize = ImGui.CalcTextSize(e.Name);
        float headSize = ImGui.GetFontSize();
        ImGui.PopFont();
        dl.AddText(head, headSize, new Vector2(x, y), EditorTheme.U32(e.Missing ? EditorTheme.TextDim : EditorTheme.Text), e.Name);
        float px = x + nameSize.X + 10;
        Pill(dl, new Vector2(px, y + (nameSize.Y - fs) * 0.5f), e.KindLabel, KindColor(e.Kind), out var pillW);
        px += pillW + 6;
        if (current)
        {
            Pill(dl, new Vector2(px, y + (nameSize.Y - fs) * 0.5f), "open now", EditorTheme.Ok, out var cw);
            px += cw + 6;
        }
        if (e.Favorite)
            dl.AddText(new Vector2(px + 2, y + (nameSize.Y - fs) * 0.5f), EditorTheme.U32(EditorTheme.Warn), Icons.Star);
        y += nameSize.Y + 3;
        dl.AddText(new Vector2(x, y), EditorTheme.U32(EditorTheme.TextDim), ProjectRegistry.Pretty(e.Path));
        y += fs + 3;
        string line3 = e.Missing ? "folder not found — right-click to remove it from the list"
                     : e.Description is { Length: > 0 } d ? d
                     : "";
        if (line3.Length > 0)
        {
            dl.AddText(new Vector2(x, y), EditorTheme.U32(e.Missing ? EditorTheme.Err : EditorTheme.WithAlpha(EditorTheme.Text, 0.78f)), line3);
            y += fs + 3;
        }
        var meta = ProjectRegistry.Ago(e.LastOpened) + (e.Args.Length > 0 ? $"   ·   {e.Args}" : "");
        dl.AddText(new Vector2(x, y), EditorTheme.U32(EditorTheme.WithAlpha(EditorTheme.TextDim, 0.8f)), meta);
        dl.PopClipRect();
        ImGui.PopID();
    }

    private void RowMenu(ProjectEntry e)
    {
        if (ImGui.MenuItem("Open", "Enter", false, !e.Missing))
            Open(e, ArgsFor(e));
        if (ImGui.MenuItem(e.Favorite ? "Unfavourite" : "Favourite"))
        {
            ProjectRegistry.SetFavorite(e.Path, !e.Favorite);
            Refresh();
        }
        ImGui.Separator();
        if (ImGui.MenuItem("Show in Finder", null, false, !e.Missing))
            Reveal(e.Path);
        if (ImGui.MenuItem("Open Folder in Code Editor", null, false, !e.Missing))
            OpenInCode(e);
        if (RewindLauncher.App != null)
        {
            string game = e.GameDir ?? e.Path;
            if (ImGui.MenuItem("Play in Rewind", null, false, !e.Missing && RewindLauncher.Problem(game) == null))
                RewindLauncher.Play(S, game);
        }
        if (ImGui.MenuItem("Copy Path"))
            ImGui.SetClipboardText(e.Path);
        ImGui.Separator();
        if (ImGui.MenuItem("Remove from List", null, false, e.Path != CurrentProject))
        {
            ProjectRegistry.Forget(e.Path);
            _selected = null;
            Refresh();
        }
        EditorTheme.Tooltip("Only the list entry: the project's files stay where they are");
    }

    private void DrawDetails(ProjectEntry e, bool modal)
    {
        float w = ImGui.GetContentRegionAvail().X;
        var p = ImGui.GetCursorScreenPos();
        var size = new Vector2(w, MathF.Round(w * 9f / 16f));
        DrawThumb(ImGui.GetWindowDrawList(), e, p, size, rounding: 6);
        ImGui.Dummy(size);
        ImGui.Spacing();
        ImGui.PushFont(EditorTheme.Or(EditorTheme.HeadFont));
        ImGui.TextUnformatted(e.Name);
        ImGui.PopFont();
        if (ImGui.IsItemClicked() && e.Favorite)
        {
        }
        ImGui.SameLine();
        if (EditorTheme.Toggle(Icons.Star, e.Favorite, e.Favorite ? "Favourite (click to unpin)" : "Favourite: keep it at the top"))
        {
            ProjectRegistry.SetFavorite(e.Path, !e.Favorite);
            Refresh();
        }
        EditorTheme.Colored(KindColor(e.Kind), e.KindLabel);
        ImGui.SameLine();
        EditorTheme.Dim(e.Kind switch
        {
            "standard" => "scenes open in edit mode; ▶ plays them",
            "sketch" => "one file, runs live",
            "web" => "TypeScript + three.js; inspect its scenes and DOM live",
            _ => "the game runs; you inspect it live",
        });
        if (e.Description is { Length: > 0 } d)
        {
            ImGui.Spacing();
            EditorTheme.Wrapped(d);
        }
        ImGui.Spacing();
        EditorTheme.Dim(ProjectRegistry.Pretty(e.Path));
        if (ImGui.IsItemHovered())
            EditorTheme.TipNow(e.Path);
        if (e.GameDir != null && e.GameDir != e.Path)
        {
            EditorTheme.Dim($"game: {ProjectRegistry.Pretty(e.GameDir)}");
            if (ImGui.IsItemHovered())
                EditorTheme.TipNow("The game's own folder: the source of truth (it still runs in Chrome with npm run dev). Saving a .ts, .css or .html there reloads the page.");
            if (!Directory.Exists(e.GameDir))
                EditorTheme.Colored(EditorTheme.Err, $"{Icons.Warning} the game's folder is missing");
        }
        if (!e.Missing)
        {
            if (ImGui.SmallButton("Show in Finder"))
                Reveal(e.Path);
            ImGui.SameLine();
            if (ImGui.SmallButton("Open in Code Editor"))
                OpenInCode(e);
            ImGui.SameLine();
            if (ImGui.SmallButton("Copy Path"))
            {
                ImGui.SetClipboardText(e.Path);
                S.Notify("Path copied");
            }
        }
        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        // game arguments: edited here, saved for next time
        if (_argsFor != e.Path)
        {
            _argsFor = e.Path;
            _args = e.Args;
        }
        EditorTheme.Dim("Game arguments");
        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("##pm_args", e.Kind == "code" ? "e.g. --quick --seed 7" : e.Kind == "web" ? "e.g. --quick 1   (→ ?quick=1)" : "(none needed)", ref _args, 512);
        if (ImGui.IsItemDeactivatedAfterEdit())
        {
            ProjectRegistry.SetArgs(e.Path, _args);
            Refresh();
        }
        EditorTheme.Tooltip(e.Kind == "web" ? "The page's URL parameters: --quick dive --seed 3 becomes ?quick=dive&seed=3. Saved for this project."
                                            : "Passed to the game's Main, like `dotnet run -- <args>`. Saved for this project.");
        ImGui.Spacing();

        if (_confirm?.Path == e.Path)
        {
            EditorTheme.Colored(EditorTheme.Warn, $"{Icons.Warning} The scene you're editing has unsaved edits.");
            if (ImGui.Button("Save and Open"))
            {
                if (S.SaveScene())
                    Open(e, _confirmArgs, force: true);
            }
            ImGui.SameLine();
            if (ImGui.Button("Discard and Open"))
                Open(e, _confirmArgs, force: true);
            ImGui.SameLine();
            if (ImGui.Button("Cancel##confirm"))
                _confirm = null;
            return;
        }
        bool current = e.Path == CurrentProject;
        ImGui.BeginDisabled(e.Missing || S.Host == null);
        ImGui.PushStyleColor(ImGuiCol.Button, EditorTheme.WithAlpha(EditorTheme.Accent, 0.7f));
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, EditorTheme.WithAlpha(EditorTheme.Accent, 0.85f));
        if (ImGui.Button(current ? $"{Icons.Reload}  Restart with these arguments" : $"{Icons.Play}  Open {e.Name}", new Vector2(-1, ImGui.GetFrameHeight() * 1.6f)))
            Open(e, _args, force: false);
        ImGui.PopStyleColor(2);
        ImGui.EndDisabled();
        if (S.Host == null)
            EditorTheme.Dim("(needs the editor host: tools/bdv-editor)");
        EditorTheme.Dim($"{ProjectRegistry.Ago(e.LastOpened)}  ·  Enter or double-click opens");
        ImGui.Spacing();
        if (e.Known && !current && ImGui.SmallButton("Remove from List"))
        {
            ProjectRegistry.Forget(e.Path);
            _selected = null;
            Refresh();
        }
        _ = modal;
    }

    private void DrawNoSelection(int total)
    {
        ImGui.Spacing();
        ImGui.PushFont(EditorTheme.Or(EditorTheme.HeadFont));
        ImGui.TextUnformatted(total == 0 ? "Welcome" : "Pick a project");
        ImGui.PopFont();
        ImGui.Spacing();
        EditorTheme.Wrapped(total == 0
            ? "Create a project from a template with + New Project, or Open… a folder that has a .csproj referencing BdvEngine."
            : "Click a project to see it here; double-click or Enter opens it.");
        ImGui.Spacing();
        EditorTheme.Dim("Standard projects open in edit mode (Play / Stop).");
        EditorTheme.Dim("Code-first games run, and you inspect them live.");
        EditorTheme.Dim("Saving a .cs file recompiles and reloads either.");
    }

    // ── the project that is opening (Project Manager runs) ──

    private (string Path, string Name)? Opening()
    {
        if (!S.NoProject || S.Host == null)
            return null;
        var cur = S.Host.CurrentTarget is { } c ? ProjectRegistry.Normalize(c) : null;
        if (_openingPath != null)
        {
            // our request: queued, compiling, or (no switch after a while) refused by the host
            if (cur == _openingPath || _openingClock.Elapsed.TotalSeconds < 4)
                return (_openingPath, _openingName ?? Path.GetFileName(_openingPath));
            S.Notify($"The editor host didn't open {_openingName} (see the Console)", EditorTheme.Err);
            _openingPath = null;
        }
        if (cur == null)
            return null;
        if (_curNameFor != cur)
        {
            _curNameFor = cur;
            _curName = ProjectRegistry.Inspect(cur, out _)?.Name ?? Path.GetFileName(cur);
            _openingClock.Restart();
        }
        return (cur, _curName!);
    }

    private static readonly Regex RxErrorAt = new(@"^(.*?\.(?:cs|ts))\((\d+),(\d+)\)", RegexOptions.Compiled);   // C#, and TS scripts (relative)

    private void DrawOpening(string path, string name)
    {
        var b = S.Host?.BuildInfo();
        bool compiling = b?["compiling"]?.GetValue<bool>() == true;
        bool failed = b?["ok"]?.GetValue<bool>() == false;
        var errors = (b?["errors"] as JsonArray)?.Select(x => x?.ToString() ?? "").ToList() ?? new List<string>();
        var avail = ImGui.GetContentRegionAvail();
        float cw = MathF.Min(avail.X, failed ? 980 : 560);
        ImGui.SetCursorPos(new Vector2((avail.X - cw) * 0.5f + ImGui.GetCursorPosX(), MathF.Max(ImGui.GetCursorPosY(), avail.Y * (failed ? 0.16f : 0.3f))));
        ImGui.BeginChild("##pm_opening", new Vector2(cw, 0), ImGuiChildFlags.Borders | ImGuiChildFlags.AutoResizeY | ImGuiChildFlags.AlwaysUseWindowPadding);
        ImGui.PushFont(EditorTheme.Or(EditorTheme.HeadFont));
        ImGui.TextUnformatted(failed ? $"{name} doesn't compile" : $"Opening {name}");
        ImGui.PopFont();
        EditorTheme.Dim(ProjectRegistry.Pretty(path));
        ImGui.Spacing();
        double t = _openingClock.Elapsed.TotalSeconds;
        if (failed)
        {
            EditorTheme.Colored(EditorTheme.Err, $"{Icons.Error} {errors.Count} error{(errors.Count == 1 ? "" : "s")}. Fix them in your code editor and save: the project opens by itself.");
            ImGui.Spacing();
            float lineH = ImGui.GetTextLineHeightWithSpacing();
            float errH = MathF.Min(errors.Count * lineH + ImGui.GetStyle().WindowPadding.Y * 2 + 4, avail.Y * 0.55f);
            ImGui.BeginChild("##pm_errors", new Vector2(0, errH), ImGuiChildFlags.Borders);
            ImGui.PushFont(EditorTheme.Or(EditorTheme.MonoFont));
            for (int i = 0; i < errors.Count; i++)
            {
                var err = errors[i];
                var m = RxErrorAt.Match(err);
                var shown = m.Success && err.StartsWith(path, StringComparison.Ordinal) ? err[(path.Length + 1)..] : err;
                ImGui.PushStyleColor(ImGuiCol.Text, EditorTheme.Err);
                if (ImGui.Selectable($"{shown}##e{i}") && m.Success)
                {
                    var f = Path.IsPathRooted(m.Groups[1].Value) ? m.Groups[1].Value : Path.Combine(path, m.Groups[1].Value);
                    var why = S.Settings.OpenInCodeEditor(f, int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value));
                    if (why != null)
                        S.Notify($"Could not open the code editor: {why}", EditorTheme.Err);
                }
                ImGui.PopStyleColor();
                if (m.Success)
                    EditorTheme.Tooltip("Click: open this line in your code editor");
            }
            ImGui.PopFont();
            ImGui.EndChild();
            if (ImGui.Button($"{Icons.Reload}  Try Again"))
            {
                S.Host?.Rebuild();
                _openingClock.Restart();
            }
            EditorTheme.Tooltip("Compile it again now (saving a file does this too)");
            ImGui.SameLine();
            if (ImGui.Button("Back to Projects"))
                Close();
            ImGui.SameLine();
            if (ImGui.Button("Open Folder in Code Editor"))
            {
                var why = S.Settings.OpenFolderInCodeEditor(path);
                if (why != null)
                    S.Notify(why, EditorTheme.Err);
            }
        }
        else
        {
            int dots = (int)(t * 3) % 4;
            string step = compiling ? "Compiling" : b?["id"] == null ? "Starting the compiler" : "Loading the game";
            ImGui.TextUnformatted($"{Icons.Reload}  {step}{new string('.', dots),-3}   {t:0} s");
            EditorTheme.Dim(compiling && t < 30 ? "The first build of a project takes 5 to 15 seconds; after that, a save rebuilds in about a second."
                                                : "Big games take a few seconds to build their world.");
            ImGui.Spacing();
            if (ImGui.Button("Cancel"))
                Close();
            EditorTheme.Tooltip("Back to the Project Manager");
        }
        ImGui.EndChild();
    }

    // ═════════════════════════════════════════════════════════════════════
    //  dialogs: new project, open a path, scan folders
    // ═════════════════════════════════════════════════════════════════════

    private void OpenSub(Sub s)
    {
        _subRequest = s;
        _subError = "";
        if (s == Sub.ImportWeb)
        {
            if (_impDir.Length == 0)
                _impDir = ProjectRegistry.Pretty(ProjectRegistry.NewProjectDir);
            _impName = "";
        }
        if (s == Sub.NewProject)
        {
            _newName = UniqueName();
            _newDir = ProjectRegistry.Pretty(ProjectRegistry.NewProjectDir);
            var ts = ProjectRegistry.Templates();
            if (!ts.Contains(_newTemplate) && ts.Count > 0)
                _newTemplate = ts[0];
        }
        if (s == Sub.OpenPath)
            _pathInput = "";
    }

    private static string UniqueName()
    {
        var dir = ProjectRegistry.Normalize(ProjectRegistry.NewProjectDir);
        for (int i = 1; i < 1000; i++)
        {
            var n = i == 1 ? "MyGame" : $"MyGame{i}";
            if (!Directory.Exists(Path.Combine(dir, n)))
                return n;
        }
        return "MyGame";
    }

    private static readonly Dictionary<string, (string Title, string Text)> TemplateInfo = new()
    {
        ["topdown"] = ("Top-down", "A player walking a field seen from above, coins to pick up, rocks and a HUD."),
        ["3d"] = ("3D", "A player with a third-person follow camera, coins and a spinning ring in a lit 3D scene."),
        ["2d"] = ("2D", "A flat 2D scene: a player, stars to collect, a 2D camera."),
    };

    private void DrawSubDialogs()
    {
        PollTasks();
        string? title = (_sub == Sub.None ? _subRequest : _sub) switch
        {
            Sub.NewProject => "New Project###pm_new",
            Sub.OpenPath => "Open a Project###pm_path",
            Sub.ScanFolders => "Scan Folders###pm_scan",
            Sub.ImportWeb => "Import a Web Game###pm_import",
            _ => null,
        };
        if (title == null)
            return;
        if (_subRequest != Sub.None)
        {
            _sub = _subRequest;
            _subRequest = Sub.None;
            ImGui.OpenPopup(title);
        }
        var vp = ImGui.GetMainViewport();
        ImGui.SetNextWindowPos(vp.WorkPos + vp.WorkSize * 0.5f, ImGuiCond.Appearing, new Vector2(0.5f, 0.5f));
        bool open = true;
        if (!ImGui.BeginPopupModal(title, ref open, ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoSavedSettings))
        {
            _sub = Sub.None;
            return;
        }
        float fw = ImGui.GetFontSize() * 34;
        switch (_sub)
        {
            case Sub.NewProject:
                DrawNewProject(fw);
                break;
            case Sub.OpenPath:
                DrawOpenPath(fw);
                break;
            case Sub.ScanFolders:
                DrawScanFolders(fw);
                break;
            case Sub.ImportWeb:
                DrawImportWeb(fw);
                break;
        }
        if (_subError.Length > 0)
        {
            ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + fw);
            EditorTheme.Colored(EditorTheme.Err, _subError);
            ImGui.PopTextWrapPos();
        }
        if (ImGui.IsKeyPressed(ImGuiKey.Escape, false) && _creating == null)
        {
            _sub = Sub.None;
            ImGui.CloseCurrentPopup();
        }
        ImGui.EndPopup();
    }

    private void CloseSub()
    {
        _sub = Sub.None;
        ImGui.CloseCurrentPopup();
    }

    private void DrawNewProject(float fw)
    {
        EditorTheme.Dim("Name (also the folder's name)");
        ImGui.SetNextItemWidth(fw);
        if (ImGui.IsWindowAppearing())
            ImGui.SetKeyboardFocusHere();
        bool enter = ImGui.InputText("##pm_new_name", ref _newName, 64, ImGuiInputTextFlags.EnterReturnsTrue);
        ImGui.Spacing();
        EditorTheme.Dim("Template");
        foreach (var t in ProjectRegistry.Templates())
        {
            var (tt, tx) = TemplateInfo.TryGetValue(t, out var info) ? info : (t, "");
            bool sel = _newTemplate == t;
            var p = ImGui.GetCursorScreenPos();
            float h = ImGui.GetFontSize() * 2.9f;
            if (ImGui.Selectable($"##tpl{t}", sel, ImGuiSelectableFlags.None, new Vector2(fw, h)))
                _newTemplate = t;
            var dl = ImGui.GetWindowDrawList();
            dl.AddText(EditorTheme.Or(EditorTheme.UiFont), ImGui.GetFontSize(), p + new Vector2(8, 4), EditorTheme.U32(sel ? EditorTheme.Accent : EditorTheme.Text), $"{(sel ? "●" : "○")}  {tt}");
            dl.PushClipRect(p, p + new Vector2(fw, h), true);
            dl.AddText(p + new Vector2(28, 4 + ImGui.GetFontSize() * 1.25f), EditorTheme.U32(EditorTheme.TextDim), tx);
            dl.PopClipRect();
        }
        ImGui.Spacing();
        EditorTheme.Dim("Create in");
        ImGui.SetNextItemWidth(fw - ImGui.CalcTextSize("Browse…").X - ImGui.GetStyle().FramePadding.X * 2 - ImGui.GetStyle().ItemSpacing.X);
        ImGui.InputText("##pm_new_dir", ref _newDir, 512);
        ImGui.SameLine();
        if (ImGui.Button("Browse…##new"))
            PickFolder("Where should the new project go?", d => _newDir = ProjectRegistry.Pretty(d));
        var dest = Path.Combine(ProjectRegistry.Normalize(_newDir.Trim()), _newName.Trim());
        EditorTheme.Dim($"→ {ProjectRegistry.Pretty(dest)}");
        ImGui.Spacing();
        bool busy = _creating != null || _picking != null;
        ImGui.BeginDisabled(busy || _newName.Trim().Length == 0);
        ImGui.PushStyleColor(ImGuiCol.Button, EditorTheme.WithAlpha(EditorTheme.Accent, 0.7f));
        bool create = ImGui.Button(_creating != null ? "Creating…" : "Create and Open", new Vector2(ImGui.GetFontSize() * 10, 0)) || (enter && !busy);
        ImGui.PopStyleColor();
        ImGui.EndDisabled();
        ImGui.SameLine();
        if (ImGui.Button("Cancel##new"))
            CloseSub();
        if (create && _newName.Trim().Length > 0)
        {
            string name = _newName.Trim(), tpl = _newTemplate, dir = ProjectRegistry.Normalize(_newDir.Trim());
            _subError = "";
            _creating = Task.Run(() => ProjectRegistry.CreateProject(name, tpl, dir));
        }
    }

    private void DrawImportWeb(float fw)
    {
        float browseW = ImGui.CalcTextSize("Browse…").X + ImGui.GetStyle().FramePadding.X * 2 + ImGui.GetStyle().ItemSpacing.X;
        EditorTheme.Dim("The web game's folder (index.html + TypeScript sources, a Vite project)");
        ImGui.SetNextItemWidth(fw - browseW);
        if (ImGui.IsWindowAppearing())
            ImGui.SetKeyboardFocusHere();
        bool enter = ImGui.InputTextWithHint("##pm_imp_game", "~/Desktop/Work/my-game", ref _impGame, 1024, ImGuiInputTextFlags.EnterReturnsTrue);
        ImGui.SameLine();
        if (ImGui.Button("Browse…##impgame"))
            PickFolder("The web game's folder (with index.html)", d => { _impGame = ProjectRegistry.Pretty(d); if (_impName.Length == 0) _impName = Path.GetFileName(d); });
        var gameDir = ProjectRegistry.Normalize(_impGame.Trim());
        string? problem = _impGame.Trim().Length == 0 ? null : ProjectRegistry.WebGameProblem(gameDir);
        if (problem != null)
            EditorTheme.Colored(EditorTheme.Warn, problem);
        ImGui.Spacing();
        EditorTheme.Dim("Name (the project's folder name; empty: the game's)");
        ImGui.SetNextItemWidth(fw);
        ImGui.InputTextWithHint("##pm_imp_name", Path.GetFileName(gameDir), ref _impName, 64);
        ImGui.Spacing();
        EditorTheme.Dim("The project");
        for (int i = 0; i < ImportModes.Length; i++)
            if (ImGui.RadioButton(ImportModes[i], _impMode == i))
                _impMode = i;
        EditorTheme.Tooltip("Point at: a small project folder (project.json + .csproj) that builds the game from where it is — nothing is written into the game.\n" +
                            "Copy: the game is copied into <project>/game (node_modules linked).\nInside: project.json and the .csproj are written into the game's folder.");
        if (_impMode != 2)
        {
            ImGui.Spacing();
            EditorTheme.Dim("Create in");
            ImGui.SetNextItemWidth(fw - browseW);
            ImGui.InputText("##pm_imp_dir", ref _impDir, 512);
            ImGui.SameLine();
            if (ImGui.Button("Browse…##impdir"))
                PickFolder("Where should the project folder go?", d => _impDir = ProjectRegistry.Pretty(d));
            var name = _impName.Trim().Length > 0 ? _impName.Trim() : Path.GetFileName(gameDir);
            EditorTheme.Dim($"→ {ProjectRegistry.Pretty(Path.Combine(ProjectRegistry.Normalize(_impDir.Trim()), name))}");
        }
        ImGui.Spacing();
        EditorTheme.Dim("Starts with (the page's URL parameters, as app arguments)");
        ImGui.SetNextItemWidth(fw);
        ImGui.InputTextWithHint("##pm_imp_args", "--quick 1 --seed 7   (→ ?quick=1&seed=7)", ref _impArgs, 256);
        ImGui.Spacing();
        bool busy = _creating != null || _picking != null;
        ImGui.BeginDisabled(busy || _impGame.Trim().Length == 0 || problem != null);
        ImGui.PushStyleColor(ImGuiCol.Button, EditorTheme.WithAlpha(EditorTheme.Accent, 0.7f));
        bool go = ImGui.Button(_creating != null ? "Importing…" : "Import and Open", new Vector2(ImGui.GetFontSize() * 10, 0)) || (enter && !busy && problem == null);
        ImGui.PopStyleColor();
        ImGui.EndDisabled();
        ImGui.SameLine();
        if (ImGui.Button("Cancel##imp"))
            CloseSub();
        if (go && _impGame.Trim().Length > 0 && problem == null)
        {
            string game = gameDir, name = _impName.Trim(), dir = ProjectRegistry.Normalize(_impDir.Trim()), args = _impArgs.Trim();
            string mode = _impMode switch
            {
                1 => "copy",
                2 => "in-place",
                _ => "link"
            };
            _subError = "";
            _creating = Task.Run(() => ProjectRegistry.ImportWebGame(game, name.Length > 0 ? name : null, dir, mode, args));
        }
    }

    private void DrawOpenPath(float fw)
    {
        EditorTheme.Dim("A project folder (with a .csproj), its .csproj, or a sketch .cs file");
        ImGui.SetNextItemWidth(fw - ImGui.CalcTextSize("Browse…").X - ImGui.GetStyle().FramePadding.X * 2 - ImGui.GetStyle().ItemSpacing.X);
        if (ImGui.IsWindowAppearing())
            ImGui.SetKeyboardFocusHere();
        bool enter = ImGui.InputTextWithHint("##pm_path", "~/path/to/MyGame", ref _pathInput, 1024, ImGuiInputTextFlags.EnterReturnsTrue);
        ImGui.SameLine();
        if (ImGui.Button("Browse…##open"))
            PickFolder("Open a BdvEngine project folder", d => { _pathInput = ProjectRegistry.Pretty(d); TryOpenPath(); });
        ImGui.Spacing();
        ImGui.BeginDisabled(_pathInput.Trim().Length == 0);
        if (ImGui.Button("Open", new Vector2(ImGui.GetFontSize() * 8, 0)) || enter)
            TryOpenPath();
        ImGui.EndDisabled();
        ImGui.SameLine();
        if (ImGui.Button("Cancel##path"))
            CloseSub();
    }

    private void TryOpenPath()
    {
        var path = ProjectRegistry.Normalize(_pathInput.Trim());
        if (ProjectRegistry.Inspect(path, out var why) is { } e)
        {
            CloseSub();
            _selected = e.Path;
            Open(e, e.Args);
            Refresh();
            return;
        }
        // a folder of projects: scan it instead
        if (Directory.Exists(path))
        {
            ProjectRegistry.AddScanFolder(path);
            _subError = $"{ProjectRegistry.Pretty(path)} is not a project ({why}); it is now a scan folder — its projects show up in the list.";
            Refresh();
            return;
        }
        _subError = $"Can't open {ProjectRegistry.Pretty(path)}: {why}";
    }

    private void DrawScanFolders(float fw)
    {
        EditorTheme.Dim("The list shows every project in these folders (3 levels deep).");
        ImGui.Spacing();
        foreach (var f in ProjectRegistry.DefaultScanFolders)
        {
            ImGui.TextUnformatted(ProjectRegistry.Pretty(f));
            ImGui.SameLine();
            EditorTheme.Dim(Directory.Exists(f) ? "(always)" : "(always — doesn't exist yet)");
        }
        string? remove = null;
        foreach (var f in ProjectRegistry.ScanFolders)
        {
            ImGui.PushID(f);
            if (ImGui.SmallButton(Icons.Error))
                remove = f;
            EditorTheme.Tooltip("Stop scanning this folder");
            ImGui.SameLine();
            ImGui.TextUnformatted(ProjectRegistry.Pretty(f));
            if (!Directory.Exists(f))
            {
                ImGui.SameLine();
                EditorTheme.Colored(EditorTheme.Err, "(missing)");
            }
            ImGui.PopID();
        }
        if (remove != null)
        {
            ProjectRegistry.RemoveScanFolder(remove);
            Refresh();
        }
        ImGui.Spacing();
        ImGui.SetNextItemWidth(fw - ImGui.CalcTextSize("Browse…  Add").X - ImGui.GetStyle().FramePadding.X * 4 - ImGui.GetStyle().ItemSpacing.X * 2);
        bool enter = ImGui.InputTextWithHint("##pm_scan", "add a folder, e.g. ~/dev", ref _pathInput, 1024, ImGuiInputTextFlags.EnterReturnsTrue);
        ImGui.SameLine();
        if (ImGui.Button("Browse…##scan"))
            PickFolder("A folder with BdvEngine projects in it", d => { ProjectRegistry.AddScanFolder(d); Refresh(); });
        ImGui.SameLine();
        if ((ImGui.Button("Add") || enter) && _pathInput.Trim().Length > 0)
        {
            var d = ProjectRegistry.Normalize(_pathInput.Trim());
            if (Directory.Exists(d))
            {
                ProjectRegistry.AddScanFolder(d);
                _pathInput = "";
                _subError = "";
                Refresh();
            }
            else
                _subError = $"{ProjectRegistry.Pretty(d)} doesn't exist";
        }
        ImGui.Spacing();
        if (ImGui.Button("Done", new Vector2(ImGui.GetFontSize() * 8, 0)))
            CloseSub();
    }

    private void PollTasks()
    {
        if (_creating is { IsCompleted: true } c)
        {
            _creating = null;
            if (c.IsFaulted)
                _subError = c.Exception!.GetBaseException().Message;
            else
            {
                var dest = c.Result;
                var parent = Path.GetDirectoryName(dest)!;
                ProjectRegistry.NewProjectDir = parent;
                if (!ProjectRegistry.DefaultScanFolders.Contains(parent))
                    ProjectRegistry.AddScanFolder(parent);
                if (_sub is Sub.NewProject or Sub.ImportWeb)
                    CloseSub();
                if (ProjectRegistry.Inspect(dest, out var why) is { } e)
                {
                    _selected = e.Path;
                    Open(e, e.Args);
                }
                else
                    S.Notify($"Created {dest}, but it doesn't look like a project: {why}", EditorTheme.Err);
                Refresh();
            }
        }
        if (_picking is { IsCompleted: true } pk)
        {
            _picking = null;
            var r = pk.IsCompletedSuccessfully ? pk.Result : null;
            if (r != null)
                _onPicked?.Invoke(ProjectRegistry.Normalize(r));
            _onPicked = null;
        }
    }

    /// <summary>The system folder picker (macOS); elsewhere, type the path.</summary>
    private void PickFolder(string prompt, Action<string> picked)
    {
        if (!OperatingSystem.IsMacOS())
        {
            _subError = "Type the folder's path (no folder picker on this system)";
            return;
        }
        if (_picking != null)
            return;
        _onPicked = picked;
        _picking = Task.Run(() =>
        {
            try
            {
                var psi = new ProcessStartInfo("osascript") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
                psi.ArgumentList.Add("-e");
                psi.ArgumentList.Add($"POSIX path of (choose folder with prompt {FilePicker.AppleText(prompt)})");
                using var p = Process.Start(psi)!;
                var o = p.StandardOutput.ReadToEnd();
                p.WaitForExit();
                return p.ExitCode == 0 && o.Trim().Length > 0 ? o.Trim() : null;
            }
            catch { return (string?)null; }
        });
    }

    // ═════════════════════════════════════════════════════════════════════
    //  pictures
    // ═════════════════════════════════════════════════════════════════════

    private void DrawThumb(ImDrawListPtr dl, ProjectEntry e, Vector2 a, Vector2 size, float rounding)
    {
        dl.AddRectFilled(a, a + size, EditorTheme.U32(new Vector4(0.075f, 0.082f, 0.098f, 1)), rounding);
        var tex = Thumb(e);
        if (tex != null)
        {
            // cover the slot (crop the long side) so every row has the same 16:9 picture
            float ta = tex.Width / (float)Math.Max(1, tex.Height), sa = size.X / size.Y;
            Vector2 uv0 = Vector2.Zero, uv1 = Vector2.One;
            if (ta > sa)
            {
                float k = sa / ta;
                uv0.X = (1 - k) * 0.5f;
                uv1.X = 1 - uv0.X;
            }
            else
            {
                float k = ta / sa;
                uv0.Y = (1 - k) * 0.5f;
                uv1.Y = 1 - uv0.Y;
            }
            dl.AddImageRounded((IntPtr)tex.GlHandle, a, a + size, uv0, uv1, 0xFFFFFFFF, rounding);
        }
        else
        {
            // no picture yet: the initials on the project's colour
            var c = HueOf(e.Name);
            dl.AddRectFilled(a, a + size, EditorTheme.U32(new Vector4(c.X * 0.35f, c.Y * 0.35f, c.Z * 0.35f, 1)), rounding);
            var initials = new string(e.Name.Where(char.IsUpper).Take(2).ToArray());
            if (initials.Length == 0)
                initials = e.Name.Length > 0 ? e.Name[..1].ToUpperInvariant() : "?";
            var font = EditorTheme.Or(EditorTheme.HeadFont);
            float px = MathF.Min(size.Y * 0.42f, ImGui.GetFontSize() * 3);
            ImGui.PushFont(font);
            var ts = ImGui.CalcTextSize(initials) * (px / ImGui.GetFontSize());
            ImGui.PopFont();
            dl.AddText(font, px, a + (size - ts) * 0.5f, EditorTheme.U32(new Vector4(c.X, c.Y, c.Z, 0.9f)), initials);
        }
        dl.AddRect(a, a + size, EditorTheme.U32(new Vector4(1, 1, 1, 0.06f)), rounding);
    }

    private static Vector3 HueOf(string s)
    {
        uint h = 2166136261;
        foreach (var ch in s)
            h = (h ^ ch) * 16777619;
        float hue = (h % 360) / 360f;
        // a soft HSV → RGB (s 0.55, v 0.95)
        float r = Math.Clamp(MathF.Abs(hue * 6 - 3) - 1, 0, 1), g = Math.Clamp(2 - MathF.Abs(hue * 6 - 2), 0, 1), b = Math.Clamp(2 - MathF.Abs(hue * 6 - 4), 0, 1);
        return new Vector3(0.95f * (1 - 0.55f + 0.55f * r), 0.95f * (1 - 0.55f + 0.55f * g), 0.95f * (1 - 0.55f + 0.55f * b));
    }

    private Texture? Thumb(ProjectEntry e)
    {
        var f = e.ThumbFile;
        long stamp;
        try
        {
            var fi = new FileInfo(f);
            stamp = fi.Exists ? fi.LastWriteTimeUtc.Ticks : 0;
        }
        catch { stamp = 0; }
        if (_thumbs.TryGetValue(e.Path, out var t) && t.Stamp == stamp)
            return t.Tex;
        t.Tex?.Dispose();
        Texture? tex = null;
        if (stamp != 0)
        {
            try
            {
                var img = StbImageSharp.ImageResult.FromMemory(File.ReadAllBytes(f), StbImageSharp.ColorComponents.RedGreenBlueAlpha);
                tex = Texture.Create($"__project_{e.Name}", img.Width, img.Height, img.Data, new TextureOptions { Srgb = false, Wrap = TextureWrap.Clamp, Mipmaps = true, Smooth = true }, register: false);
            }
            catch { }
        }
        _thumbs[e.Path] = (stamp, tex);
        return tex;
    }

    /// <summary>Save what the Viewport shows as this project's Project Manager picture (480 px wide).</summary>
    public unsafe string? CaptureThumbnail(string? outPath = null)
    {
        if (S.NoProject)
            return null;
        var vp = S.Viewport;
        int w = vp.FbW, h = vp.FbH;
        if (vp.Fbo == 0 || w < 32 || h < 32)
            return null;
        try
        {
            var gl = Gfx.Ctx;   // [wave 3 editor] GL or WebGPU
            var px = new byte[w * h * 4];
            gl.BindFramebuffer(FramebufferTarget.ReadFramebuffer, vp.Fbo);
            gl.PixelStore(PixelStoreParameter.PackAlignment, 4);
            fixed (byte* p = px)
                gl.ReadPixels(0, 0, (uint)w, (uint)h, PixelFormat.Rgba, PixelType.UnsignedByte, p);
            gl.BindFramebuffer(FramebufferTarget.ReadFramebuffer, Gfx.DefaultFramebuffer);
            // box-filter down to 480 px wide, flipping to top-down rows
            int dw = Math.Min(480, w), dh = Math.Max(1, (int)MathF.Round(h * dw / (float)w));
            var dst = new byte[dw * dh * 4];
            double lum = 0, lum2 = 0;
            for (int y = 0; y < dh; y++)
            {
                int sy0 = y * h / dh, sy1 = Math.Max(sy0 + 1, (y + 1) * h / dh);
                for (int x = 0; x < dw; x++)
                {
                    int sx0 = x * w / dw, sx1 = Math.Max(sx0 + 1, (x + 1) * w / dw);
                    int r = 0, g = 0, b = 0, n = 0;
                    for (int sy = sy0; sy < sy1; sy++)
                    {
                        int row = (h - 1 - sy) * w;
                        for (int sx = sx0; sx < sx1; sx++)
                        {
                            int o = (row + sx) * 4;
                            r += px[o];
                            g += px[o + 1];
                            b += px[o + 2];
                            n++;
                        }
                    }
                    int d = (y * dw + x) * 4;
                    dst[d] = (byte)(r / n);
                    dst[d + 1] = (byte)(g / n);
                    dst[d + 2] = (byte)(b / n);
                    dst[d + 3] = 255;
                    double l = 0.2126 * dst[d] + 0.7152 * dst[d + 1] + 0.0722 * dst[d + 2];
                    lum += l;
                    lum2 += l * l;
                }
            }
            double mean = lum / (dw * dh), std = Math.Sqrt(Math.Max(0, lum2 / (dw * dh) - mean * mean));
            if (std < 2 && outPath == null)
                return null;   // a blank frame (still loading): keep the last picture
            // (keyed like the list's entries: the project's folder — a web project's game lives elsewhere)
            var file = outPath ?? EditorSettings.ProjectFileBase(S.ProjectKey) + ".png";
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            PngWriter.SavePng(file, dw, dh, dst);
            return file;
        }
        catch (Exception ex) { Console.Error.WriteLine($"[editor] project picture: {ex.Message}"); return null; }
    }

    // ═════════════════════════════════════════════════════════════════════
    //  helpers
    // ═════════════════════════════════════════════════════════════════════

    private static Vector4 KindColor(string kind) => kind switch
    {
        "standard" => EditorTheme.Ok,
        "sketch" => EditorTheme.Warn,
        "web" => new Vector4(0.72f, 0.62f, 0.98f, 1f),
        _ => EditorTheme.Accent,
    };

    private static void Pill(ImDrawListPtr dl, Vector2 at, string text, Vector4 color, out float width)
    {
        var font = EditorTheme.Or(EditorTheme.SmallFont);
        ImGui.PushFont(font);
        var ts = ImGui.CalcTextSize(text);
        float size = ImGui.GetFontSize();
        ImGui.PopFont();
        width = ts.X + 12;
        dl.AddRectFilled(at, at + new Vector2(width, ts.Y + 4), EditorTheme.U32(EditorTheme.WithAlpha(color, 0.16f)), 8);
        dl.AddText(font, size, at + new Vector2(6, 2), EditorTheme.U32(color), text);
    }

    private void Reveal(string path)
    {
        try
        {
            var psi = OperatingSystem.IsMacOS() ? new ProcessStartInfo("open") : new ProcessStartInfo("xdg-open");
            if (OperatingSystem.IsMacOS())
            {
                psi.ArgumentList.Add("-R");
                psi.ArgumentList.Add(path);
            }
            else
                psi.ArgumentList.Add(File.Exists(path) ? Path.GetDirectoryName(path)! : path);
            psi.UseShellExecute = false;
            Process.Start(psi);
        }
        catch (Exception e) { S.Notify($"Could not show it: {e.Message}", EditorTheme.Err); }
    }

    private void OpenInCode(ProjectEntry e)
    {
        var why = e.Kind == "sketch" ? S.Settings.OpenInCodeEditor(e.Path, 1) : S.Settings.OpenFolderInCodeEditor(e.Path);
        if (why != null)
            S.Notify($"Could not open the code editor: {why} (Preferences)", EditorTheme.Err);
    }

    private static List<(string Label, string File)> Docs()
    {
        var l = new List<(string, string)>();
        if (ProjectRegistry.EngineRoot is not { } r)
            return l;
        void Add(string label, string f)
        {
            var p = Path.Combine(r, "docs", f);
            if (File.Exists(p))
                l.Add((label, p));
        }
        Add("Start here", "START_HERE.md");
        Add("Editor guide", "EDITOR.md");
        Add("Standard projects (project.json)", "PROJECTS.md");
        Add("Assets, dev views, data tables, code", "EDITOR_ASSETS.md");
        return l;
    }

    private void OpenDoc(string file)
    {
        var why = S.Settings.OpenInCodeEditor(file, 1);
        if (why != null)
            S.Notify($"Could not open the code editor: {why}", EditorTheme.Err);
    }

    // ═════════════════════════════════════════════════════════════════════
    //  HTTP: /editor/projects/…
    // ═════════════════════════════════════════════════════════════════════

    private JsonObject Api(string cmd, IDictionary<string, string> q)
    {
        string? Q(string k) => EditorApiRoutes.Q(q, k);
        ProjectEntry Entry()
        {
            var p = Q("path") ?? throw new ArgumentException("path= is required (a project folder, .csproj or sketch .cs)");
            return ProjectRegistry.Inspect(p, out var why) ?? throw new ArgumentException($"{p}: {why}");
        }
        switch (cmd)
        {
            case "" or "list":
                {
                    ProjectRegistry.WaitForScan(8000);
                    Refresh();
                    var f = Q("filter") ?? "";
                    var arr = new JsonArray();
                    foreach (var e in ProjectRegistry.List().Where(p => f.Length == 0 || p.Name.Contains(f, StringComparison.OrdinalIgnoreCase) || p.Path.Contains(f, StringComparison.OrdinalIgnoreCase))
                                 .OrderByDescending(p => p.LastOpened ?? DateTime.MinValue).ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase))
                        arr.Add(e.ToJson());
                    return new JsonObject { ["projects"] = arr, ["count"] = arr.Count, ["scanFolders"] = Strings(ProjectRegistry.DefaultScanFolders.Concat(ProjectRegistry.ScanFolders).Distinct()) };
                }
            case "state":
                {
                    var b = S.Host?.BuildInfo();
                    return new JsonObject
                    {
                        ["mode"] = S.NoProject ? "manager" : "project",
                        ["project"] = S.NoProject ? null : S.ProjectRoot,
                        ["opening"] = Opening()?.Path,
                        ["build"] = b?.DeepClone(),
                        ["engineRoot"] = ProjectRegistry.EngineRoot,
                        ["newProjectDir"] = ProjectRegistry.NewProjectDir,
                        ["templates"] = Strings(ProjectRegistry.Templates()),
                        ["registry"] = ProjectRegistry.FilePath,
                    };
                }
            case "open":
                {
                    var e = Entry();
                    var err = Open(e, Q("args"), force: EditorApiRoutes.B(q, "force"));
                    if (err != null)
                        throw new InvalidOperationException(err == "unsaved scene edits" ? "the scene has unsaved edits: save it, or pass force=1" : err);
                    return new JsonObject { ["opening"] = e.Path, ["name"] = e.Name, ["args"] = Q("args") ?? e.Args, ["note"] = "the editor restarts on it: poll /status (run.idle false) or /editor/projects/state" };
                }
            case "close":
                {
                    if (Close() is { } err)
                        throw new InvalidOperationException(err);
                    return new JsonObject { ["closed"] = true };
                }
            case "import":
                {
                    // a web game as an engine project (tools/bdv import), then open it (open=0: only import)
                    var game = Q("game") ?? throw new ArgumentException("game= is required (the web game's folder)");
                    var mode = Q("mode") ?? "link";
                    var dir = Q("dir") ?? ProjectRegistry.NewProjectDir;
                    var dest = ProjectRegistry.ImportWebGame(game, Q("name"), dir, mode, Q("args"));
                    var parent = Path.GetDirectoryName(dest)!;
                    if (mode != "in-place" && !ProjectRegistry.DefaultScanFolders.Contains(ProjectRegistry.Normalize(parent)))
                        ProjectRegistry.AddScanFolder(parent);
                    Refresh();
                    var j = new JsonObject { ["imported"] = dest, ["mode"] = mode };
                    if (ProjectRegistry.Inspect(dest, out var why) is not { } e)
                        throw new InvalidOperationException($"imported to {dest}, but it isn't a project: {why}");
                    j["project"] = e.ToJson();
                    if (Q("open") is not ("0" or "false"))
                    {
                        Open(e, e.Args, force: true);
                        j["opening"] = dest;
                    }
                    else
                        ProjectRegistry.Touch(dest, e.Args);
                    return j;
                }
            case "new":
                {
                    var name = Q("name") ?? throw new ArgumentException("name= is required");
                    var tpl = Q("template") ?? "topdown";
                    var dir = Q("dir") ?? ProjectRegistry.NewProjectDir;
                    var dest = ProjectRegistry.CreateProject(name, tpl, dir);
                    var parent = Path.GetDirectoryName(dest)!;
                    if (!ProjectRegistry.DefaultScanFolders.Contains(ProjectRegistry.Normalize(parent)))
                        ProjectRegistry.AddScanFolder(parent);
                    Refresh();
                    var j = new JsonObject { ["created"] = dest, ["template"] = tpl };
                    if (Q("open") is not ("0" or "false") && ProjectRegistry.Inspect(dest, out _) is { } e)
                    {
                        Open(e, "", force: true);
                        j["opening"] = dest;
                    }
                    else
                        ProjectRegistry.Touch(dest, "");
                    return j;
                }
            case "show":
                {
                    // the Project Manager (inside a project), optionally one of its dialogs: dialog=new|open|scan|import
                    if (!S.NoProject)
                        Show();
                    var d = Q("dialog");
                    if (d != null)
                        OpenSub(d switch
                        {
                            "new" => Sub.NewProject,
                            "open" => Sub.OpenPath,
                            "scan" => Sub.ScanFolders,
                            "import" => Sub.ImportWeb,
                            _ => throw new ArgumentException("dialog= new | open | scan | import")
                        });
                    if (d == "import" && Q("game") is { } g)
                    {
                        _impGame = g;
                        if (Q("args") is { } ia)
                            _impArgs = ia;
                    }
                    return new JsonObject { ["shown"] = true, ["dialog"] = d };
                }
            case "scan":
                {
                    if (Q("add") is { } a)
                    {
                        if (!Directory.Exists(ProjectRegistry.Normalize(a)))
                            throw new ArgumentException($"{a} doesn't exist");
                        ProjectRegistry.AddScanFolder(a);
                    }
                    if (Q("remove") is { } r)
                        ProjectRegistry.RemoveScanFolder(r);
                    if (EditorApiRoutes.B(q, "rescan"))
                        ProjectRegistry.Rescan();
                    ProjectRegistry.WaitForScan(8000);
                    Refresh();
                    return new JsonObject { ["scanFolders"] = Strings(ProjectRegistry.DefaultScanFolders.Concat(ProjectRegistry.ScanFolders).Distinct()), ["count"] = ProjectRegistry.List().Count };
                }
            case "forget":
                {
                    var p = ProjectRegistry.Normalize(Q("path") ?? throw new ArgumentException("path= is required"));
                    ProjectRegistry.Forget(p);
                    Refresh();
                    return new JsonObject { ["forgotten"] = p };
                }
            case "args":
                {
                    var e = Entry();
                    ProjectRegistry.SetArgs(e.Path, Q("args") ?? "");
                    Refresh();
                    return new JsonObject { ["path"] = e.Path, ["args"] = Q("args") ?? "" };
                }
            case "favorite" or "favourite":
                {
                    var e = Entry();
                    bool on = Q("on") is not ("0" or "false");
                    ProjectRegistry.SetFavorite(e.Path, on);
                    Refresh();
                    return new JsonObject { ["path"] = e.Path, ["favorite"] = on };
                }
            case "thumbnail":
                {
                    var f = CaptureThumbnail(Q("out") is { } o ? Path.GetFullPath(o) : null) ?? throw new InvalidOperationException(S.NoProject ? "no project open" : "nothing rendered yet (or a blank frame)");
                    return new JsonObject { ["path"] = f };
                }
        }
        throw new ArgumentException($"unknown projects command '{cmd}' (list state open close new show scan forget args favorite thumbnail)");
    }

    private static JsonArray Strings(IEnumerable<string> items) => new(items.Select(s => (JsonNode)JsonValue.Create(s)!).ToArray());
}
