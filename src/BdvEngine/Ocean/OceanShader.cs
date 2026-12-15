// [wyrdmark-ocean] The ocean surface's shading: a SurfaceHook on the engine's physical model (so the sun's specular, its
// cascaded shadows, every other light, the IBL probe, fog and the frame's output all stay the engine's), with the water
// itself — refraction with depth absorption, inscatter, crest light, reflections (SSR → on-screen sky → probe / sky),
// foam, shore lines, caustics, the view from below — in the hook's Fragment / Final stages.
namespace BdvEngine;

internal static class OceanShader
{
    /// <summary>Uniforms + helpers both stages see.</summary>
    public const string Uniforms = @"
uniform sampler2DArray u_oceanDisp;
uniform sampler2DArray u_oceanDeriv;
uniform sampler2D u_oceanShore;
uniform sampler2D u_oceanDyn;
uniform vec4 u_oceanShoreXf;     // origin x, origin z, 1 / cell, enabled
uniform vec4 u_oceanShoreDim;    // width, height, outside depth, 0
uniform vec4 u_oceanL;           // cascade sizes (m), sea level
uniform vec4 u_oceanCasDepth;    // per-cascade full-height depth (m), cascade texture resolution
uniform vec4 u_oceanLod[16];     // per CDLOD level: morph start, morph end, 0, 0
uniform vec4 u_oceanCam;         // camera xyz, wave time (s, mod 1024)
uniform vec4 u_oceanDynXf;       // interaction field: x0, z0, size, on
uniform vec4 u_oceanSea;         // sea state 0..1, rms height, wind 0..1, ssr on
uniform vec4 u_oceanOpt;         // vertex Catmull-Rom on, 0, 0, 0
uniform vec4 u_oceanObj;          // [ocean4] object detection: map grid spacing (m, 0 = off), grid origin x, z, 0
uniform sampler2D u_oceanRegion;  // [wyrdmark-ocean] region weights (looks 0..3), filtered — read per vertex
uniform vec4 u_oceanRegionXf;     // origin x, origin z, 1 / (cell size), on
uniform vec4 u_oceanRegionDim;    // width, height, 0, 0
float oceanAtt(int c, float depth, float open) {
    float t = clamp(depth / u_oceanCasDepth[c], 0.0, 1.0);
    return t * t * (3.0 - 2.0 * t) * clamp(open, 0.0, 1.0);
}
// (depth, openness) at world xz — the same bilinear arithmetic as OceanShoreMap.Sample (texels fetched, never filtered)
vec2 oceanShoreAt(vec2 p) {
    if (u_oceanShoreXf.w < 0.5) return vec2(1000.0, 1.0);
    vec2 uv = (p - u_oceanShoreXf.xy) * u_oceanShoreXf.z;
    vec2 dim = u_oceanShoreDim.xy;
    if (uv.x < -1.0 || uv.y < -1.0 || uv.x > dim.x || uv.y > dim.y) return vec2(u_oceanShoreDim.z, 1.0);
    uv = clamp(uv, vec2(0.0), dim - 1.0001);
    ivec2 i = ivec2(uv); vec2 f = uv - vec2(i);
    vec2 a = texelFetch(u_oceanShore, i, 0).rg, b = texelFetch(u_oceanShore, i + ivec2(1, 0), 0).rg;
    vec2 c = texelFetch(u_oceanShore, i + ivec2(0, 1), 0).rg, d = texelFetch(u_oceanShore, i + ivec2(1, 1), 0).rg;
    return mix(mix(a, b, f.x), mix(c, d, f.x), f.y);
}
vec3 oceanCasUv(vec2 p, int c) { return vec3(p / u_oceanL[c] + 0.5 / u_oceanCasDepth.w, float(c)); }
// interaction field (wakes, splashes): (height, d/dx, d/dz, foam) at world xz
vec4 oceanDynAt(vec2 p) {
    if (u_oceanDynXf.w < 0.5) return vec4(0.0);
    vec2 uv = (p - u_oceanDynXf.xy) / u_oceanDynXf.z;
    if (uv.x < 0.01 || uv.y < 0.01 || uv.x > 0.99 || uv.y > 0.99) return vec4(0.0);
    vec2 b = min(uv, 1.0 - uv) * 10.0; float fade = clamp(min(b.x, b.y), 0.0, 1.0);
    return textureLod(u_oceanDyn, uv, 0.0) * fade;
}
";

    public const string Varyings = "vec2 v_oceanRest; vec2 v_oceanShore; float v_oceanH; float v_oceanMorph; vec4 v_oceanRgn; float v_oceanMapD;";

    public const string Attributes = "vec4 aPatch;";

    public const string VertexHelpers = @"
// Catmull-Rom of the cascade's texels (16 exact texel reads, periodic): the field between texels as the CPU queries see it —
// bilinear filtering under-shoots band-edge waves (~10 texels per wavelength) by a few percent of their height
vec3 oceanCR(int c, vec2 p) {
    float n = u_oceanCasDepth.w;
    vec2 s = p / u_oceanL[c] * n;
    vec2 fl = floor(s); vec2 t = s - fl, t2 = t * t, t3 = t2 * t;
    vec4 wx = vec4(-0.5 * t3.x + t2.x - 0.5 * t.x, 1.5 * t3.x - 2.5 * t2.x + 1.0, -1.5 * t3.x + 2.0 * t2.x + 0.5 * t.x, 0.5 * t3.x - 0.5 * t2.x);
    vec4 wz = vec4(-0.5 * t3.y + t2.y - 0.5 * t.y, 1.5 * t3.y - 2.5 * t2.y + 1.0, -1.5 * t3.y + 2.0 * t2.y + 0.5 * t.y, 0.5 * t3.y - 0.5 * t2.y);
    ivec2 i0 = ivec2(fl) - 1;
    int m = int(n) - 1;
    vec3 acc = vec3(0.0);
    for (int j = 0; j < 4; j++) {
        vec3 row = vec3(0.0);
        // (texel centres through the sampler at level 0 — bit-exact texels, without an image load's bounds checks on WebGPU)
        for (int i = 0; i < 4; i++) row += textureLod(u_oceanDisp, vec3((vec2(float((i0.x + i) & m), float((i0.y + j) & m)) + 0.5) / n, float(c)), 0.0).xyz * wx[i];
        acc += row * wz[j];
    }
    return acc;
}
vec3 oceanDisplace(vec2 p, float spacing, vec2 shore) {
    vec3 D = vec3(0.0);
    for (int c = 0; c < 3; c++) {
        float att = oceanAtt(c, shore.x, shore.y);
        if (att <= 0.0) continue;
        float lod = max(0.0, log2(spacing * u_oceanCasDepth.w / u_oceanL[c]) - 0.5);
        D += (c < 2 && lod < 0.25 && u_oceanOpt.x > 0.5 ? oceanCR(c, p) : textureLod(u_oceanDisp, oceanCasUv(p, c), lod).xyz) * att;
    }
    return D;
}
";

