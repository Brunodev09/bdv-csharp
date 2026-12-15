using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using BdvEngine.Rhi;
using Silk.NET.OpenGL;

namespace BdvEngine;

// ─────────────────────────────────────────────────────────────────────────────────────────────────────────────────────
// [wyrdmark-post] Baked colour grading (docs/native/postfx2.md §5). UE4-style: the whole HDR → display transform — white
// balance, the tone curve (+ a soft toe and a hue-preserving shoulder), the display encode, lift / gamma / gain, split
// toning, hue-selective greens, contrast, fog-lifted shadows, a black crush, saturation — and any number of authored 3D
// LUTs blended by weight (per biome / weather) is baked into ONE 32³ texture indexed by log2 of the exposed HDR colour,
// by one compute dispatch whenever a parameter changed (a few µs). The post chain then grades a pixel with ONE texture
// fetch, fused with the bloom composite, the exposure and the game's own effects in the same full-screen pass.
// ─────────────────────────────────────────────────────────────────────────────────────────────────────────────────────

/// <summary>[wyrdmark-post] An authored 3D colour LUT (display → display): a <c>.cube</c> file, a strip image or code.</summary>
public sealed class Lut3D : IDisposable
{
    public string Name
    {
        get;
    }
    public int Size
    {
        get;
    }
    /// <summary>The volume (sampler3D, RGBA float, linear, clamped). Indexed by the display-referred colour (0..1).</summary>
    public Texture Texture
    {
        get;
    }

    private Lut3D(string name, int size, Texture t)
    {
        Name = name;
        Size = size;
        Texture = t;
    }

    /// <summary>A LUT from RGB triples (r fastest, then g, then b — the .cube order), values 0..1.</summary>
    public static unsafe Lut3D FromData(string name, int size, ReadOnlySpan<Vector3> rgb)
    {
        if (rgb.Length != size * size * size)
            throw new ArgumentException($"Lut3D '{name}': {rgb.Length} entries, need {size}³");
        var data = new float[size * size * size * 4];
        for (int i = 0; i < rgb.Length; i++)
        {
            data[i * 4] = rgb[i].X;
            data[i * 4 + 1] = rgb[i].Y;
            data[i * 4 + 2] = rgb[i].Z;
            data[i * 4 + 3] = 1;
        }
        Texture t;
        fixed (float* p = data)
            t = Texture.Create3D("__lut_" + name, size, size, size, TextureFormat.RGBA, TexelType.Float, p,
                                 new TextureOptions { Smooth = true, Mipmaps = false, Anisotropy = 1, Wrap = TextureWrap.Clamp, WrapT = TextureWrap.Clamp, WrapR = TextureWrap.Clamp }, register: false);
        return new Lut3D(name, size, t);
    }

    /// <summary>An Adobe / Resolve <c>.cube</c> 3D LUT (LUT_3D_SIZE, optional DOMAIN_MIN / DOMAIN_MAX).</summary>
    public static Lut3D FromCube(string path) => ParseCube(Path.GetFileNameWithoutExtension(path), File.ReadAllText(path));

    public static Lut3D ParseCube(string name, string text)
    {
        int size = 0;
        var vals = new List<Vector3>();
        var lo = Vector3.Zero;
        var hi = Vector3.One;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == '#')
                continue;
            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts[0] == "LUT_3D_SIZE")
            {
                size = int.Parse(parts[1], CultureInfo.InvariantCulture);
                continue;
            }
            if (parts[0] == "DOMAIN_MIN")
            {
                lo = V(parts, 1);
                continue;
            }
            if (parts[0] == "DOMAIN_MAX")
            {
                hi = V(parts, 1);
                continue;
            }
            if (char.IsLetter(parts[0][0]))
                continue;   // TITLE, LUT_1D_SIZE, …
            if (parts.Length >= 3)
                vals.Add(V(parts, 0));
        }
        if (size < 2 || vals.Count != size * size * size)
            throw new FormatException($"cube LUT '{name}': size {size}, {vals.Count} entries");
        if (lo != Vector3.Zero || hi != Vector3.One)
            for (int i = 0; i < vals.Count; i++)
                vals[i] = (vals[i] - lo) / (hi - lo);
        return FromData(name, size, CollectionsMarshal.AsSpan(vals));
        static Vector3 V(string[] p, int i) => new(float.Parse(p[i], CultureInfo.InvariantCulture), float.Parse(p[i + 1], CultureInfo.InvariantCulture), float.Parse(p[i + 2], CultureInfo.InvariantCulture));
    }

    /// <summary>A LUT computed in C# (display → display), e.g. a creative look ported from a game's grade.</summary>
    public static Lut3D FromFunction(string name, int size, Func<Vector3, Vector3> f)
    {
        var v = new Vector3[size * size * size];
        for (int b = 0; b < size; b++)
        for (int g = 0; g < size; g++)
        for (int r = 0; r < size; r++)
            v[r + size * (g + size * b)] = f(new Vector3(r, g, b) / (size - 1));
        return FromData(name, size, v);
    }

    /// <summary>The identity (a neutral layer).</summary>
    public static Lut3D Identity(int size = 16) => FromFunction("identity" + size, size, c => c);

    public void Dispose() => Texture.Dispose();
}

