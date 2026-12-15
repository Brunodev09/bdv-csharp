using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace BdvEngine;

/// <summary>One ray hit: where, on which triangle of which mesh, with the interpolated surface data.</summary>
public struct MeshHit
{
    /// <summary>World distance from the ray origin.</summary>
    public float Distance;
    /// <summary>World-space hit point.</summary>
    public Vector3 Point;
    /// <summary>World-space interpolated vertex normal, turned to face the ray.</summary>
    public Vector3 Normal;
    /// <summary>World-space geometric normal of the triangle (its winding; may face away from the ray).</summary>
    public Vector3 FaceNormal;
    public SimObject Node;
    public IComponent Component;
    public Mesh Mesh;
    /// <summary>Triangle index (index-buffer order) and its three vertex indices.</summary>
    public int Triangle, A, B, C;
    /// <summary>Barycentric weights of A, B, C.</summary>
    public Vector3 Barycentric;
    public Vector2 Uv;
    /// <summary>Instance index inside an <see cref="InstancedMeshComponent"/>, −1 otherwise.</summary>
    public int Instance;
    public override string ToString() => $"{Node?.Name} tri {Triangle} at {Distance:F3} ({Point:F3})" + (Instance >= 0 ? $" instance {Instance}" : "");
}

/// <summary>
/// Exact ray casts against everything a scene draws — static meshes (a cached per-mesh triangle BVH), LOD groups (level
/// 0), instanced meshes (per instance) and skinned meshes (CPU-skinned in the current pose) — returning EVERY hit,
/// nearest first, with the triangle, barycentrics, interpolated uv and normal (three.js <c>Raycaster.intersectObject(s)</c>
/// behaviour: near/far limits, recursion, all intersections sorted). Hidden subtrees are skipped unless
/// <see cref="IncludeHidden"/>. No allocation per query after warm-up (pass your own list).
/// <code>
/// var rc = new Raycaster { Far = 50 };
/// var hits = new List&lt;MeshHit&gt;();
/// rc.Cast(w.Scene.Root, w.Camera.ScreenRay(mx, my, vw, vh), hits);
/// if (hits.Count > 0) Decal.Spawn(hits[0].Point, hits[0].Normal);
/// </code>
/// </summary>
public sealed class Raycaster
{
    /// <summary>Hits closer than this are ignored.</summary>
    public float Near;
    /// <summary>Hits farther than this are ignored.</summary>
    public float Far = float.PositiveInfinity;
    /// <summary>Also test nodes that are hidden (or under a hidden parent).</summary>
    public bool IncludeHidden;
    /// <summary>Which triangle sides count: <see cref="RaycastSides.Material"/> (default) follows each material's
    /// <see cref="Material.Side"/> like three.js (front-sided materials are hit from the front only, double-sided from
    /// both); or force <see cref="RaycastSides.Both"/>, <see cref="RaycastSides.Front"/>, <see cref="RaycastSides.Back"/>.</summary>
    public RaycastSides Sides = RaycastSides.Material;
    /// <summary>Optional node filter (layers, tags, groups): return false to skip a node (its children are still visited).</summary>
    public Func<SimObject, bool>? Filter;

    internal sealed class MeshBvh
    {
        public TriangleBvh Bvh = null!; public int[] Idx = null!; public int Version;
    }
    private static readonly ConditionalWeakTable<Mesh, MeshBvh> _cache = new();
    [ThreadStatic] private static List<(float T, int Tri, float U, float V)>? _scratch;
    [ThreadStatic] private static Vector3[]? _skinned;
    private static readonly ConditionalWeakTable<Mesh, Tuple<int, int[]>> _indices = new();

    /// <summary>Append every hit under <paramref name="root"/> (itself included) to <paramref name="hits"/>, sorted by
    /// distance; returns how many were added.</summary>
    public int Cast(SimObject root, in Ray ray, List<MeshHit> hits, bool recursive = true)
    {
        int start = hits.Count;
        Walk(root, ray, hits, recursive);
        // insertion sort by distance (stable, allocation-free; hit lists are short)
        var span = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(hits);
        for (int i = start + 1; i < span.Length; i++)
        {
            var h = span[i];
            int j = i - 1;
            while (j >= start && span[j].Distance > h.Distance)
            {
                span[j + 1] = span[j];
                j--;
            }
            span[j + 1] = h;
        }
        return hits.Count - start;
    }

