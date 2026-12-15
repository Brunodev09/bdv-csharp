// [wyrdmark-terrain] The CPU half of the engine's open-world terrain (docs/native/terrain.md): the game's height generator,
// sparse 1 m edit tiles, exact thread-safe queries and the per-chunk height arrays physics heightfields are built from.
// Lives in BdvEngine.Core (no GPU): a dedicated server / Sim project uses it alone; the renderer (BdvEngine/Terrain) draws it.
using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace BdvEngine;

/// <summary>A regular grid of world samples: sample (i, j) at (<see cref="X0"/> + i·<see cref="Step"/>,
/// <see cref="Z0"/> + j·<see cref="Step"/>), 0 ≤ i &lt; <see cref="Nx"/>, 0 ≤ j &lt; <see cref="Nz"/>, row-major (j·Nx + i).
/// Positions are doubles: a generator that must match another implementation bit for bit gets exactly the coordinates it
/// would compute itself (integer metres for every grid the terrain asks for).</summary>
public readonly struct TerrainGrid
{
    public readonly double X0, Z0, Step;
    public readonly int Nx, Nz;
    public TerrainGrid(double x0, double z0, double step, int nx, int nz)
    {
        X0 = x0;
        Z0 = z0;
        Step = step;
        Nx = nx;
        Nz = nz;
    }
    public int Count => Nx * Nz;
    public double X(int i) => X0 + i * Step;
    public double Z(int j) => Z0 + j * Step;
    public override string ToString() => $"grid({X0},{Z0} step {Step} {Nx}x{Nz})";
}

/// <summary>World area that has terrain (xz, metres) and the generator's height range (bounds before any tile exists).</summary>
public readonly record struct TerrainBounds(double MinX, double MinZ, double MaxX, double MaxZ, float MinHeight, float MaxHeight)
{
    public double SizeX => MaxX - MinX;
    public double SizeZ => MaxZ - MinZ;
}

/// <summary>
/// The game's terrain generator. <b>Thread-safe, deterministic and pure</b>: the terrain calls it from several worker threads
/// at once, for any grid, in any order, and calls it again for the same points after an eviction — the same inputs must give
/// the same outputs. Edits are not the generator's business (the terrain adds them).
/// </summary>
public interface ITerrainProvider
{
    /// <summary>RGBA8 mask layers per sample (0–4): whatever the ground shading needs per point — biome weights, sea / lava /
    /// river / forest… The ground shader reads them as <c>trM0</c>…<c>trM3</c> (bilinear, seamless across LODs).</summary>
    int MaskLayers
    {
        get;
    }

    /// <summary>World area with terrain and the height range.</summary>
    TerrainBounds Bounds
    {
        get;
    }

    /// <summary>Fill <paramref name="heights"/> (metres, <c>grid.Count</c>) and — when <see cref="MaskLayers"/> &gt; 0 —
    /// <paramref name="masks"/> (<c>grid.Count · MaskLayers · 4</c> bytes, per sample its layers in order, RGBA each:
    /// offset <c>((j·Nx + i)·MaskLayers + k)·4 + channel</c>). One call per tile: a generator shares per-row work and
    /// vectorises as it likes.</summary>
    void Sample(in TerrainGrid grid, Span<float> heights, Span<byte> masks);

    /// <summary>The height of one point (exact queries away from any cached chunk; called with integer metres).</summary>
    float Height(double x, double z);
}

/// <summary>[wyrdmark-terrain] How every grid cell is split into two triangles — the surface between grid points. The heights
/// at grid points are the same either way; between them a non-planar cell differs by centimetres. Chosen per
/// <see cref="TerrainData"/> (<see cref="TerrainData.Split"/>) and honoured identically by the CPU queries, the GPU terrain
/// mesh (<c>TerrainComponent</c>) and the Jolt heightfield collider (<c>HeightfieldData</c>).</summary>
public enum CellSplit : byte
{
    /// <summary>Along (x, z)–(x + 1, z + 1): triangles where fx ≥ fz and fx &lt; fz. The engine's default (Jolt's own heightfield
    /// triangulation; MALLEUS and every game before WYRDMARK).</summary>
    Diagonal = 0,
    /// <summary>Along (x + 1, z)–(x, z + 1): triangles where fx + fz ≤ 1 and &gt; 1 — three.js <c>PlaneGeometry</c>-style index
    /// order (a, c, b), (b, c, d), what WYRDMARK's TS terrain mesh draws and its <c>TERRAIN.heightAt</c> interpolates.</summary>
    AntiDiagonal = 1,
}

/// <summary>[wyrdmark-terrain] The ONE interpolation of a cell's four corner heights every path uses (CPU queries, the physics
/// heightfield's CPU mirror, the drawn-surface mirror; the GPU vertex shader runs the same expression).</summary>
public static class TerrainCell
{
    /// <summary>Height inside a cell: corners h00 (x, z), h10 (x + 1, z), h01 (x, z + 1), h11 (x + 1, z + 1); fx, fz in [0, 1].</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float Height(CellSplit split, float h00, float h10, float h01, float h11, float fx, float fz)
    {
        if (split == CellSplit.AntiDiagonal)
            // TS terrain.ts heightAt: fx + fz ≤ 1 → a + (b − a)·fx + (c − a)·fz, else d + (c − d)(1 − fx) + (b − d)(1 − fz)
            return fx + fz <= 1f ? h00 + (h10 - h00) * fx + (h01 - h00) * fz : h11 + (h01 - h11) * (1f - fx) + (h10 - h11) * (1f - fz);
        return fx >= fz ? h00 + (h10 - h00) * fx + (h11 - h10) * fz : h00 + (h11 - h01) * fx + (h01 - h00) * fz;
    }

