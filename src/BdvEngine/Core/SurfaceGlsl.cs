using System.Numerics;

namespace BdvEngine;

/// <summary>
/// The one surface shader every built-in 3D mesh shader is generated from — Unlit, Lit
/// (Blinn-Phong) and PBR, each as a static, instanced and skinned variant. Generating all nine from
/// one template is what keeps a skinned character, an instanced crate and a hand-placed prop shading
/// identically when a feature is added.
///
/// <para>Material inputs (all optional, each costs nothing when absent): base colour × texture ×
/// per-vertex colour, tangent-space normal map (no tangent attribute needed — the frame is derived
/// from screen-space derivatives), glTF ORM map (R occlusion, G roughness, B metalness), emissive
/// colour × emissive map, UV scale/offset, flat shading.</para>
///
/// <para>Lighting: up to <see cref="MeshShader.MaxLights"/> directional / point / spot lights with
/// either the legacy smooth window falloff or a physical inverse-square falloff (three.js
/// semantics, so intensities port 1:1), hemisphere ambient, and a cheap environment reflection
/// term so metals have something to reflect without a cubemap.</para>
///
/// <para>Output: linear HDR when post-processing is on (the post stack tonemaps and gamma-encodes
/// once), otherwise the legacy display output each family always had — so turning post-fx on no
/// longer tonemaps PBR surfaces twice, and turning it off changes nothing for existing scenes.</para>
/// </summary>
internal static partial class SurfaceGlsl
{
    /// <summary>Texture units. Unit 2 is the shadow map (<see cref="ShadowMap.ShadowTextureUnit"/>).</summary>
    public const int UnitDiffuse = 0, UnitNormal = 1, UnitOrm = 3, UnitEmissive = 4;
    /// <summary>three.js <c>alphaMap</c> (<see cref="Material.AlphaMap"/>): the top unit, clear of the custom-uniform
    /// units that count up from 5.</summary>
    public const int UnitAlphaMap = 15;

    // ── vertex stages ────────────────────────────────────────────────────────────────────────

    private const string VaryingsOut = "invariant gl_Position; out vec3 v_normal; out vec2 v_uv; out vec3 v_fragPos; out vec4 v_color;";

    public const string StaticVert = @"#version 410 core
layout(location = 0) in vec3 a_pos;
layout(location = 1) in vec3 a_normal;
layout(location = 2) in vec2 a_uv;
layout(location = 12) in vec4 a_color;
uniform mat4 u_proj, u_view, u_model, u_normalMatrix;
" + VaryingsOut + @"
void main() {
    vec4 world = u_model * vec4(a_pos, 1.0);
    gl_Position = u_proj * u_view * world;
    v_fragPos = world.xyz;
    v_normal = (u_normalMatrix * vec4(a_normal, 0.0)).xyz;
    v_uv = a_uv;
    v_color = a_color;
}";

    public const string InstancedVert = @"#version 410 core
layout(location = 0) in vec3 a_pos;
layout(location = 1) in vec3 a_normal;
layout(location = 2) in vec2 a_uv;
layout(location = 5) in mat4 i_model;      // consumes 5,6,7,8
layout(location = 9) in mat3 i_normal;     // consumes 9,10,11
layout(location = 12) in vec4 a_color;
layout(location = 13) in vec4 i_color;     // [attributes] per-instance colour (generic white unless supplied)
uniform mat4 u_proj, u_view;
" + VaryingsOut + @"
void main() {
    vec4 world = i_model * vec4(a_pos, 1.0);
    gl_Position = u_proj * u_view * world;
    v_fragPos = world.xyz;
    v_normal = i_normal * a_normal;
    v_uv = a_uv;
    v_color = a_color * i_color;
}";

    public const string SkinnedVert = @"#version 410 core
#define MAX_JOINTS 64
layout(location = 0) in vec3 a_pos;
layout(location = 1) in vec3 a_normal;
layout(location = 2) in vec2 a_uv;
layout(location = 3) in vec4 a_joints;
layout(location = 4) in vec4 a_weights;
layout(location = 12) in vec4 a_color;
uniform mat4 u_proj, u_view, u_model, u_normalMatrix;
" + JointBufferGlsl + VaryingsOut + @"

void main() {
    float wsum = dot(a_weights, vec4(1.0));
    mat4 skin;
    if (wsum > 1e-5) {
        vec4 w = a_weights / wsum;
        skin = w.x * bdvJoint(a_joints.x)
             + w.y * bdvJoint(a_joints.y)
             + w.z * bdvJoint(a_joints.z)
             + w.w * bdvJoint(a_joints.w);
    } else {
        skin = mat4(1.0);
    }
    vec4 world = u_model * (skin * vec4(a_pos, 1.0));
    gl_Position = u_proj * u_view * world;
    v_fragPos = world.xyz;
    v_normal = (u_normalMatrix * (skin * vec4(a_normal, 0.0))).xyz;
    v_uv = a_uv;
    v_color = a_color;
}";

