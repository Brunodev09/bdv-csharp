// [malleus-kernel] NEW FILE: native mesh simplification for LODs (requested by the MALLEUS port, kit deliverable).
// Quadric-error edge collapse with meshoptimizer's API shape and topology rules (vertex kinds, edge loops, attribute
// seams, per-pass collapse ordering), so code written against `meshopt_simplify*` keeps its meaning; computed in managed
// code with double-precision quadrics, an exact collapse order and a parallel ranking pass instead of the WebAssembly module.
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace BdvEngine;

/// <summary>Options of <see cref="MeshSimplifier"/> (the meaning of meshoptimizer's <c>meshopt_Simplify*</c> flags).</summary>
[Flags]
public enum SimplifyOptions
{
    None = 0,
    /// <summary>Vertices on open borders never move: the outline of an open piece (or a piece that meets another) stays exact.</summary>
    LockBorder = 1,
    /// <summary>Accepted for compatibility (the work is proportional to the referenced vertices anyway).</summary>
    Sparse = 2,
    /// <summary>Target and result errors are in model units instead of relative to the mesh extent.</summary>
    ErrorAbsolute = 4,
    /// <summary>Drop disconnected parts whose size is below the target error.</summary>
    Prune = 8,
    /// <summary>Prefer short edges (more regular triangle sizes and shapes); the geometric error limit still holds.</summary>
    Regularize = 16,
    /// <summary>Accepted for compatibility; attribute seams of complex vertices are always kept exact.</summary>
    Permissive = 32,
}

/// <summary>
/// Native mesh simplifier (LOD generation). <see cref="Simplify(Span{uint}, ReadOnlySpan{uint}, ReadOnlySpan{float}, int, int, float, SimplifyOptions, out float)"/>
/// and friends follow meshoptimizer's contracts: an index buffer and a strided float position stream in, a reduced index buffer
/// into the same vertices out (vertices are never created), <c>targetError</c> relative to the mesh extent (unless
/// <see cref="SimplifyOptions.ErrorAbsolute"/>), and the reached error returned. The <see cref="Geometry"/> helpers
/// (<see cref="SimplifyIndices"/>, <see cref="Simplified"/>, <see cref="Compacted"/>) wrap it for engine meshes.
/// Thread-safe: every call owns its state, so LODs of different meshes can be built on worker threads concurrently.
/// </summary>
public static class MeshSimplifier
{
    /// <summary>[malleus-perf2] Big per-thread scratch for simplification jobs (arrays over 32 K elements): each thread keeps the
    /// arrays its last jobs used (power-of-two sizes, at most 24 per thread) and reuses them; <see cref="TrimScratch"/> — called
    /// by the app after loading, and by itself after 4 s without a job — drops them all. A loading burst of LOD builds made ~4.6
    /// GB of garbage of them before (MALLEUS, 11 s of boot).</summary>
    public static void TrimScratch() => BigScratch.Trim();
    /// <summary>[malleus-perf2] Bytes the per-thread big scratch holds now.</summary>
    public static long ScratchBytes => BigScratch.Bytes;

    private static class BigScratch
    {
        private sealed class Local
        {
            public readonly List<(Array A, int Elem)> Free = new(); public int Epoch;
        }
        [ThreadStatic] private static Local? _local;
        private static readonly List<Local> _all = new();
        private static int _epoch;
        private static long _bytes, _lastUse;
        private static Timer? _timer;
        private static bool _ended;   // [malleus-sweep] the program ended: no new timer (a straggling job only uses the lists)
        public static long Bytes => Interlocked.Read(ref _bytes);

        private static Local Mine()
        {
            var l = _local;
            if (l == null)
            {
                l = _local = new Local { Epoch = Volatile.Read(ref _epoch) };
                lock (_all)
                    _all.Add(l);
            }
            if (l.Epoch != Volatile.Read(ref _epoch))
            lock (l)
            {
                l.Free.Clear();
                l.Epoch = Volatile.Read(ref _epoch);
            }
            return l;
        }

        public static T[] Take<T>(int n)
        {
            Interlocked.Exchange(ref _lastUse, Environment.TickCount64);
            EnsureTimer();
            var l = Mine();
            lock (l)
            {
                int best = -1;
                for (int i = 0; i < l.Free.Count; i++)
                    if (l.Free[i].A is T[] a && a.Length >= n && (best < 0 || a.Length < l.Free[best].A.Length))
                        best = i;
                if (best >= 0)
                {
                    var (a, e) = l.Free[best];
                    l.Free.RemoveAt(best);
                    Interlocked.Add(ref _bytes, -(long)a.Length * e);
                    return (T[])a;
                }
            }
            int cap = (int)Math.Min(int.MaxValue / 2, System.Numerics.BitOperations.RoundUpToPowerOf2((uint)n));
            return GC.AllocateUninitializedArray<T>(cap);
        }

        public static void Give(Array a, int elem)
        {
            var l = Mine();
            lock (l)
            {
                if (l.Free.Count >= 24)
                    return;   // (dropped: the GC takes it)
                l.Free.Add((a, elem));
            }
            Interlocked.Add(ref _bytes, (long)a.Length * elem);
        }

        public static void Trim()
        {
            Interlocked.Increment(ref _epoch);
            lock (_all)
            foreach (var l in _all)
            lock (l)
            {
                l.Free.Clear();
                l.Epoch = _epoch;
            }
            Interlocked.Exchange(ref _bytes, 0);
        }


        private static void EnsureTimer()
        {
            if (_timer != null)
                return;
            lock (_all)
            {
                // idle 4 s → the scratch goes (a timer thread; Trim only clears lists)
                if (_timer != null || _ended)
                    return;
                _timer = new Timer(_ => { if (Bytes > 0 && Environment.TickCount64 - Interlocked.Read(ref _lastUse) > 4000) Trim(); }, null, 2000, 2000);
                // [malleus-sweep] REQUESTS #51/#101: the runtime's timer queue holds the callback — and through it this engine copy — for
                // as long as the timer lives. Under the live host a program is a run inside a collectible load context: a timer left
                // running kept every finished run's context (its whole world, 1.5–2 GB for MALLEUS) loaded, ticking on a pool thread,
                // until something else let go of it at a random moment during a later run. Stop it when the program ends.
                BdvEngine.Dev.LiveHosting.AtExit(() => { lock (_all) { _ended = true; _timer?.Dispose(); _timer = null; } Trim(); });
            }
        }
    }

    // ── public API: meshoptimizer-shaped ───────────────────────────────────────────────────────────────────────────────

    /// <summary>Simplify to about <paramref name="targetIndexCount"/> indices without exceeding <paramref name="targetError"/>.
    /// Writes the result into <paramref name="destination"/> (at least <c>indices.Length</c> long) and returns its index count.</summary>
    public static int Simplify(Span<uint> destination, ReadOnlySpan<uint> indices, ReadOnlySpan<float> positions, int positionStride,
                               int targetIndexCount, float targetError, SimplifyOptions options, out float resultError)
        => Run(destination, indices, positions, positionStride, default, 0, default, default, targetIndexCount, targetError, options, out resultError, out _);

    /// <summary>As <see cref="Simplify(Span{uint}, ReadOnlySpan{uint}, ReadOnlySpan{float}, int, int, float, SimplifyOptions, out float)"/>,
    /// also keeping per-vertex attributes (normals, uvs, colours, masks …) close: <paramref name="attributeWeights"/> scales each
    /// of the first <c>attributeWeights.Length</c> floats of every <paramref name="attributeStride"/> group; distinct attribute
    /// values at one position (uv / normal seams) stay seams. <paramref name="vertexLock"/> (one byte per vertex, optional):
    /// non-zero vertices never move.</summary>
    public static int SimplifyWithAttributes(Span<uint> destination, ReadOnlySpan<uint> indices, ReadOnlySpan<float> positions, int positionStride,
                                             ReadOnlySpan<float> attributes, int attributeStride, ReadOnlySpan<float> attributeWeights, ReadOnlySpan<byte> vertexLock,
                                             int targetIndexCount, float targetError, SimplifyOptions options, out float resultError)
        => Run(destination, indices, positions, positionStride, attributes, attributeStride, attributeWeights, vertexLock, targetIndexCount, targetError, options, out resultError, out _);

