// [wyrdmark-cloth] Cloth topology shared by every instance of one garment / sail / banner: rest particles, pins, distance
// constraints (stretch / shear / bend) coloured into independent batches, long-range attachment tethers, triangles, and the
// render-vertex → particle map. Immutable once built; build it on any thread.
using System.Numerics;

namespace BdvEngine;

/// <summary>[wyrdmark-cloth] What a distance constraint models (each kind has its own compliance in <see cref="ClothParams"/>).</summary>
public enum ClothConstraintKind : byte
{
    Stretch = 0, Shear = 1, Bend = 2
}

/// <summary>
/// [wyrdmark-cloth] The shared, immutable description of one cloth (docs/native/cloth.md): particles at rest in asset space,
/// which ones are pinned (and to which anchor slot), distance constraints with their rest lengths, graph-coloured so each
/// batch touches every particle at most once (the GPU solves a batch in parallel; the CPU walks them in the same order),
/// long-range attachments (Kim 2012: no particle may drift further from its pin than its rest path), triangles (aerodynamics,
/// normals), each particle's rest area (mass), and the map from render vertices to particles.
/// <para>Build with <see cref="Grid"/> (capes, banners, sails authored as grids), <see cref="FromMesh"/> (any triangle
/// mesh: an exported sail or flag — coincident vertices are welded, bending from edge-adjacent triangle pairs) or
/// <see cref="FromConstraints"/> (a prebuilt constraint list, e.g. WYRDMARK's exported <c>cloth.data</c>).</para>
/// </summary>
public sealed class ClothAsset
{
    public readonly string Name;
    public readonly int ParticleCount;
    /// <summary>Rest positions (asset space: a garment's model rest pose, a banner's local space).</summary>
    public readonly Vector3[] Rest;
    /// <summary>Per particle: 0 = free, k ≥ 1 = pinned to anchor slot k − 1 (kinematic: follows that anchor).</summary>
    public readonly byte[] Pin;
    /// <summary>Anchor slots used (max pin value).</summary>
    public readonly int AnchorSlots;
    /// <summary>Distance constraints in solve order (coloured batches): particles, rest length, kind.</summary>
    public readonly int[] ConA, ConB;
    public readonly float[] ConRest;
    public readonly ClothConstraintKind[] ConKind;
    /// <summary>The CPU's Gauss-Seidel order: constraints from the pinned edge outwards (by the rest path distance of their nearer
    /// particle), so one sweep carries the pins' correction down the whole cloth like a chain solver (the GPU solves the
    /// coloured batches in parallel instead).</summary>
    public readonly int[] SolveOrder;
    /// <summary>Batch k = constraints [BatchStart[k], BatchStart[k + 1]): no particle appears twice inside a batch.</summary>
    public readonly int[] BatchStart;
    /// <summary>Triangles (3 particle indices each), consistently wound.</summary>
    public readonly int[] Tris;
    /// <summary>Rest area share per particle (one third of each adjacent triangle), m².</summary>
    public readonly float[] Area;
    /// <summary>Long-range attachment per particle: the pinned particle it hangs from (−1 none) and its rest path length.</summary>
    public readonly int[] TetherTo;
    public readonly float[] TetherLength;
    /// <summary>Per particle: rest path distance from the pinned edge, and lateral distance from the cloth's centre line (the
    /// procedural flutter's travelling-ripple coordinates).</summary>
    public readonly float[] FlowDist, FlowSide;
    /// <summary>Render vertex → particle (null = identity: render vertex i is particle i).</summary>
    public readonly int[]? RenderMap;
    /// <summary>Render vertices (= <see cref="ParticleCount"/> without a map).</summary>
    public int RenderVertexCount => RenderMap?.Length ?? ParticleCount;
    /// <summary>Grid assets: columns × rows (0 otherwise). Particle (i, j) = j·cols + i.</summary>
    public readonly int GridCols, GridRows;
    /// <summary>Total rest area, m².</summary>
    public readonly float TotalArea;
    /// <summary>Largest rest distance of any particle from the asset origin (bounds for culling and teleport tests).</summary>
    public readonly float Radius;

