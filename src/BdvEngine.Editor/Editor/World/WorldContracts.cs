// [wyrdmark-editor] Open-world editor tools: the contracts a game implements to teach the editor its world
// (docs/native/editor_world.md). Every member but the first few is optional; a game that implements nothing still gets
// every panel (World Map from a top-down capture of the live scene, the engine systems' debug views, the project's
// models in the Gallery, Data Tables typed by its C# classes).
//
// Put the classes anywhere in the game's project (convention: <Game>/EditorExt/); the editor finds them by reflection in
// the game's assemblies (the game, its referenced *.Sim library, a sketch's own assembly) and makes one instance each
// (public parameterless constructor). They run on the main thread unless a member says otherwise.
using System.Numerics;
using System.Text.Json;

namespace BdvEngine.Editor;

/// <summary>An axis-aligned world rectangle on the ground plane (metres). The map draws +X to the right and −Z up
/// (north at the top), as WYRDMARK's TS map and most top-down maps do.</summary>
public readonly record struct WorldMapBounds(double MinX, double MinZ, double MaxX, double MaxZ)
{
    public double Width => MaxX - MinX;
    public double Depth => MaxZ - MinZ;
    public Vector2 Center => new((float)((MinX + MaxX) * 0.5), (float)((MinZ + MaxZ) * 0.5));
    public bool Contains(double x, double z) => x >= MinX && x <= MaxX && z >= MinZ && z <= MaxZ;
    public static WorldMapBounds Around(double x, double z, double half) => new(x - half, z - half, x + half, z + half);
}

/// <summary>A pin on the world map: a location, a boss altar, a spawn point… <paramref name="Color"/> is 0xRRGGBB (0 = the
/// category's colour). <paramref name="Target"/>: an object the Inspector shows when the pin is clicked (the game's def or
/// record), or null.</summary>
public sealed record WorldMapPin(string Id, string Label, double X, double Z, string Category = "", uint Color = 0,
    string? Detail = null, object? Target = null, double? Y = null);

/// <summary>
/// The game's world for the <b>World Map</b> panel: a raster of the whole world, pins, and teleports.
/// <code>
/// public sealed class MyMap : IWorldMapProvider
/// {
///     public string Name => "My World";
///     public WorldMapBounds Bounds => new(-5000, -5000, 5000, 5000);
///     public byte[] Raster(string layer, int size) => MyMapgen.Rgba(size);          // worker thread
///     public IEnumerable&lt;WorldMapPin&gt; Pins() => World.Places.Select(p => new WorldMapPin(p.Id, p.Name, p.X, p.Z, p.Kind));
///     public double? HeightAt(double x, double z) => World.Gen.Height(x, z);
/// }
/// </code>
/// </summary>
public interface IWorldMapProvider
{
    string Name
    {
        get;
    }
    /// <summary>The world rectangle the raster covers.</summary>
    WorldMapBounds Bounds
    {
        get;
    }
    /// <summary>Raster layers the map can show ("Biomes", "Height", …); the first is the default.</summary>
    IReadOnlyList<string> Layers => ["Map"];
    /// <summary>RGBA8, <paramref name="size"/> × <paramref name="size"/>, row 0 = the north edge (MinZ). Called on a worker thread
    /// (the panel shows a progress note meanwhile); the editor caches the result per (layer, size, <see cref="RasterKey"/>).</summary>
    byte[] Raster(string layer, int size);
    /// <summary>Changes when the world the raster shows changes (a new seed): the editor re-rasterizes. Default: never.</summary>
    string RasterKey => "";
    /// <summary>Every pin (main thread, called when the panel needs them — cache in the provider if it is costly).</summary>
    IEnumerable<WorldMapPin> Pins() => Array.Empty<WorldMapPin>();
    /// <summary>A line about a spot for the hover tooltip ("Gloamwood · 23.4 m"). Any thread; null = nothing.</summary>
    string? Describe(double x, double z) => null;
    /// <summary>The ground height for teleports and overlays (null = unknown: the editor raycasts the scene).</summary>
    double? HeightAt(double x, double z) => null;
    /// <summary>The player now (drawn as a marker; null = no player).</summary>
    Vector3? Player => null;
    /// <summary>Move the PLAYER to <paramref name="to"/> (y = ground). False = the game has no player yet (the editor camera
    /// goes there instead).</summary>
    bool TeleportPlayer(Vector3 to) => false;
}

