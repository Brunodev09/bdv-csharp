// [wyrdmark-streaming] Binary helpers for the chunk store (and anything else that writes compact versioned records):
// ChunkWriter / ChunkReader (varints, floats, halfs, strings, spans, quantized sparse float tiles), BitSet (removed instances,
// run-length encoded) and CRC-32. Doc: docs/native/streaming.md §3.
using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;

namespace BdvEngine.Streaming;

/// <summary>[wyrdmark-streaming] A growable little-endian binary writer on a pooled buffer (<see cref="Reset"/> to reuse;
/// <see cref="Dispose"/> returns the buffer).</summary>
public sealed class ChunkWriter : IDisposable
{
    private byte[] _buf;
    private int _len;
    public ChunkWriter(int capacity = 256)
    {
        _buf = ArrayPool<byte>.Shared.Rent(Math.Max(16, capacity));
    }
    public int Length => _len;
    public ReadOnlySpan<byte> Written => _buf.AsSpan(0, _len);
    public byte[] ToArray() => _buf.AsSpan(0, _len).ToArray();
    public void Reset() => _len = 0;
    public void Dispose()
    {
        if (_buf.Length > 0)
            ArrayPool<byte>.Shared.Return(_buf);
        _buf = Array.Empty<byte>();
        _len = 0;
    }

    private Span<byte> Take(int n)
    {
        if (_len + n > _buf.Length)
        {
            var nb = ArrayPool<byte>.Shared.Rent(Math.Max(_buf.Length * 2, _len + n));
            _buf.AsSpan(0, _len).CopyTo(nb);
            if (_buf.Length > 0)
                ArrayPool<byte>.Shared.Return(_buf);
            _buf = nb;
        }
        var s = _buf.AsSpan(_len, n);
        _len += n;
        return s;
    }

    public void U8(byte v) => Take(1)[0] = v;
    public void Bool(bool v) => U8(v ? (byte)1 : (byte)0);
    public void I16(short v) => BinaryPrimitives.WriteInt16LittleEndian(Take(2), v);
    public void U16(ushort v) => BinaryPrimitives.WriteUInt16LittleEndian(Take(2), v);
    public void I32(int v) => BinaryPrimitives.WriteInt32LittleEndian(Take(4), v);
    public void U32(uint v) => BinaryPrimitives.WriteUInt32LittleEndian(Take(4), v);
    public void I64(long v) => BinaryPrimitives.WriteInt64LittleEndian(Take(8), v);
    public void U64(ulong v) => BinaryPrimitives.WriteUInt64LittleEndian(Take(8), v);
    public void F32(float v) => BinaryPrimitives.WriteSingleLittleEndian(Take(4), v);
    public void F64(double v) => BinaryPrimitives.WriteDoubleLittleEndian(Take(8), v);
    public void Half(float v) => BinaryPrimitives.WriteHalfLittleEndian(Take(2), (Half)v);
    /// <summary>Unsigned LEB128 (1 byte below 128).</summary>
    public void VarUInt(ulong v)
    {
        while (v >= 0x80)
        {
            U8((byte)(v | 0x80));
            v >>= 7;
        }
        U8((byte)v);
    }
    /// <summary>Signed zigzag LEB128 (small negatives are small).</summary>
    public void VarInt(long v) => VarUInt((ulong)((v << 1) ^ (v >> 63)));
    public void String(string? s)
    {
        if (s == null)
        {
            VarUInt(0);
            return;
        }
        int n = Encoding.UTF8.GetByteCount(s);
        VarUInt((ulong)n + 1);
        Encoding.UTF8.GetBytes(s, Take(n));
    }
    public void Bytes(ReadOnlySpan<byte> b)
    {
        VarUInt((ulong)b.Length);
        b.CopyTo(Take(b.Length));
    }
    /// <summary>Raw bytes, no length prefix.</summary>
    public void Raw(ReadOnlySpan<byte> b) => b.CopyTo(Take(b.Length));
    public void Floats(ReadOnlySpan<float> v)
    {
        VarUInt((ulong)v.Length);
        MemoryMarshal.AsBytes(v).CopyTo(Take(v.Length * 4));
    }
    public void Halfs(ReadOnlySpan<float> v)
    {
        VarUInt((ulong)v.Length);
        var d = Take(v.Length * 2);
        for (int i = 0; i < v.Length; i++)
            BinaryPrimitives.WriteHalfLittleEndian(d.Slice(i * 2), (Half)v[i]);
    }

