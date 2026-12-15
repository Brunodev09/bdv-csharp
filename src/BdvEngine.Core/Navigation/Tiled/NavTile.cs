// [wyrdmark-nav] One built tile of one agent type: immutable once published (any thread reads it while the next build runs).
using System.Numerics;

namespace BdvEngine.Navigation;

/// <summary>A walkable rectangle of a tile (inner-local cell coordinates, inclusive), its area, connected component, height range,
/// and its edges (portals to polygons of the same tile, crossings into the neighbour tile, walls) and the auto links leaving it.</summary>
internal struct NavTilePoly
{
    public ushort X0, Z0, X1, Z1;
    public byte Area;
    public ushort Comp;
    public float MinY, MaxY;
    /// <summary>Floor heights at the four corner cells (x0z0, x1z0, x0z1, x1z1): bilinear Y inside the rectangle.</summary>
    public float Y00, Y10, Y01, Y11;
    public int FirstEdge; public ushort EdgeCount;
    public int FirstLink; public ushort LinkCount;
}

/// <summary>A piece of a polygon side. <see cref="Neighbor"/> ≥ 0: a portal to that polygon of the tile; −1: it continues into
/// the neighbour tile across <see cref="Side"/>; −2: a wall (or a ledge). From/To: cell coordinates along the side, [From, To).</summary>
internal struct NavTileEdge
{
    public int Neighbor;
    /// <summary>The polygon this edge belongs to.</summary>
    public ushort Owner;
    public byte Side;
    public ushort From, To;
    public float YFrom, YTo;
}

/// <summary>An auto-generated jump / drop leaving a polygon (one way: the reverse is its own link from the other side).</summary>
internal struct NavTileLink
{
    public int FromPoly;
    /// <summary>The landing polygon when it is in this tile, else −1 (resolved by position in the neighbour tile).</summary>
    public int ToPoly;
    public Vector3 Start, End;
    public NavLinkType Type;
    public float Cost;
}

/// <summary>A connected component of a tile (polygons joined by walkable portals): a node of the coarse (hierarchical) graph.</summary>
internal struct NavTileComp
{
    public Vector3 Center;
    public float Area;
    public int Polys;
}

/// <summary>
/// A tile of the navigation mesh for one agent type: axis-aligned walkable rectangles (merged from the rasterised, eroded
/// walkable surface: sloped terrain stays one rectangle as long as every neighbouring cell pair is walkable and within the
/// climb), the edges between them, a column → polygon map for O(1) point queries, per-column floor heights, auto links and
/// connected components. Built on a worker (<see cref="NavWorld"/>), immutable afterwards.
/// </summary>
public sealed class NavTile
{
    public readonly int Tx, Tz, Type, Stamp;
    /// <summary>World min corner and size of the tile (the inner area; the build reads a margin around it).</summary>
    public readonly float OriginX, OriginZ, Size, Cell;
    /// <summary>Cells per side.</summary>
    public readonly int N;
    /// <summary>The input version (edits) this tile was built from.</summary>
    public readonly int InputVersion;
    internal readonly NavTilePoly[] Polys;
    internal readonly NavTileEdge[] Edges;
    internal readonly NavTileLink[] Links;
    internal readonly NavTileComp[] Comps;
    /// <summary>Per side (0 −X, 1 +Z, 2 +X, 3 −Z): edge indices of crossings into the neighbour tile, sorted by From.</summary>
    internal readonly int[][] Border;
    /// <summary>Column → polygon + 1 of its (lowest) walkable span; 0 = none.</summary>
    internal readonly ushort[] Col;
    internal readonly Half[] ColY;
    /// <summary>Columns with more than one walkable span (bridges, upper floors): every (poly, floor) of the column.</summary>
    internal readonly Dictionary<int, (ushort Poly, Half Y)[]>? Multi;

    /// <summary>Build stats: total ms, rasterisation ms (shared by the types of one cell size), columns, solid spans, triangles.</summary>
    public double BuildMs, RasterMs;
    /// <summary>The whole build of this tile's cell-size group (rasterisation + every type of the group), ms on the worker.</summary>
    public double GroupBuildMs;
    /// <summary>The same build's CPU time on its worker (ms): the work itself, independent of how busy the machine was.</summary>
    public double GroupBuildCpuMs;
    public int Triangles, SolidSpans, WalkableSpans;

    internal NavTile(int tx, int tz, int type, int stamp, float ox, float oz, float size, float cell, int n, int inputVersion,
                     NavTilePoly[] polys, NavTileEdge[] edges, NavTileLink[] links, NavTileComp[] comps, int[][] border,
                     ushort[] col, Half[] colY, Dictionary<int, (ushort, Half)[]>? multi)
    {
        Tx = tx;
        Tz = tz;
        Type = type;
        Stamp = stamp;
        OriginX = ox;
        OriginZ = oz;
        Size = size;
        Cell = cell;
        N = n;
        InputVersion = inputVersion;
        Polys = polys;
        Edges = edges;
        Links = links;
        Comps = comps;
        Border = border;
        Col = col;
        ColY = colY;
        Multi = multi;
    }

