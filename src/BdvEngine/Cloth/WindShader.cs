// [wyrdmark-cloth] The engine wind (WindField, BdvEngine.Core) in shaders: the same field the CPU samples, as GLSL.
using System.Numerics;

namespace BdvEngine;

/// <summary>
/// [wyrdmark-cloth] Publishes a <see cref="WindField"/> to every surface program (<see cref="ShaderGlobals"/>) so foliage,
/// grass, flags drawn in shaders and particles sway in the SAME wind the cloth and the sailing feel (docs/native/cloth.md
/// "Wind"). After <see cref="Install"/>, every program has
/// <code>
/// vec4 bdvWind(vec3 worldPos)   // xyz = air velocity m/s (the CPU's WindField.Sample), w = gust 0..1
/// float bdvGust(vec3 worldPos)  // the gust only (cheap: no turbulence)
/// uniform vec4 uBdvWind;        // dir.xy (towards), mean speed m/s, global gust
/// </code>
/// Shaders see the strongest gust front near the observer (as MALLEUS's grass and trees, uMalGust); compute kernels that need
/// every front use <see cref="KernelGlsl"/> with <see cref="WindField.Pack"/>.
/// </summary>
public static class WindShader
{
    private static bool _installed;
    private static readonly Vector4[] _pack = new Vector4[WindField.PackedVec4s];

    /// <summary>Declare the wind globals and add <see cref="SurfaceGlsl"/> to <see cref="ShaderGlobals.Declarations"/> (kept
    /// if a game sets its own declarations later: append <see cref="SurfaceGlsl"/> to them). Before the first frame.</summary>
    public static void Install()
    {
        if (_installed)
            return;
        _installed = true;
        ShaderGlobals.Declare("uBdvWind", new Vector4(1, 0, 0, 0));
        ShaderGlobals.Declare("uBdvWindT", Vector4.Zero);
        ShaderGlobals.Declare("uBdvWindA", Vector4.Zero);
        ShaderGlobals.Declare("uBdvGust", new Vector4(-1e5f, 60, 0, 220));
        var d = ShaderGlobals.Declarations;
        if (d == null || !d.Contains("bdvWind(", StringComparison.Ordinal))
            ShaderGlobals.Declarations = (d == null ? "" : d + "\n") + SurfaceGlsl;
    }

    /// <summary>Upload <paramref name="field"/> (default <see cref="WindField.Default"/>) seen from <paramref name="observer"/>
    /// (once per frame; allocation-free). ClothSystem calls it for the default field when installed.</summary>
    public static void Push(WindField? field = null, Vector3 observer = default)
    {
        if (!_installed)
            return;
        var s = (field ?? WindField.Default).Current;
        WindField.Pack(s, _pack);
        ShaderGlobals.Set("uBdvWind", _pack[0]);
        ShaderGlobals.Set("uBdvWindT", _pack[1]);
        ShaderGlobals.Set("uBdvWindA", _pack[2]);
        // the strongest front near the observer (lateral fade), expressed along the WIND axis: x = front position along the
        // wind direction, y = width, z = strength, w = half-length
        float best = 0;
        var g = new Vector4(-1e5f, 60, 0, 220);
        for (int i = 0; i < s.FrontCount; i++)
        {
            ref readonly var f = ref s.Fronts[i];
            float rx = observer.X - f.Origin.X, rz = observer.Z - f.Origin.Y;
            float lat = MathF.Abs(-rx * f.Direction.Y + rz * f.Direction.X);
            float t = Math.Clamp((lat - f.HalfLength * 1.2f) / (f.HalfLength * 0.5f - f.HalfLength * 1.2f), 0, 1);
            float k = f.Strength * t * t * (3 - 2 * t);
            if (k <= best)
                continue;
            best = k;
            var fp = f.Origin + f.Direction * (f.Speed * f.Age);
            g = new Vector4(fp.X * s.Dir.X + fp.Y * s.Dir.Y, f.Width, k, f.HalfLength);
        }
        ShaderGlobals.Set("uBdvGust", g);
    }
    public static bool Installed => _installed;

