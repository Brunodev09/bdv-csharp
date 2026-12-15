namespace BdvEngine;

/// <summary>
/// [shadows] Cascaded sun shadows and point-light shadows in the surface shader (docs/native/shadows.md). Spliced into the
/// lit / PBR fragment declarations before <c>sunVisibility</c>. [integration] Each block exists only in the program variants
/// whose frame uses it (<see cref="SurfaceFrame"/>: <c>BDV_SUN_SHADOW == 2</c>, <c>BDV_POINT_SHADOWS</c>); the others keep a
/// stub returning 1, so hooks may always call <c>cascadeVisibility</c> / <c>pointShadowVisibility</c>.
///
/// <para><b>Filtering.</b> Every tap is one <c>textureGather</c> (the 2×2 depth footprint) compared in the shader and
/// interpolated bilinearly — the result of a hardware PCF lookup, but from raw depths, so the same fetches serve the PCSS
/// blocker search. Taps lie on a Vogel disk rotated per pixel by interleaved-gradient noise (one sin/cos per lookup; the
/// disk is walked by a constant golden-angle rotation). PCF: 8 taps. PCSS: 8 search taps (32 depths), then 12 filter taps
/// whose radius follows the receiver–blocker distance and the light's size.</para>
/// <para><b>Cube faces.</b> A point-light tap gathers on the cube array by direction: the hardware selects the face and,
/// across an edge, the texels of the neighbouring face. The bilinear weights come from the tap's face coordinates (the
/// cube-map face rules), the reference depth from the receiver's distance along that face's axis.</para>
/// </summary>
internal static partial class SurfaceGlsl
{
    internal const string ShadowsGlsl = @"
// ── [shadows] cascaded sun shadows + point-light shadows ([integration] declared only by the variants that use them) ──
#if BDV_SUN_SHADOW == 2
uniform int u_shadowCsmCount;
uniform mat4 u_shadowCsmVP[4];
uniform vec4 u_shadowCsmInfo[4];     // texel world size, depth range (world), containment inset (box units), sphere radius
uniform vec4 u_shadowCsmParams;      // depth bias (texels), normal bias (texels), blend fraction, PCF radius (texels)
uniform vec4 u_shadowCsmFade;        // fade start (view depth), max distance, PCSS 2·tan(angle/2) (0 = PCF), max softness (texels)
uniform vec3 u_shadowCsmViewDir;     // camera forward (world)
uniform float u_shadowCsmRes;
uniform sampler2DArray u_shadowCascades;
#endif

#if BDV_POINT_SHADOWS
uniform int u_shadowPointCount;
uniform vec4 u_shadowPointA[8];      // light position, light index
uniform vec4 u_shadowPointB[8];      // near, far, PCF radius (texels), strength
uniform vec4 u_shadowPointC[8];      // source radius (world), cube slot, -, -
uniform vec4 u_shadowPointParams;    // depth bias (texels), normal bias (texels), PCSS (1) / PCF (0), max softness (texels)
uniform float u_shadowPointRes;
uniform samplerCubeArray u_shadowPointMap;
#endif

#if BDV_SUN_SHADOW == 2 || BDV_POINT_SHADOWS
const mat2 BDV_GOLDEN = mat2(-0.7373688, 0.6754903, -0.6754903, -0.7373688);   // rotation by the golden angle
float bdvShadowNoise() { return fract(52.9829189 * fract(dot(gl_FragCoord.xy, vec2(0.06711056, 0.00583715)))) * 6.283185307179586; }
#endif

#if BDV_SUN_SHADOW == 2

// One PCF tap: the 2x2 depth footprint around uv, each texel compared with the RECEIVER PLANE's depth at that texel
// (z at the receiver + the plane's depth gradient g, window depth per uv unit), bilinearly weighted. Comparing against
// the plane instead of one depth is what keeps wide kernels free of acne on slopes without a large constant bias.
float csmTap(vec2 uv, float layer, float z, vec2 rel, vec2 g, float invRes) {
    vec2 st = uv * u_shadowCsmRes - 0.5;
    vec2 fl = floor(st);
    vec2 f = st - fl;
    vec2 base = (fl + 0.5) * invRes - uv + rel;   // texel (i0, j0) centre relative to the receiver
    float z00 = z + dot(g, base);
    vec2 gt = g * invRes;
    vec4 zr = vec4(z00 + gt.y, z00 + gt.x + gt.y, z00 + gt.x, z00);   // gather order: (i0,j1) (i1,j1) (i1,j0) (i0,j0)
    vec4 d = textureGather(u_shadowCascades, vec3((fl + 1.0) * invRes, layer));
    vec4 c = step(zr, d);
    return mix(mix(c.w, c.z, f.x), mix(c.x, c.y, f.x), f.y);
}
#if defined(BDV_CSM5) && !defined(BDV_SUN_PCSS)
const vec2 BDV_VOGEL5[5] = vec2[5](
    vec2(0.3162278, 0.0000000), vec2(-0.4038735, 0.3699813), vec2(0.0618192, -0.7043992),
    vec2(0.5090565, 0.6639738), vec2(-0.9341811, -0.1652433)
);
float csmFilterFixed(vec2 uv, float layer, float z, vec2 g, float radius, vec2 rot, float invRes) {
    vec2 rs = rot * (radius * invRes);
    mat2 rm = mat2(rs.x, rs.y, -rs.y, rs.x);
    float s = 0.0;
    for (int k = 0; k < 5; k++) {
        vec2 o = rm * BDV_VOGEL5[k];
        s += csmTap(uv + o, layer, z, o, g, invRes);
    }
    return s * 0.2;
}
#else
const vec2 BDV_VOGEL8[8] = vec2[8](
    vec2(0.2500000, 0.0000000), vec2(-0.3192901, 0.2924959), vec2(0.0488724, -0.5568765), vec2(0.4024445, 0.5249174),
    vec2(-0.7385350, -0.1306363), vec2(0.6996046, -0.4450315), vec2(-0.2340038, 0.8704836), vec2(-0.4462715, -0.8592677)
);
float csmFilterFixed(vec2 uv, float layer, float z, vec2 g, float radius, vec2 rot, float invRes) {
    vec2 rs = rot * (radius * invRes);
    mat2 rm = mat2(rs.x, rs.y, -rs.y, rs.x);
    float s = 0.0;
    for (int k = 0; k < 8; k++) {
        vec2 o = rm * BDV_VOGEL8[k];
        s += csmTap(uv + o, layer, z, o, g, invRes);
    }
    return s * 0.125;
}
#endif
#ifdef BDV_SUN_PCSS
float csmFilter12(vec2 uv, float layer, float z, vec2 g, float radius, vec2 rot, float invRes) {
    float s = 0.0;
    float scale = radius * invRes;
    vec2 v = rot;
    for (int k = 0; k < 12; k++) {
        vec2 o = v * (sqrt((float(k) + 0.5) / 12.0) * scale);
        s += csmTap(uv + o, layer, z, o, g, invRes);
        v = BDV_GOLDEN * v;
    }
    return s / 12.0;
}
#endif
// shadow of cascade c at p; inside = the box holds p; edge = 0 at the box centre .. 1 at its edge
float csmCascade(int c, vec3 p, vec3 n, vec2 rot, out bool inside, out float edge) {
    vec4 info = u_shadowCsmInfo[c];
    mat4 M = u_shadowCsmVP[c];
    vec4 lp = M * vec4(p + n * (u_shadowCsmParams.y * info.x), 1.0);
    vec3 pr = lp.xyz / lp.w;
    vec2 q = abs(pr.xy);
    edge = max(q.x, q.y);
    inside = edge < 1.0 - info.z && pr.z <= 1.0;
    if (!inside) return 1.0;
    pr = pr * 0.5 + 0.5;
    float z = pr.z - u_shadowCsmParams.x * info.x / info.y;
    if (z <= 0.0) return 1.0;
    // receiver plane in the cascade's clip space (orthographic rows are orthogonal): its depth gradient per uv unit,
    // limited to 8 texels of depth per texel (grazing light)
    vec3 ax = vec3(M[0][0], M[1][0], M[2][0]), ay = vec3(M[0][1], M[1][1], M[2][1]), az = vec3(M[0][2], M[1][2], M[2][2]);
    vec3 nc = vec3(dot(ax, n) / dot(ax, ax), dot(ay, n) / dot(ay, ay), dot(az, n) / dot(az, az));
    vec2 g = -nc.xy / (abs(nc.z) > 1e-6 ? nc.z : 1e-6);
    float gmax = 8.0 * info.x * u_shadowCsmRes / info.y;
    float gl = length(g);
    if (gl > gmax) g *= gmax / gl;
    float layer = float(c);
    float invRes = 1.0 / u_shadowCsmRes;
    // [wyrdmark-ocean] Material.FastShadowFilter: one 2×2 bilinear PCF tap (water: its own normals hide any penumbra)
    if ((u_matFlags & 8) != 0) return csmTap(pr.xy, layer, z, vec2(0.0), g, invRes);
    float radius = u_shadowCsmParams.w;
#ifdef BDV_SUN_PCSS
    if (u_shadowCsmFade.z > 0.0) {
        // PCSS: blocker search over the widest penumbra, then a filter as wide as this receiver's penumbra
        float sr = u_shadowCsmFade.w;
        vec2 srs = rot * (sr * invRes);
        mat2 srm = mat2(srs.x, srs.y, -srs.y, srs.x);
        float sum = 0.0, cnt = 0.0;
        float gBias = abs(dot(g, vec2(1.0))) * invRes;
        for (int k = 0; k < 8; k++) {
            vec2 o = srm * BDV_VOGEL8[k];
            vec4 d = textureGather(u_shadowCascades, vec3(pr.xy + o, layer));
            vec4 b = vec4(lessThan(d, vec4(z + dot(g, o) - gBias)));
            sum += dot(d, b); cnt += dot(b, vec4(1.0));
        }
        if (cnt < 0.5) return 1.0;
        float dz = max(z - sum / cnt, 0.0) * info.y;                 // receiver to blocker, world units along the sun
        radius = clamp(0.5 * dz * u_shadowCsmFade.z / info.x, radius, u_shadowCsmFade.w);
        return csmFilter12(pr.xy, layer, z, g, radius, vec2(rot.y, -rot.x), invRes);
    }
#endif
    return csmFilterFixed(pr.xy, layer, z, g, radius, rot, invRes);
}
float cascadeVisibility(vec3 fragPos, vec3 N, vec3 L) {
    if ((u_matFlags & 1) != 0) return 1.0;
    float viewZ = dot(fragPos - u_viewPos, u_shadowCsmViewDir);
    if (viewZ >= u_shadowCsmFade.y) return 1.0;
    vec3 n = normalize(v_normal);
    if (!gl_FrontFacing) n = -n;
    float phi = bdvShadowNoise();
    vec2 rot = vec2(cos(phi), sin(phi));
    float vis = 1.0;
    for (int c = 0; c < 4; c++) {
        if (c >= u_shadowCsmCount) break;
        bool inside; float edge;
        float s = csmCascade(c, fragPos, n, rot, inside, edge);
        if (!inside) continue;
        float outer = 1.0 - u_shadowCsmInfo[c].z;
        float w = c + 1 < u_shadowCsmCount ? smoothstep(outer - u_shadowCsmParams.z, outer, edge) : 0.0;
        if (w > 0.0) {
            bool in2; float e2;
            float s2 = csmCascade(c + 1, fragPos, n, rot, in2, e2);
            if (in2) s = mix(s, s2, w);
        }
        vis = s;
        break;
    }
    vis = mix(vis, 1.0, smoothstep(u_shadowCsmFade.x, u_shadowCsmFade.y, viewZ));
    return mix(1.0, vis, u_shadowStrength);
}
#else
float cascadeVisibility(vec3 fragPos, vec3 N, vec3 L) { return 1.0; }
#endif

#if BDV_POINT_SHADOWS

// cube-map face rules: major axis (0 x, 1 y, 2 z) and the face's (s, t) in 0..1
int cubeFaceST(vec3 d, out vec2 st) {
    vec3 a = abs(d);
    if (a.x >= a.y && a.x >= a.z) { st = vec2(d.x > 0.0 ? -d.z : d.z, -d.y) / a.x * 0.5 + 0.5; return 0; }
    if (a.y >= a.z) { st = vec2(d.x, d.y > 0.0 ? d.z : -d.z) / a.y * 0.5 + 0.5; return 1; }
    st = vec2(d.z > 0.0 ? d.x : -d.x, -d.y) / a.z * 0.5 + 0.5; return 2;
}
// window depth of view depth z for a point light's face camera, and back
float pointDepth(float z, float nearP, float farP) { return farP * (z - nearP) / (z * (farP - nearP)); }
float pointLinear(float d, float nearP, float farP) { return nearP * farP / (farP - d * (farP - nearP)); }
// the receiver plane (normal n through toP, relative to the light) seen along direction d: its distance along d's face
// axis, limited near grazing incidence
float pointPlaneZ(vec3 d, vec3 toP, vec3 n, float zr) {
    vec3 a = abs(d);
    float m = max(max(a.x, a.y), a.z);
    float dn = dot(n, d);
    float t = dn < -1e-4 ? dot(n, toP) / dn : 1e9;            // distance along d (d is not normalised: t scales it)
    return min(t * m, zr * 1.5);
}
// one tap in direction d: bilinear compare against the receiver plane at that direction
float pointTap(vec3 d, float layer, vec3 toP, vec3 n, float zr, float bias, float nearP, float farP) {
    vec2 st;
    cubeFaceST(d, st);
    float z = pointDepth(max(pointPlaneZ(d, toP, n, zr) - bias, nearP), nearP, farP);
    vec2 f = fract(st * u_shadowPointRes - 0.5);
    vec4 g = textureGather(u_shadowPointMap, vec4(d, layer));
    vec4 c = step(vec4(z), g);
    return mix(mix(c.w, c.z, f.x), mix(c.x, c.y, f.x), f.y);
}
float pointShadowVisibility(int i, vec3 p) {
    if (u_shadowPointCount <= 0 || (u_matFlags & 1) != 0) return 1.0;
    int k = -1;
    for (int j = 0; j < 8; j++) { if (j >= u_shadowPointCount) break; if (int(u_shadowPointA[j].w + 0.5) == i) { k = j; break; } }
    if (k < 0) return 1.0;
    vec4 A = u_shadowPointA[k], B = u_shadowPointB[k], C = u_shadowPointC[k];
    vec3 n = normalize(v_normal);
    if (!gl_FrontFacing) n = -n;
    vec3 toP = p - A.xyz;
    if (dot(toP, toP) >= B.y * B.y) return 1.0;
    vec3 ad = abs(toP);
    float texel = 2.0 * max(max(ad.x, ad.y), ad.z) / u_shadowPointRes;     // world size of a face texel here
    toP += n * (u_shadowPointParams.y * texel);
    if (dot(n, toP) > 0.0) n = -n;                                         // the plane faces the light
    ad = abs(toP);
    float zr = max(max(ad.x, ad.y), ad.z);
    if (zr <= B.x) return 1.0;
    float bias = u_shadowPointParams.x * texel;
    float layer = C.y;
    vec3 dir = toP / length(toP);
    vec3 t = normalize(cross(dir, abs(dir.x) > abs(dir.z) ? vec3(0.0, 1.0, 0.0) : vec3(1.0, 0.0, 0.0)));
    vec3 b = cross(dir, t);
    float phi = bdvShadowNoise();
    vec2 v = vec2(cos(phi), sin(phi));
    float texDir = 2.0 / u_shadowPointRes;                                   // a face texel in direction space (unit distance)
    float radius = B.z;
    int taps = 8;
    if (u_shadowPointParams.z > 0.5) {
        float sr = u_shadowPointParams.w;
        float sum = 0.0, cnt = 0.0;
        vec2 w = v;
        for (int j = 0; j < 8; j++) {
            vec3 d = dir + (t * w.x + b * w.y) * (sqrt((float(j) + 0.5) / 8.0) * sr * texDir);
            float zref = pointDepth(max(pointPlaneZ(d, toP, n, zr) - bias - texel, B.x), B.x, B.y);
            vec4 g = textureGather(u_shadowPointMap, vec4(d, layer));
            vec4 bl = vec4(lessThan(g, vec4(zref)));
            sum += dot(vec4(pointLinear(g.x, B.x, B.y), pointLinear(g.y, B.x, B.y), pointLinear(g.z, B.x, B.y), pointLinear(g.w, B.x, B.y)), bl);
            cnt += dot(bl, vec4(1.0));
            w = BDV_GOLDEN * w;
        }
        if (cnt < 0.5) return 1.0;
        float zb = sum / cnt;
        float pen = C.x * max(zr - zb, 0.0) / max(zb, 1e-3);                 // penumbra width at the receiver (world)
        radius = clamp(0.5 * pen / texel, radius, sr);
        taps = 12;
        v = vec2(v.y, -v.x);
    }
    float s = 0.0;
    float inv = 1.0 / float(taps);
    for (int j = 0; j < 12; j++) {
        if (j >= taps) break;
        float r = sqrt((float(j) + 0.5) * inv) * radius * texDir;
        s += pointTap(dir + (t * v.x + b * v.y) * r, layer, toP, n, zr, bias, B.x, B.y);
        v = BDV_GOLDEN * v;
    }
    return mix(1.0, s * inv, B.w);
}
#else
float pointShadowVisibility(int i, vec3 p) { return 1.0; }
#endif
";
}
