// [rr-lit2d] Lit2D GLSL 410 sources of the light / shadow / particle / post passes.
namespace BdvEngine.Lit2D;

internal static partial class Lit2DShaders
{
    public const string FrameVs = Version + @"
out vec2 vUV;
void main() {
  vec2 p = vec2(gl_VertexID == 1 ? 3.0 : -1.0, gl_VertexID == 2 ? 3.0 : -1.0);
  vUV = p * 0.5 + 0.5;
  gl_Position = vec4(p, 0.0, 1.0);
}
";

    // static occluder map → light frame (R = height px)
    public const string OccStaticFs = Version + @"
uniform sampler2D uOccMap;
uniform vec4 uFrame;
uniform vec2 uMapSize;
in vec2 vUV;
out vec4 frag;
void main() {
  vec2 p = uFrame.xy + vUV * uFrame.zw;
  vec2 o = texture(uOccMap, p / uMapSize).rg;
  float h = o.r > 0.5 ? o.g / o.r * 510.0 : 0.0;
  frag = vec4(h, 0.0, 0.0, 1.0);
}
";

    // disc occluders (people, trunks, barrels): per instance (x, y, radius, height), MAX-blended
    public const string OccDiscVs = Version + @"
layout(location = 0) in vec4 aDisc;
uniform vec4 uFrame;
out vec2 vLocal;
flat out float vHgt;
void main() {
  int vid = gl_VertexID;
  vec2 c = vec2((vid == 1 || vid == 2 || vid == 4) ? 1.0 : -1.0, (vid == 2 || vid == 4 || vid == 5) ? 1.0 : -1.0);
  vec2 fp = aDisc.xy + c * (aDisc.z + 2.0);
  vLocal = c * (aDisc.z + 2.0) / aDisc.z;
  vHgt = aDisc.w;
  gl_Position = vec4((fp - uFrame.xy) / uFrame.zw * 2.0 - 1.0, 0.0, 1.0);
}
";

    public const string OccDiscFs = Version + @"
in vec2 vLocal;
flat in float vHgt;
out vec4 frag;
void main() {
  if (dot(vLocal, vLocal) > 1.0) {
    discard;
  }
  frag = vec4(vHgt, 0.0, 0.0, 1.0);
}
";

    // ── polar shadow maps: one row per light, one texel per angle. Each texel walks its ray out of the light once and
    //    keeps where shadow lies along it as two intervals [start, end): an occluder of height h at distance s shadows
    //    the floor from s to s·z/(z − h) (the tip, where the light rises over it) or to infinity when h ≥ z. Receivers
    //    then test O(1) intervals instead of marching toward every light.
    public const string PolarFs = Version + @"
uniform sampler2D uOcc;
uniform samplerBuffer uLights;
uniform vec4 uFrame;
uniform float uTexel;
uniform float uRows;
in vec2 vUV;
out vec4 frag;
const float FAR = 60000.0;
void main() {
  // row = light, column = angle (from the interpolated uv: no gl_FragCoord origin convention to depend on)
  int li = int(vUV.y * uRows);
  float ang = vUV.x * 6.28318531;
  vec4 L = texelFetch(uLights, li * 2);
  vec2 dir = vec2(cos(ang), sin(ang));
  float stepLen = max(uTexel * 0.75, L.w / 500.0);
  vec4 iv = vec4(FAR);
  int n = 0;
  for (int i = 0; i < 512; i++) {
    float s = (float(i) + 0.5) * stepLen;
    if (s > L.w) {
      break;
    }
    vec2 uv = (L.xy + dir * s - uFrame.xy) / uFrame.zw;
    if (uv.x < 0.0 || uv.y < 0.0 || uv.x > 1.0 || uv.y > 1.0) {
      break;
    }
    float h = textureLod(uOcc, uv, 0.0).r;
    if (h <= 0.5) {
      continue;
    }
    float e = h >= L.z - 0.5 ? FAR : s * L.z / (L.z - h);
    if (n == 0) {
      iv.x = s;
      iv.y = e;
      n = 1;
    } else if (n == 1 && s <= iv.y) {
      iv.y = max(iv.y, e);
    } else if (n == 1) {
      iv.z = s;
      iv.w = e;
      n = 2;
    } else {
      iv.w = max(iv.w, e);
    }
    if ((n == 1 && iv.y >= L.w) || (n == 2 && iv.w >= L.w)) {
      break;
    }
  }
  frag = iv;
}
";

