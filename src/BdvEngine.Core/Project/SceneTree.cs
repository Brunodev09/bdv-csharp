using System.Reflection;

namespace BdvEngine;

/// <summary>
/// Godot's <c>SceneTree</c>: the running game's tree services — pause, groups, deferred calls and deletion,
/// the fixed physics step, input-event dispatch, timers and scene changes. One per <see cref="Scene"/>
/// (<c>World.Scene.Tree</c>; from a script, <see cref="NodeScript.Tree"/>).
///
/// <para><b>Frame order</b> (inside <see cref="Scene.Update"/>): input events → <c>OnInput</c> /
/// <c>OnUnhandledInput</c> (deepest/last node first) → <c>PhysicsProcess</c> × N fixed ticks → <c>Process</c>
/// (tree order; components and behaviors on the same walk) → timers → deferred calls → queued frees. Camera
/// nodes (<see cref="Camera3D"/>) apply after the transforms are final, right before rendering.</para>
/// </summary>
public sealed class SceneTree
{
    /// <summary>
    /// Godot semantics for code that relies on them; set by <see cref="ProjectRunner"/> for standard projects,
    /// off by default so code-first games behave exactly as before. When on: <see cref="SimObject.AddChild"/>
    /// renames a child whose name a sibling already uses (<c>Enemy</c> → <c>Enemy2</c>), and a child added under
    /// a loaded node is loaded at once (its colliders join physics, its audio sources start).
    /// </summary>
    public static bool StandardMode
    {
        get; set;
    }

    /// <summary>The tree that ran most recently (the game's) — for code without a node at hand.</summary>
    public static SceneTree? Current
    {
        get; private set;
    }

    /// <summary>The input event being dispatched right now (see <see cref="NodeScript.OnInput"/>).</summary>
    public static InputEvent? CurrentInputEvent
    {
        get; private set;
    }

    internal SceneTree(Scene scene)
    {
        Scene = scene;
        Current ??= this;
    }

    public Scene Scene
    {
        get;
    }
    /// <summary>The world that owns this tree (camera, environment).</summary>
    public World? World => Scene.World;
    /// <summary>The tree root (<c>/root</c>): autoloads and the current scene are its children.</summary>
    public SimObject Root => Scene.Root;

    /// <summary>The scene loaded as the game's main/current scene (<see cref="ChangeSceneToFile"/>).</summary>
    public SimObject? CurrentScene
    {
        get; set;
    }

    /// <summary>[wyrdmark-integ-kernel] A code-first game opts in to the standard model's live adds for THIS tree: a child added under
    /// a loaded node is loaded at once (its components' <c>Load</c> runs: cloth registers with the solver, colliders join physics,
    /// materials bind) instead of waiting for a <c>Load()</c> the game has to remember. Off by default (code-first games behave as
    /// before); <see cref="StandardMode"/> implies it for every tree. Idempotent with explicit <c>Load()</c> calls.
    /// docs/native/scene_autoload.md, gate tools/check_autoload.cs.</summary>
    public bool AutoLoad
    {
        get; set;
    }

    /// <summary>Pause the game: nodes whose effective <see cref="ProcessMode"/> is Pausable stop running
    /// (scripts, components, behaviors — animators and particles freeze too); WhenPaused/Always nodes run.</summary>
    public bool Paused
    {
        get => _paused;
        set
        {
            if (_paused == value)
                return;
            _paused = value;
            _pausedChanged?.Emit(value);
        }
    }
    private bool _paused;
    private Signal<bool>? _pausedChanged;
    /// <summary>Emitted with the new state when <see cref="Paused"/> changes.</summary>
    public Signal<bool> PausedChanged => _pausedChanged ??= new Signal<bool>("PausedChanged", this);

    /// <summary>
    /// Scripts on/off — the editor's edit mode (Godot's editor, where only <c>@tool</c> scripts run). While false,
    /// scripts get no callbacks (EnterTree/Ready/Process/PhysicsProcess/input/hud) unless marked
    /// <see cref="ToolAttribute"/>, so a scene can be edited in its saved state and saved without runtime changes
    /// leaking in. Setting it back to true starts the scripts that haven't run yet (EnterTree, then Ready, in tree
    /// order) — "play from here"; to play from the saved file instead, call <see cref="ReloadCurrentScene"/>.
    /// </summary>
    public bool ScriptsActive
    {
        get => _scriptsActive;
        set
        {
            if (_scriptsActive == value)
                return;
            _scriptsActive = value;
            if (value)
            {
                Scene.Root.StartPendingScripts();
                Scene.Overlay.StartPendingScripts();
            }
        }
    }
    private bool _scriptsActive = true;

