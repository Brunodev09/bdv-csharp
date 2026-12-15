// [wyrdmark-netzones] Replicated record sections: what one zone holds of one kind of persistent world data, changed only by
// deterministic operations the host puts in one order (so every peer that applies the same ops holds the same bytes), and
// written in a canonical binary form that IS the ChunkStore section (saves, resyncs and digests are the same bytes).
// Built in: keyed records (pieces, containers, drops), bit sets (removed / picked vegetation), terrain edit tiles (E2's
// TerrainEdits chunk format). Games add their own by subclassing NetSection. Doc: docs/native/netzones.md §4.
using System.Buffers.Binary;
using BdvEngine.Streaming;

namespace BdvEngine.Net;

/// <summary>
/// [wyrdmark-netzones] One section of one zone. Contract:
/// <list type="bullet">
/// <item><see cref="Apply"/> is deterministic and atomic: it validates the whole op first and changes nothing when it returns
/// false (the host then rejects the op; a client never gets it).</item>
/// <item><see cref="Write"/> is canonical: equal contents give equal bytes (sorted keys, no hash-order iteration). These bytes
/// are what <see cref="ChunkStore"/> stores and what a zone resync sends; <see cref="Read"/> restores them exactly.</item>
/// <item><see cref="CopyTo"/> makes an independent copy (a client's speculative state: confirmed + its own pending ops).</item>
/// </list>
/// </summary>
public abstract class NetSection
{
    /// <summary>The zone (set before the section is used).</summary>
    public int Zx
    {
        get; internal set;
    }
    public int Zz
    {
        get; internal set;
    }
    /// <summary>The zone's edge (m).</summary>
    public float ZoneSize
    {
        get; internal set;
    }
    public abstract bool Apply(ref NetReader op);
    public abstract void Write(ChunkWriter w);
    public abstract void Read(ref ChunkReader r);
    public abstract bool IsEmpty
    {
        get;
    }
    public abstract void Clear();
    public abstract void CopyTo(NetSection into);
    internal void Place(int zx, int zz, float size)
    {
        Zx = zx;
        Zz = zz;
        ZoneSize = size;
    }
}

/// <summary>
/// [wyrdmark-netzones] Keyed records: <c>u64 key → bytes</c> (building pieces, containers, drops, signs, tombstones). Ops:
/// <code>
/// Put(key, value)            set (replace)                                 always valid
/// Delete(key)                remove if present                             always valid
/// Insert(key, value)         add; fails if the key exists                  (two players placing one id)
/// Take(key)                  remove; fails if absent                       (pickup arbitration: one gets the drop)
/// Swap(key, expected, value) replace if the current value's CRC-32 is expected (0 = absent), empty value deletes
///                                                                          (containers: compare-and-set, no duplication)
/// </code>
/// Canonical bytes: count · (key delta from the previous key, value) in key order.
/// </summary>
public sealed class NetKeyedSection : NetSection
{
    public const byte OPut = 1, ODelete = 2, OInsert = 3, OTake = 4, OSwap = 5;
    private readonly Dictionary<ulong, byte[]> _v = new();
    private ulong[] _sortBuf = Array.Empty<ulong>();

    public int Count => _v.Count;
    public override bool IsEmpty => _v.Count == 0;
    public bool Contains(ulong key) => _v.ContainsKey(key);
    public bool TryGet(ulong key, out ReadOnlySpan<byte> value)
    {
        if (_v.TryGetValue(key, out var b))
        {
            value = b;
            return true;
        }
        value = default;
        return false;
    }
    public IEnumerable<ulong> Keys => _v.Keys;
    /// <summary>CRC-32 of a value (0 when absent): the <c>expected</c> of a <see cref="OpSwap"/>.</summary>
    public uint CrcOf(ulong key) => _v.TryGetValue(key, out var b) ? CrcOfValue(b) : 0;
    public static uint CrcOfValue(ReadOnlySpan<byte> v)
    {
        uint c = Crc32.Compute(v);
        return c == 0 ? 1u : c;
    }

