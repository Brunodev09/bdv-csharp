// [rr-lit2d] Lit2D GLSL 410 sources (WGSL on WebGPU through the engine's translator): projection, lighting, ground,
// sprites. Projection: screen-world = (x, y − z − terrain(x, y)); depth = floor y (further south = closer). Lighting is
// evaluated on the FLOOR point under each pixel: a sprite is lit where it stands.
namespace BdvEngine.Lit2D;

internal static partial class Lit2DShaders
{
    public const string Version = "#version 410 core\n";

    public const string Common = @"
uniform vec2 uCam;
uniform float uZoom;
uniform vec2 uView;
uniform vec2 uDepthRange;
uniform sampler2D uHeight;
uniform vec2 uGrid;
uniform float uTile;
uniform float uWaterLevel;
uniform float uTime;

bool hasFlag(float flags, float bit) {
  return mod(floor(flags / bit), 2.0) > 0.5;
}

vec4 toClip(vec2 sw, float depthY) {
  vec2 ndc = (sw - uCam) * uZoom / (uView * 0.5);
  float d = 1.0 - clamp((depthY - uDepthRange.x) * uDepthRange.y, 0.0, 1.0);
  return vec4(ndc.x, -ndc.y, d * 2.0 - 1.0, 1.0);
}

float hAt(ivec2 c) {
  c = clamp(c, ivec2(0), ivec2(uGrid));
  return texelFetch(uHeight, c, 0).r;
}

vec4 crW(float t) {
  float t2 = t * t;
  float t3 = t2 * t;
  return vec4(-0.5 * t3 + t2 - 0.5 * t, 1.5 * t3 - 2.5 * t2 + 1.0, -1.5 * t3 + 2.0 * t2 + 0.5 * t, 0.5 * t3 - 0.5 * t2);
}

// Catmull-Rom bicubic height: smooth hills, smooth normals
float terrainH(vec2 p) {
  vec2 g = clamp(p / uTile, vec2(0.0), uGrid - 0.001);
  ivec2 i = ivec2(floor(g));
  vec2 f = g - vec2(i);
  vec4 wx = crW(f.x);
  vec4 wy = crW(f.y);
  float s = 0.0;
  for (int y = 0; y < 4; y++) {
    float row = hAt(i + ivec2(-1, y - 1)) * wx.x + hAt(i + ivec2(0, y - 1)) * wx.y
      + hAt(i + ivec2(1, y - 1)) * wx.z + hAt(i + ivec2(2, y - 1)) * wx.w;
    s += row * wy[y];
  }
  return s;
}
";

