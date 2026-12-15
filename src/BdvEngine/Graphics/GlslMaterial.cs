using System.Diagnostics;
using System.Numerics;

namespace BdvEngine;

/// <summary>
/// three.js <c>ShaderMaterial</c> for BdvEngine: write the GLSL, get a material. The engine
/// supplies the boilerplate — <c>#version</c>, attributes, matrices, varyings, time, camera,
/// fog, the scene's lights, and HDR-correct output — so a custom effect is just its idea:
///
/// <code>
/// var flame = Materials.Shader("flame", fragment: @"
///     uniform vec3 u_tint;
///     void main() {
///         float n = noise(v_uv * vec2(3.0, 6.0) - vec2(0.0, u_time * 2.0));
///         float a = smoothstep(0.2, 0.9, n) * (1.0 - v_uv.y);
///         fragColor = finalColor(u_tint * 3.0 * a, a);
///     }", blend: BlendMode.Additive)
///   .Set("u_tint", new Vector3(1f, 0.5f, 0.15f));
/// w.Add(Primitives.Plane(1).Mesh, flame).At(0, 1, 0);
/// </code>
///
/// <para><b>Available in the fragment stage:</b> varyings <c>v_uv, v_normal, v_worldPos, v_color,
/// v_viewDepth</c>; uniforms <c>u_time, u_cameraPos, u_resolution, u_color, u_diffuse</c>; helpers
/// <c>noise(vec2)</c>, <c>noise3d(vec3)</c>, <c>fbm(vec2)</c>, <c>hash(vec2)</c>, <c>applyFog(color,
/// pos, cameraPos)</c>, <c>lightAt(i, pos, out L)</c> + <c>u_lightCount</c>, and
/// <c>finalColor(color, alpha)</c> which handles fog and HDR vs display output for you. Write to
/// <c>fragColor</c>.</para>
///
/// <para><b>Vertex stage</b> (optional): omit it for the standard transform. If you write one, call
/// <c>standardVertex()</c> first and then modify, or use <c>billboard(center, corner)</c> to build
/// camera-facing quads (flames, sprites, glows). Attributes: <c>a_pos, a_normal, a_uv, a_color</c>;
/// uniforms <c>u_model, u_view, u_proj, u_cameraRight, u_cameraUp</c>.</para>
///
/// <para>Declare your own <c>uniform</c>s in the GLSL and set them with <see cref="Material.Set(string, float)"/>
/// and friends (textures included).</para>
///
/// <para><b>Variants</b> (compiled on first use, same GLSL): an <b>instanced</b> one, so opaque materials
/// shared by 4+ objects on one mesh collapse into one draw (<c>u_model</c> / <c>u_normalMatrix</c> are the
/// per-instance matrices; <c>#ifdef INSTANCED</c>); a <b>skinned</b> one for
/// <see cref="SkinnedMeshComponent"/>s — <c>standardVertex()</c> applies the joint palette, and
/// <c>skinMatrix()</c> is available for hand-written transforms (<c>#ifdef SKINNED</c>); and, when the
/// material has a vertex stage, a <b>shadow</b> one that casts through that stage (<c>#ifdef SHADOW_PASS</c>;
/// opt out with <see cref="Material.ShadowUsesShader"/>).</para>
/// </summary>
public sealed class GlslMeshShader : MeshShader
{
    private static readonly Stopwatch Clock = Stopwatch.StartNew();

    /// <summary>Seconds since startup, as seen by <c>u_time</c> (custom shaders and surface hooks).</summary>
    public static float Time => TimeOverride ?? (float)Clock.Elapsed.TotalSeconds;

    /// <summary>When set, <c>u_time</c> reads this instead of the wall clock — deterministic headless
    /// captures and gates. Null (default) = seconds since startup.</summary>
    public static float? TimeOverride
    {
        get; set;
    }

