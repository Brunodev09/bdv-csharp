namespace BdvEngine;

/// <summary>
/// A mesh awaiting placement — returned by <see cref="Primitives"/> and consumed by
/// <see cref="World.Add(MeshSpec)"/>, which wraps it in a <see cref="SimObject"/>. The material
/// is attached later via <see cref="ObjectHandle.Material"/> (a MeshComponent needs its material
/// name up front, so we can't build it until the fluent chain supplies one).
/// </summary>
public readonly struct MeshSpec
{
    public readonly Mesh Mesh;
    public MeshSpec(Mesh mesh) => Mesh = mesh;

    /// <summary><c>w.Add(mesh)</c> — any <see cref="Mesh"/> (e.g. from <see cref="Geometry.ToMesh"/>)
    /// can be added directly. Reuse one Mesh instance across adds so the copies instance.</summary>
    public static implicit operator MeshSpec(Mesh mesh) => new(mesh);
}

/// <summary>
/// Built-in primitive meshes — the Three.js <c>BoxGeometry</c>/<c>SphereGeometry</c>/<c>PlaneGeometry</c>
/// equivalent. Thin wrappers over the existing procedural <see cref="Mesh"/> factories.
/// </summary>
public static class Primitives
{
    // Meshes are SHARED per spec. Two reasons: 841 identical cubes should not be 841 GPU buffers,
    // and the renderer batches instanced draws by (mesh, material) — so a loop calling Cube() would
    // otherwise defeat instancing entirely by handing out a distinct mesh every time.
    // Mesh.Cube()/Sphere()/Plane() still return a fresh, privately-owned mesh when you need one.
    private static readonly Dictionary<string, Mesh> _shared = new();

    public static MeshSpec Cube() => new(Shared("cube", Mesh.Cube));

    public static MeshSpec Sphere(int segments = 24, int rings = 16)
        => new(Shared($"sphere:{segments},{rings}", () => Mesh.Sphere(segments, rings)));

    public static MeshSpec Plane(float size = 1f)
        => new(Shared($"plane:{size.ToString(System.Globalization.CultureInfo.InvariantCulture)}",
                      () => Mesh.Plane(size)));

    // ── procedural shapes: Geometry-backed, shared per spec exactly like the three above ─────
    // Sized like Cube()/Sphere(): they fit a unit box centred on the origin by default. For the full
    // three.js parameter sets (partial arcs, segment counts per axis, bevels) use Geometry.* directly.

    /// <summary>Box with rounded edges (unit by default); each face carries a full 0..1 UV square.</summary>
    public static MeshSpec RoundedBox(float width = 1, float height = 1, float depth = 1, float radius = 0.08f, int segments = 3)
        => Custom(Key("roundedbox", width, height, depth, radius, segments), () => Geometry.RoundedBox(width, height, depth, radius, segments));

    /// <summary>Cylinder along Y, centred (radius 0.5, height 1 by default). Different radii make a frustum.</summary>
    public static MeshSpec Cylinder(float radiusTop = 0.5f, float radiusBottom = 0.5f, float height = 1, int radialSegments = 24)
        => Custom(Key("cylinder", radiusTop, radiusBottom, height, radialSegments), () => Geometry.Cylinder(radiusTop, radiusBottom, height, radialSegments));

    /// <summary>Cone along Y, base at −height/2, tip at +height/2.</summary>
    public static MeshSpec Cone(float radius = 0.5f, float height = 1, int radialSegments = 24)
        => Custom(Key("cone", radius, height, radialSegments), () => Geometry.Cone(radius, height, radialSegments));

    /// <summary>Capsule along Y: total height = length + 2·radius (1 by default).</summary>
    public static MeshSpec Capsule(float radius = 0.25f, float length = 0.5f, int capSegments = 4, int radialSegments = 16)
        => Custom(Key("capsule", radius, length, capSegments, radialSegments), () => Geometry.Capsule(radius, length, capSegments, radialSegments));

    /// <summary>Torus lying FLAT (ring around the Y axis — unlike three.js/<see cref="Geometry.Torus"/>,
    /// which stands in the XY plane). Outer diameter 1 by default.</summary>
    public static MeshSpec Torus(float radius = 0.375f, float tube = 0.125f, int radialSegments = 16, int tubularSegments = 48)
        => Custom(Key("torus", radius, tube, radialSegments, tubularSegments), () => Geometry.Torus(radius, tube, radialSegments, tubularSegments).RotateX(MathF.PI / 2));

    /// <summary>Geodesic sphere (subdivided icosahedron, smooth) — even triangles, no pole pinching.</summary>
    public static MeshSpec Icosphere(float radius = 0.5f, int detail = 2)
        => Custom(Key("icosphere", radius, detail), () => Geometry.Icosahedron(radius, detail));

    /// <summary>A geometry you build, shared under <paramref name="key"/>: the builder runs once, every
    /// later call returns the same mesh, so hundreds of placements instance into one draw call.
    /// <code>for (...) w.Add(Primitives.Custom("rock:3", () =&gt; MakeRock(seed: 3))).At(x, 0, z).Material(stone);</code></summary>
    public static MeshSpec Custom(string key, Func<Geometry> build)
        => new(Shared("custom:" + key, () => build().BuildMesh()));

    /// <summary>Wrap a geometry as a spec (same as the implicit conversion; uploads via
    /// <see cref="Geometry.ToMesh"/>, which is shared while the geometry is unchanged).</summary>
    public static MeshSpec From(Geometry geometry) => new(geometry.ToMesh());

    private static string Key(string kind, params object[] parts)
        => kind + ":" + string.Join(",", parts.Select(p => p is float f ? f.ToString("R", System.Globalization.CultureInfo.InvariantCulture) : p.ToString()));

    private static Mesh Shared(string key, Func<Mesh> build)
    {
        if (_shared.TryGetValue(key, out var m))
            return m;
        m = build();
        m.Source ??= key;   // "custom:cylinder:…" — lets a scene save write the shape back as a primitive spec
        _shared[key] = m;
        return m;
    }

    /// <summary>Drop the shared meshes (test isolation, or reclaiming buffers on a level swap).
    /// Scenes still holding these keep working; only the NEXT call builds a new one.</summary>
    public static void ClearShared() => _shared.Clear();
}
