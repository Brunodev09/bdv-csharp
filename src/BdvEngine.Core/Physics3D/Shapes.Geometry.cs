// [wyrdmark-nav] What a shape IS, in plain managed numbers: every PhysicsShape factory records its geometry (box half
// extents, radii, hull points + their hull triangles, mesh triangles, compound children and their poses, decorators,
// heightfield samples). Immutable, so any thread reads it while the world steps. Navigation rasterises static colliders
// from it (the navmesh is derived from what collides); debug views and editors can draw from it. No Jolt type appears.
using System.Numerics;

namespace BdvEngine.Physics3D;

/// <summary>Receives world-space triangles from <see cref="ShapeGeometry.Triangulate{TSink}"/> (a struct: the call inlines).</summary>
public interface ITriangleSink
{
    void Triangle(in Vector3 a, in Vector3 b, in Vector3 c);
}

/// <summary>A child of a compound geometry: its geometry at a pose in the compound's frame.</summary>
public readonly struct ShapeGeometryChild
{
    public readonly ShapeGeometry Geometry;
    public readonly Vector3 Position;
    public readonly Quaternion Rotation;
    public ShapeGeometryChild(ShapeGeometry g, Vector3 p, Quaternion r)
    {
        Geometry = g;
        Position = p;
        Rotation = r;
    }
}

/// <summary>
/// The managed description of a <see cref="PhysicsShape"/> (<see cref="PhysicsShape.Geometry"/>): exactly the numbers the shape
/// was made from. <see cref="Triangulate{TSink}"/> emits it as world-space triangles; curved shapes as polygons that
/// circumscribe the true surface (never smaller than what collides).
/// </summary>
public sealed class ShapeGeometry
{
    public readonly ShapeKind3D Kind;
    /// <summary>Box half extents.</summary>
    public readonly Vector3 Half;
    /// <summary>Sphere / capsule / cylinder radius.</summary>
    public readonly float Radius;
    /// <summary>Capsule: half the straight part; cylinder: half the height.</summary>
    public readonly float HalfHeight;
    /// <summary>Convex hull: the input points; mesh: the vertices.</summary>
    public readonly Vector3[]? Vertices;
    /// <summary>Mesh: its triangles; convex hull: the hull's triangles (computed once, outward wound). 3 per triangle.</summary>
    public readonly int[]? Indices;
    /// <summary>Decorators (transformed, scaled, centre of mass moved): the inner geometry.</summary>
    public readonly ShapeGeometry? Inner;
    public readonly Vector3 Offset;
    public readonly Quaternion Rotation = Quaternion.Identity;
    public readonly Vector3 Scale = Vector3.One;
    /// <summary>Compound children.</summary>
    public readonly ShapeGeometryChild[]? Children;
    /// <summary>Heightfield chunk.</summary>
    public readonly HeightfieldData? Heightfield;
    /// <summary>Local bounds (the shape's own frame).</summary>
    public readonly Vector3 BoundsMin, BoundsMax;

    private ShapeGeometry(ShapeKind3D kind, Vector3 half = default, float radius = 0, float halfHeight = 0, Vector3[]? verts = null,
                          int[]? idx = null, ShapeGeometry? inner = null, Vector3 offset = default, Quaternion? rot = null, Vector3? scale = null,
                          ShapeGeometryChild[]? children = null, HeightfieldData? field = null)
    {
        Kind = kind;
        Half = half;
        Radius = radius;
        HalfHeight = halfHeight;
        Vertices = verts;
        Indices = idx;
        Inner = inner;
        Offset = offset;
        Rotation = rot ?? Quaternion.Identity;
        Scale = scale ?? Vector3.One;
        Children = children;
        Heightfield = field;
        var b = new BoundsSink();
        Triangulate(Matrix4x4.Identity, ref b, 8);
        if (b.Any)
        {
            BoundsMin = b.Min;
            BoundsMax = b.Max;
        }
    }