    private readonly string _vertexMain, _fragment;
    private readonly bool _hasVertexStage;
    private InstancedMeshShader? _instanced;
    private SkinnedMeshShader? _skinned;
    private bool _instancedFailed, _skinnedFailed;
    private readonly ShadowVariantShader?[] _shadow = new ShadowVariantShader?[3];

    public GlslMeshShader(string name, string fragment, string? vertex = null) : base("glsl_" + name)
    {
        _vertexMain = vertex ?? DefaultVertexMain;
        _fragment = fragment;
        _hasVertexStage = vertex != null;
        // [malleus-environment] [malleus-vfx] the scene-wide ShaderGlobals (uniforms + helpers) in both stages of every custom
        // program and so of all its variants (instanced, skinned, shadow), as ShaderGlobals documents ("every Materials.Shader
        // program"). A shader that re-declares a global keeps compiling (deduped). Declare globals before creating custom
        // shaders (MALLEUS's kernel does it in Rend.Init).
        var g = ShaderGlobals.Glsl;
        if (g.Length > 0)
        {
            _vertexMain = g + SurfaceGlsl.DedupUniforms(g, _vertexMain);
            _fragment = g + SurfaceGlsl.DedupUniforms(g, _fragment);
        }
        // [attributes] custom `in float aFoo;` declarations in the vertex stage get engine-assigned locations per lane
        (_vertexMain, _attrDecls) = BdvEngine.AttributeLayout.Extract(_vertexMain, BuiltinAttributes);
        AttributeLayout = BdvEngine.AttributeLayout.Assign(_attrDecls, 0, WideStatic);
        Load(VertHeader + (AttributeLayout?.Declarations() ?? "") + _vertexMain, FragHeader + _fragment);
    }

    // [attributes]
    private readonly List<(string Type, string Name)> _attrDecls;
    private static readonly HashSet<string> BuiltinAttributes = new() { "a_pos", "a_normal", "a_uv", "a_color", "a_joints", "a_weights", "i_model", "i_normal", "i_color" };
    private string VariantDecls(SurfaceVariant v, out AttributeLayout? layout)
    {
        layout = BdvEngine.AttributeLayout.Assign(_attrDecls, (int)v, v == SurfaceVariant.Static && WideStatic);
        return layout?.Declarations() ?? "";
    }

    // [malleus-vfx] A vertex stage with more custom attributes than the static pool holds (5) takes the wide static pool
    // (12: the instance-matrix slots 5–11 are free in a static program) — e.g. GPU-analytic particles reading 9 vec4
    // lanes per instance from a Mesh.InstanceCount mesh. Such a program has no automatic-instancing twin (the instanced
    // lane holds 4): its InstancedVariant fails to build and the material draws per object, as before. Programs with ≤ 5
    // custom attributes keep the narrow pool (unchanged locations).
    private bool WideStatic => _attrDecls.Count > BdvEngine.AttributeLayout.PoolStatic.Length;

    public override void SetFrame(in FrameParams f) => BindFrame(this, f);

    public override void SetObject(in Matrix4x4 model, in Matrix4x4 normalMatrix, Material material)
    {
        SetUniform("u_model", model);
        SetUniform("u_normalMatrix", normalMatrix);
        BindMaterialInputs(this, material);
    }

    /// <summary>Frame uniforms of every variant (the surface frame is bound by the caller).</summary>
    private static void BindCustomFrame(Shader s, in FrameParams f)
    {
        s.SetUniform("u_proj", f.Proj);
        s.SetUniform("u_view", f.View);
        s.SetUniform("u_time", Time);
        s.SetUniform("u_cameraPos", f.ViewPos);
        var v = f.View;
        s.SetUniform("u_cameraRight", Vector3.Normalize(new Vector3(v.M11, v.M21, v.M31)));
        s.SetUniform("u_cameraUp", Vector3.Normalize(new Vector3(v.M12, v.M22, v.M32)));
        s.SetUniform("u_resolution", new Vector2(Gfx.FramebufferWidth, Gfx.FramebufferHeight));
        ShaderGlobals.Apply(s);   // [malleus-vfx] the globals' values (names the program doesn't use are skipped)
    }

