using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace BdvEngine;

/// <summary>
/// Base class of data resources — Godot's <c>Resource</c>: shared, file-backed data defined by a C# class with
/// <see cref="ExportAttribute"/> members, stored as a small <c>.res.json</c>:
/// <code>
/// public sealed class EnemyStats : Resource
/// {
///     [Export] public int Health = 3;
///     [Export(Min = 0, Max = 10)] public float Speed = 2.5f;
///     [Export] public Color Tint = Color.White;
/// }
/// // resources/grunt.res.json:  { "type": "EnemyStats", "health": 4, "speed": 3 }
/// var stats = Resources.Load&lt;EnemyStats&gt;("res://resources/grunt.res.json");
/// </code>
/// <para><b>Sharing:</b> loading the same path returns the same instance everywhere (edit it and every user sees
/// the change); <see cref="Duplicate{T}"/> makes a private copy. <b>Hot reload:</b> when the file changes on disk
/// the instance is updated in place and <see cref="Changed"/> fires.</para>
/// </summary>
public abstract class Resource
{
    /// <summary>The <c>res://</c> path this resource was loaded from / saved to; null for an inline (local) resource.</summary>
    public string? ResourcePath
    {
        get; internal set;
    }

    /// <summary>Emitted after the resource was reloaded from disk (or <see cref="EmitChanged"/> was called).</summary>
    public Signal Changed { get; } = new("Changed");

    /// <summary>Called after the exported values were applied — on first load and after every hot reload.
    /// Derive cached values here.</summary>
    public virtual void OnLoaded()
    {
    }

    public void EmitChanged() => Changed.Emit();

    /// <summary>A private copy with the same exported values and no path (Godot <c>duplicate()</c>).</summary>
    public T Duplicate<T>() where T : Resource
    {
        var copy = (T)Activator.CreateInstance(GetType())!;
        foreach (var e in ClassDB.ExportsOf(GetType()))
        {
            var v = e.GetValue(this);
            if (v is System.Collections.IList list && e.Kind == ExportKind.Array)
                v = ExportJson.MakeSequence(e.Type, e.ElementType!, list.Cast<object?>().ToList());
            e.SetValue(copy, v);
        }
        copy.OnLoaded();
        return copy;
    }

    public override string ToString() => $"{GetType().Name}({ResourcePath ?? "inline"})";
}

/// <summary>
/// <c>res://</c> and <c>user://</c> paths. <c>res://</c> is the project folder (the one with <c>project.json</c>),
/// <c>user://</c> a per-project writable folder for saves and settings (<c>~/Library/Application Support/BdvEngine/&lt;name&gt;</c>
/// on macOS; <c>--user-dir</c> / <c>BDV_USER_DIR</c> override it). Paths without a scheme are relative to the
/// working directory, as everywhere else in the engine.
/// </summary>
public static class ProjectPaths
{
    /// <summary>A path the file system understands (absolute for <c>res://</c> / <c>user://</c>).</summary>
    public static string ToFilePath(string path)
    {
        if (path.StartsWith("res://", StringComparison.Ordinal))
        {
            var rel = path[6..];
            return Project.Root != null ? Path.GetFullPath(Path.Combine(Project.Root, rel)) : rel;
        }
        if (path.StartsWith("user://", StringComparison.Ordinal))
            return Path.GetFullPath(Path.Combine(Project.UserDir, path[7..]));
        return path;
    }

    /// <summary>The <c>res://</c> form of a file path inside the project (unchanged when outside it).</summary>
    public static string ToResPath(string path)
    {
        if (path.StartsWith("res://", StringComparison.Ordinal) || path.StartsWith("user://", StringComparison.Ordinal) || Project.Root == null)
            return path;
        var full = Path.GetFullPath(path);
        var root = Path.GetFullPath(Project.Root).TrimEnd('/') + "/";
        return full.StartsWith(root, StringComparison.Ordinal) ? "res://" + full[root.Length..].Replace('\\', '/') : path;
    }

    /// <summary>The cache key for a path: its <c>res://</c> form when it is in the project.</summary>
    public static string Canonical(string path) => ToResPath(path.Replace('\\', '/'));
}