    /// <summary>Every hit in the world's scene.</summary>
    public int Cast(World w, in Ray ray, List<MeshHit> hits) => Cast(w.Scene.Root, ray, hits);

    /// <summary>The nearest hit.</summary>
    public bool CastFirst(SimObject root, in Ray ray, out MeshHit hit)
    {
        var list = _firstScratch ??= new List<MeshHit>();
        list.Clear();
        Cast(root, ray, list);
        hit = list.Count > 0 ? list[0] : default;
        return list.Count > 0;
    }
    [ThreadStatic] private static List<MeshHit>? _firstScratch;

    private void Walk(SimObject o, in Ray ray, List<MeshHit> hits, bool recursive)
    {
        if (!IncludeHidden && !o.Visible)
            return;
        if (Filter == null || Filter(o))
        {
            var comps = o.Components;
            for (int i = 0; i < comps.Count; i++)
                switch (comps[i])
                {
                    case MeshComponent mc:
                        TestMesh(o, mc, mc.Mesh, mc.Material, o.WorldMatrix, -1, ray, hits);
                        break;
                    case LodComponent { Levels.Count: > 0 } lod:
                        TestMesh(o, lod, lod.Levels[0].Mesh, lod.Levels[0].Material, o.WorldMatrix, -1, ray, hits);
                        break;
                    case InstancedMeshComponent imc:
                        TestInstanced(o, imc, ray, hits);
                        break;
                    case SkinnedMeshComponent smc:
                        TestSkinned(o, smc, ray, hits);
                        break;
                }
        }
        if (!recursive)
            return;
        var ch = o.Children;
        for (int i = 0; i < ch.Count; i++)
            Walk(ch[i], ray, hits, true);
    }

    /// <summary>The cached triangle BVH of a mesh's drawn range (rebuilt when the mesh's vertex data changes).</summary>
    internal static MeshBvh? BvhFor(Mesh mesh)
    {
        if (_cache.TryGetValue(mesh, out var c) && c.Version == mesh.DataVersion)
            return c;
        if (mesh.Primitive != Silk.NET.OpenGL.PrimitiveType.Triangles || mesh.VertexCount == 0)
            return null;
        int vc = mesh.VertexCount, stride = mesh.Stride;
        var data = mesh.VertexData;
        var pos = new List<Vector3>(vc);
        for (int v = 0; v < vc; v++)
            pos.Add(new Vector3(data[v * stride], data[v * stride + 1], data[v * stride + 2]));
        var idx = ReadIndices(mesh);
        var mb = new MeshBvh { Bvh = new TriangleBvh(pos, new List<int>(idx)), Idx = idx, Version = mesh.DataVersion };
        _cache.AddOrUpdate(mesh, mb);
        return mb;
    }

    internal static int[] ReadIndices(Mesh mesh)
    {
        var (first, count) = mesh.DrawnRange;
        var i16 = mesh.Indices16;
        var i32 = mesh.Indices32;
        int n = count - count % 3;
        var idx = new int[n];
        if (i32.Length > 0)
        for (int i = 0; i < n; i++)
            idx[i] = (int)i32[first + i];
        else if (i16.Length > 0)
        for (int i = 0; i < n; i++)
            idx[i] = i16[first + i];
        else
        for (int i = 0; i < n; i++)
            idx[i] = first + i;
        return idx;
    }

    /// <summary>Which sides of a triangle a ray may hit, for this material: (front, back).</summary>
    private (bool, bool) SidesFor(Material? m) => Sides switch
    {
        RaycastSides.Both => (true, true),
        RaycastSides.Front => (true, false),
        RaycastSides.Back => (false, true),
        _ => m?.Side switch { MaterialSide.Double => (true, true), MaterialSide.Back => (false, true), _ => (true, false) },
    };

