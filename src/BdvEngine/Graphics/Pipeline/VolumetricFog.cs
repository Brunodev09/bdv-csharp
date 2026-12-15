using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using BdvEngine.Rhi;
using Silk.NET.OpenGL;

namespace BdvEngine;

// ─────────────────────────────────────────────────────────────────────────────────────────────────────────────────────
// [wyrdmark-post] Froxel volumetric fog (docs/native/postfx2.md §1). Frostbite / UE4-style: a view-aligned grid of froxels
// (TileSize px × TileSize px × Slices, slices spaced by view depth^Exponent out to Range) is filled every frame by a compute
// pass — participating media (constant + exponential height fog broken up by drifting 3-D noise, a mist slab, aerial haze,
// exp² distance fog, local fog volumes that add or clear density, a shaft-only "air" medium) lit by an art-directed ambient
// (fog colour with a sun-side lobe), the sun / moon through the cascaded shadow maps (god rays through canopies) and the
// frame's point and spot lights — jittered per frame and blended with the reprojected previous frame (temporal
// reprojection), then integrated front to back into in-scatter + transmittance. EVERY surface shader applies it through
// the engine fog hook (applyFog → bdvVolumetricFog), so opaque, transparent and FX materials fog identically and a sky
// shader composites with bdvVolumetricFogSky. Beyond Range an analytic tail (the same media integrated in closed form)
// takes over seamlessly. WebGPU: two compute dispatches. OpenGL 4.1 (no compute): the same GLSL in fragment passes into
// the volume's slices.
// ─────────────────────────────────────────────────────────────────────────────────────────────────────────────────────

/// <summary>[wyrdmark-post] A local fog volume: adds density inside a sphere / box, or clears the fog (a lantern's bubble in
/// mist, the inside of a house). Up to 16 per frame (<see cref="VolumetricFogSettings.Volumes"/>).</summary>
public struct FogVolume
{
    public Vector3 Center;
    /// <summary>Sphere radius (x), or the box's half extents (<see cref="Box"/>).</summary>
    public Vector3 Size;
    public bool Box;
    /// <summary>Add mode: extra density (1/m) at the centre. Clear mode: how much of the local fog and mist is removed (0..1).</summary>
    public float Density;
    /// <summary>Clear the fog instead of adding to it.</summary>
    public bool Clear;
    /// <summary>Fraction of the size over which the edge fades (0 = hard, 0.35 ≈ WYRDMARK's lantern bubble).</summary>
    public float Softness;
    /// <summary>Noise on the edge (fraction of the size).</summary>
    public float EdgeNoise;
    /// <summary>[wyrdmark-fp-look] The volume's wall of MIST lit by a light inside it (WYRDMARK's Wisplantern bubble, TS post
    /// FOG_FS <c>uGlowCol · glow</c>): in-scatter radiance per unit of the (cleared) mist slab density, linear HDR; zero = off.
    /// Weight exp(−max(0, d − <see cref="GlowInner"/>) / <see cref="GlowFalloff"/>), d = the edge distance in fractions of the
    /// size (edge noise included). Only the mist (<see cref="VolumetricFogSettings.MistDensity"/>) glows — no point-light halo.</summary>
    public Vector3 Glow;
    public float GlowInner, GlowFalloff;
    public static FogVolume ClearSphere(Vector3 c, float radius, float softness = 0.35f, float noise = 0.27f) =>
        new()
        {
            Center = c,
            Size = new Vector3(radius),
            Density = 1,
            Clear = true,
            Softness = softness,
            EdgeNoise = noise
        };
    public static FogVolume AddSphere(Vector3 c, float radius, float density, float softness = 0.5f) =>
        new()
        {
            Center = c,
            Size = new Vector3(radius),
            Density = density,
            Softness = softness
        };
    public static FogVolume AddBox(Vector3 c, Vector3 halfExtents, float density, float softness = 0.3f) =>
        new()
        {
            Center = c,
            Size = halfExtents,
            Box = true,
            Density = density,
            Softness = softness
        };
}

/// <summary>
/// [wyrdmark-post] A <see cref="FogVolume"/> as a scene component: it follows its node (centre = the node's world position,
/// size × the node's scale) and is in the fog while the node is loaded and visible. The inspector edits its fields.
/// <code>lantern.AddComponent(new FogVolumeComponent { Clear = true, Radius = 14, Softness = 0.35f, EdgeNoise = 0.27f });</code>
/// </summary>
public sealed class FogVolumeComponent : BaseComponent
{
    public FogVolumeComponent() : base(new Data()) { }
    private sealed class Data : IComponentData
    {
        public string Name { get; set; } = "fogvolume"; public void SetFromJson(System.Text.Json.JsonElement json)
        {
        }
    }
    /// <summary>Sphere radius, or a box's half extents (<see cref="Box"/>), before the node's scale.</summary>
    public float Radius = 5f;
    public Vector3 HalfExtents = new(5f);
    public bool Box;
    /// <summary>Add: density (1/m) at the centre. Clear: how much of the local fog / mist goes (0..1).</summary>
    public float Density = 1f;
    public bool Clear = true;
    [Range(0f, 1f)] public float Softness = 0.35f;
    [Range(0f, 1f)] public float EdgeNoise = 0.27f;
    /// <summary>[wyrdmark-fp-look] <see cref="FogVolume.Glow"/> (the lit mist wall), its inner edge and falloff.</summary>
    public Vector3 Glow;
    public float GlowInner = 0.68f, GlowFalloff = 0.41f;

    internal static readonly List<FogVolumeComponent> Active = new();
    public override void Load()
    {
        if (!Active.Contains(this))
            Active.Add(this);
    }
    public override void Unload() => Active.Remove(this);

    internal FogVolume Volume()
    {
        var m = Owner.WorldMatrix;
        var sc = new Vector3(new Vector3(m.M11, m.M12, m.M13).Length(), new Vector3(m.M21, m.M22, m.M23).Length(), new Vector3(m.M31, m.M32, m.M33).Length());
        return new FogVolume
        {
            Center = m.Translation,
            Size = Box ? HalfExtents * sc : new Vector3(Radius * MathF.Max(sc.X, MathF.Max(sc.Y, sc.Z))),
            Box = Box,
            Density = Density,
            Clear = Clear,
            Softness = Softness,
            EdgeNoise = EdgeNoise,
            Glow = Glow,
            GlowInner = GlowInner,
            GlowFalloff = GlowFalloff
        };   // [wyrdmark-fp-look]
    }
}

/// <summary>
/// [wyrdmark-post] Froxel volumetric fog of a frame pipeline (<c>w.Environment.Pipeline.VolumetricFog</c>). Every field is
/// read each frame (animate them freely: biome blends, weather, the sun moving). Needs <see cref="RenderPipelineSettings.Enabled"/>.
/// <code>
/// var fog = w.Environment.Pipeline.VolumetricFog;
/// fog.Enabled = true;
/// fog.FogColor = new(0.55f, 0.62f, 0.70f); fog.FogSunColor = new(1.0f, 0.85f, 0.6f);
/// fog.HeightDensity = 0.02f; fog.HeightFalloff = 0.03f; fog.HeightBase = 0;    // exponential ground fog
/// fog.NoiseAmount = 0.6f;                                                         // wisps
/// fog.AirDensity = 0.011f;                                                        // light shafts through the canopy
/// fog.SunIntensity = 1.2f;                                                        // × env.Sun.Color through the CSM
/// fog.Volumes.Add(FogVolume.ClearSphere(lanternPos, 14));                          // per frame: a bubble in the mist
/// </code>
/// Shaders: every surface material fogs through <c>applyFog</c> automatically; a custom fog hook calls
/// <c>bdvVolumetricFog(color, worldPos)</c>; a sky shader <c>bdvVolumetricFogSky(color, viewDir)</c>; an additive effect
/// <c>color * bdvVolumetricTransmittance(worldPos)</c>.
/// </summary>
public sealed class VolumetricFogSettings
{
    public bool Enabled;

    // ── grid ──
    /// <summary>Screen pixels per froxel (8 = UE4's default, 12 / 16 for lower presets).</summary>
    [Range(4, 32)] public int TileSize = 8;
    /// <summary>Depth slices (64 / 96 / 128).</summary>
    [Range(16, 256)] public int Slices = 64;
    /// <summary>Distance the froxel grid covers (view depth, metres); the analytic tail continues beyond.</summary>
    [Range(10f, 2000f)] public float Range = 160f;
    /// <summary>Slice distribution: view depth = Range · (slice / Slices)^Exponent (2 = fine near the eye).</summary>
    [Range(1f, 4f)] public float Exponent = 2f;
    /// <summary>Temporal reprojection: weight of the new frame (0.05 – 0.2; 1 = off).</summary>
    [Range(0.02f, 1f)] public float TemporalBlend = 0.1f;

    // ── media ──
    /// <summary>Colour the fog takes (the ambient light it scatters, linear HDR): match it to the sky's horizon.</summary>
    public Vector3 FogColor = new(0.6f, 0.7f, 0.8f);
    /// <summary>Fog colour toward the sun (the sun-side lobe of the ambient).</summary>
    public Vector3 FogSunColor = new(1f, 0.85f, 0.6f);
    /// <summary>Weights of the two sun-side lobes of the fog colour: pow(μ, 8) and pow(μ, 48) (WYRDMARK: 0.5 / 0.4).</summary>
    public float SunLobe = 0.5f, SunLobeTight = 0.4f;
    /// <summary>Brightness gradient of the fog colour with the view direction (1 + k·clamp(3·dir.y)).</summary>
    public float HorizonGradient = 0.07f;
    /// <summary>Constant density everywhere (1/m).</summary>
    [Range(0f, 0.2f)] public float Density;
    /// <summary>Exponential height fog: density at <see cref="HeightBase"/> (1/m) and its falloff (1/m).</summary>
    [Range(0f, 0.5f)] public float HeightDensity = 0.01f;
    [Range(0f, 1f)] public float HeightFalloff = 0.03f;
    public float HeightBase;
    /// <summary>Distance fog: transmittance exp(−(σ·d)²) like three's FogExp2 (σ = this), as a medium that thickens with
    /// distance (so it fogs transparent surfaces and the sky consistently).</summary>
    [Range(0f, 0.01f)] public float DistanceDensity;
    /// <summary>Noise breakup of the height fog (ground wisps): 0 = smooth, 1 = WYRDMARK's wisps.</summary>
    [Range(0f, 1.5f)] public float NoiseAmount = 0.5f;
    /// <summary>Noise frequency per axis (1/m) and the wind that drifts it (m/s).</summary>
    public Vector3 NoiseScale = new(0.028f, 0.085f, 0.028f);
    public Vector3 Wind = new(0.6f, 0f, 0.3f);
    /// <summary>Mist slab: density (1/m) below <see cref="MistTop"/> (world y), soft over the given metres below / above.</summary>
    [Range(0f, 1f)] public float MistDensity;
    public float MistTop = 30f, MistSoftBelow = 9f, MistSoftAbove = 7f;
    /// <summary>Aerial haze: constant density (1/m) with its own colour (far hills flatten into painted layers).</summary>
    [Range(0f, 0.01f)] public float HazeDensity;
    public Vector3 HazeColor = new(0.62f, 0.72f, 0.86f);
    /// <summary>Local volumes this frame (cleared by the game each frame or kept; at most 16 are used, together with the
    /// scene's <see cref="FogVolumeComponent"/>s).</summary>
    public List<FogVolume> Volumes { get; } = new();