    /// <summary>The two triangles of a cell as corner indices (0 = (x, z), 1 = (x + 1, z), 2 = (x, z + 1), 3 = (x + 1, z + 1)),
    /// counter-clockwise seen from above (+Y): six entries.</summary>
    public static ReadOnlySpan<int> Triangles(CellSplit split) => split == CellSplit.AntiDiagonal ? AntiTris : DiagTris;
    private static readonly int[] DiagTris = { 0, 2, 3, 0, 3, 1 }, AntiTris = { 0, 2, 1, 1, 2, 3 };
}

/// <summary>An inclusive rectangle of integer 1 m grid points.</summary>
public readonly record struct TerrainRect(int X0, int Z0, int X1, int Z1)
{
    public int Width => X1 - X0 + 1;
    public int Height => Z1 - Z0 + 1;
    public bool Overlaps(double x0, double z0, double x1, double z1) => !(x1 < X0 || x0 > X1 || z1 < Z0 || z0 > Z1);
    public bool Contains(int x, int z) => x >= X0 && x <= X1 && z >= Z0 && z <= Z1;
}

/// <summary>What <see cref="TerrainData.Edited"/> reports: the rectangle that changed and, for height edits, the change of
/// every point in it (dense, row-major over <see cref="Rect"/>; 0 where nothing changed) — a renderer adds it to every copy of
/// those points it holds, at every LOD, without asking the generator again.</summary>
public sealed class TerrainEditEvent
{
    public TerrainRect Rect;
    /// <summary>Height change per point of <see cref="Rect"/> (row-major), or null for a paint-only edit.</summary>
    public float[]? HeightDiff;
    public bool Paint;
    /// <summary><see cref="TerrainEdits.Version"/> after the edit.</summary>
    public int Version;
    public float DiffAt(int x, int z) => HeightDiff == null || !Rect.Contains(x, z) ? 0f : HeightDiff[(z - Rect.Z0) * Rect.Width + (x - Rect.X0)];
}

/// <summary>How an edit changes heights (WYRDMARK's terraform modes).</summary>
public enum TerrainEditMode
{
    None, Raise, Lower, Level, Smooth, Reset
}

/// <summary>One brush stroke (<see cref="TerrainData.Edit"/>). Defaults are WYRDMARK's hoe / pickaxe: a disc with a soft rim
/// (<c>fall = min(1, (r − d) / max(0.5, 0.35 r) + 0.15)</c>).</summary>
public struct TerrainEdit
{
    public double X, Z, Radius;
    public TerrainEditMode Mode;
    /// <summary>Metres per stroke at full falloff (Raise / Lower), or the blend strength (Smooth, 0..1).</summary>
    public float Amount;
    /// <summary>Level: the target height (null = the height under the centre).</summary>
    public float? Target;
    /// <summary>Paint channel 0–3 to set toward <see cref="PaintAmount"/> (the others fade by as much), −1 = no paint.</summary>
    public int PaintChannel;
    /// <summary>Clear every paint channel.</summary>
    public bool ClearPaint;
    public float PaintAmount;
    /// <summary>Square brush (Chebyshev distance) — building foundations.</summary>
    public bool Square;
    public TerrainEdit(double x, double z, double radius, TerrainEditMode mode, float amount = 0.25f)
    {
        X = x;
        Z = z;
        Radius = radius;
        Mode = mode;
        Amount = amount;
        Target = null;
        PaintChannel = -1;
        ClearPaint = false;
        PaintAmount = 1f;
        Square = false;
    }
    public static TerrainEdit Paint(double x, double z, double radius, int channel, float amount = 1f)
        => new(x, z, radius, TerrainEditMode.None)
        {
            PaintChannel = channel,
            PaintAmount = amount
        };
}

/// <summary>
/// Sparse player edits on the 1 m grid: 32 m chunks of 32 × 32 owned points, each a height delta (metres, added to the
/// generator) and an RGBA8 paint value (tilled, paved, path…). Only touched chunks exist. Persistence is per chunk
/// (<see cref="SaveChunk"/> / <see cref="LoadChunk"/> — what a chunk store keeps beside the seed) or whole
/// (<see cref="Save(Stream)"/>). Writes happen on the main thread (<see cref="TerrainData.Edit"/>); reads are safe from any
/// thread (a reader racing an edit sees each point either before or after it).
/// </summary>
public sealed class TerrainEdits
{
    public const int Size = 32;
    private const int N = Size * Size;
    internal sealed class Chunk
    {
        public readonly int Cx, Cz;
        public readonly float[] Dh = new float[N];
        public readonly byte[] Paint = new byte[N * 4];
        public int Version;
        public Chunk(int cx, int cz)
        {
            Cx = cx;
            Cz = cz;
        }
    }
    private readonly ConcurrentDictionary<long, Chunk> _chunks = new();
    /// <summary>Bumped by every change (edits, loads, clears).</summary>
    public int Version
    {
        get; internal set;
    }
    /// <summary>Height deltas are clamped to ±this (WYRDMARK: 8 m). Infinity = no clamp.</summary>
    public float MaxDelta = float.PositiveInfinity;
    /// <summary>Paint channel set to 255 wherever a height delta is non-zero (WYRDMARK's "edited ground" = aPaint.w), −1 = none.</summary>
    public int EditedMarkChannel = -1;