    public static void OpPut(ref NetWriter w, ulong key, scoped ReadOnlySpan<byte> value)
    {
        w.WriteByte(OPut);
        w.WriteVarUInt(key);
        w.WriteBytes(value);
    }
    public static void OpDelete(ref NetWriter w, ulong key)
    {
        w.WriteByte(ODelete);
        w.WriteVarUInt(key);
    }
    public static void OpInsert(ref NetWriter w, ulong key, scoped ReadOnlySpan<byte> value)
    {
        w.WriteByte(OInsert);
        w.WriteVarUInt(key);
        w.WriteBytes(value);
    }
    public static void OpTake(ref NetWriter w, ulong key)
    {
        w.WriteByte(OTake);
        w.WriteVarUInt(key);
    }
    public static void OpSwap(ref NetWriter w, ulong key, uint expectedCrc, scoped ReadOnlySpan<byte> value)
    {
        w.WriteByte(OSwap);
        w.WriteVarUInt(key);
        w.WriteUInt32(expectedCrc);
        w.WriteBytes(value);
    }

    public override bool Apply(ref NetReader r)
    {
        byte op = r.ReadByte();
        ulong key = r.ReadVarUInt();
        switch (op)
        {
            case OPut:
                {
                    var v = r.ReadBytes(1 << 20);
                    if (r.Failed)
                        return false;
                    _v[key] = v.ToArray();
                    return true;
                }
            case ODelete:
                if (r.Failed)
                    return false;
                _v.Remove(key);
                return true;
            case OInsert:
                {
                    var v = r.ReadBytes(1 << 20);
                    if (r.Failed || _v.ContainsKey(key))
                        return false;
                    _v[key] = v.ToArray();
                    return true;
                }
            case OTake:
                if (r.Failed || !_v.ContainsKey(key))
                    return false;
                _v.Remove(key);
                return true;
            case OSwap:
                {
                    uint expected = r.ReadUInt32();
                    var v = r.ReadBytes(1 << 20);
                    if (r.Failed || CrcOf(key) != expected)
                        return false;
                    if (v.Length == 0)
                        _v.Remove(key);
                    else
                        _v[key] = v.ToArray();
                    return true;
                }
            default:
                return false;
        }
    }

    public override void Write(ChunkWriter w)
    {
        int n = _v.Count;
        if (_sortBuf.Length < n)
            _sortBuf = new ulong[Math.Max(n, _sortBuf.Length * 2)];
        int i = 0;
        foreach (var k in _v.Keys)
            _sortBuf[i++] = k;
        Array.Sort(_sortBuf, 0, n);
        w.VarUInt((ulong)n);
        ulong prev = 0;
        for (i = 0; i < n; i++)
        {
            ulong k = _sortBuf[i];
            w.VarUInt(k - prev);
            prev = k;
            w.Bytes(_v[k]);
        }
    }

    public override void Read(ref ChunkReader r)
    {
        _v.Clear();
        int n = r.Count();
        ulong prev = 0;
        for (int i = 0; i < n; i++)
        {
            prev += r.VarUInt();
            _v[prev] = r.Bytes().ToArray();
        }
    }

    public override void Clear() => _v.Clear();
    public override void CopyTo(NetSection into)
    {
        var o = (NetKeyedSection)into;
        o._v.Clear();
        foreach (var (k, v) in _v)
            o._v[k] = v;   // values are immutable once stored (ops replace whole arrays)
    }
}

/// <summary>
/// [wyrdmark-netzones] Bit sets keyed by a small integer (removed vegetation: one set per veg def index, bit = instance index;
/// picked plants; opened chests). Ops: Set(sub, i…), Clear(sub, i…), TestAndSet(sub, i) — fails if already set (one player
/// gets the berries). Canonical bytes: count · (sub delta, <see cref="BitSet"/> run-length bytes) in sub order — a zone with
/// three felled trees costs a few bytes.
/// </summary>
public sealed class NetBitSection : NetSection
{
    public const byte OSet = 1, OClear = 2, OTestAndSet = 3;
    private readonly Dictionary<int, BitSet> _s = new();
    private int[] _sortBuf = Array.Empty<int>();

