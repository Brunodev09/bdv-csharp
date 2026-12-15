// [wyrdmark-assets] Manifest-driven asset catalogue (no GPU: the simulation and the dedicated server read it too). An asset
// pack is a folder of content files (GLB models, textures) plus manifests/<kind>.json describing them; the catalogue answers
// "(kind, id[, variant, level, lod, part]) → which file, with which data (LOD distance, bounds, sockets, colliders…)" by
// generic conventions, with a hook for packs that need their own rules. The GPU half (decode, bake cache, meshes, materials,
// texture arrays) is BdvEngine's AssetPack. Doc: docs/native/assets.md §5.
using System.Collections.Concurrent;
using System.Text.Json;

namespace BdvEngine;

/// <summary>[wyrdmark-assets] What to look up: a manifest <paramref name="Kind"/> (its file name), the entry
/// <paramref name="Id"/>, and the selectors a multi-file entry needs: <paramref name="Variant"/> + <paramref name="Level"/>
/// (an entry with <c>builds</c>), <paramref name="Lod"/> (an entry with <c>lods</c>), <paramref name="Part"/> (a key of the
/// entry's <c>variants</c> object, or a dotted JSON path inside the entry: <c>"dyn"</c>, <c>"bodies.m"</c>).</summary>
public readonly record struct AssetKey(string Kind, string Id, int Variant = 0, int Level = 1, int Lod = 0, string? Part = null)
{
    public override string ToString() => $"{Kind}/{Id}" + (Variant != 0 || Level != 1 ? $" v{Variant} l{Level}" : "") + (Lod != 0 ? $" lod{Lod}" : "") + (Part != null ? $" [{Part}]" : "");
}

/// <summary>[wyrdmark-assets] A located asset file and the manifest data around it.</summary>
public sealed class AssetLocation
{
    public AssetKey Key
    {
        get; init;
    }
    /// <summary>The content file, relative to the pack root (as the manifest has it) and absolute.</summary>
    public string File { get; init; } = "";
    public string FullPath { get; init; } = "";
    /// <summary>Content hash of the file when the manifest has one (<c>sha</c>), else null: the bake cache keys on it.</summary>
    public string? Sha
    {
        get; init;
    }
    /// <summary>The JSON object that names the file (the LOD, the build, the variant…), and the whole entry of the id.</summary>
    public JsonElement Element
    {
        get; init;
    }
    public JsonElement Entry
    {
        get; init;
    }
    /// <summary>LOD selection data when the file is one level of an entry's <c>lods</c>: its index, visible-up-to distance, shadow flag.</summary>
    public int Lod
    {
        get; init;
    }
    public float? LodDistance
    {
        get; init;
    }
    public bool? CastShadows
    {
        get; init;
    }
    /// <summary>The build's variant / level when the entry has <c>builds</c>.</summary>
    public int Variant
    {
        get; init;
    }
    public int Level { get; init; } = 1;
    /// <summary>Local bounds [minX, minY, minZ, maxX, maxY, maxZ] when the manifest has them.</summary>
    public float[]? Bounds
    {
        get; init;
    }
    public long Bytes
    {
        get; init;
    }
    public override string ToString() => $"{Key} → {File}";
}

/// <summary>[wyrdmark-assets] Options of <see cref="AssetCatalog.Open"/>.</summary>
public sealed class AssetCatalogOptions
{
    /// <summary>Folder of the manifests inside the root (default <c>manifests</c>).</summary>
    public string ManifestDir { get; init; } = "manifests";
    /// <summary>A pack's own lookup rule, tried before the conventions: (catalogue, key, the id's entry) → location, or null to
    /// fall back to the conventions.</summary>
    public Func<AssetCatalog, AssetKey, JsonElement, AssetLocation?>? Locator
    {
        get; init;
    }
}

