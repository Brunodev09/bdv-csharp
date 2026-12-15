using System.Text.Json;
using System.Text.Json.Nodes;

namespace BdvEngine;

/// <summary>
/// A scene file as a reusable, instanceable resource — Godot's <c>PackedScene</c>. Any <c>.scene.json</c> (and any
/// <c>.prefab.json</c>) is one:
/// <code>
/// var enemyScene = PackedScene.Load("res://scenes/enemy.scene.json");
/// var enemy = enemyScene.Instantiate();          // detached node tree, scripts not started yet
/// enemy.Transform.Position = spawnPoint;
/// GetNode("Enemies").AddChild(enemy);            // enters the tree: EnterTree, Ready
/// var e = enemyScene.Instantiate&lt;Enemy&gt;();      // …or straight to the root's script
/// </code>
/// From a scene file, a node with <c>"scene"</c> is an instance, with per-instance overrides:
/// <code>
/// { "name": "Grunt2", "scene": "res://scenes/enemy.scene.json", "position": {"x":4,"y":0,"z":-3},
///   "script": { "speed": 3.5 },                                  // root export overrides
///   "overrides": { "Body": { "material": "enemy_red" } },        // changed keys of inner nodes, by path
///   "children": [ { "name": "Hat", "mesh": {"primitive":"cone"}, "material": "gold" } ] }   // added nodes
/// </code>
/// Saving keeps only what differs from the source scene, so editing the source updates every instance
/// (live, too: <see cref="SceneFiles.RefreshInstances"/>).
/// </summary>
public sealed class PackedScene : Resource
{
    private JsonObject _source = new();
    private JsonDocument? _sourceDoc;
    private int _version;
    private (int Version, JsonObject Json)? _pristine;
    private static readonly HashSet<string> _instancing = new(StringComparer.Ordinal);

    internal PackedScene(string path)
    {
        ResourcePath = path;
        ReloadSource();
    }

    /// <summary>The scene file's <c>res://</c> path.</summary>
    public string Path => ResourcePath!;

    /// <summary>Bumped every time the file is re-read.</summary>
    public int Version => _version;

    /// <summary>The scene file as JSON (a copy) — scene-file shape even for a <c>.prefab.json</c>.</summary>
    public JsonObject SourceJson => (JsonObject)_source.DeepClone();

    /// <summary>Load (cached) — same as <c>Resources.Load&lt;PackedScene&gt;(path)</c>.</summary>
    public static PackedScene Load(string path) => Resources.Load<PackedScene>(path);

    /// <summary>Re-read the file (hot reload calls this; instances are refreshed by <see cref="SceneFiles.RefreshInstances"/>).</summary>
    public void ReloadSource()
    {
        var file = ProjectPaths.ToFilePath(Path);
        var json = Resources.ParseObject(file);
        // A .prefab.json is { materials, node }: normalise to scene shape (the node IS the root).
        if (json["node"] is JsonObject prefabNode && json["nodes"] == null)
        {
            var norm = (JsonObject)prefabNode.DeepClone();
            if (json["materials"] is JsonArray mats)
                norm["materials"] = mats.DeepClone();
            json = norm;
        }
        _source = json;
        _sourceDoc?.Dispose();
        _sourceDoc = JsonDocument.Parse(json.ToJsonString());
        _version++;
        _pristine = null;
    }

    /// <summary>A fresh, detached instance of this scene. <paramref name="world"/> supplies node ids (default: the
    /// running tree's world). Add it to the tree to start its scripts.</summary>
    public SimObject Instantiate(World? world = null) => BuildInstance(null, null, NodeIds.For(world));

    /// <summary>Instantiate and return the root node's script of type <typeparamref name="T"/>.</summary>
    public T Instantiate<T>(World? world = null) where T : NodeScript
    {
        var root = Instantiate(world);
        return root.GetScript<T>() ?? throw new InvalidOperationException($"{Path}: root '{root.Name}' has no {typeof(T).Name} script");
    }

