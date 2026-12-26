using System.Diagnostics;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using ImGuiNET;

namespace BdvEngine.Editor;

/// <summary>
/// The docked editor: Godot-style — one tree of nodes, their scripts/components inspected by reflection, scenes as
/// text, the game running in the same process inside the Viewport panel. Open it with F1 in any game
/// (<c>EngineConfig.Editor</c>), <c>--editor</c>, or <c>tools/bdv-editor &lt;project&gt;</c> (which adds hot reload
/// on save, kept selection/camera/layout across reloads, compile errors in the Console, and the HTTP API).
/// See docs/EDITOR.md and AGENTS.md "Editor".
/// </summary>
public sealed partial class EditorShell
{
    internal readonly Engine Engine;
    public EditorHostLink? Host
    {
        get;
    }
    public World World => Engine.EditorWorld;
    public Game Game => Engine.EditorGame;
    public bool Active
    {
        get; private set;
    }
    public static EditorShell? Current
    {
        get; private set;
    }

    public IEditorModel Model
    {
        get;
    }
    /// <summary>The undo history of what you are editing (a separate one while playing, discarded on Stop).</summary>
    public UndoStack Undo { get; private set; } = new();
    /// <summary>[editor-save] The inspector edits Ctrl+S saves in a code-first game (into the code, or as overrides).</summary>
    public EditLedger Ledger
    {
        get;
    }
    public EditorSettings Settings
    {
        get;
    }
    public EditorViewport Viewport
    {
        get;
    }
    public EditorApi Api
    {
        get;
    }
    internal readonly SceneTreePanel Tree;
    internal readonly InspectorPanel Inspector;
    internal readonly ConsolePanel Console;
    internal readonly FilesPanel Files;
    internal readonly SourcePanel Source;
    internal readonly StatsPanel Stats;
    internal readonly DataPanel Data;
    internal readonly ProjectPanel Project;
    internal readonly SignalsPanel Signals;
    internal readonly HistoryPanel History;
    internal readonly GamePanel GamePanel;
    /// <summary>The Project Manager: the whole window when no project is open, File ▸ Open Project… otherwise.</summary>
    internal readonly ProjectManager ProjectManager;
    /// <summary>The three.js bridge (a web page runs in this editor: its scenes in the Scene panel, its objects in the Inspector,
    /// picking and gizmos through the page's camera). Null-safe: <c>Three is { Active: true }</c>.</summary>
    internal ThreeBridge? Three;
    /// <summary>Feature panels discovered by <see cref="EditorPanelAttribute"/> (own files, no shell edits).</summary>
    internal readonly List<(string Name, Panel Panel, EditorPanelAttribute Info)> PluginPanels;
    /// <summary>[wyrdmark-editor] The open-world tools' shared state: the game's world providers, the viewport debug overlays,
    /// "stream from the editor camera" (World Map, Streaming, Physics 3D, Navigation, Instancing, Gallery).</summary>
    internal readonly WorldEditor WorldTools;

    /// <summary>A plugin panel by type (one panel opening another: "Find usages" → Code).</summary>
    internal T? Plugin<T>() where T : Panel => PluginPanels.Select(p => p.Panel).OfType<T>().FirstOrDefault();

    /// <summary>The dock node a panel of <paramref name="area"/> should join in the current layout: the node of another
    /// panel of that area, else of the area's built-in anchor (0 when none is docked).</summary>
    internal uint DockIdForArea(DockArea area, string ini, Panel? except = null)
    {
        foreach (var (_, p, info) in PluginPanels)
            if (!ReferenceEquals(p, except) && info.Dock == area && DockLayout.DockIdOf(ini, p.WindowTitle) is var id and not 0)
                return id;
        return DockLayout.DockIdOf(ini, DockLayout.AnchorOf(area));
    }
    internal ReferenceIndex Refs { get; } = new();


    // ── play state ──
    public bool Playing { get; set; } = true;
    public float TimeScale { get; set; } = 1f;
    private int _pendingSteps, _warmupTicks;
    public long GameTicks
    {
        get; private set;
    }
    public double GameTime
    {
        get; private set;
    }
    public int Frame
    {
        get; private set;
    }

    /// <summary>The camera the viewport renders through (the game's, or the editor's free camera).</summary>
    public Camera RenderCamera => Viewport.ActiveCamera;
    /// <summary>Draw the game's screen-space HUD in the viewport (per camera mode, toggled in the viewport toolbar).</summary>
    public bool ShowGameHud => Viewport.UsingGameCamera ? Settings.HudInGameCamera : Settings.HudInEditorCamera;
    internal void DrawViewportOverlays(Camera cam) => Viewport.DrawOverlays(cam);

    // ── perf ──
    public double UpdateMs, UiBuildMs, LastFrameMs;
    private long _lastFrameStamp;

    /// <summary>Project root: the editor host's target folder, else the working directory.</summary>
    public string ProjectRoot
    {
        get;
    }
    public string ProjectName
    {
        get;
    }
    /// <summary>No project open (<c>tools/bdv-editor</c> without a target): this run is the Project Manager.</summary>
    public bool NoProject
    {
        get;
    }
    /// <summary>The open project as the Project Manager lists it (its folder, or a sketch's .cs file).</summary>
    public string ProjectKey => ProjectRegistry.Normalize(Host?.TargetPath is { Length: > 0 } t ? t : ProjectRoot);

    private string? _pendingSelectPath;
    private double _pendingSelectUntil;
    private bool _layoutBuilt, _layoutLoaded, _wantLayoutReset;
    private int _focusDefaultsAt;
    private double _saveTimer;
    private string _status = "";
    private Vector4 _statusColor = EditorTheme.TextDim;
    private double _statusUntil;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly List<(string Text, Vector4 Color, double Until)> _toasts = new();