    /// <summary>Fixed physics ticks per second (<c>project.json</c> <c>physics.tickRate</c>).</summary>
    public int PhysicsTicksPerSecond { get; set; } = 60;
    /// <summary>The largest dt a script's <c>Process</c> receives (seconds; default 0.1). A long hitch — the first
    /// frame after loading, a breakpoint — then slows the game down for a frame instead of teleporting things
    /// through walls.</summary>
    public float MaxProcessDelta { get; set; } = 0.1f;

    /// <summary>At most this many physics ticks per frame (a long hitch drops time instead of spiralling).</summary>
    public int MaxPhysicsStepsPerFrame { get; set; } = 8;
    public float PhysicsDelta => 1f / Math.Max(1, PhysicsTicksPerSecond);
    /// <summary>Frames processed so far.</summary>
    public long ProcessFrames
    {
        get; private set;
    }
    /// <summary>Physics ticks run so far.</summary>
    public long PhysicsFrames
    {
        get; private set;
    }
    /// <summary>Fraction of a physics tick accumulated but not yet run (0..1) — for interpolating visuals.</summary>
    public float PhysicsInterpolation => (float)(_physicsAcc * PhysicsTicksPerSecond);
    private double _physicsAcc;

    private Signal<float>? _processFrame, _physicsFrame;
    /// <summary>Emitted at the start of every frame's process step, with dt (Godot <c>process_frame</c>).</summary>
    public Signal<float> ProcessFrame => _processFrame ??= new Signal<float>("ProcessFrame", this);
    /// <summary>Emitted before every physics tick, with the fixed dt (Godot <c>physics_frame</c>).</summary>
    public Signal<float> PhysicsFrame => _physicsFrame ??= new Signal<float>("PhysicsFrame", this);

    // ── groups ─────────────────────────────────────────────────────────────────────────────────

    private readonly Dictionary<string, List<SimObject>> _groups = new(StringComparer.Ordinal);

    internal void IndexGroups(SimObject n, HashSet<string> groups)
    {
        foreach (var g in groups)
            IndexGroup(n, g);
    }
    internal void UnindexGroups(SimObject n, HashSet<string> groups)
    {
        foreach (var g in groups)
            UnindexGroup(n, g);
    }
    internal void IndexGroup(SimObject n, string g)
    {
        if (!_groups.TryGetValue(g, out var list))
            _groups[g] = list = new List<SimObject>();
        if (!list.Contains(n))
            list.Add(n);
    }
    internal void UnindexGroup(SimObject n, string g)
    {
        if (_groups.TryGetValue(g, out var list))
            list.Remove(n);
    }

    /// <summary>The in-tree nodes of a group, in the order they joined (Godot <c>get_nodes_in_group</c>). A copy:
    /// safe to free nodes while iterating.</summary>
    public IReadOnlyList<SimObject> GetNodesInGroup(string group)
        => _groups.TryGetValue(group, out var list) ? list.Where(n => !n.IsQueuedForDeletion).ToList() : Array.Empty<SimObject>();

    /// <summary>The scripts of type <typeparamref name="T"/> on the nodes of a group.</summary>
    public IReadOnlyList<T> GetNodesInGroup<T>(string group) where T : class
        => GetNodesInGroup(group).Select(n => n.As<T>()).Where(x => x != null).Select(x => x!).ToList();

    public SimObject? GetFirstNodeInGroup(string group)
        => _groups.TryGetValue(group, out var list) ? list.FirstOrDefault(n => !n.IsQueuedForDeletion) : null;

    public int CountInGroup(string group) => _groups.TryGetValue(group, out var list) ? list.Count(n => !n.IsQueuedForDeletion) : 0;
    public bool HasGroup(string group) => CountInGroup(group) > 0;
    /// <summary>Every group that has at least one node in the tree.</summary>
    public IEnumerable<string> GroupNames => _groups.Where(kv => kv.Value.Count > 0).Select(kv => kv.Key).OrderBy(x => x, StringComparer.Ordinal);

