using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;

namespace BdvEngine;

/// <summary>Vertex-colour painter for <see cref="SdfMesher"/>: linear RGB at a surface point with its normal.</summary>
public delegate Vector3 SdfPainter(Vector3 position, Vector3 normal);

/// <summary>Options for <see cref="SdfMesher.Build"/>.</summary>
public sealed class SdfMeshOptions
{
    /// <summary>Vertex colour (linear RGB) per surface point; null = white.</summary>
    public SdfPainter? Color;
    /// <summary>Bake ambient occlusion from the field into the vertex colours (4 probes along the normal).</summary>
    public bool AmbientOcclusion = true;
    /// <summary>How far the AO probes reach, metres (0 = 6 cells).</summary>
    public float AoDistance;
    /// <summary>AO darkening strength (TS kit default 0.8); the result never goes below 0.15.</summary>
    public float AoStrength = 0.8f;
    /// <summary>Metres per UV unit for the tri-planar UVs.</summary>
    public float UvScale = 1;
    /// <summary>False (default): the TS kit's raw tri-planar v — generated textures (row 0 = v 0, a three.js DataTexture)
    /// tile exactly as in the game. True: v = 1 − v, the engine's convention for image textures, like every
    /// <see cref="Geometry"/> generator.</summary>
    public bool FlipV;
    /// <summary>Split each surface-nets quad along its shorter diagonal (better triangles; same vertex and triangle counts).
    /// False always splits along the first diagonal, as the TS kit does.</summary>
    public bool ShortDiagonal = true;
    /// <summary>Central-difference step for normals (0 = half a cell, as the TS kit).</summary>
    public float NormalStep;
    /// <summary>Cells per block edge for culling and threading (2–16; 8 is a good default).</summary>
    public int BlockSize = 8;
    /// <summary>Skip empty space and prune the field per block (exact). False evaluates every grid point with the whole
    /// tree: the reference the culled build is checked against.</summary>
    public bool Culling = true;
    /// <summary>Worker threads (0 = all cores).</summary>
    public int MaxThreads;
}

/// <summary>What a build did and how long each stage took.</summary>
public readonly record struct SdfMeshStats(
    int GridX, int GridY, int GridZ, int Blocks, int DenseBlocks, long FieldSamples,
    double ClassifyMs, double FieldMs, double AttributeMs, double MergeMs, double TotalMs)
{
    public long GridPoints => (long)GridX * GridY * GridZ;
    public override string ToString() =>
        $"grid {GridX}×{GridY}×{GridZ} ({GridPoints:N0} pts), blocks {DenseBlocks}/{Blocks} dense, {FieldSamples:N0} field samples, " +
        $"classify {ClassifyMs:F1} ms, field {FieldMs:F1} ms, attributes {AttributeMs:F1} ms, merge {MergeMs:F1} ms, total {TotalMs:F1} ms";
}

/// <summary>
/// A meshed field: interleaved vertices in the engine's <see cref="Mesh"/> layout (position, normal, uv, rgba — 12
/// floats) plus 32-bit triangle indices. Plain arrays: build it on any thread, then <see cref="ToMesh"/> (cheap, no copy
/// of the vertices); the GPU upload happens on the main thread at the first draw.
/// </summary>
public sealed class SdfMeshData
{
    /// <summary>Floats per vertex in <see cref="Vertices"/>.</summary>
    public const int Stride = Mesh.FloatsPerVertex + Mesh.ColorFloats;
    public float[] Vertices
    {
        get;
    }
    public uint[] Indices
    {
        get;
    }
    public int VertexCount => Vertices.Length / Stride;
    public int TriangleCount => Indices.Length / 3;
    public Bounds Bounds
    {
        get;
    }
    public SdfMeshStats Stats
    {
        get;
    }

