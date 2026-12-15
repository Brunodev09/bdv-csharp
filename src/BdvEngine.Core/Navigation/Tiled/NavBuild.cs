// [wyrdmark-nav] The tile build: pure CPU on a worker thread, from what collides.
//   1 rasterise   terrain columns (TerrainData.HeightAt at cell centres, slope from neighbours) + static collider triangles
//                 (Physics3D shapes' geometry) + game sources → a solid span heightfield over the tile and a margin
//   2 floors      per agent type: span tops that are walkable (slope, low obstacles, clearance, water depth / swim plane)
//   3 connect     4-neighbour links where the climb and the shared clearance allow
//   4 erode       distance field (chamfer 2-3) from every edge (walls, ledges, no-go volumes): paths keep a body's width away
//   5 areas       door / road / hazard volumes
//   6 rectangles  connectivity-preserving maximal rectangles (sloped terrain stays one polygon), the column → polygon map
//   7 edges       portals, crossings into the neighbour tile, walls; components; auto jump / drop links (clearance tested
//                 against the solid heightfield, no physics query)
// Pooled per thread: a steady stream of builds allocates only the published tile's arrays.
using System.Diagnostics;
using System.Numerics;
using BdvEngine.Physics3D;

namespace BdvEngine.Navigation;

/// <summary>Adds geometry to a tile build (worker thread). Implement it for content that is not a Physics3D static collider and not
/// the terrain (a game's own blockers, water planes, scripted walk surfaces).</summary>
public interface INavGeometrySource
{
    /// <summary>Emit what overlaps the XZ box [minX, maxX] × [minZ, maxZ] (the tile plus its margin). Any thread; read only data
    /// nobody writes meanwhile.</summary>
    void Collect(float minX, float minZ, float maxX, float maxZ, NavRasterizer r);
}

/// <summary>What a geometry source writes into: world-space triangles (walkable where flat enough) and solid boxes.</summary>
public sealed class NavRasterizer
{
    internal NavTileBuilder B = null!;
    public void Triangle(in Vector3 a, in Vector3 b, in Vector3 c) => B.RasterTri(a, b, c);
    public void Box(Vector3 center, Vector3 half, Quaternion rotation)
    {
        var g = ShapeGeometry.Box(half);
        var s = new NavTileBuilder.Sink { B = B };
        var m = Matrix4x4.CreateFromQuaternion(rotation) * Matrix4x4.CreateTranslation(center);
        g.Triangulate(m, ref s);
    }
    public void Shape(ShapeGeometry g, in Matrix4x4 world, int segments = 12)
    {
        var s = new NavTileBuilder.Sink { B = B };
        g.Triangulate(world, ref s, segments);
    }
}

/// <summary>One tile build of one cell-size group (snapshot of the inputs taken on the main thread).</summary>
internal sealed class NavBuildJob
{
    public NavWorld World = null!;
    public int Tx, Tz, Group, InputVersion;
    public int[] Types = Array.Empty<int>();
    public NavAreaVolume[] Areas = Array.Empty<NavAreaVolume>();
    public INavGeometrySource[] Sources = Array.Empty<INavGeometrySource>();
    public NavTile?[] Results = Array.Empty<NavTile?>();
    public double RasterMs, TotalMs;
    /// <summary>CPU time of the build on its worker (ms; the work, whatever the machine's load) and when it finished (Stopwatch ticks).</summary>
    public double CpuMs;
    public long DoneAt;
    public Exception? Error;
    public BdvEngine.JobHandle Handle;
    public bool Streamed, IsRebuild;
    public long DirtySince;
    public void Run()
    {
        double c0 = BdvEngine.ThreadCpu.Ms();
        try
        {
            NavTileBuilder.Get().Build(this);
        }
        catch (Exception e) { Error = e; }
        CpuMs = BdvEngine.ThreadCpu.Ms() - c0;
        if (Results != null)
        foreach (var r in Results)
        if (r != null)
            r.GroupBuildCpuMs = CpuMs;
        DoneAt = Stopwatch.GetTimestamp();
    }
    public static readonly Action<object?> RunFn = static s => ((NavBuildJob)s!).Run();
}

internal sealed class NavTileBuilder
{
    [ThreadStatic] private static NavTileBuilder? t_b;
    public static NavTileBuilder Get() => t_b ??= new NavTileBuilder();
    private static readonly int[] Dx = { -1, 0, 1, 0 }, Dz = { 0, 1, 0, -1 };
    private static int _stampCounter;

    // ── the solid heightfield of the group (padded grid W × W) ──
    internal int W, N, Bd; internal float Ox, Oz, Cs, Ch, BaseY;
    private int[] _head = Array.Empty<int>();
    private ushort[] _smin = new ushort[4096], _smax = new ushort[4096];
    private byte[] _sny = new byte[4096];
    private int[] _snext = new int[4096];
    private int _scount, _tris;
    private float[] _th = Array.Empty<float>(), _wl = Array.Empty<float>();
    private const int MaxQ = 65535;

    // ── compact walkable spans of one type ──
    private int[] _cFirst = Array.Empty<int>();
    private byte[] _cCnt = Array.Empty<byte>();
    private ushort[] _cy = new ushort[4096], _cceil = new ushort[4096], _cdist = new ushort[4096];
    private byte[] _carea = new byte[4096];
    private uint[] _ccon = new uint[4096];      // 4 × 8 bits: index within the neighbour column, 0xFF none
    private int[] _cpoly = new int[4096];
    private int _ccount;

    // ── rectangles, edges, links (scratch lists, reused) ──
    private readonly List<NavTilePoly> _polys = new();
    private readonly List<int> _rectSpans = new();
    private readonly List<int> _rectSpanStart = new();
    private readonly List<NavTileEdge> _edges = new();
    private readonly List<NavTileLink> _links = new();
    private readonly List<int> _row = new(), _rows = new();
    private int[] _uf = new int[256];
    private readonly NavRasterizer _raster = new();
    private BodyHandle[] _bodies = new BodyHandle[1024];
    private readonly List<(int X, int Z, ushort Y, ushort Ceil, byte Area)> _colTmp = new();
    private readonly Dictionary<long, int> _linkPairs = new();