    /// <summary>The hash + value noise (bit-for-bit the CPU's <see cref="WindField.Noise"/> lattice) and the front profile.</summary>
    public const string NoiseGlsl = @"
uint bdvWHash(uint x) { x ^= x >> 16u; x *= 0x7FEB352Du; x ^= x >> 15u; x *= 0x846CA68Bu; x ^= x >> 16u; return x; }
float bdvWLat(ivec3 c, uint seed) { uvec3 u = uvec3(c & ivec3(255)); return float(bdvWHash(u.x * 0x8DA6B343u ^ u.y * 0xD8163841u ^ u.z * 0xCB1AB31Fu ^ seed)) * (1.0 / 4294967296.0); }
float bdvWNoise(vec3 q, uint seed) {
  vec3 f = floor(q); ivec3 i = ivec3(f); vec3 t = q - f; t = t * t * (3.0 - 2.0 * t);
  float a = mix(bdvWLat(i, seed), bdvWLat(i + ivec3(1, 0, 0), seed), t.x);
  float b = mix(bdvWLat(i + ivec3(0, 1, 0), seed), bdvWLat(i + ivec3(1, 1, 0), seed), t.x);
  float c = mix(bdvWLat(i + ivec3(0, 0, 1), seed), bdvWLat(i + ivec3(1, 0, 1), seed), t.x);
  float d = mix(bdvWLat(i + ivec3(0, 1, 1), seed), bdvWLat(i + ivec3(1, 1, 1), seed), t.x);
  return mix(mix(a, b, t.y), mix(c, d, t.y), t.z);
}
float bdvWFront(float along, float width) { float w2 = width * width; return along > 0.0 ? exp(-along * along / (0.12 * w2)) : exp(-along * along / w2); }
// w0 = dir.xy, mean, global gust · w1 = turbulence, floor, 1/scale, speed per gust · w2 = advection xyz
vec3 bdvWindCore(vec3 p, vec4 w0, vec4 w1, vec4 w2, float gust) {
  float mean = w0.z + (gust - w0.w) * w1.w;
  vec3 v = vec3(w0.x * mean, 0.0, w0.y * mean);
  float amp = w1.x * mean + w1.y;
  vec3 q = vec3(p.x * w1.z - w2.x, p.y * w1.z + w2.y, p.z * w1.z - w2.z);
  v.x += amp * (2.0 * bdvWNoise(q, 0x68E31DA4u) - 1.0);
  v.y += amp * 0.5 * (2.0 * bdvWNoise(q, 0xB5297A4Du) - 1.0);
  v.z += amp * (2.0 * bdvWNoise(q, 0x1B56C4E9u) - 1.0);
  return v;
}
";

    /// <summary>Surface-program helpers over the published globals (strongest front only).</summary>
    public const string SurfaceGlsl = NoiseGlsl + @"
float bdvGust(vec3 p) {
  float along = dot(p.xz, uBdvWind.xy) - uBdvGust.x;
  return min(1.0, uBdvWind.w + uBdvGust.z * bdvWFront(along, max(uBdvGust.y, 1.0)));
}
vec4 bdvWind(vec3 p) { float g = bdvGust(p); return vec4(bdvWindCore(p, uBdvWind, uBdvWindT, uBdvWindA, g), g); }
";

    /// <summary>For compute kernels: <c>vec4 bdvWindK(vec3 p)</c> over a <c>vec4 W[19]</c> array the kernel declares in its
    /// uniform block, filled by <see cref="WindField.Pack"/> (every front, exactly the CPU's field without zones).</summary>
    public const string KernelGlsl = NoiseGlsl + @"
vec4 bdvWindK(vec3 p) {
  float g = W[0].w; int n = int(W[2].w);
  for (int i = 0; i < 8; i++) {
    if (i >= n) break;
    vec4 a = W[3 + i * 2], b = W[4 + i * 2];
    vec2 r = p.xz - a.xy;
    float along = dot(r, a.zw) - b.x;
    float lat = abs(-r.x * a.w + r.y * a.z);
    if (lat > b.z) continue;
    g += b.w * bdvWFront(along, b.y) * (1.0 - smoothstep(b.z * 0.55, b.z, lat));   // (GLSL smoothstep needs edge0 < edge1)
  }
  g = min(1.0, g);
  return vec4(bdvWindCore(p, W[0], W[1], W[2], g), g);
}
";
}
