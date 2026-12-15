using System.Text;

namespace BdvEngine;

/// <summary>Godot's <c>process_mode</c>: whether a node's components, behaviors and scripts run while the
/// tree is paused (<see cref="SceneTree.Paused"/>). <see cref="Inherit"/> takes the parent's mode; the tree
/// root counts as <see cref="Pausable"/>.</summary>
public enum ProcessMode
{
    /// <summary>Same as the parent (the default).</summary>
    Inherit,
    /// <summary>Runs while the tree is not paused.</summary>
    Pausable,
    /// <summary>Runs only while the tree is paused (pause menus).</summary>
    WhenPaused,
    /// <summary>Runs whether or not the tree is paused (the HUD, a music manager).</summary>
    Always,
    /// <summary>Never runs.</summary>
    Disabled,
}

/// <summary>
/// The standard node API (AGENTS.md "Making a game"): scripts, paths, groups, owner, metadata, tree
/// notifications and deferred deletion — Godot's <c>Node</c>, on the engine's existing <see cref="SimObject"/>.
/// Nothing here changes how a code-first game behaves: a tree without scripts pays one bool and a counter
/// per node, and every walk below is pruned to the subtrees that hold scripts.
/// </summary>
public sealed partial class SimObject
{
    // ── tree membership ──────────────────────────────────────────────────────────────────────────
    private bool _inTree;            // attached (transitively) to a Scene root (Scene.Root / Scene.Overlay)
    private bool _treeRoot;          // Scene.Root / Scene.Overlay themselves
    private bool _ready;             // Ready has run (once per node, as in Godot)
    private int _subtreeScripts;     // NodeScripts in this subtree, self included — prunes physics/input/hud walks
    private List<NodeScript>? _scripts;
    private HashSet<string>? _groups;
    private HashSet<string>? _persistentGroups;
    private Dictionary<string, object?>? _meta;

    internal void MarkTreeRoot(Scene scene)
    {
        _treeRoot = true;
        _inTree = true;
        _scene = scene;
        _ready = true;
    }

    /// <summary>True while this node is attached (through its parents) to the scene tree — Godot's
    /// <c>is_inside_tree()</c>. Scripts get <see cref="NodeScript.EnterTree"/> / <see cref="NodeScript.Ready"/>
    /// when it becomes true and <see cref="NodeScript.ExitTree"/> when it stops being true.</summary>
    public bool IsInsideTree => _inTree;

    /// <summary>True once <see cref="NodeScript.Ready"/> has run for this node (it runs once per node).</summary>
    public bool IsReady => _ready;

    /// <summary>The scene graph this node is in, or null while it is detached.</summary>
    public Scene? Scene => _inTree ? _scene : null;

    /// <summary>Godot's <c>get_tree()</c>: pause, groups, deferred calls, scene changes. Null while detached.</summary>
    public SceneTree? Tree => _inTree ? _scene?.Tree : null;

    /// <summary>The scene root this node was saved with (Godot's <c>owner</c>). Set by the scene loader; nodes
    /// created by code at runtime have none, which is why a standard save (<see cref="PackedScene.Save"/>)
    /// leaves them out — a level file never fills up with runtime-spawned bullets. An editor that adds a node
    /// sets it (<see cref="SceneFiles.AddNode"/>).</summary>
    public SimObject? Owner
    {
        get; set;
    }

    /// <summary>Godot's <c>scene_file_path</c>: the <c>res://</c> scene this node is the root of — set on a loaded
    /// main scene's root and on every instance root. Null for ordinary nodes.</summary>
    public string? SceneFilePath
    {
        get; set;
    }

    /// <summary>Scene-file bookkeeping for scene roots and instance roots (connections, overrides, environment
    /// reference). Read by <see cref="SceneFiles"/> and the editor; null for ordinary nodes.</summary>
    public SceneFileInfo? SceneInfo
    {
        get; set;
    }

    /// <summary>Whether this node runs while the tree is paused — Godot's <c>process_mode</c>.</summary>
    public ProcessMode ProcessMode { get; set; } = ProcessMode.Inherit;

    /// <summary>Reachable as <c>%Name</c> from any node of the same scene (Godot's "unique name in owner").</summary>
    public bool UniqueNameInOwner
    {
        get; set;
    }

