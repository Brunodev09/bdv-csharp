using System.Text;

namespace BdvEngine;

/// <summary>
/// The physical surface model (<see cref="MaterialShading.Physical"/>, <see cref="MaterialShading.Lambert"/>,
/// <see cref="MaterialShading.Normal"/>): its fragment stage is generated per feature set (<see cref="PhysFeature"/>) from
/// one template with named injection points, sharing the engine's lights, shadows, fog and output with the other models.
///
/// <para>Model: Lambert diffuse weighted by (1 − dielectric Fresnel); GGX specular with Smith height-correlated
/// visibility and multiple-scattering energy compensation (Turquin) from a natively integrated split-sum table
/// (<see cref="BrdfLut"/>); specular anti-aliasing from the geometric normal's screen derivatives (Tokuyoshi-Kaplanyan);
/// specular intensity / colour / IOR; a clearcoat GGX layer with its own normal and roughness; Charlie sheen with tabulated
/// energy conservation; thin-film iridescence (Belcour-Barla); refraction of the opaque scene through a Beer-Lambert volume.
/// Indirect light: ambient / hemisphere / ambient cube irradiance, plus an <see cref="EnvironmentProbe"/> — GGX-prefiltered
/// radiance mips and a cosine-convolved irradiance level — with Fdez-Agüera multiple scattering and Lagarde specular
/// occlusion. Light units are physical (a directional light of intensity π lights a white Lambert surface to 1).</para>
/// </summary>
internal static partial class SurfaceGlsl
{
    /// <summary>Units the physical model adds (custom material textures skip them: see <see cref="UniformBlock"/>).</summary>
    public const int UnitEnvMap = 9, UnitBrdfLut = 10, UnitSceneColor = 11, UnitPhysMap0 = 16;
    // physical maps: 16 roughness, 17 metalness, 18 clearcoat, 19 clearcoat normal, 20 sheen, 21 transmission, 22 specular, 23 iridescence
    public const int UnitRoughMap = 16, UnitMetalMap = 17, UnitCcMap = 18, UnitCcNormalMap = 19, UnitSheenMap = 20, UnitTransMap = 21,
        UnitSpecMap = 22, UnitIridMap = 23;

    internal static bool IsPhysical(MaterialShading s) => s is MaterialShading.Physical or MaterialShading.Lambert or MaterialShading.Normal;

    private static string PhysHeader(MaterialShading shading, int features, string defines, int frameKey) =>
        $"#version 410 core\n#define MAX_LIGHTS {MeshShader.MaxLights}\n" +
        (shading switch
        {
            MaterialShading.Lambert => "#define SHADING_LAMBERT\n",
            MaterialShading.Normal => "#define SHADING_NORMALVIS\n",
            _ => "#define SHADING_PHYSICAL\n"
        }) +
        "#define SHADING_PBR_PHYS\n#define SURFACE_HOOK\n" + PhysFeature.Glsl(features) + SurfaceFrame.Defines(SurfaceFrame.For(shading, frameKey)) + defines;

