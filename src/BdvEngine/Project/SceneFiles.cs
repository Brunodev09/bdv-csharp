using System.Text.Json;
using System.Text.Json.Nodes;

namespace BdvEngine;

/// <summary>
/// Scene files from the editor's side: which nodes belong to which file, saving a scene (owned nodes only,
/// instances as references + overrides, persistent connections), dirty tracking, adding nodes/instances
/// that will be saved, persistent connections, and refreshing instances when a source scene changes.
/// See <c>src/BdvEngine/Project/EDITOR_API.md</c>.
/// </summary>
public static class SceneFiles
{
    // ── ownership ────────────────────────────────────────────────────────────────────────────

    /// <summary>The scene root a node is saved with: itself when it is a scene root, else its
    /// <see cref="SimObject.Owner"/> (an instance's internals belong to the instance's file).</summary>
    public static SimObject? SceneRootOf(SimObject node)
    {
        if (node.SceneFilePath != null && node.SceneInfo?.IsInstance != true)
            return node;
        return node.Owner ?? (node.SceneFilePath != null ? node : null);
    }

    /// <summary>The innermost instance a node is part of (the node itself if it is an instance root), or null.</summary>
    public static SimObject? InstanceRootOf(SimObject node)
    {
        for (var n = node; n != null; n = n.Owner)
            if (n.SceneInfo?.IsInstance == true)
                return n;
        return null;
    }

    public static bool IsInstanceRoot(SimObject node) => node.SceneInfo?.IsInstance == true;

    /// <summary>Is <paramref name="node"/> part of <paramref name="sceneRoot"/>'s file (owned by it, or the root)?</summary>
    public static bool IsOwnedBy(SimObject node, SimObject sceneRoot) => ReferenceEquals(node, sceneRoot) || ReferenceEquals(node.Owner, sceneRoot);

    /// <summary>Add <paramref name="node"/> under <paramref name="parent"/> as part of <paramref name="sceneRoot"/>'s
    /// file (default: the scene <paramref name="parent"/> is saved with) — sets <see cref="SimObject.Owner"/> on the
    /// node and its non-instance descendants so a save includes them. What an editor's "add node" calls.</summary>
    public static void AddNode(SimObject parent, SimObject node, SimObject? sceneRoot = null)
    {
        sceneRoot ??= SceneRootOf(parent) ?? parent;
        Adopt(node, sceneRoot);
        parent.AddChild(node);
        MarkDirty(sceneRoot);
    }

    /// <summary>Set <paramref name="sceneRoot"/> as owner of a subtree (stopping at instance internals).</summary>
    public static void Adopt(SimObject node, SimObject sceneRoot)
    {
        if (ReferenceEquals(node, sceneRoot))
            return;
        node.Owner = sceneRoot;
        if (IsInstanceRoot(node))
            return;   // its internals stay owned by the instance
        foreach (var c in node.Children)
            Adopt(c, sceneRoot);
    }

    /// <summary>Instance a scene file under <paramref name="parent"/>, owned by the parent's scene — the editor's
    /// "instance scene here". Returns the instance root.</summary>
    public static SimObject AddInstance(SimObject parent, string scenePath, SimObject? sceneRoot = null)
    {
        sceneRoot ??= SceneRootOf(parent) ?? parent;
        var ps = PackedScene.Load(scenePath);
        if (sceneRoot.SceneFilePath != null && (ProjectPaths.Canonical(sceneRoot.SceneFilePath) == ps.Path || ps.DependsOn(sceneRoot.SceneFilePath)))
            throw new InvalidOperationException($"instancing {scenePath} inside {sceneRoot.SceneFilePath} would make a cycle");
        var inst = ps.BuildInstance(new JsonObject { ["scene"] = ps.Path }, null, NodeIds.For(parent.Scene?.World));
        inst.Name = parent.UniqueChildName(inst.Name);
        inst.Owner = sceneRoot;
        parent.AddChild(inst);
        MarkDirty(sceneRoot);
        return inst;
    }

    // ── dirty / save ─────────────────────────────────────────────────────────────────────────

    private static readonly Signal<SimObject> _dirtyChanged = new("DirtyChanged");
    /// <summary>Emitted with the scene root when its dirty flag changes.</summary>
    public static Signal<SimObject> DirtyChanged => _dirtyChanged;

    /// <summary>Flag the scene a node belongs to as having unsaved edits (the editor calls this after any change).</summary>
    public static void MarkDirty(SimObject node)
    {
        var root = SceneRootOf(node) ?? node;
        root.SceneInfo ??= new SceneFileInfo();
        if (root.SceneInfo.Dirty)
            return;
        root.SceneInfo.Dirty = true;
        _dirtyChanged.Emit(root);
    }