/// <summary>[wyrdmark-post] One authored LUT of a <see cref="ColorGradingLut"/> and its weight (0 = off, 1 = full).</summary>
public sealed class LutLayer
{
    public Lut3D Lut;
    [Range(0f, 1f)] public float Weight;
    public LutLayer(Lut3D lut, float weight = 1f)
    {
        Lut = lut;
        Weight = weight;
    }
}

/// <summary>
/// [wyrdmark-post] The HDR → display transform baked into a 3D LUT (one texture fetch per pixel, fused into the post pass).
/// Place it where a <see cref="ToneMapEffect"/> would go (after the bloom and the exposure); its output is display-referred.
/// <code>
/// var grade = rp.Post.Add(new ColorGradingLut { Curve = TonemapMode.AcesFilmic, Exposure = 1.08f, Toe = 0.28f, HuePreserve = 0.42f });
/// grade.ShadowTint = new(0.9f, 0.97f, 1.1f); grade.HighlightTint = new(1.04f, 1.01f, 0.95f);    // per frame: biome look
/// grade.Layers.Add(new LutLayer(Lut3D.FromCube("luts/storm.cube"), weight: stormAmount));       // weather LUT blend
/// </code>
/// Every field is a per-frame value: the LUT is re-baked (one 32³ compute dispatch) only on frames where something changed.
/// <see cref="CustomGrade"/> replaces the built-in function with your own GLSL <c>vec3 bdvGrade(vec3 hdr)</c>.
/// </summary>
public sealed class ColorGradingLut : PostEffect
{
    public ColorGradingLut() : base("grade.lut") { }

    // ── HDR (before the curve) ──
    [Range(0.05f, 8f)] public float Exposure = 1f;
    /// <summary>White balance (WYRDMARK GU temperature / tint: r·(1 + 0.1 T), g·(1 − 0.05 t), b·(1 − 0.1 T)).</summary>
    [Range(-2f, 2f)] public float Temperature, Tint;
    public TonemapMode Curve = TonemapMode.AcesFilmic;
    /// <summary>Soft linear toe added under the curve: + Toe·c·exp(−25c) (keeps dusk / moonlit shadows readable).</summary>
    [Range(0f, 1f)] public float Toe;
    /// <summary>Blend toward a hue-preserving (luminance-only) curve in the highlights (fires stay orange; WYRDMARK 0.42).</summary>
    [Range(0f, 1f)] public float HuePreserve;
    /// <summary>Encode with the sRGB transfer function (false: leave linear).</summary>
    public bool Srgb = true;