    public SdfMeshData(float[] vertices, uint[] indices, SdfMeshStats stats)
    {
        Vertices = vertices;
        Indices = indices;
        Stats = stats;
        var mn = new Vector3(float.MaxValue);
        var mx = new Vector3(float.MinValue);
        for (int o = 0; o < vertices.Length; o += Stride)
        {
            var p = new Vector3(vertices[o], vertices[o + 1], vertices[o + 2]);
            mn = Vector3.Min(mn, p);
            mx = Vector3.Max(mx, p);
        }
        Bounds = vertices.Length > 0 ? new Bounds(mn, mx) : new Bounds(Vector3.Zero, Vector3.Zero);
    }

    public Vector3 Position(int v)
    {
        int o = v * Stride;
        return new(Vertices[o], Vertices[o + 1], Vertices[o + 2]);
    }
    public Vector3 Normal(int v)
    {
        int o = v * Stride + 3;
        return new(Vertices[o], Vertices[o + 1], Vertices[o + 2]);
    }
    public Vector2 Uv(int v)
    {
        int o = v * Stride + 6;
        return new(Vertices[o], Vertices[o + 1]);
    }
    public Vector4 Color(int v)
    {
        int o = v * Stride + 8;
        return new(Vertices[o], Vertices[o + 1], Vertices[o + 2], Vertices[o + 3]);
    }

    /// <summary>A renderable mesh sharing <see cref="Vertices"/> (16-bit indices when they fit).</summary>
    public Mesh ToMesh()
    {
        if (VertexCount <= 65535)
        {
            var idx = new ushort[Indices.Length];
            for (int i = 0; i < idx.Length; i++)
                idx[i] = (ushort)Indices[i];
            return new Mesh(Vertices, idx, skinned: false, colors: true);
        }
        return new Mesh(Vertices, Indices, skinned: false, colors: true);
    }

    /// <summary>An editable <see cref="Geometry"/> copy (for further ops: merge, transform, LOD tools…).</summary>
    public Geometry ToGeometry()
    {
        int n = VertexCount;
        var g = new Geometry(n, Indices.Length);
        g.EnsureColors();
        for (int v = 0; v < n; v++)
            g.AddVertex(Position(v), Normal(v), Uv(v), Color(v));
        foreach (var i in Indices)
            g.Indices.Add((int)i);
        return g;
    }
}

/// <summary>
/// Turns an <see cref="Sdf"/> into a triangle mesh with naive surface nets (one vertex per sign-changing cell, a quad
/// across every sign-changing grid edge), gradient normals, tri-planar UVs, painted vertex colours and field-baked
/// ambient occlusion — the same surface as MALLEUS's <c>sdfMesh</c>, built natively:
/// <list type="bullet">
/// <item><b>Block culling.</b> The grid is split into blocks of <see cref="SdfMeshOptions.BlockSize"/>³ cells, classified
/// top-down through an octree of regions with the field's interval bounds (<see cref="Sdf.Range"/>). Blocks that cannot
/// contain the surface are never evaluated.</item>
/// <item><b>Per-block pruning.</b> Each surviving block evaluates a copy of the tree <see cref="Sdf.Prune"/>d to its box —
/// typically a handful of the model's primitives instead of all of them. Pruning is exact: the output is identical to
/// evaluating the whole tree everywhere (<see cref="SdfMeshOptions.Culling"/> = false).</item>
/// <item><b>SIMD + threads.</b> Blocks evaluate as one SIMD batch each, in parallel; normals and AO probes are batched
/// per block too.</item>
/// <item><b>Deterministic.</b> Vertex and triangle order follow block order, never thread timing: every run gives the
/// same buffers.</item>
/// </list>
/// Build-time only: cache the result per shape and resolution (coarser <c>res</c> = a cheaper LOD).
/// </summary>
public static class SdfMesher
{
    private static readonly int[] Ca = { 0, 2, 4, 6, 0, 1, 4, 5, 0, 1, 2, 3 };   // edge endpoints (corner bits: x=1, y=2, z=4)
    private static readonly int[] Cb = { 1, 3, 5, 7, 2, 3, 6, 7, 4, 5, 6, 7 };