    internal struct Sink : ITriangleSink
    {
        public NavTileBuilder B;
        public void Triangle(in Vector3 a, in Vector3 b, in Vector3 c) => B.RasterTri(a, b, c);
    }

    public void Build(NavBuildJob job)
    {
        var sw = Stopwatch.StartNew();
        var nav = job.World;
        var grp = nav.Groups[job.Group];
        float tile = nav.Settings.TileSize;
        Cs = grp.CellSize;
        Ch = nav.Settings.CellHeight;
        N = (int)MathF.Round(tile / Cs);
        Bd = grp.Border;
        W = N + 2 * Bd;
        Ox = job.Tx * tile - Bd * Cs;
        Oz = job.Tz * tile - Bd * Cs;
        Rasterize(job, nav);
        job.RasterMs = sw.Elapsed.TotalMilliseconds;
        job.Results = new NavTile?[job.Types.Length];
        for (int k = 0; k < job.Types.Length; k++)
        {
            var tsw = Stopwatch.StartNew();
            var t = nav.Types[job.Types[k]];
            Compact(t);
            Connect(t);
            Erode(t, job.Areas);
            StampAreas(t, job.Areas, nullOnly: false);
            var result = Assemble(job, t);
            result.RasterMs = job.RasterMs;
            result.BuildMs = job.RasterMs + tsw.Elapsed.TotalMilliseconds;
            result.Triangles = _tris;
            result.SolidSpans = _scount;
            result.WalkableSpans = _ccount;
            job.Results[k] = result;
        }
        job.TotalMs = sw.Elapsed.TotalMilliseconds;
        foreach (var r in job.Results)
        if (r != null)
            r.GroupBuildMs = job.TotalMs;
    }

    // ═════════════════════════════════════ 1. rasterise ═════════════════════════════════════

    private void Rasterize(NavBuildJob job, NavWorld nav)
    {
        int cols = W * W;
        if (_head.Length < cols)
        {
            _head = new int[cols];
            _th = new float[(W + 2) * (W + 2)];
            _wl = new float[cols];
        }
        if (_th.Length < (W + 2) * (W + 2))
            _th = new float[(W + 2) * (W + 2)];
        Array.Fill(_head, -1, 0, cols);
        _scount = 0;
        _tris = 0;
        _freeSpan = -1;
        float minX = Ox, minZ = Oz, maxX = Ox + W * Cs, maxZ = Oz + W * Cs;

        // height range: the terrain's chunks + the colliders' bounds (spans are quantised relative to BaseY)
        float lo = float.MaxValue, hi = float.MinValue;
        var terrain = nav.Terrain;
        int tw = W + 2;
        if (terrain != null)
        {
            // the covering 32 m chunks first (generated once, cached, thread-safe): HeightAt is then four array reads, not four
            // generator calls per point
            int c0 = (int)MathF.Floor((minX - Cs - 1) / TerrainData.ChunkSize), c1 = (int)MathF.Floor((maxX + Cs + 1) / TerrainData.ChunkSize);
            int d0 = (int)MathF.Floor((minZ - Cs - 1) / TerrainData.ChunkSize), d1 = (int)MathF.Floor((maxZ + Cs + 1) / TerrainData.ChunkSize);
            for (int cz = d0; cz <= d1; cz++)
            for (int cx = c0; cx <= c1; cx++)
                terrain.Chunk(cx, cz);
            for (int z = 0; z < tw; z++)
                for (int x = 0; x < tw; x++)
                {
                    float h = terrain.HeightAt(Ox + (x - 0.5f) * Cs, Oz + (z - 0.5f) * Cs);
                    _th[z * tw + x] = h;
                    if (h < lo)
                        lo = h;
                    if (h > hi)
                        hi = h;
                }
        }
        // gather static bodies
        int nb = 0;
        var phys = nav.Physics;
        if (phys != null)
        {
            while (true)
            {
                nb = phys.OverlapBounds(new Vector3(minX, -1e5f, minZ), new Vector3(maxX, 1e5f, maxZ), _bodies, QueryFilter.Only(nav.Settings.PhysicsMask));
                if (nb < _bodies.Length)
                    break;
                _bodies = new BodyHandle[_bodies.Length * 2];
            }
            Array.Sort(_bodies, 0, nb, BodyOrder.I);   // determinism: broadphase order is not stable, body ids are
            for (int i = 0; i < nb; i++)
            {
                var (bmin, bmax) = phys.GetBounds(_bodies[i]);
                if (bmin.Y < lo)
                    lo = bmin.Y;
                if (bmax.Y > hi)
                    hi = bmax.Y;
            }
        }
        if (lo > hi)
        {
            lo = 0;
            hi = 1;
        }
        BaseY = MathF.Floor(lo) - 2f;
        if ((hi - BaseY) / Ch > MaxQ - 4)
            Ch = (hi - BaseY) / (MaxQ - 4);   // tall tiles: coarser vertical steps (never overflows)

        // terrain columns: solid from the bottom to the height at the cell centre; walkability from the local slope
        if (terrain != null)
        {
            float inv2 = 1f / (2 * Cs);
            for (int z = 0; z < W; z++)
                for (int x = 0; x < W; x++)
                {
                    int t = (z + 1) * tw + (x + 1);
                    float h = _th[t];
                    float gx = (_th[t + 1] - _th[t - 1]) * inv2, gz = (_th[t + tw] - _th[t - tw]) * inv2;
                    float ny = 1f / MathF.Sqrt(1 + gx * gx + gz * gz);
                    AddSpan(x, z, 0, Quant(h, ceil: true), (byte)(ny * 255f));
                }
        }

        // static colliders
        if (phys != null)
        {
            var sink = new Sink { B = this };
            int seg = nav.Settings.CurveSegments;
            for (int i = 0; i < nb; i++)
            {
                var h = _bodies[i];
                var shape = phys.ShapeOf(h);
                var g = shape?.Geometry;
                if (g == null)
                {
                    // a shape without managed geometry: its world bounds as a solid box (never let it vanish)
                    var (bmin, bmax) = phys.GetBounds(h);
                    ShapeGeometry.Box((bmax - bmin) * 0.5f).Triangulate(Matrix4x4.CreateTranslation((bmin + bmax) * 0.5f), ref sink);
                    continue;
                }
                phys.GetPose(h, out var p, out var q);
                var m = Matrix4x4.CreateFromQuaternion(q) * Matrix4x4.CreateTranslation(p);
                if (g.Kind == ShapeKind3D.Heightfield && g.Heightfield != null && q == Quaternion.Identity && p == Vector3.Zero)
                    ShapeGeometry.TriangulateField(g.Heightfield, minX, minZ, maxX, maxZ, ref sink);
                else
                    g.Triangulate(m, ref sink, seg);
            }
        }
        // game sources
        if (job.Sources.Length > 0)
        {
            _raster.B = this;
            foreach (var s in job.Sources)
                s.Collect(minX, minZ, maxX, maxZ, _raster);
        }
        // water per column
        var wf = nav.Settings.WaterLevel;
        float sea = nav.Settings.SeaLevel;
        for (int z = 0; z < W; z++)
            for (int x = 0; x < W; x++)
                _wl[z * W + x] = wf != null ? wf(Ox + (x + 0.5f) * Cs, Oz + (z + 0.5f) * Cs) : sea;
    }