/// <summary>
/// The resource loader — Godot's <c>ResourceLoader</c>/<c>load()</c>: <c>Resources.Load&lt;T&gt;("res://…")</c>.
/// Cached by path (one shared instance per file), typed by extension:
/// <list type="bullet">
/// <item><c>.scene.json</c> / <c>.prefab.json</c> → <see cref="PackedScene"/></item>
/// <item><c>.material.json</c> → <see cref="Material"/> (registered under its path, usable as a node's <c>"material"</c>)</item>
/// <item><c>.env.json</c> → <see cref="EnvironmentPreset"/> (sky, sun, fog, shadows, post-fx)</item>
/// <item><c>.res.json</c> (or any <c>.json</c> with a <c>"type"</c>) → the <see cref="Resource"/> subclass it names</item>
/// </list>
/// With <see cref="WatchForChanges"/> on (standard projects) edited files are re-read at the start of the next
/// frame: data resources and materials update in place, environment presets re-apply, scene files refresh every
/// instance in the running tree (<see cref="SceneFiles.RefreshInstances"/>).
/// </summary>
public static class Resources
{
    private static readonly Dictionary<string, object> _cache = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, DateTime> _stamps = new(StringComparer.Ordinal);
    private static readonly ConcurrentQueue<string> _changed = new();
    private static FileSystemWatcher? _watcher;
    private static readonly Signal<string> _reloaded = new("ResourceReloaded");

    internal static readonly JsonDocumentOptions DocOptions = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
    internal static readonly JsonNodeOptions NodeOptions = new() { PropertyNameCaseInsensitive = false };

    /// <summary>Emitted with the <c>res://</c> path after a cached resource was reloaded from disk.</summary>
    public static Signal<string> Reloaded => _reloaded;

    /// <summary>Load (or get the cached) resource at <paramref name="path"/> as <typeparamref name="T"/>.</summary>
    public static T Load<T>(string path) where T : class
    {
        var r = Load(path, typeof(T));
        return r as T ?? throw new InvalidOperationException($"{path} is a {r.GetType().Name}, not a {typeof(T).Name}");
    }

    /// <summary>Load or null (missing file, parse error — the error is printed).</summary>
    public static T? TryLoad<T>(string path) where T : class
    {
        try
        {
            return Load(path, typeof(T)) as T;
        }
        catch (Exception e) { Console.Error.WriteLine($"[res] {path}: {e.Message}"); return null; }
    }

    public static bool Exists(string path) => File.Exists(ProjectPaths.ToFilePath(path));

    /// <summary>Is <paramref name="path"/> loaded (cached)?</summary>
    public static bool IsCached(string path) => _cache.ContainsKey(ProjectPaths.Canonical(path));

    /// <summary>Every cached resource path — the editor's "loaded resources" list.</summary>
    public static IReadOnlyCollection<string> CachedPaths => _cache.Keys;

    /// <summary>The cached object for a path, if loaded.</summary>
    public static object? GetCached(string path) => _cache.TryGetValue(ProjectPaths.Canonical(path), out var o) ? o : null;

    /// <summary>The path of a loaded resource object (data resource, scene, material, preset); null if not file-backed.</summary>
    public static string? PathOf(object resource) => resource switch
    {
        Resource r => r.ResourcePath,
        Material m => _cache.TryGetValue(m.Name, out var o) && ReferenceEquals(o, m) ? m.Name : null,
        _ => null,
    };

    public static object Load(string path, Type? expected = null)
    {
        var key = ProjectPaths.Canonical(path);
        if (_cache.TryGetValue(key, out var cached))
            return cached;
        var file = ProjectPaths.ToFilePath(key);
        if (!File.Exists(file))
            throw new FileNotFoundException($"resource not found: {path} ({file})");
        object res;
        if (key.EndsWith(".scene.json", StringComparison.OrdinalIgnoreCase) || key.EndsWith(".prefab.json", StringComparison.OrdinalIgnoreCase)
            || expected == typeof(PackedScene))
            res = new PackedScene(key);
        else if (key.EndsWith(".material.json", StringComparison.OrdinalIgnoreCase) || expected == typeof(Material))
            res = ReadMaterialFile(key, file);
        else
        {
            var json = ParseObject(file);
            res = ResourceJson.Read(json, expected, key);
        }
        _cache[key] = res;
        Stamp(key);
        return res;
    }

    /// <summary>A material by <c>res://</c> path (loads the <c>.material.json</c>) or by registered name.</summary>
    public static Material? LoadMaterial(string nameOrPath)
    {
        if (nameOrPath.StartsWith("res://", StringComparison.Ordinal) || nameOrPath.EndsWith(".material.json", StringComparison.OrdinalIgnoreCase))
            return Load<Material>(nameOrPath);
        return MaterialManager.TryPeek(nameOrPath, out var m) ? m : null;
    }

