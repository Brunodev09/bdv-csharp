// [wyrdmark-terrain] Ground materials for the engine terrain: layer texture arrays and a data-driven splat hook
// (docs/native/terrain.md "Ground look").
using System.Globalization;
using System.Numerics;
using System.Text;

namespace BdvEngine;

/// <summary>
/// The ground's material layers as texture arrays (the terrain samples any layer by index — one sampler for 35 layers):
/// <list type="bullet">
/// <item><see cref="Albedo"/>: sRGB colour (rgb) + painted height (a) — the height drives height-based blending (grass
/// between pebbles, snow in rock cracks). Exactly the format of WYRDMARK's ground array (35 layers, 128 px): exported
/// layers drop in unchanged (<see cref="SetAlbedo"/> / <see cref="LoadPacked"/>).</item>
/// <item><see cref="Surface"/> (optional): tangent normal xy (rg, 0.5 = flat) + roughness (b) + ambient occlusion (a).
/// Without it (<c>surface: false</c>, WYRDMARK's look) a 1-layer flat array is bound and the ground shades from the
/// terrain's normals only.</item>
/// </list>
/// Trilinear mipmaps and anisotropic filtering (WYRDMARK: 8×). <see cref="Mean"/> holds each layer's mean linear colour +
/// roughness (far-field shading, previews).
/// </summary>
public sealed class TerrainLayers : IDisposable
{
    public readonly int Size, Count;
    public readonly Texture Albedo, Surface;
    /// <summary>False when the layers carry no surface maps (flat normals, roughness from the rules).</summary>
    public readonly bool HasSurface;
    public readonly Vector4[] Mean;
    public readonly string[] Names;

    public TerrainLayers(int size, int count, bool surface = true, float anisotropy = 8f)
    {
        Size = size;
        Count = count;
        HasSurface = surface;
        Mean = new Vector4[count];
        Names = new string[count];
        for (int i = 0; i < count; i++)
            Names[i] = "layer" + i;
        var ao = new TextureOptions { Srgb = true, Wrap = TextureWrap.Repeat, Smooth = true, Mipmaps = true, Anisotropy = anisotropy };
        Albedo = Texture.CreateArray("terrain.layers.alb", size, size, count, ao, register: false);
        var so = new TextureOptions { Srgb = false, Wrap = TextureWrap.Repeat, Smooth = true, Mipmaps = surface, Anisotropy = anisotropy };
        Surface = surface ? Texture.CreateArray("terrain.layers.surf", size, size, count, so, register: false)
                          : Texture.CreateArray("terrain.layers.flat", 1, 1, 1, so, register: false);
        if (!surface)
            Surface.SetLayer(0, new byte[] { 128, 128, 242, 255 }, regenerateMipmaps: false);
        Albedo.GenerateMipmaps();
        if (surface)
            Surface.GenerateMipmaps();
    }