    /// <summary>A float tile quantized to <paramref name="step"/> (e.g. 0.01 m), written as zigzag varint deltas from the
    /// previous value with zero runs collapsed — a sparse edit tile (mostly 0) costs a few bytes. Exact to ± step / 2.</summary>
    public void QuantizedFloats(ReadOnlySpan<float> v, float step)
    {
        VarUInt((ulong)v.Length);
        F32(step);
        long prev = 0;
        int i = 0;
        while (i < v.Length)
        {
            long q = (long)MathF.Round(v[i] / step);
            if (q == prev)
            {
                int run = 1;
                while (i + run < v.Length && (long)MathF.Round(v[i + run] / step) == prev)
                    run++;
                VarInt(0);
                VarUInt((ulong)run - 1);   // 0 delta then the run length − 1
                i += run;
                continue;
            }
            VarInt(q - prev);
            prev = q;
            i++;
        }
    }
}

/// <summary>[wyrdmark-streaming] A little-endian binary reader over a span (a section's stored bytes: immutable, safe on any
/// thread). Reading past the end throws <see cref="FormatException"/>.</summary>
public ref struct ChunkReader
{
    private readonly ReadOnlySpan<byte> _b;
    private int _p;
    public ChunkReader(ReadOnlySpan<byte> bytes)
    {
        _b = bytes;
        _p = 0;
    }
    /// <summary>The version the section was written with (after migrations: the registered one).</summary>
    public int Version
    {
        get; internal set;
    }
    public readonly int Position => _p;
    public readonly int Remaining => _b.Length - _p;
    public readonly bool End => _p >= _b.Length;
    public readonly ReadOnlySpan<byte> All => _b;
    private ReadOnlySpan<byte> Take(int n)
    {
        if (n < 0 || _p + n > _b.Length)
            throw new FormatException($"ChunkReader: read past the end ({_p} + {n} > {_b.Length})");
        var s = _b.Slice(_p, n);
        _p += n;
        return s;
    }
    public byte U8() => Take(1)[0];
    public bool Bool() => U8() != 0;
    public short I16() => BinaryPrimitives.ReadInt16LittleEndian(Take(2));
    public ushort U16() => BinaryPrimitives.ReadUInt16LittleEndian(Take(2));
    public int I32() => BinaryPrimitives.ReadInt32LittleEndian(Take(4));
    public uint U32() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));
    public long I64() => BinaryPrimitives.ReadInt64LittleEndian(Take(8));
    public ulong U64() => BinaryPrimitives.ReadUInt64LittleEndian(Take(8));
    public float F32() => BinaryPrimitives.ReadSingleLittleEndian(Take(4));
    public double F64() => BinaryPrimitives.ReadDoubleLittleEndian(Take(8));
    public float Half() => (float)BinaryPrimitives.ReadHalfLittleEndian(Take(2));
    public ulong VarUInt()
    {
        ulong v = 0;
        int shift = 0;
        while (true)
        {
            byte b = U8();
            v |= (ulong)(b & 0x7F) << shift;
            if (b < 0x80)
                return v;
            shift += 7;
            if (shift > 63)
                throw new FormatException("ChunkReader: varint too long");
        }
    }
    public long VarInt()
    {
        ulong u = VarUInt();
        return (long)(u >> 1) ^ -(long)(u & 1);
    }
    public int VarInt32() => checked((int)VarInt());
    public int Count()
    {
        ulong n = VarUInt();
        if (n > int.MaxValue)
            throw new FormatException("ChunkReader: bad count");
        return (int)n;
    }
    public string? String()
    {
        ulong n = VarUInt();
        if (n == 0)
            return null;
        return Encoding.UTF8.GetString(Take(checked((int)n - 1)));
    }
    public ReadOnlySpan<byte> Bytes() => Take(Count());
    public ReadOnlySpan<byte> Raw(int n) => Take(n);
    public float[] Floats()
    {
        int n = Count();
        var a = new float[n];
        MemoryMarshal.AsBytes(a.AsSpan()).Clear();
        Take(n * 4).CopyTo(MemoryMarshal.AsBytes(a.AsSpan()));
        return a;
    }
    /// <summary>Into a caller buffer (no allocation); returns the count.</summary>
    public int Floats(Span<float> into)
    {
        int n = Count();
        if (n > into.Length)
            throw new FormatException("ChunkReader: buffer too small");
        Take(n * 4).CopyTo(MemoryMarshal.AsBytes(into));
        return n;
    }
    public int Halfs(Span<float> into)
    {
        int n = Count();
        if (n > into.Length)
            throw new FormatException("ChunkReader: buffer too small");
        var d = Take(n * 2);
        for (int i = 0; i < n; i++)
            into[i] = (float)BinaryPrimitives.ReadHalfLittleEndian(d.Slice(i * 2));
        return n;
    }
    /// <summary>Reads a <see cref="ChunkWriter.QuantizedFloats"/> tile into <paramref name="into"/>; returns the count.</summary>
    public int QuantizedFloats(Span<float> into)
    {
        int n = Count();
        if (n > into.Length)
            throw new FormatException("ChunkReader: buffer too small");
        float step = F32();
        long prev = 0;
        int i = 0;
        while (i < n)
        {
            long d = VarInt();
            if (d == 0)
            {
                int run = checked((int)VarUInt()) + 1;
                if (i + run > n)
                    throw new FormatException("ChunkReader: bad run");
                float v = prev * step;
                into.Slice(i, run).Fill(v);
                i += run;
                continue;
            }
            prev += d;
            into[i++] = prev * step;
        }
        return n;
    }
}