    internal static long Key(int cx, int cz) => ((long)(cx + (1 << 24)) << 26) | (long)(cz + (1 << 24));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int Floor32(int v) => v >> 5;   // arithmetic shift = floor division by 32 for negatives too

    public int ChunkCount => _chunks.Count;
    public bool IsEmpty => _chunks.IsEmpty;
    /// <summary>The edited chunks (cx, cz).</summary>
    public IEnumerable<(int Cx, int Cz)> Chunks
    {
        get
        {
            foreach (var c in _chunks.Values)
                yield return (c.Cx, c.Cz);
        }
    }

    internal Chunk? Get(int cx, int cz) => _chunks.TryGetValue(Key(cx, cz), out var c) ? c : null;
    internal Chunk GetOrCreate(int cx, int cz) => _chunks.GetOrAdd(Key(cx, cz), static (k, s) => new Chunk(s.cx, s.cz), (cx, cz));
    /// <summary>True when any chunk overlaps the rectangle (renderers skip the delta lookups of untouched tiles).</summary>
    public bool Any(TerrainRect r)
    {
        if (_chunks.IsEmpty)
            return false;
        int c0 = Floor32(r.X0), c1 = Floor32(r.X1), d0 = Floor32(r.Z0), d1 = Floor32(r.Z1);
        if ((long)(c1 - c0 + 1) * (d1 - d0 + 1) > _chunks.Count)
        {
            foreach (var c in _chunks.Values)
            if (c.Cx >= c0 && c.Cx <= c1 && c.Cz >= d0 && c.Cz <= d1)
                return true;
            return false;
        }
        for (int cz = d0; cz <= d1; cz++)
        for (int cx = c0; cx <= c1; cx++)
        if (_chunks.ContainsKey(Key(cx, cz)))
            return true;
        return false;
    }

    /// <summary>Height delta at integer point (x, z).</summary>
    public float Delta(int x, int z)
    {
        if (_chunks.IsEmpty)
            return 0f;
        var c = Get(Floor32(x), Floor32(z));
        return c == null ? 0f : c.Dh[((z & 31) << 5) | (x & 31)];
    }
    /// <summary>Paint channel <paramref name="ch"/> at integer point (x, z), 0..1.</summary>
    public float Paint(int x, int z, int ch)
    {
        if (_chunks.IsEmpty)
            return 0f;
        var c = Get(Floor32(x), Floor32(z));
        return c == null ? 0f : c.Paint[(((z & 31) << 5) | (x & 31)) * 4 + ch] / 255f;
    }
    /// <summary>RGBA paint bytes at (x, z) into <paramref name="rgba"/> (4 bytes).</summary>
    public void PaintBytes(int x, int z, Span<byte> rgba)
    {
        var c = _chunks.IsEmpty ? null : Get(Floor32(x), Floor32(z));
        if (c == null)
        {
            rgba[..4].Clear();
            return;
        }
        int o = (((z & 31) << 5) | (x & 31)) * 4;
        rgba[0] = c.Paint[o];
        rgba[1] = c.Paint[o + 1];
        rgba[2] = c.Paint[o + 2];
        rgba[3] = c.Paint[o + 3];
    }
    /// <summary>The raw arrays of chunk (cx, cz) — 32 × 32 deltas and 32 × 32 × 4 paint bytes, row-major from the chunk's
    /// (−x, −z) corner — or false when it was never edited. Read-only for callers.</summary>
    public bool TryGetChunk(int cx, int cz, out ReadOnlySpan<float> dh, out ReadOnlySpan<byte> paint, out int version)
    {
        var c = Get(cx, cz);
        if (c == null)
        {
            dh = default;
            paint = default;
            version = 0;
            return false;
        }
        dh = c.Dh;
        paint = c.Paint;
        version = c.Version;
        return true;
    }

