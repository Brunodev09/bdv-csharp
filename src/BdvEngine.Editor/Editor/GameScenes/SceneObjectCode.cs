using System.Globalization;
using System.Numerics;

namespace BdvEngine.Editor;

/// <summary>The lines of scene code that make a new object: <c>Add.Box(1, 1, 1, …, "crate").At(2, 0.5f, 0);</c> in
/// Create, and <c>Load.Model("coach", "models/coach.glb");</c> in Preload for a file the scene does not load
/// yet.</summary>
internal static class SceneObjectCode
{
    /// <summary>What can be added, with the label the panel shows.</summary>
    public static readonly (string Kind, string Label)[] Kinds =
    {
        ("box", "Box"), ("sphere", "Sphere"), ("cylinder", "Cylinder"), ("plane", "Plane"), ("light", "Point light"),
        ("sun", "Sun light"), ("model", "Model"), ("sprite", "Sprite"), ("container", "Empty container"),
    };

    /// <summary>Does this kind show an asset (a loaded key, or a file to load)?</summary>
    public static bool NeedsAsset(string kind) => kind is "model" or "sprite";

    /// <summary>The lines for a new <paramref name="kind"/> named <paramref name="name"/> at <paramref name="at"/>.
    /// <paramref name="asset"/>: a key the scene has loaded, or a file path under the project.</summary>
    public static IReadOnlyList<(string Method, string Code)> Lines(string kind, string name, Vector3 at, string? asset)
    {
        string label = Quote(name);
        if (!NeedsAsset(kind))
            return new[] { ("Create", Shape(kind, label, at)) };
        if (string.IsNullOrWhiteSpace(asset))
            throw new ArgumentException($"a {kind} needs an asset: a key the scene has loaded, or a file");
        bool sprite = kind == "sprite";
        bool loaded = AssetLoader.Describe(asset) != null;
        string key = loaded ? asset : Path.GetFileNameWithoutExtension(asset);
        string make = sprite
            ? $"Add.Sprite({Quote(key)}, name: {label}).At({Number(at.X)}, {Number(at.Y)});"
            : $"Add.Model({Quote(key)}, {label}){Place(at)};";
        if (loaded)
            return new[] { ("Create", make) };
        string load = $"Load.{(sprite ? "Image" : "Model")}({Quote(key)}, {Quote(asset.Replace('\\', '/'))});";
        return new[] { ("Preload", load), ("Create", make) };
    }

    private static string Shape(string kind, string label, Vector3 at)
    {
        string material = $"Materials.Standard({label}, new Color(200, 160, 96))";
        return kind switch
        {
            "box" => $"Add.Box(1, 1, 1, {material}, {label}){Place(Raised(at, 0.5f))};",
            "sphere" => $"Add.Sphere(0.5f, {material}, {label}){Place(Raised(at, 0.5f))};",
            "cylinder" => $"Add.Cylinder(0.5f, 1, {material}, {label}){Place(Raised(at, 0.5f))};",
            "plane" => $"Add.Plane(4, 4, {material}, {label}){Place(Raised(at, 0.01f))};",
            "light" => "Add.Light(LightType.Point, new Color(255, 232, 192), intensity: 6f, range: 12f, "
                + $"name: {label}){Place(Raised(at, 2.5f))};",
            "sun" => "Add.Light(LightType.Directional, new Color(255, 244, 228), intensity: 1.4f, "
                + $"direction: new System.Numerics.Vector3(-0.5f, -1f, -0.35f), name: {label});",
            "container" => $"Add.Container({label}){Place(at)};",
            _ => throw new ArgumentException(
                $"no kind of object '{kind}' (have: {string.Join(", ", Kinds.Select(known => known.Kind))})"),
        };
    }

    // standing on the point instead of half sunk into it
    private static Vector3 Raised(Vector3 at, float by) => at + new Vector3(0, by, 0);

    private static string Place(Vector3 at) => $".At({Number(at.X)}, {Number(at.Y)}, {Number(at.Z)})";

    /// <summary><c>2</c>, <c>0.5f</c>, <c>-1.25f</c>: centimetres are fine enough for a new object.</summary>
    private static string Number(float value)
    {
        double rounded = Math.Round(value, 2);
        string text = (rounded == 0 ? 0 : rounded).ToString(CultureInfo.InvariantCulture);
        return text.Contains('.') ? text + "f" : text;
    }

    private static string Quote(string text) => "\"" + text.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
}