    /// <summary>Fill layer <paramref name="index"/>: <paramref name="albedoHeight"/> sRGB rgb + height a,
    /// <paramref name="surface"/> normal xy + roughness + AO (Size² × 4 bytes each). Call <see cref="Commit"/> after the last.</summary>
    public void Set(int index, string name, ReadOnlySpan<byte> albedoHeight, ReadOnlySpan<byte> surface)
    {
        SetAlbedo(index, name, albedoHeight);
        if (HasSurface && surface.Length > 0)
        {
            Surface.SetLayer(index, surface, regenerateMipmaps: false);
            double ro = 0;
            int n = surface.Length / 4, m = 0;
            for (int i = 0; i < n; i += 7)
            {
                ro += surface[i * 4 + 2] / 255.0;
                m++;
            }
            Mean[index].W = (float)(ro / Math.Max(1, m));
        }
    }
    /// <summary>Fill one layer's colour + height only (sRGB RGBA8, Size² × 4 bytes) — an exported WYRDMARK ground layer as is.</summary>
    public void SetAlbedo(int index, string name, ReadOnlySpan<byte> albedoHeight)
    {
        Names[index] = name;
        Albedo.SetLayer(index, albedoHeight, regenerateMipmaps: false);
        double r = 0, g = 0, b = 0;
        int n = albedoHeight.Length / 4, m = 0;
        for (int i = 0; i < n; i += 7)
        {
            r += SrgbToLinear(albedoHeight[i * 4]);
            g += SrgbToLinear(albedoHeight[i * 4 + 1]);
            b += SrgbToLinear(albedoHeight[i * 4 + 2]);
            m++;
        }
        m = Math.Max(1, m);
        Mean[index] = new Vector4((float)(r / m), (float)(g / m), (float)(b / m), 0.9f);
    }
    /// <summary>Every layer from one packed buffer (layer after layer, Size² × 4 bytes each — three.js
    /// <c>DataArrayTexture.image.data</c>, what WYRDMARK's groundtex.ts builds) with their names, then <see cref="Commit"/>.</summary>
    public void LoadPacked(ReadOnlySpan<byte> layersRgba, IReadOnlyList<string> names)
    {
        int lay = Size * Size * 4;
        if (layersRgba.Length < lay * Count)
            throw new ArgumentException($"TerrainLayers.LoadPacked: {layersRgba.Length} bytes for {Count} layers of {Size}²");
        for (int i = 0; i < Count; i++)
            SetAlbedo(i, i < names.Count ? names[i] : "layer" + i, layersRgba.Slice(i * lay, lay));
        Commit();
    }
    /// <summary>Rebuild the mip chains once every layer is set.</summary>
    public void Commit()
    {
        Albedo.GenerateMipmaps();
        if (HasSurface)
            Surface.GenerateMipmaps();
    }
    public int IndexOf(string name) => Array.IndexOf(Names, name);
    private static double SrgbToLinear(byte v)
    {
        double c = v / 255.0;
        return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
    }

    /// <summary>A tangent-space normal / roughness / AO layer from a height field (0..1, Size², wrapping): Sobel normals
    /// (<paramref name="strength"/> = slope scale), AO from the local height deficit.</summary>
    public static byte[] SurfaceFromHeight(float[] h, int size, float strength, float[] roughness)
    {
        var o = new byte[size * size * 4];
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                float H(int dx, int dy) => h[((y + dy + size) % size) * size + (x + dx + size) % size];
                float gx = (H(1, -1) + 2 * H(1, 0) + H(1, 1)) - (H(-1, -1) + 2 * H(-1, 0) + H(-1, 1));
                float gy = (H(-1, 1) + 2 * H(0, 1) + H(1, 1)) - (H(-1, -1) + 2 * H(0, -1) + H(1, -1));
                var n = Vector3.Normalize(new Vector3(-gx * strength, -gy * strength, 1f));
                float avg = (H(-2, 0) + H(2, 0) + H(0, -2) + H(0, 2) + H(-1, -1) + H(1, 1) + H(-1, 1) + H(1, -1)) / 8f;
                float ao = Math.Clamp(1f - (avg - H(0, 0)) * 2.5f, 0.35f, 1f);
                int i = (y * size + x) * 4;
                o[i] = (byte)Math.Clamp((int)((n.X * 0.5f + 0.5f) * 255f + 0.5f), 0, 255);
                o[i + 1] = (byte)Math.Clamp((int)((n.Y * 0.5f + 0.5f) * 255f + 0.5f), 0, 255);
                o[i + 2] = (byte)Math.Clamp((int)(roughness[y * size + x] * 255f + 0.5f), 0, 255);
                o[i + 3] = (byte)(ao * 255f);
            }
        return o;
    }

    public void Dispose()
    {
        Albedo.Dispose();
        Surface.Dispose();
    }
}