    // ── display-referred grade (after the encode) ──
    public Vector3 Lift = Vector3.Zero, Gamma = Vector3.One, Gain = Vector3.One;
    /// <summary>Split toning: shadow / highlight multipliers across luminance 0.08 … 0.7 (blues protected by <see cref="BlueProtect"/>).</summary>
    public Vector3 ShadowTint = Vector3.One, HighlightTint = Vector3.One;
    [Range(0f, 1f)] public float BlueProtect = 0.75f;
    /// <summary>Hue-selective greens: saturation multiplier and a shift toward gold (+) or teal (−).</summary>
    [Range(0f, 3f)] public float GreenSaturation = 1f;
    [Range(-1f, 1f)] public float GreenShift;
    /// <summary>Look saturation / contrast (around 0.45, display space).</summary>
    [Range(0f, 3f)] public float LookSaturation = 1f, LookContrast = 1f;
    /// <summary>Fog-lifted shadows: linear colour × amount added to the darks (WYRDMARK uLiftCol).</summary>
    public Vector3 FogLift = Vector3.Zero;
    /// <summary>Black crush (deep night blacks): c = max(c − k, 0) / (1 − k).</summary>
    [Range(0f, 0.2f)] public float Crush;
    /// <summary>Final saturation / contrast (around 0.5) and a desaturation (death, grey-out).</summary>
    [Range(0f, 3f)] public float Saturation = 1f, Contrast = 1f;
    [Range(0f, 1f)] public float Desaturate;

    /// <summary>Set every grade parameter to the blend of two looks (biome edges, weather; the curve and the layers are
    /// this effect's own). Allocation-free; the LUT re-bakes only when the result changed.</summary>
    public void Blend(ColorGradingLut a, ColorGradingLut b, float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        static float L(float x, float y, float t) => x + (y - x) * t;
        Exposure = L(a.Exposure, b.Exposure, t);
        Temperature = L(a.Temperature, b.Temperature, t);
        Tint = L(a.Tint, b.Tint, t);
        Toe = L(a.Toe, b.Toe, t);
        HuePreserve = L(a.HuePreserve, b.HuePreserve, t);
        Lift = Vector3.Lerp(a.Lift, b.Lift, t);
        Gamma = Vector3.Lerp(a.Gamma, b.Gamma, t);
        Gain = Vector3.Lerp(a.Gain, b.Gain, t);
        ShadowTint = Vector3.Lerp(a.ShadowTint, b.ShadowTint, t);
        HighlightTint = Vector3.Lerp(a.HighlightTint, b.HighlightTint, t);
        BlueProtect = L(a.BlueProtect, b.BlueProtect, t);
        GreenSaturation = L(a.GreenSaturation, b.GreenSaturation, t);
        GreenShift = L(a.GreenShift, b.GreenShift, t);
        LookSaturation = L(a.LookSaturation, b.LookSaturation, t);
        LookContrast = L(a.LookContrast, b.LookContrast, t);
        FogLift = Vector3.Lerp(a.FogLift, b.FogLift, t);
        Crush = L(a.Crush, b.Crush, t);
        Saturation = L(a.Saturation, b.Saturation, t);
        Contrast = L(a.Contrast, b.Contrast, t);
        Desaturate = L(a.Desaturate, b.Desaturate, t);
    }

    /// <summary>Authored LUTs applied in order after the grade, each mixed in by its weight.</summary>
    public List<LutLayer> Layers { get; } = new();
    /// <summary>Your own <c>vec3 bdvGrade(vec3 hdr)</c> (HDR after exposure → display); the built-in parameters stay readable
    /// as <c>gExposure gTone gLift gGamma gGain gShadow gHigh gGreens gLiftCol gFinal</c>, yours through <see cref="Set"/> as
    /// <c>gUser[i]</c>. Null = the built-in grade.</summary>
    public string? CustomGrade
    {
        get => _custom; set
        {
            if (_custom == value)
                return;
            _custom = value;
            _bake?.Rebuild();
        }
    }
    private string? _custom;
    private readonly Vector4[] _user = new Vector4[8];
    /// <summary>A custom grade's parameter <c>gUser[index]</c>.</summary>
    public void Set(int index, Vector4 v) => _user[index] = v;

    /// <summary>Edge of the LUT (32 = UE4's default; 16 – 64).</summary>
    [Range(16, 64)] public int Size = 32;
    /// <summary>Log2 range of the exposed HDR input the LUT covers (EV): black … ~64 by default.</summary>
    public float MinEv = -12f, MaxEv = 6f;
    /// <summary>Dither the display output by ±½ of an 8-bit step (no banding in fog gradients).</summary>
    public bool Dither = true;

    /// <summary>The baked LUT (sampler3D) — for a game's own shaders (a UI preview, a minimap in the same look).</summary>
    public Texture? Baked => _bake?.Texture;
    /// <summary>Times the LUT was baked (stats / gate).</summary>
    public int Bakes => _bake?.Count ?? 0;