    internal EditorShell(Engine engine, EditorHostLink? host)
    {
        Engine = engine;
        Host = host;
        Current = this;
        NoProject = host?.NoProject == true;
        // (a web project's root is its game's folder: the sources, assets and creation sites live there)
        ProjectRoot = host?.WebGameDir ?? host?.TargetDir ?? host?.LaunchDir ?? Directory.GetCurrentDirectory();
        ProjectName = NoProject ? "Project Manager" : host?.AssemblyName ?? engine.EditorGame.GameAssembly.GetName().Name ?? Path.GetFileName(ProjectRoot.TrimEnd('/'));
        CreationSites.ProjectRoot = ProjectRoot;
        Model = EditorModels.Current;
        Settings = EditorSettings.Load();
        Ledger = new EditLedger(this);
        if (!NoProject && host?.TargetPath is { Length: > 0 } tpo && AuthoringOverrides.ProjectDir == null)
        {
            AuthoringOverrides.UseProject(tpo);
            AuthoringOverrides.Load();
        }
        Viewport = new EditorViewport(this);
        Api = new EditorApi(this);
        Tree = new SceneTreePanel(this);
        Inspector = new InspectorPanel(this);
        Console = new ConsolePanel(this);
        Files = new FilesPanel(this);
        Source = new SourcePanel(this);
        Stats = new StatsPanel(this);
        Data = new DataPanel(this);
        Project = new ProjectPanel(this);
        Signals = new SignalsPanel(this);
        History = new HistoryPanel(this);
        GamePanel = new GamePanel(this);
        ProjectManager = new ProjectManager(this);
        EditorApiRoutes.Register("rewind", RewindLauncher.Handle, RewindLauncher.Help);
        WorldTools = new WorldEditor(this);   // [wyrdmark-editor] (before the panels: they register overlays on it)
        // (no project: no asset scan of whatever folder the editor started in)
        PluginPanels = NoProject ? new() : EditorPanelPlugins.Discover(this);
        if (!NoProject && host is { TargetKind: "project" or "sketch" or "web", TargetPath: { } tp })
            ProjectRegistry.Seen(tp, string.Join(' ', Environment.GetCommandLineArgs().Skip(1).Select(a => a.Contains(' ') ? $"\"{a}\"" : a)));
        Undo.Changed += OnEdited;
        Extensions = EditorExtensions.Discover(this);
        GamePanel.Open = Extensions.Count > 0;   // (until a saved state says otherwise: nothing to show without an extension)
        if (!NoProject)
            Three = new ThreeBridge(this);
        RestoreState();
    }

    // ═════════════════════════════════════════════════════════════════════
    //  activation
    // ═════════════════════════════════════════════════════════════════════

    public void Activate()
    {
        if (Active)
            return;
        Active = true;
        if (!EditorTheme.FontsLoaded)
            Engine.EditorRequestFonts();
        else
            EditorTheme.ApplyStyle();
        ImGui.GetIO().ConfigFlags |= ImGuiConfigFlags.DockingEnable;
        ConsoleCapture.Install();
        Viewport.OnActivate();
    }

    public void Deactivate()
    {
        if (!Active)
            return;
        SaveState();
        Active = false;
        InputManager.Routed = false;
        Viewport.OnDeactivate();
    }

    private bool _f1Down;
    internal void SuppressToggleUntilRelease() => _f1Down = true;
    /// <summary>F1 toggles the editor (raw key state: works whoever owns the keyboard).</summary>
    internal void PollToggle()
    {
        bool f1 = InputManager.IsKeyDownRaw(Key.F1);
        bool shift = InputManager.IsKeyDownRaw(Key.ShiftLeft) || InputManager.IsKeyDownRaw(Key.ShiftRight);
        if (f1 && !_f1Down)
        {
            if (Active && InputManager.CursorLocked)
            {
                InputManager.CursorLocked = false;
                Viewport.ReleaseGameInput();
            }   // F1 first frees a captured mouse
            else if (!shift)
            {
                if (Active)
                    Deactivate();
                else
                    Activate();
            }
        }
        _f1Down = f1;
    }

    // ═════════════════════════════════════════════════════════════════════
    //  update
    // ═════════════════════════════════════════════════════════════════════

    internal void Update(double delta)
    {
        long t0 = Stopwatch.GetTimestamp();
        if (_lastFrameStamp != 0)
            LastFrameMs = Stopwatch.GetElapsedTime(_lastFrameStamp).TotalMilliseconds;
        _lastFrameStamp = t0;
        Frame++;
        if (Frame == 120)
            CreationSites.EndStartup();   // from now on bulk spawning is budgeted (see CreationSites)
        if (Host != null && !NoProject && (Frame == 600 || Frame % 18000 == 0))
            ProjectManager.CaptureThumbnail();   // the Project Manager's picture   // from now on bulk spawning is budgeted (see CreationSites)
        Viewport.ApplyRouting();

        // game ticks: play × time scale, plus explicit steps. A reload that restores a paused editor still runs the
        // first ticks, so games that build their world on frame 1-2 have one to show.
        // [console] Time.Paused / Time.Scale / Time.Step (evals, tools/bdv eval) combine with the editor's own play state
        float scale = TimeScale * Time.Scale;
        if (Playing && !Time.Paused && scale > 0f)
            RunTick(delta * scale);
        else if (_warmupTicks > 0)
        {
            _warmupTicks--;
            RunTick(Settings.StepSeconds);
        }
        for (int s = Time.TakeSteps(); s > 0; s--)
            RunTick(Settings.StepSeconds);
        while (_pendingSteps > 0)
        {
            _pendingSteps--;
            RunTick(Settings.StepSeconds);
        }

        Viewport.UpdateCamera((float)delta);
        Ledger.Update();   // [editor-save] unsaved inspector edits back after a reload; saved-to-code values checked
        Three?.Tick();   // a web page: restore the selection after a reload once the page has built it
        try
        {
            WorldTools.Tick();
        }
        catch (Exception e) { System.Console.Error.WriteLine($"[editor] world tools: {e.Message}"); }   // [wyrdmark-editor]
        AfterBootFrames();
        if (_pendingSelectPath != null)
        {
            var n = NodePaths.Find(World, _pendingSelectPath);
            if (n != null)
            {
                Select(n, record: false);
                _pendingSelectPath = null;
                if (Viewport.FrameOnRestore)
                    Viewport.FrameSelected();
            }
            else if (_clock.Elapsed.TotalSeconds > _pendingSelectUntil)
                _pendingSelectPath = null;
        }
        if (Selected != null && (Selected.IsFreed || (!NodePaths.IsInScene(World, Selected) && Selected.Parent == null && !Undo.History.Any(c => c is DeleteNodeCommand or CompositeCommand))))
            Select(null);
        _selection.RemoveAll(n => n.IsFreed);
        UpdateMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
    }

    private void RunTick(double dt)
    {
        try
        {
            Engine.EditorTick(dt);
        }
        catch (Exception e) { ReportFrameError("update", e); }
        GameTicks++;
        GameTime += dt;
    }

    /// <summary>Advance the game <paramref name="n"/> ticks (while paused: "Step frame").</summary>
    public void Step(int n = 1) => _pendingSteps += Math.Max(1, n);

