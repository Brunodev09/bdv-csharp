using System.Numerics;
using System.Text.Json.Nodes;

namespace BdvEngine.Editor;

/// <summary>
/// The editor bound to the engine's standard project model (<c>src/BdvEngine/Project</c>, see
/// <c>Project/EDITOR_API.md</c>): <see cref="NodeScript"/>s and their <c>[Export]</c>s, signals and saved connections
/// (<see cref="SceneFiles.Connect"/>), persistent groups, unique names, scene instances with per-member override
/// highlighting and revert, scene saving with dirty tracking, <c>project.json</c>, <c>[Inspectable]</c> objects linked
/// with <c>node.SetMeta("entity", obj)</c>. Everything also works on code-first trees (nodes without an owner just don't
/// save), so it is the default model for every game.
/// </summary>
[EditorModel(10)]
public class StandardEditorModel : ReflectionEditorModel
{
    public override string Name => IsStandard ? "standard (project.json)" : "standard (code-first game)";
    public override bool IsStandard => global::BdvEngine.Project.IsLoaded;

    // ── scripts and exports ──────────────────────────────────────────────────

    public override IEnumerable<ScriptInfo> Scripts(SimObject node)
    {
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        foreach (var s in node.Scripts)
            if (seen.Add(s))
                yield return new ScriptInfo(s, ClassDB.NameOf(s.GetType()) + (s.IsTool ? "  [Tool]" : ""), ScriptKind.Script);
        foreach (var x in base.Scripts(node))
            if (seen.Add(x.Instance))
                yield return x;
    }

    private readonly Dictionary<Type, IReadOnlyList<MemberDesc>> _members = new();

    /// <summary>Types with <c>[Export]</c>s: the export rows first (the engine's <see cref="ExportInfo"/>: groups, ranges,
    /// tooltips, enums, node and <c>res://</c> references), then every other public member under "Other members".
    /// Types without exports (code-first components, <c>[Inspectable]</c> classes): all public members.</summary>
    public override IReadOnlyList<MemberDesc> Members(Type type)
    {
        lock (_members)
        {
            if (_members.TryGetValue(type, out var cached))
                return cached;
            IReadOnlyList<ExportInfo> exports;
            try
            {
                exports = ClassDB.ExportsOf(type);
            }
            catch { exports = Array.Empty<ExportInfo>(); }
            IReadOnlyList<MemberDesc> result;
            if (exports.Count == 0)
                result = MemberCache.For(type);
            else
            {
                var list = new List<MemberDesc>();
                var names = new HashSet<string>(StringComparer.Ordinal);
                int order = 0;
                foreach (var e in exports)
                {
                    names.Add(e.Name);
                    list.Add(ToDesc(e, order++));
                }
                foreach (var m in MemberCache.For(type))
                    if (!names.Contains(m.Name) && m.Member.DeclaringType != typeof(NodeScript))
                        list.Add(m);
                result = list;
            }
            _members[type] = result;
            return result;
        }
    }

    public static MemberDesc ToDesc(ExportInfo e, int order) => new()
    {
        Name = e.Name,
        Type = e.Type,
        Member = e.Member,
        CanWrite = !e.ReadOnly,
        IsPlain = true,
        IsExport = true,
        Category = e.Group,
        Tooltip = e.Tooltip,
        Min = e.Min,
        Max = e.Max,
        Step = e.Step > 0 ? e.Step : null,
        Label = Inspector.Pretty(e.Name),
        Order = order,
        Export = e,
        ResourceKind = e.Kind switch
        {
            ExportKind.Resource => e.Type == typeof(Material) ? "material" : e.Type == typeof(PackedScene) ? "scene" : "resource",
            ExportKind.Node => "node",
            ExportKind.String when e.Attribute.Hint?.StartsWith("file:", StringComparison.Ordinal) == true => "path",
            _ => null,
        },
    };

    public override IReadOnlyList<Type> AttachableScripts() => ClassDB.ScriptTypes;
    public override object CreateScript(Type type) => ClassDB.CreateScript(ClassDB.NameOf(type));

    // ── signals ──────────────────────────────────────────────────────────────