/// <summary>[wyrdmark-streaming] A fixed-size bit set (removed vegetation instances, picked pickables, opened chests per chunk):
/// written run-length encoded (runs of empty 64-bit words collapse), so a chunk with three felled trees costs a few bytes.</summary>
public sealed class BitSet
{
    private ulong[] _w;
    public int Length
    {
        get; private set;
    }
    public BitSet(int length)
    {
        Length = length;
        _w = new ulong[(length + 63) >> 6];
    }
    public bool this[int i] { get => Get(i); set { if (value) Set(i); else Clear(i); } }
    public bool Get(int i) => (uint)i < (uint)Length && (_w[i >> 6] & (1UL << (i & 63))) != 0;
    public void Set(int i)
    {
        if ((uint)i >= (uint)Length)
            Grow(i + 1);
        _w[i >> 6] |= 1UL << (i & 63);
    }
    public void Clear(int i)
    {
        if ((uint)i < (uint)Length)
            _w[i >> 6] &= ~(1UL << (i & 63));
    }
    public void ClearAll() => Array.Clear(_w);
    public int Count()
    {
        int n = 0;
        foreach (var w in _w)
            n += System.Numerics.BitOperations.PopCount(w);
        return n;
    }
    public bool Any()
    {
        foreach (var w in _w)
        if (w != 0)
            return true;
        return false;
    }
    private void Grow(int len)
    {
        Length = len;
        if (((len + 63) >> 6) > _w.Length)
            Array.Resize(ref _w, Math.Max((len + 63) >> 6, _w.Length * 2));
    }
    public ReadOnlySpan<ulong> Words => _w.AsSpan(0, (Length + 63) >> 6);

    /// <summary>Length, then (zero-word run, literal-word count, literal words…) groups.</summary>
    public void Write(ChunkWriter w)
    {
        var words = Words;
        w.VarUInt((ulong)Length);
        int i = 0;
        while (i < words.Length)
        {
            int z = 0;
            while (i + z < words.Length && words[i + z] == 0)
                z++;
            int l = 0;
            while (i + z + l < words.Length && words[i + z + l] != 0)
                l++;
            w.VarUInt((ulong)z);
            w.VarUInt((ulong)l);
            for (int k = 0; k < l; k++)
                w.U64(words[i + z + k]);
            i += z + l;
        }
    }
    public static BitSet Read(ref ChunkReader r)
    {
        int len = r.Count();
        var b = new BitSet(len);
        int nw = (len + 63) >> 6, i = 0;
        while (i < nw)
        {
            int z = r.Count(), l = r.Count();
            if (i + z + l > nw)
                throw new FormatException("BitSet: bad run");
            i += z;
            for (int k = 0; k < l; k++)
                b._w[i++] = r.U64();
        }
        return b;
    }
}

/// <summary>[wyrdmark-streaming] CRC-32 (IEEE 802.3, the zlib / PNG polynomial), table-driven.</summary>
public static class Crc32
{
    private static readonly uint[] T = MakeTable();
    private static uint[] MakeTable()
    {
        var t = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int k = 0; k < 8; k++)
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            t[i] = c;
        }
        return t;
    }
    public static uint Compute(ReadOnlySpan<byte> data, uint crc = 0)
    {
        crc = ~crc;
        foreach (byte b in data)
            crc = T[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return ~crc;
    }
}
