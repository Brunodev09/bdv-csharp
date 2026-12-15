using System.Numerics;
using System.Runtime.InteropServices;

namespace BdvEngine;

/// <summary>
/// Minimal bounding-volume hierarchy over a triangle list, for CPU ray queries during geometry
/// bakes (<see cref="Geometry.BakeAO"/>), <see cref="Raycaster"/> and <see cref="Decal"/> box queries. Median split on the longest axis, flattened nodes,
/// iterative traversal — enough for tens of thousands of rays per bake without allocation.
/// Thread-safe for concurrent <see cref="Raycast"/> calls once built.
/// </summary>
internal sealed class TriangleBvh
{
    private readonly Vector3[] _a, _e1, _e2;   // triangle vertex 0 and two edges (Möller–Trumbore)
    private readonly int[] _tri;               // triangle order (leaves index into this)
    private readonly List<NodeData> _nodes = new();
    private const int LeafSize = 4;
    private float[] _keys;   // build scratch

    [StructLayout(LayoutKind.Sequential)]
    private struct NodeData
    {
        public Vector3 Min, Max;
        public int Left;    // child index (right = Left + 1) or -1 for a leaf
        public int Start, Count;
    }

    public TriangleBvh(List<Vector3> positions, List<int> indices)
    {
        int n = indices.Count / 3;
        _a = new Vector3[n];
        _e1 = new Vector3[n];
        _e2 = new Vector3[n];
        var cent = new Vector3[n];
        var mins = new Vector3[n];
        var maxs = new Vector3[n];
        for (int t = 0; t < n; t++)
        {
            Vector3 a = positions[indices[3 * t]], b = positions[indices[3 * t + 1]], c = positions[indices[3 * t + 2]];
            _a[t] = a;
            _e1[t] = b - a;
            _e2[t] = c - a;
            mins[t] = Vector3.Min(a, Vector3.Min(b, c));
            maxs[t] = Vector3.Max(a, Vector3.Max(b, c));
            cent[t] = (a + b + c) / 3f;
        }
        _tri = new int[n];
        for (int i = 0; i < n; i++)
            _tri[i] = i;
        _keys = new float[n];
        if (n > 0)
            Build(0, n, cent, mins, maxs);
        _keys = null!;
    }

    private int Build(int start, int count, Vector3[] cent, Vector3[] mins, Vector3[] maxs)
    {
        var node = new NodeData { Min = new Vector3(float.MaxValue), Max = new Vector3(float.MinValue), Left = -1, Start = start, Count = count };
        var cmin = new Vector3(float.MaxValue);
        var cmax = new Vector3(float.MinValue);
        for (int i = start; i < start + count; i++)
        {
            int t = _tri[i];
            node.Min = Vector3.Min(node.Min, mins[t]);
            node.Max = Vector3.Max(node.Max, maxs[t]);
            cmin = Vector3.Min(cmin, cent[t]);
            cmax = Vector3.Max(cmax, cent[t]);
        }
        int index = _nodes.Count;
        _nodes.Add(node);
        if (count <= LeafSize)
            return index;

        var ext = cmax - cmin;
        int axis = ext.X >= ext.Y && ext.X >= ext.Z ? 0 : ext.Y >= ext.Z ? 1 : 2;
        int mid = start + count / 2;
        // median split by selection (O(n) per level, no comparer delegate) instead of a full sort
        for (int i = start; i < start + count; i++)
            _keys[i] = Axis(cent[_tri[i]], axis);
        Select(_keys, _tri, start, start + count - 1, mid);
        int left = Build(start, mid - start, cent, mins, maxs);
        int right = Build(mid, start + count - mid, cent, mins, maxs);
        var nd = _nodes[index];
        nd.Left = left;
        nd.Start = right;   // for interior nodes Start holds the right child
        nd.Count = 0;
        _nodes[index] = nd;
        return index;
    }

    private static float Axis(Vector3 v, int a) => a == 0 ? v.X : a == 1 ? v.Y : v.Z;

