using System.Numerics;

namespace BdvEngine;

/// <summary>
/// A script on a node — Godot's attached script (<c>extends Node3D</c>), the standard way to give a node
/// behaviour (AGENTS.md "Making a game"). Subclass it, mark tunable fields <see cref="ExportAttribute"/>,
/// declare <see cref="Signal{T}"/>s, override the lifecycle callbacks you need:
/// <code>
/// public sealed class Player : NodeScript
/// {
///     [Export(Min = 1, Max = 20)] public float Speed = 6f;
///     public readonly Signal&lt;int&gt; HealthChanged = new();
///
///     public override void Ready()            { AddToGroup("player"); }
///     public override void Process(float dt)
///     {
///         var v = Input.GetVector("move_left", "move_right", "move_up", "move_down");
///         Position += new Vector3(v.X, 0, v.Y) * Speed * dt;
///     }
/// }
/// </code>
/// Attach it in a scene file (<c>"script": { "type": "Player", "speed": 8 }</c>) or from code
/// (<c>node.AddScript(new Player())</c>).
///
/// <para><b>Lifecycle and order</b> (Godot's):</para>
/// <list type="bullet">
/// <item><see cref="EnterTree"/> — the node entered the tree; parents before children.</item>
/// <item><see cref="Ready"/> — once per node, after all its children are ready (children first).</item>
/// <item><see cref="OnInput"/> / <see cref="OnUnhandledInput"/> — each input event, deepest/last node first;
/// <see cref="SetInputAsHandled"/> stops it. Unhandled skips events the UI or an earlier script took.</item>
/// <item><see cref="PhysicsProcess"/> — fixed step (<see cref="SceneTree.PhysicsTicksPerSecond"/>, 60 by
/// default), zero or more times per frame, before <see cref="Process"/>; tree order.</item>
/// <item><see cref="Process"/> — every frame, tree order (parents before children, siblings in order).</item>
/// <item><see cref="OnHud"/> — screen-space drawing after the 3D frame (tree order).</item>
/// <item><see cref="ExitTree"/> — leaving the tree (removal or <see cref="QueueFree"/>); children first.</item>
/// </list>
/// <para>While the tree is paused only nodes whose <see cref="ProcessMode"/> allows it run
/// (<see cref="BdvEngine.ProcessMode"/>). A script needs a public parameterless constructor (the scene loader
/// creates it by type name).</para>
/// </summary>
/// <summary>Marks a script that also runs while the tree's scripts are switched off (the editor's edit mode,
/// <see cref="SceneTree.ScriptsActive"/>) — Godot's <c>@tool</c>. For scripts that build or preview content in the
/// editor (a procedural fence that should show while you place it).</summary>
[AttributeUsage(AttributeTargets.Class, Inherited = true)]
public sealed class ToolAttribute : Attribute
{
}

public abstract class NodeScript : IBehavior
{
    private SimObject? _node;
    private bool _readyCalled, _entered;

    /// <summary>The node this script is attached to (Godot's <c>self</c> as a node).</summary>
    public SimObject Node => _node ?? throw new InvalidOperationException($"{GetType().Name}: not attached to a node yet.");

    /// <summary>True once attached to a node.</summary>
    public bool IsAttached => _node != null;

    /// <summary>Set false to stop <see cref="Process"/> (Godot <c>set_process(false)</c>).</summary>
    public bool ProcessEnabled { get; set; } = true;
    /// <summary>Set false to stop <see cref="PhysicsProcess"/>.</summary>
    public bool PhysicsProcessEnabled { get; set; } = true;
    /// <summary>Set false to stop <see cref="OnInput"/> / <see cref="OnUnhandledInput"/>.</summary>
    public bool InputEnabled { get; set; } = true;

    // ── lifecycle (override what you need; all are no-ops) ──────────────────────────────────────

