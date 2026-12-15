using System.Numerics;

namespace BdvEngine;

/// <summary>What kind of asset a <see cref="SimObject.Source"/> path points at.</summary>
public enum AssetKind
{
    /// <summary>Composed in the scene file itself; serialises in full.</summary>
    None,
    /// <summary>Imported from a <c>.glb</c>; children are re-imported on load.</summary>
    Model,
    /// <summary>Instanced from a <c>.prefab.json</c>; children come from that file.</summary>
    Prefab,
}

public sealed partial class SimObject
{
    private readonly List<SimObject> _children = new();
    private readonly List<IComponent> _components = new();
    private readonly List<IBehavior> _behaviors = new();
    private SimObject? _parent;
    private Scene? _scene;

    private Matrix4x4 _localMatrix = Matrix4x4.Identity;
    private Matrix4x4 _worldMatrix = Matrix4x4.Identity;

    public int Id
    {
        get;
    }
    public string Name
    {
        get; set;
    }

    /// <summary>Asset this object's subtree was imported from — a <c>.glb</c> model
    /// (<see cref="World.Load"/>) or a <c>.prefab.json</c> (<see cref="World.Instantiate"/>).
    /// <see cref="SceneSerializer"/> writes it as the node's <c>"model"</c> / <c>"prefab"</c> and
    /// re-imports on load instead of inlining the generated children — so a scene file references
    /// its assets rather than duplicating them, and editing the asset changes every instance.</summary>
    public string? Source
    {
        get; set;
    }

    /// <summary>Which kind of asset <see cref="Source"/> names, so the loader knows how to rebuild
    /// it. <see cref="AssetKind.None"/> for an ordinary node composed in the scene file itself.</summary>
    public AssetKind SourceKind
    {
        get; set;
    }

    /// <summary>Sever the link to <see cref="Source"/>, turning an instance into plain nodes that
    /// serialise in full — Unity's "unpack prefab". The escape hatch for when an instance needs
    /// edits the asset shouldn't have.</summary>
    public void Unpack()
    {
        Source = null;
        SourceKind = AssetKind.None;
    }

    /// <summary>When false this object AND its children are skipped by the renderer — the cheap way
    /// to toggle a whole subtree (a closed door, an LOD group's unused variant, a debug overlay)
    /// without detaching it from the scene and losing its place.
    ///
    /// <para>Updates still run: hiding something does not pause it (set <see cref="UpdateWhenHidden"/> = false
    /// for that). The render-time matrix rebake skips a hidden subtree; its <see cref="WorldMatrix"/> /
    /// <see cref="LocalMatrix"/> are recomputed on demand when read, so they stay correct.</para></summary>
    public bool Visible { get; set; } = true;

    // ── [pipeline] render layers (Graphics/Pipeline, docs/native/pipeline.md) ──
    /// <summary>Render layers this object's own components draw on: bit i = layer i (default layer 0). A camera pass draws an
    /// object's meshes, particles and billboards when <c>Layers &amp; pass mask != 0</c> (<see cref="Camera.LayerMask"/>, a
    /// <see cref="CameraPass"/>'s <c>Layers</c>). Not inherited: children keep their own. Lights light every layer.</summary>
    public uint Layers = 1;
    /// <summary>[pipeline] Union of <see cref="Layers"/> over this subtree, recorded by the frame's first (world) scene walk
    /// with <see cref="_layerStamp"/>; later passes of the same frame skip subtrees with none of their layers.</summary>
    internal uint _subtreeLayers;
    internal int _layerStamp;
    /// <summary>Put this object and its whole subtree on <paramref name="layers"/> (bit mask). Fluent.</summary>
    public SimObject SetLayersRecursive(uint layers)
    {
        Layers = layers;
        foreach (var c in Children)
            c.SetLayersRecursive(layers);
        return this;
    }

    /// <summary>
    /// False = while this object is hidden (<see cref="Visible"/> = false) <see cref="Scene.Update"/> skips its whole
    /// subtree: no component or behavior updates (animators, particles, scripts pause), no matrix work — one test per
    /// frame instead of a walk, the same cost as detaching it. Matrices read inside the subtree are still computed on
    /// demand. Default true: hiding is not pausing.
    /// </summary>
    public bool UpdateWhenHidden { get; set; } = true;