    public static ShapeGeometry Box(Vector3 half) => new(ShapeKind3D.Box, half: half);
    public static ShapeGeometry Sphere(float r) => new(ShapeKind3D.Sphere, radius: r);
    public static ShapeGeometry Capsule(float halfHeight, float r) => new(ShapeKind3D.Capsule, radius: r, halfHeight: halfHeight);
    public static ShapeGeometry Cylinder(float halfHeight, float r) => new(ShapeKind3D.Cylinder, radius: r, halfHeight: halfHeight);
    public static ShapeGeometry Hull(ReadOnlySpan<Vector3> points)
    {
        var p = points.ToArray();
        return new(ShapeKind3D.ConvexHull, verts: p, idx: ConvexHull3D.Triangles(p));
    }
    public static ShapeGeometry Mesh(Vector3[] vertices, int[] indices) => new(ShapeKind3D.Mesh, verts: vertices, idx: indices);
    public static ShapeGeometry Transformed(ShapeGeometry inner, Vector3 offset, Quaternion rotation) => new(ShapeKind3D.Transformed, inner: inner, offset: offset, rot: rotation);
    public static ShapeGeometry Scaled(ShapeGeometry inner, Vector3 scale) => new(ShapeKind3D.Scaled, inner: inner, scale: scale);
    /// <summary>A centre-of-mass offset leaves the surface where it was: the inner geometry, kind kept.</summary>
    public static ShapeGeometry CenterOfMass(ShapeGeometry inner) => inner;
    public static ShapeGeometry Compound(ShapeGeometryChild[] children, bool mutable = false) => new(mutable ? ShapeKind3D.MutableCompound : ShapeKind3D.Compound, children: children);
    public static ShapeGeometry Field(HeightfieldData data) => new(ShapeKind3D.Heightfield, field: data);

    /// <summary>A copy of this compound with child <paramref name="index"/> replaced / moved (<paramref name="g"/> null keeps its
    /// geometry), appended (<paramref name="index"/> = count) or removed (<paramref name="remove"/>): mutable compounds publish a new
    /// immutable record on every change, so a reader keeps a consistent one.</summary>
    internal ShapeGeometry WithChild(int index, ShapeGeometry? g, Vector3 pos, Quaternion rot, bool remove = false)
    {
        var old = Children ?? Array.Empty<ShapeGeometryChild>();
        var list = new List<ShapeGeometryChild>(old);
        if (remove)
        {
            if ((uint)index < (uint)list.Count)
                list.RemoveAt(index);
        }
        else if (index >= list.Count)
        {
            if (g != null)
                list.Add(new ShapeGeometryChild(g, pos, rot));
        }
        else
            list[index] = new ShapeGeometryChild(g ?? list[index].Geometry, pos, rot);
        return Compound(list.ToArray(), Kind == ShapeKind3D.MutableCompound);
    }

    /// <summary>Count of triangles <see cref="Triangulate{TSink}"/> emits with <paramref name="segments"/> around curved shapes.</summary>
    public int TriangleCount(int segments = 12)
    {
        var c = new CountSink();
        Triangulate(Matrix4x4.Identity, ref c, segments);
        return c.N;
    }

    /// <summary>Emit the surface as triangles in the frame <paramref name="world"/> (local → world). Curved shapes use
    /// <paramref name="segments"/> sides, scaled to circumscribe the circle (the polygon contains the true shape).</summary>
    public void Triangulate<TSink>(in Matrix4x4 world, ref TSink sink, int segments = 12) where TSink : struct, ITriangleSink
    {
        segments = Math.Clamp(segments, 4, 64);
        switch (Kind)
        {
            case ShapeKind3D.Box:
                EmitBox(world, Half, ref sink);
                break;
            case ShapeKind3D.Sphere:
                EmitCapsule(world, 0, Radius, segments, ref sink);
                break;
            case ShapeKind3D.Capsule:
                EmitCapsule(world, HalfHeight, Radius, segments, ref sink);
                break;
            case ShapeKind3D.Cylinder:
                EmitCylinder(world, HalfHeight, Radius, segments, ref sink);
                break;
            case ShapeKind3D.ConvexHull:
            case ShapeKind3D.Mesh:
                if (Vertices == null || Indices == null)
                    break;
                if (Indices.Length == 0 && Kind == ShapeKind3D.ConvexHull)
                {
                    EmitAabb(world, Vertices, ref sink);
                    break;
                }
                for (int i = 0; i + 2 < Indices.Length; i += 3)
                    sink.Triangle(Vector3.Transform(Vertices[Indices[i]], world), Vector3.Transform(Vertices[Indices[i + 1]], world), Vector3.Transform(Vertices[Indices[i + 2]], world));
                break;
            case ShapeKind3D.Transformed:
                if (Inner != null)
                {
                    var m = Matrix4x4.CreateFromQuaternion(Rotation) * Matrix4x4.CreateTranslation(Offset) * world;
                    Inner.Triangulate(m, ref sink, segments);
                }
                break;
            case ShapeKind3D.Scaled:
                if (Inner != null)
                {
                    var m = Matrix4x4.CreateScale(Scale) * world;
                    Inner.Triangulate(m, ref sink, segments);
                }
                break;
            case ShapeKind3D.Compound:
            case ShapeKind3D.MutableCompound:
                if (Children == null)
                    break;
                foreach (var c in Children)
                {
                    var m = Matrix4x4.CreateFromQuaternion(c.Rotation) * Matrix4x4.CreateTranslation(c.Position) * world;
                    c.Geometry.Triangulate(m, ref sink, segments);
                }
                break;
            case ShapeKind3D.Heightfield:
                if (Heightfield != null)
                    EmitField(world, Heightfield, ref sink);
                break;
        }
    }