    /// <summary>The node entered the scene tree (parents before children). Children may not be ready yet.</summary>
    public virtual void EnterTree()
    {
    }
    /// <summary>Once, after the node and all its children entered the tree and are ready. Resolve node paths here.</summary>
    public virtual void Ready()
    {
    }
    /// <summary>Every frame, in tree order. <paramref name="dt"/> is in seconds.</summary>
    public virtual void Process(float dt)
    {
    }
    /// <summary>Every fixed physics tick (1 / <see cref="SceneTree.PhysicsTicksPerSecond"/> s), before Process.</summary>
    public virtual void PhysicsProcess(float dt)
    {
    }
    /// <summary>Every input event (keys, mouse, pad, actions), deepest node first. Godot's <c>_input</c>.</summary>
    public virtual void OnInput(InputEvent e)
    {
    }
    /// <summary>Input events nobody handled — not the UI, not an <see cref="OnInput"/>. Godot's <c>_unhandled_input</c>;
    /// the right place for gameplay keys.</summary>
    public virtual void OnUnhandledInput(InputEvent e)
    {
    }
    /// <summary>Screen-space drawing after the 3D frame (game UI: <c>BdvEngine.Gui.Root.Render</c>, <c>Draw.*</c>).</summary>
    public virtual void OnHud()
    {
    }
    /// <summary>The node is leaving the tree (children first). Disconnect from things outside the node here.</summary>
    public virtual void ExitTree()
    {
    }

    // ── node shortcuts (what a Godot script reaches through self) ────────────────────────────────

    public string Name
    {
        get => Node.Name; set => Node.Name = value;
    }
    string IBehavior.Name => GetType().Name;

    /// <summary>The node's local transform.</summary>
    public Transform Transform => Node.Transform;
    /// <summary>Local position (relative to the parent) — Godot's <c>position</c>.</summary>
    public Vector3 Position
    {
        get => Node.Transform.Position; set => Node.Transform.Position = value;
    }
    /// <summary>Local Euler rotation in radians — Godot's <c>rotation</c>.</summary>
    public Vector3 Rotation
    {
        get => Node.Transform.Rotation; set => Node.Transform.Rotation = value;
    }
    /// <summary>Local scale — Godot's <c>scale</c>.</summary>
    public Vector3 Scale
    {
        get => Node.Transform.Scale; set => Node.Transform.Scale = value;
    }
    /// <summary>World-space position — Godot's <c>global_position</c>. Setting it converts through the parent.</summary>
    public Vector3 GlobalPosition
    {
        get => Node.WorldMatrix.Translation;
        set
        {
            var p = Node.Parent;
            if (p == null || !Matrix4x4.Invert(p.WorldMatrix, out var inv))
            {
                Position = value;
                return;
            }
            Position = Vector3.Transform(value, inv);
        }
    }
    /// <summary>The node's local +Z axis in world space (unit).</summary>
    public Vector3 Forward => Vector3.Normalize(Vector3.TransformNormal(Vector3.UnitZ, Node.WorldMatrix));
    /// <summary>Hide/show the node and its subtree.</summary>
    public bool Visible
    {
        get => Node.Visible; set => Node.Visible = value;
    }

    /// <summary>Godot's <c>get_tree()</c> (null while detached).</summary>
    public SceneTree Tree => Node.Tree ?? throw new InvalidOperationException($"{GetType().Name} on '{Node.Name}': not in the scene tree.");
    /// <summary>The world (camera, environment) this node lives in.</summary>
    public World World => Node.Scene?.World ?? throw new InvalidOperationException($"{GetType().Name} on '{Node.Name}': not in a world.");
    /// <summary>The world's camera.</summary>
    public Camera Camera => World.Camera;

    public SimObject? Parent => Node.Parent;
    public SimObject GetNode(string path) => Node.GetNode(path);
    public T GetNode<T>(string path) where T : class => Node.GetNode<T>(path);
    public SimObject? GetNodeOrNull(string path) => Node.GetNodeOrNull(path);
    public T? GetNodeOrNull<T>(string path) where T : class => Node.GetNodeOrNull<T>(path);
    public SimObject? FindChild(string pattern, bool recursive = true) => Node.FindChild(pattern, recursive);
    /// <summary>Another script on the same node.</summary>
    public T? GetScript<T>() where T : NodeScript => Node.GetScript<T>();
    /// <summary>A component on this node (mesh, collider, light…).</summary>
    public T? GetComponent<T>() where T : class, IComponent => Node.GetComponent<T>();