    /// <summary>Particles with no pin.</summary>
    public int FreeCount
    {
        get;
    }
    public int ConstraintCount => ConA.Length;
    public int BatchCount => BatchStart.Length - 1;
    public int TriangleCount => Tris.Length / 3;

    private ClothAsset(string name, Vector3[] rest, byte[] pin, List<(int A, int B, float L, ClothConstraintKind K)> cons, int[] tris,
                       int[]? renderMap, int cols, int rows, float[]? tetherLengths, float tetherScale)
    {
        Name = name;
        Rest = rest;
        Pin = pin;
        ParticleCount = rest.Length;
        Tris = tris;
        RenderMap = renderMap;
        GridCols = cols;
        GridRows = rows;
        int n = rest.Length;
        foreach (var p in pin)
            AnchorSlots = Math.Max(AnchorSlots, p);
        int free = 0;
        foreach (var p in pin)
        if (p == 0)
            free++;
        FreeCount = free;
        // drop constraints between two pinned particles (nothing to solve) and degenerate ones
        cons.RemoveAll(c => (pin[c.A] != 0 && pin[c.B] != 0) || c.A == c.B);
        // greedy edge colouring: each constraint takes the lowest batch none of its particles is in yet (stable within a batch)
        var used = new ulong[n];
        var colour = new int[cons.Count];
        int maxC = 0;
        for (int i = 0; i < cons.Count; i++)
        {
            ulong u = used[cons[i].A] | used[cons[i].B];
            int c = 0;
            while (c < 63 && (u & (1ul << c)) != 0)
                c++;
            colour[i] = c;
            used[cons[i].A] |= 1ul << c;
            used[cons[i].B] |= 1ul << c;
            maxC = Math.Max(maxC, c);
        }
        int m = cons.Count;
        ConA = new int[m];
        ConB = new int[m];
        ConRest = new float[m];
        ConKind = new ClothConstraintKind[m];
        BatchStart = new int[maxC + 2];
        int at = 0;
        for (int c = 0; c <= maxC; c++)
        {
            BatchStart[c] = at;
            for (int i = 0; i < m; i++)
            if (colour[i] == c)
            {
                ConA[at] = cons[i].A;
                ConB[at] = cons[i].B;
                ConRest[at] = cons[i].L;
                ConKind[at] = cons[i].K;
                at++;
            }
        }
        BatchStart[maxC + 1] = at;
        if (m == 0)
            BatchStart = new[] { 0, 0 };
        // areas
        Area = new float[n];
        for (int t = 0; t + 2 < tris.Length; t += 3)
        {
            var a = rest[tris[t]];
            var b = rest[tris[t + 1]];
            var c = rest[tris[t + 2]];
            float ar = Vector3.Cross(b - a, c - a).Length() * 0.5f;
            TotalArea += ar;
            Area[tris[t]] += ar / 3;
            Area[tris[t + 1]] += ar / 3;
            Area[tris[t + 2]] += ar / 3;
        }
        float mean = TotalArea / Math.Max(1, n);
        for (int i = 0; i < n; i++)
        if (Area[i] <= 0)
            Area[i] = Math.Max(1e-5f, mean);   // (a particle in no triangle still has mass)
        foreach (var p in rest)
            Radius = MathF.Max(Radius, p.Length());
        // long-range attachments: shortest rest path from any pinned particle over stretch + shear edges (Dijkstra)
        TetherTo = new int[n];
        TetherLength = new float[n];
        FlowDist = new float[n];
        FlowSide = new float[n];
        Array.Fill(TetherTo, -1);
        var dist = new float[n];
        Array.Fill(dist, float.PositiveInfinity);
        var adj = new List<(int, float)>[n];
        for (int i = 0; i < n; i++)
            adj[i] = new();
        for (int i = 0; i < m; i++)
        if (ConKind[i] != ClothConstraintKind.Bend)
        {
            adj[ConA[i]].Add((ConB[i], ConRest[i]));
            adj[ConB[i]].Add((ConA[i], ConRest[i]));
        }
        var pq = new PriorityQueue<int, float>();
        for (int i = 0; i < n; i++)
        if (pin[i] != 0)
        {
            dist[i] = 0;
            TetherTo[i] = i;
            pq.Enqueue(i, 0);
        }
        while (pq.TryDequeue(out int u, out float du))
        {
            if (du > dist[u])
                continue;
            foreach (var (v, w) in adj[u])
                if (du + w < dist[v])
                {
                    dist[v] = du + w;
                    TetherTo[v] = TetherTo[u];
                    pq.Enqueue(v, dist[v]);
                }
        }
        for (int i = 0; i < n; i++)
        {
            bool reach = float.IsFinite(dist[i]);
            FlowDist[i] = reach ? dist[i] : 0;
            if (pin[i] != 0 || !reach)
            {
                TetherTo[i] = -1;
                TetherLength[i] = 0;
                continue;
            }
            TetherLength[i] = tetherLengths != null && tetherLengths.Length == n && tetherLengths[i] > 0 ? tetherLengths[i] : dist[i] * tetherScale;
        }
        // a grid with exported tether lengths: they were measured up the particle's COLUMN (WYRDMARK's lra) — hang from that pin
        if (tetherLengths != null && tetherLengths.Length == n && cols > 0 && rows > 0 && cols * rows == n)
            for (int i = cols; i < n; i++)
            if (pin[i] == 0 && pin[i % cols] != 0 && TetherLength[i] > 0)
                TetherTo[i] = i % cols;
        // lateral coordinate: distance from the plane through the pins' centroid perpendicular to the pinned edge's direction
        Vector3 pc = Vector3.Zero;
        int pn = 0;
        foreach (var i in Enumerable.Range(0, n))
        if (pin[i] != 0)
        {
            pc += rest[i];
            pn++;
        }
        Vector3 axis = Vector3.UnitX;
        if (pn >= 2)
        {
            // principal direction of the pinned particles (power iteration on their covariance)
            Matrix4x4 cov = default;
            pc /= pn;
            for (int i = 0; i < n; i++)
            if (pin[i] != 0)
            {
                var d = rest[i] - pc;
                cov.M11 += d.X * d.X;
                cov.M12 += d.X * d.Y;
                cov.M13 += d.X * d.Z;
                cov.M22 += d.Y * d.Y;
                cov.M23 += d.Y * d.Z;
                cov.M33 += d.Z * d.Z;
            }
            var v = new Vector3(1, 0.1f, 0.05f);
            for (int it = 0; it < 24; it++)
            {
                v = new Vector3(cov.M11 * v.X + cov.M12 * v.Y + cov.M13 * v.Z, cov.M12 * v.X + cov.M22 * v.Y + cov.M23 * v.Z, cov.M13 * v.X + cov.M23 * v.Y + cov.M33 * v.Z);
                float l = v.Length();
                if (l < 1e-12f)
                    break;
                v /= l;
            }
            if (float.IsFinite(v.X))
                axis = v;
        }
        else if (pn == 1)
            pc /= pn;
        for (int i = 0; i < n; i++)
            FlowSide[i] = MathF.Abs(Vector3.Dot(rest[i] - pc, axis));
        // top-down solve order (stable: ties keep the coloured order)
        SolveOrder = new int[m];
        var key = new float[m];
        for (int q = 0; q < m; q++)
        {
            SolveOrder[q] = q;
            key[q] = MathF.Min(FlowDist[ConA[q]], FlowDist[ConB[q]]) + q * 1e-7f;
        }
        Array.Sort(key, SolveOrder);
    }

