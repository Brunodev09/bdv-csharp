// [wyrdmark-assets] glTF accessors, read the way the spec defines them: every component type (float, normalised or plain
// 8/16/32-bit integers), every element type (SCALAR … MAT4), byteStride, sparse substitution (with or without a base
// bufferView) — into floats for the GPU streams, with the source component type kept so the exact typed bytes can be
// reproduced (MeshAttribute.SourceBytes). Tight float data is a block copy. Doc: docs/native/assets.md §2.
using System.Runtime.InteropServices;
using System.Text.Json;

namespace BdvEngine;

/// <summary>[wyrdmark-assets] The element storage of a vertex stream as its file had it (glTF <c>componentType</c>): the engine
/// keeps vertex streams as floats on the GPU; this is what they convert back to, exactly.</summary>
public enum AttributeComponent : byte
{
    Float32, Int8, UInt8, Int16, UInt16, UInt32
}

public static partial class GlbLoader
{
    internal static int ComponentSize(int componentType) => componentType switch
    {
        5120 or 5121 => 1,
        5122 or 5123 => 2,
        5125 or 5126 => 4,
        _ => throw new NotSupportedException($"glb: componentType {componentType} not supported."),
    };

    internal static AttributeComponent ComponentOf(int componentType) => componentType switch
    {
        5120 => AttributeComponent.Int8,
        5121 => AttributeComponent.UInt8,
        5122 => AttributeComponent.Int16,
        5123 => AttributeComponent.UInt16,
        5125 => AttributeComponent.UInt32,
        _ => AttributeComponent.Float32,
    };

    internal static int TypeComponents(string? type) => type switch
    {
        "SCALAR" => 1,
        "VEC2" => 2,
        "VEC3" => 3,
        "VEC4" => 4,
        "MAT2" => 4,
        "MAT3" => 9,
        "MAT4" => 16,
        _ => throw new NotSupportedException($"glb: accessor type {type} not supported."),
    };

    /// <summary>One accessor's description.</summary>
    internal readonly struct AccessorInfo
    {
        public readonly int Count, Components, ComponentType;
        public readonly bool Normalized;
        public AccessorInfo(int count, int comps, int ct, bool norm)
        {
            Count = count;
            Components = comps;
            ComponentType = ct;
            Normalized = norm;
        }
        public AttributeComponent Component => ComponentOf(ComponentType);
    }

    internal static AccessorInfo Describe(JsonElement acc)
        => new(acc.GetProperty("count").GetInt32(), TypeComponents(acc.GetProperty("type").GetString()),
               acc.GetProperty("componentType").GetInt32(), acc.TryGetProperty("normalized", out var nz) && nz.GetBoolean());

    /// <summary>Accessor <paramref name="accessorIdx"/> as floats (<c>count × components</c>): integer components converted
    /// (normalised ones per the glTF rule: unsigned c / max, signed max(c / max, −1)), interleaved views de-strided, sparse
    /// substitutions applied. <paramref name="comps"/> &gt; 0 asserts the element width.</summary>
    internal static float[] ReadAccessor(int accessorIdx, JsonElement[] accessors, JsonElement[] bufferViews, byte[] bin, int comps, out AccessorInfo info)
    {
        var acc = accessors[accessorIdx];
        info = Describe(acc);
        if (comps > 0 && comps != info.Components)
        {
            // callers asking for N comps of a narrower/wider element (VEC3 colour as 4) read the declared width; they adapt
            comps = info.Components;
        }
        int n = info.Count, c = info.Components, ct = info.ComponentType, size = ComponentSize(ct);
        var outp = new float[(long)n * c];
        if (acc.TryGetProperty("bufferView", out var bvEl))
        {
            var bv = bufferViews[bvEl.GetInt32()];
            int bvOffset = bv.TryGetProperty("byteOffset", out var bo) ? bo.GetInt32() : 0;
            int accOffset = acc.TryGetProperty("byteOffset", out var ao) ? ao.GetInt32() : 0;
            int elem = c * size;
            // glTF pads matrix columns of 1- and 2-byte components to 4 bytes (MAT2 of bytes, MAT3 of bytes / shorts)
            string? at = acc.GetProperty("type").GetString();
            int colPad = (at == "MAT2" && size == 1) || (at == "MAT3" && size <= 2) ? 1 : 0;
            int stride = bv.TryGetProperty("byteStride", out var bs) ? bs.GetInt32() : elem;
            int baseOff = bvOffset + accOffset;
            if (ct == 5126 && stride == elem && colPad == 0)
            {
                // tight float32: one block copy
                MemoryMarshal.Cast<byte, float>(bin.AsSpan(baseOff, n * elem)).CopyTo(outp);
            }
            else if (colPad != 0)
            {
                int rows = c == 4 ? 2 : 3, colBytes = (rows * size + 3) & ~3;
                if (!bv.TryGetProperty("byteStride", out _))
                    stride = colBytes * rows;
                for (int i = 0; i < n; i++)
                    for (int col = 0; col < rows; col++)
                        for (int r = 0; r < rows; r++)
                            outp[(long)i * c + col * rows + r] = Component(bin, baseOff + i * stride + col * colBytes + r * size, ct, info.Normalized);
            }
            else
            {
                for (int i = 0; i < n; i++)
                {
                    int p = baseOff + i * stride;
                    for (int k = 0; k < c; k++)
                        outp[(long)i * c + k] = Component(bin, p + k * size, ct, info.Normalized);
                }
            }
        }
        // (no bufferView: zeros, then the sparse values)
        if (acc.TryGetProperty("sparse", out var sp))
            ApplySparse(sp, outp, c, ct, info.Normalized, bufferViews, bin);
        return outp;
    }