    /// <summary>[materials] Skinning reads the frame's joint palettes from one buffer (GL buffer texture / WebGPU storage
    /// buffer, texture unit <see cref="UnitJointBuffer"/>): every skinned mesh of the frame is uploaded once, a draw only
    /// sets its first joint (<c>u_jointBase</c>), and a skin has no 64-joint cap on the GPU side.</summary>
    internal const string JointBufferGlsl = @"uniform samplerBuffer u_jointBuf;
uniform int u_jointBase;
mat4 bdvJoint(float j) {
    int b = (u_jointBase + int(j + 0.5)) * 4;
    return mat4(texelFetch(u_jointBuf, b), texelFetch(u_jointBuf, b + 1), texelFetch(u_jointBuf, b + 2), texelFetch(u_jointBuf, b + 3));
}
";
    /// <summary>[materials] Texture unit of the joint-palette buffer.</summary>
    public const int UnitJointBuffer = 14;

    // ── fragment stage ───────────────────────────────────────────────────────────────────────

    /// <summary>The built-in fragment stage of <paramref name="shading"/> for frame variant <paramref name="frameKey"/>
    /// (<see cref="SurfaceFrame"/>: which shadow maps / probe the program declares and samples).</summary>
    public static string Fragment(MaterialShading shading, int frameKey = SurfaceFrame.Legacy) => $"#version 410 core\n#define MAX_LIGHTS {MeshShader.MaxLights}\n" +
        (shading switch
        {
            MaterialShading.Unlit => "#define SHADING_UNLIT\n",
            MaterialShading.Pbr => "#define SHADING_PBR\n",
            _ => "#define SHADING_LIT\n"
        }) +
        SurfaceFrame.Defines(SurfaceFrame.For(shading, frameKey)) + SurfaceFrame.Strip(FragBody, frameKey);   // [malleus-perf2] solid variants

    private const string FragBody = FragDecls + FragMain;

