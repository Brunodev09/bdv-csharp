using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;

namespace BdvEngine;

// [wyrdmark-gpuinst] The vertex side of GPU-driven instance pools (InstancePool, MeshRenderer.GpuInst.cs, docs/native/gpuinst.md).
//
// A pool draws with the SAME programs its materials use everywhere else (built-in, hooked, physical, their shadow variants),
// re-generated as "GPU-instance twins": the instanced vertex stage's per-instance attributes (i_model at 5–8, i_normal at
// 9–11, i_color at 13 and every per-instance custom attribute the pool declares, e.g. a hook's `vec4 aTree;`) stop being
// vertex inputs and become globals that `bdvGiFetch()` fills, first thing in main(), from the pool's persistent record
// buffer (a buffer texture on unit 14 — on WebGPU a read-only storage buffer) indexed by ONE per-instance vertex input:
// the compacted 32-bit entry the culling pass wrote (location 5: slot in bits 0–23, crossfade threshold in 24–30, incoming
// flag in 31). So a hook's Vertex code (wind, sway, billboarding) runs unchanged on instances it never had as attributes,
// and the fragment stage (translucency, alpha-to-coverage cut-outs) is the material's own.
//
// Records: texel 0..2 = the affine matrix as (M11 M12 M13 M41), (M21 M22 M23 M42), (M31 M32 M33 M43) — GLSL columns 0..2
// with the translation in w; texel 3 = header (prototype, chunk slot, chunk generation; the vertex stage never reads it);
// [texel 4 = colour]; then one texel per declared data attribute. The normal matrix is transpose(inverse(mat3)) computed
// from the columns' cross products — exactly the inverse-transpose the CPU lanes upload, without its 36 bytes per instance.

/// <summary>[wyrdmark-gpuinst] How a pool's records look to the vertex stage: texels per record, colour, data attributes.</summary>
internal sealed class GpuInstLayout
{
    public readonly int Stride;
    public readonly bool HasColor;
    public readonly (string Name, int Size, int Texel)[] Data;
    public readonly string Key;
    public readonly HashSet<string> DataNames;

    public GpuInstLayout(bool hasColor, IReadOnlyList<(string Name, int Size)> data)
    {
        HasColor = hasColor;
        int t = hasColor ? 5 : 4;
        Data = new (string, int, int)[data.Count];
        for (int i = 0; i < data.Count; i++)
            Data[i] = (data[i].Name, data[i].Size, t + i);
        Stride = t + data.Count;
        var sb = new StringBuilder("gi").Append(Stride).Append(hasColor ? "c" : "");
        foreach (var d in Data)
            sb.Append('_').Append(d.Name).Append(d.Size);
        Key = sb.ToString();
        DataNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var d in Data)
            DataNames.Add(d.Name);
    }
}

/// <summary>[wyrdmark-gpuinst] Source transforms that turn an instanced program into its GPU-instance twin.</summary>
internal static class GpuInstGlsl
{
    /// <summary>Texture unit of the record buffer (the joint buffer's unit: instanced programs never skin).</summary>
    public const int RecordUnit = SurfaceGlsl.UnitJointBuffer;
    /// <summary>Vertex location of the compacted entry (uint, per instance).</summary>
    public const uint EntryLocation = 5;

    private static readonly Regex InModel = new(@"layout\s*\(\s*location\s*=\s*5\s*\)\s*in\s+mat4\s+i_model\s*;", RegexOptions.Compiled);
    private static readonly Regex InNormal = new(@"layout\s*\(\s*location\s*=\s*9\s*\)\s*in\s+mat3\s+i_normal\s*;", RegexOptions.Compiled);
    private static readonly Regex InColor = new(@"layout\s*\(\s*location\s*=\s*13\s*\)\s*in\s+vec4\s+i_color\s*;", RegexOptions.Compiled);
    private static readonly Regex InCustom = new(@"layout\s*\(\s*location\s*=\s*(\d+)\s*\)\s*in\s+(float|vec2|vec3|vec4)\s+(\w+)\s*;", RegexOptions.Compiled);
    private static readonly Regex Main = new(@"void\s+main\s*\(\s*\)\s*\{", RegexOptions.Compiled);

