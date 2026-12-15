using System.Text.Json;
using System.Text.Json.Nodes;

namespace BdvEngine;

public static partial class SceneSerializer
{
    // ── contexts ─────────────────────────────────────────────────────────────────────────────

    internal sealed class WriteContext
    {
        public required SimObject SceneRoot;
        /// <summary>Write only nodes owned by <see cref="SceneRoot"/> (standard save) — runtime-spawned nodes stay out.</summary>
        public bool OwnedOnly;
        /// <summary>Write default values too (transform, all exports) — the form instance diffs compare.</summary>
        public bool Full;
        /// <summary>Standard save: every node with a scene file under the root is an instance reference.</summary>
        public bool Standard;
    }

    internal sealed class LoadContext
    {
        public required SimObject Owner;
        public LoadContext? Outer;
        public readonly List<(NodeScript Script, ExportInfo Export, string Path)> NodeRefs = new();
    }

    [ThreadStatic] private static WriteContext? _write;
    [ThreadStatic] private static LoadContext? _load;
    private static readonly Dictionary<string, string> _textureSpelling = new(StringComparer.Ordinal);

    private static bool IsWritten(SimObject o) => _write is not { OwnedOnly: true } w || ReferenceEquals(o, w.SceneRoot) || ReferenceEquals(o.Owner, w.SceneRoot);

    internal static WriteContext? CurrentWrite
    {
        get => _write; set => _write = value;
    }