/// <summary>
/// [wyrdmark-assets] The manifests of an asset pack. Thread-safe reads; manifests are parsed on first use (any thread).
/// <code>
/// var cat = AssetCatalog.Open("assets/port-assets");
/// var loc = cat.Locate(new AssetKey("veg", "beech", Lod: 1));        // → glb/veg/beech_lod1.….glb, LodDistance 120
/// foreach (var id in cat.Ids("creatures")) …
/// </code>
/// <para><b>Conventions</b> (a pack that follows them needs no code): <c>manifests/&lt;kind&gt;.json</c> holds
/// <c>{ "&lt;kind&gt;": { "&lt;id&gt;": entry } }</c> (or the id map at its root). An entry names its file with <c>file</c>, or
/// holds <c>lods: [{ i, dist, shadow, file }]</c>, <c>builds: [{ variant, level, file }]</c> or
/// <c>variants: { key: { file } }</c>; any object on the way may carry <c>sha</c> (content hash), <c>bounds</c>, <c>bytes</c>.</para>
/// </summary>
public sealed class AssetCatalog
{
    public string Root
    {
        get;
    }
    public AssetCatalogOptions Options
    {
        get;
    }
    private readonly ConcurrentDictionary<string, Lazy<JsonDocument?>> _docs = new(StringComparer.Ordinal);
    private readonly string[] _kinds;

    private AssetCatalog(string root, AssetCatalogOptions o)
    {
        Root = Path.GetFullPath(root);
        Options = o;
        var dir = Path.Combine(Root, o.ManifestDir);
        _kinds = Directory.Exists(dir)
            ? Directory.GetFiles(dir, "*.json").Select(Path.GetFileNameWithoutExtension).Where(n => n != null && !n.StartsWith('_')).Select(n => n!).OrderBy(n => n, StringComparer.Ordinal).ToArray()
            : Array.Empty<string>();
        foreach (var k in _kinds)
        {
            var kk = k;
            _docs[k] = new Lazy<JsonDocument?>(() => LoadDoc(kk), LazyThreadSafetyMode.ExecutionAndPublication);
        }
    }

    /// <summary>Open the pack at <paramref name="root"/> (its manifests are read lazily). Throws when the folder does not exist.</summary>
    public static AssetCatalog Open(string root, AssetCatalogOptions? options = null)
    {
        if (!Directory.Exists(root))
            throw new DirectoryNotFoundException($"[assets] asset pack folder '{root}' not found (or not readable by this process)");
        return new AssetCatalog(root, options ?? new AssetCatalogOptions());
    }

    /// <summary>The first existing folder of <paramref name="candidates"/> (a game's search order: its own <c>assets/</c> folder,
    /// an environment variable, a developer checkout), or null.</summary>
    public static string? FindRoot(params string?[] candidates)
    {
        foreach (var c in candidates)
            if (!string.IsNullOrWhiteSpace(c) && Directory.Exists(c) && Directory.Exists(Path.Combine(c, "manifests")))
                return Path.GetFullPath(c);
        return null;
    }

    /// <summary>Manifest names (file names without <c>.json</c>; files starting with <c>_</c> are run info, not listed).</summary>
    public IReadOnlyList<string> Kinds => _kinds;

    private JsonDocument? LoadDoc(string kind)
    {
        var p = Path.Combine(Root, Options.ManifestDir, kind + ".json");
        if (!File.Exists(p))
            return null;
        using var fs = File.OpenRead(p);
        return JsonDocument.Parse(fs, new JsonDocumentOptions { MaxDepth = 256 });
    }

    /// <summary>The whole manifest of <paramref name="kind"/> (its root object), or <c>default</c> when there is none.</summary>
    public JsonElement Manifest(string kind) => _docs.TryGetValue(kind, out var l) && l.Value is { } d ? d.RootElement : default;

    /// <summary>The id → entry map of <paramref name="kind"/>: the property named like the kind, else the root.</summary>
    public JsonElement Map(string kind)
    {
        var m = Manifest(kind);
        if (m.ValueKind != JsonValueKind.Object)
            return default;
        return m.TryGetProperty(kind, out var inner) && inner.ValueKind == JsonValueKind.Object ? inner : m;
    }