    /// <summary>Mesh <paramref name="field"/> over the box [<paramref name="min"/>, <paramref name="max"/>] with cells of
    /// <paramref name="res"/> metres. Keep ≥ 2 cells of margin around the surface (the grid boundary clips it).</summary>
    public static SdfMeshData Build(Sdf field, Vector3 min, Vector3 max, float res, SdfMeshOptions? options = null)
        => new Builder(field, min, max, res, options ?? new SdfMeshOptions()).Run();

    /// <summary><see cref="Build"/> on the thread pool: await it, then call <see cref="SdfMeshData.ToMesh"/> where you add
    /// the mesh to the scene. Only the GPU upload (at the first draw) touches the main thread.</summary>
    public static Task<SdfMeshData> BuildAsync(Sdf field, Vector3 min, Vector3 max, float res, SdfMeshOptions? options = null,
                                               CancellationToken cancel = default)
        => Task.Run(() => new Builder(field, min, max, res, options ?? new SdfMeshOptions(), cancel).Run(), cancel);

    private sealed class Builder
    {
        private readonly Sdf _f; private readonly Vector3 _min; private readonly float _res; private readonly SdfMeshOptions _o;
        private readonly CancellationToken _cancel;
        private readonly int _nx, _ny, _nz, _cx, _cy, _cz, _B, _bx, _by, _bz, _P, _PP;
        private readonly ParallelOptions _par;
        private Sdf?[] _blockTree = null!;
        private int[] _dense = null!;        // block → dense index (−1: empty)
        private int[] _denseBlocks = null!;  // dense index → block
        private float[][] _vals = null!;     // dense → (B+1)³ field values
        private short[][] _cellVert = null!; // dense → B³ local vertex index (−1: none)
        private float[][] _pos = null!;      // dense → local vertex positions (xyz)
        private int[] _vertBase = null!;
        private float[] _verts = null!;

        public Builder(Sdf f, Vector3 min, Vector3 max, float res, SdfMeshOptions o, CancellationToken cancel = default)
        {
            if (!(res > 0))
                throw new ArgumentOutOfRangeException(nameof(res));
            _f = f;
            _min = min;
            _res = res;
            _o = o;
            _cancel = cancel;
            _nx = Math.Max(2, (int)Math.Ceiling(((double)max.X - min.X) / res) + 1);
            _ny = Math.Max(2, (int)Math.Ceiling(((double)max.Y - min.Y) / res) + 1);
            _nz = Math.Max(2, (int)Math.Ceiling(((double)max.Z - min.Z) / res) + 1);
            _cx = _nx - 1;
            _cy = _ny - 1;
            _cz = _nz - 1;
            _B = Math.Clamp(o.BlockSize, 2, 16);
            _bx = (_cx + _B - 1) / _B;
            _by = (_cy + _B - 1) / _B;
            _bz = (_cz + _B - 1) / _B;
            _P = _B + 1;
            _PP = SdfBatch.Pad(_P * _P * _P);
            _par = new ParallelOptions { MaxDegreeOfParallelism = o.MaxThreads > 0 ? o.MaxThreads : -1, CancellationToken = cancel };
        }

        private int BlockId(int i, int j, int k) => (k * _by + j) * _bx + i;

        private SdfBox RegionBox(int i0, int j0, int k0, int i1, int j1, int k1) => new(
            new Vector3(_min.X + i0 * _B * _res, _min.Y + j0 * _B * _res, _min.Z + k0 * _B * _res),
            new Vector3(_min.X + i1 * _B * _res, _min.Y + j1 * _B * _res, _min.Z + k1 * _B * _res));