    public const string Lighting = @"
uniform sampler2D uLightTex;
uniform sampler2D uShadowTex;
uniform sampler2D uSunField;
uniform sampler2D uIndoorMap;
uniform vec3 uIndoor;
uniform sampler2D uNoise;
uniform vec4 uLightFrame;
uniform vec3 uAmbient;
uniform vec3 uSunColor;
uniform vec2 uToSun;
uniform float uSunShadow;
uniform vec4 uCloud;
uniform vec4 uFog;
uniform vec3 uFogColor;
uniform vec4 uWeather;

vec2 lfUV(vec2 p) {
  return (p - uLightFrame.xy) * uLightFrame.zw;
}

float cloudShade(vec2 p) {
  if (uCloud.x <= 0.0) {
    return 0.0;
  }
  float n = texture(uNoise, p * 0.00055 + uCloud.zw).r * 0.65 + texture(uNoise, p * 0.0014 + uCloud.zw * 1.7).r * 0.35;
  return smoothstep(1.0 - uCloud.x, 1.0 - uCloud.x + uCloud.y, n);
}

vec3 pointLight(vec2 p) {
  return texture(uLightTex, lfUV(p)).rgb;
}

// [rr-lit2d] point lights are a field at floor level: a standing sprite's pixel high above its foot (a crown, a
// roof seen as the billboard of its facade) is far from a lamp at 20-40 px, so the field fades with the pixel's rise
// (full up to 24 px, a person's head ~0.9, an eave ~0.5, a roof ridge 150 px up < 0.1)
float lampAtRise(float rise) {
  float over = max(rise - 24.0, 0.0) / 40.0;
  return 1.0 / (1.0 + over * over);
}

// ambient sky + sun (silhouette mask, static volumes' field, clouds) + point lights; rise = the pixel's height above
// the floor point it is lit at (0 on the floor)
vec3 lightAtK(vec2 p, float sunBias, float underwater, float sunScale, float rise) {
  vec2 q = p + uToSun * sunBias;
  vec2 mask = texture(uShadowTex, lfUV(q)).rg;
  // [rr-lit2d] the mask's G is how much of its caster still stands above the ray that shadows this floor point: a
  // raised pixel (a roof 150 px up, lit at its foot) is shadowed only by casters taller than it, not by the person
  // standing before the door. The mask is a floor picture read at the pixel's foot, so a neighbour's shadow edge
  // there would run straight up the whole receiver (hard vertical bands on crowns in a wood): a raised pixel reads it
  // across a band that widens with its rise (a soft edge), and the shadow fades from 40 % of the caster's headroom up
  // to all of it (feet and trunks shaded, a crown's top catching the high sun over a neighbour)
  float reach = 1.0;
  if (rise > 0.0) {
    vec2 side = vec2(1.0 + rise * 0.08, 0.0);
    mask = (mask + texture(uShadowTex, lfUV(q - side)).rg + texture(uShadowTex, lfUV(q + side)).rg) / 3.0;
    float head = mask.g * 256.0;
    reach = 1.0 - smoothstep(head * 0.4, head + 2.0, rise);
  }
  // the static volumes' field the same way: its G is how high their shadow stands over the point
  vec2 field = texture(uSunField, q / (uGrid * uTile)).rg;
  float fieldSh = rise <= 0.0 ? field.r : field.r * smoothstep(rise - 2.0, rise + 6.0, field.g * 255.0);
  float sh = max(mask.r * reach, fieldSh);
  sh *= uSunShadow * (1.0 - underwater);
  float cl = cloudShade(p);
  vec3 sun = uSunColor * sunScale * (1.0 - sh) * (1.0 - 0.6 * cl);
  // [rr-lit2d] candlelight in open interiors (tiles the game marks, nearest: it stops at the walls)
  // [hallowdeep] its G: rock or roof overhead, which keeps the sun and the sky out
  vec2 inside = texture(uIndoorMap, p / (uGrid * uTile)).rg;
  vec3 sky = (uAmbient * (1.0 - 0.12 * cl) + sun) * (1.0 - inside.g);
  return sky + uIndoor * inside.r + pointLight(p) * lampAtRise(rise);
}

vec3 lightAt(vec2 p, float sunBias, float underwater, float sunScale) {
  return lightAtK(p, sunBias, underwater, sunScale, 0.0);
}

float fogAt(vec2 p, float height) {
  if (uFog.x <= 0.0) {
    return 0.0;
  }
  float n = texture(uNoise, p * 0.0016 + uCloud.zw * 0.8).r * 0.6 + texture(uNoise, p * 0.005 - uCloud.zw).r * 0.4;
  float k = uFog.x * exp(-max(height - uFog.z, 0.0) / uFog.y) * mix(1.0, n * 1.8, uFog.w);
  // [hallowdeep] no mist under rock or roof
  k *= 1.0 - texture(uIndoorMap, p / (uGrid * uTile)).g;
  return clamp(k, 0.0, 0.9);
}

vec3 fogColor(vec2 p) {
  return uFogColor * (uAmbient * 1.15 + uSunColor * 0.45) + pointLight(p) * 0.35;
}
";

    public const string TerrainVs = Version + Common + @"
layout(location = 0) in vec2 aPos;
out vec2 vFloor;
out float vH;
out vec3 vN;
void main() {
  float h = terrainH(aPos);
  float e = 6.0;
  float hx = terrainH(aPos + vec2(e, 0.0)) - terrainH(aPos - vec2(e, 0.0));
  float hy = terrainH(aPos + vec2(0.0, e)) - terrainH(aPos - vec2(0.0, e));
  vN = normalize(vec3(-hx, -hy, 2.0 * e));
  vFloor = aPos;
  vH = h;
  gl_Position = toClip(vec2(aPos.x, aPos.y - max(h, uWaterLevel)), aPos.y);
}
";