    // ── light ──
    /// <summary>The sun (or moon: whatever <c>env.Sun</c> is) in-scatter: × env.Sun.Color. 0 = no shafts.</summary>
    [Range(0f, 8f)] public float SunIntensity = 1f;
    /// <summary>Fraction of the fog's density that scatters the sun (the rest only scatters the ambient; WYRDMARK 0.07).</summary>
    [Range(0f, 1f)] public float SunScatter = 0.07f;
    /// <summary>"Air": a medium that only scatters the sun through the shadow maps (shafts without extra fog), density
    /// (1/m) at <see cref="AirBase"/> falling off upward.</summary>
    [Range(0f, 0.1f)] public float AirDensity = 0.0012f;
    public float AirFalloff = 0.03f, AirBase;
    /// <summary>Henyey-Greenstein anisotropy of the sun scattering (0.52: beams read looking toward the sun) and the isotropic
    /// floor + the HG gain (phase = floor + gain·HG(μ, g)).</summary>
    [Range(-0.9f, 0.95f)] public float Anisotropy = 0.52f;
    public float PhaseFloor = 0.08f, PhaseGain = 1.7f;
    /// <summary>Sun shadows in the fog (the cascaded shadow maps; off = an unshadowed glow).</summary>
    public bool Shadows = true;
    /// <summary>Point / spot light in-scatter multiplier (0 = off) and how many of the frame's lights (nearest first).</summary>
    [Range(0f, 8f)] public float LightScatter = 1f;
    [Range(0, 16)] public int MaxLights = 16;

    // ── sky ──
    /// <summary>bdvVolumetricFogSky: how much the analytic tail fogs the sky (WYRDMARK uSkyFog 0.65), the distance the sky is
    /// treated as (m) and the view elevation (dir.y) above which it stops.</summary>
    [Range(0f, 1f)] public float SkyFog = 0.65f;
    public float SkyDistance = 2600f, SkyHorizon = 0.45f;
    /// <summary>How much the froxel volume itself fogs sky pixels above the horizon band (1 = physical; 0 = the sky stays
    /// clear upward and the horizon band does the work).</summary>
    [Range(0f, 1f)] public float SkyVolume = 1f;

    /// <summary>Set every medium / light / sky field to the blend of two looks (biome edges, weather fades; the grid,
    /// <see cref="Volumes"/> and the debug fields are left alone). Allocation-free: keep one settings object per biome.</summary>
    public void Blend(VolumetricFogSettings a, VolumetricFogSettings b, float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        static float L(float x, float y, float t) => x + (y - x) * t;
        FogColor = Vector3.Lerp(a.FogColor, b.FogColor, t);
        FogSunColor = Vector3.Lerp(a.FogSunColor, b.FogSunColor, t);
        SunLobe = L(a.SunLobe, b.SunLobe, t);
        SunLobeTight = L(a.SunLobeTight, b.SunLobeTight, t);
        HorizonGradient = L(a.HorizonGradient, b.HorizonGradient, t);
        Density = L(a.Density, b.Density, t);
        HeightDensity = L(a.HeightDensity, b.HeightDensity, t);
        HeightFalloff = L(a.HeightFalloff, b.HeightFalloff, t);
        HeightBase = L(a.HeightBase, b.HeightBase, t);
        DistanceDensity = L(a.DistanceDensity, b.DistanceDensity, t);
        NoiseAmount = L(a.NoiseAmount, b.NoiseAmount, t);
        NoiseScale = Vector3.Lerp(a.NoiseScale, b.NoiseScale, t);
        Wind = Vector3.Lerp(a.Wind, b.Wind, t);
        MistDensity = L(a.MistDensity, b.MistDensity, t);
        MistTop = L(a.MistTop, b.MistTop, t);
        MistSoftBelow = L(a.MistSoftBelow, b.MistSoftBelow, t);
        MistSoftAbove = L(a.MistSoftAbove, b.MistSoftAbove, t);
        HazeDensity = L(a.HazeDensity, b.HazeDensity, t);
        HazeColor = Vector3.Lerp(a.HazeColor, b.HazeColor, t);
        SunIntensity = L(a.SunIntensity, b.SunIntensity, t);
        SunScatter = L(a.SunScatter, b.SunScatter, t);
        AirDensity = L(a.AirDensity, b.AirDensity, t);
        AirFalloff = L(a.AirFalloff, b.AirFalloff, t);
        AirBase = L(a.AirBase, b.AirBase, t);
        Anisotropy = L(a.Anisotropy, b.Anisotropy, t);
        PhaseFloor = L(a.PhaseFloor, b.PhaseFloor, t);
        PhaseGain = L(a.PhaseGain, b.PhaseGain, t);
        LightScatter = L(a.LightScatter, b.LightScatter, t);
        SkyFog = L(a.SkyFog, b.SkyFog, t);
        SkyDistance = L(a.SkyDistance, b.SkyDistance, t);
        SkyHorizon = L(a.SkyHorizon, b.SkyHorizon, t);
        SkyVolume = L(a.SkyVolume, b.SkyVolume, t);
    }

    /// <summary>0 off · 1 transmittance · 2 in-scatter (the debug view replaces the shaded colour).</summary>
    [Range(0, 2)] public int Debug;

    /// <summary>Measure the fog's GPU time (<see cref="GpuMs"/>; WebGPU pass timestamps, or a GL timer query when the
    /// pipeline's own per-pass timers are off).</summary>
    public bool GpuTiming;

    // ── [look2] sun shafts by ray march (WYRDMARK / TS post VOL_FS) ──
    /// <summary>[look2] The sun's in-scatter (the air + the fog's <see cref="SunScatter"/> share, shadowed through the cascades)
    /// ray-marched per pixel of a reduced-resolution target instead of stored in the froxels: crisp shafts through canopies at the
    /// froxel grid's cost or less (the froxels then skip their sun term and its shadow taps). Needs a
    /// <see cref="VolumetricSunEffect"/> in the post chain (it runs the march and adds the light) and compute (WebGPU); without
    /// either the froxels keep the sun.</summary>
    public bool SunMarch;
    /// <summary>[look2] March steps per pixel (TS high 20), quadratic in distance, jittered per pixel.</summary>
    [Range(4, 48)] public int SunMarchSteps = 20;
    /// <summary>[look2] March target size as a fraction of the frame (TS high ¼, ultra ½).</summary>
    [Range(0.125f, 1f)] public float SunMarchResolution = 0.25f;
    /// <summary>[look2] How far each ray marches (m; TS uVolFar 140).</summary>
    [Range(10f, 1000f)] public float SunMarchRange = 140f;
    /// <summary>Last frame: grid size, GPU-path (compute) or fragment slices, CPU ms of the record, GPU ms (with
    /// <see cref="GpuTiming"/>, a few frames late), bytes of the three froxel volumes.</summary>
    public int GridX, GridY, GridZ;
    public bool UsedCompute;
    public double RecordMs, GpuMs;
    public long Bytes;
}

/// <summary>[wyrdmark-post] Engine side of the volumetric fog: the frame state every surface program reads, the GLSL they
/// include, and the per-pipeline runner.</summary>
public static class VolumetricFog
{
    /// <summary>Texture unit of the integrated volume in every surface program (kept free of material textures).</summary>
    public const int TextureUnit = 30;

    private static bool _support;
    /// <summary>Surface programs compiled from now on can read the fog volume (<c>BDV_VOLFOG</c>). Turned on by the first
    /// enabled <see cref="VolumetricFogSettings"/>; call it before creating custom <c>Materials.Shader</c> programs so they get
    /// it too (generated surface programs are rebuilt).</summary>
    public static void EnableShaderSupport()
    {
        if (_support)
            return;
        _support = true;
        ShaderGlobals.EngineFeatureChanged(true);   // routes every material through the generated programs, rebuilt with the define
        BindDummy();
    }
    public static bool ShaderSupport => _support;

    /// <summary>Insert <c>#define BDV_VOLFOG 1</c> into a fragment source that uses it (Shader.Load).</summary>
    internal static string Define(string fs)
    {
        if (!_support || !fs.Contains("BDV_VOLFOG", StringComparison.Ordinal) || fs.Contains("#define BDV_VOLFOG", StringComparison.Ordinal)
            || fs.Contains("#define SHADOW_PASS", StringComparison.Ordinal) || fs.Contains("#define SHADING_UNLIT", StringComparison.Ordinal))
            return fs;
        int nl = fs.StartsWith("#version", StringComparison.Ordinal) ? fs.IndexOf('\n') : -1;
        return nl < 0 ? "#define BDV_VOLFOG 1\n" + fs : fs[..(nl + 1)] + "#define BDV_VOLFOG 1\n" + fs[(nl + 1)..];
    }

    // ── the frame state the programs read (set by the runner; Active only inside the pipeline's world / camera passes) ──
    internal static bool Active;
    internal static Vector4 A, B, C, D, E, F, G, H, Cam, Fwd;
    internal static Matrix4x4 VP = Matrix4x4.Identity;
    private static Texture? _dummy;

    internal static unsafe void BindDummy()
    {
        if (!Gfx.HasGpu)
            return;
        if (_dummy == null)
        {
            Span<float> one = stackalloc float[4] { 0, 0, 0, 1 };
            fixed (float* p = one)
                _dummy = Texture.Create3D("__volfog_dummy", 1, 1, 1, TextureFormat.RGBA, TexelType.Float, p,
                                          new TextureOptions { Smooth = true, Mipmaps = false, Anisotropy = 1, Wrap = TextureWrap.Clamp }, register: false);
        }
        BindUnit(_dummy.GlHandle);
    }

    internal static void BindUnit(uint tex)
    {
        var gl = Gfx.Ctx;
        gl.ActiveTexture(Silk.NET.OpenGL.TextureUnit.Texture0 + TextureUnit);
        gl.BindTexture(TextureTarget.Texture3D, tex);
        gl.ActiveTexture(Silk.NET.OpenGL.TextureUnit.Texture0);
    }