        public SdfMeshData Run()
        {
            var sw = Stopwatch.StartNew();
            int nBlocks = _bx * _by * _bz;
            _blockTree = new Sdf?[nBlocks];

            // ── 1. classify blocks top-down (parallel over a coarse split of the root) ──
            if (_o.Culling)
            {
                const int Top = 4;   // top regions span up to 4 blocks per axis
                int tx = (_bx + Top - 1) / Top, ty = (_by + Top - 1) / Top, tz = (_bz + Top - 1) / Top;
                Parallel.For(0, tx * ty * tz, _par, r =>
                {
                    int ri = r % tx, rj = r / tx % ty, rk = r / (tx * ty);
                    int i0 = ri * Top, j0 = rj * Top, k0 = rk * Top;
                    Classify(_f, i0, j0, k0, Math.Min(_bx, i0 + Top), Math.Min(_by, j0 + Top), Math.Min(_bz, k0 + Top));
                });
            }
            else
                Array.Fill(_blockTree, _f);
            double tClassify = sw.Elapsed.TotalMilliseconds;

            int nd = 0;
            _dense = new int[nBlocks];
            for (int b = 0; b < nBlocks; b++)
                _dense[b] = _blockTree[b] != null ? nd++ : -1;
            _denseBlocks = new int[nd];
            for (int b = 0; b < nBlocks; b++)
            if (_dense[b] >= 0)
                _denseBlocks[_dense[b]] = b;
            _vals = new float[nd][];
            _cellVert = new short[nd][];
            _pos = new float[nd][];

            // ── 2. field values + cell vertices per dense block ──
            Parallel.For(0, nd, _par, d => FieldBlock(d));
            double tField = sw.Elapsed.TotalMilliseconds;

            _vertBase = new int[nd + 1];
            for (int d = 0; d < nd; d++)
                _vertBase[d + 1] = _vertBase[d] + _pos[d].Length / 3;
            int nv = _vertBase[nd];
            var verts = new float[nv * SdfMeshData.Stride];
            _verts = verts;
            Parallel.For(0, nd, _par, d =>
            {
                var p = _pos[d];
                for (int v = 0, o = _vertBase[d] * SdfMeshData.Stride; v < p.Length / 3; v++, o += SdfMeshData.Stride)
                {
                    verts[o] = p[v * 3];
                    verts[o + 1] = p[v * 3 + 1];
                    verts[o + 2] = p[v * 3 + 2];
                }
            });
            var tris = new uint[nd][];

            // ── 3. attributes (normals, uv, colour, AO) + faces per dense block ──
            long probes = 0;
            Parallel.For(0, nd, _par, () => 0L, (d, _, acc) =>
            {
                acc += Attributes(d, verts);
                tris[d] = Faces(d);
                return acc;
            }, acc => Interlocked.Add(ref probes, acc));
            double tAttr = sw.Elapsed.TotalMilliseconds;

            // ── 4. concatenate faces in block order ──
            long ni = 0;
            foreach (var t in tris)
                ni += t.Length;
            var idx = new uint[ni];
            long at = 0;
            foreach (var t in tris)
            {
                t.CopyTo(idx, at);
                at += t.Length;
            }
            double total = sw.Elapsed.TotalMilliseconds;

            var stats = new SdfMeshStats(_nx, _ny, _nz, nBlocks, nd, (long)nd * _P * _P * _P + probes,
                tClassify, tField - tClassify, tAttr - tField, total - tAttr, total);
            _vals = null!;
            _cellVert = null!;
            _pos = null!;
            _blockTree = null!;
            _verts = null!;
            return new SdfMeshData(verts, idx, stats);
        }

        private void Classify(Sdf tree, int i0, int j0, int k0, int i1, int j1, int k1)
        {
            if (i0 >= i1 || j0 >= j1 || k0 >= k1)
                return;
            var box = RegionBox(i0, j0, k0, i1, j1, k1);
            var t = tree.Prune(box, out var r);
            if (r.Lo > 1e-5f || r.Hi < -1e-5f)
                return;   // no surface in this region: nothing to evaluate
            int si = i1 - i0, sj = j1 - j0, sk = k1 - k0;
            if (si == 1 && sj == 1 && sk == 1)
            {
                _blockTree[BlockId(i0, j0, k0)] = t;
                return;
            }
            int mi = si > 1 ? i0 + si / 2 : i1, mj = sj > 1 ? j0 + sj / 2 : j1, mk = sk > 1 ? k0 + sk / 2 : k1;
            for (int c = 0; c < 8; c++)
            {
                bool hx = (c & 1) != 0, hy = (c & 2) != 0, hz = (c & 4) != 0;
                if ((hx && mi == i1) || (hy && mj == j1) || (hz && mk == k1))
                    continue;
                Classify(t, hx ? mi : i0, hy ? mj : j0, hz ? mk : k0, hx ? i1 : mi, hy ? j1 : mj, hz ? k1 : mk);
            }
        }