    public override EffectStage Stage => EffectStage.Color;
    protected internal override bool OutputsDisplay => Srgb;
    public override bool IsProducer => true;
    public override bool ReadsScene => true;
    protected internal override int Variant => Dither ? 1 : 0;
    protected internal override string Glsl => @"
uniform sampler3D $lut; uniform vec4 $enc;   // x 1/(maxEv-minEv), y -minEv/(maxEv-minEv), z texel scale, w dither
vec3 $apply(vec3 c, vec2 uv) {
    vec3 l = clamp(log2(max(c, vec3(1e-7))) * $enc.x + $enc.y, 0.0, 1.0);
    vec3 o = textureLod($lut, l * $enc.z + 0.5 * (1.0 - $enc.z), 0.0).rgb;
    if ($enc.w > 0.0) o += (fract(52.9829189 * fract(dot(gl_FragCoord.xy, vec2(0.06711056, 0.00583715)))) - 0.5) / 255.0;
    return o;
}";

    private LutBaker? _bake;
    internal Vector4[] Params = new Vector4[12];
    private readonly Vector4[] _last = new Vector4[12 + 8 + 4];
    private bool _dirty = true;

    private RgLambdaPass MakePass() => new("grade.lut.bake", ComputeProgram.Supported ? RgPassKind.Compute : RgPassKind.Raster) { OnSetup = b => b.SideEffect(), OnExecute = _ => _bake!.Run(this) };

    protected internal override void Produce(PostContext ctx, RgTexture input)
    {
        Pack();
        if (_bake == null || _bake.Size != Math.Clamp(Size, 8, 64))
        {
            _bake?.Dispose();
            _bake = new LutBaker(Math.Clamp(Size, 8, 64));
            _dirty = true;
        }
        if (!_dirty && _bake.Valid)
            return;
        _dirty = false;
        ctx.RenderGraph.Add(_passObj ??= MakePass());
    }
    private RgLambdaPass? _passObj;

    /// <summary>Fill <see cref="Params"/> and detect a change (allocation-free).</summary>
    private void Pack()
    {
        var p = Params;
        p[0] = new Vector4(Exposure, Temperature, Tint, (float)Curve);
        p[1] = new Vector4(Toe, HuePreserve, Srgb ? 1 : 0, 0);
        p[2] = new Vector4(Lift, 0);
        p[3] = new Vector4(Gamma, 0);
        p[4] = new Vector4(Gain, 0);
        p[5] = new Vector4(ShadowTint, BlueProtect);
        p[6] = new Vector4(HighlightTint, 0);
        p[7] = new Vector4(GreenSaturation, GreenShift, LookSaturation, LookContrast);
        p[8] = new Vector4(FogLift, Crush);
        p[9] = new Vector4(Saturation, Contrast, Desaturate, 0);
        p[10] = new Vector4(MinEv, MaxEv, 0, 0);
        Vector4 lw = Vector4.Zero;
        for (int i = 0; i < Math.Min(4, Layers.Count); i++)
            lw[i] = Layers[i].Weight;
        p[11] = lw;
        bool changed = false;
        for (int i = 0; i < 12; i++)
        if (_last[i] != p[i])
        {
            _last[i] = p[i];
            changed = true;
        }
        for (int i = 0; i < 8; i++)
        if (_last[12 + i] != _user[i])
        {
            _last[12 + i] = _user[i];
            changed = true;
        }
        for (int i = 0; i < 4; i++)
        {
            var t = i < Layers.Count ? Layers[i].Lut.Texture : null;
            float id = t == null ? 0 : t.GlHandle;
            if (_last[20 + i].X != id)
            {
                _last[20 + i].X = id;
                changed = true;
            }
        }
        _dirty |= changed;
    }

    internal Vector4[] User => _user;
    internal string? Custom => _custom;

    protected internal override void Bind(EffectBinder b)
    {
        float range = MathF.Max(1f, MaxEv - MinEv);
        int n = _bake?.Size ?? 32;
        b.Texture("lut", _bake?.Texture);
        b.Set("enc", new Vector4(1f / range, -MinEv / range, (n - 1f) / n, Dither && Srgb ? 1 : 0));
    }