    /// <summary>Simplify in place and move the surviving vertices to their least-error positions (attributes re-fitted when
    /// given): <paramref name="indices"/> receives the result (the returned count), <paramref name="positions"/> /
    /// <paramref name="attributes"/> are updated in place. Border, seam and locked vertices keep their positions.</summary>
    public static int SimplifyWithUpdate(Span<uint> indices, Span<float> positions, int positionStride, Span<float> attributes, int attributeStride,
                                         ReadOnlySpan<float> attributeWeights, ReadOnlySpan<byte> vertexLock, int targetIndexCount, float targetError,
                                         SimplifyOptions options, out float resultError)
    {
        var dst = new uint[indices.Length];
        int count = Run(dst, indices, positions, positionStride, attributes, attributeStride, attributeWeights, vertexLock, targetIndexCount, targetError,
                        options, out resultError, out var job, keep: true);
        dst.AsSpan(0, count).CopyTo(indices);
        using (job)
            job!.WriteUpdate(dst.AsSpan(0, count), positions, positionStride, attributes, attributeStride, attributeWeights);
        return count;
    }

    /// <summary>Array convenience of <see cref="Simplify(Span{uint}, ReadOnlySpan{uint}, ReadOnlySpan{float}, int, int, float, SimplifyOptions, out float)"/>.</summary>
    public static uint[] Simplify(uint[] indices, float[] positions, int positionStride, int targetIndexCount, float targetError, SimplifyOptions options, out float resultError)
    {
        var dst = new uint[indices.Length];
        int n = Simplify(dst, indices, positions, positionStride, targetIndexCount, targetError, options, out resultError);
        return n == dst.Length ? dst : dst[..n];
    }

    /// <summary>Array convenience of <see cref="SimplifyWithAttributes(Span{uint}, ReadOnlySpan{uint}, ReadOnlySpan{float}, int, ReadOnlySpan{float}, int, ReadOnlySpan{float}, ReadOnlySpan{byte}, int, float, SimplifyOptions, out float)"/>.</summary>
    public static uint[] SimplifyWithAttributes(uint[] indices, float[] positions, int positionStride, float[] attributes, int attributeStride, float[] attributeWeights,
                                                byte[]? vertexLock, int targetIndexCount, float targetError, SimplifyOptions options, out float resultError)
    {
        var dst = new uint[indices.Length];
        int n = SimplifyWithAttributes(dst, indices, positions, positionStride, attributes, attributeStride, attributeWeights, vertexLock, targetIndexCount, targetError, options, out resultError);
        return n == dst.Length ? dst : dst[..n];
    }

    /// <summary>The extent the relative errors are measured against (the largest side of the bounding box of all vertices).</summary>
    public static float GetScale(ReadOnlySpan<float> positions, int positionStride)
    {
        if (positions.Length < 3)
            return 0;
        Vector3 mn = new(float.MaxValue), mx = new(float.MinValue);
        for (int o = 0; o + 2 < positions.Length; o += positionStride)
        {
            var p = new Vector3(positions[o], positions[o + 1], positions[o + 2]);
            mn = Vector3.Min(mn, p);
            mx = Vector3.Max(mx, p);
        }
        var d = mx - mn;
        return MathF.Max(d.X, MathF.Max(d.Y, d.Z));
    }

    // ── Geometry helpers ───────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>A LOD index list of <paramref name="g"/> with about <paramref name="targetTriangles"/> triangles that reuses
    /// <paramref name="g"/>'s vertices (a LOD costs only its indices). Weights &gt; 0 also keep normals / uvs / vertex colours.</summary>
    public static int[] SimplifyIndices(this Geometry g, int targetTriangles, float targetError, SimplifyOptions options, out float resultError,
                                        float normalWeight = 0, float uvWeight = 0, float colorWeight = 0)
    {
        var pos = MemoryMarshal.Cast<Vector3, float>(CollectionsMarshal.AsSpan(g.Positions));
        var idx = MemoryMarshal.Cast<int, uint>(CollectionsMarshal.AsSpan(g.Indices));
        int target = Math.Clamp(targetTriangles, 0, g.TriangleCount) * 3;
        var dst = new uint[idx.Length];
        int count;
        if (normalWeight > 0 || uvWeight > 0 || (colorWeight > 0 && g.HasColors))
        {
            int nv = g.VertexCount;
            bool col = colorWeight > 0 && g.HasColors;
            int ac = 5 + (col ? 4 : 0);
            var attr = new float[nv * ac];
            for (int v = 0; v < nv; v++)
            {
                int o = v * ac;
                var nn = v < g.Normals.Count ? g.Normals[v] : default;
                var uv = v < g.Uvs.Count ? g.Uvs[v] : default;
                attr[o] = nn.X;
                attr[o + 1] = nn.Y;
                attr[o + 2] = nn.Z;
                attr[o + 3] = uv.X;
                attr[o + 4] = uv.Y;
                if (col)
                {
                    var c = g.Colors![v];
                    attr[o + 5] = c.X;
                    attr[o + 6] = c.Y;
                    attr[o + 7] = c.Z;
                    attr[o + 8] = c.W;
                }
            }
            var w = col ? new[] { normalWeight, normalWeight, normalWeight, uvWeight, uvWeight, colorWeight, colorWeight, colorWeight, colorWeight }
                        : new[] { normalWeight, normalWeight, normalWeight, uvWeight, uvWeight };
            count = SimplifyWithAttributes(dst, idx, pos, 3, attr, ac, w, default, target, targetError, options, out resultError);
        }
        else
            count = Simplify(dst, idx, pos, 3, target, targetError, options, out resultError);
        var r = new int[count];
        MemoryMarshal.Cast<uint, int>(dst.AsSpan(0, count)).CopyTo(r);
        return r;
    }

    /// <summary>A new geometry holding only the vertices <paramref name="indices"/> reference (in first-use order).</summary>
    public static Geometry Compacted(this Geometry g, ReadOnlySpan<int> indices)
    {
        var map = new int[g.VertexCount];
        Array.Fill(map, -1);
        int used = 0;
        foreach (int i in indices)
        if (map[i] < 0)
            map[i] = used++;
        var o = new Geometry(used, indices.Length);
        var order = new int[used];
        for (int v = 0; v < map.Length; v++)
        if (map[v] >= 0)
            order[map[v]] = v;
        bool col = g.HasColors;
        foreach (int v in order)
        {
            var nn = v < g.Normals.Count ? g.Normals[v] : default;
            var uv = v < g.Uvs.Count ? g.Uvs[v] : default;
            if (col)
                o.AddVertex(g.Positions[v], nn, uv, g.Colors![v]);
            else
                o.AddVertex(g.Positions[v], nn, uv);
        }
        foreach (int i in indices)
            o.Indices.Add(map[i]);
        return o;
    }

    /// <summary>A simplified copy of <paramref name="g"/> (about <paramref name="targetTriangles"/> triangles, unused vertices dropped).</summary>
    public static Geometry Simplified(this Geometry g, int targetTriangles, float targetError = 0.02f, SimplifyOptions options = SimplifyOptions.None,
                                      float normalWeight = 0, float uvWeight = 0, float colorWeight = 0)
        => g.Compacted(g.SimplifyIndices(targetTriangles, targetError, options, out _, normalWeight, uvWeight, colorWeight));

    /// <summary>A simplified copy and the reached (relative) error.</summary>
    public static Geometry Simplified(this Geometry g, int targetTriangles, float targetError, SimplifyOptions options, out float resultError,
                                      float normalWeight = 0, float uvWeight = 0, float colorWeight = 0)
        => g.Compacted(g.SimplifyIndices(targetTriangles, targetError, options, out resultError, normalWeight, uvWeight, colorWeight));

    // ── sloppy (grid clustering) ───────────────────────────────────────────────────────────────────────────────────────

