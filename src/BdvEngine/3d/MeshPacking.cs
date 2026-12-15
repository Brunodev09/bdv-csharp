using System.Numerics;
using Silk.NET.OpenGL;

namespace BdvEngine;

// [malleus-perf] Mesh memory (docs/native/perf.md, "Mesh memory"): what a mesh keeps on the CPU after its upload and how its
// vertices are laid out on the GPU.

/// <summary>[malleus-perf] What a <see cref="Mesh"/> keeps on the CPU once its buffers are on the GPU.</summary>
public enum MeshCpuCopy
{
    /// <summary>Keep the interleaved float vertices and the indices (the default: editable meshes, tools).</summary>
    Keep,
    /// <summary>Drop them after the upload. Readers (<see cref="Mesh.VertexData"/>, decals, ray picks, automatic batching,
    /// <see cref="Mesh.UpdateIndexData"/>…) still work: the first read copies the GPU buffers back (a blocking readback, once —
    /// the copy is then kept). For static content nobody reads.</summary>
    Release,
}

/// <summary>[malleus-perf] How a <see cref="Mesh"/>'s vertices are stored on the GPU.</summary>
public enum MeshGpuFormat
{
    /// <summary>float32 for everything: 32 B a static vertex, +16 B with colours, 64 B skinned (the default).</summary>
    Float32,
    /// <summary>Packed per attribute, chosen from the data, never visibly lossy: position float32×3; normal snorm16×4
    /// (≤ 1.5e-5 per component); uv unorm16×2 inside [0, 1], else float16×2 where every value is within 1/8192 of
    /// itself, else float32; colour unorm8×4 when every channel is a multiple of 1/255, else unorm16×4 inside [0, 1], else
    /// float16×4 within 1/2048 relative, else float32; joints float16×4 (exact integers); weights unorm16×4. A static
    /// vertex is 24 B (village-style coloured: 32–44 B), skinned 40 B. Shaders are unchanged: the vertex fetch converts.</summary>
    Compact,
    /// <summary><see cref="Compact"/> with 8-bit normals (snorm8×4, ≤ 0.004 per component — what three.js geometry built with
    /// Int8 normals uses) and 8-bit colours inside [0, 1] (unorm8×4): 20 B a static vertex.</summary>
    Compact8,
}

/// <summary>[malleus-perf] The GPU layout of one mesh: per attribute its GL type, component count, normalisation, offset.</summary>
internal readonly struct PackedLayout
{
    public readonly int Stride;
    public readonly PackedAttr Pos, Nrm, Uv, Joints, Weights, Color;
    public PackedLayout(int stride, PackedAttr pos, PackedAttr nrm, PackedAttr uv, PackedAttr joints, PackedAttr weights, PackedAttr color)
    {
        Stride = stride;
        Pos = pos;
        Nrm = nrm;
        Uv = uv;
        Joints = joints;
        Weights = weights;
        Color = color;
    }
}

internal enum PackedType : byte
{
    None, F32, F16, Snorm16, Unorm16, Snorm8, Unorm8
}

internal readonly struct PackedAttr
{
    public readonly PackedType Type;
    public readonly byte Size;       // components stored (2 or 4 for the packed types: WebGPU formats)
    public readonly ushort Offset;   // bytes into the vertex
    public PackedAttr(PackedType t, int size, int offset)
    {
        Type = t;
        Size = (byte)size;
        Offset = (ushort)offset;
    }
    public bool Present => Type != PackedType.None;
    public int Bytes => Size * (Type switch { PackedType.F32 => 4, PackedType.F16 or PackedType.Snorm16 or PackedType.Unorm16 => 2, PackedType.None => 0, _ => 1 });
    public VertexAttribPointerType GlType => Type switch
    {
        PackedType.F16 => VertexAttribPointerType.HalfFloat,
        PackedType.Snorm16 => VertexAttribPointerType.Short,
        PackedType.Unorm16 => VertexAttribPointerType.UnsignedShort,
        PackedType.Snorm8 => VertexAttribPointerType.Byte,
        PackedType.Unorm8 => VertexAttribPointerType.UnsignedByte,
        _ => VertexAttribPointerType.Float,
    };
    public bool Normalized => Type is PackedType.Snorm16 or PackedType.Unorm16 or PackedType.Snorm8 or PackedType.Unorm8;
}

