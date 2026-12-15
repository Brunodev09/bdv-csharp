// [malleus-physics] 3D rigid-body dynamics: collision shapes and their mass properties.
using System.Numerics;

namespace BdvEngine.Dynamics;

public enum ShapeKind : byte
{
    Sphere, Capsule, Box, Convex
}

/// <summary>
/// The collision shape of a body, in the body's frame. One shape per body (a ragdoll part, a crate, a barrel).
/// <list type="bullet">
/// <item><b>Sphere</b>: <see cref="Radius"/>.</item>
/// <item><b>Capsule</b>: a segment along the shape's local Y of half length <see cref="HalfHeight"/>, rounded by <see cref="Radius"/>.</item>
/// <item><b>Box</b>: <see cref="HalfExtents"/>.</item>
/// <item><b>Convex</b>: a <see cref="ConvexHull"/> (≤ 64 vertices), built once from points.</item>
/// </list>
/// </summary>
public struct ShapeDef
{
    public ShapeKind Kind;
    public float Radius, HalfHeight;
    public Vector3 HalfExtents;
    public ConvexHull? Hull;
    /// <summary>Placement of the shape in the body frame.</summary>
    public Vector3 LocalPos;
    public Quaternion LocalRot;
    /// <summary>kg/m³ (water 1000; a human body ≈ 985).</summary>
    public float Density;
    public float Friction, Restitution;

    public static ShapeDef Sphere(float r, float density = 1000) => new() { Kind = ShapeKind.Sphere, Radius = r, LocalRot = Quaternion.Identity, Density = density, Friction = 0.6f };
    /// <summary>Capsule along local Y: halfHeight = half the length of the inner segment.</summary>
    public static ShapeDef Capsule(float r, float halfHeight, float density = 1000) => new() { Kind = ShapeKind.Capsule, Radius = r, HalfHeight = halfHeight, LocalRot = Quaternion.Identity, Density = density, Friction = 0.6f };
    /// <summary>Capsule between two points of the body frame.</summary>
    public static ShapeDef CapsuleBetween(Vector3 a, Vector3 b, float r, float density = 1000)
    {
        var d = b - a;
        float len = d.Length();
        var rot = len > 1e-6f ? FromTo(Vector3.UnitY, d / len) : Quaternion.Identity;
        return new()
        {
            Kind = ShapeKind.Capsule,
            Radius = r,
            HalfHeight = len * 0.5f,
            LocalPos = (a + b) * 0.5f,
            LocalRot = rot,
            Density = density,
            Friction = 0.6f
        };
    }
    public static ShapeDef Box(Vector3 halfExtents, float density = 1000) => new() { Kind = ShapeKind.Box, HalfExtents = halfExtents, LocalRot = Quaternion.Identity, Density = density, Friction = 0.6f };
    public static ShapeDef Convex(ConvexHull hull, float density = 1000) => new() { Kind = ShapeKind.Convex, Hull = hull, LocalRot = Quaternion.Identity, Density = density, Friction = 0.6f };

    public static Quaternion FromTo(Vector3 a, Vector3 b)
    {
        float d = Vector3.Dot(a, b);
        if (d > 0.999999f)
            return Quaternion.Identity;
        if (d < -0.999999f)
        {
            QMath.Basis(a, out var t, out _);
            return Quaternion.CreateFromAxisAngle(t, MathF.PI);
        }
        var c = Vector3.Cross(a, b);
        return Quaternion.Normalize(new Quaternion(c.X, c.Y, c.Z, 1 + d));
    }

    /// <summary>Volume (m³).</summary>
    public readonly float Volume => Kind switch
    {
        ShapeKind.Sphere => 4f / 3f * MathF.PI * Radius * Radius * Radius,
        ShapeKind.Capsule => MathF.PI * Radius * Radius * (2 * HalfHeight) + 4f / 3f * MathF.PI * Radius * Radius * Radius,
        ShapeKind.Box => 8 * HalfExtents.X * HalfExtents.Y * HalfExtents.Z,
        _ => Hull?.Volume ?? 0,
    };

    /// <summary>Radius of a sphere round the shape's own origin that holds all of it.</summary>
    public readonly float BoundingRadius => Kind switch
    {
        ShapeKind.Sphere => Radius,
        ShapeKind.Capsule => HalfHeight + Radius,
        ShapeKind.Box => HalfExtents.Length(),
        _ => Hull?.BoundingRadius ?? 0,
    };