    // ── persistence: versioned binary, per chunk ────────────────────────────────────────────────────────────────────
    private const uint Magic = 0x43444554;   // "TEDC"
    /// <summary>Current chunk format (1: float32 deltas + RGBA8 paint, run-length flags).</summary>
    public const int FormatVersion = 1;
    /// <summary>Chunk (cx, cz) as bytes (null when never edited): header, deltas (omitted when all 0), paint (omitted when all 0).</summary>
    public byte[]? SaveChunk(int cx, int cz)
    {
        var c = Get(cx, cz);
        if (c == null)
            return null;
        using var ms = new MemoryStream(64 + N * 8);
        using (var bw = new BinaryWriter(ms))
            WriteChunk(bw, c);
        return ms.ToArray();
    }
    private static void WriteChunk(BinaryWriter bw, Chunk c)
    {
        bool anyH = false, anyP = false;
        foreach (var v in c.Dh)
        if (v != 0)
        {
            anyH = true;
            break;
        }
        foreach (var v in c.Paint)
        if (v != 0)
        {
            anyP = true;
            break;
        }
        bw.Write(Magic);
        bw.Write((ushort)FormatVersion);
        bw.Write(c.Cx);
        bw.Write(c.Cz);
        bw.Write((byte)((anyH ? 1 : 0) | (anyP ? 2 : 0)));
        if (anyH)
        foreach (var v in c.Dh)
            bw.Write(v);
        if (anyP)
            bw.Write(c.Paint);
    }
    /// <summary>Migration hook: called for chunk data of an older <see cref="FormatVersion"/> (none exist yet).</summary>
    public Func<int, byte[], byte[]>? Migrate;
    /// <summary>Replace chunk (cx, cz) with saved bytes (the data's own cx/cz win when they differ). Raises nothing: call
    /// <see cref="TerrainData.EditsLoaded"/> after a batch of loads so renderers and caches refresh.</summary>
    public bool LoadChunk(ReadOnlySpan<byte> data)
    {
        using var ms = new MemoryStream(data.ToArray());
        using var br = new BinaryReader(ms);
        return ReadChunk(br);
    }
    private bool ReadChunk(BinaryReader br)
    {
        if (br.ReadUInt32() != Magic)
            return false;
        int ver = br.ReadUInt16();
        if (ver != FormatVersion)
        {
            if (Migrate == null)
                return false;
        }
        int cx = br.ReadInt32(), cz = br.ReadInt32();
        int flags = br.ReadByte();
        var c = new Chunk(cx, cz);
        if ((flags & 1) != 0)
        for (int i = 0; i < N; i++)
            c.Dh[i] = br.ReadSingle();
        if ((flags & 2) != 0)
        {
            var p = br.ReadBytes(N * 4);
            p.CopyTo(c.Paint, 0);
        }
        c.Version = ++Version;
        _chunks[Key(cx, cz)] = c;
        return true;
    }
    /// <summary>Every edited chunk into <paramref name="s"/> (count + chunks).</summary>
    public void Save(Stream s)
    {
        using var bw = new BinaryWriter(s, System.Text.Encoding.UTF8, leaveOpen: true);
        var list = _chunks.Values.OrderBy(c => c.Cz).ThenBy(c => c.Cx).ToList();
        bw.Write(list.Count);
        foreach (var c in list)
            WriteChunk(bw, c);
    }
    /// <summary>Replace every edit with the ones saved in <paramref name="s"/>. Call <see cref="TerrainData.EditsLoaded"/> after.</summary>
    public int Load(Stream s)
    {
        _chunks.Clear();
        using var br = new BinaryReader(s, System.Text.Encoding.UTF8, leaveOpen: true);
        int n = br.ReadInt32(), ok = 0;
        for (int i = 0; i < n; i++)
        if (ReadChunk(br))
            ok++;
        Version++;
        return ok;
    }
    internal void ClearAll()
    {
        _chunks.Clear();
        Version++;
    }
}

/// <summary>
/// The terrain's CPU side: the game's <see cref="ITerrainProvider"/> plus the sparse <see cref="TerrainEdits"/>. It answers
/// exact height / normal queries from any thread (<see cref="HeightAt"/> matches the rendered 1 m triangles: each cell is
/// split along the diagonal <see cref="Split"/> chooses, like the GPU grid and the physics chunks built from it), serves per-chunk height arrays for physics
/// heightfields (<see cref="Chunk"/> + <see cref="ChunkChanged"/>), applies brush strokes (<see cref="Edit"/>) and tells
/// renderers what changed (<see cref="Edited"/>). No GPU: a dedicated server keeps one for its physics.
/// </summary>
public sealed class TerrainData
{
    public readonly ITerrainProvider Provider;
    public readonly TerrainEdits Edits = new();
    /// <summary>[wyrdmark-terrain] How each 1 m cell is split into triangles (default <see cref="CellSplit.Diagonal"/>). Set it
    /// when the terrain is created (<c>new TerrainData(gen) { Split = CellSplit.AntiDiagonal }</c>); the renderer and the
    /// heightfield colliders built from this terrain (<see cref="HeightfieldSplit"/>) follow it.</summary>
    public CellSplit Split
    {
        get; init;
    }
    /// <summary>Points per chunk side (owned): 32 — 33 × 33 corner heights per chunk.</summary>
    public const int ChunkSize = TerrainEdits.Size;
    public const int ChunkVerts = ChunkSize + 1;

    /// <summary>One 32 m chunk's 33 × 33 heights at 1 m (row-major from (cx·32, cz·32)), edits included — a physics
    /// heightfield's data. Immutable: an edit publishes a new instance (readers keep a consistent one).</summary>
    public sealed class ChunkHeights
    {
        public readonly int Cx, Cz;
        public readonly float[] H;
        public readonly int Version;
        internal long LastUse;
        public float Min, Max;
        internal ChunkHeights(int cx, int cz, float[] h, int version)
        {
            Cx = cx;
            Cz = cz;
            H = h;
            Version = version;
            Bound();
        }
        private void Bound()
        {
            float lo = float.MaxValue, hi = float.MinValue;
            foreach (var v in H)
            {
                if (v < lo)
                    lo = v;
                if (v > hi)
                    hi = v;
            }
            Min = lo;
            Max = hi;
        }
        public float At(int i, int j) => H[j * ChunkVerts + i];
    }
    private readonly ConcurrentDictionary<long, ChunkHeights> _chunks = new();
    private long _clock;
    /// <summary>Cached chunks kept for queries / physics (least recently used beyond it are dropped).</summary>
    public int ChunkCacheLimit = 4096;