/// <summary>One rule of the standard ground (<see cref="TerrainShading.Standard"/>): where a layer shows (coverage) and how
/// it is sampled. Rules composite in order, each over the result of the ones before it, blended by the layers' painted
/// heights. Coverage = mask window × slope window × altitude window, ragged by noise — or any GLSL expression.</summary>
public sealed class GroundRule
{
    public string Layer = "";
    /// <summary>Metres per texture repeat.</summary>
    public float Tile = 2f;
    /// <summary>A GLSL float expression (0..1) replacing the windows below. Reads trM0…trM3, trPaint, trSlope, trN, trDist,
    /// h (height), n1 (17 m patches), n2 (46 m tracts), n3 (5 m breakup), n4 (3 m) — e.g. <c>"trPaint.x"</c>.</summary>
    public string? Coverage;
    /// <summary>Mask channel driving the rule: (layer k, channel c) as k·4 + c (trM0.x = 0 … trM3.w = 15), −1 = none (1).</summary>
    public int Mask = -1;
    /// <summary>Smoothstep window on the mask value (after noise).</summary>
    public float MaskMin = 0.25f, MaskMax = 0.65f;
    /// <summary>Slope window on 1 − n.y (0 flat, ~0.3 = 45°), with <see cref="SlopeSoft"/> soft edges. Default: any slope.</summary>
    public float SlopeMin = -1f, SlopeMax = 2f, SlopeSoft = 0.05f;
    /// <summary>Altitude window (m) with <see cref="HeightSoft"/> soft edges. Default: any height.</summary>
    public float HeightMin = -1e6f, HeightMax = 1e6f, HeightSoft = 4f;
    /// <summary>Ragged edges: noise amplitude added to the mask / slope / height inputs (patch noise n1 + breakup n3).</summary>
    public float Noise = 0.25f;
    /// <summary>Extra patchiness: coverage × smoothstep on the 17 m patch noise (0 = off, 0.5 = about half).</summary>
    public float Patches;
    /// <summary>Height-blend depth (softness of the transition, 0.1 sharp … 0.5 soft).</summary>
    public float BlendDepth = 0.3f;
    /// <summary>Triplanar projection (cliffs): no stretching on steep faces; adds painterly strata.</summary>
    public bool Triplanar;
    /// <summary>De-tiling: a second, rotated sample height-blended in by a 3 m noise.</summary>
    public bool Detile = true;
    /// <summary>Linear colour multiplier.</summary>
    public Vector3 Tint = Vector3.One;
    /// <summary>Strength of the layer's normal map.</summary>
    public float NormalStrength = 1f;
}

/// <summary>Global look parameters of the standard ground (uniforms: live).</summary>
public sealed class GroundLook
{
    /// <summary>Rain wetness 0..1: darker, glossier ground, puddles in hollows.</summary>
    public float Wetness;
    /// <summary>Snow cover 0..1 (weather): settles on upward faces, hollows first.</summary>
    public float Snow;
    /// <summary>Altitude (m) above which snow lies regardless of weather (0 = off), and its width.</summary>
    public float SnowLine = 0f, SnowLineSoft = 30f;
    /// <summary>Painterly macro variation strength (brightness + warm / cool drift).</summary>
    public float Macro = 1f;
    /// <summary>Sky colour reflected by puddles (linear).</summary>
    public Vector3 Sky = new(0.45f, 0.55f, 0.7f);
    /// <summary>Near detail: a finer copy of the top layer folded in under this distance (m), 0 = off.</summary>
    public float DetailDistance = 14f;
}

/// <summary>
/// The standard ground: a <see cref="SurfaceHook"/> generated from <see cref="GroundRule"/>s over a <see cref="TerrainLayers"/>
/// set — WYRDMARK's ground techniques as data: painted layers at 2 m tiles, de-tiled by a rotated sample, height-based
/// blending, ragged mask / slope / altitude windows, triplanar cliffs with strata, a fine detail copy near the eye, macro
/// colour drift, wetness with sky-reflecting puddles, snow cover and an altitude snow line. A game with its own ground
/// (WYRDMARK's per-biome shader) writes its hook instead, on the same <see cref="TerrainGlsl.Library"/>.
/// <code>
/// var layers = new TerrainLayers(256, 8);  layers.Set(0, "grass", alb, surf); … layers.Commit();
/// var look = new GroundLook();
/// terrain.Ground = TerrainShading.Standard(layers, look, new[] {
///     new GroundRule { Layer = "grass" },
///     new GroundRule { Layer = "forest", Mask = 1 },                                   // trM0.y
///     new GroundRule { Layer = "rock", SlopeMin = 0.22f, Triplanar = true, Tile = 4 },
///     new GroundRule { Layer = "path", Coverage = "trPaint.z" } });
/// TerrainShading.Bind(terrain.Material, layers, look);   // textures + uniforms (call Push every frame for live look values)
/// </code>
/// </summary>
public static class TerrainShading
{
    private static string F(float v) => float.IsInfinity(v) ? (v > 0 ? "1e9" : "-1e9") : v.ToString("0.0#####", CultureInfo.InvariantCulture);
    private static string V3(Vector3 v) => $"vec3({F(v.X)}, {F(v.Y)}, {F(v.Z)})";