        private void FieldBlock(int d)
        {
            int b = _denseBlocks[d];
            int bi = b % _bx, bj = b / _bx % _by, bk = b / (_bx * _by);
            int P = _P, B = _B;
            var s = SdfScratch.Local;
            var mark = s.Mark;
            var x = s.Rent(_PP);
            var y = s.Rent(_PP);
            var z = s.Rent(_PP);
            int n = 0;
            for (int k = 0; k < P; k++)
                for (int j = 0; j < P; j++)
                    for (int i = 0; i < P; i++, n++)
                    {
                        x[n] = _min.X + (bi * B + i) * _res;
                        y[n] = _min.Y + (bj * B + j) * _res;
                        z[n] = _min.Z + (bk * B + k) * _res;
                    }
            for (; n < _PP; n++)
            {
                x[n] = x[0];
                y[n] = y[0];
                z[n] = z[0];
            }
            var vals = new float[_PP];
            _blockTree[b]!.Evaluate(new SdfBatch(x, y, z, s), vals);
            s.Release(mark);
            _vals[d] = vals;

            // one vertex per sign-changing cell: the mean of its edge crossings
            var cv = new short[B * B * B];
            var pos = new List<float>(64);
            Span<float> c = stackalloc float[8];
            int nv = 0;
            for (int k = 0; k < B; k++)
                for (int j = 0; j < B; j++)
                    for (int i = 0; i < B; i++)
                    {
                        int ci = (k * B + j) * B + i;
                        cv[ci] = -1;
                        int gi = bi * B + i, gj = bj * B + j, gk = bk * B + k;
                        if (gi >= _cx || gj >= _cy || gk >= _cz)
                            continue;
                        int mask = 0;
                        for (int q = 0; q < 8; q++)
                        {
                            float v = vals[((k + (q >> 2)) * P + j + ((q >> 1) & 1)) * P + i + (q & 1)];
                            c[q] = v;
                            if (v < 0)
                                mask |= 1 << q;
                        }
                        if (mask == 0 || mask == 255)
                            continue;
                        float sx = 0, sy = 0, sz = 0;
                        int ne = 0;
                        for (int e = 0; e < 12; e++)
                        {
                            int a = Ca[e], bb = Cb[e];
                            float va = c[a], vb = c[bb];
                            if ((va < 0) == (vb < 0))
                                continue;
                            float t = va / (va - vb);
                            sx += (a & 1) + ((bb & 1) - (a & 1)) * t;
                            sy += ((a >> 1) & 1) + (((bb >> 1) & 1) - ((a >> 1) & 1)) * t;
                            sz += (a >> 2) + ((bb >> 2) - (a >> 2)) * t;
                            ne++;
                        }
                        cv[ci] = (short)nv++;
                        pos.Add(_min.X + (gi + sx / ne) * _res);
                        pos.Add(_min.Y + (gj + sy / ne) * _res);
                        pos.Add(_min.Z + (gk + sz / ne) * _res);
                    }
            _cellVert[d] = cv;
            _pos[d] = pos.ToArray();
        }