    /// <summary>After a stroke or a load: the area and the per-point height change (main thread).</summary>
    public event Action<TerrainEditEvent>? Edited;
    /// <summary>A cached chunk's heights changed (cx, cz) — physics rebuilds that heightfield.</summary>
    public event Action<int, int>? ChunkChanged;
    /// <summary>Stats: chunks generated for queries, single-point generator calls.</summary>
    public long ChunksBuilt, PointQueries;

    public TerrainData(ITerrainProvider provider)
    {
        Provider = provider;
    }

    public int MaskLayers => Provider.MaskLayers;
    public TerrainBounds Bounds => Provider.Bounds;

    // ── point queries ───────────────────────────────────────────────────────────────────────────────────────────────
    /// <summary>The height at integer point (x, z): generator + edit delta (a cached chunk when there is one).</summary>
    public float GridHeight(int x, int z)
    {
        int cx = x >> 5, cz = z >> 5;
        if (_chunks.TryGetValue(TerrainEdits.Key(cx, cz), out var c))
        {
            c.LastUse = _clock;
            return c.H[(z - cz * ChunkSize) * ChunkVerts + (x - cx * ChunkSize)];
        }
        Interlocked.Increment(ref PointQueries);
        return Provider.Height(x, z) + Edits.Delta(x, z);
    }

    /// <summary>The split to give the physics heightfields built from <see cref="Chunk"/> (= <see cref="Split"/>).</summary>
    public CellSplit HeightfieldSplit => Split;

    /// <summary>Exact ground height at (x, z) on the 1 m triangulation the renderer draws at full detail (edits included;
    /// cells split by <see cref="Split"/>). Thread-safe.</summary>
    public float HeightAt(double x, double z)
    {
        int ix = (int)Math.Floor(x), iz = (int)Math.Floor(z);
        float fx = (float)(x - ix), fz = (float)(z - iz);
        int cx = ix >> 5, cz = iz >> 5;
        float a, b, c, d;
        // the four corners: one chunk lookup when the cell is inside a cached chunk (its 33rd row / column is the neighbour's 0th)
        if (_chunks.TryGetValue(TerrainEdits.Key(cx, cz), out var ch))
        {
            ch.LastUse = _clock;
            int li = ix - cx * ChunkSize, lj = iz - cz * ChunkSize, o = lj * ChunkVerts + li;
            a = ch.H[o];
            b = ch.H[o + 1];
            c = ch.H[o + ChunkVerts];
            d = ch.H[o + ChunkVerts + 1];
        }
        else
        {
            a = GridHeight(ix, iz);
            b = GridHeight(ix + 1, iz);
            c = GridHeight(ix, iz + 1);
            d = GridHeight(ix + 1, iz + 1);
        }
        return TerrainCell.Height(Split, a, b, c, d, fx, fz);   // [wyrdmark-terrain] the cell split of this terrain
    }

    /// <summary>Surface normal at (x, z) (central differences over ±0.5 m of <see cref="HeightAt"/>). Thread-safe.</summary>
    public Vector3 NormalAt(double x, double z)
    {
        const double e = 0.5;
        float hx = HeightAt(x - e, z) - HeightAt(x + e, z), hz = HeightAt(x, z - e) - HeightAt(x, z + e);
        return Vector3.Normalize(new Vector3(hx, (float)(2 * e), hz));
    }

    /// <summary>First hit of a ray with the ground (the exact 1 m surface): marches <paramref name="step"/> m at a time,
    /// then bisects to 1 mm. Thread-safe (third-person camera collision, picking, placement, projectiles).</summary>
    public bool Raycast(Vector3 origin, Vector3 dir, float maxDist, out Vector3 hit, float step = 0.5f)
    {
        hit = default;
        float len = dir.Length();
        if (len < 1e-8f)
            return false;
        dir /= len;
        float prevT = 0, prevD = origin.Y - HeightAt(origin.X, origin.Z);
        if (prevD <= 0)
        {
            hit = origin;
            return true;
        }
        for (float t = step; ; t += step)
        {
            if (t > maxDist)
                t = maxDist;
            var p = origin + dir * t;
            float d = p.Y - HeightAt(p.X, p.Z);
            if (d <= 0)
            {
                float a = prevT, b = t;
                for (int i = 0; i < 24 && b - a > 1e-3f; i++)
                {
                    float m = (a + b) * 0.5f;
                    var q = origin + dir * m;
                    if (q.Y - HeightAt(q.X, q.Z) > 0)
                        a = m;
                    else
                        b = m;
                }
                hit = origin + dir * b;
                return true;
            }
            if (t >= maxDist)
                return false;
            prevT = t;
            prevD = d;
        }
    }