    private sealed class BodyOrder : IComparer<BodyHandle>
    {
        public static readonly BodyOrder I = new();
        public int Compare(BodyHandle a, BodyHandle b) => a.Raw.CompareTo(b.Raw);
    }

    private ushort Quant(float y, bool ceil)
    {
        float q = (y - BaseY) / Ch;
        int v = ceil ? (int)MathF.Ceiling(q) : (int)MathF.Floor(q);
        return (ushort)Math.Clamp(v, 0, MaxQ);
    }
    private float Y(int q) => BaseY + q * Ch;

    /// <summary>Insert a solid span into a column, merging what it overlaps (order-independent: the merged top keeps the
    /// walkability of whichever surface is on top; tops within the merge distance keep the more walkable one).</summary>
    private void AddSpan(int x, int z, ushort smin, ushort smax, byte ny)
    {
        int col = z * W + x;
        int prev = -1, cur = _head[col];
        int lo = smin, hi = smax;
        byte area = ny;
        const int mergeThr = 2;
        while (cur != -1)
        {
            if (_smin[cur] > hi)
                break;
            if (_smax[cur] < lo)
            {
                prev = cur;
                cur = _snext[cur];
                continue;
            }
            // overlap: merge cur into the new span
            int ctop = _smax[cur];
            if (Math.Abs(ctop - hi) <= mergeThr)
                area = Math.Max(area, _sny[cur]);
            else if (ctop > hi)
                area = _sny[cur];
            if (_smin[cur] < lo)
                lo = _smin[cur];
            if (ctop > hi)
                hi = ctop;
            int next = _snext[cur];
            FreeSpan(cur);
            if (prev == -1)
                _head[col] = next;
            else
                _snext[prev] = next;
            cur = next;
        }
        int s = AllocSpan();
        _smin[s] = (ushort)lo;
        _smax[s] = (ushort)hi;
        _sny[s] = area;
        if (prev == -1)
        {
            _snext[s] = _head[col];
            _head[col] = s;
        }
        else
        {
            _snext[s] = _snext[prev];
            _snext[prev] = s;
        }
    }

    private int _freeSpan = -1;
    private int AllocSpan()
    {
        if (_freeSpan != -1)
        {
            int f = _freeSpan;
            _freeSpan = _snext[f];
            return f;
        }
        if (_scount >= _smin.Length)
        {
            int n = _smin.Length * 2;
            Array.Resize(ref _smin, n);
            Array.Resize(ref _smax, n);
            Array.Resize(ref _sny, n);
            Array.Resize(ref _snext, n);
        }
        return _scount++;
    }
    private void FreeSpan(int s)
    {
        _snext[s] = _freeSpan;
        _freeSpan = s;
    }

    /// <summary>Recast-style triangle rasterisation: clip to each row, then each column, and add the clipped polygon's height range
    /// as a solid span. |normal.y| decides walkability later (per type).</summary>
    internal void RasterTri(in Vector3 v0, in Vector3 v1, in Vector3 v2)
    {
        float minX = MathF.Min(v0.X, MathF.Min(v1.X, v2.X)), maxX = MathF.Max(v0.X, MathF.Max(v1.X, v2.X));
        float minZ = MathF.Min(v0.Z, MathF.Min(v1.Z, v2.Z)), maxZ = MathF.Max(v0.Z, MathF.Max(v1.Z, v2.Z));
        float gx1 = Ox + W * Cs, gz1 = Oz + W * Cs;
        if (maxX < Ox || minX > gx1 || maxZ < Oz || minZ > gz1)
            return;
        var n = Vector3.Cross(v1 - v0, v2 - v0);
        float nl = n.Length();
        if (nl < 1e-12f)
            return;
        byte ny = (byte)Math.Clamp(MathF.Abs(n.Y / nl) * 255f, 0, 255);
        _tris++;
        float ics = 1f / Cs;
        int z0 = Math.Clamp((int)MathF.Floor((minZ - Oz) * ics), -1, W - 1), z1 = Math.Clamp((int)MathF.Floor((maxZ - Oz) * ics), 0, W - 1);
        Span<Vector3> bufA = stackalloc Vector3[12], bufB = stackalloc Vector3[12], row = stackalloc Vector3[12], cell = stackalloc Vector3[12], rest = stackalloc Vector3[12];
        bufA[0] = v0;
        bufA[1] = v1;
        bufA[2] = v2;
        int nIn = 3;
        Span<Vector3> inp = bufA, other = bufB;
        for (int z = z0; z <= z1; z++)
        {
            float cz = Oz + (z + 1) * Cs;
            Divide(inp, nIn, row, out int nRow, other, out int nRest, cz, axisX: false);
            var tmp = inp;
            inp = other;
            other = tmp;
            nIn = nRest;
            if (nRow < 3 || z < 0)
                continue;
            float rminX = row[0].X, rmaxX = row[0].X;
            for (int i = 1; i < nRow; i++)
            {
                if (row[i].X < rminX)
                    rminX = row[i].X;
                if (row[i].X > rmaxX)
                    rmaxX = row[i].X;
            }
            int x0 = Math.Clamp((int)MathF.Floor((rminX - Ox) * ics), -1, W - 1), x1 = Math.Clamp((int)MathF.Floor((rmaxX - Ox) * ics), 0, W - 1);
            int nr = nRow;
            for (int x = x0; x <= x1; x++)
            {
                float cx = Ox + (x + 1) * Cs;
                Divide(row, nr, cell, out int nc, rest, out int nrest, cx, axisX: true);
                rest[..nrest].CopyTo(row);
                nr = nrest;
                if (nc < 3 || x < 0)
                    continue;
                float ylo = cell[0].Y, yhi = cell[0].Y;
                for (int i = 1; i < nc; i++)
                {
                    if (cell[i].Y < ylo)
                        ylo = cell[i].Y;
                    if (cell[i].Y > yhi)
                        yhi = cell[i].Y;
                }
                ushort qlo = Quant(ylo, false), qhi = Quant(yhi, true);
                if (qhi <= qlo)
                    qhi = (ushort)Math.Min(MaxQ, qlo + 1);
                AddSpan(x, z, qlo, qhi, ny);
            }
        }
    }

