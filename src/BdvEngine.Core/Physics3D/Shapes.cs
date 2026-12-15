// [wyrdmark-physics] Collision shapes: immutable, shareable between any number of bodies (Jolt reference-counts them; a body
// keeps its own reference, so a shape can be disposed once its bodies are made). Create them on any thread — building a hull,
// a mesh tree or a heightfield is pure CPU work that streaming does on workers.
using System.Numerics;
using JoltPhysicsSharp;

namespace BdvEngine.Physics3D;

/// <summary>What a <see cref="PhysicsShape"/> is (for the inspector and stats).</summary>
public enum ShapeKind3D
{
    Box, Sphere, Capsule, Cylinder, ConvexHull, Mesh, Heightfield, Compound, MutableCompound, Transformed, Scaled, Other
}

/// <summary>
/// A collision shape: <see cref="Box"/> (optionally rotated), <see cref="Sphere"/>, <see cref="Capsule"/>, <see cref="Cylinder"/>,
/// <see cref="ConvexHull"/>, <see cref="Mesh"/> (triangles; static or kinematic bodies), <see cref="Compound"/> (several shapes at
/// local poses: boat hulls, debris, buildings; <see cref="CompoundBuilder.BuildMutable"/> for one that changes later),
/// <see cref="Transformed"/>, <see cref="Scaled"/>, <see cref="WithCenterOfMass"/> (a keel's low centre of mass). Heightfields
/// come from <see cref="HeightfieldData"/>. Mass = volume × <c>density</c> (kg/m³) unless the body sets its own.
/// </summary>
public sealed class PhysicsShape : IDisposable
{
    internal readonly Shape Native;
    public readonly ShapeKind3D Kind;
    /// <summary>Sub-shapes of a compound (0 otherwise) — the hit's <see cref="PhysicsHit.SubShape"/> indexes them.</summary>
    public int SubShapes
    {
        get => _subShapes;
        internal set
        {
            _subShapes = value;
            _subBits = value <= 1 ? 0 : 32 - System.Numerics.BitOperations.LeadingZeroCount((uint)(value - 1));
        }
    }
    private int _subShapes, _subBits;

    internal PhysicsShape(Shape native, ShapeKind3D kind, int subShapes = 0)
    {
        Native = native;
        Kind = kind;
        SubShapes = subShapes;
    }

    /// <summary>The compound child a sub-shape id belongs to (the first level of Jolt's sub-shape id), or -1.</summary>
    public int ChildOf(uint subShapeId) => SubShapes == 0 ? -1 : _subBits == 0 ? 0 : (int)(subShapeId & ((1u << _subBits) - 1));

    public float Volume => Native.Volume;
    public Vector3 CenterOfMass => Native.CenterOfMass;
    public (Vector3 Min, Vector3 Max) LocalBounds
    {
        get
        {
            var b = Native.LocalBounds;
            return (b.Min, b.Max);
        }
    }
    /// <summary>Mass at the shape's own density (kg).</summary>
    public float Mass => Native.MassProperties.Mass;

    public void Dispose() => Native.Dispose();

    /// <summary>[wyrdmark-nav] What this shape is, in managed numbers (immutable; any thread): navigation rasterises static
    /// colliders from it. Every factory sets it; a mutable compound publishes a new one on each change.</summary>
    public ShapeGeometry? Geometry
    {
        get; internal set;
    }
    internal PhysicsShape With(ShapeGeometry? g)
    {
        Geometry = g;
        return this;
    }   // [wyrdmark-nav]

    // ───────────── convex primitives ─────────────

    /// <summary>A box of half extents <paramref name="half"/>, centred on the body origin. <paramref name="convexRadius"/> rounds
    /// its edges (faster, more stable contacts; clamped to the smallest half extent).</summary>
    public static PhysicsShape Box(Vector3 half, float density = 1000, float convexRadius = 0.05f)
    {
        JoltRuntime.EnsureInit();
        half = Vector3.Max(half, new Vector3(1e-3f));
        float r = MathF.Min(convexRadius, MathF.Min(half.X, MathF.Min(half.Y, half.Z)) * 0.5f);
        var s = new BoxShape(in half, r) { Density = density };
        return new PhysicsShape(s, ShapeKind3D.Box).With(ShapeGeometry.Box(half));   // [wyrdmark-nav] geometry
    }

