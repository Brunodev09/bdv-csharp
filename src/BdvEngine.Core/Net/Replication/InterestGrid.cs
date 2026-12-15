// [net] The interest grid: a spatial hash over (x, z) that the host rebuilds every replication tick and every client's
// relevancy query reads (in parallel, read-only). Allocation-free once sized.
using System.Numerics;
using System.Runtime.CompilerServices;

namespace BdvEngine.Net;

/// <summary>
/// [net] Buckets of a uniform grid in the horizontal plane (cell size <see cref="CellSize"/>), hashed into a power-of-two
/// table: an object is in the bucket of its cell; a query visits the buckets of every cell its circle overlaps and returns the
/// objects there (hash collisions add far ones: the caller checks distances anyway). Height is ignored.
/// </summary>
public sealed class InterestGrid
{
    private readonly int _mask;
    private readonly int[] _head;
    private int[] _next = new int[256];
    private Vector3[] _pos = new Vector3[256];
    private int _count;
    private int _stamp;
    private int[] _seen = new int[256];   // query: bucket visited (by stamp), so a hash collision visits a bucket once
    public float CellSize
    {
        get;
    }

    public InterestGrid(float cellSize = 32f, int buckets = 4096)
    {
        if (cellSize <= 0)
            throw new ArgumentOutOfRangeException(nameof(cellSize));
        int n = 1;
        while (n < buckets)
            n <<= 1;
        CellSize = cellSize;
        _mask = n - 1;
        _head = new int[n];
        _seen = new int[n];
    }

    public int Count => _count;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int Bucket(int cx, int cz) => (int)(((uint)cx * 73856093u) ^ ((uint)cz * 19349663u)) & _mask;

    /// <summary>Starts a rebuild for ids 0..<paramref name="capacity"/>−1.</summary>
    public void Clear(int capacity)
    {
        Array.Fill(_head, -1);
        if (_next.Length < capacity)
        {
            Array.Resize(ref _next, Math.Max(capacity, _next.Length * 2));
            Array.Resize(ref _pos, _next.Length);
        }
        _count = 0;
    }

    /// <summary>Adds object <paramref name="id"/> (an index &lt; the capacity given to <see cref="Clear"/>).</summary>
    public void Add(int id, Vector3 p)
    {
        int b = Bucket((int)MathF.Floor(p.X / CellSize), (int)MathF.Floor(p.Z / CellSize));
        _next[id] = _head[b];
        _head[b] = id;
        _pos[id] = p;
        _count++;
    }

    /// <summary>Objects in the cells a circle overlaps, into <paramref name="result"/> (grown if needed); returns the count.
    /// Not thread-safe against itself (a visited-bucket stamp): parallel callers use <see cref="QueryInto"/>.</summary>
    public int Query(Vector3 center, float radius, ref int[] result)
    {
        _stamp++;
        return QueryInto(center, radius, ref result, _seen, _stamp);
    }

    /// <summary>Thread-safe query with the caller's own visited-bucket array (length ≥ the bucket count) and stamp.</summary>
    public int QueryInto(Vector3 center, float radius, ref int[] result, int[] seen, int stamp)
    {
        int n = 0;
        int x0 = (int)MathF.Floor((center.X - radius) / CellSize), x1 = (int)MathF.Floor((center.X + radius) / CellSize);
        int z0 = (int)MathF.Floor((center.Z - radius) / CellSize), z1 = (int)MathF.Floor((center.Z + radius) / CellSize);
        long cells = (long)(x1 - x0 + 1) * (z1 - z0 + 1);
        if (cells > _head.Length * 4L)
        {
            // a circle larger than the table: every bucket
            for (int b = 0; b < _head.Length; b++)
                n = Walk(_head[b], n, ref result);
            return n;
        }
        for (int cz = z0; cz <= z1; cz++)
            for (int cx = x0; cx <= x1; cx++)
            {
                int b = Bucket(cx, cz);
                if (seen[b] == stamp)
                    continue;
                seen[b] = stamp;
                n = Walk(_head[b], n, ref result);
            }
        return n;
    }

    private int Walk(int i, int n, ref int[] result)
    {
        for (; i >= 0; i = _next[i])
        {
            if (n == result.Length)
                Array.Resize(ref result, result.Length * 2);
            result[n++] = i;
        }
        return n;
    }

    public int BucketCount => _head.Length;
    public Vector3 PositionOf(int id) => _pos[id];
}