    public const string Uniforms = @"
uniform sampler2DArray uGrAlb;
uniform sampler2DArray uGrSurf;
uniform vec4 uGrLook;   // wetness, snow, macro, detail distance
uniform vec4 uGrSnowLine; // snow line, softness, -, -
uniform vec3 uGrSky;
";

    /// <summary>Fragment helpers of the standard ground (after <see cref="TerrainGlsl.Library"/>).</summary>
    public const string Helpers = @"
vec3 gWP; vec2 gDX2; vec2 gDY2; vec3 gDX; vec3 gDY; float gN1, gN2, gN3, gN4;
// surface maps (normal xy, roughness, AO); flat when the layer set has none
vec4 grSurf(vec2 uv, float layer, vec2 gx, vec2 gy) { return textureGrad(uGrSurf, vec3(uv, layer), gx, gy); }
vec2 grW(float ha, float hb, float t, float d) {
  ha = ha + 1.0 - t; hb = hb + t;
  float m = max(ha, hb) - d;
  float wa = max(ha - m, 0.0), wb = max(hb - m, 0.0);
  float s = wa + wb + 1e-5; return vec2(wa, wb) / s;
}
// one planar layer sample, de-tiled: albedo+height in A, normal/rough/ao in S
void grSample(float layer, float tile, bool detile, out vec4 A, out vec4 S) {
  vec2 uv = gWP.xz / tile; vec2 gx = gDX2 / tile, gy = gDY2 / tile;
  A = textureGrad(uGrAlb, vec3(uv, layer), gx, gy); S = grSurf(uv, layer, gx, gy);
  if (detile) {
    const mat2 R = mat2(0.7986, 0.6018, -0.6018, 0.7986);
    vec2 u2 = R * uv * 0.87 + vec2(0.31, 0.57);
    vec4 A2 = textureGrad(uGrAlb, vec3(u2, layer), R * gx * 0.87, R * gy * 0.87), S2 = grSurf(u2, layer, R * gx * 0.87, R * gy * 0.87);
    // the rotated sample's normal back into the world frame
    vec2 n2 = S2.xy * 2.0 - 1.0; n2 = vec2(dot(n2, vec2(0.7986, 0.6018)), dot(n2, vec2(-0.6018, 0.7986))); S2.xy = n2 * 0.5 + 0.5;
    vec2 w = grW(A.a, A2.a, gN4, 0.35);
    A = A * w.x + A2 * w.y; S = S * w.x + S2 * w.y;
  }
}
float gTriAO = 1.0;
vec3 grUnpack(vec4 b) { vec2 xy = b.xy * 2.0 - 1.0; return vec3(xy, sqrt(max(1.0 - dot(xy, xy), 0.0))); }
// triplanar sample (cliffs): albedo+height in A; S = world normal (xyz, whiteout per projection) + roughness (w); AO in gTriAO
void grSampleTri(float layer, float tile, vec3 n, out vec4 A, out vec4 S) {
  vec3 bw = pow(abs(n), vec3(4.0)); bw /= max(bw.x + bw.y + bw.z, 1e-6);
  vec3 sg = sign(n); float it = 1.0 / tile;
  A = vec4(0.0); vec3 acc = vec3(0.0); float ro = 0.0, ao = 0.0, t = 0.0;
  if (bw.x > 0.02) {
    vec2 uv = gWP.zy * it; uv.x *= sg.x; vec2 gx = vec2(gDX.z * sg.x, gDX.y) * it, gy = vec2(gDY.z * sg.x, gDY.y) * it;
    vec4 a = textureGrad(uGrAlb, vec3(uv, layer), gx, gy), b = grSurf(uv, layer, gx, gy);
    vec3 tt = grUnpack(b); tt.x *= sg.x; vec3 tn = vec3(tt.xy + n.zy, abs(tt.z) * n.x); acc += tn.zyx * bw.x;
    A += a * bw.x; ro += b.z * bw.x; ao += b.w * bw.x; t += bw.x;
  }
  if (bw.y > 0.02) {
    vec2 uv = gWP.xz * it; uv.x *= sg.y; vec2 gx = vec2(gDX.x * sg.y, gDX.z) * it, gy = vec2(gDY.x * sg.y, gDY.z) * it;
    vec4 a = textureGrad(uGrAlb, vec3(uv + 0.37, layer), gx, gy), b = grSurf(uv + 0.37, layer, gx, gy);
    vec3 tt = grUnpack(b); tt.x *= sg.y; vec3 tn = vec3(tt.xy + n.xz, abs(tt.z) * n.y); acc += tn.xzy * bw.y;
    A += a * bw.y; ro += b.z * bw.y; ao += b.w * bw.y; t += bw.y;
  }
  if (bw.z > 0.02) {
    vec2 uv = gWP.xy * it; uv.x *= -sg.z; vec2 gx = vec2(-gDX.x * sg.z, gDX.y) * it, gy = vec2(-gDY.x * sg.z, gDY.y) * it;
    vec4 a = textureGrad(uGrAlb, vec3(uv, layer), gx, gy), b = grSurf(uv, layer, gx, gy);
    vec3 tt = grUnpack(b); tt.x *= -sg.z; vec3 tn = vec3(tt.xy + n.xy, abs(tt.z) * n.z); acc += tn * bw.z;
    A += a * bw.z; ro += b.z * bw.z; ao += b.w * bw.z; t += bw.z;
  }
  t = max(t, 1e-4); A /= t; gTriAO = ao / t;
  S = vec4(dot(acc, acc) > 1e-10 ? normalize(acc) : n, ro / t);
}
float grStrata() { float b = grNoise(vec2(gWP.y * 0.38, (gWP.x + gWP.z) * 0.011)); return smoothstep(0.2, 0.8, b); }
";