    /// <summary>Slope in degrees at (x, z).</summary>
    public float SlopeAt(double x, double z) => MathF.Acos(Math.Clamp(NormalAt(x, z).Y, -1f, 1f)) * (180f / MathF.PI);

    /// <summary>Paint channel at the nearest 1 m point (0..1).</summary>
    public float PaintAt(double x, double z, int channel) => Edits.Paint((int)Math.Round(x), (int)Math.Round(z), channel);

    /// <summary>Mask layer values at (x, z) from the generator (nearest point; 0..1 per channel) — e.g. the biome under the
    /// player. <paramref name="rgba"/> takes MaskLayers × 4 values.</summary>
    public void MasksAt(double x, double z, Span<float> rgba)
    {
        int k = MaskLayers;
        if (k == 0)
            return;
        Span<float> h = stackalloc float[1];
        Span<byte> m = stackalloc byte[16];
        Provider.Sample(new TerrainGrid(Math.Round(x), Math.Round(z), 1, 1, 1), h, m[..(k * 4)]);
        for (int i = 0; i < k * 4 && i < rgba.Length; i++)
            rgba[i] = m[i] / 255f;
    }

    // ── chunks for physics and caching ─────────────────────────────────────────────────────────────────────────────
    /// <summary>Chunk (cx, cz)'s heights (33 × 33 at 1 m, edits included), generated on the calling thread the first time
    /// and cached. Thread-safe.</summary>
    public ChunkHeights Chunk(int cx, int cz)
    {
        long k = TerrainEdits.Key(cx, cz);
        if (_chunks.TryGetValue(k, out var c))
        {
            c.LastUse = _clock;
            return c;
        }
        c = BuildChunk(cx, cz);
        c = _chunks.GetOrAdd(k, c);
        c.LastUse = _clock;
        if (_chunks.Count > ChunkCacheLimit + 256)
            Trim();
        return c;
    }
    /// <summary>True when chunk (cx, cz) is cached (no generation needed).</summary>
    public bool HasChunk(int cx, int cz) => _chunks.ContainsKey(TerrainEdits.Key(cx, cz));
    /// <summary>Make the chunks around (x, z) within radius r exist (teleports, spawns), on the calling thread — or in parallel
    /// on the thread pool with <paramref name="parallel"/>.</summary>
    public void EnsureChunks(double x, double z, double r, bool parallel = true)
    {
        int c0 = (int)Math.Floor((x - r) / ChunkSize), c1 = (int)Math.Floor((x + r) / ChunkSize);
        int d0 = (int)Math.Floor((z - r) / ChunkSize), d1 = (int)Math.Floor((z + r) / ChunkSize);
        int w = c1 - c0 + 1, n = w * (d1 - d0 + 1);
        if (parallel && n > 2)
            Parallel.For(0, n, i => Chunk(c0 + i % w, d0 + i / w));
        else
        for (int i = 0; i < n; i++)
            Chunk(c0 + i % w, d0 + i / w);
    }
    private ChunkHeights BuildChunk(int cx, int cz)
    {
        var h = new float[ChunkVerts * ChunkVerts];
        var grid = new TerrainGrid(cx * ChunkSize, cz * ChunkSize, 1, ChunkVerts, ChunkVerts);
        SampleHeights(grid, h);
        Interlocked.Increment(ref ChunksBuilt);
        return new ChunkHeights(cx, cz, h, Edits.Version);
    }
    private void Trim()
    {
        lock (_chunks)
        {
            if (_chunks.Count <= ChunkCacheLimit)
                return;
            var all = _chunks.Values.OrderBy(c => c.LastUse).Take(_chunks.Count - ChunkCacheLimit).ToList();
            foreach (var c in all)
                _chunks.TryRemove(TerrainEdits.Key(c.Cx, c.Cz), out _);
        }
    }
    /// <summary>Advance the LRU clock (the renderer calls it once a frame; queries stamp the chunks they read).</summary>
    public void Tick() => _clock++;
    public int CachedChunks => _chunks.Count;

    // ── sampling for renderers (generator + edits) ─────────────────────────────────────────────────────────────────
    private readonly ThreadLocal<byte[]> _scratchMasks = new(() => Array.Empty<byte>());
    /// <summary>Heights of a grid, edits included (any thread).</summary>
    public void SampleHeights(in TerrainGrid g, Span<float> heights)
    {
        int k = MaskLayers;
        if (k == 0)
            Provider.Sample(g, heights, Span<byte>.Empty);
        else
        {
            var m = _scratchMasks.Value!;
            if (m.Length < g.Count * k * 4)
                _scratchMasks.Value = m = new byte[g.Count * k * 4];
            Provider.Sample(g, heights, m.AsSpan(0, g.Count * k * 4));
        }
        AddEdits(g, heights);
    }
    /// <summary>Heights and masks of a grid, edits included (any thread).</summary>
    public void Sample(in TerrainGrid g, Span<float> heights, Span<byte> masks)
    {
        Provider.Sample(g, heights, masks);
        AddEdits(g, heights);
    }
    /// <summary>Add the edit deltas to a grid's heights (only at its integer points).</summary>
    public void AddEdits(in TerrainGrid g, Span<float> heights)
    {
        if (Edits.IsEmpty)
            return;
        int x0 = (int)Math.Floor(g.X0), z0 = (int)Math.Floor(g.Z0);
        int x1 = (int)Math.Ceiling(g.X(g.Nx - 1)), z1 = (int)Math.Ceiling(g.Z(g.Nz - 1));
        if (!Edits.Any(new TerrainRect(x0, z0, x1, z1)))
            return;
        for (int j = 0; j < g.Nz; j++)
        {
            double z = g.Z(j);
            int iz = (int)z;
            if (iz != z)
                continue;
            for (int i = 0; i < g.Nx; i++)
            {
                double x = g.X(i);
                int ix = (int)x;
                if (ix != x)
                    continue;
                float d = Edits.Delta(ix, iz);
                if (d != 0)
                    heights[j * g.Nx + i] += d;
            }
        }
    }