    /// <summary>A <paramref name="cols"/> × <paramref name="rows"/> grid (particle (i, j) = j·cols + i, u = i/(cols−1) left → right,
    /// v = j/(rows−1) top → bottom) placed by <paramref name="layout"/>(u, v), its top <paramref name="pinRows"/> rows pinned to
    /// anchor slot 0 (or by <paramref name="pin"/>(i, j) → anchor slot + 1, 0 = free). Constraints as WYRDMARK's capes: structural
    /// (stretch), both diagonals (shear), skip-one (bend). Tethers = rest path × <paramref name="tetherSlack"/>.</summary>
    public static ClothAsset Grid(string name, int cols, int rows, Func<float, float, Vector3> layout, int pinRows = 1,
                                  Func<int, int, byte>? pin = null, float tetherSlack = 1.04f)
    {
        if (cols < 2 || rows < 2)
            throw new ArgumentException("ClothAsset.Grid needs at least 2 × 2 particles");
        int n = cols * rows;
        var rest = new Vector3[n];
        var pins = new byte[n];
        for (int j = 0; j < rows; j++)
            for (int i = 0; i < cols; i++)
            {
                rest[j * cols + i] = layout(i / (float)(cols - 1), j / (float)(rows - 1));
                pins[j * cols + i] = pin != null ? pin(i, j) : (byte)(j < pinRows ? 1 : 0);
            }
        var cons = new List<(int, int, float, ClothConstraintKind)>();
        int Id(int i, int j) => j * cols + i;
        void Add(int a, int b, ClothConstraintKind k) => cons.Add((a, b, Vector3.Distance(rest[a], rest[b]), k));
        for (int j = 0; j < rows; j++)
            for (int i = 0; i < cols; i++)
            {
                if (i + 1 < cols)
                    Add(Id(i, j), Id(i + 1, j), ClothConstraintKind.Stretch);
                if (j + 1 < rows)
                    Add(Id(i, j), Id(i, j + 1), ClothConstraintKind.Stretch);
                if (i + 1 < cols && j + 1 < rows)
                {
                    Add(Id(i, j), Id(i + 1, j + 1), ClothConstraintKind.Shear);
                    Add(Id(i + 1, j), Id(i, j + 1), ClothConstraintKind.Shear);
                }
                if (i + 2 < cols)
                    Add(Id(i, j), Id(i + 2, j), ClothConstraintKind.Bend);
                if (j + 2 < rows)
                    Add(Id(i, j), Id(i, j + 2), ClothConstraintKind.Bend);
            }
        var tris = new int[(cols - 1) * (rows - 1) * 6];
        int t = 0;
        for (int j = 0; j < rows - 1; j++)
            for (int i = 0; i < cols - 1; i++)
            {
                int a = Id(i, j), b = Id(i + 1, j), c = Id(i + 1, j + 1), d = Id(i, j + 1);
                tris[t++] = a;
                tris[t++] = d;
                tris[t++] = b;
                tris[t++] = b;
                tris[t++] = d;
                tris[t++] = c;   // (WYRDMARK's winding)
            }
        return new ClothAsset(name, rest, pins, cons, tris, null, cols, rows, null, tetherSlack);
    }