    /// <summary>Build an instance: the source merged with <paramref name="instanceJson"/>'s root keys and overrides.</summary>
    internal SimObject BuildInstance(JsonObject? instanceJson, string? name, Func<int> nextId)
    {
        if (!_instancing.Add(Path))
            throw new InvalidOperationException($"Scene '{Path}' instances itself (cycle: {string.Join(" -> ", _instancing)}).");
        try
        {
            bool hasOverrides = instanceJson != null && instanceJson.Any(kv => kv.Key is not ("name" or "scene" or "children"));
            var stem = System.IO.Path.GetFileName(Path).Replace(".scene.json", "").Replace(".prefab.json", "");
            SimObject root;
            if (!hasOverrides)
                root = SceneSerializer.BuildSceneRoot(_sourceDoc!.RootElement, stem, Path, nextId, isInstance: instanceJson != null, nameOverride: name);
            else
            {
                var merged = (JsonObject)_source.DeepClone();
                SceneSerializer.ApplyInstanceOverrides(merged, instanceJson!);
                using var doc = JsonDocument.Parse(merged.ToJsonString());
                root = SceneSerializer.BuildSceneRoot(doc.RootElement, stem, Path, nextId, isInstance: true, nameOverride: name);
            }
            return root;
        }
        finally { _instancing.Remove(Path); }
    }

    /// <summary>The scene serialised in full as freshly instanced — what instance overrides are diffed against.</summary>
    internal JsonObject PristineFull()
    {
        if (_pristine is { } p && p.Version == _version)
            return p.Json;
        var probe = BuildInstance(null, null, NodeIds.Scratch);
        var json = SceneSerializer.SerializeSceneFull(probe);
        _pristine = (_version, json);
        return json;
    }

    /// <summary>Apply the scene's <c>"environment"</c> (a preset path or an inline object) to a world — done when it
    /// becomes the main scene, never for instances.</summary>
    public void ApplyEnvironment(World world)
    {
        var env = _source["environment"];
        if (env is JsonValue v && JsonNum.Str(v) is { } presetPath)
            Resources.Load<EnvironmentPreset>(presetPath).ApplyTo(world.Environment);
        else if (env is JsonObject)
        {
            using var doc = JsonDocument.Parse(env.ToJsonString());
            SceneSerializer.ReadEnvironmentPublic(doc.RootElement, world.Environment);
        }
    }

    /// <summary>Does this scene (or a scene it instances, transitively) instance <paramref name="path"/>?</summary>
    public bool DependsOn(string path)
    {
        var key = ProjectPaths.Canonical(path);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return Depends(_source, key, seen);
    }

    private static bool Depends(JsonNode? n, string key, HashSet<string> seen)
    {
        switch (n)
        {
            case JsonObject o:
                foreach (var (k, v) in o)
                {
                    if (k == "scene" && JsonNum.Str(v) is { } p)
                    {
                        var cp = ProjectPaths.Canonical(p);
                        if (cp == key)
                            return true;
                        if (seen.Add(cp) && Resources.TryLoad<PackedScene>(cp) is { } sub && Depends(sub._source, key, seen))
                            return true;
                    }
                    if (Depends(v, key, seen))
                        return true;
                }
                return false;
            case JsonArray a:
                foreach (var v in a)
                if (Depends(v, key, seen))
                    return true;
                return false;
        }
        return false;
    }
}

/// <summary>Node ids for trees built outside <see cref="World.Add(SimObject)"/> (instancing).</summary>
internal static class NodeIds
{
    private static int _scratch = 1_000_000_000;
    public static Func<int> For(World? world)
    {
        var w = world ?? SceneTree.Current?.World;
        return w != null ? w.NextId : Scratch;
    }
    public static int Scratch() => Interlocked.Increment(ref _scratch);
}