    /// <summary>True after <see cref="QueueFree"/> was called; the node leaves the tree at the end of the frame.</summary>
    public bool IsQueuedForDeletion
    {
        get; private set;
    }

    /// <summary>True once the node was freed (removed and unloaded by <see cref="QueueFree"/> / <see cref="Free"/>).</summary>
    public bool IsFreed
    {
        get; private set;
    }

    internal static bool CanRun(ProcessMode mode, bool paused) => mode switch
    {
        ProcessMode.Disabled => false,
        ProcessMode.Always => true,
        ProcessMode.WhenPaused => paused,
        _ => !paused,
    };

    /// <summary>This node's effective mode resolved through its parents (the root counts as Pausable).</summary>
    public ProcessMode EffectiveProcessMode
    {
        get
        {
            for (var n = this; n != null; n = n._parent)
                if (n.ProcessMode != ProcessMode.Inherit)
                    return n.ProcessMode;
            return ProcessMode.Pausable;
        }
    }

    internal ProcessMode InheritedProcessMode() => _parent?.EffectiveProcessMode ?? ProcessMode.Pausable;

    /// <summary>Would this node's scripts run right now (pause state and process modes)?</summary>
    public bool CanProcess => CanRun(EffectiveProcessMode, _inTree && _scene != null && _scene.Tree.Paused);

    // ── scripts ──────────────────────────────────────────────────────────────────────────────────

    /// <summary>The scripts on this node, in the order they were attached (usually exactly one).</summary>
    public IReadOnlyList<NodeScript> Scripts => (IReadOnlyList<NodeScript>?)_scripts ?? Array.Empty<NodeScript>();

    /// <summary>The node's (first) script, or null — Godot's <c>get_script()</c>.</summary>
    public NodeScript? Script => _scripts is { Count: > 0 } s ? s[0] : null;

    /// <summary>The first script of type <typeparamref name="T"/> (or a subclass) on this node.</summary>
    public T? GetScript<T>() where T : NodeScript
    {
        if (_scripts == null)
            return null;
        foreach (var s in _scripts)
        if (s is T t)
            return t;
        return null;
    }

    /// <summary>Attach a script; returns it for chaining. When the node is already in the tree the script gets
    /// <c>EnterTree</c> and (if the node is ready) <c>Ready</c> right away.</summary>
    public T AddScript<T>(T script) where T : NodeScript
    {
        AddBehavior(script);
        return script;
    }

    /// <summary>Attach a new <typeparamref name="T"/> (parameterless constructor).</summary>
    public T AddScript<T>() where T : NodeScript, new() => AddScript(new T());

    /// <summary>Detach a script (it gets <c>ExitTree</c> first when the node is in the tree).</summary>
    public bool RemoveScript(NodeScript script) => RemoveBehavior(script);

    internal void OnScriptAttached(NodeScript script)
    {
        (_scripts ??= new List<NodeScript>()).Add(script);
        for (var n = this; n != null; n = n._parent)
            n._subtreeScripts++;
        script.AttachTo(this);
        if (_inTree)
        {
            script.InvokeEnterTree();
            if (_ready)
                script.InvokeReady();
        }
    }

    internal void OnScriptDetaching(NodeScript script)
    {
        if (_scripts == null || !_scripts.Remove(script))
            return;
        if (_inTree)
            script.InvokeExitTree();
        for (var n = this; n != null; n = n._parent)
            n._subtreeScripts--;
    }

    /// <summary>Number of scripts in this subtree (self included). Zero means nothing below needs a callback.</summary>
    public int SubtreeScriptCount => _subtreeScripts;

    // ── attach / detach notifications ─────────────────────────────────────────────────────────────