    /// <summary>Everything the fragment stage declares before <c>main</c>: inputs, material and frame
    /// uniforms, and the lighting helpers (also visible to a <see cref="SurfaceHook"/>'s code).
    /// [integration] The frame-wide samplers and their code exist only in the variants that use them
    /// (<c>BDV_SUN_SHADOW</c> 0 none / 1 box / 2 cascades, <c>BDV_SPOT_SHADOWS</c> 0–2, <c>BDV_POINT_SHADOWS</c>, <c>BDV_IBL</c>;
    /// <see cref="SurfaceFrame"/>); the helpers (<c>sunVisibility</c>, <c>lightVisibility</c>, <c>cascadeVisibility</c>,
    /// <c>spotShadowVisibility</c>, <c>pointShadowVisibility</c>) are always defined, returning 1 for an absent feature.</summary>
    private const string FragDecls = @"
#ifndef BDV_SUN_SHADOW
#define BDV_SUN_SHADOW 1
#endif
#ifndef BDV_SPOT_SHADOWS
#define BDV_SPOT_SHADOWS 2
#endif
#ifndef BDV_POINT_SHADOWS
#define BDV_POINT_SHADOWS 0
#endif
#ifndef BDV_IBL
#define BDV_IBL 0
#endif
in vec3 v_normal; in vec2 v_uv; in vec3 v_fragPos; in vec4 v_color;
out vec4 fragColor;

uniform vec4 u_color;
uniform sampler2D u_diffuse;
uniform float u_alphaCutoff;
uniform vec4 u_uvTransform;                // xy = scale, zw = offset

uniform sampler2D u_normalMap;  uniform int u_hasNormalMap; uniform float u_normalScale;
uniform sampler2D u_ormMap;     uniform int u_hasOrmMap;    uniform float u_aoStrength;
uniform sampler2D u_emissiveMap; uniform int u_hasEmissiveMap;
uniform sampler2D u_alphaMap;                                 // three alphaMap: GREEN channel multiplies alpha
// Per-material flags in one uniform (one call per draw): 1 = ignore the shadow map (receiveShadow = false),
// 2 = opaque/cutout blend (three writes alpha 1), 4 = has an alpha map.
uniform int u_matFlags;
uniform vec3 u_emissive;                   // linear, intensity folded in
uniform int u_flatShading;
uniform float u_metallic, u_roughness, u_envIntensity;
uniform int u_hdrOut;
" + SurfaceDetail.Glsl + @"
#ifndef SHADING_UNLIT
uniform vec3 u_ambientColor, u_ambientGround, u_viewPos;
uniform vec3 u_orthoViewDir;                // non-zero for orthographic 3D cameras (three: isOrthographic → constant view dir)
uniform int u_hemiAmbient;
uniform int u_hasAmbCube;
uniform vec3 u_ambPX, u_ambNX, u_ambPY, u_ambNY, u_ambPZ, u_ambNZ;
uniform vec3 u_envSky, u_envGround;
uniform float u_envSpecular, u_envDielectric;
uniform int u_lightCount;
uniform int u_lightRangeCut;               // [malleus-perf2] 1: skip a light's maths beyond its range (it adds exactly 0 there)
uniform int u_lightType[MAX_LIGHTS];       // 0 directional, 1 point, 2 spot
uniform vec3 u_lightVec[MAX_LIGHTS];       // directional: toward light; point/spot: position
uniform vec3 u_lightColor[MAX_LIGHTS];     // colour * intensity
uniform float u_lightRange[MAX_LIGHTS];
uniform float u_lightDecay[MAX_LIGHTS];    // 0 = smooth window (legacy), 2 = inverse square (physical)
uniform vec3 u_lightDir[MAX_LIGHTS];       // spot: direction the light travels
uniform vec2 u_lightCone[MAX_LIGHTS];      // spot: cos(outer), cos(inner)
const float PI = 3.14159265359;
" + SkyShader.SkyGlsl + SkyShader.FogGlsl + BouncedLight.Glsl + @"
uniform int u_shadowOn;
uniform mat4 u_lightViewProj;
#if BDV_SUN_SHADOW == 1
uniform sampler2D u_shadowMap;
#endif
uniform float u_shadowBias, u_shadowTexel, u_shadowSoft, u_shadowStrength;
uniform float u_shadowNormalBias;           // world units along the vertex normal (three shadow.normalBias)
uniform int u_shadowFilter;                 // 0 legacy 3x3, 1 three.js r186 PCFShadowMap

#if BDV_SUN_SHADOW == 1
// three.js r186 PCFShadowMap: a LINEAR depth-compare sampler (2x2 bilinear PCF, clamp to edge), sampled
// at 5 Vogel-disk points rotated per pixel by interleaved-gradient noise.
float shadowCmp2x2(vec2 uv, float z) {
    ivec2 sz = textureSize(u_shadowMap, 0);
    vec2 st = uv * vec2(sz) - 0.5;
    vec2 i0 = floor(st);
    vec2 f = st - i0;
    ivec2 b = ivec2(i0), hi = sz - 1;
    float s00 = z <= texelFetch(u_shadowMap, clamp(b, ivec2(0), hi), 0).r ? 1.0 : 0.0;
    float s10 = z <= texelFetch(u_shadowMap, clamp(b + ivec2(1, 0), ivec2(0), hi), 0).r ? 1.0 : 0.0;
    float s01 = z <= texelFetch(u_shadowMap, clamp(b + ivec2(0, 1), ivec2(0), hi), 0).r ? 1.0 : 0.0;
    float s11 = z <= texelFetch(u_shadowMap, clamp(b + ivec2(1, 1), ivec2(0), hi), 0).r ? 1.0 : 0.0;
    return mix(mix(s00, s10, f.x), mix(s01, s11, f.x), f.y);
}
float threeShadow(vec3 pr) {
    float z = pr.z + u_shadowBias;
    bool inFrustum = pr.x >= 0.0 && pr.x <= 1.0 && pr.y >= 0.0 && pr.y <= 1.0;
    if (!(inFrustum && z <= 1.0)) return 1.0;
    float radius = u_shadowSoft * u_shadowTexel;
    float phi = fract(52.9829189 * fract(dot(gl_FragCoord.xy, vec2(0.06711056, 0.00583715)))) * 6.283185307179586;
    float s = 0.0;
    for (int i = 0; i < 5; i++) {
        float r = sqrt((float(i) + 0.5) / 5.0);
        float th = float(i) * 2.399963229728653 + phi;
        s += shadowCmp2x2(pr.xy + vec2(cos(th), sin(th)) * r * radius, z);
    }
    return mix(1.0, s * 0.2, u_shadowStrength);
}
#endif

" + ShadowsGlsl + @"
#if BDV_SUN_SHADOW == 1
// Receive flag, normal bias or the three.js filter: everything beyond the original lookup lives here, so the
// original function below compiles to exactly the code (and bits) it always did.
float sunVisibilityExt(vec3 fragPos, vec3 N, vec3 L) {
    if ((u_matFlags & 1) != 0) return 1.0;
    vec3 sp = fragPos + (u_shadowNormalBias != 0.0 ? normalize(v_normal) * u_shadowNormalBias : vec3(0.0));
    vec4 lp = u_lightViewProj * vec4(sp, 1.0);
    vec3 pr = lp.xyz / lp.w;
    pr = pr * 0.5 + 0.5;
    if (u_shadowFilter == 1) return threeShadow(pr);
    if (pr.z > 1.0) return 1.0;
    float ndl = clamp(dot(N, L), 0.0, 1.0);
    float bias = max(u_shadowBias * (1.0 - ndl), u_shadowBias * 0.15);
    float lit = 0.0;
    for (int x = -1; x <= 1; ++x)
        for (int y = -1; y <= 1; ++y) {
            vec2 off = vec2(float(x), float(y)) * u_shadowTexel * u_shadowSoft;
            float d = texture(u_shadowMap, pr.xy + off).r;
            lit += (pr.z - bias) > d ? 0.0 : 1.0;
        }
    lit /= 9.0;
    return mix(1.0 - u_shadowStrength, 1.0, lit);
}
#endif

float sunVisibility(vec3 fragPos, vec3 N, vec3 L) {
#if BDV_SUN_SHADOW == 0
    return 1.0;
#elif BDV_SUN_SHADOW == 2
    if (u_shadowOn == 0) return 1.0;
    if (u_shadowCsmCount > 0) return cascadeVisibility(fragPos, N, L);   // [shadows]
    return 1.0;
#else
    if (u_shadowOn == 0) return 1.0;
    if (u_shadowFilter != 0 || u_shadowNormalBias != 0.0 || (u_matFlags & 1) != 0) return sunVisibilityExt(fragPos, N, L);
    vec4 lp = u_lightViewProj * vec4(fragPos, 1.0);
    vec3 pr = lp.xyz / lp.w;
    pr = pr * 0.5 + 0.5;
    if (pr.z > 1.0) return 1.0;
    float ndl = clamp(dot(N, L), 0.0, 1.0);
    float bias = max(u_shadowBias * (1.0 - ndl), u_shadowBias * 0.15);
    float lit = 0.0;
    for (int x = -1; x <= 1; ++x)
        for (int y = -1; y <= 1; ++y) {
            vec2 off = vec2(float(x), float(y)) * u_shadowTexel * u_shadowSoft;
            float d = texture(u_shadowMap, pr.xy + off).r;
            lit += (pr.z - bias) > d ? 0.0 : 1.0;
        }
    lit /= 9.0;
    return mix(1.0 - u_shadowStrength, 1.0, lit);
#endif
}

" + SpotShadowGlsl + @"
// Cel shading (WorldEnvironment.ToonBands): quantize direct N·L into hand-drawn light bands.
uniform float u_toonBands, u_toonSoft;
float toonNL(float x) {
    if (u_toonBands < 0.5) return x;
    float b = u_toonBands;
    float y = x * b;
    float f = floor(y);
    float t = smoothstep(0.5 - u_toonSoft * b, 0.5 + u_toonSoft * b, fract(y));
    return clamp((f + t) / (b - 0.6), 0.0, 1.0);
}

// Distance attenuation. decay 0: the engine's original smooth window. decay > 0: physical
// inverse-power falloff with three.js's smooth range cutoff, so a light ported from three.js with
// the same intensity/distance/decay looks the same.
float attenuation(float dist, float range, float decay) {
    if (decay < 0.5) {
        float a = clamp(1.0 - dist / max(range, 1e-3), 0.0, 1.0);
        return a * a;
    }
    float f = 1.0 / max(pow(dist, decay), 0.01);
    if (range > 0.0) {
        float r = dist / range;
        float w = clamp(1.0 - r * r * r * r, 0.0, 1.0);
        f *= w * w;
    }
    return f;
}

// Direction toward light i and its attenuated radiance at p.
vec3 lightAt(int i, vec3 p, out vec3 L) {
    if (u_lightType[i] == 0) { L = normalize(u_lightVec[i]); return u_lightColor[i]; }
    vec3 d = u_lightVec[i] - p;
    float dist = length(d);
    L = d / max(dist, 1e-4);
    // [malleus-perf2] at or beyond its range attenuation() is exactly 0 in both falloff models (the window and three's cutoff
    // clamp to 0 there), so the radiance is exactly 0: return it without the pow / cone / source-radius maths
    if (u_lightRangeCut != 0 && u_lightRange[i] > 0.0 && dist >= u_lightRange[i]) return vec3(0.0);
    float att = attenuation(dist, u_lightRange[i], u_lightDecay[i]);
    float srcR = u_lightDecay[i] > 0.5 ? length(u_lightDir[i]) - 1.0 : 0.0;   // [materials] LightComponent.SourceRadius
    if (srcR > 0.0) att *= max(pow(dist, u_lightDecay[i]), 0.01) / (pow(dist, u_lightDecay[i]) + srcR * srcR);
    if (u_lightType[i] == 2) {
        float cd = dot(-L, normalize(u_lightDir[i]));
        att *= smoothstep(u_lightCone[i].x, u_lightCone[i].y, cd);
    }
    return u_lightColor[i] * att;
}

vec3 ambientAt(vec3 N) {
    vec3 a = u_hemiAmbient != 0 ? mix(u_ambientGround, u_ambientColor, N.y * 0.5 + 0.5) : u_ambientColor;
    if (u_hasAmbCube != 0) {
        vec3 n2 = N * N;
        a += n2.x * (N.x >= 0.0 ? u_ambPX : u_ambNX) + n2.y * (N.y >= 0.0 ? u_ambPY : u_ambNY) + n2.z * (N.z >= 0.0 ? u_ambPZ : u_ambNZ);
    }
#ifdef BDV_BOUNCE
    vec4 bounced = bdvBounced(v_fragPos, N);
    a = a * bounced.a + bounced.rgb;
#endif
    return a;
}
#endif

// Tangent frame from screen-space derivatives (Schüler, 'Normal mapping without precomputed
// tangents'): works on any mesh with UVs, procedural or imported, with no tangent attribute.
mat3 cotangentFrame(vec3 N, vec3 p, vec2 uv) {
    vec3 dp1 = dFdx(p), dp2 = dFdy(p);
    vec2 duv1 = dFdx(uv), duv2 = dFdy(uv);
    vec3 dp2perp = cross(dp2, N), dp1perp = cross(N, dp1);
    vec3 T = dp2perp * duv1.x + dp1perp * duv2.x;
    vec3 B = dp2perp * duv1.y + dp1perp * duv2.y;
    float invmax = inversesqrt(max(max(dot(T, T), dot(B, B)), 1e-12));
    return mat3(T * invmax, B * invmax, N);
}
" + OutputGlsl + @"
";