    /// <summary>A box rotated (and offset) in the body's frame — the oriented box the old <c>PhysicsWorld</c> never had.</summary>
    public static PhysicsShape Box(Vector3 half, Quaternion rotation, Vector3 offset = default, float density = 1000)
        => Transformed(Box(half, density), offset, rotation, disposeInner: true);

    public static PhysicsShape Sphere(float radius, float density = 1000)
    {
        JoltRuntime.EnsureInit();
        var s = new SphereShape(MathF.Max(1e-3f, radius)) { Density = density };
        return new PhysicsShape(s, ShapeKind3D.Sphere).With(ShapeGeometry.Sphere(MathF.Max(1e-3f, radius)));   // [wyrdmark-nav]
    }

    /// <summary>A capsule along the body's local Y: <paramref name="halfHeight"/> is half the straight part (total height =
    /// 2 × (halfHeight + radius)), centred on the origin.</summary>
    public static PhysicsShape Capsule(float halfHeight, float radius, float density = 1000)
    {
        JoltRuntime.EnsureInit();
        var s = new CapsuleShape(MathF.Max(1e-3f, halfHeight), MathF.Max(1e-3f, radius)) { Density = density };
        return new PhysicsShape(s, ShapeKind3D.Capsule).With(ShapeGeometry.Capsule(MathF.Max(1e-3f, halfHeight), MathF.Max(1e-3f, radius)));   // [wyrdmark-nav]
    }

    /// <summary>A capsule between two points (local) — limbs, logs lying along X.</summary>
    public static PhysicsShape CapsuleBetween(Vector3 a, Vector3 b, float radius, float density = 1000)
    {
        var d = b - a;
        float len = d.Length();
        var rot = len < 1e-6f ? Quaternion.Identity : FromTo(Vector3.UnitY, d / len);
        return Transformed(Capsule(len * 0.5f, radius, density), (a + b) * 0.5f, rot, disposeInner: true);
    }

    /// <summary>A cylinder along local Y (tree trunks, posts, barrels).</summary>
    public static PhysicsShape Cylinder(float halfHeight, float radius, float density = 1000, float convexRadius = 0.05f)
    {
        JoltRuntime.EnsureInit();
        halfHeight = MathF.Max(1e-3f, halfHeight);
        radius = MathF.Max(1e-3f, radius);
        float r = MathF.Min(convexRadius, MathF.Min(halfHeight, radius) * 0.5f);
        using var st = new CylinderShapeSettings(halfHeight, radius, r) { Density = density };
        return new PhysicsShape(st.Create(), ShapeKind3D.Cylinder).With(ShapeGeometry.Cylinder(halfHeight, radius));   // [wyrdmark-nav]
    }

    /// <summary>The convex hull of a point cloud (rocks, debris chunks, a hull section). Jolt builds and simplifies it.</summary>
    public static PhysicsShape ConvexHull(ReadOnlySpan<Vector3> points, float density = 1000, float maxConvexRadius = 0.05f)
    {
        JoltRuntime.EnsureInit();
        if (points.Length < 4)
            throw new ArgumentException("[physics3d] a convex hull needs at least 4 points");
        using var st = new ConvexHullShapeSettings(points, maxConvexRadius) { Density = density };
        return new PhysicsShape(st.Create(), ShapeKind3D.ConvexHull).With(ShapeGeometry.Hull(points));   // [wyrdmark-nav]
    }

    /// <summary>A triangle mesh (indices: 3 per triangle). For static and kinematic bodies (Jolt doesn't simulate dynamic
    /// meshes: use a hull or a compound of hulls). Degenerate triangles are dropped.</summary>
    public static unsafe PhysicsShape Mesh(ReadOnlySpan<Vector3> vertices, ReadOnlySpan<int> indices, bool perTriangleUserData = false)
    {
        JoltRuntime.EnsureInit();
        int nt = indices.Length / 3;
        var tris = new IndexedTriangle[nt];
        for (int i = 0; i < nt; i++)
        {
            int a = indices[i * 3], b = indices[i * 3 + 1], c = indices[i * 3 + 2];
            tris[i] = new IndexedTriangle(in a, in b, in c, 0, (uint)i);
        }
        var verts = vertices.ToArray();
        using var st = new MeshShapeSettings(verts.AsSpan(), tris.AsSpan()) { PerTriangleUserData = perTriangleUserData };
        st.Sanitize();
        return new PhysicsShape(st.Create(), ShapeKind3D.Mesh).With(ShapeGeometry.Mesh(verts, indices[..(nt * 3)].ToArray()));   // [wyrdmark-nav]
    }