    /// <summary>meshoptimizer's <c>simplifySloppy</c>: vertex clustering on a grid sized (by search) to reach the target; ignores
    /// topology (holes close, parts merge), much faster than edge collapse for far LODs / impostor proxies. Locked vertices keep
    /// their own cells. Returns the new indices into the same vertices.</summary>
    public static uint[] SimplifySloppy(ReadOnlySpan<uint> indices, ReadOnlySpan<float> positions, int positionStride, ReadOnlySpan<byte> vertexLock,
                                        int targetIndexCount, float targetError, out float resultError)
    {
        Check(indices, positions, positionStride, targetIndexCount, targetError);
        int n = positions.Length / positionStride, ic = indices.Length;
        var P = new Vector3[n];
        float extent = Rescale(indices, positions, positionStride, P, out _);
        var ids = new int[n];
        int minGrid = (int)(1f / MathF.Max(targetError, 1e-3f)), maxGrid = 1025;
        int minTris = 0, maxTris = ic / 3, targetTris = targetIndexCount / 3;
        if (minGrid > 1 || !vertexLock.IsEmpty)
        {
            VertexIds(P, vertexLock, ids, minGrid);
            minTris = CountTris(ids, indices);
        }
        int next = (int)(MathF.Sqrt(targetTris) + 0.5f);
        for (int pass = 0; pass < 10 + 5; pass++)
        {
            if (minTris >= targetTris || maxGrid - minGrid <= 1)
                break;
            int grid = next <= minGrid ? minGrid + 1 : next >= maxGrid ? maxGrid - 1 : next;
            VertexIds(P, vertexLock, ids, grid);
            int tris = CountTris(ids, indices);
            float tip = Interpolate(targetTris, minGrid, minTris, grid, tris, maxGrid, maxTris);
            if (tris <= targetTris)
            {
                minGrid = grid;
                minTris = tris;
            }
            else
            {
                maxGrid = grid;
                maxTris = tris;
            }
            next = pass < 5 ? (int)(tip + 0.5f) : (minGrid + maxGrid) / 2;
        }
        if (minTris == 0)
        {
            resultError = 1;
            return Array.Empty<uint>();
        }
        VertexIds(P, vertexLock, ids, minGrid);
        // cells: dense numbering of the distinct ids
        var cellOf = new int[n];
        var table = new Dictionary<int, int>(n / 4 + 16);
        for (int i = 0; i < n; i++)
        {
            if (!table.TryGetValue(ids[i], out int c))
            {
                c = table.Count;
                table.Add(ids[i], c);
            }
            cellOf[i] = c;
        }
        int cells = table.Count;
        var cq = new Quadric[cells];
        for (int t = 0; t + 2 < ic; t += 3)
        {
            int i0 = (int)indices[t], i1 = (int)indices[t + 1], i2 = (int)indices[t + 2];
            int c0 = cellOf[i0], c1 = cellOf[i1], c2 = cellOf[i2];
            bool single = c0 == c1 && c0 == c2;
            var q = FromTriangle(P[i0], P[i1], P[i2], single ? 3 : 1);
            cq[c0].Add(q);
            if (!single)
            {
                cq[c1].Add(q);
                cq[c2].Add(q);
            }
        }
        var cellRemap = new int[cells];
        var cellErr = new double[cells];
        Array.Fill(cellRemap, -1);
        for (int t = 0; t < ic; t++)
        {
            int i = (int)indices[t], c = cellOf[i];
            double e = cq[c].Error(P[i]);
            if (cellRemap[c] < 0 || cellErr[c] > e)
            {
                cellRemap[c] = i;
                cellErr[c] = e;
            }
        }
        double err = 0;
        for (int c = 0; c < cells; c++)
        if (cellRemap[c] >= 0 && cellErr[c] > err)
            err = cellErr[c];
        var outIdx = new List<uint>(minTris * 3);
        var seen = new HashSet<(int, int, int)>(minTris);
        for (int t = 0; t + 2 < ic; t += 3)
        {
            int a = cellRemap[cellOf[indices[t]]], b = cellRemap[cellOf[indices[t + 1]]], c = cellRemap[cellOf[indices[t + 2]]];
            if (a == b || a == c || b == c)
                continue;
            // rotate the smallest index first (winding kept) so duplicates between cells are found
            if (b < a && b < c)
                (a, b, c) = (b, c, a);
            else if (c < a && c < b)
                (a, b, c) = (c, a, b);
            if (!seen.Add((a, b, c)))
                continue;
            outIdx.Add((uint)a);
            outIdx.Add((uint)b);
            outIdx.Add((uint)c);
        }
        resultError = (float)Math.Sqrt(err);
        return outIdx.ToArray();
    }

    /// <summary>Array overload of <see cref="SimplifySloppy(ReadOnlySpan{uint}, ReadOnlySpan{float}, int, ReadOnlySpan{byte}, int, float, out float)"/>.</summary>
    public static uint[] SimplifySloppy(uint[] indices, float[] positions, int positionStride, byte[]? vertexLock, int targetIndexCount, float targetError, out float resultError)
        => SimplifySloppy(indices.AsSpan(), positions.AsSpan(), positionStride, vertexLock, targetIndexCount, targetError, out resultError);

    private static void VertexIds(Vector3[] P, ReadOnlySpan<byte> vlock, int[] ids, int grid)
    {
        float s = grid - 1;
        for (int i = 0; i < P.Length; i++)
        {
            if (!vlock.IsEmpty && vlock[i] != 0)
            {
                ids[i] = (1 << 30) | i;
                continue;
            }   // a locked vertex is its own cell
            var p = P[i];
            int x = (int)(p.X * s + 0.5f), y = (int)(p.Y * s + 0.5f), z = (int)(p.Z * s + 0.5f);
            ids[i] = (x << 20) | (y << 10) | z;
        }
    }

    private static int CountTris(int[] ids, ReadOnlySpan<uint> idx)
    {
        int n = 0;
        for (int t = 0; t + 2 < idx.Length; t += 3)
        {
            int a = ids[idx[t]], b = ids[idx[t + 1]], c = ids[idx[t + 2]];
            n += (a != b && a != c && b != c) ? 1 : 0;
        }
        return n;
    }

    private static float Interpolate(float y, float x0, float y0, float x1, float y1, float x2, float y2)
    {
        // three-point interpolation from "revenge of interpolation search" (as meshoptimizer)
        float num = (y1 - y) * (x1 - x2) * (x1 - x0) * (y2 - y0);
        float den = (y2 - y) * (x1 - x2) * (y0 - y1) + (y0 - y) * (x1 - x0) * (y1 - y2);
        return den == 0 ? x1 : x1 + num / den;
    }

    // ── core ───────────────────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>Regularize: weight of the squared edge length in the collapse order (unit-cube units).</summary>
    private const double RegLambda = 0.05;
    /// <summary>Weights of the edge planes that hold open borders / attribute seams in place (relative to the face planes).</summary>
    private const double EdgeWeightBorder = 3, EdgeWeightSeam = 1;
    /// <summary>A collapse is refused when a remaining triangle's normal would turn by more than 60° (cos 60° = 0.5): no folds,
    /// no flipped uv triangles at attribute seams.</summary>
    private const float FlipCos = 0.5f;
    /// <summary>Regularize: collapses may not create triangles below this shape quality (≈ a 12° sliver) unless they were worse.</summary>
    private const float RegMinQuality = 0.25f;

    private const byte KManifold = 0, KBorder = 1, KSeam = 2, KComplex = 3, KLocked = 4;
    /// <summary>[from * 5 + to]: may a vertex of kind <c>from</c> collapse onto one of kind <c>to</c>.</summary>
    private static ReadOnlySpan<byte> CanCollapse => new byte[]
    {
        1, 1, 1, 1, 1,   // manifold → anything
        0, 1, 0, 0, 1,   // border → border (along its loop) / locked
        0, 0, 1, 0, 1,   // seam → seam (along its loop) / locked
        0, 0, 0, 0, 0,   // complex: kept
        0, 0, 0, 0, 0,   // locked: kept
    };
    /// <summary>[k0 * 5 + k1]: the edge between such vertices is present twice (i0→i1, i1→i0), ignoring attribute seams.</summary>
    private static ReadOnlySpan<byte> HasOpposite => new byte[]
    {
        1, 1, 1, 0, 1,
        1, 0, 1, 0, 0,
        1, 1, 1, 0, 1,
        0, 0, 0, 0, 0,
        1, 0, 1, 0, 0,
    };

    private static void Check(ReadOnlySpan<uint> indices, ReadOnlySpan<float> positions, int stride, int target, float error)
    {
        if (indices.Length % 3 != 0)
            throw new ArgumentException("index count must be a multiple of 3");
        if (stride < 3 || positions.Length % stride != 0)
            throw new ArgumentException("bad position stride");
        if (target < 0 || target > indices.Length)
            throw new ArgumentOutOfRangeException(nameof(target));
        if (!(error >= 0))
            throw new ArgumentOutOfRangeException(nameof(error));
        uint n = (uint)(positions.Length / stride);
        foreach (uint i in indices)
        if (i >= n)
            throw new ArgumentException("index out of range");
    }

    /// <summary>Positions of the referenced vertices mapped into the unit cube (all vertices are converted); returns the extent.</summary>
    private static float Rescale(ReadOnlySpan<uint> indices, ReadOnlySpan<float> pos, int stride, Vector3[] P, out Vector3 origin)
    {
        Vector3 mn = new(float.MaxValue), mx = new(float.MinValue);
        foreach (uint i in indices)
        {
            int o = (int)i * stride;
            var p = new Vector3(pos[o], pos[o + 1], pos[o + 2]);
            mn = Vector3.Min(mn, p);
            mx = Vector3.Max(mx, p);
        }
        if (indices.IsEmpty)
            mn = mx = default;
        var d = mx - mn;
        float extent = MathF.Max(d.X, MathF.Max(d.Y, d.Z));
        float inv = extent > 0 ? 1f / extent : 0;
        for (int v = 0, o = 0, n = pos.Length / stride; v < n; v++, o += stride)
            P[v] = (new Vector3(pos[o], pos[o + 1], pos[o + 2]) - mn) * inv;
        origin = mn;
        return extent;
    }