    /// <summary>Spot-light shadows (<see cref="LightComponent.CastShadows"/>): up to two perspective depth maps, the layers of
    /// ONE depth array (<see cref="SpotShadowMaps"/>, unit <see cref="SpotShadowMaps.TextureUnit"/>; each slot renders into its
    /// own resolution's corner, <c>u_shadowSpotRes</c>), filtered like three.js r186 PCFShadowMap (5 IGN-rotated Vogel taps
    /// of 2×2 bilinear compares), with three's bias / normal-bias semantics. <c>lightVisibility(i, p, N, L)</c> is the shadow
    /// factor of light <c>i</c>: the sun (light 0), a shadowed spot or a shadowed point light, 1 otherwise. [integration] Only
    /// the variants with shadowed spots (<c>BDV_SPOT_SHADOWS</c> &gt; 0) declare the array; the others run no spot code.</summary>
    internal const string SpotShadowGlsl = @"
#if BDV_SPOT_SHADOWS > 0
uniform int u_shadowSpotCount;
uniform int u_shadowSpotLight0, u_shadowSpotLight1;
uniform mat4 u_shadowSpotVP0, u_shadowSpotVP1;
uniform vec4 u_shadowSpotP0, u_shadowSpotP1;       // bias, normal bias (world units), radius (texels), strength
uniform vec2 u_shadowSpotRes;                      // texels per side of slot 0, 1 (each slot fills its corner of the array)
uniform sampler2DArray u_shadowSpots;

float spotShadowCmp(vec2 uv, float z, int layer, float res) {
    ivec2 sz = ivec2(int(res));
    vec2 st = uv * vec2(sz) - 0.5;
    vec2 i0 = floor(st);
    vec2 f = st - i0;
    ivec2 b = ivec2(i0), hi = sz - 1;
    float s00 = z <= texelFetch(u_shadowSpots, ivec3(clamp(b, ivec2(0), hi), layer), 0).r ? 1.0 : 0.0;
    float s10 = z <= texelFetch(u_shadowSpots, ivec3(clamp(b + ivec2(1, 0), ivec2(0), hi), layer), 0).r ? 1.0 : 0.0;
    float s01 = z <= texelFetch(u_shadowSpots, ivec3(clamp(b + ivec2(0, 1), ivec2(0), hi), layer), 0).r ? 1.0 : 0.0;
    float s11 = z <= texelFetch(u_shadowSpots, ivec3(clamp(b + ivec2(1, 1), ivec2(0), hi), layer), 0).r ? 1.0 : 0.0;
    return mix(mix(s00, s10, f.x), mix(s01, s11, f.x), f.y);
}
// light-space (uv, depth) of p for a spot shadow camera; depth > 1 = no shadow information
vec3 spotShadowCoord(mat4 vp, vec4 P, vec3 p) {
    vec4 lp = vp * vec4(p + normalize(v_normal) * P.y, 1.0);
    if (lp.w <= 1e-5) return vec3(0.0, 0.0, 2.0);
    return lp.xyz / lp.w * 0.5 + 0.5;
}
float spotShadowVisibility(int i, vec3 p) {
    if (u_shadowSpotCount <= 0 || (u_matFlags & 1) != 0) return 1.0;
#if BDV_SPOT_SHADOWS > 1
    int slot = i == u_shadowSpotLight0 ? 0 : (u_shadowSpotCount > 1 && i == u_shadowSpotLight1 ? 1 : -1);
#else
    int slot = i == u_shadowSpotLight0 ? 0 : -1;
#endif
    if (slot < 0) return 1.0;
    vec4 P = slot == 0 ? u_shadowSpotP0 : u_shadowSpotP1;
    vec3 pr = spotShadowCoord(slot == 0 ? u_shadowSpotVP0 : u_shadowSpotVP1, P, p);
    float z = pr.z + P.x;
    if (!(pr.x >= 0.0 && pr.x <= 1.0 && pr.y >= 0.0 && pr.y <= 1.0 && z <= 1.0)) return 1.0;
    float res = slot == 0 ? u_shadowSpotRes.x : u_shadowSpotRes.y;
    float texel = 1.0 / res;
    float radius = P.z * texel;
    float phi = fract(52.9829189 * fract(dot(gl_FragCoord.xy, vec2(0.06711056, 0.00583715)))) * 6.283185307179586;
    float s = 0.0;
    for (int k = 0; k < 5; k++) {
        float r = sqrt((float(k) + 0.5) / 5.0);
        float th = float(k) * 2.399963229728653 + phi;
        vec2 uv = pr.xy + vec2(cos(th), sin(th)) * r * radius;
        s += spotShadowCmp(uv, z, slot, res);
    }
    return mix(1.0, s * 0.2, P.w);
}
#else
float spotShadowVisibility(int i, vec3 p) { return 1.0; }
#endif
// shadow factor of light i: the sun (light 0), a shadowed spot or [shadows] point light; 1 for every other light
float lightVisibility(int i, vec3 p, vec3 N, vec3 L) {
    if (i == 0) return sunVisibility(p, N, L);
#if BDV_SPOT_SHADOWS > 0 || BDV_POINT_SHADOWS
    float v = spotShadowVisibility(i, p);
  #if BDV_POINT_SHADOWS
    if (u_shadowPointCount > 0) v *= pointShadowVisibility(i, p);
  #endif
    return v;
#else
    return 1.0;
#endif
}
";