    /// <summary>Split a convex polygon by an axis-aligned line: out1 = the part with coordinate ≤ <paramref name="at"/>.</summary>
    private static void Divide(ReadOnlySpan<Vector3> inp, int n, Span<Vector3> out1, out int n1, Span<Vector3> out2, out int n2, float at, bool axisX)
    {
        Span<float> d = stackalloc float[12];
        for (int i = 0; i < n; i++)
            d[i] = at - (axisX ? inp[i].X : inp[i].Z);
        int m = 0, k = 0;
        for (int i = 0, j = n - 1; i < n; j = i, i++)
        {
            bool ina = d[j] >= 0, inb = d[i] >= 0;
            if (ina != inb)
            {
                float s = d[j] / (d[j] - d[i]);
                var p = inp[j] + (inp[i] - inp[j]) * s;
                if (m < 12)
                    out1[m++] = p;
                if (k < 12)
                    out2[k++] = p;
                if (d[i] > 0)
                {
                    if (m < 12)
                        out1[m++] = inp[i];
                }
                else if (d[i] < 0)
                {
                    if (k < 12)
                        out2[k++] = inp[i];
                }
            }
            else
            {
                if (d[i] >= 0)
                {
                    if (m < 12)
                        out1[m++] = inp[i];
                    if (d[i] != 0)
                        continue;
                }
                if (k < 12)
                    out2[k++] = inp[i];
            }
        }
        n1 = m;
        n2 = k;
    }

    // ═════════════════════════════════════ 2. walkable floors of one type ═════════════════════════════════════

    private void Compact(NavAgentType t)
    {
        int cols = W * W;
        if (_cFirst.Length < cols)
        {
            _cFirst = new int[cols];
            _cCnt = new byte[cols];
        }
        _ccount = 0;
        int climbQ = (int)MathF.Floor(t.MaxClimb / Ch), heightQ = (int)MathF.Ceiling(t.Height / Ch);
        int cosQ = (int)MathF.Ceiling(MathF.Cos(t.MaxSlope * MathF.PI / 180f) * 255f);
        bool walk = t.Medium != NavMedium.Water, swim = t.Medium != NavMedium.Land;
        // amphibious: the swim plane starts where the water is shallow enough for the shore to be within the climb (so walking
        // and swimming connect); below it the bed is waded, deeper the creature swims (the bed is not a floor any more)
        float swimFrom = t.Medium == NavMedium.Amphibious ? MathF.Min(t.MinSwimDepth, t.MaxClimb * 0.9f) : t.MinSwimDepth;
        float wadeTo = t.Medium == NavMedium.Amphibious ? MathF.Min(t.MaxWadeDepth, swimFrom) : t.MaxWadeDepth;
        for (int z = 0; z < W; z++)
            for (int x = 0; x < W; x++)
            {
                int col = z * W + x;
                _cFirst[col] = _ccount;
                _colTmp.Clear();
                float wl = _wl[col];
                bool water = !float.IsNaN(wl);
                bool prevWalk = false;
                int prevTop = 0;
                int bedTop = -1, bedCeil = MaxQ;   // the highest solid top under the water and the gap above it
                for (int s = _head[col]; s != -1; s = _snext[s])
                {
                    int floor = _smax[s], ceilQ = _snext[s] != -1 ? _smin[_snext[s]] : MaxQ;
                    bool w0 = _sny[s] >= cosQ, w = w0;
                    if (!w && prevWalk && floor - prevTop <= climbQ)
                        w = true;      // low obstacle: a step, a curb, a log
                    prevWalk = w0;
                    prevTop = floor;
                    float fy = Y(floor);
                    if (water && fy < wl)
                    {
                        bedTop = floor;
                        bedCeil = ceilQ;
                    }
                    if (!w || !walk)
                        continue;
                    if (ceilQ - floor < heightQ)
                        continue;                         // not enough headroom
                    byte area = NavArea.Ground;
                    if (water)
                    {
                        float depth = wl - fy;
                        if (depth > wadeTo)
                            continue;                               // too deep to wade
                        if (depth > 0.05f)
                            area = NavArea.Shallow;
                    }
                    _colTmp.Add((x, z, (ushort)floor, (ushort)ceilQ, area));
                }
                if (swim && water && bedTop >= 0)
                {
                    int wq = Quant(wl, false);
                    float depth = wl - Y(bedTop);
                    if (depth >= swimFrom && bedCeil > wq)
                    {
                        // the swim plane at the surface: insert in height order
                        int at = 0;
                        while (at < _colTmp.Count && _colTmp[at].Y < wq)
                            at++;
                        _colTmp.Insert(at, (x, z, (ushort)wq, (ushort)bedCeil, NavArea.Water));
                    }
                }
                int cnt = Math.Min(_colTmp.Count, 254);
                EnsureCompact(_ccount + cnt);
                for (int i = 0; i < cnt; i++)
                {
                    var e = _colTmp[i];
                    int k = _ccount++;
                    _cy[k] = e.Y;
                    _cceil[k] = e.Ceil;
                    _carea[k] = e.Area;
                    _ccon[k] = 0xFFFFFFFF;
                    _cpoly[k] = -1;
                    _cdist[k] = 0;
                }
                _cCnt[col] = (byte)cnt;
            }
    }

