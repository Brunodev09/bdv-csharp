using System.Text.Json.Nodes;

namespace BdvEngine;

/// <summary>
/// A scene's <c>Load.*</c>: load assets under a key, usually in <see cref="GameScene.Preload"/>, then use the key:
/// <code>
/// Load.Model("coach", "models/stagecoach.glb");    // Add.Model("coach")
/// Load.Image("hero", "sprites/hero.png");          // Add.Sprite("hero")
/// Load.Audio("smash", "audio/wood_smash.wav");     // Sound.Play("smash")
/// Load.Font("title", "fonts/title.ttf", 48);       // FontManager.Get("title")
/// Load.Json("waves", "data/waves.json");           // Load.GetJson("waves")
/// </code>
/// Paths are resolved the way each engine loader resolves them (relative to the game's content folder). A key is
/// loaded once for the whole game: every scene can use it, and loading it again with the same path does nothing (a
/// scene that restarts runs its Preload again).
/// </summary>
public sealed class AssetLoader
{
    /// <summary>What kind of asset a key names.</summary>
    public enum AssetType
    {
        Image,
        Model,
        Audio,
        Font,
        Json,
    }

    private sealed record Asset(AssetType Type, string Path, object? Value);

    private static readonly Dictionary<string, Asset> Loaded = new(StringComparer.Ordinal);
    private readonly List<string> _keys = new();

    /// <summary>The keys this scene loaded.</summary>
    public IReadOnlyList<string> Keys => _keys;

    /// <summary>An image for sprites (a sprite material named <paramref name="key"/>).</summary>
    public void Image(string key, string path)
    {
        if (IsLoaded(key, AssetType.Image, path))
            return;
        MaterialManager.Register(new Material(key, path, Color.White));
        Remember(key, new Asset(AssetType.Image, path, ReadImageSize(path)));
    }

    /// <summary>A .glb model; <c>Add.Model(key)</c> places copies of it.</summary>
    public void Model(string key, string path)
    {
        if (IsLoaded(key, AssetType.Model, path))
            return;
        Remember(key, new Asset(AssetType.Model, path, null));
    }

    /// <summary>A sound (wav, ogg, mp3, flac) for <c>Sound.Play(key)</c>.</summary>
    public void Audio(string key, string path)
    {
        if (IsLoaded(key, AssetType.Audio, path))
            return;
        AudioManager.Load(key, path);
        Remember(key, new Asset(AssetType.Audio, path, null));
    }

    /// <summary>A TTF/OTF font at <paramref name="pixelHeight"/>, registered as <paramref name="key"/> with
    /// <see cref="FontManager"/>.</summary>
    public void Font(string key, string path, int pixelHeight = 64)
    {
        if (IsLoaded(key, AssetType.Font, path))
            return;
        var font = new Font(key, ContentPath.Resolve(path), pixelHeight);
        FontManager.Register(font);
        Remember(key, new Asset(AssetType.Font, path, font));
    }

    /// <summary>A JSON file, parsed once; read it with <see cref="GetJson"/>.</summary>
    public void Json(string key, string path)
    {
        if (IsLoaded(key, AssetType.Json, path))
            return;
        var json = JsonNode.Parse(File.ReadAllText(ContentPath.Resolve(path)));
        Remember(key, new Asset(AssetType.Json, path, json));
    }

    /// <summary>Is <paramref name="key"/> loaded (by any scene)?</summary>
    public bool Has(string key) => Loaded.ContainsKey(key);

    /// <summary>The JSON loaded as <paramref name="key"/>.</summary>
    public JsonNode? GetJson(string key) => (JsonNode?)Find(key, AssetType.Json).Value;

    /// <summary>The path <paramref name="key"/> was loaded from, checking it names a <paramref name="type"/>.</summary>
    public string PathOf(string key, AssetType type) => Find(key, type).Path;

    /// <summary>The pixel size of the image loaded as <paramref name="key"/> (100 × 100 when the file could not be
    /// read: the engine logs the missing file when it loads the texture).</summary>
    public (int Width, int Height) ImageSize(string key)
        => Find(key, AssetType.Image).Value as (int, int)? ?? (100, 100);

    private static (int Width, int Height)? ReadImageSize(string path)
    {
        string resolved = AssetManager.ResolvePath(path);
        if (!File.Exists(resolved))
            return null;
        using var stream = File.OpenRead(resolved);
        var info = StbImageSharp.ImageInfo.FromStream(stream);
        return info is { } found ? (found.Width, found.Height) : null;
    }

    /// <summary>What <paramref name="key"/> was loaded as and from which file, or null.</summary>
    internal static (AssetType Type, string Path)? Describe(string key)
        => Loaded.TryGetValue(key, out var asset) ? (asset.Type, asset.Path) : null;

    private static Asset Find(string key, AssetType type)
    {
        if (!Loaded.TryGetValue(key, out var asset))
        {
            string missing = $"No asset is loaded as \"{key}\": call Load.{type}(\"{key}\", path) first.";
            throw new KeyNotFoundException(missing);
        }
        if (asset.Type != type)
            throw new ArgumentException($"\"{key}\" is loaded as {asset.Type}, not {type}.");
        return asset;
    }

    private static bool IsLoaded(string key, AssetType type, string path)
        => Loaded.TryGetValue(key, out var asset) && asset.Type == type && asset.Path == path;

    private void Remember(string key, Asset asset)
    {
        Loaded[key] = asset;
        if (!_keys.Contains(key))
            _keys.Add(key);
    }
}