    /// <summary>Quickselect: reorder [lo, hi] so position k holds its sorted element, smaller keys before it.</summary>
    private static void Select(float[] keys, int[] items, int lo, int hi, int k)
    {
        while (hi > lo)
        {
            float pivot = keys[(lo + hi) >> 1];
            int i = lo, j = hi;
            while (i <= j)
            {
                while (keys[i] < pivot)
                    i++;
                while (keys[j] > pivot)
                    j--;
                if (i <= j)
                {
                    (keys[i], keys[j]) = (keys[j], keys[i]);
                    (items[i], items[j]) = (items[j], items[i]);
                    i++;
                    j--;
                }
            }
            if (k <= j)
                hi = j;
            else if (k >= i)
                lo = i;
            else
                return;
        }
    }

    /// <summary>Distance to the nearest hit along <paramref name="dir"/> (unit), or
    /// <paramref name="maxDist"/> when nothing is hit closer. Hits back faces too.</summary>
    public float Raycast(Vector3 origin, Vector3 dir, float maxDist)
    {
        if (_nodes.Count == 0)
            return maxDist;
        var inv = new Vector3(1f / (MathF.Abs(dir.X) > 1e-12f ? dir.X : 1e-12f),
                              1f / (MathF.Abs(dir.Y) > 1e-12f ? dir.Y : 1e-12f),
                              1f / (MathF.Abs(dir.Z) > 1e-12f ? dir.Z : 1e-12f));
        float best = maxDist;
        Span<int> stack = stackalloc int[64];
        int sp = 0;
        stack[sp++] = 0;
        var nodes = CollectionsMarshal.AsSpan(_nodes);
        while (sp > 0)
        {
            ref var nd = ref nodes[stack[--sp]];
            if (!HitBox(nd.Min, nd.Max, origin, inv, best))
                continue;
            if (nd.Left < 0)
            {
                for (int i = nd.Start; i < nd.Start + nd.Count; i++)
                {
                    int t = _tri[i];
                    float d = HitTri(origin, dir, _a[t], _e1[t], _e2[t]);
                    if (d > 0 && d < best)
                        best = d;
                }
            }
            else if (sp < 62)
            {
                stack[sp++] = nd.Left;
                stack[sp++] = nd.Start;
            }
        }
        return best;
    }

    /// <summary>Number of triangles.</summary>
    public int TriangleCount => _a.Length;

    /// <summary>Bounds of all triangles.</summary>
    public (Vector3 Min, Vector3 Max) RootBounds => _nodes.Count == 0 ? (Vector3.Zero, Vector3.Zero) : (_nodes[0].Min, _nodes[0].Max);

    /// <summary>The nearest hit in (near, maxDist): distance, triangle index (in index-buffer order) and the
    /// barycentric weights (u for vertex 1, v for vertex 2). Hits back faces too.</summary>
    public bool RaycastClosest(Vector3 origin, Vector3 dir, float near, float maxDist, out float t, out int tri, out float u, out float v)
    {
        t = maxDist;
        tri = -1;
        u = v = 0;
        if (_nodes.Count == 0)
            return false;
        var inv = Inv(dir);
        Span<int> stack = stackalloc int[64];
        int sp = 0;
        stack[sp++] = 0;
        var nodes = CollectionsMarshal.AsSpan(_nodes);
        while (sp > 0)
        {
            ref var nd = ref nodes[stack[--sp]];
            if (!HitBox(nd.Min, nd.Max, origin, inv, t))
                continue;
            if (nd.Left < 0)
            {
                for (int i = nd.Start; i < nd.Start + nd.Count; i++)
                {
                    int k = _tri[i];
                    float d = HitTri(origin, dir, _a[k], _e1[k], _e2[k], out float uu, out float vv);
                    if (d >= near && d < t)
                    {
                        t = d;
                        tri = k;
                        u = uu;
                        v = vv;
                    }
                }
            }
            else if (sp < 62)
            {
                stack[sp++] = nd.Left;
                stack[sp++] = nd.Start;
            }
        }
        return tri >= 0;
    }