    /// <summary>Object-space vertex code: the CDLOD patch grid → morphed world point → displaced surface.</summary>
    public const string Vertex = @"
    vec2 g = pos.xz;
    vec4 lodr = u_oceanLod[int(aPatch.w + 0.5)];
    vec2 wp = aPatch.xy + g * aPatch.z;
    float dist = distance(vec3(wp.x, u_oceanL.w, wp.y), u_oceanCam.xyz);
    float m = clamp((dist - lodr.x) / max(lodr.y - lodr.x, 1e-3), 0.0, 1.0);
    g -= fract(g * 0.5) * 2.0 * m;
    wp = aPatch.xy + g * aPatch.z;
    vec2 shore = oceanShoreAt(wp);
    vec3 D = oceanDisplace(wp, aPatch.z * (1.0 + m), shore);
    D.y += oceanDynAt(wp).r;
    v_oceanRest = wp; v_oceanShore = shore; v_oceanH = D.y; v_oceanMorph = aPatch.w + m;
    // [ocean4] the seabed's depth on the object-detection grid (OceanLook.ObjectGrid): bilinear between the grid's points
    v_oceanMapD = -1.0;   // (off, or beyond the shore map: no detection)
    vec2 sm = (wp - u_oceanShoreXf.xy) * u_oceanShoreXf.z;
    float smPad = u_oceanObj.x * u_oceanShoreXf.z + 1.0;
    if (u_oceanObj.x > 0.0 && u_oceanShoreXf.w > 0.5 && all(greaterThan(sm, vec2(smPad))) && all(lessThan(sm, u_oceanShoreDim.xy - smPad))) {
        vec2 f = (wp - u_oceanObj.yz) / u_oceanObj.x;
        vec2 i = floor(f), w = f - i;
        vec2 p0 = u_oceanObj.yz + i * u_oceanObj.x;
        float d00 = max(oceanShoreAt(p0).x, 0.0), d10 = max(oceanShoreAt(p0 + vec2(u_oceanObj.x, 0.0)).x, 0.0);
        float d01 = max(oceanShoreAt(p0 + vec2(0.0, u_oceanObj.x)).x, 0.0), d11 = max(oceanShoreAt(p0 + vec2(u_oceanObj.x)).x, 0.0);
        v_oceanMapD = min(mix(mix(d00, d10, w.x), mix(d01, d11, w.x), w.y), 100.0);
    }
    // [wyrdmark-ocean] the region looks' weights here (per vertex: the region map is coarse, its borders soft)
    v_oceanRgn = vec4(0.0);
    if (u_oceanRegionXf.w > 0.5) {
        vec2 rt = (wp - u_oceanRegionXf.xy) * u_oceanRegionXf.z;
        vec2 re = min(rt + 1.0, u_oceanRegionDim.xy - rt);   // weights fade out over the cell past the grid's edge texels
        if (re.x > 0.0 && re.y > 0.0) v_oceanRgn = textureLod(u_oceanRegion, (rt + 0.5) / u_oceanRegionDim.xy, 0.0) * clamp(min(re.x, re.y), 0.0, 1.0);
    }
    pos = vec3(wp.x + D.x, u_oceanL.w + D.y, wp.y + D.z);
    normal = vec3(0.0, 1.0, 0.0);
";