    private void OnChildAttached(SimObject child)
    {
        if (child._subtreeScripts != 0)
            for (var n = this; n != null; n = n._parent)
                n._subtreeScripts += child._subtreeScripts;
        // Godot has no separate "load": a node added under a live one is live. Standard projects get that;
        // code-first games keep calling Load() themselves (it is idempotent either way).
        if ((SceneTree.StandardMode || (_scene?.Tree.AutoLoad ?? false)) && IsLoaded && !child.IsLoaded)
            child.Load();   // [wyrdmark-integ-kernel] AutoLoad
        if (!_inTree)
            return;
        var scene = _scene!;
        // Matrices first, so EnterTree/Ready read correct world positions instead of identity. Only scripted
        // subtrees need it — a code-first game's runtime adds keep their old cost.
        if (child._subtreeScripts != 0)
            child.RebakeMatrices();
        child.EnterTreeRecursive(scene);
        scene.Tree.AfterSubtreeEntered(child);    // scene-file connections that needed the whole tree
        child.ReadyRecursive();
        _childEntered?.Emit(child);
        EngineHooks.SubtreeEntered?.Invoke(child);   // [editor-save] saved edits apply once the game has built it
    }

    private void OnChildDetaching(SimObject child)
    {
        if (child._inTree)
        {
            _childExiting?.Emit(child);
            child.ExitTreeRecursive();
        }
        if (child._subtreeScripts != 0)
            for (var n = this; n != null; n = n._parent)
                n._subtreeScripts -= child._subtreeScripts;
    }

    private void EnterTreeRecursive(Scene scene)
    {
        _inTree = true;
        _scene = scene;
        if (_groups != null)
            scene.Tree.IndexGroups(this, _groups);
        if (_scripts != null)
            for (int i = 0; i < _scripts.Count; i++)
                _scripts[i].InvokeEnterTree();
        _treeEntered?.Emit();
        if (_children.Count == 0)
            return;
        if (_subtreeScripts == 0)
        {
            // No script below can mutate the tree mid-walk: no snapshot, no allocation (code-first trees).
            for (int i = 0; i < _children.Count; i++)
            if (!_children[i]._inTree)
                _children[i].EnterTreeRecursive(scene);
            return;
        }
        // Snapshot: a script's EnterTree may add children (they enter through AddChild already).
        var kids = _children.ToArray();
        foreach (var ch in kids)
        if (ReferenceEquals(ch._parent, this) && !ch._inTree)
            ch.EnterTreeRecursive(scene);
    }

    private void ReadyRecursive()
    {
        if (_children.Count > 0)
        {
            if (_subtreeScripts == 0)
                for (int i = 0; i < _children.Count; i++)
                {
                    if (_children[i]._inTree)
                        _children[i].ReadyRecursive();
                }
            else
                foreach (var ch in _children.ToArray())
                if (ReferenceEquals(ch._parent, this) && ch._inTree)
                    ch.ReadyRecursive();
        }
        if (_ready || !_inTree)
            return;
        _ready = true;
        if (_scripts != null)
            for (int i = 0; i < _scripts.Count; i++)
                _scripts[i].InvokeReady();
        _readySignal?.Emit();
    }

    private void ExitTreeRecursive()
    {
        for (int i = _children.Count - 1; i >= 0; i--)
            if (i < _children.Count && _children[i]._inTree)
                _children[i].ExitTreeRecursive();
        if (_scripts != null)
            for (int i = _scripts.Count - 1; i >= 0; i--)
                _scripts[i].InvokeExitTree();
        _treeExiting?.Emit();
        if (_groups != null)
            _scene?.Tree.UnindexGroups(this, _groups);
        _inTree = false;
        _treeExited?.Emit();
    }

    // ── pruned walks for the tree's fixed step, input and hud (only subtrees with scripts) ────────

    /// <summary>Enter + ready scripts that were held back (scripts switched off, see <see cref="SceneTree.ScriptsActive"/>).</summary>
    internal void StartPendingScripts()
    {
        if (_subtreeScripts == 0 || !_inTree)
            return;
        if (_scripts != null)
        foreach (var s in _scripts.ToArray())
            s.InvokeEnterTree();
        foreach (var c in _children.ToArray())
            c.StartPendingScripts();
        if (_scripts != null)
        foreach (var s in _scripts.ToArray())
            s.InvokeReady();
    }

    internal void PhysicsWalk(float dt, bool paused, ProcessMode inherited)
    {
        if (_subtreeScripts == 0)
            return;
        if (!Visible && !UpdateWhenHidden)
            return;
        var mode = ProcessMode == ProcessMode.Inherit ? inherited : ProcessMode;
        if (_scripts != null && CanRun(mode, paused))
            for (int i = 0; i < _scripts.Count; i++)
            {
                var s = _scripts[i];
                if (s.IsScriptReady && s.PhysicsProcessEnabled && _inTree && s.Active)
                    s.PhysicsProcess(dt);
            }
        for (int i = 0; i < _children.Count; i++)
            _children[i].PhysicsWalk(dt, paused, mode);
    }