    /// <summary>Declarations of the physical model (after the engine's <c>FragDecls</c>).</summary>
    private const string PhysDecls = @"
// ── physical model ──
uniform float u_time;
uniform vec3 u_cameraPos;
uniform mat4 u_view;
in vec3 v_objPos;
#define v_worldPos v_fragPos
uniform vec4 u_physA;          // specular intensity, IOR, clearcoat, clearcoat roughness
uniform vec4 u_physB;          // specular colour (rgb), sheen roughness
uniform vec4 u_physC;          // sheen colour (rgb), transmission
uniform vec4 u_physD;          // attenuation colour (rgb), attenuation distance (0 = no absorption)
uniform vec4 u_physE;          // thickness, iridescence, film IOR, film thickness max (nm)
uniform vec4 u_physF;          // film thickness min (nm), clearcoat normal scale, -, -
uniform vec4 u_envInfo;        // probe bound (0/1), GGX lod range, scene intensity, irradiance lod
uniform mat4 u_envRot;         // world direction -> probe direction
#if BDV_IBL
uniform samplerCube u_envMap;  // [integration] only in the variants whose frame binds a probe
#endif
uniform sampler2D u_brdfLut;
uniform vec3 u_hemiUp;
#ifdef PHYS_ROUGHMAP
uniform sampler2D u_roughMap;
#endif
#ifdef PHYS_METALMAP
uniform sampler2D u_metalMap;
#endif
#ifdef PHYS_CCMAP
uniform sampler2D u_ccMap;
#endif
#ifdef PHYS_CCNORMALMAP
uniform sampler2D u_ccNormalMap;
#endif
#ifdef PHYS_SHEENMAP
uniform sampler2D u_sheenMap;
#endif
#ifdef PHYS_TRANSMAP
uniform sampler2D u_transMap;
#endif
#ifdef PHYS_SPECMAP
uniform sampler2D u_specMap;
#endif
#ifdef PHYS_IRIDMAP
uniform sampler2D u_iridMap;
#endif
#ifdef PHYS_TRANSMISSION
uniform sampler2D u_sceneColor;
uniform vec4 u_sceneInfo;      // [integration] the engine's scene-colour convention (SceneTextures.Info): 1/width, 1/height, available (0/1), log2(width)
uniform float u_sceneLevels;   // last mip level of the capture (0: none built)
uniform mat4 u_physViewProj;
in float v_physScale;
#endif

float physPow5(float x) { float x2 = x * x; return x2 * x2 * x; }
vec3 physFresnel(vec3 f0, float f90, float c) { return f0 + (vec3(f90) - f0) * physPow5(clamp(1.0 - c, 0.0, 1.0)); }
float physFresnel1(float f0, float f90, float c) { return f0 + (f90 - f0) * physPow5(clamp(1.0 - c, 0.0, 1.0)); }
// GGX normal distribution (alpha = perceptual roughness squared)
float physD(float a, float noh) { float a2 = a * a; float d = (noh * a2 - noh) * noh + 1.0; return a2 / (PI * d * d); }
// Smith GGX height-correlated visibility: G / (4 N.L N.V)
float physV(float a, float nov, float nol) {
    float a2 = a * a;
    float gv = nol * sqrt(nov * nov * (1.0 - a2) + a2);
    float gl = nov * sqrt(nol * nol * (1.0 - a2) + a2);
    return 0.5 / max(gv + gl, 1e-6);
}
#ifdef PHYS_SHEEN
float physCharlieD(float r, float noh) {
    float a = max(r * r, 1e-4); float inv = 1.0 / a;
    float sin2 = max(1.0 - noh * noh, 0.0078125);
    return (2.0 + inv) * pow(sin2, inv * 0.5) / (2.0 * PI);
}
float physNeubeltV(float nov, float nol) { return clamp(1.0 / (4.0 * (nol + nov - nol * nov)), 0.0, 1.0); }
#endif
#ifdef PHYS_IRIDESCENCE
// Thin-film interference (Belcour & Barla 2017): spectral sensitivity of an optical path difference, CIE XYZ -> linear sRGB.
vec3 physIridSensitivity(float opd, vec3 shift) {
    float phase = 2.0 * PI * opd * 1.0e-9;
    vec3 val = vec3(5.4856e-13, 4.4201e-13, 5.2481e-13);
    vec3 pos = vec3(1.6810e+06, 1.7953e+06, 2.2084e+06);
    vec3 var = vec3(4.3278e+09, 9.3046e+09, 6.6121e+09);
    vec3 xyz = val * sqrt(2.0 * PI * var) * cos(pos * phase + shift) * exp(-phase * phase * var);
    xyz.x += 9.7470e-14 * sqrt(2.0 * PI * 4.5282e+09) * cos(2.2399e+06 * phase + shift[0]) * exp(-4.5282e+09 * phase * phase);
    xyz /= 1.0685e-7;
    return mat3(3.2404542, -0.9692660, 0.0556434, -1.5371385, 1.8760108, -0.2040259, -0.4985314, 0.0415560, 1.0572252) * xyz;
}
float physIorToF0(float t, float i) { float r = (t - i) / (t + i); return r * r; }
vec3 physIorToF0v(vec3 t, float i) { vec3 r = (t - vec3(i)) / (t + vec3(i)); return r * r; }
vec3 physF0ToIor(vec3 f0) { vec3 s = sqrt(f0); return (vec3(1.0) + s) / (vec3(1.0) - s); }
vec3 physIridescence(float outsideIor, float filmIor, float cosT1, float thicknessNm, vec3 baseF0) {
    float ior = mix(outsideIor, filmIor, smoothstep(0.0, 0.03, thicknessNm));
    float sinT2Sq = (outsideIor / ior) * (outsideIor / ior) * (1.0 - cosT1 * cosT1);
    float cosT2Sq = 1.0 - sinT2Sq;
    if (cosT2Sq < 0.0) return vec3(1.0);
    float cosT2 = sqrt(cosT2Sq);
    float R12 = physFresnel1(physIorToF0(ior, outsideIor), 1.0, cosT1);
    float T121 = 1.0 - R12;
    float phi12 = ior < outsideIor ? PI : 0.0;
    float phi21 = PI - phi12;
    vec3 baseIor = physF0ToIor(clamp(baseF0, 0.0, 0.9999));
    vec3 R23 = physFresnel(physIorToF0v(baseIor, ior), 1.0, cosT2);
    vec3 phi23 = vec3(baseIor.x < ior ? PI : 0.0, baseIor.y < ior ? PI : 0.0, baseIor.z < ior ? PI : 0.0);
    float opd = 2.0 * ior * thicknessNm * cosT2;
    vec3 phi = vec3(phi21) + phi23;
    vec3 R123 = clamp(R12 * R23, 1e-5, 0.9999);
    vec3 r123 = sqrt(R123);
    vec3 Rs = T121 * T121 * R23 / (vec3(1.0) - R123);
    vec3 I = R12 + Rs;
    vec3 Cm = Rs - T121;
    for (int m = 1; m <= 2; ++m) { Cm *= r123; I += Cm * 2.0 * physIridSensitivity(float(m) * opd, float(m) * phi); }
    return max(I, vec3(0.0));
}
vec3 physSchlickToF0(vec3 f, float f90, float voh) {
    float x5 = clamp(physPow5(clamp(1.0 - voh, 0.0, 1.0)), 0.0, 0.9999);
    return (f - vec3(f90) * x5) / (1.0 - x5);
}
#endif

// ── image-based light (EnvironmentProbe) ──
vec3 physEnvDir(vec3 d) { return (u_envRot * vec4(d, 0.0)).xyz; }
// probe mips: 0 = mirror (roughness ≤ 0.0525), k ≥ 1 = GGX roughness 2^((k − M) / 2): each mip halves the resolution
// exactly as the lobe's width doubles, so every level is sampled at the detail it holds (M = last GGX mip, roughness 1)
float physEnvLod(float r) {
    float M = u_envInfo.y, r1 = exp2((1.0 - M) * 0.5);
    return r < r1 ? max(r - 0.0525, 0.0) / (r1 - 0.0525) : M + 2.0 * log2(r);
}
#if BDV_IBL
// radiance around R at perceptual roughness r
vec3 physEnvRadiance(vec3 R, float r) { return textureLod(u_envMap, physEnvDir(R), physEnvLod(r)).rgb; }
// cosine-convolved radiance (irradiance / pi)
vec3 physEnvIrradiance(vec3 N) { return textureLod(u_envMap, physEnvDir(N), u_envInfo.w).rgb; }
bool physProbeOn() { return u_envInfo.x > 0.5; }
#else
vec3 physEnvRadiance(vec3 R, float r) { return vec3(0.0); }
vec3 physEnvIrradiance(vec3 N) { return vec3(0.0); }
bool physProbeOn() { return false; }
#endif
// the engine's analytic reflection gradient (WorldEnvironment.Reflections), when no probe is bound
vec3 physGradientEnv(vec3 R, float rough) {
    float bw = mix(0.07, 0.6, rough);
    vec3 env = mix(u_envGround, u_envSky, smoothstep(-bw, bw * 0.5, R.y));
    env += u_envSky * (0.9 * exp(-(R.y - 0.05) * (R.y - 0.05) / (bw * bw)) * (1.0 - 0.6 * rough));
    env += u_envSky * (1.4 * pow(max(R.y, 0.0), mix(24.0, 2.0, rough)) * (1.0 - 0.7 * rough));
    return mix(env, (u_envGround + u_envSky) * 0.6, rough * rough * 0.8);
}
// ambient + hemisphere + ambient cube irradiance (light units: E)
vec3 physAmbient(vec3 N) {
    vec3 a = u_hemiAmbient != 0 ? mix(u_ambientGround, u_ambientColor, dot(N, u_hemiUp) * 0.5 + 0.5) : u_ambientColor;
    if (u_hasAmbCube != 0) {
        vec3 n2 = N * N;
        a += n2.x * (N.x >= 0.0 ? u_ambPX : u_ambNX) + n2.y * (N.y >= 0.0 ? u_ambPY : u_ambNY) + n2.z * (N.z >= 0.0 ? u_ambPZ : u_ambNZ);
    }
    return a;
}
#ifdef ALPHA_HASH
// Hashed alpha testing (Wyman & McGuire 2017): a threshold stable in object space at the pixel's own scale.
float physHash2(vec2 v) { return fract(1.0e4 * sin(17.0 * v.x + 0.1 * v.y) * (0.1 + abs(sin(13.0 * v.y + v.x)))); }
float physHash3(vec3 v) { return physHash2(vec2(physHash2(v.xy), v.z)); }
float physHashThreshold(vec3 p) {
    float maxDeriv = max(length(dFdx(p)), length(dFdy(p)));
    float pixScale = 1.0 / (0.05 * maxDeriv);
    vec2 pixScales = vec2(exp2(floor(log2(pixScale))), exp2(ceil(log2(pixScale))));
    vec2 alpha = vec2(physHash3(floor(pixScales.x * p)), physHash3(floor(pixScales.y * p)));
    float lerpFactor = fract(log2(pixScale));
    float x = (1.0 - lerpFactor) * alpha.x + lerpFactor * alpha.y;
    float a = min(lerpFactor, 1.0 - lerpFactor);
    vec3 cases = vec3(x * x / (2.0 * a * (1.0 - a)), (x - 0.5 * a) / (1.0 - a), 1.0 - ((1.0 - x) * (1.0 - x) / (2.0 * a * (1.0 - a))));
    float t = (x < (1.0 - a)) ? ((x < a) ? cases.x : cases.y) : cases.z;
    return clamp(t, 1.0e-6, 1.0);
}
#endif
#ifdef PHYS_TRANSMISSION
// the opaque scene behind; under in-shader display output (no post stack) the capture is display-referred: undo the
// encoding (exact) and the tone curve (exact for Reinhard / none, exposure only otherwise)
// cubic B-spline filtering from 4 bilinear taps (Sigg & Hadwiger), per mip level, blended between levels: smooth rough
// refraction without the trilinear blocks
vec3 physBicubic(vec2 uv, float lod) {
    vec2 size = vec2(textureSize(u_sceneColor, int(lod)));
    vec2 st = uv * size - 0.5;
    vec2 i = floor(st), f = st - i;
    vec2 w0 = (1.0 / 6.0) * (f * (f * (-f + 3.0) - 3.0) + 1.0);
    vec2 w1 = (1.0 / 6.0) * (f * f * (3.0 * f - 6.0) + 4.0);
    vec2 w2 = (1.0 / 6.0) * (f * (f * (-3.0 * f + 3.0) + 3.0) + 1.0);
    vec2 w3 = (1.0 / 6.0) * (f * f * f);
    vec2 g0 = w0 + w1, g1 = w2 + w3;
    vec2 h0 = (i - 0.5 + w1 / g0) / size, h1 = (i + 1.5 + w3 / g1) / size;
    return g0.y * (g0.x * textureLod(u_sceneColor, vec2(h0.x, h0.y), lod).rgb + g1.x * textureLod(u_sceneColor, vec2(h1.x, h0.y), lod).rgb)
         + g1.y * (g0.x * textureLod(u_sceneColor, vec2(h0.x, h1.y), lod).rgb + g1.x * textureLod(u_sceneColor, vec2(h1.x, h1.y), lod).rgb);
}
vec3 physSceneSample(vec2 uv, float lod) {
    uv = clamp(uv, vec2(0.0), vec2(1.0));
    lod = min(lod, u_sceneLevels);                                     // never past the capture's last mip (none built: level 0)
    float l0 = floor(lod);
    vec3 c = physBicubic(uv, l0);
    if (lod > l0) c = mix(c, physBicubic(uv, l0 + 1.0), lod - l0);
    if (u_outMode != 0) {
        c = clamp(c, 0.0, 1.0);
        c = u_outSrgb != 0 ? mix(pow((c + 0.055) / 1.055, vec3(2.4)), c / 12.92, vec3(lessThanEqual(c, vec3(0.04045)))) : pow(c, vec3(u_outGamma));
        if (u_outTonemap == 1) c = c / max(vec3(1.0) - c, vec3(1e-3));
        if (u_outTonemap != 0) c /= max(u_outExposure, 1e-4);
    }
    return c;
}
#endif
vec3 physEncodeOnly(vec3 c) {
    c = max(c, vec3(0.0));
    if (u_outSrgb != 0) return mix(pow(c, vec3(0.41666)) * 1.055 - vec3(0.055), c * 12.92, vec3(lessThanEqual(c, vec3(0.0031308))));
    return pow(c, vec3(1.0 / max(u_outGamma, 0.01)));
}
vec3 physSrgb(vec3 c) { c = clamp(c, 0.0, 1.0); return mix(pow(c, vec3(0.41666)) * 1.055 - vec3(0.055), c * 12.92, vec3(lessThanEqual(c, vec3(0.0031308)))); }
";

