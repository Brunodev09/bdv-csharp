using System.Globalization;
using System.Numerics;

namespace BdvEngine;

/// <summary>
/// A scene's <c>Add.*</c>: every method makes a real <see cref="SimObject"/> with its <see cref="IComponent"/>, puts it
/// under the scene's <see cref="GameScene.Root"/> and returns it for fluent placement:
/// <code>
/// Add.Box(1, 1, 1, Materials.Standard(Color.Red)).At(0, 0.5f, 0).WithBehavior(new Spin());
/// Add.Model("coach").At(0, 0, 0);
/// Add.Sprite("hero").At(400, 300);
/// Add.Light(LightType.Point, Color.Orange, intensity: 4f).AttachTo(coach).At(0, 2.5f, -1.8f);
/// </code>
/// Meshes of the same shape and size are shared, so many boxes draw instanced.
/// </summary>
public sealed class ObjectFactory
{
    private readonly GameScene _scene;

    internal ObjectFactory(GameScene scene) => _scene = scene;

    /// <summary>An empty object: a pivot or a group to attach others to.</summary>
    public SimObject Container(string name = "container") => Place(NewObject(name));

    /// <summary>An object drawing <paramref name="mesh"/> with <paramref name="material"/>.</summary>
    public SimObject Mesh(Mesh mesh, Material material, string? name = null)
        => MeshObject(new MeshComponent(mesh, material), name ?? "mesh");

    /// <summary>An object drawing <paramref name="mesh"/> with the material registered as
    /// <paramref name="materialName"/> (what <c>Materials.Standard(color)</c> returns).</summary>
    public SimObject Mesh(Mesh mesh, string materialName, string? name = null)
        => MeshObject(new MeshComponent(mesh, materialName), name ?? "mesh");

    /// <summary>A box of <paramref name="width"/> × <paramref name="height"/> × <paramref name="depth"/> metres,
    /// centred on its position.</summary>
    public SimObject Box(float width, float height, float depth, Material material, string? name = null)
        => Mesh(BoxMesh(width, height, depth), material, name ?? "box");

    /// <inheritdoc cref="Box(float, float, float, Material, string?)"/>
    public SimObject Box(float width, float height, float depth, string materialName, string? name = null)
        => Mesh(BoxMesh(width, height, depth), materialName, name ?? "box");

    /// <summary>A sphere of <paramref name="radius"/> metres.</summary>
    public SimObject Sphere(float radius, Material material, string? name = null)
        => Mesh(SphereMesh(radius), material, name ?? "sphere");

    /// <inheritdoc cref="Sphere(float, Material, string?)"/>
    public SimObject Sphere(float radius, string materialName, string? name = null)
        => Mesh(SphereMesh(radius), materialName, name ?? "sphere");

    /// <summary>A flat plane of <paramref name="width"/> × <paramref name="depth"/> metres facing up (+Y).</summary>
    public SimObject Plane(float width, float depth, Material material, string? name = null)
        => Mesh(PlaneMesh(width, depth), material, name ?? "plane");

    /// <inheritdoc cref="Plane(float, float, Material, string?)"/>
    public SimObject Plane(float width, float depth, string materialName, string? name = null)
        => Mesh(PlaneMesh(width, depth), materialName, name ?? "plane");

    /// <summary>An upright cylinder of <paramref name="radius"/> and <paramref name="height"/> metres.</summary>
    public SimObject Cylinder(float radius, float height, Material material, string? name = null)
        => Mesh(CylinderMesh(radius, height), material, name ?? "cylinder");

    /// <inheritdoc cref="Cylinder(float, float, Material, string?)"/>
    public SimObject Cylinder(float radius, float height, string materialName, string? name = null)
        => Mesh(CylinderMesh(radius, height), materialName, name ?? "cylinder");

    /// <summary>A copy of the model loaded as <paramref name="assetKey"/> (<c>Load.Model</c>): its node tree, meshes
    /// and materials, rooted at the returned object.</summary>
    public SimObject Model(string assetKey, string? name = null)
    {
        string path = _scene.Load.PathOf(assetKey, AssetLoader.AssetType.Model);
        var root = GlbLoader.Load(path, _scene.World.NextId);
        // so the editor's Save writes the node back as a reference to the model file
        root.Source = path;
        root.SourceKind = AssetKind.Model;
        if (name != null)
            root.Name = name;
        return Place(root);
    }

    /// <summary>A 2D sprite of the image loaded as <paramref name="assetKey"/> (<c>Load.Image</c>), the image's size in
    /// world units (or <paramref name="width"/> × <paramref name="height"/>) with its top-left corner at the object's
    /// position, for a 2D (orthographic) camera. It draws in the sprite batcher's <paramref name="layer"/>: Ground in
    /// the order added, Object sorted by its feet (y), then the overlay tiers.</summary>
    public SimObject Sprite(string assetKey, SpriteLayer layer = SpriteLayer.Object, string? name = null,
        float? width = null, float? height = null)
    {
        var (imageWidth, imageHeight) = _scene.Load.ImageSize(assetKey);
        var data = new SpriteComponentData
        {
            Name = assetKey,
            MaterialName = assetKey,
            Width = width ?? imageWidth,
            Height = height ?? imageHeight,
        };
        var sprite = new SpriteComponent(data);
        sprite.Sprite.Layer = layer;
        var obj = NewObject(name ?? assetKey);
        obj.AddComponent(sprite);
        return Place(obj);
    }