/// <summary>[malleus-perf] Packs interleaved float vertices (pos3 nrm3 uv2 [joints4 weights4] [rgba4]) into a
/// <see cref="PackedLayout"/> and back.</summary>
internal static class MeshPacker
{
    public static PackedLayout Float32(int floatsPerVertex, bool skinned, bool colors)
    {
        var pos = new PackedAttr(PackedType.F32, 3, 0);
        var nrm = new PackedAttr(PackedType.F32, 3, 12);
        var uv = new PackedAttr(PackedType.F32, 2, 24);
        var j = skinned ? new PackedAttr(PackedType.F32, 4, 32) : default;
        var w = skinned ? new PackedAttr(PackedType.F32, 4, 48) : default;
        var c = colors ? new PackedAttr(PackedType.F32, 4, (floatsPerVertex - 4) * 4) : default;
        return new PackedLayout(floatsPerVertex * 4, pos, nrm, uv, j, w, c);
    }

    /// <summary>Choose the compact layout for these vertices (see <see cref="MeshGpuFormat.Compact"/>).</summary>
    public static PackedLayout Choose(ReadOnlySpan<float> v, int stride, int count, bool skinned, bool colors, bool eightBit)
    {
        int off = 0;
        var pos = new PackedAttr(PackedType.F32, 3, off);
        off += 12;
        // normals are unit vectors — unless the content carries data in them (a length or components outside [-1, 1]: foliage
        // and grass shaders do): those keep a format that holds them exactly
        bool unitN = InRange(v, stride, count, 3, 3, -1f, 1f);
        var nrm = !unitN ? new PackedAttr(HalfExact(v, stride, count, 3, 3, relative: 1.0 / 2048) ? PackedType.F16 : PackedType.F32, 4, off)
                : eightBit ? new PackedAttr(PackedType.Snorm8, 4, off) : new PackedAttr(PackedType.Snorm16, 4, off);
        if (nrm.Type == PackedType.F32)
            nrm = new PackedAttr(PackedType.F32, 3, off);
        off += nrm.Bytes;
        var uvT = ChooseUv(v, stride, count);
        var uv = new PackedAttr(uvT, 2, off);
        off += uv.Bytes;
        PackedAttr j = default, w = default, c = default;
        if (skinned)
        {
            j = new PackedAttr(MaxAbs(v, stride, count, 8, 4) <= 2048 && Integers(v, stride, count, 8, 4) ? PackedType.F16 : PackedType.F32, 4, off);
            off += j.Bytes;
            w = new PackedAttr(InUnit(v, stride, count, 12, 4) ? PackedType.Unorm16 : PackedType.F32, 4, off);
            off += w.Bytes;
        }
        if (colors)
        {
            int co = stride - 4;
            PackedType ct;
            if (InUnit(v, stride, count, co, 4) && (eightBit || Multiples255(v, stride, count, co, 4)))
                ct = PackedType.Unorm8;
            else if (InUnit(v, stride, count, co, 4))
                ct = PackedType.Unorm16;
            else if (HalfExact(v, stride, count, co, 4, relative: 1.0 / 2048))
                ct = PackedType.F16;
            else
                ct = PackedType.F32;
            c = new PackedAttr(ct, 4, off);
            off += c.Bytes;
        }
        off = (off + 3) & ~3;
        return new PackedLayout(off, pos, nrm, uv, j, w, c);
    }

    private static PackedType ChooseUv(ReadOnlySpan<float> v, int stride, int count)
    {
        if (InUnit(v, stride, count, 6, 2))
            return PackedType.Unorm16;
        // absolute error ≤ 1/8192 of a texture repeat: under a quarter texel of a 2048² texture
        bool half = true;
        for (int i = 0; i < count && half; i++)
            for (int k = 0; k < 2; k++)
            {
                float x = v[i * stride + 6 + k];
                if (!float.IsFinite(x) || MathF.Abs((float)(Half)x - x) > 1f / 8192)
                {
                    half = false;
                    break;
                }
            }
        return half ? PackedType.F16 : PackedType.F32;
    }