    public const string TerrainFs = Version + Common + Lighting + @"
uniform sampler2DArray uMats;
uniform sampler2D uMatW0;
uniform sampler2D uMatW1;
uniform sampler2D uWear;
uniform vec3 uSunDir3;
// [rr-lit2d] painted mode: x = chunk px (0 = materials), y/z = chunks across / down, w = 1: Lit2D lays the snow
uniform vec4 uPaintGrid;
uniform sampler2DArray uPaint;
in vec2 vFloor;
in float vH;
in vec3 vN;
out vec4 frag;

// [rr-lit2d] the painter's albedo at floor point p: its chunk layer, sampled with the floor's own derivatives so the
// mip level does not jump at chunk edges
vec3 paintedAlbedo(vec2 p, vec2 dpx, vec2 dpy) {
  vec2 g = p / uPaintGrid.x;
  vec2 cell = clamp(floor(g), vec2(0.0), uPaintGrid.yz - 1.0);
  vec2 uv = g - cell;
  float layer = cell.y * uPaintGrid.y + cell.x;
  return textureGrad(uPaint, vec3(uv, layer), dpx / uPaintGrid.x, dpy / uPaintGrid.x).rgb;
}

// [rr-lit2d] where puddles gather on painted ground: worn paths, dirt and mud tiles, and (less) paving
void paintedMasks(vec2 p, out float paved, out float soil) {
  vec2 tuv = p / (uGrid * uTile);
  vec4 w0 = texture(uMatW0, tuv);
  vec4 w1 = texture(uMatW1, tuv);
  float wv = smoothstep(0.2, 0.75, texture(uWear, tuv).r + (texture(uNoise, p * 0.03).r - 0.5) * 0.35);
  paved = smoothstep(0.42, 0.5, w1.x);
  soil = clamp(max(wv, w0.z + w0.w) * (1.0 - paved), 0.0, 1.0);
}

// [rr-lit2d] lying snow at floor p for a cover 0..1 (Weather2D.SnowCover; bias < 0 = less: slopes, paths, woods).
// Drifts — a noise field of three scales, the big one drawn out along the wind — fill in as the cover grows (none
// below 0.1, all above 0.9); their edges fray over ~20 px in dabs, where the snow lies thin and the ground shows
// through (no finer noise: it would shimmer far out). x = amount over the ground, y = depth (thin 0 … full 1).
vec2 lyingSnow(vec2 p, float cover, float bias) {
  vec2 q = vec2((p.x * 0.9394 + p.y * 0.3429) * 0.7, p.y * 0.9394 - p.x * 0.3429);
  float field = texture(uNoise, q * 0.0011 + vec2(0.13, 0.29)).r * 0.6
              + texture(uNoise, q * 0.0045 + vec2(0.61, 0.17)).r * 0.3
              + texture(uNoise, p * 0.016 + vec2(0.37, 0.71)).r * 0.1;
  // the share of ground under snow (as the painters had it: a tenth at 0.25, half at 0.5, nine tenths at 0.75),
  // then the field's quantile at that share (the field is about normal around 0.5), pushed to all / none at the ends
  float share = smoothstep(0.1, 0.9, cover);
  float x = share - 0.5;
  float level = 0.497 + 0.22 * x + 0.45 * x * x * x + smoothstep(0.92, 1.0, share) * 0.3
              - (1.0 - smoothstep(0.0, 0.15, share)) * 0.3;
  float dab = texture(uNoise, p * 0.03 + vec2(0.4, 0.8)).r * 0.5 + texture(uNoise, p * 0.012 + vec2(0.9, 0.3)).r * 0.5;
  float e = level - field + (dab - 0.5) * 0.05 + bias;
  return vec2(smoothstep(-0.03, 0.07, e), smoothstep(0.02, 0.1, e));
}

vec3 matSample(int i, vec2 p) {
  return texture(uMats, vec3(p / 256.0, float(i))).rgb;
}

vec3 groundAlbedo(vec2 p, out float paved, out float soil) {
  vec2 mapSize = uGrid * uTile;
  vec2 warp = (vec2(texture(uNoise, p * 0.006).r, texture(uNoise, p * 0.006 + 0.43).r) - 0.5) * 30.0
            + (vec2(texture(uNoise, p * 0.02 + 0.2).r, texture(uNoise, p * 0.02 + 0.7).r) - 0.5) * 9.0;
  vec2 tuv = (p + warp) / mapSize;
  vec4 w0 = texture(uMatW0, tuv);
  vec4 w1 = texture(uMatW1, tuv);
  w0 *= w0;
  w1 *= w1;
  float sum = dot(w0, vec4(1.0)) + dot(w1, vec4(1.0)) + 1e-5;
  w0 /= sum;
  w1 /= sum;
  // paving frays into the ground stone by stone: a noisy threshold, not a soft cross-fade
  float pv = w1.x;
  w1.x = 0.0;
  float rest = dot(w0, vec4(1.0)) + dot(w1, vec4(1.0));
  // dark mud patches in dirt yards
  float mudN = texture(uNoise, p * 0.0035 + 0.37).r * 0.7 + texture(uNoise, p * 0.011).r * 0.3;
  float mudK = smoothstep(0.5, 0.62, mudN);
  w0.w += w0.z * mudK;
  w0.z *= 1.0 - mudK;
  vec3 c = vec3(0.0);
  for (int i = 0; i < 4; i++) {
    if (w0[i] > 0.01) {
      c += matSample(i, p) * w0[i];
    }
    if (w1[i] > 0.01) {
      c += matSample(i + 4, p) * w1[i];
    }
  }
  c /= max(rest, 1e-4);
  float fray = texture(uNoise, p * 0.045).r * 0.6 + texture(uNoise, p * 0.012 + 0.3).r * 0.4;
  paved = rest < 0.01 ? 1.0 : smoothstep(0.42, 0.5, pv + (fray - 0.5) * 0.55);
  c = mix(c, matSample(4, p), paved);
  float m = texture(uNoise, p * 0.0021).r;
  c *= 0.88 + 0.24 * m;
  c = mix(c, c * vec3(1.06, 1.0, 0.86), smoothstep(0.55, 0.8, texture(uNoise, p * 0.0013 + 0.5).r) * 0.5);
  float wv = texture(uWear, (p + warp * 0.3) / mapSize).r;
  wv = smoothstep(0.2, 0.75, wv + (texture(uNoise, p * 0.03).r - 0.5) * 0.35);
  vec3 worn = mix(matSample(2, p) * vec3(0.96, 0.92, 0.86), matSample(3, p), mudK * 0.85);
  c = mix(c, worn, wv * (1.0 - paved));
  soil = clamp(max(wv, (w0.z + w0.w) / max(rest, 1e-4)) * (1.0 - paved), 0.0, 1.0);
  return c;
}

void main() {
  vec2 p = vFloor;
  vec2 dpx = dFdx(p);
  vec2 dpy = dFdy(p);
  bool painted = uPaintGrid.x > 0.0;
  float h = vH;
  vec3 n = normalize(vN);
  float depthW = uWaterLevel - h;
  float underwater = smoothstep(0.0, 14.0, depthW);
  vec2 bedP = p;
  if (depthW > 0.0) {
    vec2 wob = vec2(texture(uNoise, p * 0.02 + vec2(uTime * 0.03, uTime * 0.017)).r,
                    texture(uNoise, p * 0.02 + vec2(-uTime * 0.021, uTime * 0.026) + 0.5).r) - 0.5;
    bedP += wob * min(depthW, 12.0) * (painted ? 0.25 : 0.6);
  }
  float paved;
  float soil;
  vec3 alb;
  if (painted) {
    alb = paintedAlbedo(bedP, dpx, dpy);
    paintedMasks(p, paved, soil);
  } else {
    alb = groundAlbedo(bedP, paved, soil);
  }
  float flatness = smoothstep(0.82, 0.97, n.z);
  float open = 1.0 - texture(uIndoorMap, p / (uGrid * uTile)).g; // [hallowdeep] rain and snow stay outside
  // painted ground brings its own wet darkening, and its own snow unless uPaintGrid.w says Lit2D lays it
  if (uWeather.x > 0.0 && depthW < 0.0 && (!painted || uPaintGrid.w > 0.5)) {
    vec2 tuv = p / (uGrid * uTile);
    // trodden paths and roads keep less, as slush; steep slopes and the forest floor under the trees keep less
    float trodden = max(paved, smoothstep(0.3, 0.8, texture(uWear, tuv).r));
    float bias = -0.07 * (1.0 - flatness) - 0.05 * trodden - 0.04 * texture(uMatW1, tuv).y;
    vec2 sn = lyingSnow(p, uWeather.x, bias);
    vec3 snow = mix(vec3(0.72, 0.77, 0.83), vec3(0.93, 0.94, 0.93), sn.y);
    snow *= 0.97 + 0.06 * texture(uNoise, p * 0.04).r;
    snow = mix(snow, vec3(0.36, 0.34, 0.31), trodden * 0.75);
    alb = mix(alb, snow, sn.x * open * smoothstep(0.0, 1.5, -depthW));
  }
  float puddle = 0.0;
  if (uWeather.y > 0.0 && depthW < 0.0) {
    alb *= painted ? 1.0 : 1.0 - 0.32 * uWeather.y * open;
    float pn = texture(uNoise, p * 0.0042 + 0.3).r * 0.8 + texture(uNoise, p * 0.017).r * 0.2;
    float where = max(soil, paved * 0.45);
    puddle = open * uWeather.y * smoothstep(0.6, 0.66, pn) * flatness * smoothstep(0.3, 0.7, where);
  }
  float lam = clamp(dot(n, uSunDir3) / max(uSunDir3.z, 0.25), 0.25, 1.7);
  float sunScale = mix(lam, 1.0, underwater);
  vec3 L = lightAt(p, 0.0, underwater, sunScale);
  vec3 col = alb * L;
  if (puddle > 0.0) {
    float rip = 0.0;
    if (uWeather.z > 0.0) {
      vec2 cell = floor(p / 9.0);
      float ph = fract(sin(dot(mod(cell, 256.0), vec2(12.9898, 78.233))) * 43758.5453);
      float age = fract(uTime * 1.3 + ph);
      vec2 ctr = (cell + 0.5 + (vec2(ph, fract(ph * 7.31)) - 0.5) * 0.6) * 9.0;
      float ring = abs(length(p - ctr) - age * 6.0);
      rip = (1.0 - smoothstep(0.0, 0.9, ring)) * (1.0 - age) * uWeather.z;
    }
    vec3 sky = (uAmbient * 0.7 + uSunColor * 0.08) * vec3(0.85, 0.92, 1.05) + pointLight(p) * 0.55;
    col = mix(col, sky * 0.32 + rip * (uAmbient * 0.5 + pointLight(p) * 0.4), puddle * 0.85);
  }
  if (depthW > 0.0) {
    // painted water already has its depth colour: only the moving light goes on top
    if (!painted) {
      vec3 absorb = exp(-depthW * vec3(0.07, 0.04, 0.03));
      col *= absorb;
      vec3 shallow = vec3(0.19, 0.28, 0.27);
      vec3 deep = vec3(0.045, 0.085, 0.11);
      vec3 wcol = mix(shallow, deep, 1.0 - exp(-depthW * 0.07)) * L;
      float op = 1.0 - exp(-depthW * 0.11);
      col = mix(col, wcol, op * 0.88);
    }
    vec2 fl = vec2(uTime * 0.025, uTime * 0.012);
    float r1 = texture(uNoise, p * 0.035 + fl).r;
    float r2 = texture(uNoise, p * 0.06 - fl * 1.3).r;
    // [rr-lit2d] painted water is light and calm (its painter shaded it and drew its shore): sparkles on ~0.4 % of it
    // and foam only at the very edge, or the whole surface reads as glitter and froth (the board's dark water keeps
    // its dense glints: r1·r2 > 0.37 is ~9 % of the noise)
    bool calm = painted || uPaintGrid.w > 1.5;
    float glint = calm ? smoothstep(0.52, 0.6, r1 * r2) * 0.6 : pow(clamp(r1 * r2 * 2.2, 0.0, 1.0), 6.0);
    col += glint * (uSunColor * 0.8 + pointLight(p) * 0.9 + uAmbient * 0.3) * smoothstep(0.0, 3.0, depthW);
    float foamWave = 0.55 + 0.45 * sin(uTime * 1.3 + texture(uNoise, p * 0.05).r * 12.0);
    float foam = (1.0 - smoothstep(0.2, calm ? 1.0 : 2.6, depthW)) * foamWave;
    col = mix(col, vec3(0.82, 0.84, 0.8) * L, foam * (calm ? 0.14 : 0.45));
  }
  float f = fogAt(p, max(h, uWaterLevel));
  col = mix(col, fogColor(p), f);
  frag = vec4(col, 1.0);
}
";