    /// <summary>Mass, centre of mass (shape frame) and the inertia tensor about the centre of mass (shape frame) at this density.</summary>
    public readonly void MassProperties(out float mass, out Vector3 center, out Mat3 inertia)
    {
        center = Vector3.Zero;
        switch (Kind)
        {
            case ShapeKind.Sphere:
                {
                    mass = Density * Volume;
                    float i = 0.4f * mass * Radius * Radius;
                    inertia = Mat3.Diagonal(i);
                    return;
                }
            case ShapeKind.Capsule:
                {
                    float r = Radius, H = 2 * HalfHeight;
                    float mc = Density * MathF.PI * r * r * H, ms = Density * 4f / 3f * MathF.PI * r * r * r;
                    mass = mc + ms;
                    float ia = mc * r * r * 0.5f + ms * 0.4f * r * r;
                    float ip = mc * (H * H / 12f + r * r / 4f) + ms * (0.4f * r * r + H * H / 4f + 3f * H * r / 8f);
                    inertia = Mat3.Diagonal(new Vector3(ip, ia, ip));
                    return;
                }
            case ShapeKind.Box:
                {
                    var e = HalfExtents;
                    mass = Density * Volume;
                    float k = mass / 3f;
                    inertia = Mat3.Diagonal(new Vector3(k * (e.Y * e.Y + e.Z * e.Z), k * (e.X * e.X + e.Z * e.Z), k * (e.X * e.X + e.Y * e.Y)));
                    return;
                }
            default:
                {
                    var h = Hull!;
                    mass = Density * h.Volume;
                    center = h.Centroid;
                    inertia = h.UnitInertia * mass;
                    return;
                }
        }
    }
}

/// <summary>
/// Topology of a convex polyhedron: faces (vertex loops, counter-clockwise seen from outside), unique edges with their two
/// faces (for the Gauss-map pruning of edge pairs in SAT). Shared by every box (unit cube), every N-gon prism, or one hull.
/// </summary>
public sealed class PolyTopo
{
    public Vector3[] Verts = Array.Empty<Vector3>();   // local (unit) positions
    public Vector3[] FaceNormals = Array.Empty<Vector3>();   // local (unit-shape) normals
    public int[] FaceStart = Array.Empty<int>(), FaceCount = Array.Empty<int>(), FaceIdx = Array.Empty<int>();
    public int[] EdgeA = Array.Empty<int>(), EdgeB = Array.Empty<int>(), EdgeF0 = Array.Empty<int>(), EdgeF1 = Array.Empty<int>();
    public int NV => Verts.Length; public int NF => FaceStart.Length; public int NE => EdgeA.Length;

    /// <summary>Unit cube [−1, 1]³ (scale by half extents).</summary>
    public static readonly PolyTopo Cube = MakeCube();
    private static readonly Dictionary<int, PolyTopo> _prisms = new();
    /// <summary>A unit N-gon prism round Y (radius 1, y ∈ [−1, 1]): vertical cylinders (posts, trunks, wells).</summary>
    public static PolyTopo Prism(int n)
    {
        lock (_prisms)
        {
            if (_prisms.TryGetValue(n, out var p))
                return p;
            var v = new List<Vector3>();
            var faces = new List<int[]>();
            for (int i = 0; i < n; i++)
            {
                float a = i * 2 * MathF.PI / n;
                v.Add(new Vector3(MathF.Cos(a), -1, MathF.Sin(a)));
            }
            for (int i = 0; i < n; i++)
            {
                float a = i * 2 * MathF.PI / n;
                v.Add(new Vector3(MathF.Cos(a), 1, MathF.Sin(a)));
            }
            var bottom = new int[n];
            for (int i = 0; i < n; i++)
                bottom[i] = i;
            faces.Add(bottom);              // ccw seen from −Y
            var top = new int[n];
            for (int i = 0; i < n; i++)
                top[i] = n + (n - 1 - i);
            faces.Add(top);          // ccw seen from +Y
            for (int i = 0; i < n; i++)
            {
                int j = (i + 1) % n;
                faces.Add(new[] { i, n + i, n + j, j });
            }
            p = Build(v.ToArray(), faces);
            _prisms[n] = p;
            return p;
        }
    }
    private static PolyTopo MakeCube()
    {
        var v = new Vector3[8];
        for (int i = 0; i < 8; i++)
            v[i] = new Vector3((i & 1) != 0 ? 1 : -1, (i & 2) != 0 ? 1 : -1, (i & 4) != 0 ? 1 : -1);
        var faces = new List<int[]>
        {
            new[] { 1, 3, 7, 5 },   // +X
            new[] { 0, 4, 6, 2 },   // −X
            new[] { 2, 6, 7, 3 },   // +Y
            new[] { 0, 1, 5, 4 },   // −Y
            new[] { 4, 5, 7, 6 },   // +Z
            new[] { 0, 2, 3, 1 },   // −Z
        };
        return Build(v, faces);
    }