    public static bool IsDirty(SimObject sceneRoot) => sceneRoot.SceneInfo?.Dirty == true;

    /// <summary>Every scene root in the tree with unsaved edits.</summary>
    public static IEnumerable<SimObject> DirtyScenes(SceneTree tree)
        => tree.Root.Descendants().Where(n => n.SceneInfo is { Dirty: true });

    /// <summary>The text a standard save of <paramref name="sceneRoot"/> writes (owned nodes, instances as references
    /// + overrides, persistent connections, materials it declares).</summary>
    public static string ToJson(SimObject sceneRoot, WorldEnvironment? env = null)
    {
        var prev = SceneSerializer.CurrentWrite;
        SceneSerializer.CurrentWrite = new SceneSerializer.WriteContext { SceneRoot = sceneRoot, OwnedOnly = true, Standard = true };
        try
        {
            return SceneSerializer.WriteStandardScene(sceneRoot, env);
        }
        finally { SceneSerializer.CurrentWrite = prev; }
    }

    /// <summary>Save a scene root to its file (or <paramref name="path"/>, which then becomes its file). Atomic
    /// write; the file watcher won't reload what this wrote; clears the dirty flag; instances of this scene that are
    /// live elsewhere in the tree refresh.</summary>
    public static void Save(SimObject sceneRoot, string? path = null)
    {
        path ??= sceneRoot.SceneFilePath ?? throw new ArgumentException($"'{sceneRoot.Name}' has no scene file; pass a path");
        var key = ProjectPaths.Canonical(path);
        var text = ToJson(sceneRoot, sceneRoot.Scene?.World?.Environment);
        Resources.WriteText(key, text);
        Resources.Stamp(key);
        sceneRoot.SceneFilePath = key;
        sceneRoot.SceneInfo ??= new SceneFileInfo();
        sceneRoot.SceneInfo.Path = key;
        sceneRoot.SceneInfo.ExplicitName = true;
        bool was = sceneRoot.SceneInfo.Dirty;
        sceneRoot.SceneInfo.Dirty = false;
        if (was)
            _dirtyChanged.Emit(sceneRoot);
        Console.WriteLine($"[scene] saved {key}");
        // the cached PackedScene (if any) re-reads what we wrote, and other instances of it update
        if (Resources.GetCached(key) is PackedScene ps)
        {
            var tree = sceneRoot.Tree ?? SceneTree.Current;
            RefreshInstances(ps, reload: true, except: sceneRoot, tree: tree);
        }
    }

    // ── connections ──────────────────────────────────────────────────────────────────────────

    /// <summary>Connect by name and record it as part of <paramref name="sceneRoot"/>'s file (saved with it) — the
    /// editor's "connect signal" dialog.</summary>
    public static SignalConnection Connect(SimObject from, string signal, SimObject to, string method, SimObject sceneRoot,
                                           ConnectFlags flags = ConnectFlags.None)
    {
        var c = Signals.Connect(from, signal, to, method, flags | ConnectFlags.Persist);
        c.OwnerScene = sceneRoot;
        MarkDirty(sceneRoot);
        return c;
    }

    /// <summary>The persistent connections a save of <paramref name="sceneRoot"/> writes, paths relative to it.</summary>
    public static IReadOnlyList<ConnectionRecord> ConnectionRecords(SimObject sceneRoot)
    {
        var list = new List<ConnectionRecord>();
        foreach (var n in sceneRoot.Descendants())
            foreach (var (signal, c) in Signals.ConnectionsFrom(n, allocate: false))
            {
                if (!ReferenceEquals(c.OwnerScene, sceneRoot) || (c.Flags & ConnectFlags.Persist) == 0 || c.TargetNode == null || c.MethodName == null)
                    continue;
                if (c.TargetNode.IsFreed || n.IsFreed)
                    continue;
                list.Add(new ConnectionRecord
                {
                    From = PathFrom(sceneRoot, n),
                    Signal = signal,
                    To = PathFrom(sceneRoot, c.TargetNode),
                    Method = c.MethodName,
                    Flags = c.Flags & ~ConnectFlags.Persist,
                    Binds = c.Binds is { Length: > 0 } b ? new JsonArray(b.Select(x => ExportJson.ToJson(x, x?.GetType() ?? typeof(object), null)).ToArray()) : null,
                });
            }
        if (sceneRoot.SceneInfo is { PendingConnections.Count: > 0 } info)
            list.AddRange(info.PendingConnections);
        // a fixed order, whether or not the absolute-path connections are wired yet
        list.Sort((a, b) => string.CompareOrdinal($"{a.From}\u0001{a.Signal}\u0001{a.To}\u0001{a.Method}", $"{b.From}\u0001{b.Signal}\u0001{b.To}\u0001{b.Method}"));
        return list;
    }