    // sprite instances: 8 texels each in a buffer texture
    //   t0 (x, y, z, page) t1 (u0, v0, u1, v1) t2 (w [neg = flip], h, ax, ay — scaled) t3 (sway, caster, flags, rot)
    //   t4 (tint rgb, alpha) t5 (flash, emissive, moonlit, flash colour) t6 (corners a, b) t7 (corners c, d)
    // [rr-lit2d] t6/t7 hold a quad's four free corners (flag 16)
    public const string InstFetch = @"
uniform samplerBuffer uInst;
layout(location = 0) in float aIdx;
vec4 fetchI(int i, int k) {
  return texelFetch(uInst, i * 8 + k);
}
vec2 cornerOf(int vid) {
  return vec2((vid == 1 || vid == 2 || vid == 4) ? 1.0 : 0.0, (vid == 2 || vid == 4 || vid == 5) ? 1.0 : 0.0);
}
// a vertex's offset from the pivot (world px, y down): the scaled box, or a quad's corner (a top-left, b bottom-left,
// c bottom-right, d top-right)
vec2 localOf(int id, vec2 c, vec4 t2, float flags) {
  if (hasFlag(flags, 16.0)) {
    vec4 ab = fetchI(id, 6);
    vec4 cd = fetchI(id, 7);
    return c.x < 0.5 ? (c.y < 0.5 ? ab.xy : ab.zw) : (c.y < 0.5 ? cd.zw : cd.xy);
  }
  return c * vec2(abs(t2.x), t2.y) - t2.zw;
}
uniform vec4 uWind;
float swayAt(vec2 base, float amount) {
  float s = sin(uTime * 1.6 + base.x * 0.013 + base.y * 0.009) * 0.6 + sin(uTime * 2.7 + base.x * 0.031) * 0.25;
  return amount * uWind.x * (s + uWind.y * (0.7 + 0.3 * sin(uTime * 0.7 + base.x * 0.002)));
}
";