    // ── edits ──────────────────────────────────────────────────────────────────────────────────────────────────────
    private float[] _smooth = Array.Empty<float>();
    /// <summary>
    /// Apply one brush stroke (main thread): height mode + optional paint, WYRDMARK semantics (raise / lower by
    /// <c>Amount · fall</c>, level toward <c>Target</c> by <c>min(1, 1.2 · fall)</c>, smooth = 3 × 3 mean blended by
    /// <c>0.6 · fall</c>, reset = back to the generator; deltas clamped to ±<see cref="TerrainEdits.MaxDelta"/>; paint sets its
    /// channel toward <c>PaintAmount · min(1, 1.5 · fall)</c> and fades the others by as much). Updates the cached chunks,
    /// raises <see cref="ChunkChanged"/> per chunk and <see cref="Edited"/> once. Returns the number of points changed.
    /// </summary>
    public int Edit(in TerrainEdit e)
    {
        double r = Math.Max(0.01, e.Radius);
        int x0 = (int)Math.Floor(e.X - r - 1), x1 = (int)Math.Ceiling(e.X + r + 1), z0 = (int)Math.Floor(e.Z - r - 1), z1 = (int)Math.Ceiling(e.Z + r + 1);
        var rect = new TerrainRect(x0, z0, x1, z1);
        int w = rect.Width, hgt = rect.Height;
        float[]? diff = e.Mode != TerrainEditMode.None ? new float[w * hgt] : null;
        bool paint = e.ClearPaint || e.PaintChannel >= 0;
        // smooth reads the heights before the stroke (with a 1-point margin)
        if (e.Mode == TerrainEditMode.Smooth)
        {
            int sw = w + 2, sh = hgt + 2;
            if (_smooth.Length < sw * sh)
                _smooth = new float[sw * sh];
            for (int j = 0; j < sh; j++)
            for (int i = 0; i < sw; i++)
                _smooth[j * sw + i] = GridHeight(x0 - 1 + i, z0 - 1 + j);
        }
        float target = e.Target ?? (e.Mode == TerrainEditMode.Level ? HeightAt(e.X, e.Z) : 0f);
        int changed = 0;
        var max = Edits.MaxDelta;
        for (int iz = z0; iz <= z1; iz++)
        for (int ix = x0; ix <= x1; ix++)
        {
            double d = e.Square ? Math.Max(Math.Abs(ix - e.X), Math.Abs(iz - e.Z)) : Math.Sqrt((ix - e.X) * (ix - e.X) + (iz - e.Z) * (iz - e.Z));
            if (d > r)
                continue;
            float fall = (float)Math.Min(1.0, (r - d) / Math.Max(0.5, r * 0.35) + 0.15);
            var c = Edits.GetOrCreate(ix >> 5, iz >> 5);
            int li = ((iz & 31) << 5) | (ix & 31);
            bool touched = false;
            if (diff != null)
            {
                float cur = GridHeight(ix, iz), dh = c.Dh[li], baseH = cur - dh, h = cur;
                switch (e.Mode)
                {
                    case TerrainEditMode.Raise:
                        h += e.Amount * fall;
                        break;
                    case TerrainEditMode.Lower:
                        h -= e.Amount * fall;
                        break;
                    case TerrainEditMode.Level:
                        h += (target - h) * MathF.Min(1f, fall * 1.2f);
                        break;
                    case TerrainEditMode.Smooth:
                        {
                            int sw = w + 2, o = (iz - z0 + 1) * sw + (ix - x0 + 1);
                            float s = 0;
                            for (int dz = -1; dz <= 1; dz++)
                            for (int dx = -1; dx <= 1; dx++)
                                s += _smooth[o + dz * sw + dx];
                            h += (s / 9f - h) * Math.Clamp(e.Amount <= 0 ? 0.6f : e.Amount, 0f, 1f) * fall;
                            break;
                        }
                    case TerrainEditMode.Reset:
                        h = baseH;
                        break;
                }
                float nd = Math.Clamp(h - baseH, -max, max);
                if (nd != dh)
                {
                    c.Dh[li] = nd;
                    diff[(iz - z0) * w + (ix - x0)] = nd - dh;
                    changed++;
                    touched = true;
                    if (Edits.EditedMarkChannel >= 0)
                    {
                        c.Paint[li * 4 + Edits.EditedMarkChannel] = nd != 0 ? (byte)255 : (byte)0;
                        paint = true;
                    }
                }
            }
            if (e.ClearPaint)
            {
                for (int ch = 0; ch < 4; ch++)
                if (ch != Edits.EditedMarkChannel)
                    c.Paint[li * 4 + ch] = 0;
                changed++;
                touched = true;
            }
            else if (e.PaintChannel is >= 0 and < 4)
            {
                float v = e.PaintAmount * MathF.Min(1f, fall * 1.5f);
                for (int ch = 0; ch < 4; ch++)
                {
                    if (ch == Edits.EditedMarkChannel)
                        continue;
                    int o = li * 4 + ch;
                    float cur = c.Paint[o] / 255f;
                    float nv = ch == e.PaintChannel ? MathF.Max(cur, v) : MathF.Max(0f, cur - v);
                    c.Paint[o] = (byte)Math.Clamp((int)MathF.Round(nv * 255f), 0, 255);
                }
                changed++;
                touched = true;
            }
            if (touched)
                c.Version = Edits.Version + 1;
        }
        if (changed == 0)
            return 0;
        Edits.Version++;
        Publish(rect, diff, paint);
        return changed;
    }