    /// <summary>Ids of <paramref name="kind"/>.</summary>
    public IEnumerable<string> Ids(string kind)
    {
        var m = Map(kind);
        if (m.ValueKind != JsonValueKind.Object)
            yield break;
        foreach (var p in m.EnumerateObject())
            yield return p.Name;
    }

    /// <summary>The manifest entry of (<paramref name="kind"/>, <paramref name="id"/>).</summary>
    public bool TryGet(string kind, string id, out JsonElement entry)
    {
        var m = Map(kind);
        if (m.ValueKind == JsonValueKind.Object && m.TryGetProperty(id, out entry))
            return true;
        entry = default;
        return false;
    }

    /// <summary>The element at a dotted path inside <paramref name="from"/> (<c>"bodies.0.file"</c>; numeric parts index arrays).</summary>
    public static bool TryPath(JsonElement from, string path, out JsonElement at)
    {
        at = from;
        foreach (var part in path.Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            if (at.ValueKind == JsonValueKind.Object && at.TryGetProperty(part, out var x))
            {
                at = x;
                continue;
            }
            if (at.ValueKind == JsonValueKind.Array && int.TryParse(part, out int i) && i >= 0 && i < at.GetArrayLength())
            {
                at = at[i];
                continue;
            }
            at = default;
            return false;
        }
        return true;
    }

    /// <summary>The file of <paramref name="key"/> (null when the entry, the selector or the file is missing). The pack's own
    /// <see cref="AssetCatalogOptions.Locator"/> first, then the conventions (see the class summary).</summary>
    public AssetLocation? Locate(AssetKey key)
    {
        if (!TryGet(key.Kind, key.Id, out var entry))
        {
            // a kind whose manifest is one object (not an id map): the id is a path inside it
            var m = Manifest(key.Kind);
            if (m.ValueKind != JsonValueKind.Object)
                return null;
            var inner = Map(key.Kind);
            if (!TryPath(inner, key.Id, out entry))
                return null;
        }
        if (Options.Locator?.Invoke(this, key, entry) is { } custom)
            return custom;
        var el = entry;
        int lod = 0;
        float? dist = null;
        bool? shadow = null;
        int variant = 0, level = 1;
        if (key.Part != null)
        {
            if (el.TryGetProperty("variants", out var vs) && vs.ValueKind == JsonValueKind.Object && vs.TryGetProperty(key.Part, out var v))
                el = v;
            else if (!TryPath(el, key.Part, out el))
                return null;
        }
        if (el.ValueKind == JsonValueKind.Object && !el.TryGetProperty("file", out _))
        {
            if (el.TryGetProperty("lods", out var lods) && lods.ValueKind == JsonValueKind.Array && lods.GetArrayLength() > 0)
            {
                JsonElement pick = default;
                foreach (var l in lods.EnumerateArray())
                if (l.TryGetProperty("i", out var li) && li.GetInt32() == key.Lod)
                {
                    pick = l;
                    break;
                }
                if (pick.ValueKind != JsonValueKind.Object)
                {
                    if (key.Lod < 0 || key.Lod >= lods.GetArrayLength())
                        return null;
                    pick = lods[key.Lod];
                }
                el = pick;
                lod = key.Lod;
                if (pick.TryGetProperty("dist", out var d) && d.ValueKind == JsonValueKind.Number)
                    dist = d.GetSingle();
                if (pick.TryGetProperty("shadow", out var s) && s.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    shadow = s.GetBoolean();
            }
            else if (el.TryGetProperty("builds", out var builds) && builds.ValueKind == JsonValueKind.Array && builds.GetArrayLength() > 0)
            {
                JsonElement best = default;
                int bestScore = int.MaxValue;
                foreach (var b in builds.EnumerateArray())
                {
                    int bv = b.TryGetProperty("variant", out var x) && x.ValueKind == JsonValueKind.Number ? x.GetInt32() : 0;
                    int bl = b.TryGetProperty("level", out var y) && y.ValueKind == JsonValueKind.Number ? y.GetInt32() : 1;
                    int score = Math.Abs(bv - key.Variant) * 1000 + Math.Abs(bl - key.Level);
                    if (score < bestScore)
                    {
                        bestScore = score;
                        best = b;
                        variant = bv;
                        level = bl;
                    }
                }
                el = best;
            }
        }
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty("file", out var f) || f.GetString() is not { Length: > 0 } file)
            return null;
        return Make(key, el, entry, file, lod, dist, shadow, variant, level);
    }