    private static bool InRange(ReadOnlySpan<float> v, int stride, int count, int o, int n, float lo, float hi)
    {
        for (int i = 0; i < count; i++)
        for (int k = 0; k < n; k++)
        {
            float x = v[i * stride + o + k];
            if (!(x >= lo && x <= hi))
                return false;
        }
        return true;
    }
    private static bool InUnit(ReadOnlySpan<float> v, int stride, int count, int o, int n)
    {
        for (int i = 0; i < count; i++)
        for (int k = 0; k < n; k++)
        {
            float x = v[i * stride + o + k];
            if (!(x >= 0f && x <= 1f))
                return false;
        }
        return true;
    }
    private static bool Multiples255(ReadOnlySpan<float> v, int stride, int count, int o, int n)
    {
        for (int i = 0; i < count; i++)
        for (int k = 0; k < n; k++)
        {
            float x = v[i * stride + o + k] * 255f;
            if (MathF.Abs(x - MathF.Round(x)) > 1e-3f)
                return false;
        }
        return true;
    }
    private static bool Integers(ReadOnlySpan<float> v, int stride, int count, int o, int n)
    {
        for (int i = 0; i < count; i++)
        for (int k = 0; k < n; k++)
        {
            float x = v[i * stride + o + k];
            if (x != MathF.Round(x))
                return false;
        }
        return true;
    }
    private static float MaxAbs(ReadOnlySpan<float> v, int stride, int count, int o, int n)
    {
        float m = 0;
        for (int i = 0; i < count; i++)
        for (int k = 0; k < n; k++)
            m = MathF.Max(m, MathF.Abs(v[i * stride + o + k]));
        return m;
    }
    private static bool HalfExact(ReadOnlySpan<float> v, int stride, int count, int o, int n, double relative)
    {
        for (int i = 0; i < count; i++)
            for (int k = 0; k < n; k++)
            {
                float x = v[i * stride + o + k];
                if (!float.IsFinite(x) || MathF.Abs(x) > 60000f)
                    return false;
                if (MathF.Abs((float)(Half)x - x) > relative * MathF.Max(1f, MathF.Abs(x)))
                    return false;
            }
        return true;
    }

    /// <summary>Pack <paramref name="count"/> vertices of <paramref name="v"/> (stride floats each) into <paramref name="dst"/>.</summary>
    public static void Pack(ReadOnlySpan<float> v, int stride, int count, in PackedLayout L, Span<byte> dst, int colorOffset)
    {
        dst.Clear();
        for (int i = 0; i < count; i++)
        {
            int s = i * stride;
            var d = dst.Slice(i * L.Stride, L.Stride);
            Put(d, L.Pos, v.Slice(s, 3));
            Put(d, L.Nrm, v.Slice(s + 3, 3));
            Put(d, L.Uv, v.Slice(s + 6, 2));
            if (L.Joints.Present)
                Put(d, L.Joints, v.Slice(s + 8, 4));
            if (L.Weights.Present)
                Put(d, L.Weights, v.Slice(s + 12, 4));
            if (L.Color.Present)
                Put(d, L.Color, v.Slice(s + colorOffset, 4));
        }
    }

    private static void Put(Span<byte> d, in PackedAttr a, ReadOnlySpan<float> x)
    {
        int o = a.Offset;
        int n = Math.Min(x.Length, a.Size);
        switch (a.Type)
        {
            case PackedType.F32:
                for (int k = 0; k < n; k++)
                    BitConverter.TryWriteBytes(d.Slice(o + k * 4, 4), x[k]);
                break;
            case PackedType.F16:
                for (int k = 0; k < n; k++)
                    BitConverter.TryWriteBytes(d.Slice(o + k * 2, 2), (Half)x[k]);
                break;
            case PackedType.Snorm16:
                for (int k = 0; k < n; k++)
                    BitConverter.TryWriteBytes(d.Slice(o + k * 2, 2), (short)MathF.Round(Math.Clamp(x[k], -1f, 1f) * 32767f));
                break;
            case PackedType.Unorm16:
                for (int k = 0; k < n; k++)
                    BitConverter.TryWriteBytes(d.Slice(o + k * 2, 2), (ushort)MathF.Round(Math.Clamp(x[k], 0f, 1f) * 65535f));
                break;
            case PackedType.Snorm8:
                for (int k = 0; k < n; k++)
                    d[o + k] = (byte)(sbyte)MathF.Round(Math.Clamp(x[k], -1f, 1f) * 127f);
                break;
            case PackedType.Unorm8:
                for (int k = 0; k < n; k++)
                    d[o + k] = (byte)MathF.Round(Math.Clamp(x[k], 0f, 1f) * 255f);
                break;
        }
    }

    /// <summary>The inverse of <see cref="Pack"/> (a readback of a released CPU copy): float vertices of <paramref name="stride"/>.</summary>
    public static void Unpack(ReadOnlySpan<byte> src, int count, in PackedLayout L, float[] v, int stride, int colorOffset)
    {
        for (int i = 0; i < count; i++)
        {
            var s = src.Slice(i * L.Stride, L.Stride);
            int b = i * stride;
            Get(s, L.Pos, v.AsSpan(b, 3));
            Get(s, L.Nrm, v.AsSpan(b + 3, 3));
            Get(s, L.Uv, v.AsSpan(b + 6, 2));
            if (L.Joints.Present)
                Get(s, L.Joints, v.AsSpan(b + 8, 4));
            if (L.Weights.Present)
                Get(s, L.Weights, v.AsSpan(b + 12, 4));
            if (L.Color.Present)
                Get(s, L.Color, v.AsSpan(b + colorOffset, 4));
        }
    }