    /// <summary>Call <paramref name="action"/> on every <typeparamref name="T"/> (script/component/node) in a group.</summary>
    public int CallGroup<T>(string group, Action<T> action) where T : class
    {
        int n = 0;
        foreach (var x in GetNodesInGroup<T>(group))
        {
            action(x);
            n++;
        }
        return n;
    }

    /// <summary>Call a method by name on every node of a group (the first script that has it, else the node) —
    /// Godot <c>call_group</c>. Returns how many nodes had the method.</summary>
    public int CallGroup(string group, string method, params object?[] args)
    {
        int n = 0;
        foreach (var node in GetNodesInGroup(group))
        {
            object? target = null;
            MethodInfo? mi = null;
            foreach (var s in node.Scripts)
            {
                mi = s.GetType().GetMethod(method, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null,
                    args.Select(a => a?.GetType() ?? typeof(object)).ToArray(), null)
                     ?? s.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                        .FirstOrDefault(m => m.Name == method && m.GetParameters().Length == args.Length);
                if (mi != null)
                {
                    target = s;
                    break;
                }
            }
            if (mi == null)
            {
                mi = typeof(SimObject).GetMethods().FirstOrDefault(m => m.Name == method && m.GetParameters().Length == args.Length);
                target = node;
            }
            if (mi == null)
                continue;
            mi.Invoke(target, args);
            n++;
        }
        return n;
    }

    // ── deferred calls and deletion ───────────────────────────────────────────────────────────

    private readonly Queue<Action> _deferred = new();
    private readonly List<SimObject> _toFree = new();
    private static readonly Queue<Action> s_globalDeferred = new();

    /// <summary>Run <paramref name="action"/> at the end of this frame (Godot <c>call_deferred</c>).</summary>
    public void CallDeferred(Action action) => _deferred.Enqueue(action);

    /// <summary>Defer without a tree at hand (runs at the end of the next frame of whichever tree runs).</summary>
    public static void CallDeferredGlobal(Action action)
    {
        if (Current != null)
            Current._deferred.Enqueue(action);
        else
            s_globalDeferred.Enqueue(action);
    }

    internal void EnqueueFree(SimObject n) => _toFree.Add(n);

    /// <summary>Run deferred calls (until none are left; capped) and free queued nodes now.</summary>
    public void FlushDeferred()
    {
        while (s_globalDeferred.Count > 0)
            _deferred.Enqueue(s_globalDeferred.Dequeue());
        int guard = 0;
        while (_deferred.Count > 0 && guard++ < 100_000)
            _deferred.Dequeue()();
        if (_toFree.Count > 0)
        {
            var batch = _toFree.ToArray();
            _toFree.Clear();
            foreach (var n in batch)
            if (!n.IsFreed)
                n.Free();
        }
    }

    // ── scene-file connections waiting for the whole tree (absolute paths) ─────────────────────

    private static readonly List<(SimObject Node, Action<SimObject> Action)> s_untilInTree = new();

    /// <summary>Run <paramref name="action"/> as soon as <paramref name="node"/> is in a tree (now if it already is) —
    /// before Ready propagates. Scene files use it for absolute node paths (<c>/root/Game</c>).</summary>
    public static void DeferUntilInTree(SimObject node, Action<SimObject> action)
    {
        if (node.IsInsideTree)
        {
            action(node);
            return;
        }
        s_untilInTree.Add((node, action));
    }

    internal void AfterSubtreeEntered(SimObject subtree)
    {
        if (s_untilInTree.Count == 0)
            return;
        for (int i = 0; i < s_untilInTree.Count; i++)
        {
            var (node, action) = s_untilInTree[i];
            if (node.IsFreed)
            {
                s_untilInTree.RemoveAt(i--);
                continue;
            }
            if (!node.IsInsideTree)
                continue;
            s_untilInTree.RemoveAt(i--);
            action(node);
        }
    }

    // ── timers ─────────────────────────────────────────────────────────────────────────────────

    private readonly List<SceneTreeTimer> _timers = new();