        /// <summary>Normals (field gradient), tri-planar uv, painted colour × AO for one block's vertices.</summary>
        private long Attributes(int d, float[] verts)
        {
            var pos = _pos[d];
            int n = pos.Length / 3;
            if (n == 0)
                return 0;
            int b = _denseBlocks[d];
            int bi = b % _bx, bj = b / _bx % _by, bk = b / (_bx * _by);
            float h = _o.NormalStep > 0 ? _o.NormalStep : _res * 0.5f;
            bool ao = _o.AmbientOcclusion;
            float aoD = _o.AoDistance > 0 ? _o.AoDistance : _res * 6, aoS = _o.AoStrength;
            var box = RegionBox(bi, bj, bk, bi + 1, bj + 1, bk + 1).Expand(MathF.Max(h, ao ? aoD : 0) * 1.01f + 1e-5f);
            var tree = _o.Culling ? _f.Prune(box, out _) : _f;

            var s = SdfScratch.Local;
            var mark = s.Mark;
            int m = SdfBatch.Pad(n * 6);
            var x = s.Rent(m);
            var y = s.Rent(m);
            var z = s.Rent(m);
            var g = s.Rent(m);
            for (int v = 0; v < n; v++)
            {
                float px = pos[v * 3], py = pos[v * 3 + 1], pz = pos[v * 3 + 2];
                int o = v * 6;
                x[o] = px + h;
                y[o] = py;
                z[o] = pz;
                x[o + 1] = px - h;
                y[o + 1] = py;
                z[o + 1] = pz;
                x[o + 2] = px;
                y[o + 2] = py + h;
                z[o + 2] = pz;
                x[o + 3] = px;
                y[o + 3] = py - h;
                z[o + 3] = pz;
                x[o + 4] = px;
                y[o + 4] = py;
                z[o + 4] = pz + h;
                x[o + 5] = px;
                y[o + 5] = py;
                z[o + 5] = pz - h;
            }
            for (int i = n * 6; i < m; i++)
            {
                x[i] = x[0];
                y[i] = y[0];
                z[i] = z[0];
            }
            tree.Evaluate(new SdfBatch(x, y, z, s), g);
            Span<Vector3> nrm = stackalloc Vector3[n];   // ≤ B³ vertices per block
            for (int v = 0; v < n; v++)
            {
                int o = v * 6;
                var gv = new Vector3(g[o] - g[o + 1], g[o + 2] - g[o + 3], g[o + 4] - g[o + 5]);
                float l = gv.Length();
                nrm[v] = l > 0 ? gv / l : gv;
            }
            long samples = m;

            Span<float> aoVal = stackalloc float[n];
            if (ao)
            {
                int ma = SdfBatch.Pad(n * 4);
                var ax = s.Rent(ma);
                var ay = s.Rent(ma);
                var az = s.Rent(ma);
                var ad = s.Rent(ma);
                for (int v = 0; v < n; v++)
                    for (int st = 1; st <= 4; st++)
                    {
                        float dd = aoD * st / 4;
                        int o = v * 4 + st - 1;
                        ax[o] = pos[v * 3] + nrm[v].X * dd;
                        ay[o] = pos[v * 3 + 1] + nrm[v].Y * dd;
                        az[o] = pos[v * 3 + 2] + nrm[v].Z * dd;
                    }
                for (int i = n * 4; i < ma; i++)
                {
                    ax[i] = ax[0];
                    ay[i] = ay[0];
                    az[i] = az[0];
                }
                tree.Evaluate(new SdfBatch(ax, ay, az, s), ad);
                for (int v = 0; v < n; v++)
                {
                    float occ = 0;
                    for (int st = 1; st <= 4; st++)
                    {
                        float dd = aoD * st / 4;
                        occ += MathF.Max(0, dd - ad[v * 4 + st - 1]) / dd / st;
                    }
                    aoVal[v] = MathF.Max(0.15f, 1 - occ * aoS);
                }
                samples += ma;
            }
            s.Release(mark);

            float us = 1 / _o.UvScale;
            var paint = _o.Color;
            int baseV = _vertBase[d];
            for (int v = 0; v < n; v++)
            {
                var p = new Vector3(pos[v * 3], pos[v * 3 + 1], pos[v * 3 + 2]);
                var nn = nrm[v];
                float axn = MathF.Abs(nn.X), ayn = MathF.Abs(nn.Y), azn = MathF.Abs(nn.Z);
                float u, w;
                if (ayn >= axn && ayn >= azn)
                {
                    u = p.X * us;
                    w = p.Z * us;
                }
                else if (axn >= azn)
                {
                    u = p.Z * us;
                    w = p.Y * us;
                }
                else
                {
                    u = p.X * us;
                    w = p.Y * us;
                }
                if (_o.FlipV)
                    w = 1 - w;
                var col = paint != null ? paint(p, nn) : Vector3.One;
                if (ao)
                    col *= aoVal[v];
                int o = (baseV + v) * SdfMeshData.Stride;
                verts[o + 3] = nn.X;
                verts[o + 4] = nn.Y;
                verts[o + 5] = nn.Z;
                verts[o + 6] = u;
                verts[o + 7] = w;
                verts[o + 8] = col.X;
                verts[o + 9] = col.Y;
                verts[o + 10] = col.Z;
                verts[o + 11] = 1;
            }
            return samples;
        }