    /// <summary>Run <paramref name="n"/> game ticks right now (HTTP <c>/editor/step</c>).</summary>
    public void StepNow(int n)
    {
        for (int i = 0; i < n; i++)
            RunTick(Settings.StepSeconds);
        InputManager.EndFrame();
    }

    private int _errorsThisSecond;
    private double _errorWindow;
    internal void ReportFrameError(string phase, Exception e)
    {
        var now = _clock.Elapsed.TotalSeconds;
        if (now - _errorWindow > 1)
        {
            _errorWindow = now;
            _errorsThisSecond = 0;
        }
        if (_errorsThisSecond++ < 3)
            System.Console.Error.WriteLine($"[editor] the game threw during {phase}: {e.GetType().Name}: {e.Message}\n{e.StackTrace}");
        if (Playing && phase == "update")
        {
            Playing = false;
            Notify($"Paused: the game threw in {phase} ({e.GetType().Name}: {e.Message}). See the Console.", EditorTheme.Err);
        }
    }

    // ═════════════════════════════════════════════════════════════════════
    //  messages
    // ═════════════════════════════════════════════════════════════════════

    public void Notify(string text, Vector4? color = null)
    {
        var c = color ?? EditorTheme.Text;
        _status = text;
        _statusColor = c;
        _statusUntil = _clock.Elapsed.TotalSeconds + 6;
        _toasts.Add((text, c, _clock.Elapsed.TotalSeconds + 3.5));
        if (_toasts.Count > 4)
            _toasts.RemoveAt(0);
        Console.AddEditorLine(text, c);
    }

    // ═════════════════════════════════════════════════════════════════════
    //  UI
    // ═════════════════════════════════════════════════════════════════════

    internal void DrawUi(int w, int h)
    {
        if (NoProject)
        {
            ImGui.PushFont(EditorTheme.Or(EditorTheme.UiFont));
            ProjectManager.DrawFullscreen();
            Dialogs.Draw(this);
            DrawToasts();
            ImGui.PopFont();
            return;
        }
        LoadLayoutIfPending();
        ImGui.PushFont(EditorTheme.Or(EditorTheme.UiFont));
        float menuH = DrawMainMenu();
        uint dock = DrawDockSpace(menuH, w, h);
        if (!_layoutBuilt)
        {
            _layoutBuilt = true;
            if (!_layoutLoaded || _wantLayoutReset)
                DockLayout.BuildDefault(dock, new Vector2(w, h - menuH), PluginPanels.Select(p => (p.Panel.WindowTitle, p.Info.Dock)));
            _focusDefaultsAt = Frame + 3;   // once every panel has appeared in its dock, bring the main tabs to front
            _wantLayoutReset = false;
        }

        if (_focusDefaultsAt > 0 && Frame >= _focusDefaultsAt)
        {
            // one panel per frame: a docked tab only comes to front when it is THE focused window that frame
            int k = Frame - _focusDefaultsAt;
            if (k == 0)
                Inspector.Focus();
            else if (k == 1)
                Console.Focus();
            else if (k == 2)
                Files.Focus();
            else if (k == 3 && PluginPanels.FirstOrDefault(p => p.Info.Dock == DockArea.BottomLeft && p.Panel.Open).Panel is { } bl)
                bl.Focus();
            else
            {
                Tree.Focus();
                _focusDefaultsAt = 0;
            }
        }
        // (the order windows first appear in is their tab order in a fresh layout)
        Viewport.Draw();
        Tree.Draw();
        Inspector.Draw();
        Signals.Draw();
        Project.Draw();
        History.Draw();
        foreach (var (_, p, info) in PluginPanels)
            if (info.Dock is DockArea.BottomLeft or DockArea.LeftBottom)
                p.Draw();
        Files.Draw();
        Console.Draw();
        Source.Draw();
        Data.Draw();
        foreach (var (_, p, info) in PluginPanels)
            if (info.Dock is not (DockArea.BottomLeft or DockArea.LeftBottom))
                p.Draw();
        GamePanel.Draw();
        Stats.Draw();
        Dialogs.Draw(this);
        Source.DrawPopups();               // [editor-save] the code editor's close prompt
        SavedEditsPanel.DrawPopups(this);  // [editor-save] the Ctrl+S dialog of inspector edits
        Signals.DrawConnectDialog();
        ProjectManager.DrawModal();

        Shortcuts();
        DrawToasts();
        Stats.Sample();
        ImGui.PopFont();

        _saveTimer += ImGui.GetIO().DeltaTime;
        if (_saveTimer > 3 && (ImGui.GetIO().WantSaveIniSettings || _stateDirty))
        {
            _saveTimer = 0;
            SaveState();
        }
    }

