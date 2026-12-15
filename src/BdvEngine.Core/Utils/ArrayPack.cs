using System.Buffers;
using System.IO.Compression;
using System.Runtime.InteropServices;

namespace BdvEngine;

/// <summary>
/// [malleus-memdiet] Lossless packing of large 32-bit arrays that wait in memory (geometry built ahead of its first use, data kept
/// for a later rebuild): the array's words are transposed by field (a vertex layout of <c>stride</c> floats becomes one run per
/// attribute), index lists are delta-coded, the words are split into four byte planes (exponents, high and low mantissa bytes
/// together), and the result is Deflate-compressed. Unpacking gives back the same bits — NaN payloads, −0 and denormals included
/// (every step is a byte permutation or wrap-around integer arithmetic). Measured on MALLEUS's prewarmed people builds (71
/// builds, 392 MB of interleaved skinned vertices, attributes and index lists): ×4.4 smaller, packing ~17 ms and unpacking
/// ~16 ms per 5.5 MB build on one worker thread. Gate: <c>tools/check_arraypack.cs</c>.
/// <para>Thread-safe and stateless; pack and unpack on worker threads (a few ms per MB), not on a frame's critical path.</para>
/// </summary>
public static class ArrayPack
{
    /// <summary>A packed array: its element kind, length, field stride and the compressed bytes.</summary>
    public sealed class Packed
    {
        public readonly int Length, Stride;
        public readonly bool Delta;
        public readonly byte[] Data;
        internal Packed(int length, int stride, bool delta, byte[] data)
        {
            Length = length;
            Stride = stride;
            Delta = delta;
            Data = data;
        }
        /// <summary>Bytes this packed array holds.</summary>
        public long Bytes => Data.Length + 32;
    }

    /// <summary>Pack floats laid out as elements of <paramref name="stride"/> floats (1 = a plain array).</summary>
    public static Packed Pack(ReadOnlySpan<float> data, int stride = 1) => PackWords(MemoryMarshal.Cast<float, uint>(data), stride, delta: false);
    /// <summary>Pack 32-bit integers (index lists: <paramref name="delta"/> codes each as the difference from the previous).</summary>
    public static Packed Pack(ReadOnlySpan<uint> data, bool delta = true) => PackWords(data, 1, delta);

    public static float[] UnpackFloats(Packed p)
    {
        var o = GC.AllocateUninitializedArray<float>(p.Length);
        UnpackWords(p, MemoryMarshal.Cast<float, uint>(o.AsSpan()));
        return o;
    }
    public static uint[] UnpackUInts(Packed p)
    {
        var o = GC.AllocateUninitializedArray<uint>(p.Length);
        UnpackWords(p, o);
        return o;
    }

    private static Packed PackWords(ReadOnlySpan<uint> w, int stride, bool delta)
    {
        int n = w.Length;
        if (stride < 1 || n % stride != 0)
            stride = 1;
        int m = n / Math.Max(1, stride);
        byte[] planes = ArrayPool<byte>.Shared.Rent(Math.Max(1, n * 4));
        try
        {
            // word k of the transposed order = field f of element i (k = f·m + i); its 4 bytes go to the 4 planes
            uint prev = 0;
            for (int f = 0, k = 0; f < stride; f++)
                for (int i = 0; i < m; i++, k++)
                {
                    uint x = w[i * stride + f];
                    if (delta)
                    {
                        uint d = x - prev;
                        prev = x;
                        x = d;
                    }
                    planes[k] = (byte)x;
                    planes[n + k] = (byte)(x >> 8);
                    planes[2 * n + k] = (byte)(x >> 16);
                    planes[3 * n + k] = (byte)(x >> 24);
                }
            using var ms = new MemoryStream(n);
            using (var z = new ZLibStream(ms, CompressionLevel.Fastest, leaveOpen: true))
                z.Write(planes, 0, n * 4);
            return new Packed(n, stride, delta, ms.ToArray());
        }
        finally { ArrayPool<byte>.Shared.Return(planes); }
    }

    private static void UnpackWords(Packed p, Span<uint> o)
    {
        int n = p.Length, stride = p.Stride, m = n / Math.Max(1, stride);
        byte[] planes = ArrayPool<byte>.Shared.Rent(Math.Max(1, n * 4));
        try
        {
            using (var z = new ZLibStream(new MemoryStream(p.Data, writable: false), CompressionMode.Decompress))
            {
                int r = 0, want = n * 4;
                while (r < want)
                {
                    int k = z.Read(planes, r, want - r);
                    if (k <= 0)
                        throw new InvalidDataException("ArrayPack: truncated data");
                    r += k;
                }
            }
            uint prev = 0;
            for (int f = 0, k = 0; f < stride; f++)
                for (int i = 0; i < m; i++, k++)
                {
                    uint x = planes[k] | (uint)planes[n + k] << 8 | (uint)planes[2 * n + k] << 16 | (uint)planes[3 * n + k] << 24;
                    if (p.Delta)
                    {
                        x += prev;
                        prev = x;
                    }
                    o[i * stride + f] = x;
                }
        }
        finally { ArrayPool<byte>.Shared.Return(planes); }
    }
}
