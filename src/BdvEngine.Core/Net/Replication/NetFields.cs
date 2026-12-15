// [net] Replicated state as quantized words: fields (NetBool, NetFloat, NetInt, NetUInt, NetEnum<T>), the layout of a state
// (bits per word + short-delta bits), and the generic delta coder (per-field dirty bits, small numeric deltas, full values).
using System.Numerics;
using System.Runtime.CompilerServices;

namespace BdvEngine.Net;

/// <summary>
/// [net] The wire layout of a replicated state: for each 32-bit word its width (1..32 bits) and its short-delta width
/// (0 = none; 2..20). States of one kind must have the same layout on the host and every client (the factory builds the
/// same components in the same order).
/// </summary>
public sealed class NetLayout
{
    public readonly byte[] Bits;
    public readonly byte[] DeltaBits;
    public int Count => Bits.Length;
    /// <summary>Bits of a full entry (every word at its width).</summary>
    public readonly int FullBits;
    public readonly ulong Hash;

    public static readonly NetLayout Empty = new(Array.Empty<byte>(), Array.Empty<byte>());

    public NetLayout(byte[] bits, byte[] deltaBits)
    {
        if (bits.Length != deltaBits.Length)
            throw new ArgumentException("net: bits and delta bits differ in length");
        Bits = bits;
        DeltaBits = deltaBits;
        ulong h = 14695981039346656037UL;
        int full = 0;
        for (int i = 0; i < bits.Length; i++)
        {
            if (bits[i] < 1 || bits[i] > 32)
                throw new ArgumentOutOfRangeException(nameof(bits), "1..32 bits per word");
            if (deltaBits[i] != 0 && (deltaBits[i] < 2 || deltaBits[i] > 20 || deltaBits[i] >= bits[i]))
                throw new ArgumentOutOfRangeException(nameof(deltaBits), "0, or 2..20 and below the word's bits");
            full += bits[i];
            h = (h ^ bits[i]) * 1099511628211UL;
            h = (h ^ deltaBits[i]) * 1099511628211UL;
        }
        FullBits = full;
        Hash = h;
    }

    public static NetLayout Of(IReadOnlyList<NetField> fields)
    {
        var b = new byte[fields.Count];
        var d = new byte[fields.Count];
        for (int i = 0; i < b.Length; i++)
        {
            b[i] = (byte)fields[i].Bits;
            d[i] = (byte)fields[i].DeltaBits;
        }
        return new NetLayout(b, d);
    }

    public static NetLayout Concat(IReadOnlyList<NetLayout> parts)
    {
        int n = 0;
        foreach (var p in parts)
            n += p.Count;
        var b = new byte[n];
        var d = new byte[n];
        int o = 0;
        foreach (var p in parts)
        {
            p.Bits.CopyTo(b, o);
            p.DeltaBits.CopyTo(d, o);
            o += p.Count;
        }
        return new NetLayout(b, d);
    }
}