    /// <summary>
    /// Display output in the shader (three.js rendering straight to a canvas: <c>tonemapping_fragment</c> +
    /// <c>colorspace_fragment</c> per material, so translucent surfaces blend in display space). Off unless the
    /// frame asks for it (<c>u_outMode</c> = 1; the colour is then linear on entry), e.g.
    /// <see cref="SnapshotOutput.Display"/>. <c>u_threeAlpha</c>: opaque/cutout surfaces write alpha 1 like three.
    /// Shared by the surface shader and <see cref="GlslMeshShader"/>.
    /// </summary>
    internal const string OutputGlsl = @"
uniform int u_outMode, u_outTonemap, u_outSrgb, u_threeAlpha;
uniform float u_outExposure, u_outGamma;
vec3 outRRTAndODTFit(vec3 v) {
    vec3 a = v * (v + 0.0245786) - 0.000090537;
    vec3 b = v * (0.983729 * v + 0.4329510) + 0.238081;
    return a / b;
}
vec3 outTonemap(vec3 color) {
    if (u_outTonemap == 0) return color;                                         // NoToneMapping (no exposure either)
    color *= u_outExposure;
    if (u_outTonemap == 1) return clamp(color / (vec3(1.0) + color), 0.0, 1.0);   // three ReinhardToneMapping
    if (u_outTonemap == 2) {                                                     // engine Aces (Narkowicz fit)
        return clamp((color * (2.51 * color + 0.03)) / (color * (2.43 * color + 0.59) + 0.14), 0.0, 1.0);
    }
    if (u_outTonemap == 3) {                                                     // three ACESFilmicToneMapping
        const mat3 ACESInputMat = mat3(vec3(0.59719, 0.07600, 0.02840), vec3(0.35458, 0.90834, 0.13383), vec3(0.04823, 0.01566, 0.83777));
        const mat3 ACESOutputMat = mat3(vec3(1.60475, -0.10208, -0.00327), vec3(-0.53108, 1.10813, -0.07276), vec3(-0.07367, -0.00605, 1.07602));
        color /= 0.6;
        color = ACESInputMat * color;
        color = outRRTAndODTFit(color);
        color = ACESOutputMat * color;
        return clamp(color, 0.0, 1.0);
    }
    if (u_outTonemap == 4) {                                                     // three NeutralToneMapping (Khronos PBR Neutral)
        const float StartCompression = 0.8 - 0.04;
        const float Desaturation = 0.15;
        float x = min(color.r, min(color.g, color.b));
        float offset = x < 0.08 ? x - 6.25 * x * x : 0.04;
        color -= offset;
        float peak = max(color.r, max(color.g, color.b));
        if (peak < StartCompression) return color;
        float d = 1.0 - StartCompression;
        float newPeak = 1.0 - d * d / (peak + d - StartCompression);
        color *= newPeak / peak;
        float g = 1.0 - 1.0 / (Desaturation * (peak - newPeak) + 1.0);
        return mix(color, vec3(newPeak), g);
    }
    return color;
}
vec3 outputTransform(vec3 c) {
    c = max(outTonemap(c), vec3(0.0));
    if (u_outSrgb != 0) {                                                        // three sRGBTransferOETF
        return mix(pow(c, vec3(0.41666)) * 1.055 - vec3(0.055), c * 12.92, vec3(lessThanEqual(c, vec3(0.0031308))));
    }
    return pow(c, vec3(1.0 / max(u_outGamma, 0.01)));
}
";