/// <summary>One item of the <b>Gallery</b>: a creature, a building piece, a tree… <paramref name="ModelPath"/> is a GLB/glTF the
/// editor can thumbnail and instance (absolute, or relative to the provider's <see cref="IAssetGallerySource.Root"/>).
/// <paramref name="Facts"/> are shown under the preview (tris, LOD distances, clips…). <paramref name="Snippet"/> is the C# that
/// makes it in the game (copied by the panel).</summary>
public sealed record GalleryItem(string Id, string Category, string? ModelPath, string? Label = null, string? Detail = null,
    IReadOnlyDictionary<string, string>? Facts = null, string? IconPath = null, string? Snippet = null, object? Target = null);

/// <summary>
/// The game's content for the <b>Gallery</b> panel (pieces, creatures, items… from an asset pack or manifests).
/// <see cref="Items"/> runs on a worker thread once per category (cache-friendly); <see cref="Spawn"/> on the main thread.
/// Without a source the Gallery lists the project's model files by folder.
/// </summary>
public interface IAssetGallerySource
{
    string Name
    {
        get;
    }
    /// <summary>Folder relative model paths resolve against (null = the project folder).</summary>
    string? Root => null;
    /// <summary>The categories in display order ("pieces", "creatures", …).</summary>
    IReadOnlyList<string> Categories
    {
        get;
    }
    /// <summary>Every item of a category (worker thread).</summary>
    IEnumerable<GalleryItem> Items(string category);
    /// <summary>A one-line note under the panel's title ("raw export, neutral material"), or null.</summary>
    string? Note => null;
    /// <summary>Put the item into the running game at <paramref name="at"/> (its own spawn code). False = the editor instances
    /// the model file there instead (an editor node).</summary>
    bool Spawn(GalleryItem item, Vector3 at) => false;
}

/// <summary>
/// The game's data tables for <b>Data Tables</b>: where they live, the live objects the running game loaded them into (so an
/// edit lands in the simulation at once), how to reload one, the JSON options the game reads them with (the C# round-trip
/// check) and a reference copy to diff against (WYRDMARK: the TS game's export). Everything is optional; without a source the
/// panel types files by matching C# classes and applies edits through the loader's static members (docs/EDITOR_ASSETS.md).
/// </summary>
public interface IDataTableSource
{
    string Name
    {
        get;
    }
    /// <summary>Folders of the game's tables (absolute), listed first in the panel.</summary>
    IEnumerable<string> Folders => Array.Empty<string>();
    /// <summary>The C# class <paramref name="file"/> (absolute path) deserialises into, or null to let the editor match one.</summary>
    Type? FileType(string file) => null;
    /// <summary>The live object the game keeps for top-level key <paramref name="key"/> of <paramref name="file"/>: the list of
    /// defs its registry holds (in file order, the same objects every system reads), a dictionary, or one object. The editor
    /// writes an edited value into it in place. Null = no live counterpart (the edit goes through <see cref="Reload"/>).</summary>
    object? LiveRoot(string file, string key) => null;
    /// <summary>Rows added, removed or re-keyed (or no live counterpart): load the file into the running game again. Returns a
    /// note for the status line, or null when the game cannot reload it.</summary>
    string? Reload(string file) => null;
    /// <summary>The options the game deserialises with (for the round trip that validates a file against the C# records).</summary>
    JsonSerializerOptions? JsonOptions => null;
    /// <summary>The reference copy of <paramref name="file"/> to diff against (absolute path; null = none).</summary>
    string? ReferenceFile(string file) => null;
    /// <summary>Refresh the reference copies (e.g. export the tables from the original game again). Runs on a worker thread;
    /// returns a message. Null implementation = no refresh button.</summary>
    string? RefreshReference(Action<string> progress) => null;
    /// <summary>Whether <see cref="RefreshReference"/> does anything (shows the button).</summary>
    bool CanRefreshReference => false;
}

/// <summary>
/// An extra debug view of a world system for the debug panels (Streaming, Physics 3D, Navigation, Instancing) — the game's
/// own streamer, a tiled nav mesh, a crowd. <see cref="Category"/> picks the panel ("streaming", "physics", "nav",
/// "instancing"; anything else lands in Navigation's "Other"). <see cref="Stats"/> fills a table; <see cref="Draw"/> adds lines
/// to the viewport overlay (only while its overlay is on).
/// </summary>
public interface IWorldDebugSource
{
    string Name
    {
        get;
    }
    string Category
    {
        get;
    }
    /// <summary>Rows of (label, value) for the panel (main thread, every frame the panel shows).</summary>
    IEnumerable<(string Label, string Value)> Stats() => Array.Empty<(string, string)>();
    /// <summary>Add debug geometry around <paramref name="eye"/> (main thread, every frame the overlay is on).</summary>
    void Draw(EditorDebugLines lines, Vector3 eye, float radius)
    {
    }
}