    /// <summary>The physical fragment main, with the hook points <c>@@FRAGMENT@@</c> (surface inputs before lighting),
    /// <c>@@LIGHT@@</c> (inside the light loop, once per light), <c>@@FINAL@@</c> (lit colour before fog / output).</summary>
    private const string PhysMain = @"
void main() {
    vec2 uv = v_uv * u_uvTransform.xy + u_uvTransform.zw;
    vec4 base = bdvTexture(u_diffuse, uv) * u_color * v_color;
    if ((u_matFlags & 4) != 0) base.a *= bdvTexture(u_alphaMap, uv).g;
    vec3 albedo = base.rgb;
    float alpha = base.a;
    vec3 emissive = u_emissive;
    if (u_hasEmissiveMap != 0) emissive *= bdvTexture(u_emissiveMap, uv).rgb;

    vec3 Ng = normalize(v_normal);
    if (!gl_FrontFacing) Ng = -Ng;
    if (u_flatShading != 0) Ng = normalize(cross(dFdx(v_fragPos), dFdy(v_fragPos)));
    vec3 N = Ng;
    vec3 V = dot(u_orthoViewDir, u_orthoViewDir) > 0.5 ? u_orthoViewDir : normalize(u_viewPos - v_fragPos);
    if (u_hasNormalMap != 0) {
        vec3 m = bdvTexture(u_normalMap, uv).xyz * 2.0 - 1.0;
        m.y = -m.y;                       // glTF / OpenGL maps (green up) on engine UVs (v down)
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
#ifdef PHYS_ROUGHMAP
    rough *= bdvTexture(u_roughMap, uv).g;
#endif
#ifdef PHYS_METALMAP
    metal *= bdvTexture(u_metalMap, uv).b;
#endif
    float specularIntensity = u_physA.x, ior = u_physA.y;
    vec3 specularColor = u_physB.rgb;
#ifdef PHYS_SPECMAP
    { vec4 sm = bdvTexture(u_specMap, uv); specularColor *= sm.rgb; specularIntensity *= sm.a; }
#endif
    float clearcoat = u_physA.z, clearcoatRough = u_physA.w;
    vec3 clearcoatN = Ng;
#ifdef PHYS_CCMAP
    { vec2 cm = bdvTexture(u_ccMap, uv).rg; clearcoat *= cm.r; clearcoatRough *= cm.g; }
#endif
#ifdef PHYS_CCNORMALMAP
    { vec3 m = bdvTexture(u_ccNormalMap, uv).xyz * 2.0 - 1.0; m.y = -m.y; m.xy *= u_physF.y; clearcoatN = normalize(cotangentFrame(Ng, -V, uv) * m); }
#endif
    vec3 sheenColor = u_physC.rgb;
    float sheenRough = u_physB.w;
#ifdef PHYS_SHEENMAP
    { vec4 sm = bdvTexture(u_sheenMap, uv); sheenColor *= sm.rgb; sheenRough *= sm.a; }
#endif
    float iridescence = u_physE.y, iridescenceIor = u_physE.z, iridescenceThickness = u_physE.w;
#ifdef PHYS_IRIDMAP
    { vec2 im = bdvTexture(u_iridMap, uv).rg; iridescence *= im.r; iridescenceThickness = mix(u_physF.x, u_physE.w, im.g); }
#endif
    float transmission = u_physC.w, thickness = u_physE.x, attenuationDistance = u_physD.w;
    vec3 attenuationColor = u_physD.rgb;
#ifdef PHYS_TRANSMAP
    { vec2 tm = bdvTexture(u_transMap, uv).rg; transmission *= tm.r; thickness *= tm.g; }
#endif
    float envIntensity = u_envIntensity;
@@FRAGMENT@@
    if (u_alphaCutoff > 0.0 && alpha < u_alphaCutoff) discard;
#ifdef ALPHA_HASH
    if (alpha < physHashThreshold(v_objPos)) discard;
#endif

#ifdef SHADING_NORMALVIS
    vec3 color = normalize((u_view * vec4(N, 0.0)).xyz) * 0.5 + 0.5;
    color += emissive;
@@FINAL@@
    fragColor = vec4(color, alpha);
#else
    rough = clamp(rough, 0.0, 1.0);
    metal = clamp(metal, 0.0, 1.0);
    // specular anti-aliasing: widen the lobe by the normal's variation across the pixel
    vec3 dxy = max(abs(dFdx(Ng)), abs(dFdy(Ng)));
    float geoRough = max(max(dxy.x, dxy.y), dxy.z);
    float r = min(max(rough, 0.0525) + geoRough, 1.0);
    float a = r * r;
    float NoV = clamp(dot(N, V), 1e-4, 1.0);
  #ifdef SHADING_LAMBERT
    vec3 diffuseColor = albedo;
  #else
    vec3 diffuseColor = albedo * (1.0 - metal);
  #endif
  #ifdef PHYS_SPECULAR
    float f0s = (ior - 1.0) / (ior + 1.0);
    vec3 F0d = min(vec3(f0s * f0s) * specularColor, vec3(1.0)) * specularIntensity;
    float F90 = mix(specularIntensity, 1.0, metal);
  #else
    vec3 F0d = vec3(0.04);
    float F90 = 1.0;
  #endif
    vec3 F0 = mix(F0d, albedo, metal);
    vec3 dfg = texture(u_brdfLut, vec2(NoV, r)).rgb;
    float Ess = dfg.x + dfg.y;
    vec3 msComp = vec3(1.0) + F0 * (1.0 / max(Ess, 1e-4) - 1.0);
    vec3 Fr = F0;
  #ifdef PHYS_IRIDESCENCE
    vec3 iridF = vec3(0.0), iridF0d = F0d, iridF0m = albedo;
    iridescence = iridescenceThickness <= 0.0 ? 0.0 : clamp(iridescence, 0.0, 1.0);
    if (iridescence > 0.0) {
        vec3 fd = physIridescence(1.0, iridescenceIor, NoV, iridescenceThickness, F0d);
        vec3 fm = physIridescence(1.0, iridescenceIor, NoV, iridescenceThickness, albedo);
        iridF = mix(fd, fm, metal);
        iridF0d = mix(F0d, physSchlickToF0(fd, 1.0, NoV), iridescence);
        iridF0m = mix(albedo, physSchlickToF0(fm, 1.0, NoV), iridescence);
    }
  #endif
  #ifdef PHYS_CLEARCOAT
    clearcoat = clamp(clearcoat, 0.0, 1.0);
    float ccR = min(max(clearcoatRough, 0.0525) + geoRough, 1.0), ccA = ccR * ccR;
    float ccNoV = clamp(dot(clearcoatN, V), 1e-4, 1.0);
    vec3 ccDirect = vec3(0.0);
  #endif
  #ifdef PHYS_SHEEN
    float sheenR = clamp(sheenRough, 1e-4, 1.0);
    float sheenEV = texture(u_brdfLut, vec2(NoV, sheenR)).b;
    float sheenMax = max(sheenColor.r, max(sheenColor.g, sheenColor.b));
    vec3 sheenDirect = vec3(0.0);
  #endif

    // ── direct light ──
    vec3 diffuseLight = vec3(0.0), specularLight = vec3(0.0);
    // [wyrdmark-ocean] Material.Define(SURFACE_SELF_LIT): the hook's Final stage lights the surface itself — no light loop
  #ifndef SURFACE_SELF_LIT
    for (int i = 0; i < u_lightCount; i++) {
        vec3 L;
        vec3 radiance = lightAt(i, v_fragPos, L);
        float NoL = dot(N, L);
  #ifndef HOOK_LIGHT
        if (NoL <= 0.0 || dot(radiance, radiance) <= 0.0) continue;
  #endif
        radiance *= lightVisibility(i, v_fragPos, N, L);
        if (NoL > 0.0) {
            vec3 irr = radiance * NoL;
            vec3 H = normalize(L + V);
            float NoH = clamp(dot(N, H), 0.0, 1.0), VoH = clamp(dot(V, H), 0.0, 1.0);
  #ifdef SHADING_LAMBERT
            diffuseLight += irr * diffuseColor * (1.0 / PI);
  #else
    #ifdef PHYS_SHEEN
            sheenDirect += irr * sheenColor * physCharlieD(sheenR, NoH) * physNeubeltV(NoV, NoL);
            irr *= 1.0 - sheenMax * max(sheenEV, texture(u_brdfLut, vec2(NoL, sheenR)).b);
    #endif
            vec3 Fs = physFresnel(F0, F90, VoH);
    #ifdef PHYS_IRIDESCENCE
            Fs = mix(Fs, iridF, iridescence);
    #endif
            specularLight += irr * Fs * (physD(a, NoH) * physV(a, NoV, NoL)) * msComp;
            diffuseLight += irr * diffuseColor * (1.0 / PI) * (vec3(1.0) - physFresnel(F0d, F90, VoH));
    #ifdef PHYS_CLEARCOAT
            float ccNoL = clamp(dot(clearcoatN, L), 0.0, 1.0), ccNoH = clamp(dot(clearcoatN, H), 0.0, 1.0);
            ccDirect += radiance * ccNoL * physFresnel1(0.04, 1.0, VoH) * physD(ccA, ccNoH) * physV(ccA, ccNoV, ccNoL);
    #endif
  #endif
        }
@@LIGHT@@
    }
  #endif

  #ifdef SURFACE_SELF_LIT
    // [wyrdmark-ocean] (the hook's Final stage lights the surface: no indirect light either)
    vec3 diffuseIndirect = vec3(0.0), specularIndirect = vec3(0.0);
    bool probe = physProbeOn();
    #ifdef PHYS_SHEEN
    vec3 sheenIndirect = vec3(0.0);
    #endif
  #else
    // ── indirect light ──
    vec3 irradiance = physAmbient(N);
    vec3 iblIrradiance = vec3(0.0), iblRadiance = vec3(0.0);
    vec3 R = reflect(-V, N);
    // dominant direction of a rough lobe (Lagarde)
    vec3 Rd = normalize(mix(N, R, (1.0 - a) * (sqrt(1.0 - a) + a)));
    bool probe = physProbeOn();
    if (probe) {
        iblIrradiance = physEnvIrradiance(N) * (PI * u_envInfo.z * envIntensity);
        iblRadiance = physEnvRadiance(Rd, r) * (u_envInfo.z * envIntensity);
    } else if (u_envSpecular > 0.0) {
        iblRadiance = physGradientEnv(Rd, r) * (u_envSpecular * envIntensity);
    }
  #ifdef BDV_BOUNCE
    vec4 bounced = bdvBounced(v_fragPos, N);
    irradiance = irradiance * bounced.a + bounced.rgb * PI;
    iblIrradiance *= bounced.a;
  #endif
  #ifdef SHADING_LAMBERT
    vec3 diffuseIndirect = (irradiance + iblIrradiance) * diffuseColor * (1.0 / PI) * ao;
    vec3 specularIndirect = vec3(0.0);
  #else
    // multiple scattering (Fdez-Agüera), dielectric and metal paths blended by metalness
    float Ems = 1.0 - Ess;
    #ifdef PHYS_IRIDESCENCE
    vec3 FrD = iridF0d, FrM = iridF0m;
    #else
    vec3 FrD = F0d, FrM = albedo;
    #endif
    vec3 FssEssD = FrD * dfg.x + F90 * dfg.y, FssEssM = FrM * dfg.x + F90 * dfg.y;
    vec3 FavgD = FrD + (1.0 - FrD) * 0.047619, FavgM = FrM + (1.0 - FrM) * 0.047619;
    vec3 FmsD = FssEssD * FavgD / (1.0 - Ems * FavgD), FmsM = FssEssM * FavgM / (1.0 - Ems * FavgM);
    vec3 single = mix(FssEssD, FssEssM, metal), multi = mix(FmsD, FmsM, metal) * Ems;
    vec3 diffuseIndirect = (irradiance + iblIrradiance) * diffuseColor * (1.0 / PI) * (vec3(1.0) - FssEssD - FmsD * Ems);
    vec3 specularIndirect = iblRadiance * single + multi * iblIrradiance * (1.0 / PI);
    diffuseIndirect *= ao;
    if (probe) specularIndirect *= clamp(pow(NoV + ao, exp2(-16.0 * r - 1.0)) - 1.0 + ao, 0.0, 1.0);
    else specularIndirect *= ao * mix(u_envDielectric, 1.0, metal);
    #ifdef PHYS_SHEEN
    vec3 sheenIndirect = (irradiance + iblIrradiance) * sheenColor * sheenEV * (1.0 / PI) * ao;
    float sheenComp = 1.0 - sheenMax * sheenEV;
    diffuseIndirect *= sheenComp;
    specularIndirect *= sheenComp;
    #endif
  #endif
  #endif

    vec3 diffuseTotal = diffuseLight + diffuseIndirect;
  #ifdef PHYS_TRANSMISSION
    if (u_sceneInfo.z > 0.5) {
        vec3 tray = refract(-V, N, 1.0 / max(ior, 1.0)) * (thickness * v_physScale);
        vec4 ndc = u_physViewProj * vec4(v_fragPos + tray, 1.0);
        vec2 suv = ndc.xy / ndc.w * 0.5 + 0.5;
        float tlod = u_sceneInfo.w * r * clamp(ior * 2.0 - 2.0, 0.0, 1.0);
        vec3 bg = physSceneSample(suv, tlod);
        vec3 att = attenuationDistance > 0.0 ? exp(log(max(attenuationColor, vec3(1e-4))) / attenuationDistance * length(tray)) : vec3(1.0);
        vec3 transmitted = (vec3(1.0) - (F0 * dfg.x + F90 * dfg.y)) * diffuseColor * att * bg;
        diffuseTotal = mix(diffuseTotal, transmitted, clamp(transmission, 0.0, 1.0));
    }
  #endif
    vec3 color = diffuseTotal + specularLight + specularIndirect;
    color += emissive;
  #ifdef PHYS_SHEEN
    color += sheenDirect + sheenIndirect;
  #endif
  #ifdef PHYS_CLEARCOAT
    float Fcc = physFresnel1(0.04, 1.0, ccNoV);
    vec3 Rcc = reflect(-V, clearcoatN);
    vec3 ccRad = probe ? physEnvRadiance(Rcc, ccR) * (u_envInfo.z * envIntensity)
                       : (u_envSpecular > 0.0 ? physGradientEnv(Rcc, ccR) * (u_envSpecular * envIntensity) : vec3(0.0));
    vec2 ccDfg = texture(u_brdfLut, vec2(ccNoV, ccR)).rg;
    vec3 ccIndirect = ccRad * (0.04 * ccDfg.x + ccDfg.y) * ao;
    color = color * (1.0 - clearcoat * Fcc) + (ccDirect + ccIndirect) * clearcoat;
  #endif
@@FINAL@@
    fragColor = vec4(applyFog(color, v_fragPos, u_viewPos), alpha);
#endif
#ifndef SHADING_NORMALVIS
    // (the normal visualisation writes its packed normal as-is, like three's MeshNormalMaterial)
    if (u_hdrOut == 0 && u_outMode == 0) fragColor.rgb = physSrgb(fragColor.rgb);
  #ifdef NO_TONEMAP
    if (u_outMode != 0) fragColor.rgb = physEncodeOnly(fragColor.rgb);
  #else
    if (u_outMode != 0) fragColor.rgb = outputTransform(fragColor.rgb);
  #endif
#endif
#ifdef DITHERING
    { float d = fract(sin(dot(gl_FragCoord.xy, vec2(12.9898, 78.233))) * 43758.5453) + fract(sin(dot(gl_FragCoord.xy, vec2(39.3468, 11.135))) * 24634.6345) - 1.0;
      fragColor.rgb += d / 255.0; }
#endif
    if (u_threeAlpha != 0 && (u_matFlags & 2) != 0) fragColor.a = 1.0;
}";

    /// <summary>The physical fragment stage for a shading model, feature set, material defines, (optional) hook and frame
    /// variant (<see cref="SurfaceFrame"/>).</summary>
    internal static string PhysicalFragment(MaterialShading shading, int features, string defines, SurfaceHook? h, int frameKey)
    {
        var header = PhysHeader(shading, features, defines, frameKey);
        var sb = new StringBuilder(header);
        if (h != null && !string.IsNullOrWhiteSpace(h.Light))
            sb.Append("#define HOOK_LIGHT\n");
        sb.Append(FragDecls).Append(PhysDecls).Append(ShaderGlobals.Glsl);
        string declared = DeclaredEngineText(header + FragDecls + PhysDecls + ShaderGlobals.Glsl);   // [integration] this variant's declarations
        if (h != null)
        {
            sb.Append(VaryingDecls(h, "in"));
            if (!string.IsNullOrWhiteSpace(h.Uniforms))
                sb.Append("// ── hook: Uniforms ──\n").Append(DedupUniforms(declared, h.Uniforms!)).Append('\n');
            if (!string.IsNullOrWhiteSpace(h.FragmentHelpers))
                sb.Append("// ── hook: FragmentHelpers ──\n").Append(h.FragmentHelpers).Append('\n');
        }
        string main = PhysMain
            .Replace("@@FRAGMENT@@\n", Block(h?.Fragment, "Fragment"), StringComparison.Ordinal)
            .Replace("@@LIGHT@@\n", Block(h?.Light, "Light"), StringComparison.Ordinal)
            .Replace("@@FINAL@@\n", Block(h?.Final, "Final"), StringComparison.Ordinal);
        return SurfaceFrame.Strip(ApplyFogHook(sb.Append(main).ToString(), h), frameKey);   // [malleus-perf2] solid variants
    }

    /// <summary>Depth-only fragment stage of a physical material that cuts (alpha test / hash / a discarding hook).
    /// <paramref name="shadow"/>: true for shadow passes (<c>SHADOW_PASS</c> defined), false for camera cutout depth pre-pass.</summary>
    internal static string PhysicalDepthFragment(MaterialShading shading, int features, string defines, SurfaceHook? h, bool shadow = true)
    {
        var header = PhysHeader(shading, features, defines, 0) + (shadow ? "#define SHADOW_PASS\n" : "");   // [integration] depth pass: frame variant 0
        var sb = new StringBuilder(header);
        sb.Append(FragDecls).Append(PhysDecls).Append(ShaderGlobals.Glsl);
        if (h != null)
        {
            sb.Append(VaryingDecls(h, "in"));
            if (!string.IsNullOrWhiteSpace(h.Uniforms))
                sb.Append(DedupUniforms(DeclaredEngineText(header + FragDecls + PhysDecls + ShaderGlobals.Glsl), h.Uniforms!)).Append('\n');
            if (!string.IsNullOrWhiteSpace(h.FragmentHelpers))
                sb.Append(h.FragmentHelpers).Append('\n');
        }
        sb.Append(@"
void main() {
    vec2 uv = v_uv * u_uvTransform.xy + u_uvTransform.zw;
    vec4 base = bdvTexture(u_diffuse, uv) * u_color * v_color;
    if ((u_matFlags & 4) != 0) base.a *= bdvTexture(u_alphaMap, uv).g;
    vec3 albedo = base.rgb;
    float alpha = base.a;
    vec3 emissive = u_emissive;
    vec3 Ng = normalize(v_normal);
    if (!gl_FrontFacing) Ng = -Ng;
    vec3 N = Ng;
    vec3 V = normalize(u_cameraPos - v_fragPos);
    float ao = 1.0, rough = u_roughness, metal = u_metallic;
    float specularIntensity = u_physA.x, ior = u_physA.y; vec3 specularColor = u_physB.rgb;
    float clearcoat = u_physA.z, clearcoatRough = u_physA.w; vec3 clearcoatN = Ng;
    vec3 sheenColor = u_physC.rgb; float sheenRough = u_physB.w;
    float iridescence = u_physE.y, iridescenceIor = u_physE.z, iridescenceThickness = u_physE.w;
    float transmission = u_physC.w, thickness = u_physE.x, attenuationDistance = u_physD.w; vec3 attenuationColor = u_physD.rgb;
    float envIntensity = u_envIntensity;
").Append(Block(h?.Fragment, "Fragment")).Append(@"    if (u_alphaCutoff > 0.0 && alpha < u_alphaCutoff) discard;
#ifdef ALPHA_HASH
    if (alpha < physHashThreshold(v_objPos)) discard;
#endif
}");
        return sb.ToString();
    }

    /// <summary>Hook fog: <see cref="SurfaceHook.Fog"/> (or the global <see cref="ShaderGlobals.Fog"/>) replaces the engine's
    /// <c>applyFog</c>; the engine's own stays callable as <c>engineFog</c>.</summary>
    internal static string ApplyFogHook(string src, SurfaceHook? h)
    {
        string? body = !string.IsNullOrWhiteSpace(h?.Fog) ? h!.Fog : ShaderGlobals.Fog;
        if (string.IsNullOrWhiteSpace(body))
            return src;
        const string sig = "vec3 applyFog(vec3 color, vec3 fragPos, vec3 viewPos) {";
        int i = src.IndexOf(sig, StringComparison.Ordinal);
        if (i < 0)
            return src;
        string fn = "vec3 applyFog(vec3 color, vec3 fragPos, vec3 viewPos) {\n    // ── hook: Fog ──\n" + body + "\n}\n";
        // the engine's function keeps its body under a new name; [malleus-kernel] the hook's applyFog is DEFINED after every
        // declaration (just before main), with a prototype where the engine's was: a fog body may call the scene-wide
        // ShaderGlobals.Declarations helpers (declared after the engine's fog) and the engine code between can still call it
        int end = FindFunctionEnd(src, i);
        string engine = src[i..end].Replace(sig, "vec3 engineFog(vec3 color, vec3 fragPos, vec3 viewPos) {", StringComparison.Ordinal);
        const string proto = "vec3 applyFog(vec3 color, vec3 fragPos, vec3 viewPos);\n";
        string rest = src[end..];
        int main = rest.IndexOf("void main(", StringComparison.Ordinal);
        if (main < 0)
            return src[..i] + engine + "\n" + fn + rest;
        return src[..i] + engine + "\n" + proto + rest[..main] + fn + rest[main..];
    }

    private static int FindFunctionEnd(string src, int start)
    {
        int depth = 0;
        for (int k = src.IndexOf('{', start); k < src.Length; k++)
        {
            if (src[k] == '{')
                depth++;
            else if (src[k] == '}' && --depth == 0)
                return k + 1;
        }
        return src.Length;
    }

    /// <summary>The vertex stage of a physical program: the hooked transform (empty hook when none) plus the defines and
    /// the transmission scale varying.</summary>
    internal static string PhysicalVertex(SurfaceVariant v, SurfaceHook? h, int features, string defines, bool shadow)
    {
        string vs = HookedVertex(v, h ?? EmptyHook, shadow);
        string head = PhysFeature.Glsl(features) + defines;
        int nl = vs.IndexOf('\n');
        vs = vs[..(nl + 1)] + head + vs[(nl + 1)..];
        if ((features & PhysFeature.Transmission) != 0 && !shadow)
        {
            vs = vs.Replace("out vec3 v_objPos;\n", "out vec3 v_objPos;\nout float v_physScale;\n", StringComparison.Ordinal);
            int close = vs.LastIndexOf('}');
            vs = vs[..close] + "    v_physScale = (length(u_model[0].xyz) + length(u_model[1].xyz) + length(u_model[2].xyz)) / 3.0;\n" + vs[close..];
        }
        return vs;
    }

    internal static readonly SurfaceHook EmptyHook = new("__none");

    /// <summary>Insert <paramref name="defines"/> (whole <c>#define</c> lines) after the <c>#version</c> line.</summary>
    internal static string WithDefines(string src, string defines)
    {
        if (defines.Length == 0)
            return src;
        int nl = src.IndexOf('\n');
        return src[..(nl + 1)] + defines + src[(nl + 1)..];
    }

    // ── binding ────────────────────────────────────────────────────────────────────────────────

    /// <summary>[perf] Cached locations of the physical uniforms.</summary>
    internal sealed class PhysLocations
    {
        public readonly Shader.Location A, B, C, D, E, F, EnvInfo, EnvRot, EnvMap, Lut, HemiUp, SceneColor, SceneInfo, SceneLevels, ViewProj,
            RoughMap, MetalMap, CcMap, CcNormalMap, SheenMap, TransMap, SpecMap, IridMap;
        public PhysLocations(Shader s)
        {
            A = s.Uniform("u_physA");
            B = s.Uniform("u_physB");
            C = s.Uniform("u_physC");
            D = s.Uniform("u_physD");
            E = s.Uniform("u_physE");
            F = s.Uniform("u_physF");
            EnvInfo = s.Uniform("u_envInfo");
            EnvRot = s.Uniform("u_envRot");
            EnvMap = s.Uniform("u_envMap");
            Lut = s.Uniform("u_brdfLut");
            HemiUp = s.Uniform("u_hemiUp");
            SceneColor = s.Uniform("u_sceneColor");
            SceneInfo = s.Uniform("u_sceneInfo");
            SceneLevels = s.Uniform("u_sceneLevels");
            ViewProj = s.Uniform("u_physViewProj");
            RoughMap = s.Uniform("u_roughMap");
            MetalMap = s.Uniform("u_metalMap");
            CcMap = s.Uniform("u_ccMap");
            CcNormalMap = s.Uniform("u_ccNormalMap");
            SheenMap = s.Uniform("u_sheenMap");
            TransMap = s.Uniform("u_transMap");
            SpecMap = s.Uniform("u_specMap");
            IridMap = s.Uniform("u_iridMap");
        }
    }

    /// <summary>Per-material physical inputs (after <see cref="BindMaterial"/>).</summary>
    internal static void BindPhysicalMaterial(Shader s, Material m, PhysLocations u, int features)
    {
        s.SetUniform(u.A, new System.Numerics.Vector4(m.SpecularIntensity, m.Ior, m.Clearcoat, m.ClearcoatRoughness));
        s.SetUniform(u.B, new System.Numerics.Vector4(m.SpecularColor, m.SheenRoughness));
        s.SetUniform(u.C, new System.Numerics.Vector4(m.SheenColor, m.Transmission));
        float ad = float.IsInfinity(m.AttenuationDistance) ? 0f : m.AttenuationDistance;
        s.SetUniform(u.D, new System.Numerics.Vector4(m.AttenuationColor, ad));
        s.SetUniform(u.E, new System.Numerics.Vector4(m.Thickness, m.Iridescence, m.IridescenceIor, m.IridescenceThickness.Y));
        s.SetUniform(u.F, new System.Numerics.Vector4(m.IridescenceThickness.X, m.ClearcoatNormalScale, 0f, 0f));
        if ((features & PhysFeature.RoughMap) != 0)
        {
            m.RoughnessMap!.Activate(UnitRoughMap);
            s.SetUniform(u.RoughMap, UnitRoughMap);
        }
        if ((features & PhysFeature.MetalMap) != 0)
        {
            m.MetalnessMap!.Activate(UnitMetalMap);
            s.SetUniform(u.MetalMap, UnitMetalMap);
        }
        if ((features & PhysFeature.ClearcoatMap) != 0)
        {
            m.ClearcoatMap!.Activate(UnitCcMap);
            s.SetUniform(u.CcMap, UnitCcMap);
        }
        if ((features & PhysFeature.ClearcoatNormalMap) != 0)
        {
            m.ClearcoatNormalMap!.Activate(UnitCcNormalMap);
            s.SetUniform(u.CcNormalMap, UnitCcNormalMap);
        }
        if ((features & PhysFeature.SheenMap) != 0)
        {
            m.SheenMap!.Activate(UnitSheenMap);
            s.SetUniform(u.SheenMap, UnitSheenMap);
        }
        if ((features & PhysFeature.TransmissionMap) != 0)
        {
            m.TransmissionMap!.Activate(UnitTransMap);
            s.SetUniform(u.TransMap, UnitTransMap);
        }
        if ((features & PhysFeature.SpecularMap) != 0)
        {
            m.SpecularMap!.Activate(UnitSpecMap);
            s.SetUniform(u.SpecMap, UnitSpecMap);
        }
        if ((features & PhysFeature.IridescenceMap) != 0)
        {
            m.IridescenceMap!.Activate(UnitIridMap);
            s.SetUniform(u.IridMap, UnitIridMap);
        }
        Gfx.Ctx.ActiveTexture(Silk.NET.OpenGL.TextureUnit.Texture0);
    }

    /// <summary>Frame inputs of the physical model: the environment probe, the BRDF table, the hemisphere axis and (for
    /// transmissive programs) the opaque-scene capture.</summary>
    internal static void BindPhysicalFrame(Shader s, PhysLocations u, in FrameParams f, int features)
    {
        // create lazily-made textures BEFORE touching units (creation binds to the active unit; on WebGPU a unit holds one texture)
        var lut = BrdfLut.Texture;
        var white = Materials3D.White;
        var ibl = f.Ibl;
        var probe = ibl?.Probe;
        bool hasProbe = probe != null && probe.IsReady;
        var fallback = hasProbe || !Shader.IsPresent(u.EnvMap) ? null : EnvironmentProbe.Fallback;   // [integration] only an IBL variant declares u_envMap
        if (hasProbe)
        {
            probe.Cube.Activate(UnitEnvMap);
            s.SetUniform(u.EnvMap, UnitEnvMap);
            s.SetUniform(u.EnvInfo, new System.Numerics.Vector4(1f, probe.GgxLodRange, ibl!.Intensity, probe.IrradianceLod));
            s.SetUniform(u.EnvRot, ibl.RotationMatrix);
        }
        else
        {
            fallback?.Activate(UnitEnvMap);   // a bound cube keeps WebGPU's layout complete
            s.SetUniform(u.EnvMap, UnitEnvMap);
            s.SetUniform(u.EnvInfo, new System.Numerics.Vector4(0f, 0f, 0f, 0f));
            s.SetUniform(u.EnvRot, System.Numerics.Matrix4x4.Identity);
        }
        lut.Activate(UnitBrdfLut);
        s.SetUniform(u.Lut, UnitBrdfLut);
        s.SetUniform(u.HemiUp, f.HemisphereUp);
        if ((features & PhysFeature.Transmission) != 0)
        {
            var sc = f.SceneColor;
            if (sc != null && sc.Texture is { } tex)
            {
                // [integration] (1/w, 1/h, valid, log2 w): the convention of SceneTextures.Info, one capture for every reader
                int w = sc.Width > 0 ? sc.Width : tex.Width, h = sc.Height > 0 ? sc.Height : tex.Height;
                tex.Activate(UnitSceneColor);
                s.SetUniform(u.SceneColor, UnitSceneColor);
                s.SetUniform(u.SceneInfo, new System.Numerics.Vector4(1f / w, 1f / h, 1f, MathF.Log2(Math.Max(1, w))));
                s.SetUniform(u.SceneLevels, (float)Math.Max(0, sc.MipLevels - 1));
            }
            else
            {
                white.Activate(UnitSceneColor);
                s.SetUniform(u.SceneColor, UnitSceneColor);
                s.SetUniform(u.SceneInfo, System.Numerics.Vector4.Zero);
                s.SetUniform(u.SceneLevels, 0f);
            }
            s.SetUniform(u.ViewProj, f.View * f.Proj);
        }
        Gfx.Ctx.ActiveTexture(Silk.NET.OpenGL.TextureUnit.Texture0);
    }
}