    /// <summary>Fragment-only uniforms, helpers and the values the Fragment stage hands to the Final stage (hook blocks are
    /// scoped: private globals carry them).</summary>
    public const string FragmentHelpers = SceneTextures.Glsl + @"
uniform sampler2DArray u_oceanTex;   // layer 0: froth, coverage, streaks, scum; layer 1: caustic, ripple nx, ripple nz, noise
uniform mat4 u_oceanViewProj;
uniform vec4 u_oceanSkyZ;      // zenith radiance rgb, 1 = use the probe when bound
uniform vec4 u_oceanSkyH;      // horizon radiance rgb, 1 = the engine's sky gradient (skyColor) instead
uniform vec4 u_oceanSunDisc;   // sun / moon direction xyz, glow strength
uniform vec4 u_oceanSunGlow;   // glow colour rgb, night 0..1
uniform vec4 u_oceanSigma;     // absorption per metre rgb, scattering turbidity per metre
uniform vec4 u_oceanShallow;   // inscatter colour of shallow water rgb, refraction strength
uniform vec4 u_oceanDeep;      // inscatter colour of deep water rgb, caustics strength
uniform vec4 u_oceanSss;       // crest light colour rgb, strength
uniform vec4 u_oceanFoamC;     // foam colour rgb, amount
uniform vec4 u_oceanFoamW;     // whitecap weight per cascade, shore foam amount
uniform vec4 u_oceanWind;      // wind dir x, z, rain, lightning flash
uniform vec4 u_oceanScrA;      // texture scrolls (wrapped)
uniform vec4 u_oceanScrB;
uniform vec4 u_oceanVar[3];    // unresolved slope variance per octave of wavenumber, 12 octaves from u_oceanMisc.x
uniform vec4 u_oceanMisc;      // octave k0, base roughness alpha, camera under water, detail normal strength
uniform vec4 u_oceanUnder;     // under-water colour rgb, density
uniform vec4 u_oceanRgn[40];      // 4 region looks × 10 vec4 (OceanRegionLook.Pack)
uniform vec4 u_oceanTs;           // [wyrdmark-ocean] painted ripples, surface.ts foam light (1), two-lobe glitter (1), sun glow core
uniform vec4 u_oceanScrC;         // [wyrdmark-ocean] near ripple tile scroll xy, 0, ambient → irradiance scale
uniform vec4 u_oceanDbg;          // [ocean4] measurement only (BDV_OCEAN_AB s:…): skip refraction, shadow, vanishing point, waterline
uniform vec4 u_oceanDbg2;         // [ocean4] measurement only: skip ripples, shore foam, foam lace, crest light

// Fragment → Final
vec2 oc_slope; vec2 oc_waveSlope; float oc_cover; float oc_milk; float oc_far; float oc_camDist;
vec3 oc_B; float oc_vDepth; float oc_thick; bool oc_skyB; bool oc_grab; vec2 oc_suv; vec3 oc_rayD; vec3 oc_fwd;
// screen derivatives of the rest position, taken once at the top of the Fragment stage: every ocean texture read below
// passes explicit gradients (textureGrad) — reads inside per-pixel branches never rely on implicit derivatives
vec2 oc_gx; vec2 oc_gy;
vec4 oceanTex(vec2 uv, float layer, float k) { return textureGrad(u_oceanTex, vec3(uv, layer), oc_gx * k, oc_gy * k); }
vec4 oceanTexR(vec2 uv, float layer, mat2 m, float k) { return textureGrad(u_oceanTex, vec3(uv, layer), m * oc_gx * k, m * oc_gy * k); }
// [wyrdmark-ocean] the water's look here: the open-sea look blended towards the region looks the region map weights
vec3 oc_sigma; float oc_fogK; vec3 oc_shal; float oc_sssK; vec3 oc_deep; float oc_reflK; vec3 oc_sss; float oc_causK;
vec3 oc_reflTint; float oc_shoreK; vec3 oc_glow; float oc_boil; vec3 oc_scumC; float oc_scum; vec3 oc_iceC; float oc_ice;
vec3 oc_foamTint; float oc_calm; float oc_milkK; float oc_glitK;
vec3 oc_foamAlb = vec3(0.0);   // [wyrdmark-ocean] the foam's colour (surface.ts foam light)
float oc_ft2g = 0.5; float oc_edgeN = 0.45;
float oc_obj = 0.0;   // [ocean4] 0…1: something stands in the water here (OceanLook.ObjectGrid)   // [ocean4] fetched once (shore line, foam, crest light; the waterline)
void oceanLookAt(vec2 p) {
    oc_sigma = u_oceanSigma.rgb; oc_fogK = u_oceanSigma.w; oc_shal = u_oceanShallow.rgb; oc_sssK = u_oceanSss.w;
    oc_deep = u_oceanDeep.rgb; oc_reflK = 1.0; oc_sss = u_oceanSss.rgb; oc_causK = u_oceanDeep.w;
    oc_reflTint = vec3(1.0); oc_shoreK = 1.0; oc_glow = vec3(0.0); oc_boil = 0.0; oc_scumC = vec3(0.0); oc_scum = 0.0;
    oc_iceC = vec3(0.0); oc_ice = 0.0; oc_foamTint = vec3(1.0); oc_calm = 0.0; oc_milkK = 1.0; oc_glitK = 1.0;
    if (u_oceanRegionXf.w < 0.5) return;
    vec4 rw = v_oceanRgn;
    for (int k = 0; k < 4; k++) {
        float w = rw[k] * u_oceanRgn[k * 10 + 9].z;
        if (w <= 0.002) continue;
        vec4 a = u_oceanRgn[k * 10], b = u_oceanRgn[k * 10 + 1], c = u_oceanRgn[k * 10 + 2], d = u_oceanRgn[k * 10 + 3], f = u_oceanRgn[k * 10 + 4];
        vec4 g = u_oceanRgn[k * 10 + 5], h = u_oceanRgn[k * 10 + 6], i = u_oceanRgn[k * 10 + 7], j = u_oceanRgn[k * 10 + 8], l = u_oceanRgn[k * 10 + 9];
        oc_sigma = mix(oc_sigma, a.rgb, w); oc_fogK = mix(oc_fogK, a.w, w);
        oc_shal = mix(oc_shal, b.rgb, w); oc_sssK = mix(oc_sssK, b.w, w);
        oc_deep = mix(oc_deep, c.rgb, w); oc_reflK = mix(oc_reflK, c.w, w);
        oc_sss = mix(oc_sss, d.rgb, w); oc_causK = mix(oc_causK, d.w * u_oceanDeep.w, w);
        oc_reflTint = mix(oc_reflTint, f.rgb, w); oc_shoreK = mix(oc_shoreK, f.w, w);
        oc_glow = mix(oc_glow, g.rgb, w); oc_boil = mix(oc_boil, g.w, w);
        oc_scumC = mix(oc_scumC, h.rgb, w); oc_scum = mix(oc_scum, h.w, w);
        oc_iceC = mix(oc_iceC, i.rgb, w); oc_ice = mix(oc_ice, i.w, w);
        oc_foamTint = mix(oc_foamTint, j.rgb, w); oc_calm = mix(oc_calm, j.w, w);
        oc_milkK = mix(oc_milkK, l.x, w); oc_glitK = mix(oc_glitK, l.y, w);
    }
}

vec2 oceanH22(vec2 p) { vec3 p3 = fract(vec3(p.xyx) * vec3(0.1031, 0.1030, 0.0973)); p3 += dot(p3, p3.yzx + 33.33); return fract((p3.xx + p3.yz) * p3.zy); }
// expanding rain rings: a normal xz offset
vec2 oceanRings(vec2 p, float t, float cell, float rate, float width) {
    vec2 g = floor(p / cell), f = p / cell - g;
    vec2 acc = vec2(0.0);
    for (int j = -1; j <= 1; j++) for (int i = -1; i <= 1; i++) {
        vec2 o = vec2(float(i), float(j));
        vec2 h = oceanH22(g + o);
        float ph = fract(t * rate + h.x * 7.31 + h.y * 3.17);
        vec2 d = f - (o + h);
        float r = length(d);
        float w = r - ph * 1.1;
        float k = sin(w * width) * exp(-w * w * width * 2.2) * (1.0 - ph) * (1.0 - ph);
        acc += d / max(r, 1e-3) * k;
    }
    return acc;
}
// the sky the water reflects when nothing on screen does: the probe when bound, else the analytic gradient + sun glow
vec3 oceanSky(vec3 d, float r) {
    if (u_oceanSkyZ.w > 0.5 && physProbeOn()) return physEnvRadiance(d, r) * u_envInfo.z;
    if (u_oceanSkyH.w > 0.5) return skyColor(d);   // the engine's sky gradient: exactly what the sky pixels show
    float t = pow(clamp(d.y, 0.0, 1.0), 0.45);
    vec3 c = mix(u_oceanSkyH.rgb, u_oceanSkyZ.rgb, t);
    float sd = max(dot(d, u_oceanSunDisc.xyz), 0.0);
    c += u_oceanSunGlow.rgb * (pow(sd, 8.0) * 0.35 + pow(sd, 64.0) * u_oceanTs.w) * u_oceanSunDisc.w;
    return c;
}
float oceanFresnel(float c) { return 0.02 + 0.98 * physPow5(clamp(1.0 - c, 0.0, 1.0)); }
// world point behind the surface along the view ray at window depth d (the grab's)
vec3 oceanBehind(float d) { return u_cameraPos + oc_rayD * (bdvViewDistance(min(d, 0.9999999)) / max(dot(oc_rayD, oc_fwd), 1e-3)); }
";