    private void EnsureCompact(int n)
    {
        if (n <= _cy.Length)
            return;
        int c = Math.Max(n, _cy.Length * 2);
        Array.Resize(ref _cy, c);
        Array.Resize(ref _cceil, c);
        Array.Resize(ref _cdist, c);
        Array.Resize(ref _carea, c);
        Array.Resize(ref _ccon, c);
        Array.Resize(ref _cpoly, c);
    }

    private int Con(int s, int d)
    {
        int v = (int)((_ccon[s] >> (d * 8)) & 0xFF);
        return v == 0xFF ? -1 : v;
    }
    /// <summary>The neighbour span across direction d of span s in column (x, z), or −1.</summary>
    private int Nb(int s, int x, int z, int d)
    {
        int c = Con(s, d);
        if (c < 0)
            return -1;
        return _cFirst[(z + Dz[d]) * W + (x + Dx[d])] + c;
    }

    private void Connect(NavAgentType t)
    {
        int climbQ = (int)MathF.Floor(t.MaxClimb / Ch), heightQ = (int)MathF.Ceiling(t.Height / Ch);
        for (int z = 0; z < W; z++)
            for (int x = 0; x < W; x++)
            {
                int col = z * W + x;
                for (int i = _cFirst[col], e = i + _cCnt[col]; i < e; i++)
                {
                    uint con = 0xFFFFFFFF;
                    for (int d = 0; d < 4; d++)
                    {
                        int nx = x + Dx[d], nz = z + Dz[d];
                        if ((uint)nx >= (uint)W || (uint)nz >= (uint)W)
                            continue;
                        int nc = nz * W + nx;
                        for (int k = 0, j = _cFirst[nc]; k < _cCnt[nc]; k++, j++)
                        {
                            int bot = Math.Max(_cy[i], _cy[j]), top = Math.Min(_cceil[i], _cceil[j]);
                            if (top - bot >= heightQ && Math.Abs(_cy[j] - _cy[i]) <= climbQ)
                            {
                                con &= ~(0xFFu << (d * 8));
                                con |= (uint)k << (d * 8);
                                break;
                            }
                        }
                    }
                    _ccon[i] = con;
                }
            }
    }

    // ═════════════════════════════════════ 4 + 5. erosion, areas ═════════════════════════════════════

    private void Erode(NavAgentType t, NavAreaVolume[] areas)
    {
        StampAreas(t, areas, nullOnly: true);        // no-go volumes first: eroded around like walls
        int thr = 2 * (int)MathF.Ceiling(t.Radius / Cs - 1e-4f);
        if (thr <= 0)
            return;
        // boundary: a walkable span with fewer than 4 walkable neighbours
        for (int z = 0; z < W; z++)
            for (int x = 0; x < W; x++)
            {
                int col = z * W + x;
                for (int i = _cFirst[col], e = i + _cCnt[col]; i < e; i++)
                {
                    if (_carea[i] == NavArea.Null)
                    {
                        _cdist[i] = 0;
                        continue;
                    }
                    int nbs = 0;
                    for (int d = 0; d < 4; d++)
                    {
                        int a = Nb(i, x, z, d);
                        if (a >= 0 && _carea[a] != NavArea.Null)
                            nbs++;
                    }
                    _cdist[i] = nbs < 4 ? (ushort)0 : (ushort)0xFFFF;
                }
            }
        // chamfer 2-3, forward then backward
        for (int z = 0; z < W; z++)
            for (int x = 0; x < W; x++)
            {
                int col = z * W + x;
                for (int i = _cFirst[col], e = i + _cCnt[col]; i < e; i++)
                {
                    int dist = _cdist[i];
                    int a = Nb(i, x, z, 0);
                    if (a >= 0)
                    {
                        dist = Math.Min(dist, _cdist[a] + 2);
                        int aa = Nb(a, x - 1, z, 3);
                        if (aa >= 0)
                            dist = Math.Min(dist, _cdist[aa] + 3);
                    }
                    a = Nb(i, x, z, 3);
                    if (a >= 0)
                    {
                        dist = Math.Min(dist, _cdist[a] + 2);
                        int aa = Nb(a, x, z - 1, 2);
                        if (aa >= 0)
                            dist = Math.Min(dist, _cdist[aa] + 3);
                    }
                    _cdist[i] = (ushort)Math.Min(dist, 0xFFFF);
                }
            }
        for (int z = W - 1; z >= 0; z--)
            for (int x = W - 1; x >= 0; x--)
            {
                int col = z * W + x;
                for (int i = _cFirst[col], e = i + _cCnt[col]; i < e; i++)
                {
                    int dist = _cdist[i];
                    int a = Nb(i, x, z, 2);
                    if (a >= 0)
                    {
                        dist = Math.Min(dist, _cdist[a] + 2);
                        int aa = Nb(a, x + 1, z, 1);
                        if (aa >= 0)
                            dist = Math.Min(dist, _cdist[aa] + 3);
                    }
                    a = Nb(i, x, z, 1);
                    if (a >= 0)
                    {
                        dist = Math.Min(dist, _cdist[a] + 2);
                        int aa = Nb(a, x, z + 1, 0);
                        if (aa >= 0)
                            dist = Math.Min(dist, _cdist[aa] + 3);
                    }
                    _cdist[i] = (ushort)Math.Min(dist, 0xFFFF);
                }
            }
        for (int i = 0; i < _ccount; i++)
        if (_cdist[i] < thr)
            _carea[i] = NavArea.Null;
    }

    private void StampAreas(NavAgentType t, NavAreaVolume[] areas, bool nullOnly)
    {
        if (areas.Length == 0)
            return;
        foreach (var v in areas)
        {
            if ((v.Area == NavArea.Null) != nullOnly)
                continue;
            if (v.TypeMask != 0 && (v.TypeMask & (1UL << t.Index)) == 0)
                continue;
            var (lo, hi) = v.Bounds();
            int x0 = Math.Max(0, (int)MathF.Floor((lo.X - Ox) / Cs)), x1 = Math.Min(W - 1, (int)MathF.Floor((hi.X - Ox) / Cs));
            int z0 = Math.Max(0, (int)MathF.Floor((lo.Y - Oz) / Cs)), z1 = Math.Min(W - 1, (int)MathF.Floor((hi.Y - Oz) / Cs));
            for (int z = z0; z <= z1; z++)
                for (int x = x0; x <= x1; x++)
                {
                    if (!v.Contains(Ox + (x + 0.5f) * Cs, Oz + (z + 0.5f) * Cs))
                        continue;
                    int col = z * W + x;
                    for (int i = _cFirst[col], e = i + _cCnt[col]; i < e; i++)
                    {
                        float y = Y(_cy[i]);
                        if (y < v.MinY || y > v.MaxY)
                            continue;
                        if (_carea[i] == NavArea.Null && !nullOnly)
                            continue;      // eroded stays eroded
                        _carea[i] = v.Area;
                    }
                }
        }
    }