    /// <summary>Reverse tree order (last child's subtree first, the node itself last) — Godot's input order.</summary>
    internal void InputWalk(InputEvent e, bool paused, bool unhandled, ProcessMode inherited)
    {
        if (_subtreeScripts == 0 || e.Handled)
            return;
        var mode = ProcessMode == ProcessMode.Inherit ? inherited : ProcessMode;
        for (int i = _children.Count - 1; i >= 0 && !e.Handled; i--)
            if (i < _children.Count)
                _children[i].InputWalk(e, paused, unhandled, mode);
        if (_scripts == null || e.Handled || !CanRun(mode, paused) || !_inTree)
            return;
        for (int i = _scripts.Count - 1; i >= 0 && !e.Handled; i--)
        {
            var s = _scripts[i];
            if (!s.IsScriptReady || !s.InputEnabled || !s.Active)
                continue;
            if (unhandled)
                s.OnUnhandledInput(e);
            else
                s.OnInput(e);
        }
    }

    internal void HudWalk(bool paused)
    {
        if (_subtreeScripts == 0 || !Visible)
            return;
        if (_scripts != null)
            for (int i = 0; i < _scripts.Count; i++)
                if (_scripts[i].IsScriptReady && _scripts[i].Active)
                    _scripts[i].OnHud();
        for (int i = 0; i < _children.Count; i++)
            _children[i].HudWalk(paused);
    }

    // ── built-in signals (allocated on first use) ────────────────────────────────────────────────
    private Signal? _treeEntered, _treeExiting, _treeExited, _readySignal;
    private Signal<SimObject>? _childEntered, _childExiting;

    /// <summary>Emitted after this node entered the tree (Godot <c>tree_entered</c>).</summary>
    public Signal TreeEntered => _treeEntered ??= new Signal("TreeEntered", this);
    /// <summary>Emitted when this node is about to leave the tree, after its children left (<c>tree_exiting</c>).</summary>
    public Signal TreeExiting => _treeExiting ??= new Signal("TreeExiting", this);
    /// <summary>Emitted once this node is out of the tree (<c>tree_exited</c>).</summary>
    public Signal TreeExited => _treeExited ??= new Signal("TreeExited", this);
    /// <summary>Emitted after the node's (and its children's) Ready ran (<c>ready</c>).</summary>
    public Signal ReadySignal => _readySignal ??= new Signal("Ready", this);
    /// <summary>Emitted with the child after a child entered the tree under this node (<c>child_entered_tree</c>).</summary>
    public Signal<SimObject> ChildEnteredTree => _childEntered ??= new Signal<SimObject>("ChildEnteredTree", this);
    /// <summary>Emitted with the child before a child leaves the tree from under this node (<c>child_exiting_tree</c>).</summary>
    public Signal<SimObject> ChildExitingTree => _childExiting ??= new Signal<SimObject>("ChildExitingTree", this);

    internal IEnumerable<(string Name, SignalBase Signal)> AllocatedBuiltinSignals()
    {
        if (_treeEntered != null)
            yield return ("TreeEntered", _treeEntered);
        if (_treeExiting != null)
            yield return ("TreeExiting", _treeExiting);
        if (_treeExited != null)
            yield return ("TreeExited", _treeExited);
        if (_readySignal != null)
            yield return ("ReadySignal", _readySignal);
        if (_childEntered != null)
            yield return ("ChildEnteredTree", _childEntered);
        if (_childExiting != null)
            yield return ("ChildExitingTree", _childExiting);
    }

    // ── deletion ──────────────────────────────────────────────────────────────────────────────────

    /// <summary>Delete this node at the end of the frame (Godot <c>queue_free</c>): it leaves the tree
    /// (scripts get <c>ExitTree</c>), its components are unloaded (colliders leave the physics world) and it is
    /// marked <see cref="IsFreed"/>. Safe to call several times and from inside callbacks.</summary>
    public void QueueFree()
    {
        if (IsQueuedForDeletion || IsFreed || _treeRoot)
            return;
        IsQueuedForDeletion = true;
        if (_inTree && _scene != null)
            _scene.Tree.EnqueueFree(this);
        else
            Free();
    }