    // ───────────── decorators ─────────────

    /// <summary><paramref name="inner"/> at a local offset and rotation in the body's frame.</summary>
    public static PhysicsShape Transformed(PhysicsShape inner, Vector3 offset, Quaternion rotation, bool disposeInner = false)
    {
        var s = new RotatedTranslatedShape(in offset, in rotation, inner.Native);
        if (disposeInner)
            inner.Dispose();
        return new PhysicsShape(s, ShapeKind3D.Transformed, inner.SubShapes).With(inner.Geometry == null ? null : ShapeGeometry.Transformed(inner.Geometry, offset, rotation));   // [wyrdmark-nav]
    }

    /// <summary><paramref name="inner"/> scaled (non-uniform scale works for boxes, hulls, meshes, heightfields; spheres and
    /// capsules want a uniform one).</summary>
    public static PhysicsShape Scaled(PhysicsShape inner, Vector3 scale, bool disposeInner = false)
    {
        var s = new ScaledShape(inner.Native, in scale);
        if (disposeInner)
            inner.Dispose();
        return new PhysicsShape(s, ShapeKind3D.Scaled, inner.SubShapes).With(inner.Geometry == null ? null : ShapeGeometry.Scaled(inner.Geometry, scale));   // [wyrdmark-nav]
    }

    /// <summary><paramref name="inner"/> with its centre of mass moved by <paramref name="offset"/> (a boat's ballast: a low
    /// centre of mass keeps it upright).</summary>
    public static PhysicsShape WithCenterOfMass(PhysicsShape inner, Vector3 offset, bool disposeInner = false)
    {
        var s = new OffsetCenterOfMassShape(in offset, inner.Native);
        if (disposeInner)
            inner.Dispose();
        return new PhysicsShape(s, inner.Kind, inner.SubShapes).With(inner.Geometry);   // [wyrdmark-nav] same surface
    }

    /// <summary>Start a compound: <c>PhysicsShape.Compound().Add(box, pos, rot).Add(…).Build()</c>.</summary>
    public static CompoundBuilder Compound() => new();

    internal static Quaternion FromTo(Vector3 a, Vector3 b)
    {
        float d = Vector3.Dot(a, b);
        if (d > 0.999999f)
            return Quaternion.Identity;
        if (d < -0.999999f)
        {
            var ax = Vector3.Cross(Vector3.UnitX, a);
            if (ax.LengthSquared() < 1e-6f)
                ax = Vector3.Cross(Vector3.UnitZ, a);
            return Quaternion.CreateFromAxisAngle(Vector3.Normalize(ax), MathF.PI);
        }
        var c = Vector3.Cross(a, b);
        return Quaternion.Normalize(new Quaternion(c, 1 + d));
    }
}

/// <summary>Builds a compound shape. Children keep their own density (mass properties are summed); <c>userData</c> per child
/// comes back on hits as <see cref="PhysicsHit.SubShape"/> (the child index) — a hull's planks, a building's pieces.</summary>
public sealed class CompoundBuilder
{
    private readonly List<(PhysicsShape Shape, Vector3 Pos, Quaternion Rot, uint User)> _parts = new();
    public int Count => _parts.Count;

    public CompoundBuilder Add(PhysicsShape shape, Vector3 position, Quaternion rotation, uint userData = 0)
    {
        _parts.Add((shape, position, rotation, userData));
        return this;
    }
    public CompoundBuilder Add(PhysicsShape shape, Vector3 position) => Add(shape, position, Quaternion.Identity);
    /// <summary>A box child (half extents, local pose) — the common case for hulls and buildings.</summary>
    public CompoundBuilder Box(Vector3 half, Vector3 position, Quaternion rotation, float density = 1000)
    {
        _owned.Add(PhysicsShape.Box(half, density));
        return Add(_owned[^1], position, rotation);
    }
    private readonly List<PhysicsShape> _owned = new();