    // ═════════════════════════════════════ 6 + 7. rectangles, edges, links → the tile ═════════════════════════════════════

    private NavTile Assemble(NavBuildJob job, NavAgentType t)
    {
        _polys.Clear();
        _rectSpans.Clear();
        _rectSpanStart.Clear();
        _edges.Clear();
        _links.Clear();
        int lo = Bd, hi = Bd + N;
        // rectangles
        for (int z = lo; z < hi; z++)
            for (int x = lo; x < hi; x++)
            {
                int col = z * W + x;
                for (int s = _cFirst[col], e = s + _cCnt[col]; s < e; s++)
                {
                    if (_carea[s] == NavArea.Null || _cpoly[s] >= 0)
                        continue;
                    if (_polys.Count >= 65000)
                        continue;
                    byte a = _carea[s];
                    _row.Clear();
                    _row.Add(s);
                    int cx = x;
                    while (cx + 1 < hi)
                    {
                        int nb = Nb(_row[^1], cx, z, 2);
                        if (nb < 0 || _cpoly[nb] >= 0 || _carea[nb] != a)
                            break;
                        _row.Add(nb);
                        cx++;
                    }
                    int w = _row.Count;
                    _rows.Clear();
                    _rows.AddRange(_row);
                    int cz = z;
                    while (cz + 1 < hi)
                    {
                        int baseIdx = _rows.Count - w;
                        bool ok = true;
                        for (int i = 0; i < w && ok; i++)
                        {
                            int up = _rows[baseIdx + i];
                            int nb = Nb(up, x + i, cz, 1);
                            if (nb < 0 || _cpoly[nb] >= 0 || _carea[nb] != a)
                            {
                                ok = false;
                                break;
                            }
                            if (i > 0 && Nb(_rows[_rows.Count - 1], x + i - 1, cz + 1, 2) != nb)
                            {
                                ok = false;
                                break;
                            }
                            _rows.Add(nb);
                        }
                        if (!ok)
                        {
                            _rows.RemoveRange(baseIdx + w, _rows.Count - (baseIdx + w));
                            break;
                        }
                        cz++;
                    }
                    int id = _polys.Count;
                    int depth = cz - z + 1;
                    float ymin = float.MaxValue, ymax = float.MinValue;
                    _rectSpanStart.Add(_rectSpans.Count);
                    for (int i = 0; i < _rows.Count; i++)
                    {
                        int sp = _rows[i];
                        _cpoly[sp] = id;
                        _rectSpans.Add(sp);
                        float y = Y(_cy[sp]);
                        if (y < ymin)
                            ymin = y;
                        if (y > ymax)
                            ymax = y;
                    }
                    _polys.Add(new NavTilePoly
                    {
                        X0 = (ushort)(x - lo),
                        Z0 = (ushort)(z - lo),
                        X1 = (ushort)(cx - lo),
                        Z1 = (ushort)(cz - lo),
                        Area = a,
                        MinY = ymin,
                        MaxY = ymax,
                        Y00 = Y(_cy[_rows[0]]),
                        Y10 = Y(_cy[_rows[w - 1]]),
                        Y01 = Y(_cy[_rows[(depth - 1) * w]]),
                        Y11 = Y(_cy[_rows[depth * w - 1]]),
                    });
                }
            }
        int np = _polys.Count;

        // column map + floor heights (inner area)
        var colMap = new ushort[N * N];
        var colY = new Half[N * N];
        Dictionary<int, (ushort, Half)[]>? multi = null;
        for (int z = 0; z < N; z++)
            for (int x = 0; x < N; x++)
            {
                int c = (z + lo) * W + (x + lo);
                int first = -1, count = 0;
                for (int s = _cFirst[c], e = s + _cCnt[c]; s < e; s++)
                if (_cpoly[s] >= 0)
                {
                    if (first < 0)
                        first = s;
                    count++;
                }
                if (first < 0)
                    continue;
                colMap[z * N + x] = (ushort)(_cpoly[first] + 1);
                colY[z * N + x] = (Half)Y(_cy[first]);
                if (count > 1)
                {
                    multi ??= new();
                    var list = new (ushort, Half)[count];
                    int k = 0;
                    for (int s = _cFirst[c], e = s + _cCnt[c]; s < e; s++)
                    if (_cpoly[s] >= 0)
                        list[k++] = ((ushort)_cpoly[s], (Half)Y(_cy[s]));
                    multi[z * N + x] = list;
                }
            }

        // edges: walk each side of each rectangle, classify the cell beyond it, group runs
        var polys = _polys;
        for (int p = 0; p < np; p++)
        {
            var poly = polys[p];
            int first = _edges.Count;
            int w = poly.X1 - poly.X0 + 1, dpt = poly.Z1 - poly.Z0 + 1, start = _rectSpanStart[p];
            for (int side = 0; side < 4; side++)
            {
                int len = side == 0 || side == 2 ? dpt : w;
                int runKind = int.MinValue, runFrom = 0;
                float runY0 = 0, runY1 = 0;
                for (int k = 0; k <= len; k++)
                {
                    int kind = int.MinValue;
                    float y = 0;
                    if (k < len)
                    {
                        int rx, rz;
                        switch (side)
                        {
                            case 0:
                                rx = 0;
                                rz = k;
                                break;
                            case 2:
                                rx = w - 1;
                                rz = k;
                                break;
                            case 1:
                                rx = k;
                                rz = dpt - 1;
                                break;
                            default:
                                rx = k;
                                rz = 0;
                                break;
                        }
                        int sp = _rectSpans[start + rz * w + rx];
                        int gx = lo + poly.X0 + rx, gz = lo + poly.Z0 + rz;
                        y = Y(_cy[sp]);
                        int nb = Nb(sp, gx, gz, side);
                        if (nb < 0)
                            kind = -2;
                        else
                        {
                            int nx = gx + Dx[side], nz = gz + Dz[side];
                            bool inner = nx >= lo && nx < hi && nz >= lo && nz < hi;
                            if (inner)
                                kind = _cpoly[nb] >= 0 ? _cpoly[nb] : -2;
                            else
                                kind = _carea[nb] != NavArea.Null ? -1 : -2;
                        }
                    }
                    if (kind != runKind || k == len)
                    {
                        if (runKind != int.MinValue)
                        {
                            int along0 = (side == 0 || side == 2 ? poly.Z0 : poly.X0) + runFrom, along1 = (side == 0 || side == 2 ? poly.Z0 : poly.X0) + k;
                            _edges.Add(new NavTileEdge { Neighbor = runKind, Owner = (ushort)p, Side = (byte)side, From = (ushort)along0, To = (ushort)along1, YFrom = runY0, YTo = runY1 });
                        }
                        runKind = kind;
                        runFrom = k;
                        runY0 = y;
                    }
                    runY1 = y;
                }
            }
            poly.FirstEdge = first;
            poly.EdgeCount = (ushort)(_edges.Count - first);
            polys[p] = poly;
        }

        // components over portals (union-find)
        if (_uf.Length < np)
            _uf = new int[Math.Max(np, _uf.Length * 2)];
        for (int i = 0; i < np; i++)
            _uf[i] = i;
        for (int p = 0; p < np; p++)
            for (int e = polys[p].FirstEdge, end = e + polys[p].EdgeCount; e < end; e++)
                if (_edges[e].Neighbor >= 0)
                    Union(p, _edges[e].Neighbor);
        var compOf = new int[np];
        int nComp = 0;
        var compIndex = new Dictionary<int, int>();
        for (int p = 0; p < np; p++)
        {
            int r = Find(p);
            if (!compIndex.TryGetValue(r, out int ci))
            {
                ci = nComp++;
                compIndex[r] = ci;
            }
            compOf[p] = ci;
        }
        var comps = new NavTileComp[nComp];
        float ox = job.Tx * job.World.Settings.TileSize, oz = job.Tz * job.World.Settings.TileSize;
        for (int p = 0; p < np; p++)
        {
            var poly = polys[p];
            poly.Comp = (ushort)compOf[p];
            polys[p] = poly;
            float a = (poly.X1 - poly.X0 + 1) * (poly.Z1 - poly.Z0 + 1) * Cs * Cs;
            var c = new Vector3(ox + (poly.X0 + poly.X1 + 1) * 0.5f * Cs, (poly.MinY + poly.MaxY) * 0.5f, oz + (poly.Z0 + poly.Z1 + 1) * 0.5f * Cs);
            ref var cc = ref comps[poly.Comp];
            cc.Center += c * a;
            cc.Area += a;
            cc.Polys++;
        }
        for (int i = 0; i < nComp; i++)
        if (comps[i].Area > 0)
            comps[i].Center /= comps[i].Area;

        // auto links
        if (t.AutoLinks && (t.JumpDistance > 0 || t.DropHeight > 0))
            GenerateLinks(t, lo, hi);
        _links.Sort(static (a, b) => a.FromPoly != b.FromPoly ? a.FromPoly.CompareTo(b.FromPoly) : 0);
        for (int i = 0, p = -1; i < _links.Count; i++)
        {
            int fp = _links[i].FromPoly;
            if (fp != p)
            {
                var poly = polys[fp];
                poly.FirstLink = i;
                polys[fp] = poly;
                p = fp;
            }
            var q = polys[fp];
            q.LinkCount++;
            polys[fp] = q;
        }

        // border lists (crossings into the neighbour tiles), sorted along each side
        var border = new int[4][];
        for (int side = 0; side < 4; side++)
        {
            int cnt = 0;
            for (int e = 0; e < _edges.Count; e++)
            if (_edges[e].Neighbor == -1 && _edges[e].Side == side)
                cnt++;
            var arr = new int[cnt];
            int k = 0;
            for (int e = 0; e < _edges.Count; e++)
            if (_edges[e].Neighbor == -1 && _edges[e].Side == side)
                arr[k++] = e;
            var edgesRef = _edges;
            Array.Sort(arr, (a, b) => edgesRef[a].From.CompareTo(edgesRef[b].From));
            border[side] = arr;
        }
        int stamp = (Interlocked.Increment(ref _stampCounter) & 0xFFFF);
        if (stamp == 0)
            stamp = Interlocked.Increment(ref _stampCounter) & 0xFFFF | 1;
        return new NavTile(job.Tx, job.Tz, t.Index, stamp, ox, oz, job.World.Settings.TileSize, Cs, N, job.InputVersion,
                           polys.ToArray(), _edges.ToArray(), _links.ToArray(), comps, border, colMap, colY, multi);
    }