    // Lazy matrices of skipped (hidden) subtrees. A skipped subtree root is "frozen": its matrices and its
    // descendants' may be stale until the next walk visits it again; reads under a frozen node recompute the
    // path from the topmost frozen ancestor. s_frozen counts frozen nodes, so with none the getters are a field read.
    private bool _frozen;
    private static int s_frozen;
    // Every walk (Update / RebakeMatrices, on any node) bumps the epoch; a node checked or recomputed lazily
    // remembers the epoch, so repeated reads between two walks cost one field compare.
    private static long s_epoch;
    private long _lazyEpoch = -1;
    private void Freeze()
    {
        if (!_frozen)
        {
            _frozen = true;
            s_frozen++;
        }
    }
    private void Thaw()
    {
        if (_frozen)
        {
            _frozen = false;
            s_frozen--;
        }
    }

    public Transform Transform { get; } = new();
    public bool IsLoaded
    {
        get; private set;
    }
    public SimObject? Parent => _parent;
    public IReadOnlyList<SimObject> Children => _children;
    /// <summary>This object's components (read by the unified renderer to collect mesh draws).</summary>
    public IReadOnlyList<IComponent> Components => _components;
    /// <summary>This object's behaviors — read by <see cref="SceneSerializer"/> and the inspector.</summary>
    public IReadOnlyList<IBehavior> Behaviors => _behaviors;
    public Matrix4x4 LocalMatrix
    {
        get
        {
            if (s_frozen != 0)
                RefreshIfFrozen();
            return _localMatrix;
        }
    }
    public Matrix4x4 WorldMatrix
    {
        get
        {
            if (s_frozen != 0)
                RefreshIfFrozen();
            return _worldMatrix;
        }
    }

    /// <summary>The world matrix as last baked, without the frozen-subtree check — for the renderer, which only
    /// reaches visible nodes the rebake just visited.</summary>
    internal Matrix4x4 BakedWorldMatrix => _worldMatrix;

    private void RefreshIfFrozen()
    {
        if (_lazyEpoch == s_epoch)
            return;
        SimObject? top = null;
        for (var n = this; n != null; n = n._parent)
        if (n._frozen)
            top = n;
        if (top != null)
            RecomputePath(this, top);
        else
            _lazyEpoch = s_epoch;
    }

    private static void RecomputePath(SimObject n, SimObject top)
    {
        if (!ReferenceEquals(n, top) && n._parent != null)
            RecomputePath(n._parent, top);
        n._localMatrix = n.Transform.GetMatrix();
        n._worldMatrix = n._parent != null ? n._localMatrix * n._parent._worldMatrix : n._localMatrix;
        n._lazyEpoch = s_epoch;
    }

    /// <summary>Bake a whole frozen subtree (with its current parent chain) and unfreeze it — before it is detached,
    /// so a detached node keeps consistent matrices exactly as it did before lazy matrices existed.</summary>
    private void BakeAndThawSubtree()
    {
        s_epoch++;
        _localMatrix = Transform.GetMatrix();
        _worldMatrix = _parent != null ? _localMatrix * _parent._worldMatrix : _localMatrix;
        Thaw();
        foreach (var ch in _children)
            ch.BakeAndThawSubtree();
    }

    /// <summary>[editor-save] Binary compatibility (code compiled against the three-argument constructor); new code binds to
    /// the one below, which also records where it was written.</summary>
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public SimObject(int id, string name, Scene? scene) : this(id, name, scene, "", 0) { }

    /// <param name="creationFile">Filled in by the compiler: the source file of the <c>new SimObject(…)</c> expression.</param>
    /// <param name="creationLine">Filled in by the compiler: its line.</param>
    public SimObject(int id, string name, Scene? scene = null,
                     [System.Runtime.CompilerServices.CallerFilePath] string creationFile = "",
                     [System.Runtime.CompilerServices.CallerLineNumber] int creationLine = 0)
    {
        Id = id;
        Name = name;
        _scene = scene;
        CreationFile = creationFile.Length > 0 ? creationFile : null;
        CreationLine = creationLine;
        EngineHooks.NodeCreated?.Invoke(this);   // [editor] "where did this come from?" — BdvEngine's editor hooks it; a no-op otherwise
    }

    /// <summary>[editor-save] Where this node was constructed: the file and line of the <c>new SimObject(…)</c> expression,
    /// recorded by the compiler (no cost at run time, the same in the editor and in a plain <c>dotnet run</c>). Null for
    /// nodes made by the engine's loaders through the three-argument constructor. Saved inspector edits
    /// (<see cref="AuthoringOverrides"/>) use it to tell apart siblings that share a name.</summary>
    public string? CreationFile
    {
        get;
    }
    /// <summary>[editor-save] The line of <see cref="CreationFile"/> (0 when unknown).</summary>
    public int CreationLine
    {
        get;
    }

