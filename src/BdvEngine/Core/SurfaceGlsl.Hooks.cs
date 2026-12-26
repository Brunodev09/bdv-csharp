using System.Text;

namespace BdvEngine;

/// <summary>Which mesh lane a program serves: one draw per object, one draw per (mesh, material) batch
/// with per-instance matrices, or a skinned mesh with a joint palette.</summary>
internal enum SurfaceVariant
{
    Static = 0, Instanced = 1, Skinned = 2
}

/// <summary>
/// <see cref="SurfaceHook"/> source generation. The hooked fragment stage is the built-in one (the same
/// <c>FragDecls</c> + <c>FragMain</c> strings) patched at fixed anchors — exactly how three.js's
/// onBeforeCompile works — so lighting can never drift between hooked and hookless materials. The
/// hookless sources are not touched: <see cref="Fragment(MaterialShading)"/>, <see cref="StaticVert"/>,
/// <see cref="InstancedVert"/> and <see cref="SkinnedVert"/> are byte-for-byte what they were.
/// </summary>
internal static partial class SurfaceGlsl
{
    // Anchors in FragMain. Verified once (static init): a refactor that breaks one fails loudly at the
    // first hooked compile instead of silently dropping the hook.
    private const string AnchorCutoff = "    if (u_alphaCutoff > 0.0 && base.a < u_alphaCutoff) discard;\n    vec3 albedo = base.rgb;\n";
    private const string AnchorUnlit = "#ifdef SHADING_UNLIT\n    vec3 color = albedo + emissive;\n";
    private const string AnchorRough = "    rough = clamp(rough, 0.04, 1.0);\n";
    private const string AnchorFinal = "    color += emissive;\n    if (u_hdrOut != 0) {\n";
    private const string AnchorUnlitOut = "    if (u_hdrOut == 0) color = min(color, vec3(1.0));\n    fragColor = vec4(color, base.a);\n";
    private const string AnchorMain = "\nvoid main() {";

    /// <summary>Declarations every hooked fragment stage adds after the engine's own.</summary>
    private const string HookFragBuiltins = @"
// ── surface hook built-ins ──
uniform float u_time;
uniform vec3 u_cameraPos;
uniform mat4 u_view;
in vec3 v_objPos;
#define v_worldPos v_fragPos
";

    private static string Block(string? code, string label) =>
        string.IsNullOrWhiteSpace(code) ? "" : $"    // ── hook: {label} ──\n    {{\n{code}\n    }}\n";

    // [malleus-fauna] interpolation qualifiers a hook varying may carry
    private static readonly string[] InterpQualifiers = { "flat", "noperspective", "smooth" };

    private static string VaryingDecls(SurfaceHook h, string qualifier)
    {
        if (string.IsNullOrWhiteSpace(h.Varyings))
            return "";
        var sb = new StringBuilder();
        foreach (var raw in h.Varyings.Split(';'))
        {
            var d = raw.Trim();
            if (d.Length == 0)
                continue;
            // [malleus-fauna] an interpolation qualifier ("flat float vKind;") goes before the storage qualifier: GLSL 4.10
            // (macOS) wants `flat out float vKind;`, and so does the WebGPU translator (`@interpolate(flat)`)
            string? interp = null;
            foreach (var q in InterpQualifiers)
                if (d.StartsWith(q, StringComparison.Ordinal) && d.Length > q.Length && char.IsWhiteSpace(d[q.Length]))
                {
                    interp = q;
                    d = d[q.Length..].TrimStart();
                    break;
                }
            if (interp != null)
                sb.Append(interp).Append(' ');
            sb.Append(qualifier).Append(' ').Append(d).Append(";\n");
        }
        return sb.ToString();
    }

    private static string Replace(string src, string anchor, string with)
    {
        int i = src.IndexOf(anchor, StringComparison.Ordinal);
        if (i < 0)
            throw new InvalidOperationException($"SurfaceGlsl: hook anchor not found: {anchor.Trim()}");
        return src[..i] + with + src[(i + anchor.Length)..];
    }