    /// <summary>World-space triangles of the part of a heightfield inside an XZ rectangle (navigation reads tiles, not chunks).</summary>
    public static void TriangulateField<TSink>(HeightfieldData f, float minX, float minZ, float maxX, float maxZ, ref TSink sink) where TSink : struct, ITriangleSink
    {
        int n = f.Samples;
        float cs = f.CellSize;
        int x0 = Math.Max(0, (int)MathF.Floor((minX - f.Origin.X) / cs)), x1 = Math.Min(n - 2, (int)MathF.Floor((maxX - f.Origin.X) / cs));
        int z0 = Math.Max(0, (int)MathF.Floor((minZ - f.Origin.Y) / cs)), z1 = Math.Min(n - 2, (int)MathF.Floor((maxZ - f.Origin.Y) / cs));
        var h = f.Heights;
        for (int z = z0; z <= z1; z++)
            for (int x = x0; x <= x1; x++)
            {
                float h00 = h[z * n + x], h10 = h[z * n + x + 1], h01 = h[(z + 1) * n + x], h11 = h[(z + 1) * n + x + 1];
                if (h00 == HeightfieldData.Hole || h10 == HeightfieldData.Hole || h01 == HeightfieldData.Hole || h11 == HeightfieldData.Hole)
                    continue;
                float wx = f.Origin.X + x * cs, wz = f.Origin.Y + z * cs;
                var a = new Vector3(wx, h00, wz);
                var b = new Vector3(wx + cs, h10, wz);
                var c = new Vector3(wx, h01, wz + cs);
                var d = new Vector3(wx + cs, h11, wz + cs);
                // the field's cell split ([wyrdmark-terrain]): (x, z) → (x+1, z+1) = triangles (a, b, d), (a, d, c); the other diagonal
                // (x+1, z) → (x, z+1) = (a, c, b), (b, c, d) — both wound upward, as Jolt collides with them
                if (f.Split == CellSplit.AntiDiagonal)
                {
                    sink.Triangle(a, c, b);
                    sink.Triangle(b, c, d);
                }
                else
                {
                    sink.Triangle(a, d, b);
                    sink.Triangle(a, c, d);
                }
            }
    }

    private static void EmitField<TSink>(in Matrix4x4 world, HeightfieldData f, ref TSink sink) where TSink : struct, ITriangleSink
    {
        if (world.IsIdentity)
        {
            TriangulateField(f, float.MinValue, float.MinValue, float.MaxValue, float.MaxValue, ref sink);
            return;
        }
        var t = new TransformSink<TSink>(world, sink);
        TriangulateField(f, float.MinValue, float.MinValue, float.MaxValue, float.MaxValue, ref t);
        sink = t.Inner;
    }

    private static void EmitBox<TSink>(in Matrix4x4 m, Vector3 h, ref TSink s) where TSink : struct, ITriangleSink
    {
        Span<Vector3> v = stackalloc Vector3[8];
        for (int i = 0; i < 8; i++)
            v[i] = Vector3.Transform(new Vector3((i & 1) != 0 ? h.X : -h.X, (i & 2) != 0 ? h.Y : -h.Y, (i & 4) != 0 ? h.Z : -h.Z), m);
        // faces (outward, counter-clockwise seen from outside)
        Quad(ref s, v[0], v[4], v[6], v[2]);   // -X
        Quad(ref s, v[1], v[3], v[7], v[5]);   // +X
        Quad(ref s, v[0], v[1], v[5], v[4]);   // -Y
        Quad(ref s, v[2], v[6], v[7], v[3]);   // +Y
        Quad(ref s, v[0], v[2], v[3], v[1]);   // -Z
        Quad(ref s, v[4], v[5], v[7], v[6]);   // +Z
    }

    private static void EmitAabb<TSink>(in Matrix4x4 m, Vector3[] pts, ref TSink s) where TSink : struct, ITriangleSink
    {
        if (pts.Length == 0)
            return;
        Vector3 lo = pts[0], hi = pts[0];
        foreach (var p in pts)
        {
            lo = Vector3.Min(lo, p);
            hi = Vector3.Max(hi, p);
        }
        var c = (lo + hi) * 0.5f;
        EmitBox(Matrix4x4.CreateTranslation(c) * m, (hi - lo) * 0.5f, ref s);
    }

