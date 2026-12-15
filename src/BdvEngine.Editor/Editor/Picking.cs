using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace BdvEngine.Editor;

/// <summary>A pick result: the node, the instance index inside an <see cref="InstancedMeshComponent"/> (-1 otherwise),
/// the distance along the ray, the world point and the component that was hit.</summary>
public readonly record struct PickHit(SimObject Node, int Instance, float Distance, Vector3 Point, IComponent? Component);

/// <summary>
/// Exact CPU picking for everything the renderer draws: static meshes (a per-mesh triangle BVH, built once and cached),
/// LOD groups (level 0), skinned meshes (CPU-skinned with the current pose), explicit instancing (per instance) and
/// billboards. Hidden subtrees are skipped. Meshes drawn as lines/points fall back to their bounds.
/// </summary>
public static class Picking
{
    private static readonly ConditionalWeakTable<Mesh, TriangleBvh?> _bvh = new();

    public static PickHit? Pick(World w, Ray ray, bool overlay = false, IReadOnlyCollection<SimObject>? exclude = null)
    {
        PickHit? best = null;
        float bestT = float.MaxValue;
        _exclude = exclude is { Count: > 0 } ? exclude : null;
        try
        {
            Walk(w.Scene.Root, ray, ref best, ref bestT);
            if (overlay)
                Walk(w.Scene.Overlay, ray, ref best, ref bestT);
        }
        finally { _exclude = null; }
        return best;
    }

    [ThreadStatic] private static IReadOnlyCollection<SimObject>? _exclude;

    private static void Walk(SimObject o, in Ray ray, ref PickHit? best, ref float bestT)
    {
        if (!o.Visible)
            return;
        if (_exclude != null && _exclude.Contains(o))
            return;
        var comps = o.Components;
        for (int i = 0; i < comps.Count; i++)
        {
            var c = comps[i];
            switch (c)
            {
                case MeshComponent mc:
                    TestMesh(o, mc, mc.Mesh, o.WorldMatrix, -1, ray, ref best, ref bestT);
                    break;
                case LodComponent { Levels.Count: > 0 } lod:
                    TestMesh(o, lod, lod.Levels[0].Mesh, o.WorldMatrix, -1, ray, ref best, ref bestT);
                    break;
                case SkinnedMeshComponent smc:
                    TestSkinned(o, smc, ray, ref best, ref bestT);
                    break;
                case InstancedMeshComponent imc:
                    TestInstanced(o, imc, ray, ref best, ref bestT);
                    break;
                case BillboardComponent bc:
                    {
                        var center = o.WorldMatrix.Translation + bc.Offset;
                        float r = MathF.Max(bc.Width, bc.Height) * 0.5f;
                        if (RaySphere(ray, center, r, out var t) && t < bestT)
                        {
                            bestT = t;
                            best = new PickHit(o, -1, t, ray.At(t), bc);
                        }
                        break;
                    }
            }
        }
        var ch = o.Children;
        for (int i = 0; i < ch.Count; i++)
            Walk(ch[i], ray, ref best, ref bestT);
    }

    private static void TestMesh(SimObject o, IComponent comp, Mesh mesh, in Matrix4x4 world, int instance, in Ray ray, ref PickHit? best, ref float bestT)
    {
        if (mesh.VertexCount == 0)
            return;
        if (!RayHitsBox(ray, world, mesh.BoundsMin, mesh.BoundsMax, out float tBox) || tBox > bestT)
            return;
        if (!Matrix4x4.Invert(world, out var inv))
            return;
        float t;
        if (mesh.Primitive != Silk.NET.OpenGL.PrimitiveType.Triangles)
            t = tBox;
        else
        {
            var bvh = BvhFor(mesh);
            if (bvh == null)
                t = tBox;
            else
            {
                var lo = Vector3.Transform(ray.Origin, inv);
                var ld = Vector3.TransformNormal(ray.Direction, inv);
                float len = ld.Length();
                if (len < 1e-12f)
                    return;
                ld /= len;
                float tl = bvh.Raycast(lo, ld, float.MaxValue);
                if (tl == float.MaxValue)
                    return;
                var pw = Vector3.Transform(lo + ld * tl, world);
                t = Vector3.Dot(pw - ray.Origin, ray.Direction);
            }
        }
        if (t < 0 || t >= bestT)
            return;
        bestT = t;
        best = new PickHit(o, instance, t, ray.At(t), comp);
    }