    private static void Get(ReadOnlySpan<byte> s, in PackedAttr a, Span<float> x)
    {
        int o = a.Offset;
        int n = Math.Min(x.Length, a.Size);
        for (int k = 0; k < n; k++)
            x[k] = a.Type switch
            {
                PackedType.F32 => BitConverter.ToSingle(s.Slice(o + k * 4, 4)),
                PackedType.F16 => (float)BitConverter.ToHalf(s.Slice(o + k * 2, 2)),
                PackedType.Snorm16 => Math.Max(-1f, BitConverter.ToInt16(s.Slice(o + k * 2, 2)) / 32767f),
                PackedType.Unorm16 => BitConverter.ToUInt16(s.Slice(o + k * 2, 2)) / 65535f,
                PackedType.Snorm8 => Math.Max(-1f, (sbyte)s[o + k] / 127f),
                PackedType.Unorm8 => s[o + k] / 255f,
                _ => 0f,
            };
    }
}

/// <summary>[malleus-perf] Process-wide mesh memory counters (all meshes; bytes). Read them any time (dev panels, the bench).</summary>
public static class MeshMemory
{
    internal static long _cpu, _gpu, _meshes, _released, _readbacks, _compact, _gpuSaved;
    /// <summary>Bytes of vertex + index arrays meshes hold on the CPU now.</summary>
    public static long CpuBytes => Interlocked.Read(ref _cpu);
    /// <summary>Bytes of vertex + index buffers meshes uploaded (alive).</summary>
    public static long GpuBytes => Interlocked.Read(ref _gpu);
    /// <summary>Bytes the compact formats saved on the GPU versus float32 (alive meshes).</summary>
    public static long GpuSavedBytes => Interlocked.Read(ref _gpuSaved);
    /// <summary>Meshes alive (constructed, not disposed).</summary>
    public static long Meshes => Interlocked.Read(ref _meshes);
    /// <summary>Meshes whose CPU copy was released after the upload / read back from the GPU since.</summary>
    public static long Released => Interlocked.Read(ref _released);
    public static long Readbacks => Interlocked.Read(ref _readbacks);
    /// <summary>Meshes uploaded in a compact format.</summary>
    public static long Compact => Interlocked.Read(ref _compact);
    public static string Summary() => $"meshes {Meshes} · CPU {CpuBytes / 1048576.0:F1} MB · GPU {GpuBytes / 1048576.0:F1} MB (compact formats saved {GpuSavedBytes / 1048576.0:F1} MB on {Compact} meshes) · released {Released} · readbacks {Readbacks}";

    /// <summary>[malleus-perf2] <c>BDV_MESH_TRACK=1</c>: every mesh remembers where it was made (the first game / engine frame
    /// above the engine's mesh code), and <see cref="KeptReport"/> lists the meshes that still hold CPU copies, by creator —
    /// what keeps mesh memory on the CPU (diagnostics; costs a stack walk per mesh).</summary>
    public static readonly bool Track = Environment.GetEnvironmentVariable("BDV_MESH_TRACK") == "1";
    private static readonly List<WeakReference<Mesh>> _tracked = new();
    internal static void Register(Mesh m)
    {
        if (!Track)
            return;
        var st = new System.Diagnostics.StackTrace(2, false);
        string where = "?";
        for (int i = 0; i < st.FrameCount; i++)
        {
            var mb = st.GetFrame(i)?.GetMethod();
            var t = mb?.DeclaringType;
            if (t == null || t == typeof(Mesh) || t.FullName!.StartsWith("BdvEngine.Geometry") || t.FullName.StartsWith("System."))
                continue;
            where = t.FullName + "." + mb!.Name;
            break;
        }
        m.Creator = where;
        lock (_tracked)
            _tracked.Add(new WeakReference<Mesh>(m));
    }
    /// <summary>[malleus-perf2] Meshes holding CPU copies, grouped by creator and state: "MB count creator [state]".</summary>
    public static string KeptReport(int top = 30)
    {
        var by = new Dictionary<string, (long Bytes, int N)>();
        lock (_tracked)
            foreach (var w in _tracked)
                if (w.TryGetTarget(out var m) && m.CpuBytesNow > 0)
                {
                    string k = $"{m.Creator} [{m.CpuState}]";
                    by.TryGetValue(k, out var v);
                    by[k] = (v.Bytes + m.CpuBytesNow, v.N + 1);
                }
        return string.Join("\n", by.OrderByDescending(kv => kv.Value.Bytes).Take(top).Select(kv => $"{kv.Value.Bytes / 1048576.0,8:F1} MB {kv.Value.N,5} {kv.Key}"));
    }
}