        private int Vert(int ci, int cj, int ck)
        {
            int B = _B;
            int d = _dense[BlockId(ci / B, cj / B, ck / B)];
            if (d < 0)
                return -1;
            int l = _cellVert[d][((ck % B) * B + cj % B) * B + ci % B];
            return l < 0 ? -1 : _vertBase[d] + l;
        }

        private Vector3 VertPos(int global)
        {
            int o = global * SdfMeshData.Stride;
            return new Vector3(_verts[o], _verts[o + 1], _verts[o + 2]);
        }

        /// <summary>The quads across every sign-changing grid edge this block owns (edges starting at its cells).</summary>
        private uint[] Faces(int d)
        {
            int b = _denseBlocks[d];
            int bi = b % _bx, bj = b / _bx % _by, bk = b / (_bx * _by);
            int B = _B, P = _P;
            var vals = _vals[d];
            var outT = new List<uint>(_pos[d].Length * 2);
            for (int k = 0; k < B; k++)
                for (int j = 0; j < B; j++)
                    for (int i = 0; i < B; i++)
                    {
                        int gi = bi * B + i, gj = bj * B + j, gk = bk * B + k;
                        if (gi >= _cx || gj >= _cy || gk >= _cz)
                            continue;
                        bool s0 = vals[(k * P + j) * P + i] < 0;
                        if (gj >= 1 && gk >= 1 && s0 != vals[(k * P + j) * P + i + 1] < 0)
                            Quad(outT, Vert(gi, gj - 1, gk - 1), Vert(gi, gj, gk - 1), Vert(gi, gj, gk), Vert(gi, gj - 1, gk), s0);
                        if (gi >= 1 && gk >= 1 && s0 != vals[(k * P + j + 1) * P + i] < 0)
                            Quad(outT, Vert(gi - 1, gj, gk - 1), Vert(gi - 1, gj, gk), Vert(gi, gj, gk), Vert(gi, gj, gk - 1), s0);
                        if (gi >= 1 && gj >= 1 && s0 != vals[((k + 1) * P + j) * P + i] < 0)
                            Quad(outT, Vert(gi - 1, gj - 1, gk), Vert(gi, gj - 1, gk), Vert(gi, gj, gk), Vert(gi - 1, gj, gk), s0);
                    }
            return outT.ToArray();
        }

        private void Quad(List<uint> t, int a, int b, int c, int d, bool flip)
        {
            if (a < 0 || b < 0 || c < 0 || d < 0)
                return;
            bool bd = false;
            if (_o.ShortDiagonal)
                bd = Vector3.DistanceSquared(VertPos(b), VertPos(d)) < Vector3.DistanceSquared(VertPos(a), VertPos(c));
            uint ua = (uint)a, ub = (uint)b, uc = (uint)c, ud = (uint)d;
            if (flip)
            {
                if (bd)
                {
                    t.Add(ua);
                    t.Add(ub);
                    t.Add(ud);
                    t.Add(ub);
                    t.Add(uc);
                    t.Add(ud);
                }
                else
                {
                    t.Add(ua);
                    t.Add(ub);
                    t.Add(uc);
                    t.Add(ua);
                    t.Add(uc);
                    t.Add(ud);
                }
            }
            else
            {
                if (bd)
                {
                    t.Add(ua);
                    t.Add(ud);
                    t.Add(ub);
                    t.Add(ub);
                    t.Add(ud);
                    t.Add(uc);
                }
                else
                {
                    t.Add(ua);
                    t.Add(uc);
                    t.Add(ub);
                    t.Add(ua);
                    t.Add(ud);
                    t.Add(uc);
                }
            }
        }
    }
}