    /// <summary>A cloth from a prebuilt constraint list: <paramref name="pairs"/> (2 per constraint), their
    /// <paramref name="kinds"/> (0 stretch, 1 shear, 2 bend) and rest <paramref name="lengths"/>; <paramref name="pinned"/> per
    /// particle (anchor slot + 1, 0 free); <paramref name="triangles"/> for area and normals (render indices = particles);
    /// optional exact tether lengths per particle (0 = none / derive). This is the format WYRDMARK exports
    /// (hero.json <c>cloth.data</c>: n, rest, pinned, cons, kind, len, lra). <paramref name="cols"/>/<paramref name="rows"/>
    /// mark a grid (optional).</summary>
    public static ClothAsset FromConstraints(string name, ReadOnlySpan<Vector3> rest, ReadOnlySpan<byte> pinned, ReadOnlySpan<int> pairs,
                                             ReadOnlySpan<byte> kinds, ReadOnlySpan<float> lengths, ReadOnlySpan<int> triangles,
                                             ReadOnlySpan<float> tetherLengths = default, int cols = 0, int rows = 0, float tetherSlack = 1.04f)
    {
        int n = rest.Length;
        if (pinned.Length != n)
            throw new ArgumentException("pinned: one per particle");
        var cons = new List<(int, int, float, ClothConstraintKind)>(lengths.Length);
        for (int i = 0; i < lengths.Length; i++)
            cons.Add((pairs[i * 2], pairs[i * 2 + 1], lengths[i], (ClothConstraintKind)Math.Min((byte)2, kinds.Length > i ? kinds[i] : (byte)0)));
        return new ClothAsset(name, rest.ToArray(), pinned.ToArray(), cons, triangles.ToArray(), null, cols, rows,
                              tetherLengths.IsEmpty ? null : tetherLengths.ToArray(), tetherSlack);
    }