    private const string FragMain = @"
void main() {
    vec2 uv = v_uv * u_uvTransform.xy + u_uvTransform.zw;
    vec4 base = bdvTexture(u_diffuse, uv) * u_color * v_color;
    if ((u_matFlags & 4) != 0) base.a *= bdvTexture(u_alphaMap, uv).g;
    if (u_alphaCutoff > 0.0 && base.a < u_alphaCutoff) discard;
    vec3 albedo = base.rgb;

    vec3 emissive = u_emissive;
    if (u_hasEmissiveMap != 0) emissive *= bdvTexture(u_emissiveMap, uv).rgb;

#ifdef SHADING_UNLIT
    vec3 color = albedo + emissive;
    if (u_hdrOut == 0) color = min(color, vec3(1.0));
    fragColor = vec4(color, base.a);
#else
    vec3 N = u_flatShading != 0 ? normalize(cross(dFdx(v_fragPos), dFdy(v_fragPos))) : normalize(v_normal);
    if (!gl_FrontFacing && u_flatShading == 0) N = -N;
    vec3 V = dot(u_orthoViewDir, u_orthoViewDir) > 0.5 ? u_orthoViewDir : normalize(u_viewPos - v_fragPos);
    if (u_hasNormalMap != 0) {
        vec3 m = bdvTexture(u_normalMap, uv).xyz * 2.0 - 1.0;
        // glTF / OpenGL maps: green points UP the image. Engine UVs run v-down (image row 0 at
        // v = 0, as glTF), and the cotangent frame's B follows +v, so green maps to -B.
        // (three.js's GLTFLoader does the same with normalScale.y = -1.)
        m.y = -m.y;
        m.xy *= u_normalScale;
        N = normalize(cotangentFrame(N, -V, uv) * m);
    }
    float ao = 1.0, rough = u_roughness, metal = u_metallic;
    if (u_hasOrmMap != 0) {
        vec3 orm = bdvTexture(u_ormMap, uv).rgb;
        ao = mix(1.0, orm.r, u_aoStrength);
        rough *= orm.g;
        metal *= orm.b;
    }
    rough = clamp(rough, 0.04, 1.0);

  #ifdef SHADING_PBR
    vec3 F0 = mix(vec3(0.04), albedo, metal);
    float ndv = max(dot(N, V), 1e-4);
    vec3 Lo = vec3(0.0);
    for (int i = 0; i < u_lightCount; i++) {
        vec3 L;
        vec3 radiance = lightAt(i, v_fragPos, L);
        float ndl = max(dot(N, L), 0.0);
        if (ndl <= 0.0) continue;
        vec3 H = normalize(V + L);
        float a = rough * rough, a2 = a * a;
        float ndh = max(dot(N, H), 0.0);
        float dd = ndh * ndh * (a2 - 1.0) + 1.0;
        float NDF = a2 / max(PI * dd * dd, 1e-6);
        float k = (rough + 1.0) * (rough + 1.0) / 8.0;
        float G = (ndv / (ndv * (1.0 - k) + k)) * (ndl / (ndl * (1.0 - k) + k));
        vec3 F = F0 + (1.0 - F0) * pow(clamp(1.0 - max(dot(H, V), 0.0), 0.0, 1.0), 5.0);
        vec3 spec = (NDF * G * F) / max(4.0 * ndv * ndl, 1e-4);
        vec3 kd = (vec3(1.0) - F) * (1.0 - metal);
        float vis = lightVisibility(i, v_fragPos, N, L);
        Lo += (kd * albedo / PI + spec) * radiance * toonNL(ndl) * vis;
    }
    vec3 color = ambientAt(N) * albedo * (1.0 - metal * 0.9) * ao + Lo;
    if (u_envSpecular > 0.0) {
        // Fake IBL: a studio-ish environment — ground/sky gradient, a bright horizon band and an
        // overhead softbox — whose features widen and fade toward the average with roughness, so
        // polished metal shows crisp bands and rough metal a soft sheen.
        vec3 R = reflect(-V, N);
        float bw = mix(0.07, 0.6, rough);
        vec3 env = mix(u_envGround, u_envSky, smoothstep(-bw, bw * 0.5, R.y));
        env += u_envSky * (0.9 * exp(-(R.y - 0.05) * (R.y - 0.05) / (bw * bw)) * (1.0 - 0.6 * rough));
        env += u_envSky * (1.4 * pow(max(R.y, 0.0), mix(24.0, 2.0, rough)) * (1.0 - 0.7 * rough));
        env = mix(env, (u_envGround + u_envSky) * 0.6, rough * rough * 0.8);
        vec3 Fr = F0 + (max(vec3(1.0 - rough), F0) - F0) * pow(1.0 - ndv, 5.0);
        color += env * Fr * u_envSpecular * u_envIntensity * ao * mix(u_envDielectric, 1.0, metal);
    }
  #else
    vec3 lit = ambientAt(N) * ao;
    vec3 specAcc = vec3(0.0);
    float shininess = mix(96.0, 4.0, rough);
    for (int i = 0; i < u_lightCount; i++) {
        vec3 L;
        vec3 radiance = lightAt(i, v_fragPos, L);
        float diff = max(dot(N, L), 0.0);
        vec3 H = normalize(L + V);
        float spec = pow(max(dot(N, H), 0.0), shininess) * 0.5 * (1.0 - rough * 0.5);
        float vis = lightVisibility(i, v_fragPos, N, L);
        lit += toonNL(diff) * radiance * vis;
        specAcc += spec * radiance * vis;
    }
    vec3 color = lit * albedo + specAcc;
  #endif

    color += emissive;
    if (u_hdrOut != 0) {
        fragColor = vec4(applyFog(color, v_fragPos, u_viewPos), base.a);
    } else {
  #ifdef SHADING_PBR
        color = color / (color + vec3(1.0));
        color = pow(color, vec3(1.0 / 2.2));
  #endif
        fragColor = vec4(applyFog(color, v_fragPos, u_viewPos), base.a);
    }
#endif
    if (u_outMode != 0) fragColor.rgb = outputTransform(fragColor.rgb);
    if (u_threeAlpha != 0 && (u_matFlags & 2) != 0) fragColor.a = 1.0;
}";