    internal void OnAdded(Scene? scene) => _scene = scene;

    public void AddChild(SimObject child)
    {
        // A node has one parent: adding it elsewhere moves it (Godot's reparent), instead of leaving it
        // listed under two parents and rendered twice.
        if (child._parent != null && !ReferenceEquals(child._parent, this))
            child._parent.RemoveChild(child);
        else if (ReferenceEquals(child._parent, this))
            return;
        if (SceneTree.StandardMode)
            child.Name = UniqueChildName(child.Name, child);
        child._parent = this;
        _children.Add(child);
        child.OnAdded(_scene);
        OnChildAttached(child);   // World/SimObject.Node.cs: script counts, auto-load, enter tree + ready
    }

    public void RemoveChild(SimObject child)
    {
        if (ReferenceEquals(child._parent, this))
            OnChildDetaching(child);   // exit tree (children first), script counts
        if (s_frozen != 0 && ReferenceEquals(child._parent, this))
        {
            child.RefreshIfFrozen();          // its own path first (ancestors' matrices current)
            if (child.AnyFrozenInSubtreeOrAbove())
                child.BakeAndThawSubtree();
        }
        if (_children.Remove(child))
            child._parent = null;
    }

    private bool AnyFrozenInSubtreeOrAbove()
    {
        for (var n = this; n != null; n = n._parent)
        if (n._frozen)
            return true;
        return AnyFrozenBelow();
    }

    private bool AnyFrozenBelow()
    {
        foreach (var ch in _children)
        if (ch._frozen || ch.AnyFrozenBelow())
            return true;
        return false;
    }

    public SimObject? GetObjectByName(string name)
    {
        if (Name == name)
            return this;
        foreach (var c in _children)
        {
            var r = c.GetObjectByName(name);
            if (r != null)
                return r;
        }
        return null;
    }

    public IComponent? GetComponent(string name) => _components.Find(c => c.Name == name);
    public IBehavior? GetBehavior(string name) => _behaviors.Find(b => b.Name == name);
    public T? GetComponent<T>() where T : class, IComponent => _components.OfType<T>().FirstOrDefault();
    public T? GetBehavior<T>() where T : class, IBehavior => _behaviors.OfType<T>().FirstOrDefault();

    public void AddComponent(IComponent component)
    {
        _components.Add(component);
        component.SetOwner(this);
        // Added after this object was already loaded (runtime spawn, editor "Add child", a
        // collider attached mid-game): nothing else would ever call Load on it.
        if (IsLoaded)
            component.Load();
        if (_inTree)
            EngineHooks.ComponentAdded?.Invoke(this);   // [editor-save] a swapped component gets its saved values back
    }

    /// <summary>Detach a component and unload it. Returns false if it wasn't attached.
    ///
    /// <para>Unload is what releases the component's hold on shared resources — a
    /// <see cref="MeshComponent"/> flushes its material reference, a <see cref="Collider"/> leaves
    /// the physics world. Removing without it would leak both.</para></summary>
    public bool RemoveComponent(IComponent component)
    {
        if (!_components.Remove(component))
            return false;
        component.Unload();
        return true;
    }

    /// <summary>[three] Detach a component WITHOUT unloading it — for a caller that keeps it to attach again (the three.js
    /// bridge switching an object between program variants or hiding it): its GPU buffers and upload versions survive.</summary>
    internal bool DetachComponent(IComponent component) => _components.Remove(component);

    /// <summary>Detach the first component of type <typeparamref name="T"/>, if any.</summary>
    public T? RemoveComponent<T>() where T : class, IComponent
    {
        var c = GetComponent<T>();
        if (c != null)
            RemoveComponent(c);
        return c;
    }

    public void AddBehavior(IBehavior behavior)
    {
        _behaviors.Add(behavior);
        behavior.SetOwner(this);
        if (behavior is NodeScript script)
            OnScriptAttached(script);   // World/SimObject.Node.cs
    }

    /// <summary>Detach a behavior (or a <see cref="NodeScript"/>: it gets <c>ExitTree</c> first when the node
    /// is in the tree). Returns false if it wasn't attached.</summary>
    public bool RemoveBehavior(IBehavior behavior)
    {
        if (!_behaviors.Contains(behavior))
            return false;
        if (behavior is NodeScript script)
            OnScriptDetaching(script);
        _behaviors.Remove(behavior);
        EngineHooks.BehaviorDetached?.Invoke(behavior);
        return true;
    }