    /// <summary>The standard ground hook for <paramref name="rules"/> (rule 0 is the base layer: it covers everything).</summary>
    public static SurfaceHook Standard(TerrainLayers layers, GroundLook look, IReadOnlyList<GroundRule> rules, string key = "ground.standard")
    {
        var sb = new StringBuilder();
        sb.Append(@"
    gWP = v_worldPos; gDX = dFdx(gWP); gDY = dFdy(gWP); gDX2 = gDX.xz; gDY2 = gDY.xz;
    gN1 = grFbm(gWP.xz / 17.0 + 3.7); gN2 = grFbm(gWP.xz / 46.0 - 11.0); gN3 = grNoise(gWP.xz / 5.3 + 31.0); gN4 = grNoise(gWP.xz / 3.1 - 7.0);
    float n1 = gN1, n2 = gN2, n3 = gN3, n4 = gN4, h = gWP.y;
    vec3 nG = trN;
    vec4 A = vec4(0.0), S = vec4(0.5, 0.5, 0.9, 1.0), Ai, Si; vec3 nw = nG; float c;
    bool first = true; float tri = 0.0;
");
        for (int i = 0; i < rules.Count; i++)
        {
            var r = rules[i];
            int li = layers.IndexOf(r.Layer);
            if (li < 0)
                throw new ArgumentException($"TerrainShading: no layer '{r.Layer}' (layers: {string.Join(", ", layers.Names)})");
            string cov;
            if (i == 0)
                cov = "1.0";
            else if (r.Coverage != null)
                cov = "clamp(" + r.Coverage + ", 0.0, 1.0)";
            else
            {
                var parts = new List<string>();
                string noise = $"((n1 - 0.5) * {F(r.Noise)} + (n3 - 0.5) * {F(r.Noise * 0.6f)})";
                if (r.Mask >= 0)
                {
                    string m = $"trM{r.Mask / 4}.{"xyzw"[r.Mask % 4]}";
                    parts.Add($"smoothstep({F(r.MaskMin)}, {F(r.MaskMax)}, {m} + {noise})");
                }
                if (r.SlopeMin > -1f)
                    parts.Add($"smoothstep({F(r.SlopeMin - r.SlopeSoft)}, {F(r.SlopeMin + r.SlopeSoft)}, trSlope + {noise} * 0.35)");
                if (r.SlopeMax < 2f)
                    parts.Add($"(1.0 - smoothstep({F(r.SlopeMax - r.SlopeSoft)}, {F(r.SlopeMax + r.SlopeSoft)}, trSlope + {noise} * 0.35))");
                if (r.HeightMin > -1e5f)
                    parts.Add($"smoothstep({F(r.HeightMin - r.HeightSoft)}, {F(r.HeightMin + r.HeightSoft)}, h + {noise} * {F(r.HeightSoft * 2f)})");
                if (r.HeightMax < 1e5f)
                    parts.Add($"(1.0 - smoothstep({F(r.HeightMax - r.HeightSoft)}, {F(r.HeightMax + r.HeightSoft)}, h + {noise} * {F(r.HeightSoft * 2f)}))");
                if (r.Patches > 0)
                    parts.Add($"smoothstep({F(r.Patches - 0.1f)}, {F(r.Patches + 0.1f)}, n1 * 0.7 + n3 * 0.3)");
                cov = parts.Count == 0 ? "1.0" : string.Join(" * ", parts);
            }
            sb.Append($"    // rule {i}: {r.Layer}\n    c = {cov};\n    if (c > 0.002) {{\n");
            if (r.Triplanar)
            {
                sb.Append($"      grSampleTri({li}.0, {F(r.Tile)}, nG, Ai, Si);\n");
                sb.Append($"      Ai.rgb *= {V3(r.Tint)} * (0.84 + 0.26 * grStrata()) * (0.88 + 0.24 * grNoise(vec2(gWP.x - gWP.z, gWP.y * 2.0) / 23.0));\n");
                sb.Append($"      vec3 nTi = normalize(mix(nG, Si.xyz, {F(r.NormalStrength)}));\n");
                sb.Append("      if (first) { A = Ai; nw = nTi; S.z = Si.w; S.w = gTriAO; first = false; }\n");
                sb.Append($"      else {{ vec2 w = grW(A.a, Ai.a, c, {F(r.BlendDepth)}); A = A * w.x + Ai * w.y; nw = normalize(nw * w.x + nTi * w.y); S.z = S.z * w.x + Si.w * w.y; S.w = S.w * w.x + gTriAO * w.y; }}\n");
            }
            else
            {
                sb.Append($"      grSample({li}.0, {F(r.Tile)}, {(r.Detile ? "true" : "false")}, Ai, Si);\n");
                sb.Append($"      Ai.rgb *= {V3(r.Tint)};\n");
                sb.Append($"      vec2 tn = (Si.xy * 2.0 - 1.0) * {F(r.NormalStrength)};\n");
                sb.Append("      vec3 nPi = grWhiteout(vec3(tn, sqrt(max(1.0 - dot(tn, tn), 0.0))), nG);\n");
                sb.Append("      if (first) { A = Ai; nw = nPi; S = Si; first = false; }\n");
                sb.Append($"      else {{ vec2 w = grW(A.a, Ai.a, c, {F(r.BlendDepth)}); A = A * w.x + Ai * w.y; nw = normalize(nw * w.x + nPi * w.y); S.zw = S.zw * w.x + Si.zw * w.y; }}\n");
            }
            sb.Append("    }\n");
        }
        sb.Append(@"
    vec3 col = A.rgb; float rg = S.z; float occ = S.w;
    // near detail: a 3.7x finer copy of the result's top layer folded into the brightness (close-ups keep painted detail)
    float near = (1.0 - smoothstep(uGrLook.w * 0.3, uGrLook.w, trDist));
    if (near > 0.01) {
      const mat2 R2 = mat2(0.309, -0.951, 0.951, 0.309);
      vec2 u = R2 * gWP.xz * (3.7 / 2.0) + vec2(0.13, 0.71);
      vec3 d = textureGrad(uGrAlb, vec3(u, 0.0), R2 * gDX2 * 1.85, R2 * gDY2 * 1.85).rgb;
      col *= mix(1.0, clamp(grLuma(d) / max(grLuma(col), 0.02), 0.6, 1.5), 0.3 * near);
    }
    // painterly macro variation, stronger far away where texture detail averages out
    float far = smoothstep(25.0, 400.0, trDist);
    col *= 1.0 + ((n2 - 0.5) * mix(0.1, 0.14, far) + (n1 - 0.5) * mix(0.05, 0.08, far)) * uGrLook.z;
    col *= mix(vec3(1.0), mix(vec3(1.04, 1.0, 0.93), vec3(0.95, 1.0, 1.05), grNoise(gWP.xz / 140.0 + 9.0)), uGrLook.z);
    // altitude snow line (not on cliffs)
    if (uGrSnowLine.x > 0.0) {
      float hs = smoothstep(uGrSnowLine.x - uGrSnowLine.y, uGrSnowLine.x + uGrSnowLine.y, h + (n1 - 0.5) * uGrSnowLine.y * 1.4 - trSlope * 60.0);
      hs *= 1.0 - 0.85 * smoothstep(0.34, 0.5, trSlope + (n3 - 0.5) * 0.12);
      if (hs > 0.001) { vec2 w = grW(A.a, 0.5 + n4 * 0.3, hs, 0.3); col = mix(col, vec3(0.80, 0.83, 0.88) * (0.95 + 0.08 * n3), w.y); rg = mix(rg, 0.78, w.y); nw = normalize(mix(nw, nG, w.y * 0.7)); }
    }
    // rain: darker, glossier ground; puddles collect in hollows (low painted height)
    float wet = uGrLook.x;
    float refl = 0.0;
    if (wet > 0.01) {
      float snowy = smoothstep(0.45, 0.65, grLuma(col));
      float up = clamp(nG.y * 1.4 - 0.4, 0.0, 1.0);
      col *= 1.0 - 0.34 * wet * up * (1.0 - snowy);
      rg = mix(rg, rg * 0.45, wet * (1.0 - snowy));
      float pud = grSm(n3 * 0.6 + (1.0 - n1) * 0.25 - trSlope * 3.0 + wet * 0.12 + (0.5 - A.a) * 0.3, 0.84, 0.03) * wet * (1.0 - snowy);
      if (pud > 0.001) { col = mix(col, col * 0.4, pud); rg = mix(rg, 0.05, pud); nw = normalize(mix(nw, vec3(0.0, 1.0, 0.0), pud)); refl = pud * 0.8; }
    }
    // snow cover (weather): upward faces, hollows first
    if (uGrLook.y > 0.01) {
      float sc = grSm(nG.y + (n3 - 0.5) * 0.16 + uGrLook.y * 0.4 + (0.5 - A.a) * 0.15, 1.2, 0.05);
      if (sc > 0.001) { col = mix(col, vec3(0.82, 0.85, 0.9), sc); rg = mix(rg, 0.8, sc); nw = normalize(mix(nw, nG, sc)); refl *= 1.0 - sc; }
    }
    // specular anti-aliasing: widen the roughness by the normal's screen-space variance (no glints sparkling far away)
    vec3 dnx = dFdx(nw), dny = dFdy(nw);
    float kr = min(0.5 * (dot(dnx, dnx) + dot(dny, dny)), 0.25);
    rg = sqrt(clamp(rg * rg + kr, 0.0, 1.0));
    albedo = col; rough = clamp(rg, 0.04, 1.0); metal = 0.0; ao = clamp(occ, 0.0, 1.0); N = nw;
    if (refl > 0.001) emissive += uGrSky * grReflect(N, V, refl);
");
        return new SurfaceHook(key)
        {
            Uniforms = Uniforms,
            FragmentHelpers = TerrainGlsl.Library + Helpers,
            Fragment = sb.ToString(),
        };
    }

    /// <summary>Bind the layer arrays and the look's uniforms on the terrain material.</summary>
    public static void Bind(Material m, TerrainLayers layers, GroundLook look)
    {
        m.Set("uGrAlb", layers.Albedo).Set("uGrSurf", layers.Surface);
        Push(m, look);
    }
    /// <summary>Per frame (allocation-free): the look's live values.</summary>
    public static void Push(Material m, GroundLook look)
    {
        m.Set("uGrLook", new Vector4(look.Wetness, look.Snow, look.Macro, look.DetailDistance));
        m.Set("uGrSnowLine", new Vector4(look.SnowLine, look.SnowLineSoft, 0, 0));
        m.Set("uGrSky", look.Sky);
    }
}
