using System.Numerics;
using System.Reflection;

namespace BdvEngine.Editor;

/// <summary>What the editor is doing with the game.</summary>
public enum EditorPlayState
{
    /// <summary>A code-first game (no project.json): it always runs; Play/Pause/Step only control time.</summary>
    Runtime,
    /// <summary>A standard project being edited: scripts are off (only <c>[Tool]</c> scripts run), the scene is what
    /// the file says plus your unsaved edits.</summary>
    Edit,
    /// <summary>Playing a copy of the edited scene with scripts on. Stop throws the copy away and brings the edited
    /// scene back exactly as it was (Godot's Play / Stop).</summary>
    Play,
}

// Edit mode vs Play for standard projects. Godot runs the game in another process; here the game runs in the
// editor's process, so Play builds a fresh copy of the edited scene (from its in-memory text: unsaved edits
// included) and fresh autoloads, with scripts on, while the edited scene waits detached from the tree (colliders
// off). Stop frees everything the run created, clears the tree's timers and deferred calls, and re-attaches the
// edited scene, autoloads (inert again), environment, camera and undo history. Static fields in game code are the
// one thing a run can leak into the next (a separate process would not); see docs/EDITOR.md "Play and Stop".
public sealed partial class EditorShell
{
    public EditorPlayState PlayState { get; private set; } = EditorPlayState.Runtime;
    /// <summary>A standard project opened in the editor: edit mode, Play/Stop, scene saving.</summary>
    public bool EditMode => PlayState == EditorPlayState.Edit;

    internal sealed class PlaySession
    {
        public required SimObject EditScene;
        /// <summary>The edited scene's text when Play started (what the run was built from; what a reload while
        /// playing keeps — the edited scene is detached then, so its outside paths can't be computed).</summary>
        public required string EditJson;
        public required int EditIndex;
        public required HashSet<SimObject> RootBefore, OverlayBefore;
        public required List<(Collider C, bool Enabled)> Colliders;
        public required WorldEnvironment Env;
        public required CameraState Camera;
        public required UndoStack EditUndo;
        /// <summary>The edit-mode autoloads (name, node, index under /root): detached while playing, not freed —
        /// connections from the scene to them (<c>"to": "/root/Game"</c>) must survive for the next save.</summary>
        public required List<(string Name, SimObject Node, int Index)> EditAutoloads;
        public string? Selection;
        public bool GameCamera;
        public DateTime SceneStamp;
        public long StartTicks;
    }

    internal PlaySession? _play;

    /// <summary>Engine.EditorLoad, before the game's Init: a standard project opened in the editor starts in edit
    /// mode, so the main scene and autoloads are built with their scripts off.</summary>
    internal void EnterEditModeAtBoot()
    {
        if (!global::BdvEngine.Project.IsLoaded || global::BdvEngine.Project.Args.Has("play"))
            return;
        World.Scene.Tree.ScriptsActive = false;
        PlayState = EditorPlayState.Edit;
        Playing = true;   // ticks keep running in edit mode: [Tool] scripts, animation previews, matrices
    }

    /// <summary>After the first frames of a booted project: restore unsaved edits kept across a reload, attach a
    /// script a "New Script" asked for.</summary>
    private int _afterBoot;
    private void AfterBootFrames()
    {
        if (_afterBoot > 3)
            return;
        _afterBoot++;
        if (_afterBoot == 1 && PlayState == EditorPlayState.Edit)
        {
            // edit mode looks through the editor camera (the game's camera scripts are off)
            if (!Viewport.HasEditorCameraState && Model.EditedSceneRoot(World) is { } scene)
                Viewport.FrameAll(scene);
            else
                Viewport.UseEditorCamera();
        }
        if (_afterBoot == 2)
            RestoreUnsaved();
        if (_afterBoot >= 2)
            AttachPendingScript();
    }

    // ═════════════════════════════════════════════════════════════════════
    //  Play
    // ═════════════════════════════════════════════════════════════════════

