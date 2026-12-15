// [net] NetWriter: the engine's wire encoder — a ref struct over a caller's span or a pooled (ArrayPool) growable buffer.
using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;

namespace BdvEngine.Net;

/// <summary>
/// [net] Writes messages: bytes, bools and bit fields (packed LSB-first), fixed-size integers (little-endian), varints (LEB128;
/// zigzag for signed), floats, quantized floats / vectors (range + bits), quaternions (smallest-three, 32 bits by default),
/// UTF-8 strings with a length, raw spans.
///
/// <code>
/// var w = NetWriter.Rent();                 // pooled, grows (rent → copy → return); Dispose returns it
/// try { w.WriteVarInt(-5); w.WriteQuantized(hp, 0, 100, 10); w.WriteQuaternion(rot); Send(w.WrittenSpan); }
/// finally { w.Dispose(); }
/// var w2 = new NetWriter(stackalloc byte[64]);   // fixed: a write past the end sets Overflowed and is ignored
/// </code>
///
/// <para>Bit writes (<see cref="WriteBool"/>, <see cref="WriteBits"/>, the quantized writers) pack into the same bytes until a
/// byte-aligned write (anything else) pads to the next byte. <see cref="NetReader"/> mirrors this exactly, so a message's
/// <c>Read</c> must call the same sequence of methods as its <c>Write</c>. No allocation (pooled buffers are reused).</para>
/// </summary>
public ref struct NetWriter
{
    private Span<byte> _span;
    private byte[]? _array;
    private int _pos;
    private ulong _bits;
    private int _bitCount;
    private bool _growable;
    private bool _overflow;

    /// <summary>A fixed writer over <paramref name="buffer"/>: never grows; a write that does not fit sets
    /// <see cref="Overflowed"/> and every later write is ignored.</summary>
    public NetWriter(Span<byte> buffer)
    {
        _span = buffer;
        _array = null;
        _pos = 0;
        _bits = 0;
        _bitCount = 0;
        _growable = false;
        _overflow = false;
    }

    /// <summary>A growable writer on a buffer rented from <see cref="ArrayPool{T}.Shared"/>; <see cref="Dispose"/> returns it.</summary>
    public static NetWriter Rent(int capacity = 256)
    {
        var a = ArrayPool<byte>.Shared.Rent(Math.Max(16, capacity));
        var w = new NetWriter(a) { _array = a, _growable = true };
        return w;
    }

    /// <summary>Bytes written so far (a pending partial bit byte counts as one).</summary>
    public readonly int Length => _pos + ((_bitCount + 7) >> 3);
    /// <summary>Exact bits written so far (pending bits included).</summary>
    public readonly int BitLength => _pos * 8 + _bitCount;
    public readonly bool Overflowed => _overflow;
    public readonly int Capacity => _span.Length;

    /// <summary>The bytes written (pads pending bits to a byte first). Valid until the next write or <see cref="Dispose"/>.</summary>
    public ReadOnlySpan<byte> WrittenSpan
    {
        get
        {
            FlushBits();
            return _span[.._pos];
        }
    }

    public byte[] ToArray() => WrittenSpan.ToArray();

    public void Reset()
    {
        _pos = 0;
        _bits = 0;
        _bitCount = 0;
        _overflow = false;
    }

    public void Dispose()
    {
        if (_array != null)
        {
            ArrayPool<byte>.Shared.Return(_array);
            _array = null;
        }
        _span = default;
        _pos = 0;
        _bitCount = 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool Ensure(int n)
    {
        if (!_overflow && _pos + n <= _span.Length)
            return true;
        return Grow(n);
    }

    private bool Grow(int n)
    {
        if (_overflow)
            return false;
        if (!_growable)
        {
            _overflow = true;
            return false;
        }
        int need = _pos + n;
        var na = ArrayPool<byte>.Shared.Rent(Math.Max(need, _span.Length * 2));
        _span[.._pos].CopyTo(na);
        if (_array != null)
            ArrayPool<byte>.Shared.Return(_array);
        _array = na;
        _span = na;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Align()
    {
        if (_bitCount != 0)
            FlushBits();
    }

    private void FlushBits()
    {
        if (_bitCount == 0)
            return;
        if (Ensure(1))
            _span[_pos++] = (byte)_bits;
        _bits = 0;
        _bitCount = 0;
    }

    // ── bits ──

    /// <summary>The low <paramref name="bits"/> (1..64) of <paramref name="value"/>, packed LSB-first.</summary>
    public void WriteBits(ulong value, int bits)
    {
        if (bits <= 0)
            return;
        if (bits > 64)
            throw new ArgumentOutOfRangeException(nameof(bits));
        if (bits > 32)
        {
            WriteBits(value & 0xFFFF_FFFFUL, 32);
            value >>= 32;
            bits -= 32;
        }
        value &= (1UL << bits) - 1;
        _bits |= value << _bitCount;
        _bitCount += bits;                        // < 8 before, ≤ 39 after
        while (_bitCount >= 8)
        {
            if (!Ensure(1))
            {
                _bits = 0;
                _bitCount = 0;
                return;
            }
            _span[_pos++] = (byte)_bits;
            _bits >>= 8;
            _bitCount -= 8;
        }
    }

    /// <summary>One bit.</summary>
    public void WriteBool(bool value) => WriteBits(value ? 1UL : 0UL, 1);

    // ── byte-aligned scalars ──

    public void WriteByte(byte v)
    {
        Align();
        if (Ensure(1))
            _span[_pos++] = v;
    }
    public void WriteSByte(sbyte v) => WriteByte((byte)v);

    public void WriteUInt16(ushort v)
    {
        Align();
        if (Ensure(2))
        {
            BinaryPrimitives.WriteUInt16LittleEndian(_span[_pos..], v);
            _pos += 2;
        }
    }
    public void WriteInt16(short v) => WriteUInt16((ushort)v);
    public void WriteUInt32(uint v)
    {
        Align();
        if (Ensure(4))
        {
            BinaryPrimitives.WriteUInt32LittleEndian(_span[_pos..], v);
            _pos += 4;
        }
    }
    public void WriteInt32(int v) => WriteUInt32((uint)v);
    public void WriteUInt64(ulong v)
    {
        Align();
        if (Ensure(8))
        {
            BinaryPrimitives.WriteUInt64LittleEndian(_span[_pos..], v);
            _pos += 8;
        }
    }
    public void WriteInt64(long v) => WriteUInt64((ulong)v);
    public void WriteFloat(float v)
    {
        Align();
        if (Ensure(4))
        {
            BinaryPrimitives.WriteSingleLittleEndian(_span[_pos..], v);
            _pos += 4;
        }
    }
    public void WriteDouble(double v)
    {
        Align();
        if (Ensure(8))
        {
            BinaryPrimitives.WriteDoubleLittleEndian(_span[_pos..], v);
            _pos += 8;
        }
    }

    /// <summary>Bytes a varint of <paramref name="v"/> takes (1..10).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int VarUIntSize(ulong v) => (64 - BitOperations.LeadingZeroCount(v | 1) + 6) / 7;

    /// <summary>LEB128: 7 bits per byte, 1 byte below 128.</summary>
    public void WriteVarUInt(ulong v)
    {
        Align();
        int n = VarUIntSize(v);
        if (!Ensure(n))
            return;
        var s = _span;
        int p = _pos;
        while (v >= 0x80)
        {
            s[p++] = (byte)(v | 0x80);
            v >>= 7;
        }
        s[p++] = (byte)v;
        _pos = p;
    }

    /// <summary>Zigzag varint: small magnitudes of either sign take 1 byte (−64..63).</summary>
    public void WriteVarInt(long v) => WriteVarUInt((ulong)((v << 1) ^ (v >> 63)));

    // ── quantized ──

    /// <summary><paramref name="value"/> clamped to [min, max] in <paramref name="bits"/> (1..32) bits; the reader gets it back
    /// within <see cref="NetQuant.MaxError"/> = (max − min) / (2 (2^bits − 1)). NaN encodes as min.</summary>
    public void WriteQuantized(float value, float min, float max, int bits) => WriteBits(NetQuant.Quantize(value, min, max, bits), bits);

    /// <summary>Each axis quantized in its own [min, max] range with <paramref name="bits"/> bits per axis.</summary>
    public void WriteVector3(Vector3 v, Vector3 min, Vector3 max, int bits)
    {
        WriteBits(NetQuant.Quantize(v.X, min.X, max.X, bits), bits);
        WriteBits(NetQuant.Quantize(v.Y, min.Y, max.Y, bits), bits);
        WriteBits(NetQuant.Quantize(v.Z, min.Z, max.Z, bits), bits);
    }

    /// <summary>Each axis quantized in [min, max] with <paramref name="bits"/> bits per axis.</summary>
    public void WriteVector3(Vector3 v, float min, float max, int bits)
        => WriteVector3(v, new Vector3(min), new Vector3(max), bits);

    /// <summary>Three full floats.</summary>
    public void WriteVector3(Vector3 v)
    {
        WriteFloat(v.X);
        WriteFloat(v.Y);
        WriteFloat(v.Z);
    }

    /// <summary>Smallest-three: the index of the largest component (2 bits) and the other three in
    /// ±1/√2 with <paramref name="bitsPerComponent"/> bits each (10 → 32 bits in all: mean error 0.08°, worst 0.22°;
    /// 16 → 50 bits: worst 0.05°). q and −q are the same
    /// rotation; the decoded one has a non-negative largest component.</summary>
    public void WriteQuaternion(Quaternion q, int bitsPerComponent = 10)
        => WriteBits(NetQuant.PackQuaternion(q, bitsPerComponent), 2 + 3 * bitsPerComponent);

    /// <summary>Four full floats.</summary>
    public void WriteQuaternionFull(Quaternion q)
    {
        WriteFloat(q.X);
        WriteFloat(q.Y);
        WriteFloat(q.Z);
        WriteFloat(q.W);
    }

    // ── strings and spans ──

    /// <summary>UTF-8 with a varint length (length + 1; 0 = null). Encodes straight into the buffer (no allocation).</summary>
    public void WriteString(string? s)
    {
        if (s == null)
        {
            WriteVarUInt(0);
            return;
        }
        WriteString(s.AsSpan());
    }

    public void WriteString(scoped ReadOnlySpan<char> s)
    {
        int n = Encoding.UTF8.GetByteCount(s);
        WriteVarUInt((ulong)n + 1);
        if (n == 0 || !Ensure(n))
            return;
        _pos += Encoding.UTF8.GetBytes(s, _span[_pos..]);
    }

    /// <summary>A varint length, then the bytes.</summary>
    public void WriteBytes(scoped ReadOnlySpan<byte> data)
    {
        WriteVarUInt((ulong)data.Length);
        WriteRaw(data);
    }

    /// <summary>The bytes as they are (the reader must know the length).</summary>
    public void WriteRaw(scoped ReadOnlySpan<byte> data)
    {
        Align();
        if (data.Length == 0 || !Ensure(data.Length))
            return;
        data.CopyTo(_span[_pos..]);
        _pos += data.Length;
    }

    /// <summary>Patches a little-endian u16 at an earlier byte offset (e.g. a count written before the items).</summary>
    public void WriteUInt16At(int offset, ushort v)
    {
        if ((uint)offset + 2 > (uint)_pos)
            throw new ArgumentOutOfRangeException(nameof(offset));
        BinaryPrimitives.WriteUInt16LittleEndian(_span[offset..], v);
    }

    public void WriteUInt32At(int offset, uint v)
    {
        if ((uint)offset + 4 > (uint)_pos)
            throw new ArgumentOutOfRangeException(nameof(offset));
        BinaryPrimitives.WriteUInt32LittleEndian(_span[offset..], v);
    }

    /// <summary>The byte offset of the next byte-aligned write (pads pending bits first).</summary>
    public int Position
    {
        get
        {
            Align();
            return _pos;
        }
    }
}

/// <summary>[net] Quantization helpers shared by <see cref="NetWriter"/> and <see cref="NetReader"/> (and usable for batch
/// quantization in the replication layer).</summary>
public static class NetQuant
{
    /// <summary>1/√2: the largest magnitude of a quaternion's three smallest components.</summary>
    public const float SmallestThreeRange = 0.70710678118654752f;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double MaxQ(int bits) => bits >= 32 ? uint.MaxValue : (double)((1UL << bits) - 1);

    public static uint Quantize(float value, float min, float max, int bits)
    {
        if (bits < 1 || bits > 32)
            throw new ArgumentOutOfRangeException(nameof(bits));
        double range = (double)max - min;
        double t = range > 0 ? (value - (double)min) / range : 0;
        if (!(t > 0))
            t = 0;
        else if (t > 1)
            t = 1;   // NaN → 0
        return (uint)Math.Round(t * MaxQ(bits));
    }

    public static float Dequantize(uint q, float min, float max, int bits)
    {
        if (bits < 32)
            q &= (uint)((1UL << bits) - 1);
        return (float)(min + ((double)max - min) * (q / MaxQ(bits)));
    }

    /// <summary>Symmetric quantization of [−max, max] with an exact zero (2^(bits−1) − 1 steps each side): velocities,
    /// offsets — a value that must come back as exactly 0. Error ≤ max / (2 (2^(bits−1) − 1)).</summary>
    public static uint QuantizeSigned(float value, float max, int bits)
    {
        if (bits < 2 || bits > 32)
            throw new ArgumentOutOfRangeException(nameof(bits));
        double m = (1L << (bits - 1)) - 1;
        double t = max > 0 ? value / (double)max : 0;
        if (!(t > -1))
            t = double.IsNaN(t) ? 0 : -1;
        else if (t > 1)
            t = 1;
        return (uint)(long)(Math.Round(t * m) + m);
    }

    public static float DequantizeSigned(uint q, float max, int bits)
    {
        if (bits < 32)
            q &= (uint)((1UL << bits) - 1);
        double m = (1L << (bits - 1)) - 1;
        return (float)((q - m) / m * max);
    }

    /// <summary>The largest decode error for a value inside [min, max]: half a quantization step.</summary>
    public static float MaxError(float min, float max, int bits) => (float)(((double)max - min) / (2 * MaxQ(bits)));

    public static ulong PackQuaternion(Quaternion q, int bits = 10)
    {
        if (bits < 2 || bits > 20)
            throw new ArgumentOutOfRangeException(nameof(bits), "2..20 bits per component");
        float lenSq = q.LengthSquared();
        if (!(lenSq > 1e-20f) || float.IsInfinity(lenSq))
            q = Quaternion.Identity;
        else
            q *= 1f / MathF.Sqrt(lenSq);
        float x = q.X, y = q.Y, z = q.Z, w = q.W;
        float ax = MathF.Abs(x), ay = MathF.Abs(y), az = MathF.Abs(z), aw = MathF.Abs(w);
        int idx = 0;
        float best = ax;
        if (ay > best)
        {
            idx = 1;
            best = ay;
        }
        if (az > best)
        {
            idx = 2;
            best = az;
        }
        if (aw > best)
        {
            idx = 3;
        }
        float a, b, c, big;
        switch (idx)
        {
            case 0:
                big = x;
                a = y;
                b = z;
                c = w;
                break;
            case 1:
                big = y;
                a = x;
                b = z;
                c = w;
                break;
            case 2:
                big = z;
                a = x;
                b = y;
                c = w;
                break;
            default:
                big = w;
                a = x;
                b = y;
                c = z;
                break;
        }
        if (big < 0)
        {
            a = -a;
            b = -b;
            c = -c;
        }
        const float R = SmallestThreeRange;
        ulong qa = Quantize(a, -R, R, bits), qb = Quantize(b, -R, R, bits), qc = Quantize(c, -R, R, bits);
        return (ulong)(uint)idx | (qa << 2) | (qb << (2 + bits)) | (qc << (2 + 2 * bits));
    }

    public static Quaternion UnpackQuaternion(ulong packed, int bits = 10)
    {
        if (bits < 2 || bits > 20)
            throw new ArgumentOutOfRangeException(nameof(bits));
        const float R = SmallestThreeRange;
        ulong mask = (1UL << bits) - 1;
        int idx = (int)(packed & 3);
        float a = Dequantize((uint)((packed >> 2) & mask), -R, R, bits);
        float b = Dequantize((uint)((packed >> (2 + bits)) & mask), -R, R, bits);
        float c = Dequantize((uint)((packed >> (2 + 2 * bits)) & mask), -R, R, bits);
        float big = MathF.Sqrt(MathF.Max(0f, 1f - a * a - b * b - c * c));
        var q = idx switch
        {
            0 => new Quaternion(big, a, b, c),
            1 => new Quaternion(a, big, b, c),
            2 => new Quaternion(a, b, big, c),
            _ => new Quaternion(a, b, c, big),
        };
        float l = q.LengthSquared();
        return l > 0 ? q * (1f / MathF.Sqrt(l)) : Quaternion.Identity;
    }
}