    /// <summary>Topology from vertices and face loops (any winding: each loop is re-oriented to face away from the centroid).</summary>
    public static PolyTopo Build(Vector3[] verts, List<int[]> faces)
    {
        var t = new PolyTopo { Verts = verts };
        var c = Vector3.Zero;
        foreach (var p in verts)
            c += p;
        c /= Math.Max(1, verts.Length);
        int nf = faces.Count;
        t.FaceStart = new int[nf];
        t.FaceCount = new int[nf];
        t.FaceNormals = new Vector3[nf];
        var idx = new List<int>();
        for (int f = 0; f < nf; f++)
        {
            var loop = faces[f];
            // Newell normal
            var n = Vector3.Zero;
            var fc = Vector3.Zero;
            for (int i = 0; i < loop.Length; i++)
            {
                var a = verts[loop[i]];
                var b = verts[loop[(i + 1) % loop.Length]];
                n.X += (a.Y - b.Y) * (a.Z + b.Z);
                n.Y += (a.Z - b.Z) * (a.X + b.X);
                n.Z += (a.X - b.X) * (a.Y + b.Y);
                fc += a;
            }
            fc /= loop.Length;
            if (Vector3.Dot(n, fc - c) < 0)
            {
                Array.Reverse(loop);
                n = -n;
            }
            t.FaceNormals[f] = Vector3.Normalize(n);
            t.FaceStart[f] = idx.Count;
            t.FaceCount[f] = loop.Length;
            idx.AddRange(loop);
        }
        t.FaceIdx = idx.ToArray();
        // unique edges and their two faces
        var map = new Dictionary<long, int>();
        var ea = new List<int>();
        var eb = new List<int>();
        var f0 = new List<int>();
        var f1 = new List<int>();
        for (int f = 0; f < nf; f++)
        {
            int s = t.FaceStart[f], cnt = t.FaceCount[f];
            for (int i = 0; i < cnt; i++)
            {
                int a = t.FaceIdx[s + i], b = t.FaceIdx[s + (i + 1) % cnt];
                long key = a < b ? ((long)a << 32) | (uint)b : ((long)b << 32) | (uint)a;
                if (map.TryGetValue(key, out int e))
                    f1[e] = f;
                else
                {
                    map[key] = ea.Count;
                    ea.Add(a);
                    eb.Add(b);
                    f0.Add(f);
                    f1.Add(f);
                }
            }
        }
        t.EdgeA = ea.ToArray();
        t.EdgeB = eb.ToArray();
        t.EdgeF0 = f0.ToArray();
        t.EdgeF1 = f1.ToArray();
        return t;
    }
}

/// <summary>A convex hull built once from a point cloud (≤ 64 kept vertices): its topology (coplanar faces merged),
/// volume, centroid and unit-density inertia. Bodies share hulls.</summary>
public sealed class ConvexHull
{
    public const int MaxVerts = 64;
    public readonly PolyTopo Topo;
    public readonly float Volume, BoundingRadius;
    public readonly Vector3 Centroid;
    /// <summary>Inertia about the centroid for mass 1.</summary>
    public readonly Mat3 UnitInertia;