    public bool StartPlay()
    {
        if (PlayState != EditorPlayState.Edit)
            return false;
        var tree = World.Scene.Tree;
        var edit = tree.CurrentScene;
        if (edit == null || edit.Parent == null)
        {
            Notify("No scene to play (File > Open Scene)", EditorTheme.Warn);
            return false;
        }

        string json;
        try
        {
            json = SceneFiles.ToJson(edit);
        }
        catch (Exception e) { Notify($"Can't play: the scene does not serialise ({e.Message})", EditorTheme.Err); return false; }
        var path = edit.SceneFilePath ?? "res://unsaved.scene.json";

        var session = new PlaySession
        {
            EditScene = edit,
            EditJson = json,
            EditIndex = edit.GetIndex(),
            RootBefore = new HashSet<SimObject>(ReferenceEqualityComparer.Instance),
            OverlayBefore = new HashSet<SimObject>(World.Scene.Overlay.Children, ReferenceEqualityComparer.Instance),
            Colliders = new(),
            Env = new WorldEnvironment(),
            Camera = CameraState.Of(World.Camera),
            EditUndo = Undo,
            EditAutoloads = tree.Autoloads.Select(a => (a.Name, a.Node, a.Node.GetIndex())).ToList(),
            Selection = Selected != null ? NodePaths.PathOf(Selected) : null,
            GameCamera = Viewport.UsingGameCamera,
            SceneStamp = SceneStamp(edit.SceneFilePath),
            StartTicks = GameTicks,
        };
        SettingsJson.CopyInto(World.Environment, session.Env);

        // the edited scene and the edit-mode autoloads wait outside the tree (kept, not freed: undo history, selection
        // and connections stay valid); their colliders stay registered but off
        foreach (var root in session.EditAutoloads.Select(a => a.Node).Append(edit))
            foreach (var n in root.Descendants())
                foreach (var c in n.Components.OfType<Collider>())
                {
                    session.Colliders.Add((c, c.Enabled));
                    c.Enabled = false;
                }
        edit.Parent.RemoveChild(edit);
        foreach (var (_, node, _) in session.EditAutoloads)
            node.Parent?.RemoveChild(node);
        ClearAutoloadList(tree);
        foreach (var n in tree.Root.Children)
            session.RootBefore.Add(n);

        _play = session;
        Ledger.Clear();   // [editor-save] edits made while playing: kept with Ctrl+S, else thrown away with the run
        PlayState = EditorPlayState.Play;
        Undo = new UndoStack();
        Undo.Changed += OnEdited;
        Select(null, record: false);
        try
        {
            tree.ScriptsActive = true;
            CreateAutoloads(tree);
            var fresh = BuildScene(json, path);
            tree.CurrentScene = fresh;
            tree.Root.AddChildAt(fresh, Math.Min(session.EditIndex, tree.Root.ChildCount));
        }
        catch (Exception e)
        {
            ReportFrameError("play", e);
            Notify($"Play failed: {e.GetType().Name}: {e.Message} — stopped", EditorTheme.Err);
            StopPlay();
            return false;
        }
        Playing = true;
        if (Settings.PlayInGameCamera)
            Viewport.UseGameCamera();
        Notify($"{Icons.Play} Playing {path} — Stop (F8 / Ctrl+P) returns to the scene as you left it", EditorTheme.Accent);
        if (session.Selection != null)
            _pendingSelectPath = session.Selection;
        _pendingSelectUntil = _clock.Elapsed.TotalSeconds + 2;
        return true;
    }

    public bool StopPlay()
    {
        if (PlayState != EditorPlayState.Play || _play is not { } s)
            return false;
        var tree = World.Scene.Tree;
        var selPath = Selected != null ? NodePaths.PathOf(Selected) : s.Selection;
        tree.ScriptsActive = false;
        try
        {
            AudioManager.StopAll();
        }
        catch { }
        Input.ReleaseAllSimulated();

        // everything the run created goes
        foreach (var n in tree.Root.Children.ToList())
            if (!s.RootBefore.Contains(n))
                SafeFree(n);
        foreach (var n in World.Scene.Overlay.Children.ToList())
            if (!s.OverlayBefore.Contains(n))
                SafeFree(n);
        ClearTreeQueues(tree);
        ClearAutoloadList(tree);
        tree.Paused = false;

        // the edited world comes back: autoloads first (in their places), then the scene
        foreach (var (name, node, index) in s.EditAutoloads.OrderBy(a => a.Index))
        {
            tree.RegisterAutoload(name, node);
            if (!node.IsFreed)
                tree.Root.AddChildAt(node, Math.Clamp(index, 0, tree.Root.ChildCount));
        }
        tree.Root.AddChildAt(s.EditScene, Math.Min(s.EditIndex, tree.Root.ChildCount));
        tree.CurrentScene = s.EditScene;
        foreach (var (c, en) in s.Colliders)
            c.Enabled = en;
        SettingsJson.CopyInto(s.Env, World.Environment);
        s.Camera.ApplyTo(World.Camera);
        Undo = s.EditUndo;
        _play = null;
        Ledger.Clear();   // [editor-save] play edits not kept with Ctrl+S end with the run
        PlayState = EditorPlayState.Edit;
        Playing = true;
        InputManager.CursorLocked = false;
        Viewport.ReleaseGameInputQuiet();
        if (!s.GameCamera)
            Viewport.UseEditorCamera();

        // the file changed on disk while playing (an agent edited it) and you had nothing unsaved: take the new one
        if (s.EditScene.SceneFilePath is { } p && SceneStamp(p) != s.SceneStamp && !SceneFiles.IsDirty(s.EditScene))
        {
            try
            {
                tree.ChangeSceneNow(PackedScene.Load(p));
                Notify($"{p} changed on disk while playing — reloaded");
            }
            catch (Exception e) { Notify($"Reload of {p} failed: {e.Message}", EditorTheme.Err); }
        }
        _pendingSelectPath = selPath;
        _pendingSelectUntil = _clock.Elapsed.TotalSeconds + 2;
        Notify($"{Icons.Stop} Stopped — back to editing{(SceneDirty ? " (unsaved edits kept)" : "")}", EditorTheme.Text);
        return true;
    }