    private uint DrawDockSpace(float top, int w, int h)
    {
        var vp = ImGui.GetMainViewport();
        ImGui.SetNextWindowPos(new Vector2(vp.WorkPos.X, vp.WorkPos.Y));
        ImGui.SetNextWindowSize(new Vector2(vp.WorkSize.X, vp.WorkSize.Y));
        ImGui.SetNextWindowViewport(vp.ID);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, 0);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 0);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(2, 2));
        var flags = ImGuiWindowFlags.NoDocking | ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoResize
                  | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoBringToFrontOnFocus | ImGuiWindowFlags.NoNavFocus | ImGuiWindowFlags.NoBackground;
        ImGui.Begin("##bdv_dockhost", flags);
        ImGui.PopStyleVar(3);
        uint id = ImGui.GetID("bdv_dockspace");
        ImGui.DockSpace(id, Vector2.Zero, ImGuiDockNodeFlags.None);
        ImGui.End();
        return id;
    }

    private float DrawMainMenu()
    {
        if (!ImGui.BeginMainMenuBar())
            return 0;
        float h = ImGui.GetWindowSize().Y;
        ImGui.PushStyleColor(ImGuiCol.Text, EditorTheme.Accent);
        ImGui.TextUnformatted("BdvEditor");
        ImGui.PopStyleColor();
        EditorTheme.Dim(ProjectName);

        if (ImGui.BeginMenu("File"))
        {
            if (ImGui.MenuItem("Save Scene", "Ctrl+S", false, Model.ScenePath(World) != null || _dirtyResources.Count > 0))
                SaveScene();
            if (ImGui.MenuItem("Save Scene As…"))
                Dialogs.Open(DialogKind.SaveSceneAs, this);
            if (Model.IsStandard)
            {
                if (ImGui.MenuItem("Open Scene…", "Ctrl+O"))
                    Dialogs.Open(DialogKind.OpenScene, this);
                if (ImGui.BeginMenu("Recent Scenes", _recentScenes.Count > 0))
                {
                    foreach (var r in _recentScenes)
                        if (ImGui.MenuItem(r))
                            OpenScene(r);
                    ImGui.EndMenu();
                }
                if (ImGui.MenuItem("Reload Scene from Disk", null, false, Model.ScenePath(World) != null))
                {
                    if (Model.ScenePath(World) is { } sp)
                        OpenScene(sp, force: true);
                }
            }
            ImGui.Separator();
            if (ImGui.BeginMenu("New"))
            {
                foreach (var t in Model.Templates())
                    if (ImGui.MenuItem($"{t.Title}…"))
                        Dialogs.OpenNew(t, this);
                ImGui.EndMenu();
            }
            if (ImGui.MenuItem("Instance Scene / Prefab / Model…", "Ctrl+I"))
                Dialogs.Open(DialogKind.InstanceScene, this);
            if (!Model.IsStandard && ImGui.MenuItem("Load Scene File…"))
                Dialogs.Open(DialogKind.OpenScene, this);
            ImGui.Separator();
            if (RewindLauncher.App != null)
            {
                string? problem = RewindLauncher.Problem(ProjectRoot);
                if (ImGui.MenuItem("Play in Rewind", null, false, problem == null))
                    RewindLauncher.Play(this, ProjectRoot);
                EditorTheme.Tooltip(problem ?? RewindTip);
            }
            if (ImGui.MenuItem("Open Project…", "Ctrl+Shift+O", false, Host != null))
                ProjectManager.Show();
            EditorTheme.Tooltip(Host != null ? "The Project Manager: your projects, new from a template, open a folder" : "Needs the editor host: tools/bdv-editor");
            if (ImGui.BeginMenu("Recent Projects", Host != null))
            {
                int n = 0;
                foreach (var e in ProjectRegistry.List().Where(p => p.Known && !p.Missing && p.Path != ProjectKey).OrderByDescending(p => p.LastOpened ?? DateTime.MinValue).Take(12))
                {
                    n++;
                    if (ImGui.MenuItem(e.Name, e.Args.Length > 0 ? e.Args : null))
                        ProjectManager.Open(e);
                    EditorTheme.Tooltip(ProjectRegistry.Pretty(e.Path));
                }
                if (n == 0)
                    EditorTheme.Dim("(none yet)");
                ImGui.EndMenu();
            }
            if (ImGui.MenuItem("Close Project", null, false, Host != null))
                ProjectManager.Close();
            EditorTheme.Tooltip("Back to the Project Manager");
            if (ImGui.MenuItem("Project Settings (project.json)"))
                Project.Focus();
            if (ImGui.MenuItem("Reload (recompile)", "Ctrl+R", false, Host != null))
                RequestReload();
            ImGui.EndMenu();
        }
        if (ImGui.BeginMenu("Edit"))
        {
            var u = Undo.CanUndo ? $"Undo {Undo.History[^1].Label}" : "Undo";
            var r = Undo.CanRedo ? $"Redo {Undo.RedoList[^1].Label}" : "Redo";
            if (ImGui.MenuItem(u, "Ctrl+Z", false, Undo.CanUndo))
                DoUndo();
            if (ImGui.MenuItem(r, "Ctrl+Y", false, Undo.CanRedo))
                DoRedo();
            ImGui.Separator();
            if (ImGui.MenuItem("Cut", "Ctrl+X", false, Selected?.Parent != null))
            {
                CopySelection();
                DeleteSelected();
            }
            if (ImGui.MenuItem("Copy", "Ctrl+C", false, Selected != null))
                CopySelection();
            if (ImGui.MenuItem("Paste", "Ctrl+V"))
                Paste();
            if (ImGui.MenuItem("Duplicate", "Ctrl+D", false, Selected?.Parent != null))
                DuplicateSelected();
            if (ImGui.MenuItem("Delete", "Del", false, Selected?.Parent != null))
                DeleteSelected();
            ImGui.Separator();
            if (ImGui.MenuItem("Add Child Node", "Ctrl+N"))
                AddChild(Selected);
            if (ImGui.MenuItem("Attach Script…", null, false, Selected != null))
                Dialogs.Open(DialogKind.AttachScript, this);
            if (ImGui.MenuItem("Drop to Ground", "End", false, Selected != null))
                DropToGround();
            if (Selected is { } se && SceneFiles.IsInstanceRoot(se))
            {
                if (ImGui.MenuItem("Revert Instance to Scene"))
                    RevertInstance(se);
                if (ImGui.MenuItem("Make Local (Unpack)"))
                    UnpackInstance(se);
            }
            ImGui.Separator();
            if (ImGui.MenuItem("Copy Context for Claude", "Ctrl+Shift+C", false, Selected != null || InspectedObject != null))
                CopyContext();
            if (ImGui.MenuItem("Copy Node Path", null, false, Selected != null))
            {
                ImGui.SetClipboardText(NodePaths.PathOf(Selected!));
                Notify("Path copied");
            }
            ImGui.Separator();
            if (ImGui.MenuItem("Preferences…"))
                Dialogs.Open(DialogKind.Preferences, this);
            ImGui.EndMenu();
        }
        if (ImGui.BeginMenu("View"))
        {
            PanelToggle("Scene", ref Tree.Open);
            PanelToggle("Inspector", ref Inspector.Open);
            PanelToggle("Console", ref Console.Open);
            PanelToggle("Files", ref Files.Open);
            PanelToggle("Source", ref Source.Open);
            PanelToggle("Objects (live C# data)", ref Data.Open);
            PanelToggle("Signals & Groups", ref Signals.Open);
            PanelToggle("Project", ref Project.Open);
            PanelToggle("History", ref History.Open);
            PanelToggle("Game", ref GamePanel.Open);
            PanelToggle("Stats", ref Stats.Open);
            if (PluginPanels.Count > 0)
                ImGui.Separator();
            foreach (var (n, p, _) in PluginPanels)
                PanelToggle(n, ref p.Open);
            ImGui.Separator();
            if (ImGui.MenuItem("Game Camera / Editor Camera", "C"))
                Viewport.ToggleCamera();
            if (ImGui.MenuItem("Top-down (ortho)", "T", Viewport.TopDown))
                Viewport.ToggleTopDown();
            if (ImGui.MenuItem("Frame Selected", "F", false, Selected != null))
                Viewport.FrameSelected();
            if (ImGui.MenuItem("Grid", "G", Settings.ShowGrid))
                Settings.ShowGrid = !Settings.ShowGrid;
            if (ImGui.BeginMenu("Shading"))
            {
                foreach (var m in Enum.GetValues<ViewShading>())
                    if (ImGui.MenuItem(m.ToString(), m == ViewShading.Lit ? "F4 cycles" : null, Viewport.Shading == m))
                        Viewport.Shading = m;
                ImGui.EndMenu();
            }
            ImGui.Separator();
            if (ImGui.MenuItem("Reset Layout"))
            {
                _wantLayoutReset = true;
                _layoutBuilt = false;
            }
            if (ImGui.MenuItem("Hide Editor (play maximised)", "F1"))
                Deactivate();
            ImGui.EndMenu();
        }
        if (ImGui.BeginMenu("Help"))
        {
            foreach (var (label, doc) in HelpDocs())
                if (ImGui.MenuItem(label))
                {
                    Source.Show(doc, 1);
                    Source.Focus();
                }
            EditorTheme.Tooltip("Opens in the Source panel (Open in editor from there)");
            ImGui.Separator();
            EditorTheme.Dim("Shortcuts");
            foreach (var (k, d) in ShortcutHelp)
            {
                ImGui.TextUnformatted(k);
                ImGui.SameLine(150);
                EditorTheme.Dim(d);
            }
            ImGui.Separator();
            EditorTheme.Dim("docs/EDITOR.md · AGENTS.md \"Editor\"");
            ImGui.EndMenu();
        }

        // ── play controls, centred ──
        float avail = ImGui.GetWindowWidth();
        float bw = 30;
        ImGui.SetCursorPosX(MathF.Max(ImGui.GetCursorPosX() + 20, avail * 0.5f - bw * 3f));
        PlayControls(bw);
        SceneTitle();

        // ── right: build state ──
        var build = BuildStatus();
        float tw = ImGui.CalcTextSize(build.Text).X + 16;
        ImGui.SameLine(MathF.Max(ImGui.GetCursorPosX() + 10, avail - tw));
        ImGui.PushStyleColor(ImGuiCol.Text, build.Color);
        ImGui.TextUnformatted(build.Text);
        ImGui.PopStyleColor();
        if (build.Tip != null)
            EditorTheme.Tooltip(build.Tip);
        if (ImGui.IsItemClicked())
            Console.Focus();
        ImGui.EndMainMenuBar();
        return h;
    }

    private List<(string Label, string File)>? _helpDocs;
    /// <summary>The engine's docs next to this project (walking up to the repository): start here, the editor, this game.</summary>
    private List<(string Label, string File)> HelpDocs()
    {
        if (_helpDocs != null)
            return _helpDocs;
        _helpDocs = new();
        for (var d = new DirectoryInfo(ProjectRoot); d != null; d = d.Parent)
        {
            var docs = Path.Combine(d.FullName, "docs");
            if (!File.Exists(Path.Combine(docs, "EDITOR.md")))
                continue;
            void Add(string label, string f)
            {
                var p = Path.Combine(docs, f);
                if (File.Exists(p))
                    _helpDocs.Add((label, p));
            }
            Add("Start here", "START_HERE.md");
            Add("Editor guide", "EDITOR.md");
            Add("Assets, dev views, data tables, code", "EDITOR_ASSETS.md");
            Add("Standard projects (project.json)", "PROJECTS.md");
            Add($"This game: {ProjectName}", Path.Combine("games", ProjectName + ".md"));
            break;
        }
        return _helpDocs;
    }

    private static void PanelToggle(string label, ref bool open)
    {
        if (ImGui.MenuItem(label, null, open))
            open = !open;
    }

    private const string RewindTip =
        "Play this project in Rewind: pause to keep the last 30 s and pin comments to the world";

    private void PlayControls(float bw)
    {
        var size = new Vector2(bw, 0);
        if (PlayState == EditorPlayState.Edit)
        {
            if (EditorTheme.Toggle(Icons.Play, false, "Play the edited scene (F5 / Ctrl+P): a copy runs with scripts on; Stop brings the scene back as you left it", size))
                StartPlay();
            ImGui.SameLine(0, 2);
            ImGui.BeginDisabled();
            ImGui.Button(Icons.Stop, size);
            ImGui.EndDisabled();
        }
        else if (PlayState == EditorPlayState.Play)
        {
            ImGui.PushStyleColor(ImGuiCol.Button, EditorTheme.WithAlpha(EditorTheme.Accent, 0.55f));
            if (ImGui.Button(Icons.Stop, size))
                StopPlay();
            ImGui.PopStyleColor();
            EditorTheme.Tooltip("Stop (F8 / Ctrl+P): back to editing — everything the run changed is thrown away");
            ImGui.SameLine(0, 2);
            if (EditorTheme.Toggle(Icons.Pause, !Playing, Playing ? "Pause (F7)" : "Resume (F7)", size))
                Playing = !Playing;
        }
        else if (EditorTheme.Toggle(Playing ? Icons.Pause : Icons.Play, Playing, Playing ? "Pause the game (Ctrl+P)" : "Play (Ctrl+P)", size))
            Playing = !Playing;
        ImGui.SameLine(0, 2);
        ImGui.BeginDisabled(Playing && PlayState != EditorPlayState.Edit);
        if (ImGui.Button(Icons.Step, size))
            Step();
        ImGui.EndDisabled();
        EditorTheme.Tooltip("Step one game frame (F10, while paused)");
        ImGui.SameLine(0, 2);
        if (ImGui.Button(Icons.Reload, size))
            RequestReload();
        EditorTheme.Tooltip(Host != null ? "Recompile and restart the game (Ctrl+R) — saving any .cs file does this too; your selection, camera and layout are kept"
                                         : "Hot reload needs the editor host: tools/bdv-editor <project>");
        if (RewindLauncher.App != null)
        {
            string? problem = RewindLauncher.Problem(ProjectRoot);
            ImGui.SameLine(0, 2);
            ImGui.BeginDisabled(problem != null);
            if (ImGui.Button(Icons.Rewind, size))
                RewindLauncher.Play(this, ProjectRoot);
            ImGui.EndDisabled();
            EditorTheme.Tooltip(problem ?? RewindTip);
        }
        ImGui.SameLine(0, 8);
        ImGui.SetNextItemWidth(70);
        float ts = TimeScale;
        if (ImGui.DragFloat("##timescale", ref ts, 0.01f, 0f, 16f, "×%.2f"))
            TimeScale = MathF.Max(0, ts);
        EditorTheme.Tooltip("Time scale (drag; double-click to type). 1 = real time");
        if (ImGui.IsItemClicked(ImGuiMouseButton.Right))
            TimeScale = 1;
    }

    /// <summary>The edited scene's file next to the play controls, with ● when it has unsaved edits.</summary>
    private void SceneTitle()
    {
        if (PlayState == EditorPlayState.Runtime)
            return;
        ImGui.SameLine(0, 14);
        var path = PlayState == EditorPlayState.Play ? _play?.EditScene.SceneFilePath : Model.ScenePath(World);
        bool dirty = SceneDirty;
        var label = (path ?? "(unsaved scene)") + (dirty ? "  \u25CF" : "");
        if (PlayState == EditorPlayState.Play)
            EditorTheme.Colored(EditorTheme.Accent, $"{Icons.Play} playing {path}");
        else if (dirty)
            EditorTheme.Colored(EditorTheme.Warn, label);
        else
            EditorTheme.Dim(label);
        EditorTheme.Tooltip(PlayState == EditorPlayState.Play ? "A copy of the scene is running. Edits now are thrown away on Stop."
                            : dirty ? "Unsaved edits — Ctrl+S saves the scene (and edited materials/resources)" : "The scene you are editing (saved)");
    }

    private (string Text, Vector4 Color, string? Tip) BuildStatus()
    {
        var b = Host?.BuildInfo();
        if (b == null)
            return ($"{(Playing ? "playing" : "paused")}  {Stats.Fps} fps", EditorTheme.TextDim, "Not under the editor host: no hot reload. Launch with tools/bdv-editor <project>.");
        bool compiling = b["compiling"]?.GetValue<bool>() == true;
        bool ok = b["ok"]?.GetValue<bool>() != false;
        int id = b["id"]?.GetValue<int>() ?? 0;
        int errs = (b["errors"] as JsonArray)?.Count ?? 0;
        if (compiling)
            return ($"{Icons.Reload} compiling…", EditorTheme.Warn, null);
        if (!ok)
            return ($"{Icons.Error} build {id}: {errs} error(s) — running the last good build", EditorTheme.Err, "Click to see the errors in the Console");
        return ($"{Icons.Check} build {id}  {Stats.Fps} fps", EditorTheme.Ok, $"Compiled in {b["ms"]} ms. Save a .cs file to hot-reload.");
    }

    private static readonly (string, string)[] ShortcutHelp =
    {
        ("W / E / R", "move / rotate / scale gizmo"), ("Q", "no gizmo (select only)"), ("F", "frame selected"),
        ("C", "game camera / editor camera"), ("T", "top-down ortho"), ("G", "grid"), ("X", "local / world space"),
        ("Ctrl (drag)", "toggle snapping"), ("RMB drag", "orbit (editor camera)"), ("RMB + WASD/QE", "fly"),
        ("MMB / Shift+RMB", "pan"), ("Wheel", "zoom"), ("Alt+click", "pick even in game input"),
        ("Ctrl+Z / Ctrl+Y", "undo / redo"), ("Ctrl+S", "save scene + edited resources"), ("Ctrl+P / F5 / F8", "play / stop (standard) · play / pause"),
        ("F7", "pause while playing"), ("F10", "step frame"), ("Ctrl+C / X / V", "copy / cut / paste nodes (across scenes)"),
        ("Ctrl+D", "duplicate"), ("Del", "delete"), ("Shift+click / drag", "add to selection / box select"), ("End", "drop to ground"),
        ("F4", "shading: lit / unlit / wireframe"), ("Ctrl+R", "recompile"), ("Ctrl+Shift+C", "copy context for Claude"),
        ("Ctrl+F", "search the scene"), ("Ctrl+Shift+O", "open another project (Project Manager)"), ("Alt+←/→", "inspector back / forward"), ("F1", "hide the editor / free the mouse"),
    };

    private void Shortcuts()
    {
        var io = ImGui.GetIO();
        if (io.WantTextInput)
            return;
        if (Source.EditorFocused)
            return;   // [editor-save] the code editor has the keyboard: Ctrl+Z, Ctrl+S, Ctrl+C… are its own
        bool ctrl = io.KeyCtrl || io.KeySuper;
        bool shift = io.KeyShift;
        bool gameKeys = Viewport.GameHasKeyboard;   // the game owns plain keys; Ctrl/Cmd chords stay with the editor
        bool P(ImGuiKey k) => ImGui.IsKeyPressed(k, false);
        if (ctrl)
        {
            if (P(ImGuiKey.Z))
            {
                if (shift)
                    DoRedo();
                else
                    DoUndo();
            }
            else if (P(ImGuiKey.Y))
                DoRedo();
            else if (P(ImGuiKey.S))
                SaveScene();
            else if (P(ImGuiKey.P))
                TogglePlay();
            else if (P(ImGuiKey.D))
                DuplicateSelected();
            else if (P(ImGuiKey.O) && shift)
                ProjectManager.Show();
            else if (P(ImGuiKey.O) && Model.IsStandard)
                Dialogs.Open(DialogKind.OpenScene, this);
            else if (shift && P(ImGuiKey.C))
                CopyContext();
            else if (P(ImGuiKey.C) && !gameKeys)
                CopySelection();
            else if (P(ImGuiKey.X) && !gameKeys)
            {
                CopySelection();
                DeleteSelected();
            }
            else if (P(ImGuiKey.V) && !gameKeys)
                Paste();
            else if (P(ImGuiKey.R))
                RequestReload();
            else if (P(ImGuiKey.N))
                AddChild(Selected);
            else if (P(ImGuiKey.I))
                Dialogs.Open(DialogKind.InstanceScene, this);
            else if (P(ImGuiKey.F))
                Tree.FocusSearch();
            return;
        }
        if (io.KeyAlt)
        {
            if (P(ImGuiKey.LeftArrow))
                GoBack();
            else if (P(ImGuiKey.RightArrow))
                GoForward();
            return;
        }
        if (P(ImGuiKey.F5) && PlayState == EditorPlayState.Edit)
        {
            StartPlay();
            return;
        }
        if (P(ImGuiKey.F8) && PlayState == EditorPlayState.Play)
        {
            StopPlay();
            return;
        }
        if (P(ImGuiKey.F7) && PlayState == EditorPlayState.Play)
        {
            Playing = !Playing;
            return;
        }
        if (gameKeys)
            return;
        if (P(ImGuiKey.F10))
        {
            Playing = false;
            Step();
        }
        if (P(ImGuiKey.F4))
        {
            Viewport.Shading = (ViewShading)(((int)Viewport.Shading + 1) % Enum.GetValues<ViewShading>().Length);
            Notify($"Shading: {Viewport.Shading}");
        }
        bool viewportFocus = Viewport.Hovered || Viewport.Focused || Tree.Focused;
        if (!viewportFocus)
            return;
        if (P(ImGuiKey.W))
            Viewport.Gizmo.Mode = GizmoMode.Translate;
        else if (P(ImGuiKey.E))
            Viewport.Gizmo.Mode = GizmoMode.Rotate;
        else if (P(ImGuiKey.R))
            Viewport.Gizmo.Mode = GizmoMode.Scale;
        else if (P(ImGuiKey.Q))
            Viewport.Gizmo.Mode = GizmoMode.None;
        else if (P(ImGuiKey.X))
            Viewport.Gizmo.Local = !Viewport.Gizmo.Local;
        else if (P(ImGuiKey.F))
            Viewport.FrameSelected();
        else if (P(ImGuiKey.C))
            Viewport.ToggleCamera();
        else if (P(ImGuiKey.T))
            Viewport.ToggleTopDown();
        else if (P(ImGuiKey.G))
            Settings.ShowGrid = !Settings.ShowGrid;
        else if (P(ImGuiKey.Delete) || P(ImGuiKey.Backspace))
            DeleteSelected();
        else if (P(ImGuiKey.End))
            DropToGround();
        else if (P(ImGuiKey.Escape) && Three is { Active: true, Selected: { } t3 })
            Three.Select(t3.parent);
        else if (P(ImGuiKey.Escape))
            Select(Selected?.Parent is { Parent: not null } p ? p : null);
    }

    private void DrawToasts()
    {
        double now = _clock.Elapsed.TotalSeconds;
        _toasts.RemoveAll(t => t.Until < now);
        if (_toasts.Count == 0)
            return;
        var r = Viewport.ImageRect;
        if (NoProject)
        {
            var mv = ImGui.GetMainViewport();
            r = new RectF(mv.WorkPos.X, mv.WorkPos.Y, mv.WorkSize.X, mv.WorkSize.Y - 28);
        }
        if (r.W < 50)
            return;
        var dl = ImGui.GetForegroundDrawList();
        float y = r.Y + r.H - 12;
        for (int i = _toasts.Count - 1; i >= 0; i--)
        {
            var (text, color, until) = _toasts[i];
            float a = (float)Math.Clamp(until - now, 0, 0.5) * 2;
            var sz = ImGui.CalcTextSize(text);
            var p = new Vector2(r.X + 12, y - sz.Y - 8);
            dl.AddRectFilled(p - new Vector2(8, 5), p + sz + new Vector2(8, 5), EditorTheme.U32(new Vector4(0.08f, 0.09f, 0.11f, 0.88f * a)), 4);
            dl.AddText(p, EditorTheme.U32(EditorTheme.WithAlpha(color, a)), text);
            y -= sz.Y + 16;
        }
    }

    /// <summary>Open a file at a line in the configured code editor (Preferences / BDV_EDITOR_OPEN).</summary>
    public void OpenInEditor(string file, int line, int col = 1)
    {
        var f = ResolveSource(file) ?? file;
        var err = Settings.OpenInCodeEditor(f, line, col);
        if (err != null)
            Notify($"Could not open the code editor: {err} (Edit > Preferences)", EditorTheme.Err);
        else
            Notify($"Opened {CreationSites.Relative(f, ProjectRoot)}:{line}");
    }

    /// <summary>A source path as printed by the compiler or a stack trace → an existing absolute file.</summary>
    public string? ResolveSource(string path)
    {
        if (string.IsNullOrEmpty(path))
            return null;
        try
        {
            if (Path.IsPathRooted(path))
                return File.Exists(path) ? path : null;
            foreach (var root in new[] { ProjectRoot, Directory.GetCurrentDirectory() })
            {
                for (var d = new DirectoryInfo(root); d != null; d = d.Parent)
                {
                    var f = Path.GetFullPath(Path.Combine(d.FullName, path));
                    if (File.Exists(f))
                        return f;
                }
            }
        }
        catch { }
        return null;
    }

    /// <summary>Bring a panel to the front by name (inspector, scene, console, source, files, data, stats, project, signals,
    /// history, game, or a plugin panel's key / menu name: assets, devviews, datatables, code…).</summary>
    public void FocusPanel(string name)
    {
        var key = new string(name.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
        foreach (var (n, p, info) in PluginPanels)
            if (EditorPanelPlugins.KeyOf(n, info) == key || string.Equals(n, name, StringComparison.OrdinalIgnoreCase))
            {
                p.Focus();
                return;
            }
        switch (name.ToLowerInvariant())
        {
            case "inspector":
                Inspector.Focus();
                break;
            case "scene" or "tree":
                Tree.Focus();
                break;
            case "console":
                Console.Focus();
                break;
            case "source":
                Source.Focus();
                break;
            case "files":
                Files.Focus();
                break;
            case "data" or "objects":
                Data.Focus();
                break;
            case "stats":
                Stats.Focus();
                break;
            case "project":
                Project.Focus();
                break;
            case "signals" or "groups":
                Signals.Focus();
                break;
            case "history":
                History.Focus();
                break;
            case "game":
                GamePanel.Focus();
                break;
            case "viewport":
                Viewport.FocusRequested = true;
                break;   // [wyrdmark-editor] (the World Map and Gallery dock as its tabs)
            default:
                throw new ArgumentException($"unknown panel '{name}' (inspector scene console source files data stats project signals history game{string.Concat(PluginPanels.Select(p => " " + EditorPanelPlugins.KeyOf(p.Name, p.Info)))})");
        }
    }

    public void CopyContext()
    {
        var md = ContextExport.Build(this, Selected, InspectedObject);
        ImGui.SetClipboardText(md);
        Notify($"Copied context for Claude ({md.Length:N0} chars) — paste it into your chat");
    }

    // ═════════════════════════════════════════════════════════════════════
    //  state: across reloads (host store) and sessions (~/.bdv-editor)
    // ═════════════════════════════════════════════════════════════════════

    private bool _stateDirty;
    internal void SaveStateSoon() => _stateDirty = true;

    private void RestoreState()
    {
        if (NoProject)
            return;   // the Project Manager has no layout or view state
        // the docking layout is shared by every project: load it even when this project has no saved state yet
        if (Host?.Store is { } st2 && st2.TryGetValue("layout", out var ini) && !string.IsNullOrEmpty(ini))
            _pendingIni = ini;
        else if (EditorSettings.ReadLayout() is { } disk)
            _pendingIni = disk;
        string? json = null;
        if (Host?.Store is { } store && store.TryGetValue("state:" + ProjectRoot, out var s))
            json = s;
        json ??= EditorSettings.ReadProjectState(ProjectRoot);
        if (json == null)
            return;
        try
        {
            var j = JsonNode.Parse(json)!.AsObject();
            _pendingSelectPath = j["selection"]?.GetValue<string>();
            _pendingSelectUntil = 6;
            if (j["playing"] is { } pl)
            {
                Playing = pl.GetValue<bool>();
                if (!Playing && Host != null)
                    _warmupTicks = 20;
            }
            if (j["timeScale"] is { } tsn)
                TimeScale = tsn.GetValue<float>();
            if (j["viewport"] is JsonObject vo)
                Viewport.Restore(vo);
            if (j["panels"] is JsonObject po)
                RestorePanels(po);
            if (j["source"] is JsonObject so)
                Source.Restore(so);
            if (j["treeFilter"] is { } tf)
                Tree.Filter = tf.GetValue<string>();
            if (j["shading"] is { } sh && Enum.TryParse<ViewShading>(sh.GetValue<string>(), out var shv))
                Viewport.Shading = shv;
            if (j["world"] is JsonObject wo)
                WorldTools.Restore(wo);   // [wyrdmark-editor] overlays, radius, x-ray, stream from the editor camera
            if (j["recentScenes"] is JsonArray rs)
                foreach (var r in rs)
                    if (r?.GetValue<string>() is { } rp && !_recentScenes.Contains(rp))
                        _recentScenes.Add(rp);
            if (Host == null)
                _pendingSelectPath = null;   // a fresh process builds a different world; keep only view state
        }
        catch (Exception e) { System.Console.Error.WriteLine($"[editor] could not restore state: {e.Message}"); }
    }

    private string? _pendingIni;

    /// <summary>Load the saved docking layout once the ImGui context exists (first UI frame).</summary>
    internal void LoadLayoutIfPending()
    {
        if (_pendingIni == null)
            return;
        try
        {
            ImGui.LoadIniSettingsFromMemory(_pendingIni);
            _layoutLoaded = true;
        }
        catch { }
        _pendingIni = null;
    }

    private void RestorePanels(JsonObject po)
    {
        bool B(string k, bool d) => po[k]?.GetValue<bool>() ?? d;
        Tree.Open = B("scene", true);
        Inspector.Open = B("inspector", true);
        Console.Open = B("console", true);
        Files.Open = B("files", true);
        Source.Open = B("source", true);
        Data.Open = B("data", true);
        Stats.Open = B("stats", true);
        Project.Open = B("project", true);
        Signals.Open = B("signals", true);
        History.Open = B("history", false);
        GamePanel.Open = B("game", Extensions.Count > 0);
        foreach (var (n, p, info) in PluginPanels)
            p.Open = B("plugin:" + EditorPanelPlugins.KeyOf(n, info), info.OpenByDefault);
    }

    public string StateJson()
    {
        var panels = new JsonObject
        {
            ["scene"] = Tree.Open,
            ["inspector"] = Inspector.Open,
            ["console"] = Console.Open,
            ["files"] = Files.Open,
            ["source"] = Source.Open,
            ["data"] = Data.Open,
            ["stats"] = Stats.Open,
            ["project"] = Project.Open,
            ["signals"] = Signals.Open,
            ["history"] = History.Open,
            ["game"] = GamePanel.Open,
        };
        foreach (var (n, p, info) in PluginPanels)
            panels["plugin:" + EditorPanelPlugins.KeyOf(n, info)] = p.Open;
        var j = new JsonObject
        {
            ["selection"] = Selected != null ? NodePaths.PathOf(Selected) : null,
            ["playing"] = Playing,
            ["timeScale"] = TimeScale,
            ["viewport"] = Viewport.Save(),
            ["panels"] = panels,
            ["shading"] = Viewport.Shading.ToString(),
            ["recentScenes"] = new JsonArray(_recentScenes.Select(r => (JsonNode)JsonValue.Create(r)!).ToArray()),
            ["source"] = Source.Save(),
            ["treeFilter"] = Tree.Filter,
            ["world"] = WorldTools.Save(),   // [wyrdmark-editor]
        };
        return j.ToJsonString();
    }

    internal void SaveState()
    {
        _stateDirty = false;
        if (NoProject)
        {
            Settings.Save();
            return;
        }
        string state;
        try
        {
            state = StateJson();
        }
        catch (Exception e) { System.Console.Error.WriteLine($"[editor] state: {e.Message}"); return; }
        string? ini = null;
        // only once this run has its layout (loaded or built): a run that ends before its first editor frame (a self-test
        // view) would otherwise save ImGui's empty settings over the saved docking layout — every panel floating next time
        try
        {
            if (Active && _layoutBuilt)
            {
                ini = ImGui.SaveIniSettingsToMemory();
                ImGui.GetIO().WantSaveIniSettings = false;
            }
        }
        catch { }
        if (Host?.Store is { } store)
        {
            store["state:" + ProjectRoot] = state;
            if (!string.IsNullOrEmpty(ini))
                store["layout"] = ini;
        }
        EditorSettings.WriteProjectState(ProjectRoot, state);
        if (!string.IsNullOrEmpty(ini))
            EditorSettings.WriteLayout(ini);
        Settings.Save();
    }

    internal void Shutdown()
    {
        Source.StashForReload();   // [editor-save] open files (unsaved text, caret, undo) come back after the reload
        Ledger.StashForReload();   // [editor-save] unsaved inspector edits too
        StashUnsavedForReload();
        SaveState();
        // feature panels holding run resources (the Sound Hall's live audio sources…) release them before the run unloads
        foreach (var (_, p, _) in PluginPanels)
            if (p is IDisposable d)
            {
                try
                {
                    d.Dispose();
                }
                catch (Exception e) { System.Console.Error.WriteLine($"[editor] {p.GetType().Name}.Dispose: {e.Message}"); }
            }
        Three?.Dispose();
        try
        {
            WorldTools.Release();
        }
        catch { }   // [wyrdmark-editor] streamers / terrains back to the game's camera
        Viewport.Dispose();
        if (Current == this)
            Current = null;
    }
}