    /// <summary>The fog uniforms of a program (from MeshShader.SetOutput / the sky): only when shader support is on.</summary>
    internal static void Apply(Shader s)
    {
        if (!_support)
            return;
        s.SetUniform("u_volFog", TextureUnit);
        s.SetUniform("u_volFogA", Active ? A : Vector4.Zero);
        if (!Active)
            return;
        s.SetUniform("u_volFogB", B);
        s.SetUniform("u_volFogC", C);
        s.SetUniform("u_volFogD", D);
        s.SetUniform("u_volFogE", E);
        s.SetUniform("u_volFogF", F);
        s.SetUniform("u_volFogG", G);
        s.SetUniform("u_volFogH", H);
        s.SetUniform("u_volFogCam", Cam);
        s.SetUniform("u_volFogFwd", Fwd);
        s.SetUniform("u_volFogVP", VP);
    }

    /// <summary>The apply GLSL every fragment program with fog gets (inside SkyShader.FogGlsl): <c>bdvVolumetricFogST</c>,
    /// <c>bdvVolumetricFog</c>, <c>bdvVolumetricFogSky</c>, <c>bdvVolumetricTransmittance</c>. Without <c>BDV_VOLFOG</c>
    /// they are identities (no sampler declared, no cost).</summary>
    public const string ApplyGlsl = @"
#ifdef BDV_VOLFOG
uniform sampler3D u_volFog;
uniform vec4 u_volFogA;    // on, range, 1/exponent, slices
uniform vec4 u_volFogB;    // constant density, height density, height falloff, height base
uniform vec4 u_volFogC;    // fog colour, distance sigma
uniform vec4 u_volFogD;    // fog sun colour, lobe (pow 8)
uniform vec4 u_volFogE;    // haze colour, haze density
uniform vec4 u_volFogF;    // toward the sun, lobe (pow 48)
uniform vec4 u_volFogG;    // horizon gradient, sky fog, sky distance, sky horizon
uniform vec4 u_volFogH;    // mist density, mist top, sky volume, debug
uniform vec4 u_volFogCam;
uniform vec4 u_volFogFwd;
uniform mat4 u_volFogVP;
vec3 bdvFogAmbient(vec3 rd) {
    float mu = max(dot(rd, u_volFogF.xyz), 0.0);
    vec3 c = mix(u_volFogC.rgb, u_volFogD.rgb, clamp(u_volFogD.w * pow(mu, 8.0) + u_volFogF.w * pow(mu, 48.0), 0.0, 1.0));
    return c * (1.0 + u_volFogG.x * clamp(rd.y * 3.0, -1.0, 1.0));
}
vec3 bdvHazeAmbient(vec3 rd) { float mu = max(dot(rd, u_volFogF.xyz), 0.0); return mix(u_volFogE.rgb, u_volFogD.rgb, pow(mu, 6.0) * 0.45); }
// optical depth of the analytic media between t0 and t1 along ro + rd t: (fog + mist, haze)
vec2 bdvFogTailTau(vec3 ro, vec3 rd, float t0, float t1) {
    float ry = abs(rd.y) < 1e-4 ? 1e-4 : rd.y;
    float hb = max(u_volFogB.z, 1e-6);
    float hf = u_volFogB.y * exp(-(ro.y - u_volFogB.w) * hb) * (exp(-t0 * ry * hb) - exp(-t1 * ry * hb)) / (ry * hb);
    float s0 = u_volFogC.w;
    float fog = u_volFogB.x * (t1 - t0) + max(hf, 0.0) + s0 * s0 * (t1 * t1 - t0 * t0);
    if (u_volFogH.x > 0.0) {
        float a = t0, b = t1;
        if (abs(rd.y) < 1e-5) { if (ro.y > u_volFogH.y) b = a; }
        else { float tt = (u_volFogH.y - ro.y) / rd.y; if (rd.y > 0.0) b = min(b, tt); else a = max(a, tt); }
        fog += u_volFogH.x * 0.8 * max(b - a, 0.0);
    }
    return vec2(fog, u_volFogE.w * (t1 - t0));
}
vec4 bdvVolumeAt(vec2 uv, float vz) {
    float s = pow(clamp(vz / u_volFogA.y, 0.0, 1.0), u_volFogA.z);
    float k = s * u_volFogA.w;                                   // continuous slice coordinate; texel z holds 0 .. its far edge
    vec4 st = textureLod(u_volFog, vec3(clamp(uv, 0.0, 1.0), max(k - 0.5, 0.5) / u_volFogA.w), 0.0);
    return k < 1.0 ? mix(vec4(0.0, 0.0, 0.0, 1.0), st, k) : st;
}
// in-scatter (rgb) and transmittance (a) from the camera to worldPos
vec4 bdvVolumetricFogST(vec3 worldPos) {
    if (u_volFogA.x < 0.5) return vec4(0.0, 0.0, 0.0, 1.0);
    vec3 v = worldPos - u_volFogCam.xyz;
    float dist = length(v);
    vec3 rd = v / max(dist, 1e-4);
    float vz = dot(v, u_volFogFwd.xyz);
    vec4 clip = u_volFogVP * vec4(worldPos, 1.0);
    vec4 st = vz > 0.0 ? bdvVolumeAt(clip.xy / max(clip.w, 1e-5) * 0.5 + 0.5, vz) : vec4(0.0, 0.0, 0.0, 1.0);
    vec3 S = st.rgb; float T = st.a;
    float tR = u_volFogA.y / max(dot(rd, u_volFogFwd.xyz), 1e-3);
    if (dist > tR) {
        vec2 tau = bdvFogTailTau(u_volFogCam.xyz, rd, tR, dist);
        float tt = tau.x + tau.y;
        if (tt > 1e-7) {
            float Tt = exp(-tt);
            vec3 amb = (bdvFogAmbient(rd) * tau.x + bdvHazeAmbient(rd) * tau.y) / tt;
            S += T * amb * (1.0 - Tt);
            T *= Tt;
        }
    }
    return vec4(S, T);
}
vec3 bdvVolumetricFog(vec3 color, vec3 worldPos) {
    if (u_volFogA.x < 0.5) return color;
    vec4 st = bdvVolumetricFogST(worldPos);
    if (u_volFogH.w > 0.5) return u_volFogH.w < 1.5 ? vec3(st.a) : st.rgb;
    return color * st.a + st.rgb;
}
float bdvVolumetricTransmittance(vec3 worldPos) { return bdvVolumetricFogST(worldPos).a; }
// a sky pixel seen along rd (world): the froxel volume (weighted by SkyVolume above the horizon band) + the analytic tail
// to SkyDistance scaled by SkyFog toward the horizon
vec3 bdvVolumetricFogSky(vec3 color, vec3 rd) {
    if (u_volFogA.x < 0.5) return color;
    rd = normalize(rd);
    float band = 1.0 - smoothstep(0.0, u_volFogG.w, rd.y);
    float fwd = dot(rd, u_volFogFwd.xyz);
    vec4 st = vec4(0.0, 0.0, 0.0, 1.0);
    if (fwd > 1e-3) {
        vec3 far = u_volFogCam.xyz + rd * (u_volFogA.y / fwd);
        vec4 clip = u_volFogVP * vec4(far, 1.0);
        st = bdvVolumeAt(clip.xy / max(clip.w, 1e-5) * 0.5 + 0.5, u_volFogA.y);
    }
    float wv = mix(u_volFogH.z, 1.0, band);
    st = vec4(st.rgb * wv, mix(1.0, st.a, wv));
    vec2 tau = bdvFogTailTau(u_volFogCam.xyz, rd, fwd > 1e-3 ? u_volFogA.y / fwd : 0.0, u_volFogG.z) * (u_volFogG.y * band);
    float tt = tau.x + tau.y;
    if (tt > 1e-7) {
        float Tt = exp(-tt);
        color = color * Tt + (bdvFogAmbient(rd) * tau.x + bdvHazeAmbient(rd) * tau.y) / tt * (1.0 - Tt);
    }
    if (u_volFogH.w > 0.5) return u_volFogH.w < 1.5 ? vec3(st.a) : st.rgb;
    return color * st.a + st.rgb;
}
#else
vec4 bdvVolumetricFogST(vec3 worldPos) { return vec4(0.0, 0.0, 0.0, 1.0); }
vec3 bdvVolumetricFog(vec3 color, vec3 worldPos) { return color; }
float bdvVolumetricTransmittance(vec3 worldPos) { return 1.0; }
vec3 bdvVolumetricFogSky(vec3 color, vec3 rd) { return color; }
#endif
";
}