    /// <summary>Low-level stroke: <paramref name="fn"/> gets every point of <paramref name="rect"/> with its current delta and
    /// paint (RGBA bytes) to edit in place; returns true when it changed something.</summary>
    public delegate bool PointEdit(int x, int z, ref float delta, Span<byte> paint);
    public int Modify(TerrainRect rect, PointEdit fn)
    {
        int w = rect.Width;
        var diff = new float[w * rect.Height];
        int changed = 0;
        bool anyH = false;
        for (int iz = rect.Z0; iz <= rect.Z1; iz++)
        for (int ix = rect.X0; ix <= rect.X1; ix++)
        {
            var c = Edits.GetOrCreate(ix >> 5, iz >> 5);
            int li = ((iz & 31) << 5) | (ix & 31);
            float dh = c.Dh[li], nd = dh;
            if (!fn(ix, iz, ref nd, c.Paint.AsSpan(li * 4, 4)))
                continue;
            nd = Math.Clamp(nd, -Edits.MaxDelta, Edits.MaxDelta);
            if (nd != dh)
            {
                c.Dh[li] = nd;
                diff[(iz - rect.Z0) * w + (ix - rect.X0)] = nd - dh;
                anyH = true;
            }
            c.Version = Edits.Version + 1;
            changed++;
        }
        if (changed == 0)
            return 0;
        Edits.Version++;
        Publish(rect, anyH ? diff : null, true);
        return changed;
    }

    /// <summary>Drop every edit (back to the generator).</summary>
    public void ClearEdits()
    {
        Edits.ClearAll();
        EditsLoaded();
    }

    /// <summary>After <see cref="TerrainEdits.Load(Stream)"/> / <see cref="TerrainEdits.LoadChunk"/>: drop the cached chunks
    /// and tell renderers to rebuild everything (<see cref="Edited"/> with a whole-world rectangle, no diff).</summary>
    public void EditsLoaded()
    {
        var keys = _chunks.Keys.ToList();
        _chunks.Clear();
        foreach (var k in keys)
            ChunkChanged?.Invoke((int)((k >> 26) - (1 << 24)), (int)((k & ((1L << 26) - 1)) - (1 << 24)));
        Edited?.Invoke(new TerrainEditEvent { Rect = new TerrainRect(int.MinValue / 4, int.MinValue / 4, int.MaxValue / 4, int.MaxValue / 4), HeightDiff = null, Paint = true, Version = Edits.Version });
    }

    private void Publish(TerrainRect rect, float[]? diff, bool paint)
    {
        if (diff != null)
        {
            // cached chunks: a new array with the change (readers keep the instance they hold)
            int c0 = (rect.X0 - 1) >> 5, c1 = rect.X1 >> 5, d0 = (rect.Z0 - 1) >> 5, d1 = rect.Z1 >> 5;
            for (int cz = d0; cz <= d1; cz++)
            for (int cx = c0; cx <= c1; cx++)
            {
                long k = TerrainEdits.Key(cx, cz);
                if (!_chunks.TryGetValue(k, out var old))
                    continue;
                float[]? h = null;
                for (int j = 0; j < ChunkVerts; j++)
                {
                    int z = cz * ChunkSize + j;
                    if (z < rect.Z0 || z > rect.Z1)
                        continue;
                    for (int i = 0; i < ChunkVerts; i++)
                    {
                        int x = cx * ChunkSize + i;
                        if (x < rect.X0 || x > rect.X1)
                            continue;
                        float dv = diff[(z - rect.Z0) * rect.Width + (x - rect.X0)];
                        if (dv == 0)
                            continue;
                        h ??= (float[])old.H.Clone();
                        h[j * ChunkVerts + i] += dv;
                    }
                }
                if (h == null)
                    continue;
                _chunks[k] = new ChunkHeights(cx, cz, h, Edits.Version) { LastUse = old.LastUse };
                ChunkChanged?.Invoke(cx, cz);
            }
        }
        Edited?.Invoke(new TerrainEditEvent { Rect = rect, HeightDiff = diff, Paint = paint, Version = Edits.Version });
    }
}