    private void TestMesh(SimObject o, IComponent comp, Mesh mesh, Material? material, in Matrix4x4 world, int instance, in Ray ray, List<MeshHit> hits)
    {
        var (front, back) = SidesFor(material);
        if (mesh.VertexCount == 0)
            return;
        var wb = Frustum.TransformBounds(new Bounds(mesh.BoundsMin, mesh.BoundsMax), world);
        if (!ray.Intersect(wb, out float tb) || tb > Far)
            return;
        if (!Matrix4x4.Invert(world, out var inv))
            return;
        var mb = BvhFor(mesh);
        if (mb == null)
            return;
        var lo = Vector3.Transform(ray.Origin, inv);
        var ld = Vector3.TransformNormal(ray.Direction, inv);
        float scale = ld.Length();
        if (scale < 1e-20f)
            return;
        ld /= scale;
        var scratch = _scratch ??= new();
        scratch.Clear();
        // local distances: world distance × scale (the local direction was normalised)
        mb.Bvh.RaycastAll(lo, ld, Near * scale * 0.999f, float.IsPositiveInfinity(Far) ? float.MaxValue : Far * scale * 1.001f, scratch);
        if (scratch.Count == 0)
            return;
        Matrix4x4.Invert(world, out var nInv);
        var normalM = Matrix4x4.Transpose(nInv);
        var data = mesh.VertexData;
        int stride = mesh.Stride;
        foreach (var (tl, tri, u, v) in scratch)
        {
            int a = mb.Idx[tri * 3], b = mb.Idx[tri * 3 + 1], c = mb.Idx[tri * 3 + 2];
            var pa = P(data, a, stride);
            var pb = P(data, b, stride);
            var pc = P(data, c, stride);
            var fnLocal = Vector3.Cross(pb - pa, pc - pa);
            // winding seen from the ray in local space; a mirroring transform flips it
            bool facing = Vector3.Dot(fnLocal, ld) < 0;
            if (world.GetDeterminant() < 0)
                facing = !facing;
            if (facing ? !front : !back)
                continue;
            var pw = Vector3.Transform(lo + ld * tl, world);
            float t = Vector3.Distance(pw, ray.Origin);
            if (t < Near || t > Far)
                continue;
            float w0 = 1 - u - v;
            var n = Vector3.TransformNormal(N(data, a, stride) * w0 + N(data, b, stride) * u + N(data, c, stride) * v, normalM);
            var fn = Vector3.TransformNormal(fnLocal, normalM);
            n = n.LengthSquared() > 0 ? Vector3.Normalize(n) : Vector3.Normalize(fn);
            if (Vector3.Dot(n, ray.Direction) > 0)
                n = -n;
            hits.Add(new MeshHit
            {
                Distance = t,
                Point = pw,
                Normal = n,
                FaceNormal = fn.LengthSquared() > 0 ? Vector3.Normalize(fn) : fn,
                Node = o,
                Component = comp,
                Mesh = mesh,
                Triangle = tri,
                A = a,
                B = b,
                C = c,
                Barycentric = new Vector3(w0, u, v),
                Uv = Uv(data, a, stride) * w0 + Uv(data, b, stride) * u + Uv(data, c, stride) * v,
                Instance = instance,
            });
        }
    }

    private void TestInstanced(SimObject o, InstancedMeshComponent c, in Ray ray, List<MeshHit> hits)
    {
        int n = Math.Min(c.Count, c.Capacity);
        if (n == 0)
            return;
        var mats = MemoryMarshal.Cast<float, Matrix4x4>(c.MatrixData.AsSpan(0, n * 16));
        var owner = o.WorldMatrix;
        bool identity = owner.IsIdentity;
        for (int i = 0; i < n; i++)
        {
            var m = identity ? mats[i] : mats[i] * owner;
            TestMesh(o, c, c.Mesh, c.Material, m, i, ray, hits);
        }
    }