    /// <summary>[wyrdmark-nav] The children's geometry at their poses (null when one has none).</summary>
    private ShapeGeometryChild[]? ChildGeometry()
    {
        var a = new ShapeGeometryChild[_parts.Count];
        for (int i = 0; i < a.Length; i++)
        {
            var g = _parts[i].Shape.Geometry;
            if (g == null)
                return null;
            a[i] = new ShapeGeometryChild(g, _parts[i].Pos, _parts[i].Rot);
        }
        return a;
    }

    /// <summary>An immutable compound (a tree over the children: fast queries for any number of them).</summary>
    public PhysicsShape Build()
    {
        if (_parts.Count == 0)
            throw new InvalidOperationException("[physics3d] empty compound");
        using var st = new StaticCompoundShapeSettings();
        foreach (var p in _parts)
        {
            var pos = p.Pos;
            var rot = p.Rot;
            st.AddShape(in pos, in rot, p.Shape.Native, p.User);
        }
        var s = st.Create();
        int n = _parts.Count;
        var geo = ChildGeometry();   // [wyrdmark-nav]
        foreach (var o in _owned)
            o.Dispose();
        _owned.Clear();
        return new PhysicsShape(s, ShapeKind3D.Compound, n).With(geo == null ? null : ShapeGeometry.Compound(geo));   // [wyrdmark-nav]
    }

    /// <summary>A compound whose children can be added, moved, swapped and removed later (<see cref="MutableCompound"/>):
    /// a ship losing a plank, a building whose pieces break off.</summary>
    public MutableCompound BuildMutable()
    {
        using var st = new MutableCompoundShapeSettings();
        foreach (var p in _parts)
        {
            var pos = p.Pos;
            var rot = p.Rot;
            st.AddShape(in pos, in rot, p.Shape.Native, p.User);
        }
        var s = (MutableCompoundShape)st.Create();
        var m = new MutableCompound(s, _parts.Count);
        var geo = ChildGeometry();
        if (geo != null)
            m.Shape.Geometry = ShapeGeometry.Compound(geo, mutable: true);   // [wyrdmark-nav]
        foreach (var o in _owned)
            o.Dispose();
        _owned.Clear();
        return m;
    }
}

/// <summary>A compound that changes after its bodies exist. After changing it call
/// <see cref="PhysicsWorld3D.NotifyShapeChanged"/> on each body that uses it (mass, bounds, contacts are refreshed).</summary>
public sealed class MutableCompound
{
    internal readonly MutableCompoundShape Native;
    public readonly PhysicsShape Shape;
    public int Count
    {
        get; private set;
    }
    internal MutableCompound(MutableCompoundShape s, int n)
    {
        Native = s;
        Count = n;
        Shape = new PhysicsShape(s, ShapeKind3D.MutableCompound, n);
    }
    public int Add(PhysicsShape child, Vector3 position, Quaternion rotation, uint userData = 0)
    {
        Count++;
        Shape.SubShapes = Count;
        int i = (int)Native.AddShape(in position, in rotation, child.Native, userData);
        Shape.Geometry = child.Geometry == null ? null : Shape.Geometry?.WithChild(i, child.Geometry, position, rotation);   // [wyrdmark-nav]
        return i;
    }
    public void Move(int index, Vector3 position, Quaternion rotation)
    {
        Native.ModifyShape((uint)index, in position, in rotation);
        Shape.Geometry = Shape.Geometry?.WithChild(index, null, position, rotation);
    }   // [wyrdmark-nav]
    public void Replace(int index, Vector3 position, Quaternion rotation, PhysicsShape child)
    {
        Native.ModifyShape((uint)index, in position, in rotation, child.Native);
        Shape.Geometry = child.Geometry == null ? null : Shape.Geometry?.WithChild(index, child.Geometry, position, rotation);
    }   // [wyrdmark-nav]
    public void Remove(int index)
    {
        Native.RemoveShape((uint)index);
        Count--;
        Shape.SubShapes = Count;
        Shape.Geometry = Shape.Geometry?.WithChild(index, null, default, Quaternion.Identity, remove: true);
    }   // [wyrdmark-nav]
}