    /// <summary>Surface inputs (before lighting): the wave normal, roughness from the waves the pixel can't resolve, foam as the
    /// diffuse albedo (lit by the engine like any surface: sun, shadows, torches).</summary>
    public const string Fragment = @"
    vec2 rp = v_oceanRest;
    oc_gx = dFdx(rp); oc_gy = dFdy(rp);
    vec2 shore = v_oceanShore;
    vec4 sl = vec4(0.0);
    float capF = 0.0;
    for (int c = 0; c < 3; c++) {
        float att = oceanAtt(c, shore.x, shore.y);
        if (att <= 0.0) continue;
        vec3 uvw = oceanCasUv(rp, c);
        vec2 gx = oc_gx / u_oceanL[c], gy = oc_gy / u_oceanL[c];
        sl += textureGrad(u_oceanDeriv, uvw, gx, gy) * att;
        // whitecaps only on a sea that breaks (surface.ts: none below S ≈ 0.2): no foam fetch on calm days
#if OC_CAPS
        if (u_oceanSea.x > 0.15) capF += textureGrad(u_oceanDisp, uvw, gx, gy).w * att * u_oceanFoamW[c];
#endif
    }
    capF *= smoothstep(0.15, 0.3, u_oceanSea.x);
    oc_camDist = distance(u_cameraPos, v_fragPos);
    oc_far = smoothstep(80.0, 900.0, oc_camDist);
    oceanLookAt(v_fragPos.xz);
    vec4 dyn = oc_camDist < 120.0 ? oceanDynAt(rp) : vec4(0.0);
    vec2 slope = sl.xy / max(vec2(1.0) + sl.zw, vec2(0.15));
    oc_waveSlope = slope;
    vec2 dg = dyn.yz * 0.9; dg /= 1.0 + length(dg) * 1.4;
    slope += dg;
    // capillary detail (beyond the finest cascade) + rain rings, close to the camera
    float detail = u_oceanMisc.w * (1.0 - smoothstep(20.0, 140.0, oc_camDist)) * (0.35 + 0.65 * u_oceanSea.z) * (1.0 - oc_calm);
#if OC_DETAIL
    if (detail > 0.001) {
        vec2 n1 = oceanTex(rp / 3.1 + u_oceanScrA.xy, 1.0, 1.0 / 3.1).gb * 2.0 - 1.0;
        vec2 n2 = oceanTexR(mat2(0.8, -0.6, 0.6, 0.8) * rp / 1.3 + u_oceanScrA.zw, 1.0, mat2(0.8, -0.6, 0.6, 0.8), 1.0 / 1.3).gb * 2.0 - 1.0;
        slope += (n1 * 0.6 + n2 * 0.4) * 0.09 * detail;
    }
#endif
    // [wyrdmark-ocean] painted ripples (OceanLook.RippleNormals: surface.ts's two scrolling tiles + a near one, their slope
    // from the wind and the sea state)
    if (u_oceanTs.x > 0.001 && u_oceanDbg2.x < 0.5) {
        float dstr = (0.16 + 0.62 * u_oceanSea.z + 0.3 * u_oceanSea.x) * (1.0 - oc_calm) + 0.04;
        mat2 rr = mat2(0.8, -0.6, 0.6, 0.8);
        // (uniform control flow: implicit derivatives, cheaper than explicit gradients)
        vec2 r1 = texture(u_oceanTex, vec3(rp / 13.0 + u_oceanScrA.xy, 1.0)).gb;
        vec2 r2 = texture(u_oceanTex, vec3(rr * rp / 4.7 + u_oceanScrA.zw, 1.0)).gb;
        vec2 nd = (r1 * 1.1 + r2 * 0.8 - 0.95) * dstr * mix(1.0, 0.35, smoothstep(25.0, 320.0, oc_camDist));
        if (oc_camDist < 70.0) nd += (oceanTex(rp / 1.6 + u_oceanScrC.xy, 1.0, 1.0 / 1.6).gb * 2.0 - 1.0) * 0.2 * dstr * (1.0 - oc_camDist / 70.0);
        slope -= nd * u_oceanTs.x;
    }
#if OC_RAIN
    if (u_oceanWind.z > 0.01 && oc_camDist < 60.0)
        slope -= oceanRings(rp, u_oceanCam.w, 0.32, 1.3, 30.0) * 0.18 * u_oceanWind.z * (1.0 - oc_camDist / 60.0) * (1.0 - 0.65 * smoothstep(0.3, 0.85, u_oceanSea.x));
#endif
    // boiling water (a region look): bubble rings close to the camera
#if OC_BOIL
    if (oc_boil > 0.01 && oc_camDist < 70.0) slope -= oceanRings(rp * 0.7, u_oceanCam.w, 1.4, 0.55, 14.0) * 0.5 * oc_boil * (1.0 - oc_camDist / 70.0);
#endif
    oc_slope = slope;
    N = normalize(vec3(-slope.x, 1.0, -slope.y));
    // roughness: the slope variance of the waves this pixel's footprint averages away (Bruneton et al. 2010)
    float fw = max(length(dFdx(rp)), length(dFdy(rp))) * 2.0;
    float alphaR = u_oceanMisc.y;
#if OC_VAR
    if (u_oceanTs.z < 0.5) {   // ([wyrdmark-ocean] surface.ts's glitter has its own lobes: no roughness needed)
        float ores = log2(3.14159 / max(fw, 1e-4) / u_oceanMisc.x);
        float var = 0.0;
        for (int o = 0; o < 12; o++) var += u_oceanVar[o / 4][o % 4] * clamp(float(o) + 1.0 - ores, 0.0, 1.0);
        alphaR = sqrt(u_oceanMisc.y * u_oceanMisc.y + var);
    }
#endif
    rough = clamp(sqrt(alphaR), 0.0, 1.0);