    private int Find(int a)
    {
        while (_uf[a] != a)
        {
            _uf[a] = _uf[_uf[a]];
            a = _uf[a];
        }
        return a;
    }
    private void Union(int a, int b)
    {
        a = Find(a);
        b = Find(b);
        if (a != b)
        {
            if (a < b)
                _uf[b] = a;
            else
                _uf[a] = b;
        }
    }

    /// <summary>Jumps and drops from walls and ledges: probe outward from wall edges; the first landing at about the same height
    /// within <see cref="NavAgentType.JumpDistance"/> is a jump, the first lower one within reach a drop. The air between the ends
    /// must be free of solid spans (no links through walls).</summary>
    private void GenerateLinks(NavAgentType t, int lo, int hi)
    {
        _linkPairs.Clear();
        int erodeCells = (int)MathF.Ceiling(t.Radius / Cs - 1e-4f);
        float dropReach = 2 * t.Radius + 2 * Cs + 0.5f;
        int maxSteps = (int)MathF.Ceiling(MathF.Max(t.JumpDistance, dropReach) / Cs);
        int sample = Math.Max(1, (int)MathF.Round(1f / Cs));
        int limit = erodeCells + 1;   // landing cells nearer the padded edge than this are not trustworthy
        float ox = Ox + Bd * Cs, oz = Oz + Bd * Cs;
        var polys = _polys;
        for (int p = 0; p < polys.Count; p++)
        {
            var poly = polys[p];
            if (poly.Area == NavArea.Water)
                continue;   // swimmers do not leap out of the water
            int w = poly.X1 - poly.X0 + 1, start = _rectSpanStart[p];
            for (int e = poly.FirstEdge, end = e + poly.EdgeCount; e < end; e++)
            {
                var ed = _edges[e];
                if (ed.Neighbor != -2)
                    continue;
                int side = ed.Side;
                for (int a = ed.From + (ed.To - ed.From) % sample / 2; a < ed.To; a += sample)
                {
                    int rx, rz;
                    switch (side)
                    {
                        case 0:
                            rx = 0;
                            rz = a - poly.Z0;
                            break;
                        case 2:
                            rx = w - 1;
                            rz = a - poly.Z0;
                            break;
                        case 1:
                            rx = a - poly.X0;
                            rz = poly.Z1 - poly.Z0;
                            break;
                        default:
                            rx = a - poly.X0;
                            rz = 0;
                            break;
                    }
                    int sp = _rectSpans[start + rz * w + rx];
                    int gx = lo + poly.X0 + rx, gz = lo + poly.Z0 + rz;
                    float ys = Y(_cy[sp]);
                    bool haveJump = false, haveDrop = false;
                    for (int k = 1; k <= maxSteps && !(haveJump && haveDrop); k++)
                    {
                        int px = gx + Dx[side] * k, pz = gz + Dz[side] * k;
                        if (px < limit || pz < limit || px >= W - limit || pz >= W - limit)
                            break;
                        float dh = k * Cs;
                        int pc = pz * W + px;
                        for (int ti = _cFirst[pc], te = ti + _cCnt[pc]; ti < te; ti++)
                        {
                            if (_carea[ti] == NavArea.Null || _carea[ti] == NavArea.Water)
                                continue;
                            float yt = Y(_cy[ti]);
                            float dy = yt - ys;
                            if (dy > t.JumpUp || dy < -t.DropHeight)
                                continue;
                            bool isDrop = dy < -t.MaxClimb;
                            if (isDrop ? (haveDrop || dh > dropReach) : (haveJump || dh > t.JumpDistance))
                                continue;
                            bool inner = px >= lo && px < hi && pz >= lo && pz < hi;
                            int toPoly = inner ? _cpoly[ti] : -1;
                            if (inner && (toPoly < 0 || toPoly == p))
                                continue;
                            if (!isDrop && dh < Cs * 1.5f)
                                continue;                  // adjacent and level = a step the mesh refused
                            if (!isDrop && !GapBetween(gx, gz, side, k, ys, t))
                                continue;   // a jump needs a hole to cross, not just an eroded strip
                            if (!Clear(gx, gz, side, k, ys, yt, t))
                                continue;
                            long key = ((long)p << 32) | (uint)(inner ? toPoly : 0x40000000 | ((px / 4) << 12) | (pz / 4));
                            _linkPairs.TryGetValue(key, out int have);
                            if (have >= 2)
                            {
                                if (isDrop)
                                    haveDrop = true;
                                else
                                    haveJump = true;
                                continue;
                            }
                            _linkPairs[key] = have + 1;
                            var s0 = new Vector3(ox + (gx - lo + 0.5f) * Cs, ys, oz + (gz - lo + 0.5f) * Cs);
                            var s1 = new Vector3(ox + (px - lo + 0.5f) * Cs, yt, oz + (pz - lo + 0.5f) * Cs);
                            float len = Vector3.Distance(s0, s1);
                            _links.Add(new NavTileLink { FromPoly = p, ToPoly = toPoly, Start = s0, End = s1, Type = isDrop ? NavLinkType.Drop : NavLinkType.Jump, Cost = len * (isDrop ? t.DropCost : t.JumpCost) });
                            if (isDrop)
                                haveDrop = true;
                            else
                                haveJump = true;
                        }
                    }
                }
            }
        }
    }