    private static void Quad<TSink>(ref TSink s, in Vector3 a, in Vector3 b, in Vector3 c, in Vector3 d) where TSink : struct, ITriangleSink
    {
        s.Triangle(a, b, c);
        s.Triangle(a, c, d);
    }

    /// <summary>A capsule along Y (half straight part <paramref name="hh"/>; 0 = a sphere), as rings of a circumscribing polyhedron.</summary>
    private static void EmitCapsule<TSink>(in Matrix4x4 m, float hh, float r, int seg, ref TSink s) where TSink : struct, ITriangleSink
    {
        int rings = Math.Max(2, seg / 4);                 // per hemisphere
        float scale = 1f / MathF.Cos(MathF.PI / seg) / MathF.Cos(MathF.PI / (4 * rings));   // circumscribe in both directions
        float R = r * scale;
        Span<Vector3> prev = stackalloc Vector3[64], cur = stackalloc Vector3[64];
        int total = rings * 2 + 1;                         // latitude bands: bottom cap .. top cap
        // latitudes from -90° to +90°, the equator duplicated across the straight part
        for (int band = 0; band <= total; band++)
        {
            float lat;
            float yOff;
            if (band <= rings)
            {
                lat = -MathF.PI / 2 + band * (MathF.PI / 2) / rings;
                yOff = -hh;
            }
            else
            {
                lat = (band - rings - 1) * (MathF.PI / 2) / rings;
                yOff = hh;
            }
            float y = MathF.Sin(lat) * R + yOff, rr = MathF.Cos(lat) * R;
            for (int i = 0; i < seg; i++)
            {
                float a = i * MathF.Tau / seg;
                cur[i] = Vector3.Transform(new Vector3(MathF.Cos(a) * rr, y, MathF.Sin(a) * rr), m);
            }
            if (band > 0)
                for (int i = 0; i < seg; i++)
                {
                    int j = (i + 1) % seg;
                    s.Triangle(prev[i], prev[j], cur[j]);
                    s.Triangle(prev[i], cur[j], cur[i]);
                }
            cur[..seg].CopyTo(prev);
        }
    }

    private static void EmitCylinder<TSink>(in Matrix4x4 m, float hh, float r, int seg, ref TSink s) where TSink : struct, ITriangleSink
    {
        float R = r / MathF.Cos(MathF.PI / seg);
        var top = Vector3.Transform(new Vector3(0, hh, 0), m);
        var bot = Vector3.Transform(new Vector3(0, -hh, 0), m);
        for (int i = 0; i < seg; i++)
        {
            float a0 = i * MathF.Tau / seg, a1 = (i + 1) * MathF.Tau / seg;
            var b0 = Vector3.Transform(new Vector3(MathF.Cos(a0) * R, -hh, MathF.Sin(a0) * R), m);
            var b1 = Vector3.Transform(new Vector3(MathF.Cos(a1) * R, -hh, MathF.Sin(a1) * R), m);
            var t0 = Vector3.Transform(new Vector3(MathF.Cos(a0) * R, hh, MathF.Sin(a0) * R), m);
            var t1 = Vector3.Transform(new Vector3(MathF.Cos(a1) * R, hh, MathF.Sin(a1) * R), m);
            s.Triangle(b0, b1, t1);
            s.Triangle(b0, t1, t0);
            s.Triangle(top, t1, t0);
            s.Triangle(bot, b0, b1);
        }
    }

    private struct BoundsSink : ITriangleSink
    {
        public Vector3 Min, Max; public bool Any;
        public void Triangle(in Vector3 a, in Vector3 b, in Vector3 c)
        {
            if (!Any)
            {
                Min = Max = a;
                Any = true;
            }
            Min = Vector3.Min(Min, Vector3.Min(a, Vector3.Min(b, c)));
            Max = Vector3.Max(Max, Vector3.Max(a, Vector3.Max(b, c)));
        }
    }
    private struct CountSink : ITriangleSink
    {
        public int N; public void Triangle(in Vector3 a, in Vector3 b, in Vector3 c) => N++;
    }
    private struct TransformSink<T> : ITriangleSink where T : struct, ITriangleSink
    {
        private readonly Matrix4x4 _m; public T Inner;
        public TransformSink(in Matrix4x4 m, T inner)
        {
            _m = m;
            Inner = inner;
        }
        public void Triangle(in Vector3 a, in Vector3 b, in Vector3 c) => Inner.Triangle(Vector3.Transform(a, _m), Vector3.Transform(b, _m), Vector3.Transform(c, _m));
    }
}