    /// <summary>A path as a scene file stores it: relative to the scene root inside it, absolute (<c>/root/…</c>) outside.</summary>
    public static string PathFrom(SimObject sceneRoot, SimObject target)
    {
        if (ReferenceEquals(target, sceneRoot))
            return ".";
        for (var n = target.Parent; n != null; n = n.Parent)
            if (ReferenceEquals(n, sceneRoot))
                return sceneRoot.GetPathTo(target) ?? target.GetPath();
        return target.GetPath();
    }

    // ── instances ────────────────────────────────────────────────────────────────────────────

    /// <summary>What a save writes for an instance root: <c>scene</c>, changed root keys, <c>overrides</c>, added
    /// <c>children</c> — the editor's "overrides" view (an empty result besides name/scene = no overrides).</summary>
    public static JsonObject GetInstanceJson(SimObject instanceRoot)
    {
        var prev = SceneSerializer.CurrentWrite;
        var owner = instanceRoot.Owner ?? instanceRoot.Parent ?? instanceRoot;
        SceneSerializer.CurrentWrite = new SceneSerializer.WriteContext { SceneRoot = owner, OwnedOnly = instanceRoot.Owner != null, Standard = true };
        try
        {
            return SceneSerializer.InstanceToJson(instanceRoot);
        }
        finally { SceneSerializer.CurrentWrite = prev; }
    }

    /// <summary>Does this instance differ from its source at all?</summary>
    public static bool HasOverrides(SimObject instanceRoot) => GetInstanceJson(instanceRoot).Count > 2;

    private static readonly Signal<SimObject, SimObject> _replaced = new("InstanceReplaced");
    /// <summary>Emitted with (old, new) when a live instance was rebuilt from its changed source scene. Scripts that
    /// cached nodes inside the old instance should re-resolve them.</summary>
    public static Signal<SimObject, SimObject> InstanceReplaced => _replaced;

    /// <summary>Rebuild every live instance of <paramref name="scene"/> from its (just re-read) source, keeping each
    /// instance's overrides, added children, outer connections and node references to it. When the source changed on
    /// disk call it as <c>RefreshInstances(ps, reload: true)</c> (overrides are computed against the old source first).
    /// If the scene is the tree's current scene, it is reloaded instead.</summary>
    public static void RefreshInstances(PackedScene scene, bool reload = false, SimObject? except = null, SceneTree? tree = null)
    {
        tree ??= SceneTree.Current;
        if (tree == null)
        {
            if (reload)
                scene.ReloadSource();
            return;
        }
        var instances = tree.Root.Descendants()
            .Where(n => n.SceneInfo?.IsInstance == true && n.SceneFilePath != null
                        && ProjectPaths.Canonical(n.SceneFilePath) == scene.Path && !ReferenceEquals(n, except) && !n.IsQueuedForDeletion)
            .ToList();
        // outermost first; an inner instance inside a refreshed outer one is rebuilt with it
        instances = instances.Where(n => !instances.Any(o => !ReferenceEquals(o, n) && IsAncestor(o, n))).ToList();

        // 1. capture each instance's state against the CURRENT (old) source
        var captured = new List<(SimObject Inst, JsonObject Json, List<ConnectionRecord> Conns, SimObject Root, List<(NodeScript S, ExportInfo E, string Path)> Refs)>();
        foreach (var inst in instances)
        {
            var json = GetInstanceJson(inst);
            var root = SceneRootOf(inst.Owner ?? inst) ?? tree.Root;
            var conns = ConnectionRecords(root).Where(c => Touches(root, c, inst)).ToList();
            var refs = NodeRefsInto(tree.Root, inst);
            captured.Add((inst, json, conns, root, refs));
        }
        if (reload)
            scene.ReloadSource();

        bool currentIsThis = tree.CurrentScene is { } cs && cs.SceneFilePath != null && ProjectPaths.Canonical(cs.SceneFilePath) == scene.Path
                             && !ReferenceEquals(cs, except);
        if (currentIsThis && reload)
        {
            tree.ChangeSceneNow(scene);
            Console.WriteLine($"[scene] reloaded current scene {scene.Path}");
        }

        // 2. rebuild in place
        foreach (var (inst, json, conns, root, refs) in captured)
        {
            if (inst.IsFreed || inst.Parent == null)
                continue;
            var parent = inst.Parent;
            int index = inst.GetIndex();
            SimObject fresh;
            try
            {
                using var doc = JsonDocument.Parse(json.ToJsonString());
                fresh = SceneSerializer.ReadInstanceFromJson(doc.RootElement, NodeIds.For(tree.World), inst.Owner);
            }
            catch (Exception e) { Console.Error.WriteLine($"[scene] refresh of {inst.GetPath()} failed: {e.Message}"); continue; }
            foreach (var c in conns)
                Signals.Disconnect(root.GetNodeOrNull(c.From) ?? inst, c.Signal, root.GetNodeOrNull(c.To) ?? inst, c.Method);
            var refPaths = refs.Select(r => (r.S, r.E, r.Path)).ToList();
            inst.Free();
            parent.AddChildAt(fresh, index);
            fresh.Name = inst.Name;
            foreach (var c in conns)
                c.Wire(root);
            foreach (var (s, e, p) in refPaths)
                if (!s.Node.IsFreed && ExportJson.ResolveNode(s.Node, p, e.Type) is { } v)
                    e.SetValue(s, v);
            _replaced.Emit(inst, fresh);
        }
        if (captured.Count > 0)
            Console.WriteLine($"[scene] refreshed {captured.Count} instance(s) of {scene.Path}");
    }