/// <summary>
/// [net] The delta coder over <see cref="NetLayout"/> words. Full: every word at its width. Delta against a baseline: per word
/// one dirty bit (0 = unchanged); a changed word with short-delta bits then has one mode bit — 0: zigzag(current − baseline)
/// in DeltaBits, 1: the full value — and a changed word without them is written at full width. Bit-packed, allocation-free.
/// </summary>
public static class NetDelta
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint ZigZag(int d) => (uint)((d << 1) ^ (d >> 31));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int UnZigZag(uint z) => (int)(z >> 1) ^ -(int)(z & 1);

    /// <summary>Exact bits <see cref="Write"/> produces (an empty baseline = full).</summary>
    public static int SizeBits(ReadOnlySpan<uint> cur, ReadOnlySpan<uint> baseline, NetLayout layout)
    {
        if (baseline.IsEmpty)
            return layout.FullBits;
        int bits = 0;
        var B = layout.Bits;
        var D = layout.DeltaBits;
        for (int i = 0; i < B.Length; i++)
        {
            uint c = cur[i], b = baseline[i];
            if (c == b)
            {
                bits += 1;
                continue;
            }
            int db = D[i];
            if (db == 0)
            {
                bits += 1 + B[i];
                continue;
            }
            uint z = ZigZag((int)(c - b));
            bits += z < (1u << db) ? 2 + db : 2 + B[i];
        }
        return bits;
    }

    /// <summary>True when every word equals the baseline.</summary>
    public static bool Same(ReadOnlySpan<uint> cur, ReadOnlySpan<uint> baseline) => cur.SequenceEqual(baseline);

    public static void Write(ref NetWriter w, ReadOnlySpan<uint> cur, ReadOnlySpan<uint> baseline, NetLayout layout)
    {
        var B = layout.Bits;
        var D = layout.DeltaBits;
        if (baseline.IsEmpty)
        {
            for (int i = 0; i < B.Length; i++)
                w.WriteBits(cur[i], B[i]);
            return;
        }
        for (int i = 0; i < B.Length; i++)
        {
            uint c = cur[i], b = baseline[i];
            if (c == b)
            {
                w.WriteBits(0, 1);
                continue;
            }
            int db = D[i];
            if (db == 0)
            {
                w.WriteBits(1, 1);
                w.WriteBits(c, B[i]);
                continue;
            }
            uint z = ZigZag((int)(c - b));
            if (z < (1u << db))
            {
                w.WriteBits(1, 2);
                w.WriteBits(z, db);
            }        // 1, then mode 0 (LSB first: value 0b01)
            else
            {
                w.WriteBits(3, 2);
                w.WriteBits(c, B[i]);
            }                    // 1, then mode 1
        }
    }

    /// <summary>Reads into <paramref name="dest"/>. With an empty baseline the entry must be full. A delta that decodes outside a
    /// word's width fails the reader.</summary>
    public static void Read(ref NetReader r, Span<uint> dest, ReadOnlySpan<uint> baseline, NetLayout layout)
    {
        var B = layout.Bits;
        var D = layout.DeltaBits;
        if (baseline.IsEmpty)
        {
            for (int i = 0; i < B.Length; i++)
                dest[i] = (uint)r.ReadBits(B[i]);
            return;
        }
        for (int i = 0; i < B.Length; i++)
        {
            uint b = baseline[i];
            if (r.ReadBits(1) == 0)
            {
                dest[i] = b;
                continue;
            }
            int db = D[i];
            if (db == 0)
            {
                dest[i] = (uint)r.ReadBits(B[i]);
                continue;
            }
            if (r.ReadBits(1) == 0)
            {
                uint v = (uint)(b + UnZigZag((uint)r.ReadBits(db)));
                if (B[i] < 32 && v >= (1u << B[i]))
                    r.Fail();
                dest[i] = v;
            }
            else
                dest[i] = (uint)r.ReadBits(B[i]);
        }
    }

    /// <summary>Parses past an entry without a baseline to apply it to (the baseline is missing).</summary>
    public static void Skip(ref NetReader r, bool delta, NetLayout layout)
    {
        var B = layout.Bits;
        var D = layout.DeltaBits;
        for (int i = 0; i < B.Length; i++)
        {
            if (!delta)
            {
                r.ReadBits(B[i]);
                continue;
            }
            if (r.ReadBits(1) == 0)
                continue;
            int db = D[i];
            if (db == 0)
            {
                r.ReadBits(B[i]);
                continue;
            }
            r.ReadBits(r.ReadBits(1) == 0 ? db : B[i]);
        }
    }

    // ── bit-stream varints (no byte alignment inside a packed run) ──

    /// <summary>Bits <see cref="WriteBitVar"/> takes for <paramref name="v"/> in groups of <paramref name="group"/> bits.</summary>
    public static int BitVarSize(uint v, int group)
    {
        int groups = 1;
        while ((v >>= group) != 0)
            groups++;
        return groups * (group + 1);
    }

    /// <summary><paramref name="group"/> bits at a time, each followed by a continue bit.</summary>
    public static void WriteBitVar(ref NetWriter w, uint v, int group)
    {
        uint mask = (1u << group) - 1;
        while (true)
        {
            uint chunk = v & mask;
            v >>= group;
            w.WriteBits(chunk | (v != 0 ? 1u << group : 0), group + 1);
            if (v == 0)
                return;
        }
    }

    public static uint ReadBitVar(ref NetReader r, int group)
    {
        uint v = 0;
        for (int shift = 0; shift < 32; shift += group)
        {
            ulong g = r.ReadBits(group + 1);
            v |= (uint)(g & ((1u << group) - 1)) << shift;
            if ((g >> group) == 0)
                return v;
        }
        r.Fail();
        return 0;
    }
}

// ── fields ("NetVar"s): one line per replicated value ──

/// <summary>
/// [net] One replicated value of a <see cref="NetStateComponent"/>, quantized to a word. Declare them as readonly fields and
/// list them once:
/// <code>
/// public sealed class DoorNet : NetStateComponent
/// {
///     public readonly NetBool Open = new();
///     public readonly NetFloat Angle = new(0, MathF.Tau, 10);
///     public readonly NetEnum&lt;LockKind&gt; Lock = new();
///     public DoorNet() => Fields(Open, Angle, Lock);
/// }
/// </code>
/// The host (or the owning client) sets <c>Value</c>; the others read it after each received state.
/// </summary>
public abstract class NetField
{
    public readonly int Bits, DeltaBits;
    protected NetField(int bits, int deltaBits)
    {
        Bits = bits;
        DeltaBits = deltaBits;
    }
    public abstract uint Encode();
    public abstract void Decode(uint word);
}