    /// <summary>A cloth from any triangle mesh (render vertices <paramref name="positions"/>, <paramref name="triangles"/>):
    /// vertices closer than <paramref name="weldEpsilon"/> become one particle (UV seams, split normals), triangle edges are
    /// stretch constraints, each pair of edge-adjacent triangles adds a bend constraint between its two opposite vertices.
    /// <paramref name="pin"/>(render vertex, position) → anchor slot + 1 (0 = free).</summary>
    public static ClothAsset FromMesh(string name, ReadOnlySpan<Vector3> positions, ReadOnlySpan<int> triangles, Func<int, Vector3, byte>? pin = null,
                                      float weldEpsilon = 1e-5f, float tetherSlack = 1.04f)
    {
        int rv = positions.Length;
        var map = new int[rv];
        var parts = new List<Vector3>();
        var pinList = new List<byte>();
        var cell = new Dictionary<(long, long, long), List<int>>();
        float inv = 1f / MathF.Max(weldEpsilon, 1e-9f);
        for (int v = 0; v < rv; v++)
        {
            var p = positions[v];
            var key = ((long)MathF.Floor(p.X * inv), (long)MathF.Floor(p.Y * inv), (long)MathF.Floor(p.Z * inv));
            int found = -1;
            for (long dx = -1; dx <= 1 && found < 0; dx++)
            for (long dy = -1; dy <= 1 && found < 0; dy++)
            for (long dz = -1; dz <= 1 && found < 0; dz++)
                if (cell.TryGetValue((key.Item1 + dx, key.Item2 + dy, key.Item3 + dz), out var l))
                    foreach (var q in l)
                    if (Vector3.DistanceSquared(parts[q], p) <= weldEpsilon * weldEpsilon)
                    {
                        found = q;
                        break;
                    }
            if (found < 0)
            {
                found = parts.Count;
                parts.Add(p);
                pinList.Add(0);
                if (!cell.TryGetValue(key, out var l))
                    cell[key] = l = new();
                l.Add(found);
            }
            map[v] = found;
            byte pv = pin?.Invoke(v, p) ?? 0;
            if (pv != 0)
                pinList[found] = pv;
        }
        var rest = parts.ToArray();
        var tris = new int[triangles.Length];
        for (int i = 0; i < tris.Length; i++)
            tris[i] = map[triangles[i]];
        var cons = new List<(int, int, float, ClothConstraintKind)>();
        var edges = new Dictionary<(int, int), int>();   // edge → opposite vertex of the first triangle
        var seen = new HashSet<(int, int)>();
        for (int t = 0; t + 2 < tris.Length; t += 3)
        {
            for (int e = 0; e < 3; e++)
            {
                int a = tris[t + e], b = tris[t + (e + 1) % 3], o = tris[t + (e + 2) % 3];
                if (a == b)
                    continue;
                var k = a < b ? (a, b) : (b, a);
                if (seen.Add(k))
                    cons.Add((k.Item1, k.Item2, Vector3.Distance(rest[a], rest[b]), ClothConstraintKind.Stretch));
                if (edges.TryGetValue(k, out int o0))
                {
                    if (o0 != o && seen.Add(o0 < o ? (o0, o) : (o, o0)))
                        cons.Add((o0, o, Vector3.Distance(rest[o0], rest[o]), ClothConstraintKind.Bend));
                }
                else
                    edges[k] = o;
            }
        }
        bool identity = parts.Count == rv;
        if (identity)
        for (int i = 0; i < rv; i++)
        if (map[i] != i)
        {
            identity = false;
            break;
        }
        return new ClothAsset(name, rest, pinList.ToArray(), cons, tris, identity ? null : map, 0, 0, null, tetherSlack);
    }