    // one quad per light, additive into the floor-space light map; soft shadows = angular PCF whose width follows the
    // blocker distance (penumbra widens behind the occluder), soft tips where the light rises over short occluders
    public const string LightVs = Version + @"
uniform samplerBuffer uLights;
uniform vec4 uFrame;
out vec2 vFloor;
flat out float vLight;
void main() {
  int vid = gl_VertexID;
  vec2 c = vec2((vid == 1 || vid == 2 || vid == 4) ? 1.0 : -1.0, (vid == 2 || vid == 4 || vid == 5) ? 1.0 : -1.0);
  vec4 L = texelFetch(uLights, gl_InstanceID * 2);
  vec2 fp = L.xy + c * L.w;
  vFloor = fp;
  vLight = float(gl_InstanceID);
  gl_Position = vec4((fp - uFrame.xy) / uFrame.zw * 2.0 - 1.0, 0.0, 1.0);
}
";

    public const string LightFs = Version + @"
uniform samplerBuffer uLights;
uniform sampler2D uPolar;
uniform sampler2D uOcc;
uniform vec4 uFrame;
uniform float uAngles;
uniform float uTexel;
uniform float uShadowOn;
in vec2 vFloor;
flat in float vLight;
out vec4 frag;
const float FAR = 60000.0;

float member(vec2 span, float d, float bias) {
  if (span.x >= FAR) {
    return 0.0;
  }
  float tip = max(2.0, (span.y - span.x) * 0.15);
  float inS = smoothstep(span.x + bias - 1.0, span.x + bias + 1.0, d);
  float outS = span.y >= FAR ? 1.0 : 1.0 - smoothstep(span.y - tip, span.y + tip * 0.2, d);
  return inS * outS;
}

void main() {
  int li = int(vLight + 0.5);
  vec4 L = texelFetch(uLights, li * 2);
  vec4 C = texelFetch(uLights, li * 2 + 1);
  vec2 dv = vFloor - L.xy;
  float D = length(dv);
  float x = D / L.w;
  if (x >= 1.0) {
    discard;
  }
  float fall = 1.0 - x * x;
  fall = fall * fall * (0.3 + 0.7 / (1.0 + 9.0 * x * x));
  if (uShadowOn < 0.5) {
    frag = vec4(C.rgb * fall, 1.0);
    return;
  }
  float ang = atan(dv.y, dv.x);
  if (ang < 0.0) {
    ang += 6.28318531;
  }
  float u = ang / 6.28318531 * uAngles;
  int na = int(uAngles);
  // a receiver standing inside an occluder (a person's own body, a wall top) is not shadowed by that occluder: walk
  // back toward the light to where its own occluder begins; only intervals starting before that shadow it (so a
  // neighbour in a crowd still does, as in the browser reference)
  float bias = uTexel * 0.5;
  float inside = textureLod(uOcc, (vFloor - uFrame.xy) / uFrame.zw, 0.0).r;
  if (inside > 0.5) {
    vec2 back = -dv / max(D, 1e-3);
    float stepB = max(uTexel, 1.5);
    float depth = 0.0;
    for (int i = 1; i <= 16; i++) {
      depth = float(i) * stepB;
      if (textureLod(uOcc, (vFloor + back * depth - uFrame.xy) / uFrame.zw, 0.0).r <= 0.5) {
        break;
      }
    }
    bias = depth + uTexel * 1.5;
  }
  vec4 ivc = texelFetch(uPolar, ivec2(int(u) % na, li), 0);
  float s = D > ivc.x + bias ? ivc.x : (D > ivc.z + bias ? ivc.z : D);
  float pen = C.w * max(D - s, 0.0) / max(s * D, 1.0);
  float spread = clamp(pen / 6.28318531 * uAngles, 1.0, 24.0);
  float vis = 0.0;
  for (int k = -3; k <= 3; k++) {
    float uu = u + float(k) / 6.0 * spread;
    int ai = int(floor(uu));
    ai = (ai % na + na) % na;
    vec4 iv = texelFetch(uPolar, ivec2(ai, li), 0);
    vis += 1.0 - max(member(iv.xy, D, bias), member(iv.zw, D, bias));
  }
  vis /= 7.0;
  frag = vec4(C.rgb * fall * vis, 1.0);
}
";