    /// <summary>A one-shot timer whose <see cref="SceneTreeTimer.Timeout"/> fires after <paramref name="seconds"/>
    /// of (unpaused, unless <paramref name="processAlways"/>) game time — Godot <c>create_timer</c>.</summary>
    public SceneTreeTimer CreateTimer(float seconds, bool processAlways = false)
    {
        var t = new SceneTreeTimer(seconds, processAlways);
        _timers.Add(t);
        return t;
    }

    // ── scene changes: BdvEngine's (scene files carry meshes and materials) — Project/SceneTree.Scenes.cs ──────────────

    // ── autoloads ──────────────────────────────────────────────────────────────────────────────

    private readonly List<(string Name, SimObject Node)> _autoloads = new();

    internal void RegisterAutoload(string name, SimObject node) => _autoloads.Add((name, node));

    /// <summary>The autoload nodes (<c>project.json</c> "autoload"), in creation order — each lives at <c>/root/&lt;Name&gt;</c>.</summary>
    public IReadOnlyList<(string Name, SimObject Node)> Autoloads => _autoloads;

    /// <summary>The autoload whose node carries a <typeparamref name="T"/> script (or is one): <c>Tree.Autoload&lt;GameManager&gt;()</c>.
    /// Same as <c>GetNode&lt;GameManager&gt;("/root/Game")</c> without spelling the name.</summary>
    public T Autoload<T>() where T : class
    {
        foreach (var (_, n) in _autoloads)
        if (n.As<T>() is { } t)
            return t;
        throw new InvalidOperationException($"no autoload has a {typeof(T).Name} (autoloads: {string.Join(", ", _autoloads.Select(a => a.Name))})");
    }

    // ── text dump ──────────────────────────────────────────────────────────────────────────────

    /// <summary>The tree as indented text — one line per node: name, scripts, scene file, groups, world position.
    /// What <c>--dump-tree</c> prints; the quickest way for an agent to see what a scene actually built.</summary>
    public string DumpTree(SimObject? from = null, int maxDepth = 12)
    {
        var sb = new System.Text.StringBuilder();
        void Walk(SimObject n, int depth)
        {
            if (depth > maxDepth)
                return;
            sb.Append(' ', depth * 2).Append(n.Name);
            if (n.Scripts.Count > 0)
                sb.Append("  [").Append(string.Join(", ", n.Scripts.Select(s => s.GetType().Name))).Append(']');
            if (n.SceneFilePath != null && n.SceneInfo?.IsInstance == true)
                sb.Append("  <").Append(n.SceneFilePath).Append('>');
            if (n.Groups.Count > 0)
                sb.Append("  {").Append(string.Join(",", n.Groups)).Append('}');
            var p = n.WorldMatrix.Translation;
            if (p != System.Numerics.Vector3.Zero)
                sb.Append(System.FormattableString.Invariant($"  @({p.X:0.##}, {p.Y:0.##}, {p.Z:0.##})"));
            if (!n.Visible)
                sb.Append("  hidden");
            sb.Append('\n');
            foreach (var c in n.Children)
                Walk(c, depth + 1);
        }
        Walk(from ?? Root, 0);
        return sb.ToString();
    }

    // ── lookups ────────────────────────────────────────────────────────────────────────────────

    /// <summary>Resolve an absolute node path (<c>/root/Main/Player</c>) — the editor/HTTP API entry point.</summary>
    public SimObject? FindByPath(string path) => Root.GetNodeOrNull(path.StartsWith('/') ? path : "/root/" + path);

    // ── the frame (called by Scene.Update) ────────────────────────────────────────────────────

    internal void BeginFrame(double dt)
    {
        Current = this;
        EngineHooks.TreeFrame?.Invoke();   // (BdvEngine: resource hot-reload polling, the input devices' refresh)
        DispatchInput();
    }

    // [wyrdmark-physics] fixed-step participants: a 3D physics world attached to this tree (PhysicsWorld3D.AttachTo) steps on
    // every tick, after the scripts' PhysicsProcess (which set velocities and forces), allocation-free (a signal's Emit isn't).
    private Action<float>[] _steppers = Array.Empty<Action<float>>();
    /// <summary>[wyrdmark-physics] Run <paramref name="step"/>(dt) on every fixed physics tick, after the scripts' <c>PhysicsProcess</c>.</summary>
    public void AddPhysicsStepper(Action<float> step)
    {
        if (Array.IndexOf(_steppers, step) >= 0)
            return;
        var a = new Action<float>[_steppers.Length + 1];
        _steppers.CopyTo(a, 0);
        a[^1] = step;
        _steppers = a;
    }
    public void RemovePhysicsStepper(Action<float> step)
    {
        int i = Array.IndexOf(_steppers, step);
        if (i < 0)
            return;
        var a = new Action<float>[_steppers.Length - 1];
        for (int k = 0, j = 0; k < _steppers.Length; k++)
        if (k != i)
            a[j++] = _steppers[k];
        _steppers = a;
    }