    /// <summary>The GPU-instance twin of an instanced vertex stage (built-in, hooked, physical, depth or a custom shader's
    /// instanced variant: every one declares <c>layout(location = 5) in mat4 i_model;</c>).</summary>
    public static string Vertex(string vs, GpuInstLayout lay)
    {
        if (!InModel.IsMatch(vs))
            throw new InvalidOperationException("GPU instance twin: the vertex stage declares no `layout(location = 5) in mat4 i_model;`");
        bool hasNormal = InNormal.IsMatch(vs), hasColor = InColor.IsMatch(vs);
        var fetched = new List<(string Type, string Name, int Texel)>();
        string src = InCustom.Replace(vs, m =>
        {
            string name = m.Groups[3].Value;
            if (!lay.DataNames.Contains(name))
                return m.Value;
            int texel = -1;
            foreach (var d in lay.Data)
            if (d.Name == name)
                texel = d.Texel;
            fetched.Add((m.Groups[2].Value, name, texel));
            return m.Groups[2].Value + " " + name + ";   // [gpuinst] fetched per instance";
        });
        var head = new StringBuilder();
        head.Append("mat4 i_model;   // [gpuinst] fetched per instance (bdvGiFetch)\n");
        head.Append("layout(location = 5) in uint a_giEntry;\n");
        head.Append("uniform samplerBuffer u_giRec;\n");
        head.Append("flat out vec2 v_giLod;\n");
        head.Append("vec2 i_lod;\n");
        bool proto = vs.Contains("i_proto", StringComparison.Ordinal);
        if (proto)
            head.Append("uint i_proto;\n");
        src = InModel.Replace(src, head.ToString(), 1);
        if (hasNormal)
            src = InNormal.Replace(src, "mat3 i_normal;   // [gpuinst]", 1);
        if (hasColor)
            src = InColor.Replace(src, "vec4 i_color;   // [gpuinst]", 1);

        var f = new StringBuilder();
        f.Append("void bdvGiFetch() {\n");
        f.Append("    int giB = int(a_giEntry & 0xFFFFFFu) * ").Append(lay.Stride).Append(";\n");
        f.Append("    vec4 giR0 = texelFetch(u_giRec, giB), giR1 = texelFetch(u_giRec, giB + 1), giR2 = texelFetch(u_giRec, giB + 2);\n");
        f.Append("    i_model = mat4(vec4(giR0.xyz, 0.0), vec4(giR1.xyz, 0.0), vec4(giR2.xyz, 0.0), vec4(giR0.w, giR1.w, giR2.w, 1.0));\n");
        if (hasNormal)
        {
            f.Append("    vec3 giC0 = cross(giR1.xyz, giR2.xyz), giC1 = cross(giR2.xyz, giR0.xyz), giC2 = cross(giR0.xyz, giR1.xyz);\n");
            f.Append("    i_normal = mat3(giC0, giC1, giC2) / dot(giR0.xyz, giC0);\n");
        }
        if (hasColor)
            f.Append(lay.HasColor ? "    i_color = texelFetch(u_giRec, giB + 4);\n" : "    i_color = vec4(1.0);\n");
        foreach (var (type, name, texel) in fetched)
        {
            string sw = type switch
            {
                "float" => ".x",
                "vec2" => ".xy",
                "vec3" => ".xyz",
                _ => ""
            };
            f.Append("    ").Append(name).Append(" = texelFetch(u_giRec, giB + ").Append(texel).Append(')').Append(sw).Append(";\n");
        }
        if (proto)
            f.Append("    i_proto = floatBitsToUint(texelFetch(u_giRec, giB + 3).x);\n");
        f.Append("    i_lod = vec2(float((a_giEntry >> 24u) & 127u) / 127.0, float(a_giEntry >> 31u));\n");
        f.Append("    v_giLod = i_lod;\n");
        f.Append("}\n");
        var mm = Main.Match(src);
        if (!mm.Success)
            throw new InvalidOperationException("GPU instance twin: no main()");
        src = src[..mm.Index] + f + src[mm.Index..(mm.Index + mm.Length)] + "\n    bdvGiFetch();\n" + src[(mm.Index + mm.Length)..];
        return Define(src);
    }