    public int PolyCount => Polys.Length;
    public int LinkCount => Links.Length;
    public int ComponentCount => Comps.Length;
    public int EdgeCount => Edges.Length;
    public long Key => NavWorld.Key(Tx, Tz);
    /// <summary>Approximate memory of the tile (bytes).</summary>
    public long Bytes => Polys.Length * 56L + Edges.Length * 20L + Links.Length * 40L + Col.Length * 4L + 200 + (Multi?.Count ?? 0) * 48L;

    public NavPolyRef Ref(int poly) => new(Tx, Tz, poly, Stamp);

    // ── geometry of a polygon (debug views, crowd walls) ──
    public void PolyRect(int poly, out float minX, out float minZ, out float maxX, out float maxZ)
    {
        ref readonly var p = ref Polys[poly];
        minX = OriginX + p.X0 * Cell;
        maxX = OriginX + (p.X1 + 1) * Cell;
        minZ = OriginZ + p.Z0 * Cell;
        maxZ = OriginZ + (p.Z1 + 1) * Cell;
    }
    public byte PolyArea(int poly) => Polys[poly].Area;
    public int PolyComponent(int poly) => Polys[poly].Comp;
    public (float Min, float Max) PolyHeight(int poly) => (Polys[poly].MinY, Polys[poly].MaxY);

    /// <summary>Floor height of polygon <paramref name="poly"/> at a world point inside it (bilinear between its corner cells).</summary>
    public float PolyY(int poly, float x, float z)
    {
        ref readonly var p = ref Polys[poly];
        float w = p.X1 - p.X0, d = p.Z1 - p.Z0;
        float u = w <= 0 ? 0 : Math.Clamp(((x - OriginX) / Cell - 0.5f - p.X0) / w, 0, 1);
        float v = d <= 0 ? 0 : Math.Clamp(((z - OriginZ) / Cell - 0.5f - p.Z0) / d, 0, 1);
        return (p.Y00 * (1 - u) + p.Y10 * u) * (1 - v) + (p.Y01 * (1 - u) + p.Y11 * u) * v;
    }

    /// <summary>Exact floor height of the polygon's column at (x, z) when it has one there (the rasterised floor), else bilinear.</summary>
    public float FloorY(int poly, float x, float z)
    {
        int cx = (int)MathF.Floor((x - OriginX) / Cell), cz = (int)MathF.Floor((z - OriginZ) / Cell);
        if ((uint)cx < (uint)N && (uint)cz < (uint)N)
        {
            int c = cz * N + cx;
            if (Col[c] == poly + 1)
                return (float)ColY[c];
            if (Multi != null && Multi.TryGetValue(c, out var list))
            foreach (var (pp, y) in list)
            if (pp == poly)
                return (float)y;
        }
        return PolyY(poly, x, z);
    }

    /// <summary>World-space ends of edge <paramref name="e"/>.</summary>
    internal void EdgeEnds(int e, out Vector3 a, out Vector3 b)
    {
        ref readonly var ed = ref Edges[e];
        float lo = ed.From * Cell, hi = ed.To * Cell;
        ref readonly var p = ref Polys[FindEdgeOwner(e)];
        switch (ed.Side)
        {
            case 0:
                {
                    float x = OriginX + p.X0 * Cell;
                    a = new(x, ed.YFrom, OriginZ + lo);
                    b = new(x, ed.YTo, OriginZ + hi);
                    break;
                }
            case 2:
                {
                    float x = OriginX + (p.X1 + 1) * Cell;
                    a = new(x, ed.YFrom, OriginZ + lo);
                    b = new(x, ed.YTo, OriginZ + hi);
                    break;
                }
            case 1:
                {
                    float z = OriginZ + (p.Z1 + 1) * Cell;
                    a = new(OriginX + lo, ed.YFrom, z);
                    b = new(OriginX + hi, ed.YTo, z);
                    break;
                }
            default:
                {
                    float z = OriginZ + p.Z0 * Cell;
                    a = new(OriginX + lo, ed.YFrom, z);
                    b = new(OriginX + hi, ed.YTo, z);
                    break;
                }
        }
    }

    /// <summary>World ends of edge <paramref name="e"/> of polygon <paramref name="poly"/> (the owner is known: no search).</summary>
    internal void EdgeEnds(int poly, int e, out Vector3 a, out Vector3 b)
    {
        ref readonly var ed = ref Edges[e];
        ref readonly var p = ref Polys[poly];
        float lo = ed.From * Cell, hi = ed.To * Cell;
        switch (ed.Side)
        {
            case 0:
                {
                    float x = OriginX + p.X0 * Cell;
                    a = new(x, ed.YFrom, OriginZ + lo);
                    b = new(x, ed.YTo, OriginZ + hi);
                    break;
                }
            case 2:
                {
                    float x = OriginX + (p.X1 + 1) * Cell;
                    a = new(x, ed.YFrom, OriginZ + lo);
                    b = new(x, ed.YTo, OriginZ + hi);
                    break;
                }
            case 1:
                {
                    float z = OriginZ + (p.Z1 + 1) * Cell;
                    a = new(OriginX + lo, ed.YFrom, z);
                    b = new(OriginX + hi, ed.YTo, z);
                    break;
                }
            default:
                {
                    float z = OriginZ + p.Z0 * Cell;
                    a = new(OriginX + lo, ed.YFrom, z);
                    b = new(OriginX + hi, ed.YTo, z);
                    break;
                }
        }
    }

