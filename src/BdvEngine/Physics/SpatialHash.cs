using System.Numerics;

namespace BdvEngine;

/// <summary>Which broadphase list a registered collider currently lives in.</summary>
internal enum BroadphaseSlot : byte
{
    None,
    /// <summary>Registered, but its owner's transform hasn't been baked since it changed — so its
    /// bounds can't be trusted yet. Tested live, like a dynamic collider, until it settles.</summary>
    Pending,
    /// <summary>Static and indexed in the hash grid with cached bounds.</summary>
    Grid,
    /// <summary>Static but too big for the grid (terrain, a huge floor). Tested every query
    /// against cached bounds; there are only ever a handful.</summary>
    Large,
    /// <summary>Dynamic or recently moved: tested every query with live bounds.</summary>
    Live,
}

/// <summary>Inclusive integer cell range an AABB covers.</summary>
internal struct CellRange
{
    public int X0, Y0, Z0, X1, Y1, Z1;

    public readonly long Count
        => (long)(X1 - X0 + 1) * (Y1 - Y0 + 1) * (Z1 - Z0 + 1);
}

/// <summary>
/// Uniform 3D grid keyed by a hash of the cell coordinates — so it is unbounded and sparse, and only
/// cells that hold something cost memory. Each static collider is listed in every cell its AABB
/// touches; queries visit only the cells they reach and dedupe with a per-query stamp.
///
/// <para>A hash grid rather than a BVH because level geometry is roughly uniform in size, updates
/// (a door moving, a level streaming in) are O(cells) instead of a refit, and a ray walk through it
/// is a textbook DDA that stops as soon as the nearest hit is behind the next cell.</para>
/// </summary>
internal sealed class SpatialHash
{
    private readonly Dictionary<long, List<Collider>> _cells = new();
    private readonly Stack<List<Collider>> _pool = new();

    public float CellSize { get; private set; } = 4f;
    public float InvCellSize { get; private set; } = 0.25f;

    /// <summary>Union of everything ever inserted since the last reset. Rays are clipped to it, so
    /// a long ray through empty sky costs nothing. Only grows on removal — conservative is fine.</summary>
    public Bounds Extent
    {
        get; private set;
    }
    public bool HasExtent
    {
        get; private set;
    }

    public int CellCount => _cells.Count;

    public void Reset(float cellSize)
    {
        foreach (var list in _cells.Values)
        {
            list.Clear();
            _pool.Push(list);
        }
        _cells.Clear();
        CellSize = MathF.Max(cellSize, 1e-3f);
        InvCellSize = 1f / CellSize;
        HasExtent = false;
        Extent = default;
    }

    /// <summary>Cells an AABB touches, padded by a hair so a box whose face lies exactly on a cell
    /// boundary is listed on both sides — rounding in the ray walk can then never step past it.</summary>
    public CellRange RangeOf(in Bounds b)
    {
        float eps = CellSize * 1e-4f + 1e-5f;
        return new CellRange
        {
            X0 = Cell(b.Min.X - eps),
            Y0 = Cell(b.Min.Y - eps),
            Z0 = Cell(b.Min.Z - eps),
            X1 = Cell(b.Max.X + eps),
            Y1 = Cell(b.Max.Y + eps),
            Z1 = Cell(b.Max.Z + eps),
        };
    }

    public int Cell(float v)
    {
        float f = MathF.Floor(v * InvCellSize);
        if (float.IsNaN(f))
            return 0;
        // Clamp well inside the 21 bits a key component gets. Anything beyond is degenerate
        // geometry anyway and goes to the Large list via its cell count.
        if (f > 1_000_000f)
            return 1_000_000;
        if (f < -1_000_000f)
            return -1_000_000;
        return (int)f;
    }

    public static long Key(int x, int y, int z)
        => ((long)(x & 0x1FFFFF) << 42) | ((long)(y & 0x1FFFFF) << 21) | (long)(z & 0x1FFFFF);

    public List<Collider>? Get(int x, int y, int z)
        => _cells.TryGetValue(Key(x, y, z), out var list) ? list : null;

    public void Insert(Collider c, in CellRange r)
    {
        c.Cells = r;
        for (int x = r.X0; x <= r.X1; x++)
            for (int y = r.Y0; y <= r.Y1; y++)
                for (int z = r.Z0; z <= r.Z1; z++)
                {
                    long k = Key(x, y, z);
                    if (!_cells.TryGetValue(k, out var list))
                    {
                        list = _pool.Count > 0 ? _pool.Pop() : new List<Collider>(4);
                        _cells[k] = list;
                    }
                    list.Add(c);
                }

        var b = c.CachedBounds;
        Extent = HasExtent ? Extent.Union(b) : b;
        HasExtent = true;
    }

    public void Remove(Collider c)
    {
        var r = c.Cells;
        for (int x = r.X0; x <= r.X1; x++)
            for (int y = r.Y0; y <= r.Y1; y++)
                for (int z = r.Z0; z <= r.Z1; z++)
                {
                    long k = Key(x, y, z);
                    if (!_cells.TryGetValue(k, out var list))
                        continue;
                    for (int i = 0; i < list.Count; i++)
                    {
                        if (!ReferenceEquals(list[i], c))
                            continue;
                        // Order inside a cell is irrelevant: results are sorted by registration order.
                        list[i] = list[^1];
                        list.RemoveAt(list.Count - 1);
                        break;
                    }
                    if (list.Count == 0)
                    {
                        _cells.Remove(k);
                        _pool.Push(list);
                    }
                }
    }

    /// <summary>Clip a ray to <see cref="Extent"/>. Returns the parametric range inside it.</summary>
    public bool ClipRay(Vector3 o, Vector3 d, float maxT, out float t0, out float t1)
    {
        t0 = 0f;
        t1 = maxT;
        if (!HasExtent)
            return false;
        float eps = CellSize * 1e-3f;
        var mn = Extent.Min - new Vector3(eps);
        var mx = Extent.Max + new Vector3(eps);
        return Slab(o.X, d.X, mn.X, mx.X, ref t0, ref t1)
            && Slab(o.Y, d.Y, mn.Y, mx.Y, ref t0, ref t1)
            && Slab(o.Z, d.Z, mn.Z, mx.Z, ref t0, ref t1);

        static bool Slab(float o, float d, float mn, float mx, ref float t0, ref float t1)
        {
            if (MathF.Abs(d) < 1e-12f)
                return o >= mn && o <= mx;
            float inv = 1f / d;
            float a = (mn - o) * inv, b = (mx - o) * inv;
            if (a > b)
                (a, b) = (b, a);
            if (a > t0)
                t0 = a;
            if (b < t1)
                t1 = b;
            return t0 <= t1;
        }
    }
}
