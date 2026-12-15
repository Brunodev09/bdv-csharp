// [wyrdmark-terrain] GLSL of the engine terrain (docs/native/terrain.md): the hook that displaces the shared grid from the
// height tiles (CDLOD morph) and the fragment prelude that hands every ground shader the terrain's per-pixel data, plus a
// helper library for ground shading (layer sampling, de-tiling, height blending, triplanar, wetness, snow).
namespace BdvEngine;

/// <summary>
/// The terrain's GLSL. <see cref="Uniforms"/>, <see cref="Vertex"/> and <see cref="Prelude"/> are the engine part of every
/// terrain program (composed in front of the game's ground hook); <see cref="Library"/> is optional helper code a ground
/// hook may include in its <c>FragmentHelpers</c> (the standard ground includes it).
/// <para>What a ground hook's <c>Fragment</c> reads (globals set before it runs):</para>
/// <list type="table">
/// <item><term><c>trN</c></term><description>vec3 world normal of the terrain surface at this pixel (from the normal tiles,
/// seamless across LODs) — <c>N</c> is set to it before the ground hook runs</description></item>
/// <item><term><c>trM0 … trM3</c></term><description>vec4 mask layers of the provider (<see cref="ITerrainProvider.MaskLayers"/>), bilinear</description></item>
/// <item><term><c>trPaint</c></term><description>vec4 1 m paint (the edits' RGBA channels), bilinear; 0 where never painted</description></item>
/// <item><term><c>trSlope</c></term><description>1 − trN.y (0 flat … 1 vertical)</description></item>
/// <item><term><c>trDist</c></term><description>distance to the eye (m)</description></item>
/// <item><term><c>trLevel</c>, <c>trMorph</c></term><description>LOD level of this tile and its morph factor (debug, fades)</description></item>
/// </list>
/// Plus everything a surface hook sees (<c>v_worldPos</c>, <c>V</c>, <c>u_time</c>, <c>u_cameraPos</c>…).
/// </summary>
public static class TerrainGlsl
{
    /// <summary>Terrain uniforms (both stages).</summary>
    public const string Uniforms = @"
uniform sampler2DArray uTrHeight;
uniform sampler2DArray uTrNormal;
uniform sampler2DArray uTrMask;
uniform sampler2DArray uTrPaint;
uniform sampler2D uTrPages;
uniform vec4 uTrLevel[16];
uniform vec4 uTrEye;
uniform vec4 uTrInfo;
uniform vec4 uTrPageInfo;
uniform float uTrDebug;
";
    // uTrLevel[l] = (morph start, 1 / (morph end − start), vertex spacing, skirt depth) per LOD level
    // uTrEye      = (selection eye xyz, 0)
    // uTrInfo     = (grid quads per node N, tile texels T = N + 3, mask layers K, 1 / (T · max(K, 1)))
    // uTrPageInfo = (world x, z of paint page (0, 0), page table width, height)

    public const string Attributes = "vec4 aTrNode; vec4 aTrTile;";
    // aTrNode = (node origin x, z, vertex spacing, level), aTrTile = (tile slot, parent tile slot, quadrant offset x, z in grid units)
    public const string Varyings = "flat vec4 v_trNode; flat vec2 v_trSlot;";

    public const string VertexHelpers = @"
float trH(ivec2 t, int slot) { return texelFetch(uTrHeight, ivec3(t, slot), 0).r; }
";

    /// <summary>The CDLOD vertex: grid position in the node, morph toward the parent's grid by distance, height from the tile
    /// on the cell's (0,0)–(1,1) diagonal (the CPU's <see cref="TerrainData.HeightAt"/> triangulation), skirts pulled down.</summary>
    public static string VertexFor(CellSplit split) => Vertex.Replace("@@CELL_HEIGHT@@", split == CellSplit.AntiDiagonal
        // [wyrdmark-terrain] (x + 1, z)–(x, z + 1): TS terrain.ts heightAt, the same expression as TerrainCell.Height
        ? "float h = f.x + f.y <= 1.0 ? ha + (hb - ha) * f.x + (hc - ha) * f.y : hd + (hc - hd) * (1.0 - f.x) + (hb - hd) * (1.0 - f.y);"
        : "float h = f.x >= f.y ? ha + (hb - ha) * f.x + (hd - hb) * f.y : ha + (hd - hc) * f.x + (hc - ha) * f.y;");