    /// <summary>Delete now: detach, unload, mark freed. Prefer <see cref="QueueFree"/> inside callbacks.</summary>
    public void Free()
    {
        if (IsFreed || _treeRoot)
            return;
        _parent?.RemoveChild(this);
        Unload();
        MarkFreed();
    }

    private void MarkFreed()
    {
        IsFreed = true;
        IsQueuedForDeletion = true;
        foreach (var ch in _children)
            ch.MarkFreed();
    }

    /// <summary>Move this node under <paramref name="newParent"/>, keeping its world transform when
    /// <paramref name="keepGlobalTransform"/> (Godot <c>reparent</c>). Scripts see ExitTree + EnterTree, not Ready.</summary>
    public void Reparent(SimObject newParent, bool keepGlobalTransform = true)
    {
        var world = WorldMatrix;
        newParent.AddChild(this);
        if (!keepGlobalTransform)
            return;
        System.Numerics.Matrix4x4.Invert(newParent.WorldMatrix, out var inv);
        var local = world * inv;
        if (System.Numerics.Matrix4x4.Decompose(local, out var s, out var q, out var t))
        {
            Transform.Position = t;
            Transform.Scale = s;
            Transform.Orientation = q;
            Transform.UseOrientation = true;
        }
    }

    // ── children by index ─────────────────────────────────────────────────────────────────────────

    public int ChildCount => _children.Count;
    public SimObject GetChild(int index) => _children[index < 0 ? _children.Count + index : index];
    /// <summary>This node's position among its parent's children (-1 when detached).</summary>
    public int GetIndex() => _parent?._children.IndexOf(this) ?? -1;

    /// <summary>Move a child to another position among its siblings (draw/process order).</summary>
    public void MoveChild(SimObject child, int toIndex)
    {
        int i = _children.IndexOf(child);
        if (i < 0)
            return;
        _children.RemoveAt(i);
        toIndex = Math.Clamp(toIndex < 0 ? _children.Count + 1 + toIndex : toIndex, 0, _children.Count);
        _children.Insert(toIndex, child);
    }

    /// <summary>Insert a child at a given index (otherwise exactly <see cref="AddChild"/>).</summary>
    public void AddChildAt(SimObject child, int index)
    {
        AddChild(child);
        MoveChild(child, index);
    }

    // ── names and paths ──────────────────────────────────────────────────────────────────────────

    /// <summary>A name not used by another child of this node: <paramref name="wanted"/>, or <c>Wanted2</c>,
    /// <c>Wanted3</c>… (Godot's readable unique names). Used by <see cref="AddChild"/> in
    /// <see cref="SceneTree.StandardMode"/>.</summary>
    public string UniqueChildName(string wanted, SimObject? except = null)
    {
        bool Taken(string n)
        {
            foreach (var c in _children)
            if (!ReferenceEquals(c, except) && c.Name == n)
                return true;
            return false;
        }
        if (!Taken(wanted))
            return wanted;
        // "Enemy3" → base "Enemy", next free number
        int end = wanted.Length;
        while (end > 0 && char.IsDigit(wanted[end - 1]))
            end--;
        var stem = wanted[..end];
        int k = end < wanted.Length && int.TryParse(wanted[end..], out var cur) ? cur + 1 : 2;
        while (Taken(stem + k))
            k++;
        return stem + k;
    }

    /// <summary>This node's path segment under its parent: the name, or <c>name[i]</c> when siblings share it
    /// (a code-first tree may have several "point_light"s) — i counts same-named siblings in order.</summary>
    public string PathSegment
    {
        get
        {
            if (_parent == null)
                return Name;
            int index = 0, count = 0;
            foreach (var c in _parent._children)
            {
                if (c.Name != Name)
                    continue;
                if (ReferenceEquals(c, this))
                    index = count;
                count++;
            }
            return count > 1 ? $"{Name}[{index}]" : Name;
        }
    }