    private static void ApplySparse(JsonElement sp, float[] outp, int c, int ct, bool normalized, JsonElement[] bufferViews, byte[] bin)
    {
        int count = sp.GetProperty("count").GetInt32();
        var ix = sp.GetProperty("indices");
        var vals = sp.GetProperty("values");
        int ict = ix.GetProperty("componentType").GetInt32(), isz = ComponentSize(ict);
        var ibv = bufferViews[ix.GetProperty("bufferView").GetInt32()];
        int ioff = (ibv.TryGetProperty("byteOffset", out var a) ? a.GetInt32() : 0) + (ix.TryGetProperty("byteOffset", out var b) ? b.GetInt32() : 0);
        var vbv = bufferViews[vals.GetProperty("bufferView").GetInt32()];
        int voff = (vbv.TryGetProperty("byteOffset", out var d) ? d.GetInt32() : 0) + (vals.TryGetProperty("byteOffset", out var e) ? e.GetInt32() : 0);
        int vsz = ComponentSize(ct);
        for (int s = 0; s < count; s++)
        {
            int p = ioff + s * isz;
            long target = isz switch
            {
                1 => bin[p],
                2 => BitConverter.ToUInt16(bin, p),
                _ => BitConverter.ToUInt32(bin, p)
            };
            for (int k = 0; k < c; k++)
                outp[target * c + k] = Component(bin, voff + (s * c + k) * vsz, ct, normalized);
        }
    }

    private static float Component(byte[] bin, int p, int ct, bool normalized)
    {
        switch (ct)
        {
            case 5126:
                return BitConverter.ToSingle(bin, p);
            case 5120:
                {
                    sbyte v = (sbyte)bin[p];
                    return normalized ? MathF.Max(v / 127f, -1f) : v;
                }
            case 5121:
                {
                    byte v = bin[p];
                    return normalized ? v / 255f : v;
                }
            case 5122:
                {
                    short v = BitConverter.ToInt16(bin, p);
                    return normalized ? MathF.Max(v / 32767f, -1f) : v;
                }
            case 5123:
                {
                    ushort v = BitConverter.ToUInt16(bin, p);
                    return normalized ? v / 65535f : v;
                }
            default:
                {
                    uint v = BitConverter.ToUInt32(bin, p);
                    return normalized ? (float)(v / 4294967295.0) : v;
                }
        }
    }

    /// <summary>[wyrdmark-assets] Floats of a stream back to the exact bytes of <paramref name="component"/> elements (the inverse of
    /// <see cref="ReadAccessor"/>: integers are exact in float; normalised values round to the nearest step).</summary>
    public static byte[] ToComponentBytes(ReadOnlySpan<float> data, AttributeComponent component, bool normalized)
    {
        switch (component)
        {
            case AttributeComponent.Float32:
                return MemoryMarshal.AsBytes(data).ToArray();
            case AttributeComponent.UInt8:
                {
                    var r = new byte[data.Length];
                    for (int i = 0; i < r.Length; i++)
                        r[i] = (byte)(normalized ? MathF.Round(data[i] * 255f) : data[i]);
                    return r;
                }
            case AttributeComponent.Int8:
                {
                    var r = new byte[data.Length];
                    for (int i = 0; i < r.Length; i++)
                        r[i] = (byte)(sbyte)(normalized ? MathF.Round(data[i] * 127f) : data[i]);
                    return r;
                }
            case AttributeComponent.UInt16:
                {
                    var r = new ushort[data.Length];
                    for (int i = 0; i < r.Length; i++)
                        r[i] = (ushort)(normalized ? MathF.Round(data[i] * 65535f) : data[i]);
                    return MemoryMarshal.AsBytes<ushort>(r).ToArray();
                }
            case AttributeComponent.Int16:
                {
                    var r = new short[data.Length];
                    for (int i = 0; i < r.Length; i++)
                        r[i] = (short)(normalized ? MathF.Round(data[i] * 32767f) : data[i]);
                    return MemoryMarshal.AsBytes<short>(r).ToArray();
                }
            default:
                {
                    var r = new uint[data.Length];
                    for (int i = 0; i < r.Length; i++)
                        r[i] = (uint)(normalized ? Math.Round(data[i] * 4294967295.0) : data[i]);
                    return MemoryMarshal.AsBytes<uint>(r).ToArray();
                }
        }
    }