    /// <summary>The built-in grade (GLSL, compute and fragment): every step of WYRDMARK's final pass that is a pure function
    /// of the pixel — exposure, white balance, the curve with toe and hue preservation, encode, lift / gamma / gain, split
    /// tone, greens, look saturation / contrast, fog lift, crush, saturation, contrast.</summary>
    internal const string BuiltinGrade = @"
float gLuma(vec3 c) { return dot(c, vec3(0.2126, 0.7152, 0.0722)); }
vec3 gRrtOdt(vec3 v) { vec3 a = v * (v + 0.0245786) - 0.000090537; vec3 b = v * (0.983729 * v + 0.4329510) + 0.238081; return a / b; }
vec3 gAcesHill(vec3 c) {
    const mat3 IN = mat3(0.59719, 0.07600, 0.02840, 0.35458, 0.90834, 0.13383, 0.04823, 0.01566, 0.83777);
    const mat3 OUT = mat3(1.60475, -0.10208, -0.00327, -0.53108, 1.10813, -0.07276, -0.07367, -0.00605, 1.07602);
    return clamp(OUT * gRrtOdt(IN * c), 0.0, 1.0);
}
vec3 gAgx(vec3 color) {
    const mat3 toRec2020 = mat3(vec3(0.6274, 0.0691, 0.0164), vec3(0.3293, 0.9195, 0.0880), vec3(0.0433, 0.0113, 0.8956));
    const mat3 fromRec2020 = mat3(vec3(1.6605, -0.1246, -0.0182), vec3(-0.5876, 1.1329, -0.1006), vec3(-0.0728, -0.0083, 1.1187));
    const mat3 inset = mat3(vec3(0.856627153315983, 0.137318972929847, 0.11189821299995), vec3(0.0951212405381588, 0.761241990602591, 0.0767994186031903), vec3(0.0482516061458583, 0.101439036467562, 0.811302368396859));
    const mat3 outset = mat3(vec3(1.1271005818144368, -0.1413297634984383, -0.14132976349843826), vec3(-0.11060664309660323, 1.157823702216272, -0.11060664309660294), vec3(-0.016493938717834573, -0.016493938717834257, 1.2519364065950405));
    color = inset * (toRec2020 * color);
    color = clamp((log2(max(color, 1e-10)) + 12.47393) / 16.5, 0.0, 1.0);
    vec3 x2 = color * color; vec3 x4 = x2 * x2;
    color = 15.5 * x4 * x2 - 40.14 * x4 * color + 31.96 * x4 - 6.868 * x2 * color + 0.4298 * x2 + 0.1191 * color - 0.00232;
    color = outset * color;
    color = pow(max(vec3(0.0), color), vec3(2.2));
    return clamp(fromRec2020 * color, 0.0, 1.0);
}
vec3 gNeutral(vec3 color) {
    float x = min(color.r, min(color.g, color.b));
    float offset = x < 0.08 ? x - 6.25 * x * x : 0.04;
    color -= offset;
    float peak = max(color.r, max(color.g, color.b));
    if (peak < 0.76) return color;
    float d = 0.24;
    float newPeak = 1.0 - d * d / (peak + d - 0.76);
    color *= newPeak / peak;
    return mix(color, vec3(newPeak), 1.0 - 1.0 / (0.15 * (peak - newPeak) + 1.0));
}
vec3 gCurve(vec3 c, int mode) {
    if (mode == 1) return clamp(c / (vec3(1.0) + c), 0.0, 1.0);                                           // Reinhard
    if (mode == 2) return clamp((c * (2.51 * c + 0.03)) / (c * (2.43 * c + 0.59) + 0.14), 0.0, 1.0);    // ACES (Narkowicz)
    if (mode == 3) return gAcesHill(c / 0.6);                                                             // ACES filmic (three)
    if (mode == 4) return gNeutral(c);
    if (mode == 5) return gAgx(c);
    if (mode == 6) { c = max(vec3(0.0), c - 0.004); return pow((c * (6.2 * c + 0.5)) / (c * (6.2 * c + 1.7) + 0.06), vec3(2.2)); }
    if (mode == 7) return gAcesHill(c);
    return c;
}
vec3 gToSrgb(vec3 c) { c = max(c, 0.0); return mix(c * 12.92, 1.055 * pow(c, vec3(1.0 / 2.4)) - 0.055, step(0.0031308, c)); }
vec3 bdvBuiltinGrade(vec3 c) {
    c *= gExposure.x;
    c *= vec3(1.0 + gExposure.y * 0.10, 1.0 - gExposure.z * 0.05, 1.0 - gExposure.y * 0.10);
    int mode = int(gExposure.w + 0.5);
    if (mode == 3) { c /= 0.6; mode = 7; }   // ACES filmic = the Hill fit after three's ÷0.6: the toe and the hue-preserving blend see the curve's own input
    vec3 a = gCurve(c, mode);
    if (gTone.x > 0.0) a += gTone.x * c * exp(-c * 25.0);
    if (gTone.y > 0.0 && mode != 0) {
        float L = gLuma(c);
        float La = dot(gCurve(vec3(L), mode), vec3(0.3333));
        vec3 h = c * (La / max(L, 1e-5));
        float mx = max(h.r, max(h.g, h.b)); if (mx > 1.0) h = mix(h / mx, vec3(1.0), clamp((mx - 1.0) * 0.25, 0.0, 1.0));
        a = mix(a, h, gTone.y * smoothstep(0.15, 1.2, La));
    }
    c = a;
    if (gTone.z > 0.5) c = gToSrgb(c);
    c = pow(max(c * gGain.rgb + gLift.rgb * (1.0 - c), 0.0), 1.0 / max(gGamma.rgb, vec3(0.01)));
    float l = gLuma(c);
    float blu = clamp((c.b - max(c.r, c.g)) * 4.0, 0.0, 1.0);
    c *= mix(mix(gShadow.rgb, gHigh.rgb, smoothstep(0.08, 0.7, l)), vec3(1.0), blu * gShadow.w);
    float gr = clamp((c.g - max(c.r, c.b)) * 5.0, 0.0, 1.0);
    float lg = gLuma(c);
    c = mix(vec3(lg), c, 1.0 + (gGreens.x - 1.0) * gr);
    c.r += gr * gGreens.y * c.g * 0.35; c.b -= gr * gGreens.y * c.b * 0.25;
    c = (c - 0.45) * gGreens.w + 0.45;
    c = c + (gTone.z > 0.5 ? gToSrgb(gLiftCol.rgb) : gLiftCol.rgb) * (1.0 - c) * (1.0 - smoothstep(0.0, 0.5, gLuma(c)));
    c = max(c - gLiftCol.w, 0.0) / (1.0 - gLiftCol.w);
    l = gLuma(c);
    c = mix(vec3(l), c, gFinal.x * gGreens.z * (1.0 - gFinal.z));
    c = (c - 0.5) * gFinal.y + 0.5;
    return clamp(c, 0.0, 1.0);
}
";
}