    // the scene behind (opaque grab): depth of water under this pixel, path length through it
    oc_suv = bdvSceneUv();
    oc_grab = u_sceneInfo.z > 0.5;
    oc_fwd = -vec3(u_view[0][2], u_view[1][2], u_view[2][2]);
    oc_rayD = -V;
    float sd = oc_grab ? bdvSceneDepth(oc_suv) : 1.0;
    oc_skyB = sd >= 0.99999;
    oc_B = oceanBehind(sd);
    oc_vDepth = oc_skyB ? 400.0 : max(v_fragPos.y - oc_B.y, 0.0);
    // [ocean4] the seabed map says it is much deeper here than what the camera sees under the surface: a hull, a rock, a body (or a
    // bank the grid cannot resolve) — surface.ts's objFac: no shore line / surf bands, deep-water colour, no waterline there
    oc_obj = (v_oceanMapD >= 0.0 && !oc_skyB) ? smoothstep(2.5, 8.0, v_oceanMapD - oc_vDepth) : 0.0;
    oc_thick = oc_skyB ? 400.0 : distance(v_fragPos, oc_B);

    // foam coverage: whitecaps (persistent), the folding of the summed field now, wakes, wind streaks, the shore line
    float jac = (1.0 + sl.z) * (1.0 + sl.w);
    float fold = smoothstep(0.75, 0.25, jac) * smoothstep(0.15, 0.6, u_oceanSea.x);
    float foamAmt = capF + fold * 0.5 + dyn.w;
#if OC_STREAK
    if (u_oceanSea.x > 0.35) {
        vec2 wd = u_oceanWind.xy;
        vec2 su = vec2(dot(rp, wd), dot(rp, vec2(-wd.y, wd.x)));
        foamAmt += smoothstep(0.38, 0.9, texture(u_oceanTex, vec3(su.x / 60.0, su.y / 7.0, 0.0)).b) * smoothstep(0.4, 0.95, u_oceanSea.x) * 0.42;
    }
#endif
    // [ocean4] the coverage noise every foam / crest term reads: fetched once
    float ft2g = oceanTex(rp / 23.0 + u_oceanScrB.zw, 0.0, 1.0 / 23.0).g;
    oc_ft2g = ft2g;
    // (derivatives outside any per-pixel branch: they are undefined in divergent control flow)
    float wpx = max(length(fwidth(v_fragPos.xz)), 1e-4);
    float bankD = fwidth(oc_vDepth);
    if (oc_grab && !oc_skyB && oc_vDepth < 3.0 && u_oceanDbg2.y < 0.5) {
        // horizontal distance to the waterline ≈ depth / bank slope: thin lines on gentle banks, no flat sheets
        float bank = clamp(bankD / wpx, 0.035, 2.0);
        float shoreDist = oc_vDepth / bank;
        float edgeN = oceanTex(v_fragPos.xz / 17.0 + 0.37, 0.0, 1.0 / 17.0).g * 0.65 + oceanTex(v_fragPos.xz / 5.3, 0.0, 1.0 / 5.3).r * 0.35;
        oc_edgeN = edgeN;
        float vDE = oc_vDepth + (edgeN - 0.45) * 0.14;
        float line = smoothstep(0.32, 0.02, vDE) * smoothstep(0.0, 0.02, vDE) * smoothstep(1.4, 0.25, shoreDist) * (0.55 + 0.6 * ft2g) * mix(1.0, 0.35, oc_obj);
        float bands = smoothstep(0.8, 1.0, sin(oc_vDepth * 2.4 + u_oceanScrB.y * 6.2832 + ft2g * 3.0)) * smoothstep(2.6, 0.5, oc_vDepth) * smoothstep(9.0, 3.0, shoreDist) * 0.7 * mix(1.0, 0.15, oc_obj);
        foamAmt += (line + bands) * u_oceanFoamW.w * oc_shoreK;
    }
    float fa = clamp(foamAmt * u_oceanFoamC.w, 0.0, 1.5);
    oc_cover = 0.0; oc_milk = 0.0;
    float le = 0.0;
    if (fa > 0.02 && u_oceanDbg2.z < 0.5) {
        // the lace: two scales (the finer rotated and drifting), a coverage threshold falling as foam thickens, soft edges
        vec4 ft = oceanTex(rp / 7.0 + vec2(u_oceanScrB.x, 0.0), 0.0, 1.0 / 7.0);
        float ft2 = ft2g;
        float lace2 = oceanTexR(mat2(0.8, -0.6, 0.6, 0.8) * rp / 2.7 + vec2(-u_oceanScrB.x * 1.7, u_oceanScrB.x * 0.6), 0.0, mat2(0.8, -0.6, 0.6, 0.8), 1.0 / 2.7).r;
        float lace = mix(ft.r, ft.r * 0.55 + lace2 * 0.45, 1.0 - oc_far);
        float thr = 0.94 - 0.7 * smoothstep(0.0, 1.15, fa);
        le = lace + ft2 * 0.12 - thr;
        float aa = 0.06 + fw * 0.6;   // the lace's own screen-space rate (fw: the footprint, outside the branch)
        oc_cover = clamp(smoothstep(-aa, aa, le) * (0.52 + 0.4 * smoothstep(0.05, 1.0, fa)) * smoothstep(0.02, 0.2, fa) * (1.0 - oc_far * 0.5), 0.0, 0.95);
        oc_milk = smoothstep(0.02, 0.8, fa) * 0.26 * (1.0 - oc_far) * oc_milkK;
    }
    vec3 alb = u_oceanFoamC.rgb * oc_foamTint * (0.84 + 0.16 * smoothstep(0.0, 0.3, le));
    // surface films of a region look, lit by the engine like the foam: scum / duckweed, slush ice
#if OC_SCUM
    if (oc_scum > 0.01) {
        float sc = oceanTex(rp / 9.0 + vec2(u_oceanCam.w * 0.002, 0.0), 0.0, 1.0 / 9.0).a * smoothstep(0.3, 0.9, oc_scum) * 0.6 * (1.0 - 0.7 * oc_far);
        alb = mix(alb, oc_scumC, sc * (1.0 - oc_cover) / max(oc_cover + sc * (1.0 - oc_cover), 1e-4)); oc_cover += sc * (1.0 - oc_cover);
    }
#endif
#if OC_ICE
    if (oc_ice > 0.01 && oc_far < 0.9) {
        float ic = smoothstep(0.62, 0.9, oceanTex(rp / 13.0 + 0.3, 0.0, 1.0 / 13.0).g) * (0.55 + 0.45 * oceanTex(rp / 5.0, 0.0, 1.0 / 5.0).r) * oc_ice * (1.0 - oc_far) * 0.35;
        alb = mix(alb, oc_iceC, ic * (1.0 - oc_cover) / max(oc_cover + ic * (1.0 - oc_cover), 1e-4)); oc_cover += ic * (1.0 - oc_cover);
    }
#endif
    oc_foamAlb = alb;
    if (u_oceanTs.z > 0.5) specularIntensity = 0.0;   // [wyrdmark-ocean] two-lobe glitter: the Final stage draws the highlight
    albedo = u_oceanTs.y > 0.5 ? vec3(0.0) : alb * oc_cover;   // [wyrdmark-ocean] surface.ts foam light: the Final stage lights it
    metal = 0.0;
    alpha = 1.0;
    emissive = vec3(0.0);
";