    /// <summary>[wyrdmark-assets] The engine name of a glTF vertex attribute that is not one of the built-in streams
    /// (<c>POSITION NORMAL TEXCOORD_0 COLOR_0</c>, and <c>JOINTS_0 / WEIGHTS_0</c> on a skinned node): <paramref name="names"/>
    /// (per load), then <see cref="AttributeNames"/> (process-wide), then three.js GLTFLoader's names for standard semantics
    /// (<c>TANGENT</c> → tangent, <c>TEXCOORD_n</c> → uv<i>n</i>, <c>COLOR_n</c> → color<i>n</i>, <c>JOINTS_0 / WEIGHTS_0</c> → skinIndex /
    /// skinWeight, <c>JOINTS_n</c> → skinIndex<i>n</i>…); an application attribute (<c>_AMAT</c>) keeps its glTF name.</summary>
    public static string AttributeName(string gltfName, IReadOnlyDictionary<string, string>? names = null)
    {
        if (names != null && names.TryGetValue(gltfName, out var n))
            return n;
        if (AttributeNames.TryGetValue(gltfName, out n))
            return n;
        if (gltfName == "TANGENT")
            return "tangent";
        if (gltfName.StartsWith("TEXCOORD_", StringComparison.Ordinal))
            return "uv" + gltfName[9..];
        if (gltfName.StartsWith("COLOR_", StringComparison.Ordinal))
            return "color" + gltfName[6..];
        if (gltfName.StartsWith("JOINTS_", StringComparison.Ordinal))
            return gltfName == "JOINTS_0" ? "skinIndex" : "skinIndex" + gltfName[7..];
        if (gltfName.StartsWith("WEIGHTS_", StringComparison.Ordinal))
            return gltfName == "WEIGHTS_0" ? "skinWeight" : "skinWeight" + gltfName[8..];
        return gltfName;
    }

    /// <summary>[wyrdmark-assets] Process-wide glTF attribute → engine attribute names (set once at start-up, before loading:
    /// e.g. <c>["_AMAT"] = "aMat"</c> for files whose exporter upper-cased the names). Per-load names: <see cref="GlbOptions"/>.</summary>
    public static readonly Dictionary<string, string> AttributeNames = new(StringComparer.Ordinal);
}

/// <summary>[wyrdmark-assets] Options of one GLB load (<see cref="GlbLoader.Decode(string, GlbOptions?)"/>,
/// <see cref="GlbLoader.Parse(byte[], string, Func{int}, GlbOptions)"/>, <see cref="AssetPack"/>).</summary>
public sealed class GlbOptions
{
    /// <summary>glTF attribute name → engine attribute name (see <see cref="GlbLoader.AttributeName"/>).</summary>
    public IReadOnlyDictionary<string, string>? AttributeNames
    {
        get; init;
    }
    /// <summary>Material remap by glTF material name (see <see cref="GlbLoader.Parse(byte[], string, Func{int}, Func{string, Material?}?)"/>).</summary>
    public Func<string, Material?>? ResolveMaterial
    {
        get; init;
    }
    /// <summary>Keep each mesh's CPU vertex copy after its upload (tools, CPU queries). Default: the engine's
    /// <see cref="Mesh.DefaultCpuCopy"/>.</summary>
    public bool? KeepCpu
    {
        get; init;
    }
    /// <summary>Called for every node as it is made (the SimObject, its glTF JSON): apply the exporter's <c>extras</c>
    /// (visibility, shadow flags, user data). Main thread.</summary>
    public Action<SimObject, JsonElement>? OnNode
    {
        get; init;
    }
}