    /// <summary>The vertex with the cell interpolation left open (<see cref="VertexFor"/> fills it for a split).</summary>
    public const string Vertex = @"
    vec2 g = a_pos.xz + aTrTile.zw;
    int lev = int(aTrNode.w + 0.5);
    vec4 LV = uTrLevel[lev];
    float s = aTrNode.z;
    int slot = int(aTrTile.x + 0.5);
    vec2 xz0 = aTrNode.xy + g * s;
    float h0 = trH(ivec2(g) + 1, slot);
    float k = clamp((distance(vec3(xz0.x, h0, xz0.y), uTrEye.xyz) - LV.x) * LV.y, 0.0, 1.0);
    vec2 gm = g - fract(g * 0.5) * 2.0 * k;
    vec2 t = gm + 1.0;
    ivec2 i0 = ivec2(floor(t)); vec2 f = t - vec2(i0);
    float ha = trH(i0, slot), hb = trH(i0 + ivec2(1, 0), slot), hc = trH(i0 + ivec2(0, 1), slot), hd = trH(i0 + ivec2(1, 1), slot);
    @@CELL_HEIGHT@@
    if (a_pos.y > 0.5) h -= LV.w;
    if (uTrDebug > 100.5 && uTrDebug < 101.5) { h = 10.0; gm = g; }
    if (uTrDebug > 101.5 && uTrDebug < 102.5) { h = h0; gm = g; }
    vec2 nn = textureLod(uTrNormal, vec3((t + 0.5) / uTrInfo.y, float(slot)), 0.0).xy;
    normal = vec3(nn.x, sqrt(max(1.0 - dot(nn, nn), 0.0)), nn.y);
    pos = vec3(aTrNode.x + gm.x * s, h, aTrNode.y + gm.y * s);
    uv = (aTrNode.xy + gm * s) * 0.5;
    v_trNode = aTrNode; v_trSlot = aTrTile.xy;
";

    /// <summary>Globals + the per-pixel fetch (FragmentHelpers of the engine part).</summary>
    public const string FragmentHelpers = @"
vec3 trN = vec3(0.0, 1.0, 0.0);
vec4 trM0 = vec4(0.0), trM1 = vec4(0.0), trM2 = vec4(0.0), trM3 = vec4(0.0), trPaint = vec4(0.0);
float trDist = 0.0, trMorph = 0.0, trSlope = 0.0;
int trLevel = 0;
vec3 trNormalAt(vec2 t, float slot) { vec2 n = textureLod(uTrNormal, vec3(t / uTrInfo.y, slot), 0.0).xy; return vec3(n.x, sqrt(max(1.0 - dot(n, n), 0.0)), n.y); }
vec4 trMaskAt(vec2 t, float slot, float k) { return textureLod(uTrMask, vec3((t.x + k * uTrInfo.y) * uTrInfo.w, t.y / uTrInfo.y, slot), 0.0); }
void trPrelude() {
  vec2 xz = v_worldPos.xz; float s = v_trNode.z; trLevel = int(v_trNode.w + 0.5);
  vec4 LV = uTrLevel[trLevel];
  trDist = distance(v_worldPos, uTrEye.xyz);
  trMorph = clamp((trDist - LV.x) * LV.y, 0.0, 1.0);
  vec2 t = (xz - v_trNode.xy) / s + 1.5;
  float sl = v_trSlot.x; int K = int(uTrInfo.z + 0.5);
  vec3 n = trNormalAt(t, sl);
  if (K > 0) trM0 = trMaskAt(t, sl, 0.0);
  if (K > 1) trM1 = trMaskAt(t, sl, 1.0);
  if (K > 2) trM2 = trMaskAt(t, sl, 2.0);
  if (K > 3) trM3 = trMaskAt(t, sl, 3.0);
  if (trMorph > 0.0) {
    // the parent tile at the same point: at morph 1 this pixel shows exactly what the coarser neighbour shows (no seam)
    float ps = 2.0 * s, pn = ps * uTrInfo.x;
    vec2 po = floor(v_trNode.xy / pn + 0.25) * pn;
    vec2 tp = (xz - po) / ps + 1.5; float psl = v_trSlot.y;
    n = mix(n, trNormalAt(tp, psl), trMorph);
    if (K > 0) trM0 = mix(trM0, trMaskAt(tp, psl, 0.0), trMorph);
    if (K > 1) trM1 = mix(trM1, trMaskAt(tp, psl, 1.0), trMorph);
    if (K > 2) trM2 = mix(trM2, trMaskAt(tp, psl, 2.0), trMorph);
    if (K > 3) trM3 = mix(trM3, trMaskAt(tp, psl, 3.0), trMorph);
  }
  trN = normalize(n); trSlope = 1.0 - trN.y;
  // 1 m paint: a page table (one entry per edited 32 m chunk) into an array of 33 × 33 pages
  vec2 pc = floor((xz - uTrPageInfo.xy) / 32.0);
  if (pc.x >= 0.0 && pc.y >= 0.0 && pc.x < uTrPageInfo.z && pc.y < uTrPageInfo.w) {
    float pg = texelFetch(uTrPages, ivec2(pc), 0).r;
    if (pg > 0.5) { vec2 lp = xz - (uTrPageInfo.xy + pc * 32.0); trPaint = textureLod(uTrPaint, vec3((lp + 0.5) / 33.0, pg - 1.0), 0.0); }
  }
}
";