    private static int Run(Span<uint> dst, ReadOnlySpan<uint> indices, ReadOnlySpan<float> positions, int stride, ReadOnlySpan<float> attrs, int attrStride,
                           ReadOnlySpan<float> weights, ReadOnlySpan<byte> vlock, int target, float targetError, SimplifyOptions opt,
                           out float resultError, out Job? job, bool keep = false)
    {
        Check(indices, positions, stride, target, targetError);
        if (dst.Length < indices.Length)
            throw new ArgumentException("destination too small");
        int n = positions.Length / stride;
        int ac = weights.Length;
        if (ac > 0 && (attrStride < ac || attrs.Length < (long)attrStride * n))
            throw new ArgumentException("bad attribute stream");
        if (!vlock.IsEmpty && vlock.Length < n)
            throw new ArgumentException("vertex lock must have one byte per vertex");
        target = target / 3 * 3;
        job = new Job(indices, positions, stride, attrs, attrStride, weights, vlock, opt);
        double limit = (opt & SimplifyOptions.ErrorAbsolute) != 0 ? (job.Extent > 0 ? targetError / job.Extent : 0) : targetError;
        if ((opt & SimplifyOptions.Prune) != 0 && job.Count > target)
            job.Prune(limit);
        job.Regularize = (opt & SimplifyOptions.Regularize) != 0;
        job.Run(target, limit * limit, job.Regularize);
        job.R.AsSpan(0, job.Count).CopyTo(dst);
        double e = Math.Sqrt(job.ResultErrorSq);
        resultError = (float)((opt & SimplifyOptions.ErrorAbsolute) != 0 ? e * job.Extent : e);
        int count = job.Count;
        if (!keep)
        {
            job.Dispose();
            job = null;
        }
        return count;
    }

    private static Quadric FromPlane(double a, double b, double c, double d, double w) => new()
    {
        A00 = a * a * w,
        A11 = b * b * w,
        A22 = c * c * w,
        A10 = a * b * w,
        A20 = a * c * w,
        A21 = b * c * w,
        B0 = a * d * w,
        B1 = b * d * w,
        B2 = c * d * w,
        C = d * d * w,
        W = w,
    };

    /// <summary>The plane of a triangle weighted by the square root of its area (error scales linearly; better silhouettes).</summary>
    private static Quadric FromTriangle(Vector3 p0, Vector3 p1, Vector3 p2, double weight)
    {
        double ux = p1.X - p0.X, uy = p1.Y - p0.Y, uz = p1.Z - p0.Z, vx = p2.X - p0.X, vy = p2.Y - p0.Y, vz = p2.Z - p0.Z;
        double nx = uy * vz - uz * vy, ny = uz * vx - ux * vz, nz = ux * vy - uy * vx;
        double area = Math.Sqrt(nx * nx + ny * ny + nz * nz);
        if (area > 0)
        {
            nx /= area;
            ny /= area;
            nz /= area;
        }
        double dist = nx * p0.X + ny * p0.Y + nz * p0.Z;
        return FromPlane(nx, ny, nz, -dist, Math.Sqrt(area) * weight);
    }

