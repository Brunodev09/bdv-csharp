using System.Globalization;
using System.Numerics;
using System.Text.Json;

namespace BdvEngine;

/// <summary>
/// Reads and writes a <c>.scene.json</c> — the level as data rather than as C# source.
///
/// <para>The point of this file is the loop it enables: a scene you can load, tune (in the
/// inspector or in a text editor), save, and reload without recompiling — and which an agent can
/// author directly. Procedural content (terrain, scatter) stays in code; what lands here is the
/// placed, named, tuned content. <see cref="Save"/> can bake a generated world into a file to
/// cross that line deliberately.</para>
///
/// <para><b>Format</b> (every field optional, defaults everywhere — the same shape rule as
/// <c>Gui/UiNode.cs</c>):</para>
/// <code>
/// {
///   "version": 1,
///   "environment": { "sky": "#1A1F2E", "ambient": "#474757",
///                    "sun": { "direction": {"x":-0.5,"y":-1,"z":-0.35}, "color": "#F2EDDB" } },
///   "materials": [ { "name": "bark", "shading": "Lit", "color": "#4A3524",
///                    "texture": "assets/bark.png", "metallic": 0, "roughness": 0.5,
///                    "doubleSided": false } ],
///   "nodes": [
///     { "name": "pine", "position": {"x":12,"y":0,"z":-8}, "scale": {"x":1,"y":1.4,"z":1},
///       "mesh": { "primitive": "cube" }, "material": "bark",
///       "behaviors": [ { "type": "rotation", "name": "spin", "rotation": {"x":0,"y":1,"z":0} } ],
///       "children": [ ... ] },
///     { "name": "hero",  "model": "assets/hero.glb", "position": {"x":0,"y":2,"z":0} },
///     { "name": "pine_7", "prefab": "prefabs/pine.prefab.json", "position": {"x":15,"y":0,"z":-3} },
///     { "name": "lamp",  "position": {"x":3,"y":4,"z":2},
///       "light": { "type": "Point", "color": "#FFFFFF", "intensity": 8, "range": 14 } },
///     { "name": "canopy", "lod": { "cullDistance": 200, "levels": [
///         { "mesh": {"primitive":"sphere","segments":24,"rings":16}, "material":"leaf", "within":25 },
///         { "mesh": {"primitive":"sphere","segments":5,"rings":4},   "material":"leaf", "within":150 } ] } },
///     { "name": "crate", "mesh": {"primitive":"cube"}, "material": "bark",
///       "collider": { "shape": "box", "size": {"x":1,"y":1,"z":1} } },
///     { "name": "pickup", "collider": { "shape": "sphere", "radius": 0.6, "isTrigger": true } },
///     { "name": "table", "colliders": [
///         { "shape": "box", "size": {"x":2,"y":0.1,"z":1}, "center": {"x":0,"y":1,"z":0} },
///         { "shape": "box", "size": {"x":0.1,"y":1,"z":0.1}, "center": {"x":-0.9,"y":0.5,"z":0.4} } ] }
///   ]
/// }
/// </code>
///
/// <para><b>Round-trip contract.</b> Load → save is lossless for everything the format covers, and
/// key order is fixed (fixed sequence for known keys, alphabetical for reflected component fields)
/// so a save you didn't edit produces no git diff. Float colours quantise to 8-bit hex on the
/// first save and are stable after that — see <see cref="SceneJson"/>.</para>
///
/// <para><b>Colliders.</b> <c>shape</c> is <c>box</c> (with <c>size</c>), <c>sphere</c> or
/// <c>capsule</c> (with <c>radius</c>, and <c>height</c> for the capsule). All three also take
/// <c>center</c>, <c>layer</c>, <c>isTrigger</c> and <c>enabled</c>; each is omitted from the file
/// at its default. Sizes are LOCAL and are multiplied by the node's scale, so a unit cube scaled
/// 40x needs <c>size</c> 1, not 40 — the same convention the collider classes use.
/// <see cref="TerrainCollider"/> is the exception: it wraps generated terrain, so it is attached in
/// code and skipped here with a warning.</para>
///
/// <para><b>Not covered</b> (deliberately, v1): per-instance prefab overrides beyond name and
/// transform, skinned/animated model state, custom shaders, oriented (rotated) box colliders — the
/// shape ignores node rotation, so a tilted ramp still needs a capsule or sphere — and any
/// component field whose type the reflection bridge doesn't support
/// (<see cref="SceneJson.IsSupported"/>). Unsupported components are skipped with a warning rather
/// than silently dropped.</para>
/// </summary>
public static partial class SceneSerializer
{
    public const int Version = 1;

    /// <summary>Primitive meshes are shared across every node with the same spec — 400 pines built
    /// from <c>{"primitive":"cube"}</c> get one GPU buffer, matching what hand-written scene code
    /// does by keeping a <c>_cube</c> field around.</summary>
    private static readonly Dictionary<string, Mesh> _meshCache = new();

    // ─────────────────────────────────────────────────────────────────────────
    //  Save
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>Write a scene file. <paramref name="root"/> scopes the save to one subtree (its
    /// children become the file's top-level nodes); null saves every node in the world.</summary>
    public static void Save(World world, string path, SimObject? root = null)
    {
        var scope = root ?? world.Scene.Root;
        var nodes = scope.Children;

        // Collect the materials actually referenced, so the file is self-contained.
        var materials = new SortedDictionary<string, Material>(StringComparer.Ordinal);
        foreach (var n in nodes)
            CollectMaterials(n, materials);

        using var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            w.WriteNumber("version", Version);
            // Standard keys of the scene root (name, script, groups…) — written only when the root has them, so a
            // plain level file round-trips byte for byte.
            if (root != null)
                WriteSceneRootKeys(w, root, legacy: true);

            if (root?.SceneInfo?.EnvironmentPath is { } envPath)
                w.WriteString("environment", envPath);
            else
                WriteEnvironment(w, world.Environment);

            w.WriteStartArray("materials");
            foreach (var m in materials.Values)
                WriteMaterial(w, m);
            w.WriteEndArray();

            w.WriteStartArray("nodes");
            foreach (var n in nodes)
                WriteNode(w, n);
            w.WriteEndArray();

            if (root != null)
                WriteConnections(w, root);

            w.WriteEndObject();
        }

        // Write via a temp file + move so a crash mid-write can't destroy the level.
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        var tmp = path + ".tmp";
        File.WriteAllBytes(tmp, buffer.ToArray());
        File.Move(tmp, path, overwrite: true);
        Console.WriteLine($"[scene] saved {path} ({nodes.Count} nodes, {materials.Count} materials)");
    }