    // ── resolution LOD (grids) ──
    private ClothAsset? _coarse; private bool _coarseTried;
    /// <summary>Fine particle → (4 coarse particles, 4 bilinear weights) of <see cref="Coarse"/>.</summary>
    public int[]? CoarseIndex
    {
        get; private set;
    }
    public float[]? CoarseWeight
    {
        get; private set;
    }
    /// <summary>Coarse particle → its fine particle (coarse particles sit on fine ones).</summary>
    public int[]? CoarseToFine
    {
        get; private set;
    }
    /// <summary>A half-resolution version of a grid cloth (every other row and column, the edges kept) for far LODs — the
    /// fine render mesh is interpolated from it — or null (not a grid, or too small: under 5 × 5).</summary>
    public ClothAsset? Coarse
    {
        get
        {
            if (_coarseTried)
                return _coarse;
            lock (Rest)
            {
                if (_coarseTried)
                    return _coarse;
                if (GridCols >= 5 && GridRows >= 5 && GridCols * GridRows == ParticleCount)
                    BuildCoarse();
                _coarseTried = true;
                return _coarse;
            }
        }
    }
    private void BuildCoarse()
    {
        int fc = GridCols, fr = GridRows, cc = (fc + 1) / 2, cr = (fr + 1) / 2;
        var ci = new int[cc];
        var rj = new int[cr];
        for (int k = 0; k < cc; k++)
            ci[k] = (int)MathF.Round(k * (fc - 1) / (float)(cc - 1));
        for (int k = 0; k < cr; k++)
            rj[k] = (int)MathF.Round(k * (fr - 1) / (float)(cr - 1));
        var map = new int[cc * cr];
        for (int j = 0; j < cr; j++)
        for (int i = 0; i < cc; i++)
            map[j * cc + i] = rj[j] * fc + ci[i];
        var c = Grid(Name + ".coarse", cc, cr, (u, v) => Rest[map[(int)MathF.Round(v * (cr - 1)) * cc + (int)MathF.Round(u * (cc - 1))]],
                     pin: (i, j) => Pin[map[j * cc + i]], tetherSlack: 1.04f);
        // bilinear weights of every fine particle in the coarse grid (index space)
        var idx = new int[ParticleCount * 4];
        var w = new float[ParticleCount * 4];
        static (int K, float T) Seg(int[] at, int x)
        {
            int k = 0;
            while (k < at.Length - 2 && at[k + 1] <= x)
                k++;
            return (k, (x - at[k]) / (float)(at[k + 1] - at[k]));
        }
        for (int j = 0; j < fr; j++)
            for (int i = 0; i < fc; i++)
            {
                var (kx, tx) = Seg(ci, i);
                var (ky, ty) = Seg(rj, j);
                int o = (j * fc + i) * 4;
                idx[o] = ky * cc + kx;
                idx[o + 1] = ky * cc + kx + 1;
                idx[o + 2] = (ky + 1) * cc + kx;
                idx[o + 3] = (ky + 1) * cc + kx + 1;
                w[o] = (1 - tx) * (1 - ty);
                w[o + 1] = tx * (1 - ty);
                w[o + 2] = (1 - tx) * ty;
                w[o + 3] = tx * ty;
            }
        CoarseIndex = idx;
        CoarseWeight = w;
        CoarseToFine = map;
        _coarse = c;
    }

    /// <summary>The bounds of the rest pose.</summary>
    public (Vector3 Min, Vector3 Max) RestBounds()
    {
        var mn = new Vector3(float.MaxValue);
        var mx = new Vector3(float.MinValue);
        foreach (var p in Rest)
        {
            mn = Vector3.Min(mn, p);
            mx = Vector3.Max(mx, p);
        }
        return (mn, mx);
    }

    public override string ToString() => $"cloth '{Name}': {ParticleCount} particles ({ParticleCount - FreeCount} pinned), {ConstraintCount} constraints in {BatchCount} batches, {TriangleCount} triangles, {TotalArea:F2} m²";
}