    public override bool IsEmpty
    {
        get
        {
            foreach (var b in _s.Values)
            if (b.Any())
                return false;
            return true;
        }
    }
    public bool Get(int sub, int index) => _s.TryGetValue(sub, out var b) && b.Get(index);
    public BitSet? Set(int sub) => _s.TryGetValue(sub, out var b) ? b : null;
    public IEnumerable<int> Subs => _s.Keys;
    public int CountBits()
    {
        int n = 0;
        foreach (var b in _s.Values)
            n += b.Count();
        return n;
    }

    public static void OpSet(ref NetWriter w, int sub, scoped ReadOnlySpan<int> indices)
    {
        w.WriteByte(OSet);
        w.WriteVarInt(sub);
        w.WriteVarUInt((ulong)indices.Length);
        foreach (int i in indices)
            w.WriteVarUInt((ulong)i);
    }
    public static void OpClear(ref NetWriter w, int sub, scoped ReadOnlySpan<int> indices)
    {
        w.WriteByte(OClear);
        w.WriteVarInt(sub);
        w.WriteVarUInt((ulong)indices.Length);
        foreach (int i in indices)
            w.WriteVarUInt((ulong)i);
    }
    public static void OpTestAndSet(ref NetWriter w, int sub, int index)
    {
        w.WriteByte(OTestAndSet);
        w.WriteVarInt(sub);
        w.WriteVarUInt(1);
        w.WriteVarUInt((ulong)index);
    }

    public override bool Apply(ref NetReader r)
    {
        byte op = r.ReadByte();
        int sub = (int)r.ReadVarInt();
        int n = r.ReadVarCount(1 << 16);
        if (r.Failed || op < OSet || op > OTestAndSet)
            return false;
        Span<int> idx = n <= 256 ? stackalloc int[n] : new int[n];
        for (int i = 0; i < n; i++)
        {
            ulong v = r.ReadVarUInt();
            if (v > 1 << 24)
                return false;
            idx[i] = (int)v;
        }
        if (r.Failed)
            return false;
        _s.TryGetValue(sub, out var b);
        if (op == OTestAndSet)
        {
            if (n != 1 || (b != null && b.Get(idx[0])))
                return false;
        }
        if (op == OClear)
        {
            if (b != null)
            foreach (int i in idx)
                b.Clear(i);
            return true;
        }
        if (b == null)
            _s[sub] = b = new BitSet(64);
        foreach (int i in idx)
            b.Set(i);
        return true;
    }

    public override void Write(ChunkWriter w)
    {
        int n = 0;
        if (_sortBuf.Length < _s.Count)
            _sortBuf = new int[Math.Max(_s.Count, _sortBuf.Length * 2)];
        foreach (var (k, b) in _s)
        if (b.Any())
            _sortBuf[n++] = k;
        Array.Sort(_sortBuf, 0, n);
        w.VarUInt((ulong)n);
        int prev = 0;
        for (int i = 0; i < n; i++)
        {
            int k = _sortBuf[i];
            w.VarInt(k - prev);
            prev = k;
            Trimmed(_s[k]).Write(w);
        }
    }

    // canonical: the set's length is the highest set bit + 1 (two peers that grew a set differently write the same bytes)
    private static BitSet Trimmed(BitSet b)
    {
        int hi = -1;
        var words = b.Words;
        for (int i = words.Length - 1; i >= 0 && hi < 0; i--)
        if (words[i] != 0)
            hi = i * 64 + 63 - System.Numerics.BitOperations.LeadingZeroCount(words[i]);
        if (hi + 1 == b.Length)
            return b;
        var t = new BitSet(hi + 1);
        for (int i = 0; i <= hi; i++)
        if (b.Get(i))
            t.Set(i);
        return t;
    }