    // sun silhouettes: each caster sheared along the sun into the floor-space mask (MAX blend); the edge softens with
    // the distance the shadow travelled (crisp at the foot, soft at the top). [rr-lit2d] G carries the caster's
    // headroom (its height left above the point that shadows there, /256): raised pixels compare their rise with it
    public const string CasterVs = Version + Common + InstFetch + @"
uniform vec4 uFrame;
uniform vec2 uShadowVec;
out vec2 vUV;
out float vUp;
out float vHead;
flat out float vPage;
void main() {
  int id = int(aIdx);
  vec4 t0 = fetchI(id, 0);
  vec4 t1 = fetchI(id, 1);
  vec4 t2 = fetchI(id, 2);
  vec4 t3 = fetchI(id, 3);
  vec2 c = cornerOf(gl_VertexID);
  bool flipX = t2.x < 0.0;
  vec2 local = localOf(id, c, t2, t3.z);
  // turned sprites (felled trees, spinning arrows) cast their turned silhouette: a lying tree's shadow is short
  float cr = cos(t3.w);
  float sr = sin(t3.w);
  vec2 rl = vec2(cr * local.x - sr * local.y, sr * local.x + cr * local.y);
  float up = max(t0.z - rl.y, 0.0);
  // the caster's top: the highest of its four (possibly turned) corners
  float top = 0.0;
  for (int i = 0; i < 4; i++) {
    vec2 li = localOf(id, vec2(float(i & 1), float(i >> 1)), t2, t3.z);
    top = max(top, t0.z - (sr * li.x + cr * li.y));
  }
  vHead = max(top - up, 0.0) * t3.y;
  float k = 1.0 - c.y;
  float sx = swayAt(t0.xy, t3.x) * k * k * t2.y * 0.07;
  vec2 fp = t0.xy + vec2(rl.x + sx, 0.0) + uShadowVec * up * t3.y;
  vUV = mix(t1.xy, t1.zw, vec2(flipX ? 1.0 - c.x : c.x, c.y));
  vUp = up * t3.y * length(uShadowVec);
  vPage = t0.w;
  gl_Position = vec4((fp - uFrame.xy) / uFrame.zw * 2.0 - 1.0, 0.0, 1.0);
}
";

    public const string CasterFs = Version + @"
uniform sampler2DArray uAtlas;
in vec2 vUV;
in float vUp;
in float vHead;
flat in float vPage;
out vec4 frag;
void main() {
  float lod = clamp(log2(1.0 + vUp * 0.045), 0.0, 3.0);
  float a = textureLod(uAtlas, vec3(vUV, vPage), lod).a;
  float w = 0.08 + vUp * 0.004;
  float cover = smoothstep(0.5 - w, 0.5 + w, a);
  frag = vec4(cover, cover > 0.02 ? clamp(vHead / 256.0, 0.0, 1.0) : 0.0, 0.0, cover);
}
";