    /// <summary>Absolute, stable path of this node: <c>/root/Main/Player</c> (Godot's <c>get_path()</c>).
    /// <c>root</c> is the tree root; overlay nodes are under <c>/overlay</c>. A detached node's path starts at
    /// its own detached root. This is the address the editor and the HTTP API use.</summary>
    public string GetPath()
    {
        var parts = new List<string>();
        var n = this;
        for (; n != null && !n._treeRoot; n = n._parent)
            parts.Add(n.PathSegment);
        parts.Reverse();
        var head = n == null ? "" : (n.Id == -1 ? "/overlay" : "/root");
        return parts.Count == 0 ? (head == "" ? "/" : head) : head + "/" + string.Join('/', parts);
    }

    /// <summary>Relative path from this node to <paramref name="target"/> (<c>../Enemy/Body</c>), or null when
    /// they share no ancestor — Godot's <c>get_path_to</c>. <c>"."</c> is the node itself.</summary>
    public string? GetPathTo(SimObject target)
    {
        if (ReferenceEquals(target, this))
            return ".";
        var mine = new List<SimObject>();
        for (var n = this; n != null; n = n._parent)
            mine.Add(n);
        var theirs = new List<SimObject>();
        SimObject? common = null;
        for (var n = target; n != null; n = n._parent)
        {
            if (mine.Contains(n))
            {
                common = n;
                break;
            }
            theirs.Add(n);
        }
        if (common == null)
            return null;
        var sb = new StringBuilder();
        foreach (var n in mine)
        {
            if (ReferenceEquals(n, common))
                break;
            if (sb.Length > 0)
                sb.Append('/');
            sb.Append("..");
        }
        for (int i = theirs.Count - 1; i >= 0; i--)
        {
            if (sb.Length > 0)
                sb.Append('/');
            sb.Append(theirs[i].PathSegment);
        }
        return sb.Length == 0 ? "." : sb.ToString();
    }

    /// <summary>Resolve a node path (Godot <c>get_node_or_null</c>). Relative: <c>"Body/Gun"</c>, <c>"../Hud"</c>,
    /// <c>"."</c>. Absolute: <c>"/root/Main/Player"</c>. Unique: <c>"%Score"</c> or <c>"%Score/Label"</c> (a node
    /// with <see cref="UniqueNameInOwner"/> in this node's scene). Segments may carry <c>[i]</c> for
    /// duplicate names. Null when nothing matches.</summary>
    public SimObject? GetNodeOrNull(string path) => NodePaths.Resolve(this, path);

    /// <summary>Resolve a node path; throws with the available children listed when it doesn't resolve.</summary>
    public SimObject GetNode(string path)
        => NodePaths.Resolve(this, path) ?? throw new InvalidOperationException(NodePaths.Explain(this, path));

    /// <summary>Resolve a node path to something on that node: the node itself (<c>T</c> = SimObject), a
    /// script of type <typeparamref name="T"/>, a component or a behavior. Throws when the node or the
    /// <typeparamref name="T"/> on it is missing — use <see cref="GetNodeOrNull{T}"/> to probe.</summary>
    public T GetNode<T>(string path) where T : class
    {
        var node = GetNode(path);
        return node.As<T>() ?? throw new InvalidOperationException(
            $"GetNode<{typeof(T).Name}>(\"{path}\"): node {node.GetPath()} has no {typeof(T).Name} " +
            $"(scripts: {string.Join(", ", node.Scripts.Select(s => s.GetType().Name).DefaultIfEmpty("none"))}).");
    }

    /// <summary><see cref="GetNode{T}"/> that returns null instead of throwing.</summary>
    public T? GetNodeOrNull<T>(string path) where T : class => GetNodeOrNull(path)?.As<T>();

    /// <summary>This node viewed as <typeparamref name="T"/>: itself, a script, a component or a behavior.</summary>
    public T? As<T>() where T : class
    {
        if (this is T self)
            return self;
        if (_scripts != null)
        foreach (var s in _scripts)
        if (s is T t)
            return t;
        foreach (var c in _components)
        if (c is T t)
            return t;
        foreach (var b in _behaviors)
        if (b is T t)
            return t;
        return null;
    }