    public override void Read(ref ChunkReader r)
    {
        _s.Clear();
        int n = r.Count(), prev = 0;
        for (int i = 0; i < n; i++)
        {
            prev += r.VarInt32();
            _s[prev] = BitSet.Read(ref r);
        }
    }

    public override void Clear() => _s.Clear();
    public override void CopyTo(NetSection into)
    {
        var o = (NetBitSection)into;
        o._s.Clear();
        foreach (var (k, b) in _s)
        {
            var c = new BitSet(Math.Max(1, b.Length));
            var words = b.Words;
            for (int i = 0; i < words.Length; i++)
            {
                ulong wv = words[i];
                while (wv != 0)
                {
                    int t = System.Numerics.BitOperations.TrailingZeroCount(wv);
                    c.Set(i * 64 + t);
                    wv &= wv - 1;
                }
            }
            o._s[k] = c;
        }
    }
}

/// <summary>
/// [wyrdmark-netzones] Terrain edits of a zone on the 1 m grid (dig / raise / level / paint): the zone's E2 edit chunks
/// (<see cref="TerrainEdits.Size"/> = 32 m: 2 × 2 of them in a 64 m zone), each a height delta + RGBA8 paint per point. The op
/// sets points to absolute values (what the submitter's <see cref="TerrainData.Edit"/> produced), so the result never depends
/// on float determinism across machines; concurrent strokes on one point: the later in the host's order wins (as WYRDMARK in TS).
/// Canonical bytes: count · (chunk index, <c>TerrainEdits.SaveChunk</c> bytes) — E2's own chunk format, byte for byte, so a
/// peer's <c>TerrainData.Edits.SaveChunk(cx, cz)</c> equals what this section holds (<see cref="NetTerrainMirror"/>).
/// </summary>
public sealed class NetTerrainSection : NetSection
{
    public const byte OSetPoints = 1;
    private const int CS = TerrainEdits.Size, N = CS * CS;
    private const uint Magic = 0x43444554;   // "TEDC", TerrainEdits' chunk magic
    private sealed class Chunk
    {
        public readonly float[] Dh = new float[N]; public readonly byte[] Paint = new byte[N * 4];
    }
    private Chunk?[] _c = Array.Empty<Chunk?>();
    private int _k;   // chunks per zone edge

    private void Ensure()
    {
        int k = Math.Max(1, (int)MathF.Round(ZoneSize / CS));
        if (k != _k)
        {
            _k = k;
            _c = new Chunk?[k * k];
        }
    }
    public int ChunksPerEdge
    {
        get
        {
            Ensure();
            return _k;
        }
    }
    public override bool IsEmpty
    {
        get
        {
            foreach (var c in _c)
            if (Live(c))
                return false;
            return true;
        }
    }
    /// <summary>Canonical: a chunk exists only while it holds an edit (an all-zero chunk is the same as none, as for the generator).</summary>
    private static bool Live(Chunk? c)
    {
        if (c == null)
            return false;
        foreach (var v in c.Dh)
        if (v != 0)
            return true;
        foreach (var v in c.Paint)
        if (v != 0)
            return true;
        return false;
    }

    /// <summary>The E2 edit chunk index (cx, cz) of local chunk (i, j) of this zone.</summary>
    public (int Cx, int Cz) ChunkIndex(int i, int j)
    {
        Ensure();
        return (Zx * _k + i, Zz * _k + j);
    }

    /// <summary>A point of the zone (local 1 m coordinates 0 … ZoneSize − 1): its delta and paint (zeros when never edited).</summary>
    public bool TryGetPoint(int lx, int lz, out float delta, out uint rgba)
    {
        Ensure();
        delta = 0;
        rgba = 0;
        int ci = (lz / CS) * _k + lx / CS;
        if ((uint)lx >= (uint)(_k * CS) || (uint)lz >= (uint)(_k * CS) || _c[ci] is not { } c)
            return false;
        int li = (lz % CS) * CS + lx % CS;
        delta = c.Dh[li];
        rgba = BinaryPrimitives.ReadUInt32LittleEndian(c.Paint.AsSpan(li * 4));
        return true;
    }