    // static volumes' sun shadows: march the occluder height field toward the sun (world space, only when the sun
    // moves)
    public const string SunFieldFs = Version + @"
uniform sampler2D uOccMap;
uniform vec2 uMapSize;
uniform vec2 uToSun;
uniform float uTanE;
in vec2 vUV;
out vec4 frag;
void main() {
  vec2 p = vUV * uMapSize;
  vec2 o0 = textureLod(uOccMap, vUV, 0.0).rg;
  float z0 = o0.r > 0.5 ? o0.g / o0.r * 510.0 : 0.0;
  float sh = 0.0;
  // [rr-lit2d] G: how high the shadow stands over this point (max of h − t·tanE): a standing sprite lit at its foot
  // is shadowed only below it (a cottage's shadow climbs the hall's facade, not the hall's roof)
  float reach = 0.0;
  float t = 2.0;
  for (int i = 0; i < 96; i++) {
    if (t * uTanE > 160.0) {
      break;
    }
    float rayZ = z0 + t * uTanE;
    float h = textureLod(uOccMap, (p + uToSun * t) / uMapSize, 0.0).g * 510.0;
    sh = max(sh, clamp((h - rayZ) / (3.0 + t * 0.1), 0.0, 1.0));
    reach = max(reach, h - t * uTanE);
    t += 1.5 + t * 0.03;
  }
  frag = vec4(sh, clamp(reach / 255.0, 0.0, 1.0), 0.0, 1.0);
}
";

    public const string BlurFs = Version + @"
uniform sampler2D uSrc;
uniform vec2 uDir;
in vec2 vUV;
out vec4 frag;
void main() {
  vec2 px = uDir / vec2(textureSize(uSrc, 0));
  vec4 s = texture(uSrc, vUV) * 0.4;
  s += (texture(uSrc, vUV + px * 1.2) + texture(uSrc, vUV - px * 1.2)) * 0.3;
  frag = s;
}
";

    // particles: per instance (x, y, z, size) (rgba) (uv rect) (page, rotation, stretch, lit 0/1/2-additive)
    public const string ParticleVs = Version + Common + @"
layout(location = 0) in vec4 aP0;
layout(location = 1) in vec4 aP1;
layout(location = 2) in vec4 aP2;
layout(location = 3) in vec4 aP3;
out vec2 vUV;
flat out float vPage;
flat out vec4 vCol;
out vec2 vFloor;
flat out float vLit;
out float vHeight;
void main() {
  int vid = gl_VertexID;
  vec2 c = vec2((vid == 1 || vid == 2 || vid == 4) ? 1.0 : 0.0, (vid == 2 || vid == 4 || vid == 5) ? 1.0 : 0.0);
  vec2 q = (c - 0.5) * vec2(aP0.w, aP0.w * aP3.z);
  float cr = cos(aP3.y);
  float sr = sin(aP3.y);
  q = vec2(cr * q.x - sr * q.y, sr * q.x + cr * q.y);
  float h = terrainH(aP0.xy);
  vec2 sw = vec2(aP0.x, aP0.y - aP0.z - max(h, uWaterLevel)) + q;
  vUV = mix(aP2.xy, aP2.zw, c);
  vPage = aP3.x;
  vCol = aP1;
  vFloor = aP0.xy;
  vLit = aP3.w;
  vHeight = aP0.z + h;
  gl_Position = toClip(sw, aP0.y + 2.0);
}
";

    public const string ParticleFs = Version + Common + Lighting + @"
uniform sampler2DArray uAtlas;
in vec2 vUV;
flat in float vPage;
flat in vec4 vCol;
in vec2 vFloor;
flat in float vLit;
in float vHeight;
out vec4 frag;
void main() {
  vec4 t = texture(uAtlas, vec3(vUV, vPage));
  float a = t.a * vCol.a;
  if (a < 0.003) {
    discard;
  }
  // [hallowdeep] 10 and over: a style's sprites are painted, their own colours count (the built-in kinds are only shapes)
  bool painted = vLit > 9.5;
  float mode = painted ? vLit - 10.0 : vLit;
  vec3 col = painted ? vCol.rgb * t.rgb / max(t.a, 0.004) : vCol.rgb;
  if (mode > 0.5 && mode < 2.5) {
    col *= lightAt(vFloor, 0.0, 0.0, 1.0) * 0.9 + 0.08;
    col = mix(col, fogColor(vFloor), fogAt(vFloor, vHeight) * 0.6);
  }
  frag = vec4(col * a, mode > 1.5 ? 0.0 : a);
}
";