    public void AddChild(SimObject child) => Node.AddChild(child);
    public void AddChild(NodeScript childScript) => Node.AddChild(childScript.Node);
    public void QueueFree() => Node.QueueFree();
    public void AddToGroup(string group, bool persistent = false) => Node.AddToGroup(group, persistent);
    public void RemoveFromGroup(string group) => Node.RemoveFromGroup(group);
    public bool IsInGroup(string group) => Node.IsInGroup(group);

    /// <summary>Run <paramref name="action"/> at the end of this frame (Godot <c>call_deferred</c>).</summary>
    public void CallDeferred(Action action)
    {
        if (Node.Tree is { } t)
            t.CallDeferred(action);
        else
            SceneTree.CallDeferredGlobal(action);
    }

    /// <summary>Stop the current input event from reaching later <see cref="OnInput"/>/<see cref="OnUnhandledInput"/>
    /// handlers (Godot <c>get_viewport().set_input_as_handled()</c>).</summary>
    public void SetInputAsHandled() => SceneTree.CurrentInputEvent?.MarkHandled();

    /// <summary>Create an instance of a packed scene, detached (Godot <c>scene.instantiate()</c>). Add it with
    /// <see cref="AddChild(SimObject)"/>.</summary>
    public static SimObject Instantiate(string scenePath) => (EngineHooks.InstantiateScene ?? throw new InvalidOperationException("scene files are loaded by BdvEngine (the renderer half)"))(scenePath);

    // ── plumbing ─────────────────────────────────────────────────────────────────────────────────

    internal void AttachTo(SimObject node) => _node = node;

    /// <summary>Node-reference exports read from a file but not resolved yet (absolute paths wait for the tree).</summary>
    internal Dictionary<string, string>? PendingNodeRefs;

    void IBehavior.SetOwner(SimObject owner) => _node = owner;

    void IBehavior.Update(double deltaTime)
    {
        // The node's process mode was already checked by the walk; Ready must have run (a script added to a
        // node that is not in the tree yet does nothing until it enters).
        if (_readyCalled && ProcessEnabled && _node != null && _node.IsInsideTree && Active)
            Process(MathF.Min((float)deltaTime, _node.Tree?.MaxProcessDelta ?? 0.1f));
    }

    private static readonly Dictionary<Type, bool> s_tool = new();

    /// <summary>Does this script run while the tree's scripts are off (<see cref="SceneTree.ScriptsActive"/> = false,
    /// the editor's edit mode)? True for <see cref="ToolAttribute"/> scripts.</summary>
    public bool IsTool
    {
        get
        {
            var t = GetType();
            lock (s_tool)
            {
                if (!s_tool.TryGetValue(t, out var v))
                    s_tool[t] = v = t.IsDefined(typeof(ToolAttribute), inherit: true);
                return v;
            }
        }
    }

    /// <summary>Callbacks run now: the tree's scripts are on, or this is a [Tool] script.</summary>
    internal bool Active => _node?.Tree is not { ScriptsActive: false } || IsTool;

    void IBehavior.Apply(object? userData)
    {
    }

    internal bool IsScriptReady => _readyCalled;

    internal void InvokeEnterTree()
    {
        if (_entered || !Active)
            return;
        _entered = true;
        EnterTree();
    }

    internal void InvokeReady()
    {
        if (_readyCalled || !_entered || !Active)
            return;
        _readyCalled = true;
        Ready();
    }

    internal void InvokeExitTree()
    {
        if (!_entered)
            return;
        _entered = false;
        ExitTree();
    }

    public override string ToString() => _node == null ? GetType().Name : $"{GetType().Name} on {_node.GetPath()}";
}