    /// <summary>The plane through edge p0-p1 perpendicular to the triangle (keeps borders / seams in place), weighted by edge length.</summary>
    private static Quadric FromTriangleEdge(Vector3 p0, Vector3 p1, Vector3 p2, double weight)
    {
        double ex = p1.X - p0.X, ey = p1.Y - p0.Y, ez = p1.Z - p0.Z;
        double len = Math.Sqrt(ex * ex + ey * ey + ez * ez);
        if (len > 0)
        {
            ex /= len;
            ey /= len;
            ez /= len;
        }
        double fx = p2.X - p0.X, fy = p2.Y - p0.Y, fz = p2.Z - p0.Z;
        double proj = fx * ex + fy * ey + fz * ez;
        double px = fx - ex * proj, py = fy - ey * proj, pz = fz - ez * proj;
        double pl = Math.Sqrt(px * px + py * py + pz * pz);
        if (pl > 0)
        {
            px /= pl;
            py /= pl;
            pz /= pl;
        }
        double dist = px * p0.X + py * p0.Y + pz * p0.Z;
        return FromPlane(px, py, pz, -dist, len * weight);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Quadric
    {
        public double A00, A11, A22, A10, A20, A21, B0, B1, B2, C, W;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Add(in Quadric q)
        {
            A00 += q.A00;
            A11 += q.A11;
            A22 += q.A22;
            A10 += q.A10;
            A20 += q.A20;
            A21 += q.A21;
            B0 += q.B0;
            B1 += q.B1;
            B2 += q.B2;
            C += q.C;
            W += q.W;
        }

        /// <summary>pᵀAp + 2bᵀp + c (not normalized).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly double Raw(Vector3 v)
        {
            double x = v.X, y = v.Y, z = v.Z;
            double rx = 2 * (B0 + A10 * y) + A00 * x, ry = 2 * (B1 + A21 * z) + A11 * y, rz = 2 * (B2 + A20 * x) + A22 * z;
            return C + rx * x + ry * y + rz * z;
        }

        /// <summary>Weighted mean squared distance to the accumulated planes.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly double Error(Vector3 v) => W == 0 ? 0 : Math.Abs(Raw(v)) / W;
    }

    /// <summary>The state of one simplification (all arrays per vertex / per index; the index buffer shrinks in place).</summary>
    private sealed class Job : IDisposable
    {
        // per-call scratch. [malleus-people] Small arrays come from private, bounded pools; big ones are allocated per call
        // (uninitialised unless cleared) and dropped. Before: everything came from ArrayPool<T>.Shared, which parks returned
        // arrays per core and per thread for good — a burst of parallel builds (MALLEUS people: ~80 body and head meshes, two
        // LODs each, on the thread pool) left ~1 GB of simplifier scratch alive in the process for the rest of the run.
        private const int PoolMax = 1 << 15;   // elements
        private static class Pool<T>
        {
            public static readonly System.Buffers.ArrayPool<T> P = System.Buffers.ArrayPool<T>.Create(PoolMax, 2);
        }
        private readonly List<Array> _rented = new();
        private readonly List<(Array A, int Elem)> _big = new();   // [malleus-perf2] big scratch borrowed from this thread's BigScratch
        private T[] Rent<T>(int n, bool clear = false)
        {
            n = Math.Max(n, 1);
            if (n > PoolMax)
            {
                // [malleus-perf2] big scratch is reused by the thread that ran the last job (BigScratch): a loading burst of LOD
                // builds allocated ~4.6 GB of these and dropped them (MALLEUS: the largest garbage producer while loading, the GC
                // heap ballooning to 6 GB); BigScratch.Trim gives them all back once the burst is over
                var b = BigScratch.Take<T>(n);
                if (clear)
                    Array.Clear(b, 0, n);
                _big.Add((b, System.Runtime.CompilerServices.Unsafe.SizeOf<T>()));
                return b;
            }
            var a = Pool<T>.P.Rent(n);
            if (clear)
                Array.Clear(a, 0, n);
            _rented.Add(a);
            return a;
        }
        public void Dispose()
        {
            foreach (var (b, e) in _big)
                BigScratch.Give(b, e);
            _big.Clear();
            foreach (var a in _rented)
                switch (a)
                {
                    case int[] i:
                        Pool<int>.P.Return(i);
                        break;
                    case uint[] u:
                        Pool<uint>.P.Return(u);
                        break;
                    case byte[] b:
                        Pool<byte>.P.Return(b);
                        break;
                    case float[] f:
                        Pool<float>.P.Return(f);
                        break;
                    case double[] d:
                        Pool<double>.P.Return(d);
                        break;
                    case Vector3[] v:
                        Pool<Vector3>.P.Return(v);
                        break;
                    case Quadric[] q:
                        Pool<Quadric>.P.Return(q);
                        break;
                    case Cand[] c:
                        Pool<Cand>.P.Return(c);
                        break;
                }
            _rented.Clear();
        }

        private readonly int _n, _ac;
        private readonly Vector3[] _p;
        private readonly float[]? _a;          // scaled attributes, _n * _ac
        public readonly float Extent;
        private readonly Vector3 _origin;
        private readonly int[] _remap, _wedge, _loop, _loopback;
        private readonly byte[] _kind;
        private readonly Quadric[] _vq;
        private readonly Quadric[]? _aq;
        private readonly double[]? _ag;        // attribute gradients (gx, gy, gz, gw) per wedge per attribute
        public uint[] R;
        public int Count;
        public double ResultErrorSq;
        public bool Regularize;
        private int[] _adjOff = Array.Empty<int>(), _adjNext = Array.Empty<int>(), _adjPrev = Array.Empty<int>(), _adjTri = Array.Empty<int>(), _cursor = Array.Empty<int>();

        public Job(ReadOnlySpan<uint> indices, ReadOnlySpan<float> pos, int stride, ReadOnlySpan<float> attrs, int attrStride, ReadOnlySpan<float> weights,
                   ReadOnlySpan<byte> vlock, SimplifyOptions opt)
        {
            _n = pos.Length / stride;
            _ac = weights.Length;
            R = Rent<uint>(indices.Length);
            indices.CopyTo(R);
            Count = indices.Length;
            _p = Rent<Vector3>(_n);
            Extent = Rescale(indices, pos, stride, _p, out _origin);
            _remap = Rent<int>(_n);
            _wedge = Rent<int>(_n);
            PositionRemap(pos, stride);
            _kind = Rent<byte>(_n);
            _loop = Rent<int>(_n);
            _loopback = Rent<int>(_n);
            _adjOff = Rent<int>(_n + 1);
            _cursor = Rent<int>(_n);
            _adjNext = Rent<int>(Count);
            _adjPrev = Rent<int>(Count);
            _adjTri = Rent<int>(Count);
            BuildAdjacency(R, Count, null);
            Classify(vlock, (opt & SimplifyOptions.LockBorder) != 0);
            _vq = Rent<Quadric>(_n);
            FaceQuadrics();
            EdgeQuadrics();
            if (_ac > 0)
            {
                _a = Rent<float>(_n * _ac);
                for (int v = 0; v < _n; v++)
                for (int k = 0; k < _ac; k++)
                    _a[v * _ac + k] = attrs[v * attrStride + k] * weights[k];
                _aq = Rent<Quadric>(_n, true);
                _ag = Rent<double>(_n * _ac * 4, true);
                AttributeQuadrics();
            }
        }

        // ── setup ──

        private static uint Bits(float f) => f == 0 ? 0u : BitConverter.SingleToUInt32Bits(f);   // -0 == +0

        /// <summary>remap[v] = the first vertex with v's exact position; wedge = a cyclic list of the vertices sharing it.</summary>
        private void PositionRemap(ReadOnlySpan<float> pos, int stride)
        {
            int cap = 1;
            while (cap < _n * 2)
                cap <<= 1;
            cap = Math.Max(cap, 2);
            var table = Rent<int>(cap);
            Array.Fill(table, -1, 0, cap);
            int mask = cap - 1;
            for (int v = 0; v < _n; v++)
            {
                int o = v * stride;
                float x = pos[o], y = pos[o + 1], z = pos[o + 2];
                uint h = (Bits(x) * 73856093u) ^ (Bits(y) * 19349663u) ^ (Bits(z) * 83492791u);
                h ^= h >> 16;
                h *= 0x7feb352du;
                h ^= h >> 15;
                int slot = (int)(h & mask), r = -1;
                for (int probe = 1; ; probe++)
                {
                    int t = table[slot];
                    if (t < 0)
                    {
                        table[slot] = v;
                        break;
                    }
                    int q = t * stride;
                    if (pos[q] == x && pos[q + 1] == y && pos[q + 2] == z)
                    {
                        r = t;
                        break;
                    }
                    slot = (slot + probe) & mask;
                }
                _remap[v] = r < 0 ? v : r;
                _wedge[v] = v;
            }
            for (int v = 0; v < _n; v++)
            {
                int r = _remap[v];
                if (r != v)
                {
                    _wedge[v] = _wedge[r];
                    _wedge[r] = v;
                }
            }
        }

        /// <summary>Per-vertex half-edge lists (next / prev corner of every triangle at the vertex), optionally on position ids.</summary>
        private void BuildAdjacency(uint[] idx, int count, int[]? rm)
        {
            var off = _adjOff;
            var cur = _cursor;
            Array.Clear(cur, 0, _n);
            for (int i = 0; i < count; i++)
            {
                int v = (int)idx[i];
                cur[rm == null ? v : rm[v]]++;
            }
            int s = 0;
            for (int v = 0; v < _n; v++)
            {
                off[v] = s;
                s += cur[v];
                cur[v] = off[v];
            }
            off[_n] = s;
            var nx = _adjNext;
            var pv = _adjPrev;
            var tr = _adjTri;
            for (int t = 0; t < count; t += 3)
            {
                int a = (int)idx[t], b = (int)idx[t + 1], c = (int)idx[t + 2];
                if (rm != null)
                {
                    a = rm[a];
                    b = rm[b];
                    c = rm[c];
                }
                int j = cur[a]++;
                nx[j] = b;
                pv[j] = c;
                tr[j] = t / 3;
                j = cur[b]++;
                nx[j] = c;
                pv[j] = a;
                tr[j] = t / 3;
                j = cur[c]++;
                nx[j] = a;
                pv[j] = b;
                tr[j] = t / 3;
            }
        }

        private bool HasEdge(int a, int b)
        {
            for (int j = _adjOff[a], e = _adjOff[a + 1]; j < e; j++)
            if (_adjNext[j] == b)
                return true;
            return false;
        }

        private void Classify(ReadOnlySpan<byte> vlock, bool lockBorder)
        {
            // open half-edges from each vertex's own corner list: v→t is open when no corner at v has prev == t (no t→v),
            // p→v is open when no corner at v has next == p; one open edge → its other end, several → the vertex itself
            var openinc = _loopback;
            var openout = _loop;
            var off = _adjOff;
            var nx = _adjNext;
            var pv = _adjPrev;
            For(_n, 2048, v =>
            {
                int oi = -1, oo = -1, a = off[v], e = off[v + 1];
                for (int j = a; j < e; j++)
                {
                    int t = nx[j], p = pv[j];
                    if (t == v || p == v)
                    {
                        oi = oo = v;
                        break;
                    }   // degenerate triangle: never treat as manifold
                    bool back = false;
                    for (int k = a; k < e; k++)
                    if (pv[k] == t)
                    {
                        back = true;
                        break;
                    }
                    if (!back)
                        oo = oo == -1 ? t : v;
                    back = false;
                    for (int k = a; k < e; k++)
                    if (nx[k] == p)
                    {
                        back = true;
                        break;
                    }
                    if (!back)
                        oi = oi == -1 ? p : v;
                }
                openinc[v] = oi;
                openout[v] = oo;
            });
            for (int i = 0; i < _n; i++)
            {
                if (_remap[i] != i)
                    continue;
                byte k;
                if (_wedge[i] == i)
                {
                    int oi = openinc[i], oo = openout[i];
                    k = oi == -1 && oo == -1 ? KManifold : oi != i && oo != i && oi != -1 && oo != -1 ? KBorder : KLocked;
                }
                else if (_wedge[_wedge[i]] == i)
                {
                    int w = _wedge[i];
                    int oiv = openinc[i], oov = openout[i], oiw = openinc[w], oow = openout[w];
                    k = KLocked;
                    if (oiv != -1 && oiv != i && oov != -1 && oov != i && oiw != -1 && oiw != w && oow != -1 && oow != w
                        && _remap[oiv] == _remap[oow] && _remap[oov] == _remap[oiw] && _remap[oiv] != _remap[oov])
                        k = KSeam;
                }
                else
                    k = KLocked;   // three or more attribute variants meet here: kept exact
                _kind[i] = k;
            }
            if (!vlock.IsEmpty)
            for (int i = 0; i < _n; i++)
            if (vlock[i] != 0)
                _kind[_remap[i]] = KLocked;
            if (lockBorder)
            for (int i = 0; i < _n; i++)
            if (_remap[i] == i && _kind[i] == KBorder)
                _kind[i] = KLocked;
            for (int i = 0; i < _n; i++)
            if (_remap[i] != i)
                _kind[i] = _kind[_remap[i]];
        }

        /// <summary>Plane quadric of every triangle added to its three positions, summed per position (in parallel) over its
        /// wedges' corners in a fixed order (deterministic).</summary>
        private void FaceQuadrics()
        {
            int tris = Count / 3;
            var tq = Rent<Quadric>(tris);
            var R = this.R;
            var P = _p;
            For(tris, 2048, t => tq[t] = FromTriangle(P[R[t * 3]], P[R[t * 3 + 1]], P[R[t * 3 + 2]], 1));
            var vq = _vq;
            var off = _adjOff;
            var tri = _adjTri;
            var wedge = _wedge;
            var remap = _remap;
            For(_n, 2048, r =>
            {
                if (remap[r] != r)
                    return;
                Quadric q = default;
                int w = r;
                do
                {
                    for (int j = off[w], e = off[w + 1]; j < e; j++)
                        q.Add(tq[tri[j]]);
                    w = wedge[w];
                } while (w != r);
                vq[r] = q;
            });
        }

        /// <summary>Parallel.For in chunks of at least <paramref name="grain"/> items (sequential below that).</summary>
        private static void For(int n, int grain, Action<int> body)
        {
            if (n < grain * 2)
            {
                for (int i = 0; i < n; i++)
                    body(i);
                return;
            }
            int chunks = Math.Min(Environment.ProcessorCount * 2, n / grain);
            Parallel.For(0, chunks, c => { int a = (int)((long)n * c / chunks), b = (int)((long)n * (c + 1) / chunks); for (int i = a; i < b; i++) body(i); });
        }

        private void EdgeQuadrics()
        {
            for (int t = 0; t < Count; t += 3)
                for (int e = 0; e < 3; e++)
                {
                    int i0 = (int)R[t + e], i1 = (int)R[t + (e + 1) % 3];
                    byte k0 = _kind[i0], k1 = _kind[i1];
                    bool b0 = k0 == KBorder || k0 == KSeam, b1 = k1 == KBorder || k1 == KSeam;
                    if (!b0 && !b1)
                        continue;
                    if (b0 && _loop[i0] != i1)
                        continue;
                    if (b1 && _loopback[i1] != i0)
                        continue;
                    if (HasOpposite[k0 * 5 + k1] != 0 && _remap[i1] > _remap[i0])
                        continue;   // seam edges come twice
                    int i2 = (int)R[t + (e + 2) % 3];
                    double w = k0 == KBorder || k1 == KBorder ? EdgeWeightBorder : EdgeWeightSeam;   // borders hold hard; seams only steer
                    var q = FromTriangleEdge(_p[i0], _p[i1], _p[i2], w);
                    _vq[_remap[i0]].Add(q);
                    _vq[_remap[i1]].Add(q);
                }
        }

        /// <summary>Per-wedge attribute quadrics: (interpolated attribute − value)² over each triangle, area-weighted (Hoppe 1999).</summary>
        private void AttributeQuadrics()
        {
            int ac = _ac;
            var A = _a!;
            var G = _ag!;
            Span<double> g = stackalloc double[ac * 4];
            for (int t = 0; t < Count; t += 3)
            {
                int i0 = (int)R[t], i1 = (int)R[t + 1], i2 = (int)R[t + 2];
                Vector3 p0 = _p[i0], p1 = _p[i1], p2 = _p[i2];
                double ux = p1.X - p0.X, uy = p1.Y - p0.Y, uz = p1.Z - p0.Z, vx = p2.X - p0.X, vy = p2.Y - p0.Y, vz = p2.Z - p0.Z;
                double nx = uy * vz - uz * vy, ny = uz * vx - ux * vz, nz = ux * vy - uy * vx;
                double w = Math.Sqrt(nx * nx + ny * ny + nz * nz) * 0.5;
                double d00 = ux * ux + uy * uy + uz * uz, d01 = ux * vx + uy * vy + uz * vz, d11 = vx * vx + vy * vy + vz * vz;
                double den = d00 * d11 - d01 * d01, dr = den == 0 ? 0 : 1 / den;
                double gx1 = (d11 * ux - d01 * vx) * dr, gx2 = (d00 * vx - d01 * ux) * dr;
                double gy1 = (d11 * uy - d01 * vy) * dr, gy2 = (d00 * vy - d01 * uy) * dr;
                double gz1 = (d11 * uz - d01 * vz) * dr, gz2 = (d00 * vz - d01 * uz) * dr;
                var q = new Quadric { W = w };
                for (int k = 0; k < ac; k++)
                {
                    double a0 = A[i0 * ac + k], a1 = A[i1 * ac + k], a2 = A[i2 * ac + k];
                    double gx = gx1 * (a1 - a0) + gx2 * (a2 - a0), gy = gy1 * (a1 - a0) + gy2 * (a2 - a0), gz = gz1 * (a1 - a0) + gz2 * (a2 - a0);
                    double gw = a0 - p0.X * gx - p0.Y * gy - p0.Z * gz;
                    q.A00 += w * gx * gx;
                    q.A11 += w * gy * gy;
                    q.A22 += w * gz * gz;
                    q.A10 += w * gy * gx;
                    q.A20 += w * gz * gx;
                    q.A21 += w * gz * gy;
                    q.B0 += w * gx * gw;
                    q.B1 += w * gy * gw;
                    q.B2 += w * gz * gw;
                    q.C += w * gw * gw;
                    g[k * 4] = w * gx;
                    g[k * 4 + 1] = w * gy;
                    g[k * 4 + 2] = w * gz;
                    g[k * 4 + 3] = w * gw;
                }
                _aq![i0].Add(q);
                _aq[i1].Add(q);
                _aq[i2].Add(q);
                int s = ac * 4;
                for (int j = 0; j < s; j++)
                {
                    G[i0 * s + j] += g[j];
                    G[i1 * s + j] += g[j];
                    G[i2 * s + j] += g[j];
                }
            }
        }

        /// <summary>Attribute error of wedge <paramref name="w"/> (its quadric + gradients) at position p with the attributes of vertex <paramref name="va"/>.</summary>
        private double AttrError(int w, Vector3 p, int va)
        {
            ref readonly Quadric q = ref _aq![w];
            double r = q.Raw(p);
            int ac = _ac, s = ac * 4;
            var G = _ag!;
            var A = _a!;
            for (int k = 0; k < ac; k++)
            {
                double a = A[va * ac + k];
                int o = w * s + k * 4;
                double g = p.X * G[o] + p.Y * G[o + 1] + p.Z * G[o + 2] + G[o + 3];
                r += a * (a * q.W - 2 * g);
            }
            return Math.Abs(r);
        }

        /// <summary>The seam partner of collapse i0 → i1: (wedge of i0 on the other side, its target there), or -1.</summary>
        private int SeamTarget(int i0, int i1, out int s0)
        {
            s0 = _wedge[i0];
            int s1 = _loop[i0] == i1 ? _loopback[s0] : _loop[s0];
            return s1 >= 0 && _remap[s1] == _remap[i1] ? s1 : -1;
        }

        // ── prune ──

        public void Prune(double limit)
        {
            var parent = new int[_n];
            for (int i = 0; i < _n; i++)
                parent[i] = i;
            int Find(int x)
            {
                while (parent[x] != x)
                {
                    parent[x] = parent[parent[x]];
                    x = parent[x];
                }
                return x;
            }
            for (int t = 0; t < Count; t += 3)
            {
                int a = Find(_remap[R[t]]), b = Find(_remap[R[t + 1]]), c = Find(_remap[R[t + 2]]);
                if (b != a)
                    parent[b] = a;
                c = Find(c);
                a = Find(a);
                if (c != a)
                    parent[c] = a;
            }
            var mn = new Vector3[_n];
            var mx = new Vector3[_n];
            Array.Fill(mn, new Vector3(float.MaxValue));
            Array.Fill(mx, new Vector3(float.MinValue));
            for (int i = 0; i < Count; i++)
            {
                int v = (int)R[i], r = Find(_remap[v]);
                mn[r] = Vector3.Min(mn[r], _p[v]);
                mx[r] = Vector3.Max(mx[r], _p[v]);
            }
            int w = 0;
            for (int t = 0; t < Count; t += 3)
            {
                int r = Find(_remap[R[t]]);
                if ((mx[r] - mn[r]).Length() * 0.5 < limit)
                    continue;   // the whole part fits inside the error
                R[w] = R[t];
                R[w + 1] = R[t + 1];
                R[w + 2] = R[t + 2];
                w += 3;
            }
            Count = w;
        }

        // ── collapse passes ──

        /// <summary>A collapse candidate: wedge i0 onto wedge i1 (positions r0 → r1), its rank error and geometric error.</summary>
        private struct Cand
        {
            public int I0, I1, R0, R1; public float Err, Geo;
        }
        private Cand[] _cand = Array.Empty<Cand>(), _sorted = Array.Empty<Cand>();
        private float[] _key = Array.Empty<float>();
        private int[] _order = Array.Empty<int>(), _tmp = Array.Empty<int>(), _crp = Array.Empty<int>();
        // the candidates in collapse order (gathered by the sort so the collapse pass streams through memory)


        public void Run(int target, double limitSq, bool regularize)
        {
            int cap = Count;
            _cand = Rent<Cand>(cap);
            _sorted = Rent<Cand>(cap);
            _key = Rent<float>(cap);
            _order = Rent<int>(cap);
            _tmp = Rent<int>(cap);

            var cr = Rent<int>(_n);
            var locked = Rent<byte>(_n);
            _crp = Rent<int>(_n);
            while (Count > target)
            {
                BuildAdjacency(R, Count, _remap);
                int ec = Pick(regularize);
                if (ec == 0)
                    break;
                Sort(ec);
                int goal = (Count - target) / 3;
                for (int i = 0; i < _n; i++)
                {
                    cr[i] = i;
                    _crp[i] = i;
                }
                Array.Clear(locked, 0, _n);
                int done = Perform(ec, goal, limitSq, regularize, cr, locked);
                if (done == 0)
                    break;
                RemapLoop(_loop, cr);
                RemapLoop(_loopback, cr);
                Count = RemapIndices(cr);
            }
        }

        /// <summary>Collapse candidates of every triangle edge, in triangle order (chunks in parallel, then packed in order).</summary>
        private int Pick(bool regularize)
        {
            int tris = Count / 3;
            if (tris < 4096)
                return PickRange(0, tris, 0, regularize);
            int chunks = Math.Min(Environment.ProcessorCount * 3, tris / 1024);
            var counts = new int[chunks];
            Parallel.For(0, chunks, c =>
            {
                int t0 = (int)((long)tris * c / chunks), t1 = (int)((long)tris * (c + 1) / chunks);
                counts[c] = PickRange(t0, t1, t0 * 3, regularize) - t0 * 3;
            });
            int ec = counts[0];
            for (int c = 1; c < chunks; c++)
            {
                int from = (int)((long)tris * c / chunks) * 3, n = counts[c];
                Array.Copy(_cand, from, _cand, ec, n);
                Array.Copy(_key, from, _key, ec, n);
                ec += n;
            }
            return ec;
        }

        /// <summary>Candidates of triangles [t0, t1) written from slot <paramref name="ec"/>, each ranked (direction + error) at once.</summary>
        private int PickRange(int t0, int t1, int ec, bool regularize)
        {
            var kc = CanCollapse;
            var ko = HasOpposite;
            var R = this.R;
            var remap = _remap;
            var kind = _kind;
            var loop = _loop;
            for (int t = t0 * 3, te = t1 * 3; t < te; t += 3)
                for (int e = 0; e < 3; e++)
                {
                    int i0 = (int)R[t + e], i1 = (int)R[t + (e == 2 ? 0 : e + 1)];
                    int r0 = remap[i0], r1 = remap[i1];
                    if (r0 == r1)
                        continue;   // zero-length edge: left alone
                    byte k0 = kind[i0], k1 = kind[i1];
                    byte f = kc[k0 * 5 + k1], b = kc[k1 * 5 + k0];
                    if ((f | b) == 0)
                        continue;
                    if (ko[k0 * 5 + k1] != 0 && r1 > r0)
                        continue;   // counted from the other side
                    if (k0 == k1 && (k0 == KBorder || k0 == KSeam) && loop[i0] != i1)
                        continue;   // two loops, not one edge
                    if ((f & b) != 0)
                    {
                        RankOne(ec++, i0, i1, true, regularize);
                        continue;
                    }
                    int e0 = f != 0 ? i0 : i1, e1 = f != 0 ? i1 : i0;
                    byte ke = kind[e0];
                    if (ke == KBorder || ke == KSeam)
                    {
                        // a border / seam vertex only slides along its own loop (never across the surface onto a locked vertex)
                        if (loop[e0] != e1 && _loopback[e0] != e1)
                            continue;
                        if (ke == KSeam && SeamTarget(e0, e1, out _) < 0)
                            continue;
                    }
                    RankOne(ec++, e0, e1, false, regularize);
                }
            return ec;
        }

        /// <summary>Candidate slot <paramref name="i"/>: the cheaper direction of i0 ↔ i1 (only i0 → i1 unless bidirectional) and its error.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void RankOne(int i, int i0, int i1, bool bidi, bool regularize)
        {
            Vector3 p0 = _p[i0], p1 = _p[i1];
            // the error of moving i0 onto i1: i0's accumulated planes (area-weighted mean squared distance) at i1
            double ei = _vq[_remap[i0]].Error(p1);
            double ej = bidi ? _vq[_remap[i1]].Error(p0) : double.MaxValue;
            if (_ac > 0)
            {
                ei += AttrError(i0, p1, i1);
                if (bidi)
                    ej += AttrError(i1, p0, i0);
                if (_kind[i0] == KSeam)
                {
                    // a seam collapse moves both wedges: the other side's attribute error counts too
                    int s1 = SeamTarget(i0, i1, out int s0);
                    if (s1 >= 0)
                    {
                        ei += AttrError(s0, p1, s1);
                        if (bidi)
                            ej += AttrError(s1, p0, s0);
                    }
                    else
                    {
                        ei = double.MaxValue;
                    }
                }
                if (bidi && _kind[i1] == KSeam)
                {
                    int s1 = SeamTarget(i1, i0, out _);
                    if (s1 < 0)
                        ej = double.MaxValue;
                }
            }
            bool fwd = ei <= ej;
            double geo = fwd ? ei : ej;
            double rank = geo;
            if (regularize)
                rank += RegLambda * Vector3.DistanceSquared(p0, p1);   // shortest edges first among similar errors
            int a = fwd ? i0 : i1, b = fwd ? i1 : i0;
            float r = (float)Math.Min(rank, float.MaxValue);
            _cand[i] = new Cand { I0 = a, I1 = b, R0 = _remap[a], R1 = _remap[b], Err = r, Geo = (float)Math.Min(geo, float.MaxValue) };
            _key[i] = r;
        }

        private readonly int[] _hist = new int[2048 * 3];

        /// <summary>Exact ascending order by rank error: an LSD radix sort over the float bits (11 + 11 + 10 bits; errors are non-negative).</summary>
        private void Sort(int ec)
        {
            var h = _hist;
            Array.Clear(h);
            var err = MemoryMarshal.Cast<float, uint>(_key.AsSpan(0, ec));
            for (int i = 0; i < ec; i++)
            {
                uint k = err[i];
                h[k & 2047]++;
                h[2048 + ((k >> 11) & 2047)]++;
                h[4096 + (k >> 22)]++;
            }
            int s0 = 0, s1 = 0, s2 = 0;
            for (int b = 0; b < 2048; b++)
            {
                int c0 = h[b], c1 = h[2048 + b], c2 = h[4096 + b];
                h[b] = s0;
                h[2048 + b] = s1;
                h[4096 + b] = s2;
                s0 += c0;
                s1 += c1;
                s2 += c2;
            }
            var o = _order;
            var tmp = _tmp;
            for (int i = 0; i < ec; i++)
                o[h[err[i] & 2047]++] = i;
            for (int j = 0; j < ec; j++)
            {
                int i = o[j];
                tmp[h[2048 + ((err[i] >> 11) & 2047)]++] = i;
            }
            var cand = _cand;
            var sorted = _sorted;
            for (int j = 0; j < ec; j++)
            {
                int i = tmp[j];
                sorted[h[4096 + (err[i] >> 22)]++] = cand[i];
            }   // gathered: the collapse pass streams
        }

        private int Perform(int ec, int triGoal, double limitSq, bool regularize, int[] cr, byte[] locked)
        {
            int edges = 0, tris = 0;
            int edgeGoal = triGoal / 2;
            float limit = (float)limitSq;
            var sorted = _sorted;
            var crp = _crp;
            for (int j = 0; j < ec; j++)
            {
                ref readonly Cand cj = ref sorted[j];
                float err = cj.Err, geo = cj.Geo;
                if (geo > limit)
                {
                    if (regularize)
                        continue;
                    break;
                }
                if (tris >= triGoal)
                    break;
                // the pass limit: collapses lock their neighbourhoods, so accept a little above the goal-th best error
                double errGoal = edgeGoal < ec ? 1.5 * sorted[edgeGoal].Err : double.MaxValue;
                if (err > errGoal && geo > ResultErrorSq && tris > triGoal / 6)
                    break;
                int r0 = cj.R0, r1 = cj.R1;
                if ((locked[r0] | locked[r1]) != 0)
                    continue;
                if (HasFlips(r0, r1, regularize))
                {
                    edgeGoal++;
                    continue;
                }
                int i0 = cj.I0, i1 = cj.I1;
                byte kind = _kind[i0];
                int s0 = -1, s1 = -1;
                if (kind == KSeam)
                {
                    s1 = SeamTarget(i0, i1, out s0);
                    if (s1 < 0)
                        continue;
                }
                _vq[r1].Add(_vq[r0]);
                if (_ac > 0)
                {
                    AddAttr(i1, i0);
                    if (kind == KSeam)
                        AddAttr(s1, s0);
                }
                cr[i0] = i1;
                if (kind == KSeam)
                    cr[s0] = s1;
                crp[r0] = r1;
                locked[r0] = 1;
                locked[r1] = 1;
                tris += kind == KBorder ? 1 : 2;
                edges++;
                if (geo > ResultErrorSq)
                    ResultErrorSq = geo;
            }
            return edges;
        }

        private void AddAttr(int to, int from)
        {
            _aq![to].Add(_aq[from]);
            int s = _ac * 4;
            var G = _ag!;
            for (int j = 0; j < s; j++)
                G[to * s + j] += G[from * s + j];
        }

        /// <summary>Would moving r0 onto r1 turn any remaining triangle around r0 over (or flat)? With <paramref name="shape"/>
        /// (Regularize) a collapse that makes a triangle a sliver (worse than it was and below <see cref="RegMinQuality"/>) is refused too.</summary>
        private bool HasFlips(int r0, int r1, bool shape)
        {
            Vector3 v0 = _p[r0], v1 = _p[r1];
            var crp = _crp;
            var nx = _adjNext;
            var pv = _adjPrev;
            var P = _p;
            for (int j = _adjOff[r0], e = _adjOff[r0 + 1]; j < e; j++)
            {
                int a = crp[nx[j]], b = crp[pv[j]];
                if (a == r1 || b == r1)
                    continue;   // this triangle disappears with the collapse
                Vector3 pa = P[a], pb = P[b], eb = pb - pa;
                Vector3 nbc = Vector3.Cross(eb, v0 - pa), nbd = Vector3.Cross(eb, v1 - pa);
                float dp = Vector3.Dot(nbc, nbd);
                if (dp <= 0 || dp * dp <= FlipCos * FlipCos * nbc.LengthSquared() * nbd.LengthSquared())
                    return true;
                if (shape)
                {
                    float qn = Quality(nbd, eb, v1 - pa, v1 - pb);
                    if (qn < RegMinQuality && qn < Quality(nbc, eb, v0 - pa, v0 - pb))
                        return true;
                }
            }
            return false;
        }

        /// <summary>Triangle shape quality 4√3·area / Σ edge² (1 = equilateral, 0 = degenerate) from its doubled-area normal and edges.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float Quality(Vector3 n2, Vector3 e0, Vector3 e1, Vector3 e2)
        {
            float s = e0.LengthSquared() + e1.LengthSquared() + e2.LengthSquared();
            return s > 0 ? 2 * 1.7320508f * n2.Length() / s : 0;
        }

        private void RemapLoop(int[] loop, int[] cr)
        {
            for (int i = 0; i < _n; i++)
            {
                int l = loop[i];
                if (l < 0)
                    continue;
                int r = cr[l];
                // the loop edge collapsed against the loop's direction: skip ahead
                loop[i] = i == r ? (loop[l] >= 0 ? cr[loop[l]] : -1) : r;
            }
        }

        /// <summary>Apply the pass's collapses to the index buffer, dropping triangles that became degenerate (in order; chunks in parallel).</summary>
        private int RemapIndices(int[] cr)
        {
            int tris = Count / 3;
            if (tris < 8192)
                return RemapRange(cr, 0, tris, 0);
            int chunks = Math.Min(Environment.ProcessorCount * 2, tris / 2048);
            var counts = new int[chunks];
            Parallel.For(0, chunks, c =>
            {
                int t0 = (int)((long)tris * c / chunks), t1 = (int)((long)tris * (c + 1) / chunks);
                counts[c] = RemapRange(cr, t0, t1, t0 * 3) - t0 * 3;
            });
            int w = counts[0];
            for (int c = 1; c < chunks; c++)
            {
                int from = (int)((long)tris * c / chunks) * 3;
                Array.Copy(R, from, R, w, counts[c]);
                w += counts[c];
            }
            return w;
        }

        private int RemapRange(int[] cr, int t0, int t1, int w)
        {
            var R = this.R;
            var remap = _remap;
            for (int t = t0 * 3, te = t1 * 3; t < te; t += 3)
            {
                int v0 = cr[R[t]], v1 = cr[R[t + 1]], v2 = cr[R[t + 2]];
                int a = remap[v0], b = remap[v1], c = remap[v2];
                if (a == b || a == c || b == c)
                    continue;
                R[w] = (uint)v0;
                R[w + 1] = (uint)v1;
                R[w + 2] = (uint)v2;
                w += 3;
            }
            return w;
        }

        // ── update (simplifyWithUpdate) ──

        /// <summary>Move every surviving manifold vertex to the minimum of its accumulated quadric (Tikhonov-regularised towards
        /// where it is, at most one adjacent edge length away, rejected if a triangle around it would turn), then re-fit the
        /// attributes of its wedges from their gradients; write positions (model units) and attributes back.</summary>
        public void WriteUpdate(ReadOnlySpan<uint> result, Span<float> pos, int stride, Span<float> attrs, int attrStride, ReadOnlySpan<float> weights)
        {
            BuildAdjacency(R, Count, _remap);
            var moved = new bool[_n];
            var seen = new bool[_n];
            foreach (uint iv in result)
            {
                int r = _remap[iv];
                if (seen[r])
                    continue;
                seen[r] = true;
                if (_kind[r] != KManifold)
                    continue;
                ref readonly Quadric q = ref _vq[r];
                if (q.W <= 0)
                    continue;
                Vector3 v = _p[r];
                double tr = (q.A00 + q.A11 + q.A22) / 3;
                double eps = Math.Max(tr * 1e-3, 1e-12);
                double a00 = q.A00 + eps, a11 = q.A11 + eps, a22 = q.A22 + eps, a10 = q.A10, a20 = q.A20, a21 = q.A21;
                double bx = -q.B0 + eps * v.X, by = -q.B1 + eps * v.Y, bz = -q.B2 + eps * v.Z;
                double det = a00 * (a11 * a22 - a21 * a21) - a10 * (a10 * a22 - a21 * a20) + a20 * (a10 * a21 - a11 * a20);
                if (Math.Abs(det) < 1e-30)
                    continue;
                double id = 1 / det;
                double x = (bx * (a11 * a22 - a21 * a21) - a10 * (by * a22 - a21 * bz) + a20 * (by * a21 - a11 * bz)) * id;
                double y = (a00 * (by * a22 - a21 * bz) - bx * (a10 * a22 - a21 * a20) + a20 * (a10 * bz - by * a20)) * id;
                double z = (a00 * (a11 * bz - by * a21) - a10 * (a10 * bz - by * a20) + bx * (a10 * a21 - a11 * a20)) * id;
                var np = new Vector3((float)x, (float)y, (float)z);
                if (!float.IsFinite(np.X + np.Y + np.Z))
                    continue;
                if (q.Error(np) > q.Error(v))
                    continue;
                float maxLen = 0;
                for (int j = _adjOff[r], e = _adjOff[r + 1]; j < e; j++)
                    maxLen = MathF.Max(maxLen, Vector3.Distance(v, _p[_adjNext[j]]));
                if (Vector3.Distance(v, np) > maxLen)
                    continue;
                bool flips = false;
                for (int j = _adjOff[r], e = _adjOff[r + 1]; j < e && !flips; j++)
                {
                    Vector3 pa = _p[_adjNext[j]], eb = _p[_adjPrev[j]] - pa;
                    Vector3 n0 = Vector3.Cross(eb, v - pa), n1 = Vector3.Cross(eb, np - pa);
                    flips = Vector3.Dot(n0, n1) <= FlipCos * n0.Length() * n1.Length();   // ≤ 60° turn
                    if (!flips && Regularize)
                    {
                        Vector3 pb = _p[_adjPrev[j]];
                        float qn = Quality(n1, eb, np - pa, np - pb);
                        flips = qn < RegMinQuality && qn < Quality(n0, eb, v - pa, v - pb);
                    }
                }
                if (flips)
                    continue;
                _p[r] = np;
                moved[r] = true;
            }
            for (int v = 0; v < _n; v++)
            {
                int r = _remap[v];
                if (!moved[r])
                    continue;
                var p = _p[r];
                var m = p * Extent + _origin;
                int o = v * stride;
                pos[o] = m.X;
                pos[o + 1] = m.Y;
                pos[o + 2] = m.Z;
                if (_ac > 0 && _aq![v].W > 0)
                {
                    int s = _ac * 4;
                    var G = _ag!;
                    for (int k = 0; k < _ac; k++)
                    {
                        if (weights[k] <= 0)
                            continue;
                        int g = v * s + k * 4;
                        double val = (p.X * G[g] + p.Y * G[g + 1] + p.Z * G[g + 2] + G[g + 3]) / _aq[v].W;
                        attrs[v * attrStride + k] = (float)(val / weights[k]);
                    }
                }
            }
        }
    }
}