    public const string GradeFs = Version + @"
uniform sampler2D uScene;
uniform sampler2D uNoise;
uniform vec4 uGrade;
uniform vec3 uTint;
uniform vec3 uLift;
uniform vec4 uVeil;
uniform vec2 uVeilShape;
in vec2 vUV;
out vec4 frag;
vec3 filmic(vec3 x) {
  vec3 a = x * (2.51 * x + 0.03);
  vec3 b = x * (2.43 * x + 0.59) + 0.14;
  return clamp(a / b, 0.0, 1.0);
}
void main() {
  vec3 c = texture(uScene, vUV).rgb * uGrade.x;
  c = mix(c, filmic(c * 1.15), 0.75);
  c = pow(max(c, 0.0), vec3(1.0 / 2.2));
  c = (c - 0.5) * uGrade.y + 0.5;
  float l = dot(c, vec3(0.299, 0.587, 0.114));
  c = mix(vec3(l), c, uGrade.z);
  // [rr-lit2d] the lift fills the darks by luminance (l keeps its value through the saturation mix): per channel,
  // the night's cool lift also blued bright warm windows and fire pools (1 − c is large in their weak blue)
  c = c * uTint + uLift * (1.0 - l);
  vec2 v = vUV - 0.5;
  c *= 1.0 - uGrade.w * smoothstep(0.25, 0.85, dot(v, v) * 2.2);
  // [rr-atmos] the veils' strength (uVeilShape.x) and how much thinner they are in the middle than at the edges
  // (uVeilShape.y): a storm closes in round the view, what the player looks at keeps its contrast
  float veilShape = uVeilShape.x * mix(1.0 - uVeilShape.y, 1.0, smoothstep(0.04, 0.5, dot(v, v) * 2.0));
  if (uVeil.x > 0.0) {
    float n = texture(uNoise, vUV * vec2(3.0, 1.8) + vec2(uVeil.w * 0.35, uVeil.w * 0.08)).r;
    c = mix(c, vec3(0.86, 0.89, 0.93), uVeil.x * (0.3 + 0.35 * n) * veilShape);
  }
  if (uVeil.y > 0.0) {
    float n = texture(uNoise, vUV * vec2(2.0, 1.2) + vec2(uVeil.w * 0.2, 0.0)).r;
    c = mix(c, vec3(0.78, 0.62, 0.42), uVeil.y * (0.35 + 0.3 * n) * veilShape);
  }
  c *= 1.0 - uVeil.z * 0.12;
  c = clamp(c, 0.0, 1.0);
  frag = vec4(c, dot(c, vec3(0.299, 0.587, 0.114)));
}
";

    public const string CopyFs = Version + @"
uniform sampler2D uSrc;
in vec2 vUV;
out vec4 frag;
void main() {
  frag = vec4(textureLod(uSrc, vUV, 0.0).rgb, 1.0);
}
";