    /// <summary>The water after the engine lit the foam and the specular: body (refraction, absorption, inscatter, crest
    /// light, caustics), reflection (SSR → on-screen sky / far land → sky), the waterline, the view from below.</summary>
    public const string Final = @"
    vec3 camP = u_cameraPos;
    vec3 Vv = V;
    // seen from below only when the camera is under water: from above, a back face is the far side of a crest past its
    // top (folded, or at the horizon's grazing silhouettes) and shades as the surface it is
    bool fromBelow = !gl_FrontFacing && u_oceanMisc.z > 0.5;
    vec3 Nw = fromBelow ? -N : N;
    float NdV = max(dot(Nw, Vv), 0.0);
    // the sun (light 0 when directional): its radiance and shadow, read here — no Light stage, so the engine's light loop
    // keeps skipping lights that cannot reach this pixel ([wyrdmark-ocean] a Light stage cost ~1.4 ms at the coast board)
    vec3 Ls = vec3(0.0, 1.0, 0.0), sunRad = vec3(0.0);
    float sunVis = 1.0;
    if (u_lightCount > 0 && u_lightType[0] == 0) { sunRad = lightAt(0, v_fragPos, Ls); if (u_oceanScrC.z > 0.5 && u_oceanDbg.y < 0.5) sunVis = lightVisibility(0, v_fragPos, N, Ls); }
    float sunUp = smoothstep(-0.05, 0.15, Ls.y);
    // [wyrdmark-ocean] the water's light in surface.ts's units — a white Lambertian's radiance (irradiance / π): the ambient
    // (the scene's ambient × AmbientScale = irradiance, + the probe's) and the sun
    vec3 amb = (physAmbient(vec3(0.0, 1.0, 0.0)) * u_oceanScrC.w + (physProbeOn() ? physEnvIrradiance(vec3(0.0, 1.0, 0.0)) * (PI * u_envInfo.z) : vec3(0.0))) / PI;
    vec3 oSunL = sunRad / PI;
    vec3 wcol;
#if OC_UNDER
    if (fromBelow) {
        // Snell's window: the sky through the surface, total internal reflection outside it
        vec3 I = -Vv;
        vec3 T = refract(I, -Nw, 1.33);
        vec3 deep = u_oceanUnder.rgb;
        if (dot(T, T) < 0.01) {
            wcol = deep * 1.35;
        } else {
            vec2 ruv = clamp(oc_suv + (T.xz - I.xz) * 0.08, 0.002, 0.998);
            vec3 through = oc_grab ? bdvSceneColor(ruv) : oceanSky(T, 0.1);
            float cosT = max(dot(I, Nw), 0.0);
            float fr = 0.02 + 0.98 * pow(1.0 - cosT, 5.0);
            wcol = mix(through * vec3(0.75, 0.95, 1.0), deep * 1.5, clamp(fr * 1.6, 0.0, 1.0));
            wcol += oSunL * sunVis * pow(max(dot(T, Ls), 0.0), 600.0) * 30.0 * sunUp;
            wcol += deep * 2.0 * smoothstep(0.5, 0.95, 1.0 - cosT);
        }
        color = mix(wcol, u_oceanUnder.rgb * 2.5 + amb * 0.2, oc_cover * 0.8);
    } else
#endif
    {
        // ── refraction: the bottom through the water, offset by the waves; never something in front of the surface
        vec3 refr = vec3(0.0); vec3 RB = oc_B; bool rsky = oc_skyB; float rDepth = oc_vDepth, rThick = oc_thick;
        if (oc_grab && u_oceanDbg.x < 0.5) {
            vec2 roff = Nw.xz * u_oceanShallow.w * clamp(oc_thick * 0.25, 0.0, 1.0) * (1.0 - oc_far) * (1.0 - 0.55 * u_oceanSea.x) * (1.0 - 0.6 * oc_obj);
            float rl = length(roff); if (rl > 0.012) roff *= 0.012 / rl;
            vec2 ruv = clamp(oc_suv + roff, 0.001, 0.999);
            float rsd = bdvSceneDepth(ruv);
            vec3 rb = oceanBehind(rsd);
            if (rsd < 0.99999 && rb.y > v_fragPos.y + 0.05) ruv = oc_suv;
            else { RB = rb; rsky = rsd >= 0.99999; rDepth = rsky ? 400.0 : max(v_fragPos.y - RB.y, 0.0); rThick = rsky ? 400.0 : distance(v_fragPos, RB); }
            refr = bdvSceneColor(ruv);
            // caustics on a shallow, sunlit bottom
            if (!rsky && rDepth < 14.0 && sunUp > 0.0 && oc_causK > 0.0 && oc_camDist < 160.0) {
                vec2 cp = RB.xz;
                float c1 = oceanTex(cp / 6.0 + u_oceanScrA.xy * 0.7, 1.0, 1.0 / 6.0).r;
                float c2 = oceanTexR(mat2(0.6, 0.8, -0.8, 0.6) * cp / 7.3 + u_oceanScrA.zw * 0.7, 1.0, mat2(0.6, 0.8, -0.8, 0.6), 1.0 / 7.3).r;
                float caus = min(c1, c2) * 2.6 * exp(-rDepth * 0.22) * smoothstep(0.0, 0.5, rDepth) * sunUp * sunVis * oc_causK;
                refr *= 1.0 + caus * (0.6 + 0.4 * u_oceanSea.z) * (1.0 - oc_camDist / 160.0);
            }
        }
        // ── body: absorption per channel + inscatter (turquoise shallows → navy deep)
        vec3 lightW = amb + oSunL * sunVis * (0.32 * max(Ls.y, 0.0) + 0.04);
        vec3 inscat = mix(oc_shal, oc_deep, smoothstep(0.8, 22.0, mix(rDepth, max(rDepth, v_oceanMapD), oc_obj))) * lightW;
        vec3 Tabs = exp(-oc_sigma * rThick);
        float fogT = exp(-rThick * oc_fogK);
        vec3 body = refr * Tabs * fogT + inscat * (1.0 - fogT);
        // heat glowing up from below (a region look: the Cinderwaste), strongest in the troughs
        body += oc_glow * (0.6 + 0.4 * smoothstep(0.4, -0.6, v_oceanH / (u_oceanSea.y * 1.4 + 0.04)));
        // ── crest light (WYRDMARK's turquoise crests): sun and sky light through the thin upper part of the waves, strongest
        // looking towards the sun through a crest; gated by the height above the local rms so only real crests glow
        vec3 Lh = normalize(vec3(Ls.x, max(Ls.y, 0.05) * 0.4, Ls.z));
        float back = pow(clamp(dot(-Vv, Lh) * 0.5 + 0.5, 0.0, 1.0), 3.0);
        float crest = smoothstep(0.2, 1.25, v_oceanH / (u_oceanSea.y * 1.4 + 0.04));
        float thin = 0.35 + 0.65 * pow(1.0 - NdV, 2.0);
        float ftg = oc_ft2g;
        body += oc_sss * (oSunL * sunVis * (0.2 + 1.3 * back) * sunUp + amb * 0.45) * crest * thin * (0.45 + 0.5 * u_oceanSea.x) * (0.5 + 0.8 * ftg) * oc_sssK;

        // ── reflection: SSR (near, calm-ish water) → the reflected direction's vanishing point on screen (the sky with its
        // clouds, far land) → the sky (probe or gradient)
        vec3 Rd = reflect(-Vv, Nw);
        if (Rd.y < 0.02) Rd = normalize(vec3(Rd.x, 0.02 + (0.02 - Rd.y) * 0.2, Rd.z));
        float F = oceanFresnel(NdV);
        F = mix(F, 0.9, smoothstep(0.35, 0.0, NdV) * 0.25);
        F *= (1.0 - 0.25 * smoothstep(0.4, 1.0, u_oceanSea.x)) * oc_reflK;
        vec3 refl = oceanSky(Rd, rough);
        float got = 0.0;
        // what scatters the reflection, known before marching (rough / rippled water, a rough sea): where it leaves nothing,
        // no march at all — the same picture, and rippled water (most of a windy sea) costs no ray march
        float ssrK = (1.0 - smoothstep(0.2, 0.55, u_oceanSea.x)) * (1.0 - smoothstep(0.06, 0.2, length(oc_slope - oc_waveSlope))) * (1.0 - smoothstep(0.18, 0.32, rough));
        if (oc_grab && u_oceanSea.w > 0.5 && F > 0.09 && oc_camDist < 300.0 && ssrK > 0.004) {
            // clip space is linear along the ray: c(t) = c0 + t·cd (one matrix product, not one per step)
            vec4 c0 = u_oceanViewProj * vec4(v_fragPos, 1.0), cd = u_oceanViewProj * vec4(Rd, 0.0);
            float t = 0.6 + oc_camDist * 0.012, tp = 0.0;
            for (int i = 0; i < 7; i++) {   // [ocean4] 7 steps × 2.4 reach as far as 10 × 1.85 (the refinement below finds the hit)
                vec4 cl = c0 + cd * t;
                if (cl.w <= 0.0) break;
                vec2 uv = cl.xy / cl.w * 0.5 + 0.5;
                if (uv.x < 0.0 || uv.x > 1.0 || uv.y < 0.0 || uv.y > 1.0) break;
                float dd = bdvSceneDepth(uv);
                if (dd < 0.99999) {
                    float sz = bdvViewDistance(dd);
                    if (cl.w > sz && cl.w - sz < max(1.5, (t - tp) * 1.2)) {
                        float a = tp, b = t;
                        for (int k = 0; k < 3; k++) {
                            float mm = 0.5 * (a + b); vec4 cm = c0 + cd * mm; vec2 um = cm.xy / cm.w * 0.5 + 0.5;
                            if (cm.w > bdvViewDistance(bdvSceneDepth(um))) b = mm; else a = mm;
                        }
                        vec4 cb = c0 + cd * b; vec2 ub = cb.xy / cb.w * 0.5 + 0.5;
                        vec2 e = min(ub, 1.0 - ub) * 8.0;
                        // rough or rippled water scatters the reflection: no hard mirror specks of hulls and rocks there
                        got = clamp(min(e.x, e.y), 0.0, 1.0) * (1.0 - smoothstep(0.6, 1.0, b / 600.0)) * ssrK;
                        refl = mix(refl, bdvSceneColor(ub), got);
                        break;
                    }
                }
                tp = t; t *= 2.4;
            }
        }
        if (oc_grab && got < 0.99 && u_oceanDbg.z < 0.5) {
            vec4 cl = u_oceanViewProj * vec4(Rd, 0.0);
            if (cl.w > 0.0) {
                vec2 uv = cl.xy / cl.w * 0.5 + 0.5;
                vec2 e = min(uv, 1.0 - uv) * 10.0;
                float inside = clamp(min(e.x, e.y), 0.0, 1.0) * (1.0 - got);
                if (inside > 0.0) {
                    float dd = bdvSceneDepth(uv);
                    vec3 sc = bdvSceneColor(uv);
                    if (dd >= 0.99999) refl = mix(refl, sc, inside);
                    else if (bdvViewDistance(dd) > 350.0) refl = mix(refl, sc, inside * 0.9);
                }
            }
        }
        refl *= oc_reflTint;
        wcol = mix(body, refl, clamp(F, 0.0, 1.0));
        // aerated water under thin foam: a milky pale-turquoise veil
        vec3 litF = amb * 1.1 + oSunL * sunVis * (0.35 + 0.45 * max(dot(N, Ls), 0.0)) * 0.5;
        wcol = mix(wcol, vec3(0.34, 0.5, 0.52) * litF + u_oceanSkyH.rgb * 0.03, oc_milk);
        // the waterline: a soft, wandering edge that melts into wet ground
        if (oc_grab && !oc_skyB && oc_vDepth < 0.5 && u_oceanDbg.w < 0.5) {
            float vDE = oc_vDepth + (oc_edgeN - 0.45) * 0.14;   // (the shore block's fetch: vDepth < 0.5 lies inside its vDepth < 3)
            wcol = mix(refr * vec3(0.74, 0.76, 0.78), wcol, mix(smoothstep(0.0, 0.07, vDE), 1.0, oc_obj));
        }
        vec3 oSpec = specularLight;
#if OC_GLITTER
        if (u_oceanTs.z > 0.5) {
            // [wyrdmark-ocean] surface.ts's sun / moon glitter instead of the engine's specular (off in the Fragment stage): a
            // broad GGX sheen + tight glints from the detail normals
            vec3 Hs = normalize(Ls + Vv);
            float NdH = max(dot(Nw, Hs), 0.0);
            float a2 = 0.0016 + 0.012 * u_oceanSea.z + 0.01 * u_oceanSea.x;
            float dg = NdH * NdH * (a2 - 1.0) + 1.0, D = a2 / (PI * dg * dg);
            float a2b = a2 * 0.12, dg2 = NdH * NdH * (a2b - 1.0) + 1.0, D2 = a2b / (PI * dg2 * dg2);
            oSpec += oSunL * sunVis * (D + D2 * 0.35) * oceanFresnel(max(dot(Hs, Vv), 0.0)) * 0.45 * max(dot(Nw, Ls), 0.0)
                  * smoothstep(-0.02, 0.05, Ls.y) * (1.0 + 7.0 * u_oceanSunGlow.w);
        }
#endif
        if (u_oceanTs.y > 0.5) {
            // surface.ts's soft foam light: the ambient and half the sun on white-grey froth (+ a touch of the sky)
            vec3 foamLit = oc_foamAlb * litF + u_oceanSkyH.rgb * 0.05;
            color = mix(wcol + oSpec * oc_glitK, foamLit, oc_cover) + diffuseTotal;
        } else color = (wcol + oSpec * oc_glitK) * (1.0 - oc_cover) + diffuseTotal;
    }
    color *= 1.0 + u_oceanWind.w * 0.8;
";
}
