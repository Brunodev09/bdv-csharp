// [net] NetReader: the wire decoder mirroring NetWriter. Bounds-checked: a read past the end never throws — it returns a
// default value and sets Failed, so a malformed packet is dropped and counted by the caller.
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;

namespace BdvEngine.Net;

/// <summary>
/// [net] Reads what <see cref="NetWriter"/> wrote, with the same calls in the same order. Every read is bounds-checked: past the
/// end (or on an overlong varint, a string longer than its limit) the reader sets <see cref="Failed"/> and returns defaults from
/// then on — nothing throws, so a message's <c>Read</c> can run on hostile input; the session drops a message whose reader
/// failed and counts it in <see cref="NetStats.Malformed"/>. A message can call <see cref="Fail"/> itself for a value it
/// refuses (an out-of-range count). Zero-copy reads (<see cref="ReadBytes"/>, <see cref="ReadRaw"/>) return slices of the
/// packet, valid during the handler only.
/// </summary>
public ref struct NetReader
{
    private readonly ReadOnlySpan<byte> _span;
    private int _pos;
    private ulong _bits;
    private int _bitCount;
    private bool _failed;

    public NetReader(ReadOnlySpan<byte> data)
    {
        _span = data;
        _pos = 0;
        _bits = 0;
        _bitCount = 0;
        _failed = false;
    }

    public readonly bool Failed => _failed;
    public readonly int Position => _pos;
    public readonly int Length => _span.Length;
    public readonly int Remaining => _span.Length - _pos;
    public readonly bool IsAtEnd => _pos >= _span.Length;

    /// <summary>Marks the data invalid (the session drops the message and counts it).</summary>
    public void Fail() => _failed = true;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Align()
    {
        _bits = 0;
        _bitCount = 0;
    }   // the rest of a partly read byte is padding

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool Need(int n)
    {
        if (!_failed && (uint)n <= (uint)(_span.Length - _pos))
            return true;
        _failed = true;
        return false;
    }

    // ── bits ──

    public ulong ReadBits(int bits)
    {
        if (_failed || bits <= 0)
            return 0;
        if (bits > 64)
        {
            _failed = true;
            return 0;
        }
        if (bits > 32)
        {
            ulong lo = ReadBits(32);
            ulong hi = ReadBits(bits - 32);
            return lo | (hi << 32);
        }
        while (_bitCount < bits)
        {
            if (_pos >= _span.Length)
            {
                _failed = true;
                return 0;
            }
            _bits |= (ulong)_span[_pos++] << _bitCount;
            _bitCount += 8;
        }
        ulong v = _bits & ((1UL << bits) - 1);
        _bits >>= bits;
        _bitCount -= bits;
        return v;
    }

    public bool ReadBool() => ReadBits(1) != 0;

    // ── byte-aligned scalars ──

    public byte ReadByte()
    {
        Align();
        return Need(1) ? _span[_pos++] : (byte)0;
    }
    public sbyte ReadSByte() => (sbyte)ReadByte();

    public ushort ReadUInt16()
    {
        Align();
        if (!Need(2))
            return 0;
        var v = BinaryPrimitives.ReadUInt16LittleEndian(_span[_pos..]);
        _pos += 2;
        return v;
    }
    public short ReadInt16() => (short)ReadUInt16();
    public uint ReadUInt32()
    {
        Align();
        if (!Need(4))
            return 0;
        var v = BinaryPrimitives.ReadUInt32LittleEndian(_span[_pos..]);
        _pos += 4;
        return v;
    }
    public int ReadInt32() => (int)ReadUInt32();
    public ulong ReadUInt64()
    {
        Align();
        if (!Need(8))
            return 0;
        var v = BinaryPrimitives.ReadUInt64LittleEndian(_span[_pos..]);
        _pos += 8;
        return v;
    }
    public long ReadInt64() => (long)ReadUInt64();
    public float ReadFloat()
    {
        Align();
        if (!Need(4))
            return 0;
        var v = BinaryPrimitives.ReadSingleLittleEndian(_span[_pos..]);
        _pos += 4;
        return v;
    }
    public double ReadDouble()
    {
        Align();
        if (!Need(8))
            return 0;
        var v = BinaryPrimitives.ReadDoubleLittleEndian(_span[_pos..]);
        _pos += 8;
        return v;
    }

    public ulong ReadVarUInt()
    {
        Align();
        if (_failed)
            return 0;
        ulong v = 0;
        for (int shift = 0; shift < 70; shift += 7)
        {
            if (_pos >= _span.Length)
            {
                _failed = true;
                return 0;
            }
            byte b = _span[_pos++];
            if (shift == 63 && b > 1)
            {
                _failed = true;
                return 0;
            }   // more than 64 bits
            v |= (ulong)(b & 0x7F) << shift;
            if (b < 0x80)
                return v;
        }
        _failed = true;
        return 0;
    }

    public long ReadVarInt()
    {
        ulong u = ReadVarUInt();
        return (long)(u >> 1) ^ -(long)(u & 1);
    }

    /// <summary>A varint that must be ≤ <paramref name="max"/> (a count or an id), else the reader fails and 0 is returned.</summary>
    public int ReadVarCount(int max)
    {
        ulong v = ReadVarUInt();
        if (v > (ulong)max)
        {
            _failed = true;
            return 0;
        }
        return (int)v;
    }

    // ── quantized ──

    public float ReadQuantized(float min, float max, int bits) => NetQuant.Dequantize((uint)ReadBits(bits), min, max, bits);

    public Vector3 ReadVector3(Vector3 min, Vector3 max, int bits)
    {
        float x = NetQuant.Dequantize((uint)ReadBits(bits), min.X, max.X, bits);
        float y = NetQuant.Dequantize((uint)ReadBits(bits), min.Y, max.Y, bits);
        float z = NetQuant.Dequantize((uint)ReadBits(bits), min.Z, max.Z, bits);
        return new Vector3(x, y, z);
    }

    public Vector3 ReadVector3(float min, float max, int bits) => ReadVector3(new Vector3(min), new Vector3(max), bits);

    public Vector3 ReadVector3()
    {
        float x = ReadFloat(), y = ReadFloat(), z = ReadFloat();
        return new Vector3(x, y, z);
    }

    public Quaternion ReadQuaternion(int bitsPerComponent = 10)
    {
        ulong p = ReadBits(2 + 3 * bitsPerComponent);
        return _failed ? Quaternion.Identity : NetQuant.UnpackQuaternion(p, bitsPerComponent);
    }

    public Quaternion ReadQuaternionFull()
    {
        float x = ReadFloat(), y = ReadFloat(), z = ReadFloat(), w = ReadFloat();
        return new Quaternion(x, y, z, w);
    }

    // ── strings and spans ──

    private bool StringBytes(int maxBytes, out ReadOnlySpan<byte> bytes, out bool isNull)
    {
        bytes = default;
        isNull = false;
        ulong n = ReadVarUInt();
        if (_failed)
            return false;
        if (n == 0)
        {
            isNull = true;
            return true;
        }
        n--;
        if (n > (ulong)maxBytes || !Need((int)n))
        {
            _failed = true;
            return false;
        }
        bytes = _span.Slice(_pos, (int)n);
        _pos += (int)n;
        return true;
    }

    /// <summary>A string (allocates it; invalid UTF-8 becomes U+FFFD, never throws). Null when null was written, or on failure.
    /// Longer than <paramref name="maxBytes"/> UTF-8 bytes fails the reader.</summary>
    public string? ReadString(int maxBytes = 1 << 16)
    {
        if (!StringBytes(maxBytes, out var b, out bool isNull) || isNull)
            return null;
        return b.Length == 0 ? string.Empty : Encoding.UTF8.GetString(b);
    }

    /// <summary>A string through a cache: a string seen before (same bytes) is returned without allocating.</summary>
    public string? ReadString(NetStringCache cache, int maxBytes = 1 << 16)
    {
        if (!StringBytes(maxBytes, out var b, out bool isNull) || isNull)
            return null;
        return cache.Get(b);
    }

    /// <summary>Decodes into <paramref name="dest"/>: the char count, −1 for null or failure (also when it does not fit).</summary>
    public int ReadString(scoped Span<char> dest, int maxBytes = 1 << 16)
    {
        if (!StringBytes(maxBytes, out var b, out bool isNull) || isNull)
            return -1;
        if (Encoding.UTF8.GetCharCount(b) > dest.Length)
        {
            _failed = true;
            return -1;
        }
        return Encoding.UTF8.GetChars(b, dest);
    }

    /// <summary>Length-prefixed bytes (zero-copy slice of the packet).</summary>
    public ReadOnlySpan<byte> ReadBytes(int maxLength = int.MaxValue)
    {
        ulong n = ReadVarUInt();
        if (_failed)
            return default;
        if (n > (ulong)maxLength || !Need((int)Math.Min(n, int.MaxValue)))
        {
            _failed = true;
            return default;
        }
        var s = _span.Slice(_pos, (int)n);
        _pos += (int)n;
        return s;
    }

    /// <summary>Exactly <paramref name="count"/> bytes (zero-copy).</summary>
    public ReadOnlySpan<byte> ReadRaw(int count)
    {
        Align();
        if (count < 0 || !Need(count))
        {
            _failed = true;
            return default;
        }
        var s = _span.Slice(_pos, count);
        _pos += count;
        return s;
    }

    /// <summary>Everything left (zero-copy).</summary>
    public ReadOnlySpan<byte> ReadToEnd()
    {
        Align();
        if (_failed)
            return default;
        var s = _span[_pos..];
        _pos = _span.Length;
        return s;
    }
}