/// <summary>[wyrdmark-post] Bakes a <see cref="ColorGradingLut"/> into its 3D texture (compute on WebGPU, slices on GL).</summary>
internal sealed class LutBaker : IDisposable
{
    public readonly int Size;
    public Texture Texture
    {
        get;
    }
    public int Count;
    public bool Valid;
    private ComputeProgram? _prog;
    private FullscreenShader? _frag;
    private uint _fbo;
    private bool _rebuild = true;
    private readonly ComputeUniforms<Block> _ubo = new("grade.lut.params");
    private readonly BindGroupEntry[] _e = new BindGroupEntry[7];
    private static Lut3D? _ident;
    private readonly Texture?[] _luts = new Texture?[4];
    private static readonly string[] LutNames = { "lut0", "lut1", "lut2", "lut3" };

    [StructLayout(LayoutKind.Sequential)]
    private struct Block
    {
        public FroxelFog.V16 G;     // 12 params + 4 spare
        public V8 User;
        public Vector4 Lut;          // weights
        public Vector4 Enc;          // size, minEv, maxEv, -
    }
    [System.Runtime.CompilerServices.InlineArray(8)]
    private struct V8
    {
        private Vector4 _e;
    }

    public LutBaker(int size)
    {
        Size = size;
        Texture = PostTex.Volume("grade.lut", size, size, size);
    }
    public void Rebuild() => _rebuild = true;