public sealed class NetBool : NetField
{
    public bool Value;
    public NetBool(bool value = false) : base(1, 0) { Value = value; }
    public override uint Encode() => Value ? 1u : 0u;
    public override void Decode(uint w) => Value = w != 0;
}

/// <summary>An unsigned value of <paramref name="bits"/> bits (masked).</summary>
public sealed class NetUInt : NetField
{
    public uint Value;
    public NetUInt(int bits, int deltaBits = 0, uint value = 0) : base(bits, deltaBits) { Value = value; }
    public override uint Encode() => Bits >= 32 ? Value : Value & ((1u << Bits) - 1);
    public override void Decode(uint w) => Value = w;
}

/// <summary>An integer clamped to [min, max] (the bits follow from the range).</summary>
public sealed class NetInt : NetField
{
    public int Value;
    public readonly int Min, Max;
    public NetInt(int min, int max, int deltaBits = 0, int value = 0) : base(BitsFor((uint)((long)max - min)), deltaBits)
    {
        if (max < min)
            throw new ArgumentOutOfRangeException(nameof(max));
        Min = min;
        Max = max;
        Value = value;
    }
    internal static int BitsFor(uint range) => Math.Max(1, 32 - BitOperations.LeadingZeroCount(range));
    public override uint Encode() => (uint)((long)Math.Clamp(Value, Min, Max) - Min);
    public override void Decode(uint w) => Value = (int)Math.Clamp((long)Min + w, Min, Max);
}

/// <summary>A float quantized in [min, max] with <paramref name="bits"/> bits (error ≤ half a step).</summary>
public sealed class NetFloat : NetField
{
    public float Value;
    public readonly float Min, Max;
    public NetFloat(float min, float max, int bits, int deltaBits = 0, float value = 0) : base(bits, deltaBits)
    {
        Min = min;
        Max = max;
        Value = value;
    }
    public override uint Encode() => NetQuant.Quantize(Value, Min, Max, Bits);
    public override void Decode(uint w) => Value = NetQuant.Dequantize(w, Min, Max, Bits);
}

/// <summary>A float in [−max, max] with an exact zero (<see cref="NetQuant.QuantizeSigned"/>): speeds, offsets.</summary>
public sealed class NetSignedFloat : NetField
{
    public float Value;
    public readonly float Max;
    public NetSignedFloat(float max, int bits, int deltaBits = 0, float value = 0) : base(bits, deltaBits) { Max = max; Value = value; }
    public override uint Encode() => NetQuant.QuantizeSigned(Value, Max, Bits);
    public override void Decode(uint w) => Value = NetQuant.DequantizeSigned(w, Max, Bits);
}

/// <summary>An enum (any integral underlying type) in as many bits as its largest defined value needs.</summary>
public sealed class NetEnum<T> : NetField where T : struct, Enum
{
    public T Value;
    public NetEnum(T value = default) : base(EnumBits(), 0) { Value = value; }

    private static int EnumBits()
    {
        ulong max = 0;
        foreach (var v in Enum.GetValues<T>())
            max = Math.Max(max, ToU64(v));
        if (max > uint.MaxValue)
            throw new ArgumentException($"net: {typeof(T).Name} has values beyond 32 bits");
        return NetInt.BitsFor((uint)max);
    }

    private static ulong ToU64(T v) => Unsafe.SizeOf<T>() switch
    {
        1 => Unsafe.As<T, byte>(ref v),
        2 => Unsafe.As<T, ushort>(ref v),
        4 => Unsafe.As<T, uint>(ref v),
        _ => Unsafe.As<T, ulong>(ref v),
    };

    public override uint Encode() => (uint)ToU64(Value);

    public override void Decode(uint w)
    {
        T v = default;
        switch (Unsafe.SizeOf<T>())
        {
            case 1:
                Unsafe.As<T, byte>(ref v) = (byte)w;
                break;
            case 2:
                Unsafe.As<T, ushort>(ref v) = (ushort)w;
                break;
            case 4:
                Unsafe.As<T, uint>(ref v) = w;
                break;
            default:
                Unsafe.As<T, ulong>(ref v) = w;
                break;
        }
        Value = v;
    }
}