    public ConvexHull(ReadOnlySpan<Vector3> points)
    {
        var pts = new List<Vector3>(points.Length);
        foreach (var p in points)
        {
            bool dup = false;
            foreach (var q in pts)
            if (Vector3.DistanceSquared(p, q) < 1e-10f)
            {
                dup = true;
                break;
            }
            if (!dup)
                pts.Add(p);
        }
        var faces = Quickhull(pts);
        // keep only the vertices used, merge coplanar triangles into polygons
        Topo = MergeCoplanar(pts, faces);
        if (Topo.NV > MaxVerts)
            throw new ArgumentException($"convex hull: {Topo.NV} vertices (max {MaxVerts})");
        // volume, centroid, inertia (tetrahedra from an interior point)
        var o = Vector3.Zero;
        foreach (var v in Topo.Verts)
            o += v;
        o /= Topo.NV;
        float vol = 0;
        var cen = Vector3.Zero;
        float xx = 0, yy = 0, zz = 0, xy = 0, xz = 0, yz = 0;
        for (int f = 0; f < Topo.NF; f++)
        {
            int s = Topo.FaceStart[f], n = Topo.FaceCount[f];
            var a = Topo.Verts[Topo.FaceIdx[s]];
            for (int i = 1; i + 1 < n; i++)
            {
                var b = Topo.Verts[Topo.FaceIdx[s + i]];
                var c = Topo.Verts[Topo.FaceIdx[s + i + 1]];
                var p0 = Vector3.Zero;
                var p1 = a - o;
                var p2 = b - o;
                var p3 = c - o;
                float dv = Vector3.Dot(p1, Vector3.Cross(p2, p3)) / 6f;
                vol += dv;
                cen += dv * (p1 + p2 + p3) / 4f;
                // covariance of the tetrahedron (Tonon 2004 style, about o)
                Cov(p1, p2, p3, dv, ref xx, ref yy, ref zz, ref xy, ref xz, ref yz);
            }
        }
        Volume = vol;
        var cl = vol > 1e-12f ? cen / vol : Vector3.Zero;
        Centroid = cl + o;
        // second moments about o → about the centroid (per unit mass)
        float k = vol > 1e-12f ? 1 / vol : 0;
        xx *= k;
        yy *= k;
        zz *= k;
        xy *= k;
        xz *= k;
        yz *= k;
        xx -= cl.X * cl.X;
        yy -= cl.Y * cl.Y;
        zz -= cl.Z * cl.Z;
        xy -= cl.X * cl.Y;
        xz -= cl.X * cl.Z;
        yz -= cl.Y * cl.Z;
        UnitInertia = new Mat3(new Vector3(yy + zz, -xy, -xz), new Vector3(-xy, xx + zz, -yz), new Vector3(-xz, -yz, xx + yy));
        float br = 0;
        foreach (var v in Topo.Verts)
            br = MathF.Max(br, v.Length());
        BoundingRadius = br;
    }

    private static void Cov(Vector3 a, Vector3 b, Vector3 c, float vol, ref float xx, ref float yy, ref float zz, ref float xy, ref float xz, ref float yz)
    {
        // ∫ x_i x_j over a tetrahedron (0, a, b, c) = vol/20 · (Σ_k a_k,i a_k,j + (Σ_k a_k,i)(Σ_k a_k,j))
        static float S(float a0, float a1, float a2, float b0, float b1, float b2) => a0 * b0 + a1 * b1 + a2 * b2 + (a0 + a1 + a2) * (b0 + b1 + b2);
        float k = vol / 20f;
        xx += k * S(a.X, b.X, c.X, a.X, b.X, c.X);
        yy += k * S(a.Y, b.Y, c.Y, a.Y, b.Y, c.Y);
        zz += k * S(a.Z, b.Z, c.Z, a.Z, b.Z, c.Z);
        xy += k * S(a.X, b.X, c.X, a.Y, b.Y, c.Y);
        xz += k * S(a.X, b.X, c.X, a.Z, b.Z, c.Z);
        yz += k * S(a.Y, b.Y, c.Y, a.Z, b.Z, c.Z);
    }