    public const string Prelude = @"
    trPrelude();
    N = trN;
";

    /// <summary>Debug views (uTrDebug): 1 LOD level, 2 morph, 3 normal, 4 masks (trM0.rgb), 5 paint, 6 tile slot.</summary>
    public const string Debug = @"
    if (uTrDebug > 0.5) {
      int dm = int(uTrDebug + 0.5);
      vec3 c = vec3(0.5);
      if (dm == 1) { float l = float(trLevel); c = vec3(fract(l * 0.37 + 0.1), fract(l * 0.71 + 0.5), fract(l * 0.53 + 0.8)) * (0.75 + 0.25 * (1.0 - trMorph)); }
      else if (dm == 2) c = vec3(trMorph, 0.2, 1.0 - trMorph);
      else if (dm == 3) c = trN * 0.5 + 0.5;
      else if (dm == 4) c = trM0.rgb;
      else if (dm == 5) c = trPaint.rgb + vec3(0.1);
      else if (dm == 6) c = vec3(fract(v_trSlot.x * 0.618), fract(v_trSlot.x * 0.317), fract(v_trSlot.x * 0.123));
      albedo = c; rough = 1.0; metal = 0.0; N = trN; emissive = vec3(0.0); ao = 1.0;
    }
";

    /// <summary>
    /// Ground-shading helpers a ground hook may include in its FragmentHelpers (they need the texture arrays declared by the
    /// hook: pass their names to the functions as the sampler argument). All world-space, in metres.
    /// <list type="bullet">
    /// <item><c>grHash</c>, <c>grNoise</c> (value noise 0..1, wraps every 1024 cells: precise at 10 km), <c>grFbm</c> — WYRDMARK's
    /// <c>h12 / vn / fbm2</c>; <c>grBlend</c> = its <c>hm</c>, <c>grRotated</c> = <c>tR</c>, <c>grTri</c> = <c>tTri</c>,
    /// <c>grTri2</c> = <c>tTri2</c>, <c>grStrataAt</c> = <c>strata</c>: its ground shader ports onto this library as is</item>
    /// <item><c>grSm(v, edge, width)</c> = smoothstep(edge − width, edge + width, v)</item>
    /// <item><c>grBlend(a, b, t, depth)</c>: height-based blend of b over a by t (alpha = painted height)</item>
    /// <item><c>grPlanar(arr, layer, uv, gx, gy)</c>, <c>grDetiled(arr, layer, uv, gx, gy, mask)</c> (two decorrelated samples
    /// height-blended by a noise mask), <c>grTri(arr, layer, p, n, scale, dpx, dpy)</c> (triplanar, image top = up)</item>
    /// <item><c>grWhiteout(tn, n)</c>: tangent normal (xy, z) onto a world normal with world XZ tangents</item>
    /// <item><c>grReflect(N, V, strength)</c>: Schlick sky-reflection factor (puddles, ice)</item>
    /// </list>
    /// </summary>
    public const string Library = @"
float grHash(vec2 p) { vec3 p3 = fract(vec3(p.xyx) * 0.1031); p3 += dot(p3, p3.yzx + 33.33); return fract((p3.x + p3.y) * p3.z); }
float grNoise(vec2 p) {
  vec2 i = floor(p), f = fract(p); vec2 u = f * f * (3.0 - 2.0 * f);
  i = mod(i, 1024.0);   // (WYRDMARK's vn(), bit for bit: precise at 10 km)
  return mix(mix(grHash(i), grHash(i + vec2(1.0, 0.0)), u.x), mix(grHash(i + vec2(0.0, 1.0)), grHash(i + vec2(1.0, 1.0)), u.x), u.y);
}
float grFbm(vec2 p) { return grNoise(p) * 0.62 + grNoise(p * 2.07 + 17.1) * 0.38; }
float grSm(float v, float edge, float width) { return smoothstep(edge - width, edge + width, v); }
float grLuma(vec3 c) { return dot(c, vec3(0.299, 0.587, 0.114)); }
vec4 grBlend(vec4 a, vec4 b, float t, float d) {
  float ha = a.a + 1.0 - t, hb = b.a + t;
  float m = max(ha, hb) - d;
  float wa = max(ha - m, 0.0), wb = max(hb - m, 0.0);
  return (a * wa + b * wb) / (wa + wb + 1e-5);
}
vec4 grPlanar(sampler2DArray arr, float layer, vec2 uv, vec2 gx, vec2 gy) { return textureGrad(arr, vec3(uv, layer), gx, gy); }
vec4 grRotated(sampler2DArray arr, float layer, vec2 uv, vec2 gx, vec2 gy) {
  const mat2 R = mat2(0.7986, 0.6018, -0.6018, 0.7986);
  vec2 u = R * uv * 0.87 + vec2(0.31, 0.57);
  return textureGrad(arr, vec3(u, layer), R * gx * 0.87, R * gy * 0.87);
}
vec4 grDetiled(sampler2DArray arr, float layer, vec2 uv, vec2 gx, vec2 gy, float mask) {
  return grBlend(grPlanar(arr, layer, uv, gx, gy), grRotated(arr, layer, uv, gx, gy), mask, 0.35);
}
vec4 grTri(sampler2DArray arr, float layer, vec3 p, vec3 n, float s, vec3 dpx, vec3 dpy) {
  vec3 bw = pow(abs(n), vec3(4.0)); bw /= (bw.x + bw.y + bw.z);
  vec4 c = vec4(0.0); float t = 0.0;
  if (bw.x > 0.02) { c += bw.x * textureGrad(arr, vec3(vec2(p.z, -p.y) * s, layer), vec2(dpx.z, -dpx.y) * s, vec2(dpy.z, -dpy.y) * s); t += bw.x; }
  if (bw.z > 0.02) { c += bw.z * textureGrad(arr, vec3(vec2(p.x, -p.y) * s, layer), vec2(dpx.x, -dpx.y) * s, vec2(dpy.x, -dpy.y) * s); t += bw.z; }
  if (bw.y > 0.02) { c += bw.y * textureGrad(arr, vec3(vec2(p.x, -p.z) * s + 0.37, layer), vec2(dpx.x, -dpx.z) * s, vec2(dpy.x, -dpy.z) * s); t += bw.y; }
  return c / max(t, 1e-4);
}
// side projections only, de-tiling copy for cliffs (WYRDMARK tTri2)
vec4 grTri2(sampler2DArray arr, float layer, vec3 p, vec3 n, float s, vec3 dpx, vec3 dpy) {
  vec2 bw = pow(abs(n.xz), vec2(4.0)); float t = bw.x + bw.y;
  if (t < 1e-4) return vec4(0.5);
  vec4 c = vec4(0.0);
  if (bw.x > 0.02 * t) c += bw.x * textureGrad(arr, vec3(vec2(p.z, -p.y) * s + 0.21, layer), vec2(dpx.z, -dpx.y) * s, vec2(dpy.z, -dpy.y) * s);
  if (bw.y > 0.02 * t) c += bw.y * textureGrad(arr, vec3(vec2(p.x, -p.y) * s + 0.63, layer), vec2(dpx.x, -dpx.y) * s, vec2(dpy.x, -dpy.y) * s);
  return c / t;
}
// painterly horizontal strata for cliffs (soft bands)
float grStrataAt(vec3 p) { return smoothstep(0.2, 0.8, grNoise(vec2(p.y * 0.38, (p.x + p.z) * 0.011))); }
vec3 grWhiteout(vec3 tn, vec3 n) { vec3 r = vec3(tn.x + n.x, tn.z * n.y, tn.y + n.z); return dot(r, r) > 1e-10 ? normalize(r) : n; }
float grReflect(vec3 n, vec3 v, float strength) { return strength * (0.04 + 0.96 * pow(1.0 - clamp(dot(v, n), 0.0, 1.0), 5.0)); }
";
}