    /// <summary>An op that sets points (world 1 m coordinates inside this zone) to absolute delta / paint values.</summary>
    public static void OpSetPoints(ref NetWriter w, int zx, int zz, float zoneSize, scoped ReadOnlySpan<(int X, int Z, float Delta, uint Rgba)> points)
    {
        int size = (int)zoneSize;
        w.WriteByte(OSetPoints);
        w.WriteVarUInt((ulong)points.Length);
        foreach (var p in points)
        {
            int lx = p.X - zx * size, lz = p.Z - zz * size;
            w.WriteVarUInt((ulong)(lz * size + lx));
            w.WriteFloat(p.Delta);
            w.WriteUInt32(p.Rgba);
        }
    }

    /// <summary>The op for the points of rectangle (x0, z0)–(x1, z1) inside zone (zx, zz), read from <paramref name="terrain"/> as it
    /// is now (after a local <see cref="TerrainData.Edit"/>): what a client submits to share its stroke. False when the rectangle
    /// misses the zone.</summary>
    public static bool OpFromTerrain(ref NetWriter w, TerrainData terrain, int zx, int zz, float zoneSize, int x0, int z0, int x1, int z1)
    {
        int size = (int)zoneSize;
        int ax = Math.Max(x0, zx * size), bx = Math.Min(x1, zx * size + size - 1), az = Math.Max(z0, zz * size), bz = Math.Min(z1, zz * size + size - 1);
        if (ax > bx || az > bz)
            return false;
        w.WriteByte(OSetPoints);
        w.WriteVarUInt((ulong)((bx - ax + 1) * (bz - az + 1)));
        Span<byte> rgba = stackalloc byte[4];
        for (int z = az; z <= bz; z++)
        for (int x = ax; x <= bx; x++)
        {
            terrain.Edits.PaintBytes(x, z, rgba);
            w.WriteVarUInt((ulong)((z - zz * size) * size + (x - zx * size)));
            w.WriteFloat(terrain.Edits.Delta(x, z));
            w.WriteUInt32(BinaryPrimitives.ReadUInt32LittleEndian(rgba));
        }
        return true;
    }

    public override bool Apply(ref NetReader r)
    {
        Ensure();
        byte op = r.ReadByte();
        int n = r.ReadVarCount(1 << 16);
        if (r.Failed || op != OSetPoints)
            return false;
        int size = _k * CS;
        // validate the whole op first (atomic)

        var probe = r;
        for (int i = 0; i < n; i++)
        {
            ulong li = probe.ReadVarUInt();
            float d = probe.ReadFloat();
            probe.ReadUInt32();
            if (probe.Failed || li >= (ulong)(size * size) || !float.IsFinite(d))
                return false;
        }
        for (int i = 0; i < n; i++)
        {
            int li = (int)r.ReadVarUInt();
            float d = r.ReadFloat();
            uint rgba = r.ReadUInt32();
            int lx = li % size, lz = li / size;
            int ci = (lz / CS) * _k + lx / CS;
            var c = _c[ci] ??= new Chunk();
            int pi = (lz % CS) * CS + lx % CS;
            c.Dh[pi] = d;
            BinaryPrimitives.WriteUInt32LittleEndian(c.Paint.AsSpan(pi * 4), rgba);
        }

        return !r.Failed;
    }

    /// <summary>The E2 bytes of local chunk (i, j) (<c>TerrainEdits.SaveChunk</c> format), or null when never edited.</summary>
    public byte[]? ChunkBytes(int i, int j)
    {
        Ensure();
        if (_c[j * _k + i] is not { } c || !Live(c))
            return null;
        using var w = new ChunkWriter(64 + N * 8);
        WriteChunk(w, c, Zx * _k + i, Zz * _k + j);
        return w.ToArray();
    }