    /// <summary>No solid span in the air an agent crosses: the columns between start and landing at the higher end's height up to
    /// its height, and the landing column above the landing floor.</summary>
    private bool Clear(int gx, int gz, int side, int k, float ys, float yt, NavAgentType t)
    {
        float top = MathF.Max(ys, yt);
        // the body's width, not a line: a gap narrower than the creature is not a way through
        int half = Math.Max(0, (int)MathF.Ceiling(t.Radius * 0.8f / Cs) - 1);
        int px = Dz[side] != 0 ? 1 : 0, pz = Dx[side] != 0 ? 1 : 0;    // perpendicular to the probe
        for (int i = 1; i <= k; i++)
            for (int o = -half; o <= half; o++)
            {
                int x = gx + Dx[side] * i + px * o, z = gz + Dz[side] * i + pz * o;
                if ((uint)x >= (uint)W || (uint)z >= (uint)W)
                    return false;
                float lo = i == k ? yt + 0.15f : top + 0.15f, hi = top + t.Height;
                for (int s = _head[z * W + x]; s != -1; s = _snext[s])
                {
                    float a = Y(_smin[s]), b = Y(_smax[s]);
                    if (i == k && MathF.Abs(b - yt) <= Ch * 2)
                        continue;          // the landing floor itself
                    if (b > lo && a < hi)
                        return false;
                }
            }
        return true;
    }

    /// <summary>A jump crosses a hole: some column between the ends has no floor within the climb of the start (a gap, a trench,
    /// a drop between two platforms). Level ground that is only eroded (next to a wall end) is not jumped — it is walked round.</summary>
    private bool GapBetween(int gx, int gz, int side, int k, float ys, NavAgentType t)
    {
        for (int i = 1; i < k; i++)
        {
            int x = gx + Dx[side] * i, z = gz + Dz[side] * i;
            float floor = float.MinValue;
            for (int s = _head[z * W + x]; s != -1; s = _snext[s])
            {
                float b = Y(_smax[s]);
                if (b <= ys + t.MaxClimb && b > floor)
                    floor = b;
            }
            if (floor < ys - t.MaxClimb)
                return true;
        }
        return false;
    }
}