    private void TestSkinned(SimObject o, SkinnedMeshComponent smc, in Ray ray, List<MeshHit> hits)
    {
        var mesh = smc.Mesh;
        var skin = smc.Skin;
        var (front, back) = SidesFor(smc.Material);
        int vc = mesh.VertexCount;
        if (vc == 0)
            return;
        Span<Matrix4x4> palette = skin.JointCount <= 128 ? stackalloc Matrix4x4[skin.JointCount] : new Matrix4x4[skin.JointCount];
        {
            var mw = o.WorldMatrix;
            for (int j = 0; j < palette.Length; j++)
                palette[j] = skin.WorldPalette(j, mw);
        }   // [malleus-people] pose-buffer skins
        var data = mesh.VertexData;
        int stride = mesh.Stride;
        var pos = _skinned is { } buf && buf.Length >= vc ? buf : (_skinned = new Vector3[Math.Max(vc, 1024)]);
        var mn = new Vector3(float.MaxValue);
        var mx = new Vector3(float.MinValue);
        var world = o.WorldMatrix;
        for (int v = 0; v < vc; v++)
        {
            int b = v * stride;
            var p = new Vector3(data[b], data[b + 1], data[b + 2]);
            Vector3 sum = Vector3.Zero;
            float ws = 0;
            for (int k = 0; k < 4; k++)
            {
                float wgt = data[b + 12 + k];
                if (wgt <= 0)
                    continue;
                int ji = (int)data[b + 8 + k];
                if ((uint)ji >= (uint)palette.Length)
                    continue;
                sum += Vector3.Transform(p, palette[ji]) * wgt;
                ws += wgt;
            }
            var wp = ws > 1e-6f ? sum / ws : Vector3.Transform(p, world);
            pos[v] = wp;
            mn = Vector3.Min(mn, wp);
            mx = Vector3.Max(mx, wp);
        }
        if (!ray.Intersect(new Bounds(mn, mx), out float tb) || tb > Far)
            return;
        if (!_indices.TryGetValue(mesh, out var ic) || ic.Item1 != mesh.DataVersion)
            _indices.AddOrUpdate(mesh, ic = Tuple.Create(mesh.DataVersion, ReadIndices(mesh)));
        var idx = ic.Item2;
        for (int t = 0; t + 2 < idx.Length; t += 3)
        {
            int a = idx[t], b = idx[t + 1], c = idx[t + 2];
            if (!ray.IntersectTriangle(pos[a], pos[b], pos[c], false, out float d, out float u, out float v))
                continue;
            if (d < Near || d > Far)
                continue;
            var fn = Vector3.Cross(pos[b] - pos[a], pos[c] - pos[a]);
            if (Vector3.Dot(fn, ray.Direction) < 0 ? !front : !back)
                continue;
            fn = fn.LengthSquared() > 0 ? Vector3.Normalize(fn) : fn;
            float w0 = 1 - u - v;
            hits.Add(new MeshHit
            {
                Distance = d,
                Point = ray.At(d),
                Normal = Vector3.Dot(fn, ray.Direction) > 0 ? -fn : fn,
                FaceNormal = fn,
                Node = o,
                Component = smc,
                Mesh = mesh,
                Triangle = t / 3,
                A = a,
                B = b,
                C = c,
                Barycentric = new Vector3(w0, u, v),
                Uv = Uv(data, a, stride) * w0 + Uv(data, b, stride) * u + Uv(data, c, stride) * v,
                Instance = -1,
            });
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static Vector3 P(ReadOnlySpan<float> d, int v, int s) => new(d[v * s], d[v * s + 1], d[v * s + 2]);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static Vector3 N(ReadOnlySpan<float> d, int v, int s) => new(d[v * s + 3], d[v * s + 4], d[v * s + 5]);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static Vector2 Uv(ReadOnlySpan<float> d, int v, int s) => new(d[v * s + 6], d[v * s + 7]);
}

/// <summary>Triangle sides a <see cref="Raycaster"/> hits.</summary>
public enum RaycastSides
{
    /// <summary>As each object's material is drawn (<see cref="Material.Side"/>): front, back or both — three.js behaviour.</summary>
    Material,
    Both,
    Front,
    Back,
}