    /// <summary>Write a data resource (only values that differ from the class defaults) to <paramref name="path"/>
    /// (default: its <see cref="Resource.ResourcePath"/>) and cache it under that path.</summary>
    public static void Save(Resource resource, string? path = null)
    {
        path ??= resource.ResourcePath ?? throw new ArgumentException("Save: the resource has no path; pass one");
        var key = ProjectPaths.Canonical(path);
        var json = ResourceJson.Write(resource);
        WriteText(key, JsonFormat.Pretty(json));
        resource.ResourcePath = key;
        _cache[key] = resource;
        Stamp(key);
    }

    /// <summary>Write a material (as a <c>.material.json</c>) — its values, with the name being its path.</summary>
    public static void SaveMaterial(Material m, string path)
    {
        var key = ProjectPaths.Canonical(path);
        using var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
            SceneSerializer.WriteMaterialJson(w, m);
        var node = JsonNode.Parse(buffer.ToArray())!.AsObject();
        node.Remove("name");
        WriteText(key, JsonFormat.Pretty(node));
        Stamp(key);
    }

    /// <summary>Drop one cached entry (the next Load re-reads the file).</summary>
    public static void Unload(string path) => _cache.Remove(ProjectPaths.Canonical(path));

    /// <summary>Drop the whole cache.</summary>
    public static void Clear()
    {
        _cache.Clear();
        _stamps.Clear();
    }

    // ── hot reload ─────────────────────────────────────────────────────────────────────────────

    /// <summary>Watch the project folder and reload edited resources in place (on in standard projects).</summary>
    public static bool WatchForChanges
    {
        get => _watcher != null;
        set
        {
            if (value == (_watcher != null))
                return;
            if (!value)
            {
                _watcher!.Dispose();
                _watcher = null;
                return;
            }
            var root = Project.Root ?? Directory.GetCurrentDirectory();
            try
            {
                _watcher = new FileSystemWatcher(root, "*.json")
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.CreationTime | NotifyFilters.Size,
                    EnableRaisingEvents = true,
                };
                _watcher.Changed += (_, e) => _changed.Enqueue(e.FullPath);
                _watcher.Created += (_, e) => _changed.Enqueue(e.FullPath);
                _watcher.Renamed += (_, e) => _changed.Enqueue(e.FullPath);
            }
            catch (Exception e) { Console.Error.WriteLine($"[res] file watcher unavailable: {e.Message}"); }
        }
    }

    /// <summary>Remember a file's current timestamp as "ours", so the watcher doesn't reload what we just wrote.</summary>
    public static void Stamp(string path)
    {
        var key = ProjectPaths.Canonical(path);
        try
        {
            _stamps[key] = File.GetLastWriteTimeUtc(ProjectPaths.ToFilePath(key));
        }
        catch { }
    }

    /// <summary>Process file changes (the tree calls it at the start of each frame). Cheap when nothing changed.</summary>
    public static void PollChanges()
    {
        if (_changed.IsEmpty)
            return;
        var paths = new HashSet<string>(StringComparer.Ordinal);
        while (_changed.TryDequeue(out var p))
            paths.Add(ProjectPaths.Canonical(p));
        foreach (var key in paths)
            ReloadIfChanged(key);
    }

    /// <summary>Re-read a resource from disk now (in place). Returns false when it isn't loaded or didn't change.</summary>
    public static bool ReloadIfChanged(string path, bool force = false)
    {
        var key = ProjectPaths.Canonical(path);
        var file = ProjectPaths.ToFilePath(key);
        if (!File.Exists(file))
            return false;
        DateTime stamp;
        try
        {
            stamp = File.GetLastWriteTimeUtc(file);
        }
        catch { return false; }
        if (!force && _stamps.TryGetValue(key, out var known) && known == stamp)
            return false;
        _stamps[key] = stamp;
        if (!_cache.TryGetValue(key, out var obj))
            return false;
        try
        {
            switch (obj)
            {
                case PackedScene ps:
                    SceneFiles.RefreshInstances(ps, reload: true);
                    break;
                case Material m:
                    ApplyMaterialFile(m.Name, file);
                    break;
                case Resource r:
                    ResourceJson.ReloadInto(r, ParseObject(file));
                    r.OnLoaded();
                    r.EmitChanged();
                    break;
            }
            Console.WriteLine($"[res] reloaded {key}");
            _reloaded.Emit(key);
            return true;
        }
        catch (Exception e)
        {
            // keep the last good data: a half-saved file is a normal state while editing
            Console.Error.WriteLine($"[res] reload failed for {key}: {e.Message}");
            return false;
        }
    }

    // ── helpers ────────────────────────────────────────────────────────────────────────────────

    internal static JsonObject ParseObject(string file)
    {
        var text = File.ReadAllText(file);
        return JsonNode.Parse(text, NodeOptions, DocOptions) as JsonObject
               ?? throw new InvalidDataException($"{file}: expected a JSON object");
    }

    internal static void WriteText(string path, string text)
    {
        var file = ProjectPaths.ToFilePath(path);
        var dir = Path.GetDirectoryName(Path.GetFullPath(file));
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        var tmp = file + ".tmp";
        File.WriteAllText(tmp, text);
        File.Move(tmp, file, overwrite: true);
    }

    private static Material ReadMaterialFile(string key, string file)
    {
        ApplyMaterialFile(key, file);
        var m = MaterialManager.TryPeek(key, out var mat) ? mat : throw new InvalidDataException($"{key}: not a material");
        m.Persistent = true;   // the cache owns it: meshes coming and going must not dispose it
        return m;
    }

    private static void ApplyMaterialFile(string key, string file)
    {
        var json = ParseObject(file);
        json["name"] = key;
        using var doc = JsonDocument.Parse(json.ToJsonString());
        SceneSerializer.ReadMaterialJson(doc.RootElement);
    }
}