    /// <summary>A standard scene file for <paramref name="root"/> (the current write context must be set).</summary>
    internal static string WriteStandardScene(SimObject root, WorldEnvironment? env)
    {
        var materials = new SortedDictionary<string, Material>(StringComparer.Ordinal);
        CollectMaterials(root, materials);
        using var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            w.WriteNumber("version", Version);
            WriteSceneRootKeys(w, root, legacy: false);
            WriteNodeBodyComponents(w, root);
            if (root.SceneInfo?.EnvironmentPath is { } envPath)
                w.WriteString("environment", envPath);
            else if (root.SceneInfo?.InlineEnvironment == true && env != null)
                WriteEnvironment(w, env);
            if (materials.Count > 0)
            {
                w.WriteStartArray("materials");
                foreach (var m in materials.Values)
                    WriteMaterial(w, m);
                w.WriteEndArray();
            }
            WriteChildren(w, root, "nodes");
            WriteConnections(w, root);
            w.WriteEndObject();
        }
        return JsonFormat.Pretty(System.Text.Encoding.UTF8.GetString(buffer.ToArray()));
    }

    /// <summary>Rebuild an instance node from its scene-file JSON, owned by <paramref name="owner"/>'s scene.</summary>
    internal static SimObject ReadInstanceFromJson(JsonElement e, Func<int> nextId, SimObject? owner)
    {
        var prev = _load;
        var ctx = owner != null ? new LoadContext { Owner = owner, Outer = prev } : null;
        _load = ctx;
        try
        {
            var name = e.TryGetProperty("name", out var n) ? n.GetString() ?? "node" : "node";
            var node = ReadInstanceNode(e, e.GetProperty("scene").GetString()!, name, nextId);
            if (ctx != null)
                ResolveNodeRefs(ctx);
            return node;
        }
        finally { _load = prev; }
    }

    private static bool IsInstanceNode(SimObject o)
        => o.SceneFilePath != null && !ReferenceEquals(o, _write?.SceneRoot)
           && (_write?.Standard == true || o.SceneInfo?.IsInstance == true);

    /// <summary>Nodes inside an instance that belong to the scene being saved, not to the instance's source:
    /// owned by the outer scene (standard), or by nobody (classic saves keep everything).</summary>
    private static bool IsExtraOf(SimObject n, SimObject instance)
        => ReferenceEquals(n.Owner, instance.Owner) || (n.Owner == null && _write is not { OwnedOnly: true });

    internal static void ReadEnvironmentPublic(JsonElement e, WorldEnvironment env) => ReadEnvironment(e, env);

    private static void EnsureMaterialResource(string material)
    {
        if (material.StartsWith("res://", StringComparison.Ordinal) && !MaterialManager.TryPeek(material, out _))
        {
            try
            {
                Resources.Load<Material>(material);
            }
            catch (Exception e) { Console.Error.WriteLine($"[scene] material {material}: {e.Message}"); }
        }
    }

    // ── write: standard keys ─────────────────────────────────────────────────────────────────

    /// <summary>Root keys of a scene file (name, transform, standard node keys, scripts). <paramref name="legacy"/>:
    /// a classic level save, which only writes what the root actually has (byte-stable for plain level files).</summary>
    private static void WriteSceneRootKeys(Utf8JsonWriter w, SimObject root, bool legacy)
    {
        if (!legacy || root.SceneInfo?.ExplicitName == true)
            w.WriteString("name", root.Name);
        if (!legacy || _write?.Full == true)
            WriteTransform(w, root.Transform);
        else if (root.Transform.Position != System.Numerics.Vector3.Zero || root.Transform.Rotation != System.Numerics.Vector3.Zero
                 || root.Transform.Scale != System.Numerics.Vector3.One || root.Transform.UseOrientation)
            WriteTransform(w, root.Transform);
        WriteStandardNodeKeys(w, root);
        WriteScripts(w, root);
    }

    private static void WriteStandardNodeKeys(Utf8JsonWriter w, SimObject o)
    {
        bool full = _write?.Full == true;
        if (!o.Visible || full)
            w.WriteBoolean("visible", o.Visible);
        if (o.ProcessMode != ProcessMode.Inherit)
            w.WriteString("processMode", o.ProcessMode.ToString());
        if (o.UniqueNameInOwner)
            w.WriteBoolean("unique", true);
        if (o.PersistentGroups.Count > 0)
        {
            w.WriteStartArray("groups");
            foreach (var g in o.PersistentGroups.OrderBy(x => x, StringComparer.Ordinal))
                w.WriteStringValue(g);
            w.WriteEndArray();
        }
    }

    private static void WriteScripts(Utf8JsonWriter w, SimObject o)
    {
        var scripts = o.Scripts;
        if (scripts.Count == 0)
            return;
        if (scripts.Count == 1)
        {
            w.WritePropertyName("script");
            ScriptToJson(scripts[0], o, _write?.Full == true).WriteTo(w);
            return;
        }
        w.WriteStartArray("scripts");
        foreach (var s in scripts)
            ScriptToJson(s, o, _write?.Full == true).WriteTo(w);
        w.WriteEndArray();
    }

    /// <summary><c>{ "type": "Player", "speed": 8 }</c> — the type plus exports that differ from the code defaults
    /// (all of them when <paramref name="full"/>), alphabetical.</summary>
    public static JsonObject ScriptToJson(NodeScript s, SimObject node, bool full = false)
    {
        var o = new JsonObject { ["type"] = ClassDB.NameOf(s.GetType()) };
        foreach (var e in ClassDB.ExportsOf(s.GetType()).OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            if (e.Kind == ExportKind.Node && s.PendingNodeRefs != null && s.PendingNodeRefs.TryGetValue(e.Name, out var pending) && e.GetValue(s) == null)
            {
                o[e.Key] = pending;
                continue;
            }
            if (!full && e.IsDefault(s))
                continue;
            var j = ExportJson.ToJson(e.GetValue(s), e.Type, node);
            if (j != null || full)
                o[e.Key] = j;
        }
        return o;
    }

    private static void WriteConnections(Utf8JsonWriter w, SimObject root)
    {
        var list = SceneFiles.ConnectionRecords(root);
        if (list.Count == 0)
            return;
        w.WriteStartArray("connections");
        foreach (var c in list)
            c.ToJson().WriteTo(w);
        w.WriteEndArray();
    }

    // ── write: instances (reference + overrides) ─────────────────────────────────────────────

    private static void WriteInstanceNode(Utf8JsonWriter w, SimObject o) => InstanceToJson(o).WriteTo(w);

    /// <summary>An instance node as a scene file stores it: <c>name</c>, <c>scene</c>, the root keys that differ from
    /// the source scene, <c>overrides</c> (per relative path, only changed keys) and <c>children</c> (nodes the
    /// containing scene added under the instance root; deeper ones go in their path's override entry).</summary>
    internal static JsonObject InstanceToJson(SimObject inst)
    {
        var ps = PackedScene.Load(inst.SceneFilePath!);
        var outer = _write;
        var result = new JsonObject { ["name"] = inst.Name, ["scene"] = inst.SceneFilePath };
        var overrides = new JsonObject();

        JsonObject live;
        try
        {
            live = SerializeSceneFull(inst);
        }
        finally { _write = outer; }
        var pristine = ps.PristineFull();
        DiffNode(live, pristine, "", result, overrides);

        // nodes the containing scene added inside the instance
        var extras = new List<(string ParentPath, SimObject Node)>();
        CollectExtras(inst, inst, extras);
        foreach (var (parentPath, node) in extras)
        {
            var json = NodeToJsonNode(node);
            JsonObject target = parentPath == "" ? result : (JsonObject)(overrides[parentPath] ??= new JsonObject());
            var arr = (JsonArray)(target["children"] ??= new JsonArray());
            arr.Add(json);
        }

        if (overrides.Count > 0)
        {
            // keep "children" last in the result
            var kids = result["children"];
            if (kids != null)
                result.Remove("children");
            result["overrides"] = overrides;
            if (kids != null)
                result["children"] = kids;
        }
        return result;
    }

    private static void CollectExtras(SimObject inst, SimObject n, List<(string, SimObject)> into)
    {
        foreach (var c in n.Children)
        {
            if (IsExtraOf(c, inst))
                into.Add((RelPath(inst, n), c));
            else
                CollectExtras(inst, c, into);
        }
    }

    private static string RelPath(SimObject root, SimObject n)
    {
        if (ReferenceEquals(root, n))
            return "";
        var p = root.GetPathTo(n);
        return p == "." || p == null ? "" : p;
    }

    private static JsonNode NodeToJsonNode(SimObject n)
    {
        using var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer))
            WriteNode(w, n);
        return JsonNode.Parse(buffer.ToArray())!;
    }

    /// <summary>A scene root serialised in full (defaults included, owned nodes only) — what overrides diff against.</summary>
    internal static JsonObject SerializeSceneFull(SimObject root)
    {
        var prev = _write;
        _write = new WriteContext { SceneRoot = root, OwnedOnly = true, Full = true, Standard = true };
        try
        {
            using var buffer = new MemoryStream();
            using (var w = new Utf8JsonWriter(buffer))
            {
                w.WriteStartObject();
                WriteSceneRootKeys(w, root, legacy: false);
                WriteNodeBodyComponents(w, root);
                WriteChildren(w, root, "nodes");
                w.WriteEndObject();
            }
            return JsonNode.Parse(buffer.ToArray())!.AsObject();
        }
        finally { _write = prev; }
    }

    /// <summary>Mesh/light/collider/components of a scene ROOT (a scene whose root is itself a mesh, Godot-style).</summary>
    private static void WriteNodeBodyComponents(Utf8JsonWriter w, SimObject o)
    {
        foreach (var c in o.Components)
        {
            switch (c)
            {
                case MeshComponent mc:
                    if (WriteMeshSpec(w, mc.Mesh, o.Name))
                        w.WriteString("material", mc.Material.Name);
                    break;
                case LightComponent lc:
                    w.WriteStartObject("light");
                    w.WriteString("type", lc.Type.ToString());
                    w.WriteString("color", SceneJson.ToHex(lc.Color));
                    w.WriteNumber("intensity", lc.Intensity);
                    if (lc.Type == LightType.Point)
                        w.WriteNumber("range", lc.Range);
                    else
                        SceneJson.WriteVec3(w, "direction", lc.Direction);
                    w.WriteEndObject();
                    break;
                case LodComponent lod:
                    WriteLod(w, lod, o.Name);
                    break;
                case BillboardComponent bc:
                    w.WriteStartObject("billboard");
                    w.WriteString("material", bc.Material.Name);
                    w.WriteNumber("width", bc.Width);
                    w.WriteNumber("height", bc.Height);
                    if (bc.Offset != System.Numerics.Vector3.Zero)
                        SceneJson.WriteVec3(w, "offset", bc.Offset);
                    w.WriteEndObject();
                    break;
            }
        }
        WriteColliders(w, o);
        WriteGenericMembers(w, o);
    }

    private static readonly HashSet<string> _structuralKeys = new(StringComparer.Ordinal)
        { "name", "nodes", "children", "version", "materials", "connections", "environment", "type" };

    private static void DiffNode(JsonObject live, JsonObject src, string path, JsonObject rootOut, JsonObject overrides)
    {
        JsonObject? target = path == "" ? rootOut : null;
        JsonObject T() => target ??= (JsonObject)(overrides[path] ??= new JsonObject());

        var keys = live.Select(kv => kv.Key).Concat(src.Select(kv => kv.Key)).Distinct().ToList();
        foreach (var key in keys)
        {
            if (_structuralKeys.Contains(key) || (key == "scene" && path == ""))
                continue;
            var a = live[key];
            var b = src[key];
            if (JsonNode.DeepEquals(a, b))
                continue;
            if (key == "script" && a is JsonObject sa && b is JsonObject sb && JsonNode.DeepEquals(sa["type"], sb["type"]))
            {
                var sub = new JsonObject();
                foreach (var ek in sa.Select(kv => kv.Key).Concat(sb.Select(kv => kv.Key)).Distinct())
                    if (ek != "type" && !JsonNode.DeepEquals(sa[ek], sb[ek]))
                        sub[ek] = sa[ek]?.DeepClone();
                if (sub.Count > 0)
                    T()["script"] = sub;
                continue;
            }
            T()[key] = a?.DeepClone();
        }

        // recurse into children by name
        var liveKids = Kids(live);
        var srcKids = Kids(src);
        if (liveKids == null || srcKids == null)
            return;
        var srcByName = IndexByName(srcKids);
        foreach (var (seg, child) in IndexByName(liveKids))
            if (srcByName.TryGetValue(seg, out var sc) && child is JsonObject lo && sc is JsonObject so)
                DiffNode(lo, so, path == "" ? seg : path + "/" + seg, rootOut, overrides);
    }

    private static JsonArray? Kids(JsonObject n) => (n["nodes"] ?? n["children"]) as JsonArray;

    private static Dictionary<string, JsonNode?> IndexByName(JsonArray arr)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var c in arr)
        {
            var nm = JsonNum.Str(c?["name"]) ?? "node";
            counts[nm] = counts.GetValueOrDefault(nm) + 1;
        }
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        var result = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
        foreach (var c in arr)
        {
            var nm = JsonNum.Str(c?["name"]) ?? "node";
            int i = seen.GetValueOrDefault(nm);
            seen[nm] = i + 1;
            result[counts[nm] > 1 ? $"{nm}[{i}]" : nm] = c;
        }
        return result;
    }

    private static void CollectOverrideMaterials(SimObject inst, IDictionary<string, Material> into)
    {
        // A material named by an override (or an added child) must be declared by this file.
        var json = InstanceToJson(inst);
        foreach (var name in MaterialNames(json))
            if (!name.StartsWith("res://", StringComparison.Ordinal) && MaterialManager.TryPeek(name, out var m))
                into[name] = m;
    }

    private static IEnumerable<string> MaterialNames(JsonNode? n)
    {
        switch (n)
        {
            case JsonObject o:
                foreach (var (k, v) in o)
                {
                    if (k == "material" && JsonNum.Str(v) is { } s)
                        yield return s;
                    foreach (var x in MaterialNames(v))
                        yield return x;
                }
                break;
            case JsonArray a:
                foreach (var v in a)
                foreach (var x in MaterialNames(v))
                    yield return x;
                break;
        }
    }

    // ── read: standard keys ──────────────────────────────────────────────────────────────────

    private static void ReadStandardNodeKeys(JsonElement e, SimObject obj)
    {
        if (e.TryGetProperty("visible", out var vis) && vis.ValueKind is JsonValueKind.True or JsonValueKind.False)
            obj.Visible = vis.GetBoolean();
        if (e.TryGetProperty("processMode", out var pm) && pm.ValueKind == JsonValueKind.String
            && Enum.TryParse<ProcessMode>(pm.GetString(), true, out var mode))
            obj.ProcessMode = mode;
        if (e.TryGetProperty("unique", out var un) && un.ValueKind == JsonValueKind.True)
            obj.UniqueNameInOwner = true;
        if (e.TryGetProperty("groups", out var gr) && gr.ValueKind == JsonValueKind.Array)
            foreach (var g in gr.EnumerateArray())
                if (g.ValueKind == JsonValueKind.String)
                    obj.AddToGroup(g.GetString()!, persistent: true);
    }

    private static void ReadScripts(JsonElement e, SimObject obj)
    {
        if (e.TryGetProperty("script", out var one))
            TryAdd(() => ReadScript(one, obj), obj.Name, "script");
        if (e.TryGetProperty("scripts", out var many) && many.ValueKind == JsonValueKind.Array)
            foreach (var s in many.EnumerateArray())
                TryAdd(() => ReadScript(s, obj), obj.Name, "script");
    }

    private static void ReadScript(JsonElement e, SimObject obj)
    {
        string? type = e.ValueKind == JsonValueKind.String ? e.GetString()
                     : e.ValueKind == JsonValueKind.Object && e.TryGetProperty("type", out var t) ? t.GetString() : null;
        if (string.IsNullOrEmpty(type))
            throw new InvalidDataException("script without a \"type\"");
        var script = ClassDB.CreateScript(type);
        if (e.ValueKind == JsonValueKind.Object)
            ApplyScriptJson(script, JsonNode.Parse(e.GetRawText())!.AsObject(), obj.Name);
        obj.AddScript(script);
    }

    /// <summary>Apply export values from a script object (<c>{"type":..., "speed": 8}</c>) to a script. Node
    /// references are queued and resolved when the scene is assembled.</summary>
    internal static void ApplyScriptJson(NodeScript script, JsonObject json, string where)
    {
        var type = script.GetType();
        foreach (var (key, val) in json)
        {
            if (key == "type")
                continue;
            var ex = ClassDB.FindExport(type, key);
            if (ex == null)
            {
                Console.Error.WriteLine($"[scene] node '{where}': '{key}' is not an [Export] of {type.Name} " +
                                        $"(exports: {string.Join(", ", ClassDB.ExportsOf(type).Select(x => x.Key))}); ignored.");
                continue;
            }
            var ctx = _load;
            var value = ExportJson.FromJson(val, ex.Type, ex.GetValue(script), path =>
            {
                if (ctx != null)
                    ctx.NodeRefs.Add((script, ex, path));
                else
                    Console.Error.WriteLine($"[scene] {type.Name}.{ex.Name}: node reference '{path}' outside a scene load; not resolved.");
            });
            ex.SetValue(script, value);
        }
    }

    // ── read: scene roots and instances ──────────────────────────────────────────────────────

    /// <summary>Build a scene's root node from a scene-file object: name, root keys, materials, nodes, then node
    /// references and connections. The root is detached; the caller adds it to the tree.</summary>
    internal static SimObject BuildSceneRoot(JsonElement root, string defaultName, string? path, Func<int> nextId,
                                             bool isInstance, string? nameOverride = null)
    {
        bool explicitName = root.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String;
        var node = new SimObject(nextId(), nameOverride ?? (explicitName ? nameEl.GetString()! : defaultName));
        node.SceneFilePath = path;
        node.SceneInfo = new SceneFileInfo
        {
            Path = path,
            IsInstance = isInstance,
            ExplicitName = explicitName,
            EnvironmentPath = root.TryGetProperty("environment", out var env) && env.ValueKind == JsonValueKind.String ? env.GetString() : null,
            InlineEnvironment = env.ValueKind == JsonValueKind.Object,
        };

        if (root.TryGetProperty("materials", out var matsEl) && matsEl.ValueKind == JsonValueKind.Array)
            foreach (var m in matsEl.EnumerateArray())
                ReadMaterial(m);

        var prev = _load;
        var ctx = new LoadContext { Owner = node, Outer = prev };
        _load = ctx;
        try
        {
            // The root carries node keys too (a scene's root can be a mesh, hold a script…); children are "nodes"
            // (scene files) or "children" (a node lifted out of another file / a .prefab.json node).
            string kidsKey = root.TryGetProperty("nodes", out _) ? "nodes" : "children";
            ReadNodeBody(root, node, node.Name, nextId, kidsKey);
        }
        finally { _load = prev; }

        ResolveNodeRefs(ctx);
        if (root.TryGetProperty("connections", out var conns) && conns.ValueKind == JsonValueKind.Array)
            WireConnections(node, JsonNode.Parse(conns.GetRawText())!.AsArray());
        return node;
    }

    private static void ResolveNodeRefs(LoadContext ctx)
    {
        foreach (var (script, ex, rawPath) in ctx.NodeRefs)
        {
            // array elements arrive as "index:path"
            int? index = null;
            var path = rawPath;
            int colon = rawPath.IndexOf(':');
            if (ex.Kind == ExportKind.Array && colon > 0 && int.TryParse(rawPath[..colon], out var ix))
            {
                index = ix;
                path = rawPath[(colon + 1)..];
            }
            var from = script.Node;
            var elemType = index != null ? ex.ElementType! : ex.Type;
            var value = ExportJson.ResolveNode(from, path, elemType);
            if (value == null && path.StartsWith('/'))
            {
                // absolute path: resolvable once the scene is in the tree
                var (s, e, p, i) = (script, ex, path, index);
                // remembered on the script until resolved, so a save before then still writes the path
                if (i == null)
                    (s.PendingNodeRefs ??= new Dictionary<string, string>(StringComparer.Ordinal))[e.Name] = p;
                SceneTree.DeferUntilInTree(from, _ => { s.PendingNodeRefs?.Remove(e.Name); AssignNodeRef(s, e, p, i); });
                continue;
            }
            if (value == null)
            {
                Console.Error.WriteLine($"[scene] {script.GetType().Name}.{ex.Name} on '{from.Name}': node '{path}' not found.");
                continue;
            }
            AssignRef(script, ex, value, index);
        }
    }

    private static void AssignNodeRef(NodeScript s, ExportInfo e, string path, int? index)
    {
        var v = ExportJson.ResolveNode(s.Node, path, index != null ? e.ElementType! : e.Type);
        if (v == null)
            Console.Error.WriteLine($"[scene] {s.GetType().Name}.{e.Name}: node '{path}' not found.");
        else
            AssignRef(s, e, v, index);
    }

    private static void AssignRef(NodeScript script, ExportInfo ex, object value, int? index)
    {
        if (index == null)
        {
            ex.SetValue(script, value);
            return;
        }
        if (ex.GetValue(script) is System.Collections.IList list && index < list.Count)
            list[index.Value] = value;
    }

    private static void WireConnections(SimObject root, JsonArray conns)
    {
        foreach (var c in conns)
        {
            if (c is not JsonObject o)
                continue;
            var rec = ConnectionRecord.FromJson(o);
            if (rec == null)
            {
                Console.Error.WriteLine($"[scene] {root.Name}: malformed connection {o.ToJsonString()}");
                continue;
            }
            var from = root.GetNodeOrNull(rec.From);
            var to = root.GetNodeOrNull(rec.To);
            if (from == null || to == null)
            {
                if (rec.From.StartsWith('/') || rec.To.StartsWith('/'))
                {
                    // wired when the scene enters the tree; until then it is kept for saves
                    var info = root.SceneInfo!;
                    info.PendingConnections.Add(rec);
                    SceneTree.DeferUntilInTree(root, r => { info.PendingConnections.Remove(rec); rec.Wire(r); });
                    continue;
                }
                Console.Error.WriteLine($"[scene] {root.Name}: connection {rec}: node '{(from == null ? rec.From : rec.To)}' not found.");
                continue;
            }
            rec.Wire(root);
        }
    }

    private static SimObject ReadInstanceNode(JsonElement e, string scenePath, string name, Func<int> nextId)
    {
        var instJson = JsonNode.Parse(e.GetRawText())!.AsObject();
        var outer = _load;
        var ps = PackedScene.Load(scenePath);
        var node = ps.BuildInstance(instJson, name, nextId);
        node.Owner = outer?.Owner;
        node.SceneInfo!.LoadedInstanceJson = instJson;

        // nodes the containing scene added inside the instance: owned by the containing scene
        if (instJson["children"] is JsonArray extras)
            foreach (var x in extras)
                AddExtra(node, node, x, nextId);
        if (instJson["overrides"] is JsonObject ov)
            foreach (var (path, entry) in ov)
                if (entry?["children"] is JsonArray deeper)
                {
                    var parent = node.GetNodeOrNull(path);
                    if (parent == null)
                    {
                        Console.Error.WriteLine($"[scene] instance '{name}': override path '{path}' not found in {scenePath}.");
                        continue;
                    }
                    foreach (var x in deeper)
                        AddExtra(node, parent, x, nextId);
                }
        return node;
    }

    private static void AddExtra(SimObject inst, SimObject parent, JsonNode? x, Func<int> nextId)
    {
        if (x == null)
            return;
        using var doc = JsonDocument.Parse(x.ToJsonString());
        parent.AddChild(ReadNode(doc.RootElement, nextId));
    }

    /// <summary>Merge an instance node's root keys and <c>overrides</c> into a copy of its source scene's JSON
    /// (the "children" of override entries are attached after the build).</summary>
    internal static void ApplyInstanceOverrides(JsonObject src, JsonObject inst)
    {
        foreach (var (k, v) in inst.ToList())
        {
            if (k is "name" or "scene" or "overrides" or "children")
                continue;
            MergeKey(src, k, v);
        }
        if (inst["overrides"] is not JsonObject ov)
            return;
        foreach (var (path, entry) in ov)
        {
            if (entry is not JsonObject eo)
                continue;
            var (target, rest) = FindNodeJson(src, path);
            if (target == null)
            {
                Console.Error.WriteLine($"[scene] override path '{path}' not found in the instanced scene; ignored.");
                continue;
            }
            if (rest != null)
            {
                // the path continues inside a nested instance: becomes that instance's own override
                var nested = (JsonObject)(target["overrides"] ??= new JsonObject());
                var slot = (JsonObject)(nested[rest] ??= new JsonObject());
                foreach (var (k, v) in eo)
                if (k != "children")
                    MergeKey(slot, k, v);
                continue;
            }
            foreach (var (k, v) in eo)
            if (k != "children")
                MergeKey(target, k, v);
        }
    }

    private static void MergeKey(JsonObject target, string key, JsonNode? value)
    {
        if (value == null)
        {
            target.Remove(key);
            return;
        }
        if (key == "script" && value is JsonObject vo)
        {
            var cur = target["script"];
            if (cur is JsonValue sv && JsonNum.Str(sv) is { } typeName)
                target["script"] = cur = new JsonObject { ["type"] = typeName };
            if (cur is JsonObject co && (vo["type"] == null || JsonNode.DeepEquals(vo["type"], co["type"])))
            {
                foreach (var (ek, ev) in vo)
                {
                    if (ek == "type")
                        continue;
                    if (ev == null)
                        co.Remove(ek);
                    else
                        co[ek] = ev.DeepClone();
                }
                return;
            }
        }
        target[key] = value.DeepClone();
    }

    private static (JsonObject? Node, string? Remainder) FindNodeJson(JsonObject root, string path)
    {
        var segs = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        JsonObject cur = root;
        for (int i = 0; i < segs.Length; i++)
        {
            var kids = Kids(cur);
            JsonObject? next = null;
            if (kids != null && IndexByName(kids).TryGetValue(segs[i], out var found))
                next = found as JsonObject;
            if (next == null)
            {
                if (cur["scene"] != null && !ReferenceEquals(cur, root))
                    return (cur, string.Join('/', segs[i..]));
                return (null, null);
            }
            cur = next;
        }
        return (cur, null);
    }
}