    public const string FxaaFs = Version + @"
uniform sampler2D uSrc;
in vec2 vUV;
out vec4 frag;
float lumaAt(vec2 uv) {
  return textureLod(uSrc, uv, 0.0).a;
}
void main() {
  vec2 rcp = 1.0 / vec2(textureSize(uSrc, 0));
  vec4 rgbM = textureLod(uSrc, vUV, 0.0);
  float lM = rgbM.a;
  float lN = lumaAt(vUV + vec2(0.0, -rcp.y));
  float lS = lumaAt(vUV + vec2(0.0, rcp.y));
  float lE = lumaAt(vUV + vec2(rcp.x, 0.0));
  float lW = lumaAt(vUV + vec2(-rcp.x, 0.0));
  float lMin = min(lM, min(min(lN, lS), min(lE, lW)));
  float lMax = max(lM, max(max(lN, lS), max(lE, lW)));
  float range = lMax - lMin;
  if (range < max(0.0312, lMax * 0.125)) {
    frag = vec4(rgbM.rgb, 1.0);
    return;
  }
  float lNW = lumaAt(vUV + vec2(-rcp.x, -rcp.y));
  float lNE = lumaAt(vUV + vec2(rcp.x, -rcp.y));
  float lSW = lumaAt(vUV + vec2(-rcp.x, rcp.y));
  float lSE = lumaAt(vUV + vec2(rcp.x, rcp.y));
  float edgeH = abs(lNW + lNE - 2.0 * lN) + 2.0 * abs(lW + lE - 2.0 * lM) + abs(lSW + lSE - 2.0 * lS);
  float edgeV = abs(lNW + lSW - 2.0 * lW) + 2.0 * abs(lN + lS - 2.0 * lM) + abs(lNE + lSE - 2.0 * lE);
  bool horz = edgeH >= edgeV;
  float l1 = horz ? lN : lW;
  float l2 = horz ? lS : lE;
  float g1 = abs(l1 - lM);
  float g2 = abs(l2 - lM);
  float stepLen = horz ? rcp.y : rcp.x;
  float lLocal;
  float gScaled;
  if (g1 >= g2) {
    stepLen = -stepLen;
    lLocal = (l1 + lM) * 0.5;
    gScaled = g1 * 0.25;
  } else {
    lLocal = (l2 + lM) * 0.5;
    gScaled = g2 * 0.25;
  }
  vec2 uvE = vUV;
  if (horz) {
    uvE.y += stepLen * 0.5;
  } else {
    uvE.x += stepLen * 0.5;
  }
  vec2 off = horz ? vec2(rcp.x, 0.0) : vec2(0.0, rcp.y);
  vec2 uv1 = uvE - off;
  vec2 uv2 = uvE + off;
  float e1 = lumaAt(uv1) - lLocal;
  float e2 = lumaAt(uv2) - lLocal;
  bool done1 = abs(e1) >= gScaled;
  bool done2 = abs(e2) >= gScaled;
  for (int i = 0; i < 10; i++) {
    if (done1 && done2) {
      break;
    }
    float q = i < 3 ? 1.0 : (i < 6 ? 1.5 : 2.0);
    if (!done1) {
      uv1 -= off * q;
      e1 = lumaAt(uv1) - lLocal;
      done1 = abs(e1) >= gScaled;
    }
    if (!done2) {
      uv2 += off * q;
      e2 = lumaAt(uv2) - lLocal;
      done2 = abs(e2) >= gScaled;
    }
  }
  float d1 = horz ? vUV.x - uv1.x : vUV.y - uv1.y;
  float d2 = horz ? uv2.x - vUV.x : uv2.y - vUV.y;
  bool dir1 = d1 < d2;
  float dMin = min(d1, d2);
  float edgeLen = d1 + d2;
  float pixOff = -dMin / edgeLen + 0.5;
  bool lMSmaller = lM < lLocal;
  bool correct = ((dir1 ? e1 : e2) < 0.0) != lMSmaller;
  float finalOff = correct ? pixOff : 0.0;
  float lAvg = (1.0 / 12.0) * (2.0 * (lN + lS + lE + lW) + lNW + lNE + lSW + lSE);
  float sub = clamp(abs(lAvg - lM) / range, 0.0, 1.0);
  sub = (-2.0 * sub + 3.0) * sub * sub;
  finalOff = max(finalOff, sub * sub * 0.75);
  vec2 uvF = vUV;
  if (horz) {
    uvF.y += finalOff * stepLen;
  } else {
    uvF.x += finalOff * stepLen;
  }
  frag = vec4(textureLod(uSrc, uvF, 0.0).rgb, 1.0);
}
";
}