    internal void PhysicsTicks(double dt)
    {
        if (Scene.Root.SubtreeScriptCount == 0 && Scene.Overlay.SubtreeScriptCount == 0 && _physicsFrame == null && _steppers.Length == 0)
            return;
        double step = 1.0 / Math.Max(1, PhysicsTicksPerSecond);
        _physicsAcc += dt;
        int n = 0;
        while (_physicsAcc >= step - 1e-9)
        {
            _physicsAcc -= step;
            if (n++ >= MaxPhysicsStepsPerFrame)
            {
                _physicsAcc = 0;
                break;
            }
            PhysicsFrames++;
            _physicsFrame?.Emit((float)step);
            Scene.Root.PhysicsWalk((float)step, _paused, ProcessMode.Pausable);
            Scene.Overlay.PhysicsWalk((float)step, _paused, ProcessMode.Pausable);
            if (!_paused)
            {
                var st = _steppers;
                for (int k = 0; k < st.Length; k++)
                    st[k]((float)step);
            }   // [wyrdmark-physics]
        }
    }

    internal void BeforeProcess(double dt)
    {
        ProcessFrames++;
        _processFrame?.Emit((float)dt);
    }

    /// <summary>Called once per frame of any tree, after its timers fire and before deferred calls run (dt in seconds). TypeScript
    /// scripts' event loop (promises, setTimeout) runs here (<see cref="BdvEngine.Js.JsScripts"/>).</summary>
    public static Action<double>? FrameHook;

    internal void EndFrame(double dt)
    {
        FrameHook?.Invoke(dt);
        if (_timers.Count > 0)
            for (int i = 0; i < _timers.Count; i++)
            {
                var t = _timers[i];
                if (_paused && !t.ProcessAlways)
                    continue;
                t.TimeLeft -= (float)dt;
                if (t.TimeLeft > 0)
                    continue;
                _timers.RemoveAt(i--);
                t.Timeout.Emit();
            }
        FlushDeferred();
    }

    /// <summary>Draw every script's <see cref="NodeScript.OnHud"/> (tree order). The engine calls it after the
    /// game's own <c>OnHud</c>; a tree without scripts costs nothing.</summary>
    public void DrawHud()
    {
        if (Scene.Root.SubtreeScriptCount > 0)
            Scene.Root.HudWalk(_paused);
    }

    // ── input events ───────────────────────────────────────────────────────────────────────────

    private void DispatchInput()
    {
        var events = EngineHooks.DrainInput?.Invoke();
        if (events == null || events.Count == 0)
            return;
        bool any = Scene.Root.SubtreeScriptCount > 0 || Scene.Overlay.SubtreeScriptCount > 0;
        foreach (var e in events)
        {
            if (!any)
                continue;
            CurrentInputEvent = e;
            try
            {
                Scene.Root.InputWalk(e, _paused, unhandled: false, ProcessMode.Pausable);
                // the game UI (and the editor) take what they want before gameplay sees it
                bool uiTook = EngineHooks.UiTakes?.Invoke(e) ?? false;
                if (!e.Handled && !uiTook)
                    Scene.Root.InputWalk(e, _paused, unhandled: true, ProcessMode.Pausable);
            }
            finally { CurrentInputEvent = null; }
        }
    }
}

/// <summary>A one-shot timer from <see cref="SceneTree.CreateTimer"/>.</summary>
public sealed class SceneTreeTimer
{
    internal SceneTreeTimer(float seconds, bool processAlways)
    {
        TimeLeft = seconds;
        ProcessAlways = processAlways;
    }
    public float TimeLeft
    {
        get; internal set;
    }
    public bool ProcessAlways
    {
        get;
    }
    /// <summary>Emitted once when the time runs out.</summary>
    public Signal Timeout { get; } = new("Timeout");
}