    public override IReadOnlyList<EditorSignal> Signals(SimObject node)
    {
        var list = new List<EditorSignal>();
        foreach (var (owner, info) in global::BdvEngine.Signals.On(node))
        {
            var conns = new List<EditorConnection>();
            IReadOnlyList<SignalConnection> raw;
            try
            {
                raw = info.Connections(owner);
            }
            catch { raw = Array.Empty<SignalConnection>(); }
            foreach (var c in raw)
            {
                var flags = new List<string>();
                if ((c.Flags & ConnectFlags.Deferred) != 0)
                    flags.Add("deferred");
                if ((c.Flags & ConnectFlags.OneShot) != 0)
                    flags.Add("one-shot");
                string target = c.TargetNode != null ? (SceneFiles.SceneRootOf(node) is { } root ? SceneFiles.PathFrom(root, c.TargetNode) : c.TargetNode.GetPath())
                              : c.Target?.GetType().Name ?? c.Handler.Method.DeclaringType?.Name ?? "?";
                conns.Add(new EditorConnection(target, c.MethodName ?? CreationSites.PrettyMethod(c.Handler.Method), c.Target, c.TargetNode,
                    string.Join(", ", flags), (c.Flags & ConnectFlags.Persist) != 0, c.OwnerScene?.SceneFilePath ?? c.OwnerScene?.Name));
            }
            bool builtIn = owner is SimObject;
            var title = owner is NodeScript ns ? ClassDB.NameOf(ns.GetType()) : "Node";
            list.Add(new EditorSignal(info.Name, owner, title,
                "(" + string.Join(", ", info.ParameterTypes.Select(ShortType)) + ")", conns, builtIn, info));
        }
        return list;
    }