    private const string Names = @"
#define gExposure gP[0]
#define gTone gP[1]
#define gLift gP[2]
#define gGamma gP[3]
#define gGain gP[4]
#define gShadow gP[5]
#define gHigh gP[6]
#define gGreens gP[7]
#define gLiftCol gP[8]
#define gFinal gP[9]
";

    private static string Body(string? custom) => ColorGradingLut.BuiltinGrade + (custom ?? "vec3 bdvGrade(vec3 hdr) { return bdvBuiltinGrade(hdr); }") + @"
vec3 bdvBakeTexel(vec3 u) {
    vec3 hdr = exp2(mix(vec3(gEnc.y), vec3(gEnc.z), u));
    vec3 o = bdvGrade(hdr);
    if (gLutW.x > 0.0) o = mix(o, LUT0(clamp(o, 0.0, 1.0)), gLutW.x);
    if (gLutW.y > 0.0) o = mix(o, LUT1(clamp(o, 0.0, 1.0)), gLutW.y);
    if (gLutW.z > 0.0) o = mix(o, LUT2(clamp(o, 0.0, 1.0)), gLutW.z);
    if (gLutW.w > 0.0) o = mix(o, LUT3(clamp(o, 0.0, 1.0)), gLutW.w);
    return o;
}";

    private string ComputeSrc(string? custom) => "#version 450\nlayout(local_size_x = 4, local_size_y = 4, local_size_z = 4) in;\n" + @"
layout(set = 0, binding = 0, rgba16f) uniform writeonly image3D outLut;
layout(set = 0, binding = 1) uniform texture3D lut0;
layout(set = 0, binding = 2) uniform texture3D lut1;
layout(set = 0, binding = 3) uniform texture3D lut2;
layout(set = 0, binding = 4) uniform texture3D lut3;
layout(set = 0, binding = 5) uniform sampler linClamp;
layout(std140, set = 0, binding = 6) uniform GradeP { vec4 gP[16]; vec4 gUser[8]; vec4 gLutW; vec4 gEnc; };
#define LUT0(c) textureLod(sampler3D(lut0, linClamp), c, 0.0).rgb
#define LUT1(c) textureLod(sampler3D(lut1, linClamp), c, 0.0).rgb
#define LUT2(c) textureLod(sampler3D(lut2, linClamp), c, 0.0).rgb
#define LUT3(c) textureLod(sampler3D(lut3, linClamp), c, 0.0).rgb
" + Names + Body(custom) + @"
void main() {
    ivec3 id = ivec3(gl_GlobalInvocationID);
    int n = int(gEnc.x);
    if (any(greaterThanEqual(id, ivec3(n)))) return;
    imageStore(outLut, id, vec4(bdvBakeTexel(vec3(id) / float(n - 1)), 1.0));
}";

    private string FragSrc(string? custom) => @"
uniform vec4 gP[16]; uniform vec4 gUser[8]; uniform vec4 gLutW; uniform vec4 gEnc; uniform float u_z;
uniform sampler3D lut0, lut1, lut2, lut3;
out vec4 fragColor;
#define LUT0(c) textureLod(lut0, c, 0.0).rgb
#define LUT1(c) textureLod(lut1, c, 0.0).rgb
#define LUT2(c) textureLod(lut2, c, 0.0).rgb
#define LUT3(c) textureLod(lut3, c, 0.0).rgb
" + Names + Body(custom) + @"
void main() {
    float n = gEnc.x;
    fragColor = vec4(bdvBakeTexel(vec3(floor(gl_FragCoord.xy), u_z) / (n - 1.0)), 1.0);
}";

    public void Run(ColorGradingLut g)
    {
        _ident ??= Lut3D.Identity(2);
        var blk = new Block();
        for (int i = 0; i < 12; i++)
            blk.G[i] = g.Params[i];
        for (int i = 0; i < 8; i++)
            blk.User[i] = g.User[i];
        blk.Lut = g.Params[11];
        blk.Enc = new Vector4(Size, g.MinEv, g.MaxEv, 0);
        var luts = _luts;
        for (int i = 0; i < 4; i++)
            luts[i] = i < g.Layers.Count ? g.Layers[i].Lut.Texture : _ident.Texture;
        if (ComputeProgram.Supported && RunCompute(g, blk, luts))
        {
            Count++;
            Valid = true;
            return;
        }
        RunFragment(g, blk, luts);
        Count++;
        Valid = true;
    }