/// <summary>[wyrdmark-post] Per-pipeline runner: the froxel textures, the compute (or fragment) passes, the frame state.</summary>
internal sealed class FroxelFog : IDisposable
{
    /// <summary>[look2] The pipeline's runner of this frame (the post chain's <see cref="VolumetricSunEffect"/> marches with it).</summary>
    internal static FroxelFog? Current;
    /// <summary>[look2] Counts Run calls: a march only follows a Run of its own frame (a frame without fog marches nothing).</summary>
    internal long RunSerial;
    // [look2] the sun march: on this frame, its sun colour (× SunIntensity, w = phase floor), the cascades it reads, the settings
    internal bool MarchOn;
    internal Vector4 MarchSunCol, MarchSunDir;
    /// <summary>[wyrdmark-perf-render] <c>BDV_VOLFOG_SUN_SCALE</c> (gates only): scales the fog's sun — 0 makes any spot a sunless one
    /// for check_perfrender's in-frame proof of the sun-march skip. Default 1.</summary>
    internal static readonly float SunScaleDiag = float.TryParse(Environment.GetEnvironmentVariable("BDV_VOLFOG_SUN_SCALE"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var ss) ? MathF.Max(0, ss) : 1f;
    internal float MarchPhaseGain;
    private uint _marchCsm;
    private VolumetricFogSettings? _marchS;
    private Texture? _marchTex;
    private int _marchW, _marchH;
    private ComputeProgram? _marchProg;
    private readonly ComputeUniforms<MarchP> _marchUbo = new("volfog.march");
    private readonly BindGroupEntry[] _e8m = new BindGroupEntry[8];
    [StructLayout(LayoutKind.Sequential)]
    private struct MarchP
    {
        public Vector4 Size, Param;
    }
    internal Texture? MarchTexture => _marchTex;
    internal Vector2 MarchSize => new(_marchW, _marchH);
    // [wyrdmark-bgpu] cost A/B (diagnostics): BDV_VOLFOG_FREEZE=1 stops the froxel dispatches after 120 frames (the programs keep
    // applying the last volume); BDV_VOLFOG_NOAPPLY=1 (RenderPipeline) runs them but no program applies the volume
    internal static readonly bool FreezeDiag = Environment.GetEnvironmentVariable("BDV_VOLFOG_FREEZE") == "1";
    private int _diagFrames;
    // ── uniform block (std140; every member a vec4 / mat4) ──
    [InlineArray(16)]
    internal struct V16
    {
        private Vector4 _e;
    }
    [InlineArray(4)]
    internal struct V4
    {
        private Vector4 _e;
    }
    [InlineArray(4)]
    internal struct M4
    {
        private Matrix4x4 _e;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Params
    {
        public Matrix4x4 InvVP, PrevVP;
        public Vector4 Cam, Fwd, PrevCam, PrevFwd, Grid, Jitter;
        public Vector4 FogColor, FogSun, Haze, Dens, Dens2, Noise, NoiseOff, Mist, Air, SunDir, SunCol, Phase;
        public M4 CsmVP;
        public V4 CsmInfo;
        public Vector4 CsmMisc, Counts;
        public V16 LightA, LightB, LightC, LightD;
        public V16 VolA, VolB, VolC;
        public V16 VolD;   // [wyrdmark-fp-look] glow rgb, glow falloff
    }

    // names in Params order: (glsl type, name, array length)
    private static readonly (string T, string N, int L)[] Fields =
    {
        ("mat4", "fInvVP", 0), ("mat4", "fPrevVP", 0),
        ("vec4", "fCam", 0), ("vec4", "fFwd", 0), ("vec4", "fPrevCam", 0), ("vec4", "fPrevFwd", 0), ("vec4", "fGrid", 0), ("vec4", "fJitter", 0),
        ("vec4", "fFogColor", 0), ("vec4", "fFogSun", 0), ("vec4", "fHaze", 0), ("vec4", "fDens", 0), ("vec4", "fDens2", 0), ("vec4", "fNoise", 0),
        ("vec4", "fNoiseOff", 0), ("vec4", "fMist", 0), ("vec4", "fAir", 0), ("vec4", "fSunDir", 0), ("vec4", "fSunCol", 0), ("vec4", "fPhase", 0),
        ("mat4", "fCsmVP", 4), ("vec4", "fCsmInfo", 4), ("vec4", "fCsmMisc", 0), ("vec4", "fCounts", 0),
        ("vec4", "fLightA", 16), ("vec4", "fLightB", 16), ("vec4", "fLightC", 16), ("vec4", "fLightD", 16),
        ("vec4", "fVolA", 16), ("vec4", "fVolB", 16), ("vec4", "fVolC", 16), ("vec4", "fVolD", 16),   // [wyrdmark-fp-look] fVolD
    };

    private static string Members(bool block)
    {
        var sb = new StringBuilder();
        foreach (var (t, n, l) in Fields)
        {
            if (!block)
                sb.Append("uniform ");
            sb.Append(t).Append(' ').Append(n);
            if (l > 0)
                sb.Append('[').Append(l).Append(']');
            sb.Append(";\n");
        }
        return sb.ToString();
    }

    // The media + lighting at one froxel. FOG_CSM(ivec3 texel) → depth, FOG_NOISE(vec3) → vec4, FOG_HISTORY(vec3 uvw) → vec4.
    private const string InjectGlsl = @"
float fogHG(float mu, float g) { float g2 = g * g; return (1.0 - g2) / (12.566371 * pow(max(1.0 + g2 - 2.0 * g * mu, 1e-4), 1.5)); }
float fogShadow(vec3 p) {
    int n = int(fPhase.w);
    if (fPhase.z < 0.5 || n == 0) return 1.0;
    int R = int(fCsmMisc.x) - 1;
    for (int c = 0; c < 4; c++) {
        if (c >= n) break;
        vec4 lp = fCsmVP[c] * vec4(p, 1.0);
        vec3 pr = lp.xyz / lp.w;
        if (max(abs(pr.x), abs(pr.y)) >= 1.0 - fCsmInfo[c].z || pr.z > 1.0) continue;
        pr = pr * 0.5 + 0.5;
        float z = pr.z - fCsmMisc.y * fCsmInfo[c].x / max(fCsmInfo[c].y, 1e-4);
        vec2 st = pr.xy * fCsmMisc.x - 0.5;
        ivec2 i0 = ivec2(floor(st)); vec2 f = fract(st);
        float a = step(z, FOG_CSM(ivec3(clamp(i0, ivec2(0), ivec2(R)), c)));
        float b = step(z, FOG_CSM(ivec3(clamp(i0 + ivec2(1, 0), ivec2(0), ivec2(R)), c)));
        float d = step(z, FOG_CSM(ivec3(clamp(i0 + ivec2(0, 1), ivec2(0), ivec2(R)), c)));
        float e = step(z, FOG_CSM(ivec3(clamp(i0 + ivec2(1, 1), ivec2(0), ivec2(R)), c)));
        return mix(mix(a, b, f.x), mix(d, e, f.x), f.y);
    }
    return 1.0;
}
float fogAtten(float dist, float range, float decay) {
    if (decay < 0.5) { float a = clamp(1.0 - dist / max(range, 1e-3), 0.0, 1.0); return a * a; }
    float f = 1.0 / max(pow(dist, decay), 0.0625);
    if (range > 0.0) { float r = dist / range; float w = clamp(1.0 - r * r * r * r, 0.0, 1.0); f *= w * w; }
    return f;
}
vec3 fogLights(vec3 p, vec3 rd) {
    vec3 s = vec3(0.0);
    int n = int(fCounts.x);
    for (int i = 0; i < 16; i++) {
        if (i >= n) break;
        vec4 A = fLightA[i];
        vec3 d = A.xyz - p;
        float dist = length(d);
        if (A.w > 0.0 && dist >= A.w) continue;
        vec4 B = fLightB[i], C = fLightC[i], D = fLightD[i];
        vec3 L = d / max(dist, 1e-4);
        float att = fogAtten(max(dist, 0.25), A.w, B.w);
        if (D.y > 1.5) att *= smoothstep(C.w, D.x, dot(-L, C.xyz));
        s += B.rgb * att * (fPhase.x * fogHG(dot(rd, L), fSunDir.w * 0.5) + fSunCol.w);
    }
    return s;
}
void fogVolumes(vec3 p, float n, inout float add, inout float clearMul, inout vec3 glow) {
    int nv = int(fCounts.y);
    for (int i = 0; i < 16; i++) {
        if (i >= nv) break;
        vec4 A = fVolA[i], B = fVolB[i], C = fVolC[i], D = fVolD[i];
        float dd;
        if (A.w < 0.5) dd = length(p - A.xyz) / max(B.x, 1e-3);
        else { vec3 q = abs(p - A.xyz) / max(B.xyz, vec3(1e-3)); dd = max(q.x, max(q.y, q.z)); }
        dd += (n - 0.5) * C.y;
        float w = 1.0 - smoothstep(1.0 - max(C.x, 1e-3), 1.0, dd);
        if (C.z > 0.5) clearMul *= 1.0 - w * clamp(B.w, 0.0, 1.0);
        else add += w * B.w;
        // [wyrdmark-fp-look] the lit mist wall (TS FOG_FS glow): exp falloff outside the inner edge
        if (D.r + D.g + D.b > 0.0) glow += D.rgb * exp(-max(0.0, dd - C.w) / max(D.w, 1e-3));
    }
}
// world position of a froxel sample: (uv on the grid, slice parameter s) → p; also the unit-forward ray and its length factor
vec3 fogRay(vec2 uv, out float lenK) {
    vec4 w = fInvVP * vec4(uv * 2.0 - 1.0, 0.5, 1.0);
    vec3 dir = w.xyz / w.w - fCam.xyz;
    dir /= dot(dir, fFwd.xyz);
    lenK = length(dir);
    return dir;
}
vec4 fogScatter(ivec3 id) {
    vec2 uv = (vec2(id.xy) + 0.5 + (fJitter.xy - 0.5) * 0.9) / fGrid.xy;
    float lenK;
    vec3 dir = fogRay(uv, lenK);
    vec3 rd = dir / lenK;
    float s = (float(id.z) + fJitter.z) / fGrid.z;
    float vz = fCam.w * pow(s, fFwd.w);
    vec3 p = fCam.xyz + dir * vz;
    float t = vz * lenK;
    // media
    vec4 nz = FOG_NOISE(p * fNoise.xyz + fNoiseOff.xyz);
    float hgt = fDens.y * exp(-(p.y - fDens.w) * fDens.z);
    float wisp = mix(1.0, clamp(nz.r * 2.7 - 0.35, 0.0, 2.6), fDens2.y);
    float local = (fDens.x + hgt) * wisp;
    float mist = 0.0;
    if (fMist.x > 0.0) {
        float h = fMist.y - p.y;
        if (h > -fMist.w) {
            vec4 n2 = FOG_NOISE(p * vec3(0.019, 0.055, 0.019) * 1.7 + fNoiseOff.xyz * 0.6);
            float prof = smoothstep(-fMist.w, fMist.z, h);
            float sheets = 0.6 + 0.8 * smoothstep(0.32, 0.72, n2.g);
            float m = clamp((n2.r * 0.62 + nz.b * 0.38) * 1.9 - 0.4, 0.0, 1.7) * sheets;
            mist = fMist.x * prof * m * 1.35;
        }
    }
    float add = 0.0, clearMul = 1.0; vec3 glow = vec3(0.0);
    fogVolumes(p, nz.g, add, clearMul, glow);
    float sFog = (local + mist) * clearMul + add + 2.0 * fDens2.x * fDens2.x * t;
    float sHaze = fHaze.w;
    float sAir = fAir.x * exp(-max(0.0, p.y - fAir.z) * fAir.y);
    // light
    float mu = dot(rd, fSunDir.xyz);
    float m = max(mu, 0.0);
    vec3 amb = mix(fFogColor.rgb, fFogSun.rgb, clamp(fFogSun.w * pow(m, 8.0) + fDens2.w * pow(m, 48.0), 0.0, 1.0)) * (1.0 + fFogColor.w * clamp(rd.y * 3.0, -1.0, 1.0));
    vec3 hazeAmb = mix(fHaze.rgb, fFogSun.rgb, pow(m, 6.0) * 0.45);
    vec3 L = sFog * amb + sHaze * hazeAmb;
    float sunS = sFog * fDens2.z + sAir;
    if (sunS > 0.0 && dot(fSunCol.rgb, vec3(1.0)) > 0.0) L += sunS * fSunCol.rgb * fogShadow(p) * (fSunCol.w + fPhase.x * fogHG(mu, fSunDir.w));
    if (fCounts.x > 0.5 && fPhase.y > 0.0) L += (sFog + sAir * fAir.w) * fPhase.y * fogLights(p, rd);
    L += glow * mist * clearMul;   // [wyrdmark-fp-look] FogVolume.Glow: only the (cleared) mist slab glows
    vec4 cur = vec4(L, sFog + sHaze);
    // temporal: the froxel's centre in the previous frame's grid
    if (fJitter.w < 0.999) {
        float sc = (float(id.z) + 0.5) / fGrid.z;
        float lk;
        vec3 dc = fogRay((vec2(id.xy) + 0.5) / fGrid.xy, lk);
        vec3 pc = fCam.xyz + dc * fCam.w * pow(sc, fFwd.w);
        vec4 pcl = fPrevVP * vec4(pc, 1.0);
        float pvz = dot(pc - fPrevCam.xyz, fPrevFwd.xyz);
        if (pcl.w > 1e-4 && pvz > 0.0) {
            vec3 puvw = vec3(pcl.xy / pcl.w * 0.5 + 0.5, pow(min(pvz / fPrevCam.w, 1.0), 1.0 / fPrevFwd.w));
            vec3 m3 = 0.5 / fGrid.xyz;
            if (all(greaterThanEqual(puvw, m3)) && all(lessThanEqual(puvw, 1.0 - m3)) && pvz < fPrevCam.w) {
                vec4 h = FOG_HISTORY(puvw);
                cur = mix(h, cur, fJitter.w);
            }
        }
    }
    return cur;
}
// front-to-back integration of one froxel column into (in-scatter, transmittance), energy-conserving per slice
";

    private const string IntegrateBody = @"
    float lenK;
    fogRay((vec2(id) + 0.5) / fGrid.xy, lenK);
    vec3 S = vec3(0.0); float T = 1.0;
    int Z = int(fGrid.z);
    float prev = 0.0;
    for (int z = 0; z < 256; z++) {
        if (z >= Z) break;
        vec4 v = FOG_SCATTER(ivec3(id, z));
        float t1 = fCam.w * pow(float(z + 1) / fGrid.z, fFwd.w) * lenK;
        float dt = t1 - prev; prev = t1;
        float sig = max(v.a, 0.0);
        float tr = exp(-sig * dt);
        vec3 Si = sig > 1e-6 ? v.rgb * (1.0 - tr) / sig : v.rgb * dt;
        S += T * Si; T *= tr;
        FOG_STORE(ivec3(id, z), vec4(S, T));
    }
";

    private static string ComputeInject() => "#version 450\nlayout(local_size_x = 8, local_size_y = 8, local_size_z = 1) in;\n" + @"
layout(set = 0, binding = 0, rgba16f) uniform writeonly image3D outScatter;
layout(set = 0, binding = 1) uniform texture3D historyTex;
layout(set = 0, binding = 2) uniform sampler linClamp;
layout(set = 0, binding = 3) uniform texture2DArray csmTex;
layout(set = 0, binding = 4) uniform sampler pointClamp;
layout(set = 0, binding = 5) uniform texture3D noiseTex;
layout(set = 0, binding = 6) uniform sampler linRepeat;
layout(std140, set = 0, binding = 7) uniform FogP {
" + Members(true) + @"};
#define FOG_CSM(c) texelFetch(sampler2DArray(csmTex, pointClamp), c, 0).r
#define FOG_NOISE(p) textureLod(sampler3D(noiseTex, linRepeat), p, 0.0)
#define FOG_HISTORY(uvw) textureLod(sampler3D(historyTex, linClamp), uvw, 0.0)
" + InjectGlsl + @"
void main() {
    ivec3 id = ivec3(gl_GlobalInvocationID);
    if (id.x >= int(fGrid.x) || id.y >= int(fGrid.y) || id.z >= int(fGrid.z)) return;
    imageStore(outScatter, id, fogScatter(id));
}";

    private static string ComputeIntegrate() => "#version 450\nlayout(local_size_x = 8, local_size_y = 8, local_size_z = 1) in;\n" + @"
layout(set = 0, binding = 0, rgba16f) uniform writeonly image3D outInteg;
layout(set = 0, binding = 1) uniform texture3D scatterTex;
layout(set = 0, binding = 2) uniform sampler pointClamp;
layout(std140, set = 0, binding = 3) uniform FogP {
" + Members(true) + @"};
#define FOG_SCATTER(c) texelFetch(sampler3D(scatterTex, pointClamp), c, 0)
#define FOG_STORE(c, v) imageStore(outInteg, c, v)
vec3 fogRay(vec2 uv, out float lenK) {
    vec4 w = fInvVP * vec4(uv * 2.0 - 1.0, 0.5, 1.0);
    vec3 dir = w.xyz / w.w - fCam.xyz;
    dir /= dot(dir, fFwd.xyz);
    lenK = length(dir);
    return dir;
}
void main() {
    ivec2 id = ivec2(gl_GlobalInvocationID.xy);
    if (id.x >= int(fGrid.x) || id.y >= int(fGrid.y)) return;
" + IntegrateBody + "}";

    // GL 4.1: one fragment draw per slice (inject), and the integration 8 slices per draw (MRT into 8 layers)
    private static string FragInject() => Members(false) + @"
uniform sampler2DArray u_csm;
uniform sampler3D u_noise;
uniform sampler3D u_history;
uniform float u_slice, u_count;
layout(location = 0) out vec4 o0; layout(location = 1) out vec4 o1; layout(location = 2) out vec4 o2; layout(location = 3) out vec4 o3;
layout(location = 4) out vec4 o4; layout(location = 5) out vec4 o5; layout(location = 6) out vec4 o6; layout(location = 7) out vec4 o7;
#define FOG_CSM(c) texelFetch(u_csm, c, 0).r
#define FOG_NOISE(p) textureLod(u_noise, p, 0.0)
#define FOG_HISTORY(uvw) textureLod(u_history, uvw, 0.0)
" + InjectGlsl + @"
// [wyrdmark-post] 8 slices per draw (MRT): one render pass per 8 slices instead of one per slice — on macOS GL every
// attachment change is a new render pass (≈ 64 → 8 passes per frame)
void main() {
    ivec2 xy = ivec2(gl_FragCoord.xy); int z0 = int(u_slice), n = int(u_count);
    vec4 r[8];
    for (int k = 0; k < 8; k++) r[k] = k < n ? fogScatter(ivec3(xy, z0 + k)) : vec4(0.0);
    o0 = r[0]; o1 = r[1]; o2 = r[2]; o3 = r[3]; o4 = r[4]; o5 = r[5]; o6 = r[6]; o7 = r[7];
}";

    private static string FragIntegrate() => Members(false) + @"
uniform sampler3D u_scatter;
uniform float u_first;
layout(location = 0) out vec4 o0; layout(location = 1) out vec4 o1; layout(location = 2) out vec4 o2; layout(location = 3) out vec4 o3;
layout(location = 4) out vec4 o4; layout(location = 5) out vec4 o5; layout(location = 6) out vec4 o6; layout(location = 7) out vec4 o7;
vec4 r_[8];
#define FOG_SCATTER(c) texelFetch(u_scatter, c, 0)
#define FOG_STORE(c, v) { int k_ = c.z - int(u_first); if (k_ >= 0 && k_ < 8) r_[k_] = v; }
vec3 fogRay(vec2 uv, out float lenK) {
    vec4 w = fInvVP * vec4(uv * 2.0 - 1.0, 0.5, 1.0);
    vec3 dir = w.xyz / w.w - fCam.xyz;
    dir /= dot(dir, fFwd.xyz);
    lenK = length(dir);
    return dir;
}
void main() {
    ivec2 id = ivec2(gl_FragCoord.xy);
    for (int k = 0; k < 8; k++) r_[k] = vec4(0.0, 0.0, 0.0, 1.0);
" + IntegrateBody + @"
    o0 = r_[0]; o1 = r_[1]; o2 = r_[2]; o3 = r_[3]; o4 = r_[4]; o5 = r_[5]; o6 = r_[6]; o7 = r_[7];
}";

    private const string NoiseBake = @"
// tileable value-noise fBm (period 1 in every axis): r, g = two independent octave stacks, b = finer detail, a = cells
float h31(vec3 p) { p = fract(p * 0.1031); p += dot(p, p.zyx + 31.32); return fract((p.x + p.y) * p.z); }
float vn(vec3 p, float per, float seed) {
    vec3 i = floor(p), f = fract(p); vec3 u = f * f * (3.0 - 2.0 * f);
    float r = 0.0;
    float a = h31(mod(i, per) + seed), b = h31(mod(i + vec3(1, 0, 0), per) + seed), c = h31(mod(i + vec3(0, 1, 0), per) + seed), d = h31(mod(i + vec3(1, 1, 0), per) + seed);
    float e = h31(mod(i + vec3(0, 0, 1), per) + seed), g = h31(mod(i + vec3(1, 0, 1), per) + seed), h = h31(mod(i + vec3(0, 1, 1), per) + seed), k = h31(mod(i + vec3(1, 1, 1), per) + seed);
    return mix(mix(mix(a, b, u.x), mix(c, d, u.x), u.y), mix(mix(e, g, u.x), mix(h, k, u.x), u.y), u.z);
}
float fbm(vec3 p, float per, float seed, int oct) {
    float s = 0.0, a = 0.5, n = 0.0;
    for (int i = 0; i < 6; i++) { if (i >= oct) break; s += a * vn(p * per, per, seed + float(i) * 7.13); n += a; a *= 0.5; per *= 2.0; }
    return s / n;
}
float cells(vec3 p, float per) {
    vec3 q = p * per; vec3 i = floor(q), f = fract(q); float d = 8.0;
    for (int z = -1; z <= 1; z++) for (int y = -1; y <= 1; y++) for (int x = -1; x <= 1; x++) {
        vec3 o = vec3(x, y, z); vec3 c = mod(i + o, per);
        vec3 r = o + vec3(h31(c + 1.7), h31(c + 9.2), h31(c + 4.4)) - f; d = min(d, dot(r, r));
    }
    return 1.0 - sqrt(d);
}
vec4 bake(vec3 p) {
    float r = fbm(p, 4.0, 0.0, 4), g = fbm(p, 3.0, 50.0, 4), b = fbm(p, 8.0, 100.0, 3), a = cells(p, 6.0);
    // spread to 0..1 (an fBm sits around 0.5 ± 0.2)
    return clamp(vec4((r - 0.5) * 1.9 + 0.5, (g - 0.5) * 1.9 + 0.5, (b - 0.5) * 1.9 + 0.5, a), 0.0, 1.0);
}";

    // ── state ──
    private Texture? _scatterA, _scatterB, _integ;
    private bool _flip;
    private VolumeBake? _noise;
    private Texture? _csmDummy;
    private ComputeProgram? _inject, _integrate;
    private readonly ComputeUniforms<Params> _ubo = new("volfog.params");
    private FullscreenShader? _fInject, _fInteg;
    private uint _fbo;
    private Params _p;
    private int _gx, _gy, _gz;
    private bool _historyValid;
    private Matrix4x4 _prevVP;
    private Vector4 _prevCam, _prevFwd;
    private int _frame;
    private Vector3 _noiseOff;
    private long _lastTicks;
    private GpuTimer? _timer;
    private readonly BindGroupEntry[] _e8 = new BindGroupEntry[8], _e4 = new BindGroupEntry[4];
    private readonly (float d, int i)[] _lightOrder = new (float, int)[MeshShader.MaxLights];

    public Texture? Integrated => _integ;

    /// <summary>Fill and integrate the volume for this frame (inside the world pass, after its shadow passes). Sets the frame
    /// state every surface program reads.</summary>
    public void Run(RenderPipelineSettings rp, VolumetricFogSettings s, MeshRenderer world, Camera cam, WorldEnvironment env, int vw, int vh, int fbW, int fbH, bool early = false)
    {
        _early = early;   // [wyrdmark-perf-render]
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        VolumetricFog.EnableShaderSupport();
        int tile = Math.Clamp(s.TileSize, 4, 32);
        int gx = Math.Max(1, (fbW + tile - 1) / tile), gy = Math.Max(1, (fbH + tile - 1) / tile), gz = Math.Clamp(s.Slices, 8, 256);
        if (gx != _gx || gy != _gy || gz != _gz || _integ == null)
            Allocate(gx, gy, gz);
        _noise ??= new VolumeBake("volfog.noise", 64, 64, 64, NoiseBake, VolumeFormat.Rgba8) { Wrap = TextureWrap.Repeat };
        if (!_noise.Done)
            _noise.Run();

        // camera (unjittered: the pipeline's TAA jitter never moves the grid)
        var view = cam.ViewOverride ?? cam.ViewMatrix;
        var proj = cam.ProjectionOverride ?? cam.ProjectionMatrix(vw, vh);
        var vp = view * proj;
        Matrix4x4.Invert(vp, out var invVP);
        Matrix4x4.Invert(view, out var camWorld);
        var camPos = camWorld.Translation;
        var fwd = Vector3.Normalize(-new Vector3(camWorld.M31, camWorld.M32, camWorld.M33));
        float range = MathF.Max(1f, s.Range), expo = Math.Clamp(s.Exponent, 1f, 4f);

        // time
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        float dt = _lastTicks == 0 ? 0f : MathF.Min(0.25f, (float)System.Diagnostics.Stopwatch.GetElapsedTime(_lastTicks, now).TotalSeconds);
        if (GlslMeshShader.TimeOverride is float)
            dt = 1f / 60f;
        _lastTicks = now;
        _noiseOff += s.Wind * s.NoiseScale * dt;
        _noiseOff = new Vector3(_noiseOff.X % 64f, _noiseOff.Y % 64f, _noiseOff.Z % 64f);

        // history validity: a teleport, a range / exponent change or a disabled frame restarts it
        var camV = new Vector4(camPos, range);
        var fwdV = new Vector4(fwd, expo);
        bool hist = _historyValid && s.TemporalBlend < 0.999f && Vector3.Distance(new Vector3(_prevCam.X, _prevCam.Y, _prevCam.Z), camPos) < 50f
                    && MathF.Abs(_prevCam.W - range) < 1e-3f && MathF.Abs(_prevFwd.W - expo) < 1e-3f;
        _frame++;
        var jit = new Vector3(Halton(_frame, 2), Halton(_frame, 3), Halton(_frame, 5));
        if (s.TemporalBlend >= 0.999f)
            jit = new Vector3(0.5f);

        ref var p = ref _p;
        p.InvVP = invVP;
        p.PrevVP = hist ? _prevVP : vp;
        p.Cam = camV;
        p.Fwd = fwdV;
        p.PrevCam = hist ? _prevCam : camV;
        p.PrevFwd = hist ? _prevFwd : fwdV;
        p.Grid = new Vector4(gx, gy, gz, _frame);
        p.Jitter = new Vector4(jit, hist ? Math.Clamp(s.TemporalBlend, 0.02f, 1f) : 1f);
        p.FogColor = new Vector4(s.FogColor, s.HorizonGradient);
        p.FogSun = new Vector4(s.FogSunColor, s.SunLobe);
        p.Haze = new Vector4(s.HazeColor, MathF.Max(0, s.HazeDensity));
        p.Dens = new Vector4(MathF.Max(0, s.Density), MathF.Max(0, s.HeightDensity), MathF.Max(1e-5f, s.HeightFalloff), s.HeightBase);
        p.Dens2 = new Vector4(MathF.Max(0, s.DistanceDensity), MathF.Max(0, s.NoiseAmount), Math.Clamp(s.SunScatter, 0, 1), s.SunLobeTight);
        p.Noise = new Vector4(s.NoiseScale, 0);
        p.NoiseOff = new Vector4(_noiseOff, 0);
        p.Mist = new Vector4(MathF.Max(0, s.MistDensity), s.MistTop, MathF.Max(0.01f, s.MistSoftBelow), MathF.Max(0.01f, s.MistSoftAbove));
        p.Air = new Vector4(MathF.Max(0, s.AirDensity), MathF.Max(0, s.AirFalloff), s.AirBase, 0.5f);
        var sunToward = Vector3.Normalize(-env.Sun.Direction);
        p.SunDir = new Vector4(sunToward, Math.Clamp(s.Anisotropy, -0.95f, 0.95f));
        p.SunCol = new Vector4(env.Sun.Color * MathF.Max(0, s.SunIntensity) * SunScaleDiag, s.PhaseFloor);   // [wyrdmark-perf-render] (SunScaleDiag: gates only)
        // [look2] the sun march replaces the froxels' sun term (and their shadow taps) when the chain has its effect
        Current = this;
        RunSerial++;
        MarchSunCol = p.SunCol;
        MarchSunDir = p.SunDir;
        MarchPhaseGain = MathF.Max(0, s.PhaseGain);
        _marchS = s;
        MarchOn = s.SunMarch && ComputeProgram.Supported && Gfx.IsRhi && VolumetricSunEffect.InChain(rp.Post);
        if (MarchOn)
            p.SunCol = new Vector4(Vector3.Zero, p.SunCol.W);

        // cascades (as the world pass rendered them this frame)
        var (csmTex, cf, csmRes) = world.CascadesForFog();
        int nc = s.Shadows && csmTex != 0 && cf != null ? cf.Count : 0;
        _marchCsm = csmTex;   // [look2]
        p.Phase = new Vector4(s.PhaseGain, MathF.Max(0, s.LightScatter), nc > 0 ? 1 : 0, nc);
        for (int i = 0; i < 4; i++)
        {
            p.CsmVP[i] = i < nc ? cf!.ViewProj[i] : Matrix4x4.Identity;
            p.CsmInfo[i] = i < nc ? cf!.Info[i] : Vector4.Zero;
        }
        p.CsmMisc = new Vector4(MathF.Max(1, csmRes), 1.5f, 0, 0);

        // lights: the frame's point / spot lights nearest the camera within reach of the grid
        int nl = 0;
        if (s.LightScatter > 0 && s.MaxLights > 0)
        {
            var (lights, count) = world.LightsForFog();
            int cand = 0;
            for (int i = 0; i < count; i++)
            {
                ref readonly var l = ref lights[i];
                if (l.Type == 0)
                    continue;
                float d = Vector3.Distance(l.Vec, camPos) - MathF.Max(l.Range, 0);
                if (d > range * 1.2f)
                    continue;
                _lightOrder[cand++] = (d, i);
            }
            _lightOrder.AsSpan(0, cand).Sort(LightCmp);
            nl = Math.Min(cand, Math.Min(16, s.MaxLights));
            for (int k = 0; k < nl; k++)
            {
                ref readonly var l = ref lights[_lightOrder[k].i];
                var dir = l.Dir.LengthSquared() > 1e-8f ? Vector3.Normalize(l.Dir) : -Vector3.UnitY;
                p.LightA[k] = new Vector4(l.Vec, l.Range);
                p.LightB[k] = new Vector4(l.Color, l.Decay);
                p.LightC[k] = new Vector4(dir, l.Cone.X);
                p.LightD[k] = new Vector4(l.Cone.Y, l.Type, 0, 0);
            }
        }
        int nv = 0;
        int ns = Math.Min(16, s.Volumes.Count);
        for (int k = 0; k < ns + FogVolumeComponent.Active.Count && nv < 16; k++)
        {
            FogVolume v;
            if (k < ns)
                v = s.Volumes[k];
            else
            {
                var c = FogVolumeComponent.Active[k - ns];
                if (c.Owner == null || !c.Owner.Visible)
                    continue;
                v = c.Volume();
            }
            int kk = nv++;
            p.VolA[kk] = new Vector4(v.Center, v.Box ? 1 : 0);
            p.VolB[kk] = new Vector4(v.Size, v.Density);
            p.VolC[kk] = new Vector4(Math.Clamp(v.Softness, 0, 1), v.EdgeNoise, v.Clear ? 1 : 0, v.GlowInner);
            p.VolD[kk] = new Vector4(Vector3.Max(v.Glow, Vector3.Zero), v.GlowFalloff);   // [wyrdmark-fp-look]
        }
        p.Counts = new Vector4(nl, nv, s.Debug, 0);

        bool timed = s.GpuTiming && (Gfx.IsRhi || !rp.Stats.GpuTiming);
        if (timed)
            (_timer ??= new GpuTimer(30)).Begin();
        var outTex = _flip ? _scatterB! : _scatterA!;
        var histTex = _flip ? _scatterA! : _scatterB!;
        bool frozen = FreezeDiag && _integ != null && ++_diagFrames > 120;   // [wyrdmark-bgpu] BDV_VOLFOG_FREEZE=1 (A/B: the volume kept, no dispatch)
        // [wyrdmark-perf-render] early (before the shadow passes): the inject reads no cascade (its sun term is the march's), so it
        // binds the stand-in — no dependency on this frame's depth passes, which the GPU then runs alongside the dispatch
        bool ok = frozen || (ComputeProgram.Supported && RunCompute(outTex, histTex, early ? 0u : csmTex, nc));
        if (!ok)
            RunFragment(outTex, histTex, csmTex);
        s.UsedCompute = ok;
        if (timed)
        {
            _timer!.End();
            s.GpuMs = _timer.Ms;
        }
        s.Bytes = (long)gx * gy * gz * 8 * 3;
        if (!frozen)
            _flip = !_flip;
        _historyValid = true;
        _prevVP = vp;
        _prevCam = camV;
        _prevFwd = fwdV;
        s.GridX = gx;
        s.GridY = gy;
        s.GridZ = gz;

        // frame state for every surface program of this frame's world / camera passes
        VolumetricFog.A = new Vector4(1, range, 1f / expo, gz);
        VolumetricFog.B = p.Dens;
        VolumetricFog.C = new Vector4(s.FogColor, p.Dens2.X);
        VolumetricFog.D = new Vector4(s.FogSunColor, s.SunLobe);
        VolumetricFog.E = p.Haze;
        VolumetricFog.F = new Vector4(sunToward, s.SunLobeTight);
        VolumetricFog.G = new Vector4(s.HorizonGradient, Math.Clamp(s.SkyFog, 0, 1), MathF.Max(range, s.SkyDistance), MathF.Max(1e-3f, s.SkyHorizon));
        VolumetricFog.H = new Vector4(p.Mist.X, s.MistTop, Math.Clamp(s.SkyVolume, 0, 1), s.Debug);
        VolumetricFog.Cam = new Vector4(camPos, 0);
        VolumetricFog.Fwd = new Vector4(fwd, 0);
        VolumetricFog.VP = vp;
        VolumetricFog.BindUnit(_integ!.GlHandle);
        s.RecordMs = System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
    }

    /// <summary>[wyrdmark-perf-render] The volume can be filled before this frame's shadow passes: it never samples the cascades —
    /// its sun term is the march's (<see cref="MarchOn"/>: sun colour 0 in the inject) — and everything else it reads (camera,
    /// media, lights, fog volumes, history) is known before them. On a tile GPU the compute then overlaps the depth-only cascade
    /// passes instead of waiting for them and holding the colour pass: the same volume, off the critical path.
    /// <c>BDV_VOLFOG_LATE=1</c> (or <see cref="LateAB"/>) keeps it after the shadow passes.</summary>
    internal static bool CanRunEarly(RenderPipelineSettings rp, VolumetricFogSettings s)
        => !LateEnv && !LateAB && s.SunMarch && ComputeProgram.Supported && Gfx.IsRhi && VolumetricSunEffect.InChain(rp.Post);
    internal static readonly bool LateEnv = Environment.GetEnvironmentVariable("BDV_VOLFOG_LATE") == "1";
    internal static bool LateAB;
    private bool _early;
    private Params _pm;
    private readonly ComputeUniforms<Params> _uboMarch = new("volfog.params.march");

    /// <summary>[wyrdmark-perf-render] After an early <see cref="Run"/>: this frame's cascades (now rendered) for the sun march, in
    /// the march's own copy of the parameters (the inject's block is not rewritten under it).</summary>
    internal void AfterShadows(VolumetricFogSettings s, MeshRenderer world)
    {
        if (!_early)
            return;
        _pm = _p;
        var (csmTex, cf, csmRes) = world.CascadesForFog();
        int nc = s.Shadows && csmTex != 0 && cf != null ? cf.Count : 0;
        _marchCsm = csmTex;
        _pm.Phase = new Vector4(_pm.Phase.X, _pm.Phase.Y, nc > 0 ? 1 : 0, nc);
        for (int i = 0; i < 4; i++)
        {
            _pm.CsmVP[i] = i < nc ? cf!.ViewProj[i] : Matrix4x4.Identity;
            _pm.CsmInfo[i] = i < nc ? cf!.Info[i] : Vector4.Zero;
        }
        _pm.CsmMisc = new Vector4(MathF.Max(1, csmRes), 1.5f, 0, 0);
        if (ComputeProgram.Supported && Gfx.Rhi != null)
            _uboMarch.Upload(in _pm);
    }

    private static readonly Comparison<(float d, int i)> LightCmp = (a, b) => a.d.CompareTo(b.d);

    private static float Halton(int i, int b)
    {
        float f = 1, r = 0;
        i = (i % 1024) + 1;
        while (i > 0)
        {
            f /= b;
            r += f * (i % b);
            i /= b;
        }
        return r;
    }

    private void Allocate(int gx, int gy, int gz)
    {
        _scatterA?.Dispose();
        _scatterB?.Dispose();
        _integ?.Dispose();
        _inject?.ForgetGroups();
        _integrate?.ForgetGroups();
        _scatterA = PostTex.Volume("volfog.scatterA", gx, gy, gz);
        _scatterB = PostTex.Volume("volfog.scatterB", gx, gy, gz);
        _integ = PostTex.Volume("volfog.integrated", gx, gy, gz);
        _gx = gx;
        _gy = gy;
        _gz = gz;
        _historyValid = false;
    }

    private GpuTexture? CsmGpu(uint csmTex)
    {
        var rhi = Gfx.Rhi!;
        if (csmTex != 0 && rhi.TextureOf(csmTex) is { } t)
            return t;
        if (_csmDummy == null)
        {
            _csmDummy = Texture.CreateArray("__volfog_csm", 1, 1, 1, TextureFormat.R, TexelType.Float, new TextureOptions { Smooth = false, Mipmaps = false, Anisotropy = 1, Wrap = TextureWrap.Clamp }, register: false);
        }
        return rhi.TextureOf(_csmDummy.GlHandle);
    }

    private bool RunCompute(Texture outTex, Texture histTex, uint csmTex, int nc)
    {
        var rhi = Gfx.Rhi!;
        _inject ??= new ComputeProgram("volfog.inject", ComputeInject(),
            PostTex.Image(0, GpuFormat.Rgba16Float, TextureDimension.D3), PostTex.Tex3D(1), PostTex.Samp(2),
            PostTex.Tex2DArray(3, TextureSampleType.UnfilterableFloat), PostTex.Samp(4, filtering: false),
            PostTex.Tex3D(5), PostTex.Samp(6), PostTex.Ubo(7));
        _integrate ??= new ComputeProgram("volfog.integrate", ComputeIntegrate(),
            PostTex.Image(0, GpuFormat.Rgba16Float, TextureDimension.D3), PostTex.Tex3D(1, TextureSampleType.UnfilterableFloat), PostTex.Samp(2, filtering: false), PostTex.Ubo(3));
        if (!_inject.Ok || !_integrate.Ok)
            return false;
        var o = rhi.TextureOf(outTex.GlHandle);
        var h = rhi.TextureOf(histTex.GlHandle);
        var it = rhi.TextureOf(_integ!.GlHandle);
        var nz = rhi.TextureOf(_noise!.Texture.GlHandle);
        var cs = CsmGpu(csmTex);
        if (o == null || h == null || it == null || nz == null || cs == null)
            return false;
        _ubo.Upload(in _p);
        var e = _e8;
        e[0] = BindGroupEntry.Tex(0, o.View);
        e[1] = BindGroupEntry.Tex(1, h.View);
        e[2] = BindGroupEntry.Samp(2, PostTex.LinearClamp);
        e[3] = BindGroupEntry.Tex(3, cs.View);
        e[4] = BindGroupEntry.Samp(4, PostTex.PointClamp);
        e[5] = BindGroupEntry.Tex(5, nz.View);
        e[6] = BindGroupEntry.Samp(6, PostTex.LinearRepeat);
        e[7] = BindGroupEntry.Buf(7, _ubo.Buffer);
        var g1 = _inject.Group(e);
        var e2 = _e4;
        e2[0] = BindGroupEntry.Tex(0, it.View);
        e2[1] = BindGroupEntry.Tex(1, o.View);
        e2[2] = BindGroupEntry.Samp(2, PostTex.PointClamp);
        e2[3] = BindGroupEntry.Buf(3, _ubo.Buffer);
        var g2 = _integrate.Group(e2);
        rhi.MarkTextureUsed(outTex.GlHandle);
        rhi.MarkTextureUsed(histTex.GlHandle);
        rhi.MarkTextureUsed(_integ.GlHandle);
        rhi.MarkTextureUsed(_noise.Texture.GlHandle);
        if (csmTex != 0)
            rhi.MarkTextureUsed(csmTex);
        var cp = rhi.BeginComputePass("volfog");
        cp.SetPipeline(_inject.Pipeline);
        cp.SetBindGroup(0, g1);
        cp.Dispatch((_gx + 7) / 8, (_gy + 7) / 8, _gz);
        cp.SetPipeline(_integrate.Pipeline);
        cp.SetBindGroup(0, g2);
        cp.Dispatch((_gx + 7) / 8, (_gy + 7) / 8, 1);
        cp.End();
        return true;
    }

    // ── OpenGL 4.1: fragment passes into the volume's slices ──
    private void RunFragment(Texture outTex, Texture histTex, uint csmTex)
    {
        var gl = Gfx.Ctx;
        _fInject ??= new FullscreenShader("volfog_inject", FragInject());
        _fInteg ??= new FullscreenShader("volfog_integrate", FragIntegrate());
        var saved = PassState.Save(gl);
        saved.DisableForPasses(gl);
        if (_fbo == 0)
            _fbo = gl.GenFramebuffer();
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, _fbo);
        gl.Viewport(0, 0, (uint)_gx, (uint)_gy);
        // inject: one draw per slice
        var s = _fInject;
        s.Use();
        SetParams(s);
        BindTex(gl, s, "u_csm", 1, TextureTarget.Texture2DArray, csmTex != 0 ? csmTex : CsmDummyGl());
        BindTex(gl, s, "u_noise", 2, TextureTarget.Texture3D, _noise!.Texture.GlHandle);
        BindTex(gl, s, "u_history", 3, TextureTarget.Texture3D, histTex.GlHandle);
        var lz = s.UniformIfPresent("u_slice");
        var lc = s.UniformIfPresent("u_count");
        for (int z0 = 0; z0 < _gz; z0 += 8)
        {
            int n = Math.Min(8, _gz - z0);
            for (int k = 0; k < 8; k++)
            {
                if (k < n)
                    gl.FramebufferTextureLayer(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0 + k, outTex.GlHandle, 0, z0 + k);
                else
                    gl.FramebufferTextureLayer(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0 + k, 0, 0, 0);
            }
            gl.DrawBuffers(n);
            if (Shader.IsPresent(lz))
                s.SetUniform(lz, (float)z0);
            if (Shader.IsPresent(lc))
                s.SetUniform(lc, (float)n);
            BloomFrag.Draw();
        }
        // integrate: 8 slices per draw (MRT)
        s = _fInteg;
        s.Use();
        SetParams(s);
        BindTex(gl, s, "u_scatter", 1, TextureTarget.Texture3D, outTex.GlHandle);
        var lf = s.UniformIfPresent("u_first");
        for (int z0 = 0; z0 < _gz; z0 += 8)
        {
            int n = Math.Min(8, _gz - z0);
            for (int k = 0; k < 8; k++)
            {
                if (k < n)
                    gl.FramebufferTextureLayer(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0 + k, _integ!.GlHandle, 0, z0 + k);
                else
                    gl.FramebufferTextureLayer(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0 + k, 0, 0, 0);
            }
            gl.DrawBuffers(n);
            if (Shader.IsPresent(lf))
                s.SetUniform(lf, (float)z0);
            BloomFrag.Draw();
        }
        for (int k = 1; k < 8; k++)
            gl.FramebufferTextureLayer(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0 + k, 0, 0, 0);
        gl.DrawBuffers(1);
        gl.BindVertexArray(0);
        gl.ActiveTexture(Silk.NET.OpenGL.TextureUnit.Texture0);
        saved.Restore(gl);
        FullscreenPass.ForgetBindings();
    }

    private uint CsmDummyGl()
    {
        _csmDummy ??= Texture.CreateArray("__volfog_csm", 1, 1, 1, TextureFormat.R, TexelType.Float, new TextureOptions { Smooth = false, Mipmaps = false, Anisotropy = 1, Wrap = TextureWrap.Clamp }, register: false);
        return _csmDummy.GlHandle;
    }

    private static void BindTex(GfxContext gl, Shader s, string name, int unit, TextureTarget target, uint tex)
    {
        gl.ActiveTexture(Silk.NET.OpenGL.TextureUnit.Texture0 + unit);
        gl.BindTexture(target, tex);
        s.SetUniform(name, unit);
    }

    // "name" / "name[k]" of every field element (built once)
    private static readonly string[][] FieldNames = Fields.Select(f => f.L == 0 ? new[] { f.N } : Enumerable.Range(0, f.L).Select(k => f.N + "[" + k + "]").ToArray()).ToArray();

    private unsafe void SetParams(Shader s)
    {
        fixed (Params* pp = &_p)
        {
            float* f = (float*)pp;
            int off = 0;
            for (int i = 0; i < Fields.Length; i++)
            {
                var (t, _, l) = Fields[i];
                int comps = t == "mat4" ? 16 : 4;
                int count = Math.Max(1, l);
                var names = FieldNames[i];
                if (t == "mat4")
                {
                    for (int k = 0; k < count; k++)
                    {
                        var lk = s.UniformIfPresent(names[k]);
                        if (Shader.IsPresent(lk))
                            s.SetUniform(lk, *(Matrix4x4*)(f + off + k * 16));
                    }
                }
                else
                {
                    var loc = s.UniformIfPresent(names[0]);
                    if (Shader.IsPresent(loc))
                        s.SetUniformFloats(loc, f + off, 4, count);
                }
                off += comps * count;
            }
        }
    }

    // ── [look2] the sun march (VolumetricFogSettings.SunMarch): one compute dispatch over a reduced-resolution target ──
    private static string ComputeMarch() => "#version 450\nlayout(local_size_x = 8, local_size_y = 8, local_size_z = 1) in;\n" + @"
layout(set = 0, binding = 0, rgba16f) uniform writeonly image2D outSun;
layout(set = 0, binding = 1) uniform texture2D depthTex;
layout(set = 0, binding = 2) uniform sampler pointClamp;
layout(set = 0, binding = 3) uniform texture2DArray csmTex;
layout(set = 0, binding = 4) uniform texture3D noiseTex;
layout(set = 0, binding = 5) uniform sampler linRepeat;
layout(std140, set = 0, binding = 6) uniform FogP {
" + Members(true) + @"};
layout(std140, set = 0, binding = 7) uniform MarchP { vec4 mSize; vec4 mParam; };   // march w, h, frame w, h · steps, range
#define FOG_CSM(c) texelFetch(sampler2DArray(csmTex, pointClamp), c, 0).r
#define FOG_NOISE(p) textureLod(sampler3D(noiseTex, linRepeat), p, 0.0)
#define FOG_HISTORY(uvw) vec4(0.0)
" + InjectGlsl + MarchGlsl + @"
void main() {
    ivec2 id = ivec2(gl_GlobalInvocationID.xy);
    if (id.x >= int(mSize.x) || id.y >= int(mSize.y)) return;
    ivec2 dp = min(ivec2(vec2(id) * mSize.zw / mSize.xy), ivec2(mSize.zw) - 1);   // TS: the block's first full-res texel
    float d = texelFetch(sampler2D(depthTex, pointClamp), dp, 0).r;
    imageStore(outSun, id, marchSun((vec2(id) + 0.5) / mSize.xy, d, vec2(id)));
}";

    /// <summary>[look2] TS VOL_FS's sun term with the froxels' media (noise-broken height fog + mist): per pixel a ray to the
    /// surface (≤ range), quadratic steps jittered by interleaved-gradient noise; at each step the cascades' visibility × (air +
    /// fog × SunScatter) × the fog's transmittance so far. Out: (sun integral × phase, view depth for the bilateral upsample).</summary>
    private const string MarchGlsl = @"
float marchDens(vec3 p) {
    vec4 nz = FOG_NOISE(p * fNoise.xyz + fNoiseOff.xyz);
    float hgt = fDens.y * exp(-(p.y - fDens.w) * fDens.z);
    float dens = (fDens.x + hgt) * mix(1.0, clamp(nz.r * 2.7 - 0.35, 0.0, 2.6), fDens2.y);
    if (fMist.x > 0.0) {
        float h = fMist.y - p.y;
        if (h > -fMist.w) {
            vec4 n2 = FOG_NOISE(p * vec3(0.019, 0.055, 0.019) * 1.7 + fNoiseOff.xyz * 0.6);
            float prof = smoothstep(-fMist.w, fMist.z, h);
            float sheets = 0.6 + 0.8 * smoothstep(0.32, 0.72, n2.g);
            dens += fMist.x * prof * clamp((n2.r * 0.62 + nz.b * 0.38) * 1.9 - 0.4, 0.0, 1.7) * sheets * 1.35;
        }
    }
    return dens;
}
vec4 marchSun(vec2 uv, float d, vec2 px) {
    bool sky = d >= 0.9999999;
    vec4 w = fInvVP * vec4(uv * 2.0 - 1.0, min(d, 0.9999999) * 2.0 - 1.0, 1.0);
    vec3 rv = w.xyz / w.w - fCam.xyz; float len = length(rv); vec3 rd = rv / max(len, 1e-4);
    float tmax = min(sky ? 1e5 : len, mParam.y);
    float j = fract(52.9829189 * fract(dot(px, vec2(0.06711056, 0.00583715))));
    int n = int(mParam.x);
    float tau = 0.0, sun = 0.0;
    for (int i = 0; i < 48; i++) {
        if (i >= n) break;
        float a0 = float(i) / float(n), a1 = float(i + 1) / float(n);
        float t0 = tmax * a0 * a0, t1 = tmax * a1 * a1;
        float dt = t1 - t0;
        vec3 p = fCam.xyz + rd * mix(t0, t1, j);
        float dens = marchDens(p);
        float air = fAir.x * exp(-max(0.0, p.y - fAir.z) * fAir.y);
        sun += fogShadow(p) * (air + dens * fDens2.z) * exp(-tau) * dt;
        tau += dens * dt;
    }
    // the phase per march texel (smooth over the screen): the composite only upsamples and tints
    float mu = dot(rd, fSunDir.xyz);
    float phase = fSunCol.w + fPhase.x * fogHG(mu, fSunDir.w);
    float vz = sky ? 1e4 : min(dot(rv, fFwd.xyz), 1e4);   // view depth: the composite's bdvViewDistance
    return vec4(sun * phase, vz, 0.0, 1.0);
}";

    /// <summary>[look2] Run the march for this frame (the post chain, after the opaque grab: SceneTextures' depth).</summary>
    internal bool March(int fbW, int fbH)
    {
        if (!MarchOn || _marchS == null || Gfx.Rhi is not { } rhi || _noise?.Texture == null)
            return false;
        float res = Math.Clamp(_marchS.SunMarchResolution, 0.125f, 1f);
        int w = Math.Max(1, (int)MathF.Round(fbW * res)), h = Math.Max(1, (int)MathF.Round(fbH * res));
        if (_marchTex == null || w != _marchW || h != _marchH)
        {
            _marchTex?.Dispose();
            _marchProg?.ForgetGroups();
            _marchTex = PostTex.Plane("volfog.sun", w, h, RgFormat.Rgba16f, smooth: false);
            _marchW = w;
            _marchH = h;
        }
        _marchProg ??= new ComputeProgram("volfog.march", ComputeMarch(),
            PostTex.Image(0, GpuFormat.Rgba16Float, TextureDimension.D2), PostTex.Tex2D(1, TextureSampleType.UnfilterableFloat), PostTex.Samp(2, false),
            PostTex.Tex2DArray(3, TextureSampleType.UnfilterableFloat), PostTex.Tex3D(4), PostTex.Samp(5), PostTex.Ubo(6), PostTex.Ubo(7));
        if (!_marchProg.Ok)
            return false;
        var o = rhi.TextureOf(_marchTex.GlHandle);
        var dep = rhi.TextureOf(SceneTextures.DepthName);
        var cs = CsmGpu(_marchCsm);
        var nz = rhi.TextureOf(_noise.Texture.GlHandle);
        if (o == null || dep == null || cs == null || nz == null)
            return false;
        _marchUbo.Upload(new MarchP
        {
            Size = new Vector4(w, h, SceneTextures.Width, SceneTextures.Height),
            Param = new Vector4(Math.Clamp(_marchS.SunMarchSteps, 4, 48), MathF.Max(1f, _marchS.SunMarchRange), 0, 0)
        });
        var e = _e8m;
        e[0] = BindGroupEntry.Tex(0, o.View);
        e[1] = BindGroupEntry.Tex(1, dep.View);
        e[2] = BindGroupEntry.Samp(2, PostTex.PointClamp);
        e[3] = BindGroupEntry.Tex(3, cs.View);
        e[4] = BindGroupEntry.Tex(4, nz.View);
        e[5] = BindGroupEntry.Samp(5, PostTex.LinearRepeat);
        e[6] = BindGroupEntry.Buf(6, _early ? _uboMarch.Buffer : _ubo.Buffer);
        e[7] = BindGroupEntry.Buf(7, _marchUbo.Buffer);   // [wyrdmark-perf-render]
        var g = _marchProg.Group(e);
        rhi.MarkTextureUsed(_marchTex.GlHandle);
        rhi.MarkTextureUsed(SceneTextures.DepthName);
        rhi.MarkTextureUsed(_noise.Texture.GlHandle);
        if (_marchCsm != 0)
            rhi.MarkTextureUsed(_marchCsm);
        var cp = rhi.BeginComputePass("volfog.sun");
        cp.SetPipeline(_marchProg.Pipeline);
        cp.SetBindGroup(0, g);
        cp.Dispatch((w + 7) / 8, (h + 7) / 8);
        cp.End();
        return true;
    }

    public void Dispose()
    {
        _marchTex?.Dispose();
        _marchProg?.Dispose();
        _marchUbo.Dispose();
        _uboMarch.Dispose();   // [look2] [wyrdmark-perf-render]
        if (ReferenceEquals(Current, this))
            Current = null;
        _scatterA?.Dispose();
        _scatterB?.Dispose();
        _integ?.Dispose();
        _noise?.Dispose();
        _csmDummy?.Dispose();
        if (VolumetricFog.ShaderSupport)
            VolumetricFog.BindDummy();   // programs compiled with the fog keep a valid 3D texture on their unit
        _inject?.Dispose();
        _integrate?.Dispose();
        _ubo.Dispose();
        _fInject?.Dispose();
        _fInteg?.Dispose();
        _timer?.Dispose();
        if (_fbo != 0)
            Gfx.Ctx.DeleteFramebuffer(_fbo);
    }
}