    private static void WriteChunk(ChunkWriter w, Chunk c, int cx, int cz)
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
        w.U32(Magic);
        w.U16(TerrainEdits.FormatVersion);
        w.I32(cx);
        w.I32(cz);
        w.U8((byte)((anyH ? 1 : 0) | (anyP ? 2 : 0)));
        if (anyH)
        foreach (var v in c.Dh)
            w.F32(v);
        if (anyP)
            w.Raw(c.Paint);
    }

    public override void Write(ChunkWriter w)
    {
        Ensure();
        int n = 0;
        foreach (var c in _c)
        if (Live(c))
            n++;
        w.VarUInt((ulong)n);
        for (int ci = 0; ci < _c.Length; ci++)
        {
            if (_c[ci] is not { } c || !Live(c))
                continue;
            w.VarUInt((ulong)ci);
            using var cw = new ChunkWriter(64 + N * 8);
            WriteChunk(cw, c, Zx * _k + ci % _k, Zz * _k + ci / _k);
            w.Bytes(cw.Written);
        }
    }

    public override void Read(ref ChunkReader r)
    {
        Ensure();
        Array.Clear(_c);
        int n = r.Count();
        for (int k = 0; k < n; k++)
        {
            int ci = r.Count();
            var b = r.Bytes();
            if ((uint)ci >= (uint)_c.Length)
                throw new FormatException("terrain section: bad chunk index");
            var cr = new ChunkReader(b);
            if (cr.U32() != Magic)
                throw new FormatException("terrain section: not a TerrainEdits chunk");
            int ver = cr.U16();
            cr.I32();
            cr.I32();
            if (ver != TerrainEdits.FormatVersion)
                throw new FormatException("terrain section: chunk format " + ver);
            int flags = cr.U8();
            var c = new Chunk();
            if ((flags & 1) != 0)
            for (int i = 0; i < N; i++)
                c.Dh[i] = cr.F32();
            if ((flags & 2) != 0)
                cr.Raw(N * 4).CopyTo(c.Paint);
            _c[ci] = c;
        }
    }

    public override void Clear()
    {
        Ensure();
        Array.Clear(_c);
    }
    public override void CopyTo(NetSection into)
    {
        var o = (NetTerrainSection)into;
        o.Place(Zx, Zz, ZoneSize);
        o.Ensure();
        for (int i = 0; i < _c.Length; i++)
        {
            if (_c[i] is not { } c)
            {
                o._c[i] = null;
                continue;
            }
            var d = o._c[i] ??= new Chunk();
            c.Dh.CopyTo(d.Dh, 0);
            c.Paint.CopyTo(d.Paint, 0);
        }
    }

    /// <summary>Writes this section's points (the visible state) into a peer's terrain: every point of the zone's edited chunks
    /// (and zeros where a chunk is not edited but the terrain has edits). Raises the terrain's normal edit events.</summary>
    public int ApplyTo(TerrainData terrain)
    {
        Ensure();
        int size = _k * CS, x0 = Zx * size, z0 = Zz * size;
        var rect = new TerrainRect(x0, z0, x0 + size - 1, z0 + size - 1);
        if (IsEmpty && !terrain.Edits.Any(rect))
            return 0;   // nothing here and nothing there: leave the terrain's chunks alone
        return terrain.Modify(rect, (int x, int z, ref float delta, Span<byte> paint) =>
        {
            int lx = x - x0, lz = z - z0;
            var c = _c[(lz / CS) * _k + lx / CS];
            int pi = (lz % CS) * CS + lx % CS;
            float nd = c?.Dh[pi] ?? 0f;
            bool changed = nd != delta;
            delta = nd;
            for (int k = 0; k < 4; k++)
            {
                byte v = c?.Paint[pi * 4 + k] ?? 0;
                if (paint[k] != v)
                {
                    paint[k] = v;
                    changed = true;
                }
            }
            return changed;
        });
    }
}