    private static string FragHeader(MaterialShading shading, int frameKey) => $"#version 410 core\n#define MAX_LIGHTS {MeshShader.MaxLights}\n" +
        (shading switch
        {
            MaterialShading.Unlit => "#define SHADING_UNLIT\n",
            MaterialShading.Pbr => "#define SHADING_PBR\n",
            _ => "#define SHADING_LIT\n"
        }) +
        "#define SURFACE_HOOK\n" + SurfaceFrame.Defines(SurfaceFrame.For(shading, frameKey));   // [integration] frame variant

    private static readonly System.Text.RegularExpressions.Regex UniformDecl =
        new(@"\buniform\s+(\w+)\s+([^;{}]+);", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>A hook uniform the engine text already declares with the SAME type is commented out instead of
    /// redeclared (GLSL rejects redeclarations), so engine features that add uniforms later (e.g. <c>u_alphaMap</c> for
    /// <see cref="Material.AlphaMap"/>) never break existing hooks. A different type is left alone and still fails
    /// loudly: that is a real name clash.</summary>
    internal static string DedupUniforms(string engineText, string hookUniforms)
    {
        var declared = new Dictionary<string, string>();
        foreach (System.Text.RegularExpressions.Match m in UniformDecl.Matches(engineText))
            foreach (var raw in m.Groups[2].Value.Split(','))
            {
                var n = raw.Trim();
                int b = n.IndexOf('[');
                if (b >= 0)
                    n = n[..b].Trim();
                if (n.Length > 0)
                    declared[n] = m.Groups[1].Value;
            }
        return UniformDecl.Replace(hookUniforms, m =>
        {
            var names = m.Groups[2].Value.Split(',');
            if (names.Length != 1)
                return m.Value;
            var name = names[0].Trim();
            return !name.Contains('[') && declared.TryGetValue(name, out var t) && t == m.Groups[1].Value
                ? $"/* declared by the engine: uniform {t} {name}; */" : m.Value;
        });
    }

    /// <summary>[integration] The engine declarations a program variant really makes: <paramref name="src"/> (its header
    /// included) with the inactive <c>#if</c> branches removed — what <see cref="DedupUniforms"/> must compare a hook's
    /// uniforms against (a sampler only some variants declare is the hook's to declare in the others).</summary>
    internal static string DeclaredEngineText(string src) => GlslActive.Text(src);

    private static string HookDecls(SurfaceHook h, string header) =>
        HookFragBuiltins + ShaderGlobals.Glsl + VaryingDecls(h, "in") +   // [materials] scene-wide globals
        (string.IsNullOrWhiteSpace(h.Uniforms) ? "" : "// ── hook: Uniforms ──\n" + DedupUniforms(DeclaredEngineText(header + FragDecls + HookFragBuiltins + ShaderGlobals.Glsl), h.Uniforms!) + "\n") +
        (string.IsNullOrWhiteSpace(h.FragmentHelpers) ? "" : "// ── hook: FragmentHelpers ──\n" + h.FragmentHelpers + "\n");

    /// <summary>The surface fragment stage with <paramref name="h"/> spliced in, for frame variant <paramref name="frameKey"/>.</summary>
    internal static string HookedFragment(MaterialShading shading, SurfaceHook h, int frameKey)
    {
        const string cut = "    if (u_alphaCutoff > 0.0 && alpha < u_alphaCutoff) discard;\n";
        // Patch the engine text with placeholders first, so checks never see (or rewrite) user code.
        const string frag = "@@HOOK_FRAGMENT@@\n", fin = "@@HOOK_FINAL@@\n";

        string main = FragMain;
        main = Replace(main, AnchorCutoff, "    vec3 albedo = base.rgb;\n    float alpha = base.a;\n");
        main = Replace(main, AnchorUnlit,
            "#ifdef SHADING_UNLIT\n" +
            "    vec3 N = u_flatShading != 0 ? normalize(cross(dFdx(v_fragPos), dFdy(v_fragPos))) : normalize(v_normal);\n" +
            "    if (!gl_FrontFacing && u_flatShading == 0) N = -N;\n" +
            "    vec3 V = normalize(u_cameraPos - v_fragPos);\n" +
            "    float ao = 1.0, rough = u_roughness, metal = u_metallic;\n" +
            frag +
            "    vec3 color = albedo + emissive;\n" + fin);
        main = Replace(main, AnchorUnlitOut, "    if (u_hdrOut == 0) color = min(color, vec3(1.0));\n    fragColor = vec4(color, alpha);\n");
        main = Replace(main, AnchorRough, frag + AnchorRough);
        main = Replace(main, AnchorFinal, "    color += emissive;\n" + fin + "    if (u_hdrOut != 0) {\n");
        main = main.Replace("u_viewPos), base.a);", "u_viewPos), alpha);", StringComparison.Ordinal);
        if (main.Contains("base.a);", StringComparison.Ordinal))
            throw new InvalidOperationException("SurfaceGlsl: a fragment output still writes base.a after hook patching");
        main = main.Replace(frag, Block(h.Fragment, "Fragment") + cut, StringComparison.Ordinal)
                   .Replace(fin, Block(h.Final, "Final"), StringComparison.Ordinal);

        var header = FragHeader(shading, frameKey);
        return SurfaceFrame.Strip(ApplyFogHook(header + FragDecls + HookDecls(h, header) + main, h), frameKey);   // [materials] fog point [malleus-perf2] solid variants
    }

    /// <summary>Depth-only fragment stage for a hook that can cut: the same surface inputs (no maps
    /// beyond the base colour), the hook's Fragment code, then the alpha cut. Writes no colour. <paramref name="shadow"/>:
    /// true for shadow passes (<c>SHADOW_PASS</c> defined), false for camera cutout depth pre-pass. [integration] Frame variant 0:
    /// a depth pass shades nothing, so it declares no shadow map or probe.</summary>
    internal static string HookedDepthFragment(MaterialShading shading, SurfaceHook h, bool shadow = true) =>
        FragHeader(shading, 0) + (shadow ? "#define SHADOW_PASS\n" : "") + FragDecls + HookDecls(h, FragHeader(shading, 0)) + @"
void main() {
    vec2 uv = v_uv * u_uvTransform.xy + u_uvTransform.zw;
    vec4 base = bdvTexture(u_diffuse, uv) * u_color * v_color;
    if ((u_matFlags & 4) != 0) base.a *= bdvTexture(u_alphaMap, uv).g;
    vec3 albedo = base.rgb;
    float alpha = base.a;
    vec3 emissive = u_emissive;
    vec3 N = u_flatShading != 0 ? normalize(cross(dFdx(v_fragPos), dFdy(v_fragPos))) : normalize(v_normal);
    if (!gl_FrontFacing && u_flatShading == 0) N = -N;
    vec3 V = normalize(u_cameraPos - v_fragPos);
    float ao = 1.0, rough = u_roughness, metal = u_metallic;
" + Block(h.Fragment, "Fragment") + @"    if (u_alphaCutoff > 0.0 && alpha < u_alphaCutoff) discard;
}";

    /// <summary>
    /// Hooked vertex stage for one variant. The transform is the built-in one (same expressions, so a
    /// hook with no vertex code lands on exactly the hookless pixels); the hook runs on the object-space
    /// attributes first and on the world position after. <paramref name="shadow"/>: the shadow-pass
    /// build — <c>u_proj</c> is then the light's view-projection and <c>u_view</c> identity.
    /// </summary>
    internal static string HookedVertex(SurfaceVariant v, SurfaceHook h, bool shadow)
    {
        var sb = new StringBuilder("#version 410 core\n#define MAX_JOINTS 64\n#define SURFACE_HOOK\n");
        if (shadow)
            sb.Append("#define SHADOW_PASS\n");
        sb.Append(v switch
        {
            SurfaceVariant.Instanced => "#define INSTANCED\n",
            SurfaceVariant.Skinned => "#define SKINNED\n",
            _ => ""
        });
        sb.Append(@"layout(location = 0) in vec3 a_pos;
layout(location = 1) in vec3 a_normal;
layout(location = 2) in vec2 a_uv;
layout(location = 12) in vec4 a_color;
");
        if (v == SurfaceVariant.Skinned)
            sb.Append("layout(location = 3) in vec4 a_joints;\nlayout(location = 4) in vec4 a_weights;\n").Append(JointBufferGlsl);   // [materials] joint buffer
        if (v == SurfaceVariant.Instanced)
            sb.Append("layout(location = 5) in mat4 i_model;      // consumes 5,6,7,8\nlayout(location = 9) in mat3 i_normal;     // consumes 9,10,11\nuniform mat4 u_proj, u_view;\n#define u_model i_model\n#define u_normalMatrix mat4(i_normal)\n");
        else
            sb.Append("uniform mat4 u_proj, u_view, u_model, u_normalMatrix;\n");
        // [attributes] per-instance colour + the hook's custom attributes (locations per lane, see AttributeLayout)
        sb.Append(v == SurfaceVariant.Instanced ? "layout(location = 13) in vec4 i_color;\n" : "#define i_color vec4(1.0)\n");
        var attrLayout = AttributeLayout.Assign(AttributeLayout.ParseList(h.Attributes), (int)v);
        if (attrLayout != null)
            sb.Append("// ── hook: Attributes ──\n").Append(attrLayout.Declarations());
        sb.Append("uniform float u_time;\nuniform vec3 u_cameraPos;\n");
        sb.Append(ShaderGlobals.Glsl);   // [materials] scene-wide globals
        sb.Append(VaryingsOut).Append('\n').Append("out vec3 v_objPos;\n").Append(VaryingDecls(h, "out"));
        if (!string.IsNullOrWhiteSpace(h.Uniforms))
            sb.Append("// ── hook: Uniforms ──\n").Append(DedupUniforms(sb.ToString(), h.Uniforms!)).Append('\n');
        if (!string.IsNullOrWhiteSpace(h.VertexHelpers))
            sb.Append("// ── hook: VertexHelpers ──\n").Append(h.VertexHelpers).Append('\n');
        if (v == SurfaceVariant.Skinned)
            sb.Append(@"
mat4 skinMatrix() {
    float wsum = dot(a_weights, vec4(1.0));
    if (wsum <= 1e-5) return mat4(1.0);
    vec4 w = a_weights / wsum;
    return w.x * bdvJoint(a_joints.x)
         + w.y * bdvJoint(a_joints.y)
         + w.z * bdvJoint(a_joints.z)
         + w.w * bdvJoint(a_joints.w);
}
");
        sb.Append(@"
void main() {
    vec3 pos = a_pos;
    vec3 normal = a_normal;
    vec2 uv = a_uv;
    vec4 vcolor = a_color * i_color;
    v_objPos = a_pos;
");
        sb.Append(Block(h.Vertex, "Vertex"));
        sb.Append(v switch
        {
            SurfaceVariant.Skinned => @"    mat4 skin = skinMatrix();
    vec4 world = u_model * (skin * vec4(pos, 1.0));
    vec3 worldNormal = (u_normalMatrix * (skin * vec4(normal, 0.0))).xyz;
",
            SurfaceVariant.Instanced => @"    vec4 world = i_model * vec4(pos, 1.0);
    vec3 worldNormal = i_normal * normal;
",
            _ => @"    vec4 world = u_model * vec4(pos, 1.0);
    vec3 worldNormal = (u_normalMatrix * vec4(normal, 0.0)).xyz;
",
        });
        sb.Append(Block(h.WorldVertex, "WorldVertex"));
        sb.Append(@"    gl_Position = u_proj * u_view * world;
");
        sb.Append(Block(h.Clip, "Clip"));   // [materials] clip-space point
        sb.Append(@"    v_fragPos = world.xyz;
    v_normal = worldNormal;
    v_uv = uv;
    v_color = vcolor;
}");
        return sb.ToString();
    }
}