    public void Load()
    {
        if (IsLoaded)
            return;
        IsLoaded = true;
        foreach (var c in _components)
            c.Load();
        foreach (var ch in _children)
            ch.Load();
    }

    /// <summary>
    /// Mirror of <see cref="Load"/>: unload this object's components and its whole subtree.
    ///
    /// <para>Detaching an object from the scene graph does NOT do this on its own, because
    /// reparenting is a normal operation and must not release resources. Call it when an object is
    /// genuinely going away — a level swap, or a scene reload — or its components keep whatever
    /// they registered: a <see cref="Collider"/> stays in the <see cref="PhysicsWorld"/> and the
    /// old level keeps colliding with the new one, and a <see cref="MeshComponent"/> holds its
    /// material reference forever.</para>
    /// </summary>
    public void Unload()
    {
        if (!IsLoaded)
            return;
        IsLoaded = false;
        foreach (var ch in _children)
            ch.Unload();
        foreach (var c in _components)
            c.Unload();
        // Behaviours hear about it too (BaseBehavior.OnDestroy). Index loop, no copy: streaming unloads chunks every frame
        // and must not allocate.
        if (EngineHooks.BehaviorDetached is { } behaviorDetached)
        {
            for (int i = 0; i < _behaviors.Count; i++)
                behaviorDetached(_behaviors[i]);
        }
    }

    public void Update(double deltaTime)
        => UpdateWalk(deltaTime, _inTree && _scene != null && _scene.Tree.Paused, InheritedProcessMode());

    /// <summary>The per-frame walk. <paramref name="paused"/> is the tree's pause state and
    /// <paramref name="inherited"/> the parent's effective <see cref="ProcessMode"/>: a node whose mode says
    /// "don't run now" skips its own components, behaviors and scripts (matrices are still baked and the walk
    /// still visits its children, which may run <see cref="ProcessMode.Always"/>).</summary>
    internal void UpdateWalk(double deltaTime, bool paused, ProcessMode inherited)
    {
        s_epoch++;
        if (!Visible && !UpdateWhenHidden)
        {
            Freeze();
            return;
        }
        Thaw();
        _localMatrix = Transform.GetMatrixMemo();   // [malleus-perf3] memoised (main-thread walk)
        _worldMatrix = _parent != null ? _localMatrix * _parent._worldMatrix : _localMatrix;

        var mode = ProcessMode == ProcessMode.Inherit ? inherited : ProcessMode;
        if (CanRun(mode, paused))
        {
            foreach (var c in _components)
                c.Update(deltaTime);
            // A script may add behaviors from its Process: index iteration instead of a foreach that would throw.
            for (int i = 0; i < _behaviors.Count; i++)
                _behaviors[i].Update(deltaTime);
        }
        for (int i = 0; i < _children.Count; i++)
            _children[i].UpdateWalk(deltaTime, paused, mode);
    }

    /// <summary>Recompute local + world matrices for this whole subtree WITHOUT running
    /// component/behavior updates. The unified engine calls this once right before rendering, so
    /// a transform mutated during Update (game logic OR a behavior) shows up the SAME frame —
    /// fixes the one-frame-lag the manual 3D path had (matrices were only baked at the top of
    /// <see cref="Update"/>, before behaviors ran).</summary>
    public void RebakeMatrices()
    {
        // one epoch for the whole walk (no code runs inside it that could read a lazy matrix), and every node it bakes is
        // current for that epoch: with frozen subtrees around, a matrix read is then a field read, not a walk to the root
        s_epoch++;
        bool exact = true;   // (under a frozen ancestor the lazy getters keep recomputing the path, as before)
        if (s_frozen != 0)
        for (var n = _parent; n != null; n = n._parent)
        if (n._frozen)
        {
            exact = false;
            break;
        }
        Rebake(exact);
    }
    private void Rebake(bool exact)
    {
        // Nothing draws from a hidden subtree: skip it (reads stay correct through the lazy getters).
        if (!Visible)
        {
            Freeze();
            return;
        }
        Thaw();
        _localMatrix = Transform.GetMatrixMemo();   // [malleus-perf3] memoised (main-thread walk)
        _worldMatrix = _parent != null ? _localMatrix * _parent._worldMatrix : _localMatrix;
        if (exact)
            _lazyEpoch = s_epoch;
        foreach (var ch in _children)
            ch.Rebake(exact);
    }
}