    /// <summary>The fragment stage of a twin: <c>GPU_INSTANCES</c> defined, <c>v_giLod</c> + <c>bdvLodKeep(key)</c> available to
    /// hook code, and with <paramref name="dither"/> the engine's crossfade: a 4×4 ordered dither against the LOD band
    /// (outgoing and incoming levels keep complementary pixels — exactly full coverage, never both, never neither).</summary>
    public static string Fragment(string fs, bool dither)
    {
        const string decl = "flat in vec2 v_giLod;\n" +
                            "bool bdvLodKeep(float key) { return v_giLod.y < 0.5 ? key < v_giLod.x : key >= v_giLod.x; }\n" +
                            "float bdvLodDitherKey() {\n" +
                            "    ivec2 q = ivec2(gl_FragCoord.xy) & 3; int a = q.x ^ q.y;\n" +
                            "    int m = ((a & 1) << 3) | ((q.y & 1) << 2) | (a & 2) | ((q.y & 2) >> 1);\n" +
                            "    return (float(m) + 0.5) / 16.0;\n}\n";
        string src = Define(fs);
        // the declarations go right before main (after every #define / declaration of the original)
        var mm = Main.Match(src);
        if (!mm.Success)
            throw new InvalidOperationException("GPU instance twin: no fragment main()");
        src = src[..mm.Index] + decl + src[mm.Index..];
        if (!dither)
            return src;
        // the dither test goes at the END of main, after every texture fetch: a discard before them leaves the 2×2 quad's
        // derivatives undefined on some drivers (Apple's GL: the outgoing level sampled a blurrier mip, its alpha holes
        // filled in) — WYRDMARK's own Bayer fade discards after its swatch fetches too
        int close = src.LastIndexOf('}');
        if (close < 0)
            throw new InvalidOperationException("GPU instance twin: no end of fragment main()");
        return src[..close] + "    if (!bdvLodKeep(bdvLodDitherKey())) discard;   // [gpuinst] LOD crossfade\n" + src[close..];
    }

    private static string Define(string src)
    {
        int nl = src.IndexOf('\n');
        return nl < 0 ? src : src[..(nl + 1)] + "#define GPU_INSTANCES 1\n" + src[(nl + 1)..];
    }

    /// <summary>The custom-attribute layout of a twin: the original minus the attributes the pool fetches per instance.</summary>
    public static AttributeLayout? Layout(AttributeLayout? original, GpuInstLayout lay) => original?.Without(lay.DataNames);
}

/// <summary>[wyrdmark-gpuinst] Depth-only program of a pool's casters that run no material vertex code (the GPU-instance twin of
/// <see cref="InstancedDepthShader"/>): solid (no discard) or cutting (alpha test).</summary>
internal sealed class GpuInstDepthShader : Shader
{
    private readonly bool _solid;
    public GpuInstDepthShader(GpuInstLayout lay, bool solid) : base((solid ? "gi_depth_solid_" : "gi_depth_") + lay.Key)
    {
        _solid = solid;
        Load(GpuInstGlsl.Vertex(Vert, lay), GpuInstGlsl.Fragment(solid ? DepthShader.SolidFrag : DepthShader.Frag, dither: false));
    }
    public void SetFrame(in Matrix4x4 lightViewProj) => SetUniform("u_lightViewProj", lightViewProj);
    public void SetMaterial(Material material)
    {
        if (!_solid)
            DepthShader.BindCutout(this, material);
    }

    private const string Vert = @"#version 410 core
layout(location = 0) in vec3 a_pos;
layout(location = 2) in vec2 a_uv;
layout(location = 5) in mat4 i_model;
uniform mat4 u_lightViewProj;
out vec2 v_uv;
void main() {
    gl_Position = u_lightViewProj * i_model * vec4(a_pos, 1.0);
    v_uv = a_uv;
}";
}