    /// <summary>Drop every override of an instance (keeping its name and, by default, its transform): rebuilt from
    /// the source scene alone — the editor's "revert to scene".</summary>
    public static SimObject RevertOverrides(SimObject instanceRoot, bool keepTransform = true)
    {
        if (!IsInstanceRoot(instanceRoot) || instanceRoot.Parent == null)
            return instanceRoot;
        var json = new JsonObject { ["name"] = instanceRoot.Name, ["scene"] = instanceRoot.SceneFilePath };
        if (keepTransform)
        {
            var full = GetInstanceJson(instanceRoot);
            foreach (var k in new[] { "position", "rotation", "quaternion", "scale" })
                if (full[k] != null)
                    json[k] = full[k]!.DeepClone();
        }
        var parent = instanceRoot.Parent;
        int index = instanceRoot.GetIndex();
        using var doc = JsonDocument.Parse(json.ToJsonString());
        var fresh = SceneSerializer.ReadInstanceFromJson(doc.RootElement, NodeIds.For(parent.Scene?.World), instanceRoot.Owner);
        instanceRoot.Free();
        parent.AddChildAt(fresh, index);
        fresh.Name = json["name"]!.ToString();
        MarkDirty(fresh);
        _replaced.Emit(instanceRoot, fresh);
        return fresh;
    }

    /// <summary>Turn an instance into ordinary nodes of the containing scene (Godot "make local"): it stops following
    /// its source file and saves in full.</summary>
    public static void Unpack(SimObject instanceRoot)
    {
        if (!IsInstanceRoot(instanceRoot))
            return;
        var outer = instanceRoot.Owner;
        foreach (var n in instanceRoot.Descendants(includeSelf: false))
            if (ReferenceEquals(n.Owner, instanceRoot))
                n.Owner = outer;
        foreach (var n in instanceRoot.Descendants())
            foreach (var (_, c) in Signals.ConnectionsFrom(n, allocate: false))
                if (ReferenceEquals(c.OwnerScene, instanceRoot))
                    c.OwnerScene = outer;
        instanceRoot.SceneFilePath = null;
        instanceRoot.SceneInfo = null;
        if (outer != null)
            MarkDirty(outer);
    }

    private static bool IsAncestor(SimObject a, SimObject b)
    {
        for (var n = b.Parent; n != null; n = n.Parent)
        if (ReferenceEquals(n, a))
            return true;
        return false;
    }

    private static bool Inside(SimObject n, SimObject sub) => ReferenceEquals(n, sub) || IsAncestor(sub, n);

    private static bool Touches(SimObject root, ConnectionRecord c, SimObject inst)
    {
        var f = root.GetNodeOrNull(c.From);
        var t = root.GetNodeOrNull(c.To);
        return (f != null && Inside(f, inst)) || (t != null && Inside(t, inst));
    }

    /// <summary>Node-reference exports anywhere in the tree that point into <paramref name="sub"/> (as paths from the
    /// script's node), so they can be re-resolved after <paramref name="sub"/> is rebuilt.</summary>
    private static List<(NodeScript, ExportInfo, string)> NodeRefsInto(SimObject treeRoot, SimObject sub)
    {
        var list = new List<(NodeScript, ExportInfo, string)>();
        foreach (var n in treeRoot.Descendants())
        {
            if (Inside(n, sub))
                continue;
            foreach (var s in n.Scripts)
                foreach (var e in ClassDB.ExportsOf(s.GetType()))
                {
                    if (e.Kind != ExportKind.Node)
                        continue;
                    var target = e.GetValue(s) switch
                    {
                        SimObject so => so,
                        NodeScript ns when ns.IsAttached => ns.Node,
                        _ => null
                    };
                    if (target != null && Inside(target, sub) && n.GetPathTo(target) is { } p)
                        list.Add((s, e, p));
                }
        }
        return list;
    }
}