/// <summary>
/// [net] A small string cache for repeated names (players, item kinds, prefab keys): <see cref="NetReader.ReadString(NetStringCache, int)"/>
/// returns the cached instance when the UTF-8 bytes match, so steady-state traffic allocates no strings. Direct-mapped by a hash
/// of the bytes; a collision replaces the entry. Main-thread use.
/// </summary>
public sealed class NetStringCache
{
    private readonly string?[] _strings;
    private readonly byte[]?[] _bytes;
    private readonly int _mask;
    public long Hits, Misses;

    public NetStringCache(int capacity = 1024)
    {
        int n = (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(16, capacity));
        _strings = new string?[n];
        _bytes = new byte[n][];
        _mask = n - 1;
    }

    public string Get(ReadOnlySpan<byte> utf8)
    {
        if (utf8.Length == 0)
            return string.Empty;
        var hc = new HashCode();
        hc.AddBytes(utf8);
        int i = hc.ToHashCode() & _mask;
        var b = _bytes[i];
        if (b != null && utf8.SequenceEqual(b))
        {
            Hits++;
            return _strings[i]!;
        }
        Misses++;
        var s = Encoding.UTF8.GetString(utf8);
        if (utf8.Length <= 256)
        {
            _bytes[i] = utf8.ToArray();
            _strings[i] = s;
        }
        return s;
    }
}