/// <summary>JSON ⇄ <see cref="Resource"/>: <c>{ "type": "EnemyStats", "health": 4 }</c> — the type name plus the
/// exports that differ from the class defaults.</summary>
public static class ResourceJson
{
    public static Resource Read(JsonObject json, Type? expected, string? path)
    {
        var typeName = JsonNum.Str(json["type"]);
        Type? t = typeName != null ? ClassDB.FindType(typeName, typeof(Resource)) : null;
        if (t == null && path != null && path.EndsWith(".env.json", StringComparison.OrdinalIgnoreCase))
            t = typeof(EnvironmentPreset);
        if (t == null && expected != null && typeof(Resource).IsAssignableFrom(expected) && !expected.IsAbstract)
            t = expected;
        if (t == null)
            throw new InvalidDataException(typeName == null
                ? $"{path}: missing \"type\" (the Resource class name)"
                : $"{path}: unknown resource type '{typeName}' (did you mean: {string.Join(", ", ClassDB.Suggest(typeName, typeof(Resource)))}?)");
        var r = (Resource)Activator.CreateInstance(t)!;
        r.ResourcePath = path;
        Apply(r, json, path ?? t.Name);
        r.OnLoaded();
        return r;
    }

    public static void ReloadInto(Resource r, JsonObject json)
    {
        // reset to defaults first: a key deleted from the file means "back to the code default"
        foreach (var e in ClassDB.ExportsOf(r.GetType()))
            e.SetValue(r, e.Default);
        Apply(r, json, r.ResourcePath ?? r.GetType().Name);
    }

    private static void Apply(Resource r, JsonObject json, string where)
    {
        if (r is EnvironmentPreset env)
        {
            env.Read(json);
            return;
        }
        foreach (var (key, val) in json)
        {
            if (key is "type" or "version")
                continue;
            var e = ClassDB.FindExport(r.GetType(), key);
            if (e == null)
            {
                Console.Error.WriteLine($"[res] {where}: '{key}' is not an [Export] of {r.GetType().Name}; ignored.");
                continue;
            }
            e.SetValue(r, ExportJson.FromJson(val, e.Type, e.GetValue(r), null));
        }
    }

    public static JsonObject Write(Resource r)
    {
        if (r is EnvironmentPreset env)
            return env.Write();
        var o = new JsonObject { ["type"] = ClassDB.NameOf(r.GetType()) };
        foreach (var e in ClassDB.ExportsOf(r.GetType()).OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            if (e.IsDefault(r))
                continue;
            var j = ExportJson.ToJson(e.GetValue(r), e.Type, null);
            if (j != null)
                o[e.Key] = j;
        }
        return o;
    }

    /// <summary>An inline (path-less) resource inside a scene/resource file: same object shape, local to its owner.</summary>
    public static JsonObject WriteInline(Resource r, SimObject? from) => Write(r);

    public static Resource? ReadInline(JsonObject json, Type expected) => Read(json, expected, null);
}