    // ── per-material binding (shared by every variant) ─────────────────────────────────────

    /// <summary>The <c>u_matFlags</c> bits of a material; <paramref name="receive"/> overrides its receive-shadow flag
    /// (per-object <c>ReceiveShadows</c>).</summary>
    internal static int MaterialFlags(Material m, bool? receive = null)
        => ((receive ?? m.ReceiveShadows) ? 0 : 1)
         | (m.Blend is BlendMode.Opaque or BlendMode.Cutout ? 2 : 0)
         | (m.AlphaMap != null ? 4 : 0)
         | (m.FastShadowFilter ? 8 : 0);   // [wyrdmark-ocean]

    /// <summary>Bind every per-material input the surface shader reads. Called from the
    /// SetObject / SetMaterial of all nine built-in variants.</summary>
    public static void BindMaterial(Shader s, Material m)
    {
        // [perf] locations resolved once per program (the same GL calls as by name, no per-draw name lookups)
        var u = s.LocationCache as MaterialLocations ?? (MaterialLocations)(s.LocationCache = new MaterialLocations(s));
        s.SetUniform(u.Color, m.ColorLinear);
        s.SetUniform(u.Cutoff, m.EffectiveCutoff);
        s.SetUniform(u.Flags, MaterialFlags(m));
        s.SetUniform(u.UvT, new Vector4(m.UvScale.X, m.UvScale.Y, m.UvOffset.X, m.UvOffset.Y));
        s.SetUniform(u.Metallic, m.Metallic);
        s.SetUniform(u.Roughness, m.Roughness);
        s.SetUniform(u.Flat, m.FlatShading ? 1 : 0);
        s.SetUniform(u.EnvIntensity, m.EnvIntensity);
        s.SetUniform(u.Emissive, m.Emissive * m.EmissiveIntensity);

        var diffuse = m.DiffuseTexture ?? Materials3D.White;
        diffuse.Activate(UnitDiffuse);
        s.SetUniform(u.Diffuse, UnitDiffuse);

        var nrm = m.NormalTexture;
        s.SetUniform(u.HasNormal, nrm != null ? 1 : 0);
        s.SetUniform(u.NormalMap, UnitNormal);
        s.SetUniform(u.NormalScale, m.NormalScale);
        (nrm ?? Materials3D.White).Activate(UnitNormal);

        var orm = m.OrmTexture;
        s.SetUniform(u.HasOrm, orm != null ? 1 : 0);
        s.SetUniform(u.OrmMap, UnitOrm);
        s.SetUniform(u.Ao, m.AoStrength);
        (orm ?? Materials3D.White).Activate(UnitOrm);

        var em = m.EmissiveTexture;
        s.SetUniform(u.HasEm, em != null ? 1 : 0);
        s.SetUniform(u.EmMap, UnitEmissive);
        (em ?? Materials3D.White).Activate(UnitEmissive);

        // Only materials with an alpha map touch its unit; without one the flag keeps the sampler unread.
        if (m.AlphaMap is { } am)
        {
            s.SetUniform(u.AlphaMap, UnitAlphaMap);
            am.Activate(UnitAlphaMap);
        }

        Gfx.Ctx.ActiveTexture(Silk.NET.OpenGL.TextureUnit.Texture0);
    }