    private int FindEdgeOwner(int e) => Edges[e].Owner;
    private int FindEdgeOwnerSearch(int e)
    {
        // binary search over FirstEdge (polygons' edges are stored contiguously, in polygon order)
        int lo = 0, hi = Polys.Length - 1;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) >> 1;
            if (Polys[mid].FirstEdge <= e)
                lo = mid;
            else
                hi = mid - 1;
        }
        return lo;
    }

    /// <summary>Kind of an edge for debug views: ≥ 0 portal, −1 crossing into the neighbour tile, −2 wall.</summary>
    public int EdgeKind(int e) => Edges[e].Neighbor < 0 ? Edges[e].Neighbor : 0;
    /// <summary>Edges of a polygon: [first, first + count).</summary>
    public (int First, int Count) PolyEdges(int poly) => (Polys[poly].FirstEdge, Polys[poly].EdgeCount);
    public void EdgeWorld(int poly, int e, out Vector3 a, out Vector3 b) => EdgeEnds(poly, e, out a, out b);
    /// <summary>An auto link's ends and type.</summary>
    public (Vector3 Start, Vector3 End, NavLinkType Type, int FromPoly) LinkInfo(int i) => (Links[i].Start, Links[i].End, Links[i].Type, Links[i].FromPoly);

    /// <summary>The polygon at a world point (x, z) whose floor is nearest <paramref name="y"/> within <paramref name="maxDy"/>;
    /// −1 none. O(1): the column map.</summary>
    public int PolyAt(float x, float y, float z, float maxDy, out float floorY)
    {
        floorY = 0;
        int cx = (int)MathF.Floor((x - OriginX) / Cell), cz = (int)MathF.Floor((z - OriginZ) / Cell);
        if ((uint)cx >= (uint)N || (uint)cz >= (uint)N)
            return -1;
        int c = cz * N + cx;
        if (Multi != null && Multi.TryGetValue(c, out var list))
        {
            int best = -1;
            float bd = maxDy;
            foreach (var (p, fy) in list)
            {
                float d = MathF.Abs((float)fy - y);
                if (d <= bd)
                {
                    bd = d;
                    best = p;
                    floorY = (float)fy;
                }
            }
            return best;
        }
        int v = Col[c];
        if (v == 0)
            return -1;
        float yy = (float)ColY[c];
        if (MathF.Abs(yy - y) > maxDy)
            return -1;
        floorY = yy;
        return v - 1;
    }

    /// <summary>The nearest polygon to (x, y, z) within <paramref name="radius"/> (horizontal) and <paramref name="maxDy"/>
    /// (vertical): the column map first, then rings of columns outward. −1 none; <paramref name="point"/> = the snapped point.</summary>
    public int Nearest(Vector3 p, float radius, float maxDy, out Vector3 point)
    {
        point = p;
        int q = PolyAt(p.X, p.Y, p.Z, maxDy, out float fy);
        if (q >= 0)
        {
            point = new Vector3(p.X, fy, p.Z);
            return q;
        }
        int cx = (int)MathF.Floor((p.X - OriginX) / Cell), cz = (int)MathF.Floor((p.Z - OriginZ) / Cell);
        int rings = Math.Max(1, (int)MathF.Ceiling(radius / Cell));
        int best = -1;
        float bestD = float.MaxValue;
        for (int r = 1; r <= rings; r++)
        {
            for (int dz = -r; dz <= r; dz++)
                for (int dx = -r; dx <= r; dx++)
                {
                    if (Math.Max(Math.Abs(dx), Math.Abs(dz)) != r)
                        continue;
                    int x = cx + dx, z = cz + dz;
                    if ((uint)x >= (uint)N || (uint)z >= (uint)N)
                        continue;
                    float wx = OriginX + (x + 0.5f) * Cell, wz = OriginZ + (z + 0.5f) * Cell;
                    int pp = PolyAt(wx, p.Y, wz, maxDy, out float y2);
                    if (pp < 0)
                        continue;
                    // the nearest point of that polygon (its rectangle), not just the column centre
                    PolyRect(pp, out float x0, out float z0, out float x1, out float z1);
                    float nx = Math.Clamp(p.X, x0, x1), nz = Math.Clamp(p.Z, z0, z1);
                    float d = (nx - p.X) * (nx - p.X) + (nz - p.Z) * (nz - p.Z);
                    if (d < bestD)
                    {
                        bestD = d;
                        best = pp;
                        point = new Vector3(nx, FloorY(pp, nx, nz), nz);
                    }
                }
            if (best >= 0 && MathF.Sqrt(bestD) <= r * Cell)
                break;   // nothing in a farther ring can be nearer
        }
        if (best >= 0 && bestD > radius * radius)
            return -1;
        return best;
    }
}