    /// <summary>A location for <paramref name="file"/> described by <paramref name="element"/> (for custom locators).</summary>
    public AssetLocation Make(AssetKey key, JsonElement element, JsonElement entry, string file, int lod = 0, float? lodDistance = null, bool? castShadows = null, int variant = 0, int level = 1)
    {
        float[]? bounds = null;
        if (element.TryGetProperty("bounds", out var bb) && bb.ValueKind == JsonValueKind.Array && bb.GetArrayLength() == 6)
        {
            bounds = new float[6];
            int i = 0;
            foreach (var e in bb.EnumerateArray())
                bounds[i++] = e.GetSingle();
        }
        return new AssetLocation
        {
            Key = key,
            File = file,
            FullPath = FullPath(file),
            Element = element,
            Entry = entry,
            Sha = element.TryGetProperty("sha", out var sh) ? sh.GetString() : ShaFromName(file),
            Lod = lod,
            LodDistance = lodDistance,
            CastShadows = castShadows,
            Variant = variant,
            Level = level,
            Bounds = bounds,
            Bytes = element.TryGetProperty("bytes", out var by) && by.ValueKind == JsonValueKind.Number ? by.GetInt64() : 0,
        };
    }

    /// <summary>Every LOD of an entry with <c>lods</c> (empty otherwise), in order.</summary>
    public IReadOnlyList<AssetLocation> Lods(string kind, string id)
    {
        var r = new List<AssetLocation>();
        if (!TryGet(kind, id, out var e) || !e.TryGetProperty("lods", out var lods) || lods.ValueKind != JsonValueKind.Array)
            return r;
        foreach (var l in lods.EnumerateArray())
        {
            int i = l.TryGetProperty("i", out var li) ? li.GetInt32() : r.Count;
            if (Locate(new AssetKey(kind, id, Lod: i)) is { } loc)
                r.Add(loc);
        }
        return r;
    }

    /// <summary>The absolute path of a pack-relative file.</summary>
    public string FullPath(string relative) => Path.GetFullPath(Path.Combine(Root, relative));

    /// <summary>Every content file the manifests name (<c>file</c> / <c>png</c> / <c>rawFile</c> strings under the pack root,
    /// deduplicated) with the nearest object around it — the input of a full preload, a bake or a verifier.</summary>
    public IEnumerable<(string File, JsonElement Element, string Kind)> Files(string? extension = ".glb")
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<(string, JsonElement, string)>();
        foreach (var k in _kinds)
            Walk(Manifest(k), k, list, seen, extension);
        return list;
    }

    private static void Walk(JsonElement v, string kind, List<(string, JsonElement, string)> list, HashSet<string> seen, string? ext)
    {
        if (v.ValueKind == JsonValueKind.Array)
        {
            foreach (var x in v.EnumerateArray())
                Walk(x, kind, list, seen, ext);
            return;
        }
        if (v.ValueKind != JsonValueKind.Object)
            return;
        if (v.TryGetProperty("file", out var f) && f.ValueKind == JsonValueKind.String && f.GetString() is { } fs
            && (ext == null || fs.EndsWith(ext, StringComparison.OrdinalIgnoreCase)) && seen.Add(fs))
            list.Add((fs, v, kind));
        foreach (var p in v.EnumerateObject())
        if (p.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
            Walk(p.Value, kind, list, seen, ext);
    }

    /// <summary>The content hash in a content-addressed file name (<c>name.&lt;hex&gt;.ext</c>), or null.</summary>
    public static string? ShaFromName(string file)
    {
        var n = Path.GetFileNameWithoutExtension(file);
        int dot = n.LastIndexOf('.');
        if (dot < 0)
            return null;
        var h = n[(dot + 1)..];
        return h.Length >= 8 && h.All(Uri.IsHexDigit) ? h : null;
    }
}