    /// <summary>First descendant whose name matches <paramref name="pattern"/> (<c>*</c> and <c>?</c>
    /// wildcards), breadth-first; Godot's <c>find_child</c>. <paramref name="owned"/> restricts it to nodes of
    /// this node's scene (not inside nested instances or runtime-spawned).</summary>
    public SimObject? FindChild(string pattern, bool recursive = true, bool owned = false)
    {
        foreach (var n in FindChildren(pattern, recursive, owned))
            return n;
        return null;
    }

    /// <summary>Every descendant whose name matches <paramref name="pattern"/>, breadth-first.</summary>
    public IEnumerable<SimObject> FindChildren(string pattern, bool recursive = true, bool owned = false)
    {
        var q = new Queue<SimObject>(_children);
        var sceneRoot = owned ? (SceneFilePath != null ? this : Owner ?? this) : null;
        while (q.Count > 0)
        {
            var n = q.Dequeue();
            if ((sceneRoot == null || ReferenceEquals(n.Owner, sceneRoot)) && NodePaths.Wildcard(n.Name, pattern))
                yield return n;
            if (recursive)
            foreach (var c in n._children)
                q.Enqueue(c);
        }
    }

    /// <summary>Depth-first walk of this subtree (self first).</summary>
    public IEnumerable<SimObject> Descendants(bool includeSelf = true)
    {
        var stack = new Stack<SimObject>();
        if (includeSelf)
            stack.Push(this);
        else
        for (int i = _children.Count - 1; i >= 0; i--)
            stack.Push(_children[i]);
        while (stack.Count > 0)
        {
            var n = stack.Pop();
            yield return n;
            for (int i = n._children.Count - 1; i >= 0; i--)
                stack.Push(n._children[i]);
        }
    }

    // ── groups ───────────────────────────────────────────────────────────────────────────────────

    /// <summary>The groups this node is in.</summary>
    public IReadOnlyCollection<string> Groups => (IReadOnlyCollection<string>?)_groups ?? Array.Empty<string>();

    /// <summary>Groups that a scene save writes (those from the scene file, or added with persistent: true).</summary>
    public IReadOnlyCollection<string> PersistentGroups => (IReadOnlyCollection<string>?)_persistentGroups ?? Array.Empty<string>();

    /// <summary>Add this node to a group (Godot <c>add_to_group</c>). <paramref name="persistent"/> groups are
    /// written when the scene is saved; groups added at runtime by scripts usually aren't.</summary>
    public void AddToGroup(string group, bool persistent = false)
    {
        if ((_groups ??= new HashSet<string>(StringComparer.Ordinal)).Add(group) && _inTree)
            _scene!.Tree.IndexGroup(this, group);
        if (persistent)
            (_persistentGroups ??= new HashSet<string>(StringComparer.Ordinal)).Add(group);
    }

    public void RemoveFromGroup(string group)
    {
        if (_groups == null || !_groups.Remove(group))
            return;
        _persistentGroups?.Remove(group);
        if (_inTree)
            _scene!.Tree.UnindexGroup(this, group);
    }

    public bool IsInGroup(string group) => _groups != null && _groups.Contains(group);

    // ── metadata ─────────────────────────────────────────────────────────────────────────────────

    /// <summary>Attach any value to this node under a key (Godot <c>set_meta</c>). The convention
    /// <c>SetMeta("entity", obj)</c> links a game's plain C# object (a sim character, a building) to its visual
    /// node; the editor's inspector follows that link (see <see cref="Inspectables"/>). Not saved.</summary>
    public void SetMeta(string key, object? value) => (_meta ??= new Dictionary<string, object?>(StringComparer.Ordinal))[key] = value;
    public object? GetMeta(string key) => _meta != null && _meta.TryGetValue(key, out var v) ? v : null;
    public T? GetMeta<T>(string key) => _meta != null && _meta.TryGetValue(key, out var v) && v is T t ? t : default;
    public bool HasMeta(string key) => _meta != null && _meta.ContainsKey(key);
    public bool RemoveMeta(string key) => _meta != null && _meta.Remove(key);
    public IReadOnlyCollection<string> MetaKeys => (IReadOnlyCollection<string>?)_meta?.Keys ?? Array.Empty<string>();

    public override string ToString() => $"{Name} ({GetPath()})";
}