    /// <summary>Ctrl+P / the top bar's main button: Play ↔ Stop in a standard project, Play ↔ Pause otherwise.</summary>
    public void TogglePlay()
    {
        switch (PlayState)
        {
            case EditorPlayState.Edit:
                StartPlay();
                break;
            case EditorPlayState.Play:
                StopPlay();
                break;
            default:
                Playing = !Playing;
                break;
        }
    }

    private void SafeFree(SimObject n)
    {
        try
        {
            n.Free();
        }
        catch (Exception e) { System.Console.Error.WriteLine($"[editor] stop: freeing {n.Name} threw {e.GetType().Name}: {e.Message}"); }
    }

    private static DateTime SceneStamp(string? resPath)
    {
        if (resPath == null)
            return default;
        try
        {
            var f = ProjectPaths.ToFilePath(resPath);
            return File.Exists(f) ? File.GetLastWriteTimeUtc(f) : default;
        }
        catch { return default; }
    }

    // ── autoloads (as ProjectGame.Boot makes them) ──

    private static readonly FieldInfo? AutoloadsField = typeof(SceneTree).GetField("_autoloads", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? TimersField = typeof(SceneTree).GetField("_timers", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? DeferredField = typeof(SceneTree).GetField("_deferred", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? ToFreeField = typeof(SceneTree).GetField("_toFree", BindingFlags.Instance | BindingFlags.NonPublic);

    private static void ClearAutoloadList(SceneTree tree)
    {
        if (AutoloadsField?.GetValue(tree) is System.Collections.IList list)
            list.Clear();
    }

    private void CreateAutoloads(SceneTree tree)
    {
        foreach (var al in global::BdvEngine.Project.Settings.Autoloads)
        {
            try
            {
                SimObject node;
                if (al.Scene != null)
                    node = PackedScene.Load(al.Scene).Instantiate(World);
                else
                {
                    node = new SimObject(World.NextId(), al.Name);
                    if (al.Script != null)
                        node.AddScript(ClassDB.CreateScript(al.Script));
                }
                node.Name = al.Name;
                tree.RegisterAutoload(al.Name, node);
                tree.Root.AddChild(node);
            }
            catch (Exception e) { Notify($"Autoload {al.Name}: {e.InnerException?.Message ?? e.Message}", EditorTheme.Err); }
        }
        // autoloads sit before the current scene, as at boot
        if (tree.CurrentScene is { Parent: not null } cs)
            tree.Root.MoveChild(cs, -1);
    }

    private static void ClearTreeQueues(SceneTree tree)
    {
        (TimersField?.GetValue(tree) as System.Collections.IList)?.Clear();
        (DeferredField?.GetValue(tree) as Queue<Action>)?.Clear();
        (ToFreeField?.GetValue(tree) as System.Collections.IList)?.Clear();
    }
}

/// <summary>The game camera's settings, kept across a Play run.</summary>
internal readonly record struct CameraState(ProjectionMode Mode, float X, float Y, float Zoom, Vector3 Position, Vector3 Target, Vector3 Up,
                                             float Fov, float Near, float Far, float L, float R, float B, float T)
{
    public static CameraState Of(Camera c) => new(c.Mode, c.X, c.Y, c.Zoom, c.Position, c.Target, c.Up, c.FieldOfView, c.Near, c.Far,
                                                   c.OrthoLeft, c.OrthoRight, c.OrthoBottom, c.OrthoTop);
    public void ApplyTo(Camera c)
    {
        c.Mode = Mode;
        c.X = X;
        c.Y = Y;
        c.Zoom = Zoom;
        c.Position = Position;
        c.Target = Target;
        c.Up = Up;
        c.FieldOfView = Fov;
        c.Near = Near;
        c.Far = Far;
        c.OrthoLeft = L;
        c.OrthoRight = R;
        c.OrthoBottom = B;
        c.OrthoTop = T;
    }
}