    private static void CollectMaterials(SimObject o, IDictionary<string, Material> into)
    {
        if (!IsWritten(o))
            return;
        foreach (var c in o.Components)
        {
            if (c is MeshComponent mc)
                AddMaterial(into, mc.Material);
            else if (c is BillboardComponent bc)
                AddMaterial(into, bc.Material);
            else if (c is LodComponent lod)
                foreach (var lv in lod.Levels)
                    AddMaterial(into, lv.Material);
        }
        // A model node's children are regenerated from the .glb on load, so their materials
        // come back with them and don't belong in the scene file. A scene instance's come from its scene file
        // (plus whatever its overrides name).
        if (o.Source != null)
            return;
        if (IsInstanceNode(o))
        {
            CollectOverrideMaterials(o, into);
            return;
        }
        foreach (var ch in o.Children)
            CollectMaterials(ch, into);
    }

    /// <summary>Materials that are resources (<c>res://….material.json</c>) are referenced by path, never inlined.</summary>
    private static void AddMaterial(IDictionary<string, Material> into, Material m)
    {
        if (m.Name.StartsWith("res://", StringComparison.Ordinal))
            return;
        into[m.Name] = m;
    }

    private static void WriteEnvironment(Utf8JsonWriter w, WorldEnvironment env)
    {
        w.WriteStartObject("environment");
        w.WriteString("sky", SceneJson.ToHex(env.Sky));
        w.WriteString("ambient", SceneJson.ToHex(env.Ambient));
        w.WriteStartObject("sun");
        SceneJson.WriteVec3(w, "direction", env.Sun.Direction);
        w.WriteString("color", SceneJson.ToHex(env.Sun.Color));
        w.WriteEndObject();
        w.WriteEndObject();
    }

    internal static void WriteMaterialJson(Utf8JsonWriter w, Material m) => WriteMaterial(w, m);
    internal static void ReadMaterialJson(JsonElement e) => ReadMaterial(e);

    private static void WriteMaterial(Utf8JsonWriter w, Material m)
    {
        w.WriteStartObject();
        w.WriteString("name", m.Name);
        w.WriteString("shading", m.Shading.ToString());
        w.WriteString("color", SceneJson.ToHex(m.Color));
        // The shared 1x1 white texture is an implementation detail of flat colours, not an asset.
        if (!string.IsNullOrEmpty(m.DiffuseTextureName) && m.DiffuseTextureName != Materials3D.WhiteTexture)
            w.WriteString("texture", _textureSpelling.TryGetValue(m.DiffuseTextureName, out var spelled) ? spelled : m.DiffuseTextureName);
        if (m.Shading == MaterialShading.Pbr)
        {
            w.WriteNumber("metallic", m.Metallic);
            w.WriteNumber("roughness", m.Roughness);
        }
        if (m.DoubleSided)
            w.WriteBoolean("doubleSided", true);
        // Optional surface keys — each written only when it differs from a fresh material's value.
        if (m.Emissive != Vector3.Zero)
        {
            var e = m.Emissive;
            if (MathF.Max(e.X, MathF.Max(e.Y, e.Z)) > 1f)
                SceneJson.WriteVec3(w, "emissive", e);   // HDR keeps its floats
            else
                w.WriteString("emissive", SceneJson.ToHex(e));
        }
        if (m.Emissive != Vector3.Zero && m.EmissiveIntensity != 1f)
            w.WriteNumber("emissiveIntensity", m.EmissiveIntensity);
        if (m.Blend != (m.Color.A < 255 ? BlendMode.Alpha : BlendMode.Opaque))
            w.WriteString("blend", m.Blend.ToString());
        if (m.CastShadows != !m.IsTransparent)
            w.WriteBoolean("castShadows", m.CastShadows);
        if (!m.ReceiveShadows)
            w.WriteBoolean("receiveShadows", false);
        if (m.FlatShading)
            w.WriteBoolean("flatShading", true);
        if (m.UvScale != Vector2.One)
            SceneJson.WriteVec2(w, "uvScale", m.UvScale);
        w.WriteEndObject();
    }