    private bool RunCompute(ColorGradingLut g, in Block blk, Texture?[] luts)
    {
        if (_rebuild || _prog == null)
        {
            _prog?.Dispose();
            _prog = new ComputeProgram("grade.lut", ComputeSrc(g.Custom), PostTex.Image(0, GpuFormat.Rgba16Float, TextureDimension.D3),
                PostTex.Tex3D(1), PostTex.Tex3D(2), PostTex.Tex3D(3), PostTex.Tex3D(4), PostTex.Samp(5), PostTex.Ubo(6));
            _frag?.Dispose();
            _frag = null;
            _rebuild = false;
        }
        if (!_prog.Ok)
            return false;
        var rhi = Gfx.Rhi!;
        var o = rhi.TextureOf(Texture.GlHandle);
        if (o == null)
            return false;
        _ubo.Upload(in blk);
        _e[0] = BindGroupEntry.Tex(0, o.View);
        for (int i = 0; i < 4; i++)
        {
            var t = rhi.TextureOf(luts[i]!.GlHandle);
            if (t == null)
                return false;
            _e[1 + i] = BindGroupEntry.Tex(1 + i, t.View);
            rhi.MarkTextureUsed(luts[i]!.GlHandle);
        }
        _e[5] = BindGroupEntry.Samp(5, PostTex.LinearClamp);
        _e[6] = BindGroupEntry.Buf(6, _ubo.Buffer);
        var grp = _prog.Group(_e);
        rhi.MarkTextureUsed(Texture.GlHandle);
        var cp = rhi.BeginComputePass("grade.lut.bake");
        cp.SetPipeline(_prog.Pipeline);
        cp.SetBindGroup(0, grp);
        cp.Dispatch((Size + 3) / 4, (Size + 3) / 4, (Size + 3) / 4);
        cp.End();
        return true;
    }

    private unsafe void RunFragment(ColorGradingLut g, Block blk, Texture?[] luts)
    {
        var gl = Gfx.Ctx;
        if (_rebuild || _frag == null)
        {
            _frag?.Dispose();
            _frag = new FullscreenShader("grade_lut_bake", FragSrc(g.Custom));
            _rebuild = false;
        }
        var saved = PassState.Save(gl);
        saved.DisableForPasses(gl);
        if (_fbo == 0)
            _fbo = gl.GenFramebuffer();
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, _fbo);
        gl.Viewport(0, 0, (uint)Size, (uint)Size);
        var s = _frag;
        s.Use();
        float* p = (float*)&blk;
        s.SetUniformFloats(s.UniformIfPresent("gP[0]"), p, 4, 16);
        s.SetUniformFloats(s.UniformIfPresent("gUser[0]"), p + 64, 4, 8);
        s.SetUniform(s.UniformIfPresent("gLutW"), blk.Lut);
        s.SetUniform(s.UniformIfPresent("gEnc"), blk.Enc);
        for (int i = 0; i < 4; i++)
        {
            gl.ActiveTexture(Silk.NET.OpenGL.TextureUnit.Texture0 + i);
            gl.BindTexture(TextureTarget.Texture3D, luts[i]!.GlHandle);
            s.SetUniform(s.UniformIfPresent(LutNames[i]), i);
        }
        var lz = s.UniformIfPresent("u_z");
        for (int z = 0; z < Size; z++)
        {
            gl.FramebufferTextureLayer(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0, Texture.GlHandle, 0, z);
            s.SetUniform(lz, (float)z);
            BloomFrag.Draw();
        }
        gl.BindVertexArray(0);
        gl.ActiveTexture(Silk.NET.OpenGL.TextureUnit.Texture0);
        saved.Restore(gl);
        FullscreenPass.ForgetBindings();
    }

    public void Dispose()
    {
        Texture.Dispose();
        _prog?.Dispose();
        _frag?.Dispose();
        _ubo.Dispose();
        if (_fbo != 0)
            Gfx.Ctx.DeleteFramebuffer(_fbo);
    }
}