    public const string SpriteVs = Version + Common + InstFetch + @"
out vec2 vUV;
flat out float vPage;
out vec2 vFloor;
out float vHeight;
out float vRise;
flat out vec4 vTint;
flat out vec4 vFx;
flat out float vMoon;
flat out float vBack;
void main() {
  int id = int(aIdx);
  vec4 t0 = fetchI(id, 0);
  vec4 t1 = fetchI(id, 1);
  vec4 t2 = fetchI(id, 2);
  vec4 t3 = fetchI(id, 3);
  vec4 t4 = fetchI(id, 4);
  vec4 t5 = fetchI(id, 5);
  vec2 c = cornerOf(gl_VertexID);
  bool flipX = t2.x < 0.0;
  float flags = t3.z;
  vec2 local = localOf(id, c, t2, flags);
  bool isFlat = hasFlag(flags, 2.0);
  float cr = cos(t3.w);
  float sr = sin(t3.w);
  vec2 rl = vec2(cr * local.x - sr * local.y, sr * local.x + cr * local.y);
  vUV = mix(t1.xy, t1.zw, vec2(flipX ? 1.0 - c.x : c.x, c.y));
  vec2 base = t0.xy;
  vec2 sw;
  float depthY;
  if (isFlat) {
    vec2 fp = base + rl;
    float h = terrainH(fp);
    if (hasFlag(flags, 8.0)) {
      h = max(h, uWaterLevel);
    }
    sw = vec2(fp.x, fp.y - h - t0.z);
    vFloor = fp;
    vHeight = h + t0.z;
    vRise = t0.z;
    depthY = fp.y + 2.0;
  } else {
    float hz = hasFlag(flags, 1.0) ? terrainH(base) : 0.0;
    // [rr-lit2d] a lifted sprite marked Water stands on the visible surface (a boat, reeds, a wader), not the bed
    if (hasFlag(flags, 1.0) && hasFlag(flags, 8.0)) {
      hz = max(hz, uWaterLevel);
    }
    float k = 1.0 - c.y;
    float sx = swayAt(base, t3.x) * k * k * t2.y * 0.07;
    sw = vec2(base.x + rl.x + sx, base.y + rl.y - t0.z - hz);
    // the turned shape: its floor point slides with it, its height is what stands above the pivot
    vFloor = vec2(base.x + rl.x, base.y + 1.5);
    vHeight = hz + max(t0.z - rl.y, 0.0);
    vRise = max(t0.z - rl.y, 0.0);
    // what hangs below the foot (a body lying toward us, a big beast's near legs) is that much nearer: level ground
    // must not cut it off
    depthY = base.y + 4.0 + max(rl.y, 0.0);
  }
  vPage = t0.w;
  vTint = t4;
  vFx = vec4(t5.x, t5.y, t5.w, flags);
  // [rr-lit2d] moonlight floor: standing sprites only (the ground, rugs and floors stay as dark as the night); a
  // sorted flat sprite carries its sort line in that slot instead
  vMoon = isFlat ? 0.0 : t5.z;
  vBack = isFlat && hasFlag(flags, 32.0) ? t5.z : -1.0e9;
  gl_Position = toClip(sw, depthY);
}
";