    private static void TestInstanced(SimObject o, InstancedMeshComponent c, in Ray ray, ref PickHit? best, ref float bestT)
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
            TestMesh(o, c, c.Mesh, m, i, ray, ref best, ref bestT);
        }
    }

    private static void TestSkinned(SimObject o, SkinnedMeshComponent smc, in Ray ray, ref PickHit? best, ref float bestT)
    {
        var mesh = smc.Mesh;
        var skin = smc.Skin;
        int vc = mesh.VertexCount;
        if (vc == 0)
            return;
        // world-space skinned positions with the current pose (InverseBind · JointWorld)
        var palette = new Matrix4x4[skin.JointCount];
        {
            var mw = o.WorldMatrix;
            for (int j = 0; j < palette.Length; j++)
                palette[j] = skin.WorldPalette(j, mw);
        }   // [malleus-people] pose-buffer skins
        var data = mesh.VertexData;
        int stride = mesh.Stride;
        var pos = new Vector3[vc];
        var lo = new Vector3(float.MaxValue);
        var hi = new Vector3(float.MinValue);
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
            var wp = ws > 1e-6f ? sum / ws : Vector3.Transform(p, o.WorldMatrix);
            pos[v] = wp;
            lo = Vector3.Min(lo, wp);
            hi = Vector3.Max(hi, wp);
        }
        if (!RayAabb(ray, lo, hi, out float tb) || tb > bestT)
            return;
        float bestLocal = float.MaxValue;
        var i16 = mesh.Indices16;
        var i32 = mesh.Indices32;
        int ic = i32.Length > 0 ? i32.Length : i16.Length > 0 ? i16.Length : vc;
        for (int t = 0; t + 2 < ic; t += 3)
        {
            int a, b2, c2;
            if (i32.Length > 0)
            {
                a = (int)i32[t];
                b2 = (int)i32[t + 1];
                c2 = (int)i32[t + 2];
            }
            else if (i16.Length > 0)
            {
                a = i16[t];
                b2 = i16[t + 1];
                c2 = i16[t + 2];
            }
            else
            {
                a = t;
                b2 = t + 1;
                c2 = t + 2;
            }
            float d = RayTri(ray.Origin, ray.Direction, pos[a], pos[b2], pos[c2]);
            if (d > 0 && d < bestLocal)
                bestLocal = d;
        }
        if (bestLocal == float.MaxValue || bestLocal >= bestT)
            return;
        bestT = bestLocal;
        best = new PickHit(o, -1, bestLocal, ray.At(bestLocal), smc);
    }

    private static TriangleBvh? BvhFor(Mesh mesh)
    {
        if (_bvh.TryGetValue(mesh, out var cached))
            return cached;
        TriangleBvh? bvh = null;
        try
        {
            int vc = mesh.VertexCount, stride = mesh.Stride;
            var data = mesh.VertexData;
            var pos = new List<Vector3>(vc);
            for (int v = 0; v < vc; v++)
                pos.Add(new Vector3(data[v * stride], data[v * stride + 1], data[v * stride + 2]));
            var idx = new List<int>();
            var i16 = mesh.Indices16;
            var i32 = mesh.Indices32;
            int start = mesh.DrawStart, count = mesh.DrawCount;
            if (i32.Length > 0)
            {
                int end = count < 0 ? i32.Length : Math.Min(i32.Length, start + count);
                for (int i = start; i < end; i++)
                    idx.Add((int)i32[i]);
            }
            else if (i16.Length > 0)
            {
                int end = count < 0 ? i16.Length : Math.Min(i16.Length, start + count);
                for (int i = start; i < end; i++)
                    idx.Add(i16[i]);
            }
            else
            for (int i = 0; i < vc; i++)
                idx.Add(i);
            idx.RemoveRange(idx.Count - idx.Count % 3, idx.Count % 3);
            if (idx.Count >= 3)
                bvh = new TriangleBvh(pos, idx);
        }
        catch { bvh = null; }
        _bvh.AddOrUpdate(mesh, bvh);
        return bvh;
    }

    // ── maths ────────────────────────────────────────────────────────────────

    public static bool RayHitsBox(in Ray ray, in Matrix4x4 world, Vector3 min, Vector3 max, out float t)
    {
        var (wmin, wmax) = WorldBounds(world, min, max);
        return RayAabb(ray, wmin, wmax, out t);
    }

    public static (Vector3 Min, Vector3 Max) WorldBounds(in Matrix4x4 world, Vector3 min, Vector3 max)
    {
        var wmin = new Vector3(float.MaxValue);
        var wmax = new Vector3(float.MinValue);
        for (int c = 0; c < 8; c++)
        {
            var corner = new Vector3((c & 1) == 0 ? min.X : max.X, (c & 2) == 0 ? min.Y : max.Y, (c & 4) == 0 ? min.Z : max.Z);
            var wv = Vector3.Transform(corner, world);
            wmin = Vector3.Min(wmin, wv);
            wmax = Vector3.Max(wmax, wv);
        }
        return (wmin, wmax);
    }

    public static bool RayAabb(in Ray ray, Vector3 min, Vector3 max, out float t)
    {
        t = 0f;
        float tmin = float.NegativeInfinity, tmax = float.PositiveInfinity;
        for (int a = 0; a < 3; a++)
        {
            float o = a == 0 ? ray.Origin.X : a == 1 ? ray.Origin.Y : ray.Origin.Z;
            float d = a == 0 ? ray.Direction.X : a == 1 ? ray.Direction.Y : ray.Direction.Z;
            float mn = a == 0 ? min.X : a == 1 ? min.Y : min.Z, mx = a == 0 ? max.X : a == 1 ? max.Y : max.Z;
            if (MathF.Abs(d) < 1e-8f)
            {
                if (o < mn || o > mx)
                    return false;
            }
            else
            {
                float inv = 1f / d;
                float t1 = (mn - o) * inv, t2 = (mx - o) * inv;
                if (t1 > t2)
                    (t1, t2) = (t2, t1);
                tmin = MathF.Max(tmin, t1);
                tmax = MathF.Min(tmax, t2);
                if (tmin > tmax)
                    return false;
            }
        }
        if (tmax < 0f)
            return false;
        t = tmin >= 0f ? tmin : 0f;
        return true;
    }

    public static bool RaySphere(in Ray ray, Vector3 c, float r, out float t)
    {
        var oc = ray.Origin - c;
        float b = Vector3.Dot(oc, ray.Direction);
        float cc = Vector3.Dot(oc, oc) - r * r;
        float disc = b * b - cc;
        t = 0;
        if (disc < 0)
            return false;
        t = -b - MathF.Sqrt(disc);
        if (t < 0)
            t = -b + MathF.Sqrt(disc);
        return t >= 0;
    }

    private static float RayTri(Vector3 o, Vector3 d, Vector3 a, Vector3 b, Vector3 c)
    {
        var e1 = b - a;
        var e2 = c - a;
        var p = Vector3.Cross(d, e2);
        float det = Vector3.Dot(e1, p);
        if (MathF.Abs(det) < 1e-14f)
            return -1;
        float invDet = 1f / det;
        var s = o - a;
        float u = Vector3.Dot(s, p) * invDet;
        if (u < 0 || u > 1)
            return -1;
        var q = Vector3.Cross(s, e1);
        float v = Vector3.Dot(d, q) * invDet;
        if (v < 0 || u + v > 1)
            return -1;
        return Vector3.Dot(e2, q) * invDet;
    }

    /// <summary>World-space bounds of a node's subtree (drawables only); false when it draws nothing.</summary>
    public static bool SubtreeBounds(SimObject o, out Vector3 min, out Vector3 max, int instance = -1)
    {
        min = new Vector3(float.MaxValue);
        max = new Vector3(float.MinValue);
        bool any = false;
        Accumulate(o, ref min, ref max, ref any, instance, 0);
        return any;
    }

    private static void Accumulate(SimObject o, ref Vector3 min, ref Vector3 max, ref bool any, int instance, int depth)
    {
        if (depth > 0 && !o.Visible)
            return;
        foreach (var c in o.Components)
        {
            Mesh? m = c switch
            {
                MeshComponent mc => mc.Mesh,
                LodComponent { Levels.Count: > 0 } l => l.Levels[0].Mesh,
                SkinnedMeshComponent s => s.Mesh,
                _ => null
            };
            if (m != null && m.VertexCount > 0)
            {
                var (a, b) = WorldBounds(o.WorldMatrix, m.BoundsMin, m.BoundsMax);
                min = Vector3.Min(min, a);
                max = Vector3.Max(max, b);
                any = true;
            }
            else if (c is InstancedMeshComponent imc && imc.Count > 0)
            {
                var mats = MemoryMarshal.Cast<float, Matrix4x4>(imc.MatrixData.AsSpan(0, Math.Min(imc.Count, imc.Capacity) * 16));
                int from = instance >= 0 && instance < mats.Length ? instance : 0, to = instance >= 0 && instance < mats.Length ? instance + 1 : mats.Length;
                for (int i = from; i < to; i++)
                {
                    var (a, b) = WorldBounds(mats[i] * o.WorldMatrix, imc.Mesh.BoundsMin, imc.Mesh.BoundsMax);
                    min = Vector3.Min(min, a);
                    max = Vector3.Max(max, b);
                    any = true;
                }
            }
            else if (c is BillboardComponent bc)
            {
                var p = o.WorldMatrix.Translation + bc.Offset;
                var r = new Vector3(MathF.Max(bc.Width, bc.Height) * 0.5f);
                min = Vector3.Min(min, p - r);
                max = Vector3.Max(max, p + r);
                any = true;
            }
        }
        if (instance >= 0)
            return;
        foreach (var ch in o.Children)
            Accumulate(ch, ref min, ref max, ref any, -1, depth + 1);
    }
}