    private void BindFrame(MeshShader self, in FrameParams f)
    {
        SetSurfaceFrame(f);
        BindCustomFrame(self, f);
    }

    internal static void BindMaterialInputs(Shader s, Material material)
    {
        s.SetUniform("u_color", material.ColorLinear);
        (material.DiffuseTexture ?? Materials3D.White).Activate(0);
        s.SetUniform("u_diffuse", 0);
        material.ApplyUniforms(s);
    }

    // ── variants ────────────────────────────────────────────────────────────────────────────

    private static string Patch(string src, string anchor, string with)
    {
        int i = src.IndexOf(anchor, StringComparison.Ordinal);
        if (i < 0)
            throw new InvalidOperationException($"GlslMeshShader: variant anchor not found: {anchor}");
        return src[..i] + with + src[(i + anchor.Length)..];
    }

    private const string AnchorVersion = "#version 410 core\n";
    private const string AnchorMatrices = "uniform mat4 u_proj, u_view, u_model, u_normalMatrix;";
    private const string AnchorStdTransform = "    vec4 world = u_model * vec4(a_pos, 1.0);\n    v_worldPos = world.xyz;\n    v_normal = (u_normalMatrix * vec4(a_normal, 0.0)).xyz;";

    /// <summary>The vertex header for a variant: same helpers, per-instance or skinned transform.</summary>
    private static string VariantHeader(SurfaceVariant v, bool shadow)
    {
        string h = VertHeader;
        string defs = (shadow ? "#define SHADOW_PASS\n" : "") + (v switch
        {
            SurfaceVariant.Instanced => "#define INSTANCED\n",
            SurfaceVariant.Skinned => "#define SKINNED\n#define MAX_JOINTS 64\n",
            _ => "",
        });
        h = Patch(h, AnchorVersion, AnchorVersion + defs);
        if (v == SurfaceVariant.Instanced)
            h = Patch(h, AnchorMatrices,
                "layout(location = 5) in mat4 i_model;      // consumes 5,6,7,8\n" +
                "layout(location = 9) in mat3 i_normal;     // consumes 9,10,11\n" +
                "uniform mat4 u_proj, u_view;\n#define u_model i_model\n#define u_normalMatrix mat4(i_normal)");
        if (v == SurfaceVariant.Skinned)
        {
            h = Patch(h, AnchorMatrices, AnchorMatrices + @"
layout(location = 3) in vec4 a_joints;
layout(location = 4) in vec4 a_weights;
" + SurfaceGlsl.JointBufferGlsl + @"
// Linear blend skinning matrix of this vertex (identity when it has no weights). bdvJoint(i) = joint i's matrix.
mat4 skinMatrix() {
    float wsum = dot(a_weights, vec4(1.0));
    if (wsum <= 1e-5) return mat4(1.0);
    vec4 w = a_weights / wsum;
    return w.x * bdvJoint(a_joints.x) + w.y * bdvJoint(a_joints.y)
         + w.z * bdvJoint(a_joints.z) + w.w * bdvJoint(a_joints.w);
}");
            h = Patch(h, AnchorStdTransform,
                "    mat4 skin = skinMatrix();\n" +
                "    vec4 world = u_model * (skin * vec4(a_pos, 1.0));\n    v_worldPos = world.xyz;\n" +
                "    v_normal = (u_normalMatrix * (skin * vec4(a_normal, 0.0))).xyz;");
        }
        return h;
    }

    /// <summary>Instanced twin (null if the GLSL doesn't compile that way — the material then draws one
    /// call per object, as before).</summary>
    public override InstancedMeshShader? InstancedVariant
    {
        get
        {
            if (_instanced != null || _instancedFailed)
                return _instanced;
            try
            {
                string decls = VariantDecls(SurfaceVariant.Instanced, out var layout);
                _instanced = new GlslInstancedVariant(Name + "_inst", VariantHeader(SurfaceVariant.Instanced, false) + decls + _vertexMain, FragHeader + _fragment) { AttributeLayout = layout };
            }
            catch (Exception e) { _instancedFailed = true; Console.WriteLine($"[render] {Name}: no instanced variant, drawing per object ({FirstLine(e.Message)})"); }
            return _instanced;
        }
    }

    // [wyrdmark-gpuinst] GPU-instance twins (InstancePool draws): the instanced variant's sources through GpuInstGlsl
    private Dictionary<(string layout, bool dither), InstancedMeshShader?>? _gi;
    private Dictionary<string, ShadowVariantShader?>? _giShadow;

    /// <summary>[wyrdmark-gpuinst] The GPU-instance twin of <see cref="InstancedVariant"/> for a pool's record layout (null if
    /// it does not build: the pool then skips this material's parts, reported once).</summary>
    internal InstancedMeshShader? GpuInstancedVariant(GpuInstLayout lay, bool dither)
    {
        _gi ??= new();
        if (_gi.TryGetValue((lay.Key, dither), out var s))
            return s;
        try
        {
            string decls = VariantDecls(SurfaceVariant.Instanced, out var layout);
            string vs = GpuInstGlsl.Vertex(VariantHeader(SurfaceVariant.Instanced, false) + decls + _vertexMain, lay);
            string fs = GpuInstGlsl.Fragment(FragHeader + _fragment, dither);
            s = new GlslInstancedVariant(Name + "_gi_" + lay.Key + (dither ? "_d" : ""), vs, fs) { AttributeLayout = GpuInstGlsl.Layout(layout, lay) };
        }
        catch (Exception e) { s = null; Console.WriteLine($"[render] {Name}: no GPU-instance variant ({FirstLine(e.Message)})"); }
        return _gi[(lay.Key, dither)] = s;
    }

    /// <summary>[wyrdmark-gpuinst] The GPU-instance twin of the instanced shadow variant (null without a vertex stage: the
    /// built-in depth twin is exact).</summary>
    internal ShadowVariantShader? GpuInstShadowVariant(GpuInstLayout lay)
    {
        if (!_hasVertexStage)
            return null;
        _giShadow ??= new();
        if (_giShadow.TryGetValue(lay.Key, out var s))
            return s;
        try
        {
            string decls = VariantDecls(SurfaceVariant.Instanced, out var layout);
            s = new ShadowVariantShader(Name + "_gi_shadow_" + lay.Key, GpuInstGlsl.Vertex(VariantHeader(SurfaceVariant.Instanced, true) + decls + _vertexMain, lay),
                                        GpuInstGlsl.Fragment(DepthShader.Frag, dither: false), SurfaceVariant.Instanced, fullMaterial: false)
            {
                AttributeLayout = GpuInstGlsl.Layout(layout, lay)
            };
        }
        catch (Exception e) { s = null; Console.WriteLine($"[render] {Name}: no GPU-instance shadow variant, casting the plain mesh ({FirstLine(e.Message)})"); }
        return _giShadow[lay.Key] = s;
    }

    /// <summary>Skinned twin (null if the GLSL doesn't compile that way — skinned meshes then fall back to
    /// the built-in skinned shader, as before).</summary>
    public override SkinnedMeshShader? SkinnedVariant
    {
        get
        {
            if (_skinned != null || _skinnedFailed)
                return _skinned;
            try
            {
                string decls = VariantDecls(SurfaceVariant.Skinned, out var layout);
                _skinned = new GlslSkinnedVariant(Name + "_skin", VariantHeader(SurfaceVariant.Skinned, false) + decls + _vertexMain, FragHeader + _fragment) { AttributeLayout = layout };
            }
            catch (Exception e) { _skinnedFailed = true; Console.WriteLine($"[render] {Name}: skinned variant failed, using the built-in skinned shader ({FirstLine(e.Message)})"); }
            return _skinned;
        }
    }

    /// <summary>Shadow twin running the material's vertex stage (none without one: the built-in depth
    /// pass is then exact).</summary>
    internal override ShadowVariantShader? ShadowVariant(SurfaceVariant v)
    {
        if (!_hasVertexStage || _shadowFailed[(int)v])
            return null;
        if (_shadow[(int)v] is { } s)
            return s;
        try
        {
            string decls = VariantDecls(v, out var layout);
            return _shadow[(int)v] = new ShadowVariantShader(Name + "_shadow_" + v.ToString().ToLowerInvariant(),
                VariantHeader(v, true) + decls + _vertexMain, DepthShader.Frag, v, fullMaterial: false)
            {
                AttributeLayout = layout
            };
        }
        catch (Exception e)
        {
            _shadowFailed[(int)v] = true;
            Console.WriteLine($"[render] {Name}: shadow variant failed, casting the plain mesh ({FirstLine(e.Message)})");
            return null;
        }
    }
    private readonly bool[] _shadowFailed = new bool[3];

    private static string FirstLine(string s)
    {
        int i = s.IndexOf('\n');
        return i < 0 ? s : s[..i];
    }

    private sealed class GlslInstancedVariant : InstancedMeshShader
    {
        public GlslInstancedVariant(string name, string vs, string fs) : base(name) => Load(vs, fs);
        public override void SetFrame(in FrameParams f)
        {
            SetSurfaceFrame(f);
            BindCustomFrame(this, f);
        }
        public override void SetMaterial(Material material) => BindMaterialInputs(this, material);
    }

    private sealed class GlslSkinnedVariant : SkinnedMeshShader
    {
        public GlslSkinnedVariant(string name, string vs, string fs) : base(name) => Load(vs, fs);
        public override void SetFrame(in FrameParams f)
        {
            SetSurfaceFrame(f);
            BindCustomFrame(this, f);
        }
        public override void SetObject(in Matrix4x4 model, in Matrix4x4 normalMatrix, Material material)
        {
            SetUniform("u_model", model);
            SetUniform("u_normalMatrix", normalMatrix);
            BindMaterialInputs(this, material);
        }
    }

    private const string VertHeader = @"#version 410 core
layout(location = 0) in vec3 a_pos;
layout(location = 1) in vec3 a_normal;
layout(location = 2) in vec2 a_uv;
layout(location = 12) in vec4 a_color;
#ifdef INSTANCED
layout(location = 13) in vec4 i_color;   // [attributes] per-instance colour (generic white unless supplied)
#else
#define i_color vec4(1.0)
#endif
uniform mat4 u_proj, u_view, u_model, u_normalMatrix;
uniform float u_time;
uniform vec3 u_cameraPos, u_cameraRight, u_cameraUp;
out vec2 v_uv; out vec3 v_normal; out vec3 v_worldPos; out vec4 v_color; out float v_viewDepth;

// Standard transform into the varyings; call first in a custom vertex main, then modify.
void standardVertex() {
    vec4 world = u_model * vec4(a_pos, 1.0);
    v_worldPos = world.xyz;
    v_normal = (u_normalMatrix * vec4(a_normal, 0.0)).xyz;
    v_uv = a_uv;
    v_color = a_color * i_color;
    vec4 view = u_view * world;
    v_viewDepth = -view.z;
    gl_Position = u_proj * view;
}

// Camera-facing quad: world position of a corner offset (in world units) from a world-space centre.
vec3 billboard(vec3 center, vec2 corner) { return center + u_cameraRight * corner.x + u_cameraUp * corner.y; }
void emitWorld(vec3 world) {
    v_worldPos = world;
    vec4 view = u_view * vec4(world, 1.0);
    v_viewDepth = -view.z;
    gl_Position = u_proj * view;
}
";

    private const string DefaultVertexMain = "void main() { standardVertex(); }";

    private static readonly string FragHeader = @"#version 410 core
#define MAX_LIGHTS " + MaxLights + @"
in vec2 v_uv; in vec3 v_normal; in vec3 v_worldPos; in vec4 v_color; in float v_viewDepth;
out vec4 fragColor;
uniform float u_time;
uniform vec3 u_cameraPos;
uniform vec2 u_resolution;
uniform vec4 u_color;
uniform sampler2D u_diffuse;
uniform int u_hdrOut;
uniform vec3 u_ambientColor;
uniform int u_lightCount;
uniform int u_lightType[MAX_LIGHTS];
uniform vec3 u_lightVec[MAX_LIGHTS];
uniform vec3 u_lightColor[MAX_LIGHTS];
uniform float u_lightRange[MAX_LIGHTS];
uniform float u_lightDecay[MAX_LIGHTS];
uniform vec3 u_lightDir[MAX_LIGHTS];
uniform vec2 u_lightCone[MAX_LIGHTS];
" + SkyShader.SkyGlsl + SkyShader.FogGlsl + @"
float attenuation(float dist, float range, float decay) {
    if (decay < 0.5) { float a = clamp(1.0 - dist / max(range, 1e-3), 0.0, 1.0); return a * a; }
    float f = 1.0 / max(pow(dist, decay), 0.01);
    if (range > 0.0) { float r = dist / range; float w = clamp(1.0 - r * r * r * r, 0.0, 1.0); f *= w * w; }
    return f;
}
vec3 lightAt(int i, vec3 p, out vec3 L) {
    if (u_lightType[i] == 0) { L = normalize(u_lightVec[i]); return u_lightColor[i]; }
    vec3 d = u_lightVec[i] - p; float dist = length(d); L = d / max(dist, 1e-4);
    float att = attenuation(dist, u_lightRange[i], u_lightDecay[i]);
    float srcR = u_lightDecay[i] > 0.5 ? length(u_lightDir[i]) - 1.0 : 0.0;
    if (srcR > 0.0) att *= max(pow(dist, u_lightDecay[i]), 0.01) / (pow(dist, u_lightDecay[i]) + srcR * srcR);
    if (u_lightType[i] == 2) att *= smoothstep(u_lightCone[i].x, u_lightCone[i].y, dot(-L, normalize(u_lightDir[i])));
    return u_lightColor[i] * att;
}
float hash(vec2 p) { return fract(sin(dot(p, vec2(127.1, 311.7))) * 43758.5453123); }
float hash3(vec3 p) { return fract(sin(dot(p, vec3(127.1, 311.7, 74.7))) * 43758.5453123); }
float noise(vec2 p) {
    vec2 i = floor(p), f = fract(p); vec2 u = f * f * (3.0 - 2.0 * f);
    return mix(mix(hash(i), hash(i + vec2(1, 0)), u.x), mix(hash(i + vec2(0, 1)), hash(i + vec2(1, 1)), u.x), u.y);
}
float noise3d(vec3 p) {
    vec3 i = floor(p), f = fract(p); vec3 u = f * f * (3.0 - 2.0 * f);
    float a = mix(mix(hash3(i), hash3(i + vec3(1,0,0)), u.x), mix(hash3(i + vec3(0,1,0)), hash3(i + vec3(1,1,0)), u.x), u.y);
    float b = mix(mix(hash3(i + vec3(0,0,1)), hash3(i + vec3(1,0,1)), u.x), mix(hash3(i + vec3(0,1,1)), hash3(i + vec3(1,1,1)), u.x), u.y);
    return mix(a, b, u.z);
}
float fbm(vec2 p) { float s = 0.0, a = 0.5; for (int i = 0; i < 5; i++) { s += a * noise(p); p *= 2.03; a *= 0.5; } return s; }
" + SurfaceGlsl.OutputGlsl + @"
// Final colour: fog + the right encoding for the target (linear HDR under post-fx, clamped display otherwise).
vec4 finalColor(vec3 linearColor, float alpha) {
    vec3 c = applyFog(linearColor, v_worldPos, u_cameraPos);
    if (u_hdrOut == 0) c = min(c, vec3(1.0));
    if (u_outMode != 0) c = outputTransform(c);
    return vec4(c, alpha);
}
";
}