    /// <summary>[perf] The surface program's per-material / per-object uniform locations (see <see cref="Shader.Uniform"/>).</summary>
    internal sealed class MaterialLocations
    {
        public readonly Shader.Location Color, Cutoff, Flags, UvT, Metallic, Roughness, Flat, EnvIntensity, Emissive, Diffuse,
            HasNormal, NormalMap, NormalScale, HasOrm, OrmMap, Ao, HasEm, EmMap, AlphaMap, Model, NormalMatrix;
        public MaterialLocations(Shader s)
        {
            Color = s.Uniform("u_color");
            Cutoff = s.Uniform("u_alphaCutoff");
            Flags = s.Uniform("u_matFlags");
            UvT = s.Uniform("u_uvTransform");
            Metallic = s.Uniform("u_metallic");
            Roughness = s.Uniform("u_roughness");
            Flat = s.Uniform("u_flatShading");
            EnvIntensity = s.Uniform("u_envIntensity");
            Emissive = s.Uniform("u_emissive");
            Diffuse = s.Uniform("u_diffuse");
            HasNormal = s.Uniform("u_hasNormalMap");
            NormalMap = s.Uniform("u_normalMap");
            NormalScale = s.Uniform("u_normalScale");
            HasOrm = s.Uniform("u_hasOrmMap");
            OrmMap = s.Uniform("u_ormMap");
            Ao = s.Uniform("u_aoStrength");
            HasEm = s.Uniform("u_hasEmissiveMap");
            EmMap = s.Uniform("u_emissiveMap");
            AlphaMap = s.Uniform("u_alphaMap");
            Model = s.Uniform("u_model");
            NormalMatrix = s.Uniform("u_normalMatrix");
        }
    }

    /// <summary>[perf] <c>u_model</c> + <c>u_normalMatrix</c> through the program's cached locations.</summary>
    internal static void BindObject(Shader s, in Matrix4x4 model, in Matrix4x4 normalMatrix)
    {
        var u = s.LocationCache as MaterialLocations ?? (MaterialLocations)(s.LocationCache = new MaterialLocations(s));
        s.SetUniform(u.Model, model);
        s.SetUniform(u.NormalMatrix, normalMatrix);
    }

    /// <summary>[perf] Camera depth pre-pass fragment stage for built-in (hookless) cutout materials: exact same alpha test
    /// as the colour pass, writing depth only (no lighting, normal maps, ORM, shadows, IBL or fog).</summary>
    internal const string BuiltinDepthFrag = @"#version 410 core
in vec2 v_uv;
in vec4 v_color;
uniform sampler2D u_diffuse;
uniform sampler2D u_alphaMap;
uniform vec4 u_color;
uniform float u_alphaCutoff;
uniform vec4 u_uvTransform;
uniform int u_matFlags;
void main() {
    vec2 uv = v_uv * u_uvTransform.xy + u_uvTransform.zw;
    float a = texture(u_diffuse, uv).a * u_color.a * v_color.a;
    if ((u_matFlags & 4) != 0) a *= texture(u_alphaMap, uv).g;
    if (u_alphaCutoff > 0.0 && a < u_alphaCutoff) discard;
}";
}