/// <summary>A small exact-enough 3D convex hull (incremental, O(n·f)) for the points of a hull shape: its triangles, outward
/// wound. Collision uses Jolt's own hull; this is the surface navigation rasterises (they agree within Jolt's hull tolerance).</summary>
internal static class ConvexHull3D
{
    public static int[] Triangles(Vector3[] p)
    {
        int n = p.Length;
        if (n < 4)
            return Array.Empty<int>();
        Vector3 lo = p[0], hi = p[0];
        foreach (var v in p)
        {
            lo = Vector3.Min(lo, v);
            hi = Vector3.Max(hi, v);
        }
        float eps = MathF.Max(1e-6f, (hi - lo).Length() * 1e-5f);
        // initial tetrahedron: two extreme points, the farthest from their line, the farthest from their plane
        int i0 = 0, i1 = 0;
        for (int i = 1; i < n; i++)
        {
            if (p[i].X < p[i0].X)
                i0 = i;
            if (p[i].X > p[i1].X)
                i1 = i;
        }
        if (Vector3.DistanceSquared(p[i0], p[i1]) < eps * eps)
            for (int i = 0; i < n; i++)
            if (Vector3.DistanceSquared(p[i], p[i0]) > Vector3.DistanceSquared(p[i1], p[i0]))
                i1 = i;
        int i2 = -1;
        float best = eps;
        var dir = Vector3.Normalize(p[i1] - p[i0]);
        for (int i = 0; i < n; i++)
        {
            var d = p[i] - p[i0];
            float l = (d - dir * Vector3.Dot(d, dir)).Length();
            if (l > best)
            {
                best = l;
                i2 = i;
            }
        }
        if (i2 < 0)
            return Array.Empty<int>();
        var nrm = Vector3.Normalize(Vector3.Cross(p[i1] - p[i0], p[i2] - p[i0]));
        int i3 = -1;
        best = eps;
        for (int i = 0; i < n; i++)
        {
            float d = MathF.Abs(Vector3.Dot(p[i] - p[i0], nrm));
            if (d > best)
            {
                best = d;
                i3 = i;
            }
        }
        if (i3 < 0)
            return Array.Empty<int>();
        var faces = new List<(int A, int B, int C)>();
        var centroid = (p[i0] + p[i1] + p[i2] + p[i3]) * 0.25f;
        void AddFace(int a, int b, int c)
        {
            var fn = Vector3.Cross(p[b] - p[a], p[c] - p[a]);
            if (Vector3.Dot(fn, p[a] - centroid) < 0)
                (b, c) = (c, b);
            faces.Add((a, b, c));
        }
        AddFace(i0, i1, i2);
        AddFace(i0, i1, i3);
        AddFace(i0, i2, i3);
        AddFace(i1, i2, i3);
        var visible = new List<int>();
        var horizon = new Dictionary<(int, int), int>();
        for (int i = 0; i < n; i++)
        {
            if (i == i0 || i == i1 || i == i2 || i == i3)
                continue;
            visible.Clear();
            for (int f = 0; f < faces.Count; f++)
            {
                var (a, b, c) = faces[f];
                var fn = Vector3.Cross(p[b] - p[a], p[c] - p[a]);
                float len = fn.Length();
                if (len < 1e-12f)
                    continue;
                if (Vector3.Dot(fn / len, p[i] - p[a]) > eps)
                    visible.Add(f);
            }
            if (visible.Count == 0)
                continue;
            horizon.Clear();
            foreach (int f in visible)
            {
                var (a, b, c) = faces[f];
                Edge(a, b);
                Edge(b, c);
                Edge(c, a);
            }
            void Edge(int a, int b)
            {
                if (horizon.ContainsKey((b, a)))
                    horizon.Remove((b, a));
                else
                    horizon[(a, b)] = 1;
            }
            for (int k = visible.Count - 1; k >= 0; k--)
                faces.RemoveAt(visible[k]);
            foreach (var (a, b) in horizon.Keys)
                faces.Add((a, b, i));   // horizon edges keep the removed faces' winding: outward
        }
        var idx = new int[faces.Count * 3];
        for (int f = 0; f < faces.Count; f++)
        {
            idx[f * 3] = faces[f].A;
            idx[f * 3 + 1] = faces[f].B;
            idx[f * 3 + 2] = faces[f].C;
        }
        return idx;
    }
}