    public const string SpriteFs = Version + Common + Lighting + @"
uniform sampler2DArray uAtlas;
uniform sampler2DArray uAux;
uniform vec3 uMoon;
in vec2 vUV;
flat in float vPage;
in vec2 vFloor;
in float vHeight;
in float vRise;
flat in vec4 vTint;
flat in vec4 vFx;
flat in float vMoon;
flat in float vBack;
out vec4 frag;
void main() {
  vec4 c = texture(uAtlas, vec3(vUV, vPage));
  float a = c.a * vTint.a;
  if (a < 0.004) {
    discard;
  }
  vec3 alb = c.rgb / max(c.a, 1e-4) * vTint.rgb;
  vec4 aux = texture(uAux, vec3(vUV, vPage));
  float flags = vFx.w;
  alb = mix(alb, vec3(0.9, 0.92, 0.97), clamp(aux.r * uWeather.x * 1.3, 0.0, 0.92));
  alb *= 1.0 - uWeather.y * 0.2 * (1.0 - aux.r * 0.5) * (1.0 - texture(uIndoorMap, vFloor / (uGrid * uTile)).g);
  // standing sprites sample the sun 7 px toward it (past their own foot shadow); flat ones exactly where they lie
  float sunBias = hasFlag(flags, 2.0) ? 0.0 : 7.0;
  // [rr-lit2d] what a sorted flat sprite shows north of its sort line stands up from it (a headboard, an upper bunk,
  // a sleeper's head on its pillow): lit at the line, raised by how far north it reaches, not out behind the wall
  vec2 lp = vFloor;
  float rise = vRise;
  if (lp.y < vBack) {
    rise += vBack - lp.y;
    lp.y = vBack;
  }
  vec3 L = hasFlag(flags, 4.0) ? vec3(1.0) : lightAtK(lp, sunBias, 0.0, 1.0, rise);
  // [rr-lit2d] a moonlit standing sprite never drops below the moon's light at night (a floor, not an addition: lamp
  // light and daylight are unchanged), so figures away from every lamp keep their silhouette and clothing colour
  L = max(L, uMoon * vMoon);
  vec3 col = alb * L;
  col += alb * vFx.y;
  // [rr-lit2d] window glow is candlelight behind glass: a ~1900 K emission in linear light (1, 0.32, 0.05). The grade
  // (filmic, gamma, night tint, 0.76 saturation) turns it into deep amber, about (190, 150, 95) on screen at night;
  // the paler (1, 0.6, 0.28) × 1.6 it replaces came out cream (~(208, 204, 191))
  col += aux.g * uWeather.w * vec3(1.0, 0.32, 0.05) * 1.05 + aux.b * vec3(1.0, 0.55, 0.22) * 1.4;
  vec3 flashCol = mix(vec3(1.0, 0.12, 0.08), vec3(1.0), vFx.z);
  col = mix(col, flashCol, vFx.x);
  float f = fogAt(vFloor, vHeight);
  col = mix(col, fogColor(vFloor), f);
  frag = vec4(col * a, a);
}
";
}