    public override IEnumerable<(object Target, string Method)> CompatibleMethods(SimObject target, EditorSignal signal)
    {
        if (signal.EngineInfo is not BdvEngine.SignalInfo info)
            yield break;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (t, m) in global::BdvEngine.Signals.CompatibleMethods(target, info))
            if (seen.Add(m.Name))
                yield return (t, m.Name);
    }

    public override bool Connect(SimObject from, EditorSignal signal, SimObject to, string method, bool deferred, bool oneShot, out string message)
    {
        try
        {
            var root = SceneFiles.SceneRootOf(from) ?? SceneTree.Current?.CurrentScene ?? from;
            var flags = (deferred ? ConnectFlags.Deferred : 0) | (oneShot ? ConnectFlags.OneShot : 0);
            SceneFiles.Connect(from, signal.Name, to, method, root, flags);
            message = $"Connected {from.Name}.{signal.Name} → {to.Name}.{method}";
            return true;
        }
        catch (Exception e) { message = e.Message; return false; }
    }

    public override bool Disconnect(SimObject from, EditorSignal signal, EditorConnection connection)
    {
        if (connection.TargetNode == null)
            return false;
        bool ok = global::BdvEngine.Signals.Disconnect(from, signal.Name, connection.TargetNode, connection.Method);
        if (ok)
            MarkDirty(from);
        return ok;
    }

    // ── groups / names ───────────────────────────────────────────────────────

    public override bool SetGroup(SimObject node, string group, bool member)
    {
        base.SetGroup(node, group, member);
        MarkDirty(node);
        return true;
    }

    // ── instances and overrides ──────────────────────────────────────────────

    public override SceneInstanceInfo? InstanceOf(SimObject node)
    {
        var inst = SceneFiles.InstanceRootOf(node);
        if (inst?.SceneFilePath != null)
            return new SceneInstanceInfo(inst, inst.SceneFilePath, "scene", ReferenceEquals(inst, node));
        return base.InstanceOf(node);
    }

    /// <summary>The instance whose overrides a save of the edited scene records for <paramref name="node"/>: the outermost
    /// instance root on the way up (below the edited scene's root).</summary>
    public static SimObject? OuterInstance(SimObject node)
    {
        SimObject? best = null;
        for (var n = node; n != null; n = n.Parent)
        {
            if (n.SceneInfo?.IsInstance == true && n.SceneFilePath != null)
                best = n;
            if (n.SceneFilePath != null && n.SceneInfo?.IsInstance != true)
                break;   // the edited scene's own root
        }
        return best;
    }

    private sealed record OverrideCache(JsonObject Json, int Version, long Stamp);
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<SimObject, OverrideCache> _overrides = new();
    /// <summary>Bumped by the editor whenever something was edited (overrides are recomputed lazily).</summary>
    public int EditVersion;

    /// <summary>What the save writes for the instance <paramref name="node"/> belongs to, cached until the next edit.</summary>
    public JsonObject? InstanceJson(SimObject node, out SimObject? instance, out string relPath)
    {
        relPath = "";
        instance = OuterInstance(node);
        if (instance == null)
            return null;
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        if (!_overrides.TryGetValue(instance, out var c) || c.Version != EditVersion
            || System.Diagnostics.Stopwatch.GetElapsedTime(c.Stamp, now).TotalSeconds > 2)
        {
            try
            {
                c = new OverrideCache(SceneFiles.GetInstanceJson(instance), EditVersion, now);
            }
            catch { return null; }
            _overrides.AddOrUpdate(instance, c);
        }
        if (!ReferenceEquals(instance, node))
            relPath = instance.GetPathTo(node) ?? "";
        if (relPath == ".")
            relPath = "";
        return c.Json;
    }

    /// <summary>The keys an instance override sets on <paramref name="node"/> (<c>position</c>, <c>script.speed</c>,
    /// <c>material</c>, <c>visible</c>, <c>children</c>…); empty when it isn't inside an instance or nothing differs.</summary>
    public IReadOnlySet<string> OverriddenKeys(SimObject node)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var json = InstanceJson(node, out _, out var rel);
        if (json == null)
            return keys;
        var obj = rel.Length == 0 ? json : (json["overrides"] as JsonObject)?[rel] as JsonObject;
        if (obj == null)
            return keys;
        foreach (var (k, v) in obj)
        {
            if (k is "name" or "scene" or "overrides")
                continue;
            if (k == "script" && v is JsonObject so)
                foreach (var (sk, _) in so)
                    keys.Add("script." + sk);
            else
                keys.Add(k);
        }
        return keys;
    }

    public override bool IsOverridden(SimObject node, object target, MemberDesc member)
    {
        if (!IsStandard)
            return CodeOverride(node, target, member) is { } m && EditorShell.Current!.Ledger.IsOverridden(node, m);   // [editor-save]
        if (OuterInstance(node) == null)
            return false;
        var keys = OverriddenKeys(node);
        if (keys.Count == 0)
            return false;
        return KeyOf(target, member) is { } k && (keys.Contains(k) || (target is NodeScript && keys.Contains("scripts")));
    }

    private static string? KeyOf(object target, MemberDesc member) => target switch
    {
        NodeScript => member.Key != null ? "script." + member.Key : null,
        SimObject => member.Name switch { "Visible" => "visible", "ProcessMode" => "processMode", _ => null },
        Material => "material",
        LightComponent => "light",
        Collider => "collider",
        MeshComponent => "mesh",
        _ => null,
    };

    /// <summary>[editor-save] A code-first game: the member path a saved override would use for this member (null: none).</summary>
    private static string? CodeOverride(SimObject node, object target, MemberDesc member)
    {
        if (EditorShell.Current is not { } s || AuthoringOverrides.EntryFor(node) == null)
            return null;
        var owner = EditPaths.PathTo(s, node, target);
        return owner == null ? null : owner.Length == 0 ? member.Name : $"{owner}.{member.Name}";
    }

    public override bool RevertOverride(SimObject node, object target, MemberDesc member)
    {
        if (!IsStandard)
            return CodeOverride(node, target, member) is { } m && EditorShell.Current!.Ledger.RevertOverride(node, m);   // [editor-save]
        var pristine = PristineNode(node);
        if (pristine == null)
            return false;
        if (target is NodeScript script && member.Export is { } e)
        {
            var sj = pristine["script"] as JsonObject
                     ?? (pristine["scripts"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(x => x["type"]?.ToString() == ClassDB.NameOf(script.GetType()));
            var v = sj?[e.Key];
            if (v == null)
                e.Reset(script);
            else
                e.SetJson(script, v.DeepClone(), node);
            MarkDirty(node);
            return true;
        }
        if (target is SimObject n && member.Name == "Visible")
        {
            n.Visible = pristine["visible"] is JsonValue vv ? vv.GetValue<bool>() : true;
            MarkDirty(node);
            return true;
        }
        return false;
    }

    /// <summary>The node's JSON in its instance's source scene, as freshly instanced (defaults included).</summary>
    public JsonObject? PristineNode(SimObject node)
    {
        var inst = OuterInstance(node);
        if (inst?.SceneFilePath == null)
            return null;
        JsonObject full;
        try
        {
            full = PackedScene.Load(inst.SceneFilePath).PristineFull();
        }
        catch { return null; }
        if (ReferenceEquals(inst, node))
            return full;
        var rel = inst.GetPathTo(node);
        if (rel == null)
            return null;
        JsonObject cur = full;
        foreach (var seg in rel.Split('/'))
        {
            if (seg is "" or ".")
                continue;
            string name = seg;
            int idx = 0;
            int br = seg.LastIndexOf('[');
            if (br > 0 && seg.EndsWith(']') && int.TryParse(seg[(br + 1)..^1], out var k))
            {
                name = seg[..br];
                idx = k;
            }
            var kids = (cur["nodes"] ?? cur["children"]) as JsonArray;
            var match = kids?.OfType<JsonObject>().Where(x => x["name"]?.ToString() == name).Skip(idx).FirstOrDefault();
            if (match == null)
                return null;
            cur = match;
        }
        return cur;
    }

    /// <summary>Put a transform key (<c>position</c>, <c>rotation</c>/<c>quaternion</c>, <c>scale</c>) back to the
    /// instance source's value. Returns the before/after states (null when there is nothing to revert).</summary>
    public (TransformState Before, TransformState After)? RevertTransform(SimObject node, string key)
    {
        var pristine = PristineNode(node);
        if (pristine == null)
            return null;
        var before = TransformState.Of(node.Transform);
        var t = new Transform();
        t.CopyFrom(node.Transform);
        static Vector3 V3(JsonNode? j, Vector3 d) => j is JsonObject o ? new Vector3(F(o["x"], d.X), F(o["y"], d.Y), F(o["z"], d.Z)) : d;
        static float F(JsonNode? j, float d) => j is JsonValue v && v.TryGetValue<double>(out var x) ? (float)x : d;
        switch (key)
        {
            case "position":
                t.Position = V3(pristine["position"], Vector3.Zero);
                break;
            case "scale":
                t.Scale = V3(pristine["scale"], Vector3.One);
                break;
            case "rotation" or "quaternion":
                if (pristine["quaternion"] is JsonObject q)
                {
                    t.Orientation = new Quaternion(F(q["x"], 0), F(q["y"], 0), F(q["z"], 0), F(q["w"], 1));
                    t.UseOrientation = true;
                }
                else
                {
                    t.Rotation = V3(pristine["rotation"], Vector3.Zero);
                    t.UseOrientation = false;
                }
                break;
            default:
                return null;
        }
        return (before, TransformState.Of(t));
    }

    public override IEnumerable<KeyValuePair<string, object>> Links(SimObject node)
    {
        foreach (var o in Inspectables.LinkedTo(node))
            yield return new(EditorExtensions.ObjectTitle(o), o);
        foreach (var kv in base.Links(node))
            yield return kv;
    }

    public override SimObject PickRoot(SimObject hit)
    {
        // a node of the edited scene: the exact node, unless it is inside an instance (then the instance, Godot-style)
        if (hit.Owner != null || hit.SceneInfo?.IsInstance == true)
        {
            SimObject? outer = null;
            for (var n = hit; n != null; n = n.Parent)
            {
                if (n.SceneInfo?.IsInstance == true)
                    outer = n;
                if (n.SceneFilePath != null && n.SceneInfo?.IsInstance != true)
                    break;
            }
            return outer ?? hit;
        }
        return base.PickRoot(hit);
    }

    // ── scenes ───────────────────────────────────────────────────────────────

    public override SimObject? EditedSceneRoot(World world) => world.Scene.Tree.CurrentScene ?? base.EditedSceneRoot(world);
    public override string? ScenePath(World world) => world.Scene.Tree.CurrentScene?.SceneFilePath ?? base.ScenePath(world);

    public override bool SaveScene(World world, string? path, out string message)
    {
        var root = world.Scene.Tree.CurrentScene;
        if (root == null)
            return base.SaveScene(world, path, out message);
        try
        {
            SceneFiles.Save(root, path != null ? ProjectPaths.Canonical(path) : null);
            message = $"Saved {root.SceneFilePath}";
            return true;
        }
        catch (Exception e) { message = $"Save failed: {e.Message}"; return false; }
    }

    public override SimObject? InstanceScene(World world, string path, SimObject parent, out string message)
    {
        if (IsStandard && (path.EndsWith(".glb", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".gltf", StringComparison.OrdinalIgnoreCase)))
        {
            // a model node of the scene: saved as { "model": "res://…" }, its children rebuilt from the file on load
            try
            {
                var res = ProjectPaths.Canonical(path);
                var node = GlbLoader.Load(ProjectPaths.ToFilePath(res), NodeIds.For(world));
                node.Source = res;
                node.SourceKind = AssetKind.Model;
                node.Name = parent.UniqueChildName(Path.GetFileNameWithoutExtension(path));
                SceneFiles.AddNode(parent, node);
                if (Gfx.Ctx != null && !node.IsLoaded && parent.IsLoaded)
                    node.Load();
                message = $"Added model {res} as {node.Name}";
                return node;
            }
            catch (Exception e) { message = $"Model failed: {e.Message}"; return null; }
        }
        if (!IsStandard || !path.EndsWith(".scene.json", StringComparison.OrdinalIgnoreCase) && !path.EndsWith(".prefab.json", StringComparison.OrdinalIgnoreCase))
            return base.InstanceScene(world, path, parent, out message);
        try
        {
            var inst = SceneFiles.AddInstance(parent, ProjectPaths.Canonical(path));
            message = $"Instanced {inst.SceneFilePath} as {inst.Name}";
            return inst;
        }
        catch (Exception e) { message = $"Instance failed: {e.Message}"; return null; }
    }

    public override void AddOwnedNode(SimObject parent, SimObject node)
    {
        if (IsStandard && (SceneFiles.SceneRootOf(parent) != null || parent.Tree?.CurrentScene == parent))
            SceneFiles.AddNode(parent, node);
        else
            parent.AddChild(node);
    }

    public override void MarkDirty(SimObject node)
    {
        EditVersion++;
        if (SceneFiles.SceneRootOf(node) != null)
            SceneFiles.MarkDirty(node);
    }

    public override bool IsDirty(World world) => world.Scene.Tree.CurrentScene is { } cs && SceneFiles.IsDirty(cs);

    // ── project ──────────────────────────────────────────────────────────────

    public override ProjectInfo? Project(string? root)
    {
        var info = base.Project(root ?? global::BdvEngine.Project.Root);
        if (info == null || !global::BdvEngine.Project.IsLoaded)
            return info;
        var s = global::BdvEngine.Project.Settings;
        info.Name ??= s.Name;
        info.MainScene ??= s.MainScene;
        info.Environment ??= s.Environment;
        return info;
    }

    public override IReadOnlyList<TemplateInfo> Templates()
    {
        var list = new List<TemplateInfo>();
        if (SceneTemplate.ForRunningGame() is { } gameScene)
            list.Add(gameScene);
        var dir = EditorTemplates.ToolsTemplateDir();
        string ns = EditorTemplates.ProjectNamespace();
        if (dir != null)
        {
            var files = Path.Combine(dir, "files");
            if (File.Exists(Path.Combine(files, "script.cs")))
                list.Add(new TemplateInfo("script", "Script (NodeScript)", ".cs", "NewScript", "scripts",
                    n => File.ReadAllText(Path.Combine(files, "script.cs")).Replace("__CLASS__", EditorTemplates.Identifier(n)).Replace("__NS__", ns)));
            // TypeScript variants (docs/PROJECTS.md "Scripts in TypeScript"): the class lands in the project's root namespace
            if (File.Exists(Path.Combine(files, "script.ts")))
                list.Add(new TemplateInfo("script-ts", "Script (NodeScript, TypeScript)", ".ts", "NewScript", "scripts",
                    n => File.ReadAllText(Path.Combine(files, "script.ts")).Replace("__CLASS__", EditorTemplates.Identifier(n))));
            if (File.Exists(Path.Combine(files, "resource.cs")))
                list.Add(new TemplateInfo("resource-type", "Resource type (data class)", ".cs", "NewData", "scripts",
                    n => File.ReadAllText(Path.Combine(files, "resource.cs")).Replace("__CLASS__", EditorTemplates.Identifier(n)).Replace("__NS__", ns)));
            if (File.Exists(Path.Combine(files, "resource.ts")))
                list.Add(new TemplateInfo("resource-type-ts", "Resource type (data class, TypeScript)", ".ts", "NewData", "scripts",
                    n => File.ReadAllText(Path.Combine(files, "resource.ts")).Replace("__CLASS__", EditorTemplates.Identifier(n))));
            if (File.Exists(Path.Combine(files, "scene.scene.json")))
                list.Add(new TemplateInfo("scene", "Scene", ".scene.json", "new_scene", "scenes",
                    n => File.ReadAllText(Path.Combine(files, "scene.scene.json")).Replace("__SCRIPT__", "").Replace("__CLASS__", EditorTemplates.Identifier(n))));
        }
        // a .res.json for each of the project's own Resource types ("EnemyStats resource…")
        if (IsStandard)
            foreach (var rt in ClassDB.ResourceTypes.Where(t => t.Assembly != typeof(SimObject).Assembly).OrderBy(t => t.Name))
                list.Add(EditorTemplates.DataResource(rt));
        foreach (var t in EditorTemplates.Defaults)
            if (!list.Any(x => x.Kind == t.Kind || (t.Kind == "script" && x.Kind == "script")))
                list.Add(t);
        return list;
    }
}