    /// <summary>An incremental hull (O(n²), built once): returns triangles as vertex index triples, wound outward.</summary>
    private static List<int[]> Quickhull(List<Vector3> p)
    {
        int n = p.Count;
        if (n < 4)
            throw new ArgumentException("convex hull: needs 4 points that are not coplanar");
        // initial tetrahedron
        int i0 = 0, i1 = -1, i2 = -1, i3 = -1;
        float best = 0;
        for (int i = 1; i < n; i++)
        {
            float d = Vector3.DistanceSquared(p[i], p[i0]);
            if (d > best)
            {
                best = d;
                i1 = i;
            }
        }
        best = 0;
        for (int i = 0; i < n; i++)
        {
            if (i == i0 || i == i1)
                continue;
            float d = Vector3.Cross(p[i1] - p[i0], p[i] - p[i0]).LengthSquared();
            if (d > best)
            {
                best = d;
                i2 = i;
            }
        }
        best = 0;
        var nrm = Vector3.Cross(p[i1] - p[i0], p[i2] - p[i0]);
        for (int i = 0; i < n; i++)
        {
            if (i == i0 || i == i1 || i == i2)
                continue;
            float d = MathF.Abs(Vector3.Dot(nrm, p[i] - p[i0]));
            if (d > best)
            {
                best = d;
                i3 = i;
            }
        }
        if (i1 < 0 || i2 < 0 || i3 < 0 || best < 1e-9f)
            throw new ArgumentException("convex hull: degenerate points");
        var centre = (p[i0] + p[i1] + p[i2] + p[i3]) / 4;
        var tris = new List<int[]>();
        void Add(int a, int b, int c)
        {
            var nn = Vector3.Cross(p[b] - p[a], p[c] - p[a]);
            if (Vector3.Dot(nn, p[a] - centre) < 0)
                tris.Add(new[] { a, c, b });
            else
                tris.Add(new[] { a, b, c });
        }
        Add(i0, i1, i2);
        Add(i0, i1, i3);
        Add(i0, i2, i3);
        Add(i1, i2, i3);
        for (int i = 0; i < n; i++)
        {
            if (i == i0 || i == i1 || i == i2 || i == i3)
                continue;
            var q = p[i];
            var visible = new List<int>();
            for (int t = 0; t < tris.Count; t++)
            {
                var tr = tris[t];
                var nn = Vector3.Cross(p[tr[1]] - p[tr[0]], p[tr[2]] - p[tr[0]]);
                float l = nn.Length();
                if (l < 1e-12f)
                    continue;
                if (Vector3.Dot(nn / l, q - p[tr[0]]) > 1e-6f)
                    visible.Add(t);
            }
            if (visible.Count == 0)
                continue;
            // horizon edges: edges of visible triangles not shared with another visible triangle
            var edges = new Dictionary<long, (int A, int B)>();
            foreach (int t in visible)
            {
                var tr = tris[t];
                for (int k = 0; k < 3; k++)
                {
                    int a = tr[k], b = tr[(k + 1) % 3];
                    long rev = ((long)b << 32) | (uint)a;
                    if (edges.Remove(rev))
                        continue;
                    edges[((long)a << 32) | (uint)b] = (a, b);
                }
            }
            visible.Sort();
            for (int k = visible.Count - 1; k >= 0; k--)
                tris.RemoveAt(visible[k]);
            foreach (var (a, b) in edges.Values)
                tris.Add(new[] { a, b, i });
        }
        return tris;
    }

    private static PolyTopo MergeCoplanar(List<Vector3> p, List<int[]> tris)
    {
        // group triangles by plane (normal within ~0.5°, same offset)
        var groups = new List<(Vector3 N, float D, List<int[]> T)>();
        foreach (var t in tris)
        {
            var nn = Vector3.Cross(p[t[1]] - p[t[0]], p[t[2]] - p[t[0]]);
            float l = nn.Length();
            if (l < 1e-12f)
                continue;
            nn /= l;
            float d = Vector3.Dot(nn, p[t[0]]);
            int g = groups.FindIndex(x => Vector3.Dot(x.N, nn) > 0.99996f && MathF.Abs(x.D - d) < 1e-4f);
            if (g < 0)
                groups.Add((nn, d, new List<int[]> { t }));
            else
                groups[g].T.Add(t);
        }
        // each group's boundary loop (edges used once), chained
        var used = new Dictionary<int, int>();
        var verts = new List<Vector3>();
        int Map(int i)
        {
            if (!used.TryGetValue(i, out int j))
            {
                j = verts.Count;
                used[i] = j;
                verts.Add(p[i]);
            }
            return j;
        }
        var faces = new List<int[]>();
        foreach (var g in groups)
        {
            var count = new Dictionary<long, (int A, int B)>();
            foreach (var t in g.T)
                for (int k = 0; k < 3; k++)
                {
                    int a = t[k], b = t[(k + 1) % 3];
                    long rev = ((long)b << 32) | (uint)a;
                    if (count.Remove(rev))
                        continue;
                    count[((long)a << 32) | (uint)b] = (a, b);
                }
            var next = new Dictionary<int, int>();
            foreach (var (a, b) in count.Values)
                next[a] = b;
            if (next.Count < 3)
                continue;
            int start = next.Keys.First();
            var loop = new List<int>();
            int cur = start;
            for (int guard = 0; guard <= next.Count; guard++)
            {
                loop.Add(cur);
                if (!next.TryGetValue(cur, out cur) || cur == start)
                    break;
            }
            // drop collinear points on the loop
            var clean = new List<int>();
            for (int k = 0; k < loop.Count; k++)
            {
                var a = p[loop[(k + loop.Count - 1) % loop.Count]];
                var b = p[loop[k]];
                var c = p[loop[(k + 1) % loop.Count]];
                if (Vector3.Cross(b - a, c - b).LengthSquared() > 1e-12f)
                    clean.Add(loop[k]);
            }
            if (clean.Count < 3)
                continue;
            faces.Add(clean.Select(Map).ToArray());
        }
        return PolyTopo.Build(verts.ToArray(), faces);
    }
}