    private static void WriteNode(Utf8JsonWriter w, SimObject o)
    {
        if (IsInstanceNode(o))
        {
            WriteInstanceNode(w, o);
            return;
        }

        w.WriteStartObject();
        w.WriteString("name", o.Name);

        WriteTransform(w, o.Transform);
        WriteStandardNodeKeys(w, o);

        if (o.Source != null)
        {
            // Asset node: reference the file; its children are rebuilt from that file on load.
            w.WriteString(o.SourceKind == AssetKind.Prefab ? "prefab" : "model", o.Source);
            WriteGenericMembers(w, o);
            w.WriteEndObject();
            return;
        }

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
                    if (lc.CastShadows)
                        w.WriteBoolean("castShadows", true);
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
                    if (bc.Offset != Vector3.Zero)
                        SceneJson.WriteVec3(w, "offset", bc.Offset);
                    w.WriteEndObject();
                    break;
            }
        }

        WriteColliders(w, o);
        WriteGenericMembers(w, o);
        WriteScripts(w, o);

        WriteChildren(w, o, "children");

        w.WriteEndObject();
    }

    private static void WriteTransform(Utf8JsonWriter w, Transform t)
    {
        bool full = _write?.Full == true;
        if (full || t.Position != Vector3.Zero)
            SceneJson.WriteVec3(w, "position", t.Position);
        if (t.UseOrientation)
        {
            var q = t.Orientation;
            SceneJson.WriteVec4(w, "quaternion", new Vector4(q.X, q.Y, q.Z, q.W));
        }
        else if (full || t.Rotation != Vector3.Zero)
            SceneJson.WriteVec3(w, "rotation", t.Rotation);
        if (full || t.Scale != Vector3.One)
            SceneJson.WriteVec3(w, "scale", t.Scale);
    }

    private static void WriteChildren(Utf8JsonWriter w, SimObject o, string key)
    {
        int count = 0;
        foreach (var ch in o.Children)
        if (IsWritten(ch))
            count++;
        if (count == 0)
            return;
        w.WriteStartArray(key);
        foreach (var ch in o.Children)
        if (IsWritten(ch))
            WriteNode(w, ch);
        w.WriteEndArray();
    }

    /// <summary>Detail levels, nearest first. Each carries its own mesh spec and material, so a
    /// far level can be a different material entirely (a flat impostor, say) rather than only a
    /// coarser mesh.</summary>
    private static void WriteLod(Utf8JsonWriter w, LodComponent lod, string node)
    {
        w.WriteStartObject("lod");
        if (lod.CullDistance > 0f)
            w.WriteNumber("cullDistance", lod.CullDistance);
        w.WriteNumber("hysteresis", lod.Hysteresis);
        w.WriteStartArray("levels");
        foreach (var lv in lod.Levels)
        {
            w.WriteStartObject();
            if (WriteMeshSpec(w, lv.Mesh, node, "mesh"))
                w.WriteString("material", lv.Material.Name);
            w.WriteNumber("within", lv.Within);
            w.WriteEndObject();
        }
        w.WriteEndArray();
        w.WriteEndObject();
    }

    /// <summary>
    /// Collision shapes. One node commonly carries several — a table is a top plus four legs, a
    /// character a hitbox plus a hurtbox — so a single shape writes <c>"collider"</c> and several
    /// write <c>"colliders"</c>. A one-element array in every file would be noise for the case
    /// that dominates.
    ///
    /// <para><see cref="TerrainCollider"/> is deliberately not written: it wraps a live
    /// <see cref="HeightmapTerrain"/>, which is generated in code. Referencing one by name would
    /// be inventing a terrain asset format on the side of this change.</para>
    /// </summary>
    private static void WriteColliders(Utf8JsonWriter w, SimObject o)
    {
        List<Collider>? shapes = null;
        foreach (var c in o.Components)
        {
            if (c is TerrainCollider)
            {
                WarnTerrainCollider(o.Name);
                continue;
            }
            if (c is Collider col)
                (shapes ??= new List<Collider>()).Add(col);
        }
        if (shapes == null)
            return;

        if (shapes.Count == 1)
        {
            w.WritePropertyName("collider");
            WriteColliderBody(w, shapes[0]);
            return;
        }
        w.WriteStartArray("colliders");
        foreach (var c in shapes)
            WriteColliderBody(w, c);
        w.WriteEndArray();
    }

    private static void WriteColliderBody(Utf8JsonWriter w, Collider c)
    {
        w.WriteStartObject();
        switch (c)
        {
            case BoxCollider b:
                w.WriteString("shape", "box");
                SceneJson.WriteVec3(w, "size", b.Size);
                break;
            case SphereCollider sp:
                w.WriteString("shape", "sphere");
                w.WriteNumber("radius", sp.Radius);
                break;
            case CapsuleCollider cap:
                w.WriteString("shape", "capsule");
                w.WriteNumber("radius", cap.Radius);
                w.WriteNumber("height", cap.Height);
                break;
        }
        // Defaults stay out of the file, so a scene of plain solid boxes reads as geometry rather
        // than as a wall of layer/trigger/enabled noise.
        if (c.Center != Vector3.Zero)
            SceneJson.WriteVec3(w, "center", c.Center);
        if (c.Layer != 1)
            w.WriteNumber("layer", c.Layer);
        if (c.IsTrigger)
            w.WriteBoolean("isTrigger", true);
        if (!c.Enabled)
            w.WriteBoolean("enabled", false);
        if (c.Dynamic && c.Owner?.GetComponent<CharacterController>() == null)
            w.WriteBoolean("dynamic", true);
        w.WriteEndObject();
    }

    /// <summary>Components and behaviors that go through the builder registry — written from their
    /// live public fields (union of the data bag and the object, live values winning).</summary>
    private static void WriteGenericMembers(Utf8JsonWriter w, SimObject o)
    {
        var comps = o.Components.Where(c => ComponentManager.TryGetTypeName(c, out _)).ToList();
        if (comps.Count > 0)
        {
            w.WriteStartArray("components");
            foreach (var c in comps)
            {
                ComponentManager.TryGetTypeName(c, out var type);
                WriteMember(w, type, c.Name, (c as BaseComponent)?.Data, c);
            }
            w.WriteEndArray();
        }

        var behs = o.Behaviors.Where(b => BehaviorManager.TryGetTypeName(b, out _)).ToList();
        if (behs.Count > 0)
        {
            w.WriteStartArray("behaviors");
            foreach (var b in behs)
            {
                BehaviorManager.TryGetTypeName(b, out var type);
                WriteMember(w, type, b.Name, (b as BaseBehavior)?.Data, b);
            }
            w.WriteEndArray();
        }

        // Warn once per type about anything we'd silently drop, rather than losing it quietly.
        foreach (var c in o.Components)
            if (c is not MeshComponent && c is not LightComponent && c is not BillboardComponent
                && c is not LodComponent && c is not SkinnedMeshComponent && c is not Collider
                && !ComponentManager.TryGetTypeName(c, out _))
                WarnUnserialisable(c.GetType(), "component");
        foreach (var b in o.Behaviors)
            if (b is not NodeScript && !BehaviorManager.TryGetTypeName(b, out _))
                WarnUnserialisable(b.GetType(), "behavior");
    }

    private static void WriteMember(Utf8JsonWriter w, string type, string name, object? data, object live)
    {
        // Data bag first, live object second — a component that copies its data into fields the
        // inspector then edits must serialise the edited value, not the construction-time one.
        var values = new Dictionary<string, object?>(StringComparer.Ordinal);
        SceneJson.CollectFields(data, values);
        SceneJson.CollectFields(live, values);
        values.Remove("name");   // written explicitly below

        w.WriteStartObject();
        w.WriteString("type", type);
        w.WriteString("name", name);
        // Alphabetical: reflection order isn't guaranteed stable, and the file must be.
        foreach (var key in values.Keys.OrderBy(k => k, StringComparer.Ordinal))
            SceneJson.WriteValue(w, key, values[key]);
        w.WriteEndObject();
    }

    private static readonly HashSet<Type> _warned = new();

    /// <summary>Once per run, not once per node: a terrain typically carries one collider, but a
    /// bake of a large generated world would otherwise print this for every node it walks.</summary>
    private static void WarnTerrainCollider(string node)
    {
        if (!_warned.Add(typeof(TerrainCollider)))
            return;
        Console.Error.WriteLine(
            $"[scene] node '{node}': TerrainCollider is not saved — it wraps generated terrain, " +
            "so re-attach it in code after loading the scene.");
    }

    private static void WarnUnserialisable(Type t, string kind)
    {
        if (!_warned.Add(t))
            return;
        Console.Error.WriteLine(
            $"[scene] {kind} '{t.Name}' has no registered builder — it will not be saved. " +
            $"Register one via {(kind == "component" ? "ComponentManager" : "BehaviorManager")}" +
            $".RegisterBuilder and set {(kind == "component" ? "ComponentType" : "BehaviorType")}.");
    }

    // ─────────────────────────────────────────────────────────────────────────
    //  Single-node JSON — the unit the editor duplicates and (Phase 3) prefabs reuse
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>Serialise one node (and its subtree) to JSON, in exactly the shape it would take
    /// inside a scene file's <c>"nodes"</c> array. A <c>.prefab.json</c> is precisely this — which
    /// is why duplicate and prefab-instancing are the same operation.</summary>
    public static string NodeToJson(SimObject node)
    {
        using var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
            WriteNode(w, node);
        return System.Text.Encoding.UTF8.GetString(buffer.ToArray());
    }

    /// <summary>Rebuild a node from <see cref="NodeToJson"/> output. Materials are resolved by name
    /// against whatever is already registered, so a duplicate shares its source's materials.</summary>
    public static SimObject NodeFromJson(string json, Func<int> nextId)
    {
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        });
        return ReadNode(doc.RootElement, nextId);
    }

    // ─────────────────────────────────────────────────────────────────────────
    //  Prefabs — compose once, instance many
    // ─────────────────────────────────────────────────────────────────────────
    //
    // A .prefab.json is a single node plus the materials it needs. There is no new format and no
    // new type: instancing is NodeFromJson, and a scene node that carries "prefab": "path"
    // expands from that file at load. Because a prefab instance saves back as just the path plus
    // its transform, editing the prefab file changes every instance.
    //
    // v1 has no override propagation and no per-instance overrides beyond name/transform. That is
    // a large share of Unity's complexity budget and is not worth it at this scale; the escape
    // hatch is SimObject.Unpack(), which turns an instance into plain nodes that serialise in full.

    /// <summary>Cached prefab node JSON, keyed by path — parsed and material-registered once, then
    /// instanced from the string. 400 pines cost one file read.</summary>
    private static readonly Dictionary<string, string> _prefabCache = new();

    /// <summary>Paths currently being expanded, so a prefab that (directly or transitively)
    /// instances itself fails with a clear message instead of recursing until the stack dies.</summary>
    private static readonly HashSet<string> _expanding = new(StringComparer.Ordinal);

    /// <summary>Build a fresh instance of a <c>.prefab.json</c>. The returned node is detached —
    /// <see cref="World.Instantiate"/> is the usual way in.</summary>
    public static SimObject Instantiate(string prefabPath, Func<int> nextId)
    {
        if (!_expanding.Add(prefabPath))
            throw new InvalidOperationException(
                $"Prefab '{prefabPath}' instances itself (cycle: {string.Join(" -> ", _expanding)}).");
        try
        {
            var node = NodeFromJson(PrefabNodeJson(prefabPath), nextId);
            node.Source = prefabPath;
            node.SourceKind = AssetKind.Prefab;
            return node;
        }
        finally { _expanding.Remove(prefabPath); }
    }

    /// <summary>Read (and cache) a prefab file: register its materials, return its node's JSON.
    /// Accepts both the wrapped form <c>{"materials":[...], "node":{...}}</c> and a bare node
    /// object, so a node copied straight out of a scene file works as a prefab.</summary>
    private static string PrefabNodeJson(string prefabPath)
    {
        if (_prefabCache.TryGetValue(prefabPath, out var cached))
            return cached;

        using var doc = JsonDocument.Parse(File.ReadAllText(ProjectPaths.ToFilePath(prefabPath)), new JsonDocumentOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        });
        var root = doc.RootElement;

        // A prefab carries its own materials, or a scene that instances it would have to know to
        // declare them — which would defeat "drop this file in and it works".
        if (root.TryGetProperty("materials", out var mats) && mats.ValueKind == JsonValueKind.Array)
            foreach (var m in mats.EnumerateArray())
                ReadMaterial(m);

        var node = root.TryGetProperty("node", out var n) ? n : root;
        var json = node.GetRawText();
        _prefabCache[prefabPath] = json;
        return json;
    }

    /// <summary>Write a node out as a reusable <c>.prefab.json</c>, with the materials its subtree
    /// references. The editor's "Save as prefab" — compose one in the scene, then instance it.</summary>
    public static void SavePrefab(string path, SimObject node)
    {
        var materials = new SortedDictionary<string, Material>(StringComparer.Ordinal);
        CollectMaterialsDeep(node, materials);

        using var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            w.WriteNumber("version", Version);
            w.WriteStartArray("materials");
            foreach (var m in materials.Values)
                WriteMaterial(w, m);
            w.WriteEndArray();
            w.WritePropertyName("node");
            WriteNode(w, node);
            w.WriteEndObject();
        }

        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        var tmp = path + ".tmp";
        File.WriteAllBytes(tmp, buffer.ToArray());
        File.Move(tmp, path, overwrite: true);
        _prefabCache.Remove(path);   // next instance picks up what was just written
        Console.WriteLine($"[prefab] saved {path} ({materials.Count} materials)");
    }

    // Unlike CollectMaterials, this does NOT stop at asset roots: saving a prefab has to capture
    // the materials of the whole subtree as it stands right now.
    private static void CollectMaterialsDeep(SimObject o, IDictionary<string, Material> into)
    {
        foreach (var c in o.Components)
        {
            if (c is MeshComponent mc)
                into[mc.Material.Name] = mc.Material;
            else if (c is BillboardComponent bc)
                into[bc.Material.Name] = bc.Material;
            else if (c is LodComponent lod)
                foreach (var lv in lod.Levels)
                    into[lv.Material.Name] = lv.Material;
        }
        foreach (var ch in o.Children)
            CollectMaterialsDeep(ch, into);
    }

    /// <summary>Forget cached prefab JSON so the next instance re-reads from disk — the hook a
    /// prefab hot-reload would use, and what tests call between runs.</summary>
    public static void ClearPrefabCache() => _prefabCache.Clear();

    // ─────────────────────────────────────────────────────────────────────────
    //  Load
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>Parse a scene file and build its node tree under a fresh container object. The
    /// container is returned rather than added — the caller (<see cref="World.LoadScene"/>) decides
    /// where it goes, which is what makes hot reload a swap of one child.</summary>
    public static SimObject Load(World world, string path, Func<int> nextId)
    {
        if (!Gfx.HasGpu)   // [wave 4] (was Gfx.Gl == null: no GL context exists on WebGPU)
            throw new InvalidOperationException(
                $"SceneSerializer.Load('{path}') needs a GPU context — call it from Game.Init() or later.");

        var json = File.ReadAllText(ProjectPaths.ToFilePath(path));
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        });
        var root = doc.RootElement;

        if (root.TryGetProperty("environment", out var envEl))
            ReadEnvironmentAny(envEl, world.Environment);
        // The scene root: named by the file's "name" (standard scenes), else the classic "scene:<file>" container.
        return BuildSceneRoot(root, $"scene:{Path.GetFileName(path)}", ProjectPaths.Canonical(path), nextId, isInstance: false);
    }

    private static void ReadEnvironmentAny(JsonElement envEl, WorldEnvironment env)
    {
        if (envEl.ValueKind == JsonValueKind.String)
            Resources.Load<EnvironmentPreset>(envEl.GetString()!).ApplyTo(env);
        else if (envEl.ValueKind == JsonValueKind.Object)
            ReadEnvironment(envEl, env);
    }

    private static void ReadEnvironment(JsonElement e, WorldEnvironment env)
    {
        if (e.TryGetProperty("sky", out var sky))
            env.Sky = SceneJson.ParseColor3(sky, env.Sky);
        if (e.TryGetProperty("ambient", out var amb))
            env.Ambient = SceneJson.ParseColor3(amb, env.Ambient);
        if (!e.TryGetProperty("sun", out var sun))
            return;

        var dir = sun.TryGetProperty("direction", out var d)
            ? SceneJson.ParseVec3(d, env.Sun.Direction) : env.Sun.Direction;
        var col = sun.TryGetProperty("color", out var c)
            ? SceneJson.ParseColor3(c, env.Sun.Color) : env.Sun.Color;
        env.Sun = new DirectionalLight(dir, col);
    }

    private static void ReadMaterial(JsonElement e)
    {
        if (!e.TryGetProperty("name", out var nameEl))
            return;
        var name = nameEl.GetString();
        if (string.IsNullOrEmpty(name))
            return;

        var color = e.TryGetProperty("color", out var c) ? SceneJson.ParseColor(c, Color.White) : Color.White;
        var texture = e.TryGetProperty("texture", out var t) ? t.GetString() : null;
        if (texture != null && texture.StartsWith("res://", StringComparison.Ordinal))
        {
            var file = ProjectPaths.ToFilePath(texture);
            _textureSpelling[file] = texture;   // saved back as written
            texture = file;
        }

        Materials3D.EnsureWhiteTexture();
        // Update in place when the material already exists, so a hot reload retunes the live
        // material instead of being ignored by MaterialManager.Register's duplicate no-op.
        if (!MaterialManager.TryPeek(name, out var mat))
        {
            mat = new Material(name, string.IsNullOrEmpty(texture) ? Materials3D.WhiteTexture : texture, color);
            MaterialManager.Register(mat);
        }
        else
        {
            mat.Color = color;
            if (!string.IsNullOrEmpty(texture) && mat.DiffuseTextureName != texture)
                mat.SetDiffuseTexture(texture);
        }

        if (e.TryGetProperty("shading", out var s) && s.ValueKind == JsonValueKind.String
            && Enum.TryParse<MaterialShading>(s.GetString(), ignoreCase: true, out var shading))
            mat.Shading = shading;
        if (e.TryGetProperty("metallic", out var me))
            mat.Metallic = me.GetSingle();
        if (e.TryGetProperty("roughness", out var ro))
            mat.Roughness = ro.GetSingle();
        if (e.TryGetProperty("doubleSided", out var ds))
            mat.DoubleSided = ds.GetBoolean();
        if (e.TryGetProperty("emissive", out var em))
        {
            // "#RRGGBB" (0..1) or {x,y,z} (HDR: above 1 blooms)
            mat.Emissive = em.ValueKind == JsonValueKind.Object || em.ValueKind == JsonValueKind.Array
                ? SceneJson.ParseVec3(em, Vector3.Zero) : SceneJson.ParseColor3(em, Vector3.Zero);
        }
        if (e.TryGetProperty("emissiveIntensity", out var ei) && ei.ValueKind == JsonValueKind.Number)
            mat.EmissiveIntensity = ei.GetSingle();
        if (e.TryGetProperty("blend", out var bl) && bl.ValueKind == JsonValueKind.String
            && Enum.TryParse<BlendMode>(bl.GetString(), true, out var blend))
            mat.Blend = blend;
        if (e.TryGetProperty("castShadows", out var cs) && cs.ValueKind is JsonValueKind.True or JsonValueKind.False)
            mat.CastShadows = cs.GetBoolean();
        else if (e.TryGetProperty("blend", out _))
            mat.CastShadows = !mat.IsTransparent;
        if (e.TryGetProperty("receiveShadows", out var rs) && rs.ValueKind is JsonValueKind.True or JsonValueKind.False)
            mat.ReceiveShadows = rs.GetBoolean();
        if (e.TryGetProperty("flatShading", out var fs) && fs.ValueKind is JsonValueKind.True or JsonValueKind.False)
            mat.FlatShading = fs.GetBoolean();
        if (e.TryGetProperty("uvScale", out var uv))
        {
            var v3 = SceneJson.ParseVec3(uv, new Vector3(1, 1, 0));
            mat.UvScale = new Vector2(v3.X, v3.Y);
        }
    }

    private static SimObject ReadNode(JsonElement e, Func<int> nextId)
    {
        string name = e.TryGetProperty("name", out var n) ? n.GetString() ?? "node" : "node";

        SimObject obj;
        if (e.TryGetProperty("scene", out var sceneEl) && sceneEl.ValueKind == JsonValueKind.String)
            return ReadInstanceNode(e, sceneEl.GetString()!, name, nextId);
        if (e.TryGetProperty("prefab", out var prefabEl) && prefabEl.ValueKind == JsonValueKind.String)
        {
            obj = Instantiate(prefabEl.GetString()!, nextId);
            obj.Name = name;
        }
        else if (e.TryGetProperty("model", out var modelEl) && modelEl.ValueKind == JsonValueKind.String)
        {
            var modelPath = modelEl.GetString()!;
            obj = GlbLoader.Load(ProjectPaths.ToFilePath(modelPath), nextId);
            obj.Source = modelPath;
            obj.SourceKind = AssetKind.Model;
            obj.Name = name;
        }
        else
        {
            obj = new SimObject(nextId(), name);
        }

        if (_load != null)
            obj.Owner = _load.Owner;
        ReadNodeBody(e, obj, name, nextId, "children");
        return obj;
    }

    /// <summary>Everything a node object carries besides how the node itself is created: transform, standard keys,
    /// mesh/lod/colliders/light/billboard, components, behaviors, scripts, children (under
    /// <paramref name="childrenKey"/>: "children" for nodes, "nodes" for a scene root).</summary>
    private static void ReadNodeBody(JsonElement e, SimObject obj, string name, Func<int> nextId, string childrenKey)
    {
        ReadTransform(e, obj.Transform);
        ReadStandardNodeKeys(e, obj);

        if (e.TryGetProperty("mesh", out var meshEl))
        {
            string material = e.TryGetProperty("material", out var mt) ? mt.GetString() ?? "" : "";
            EnsureMaterialResource(material);
            var mesh = ResolveMesh(meshEl);
            if (mesh != null && MaterialManager.TryPeek(material, out _))
                obj.AddComponent(new MeshComponent(mesh, material));
            else if (mesh != null)
                Console.Error.WriteLine($"[scene] node '{name}': material '{material}' not declared; mesh skipped.");
        }

        if (e.TryGetProperty("lod", out var lodEl))
            ReadLod(lodEl, obj, name);
        ReadColliders(e, obj, name);
        if (e.TryGetProperty("light", out var lightEl))
            ReadLight(lightEl, obj);
        if (e.TryGetProperty("billboard", out var bbEl))
            ReadBillboard(bbEl, obj, name);

        if (e.TryGetProperty("components", out var comps) && comps.ValueKind == JsonValueKind.Array)
            foreach (var c in comps.EnumerateArray())
                TryAdd(() =>
                {
                    var comp = ComponentManager.ExtractComponent(c);
                    // The builder's SetFromJson covers construction params; this restores every
                    // other public field, including ones that reader ignores.
                    SceneJson.ApplyFields(comp, c);
                    SceneJson.ApplyFields((comp as BaseComponent)?.Data, c);
                    obj.AddComponent(comp);
                }, name, "component");

        if (e.TryGetProperty("behaviors", out var behs) && behs.ValueKind == JsonValueKind.Array)
            foreach (var b in behs.EnumerateArray())
                TryAdd(() =>
                {
                    var beh = BehaviorManager.ExtractBehavior(b);
                    SceneJson.ApplyFields(beh, b);
                    SceneJson.ApplyFields((beh as BaseBehavior)?.Data, b);
                    obj.AddBehavior(beh);
                }, name, "behavior");

        ReadScripts(e, obj);

        if (e.TryGetProperty(childrenKey, out var kids) && kids.ValueKind == JsonValueKind.Array)
            foreach (var k in kids.EnumerateArray())
                obj.AddChild(ReadNode(k, nextId));
    }

    // One bad node shouldn't cost the author the rest of the level.
    private static void TryAdd(Action add, string node, string kind)
    {
        try
        {
            add();
        }
        catch (Exception ex) { Console.Error.WriteLine($"[scene] node '{node}': {kind} skipped — {ex.Message}"); }
    }

    private static void ReadTransform(JsonElement e, Transform t)
    {
        if (e.TryGetProperty("position", out var p))
            t.Position = SceneJson.ParseVec3(p, t.Position);
        if (e.TryGetProperty("scale", out var s))
            t.Scale = SceneJson.ParseVec3(s, t.Scale);
        if (e.TryGetProperty("quaternion", out var q))
        {
            var v = SceneJson.ParseVec4(q, new Vector4(0, 0, 0, 1));
            t.Orientation = new Quaternion(v.X, v.Y, v.Z, v.W);
            t.UseOrientation = true;
        }
        else if (e.TryGetProperty("rotation", out var r))
            t.Rotation = SceneJson.ParseVec3(r, t.Rotation);
    }

    private static void ReadLod(JsonElement e, SimObject obj, string node)
    {
        var lod = new LodComponent();
        if (e.TryGetProperty("cullDistance", out var cd))
            lod.CullDistance = cd.GetSingle();
        if (e.TryGetProperty("hysteresis", out var hy))
            lod.Hysteresis = hy.GetSingle();

        if (!e.TryGetProperty("levels", out var levels) || levels.ValueKind != JsonValueKind.Array)
            return;
        foreach (var lv in levels.EnumerateArray())
        {
            if (!lv.TryGetProperty("mesh", out var meshEl))
                continue;
            string material = lv.TryGetProperty("material", out var mt) ? mt.GetString() ?? "" : "";
            EnsureMaterialResource(material);
            if (!MaterialManager.TryPeek(material, out _))
            {
                Console.Error.WriteLine($"[scene] node '{node}': lod material '{material}' not declared; level skipped.");
                continue;
            }
            var mesh = ResolveMesh(meshEl);
            if (mesh == null)
                continue;
            float within = lv.TryGetProperty("within", out var wi) ? wi.GetSingle() : 0f;
            lod.Add(mesh, material, within);
        }

        // An empty group would silently render nothing, which looks like a missing object rather
        // than a malformed file.
        if (lod.Levels.Count == 0)
        {
            Console.Error.WriteLine($"[scene] node '{node}': lod has no usable levels; not attached.");
            return;
        }
        obj.AddComponent(lod);
    }

    /// <summary>Accepts both spellings a node can carry: <c>"collider"</c> for the single-shape
    /// case and <c>"colliders"</c> for a compound body. Both on one node is legal and additive —
    /// there is no reason to make that an error when the meaning is obvious.</summary>
    private static void ReadColliders(JsonElement e, SimObject obj, string node)
    {
        if (e.TryGetProperty("collider", out var one) && one.ValueKind == JsonValueKind.Object)
            AddCollider(one, obj, node);

        if (e.TryGetProperty("colliders", out var many) && many.ValueKind == JsonValueKind.Array)
            foreach (var c in many.EnumerateArray())
                if (c.ValueKind == JsonValueKind.Object)
                    AddCollider(c, obj, node);
    }

    private static void AddCollider(JsonElement e, SimObject obj, string node)
    {
        string shape = e.TryGetProperty("shape", out var sh) ? sh.GetString() ?? "" : "";
        Collider? col = shape.ToLowerInvariant() switch
        {
            "box" => new BoxCollider(
                e.TryGetProperty("size", out var sz) ? SceneJson.ParseVec3(sz, Vector3.One) : Vector3.One),
            "sphere" => new SphereCollider(
                e.TryGetProperty("radius", out var sr) ? sr.GetSingle() : 0.5f),
            "capsule" => new CapsuleCollider(
                e.TryGetProperty("radius", out var cr) ? cr.GetSingle() : 0.3f,
                e.TryGetProperty("height", out var ch) ? ch.GetSingle() : 1.8f),
            _ => null,
        };

        if (col == null)
        {
            // Naming the shapes that DO work turns a typo into a one-read fix. "terrain" gets its
            // own line because it is a shape the engine has, just not one a file can carry.
            Console.Error.WriteLine(shape.Equals("terrain", StringComparison.OrdinalIgnoreCase)
                ? $"[scene] node '{node}': terrain colliders are attached in code, not in the scene file; skipped."
                : $"[scene] node '{node}': unknown collider shape '{shape}' (expected box, sphere or capsule); skipped.");
            return;
        }

        if (e.TryGetProperty("center", out var ce))
            col.Center = SceneJson.ParseVec3(ce, Vector3.Zero);
        if (e.TryGetProperty("layer", out var la) && la.TryGetInt32(out var layer))
            col.Layer = layer;
        if (e.TryGetProperty("isTrigger", out var tr))
            col.IsTrigger = tr.ValueKind == JsonValueKind.True;
        if (e.TryGetProperty("enabled", out var en))
            col.Enabled = en.ValueKind != JsonValueKind.False;
        if (e.TryGetProperty("dynamic", out var dy) && dy.ValueKind == JsonValueKind.True)
            col.Dynamic = true;
        obj.AddComponent(col);
    }

    private static void ReadLight(JsonElement e, SimObject obj)
    {
        var light = new LightComponent();
        if (e.TryGetProperty("type", out var ty) && ty.ValueKind == JsonValueKind.String
            && Enum.TryParse<LightType>(ty.GetString(), ignoreCase: true, out var lt))
            light.Type = lt;
        if (e.TryGetProperty("color", out var c))
            light.Color = SceneJson.ParseColor3(c, light.Color);
        if (e.TryGetProperty("intensity", out var i))
            light.Intensity = i.GetSingle();
        if (e.TryGetProperty("range", out var r))
            light.Range = r.GetSingle();
        if (e.TryGetProperty("direction", out var d))
            light.Direction = SceneJson.ParseVec3(d, light.Direction);
        if (e.TryGetProperty("castShadows", out var cs) && cs.ValueKind == JsonValueKind.True)
            light.CastShadows = true;
        obj.AddComponent(light);
    }

    private static void ReadBillboard(JsonElement e, SimObject obj, string node)
    {
        string material = e.TryGetProperty("material", out var m) ? m.GetString() ?? "" : "";
        EnsureMaterialResource(material);
        if (!MaterialManager.TryPeek(material, out _))
        {
            Console.Error.WriteLine($"[scene] node '{node}': billboard material '{material}' not declared; skipped.");
            return;
        }
        float w = e.TryGetProperty("width", out var we) ? we.GetSingle() : 1f;
        float h = e.TryGetProperty("height", out var he) ? he.GetSingle() : 1f;
        var offset = e.TryGetProperty("offset", out var oe) ? SceneJson.ParseVec3(oe, Vector3.Zero) : Vector3.Zero;
        obj.AddComponent(new BillboardComponent(material, w, h, offset));
    }

    // ─────────────────────────────────────────────────────────────────────────
    //  Mesh specs
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>Write a mesh as its spec object; false if it couldn't be written. A mesh with no
    /// <see cref="Mesh.Source"/> was built by hand in game code and cannot be reconstructed from
    /// the file — that's reported loudly and the node is written without a mesh, rather than
    /// guessing a primitive and silently changing the level's geometry.</summary>
    private static bool WriteMeshSpec(Utf8JsonWriter w, Mesh mesh, string node, string property = "mesh")
    {
        var src = mesh.Source;
        if (string.IsNullOrEmpty(src))
        {
            Console.Error.WriteLine(
                $"[scene] node '{node}': mesh was built in code (no Primitives.* spec) and can't be " +
                "serialised — node saved without it. Build it via Primitives.* or load it from a .glb.");
            return false;
        }

        if (src.StartsWith("custom:", StringComparison.Ordinal))
            src = src["custom:".Length..];
        var (kind, args) = SplitSpec(src);
        if (ShapeParams.TryGetValue(kind, out var shape)
            && args.All(a => float.TryParse(a, NumberStyles.Float, CultureInfo.InvariantCulture, out _)))
        {
            w.WriteStartObject(property);
            w.WriteString("primitive", shape.Name);
            for (int i = 0; i < shape.Params.Length && i < args.Length; i++)
            {
                var v = float.Parse(args[i], CultureInfo.InvariantCulture);
                if (v != shape.Defaults[i])
                    w.WriteNumber(shape.Params[i], v);
            }
            w.WriteEndObject();
            return true;
        }
        if (kind is not ("cube" or "sphere" or "plane"))
        {
            Console.Error.WriteLine($"[scene] node '{node}': mesh '{mesh.Source}' is a custom geometry — node saved without it.");
            return false;
        }
        w.WriteStartObject(property);
        w.WriteString("primitive", kind);
        switch (kind)
        {
            case "sphere" when args.Length >= 2:
                w.WriteNumber("segments", int.Parse(args[0], CultureInfo.InvariantCulture));
                w.WriteNumber("rings", int.Parse(args[1], CultureInfo.InvariantCulture));
                break;
            case "plane" when args.Length >= 1:
                w.WriteNumber("size", float.Parse(args[0], CultureInfo.InvariantCulture));
                break;
        }
        w.WriteEndObject();
        return true;
    }

    /// <summary>Build (or reuse) the mesh a node's <c>"mesh"</c> block asks for. Accepts the object
    /// form <c>{"primitive":"sphere","segments":24,"rings":16}</c> and the shorthand string
    /// <c>"sphere:24,16"</c>.</summary>
    private static Mesh? ResolveMesh(JsonElement e)
    {
        string spec;
        if (e.ValueKind == JsonValueKind.String)
        {
            spec = e.GetString() ?? "";
        }
        else if (e.ValueKind == JsonValueKind.Object)
        {
            string prim = e.TryGetProperty("primitive", out var p) ? p.GetString() ?? "cube" : "cube";
            if (ShapeParams.TryGetValue(prim.ToLowerInvariant(), out var shape))
            {
                var vals = new float[shape.Params.Length];
                for (int i = 0; i < vals.Length; i++)
                    vals[i] = e.TryGetProperty(shape.Params[i], out var pv) && pv.ValueKind == JsonValueKind.Number ? pv.GetSingle() : shape.Defaults[i];
                return shape.Build(vals);
            }
            spec = prim switch
            {
                "sphere" => $"sphere:{(e.TryGetProperty("segments", out var sg) ? sg.GetInt32() : 24)}," +
                            $"{(e.TryGetProperty("rings", out var rg) ? rg.GetInt32() : 16)}",
                "plane" => $"plane:{(e.TryGetProperty("size", out var sz) ? sz.GetSingle() : 1f).ToString(CultureInfo.InvariantCulture)}",
                _ => "cube",
            };
        }
        else
            return null;

        if (_meshCache.TryGetValue(spec, out var cached))
            return cached;

        var (kind, args) = SplitSpec(spec);
        Mesh mesh = kind switch
        {
            "sphere" => Mesh.Sphere(
                args.Length > 0 ? int.Parse(args[0], CultureInfo.InvariantCulture) : 24,
                args.Length > 1 ? int.Parse(args[1], CultureInfo.InvariantCulture) : 16),
            "plane" => Mesh.Plane(args.Length > 0 ? float.Parse(args[0], CultureInfo.InvariantCulture) : 1f),
            _ => Mesh.Cube(),
        };
        mesh.Source = spec;
        _meshCache[spec] = mesh;
        return mesh;
    }

    /// <summary>The Geometry-backed primitives a scene file can name (<c>{"primitive":"cylinder","height":2}</c>),
    /// their parameters (file keys, in <see cref="Primitives"/> argument order) and defaults. They are built through
    /// <see cref="Primitives"/>, so they share GPU buffers with code that uses the same shapes.</summary>
    private sealed record Shape(string Name, string[] Params, float[] Defaults, Func<float[], Mesh> Build);

    private static readonly Dictionary<string, Shape> ShapeParams = new(StringComparer.Ordinal)
    {
        ["roundedbox"] = new("roundedBox", new[] { "width", "height", "depth", "radius", "segments" }, new[] { 1f, 1f, 1f, 0.08f, 3f },
            v => Primitives.RoundedBox(v[0], v[1], v[2], v[3], (int)v[4]).Mesh),
        ["cylinder"] = new("cylinder", new[] { "radiusTop", "radiusBottom", "height", "radialSegments" }, new[] { 0.5f, 0.5f, 1f, 24f },
            v => Primitives.Cylinder(v[0], v[1], v[2], (int)v[3]).Mesh),
        ["cone"] = new("cone", new[] { "radius", "height", "radialSegments" }, new[] { 0.5f, 1f, 24f },
            v => Primitives.Cone(v[0], v[1], (int)v[2]).Mesh),
        ["capsule"] = new("capsule", new[] { "radius", "length", "capSegments", "radialSegments" }, new[] { 0.25f, 0.5f, 4f, 16f },
            v => Primitives.Capsule(v[0], v[1], (int)v[2], (int)v[3]).Mesh),
        ["torus"] = new("torus", new[] { "radius", "tube", "radialSegments", "tubularSegments" }, new[] { 0.375f, 0.125f, 16f, 48f },
            v => Primitives.Torus(v[0], v[1], (int)v[2], (int)v[3]).Mesh),
        ["icosphere"] = new("icosphere", new[] { "radius", "detail" }, new[] { 0.5f, 2f },
            v => Primitives.Icosphere(v[0], (int)v[1]).Mesh),
    };

    private static (string kind, string[] args) SplitSpec(string spec)
    {
        int colon = spec.IndexOf(':');
        return colon < 0
            ? (spec, [])
            : (spec[..colon], spec[(colon + 1)..].Split(','));
    }

    /// <summary>Drop cached primitive meshes (test isolation; a level swap that wants the GPU
    /// buffers back). Live scenes still holding these meshes keep working — the cache only decides
    /// whether the NEXT load builds a new buffer or reuses one.</summary>
    public static void ClearMeshCache() => _meshCache.Clear();
}