    /// <summary>Every hit in [near, far] (unsorted): (distance, triangle, u, v) appended to <paramref name="hits"/>.</summary>
    public void RaycastAll(Vector3 origin, Vector3 dir, float near, float far, List<(float T, int Tri, float U, float V)> hits)
    {
        if (_nodes.Count == 0)
            return;
        var inv = Inv(dir);
        Span<int> stack = stackalloc int[64];
        int sp = 0;
        stack[sp++] = 0;
        var nodes = CollectionsMarshal.AsSpan(_nodes);
        while (sp > 0)
        {
            ref var nd = ref nodes[stack[--sp]];
            if (!HitBox(nd.Min, nd.Max, origin, inv, far))
                continue;
            if (nd.Left < 0)
            {
                for (int i = nd.Start; i < nd.Start + nd.Count; i++)
                {
                    int k = _tri[i];
                    float d = HitTri(origin, dir, _a[k], _e1[k], _e2[k], out float uu, out float vv);
                    if (d >= near && d <= far)
                        hits.Add((d, k, uu, vv));
                }
            }
            else if (sp < 62)
            {
                stack[sp++] = nd.Left;
                stack[sp++] = nd.Start;
            }
        }
    }

    /// <summary>Triangles whose bounds overlap the box [min, max] (appended, unsorted).</summary>
    public void Query(Vector3 min, Vector3 max, List<int> tris)
    {
        if (_nodes.Count == 0)
            return;
        Span<int> stack = stackalloc int[64];
        int sp = 0;
        stack[sp++] = 0;
        var nodes = CollectionsMarshal.AsSpan(_nodes);
        while (sp > 0)
        {
            ref var nd = ref nodes[stack[--sp]];
            if (nd.Max.X < min.X || nd.Max.Y < min.Y || nd.Max.Z < min.Z || nd.Min.X > max.X || nd.Min.Y > max.Y || nd.Min.Z > max.Z)
                continue;
            if (nd.Left < 0)
            {
                for (int i = nd.Start; i < nd.Start + nd.Count; i++)
                {
                    int k = _tri[i];
                    var a = _a[k];
                    var b = a + _e1[k];
                    var c = a + _e2[k];
                    var tmn = Vector3.Min(a, Vector3.Min(b, c));
                    var tmx = Vector3.Max(a, Vector3.Max(b, c));
                    if (tmx.X < min.X || tmx.Y < min.Y || tmx.Z < min.Z || tmn.X > max.X || tmn.Y > max.Y || tmn.Z > max.Z)
                        continue;
                    tris.Add(k);
                }
            }
            else if (sp < 62)
            {
                stack[sp++] = nd.Left;
                stack[sp++] = nd.Start;
            }
        }
    }

    private static Vector3 Inv(Vector3 dir) => new(1f / (MathF.Abs(dir.X) > 1e-12f ? dir.X : 1e-12f),
                                                    1f / (MathF.Abs(dir.Y) > 1e-12f ? dir.Y : 1e-12f),
                                                    1f / (MathF.Abs(dir.Z) > 1e-12f ? dir.Z : 1e-12f));

    private static float HitTri(Vector3 o, Vector3 d, Vector3 a, Vector3 e1, Vector3 e2, out float u, out float v)
    {
        u = v = 0;
        var p = Vector3.Cross(d, e2);
        float det = Vector3.Dot(e1, p);
        if (MathF.Abs(det) < 1e-14f)
            return -1;
        float invDet = 1f / det;
        var s = o - a;
        u = Vector3.Dot(s, p) * invDet;
        if (u < 0 || u > 1)
            return -1;
        var q = Vector3.Cross(s, e1);
        v = Vector3.Dot(d, q) * invDet;
        if (v < 0 || u + v > 1)
            return -1;
        return Vector3.Dot(e2, q) * invDet;
    }

    private static bool HitBox(Vector3 min, Vector3 max, Vector3 o, Vector3 inv, float tMax)
    {
        var t0 = (min - o) * inv;
        var t1 = (max - o) * inv;
        var tn = Vector3.Min(t0, t1);
        var tf = Vector3.Max(t0, t1);
        float near = MathF.Max(MathF.Max(tn.X, tn.Y), MathF.Max(tn.Z, 0f));
        float far = MathF.Min(MathF.Min(tf.X, tf.Y), MathF.Min(tf.Z, tMax));
        return near <= far;
    }

    private static float HitTri(Vector3 o, Vector3 d, Vector3 a, Vector3 e1, Vector3 e2)
    {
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
}