    /// <summary>A drawing surface: what is drawn on <paramref name="canvas"/> (the HTML canvas API) shows with its
    /// top-left corner at the object's position, the canvas's size in world units (or <paramref name="width"/> ×
    /// <paramref name="height"/>), for a 2D (orthographic) camera. <paramref name="pixelated"/> keeps hard pixels when
    /// it is scaled up.
    /// <code>
    /// var stage = new Canvas2D(960, 540) { Accelerated = true };
    /// Add.Canvas(stage, SpriteLayer.Ground);
    /// stage.fillRect(10, 10, 40, 40);   // now or in any later frame
    /// </code></summary>
    public SimObject Canvas(Canvas2D canvas, SpriteLayer layer = SpriteLayer.Object, string name = "canvas",
        float? width = null, float? height = null, bool pixelated = true)
    {
        var obj = NewObject(name);
        obj.AddComponent(new CanvasComponent(canvas, width ?? canvas.width, height ?? canvas.height, pixelated)
        {
            Layer = layer,
        });
        return Place(obj);
    }

    /// <summary>A 2D sprite playing frames of the sprite sheet loaded as <paramref name="assetKey"/>: frames of
    /// <paramref name="frameWidth"/> × <paramref name="frameHeight"/> pixels, in <paramref name="sequence"/> order
    /// (default: 0, 1, … <paramref name="frameCount"/> − 1), drawn in <paramref name="layer"/>.</summary>
    public SimObject AnimatedSprite(string assetKey, int frameWidth, int frameHeight, int frameCount,
        int[]? sequence = null, SpriteLayer layer = SpriteLayer.Object, string? name = null)
    {
        _scene.Load.PathOf(assetKey, AssetLoader.AssetType.Image);
        var data = new AnimatedSpriteComponentData
        {
            Name = assetKey,
            MaterialName = assetKey,
            FrameWidth = frameWidth,
            FrameHeight = frameHeight,
            FrameCount = frameCount,
            FrameSequence = sequence ?? Enumerable.Range(0, frameCount).ToArray(),
        };
        var sprite = new AnimatedSpriteComponent(data);
        sprite.Sprite.Layer = layer;
        var obj = NewObject(name ?? assetKey);
        obj.AddComponent(sprite);
        return Place(obj);
    }

    /// <summary>A light: a point or spot light at the object's position reaching <paramref name="range"/> metres, or a
    /// directional light (a sun) shining along <paramref name="direction"/> (straight down by default). A spot light
    /// points along <paramref name="direction"/> too.</summary>
    public SimObject Light(LightType type, Color color, float intensity = 1f, float range = 12f,
        Vector3? direction = null, string? name = null)
    {
        var obj = NewObject(name ?? type.ToString().ToLowerInvariant() + "_light");
        var light = new LightComponent
        {
            Type = type,
            Color = new Vector3(color.RFloat, color.GFloat, color.BFloat),
            Intensity = intensity,
            Range = range,
        };
        if (direction is { } travel)
            light.Direction = Vector3.Normalize(travel);
        obj.AddComponent(light);
        return Place(obj);
    }

    /// <summary>A 2D particle emitter at the object's position (<see cref="ParticleComponent"/>).</summary>
    public SimObject Particles(ParticleConfig config, string? name = null)
    {
        var obj = NewObject(name ?? "particles");
        obj.AddComponent(new ParticleComponent(config));
        return Place(obj);
    }

    private SimObject NewObject(string name) => new(_scene.World.NextId(), name);

    private SimObject MeshObject(MeshComponent mesh, string name)
    {
        var obj = NewObject(name);
        obj.AddComponent(mesh);
        return Place(obj);
    }

    private static Mesh BoxMesh(float width, float height, float depth)
        => SharedMesh("box", () => Geometry.Box(width, height, depth), width, height, depth);

    private static Mesh SphereMesh(float radius) => SharedMesh("sphere", () => Geometry.Sphere(radius), radius);

    private static Mesh PlaneMesh(float width, float depth)
        => SharedMesh("plane", () => Geometry.Plane(width, depth).RotateX(-MathF.PI / 2), width, depth);

    private static Mesh CylinderMesh(float radius, float height)
        => SharedMesh("cylinder", () => Geometry.Cylinder(radius, radius, height), radius, height);

    private SimObject Place(SimObject obj)
    {
        _scene.Root.AddChild(obj);
        return obj;
    }

    // one shared mesh per shape and size: the renderer instances objects that share a mesh and a material
    private static Mesh SharedMesh(string shape, Func<Geometry> build, params float[] size)
    {
        var key = shape + ":" + string.Join(",", size.Select(v => v.ToString("R", CultureInfo.InvariantCulture)));
        return Primitives.Custom("framework:" + key, build).Mesh;
    }
}
