// [wyrdmark-ocean] The engine's open ocean as a component: FFT waves (GPU compute, CPU twin for gameplay), CDLOD surface to
// the horizon, foam, reflections, refraction, shore, wakes, underwater.
using System.Diagnostics;
using System.Numerics;

namespace BdvEngine;

/// <summary>[wyrdmark-ocean] How the water looks (plain fields: the inspector edits them live). Defaults: WYRDMARK's sea —
/// turquoise shallows, navy deep, turquoise-green crest light, soft white-grey foam.</summary>
public sealed class OceanLook
{
    /// <summary>Light absorbed per metre of water, per channel (red goes first: water turns blue-green with depth).</summary>
    public Vector3 Absorption = new(0.42f, 0.105f, 0.085f);
    /// <summary>Scattering per metre: how fast the bottom vanishes into the water's own colour.</summary>
    public float Turbidity = 0.16f;
    /// <summary>Colour light scattered inside shallow / deep water gives (× the light reaching it).</summary>
    public Vector3 ShallowColor = new(0.05f, 0.50f, 0.46f), DeepColor = new(0.005f, 0.022f, 0.065f);
    /// <summary>Sun light through thin wave crests.</summary>
    public Vector3 CrestColor = new(0.05f, 0.58f, 0.44f);
    public float CrestLight = 1f;
    /// <summary>Foam albedo (lit by the engine: sun, shadows, ambient, lights) and overall amount.</summary>
    public Vector3 FoamColor = new(0.74f, 0.78f, 0.80f);
    public float Foam = 1f;
    /// <summary>Whitecap foam taken from each cascade's folding (long, middle, short waves).</summary>
    public Vector3 WhitecapWeights = new(1.0f, 0.75f, 0.35f);
    public float ShoreFoam = 1f;
    /// <summary>Screen-space bend of what is seen through the water.</summary>
    public float Refraction = 0.03f;
    public float Caustics = 1f;
    /// <summary>Roughness (GGX α) of the capillary ripples nothing else models.</summary>
    public float BaseRoughness = 0.035f;
    public float DetailNormals = 1f;
    /// <summary>Screen-space reflections (near, calm-ish water; the sky and far land always come from the screen / probe).</summary>
    public bool ScreenSpaceReflections = true;
    /// <summary>Reflect the environment probe (<see cref="WorldEnvironment.Ibl"/>) when one is bound, instead of the sky colours.</summary>
    public bool UseProbe = true;
    /// <summary>Under-water fog colour and density (per metre).</summary>
    public Vector3 UnderwaterColor = new(0.018f, 0.105f, 0.125f);
    public float UnderwaterDensity = 0.05f;
    /// <summary>[wyrdmark-ocean] Painted ripples on top of the FFT waves (WYRDMARK's surface.ts: two scrolling ripple tiles of
    /// 13 m and 4.7 m, a 1.6 m one near the camera, their slope from the wind and the sea state): 0 = off (the FFT's own
    /// capillary detail, <see cref="DetailNormals"/>), 1 = surface.ts. Rippled water also scatters the screen-space reflection.</summary>
    public float RippleNormals;
    /// <summary>[wyrdmark-ocean] true (default): the foam is a diffuse surface lit by the engine (the sun with its shadows, the
    /// ambient, torches). false: surface.ts's soft foam light — the ambient and half the sun on a white-grey froth (never a
    /// hard white line on the beach).</summary>
    public bool FoamSceneLit = true;
    /// <summary>[wyrdmark-ocean] The sun's (moon's) highlight: false (default) = the engine's specular (GGX from the waves'
    /// unresolved slopes); true = surface.ts's glitter — a broad GGX sheen plus tight glints (α² 0.0016 + 0.012·wind + 0.01·sea).
    /// Other lights keep the engine's specular either way.</summary>
    public bool TwoLobeGlitter;
    /// <summary>[ocean4] The sun's shadow on the water (hulls, cliffs, trees): true (default); false = none, as in surface.ts
    /// (and one shadow-map lookup less per pixel).</summary>
    public bool SunShadow = true;
    /// <summary>[ocean4] Object detection (surface.ts's objFac): where the seabed map, read on a grid of this spacing (m; 0 = off),
    /// is over 2.5 m deeper than the depth the camera sees under the surface, something stands in the water (a hull, a rock, a
    /// wading body — or a bank the grid can't resolve): no shore line or surf bands around it, the water keeps its deep colour,
    /// no waterline. WYRDMARK: its 33 m world-map grid (<see cref="ObjectGridOrigin"/>), which also keeps steep beaches bare.</summary>
    public float ObjectGrid;
    /// <summary>[ocean4] World xz of one point of the object-detection grid.</summary>
    public Vector2 ObjectGridOrigin;
    // (with TwoLobeGlitter on and FoamSceneLit off the surface lights itself: the engine's light loop is skipped — no torch
    //  glints or torch-lit foam on the water, as in surface.ts; the sun's shadow still darkens it)
}

/// <summary>[wyrdmark-ocean] A regional water look (<see cref="OceanComponent.Regions"/>, weighted per pixel by
/// <see cref="OceanComponent.RegionMap"/>): the water's colour, clarity and surface where it differs from the open sea —
/// a murky fen, a boiling sea, an icy sea, river water. Presets: <see cref="Rotfen"/>, <see cref="Cinderwaste"/>,
/// <see cref="Frostmark"/>, <see cref="River"/>, <see cref="Lake"/> (WYRDMARK's ocean/surface.ts biome waters).</summary>
public sealed class OceanRegionLook
{
    /// <summary>Absorption per metre (rgb) and scattering turbidity per metre (as <see cref="OceanLook"/>).</summary>
    public Vector3 Absorption = new(0.42f, 0.105f, 0.085f);
    public float Turbidity = 0.16f;
    public Vector3 ShallowColor = new(0.05f, 0.50f, 0.46f), DeepColor = new(0.005f, 0.022f, 0.065f);
    public Vector3 CrestColor = new(0.05f, 0.58f, 0.44f);
    public float CrestLight = 1f;
    /// <summary>Multiplier of the Fresnel reflection, and the reflection's tint.</summary>
    public float Reflectivity = 1f;
    public Vector3 ReflectionTint = Vector3.One;
    /// <summary>Multipliers: caustics on the bottom, shore foam, the milky veil under thin foam, the sun's glitter.</summary>
    public float Caustics = 1f, ShoreFoam = 1f, Milk = 1f, Glitter = 1f;
    /// <summary>Foam albedo tint.</summary>
    public Vector3 FoamTint = Vector3.One;
    /// <summary>0…1: still water — the fine ripple normals fade (standing fen water, rivers). The waves' height belongs in
    /// <see cref="OceanShoreMap.Openness"/>.</summary>
    public float Calm;
    /// <summary>Light glowing up from below (emitted radiance, strongest in the troughs) and boiling bubble rings 0…1.</summary>
    public Vector3 Glow;
    public float Boil;
    /// <summary>A floating film (scum, duckweed): albedo and amount 0…1; slush ice: albedo and amount 0…1.</summary>
    public Vector3 ScumColor = new(0.055f, 0.06f, 0.024f);
    public float Scum;
    public Vector3 IceColor = new(0.7f, 0.8f, 0.87f);
    public float Ice;

    /// <summary>Rotfen: black-brown standing water, opaque within a metre or two, scum and duckweed, dull reflections.</summary>
    public static OceanRegionLook Rotfen => new()
    {
        Absorption = new(1.5f, 1.25f, 1.9f),
        Turbidity = 0.9f,
        ShallowColor = new(0.04f, 0.042f, 0.02f),
        DeepColor = new(0.016f, 0.017f, 0.008f),
        CrestLight = 0f,
        Reflectivity = 0.92f,
        Caustics = 0f,
        ShoreFoam = 0.3f,
        Milk = 0.4f,
        Glitter = 0.4f,
        FoamTint = new(0.6f, 0.62f, 0.45f),
        Calm = 0.9f,
        Scum = 0.55f,
    };
    /// <summary>Cinderwaste: ash-dark boiling water, heat glowing up from below, bubble rings, a smoky dark reflection.</summary>
    public static OceanRegionLook Cinderwaste => new()
    {
        Absorption = new(1.0f, 1.05f, 1.1f),
        Turbidity = 0.9f,
        ShallowColor = new(0.035f, 0.022f, 0.016f),
        DeepColor = new(0.008f, 0.005f, 0.004f),
        CrestLight = 0.1f,
        Reflectivity = 0.5f,
        ReflectionTint = new(0.55f, 0.42f, 0.36f),
        Caustics = 0f,
        Milk = 0f,
        Glow = new(0.036f, 0.0084f, 0.0012f),
        Boil = 1f,
    };
    /// <summary>Frostmark: cold clear water, pale teal shallows, ink-blue deep, slush ice drifting.</summary>
    public static OceanRegionLook Frostmark => new()
    {
        Absorption = new(0.5f, 0.16f, 0.12f),
        ShallowColor = new(0.10f, 0.34f, 0.40f),
        DeepColor = new(0.008f, 0.03f, 0.06f),
        CrestColor = new(0.05f, 0.3f, 0.32f),
        Ice = 1f,
    };
    /// <summary>River water: clear green-brown fresh water, less surf, smoother.</summary>
    public static OceanRegionLook River => new()
    {
        Absorption = new(0.34f, 0.19f, 0.26f),
        ShallowColor = new(0.07f, 0.24f, 0.16f),
        DeepColor = new(0.012f, 0.035f, 0.03f),
        ShoreFoam = 0.5f,
        Calm = 0.6f,
    };
    /// <summary>A still inland lake: clear fresh water, green-teal shallows.</summary>
    public static OceanRegionLook Lake => new()
    {
        Absorption = new(0.30f, 0.12f, 0.14f),
        ShallowColor = new(0.06f, 0.30f, 0.26f),
        DeepColor = new(0.008f, 0.03f, 0.045f),
        ShoreFoam = 0.6f,
        Calm = 0.4f,
    };

    /// <summary>The look as the shader's 10 vec4s.</summary>
    internal void Pack(Span<Vector4> o, bool on)
    {
        o[0] = new(Absorption, Turbidity);
        o[1] = new(ShallowColor, CrestLight);
        o[2] = new(DeepColor, Reflectivity);
        o[3] = new(CrestColor, Caustics);
        o[4] = new(ReflectionTint, ShoreFoam);
        o[5] = new(Glow, Boil);
        o[6] = new(ScumColor, Scum);
        o[7] = new(IceColor, Ice);
        o[8] = new(FoamTint, Calm);
        o[9] = new(Milk, Glitter, on ? 1 : 0, 0);
    }
}

/// <summary>Frame statistics of an <see cref="OceanComponent"/> (allocation-free; ToString for logs).</summary>
public sealed class OceanStats
{
    public int Patches, Nodes, Triangles;
    public double CpuUpdateMs, SelectMs, WaveEvalMs, ComputeGpuMs, GpuUpdateMs;
    /// <summary>[wyrdmark-ocean] The update's CPU time on the main thread (its thread clock: what it costs, without the scheduler's
    /// share or a wait for the wave thread — <see cref="CpuUpdateMs"/> is wall time).</summary>
    public double CpuUpdateThreadMs;
    public long UpdateAllocBytes;
    /// <summary>BDV_OCEAN_ALLOC=1: the last update's allocations by section (waves, field, wakes, CDLOD, uniforms, under water).</summary>
    public readonly long[] AllocBySection = new long[6];
    public double GlUploadMs, GlMipMs, InteractionMs, FieldMs;
    /// <summary>[wyrdmark-ocean] Patches culled as dry land; no patch on screen this frame (no GPU work for the ocean).</summary>
    public int DryCulled;
    public bool GpuSkipped;
    /// <summary>[ocean4] Patches hidden behind the land; the last horizon rebuild's ms (job workers).</summary>
    public int Hidden;
    public double HorizonMs;
    public bool Compute;
    public override string ToString() =>
        $"{{\"patches\":{Patches},\"nodes\":{Nodes},\"tris\":{Triangles},\"cpuMs\":{CpuUpdateMs:F3},\"selectMs\":{SelectMs:F3},\"waveEvalMs\":{WaveEvalMs:F3},\"computeGpuMs\":{ComputeGpuMs:F3},\"gpuUpdateMs\":{GpuUpdateMs:F3},\"allocB\":{UpdateAllocBytes},\"glUploadMs\":{GlUploadMs:F3},\"glMipMs\":{GlMipMs:F3},\"compute\":{(Compute ? "true" : "false")},\"dryCulled\":{DryCulled},\"hidden\":{Hidden},\"horizonMs\":{HorizonMs:F2},\"gpuSkipped\":{(GpuSkipped ? "true" : "false")},\"allocBy\":[{AllocBySection[0]},{AllocBySection[1]},{AllocBySection[2]},{AllocBySection[3]},{AllocBySection[4]},{AllocBySection[5]}]}}";
}

/// <summary>
/// [wyrdmark-ocean] An open ocean. Add it to a node at the origin; it draws the sea to the horizon around the camera.
/// <code>
/// var ocean = new OceanComponent(seed: 7);
/// ocean.Sea.CopyFrom(OceanSeaState.FromSeaState(0.3f, windAngle));   // or edit Sea.WindSpeed … per frame (weather)
/// var node = new SimObject(w.NextId(), "ocean"); node.AddComponent(ocean); w.Scene.AddObject(node);
/// w.Environment.Pipeline.Enabled = true; w.Environment.Pipeline.OpaqueGrab = true;   // refraction, depth, SSR
/// float h = ocean.HeightAt(x, z);                    // gameplay queries (thread-safe; also on ocean.Waves)
/// ocean.Wake(bow, heading, speed, beam);              // every frame for a moving hull
/// </code>
/// <para>The waves are <see cref="Waves"/> (BdvEngine.Core, GPU-free): pass your own to share one with the simulation /
/// dedicated server. The clock is <see cref="Clock"/> (seconds; advanced by the frame's dt unless <see cref="AutoClock"/>
/// is off — set it from the host's clock in multiplayer).</para>
/// </summary>
public sealed class OceanComponent : BaseComponent
{
    private sealed class Data : IComponentData
    {
        public string Name { get; set; } = "Ocean"; public void SetFromJson(System.Text.Json.JsonElement json)
        {
        }
    }

    public readonly OceanWaves Waves;
    public OceanSeaState Sea => Waves.Sea;
    public OceanLook Look = new();
    public float SeaLevel
    {
        get => Waves.SeaLevel; set => Waves.SeaLevel = value;
    }
    public OceanShoreMap? Shore
    {
        get => Waves.Shore; set => Waves.Shore = value;
    }
    /// <summary>[wyrdmark-ocean] Where the region looks apply (per-pixel weights; null = the open-sea look everywhere).</summary>
    public OceanRegionMap? RegionMap;
    /// <summary>[wyrdmark-ocean] The looks the region map's four weights blend in (in order; null = that weight unused).</summary>
    public readonly OceanRegionLook?[] Regions = new OceanRegionLook?[4];
    /// <summary>The camera the surface follows (null = the world's).</summary>
    public Camera? Camera;
    /// <summary>Advance <see cref="Clock"/> by each frame's dt.</summary>
    public bool AutoClock = true;
    /// <summary>The wave clock (s).</summary>
    public double Clock;
    /// <summary>Weather the surface shows: rain 0..1 (rings), lightning flash 0..1.</summary>
    public float Rain, Flash;
    /// <summary>Sky radiance the water reflects when the probe is off / unbound and nothing on screen does (null = from the
    /// environment's sky gradient / clear colour). Set them from your sky every frame for an exact match.</summary>
    public Vector3? SkyZenith, SkyHorizon;
    /// <summary>Glow around the sun (or moon) in reflections; night 0..1 (moon glitter instead of sun).</summary>
    public float SunGlow = 0.5f, Night;
    /// <summary>[wyrdmark-ocean] The glow's colour (null = the sun light's colour / π) and its tight core (0 = the broad lobe
    /// only, surface.ts's sky).</summary>
    public Vector3? SunGlowColor;
    public float SunGlowCore = 0.6f;
    /// <summary>[wyrdmark-ocean] The scene's <see cref="WorldEnvironment.Ambient"/> × this = irradiance (the physical model's
    /// unit, which the water's light is computed from). 1 = a physical scene; π = a scene that writes its ambient for Lit / PBR
    /// materials as three.js's irradiance / π (WYRDMARK's atmos).</summary>
    public float AmbientScale = 1f;
    /// <summary>[wyrdmark-ocean] Water depth over the whole world (coarse is fine) for culling only: patches whose ground stands
    /// above the sea everywhere (beyond the waves' reach) are not drawn — the sea plane under an island costs nothing. The
    /// <see cref="Shore"/> map culls where it reaches; this one beyond it (null: no culling beyond the shore map).</summary>
    public OceanShoreMap? LandMap;
    /// <summary>[ocean4] Don't draw the sea the land hides from the camera: a horizon per azimuth from the ground the shore / land
    /// maps know (conservative: their lowest ground), rebuilt when the camera moves — a river in the next valley costs nothing,
    /// and a view whose water is all hidden does no ocean GPU work (no FFT pass). Needs <see cref="Shore"/> or <see cref="LandMap"/>.</summary>
    public bool Occlusion = true;
    private OceanHorizon? _horizon;
    /// <summary>Vertex spacing near the camera (m) and LOD range scale: quality.</summary>
    public float FinestSpacing
    {
        get => _surface?.FinestSpacing ?? _finest; set
        {
            _finest = value;
            if (_surface != null)
                _surface.FinestSpacing = value;
        }
    }
    public float RangeScale
    {
        get => _surface?.RangeScale ?? _rangeScale; set
        {
            _rangeScale = value;
            if (_surface != null)
                _surface.RangeScale = value;
        }
    }
    private float _finest = 0.25f, _rangeScale = 2.4f;
    /// <summary>Put the under-water effect (<see cref="UnderwaterEffect"/>) first in the frame pipeline's post chain (when the
    /// pipeline is on). Off: add <see cref="UnderwaterEffect"/> yourself where you want it.</summary>
    public bool AutoUnderwaterEffect = true;
    /// <summary>The under-water post effect (absorption, scattering, caustics, the waterline on the lens); weight 0 above water.</summary>
    public ShaderEffect UnderwaterEffect => _under ??= OceanUnderwater.Create(OceanTextures.Get());
    private ShaderEffect? _under;
    /// <summary>Draw the ocean (false: nothing on the GPU — no compute, no patches, no wakes; the CPU waves still run).</summary>
    public bool Visible = true;
    /// <summary>Sample the two long cascades with Catmull-Rom in the vertex shader (the CPU queries' filter; off = bilinear,
    /// a few percent under-shoot of band-edge waves near the camera).</summary>
    public bool VertexCatmullRom = true;
    /// <summary>Measure the compute pass's GPU time (WebGPU timestamps) into <see cref="Stats"/>.</summary>
    public bool TimeGpu;
    public readonly OceanStats Stats = new();
    /// <summary>The surface material (a physical material with the ocean's surface hook): tweak engine-side flags here.</summary>
    public Material Material => _mat!;

    private OceanGpu? _gpu;
    private OceanSurface? _surface;
    private Texture? _rgnTex;
    private OceanRegionMap? _rgnFor;
    private int _rgnVersion;
    private readonly Vector4[] _rgnPack = new Vector4[40];
    private static readonly OceanRegionLook _noLook = new();
    private Material? _mat;
    private SurfaceHook? _hook;
    internal static readonly string? DebugShading = Environment.GetEnvironmentVariable("BDV_OCEAN_DEBUG");   // (measurement only)
    private Texture? _shoreTex, _black;
    private int _shoreVersion = -1;
    private OceanShoreMap? _shoreFor;
    private readonly double[] _scroll = new double[10];
    private readonly float[] _var = new float[12];
    private readonly Vector4[] _var4 = new Vector4[3];
    private int _varVersion = -1;
    private OceanDryTest? _dryNear, _dryFar;
    private static readonly bool PatchLog = Environment.GetEnvironmentVariable("BDV_OCEAN_PATCHLOG") == "1";
    private int _logFrame;
    internal OceanInteraction? Interaction;
    /// <summary>The interactive wake / splash field (iWave around the camera).</summary>
    public bool Wakes
    {
        get => Interaction?.Enabled ?? false; set
        {
            if (Interaction != null)
                Interaction.Enabled = value;
        }
    }

    public OceanComponent(OceanWaves? waves = null, int seed = 1337) : base(new Data())
    {
        Waves = waves ?? new OceanWaves(seed);
    }

    public override void SetOwner(SimObject owner)
    {
        base.SetOwner(owner);
        if (_surface == null && Gfx.HasGpu)
            Build();
        if (_surface != null)
            owner.AddComponent(_surface.Instances);
    }

    private void Build()
    {
        _gpu = new OceanGpu(Waves);
        _gpu.Ensure();
        _hook = new SurfaceHook("bdv.ocean")
        {
            Uniforms = OceanShader.Uniforms,
            Varyings = OceanShader.Varyings,
            Attributes = OceanShader.Attributes,
            VertexHelpers = OceanShader.VertexHelpers,
            Vertex = OceanShader.Vertex,
            FragmentHelpers = VariantDefines(OcFull) + OceanShader.FragmentHelpers,   // [wyrdmark-perf-render] (every block: the full shader)
            Fragment = OceanShader.Fragment,
            Final = OceanShader.Final,
        };
        // measurement only (BDV_OCEAN_DEBUG): strip the shading to find what the draw costs — frag0 (vertex + raster, a flat
        // colour), nofinal (the surface inputs lit by the engine, no water body / reflection)
        switch (DebugShading)
        {
            case "frag0":
                _hook.Fragment = "albedo = vec3(0.1); metal = 0.0; alpha = 1.0; emissive = vec3(0.0); rough = 0.5;";
                _hook.Final = "color = vec3(0.05, 0.2, 0.3);";
                break;
            case "nofinal":
                _hook.Final = null;
                break;
        }
        // (measurement only) BDV_OCEAN_DEBUG=strip:a,b,… — the Final stage without some of its parts: refr (refraction +
        // caustics), caus, ssr, vp (the reflected direction's vanishing point), line (the waterline)
        if (DebugShading is string dsv && dsv.Contains("showobj"))   // (measurement only: object detection R, grid depth / 4 m G, depth seen / 1 m B)
            _hook.Final += "\n    color = vec3(oc_obj, clamp(v_oceanMapD / 4.0, 0.0, 1.0), clamp(oc_vDepth / 1.0, 0.0, 1.0)) * 0.4;";
        if (DebugShading is string ds && ds.Contains("strip:"))
            foreach (var part in ds[(ds.IndexOf("strip:", StringComparison.Ordinal) + 6)..].Split(','))
                switch (part)
                {
                    case "refr":
                        _hook.Final = _hook.Final!.Replace("        if (oc_grab) {\n            vec2 roff", "        if (false) {\n            vec2 roff");
                        break;
                    case "caus":
                        _hook.Final = _hook.Final!.Replace("if (!rsky && rDepth < 14.0", "if (false && rDepth < 14.0");
                        break;
                    case "ssr":
                        _hook.Final = _hook.Final!.Replace("&& ssrK > 0.004)", "&& ssrK > 2.0)");
                        break;
                    case "vp":
                        _hook.Final = _hook.Final!.Replace("if (oc_grab && got < 0.99) {", "if (false) {");
                        break;
                    case "line":
                        _hook.Final = _hook.Final!.Replace("if (oc_grab && !oc_skyB && oc_vDepth < 0.5) {", "if (false) {");
                        break;
                }
        _mat = Materials.New("__ocean_surface_" + Owner.GetHashCode()).WithPhysical(0f, 0.05f).WithSurfaceHook(_hook);
        lock (_live)
        if (!_live.Contains(this))
            _live.Add(this);   // [wyrdmark-perf-render] (RenderAB oceanfull)
        _mat.Ior = 1.333f;
        _mat.Blend = BlendMode.Alpha;
        _mat.DepthWrite = true;
        _mat.CastShadows = false;
        _mat.ReceiveShadows = true;
        _mat.FastShadowFilter = true;   // hull / cliff shadows on the water: one bilinear tap (the waves hide any penumbra)
        _mat.DoubleSided = true;
        _mat.ForceSinglePass = true;
        // (measurement only) BDV_OCEAN_DEBUG=…,cull — front faces only; …,opaque — no blending (drawn after the capture as a
        // "transmissive" material: lets the GPU's hidden-surface removal skip occluded water fragments)
        if (DebugShading is string dsm)
        {
            if (dsm.Contains("cull"))
                _mat.DoubleSided = false;
            if (dsm.Contains("nossr"))
                Look.ScreenSpaceReflections = false;
            var mm = System.Text.RegularExpressions.Regex.Match(dsm, @"shore=([0-9.]+)");
            if (mm.Success)
                _dbgShore = float.Parse(mm.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
            if (dsm.Contains("opaque"))
            {
                _mat.Blend = BlendMode.Opaque;
                _mat.Transmission = 1e-4f;
                _mat.Ior = 1f;
            }
        }
        _mat.RenderOrder = -1000;
        _mat.EnvIntensity = 1f;
        _black = Texture.CreateData("__ocean_black", 1, 1, new float[] { 0, 0, 0, 0 }, TextureFormat.RGBA, register: false);
        _mat.Set("u_oceanDisp", _gpu.Displacement).Set("u_oceanDeriv", _gpu.Derivatives).Set("u_oceanTex", OceanTextures.Get())
            .Set("u_sceneColor", SceneTextures.Color).Set("u_sceneDepth", SceneTextures.Depth)
            .Set("u_oceanShore", _black).Set("u_oceanDyn", _black).Set("u_oceanRegion", _black);
        _surface = new OceanSurface(_mat) { FinestSpacing = _finest, RangeScale = _rangeScale };
        Interaction = new OceanInteraction();
    }

    // ───────────────────────────── gameplay API ─────────────────────────────

    /// <summary>Surface height at world (x, z) now (thread-safe).</summary>
    public float HeightAt(float x, float z) => Waves.HeightAt(x, z);
    /// <summary>Unit surface normal (thread-safe).</summary>
    public Vector3 NormalAt(float x, float z) => Waves.NormalAt(x, z);
    /// <summary>Water velocity at the surface (orbital motion, m/s; thread-safe).</summary>
    public Vector3 VelocityAt(float x, float z) => Waves.VelocityAt(x, z);
    public void Sample(float x, float z, out OceanSample s) => Waves.Sample(x, z, out s);

    /// <summary>A moving hull this frame: bow wave, V wake, churned stern trail (call every frame while it moves).</summary>
    public void Wake(Vector3 bow, Vector3 heading, float speed, float beam) => Interaction?.Wake(bow, heading, speed, beam);
    /// <summary>Something hits the water: rings + foam (radius m, strength ~1 for a body).</summary>
    public void Splash(Vector3 p, float radius = 0.7f, float strength = 1f) => Interaction?.Splash(p, radius, strength);
    /// <summary>A gentle disturbance (swim strokes, oars, floating bodies).</summary>
    public void Ripple(Vector3 p, float strength = 1f, float radius = 0.6f) => Interaction?.Ripple(p, strength, radius);

    // ───────────────────────────── frame ─────────────────────────────

    // (measurement only) BDV_OCEAN_AB=<feature>: flip the feature every 30 frames in this process and report the frame interval
    // and GPU frame time of each state (drift / load / GPU clocks cancel out: A and B alternate within the same minute).
    // Features: ocean (draw it at all), cull (front faces only), and any registered with RegisterAb.
    private static readonly string? AbFeature = Environment.GetEnvironmentVariable("BDV_OCEAN_AB") is { Length: > 0 } abf ? abf : null;
    private static readonly Dictionary<string, Action<OceanComponent, bool>> _abFlips = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ocean"] = (o, b) => o._abHidden = b,
        ["cull"] = (o, b) => { if (o._mat != null) o._mat.DoubleSided = !b; },
        ["fft"] = (o, b) => o._abNoFft = b,
        ["occ"] = (o, b) => o._abNoOcc = b,
        ["spacing"] = (o, b) => o.FinestSpacing = b ? 0.5f : 0.25f,
        ["range"] = (o, b) => o.RangeScale = b ? 1.6f : 2.4f,
        ["spacing2"] = (o, b) => o.FinestSpacing = b ? 1f : 0.25f,
        ["ssr"] = (o, b) => o.Look.ScreenSpaceReflections = !b,
        ["flat"] = (o, b) => o.AbShading(b ? "flat" : null),
        ["nofinal"] = (o, b) => o.AbShading(b ? "nofinal" : null),
        ["s:refr"] = (o, b) => o._abDbg.X = b ? 1 : 0,
        ["s:shadow"] = (o, b) => o._abDbg.Y = b ? 1 : 0,
        ["s:vp"] = (o, b) => o._abDbg.Z = b ? 1 : 0,
        ["s:line"] = (o, b) => o._abDbg.W = b ? 1 : 0,
        ["s:ripple"] = (o, b) => o._abDbg2.X = b ? 1 : 0,
        ["s:shore"] = (o, b) => o._abDbg2.Y = b ? 1 : 0,
        ["s:lace"] = (o, b) => o._abDbg2.Z = b ? 1 : 0,
    };
    private Vector4 _abDbg, _abDbg2;
    private bool _abNoFft, _abNoOcc;
    private float _dbgShore = -1;   // (measurement only: BDV_OCEAN_DEBUG=shore=x)
    private string? _abFrag, _abFinal;
    private void AbShading(string? mode)
    {
        if (_hook == null)
            return;
        _abFrag ??= _hook.Fragment;
        _abFinal ??= _hook.Final;
        _hook.Fragment = mode == "flat" ? "albedo = vec3(0.1); metal = 0.0; alpha = 1.0; emissive = vec3(0.0); rough = 0.5;" : _abFrag;
        _hook.Final = mode == "flat" ? "color = vec3(0.05, 0.2, 0.3);" : mode == "nofinal" ? null : _abFinal;
    }
    /// <summary>(measurement only) A feature BDV_OCEAN_AB can flip: called with true for the B blocks.</summary>
    public static void RegisterAb(string name, Action<OceanComponent, bool> flip) => _abFlips[name] = flip;
    private bool _abHidden, _abB;
    private int _abFrame, _abBlocks;
    private long _abLast, _abGpuSeen;
    private readonly double[] _abSum = new double[4]; private readonly int[] _abN = new int[4];
    private readonly List<double>[] _abInt = { new(), new() }, _abGpu = { new(), new() };
    internal static bool AbB;   // (the B state, for shader-side features read by SetUniforms)

    private void AbStep()
    {
        long now = Stopwatch.GetTimestamp();
        int ph = _abFrame % 30;
        if (_abLast != 0 && ph >= 6)   // (the first frames of a block may still carry the other state's GPU work)
        {
            int k = _abB ? 1 : 0;
            _abInt[k].Add(Stopwatch.GetElapsedTime(_abLast, now).TotalMilliseconds);
            if (Gfx.Rhi is { } rhi && rhi.GpuFrameSamples != _abGpuSeen && rhi.GpuFrameMs > 0)
            {
                _abGpuSeen = rhi.GpuFrameSamples;
                _abGpu[k].Add(rhi.GpuFrameMs);
            }
        }
        _abLast = now;
        if (++_abFrame % 30 == 0)
        {
            _abB = !_abB;
            _abBlocks++;
            if (_abFlips.TryGetValue(AbFeature!, out var f))
                f(this, _abB);
            AbB = _abB;
            if (_abBlocks % 8 == 0)
            {
                static double Med(List<double> l)
                {
                    if (l.Count == 0)
                        return 0;
                    var a = l.ToArray();
                    Array.Sort(a);
                    return a[a.Length / 2];
                }
                Console.WriteLine(FormattableString.Invariant($"[ocean.ab] {AbFeature} blocks {_abBlocks}: A interval {Med(_abInt[0]):F2} gpu {Med(_abGpu[0]):F2} (n {_abInt[0].Count}) | B interval {Med(_abInt[1]):F2} gpu {Med(_abGpu[1]):F2} (n {_abInt[1].Count}) | B−A interval {Med(_abInt[1]) - Med(_abInt[0]):F2} gpu {Med(_abGpu[1]) - Med(_abGpu[0]):F2}"));
            }
        }
    }

    public override void Update(double deltaTime)
    {
        if (AbFeature != null)
            AbStep();
        long t0 = Stopwatch.GetTimestamp(), a0 = GC.GetAllocatedBytesForCurrentThread();
        double c0 = ThreadCpu.Ms();
        float dt = (float)Math.Clamp(deltaTime, 0, 0.25);
        if (AutoClock)
            Clock += dt;
        Waves.Update(Clock);
        AllocMark(0, a0);
        if (_surface == null || _gpu == null || _mat == null)
            return;
        var world = Owner?.Scene?.World;
        var cam = Camera ?? world?.Camera;
        if (cam == null)
            return;
        var env = world != null ? world.Environment : null;

        _surface.Instances.Count = 0;
        if (!Visible || _abHidden)
        {
            Stats.Patches = 0;
            Stats.CpuUpdateMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            Stats.CpuUpdateThreadMs = ThreadCpu.Ms() - c0;
            return;
        }
        // [wyrdmark-ocean] select first: with no patch on screen (no sea in view, or all of it under the land) the frame does no
        // GPU work for the ocean at all — no FFT pass, no wakes, no draw
        int vw = Math.Max(1, Gfx.FramebufferWidth), vh = Math.Max(1, Gfx.FramebufferHeight);
        var view = cam.ViewMatrix;
        var proj = cam.ProjectionMatrix(vw, vh);
        var vp = view * proj;
        float rms = Waves.Applied.RmsHeight > 0 ? Waves.Applied.RmsHeight : 0.0054f * Waves.Applied.WindSpeed * Waves.Applied.WindSpeed;
        long s0 = Stopwatch.GetTimestamp();
        long asel = GC.GetAllocatedBytesForCurrentThread();
        if (Waves.Shore is { } sm)
            (_dryNear ??= new OceanDryTest()).Update(sm);
        if (LandMap is { } lm)
            (_dryFar ??= new OceanDryTest()).Update(lm);
        // [ocean4] the land's horizon from the camera (rebuilt when it moves): patches hidden behind the hills are not drawn
        if (Occlusion && !Underwater)
            (_horizon ??= new OceanHorizon()).Update(cam.Position, Waves.Shore, LandMap, SeaLevel);
        _surface.Select(cam.Position, vp, SeaLevel, rms * 5f + 1f, Waves.Shore != null ? _dryNear : null, LandMap != null ? _dryFar : null,
            Occlusion && !Underwater && !_abNoOcc ? _horizon : null, cam.Far * 2f);   // (×2: a frustum corner's ray reaches √(1 + tan²) × the far plane)
        Stats.Hidden = _surface.Hidden;
        Stats.HorizonMs = _horizon?.BuildMs ?? 0;
        AllocMark(3, asel);
        Stats.SelectMs = Stopwatch.GetElapsedTime(s0).TotalMilliseconds;
        Stats.DryCulled = _surface.DryCulled;
        if (PatchLog && ++_logFrame == 200)   // (diagnostics: BDV_OCEAN_PATCHLOG=1 — the selected patches once, with the maps' deepest water)
        {
            var d = _surface.Patch.Data;
            for (int i = 0; i < _surface.Count; i++)
            {
                float x0 = d[i * 4], z0 = d[i * 4 + 1], sz = d[i * 4 + 2] * OceanSurface.Grid;
                string nr = _dryNear != null && Waves.Shore != null && _dryNear.Covers(x0, z0, x0 + sz, z0 + sz) ? $"near {_dryNear.Deepest(x0, z0, x0 + sz, z0 + sz):F1}" : "near -";
                string fr = _dryFar != null && LandMap != null && _dryFar.Covers(x0, z0, x0 + sz, z0 + sz) ? $"far {_dryFar.Deepest(x0, z0, x0 + sz, z0 + sz):F1}" : "far -";
                Console.WriteLine($"[ocean.patch] ({x0:F0}, {z0:F0}) size {sz:F0} level {d[i * 4 + 3]:F0} · {nr} · {fr}");
            }
            Console.WriteLine($"[ocean.patch] {_surface.Count} patches, {_surface.DryCulled} dry-culled, land map {(LandMap != null ? "on" : "off")}");
        }
        if (_surface.Count > 0 && !_abNoFft)
        {
            _gpu.TimeGpu = TimeGpu;
            long g0 = Stopwatch.GetTimestamp();
            long ag = GC.GetAllocatedBytesForCurrentThread();
            _gpu.Update(dt);
            AllocMark(1, ag);
            Stats.FieldMs = Stopwatch.GetElapsedTime(g0).TotalMilliseconds;
            if (!_gpu.Compute)
            {
                _mat.Set("u_oceanDisp", _gpu.Displacement).Set("u_oceanDeriv", _gpu.Derivatives);
                Stats.GlUploadMs = _gpu.GlUploadMs;
                Stats.GlMipMs = _gpu.GlMipMs;
            }
            long i0 = Stopwatch.GetTimestamp();
            long ai = GC.GetAllocatedBytesForCurrentThread();
            Interaction?.Update(dt, cam.Position, SeaLevel);
            AllocMark(2, ai);
            Stats.InteractionMs = Stopwatch.GetElapsedTime(i0).TotalMilliseconds;
            Stats.GpuUpdateMs = Stopwatch.GetElapsedTime(g0).TotalMilliseconds;
        }
        else
        {
            Stats.FieldMs = Stats.InteractionMs = Stats.GpuUpdateMs = 0;
            Stats.GlUploadMs = Stats.GlMipMs = 0;
        }
        Stats.GpuSkipped = _surface.Count == 0;
        long au = GC.GetAllocatedBytesForCurrentThread();
        SetUniforms(dt, cam, vp, env, rms);
        AllocMark(4, au);
        long aw = GC.GetAllocatedBytesForCurrentThread();
        if (env != null)
        {
            var post = env.Pipeline.Post;
            if (AutoUnderwaterEffect && env.Pipeline.Enabled && !post.Effects.Contains(UnderwaterEffect))
                post.Insert(0, UnderwaterEffect);
            var toSun = -Vector3.Normalize(env.Sun.Direction);
            float sunLight = MathX.Clamp01(toSun.Y * 4f) * MathF.Min(1.5f, env.Sun.Color.Length() / 3f) * (1 - Night * 0.85f) * Look.Caustics;
            var fogLight = env.Ambient * 1.2f + env.Sun.Color * MathX.Clamp01(toSun.Y) * 0.25f;
            OceanUnderwater.Update(UnderwaterEffect, cam, vw, vh, Waves, Look, toSun, sunLight,
                new Vector4((float)_scroll[0] * 0.7f, (float)_scroll[1] * 0.7f, (float)_scroll[2] * 0.7f, (float)_scroll[3] * 0.7f), fogLight);
        }

        AllocMark(5, aw);
        Stats.Patches = _surface.Count;
        Stats.Nodes = _surface.Nodes;
        Stats.Triangles = _surface.Count * OceanSurface.Grid * OceanSurface.Grid * 2;
        Stats.WaveEvalMs = Waves.LastEvalMs;
        Stats.Compute = _gpu.Compute;
        Stats.ComputeGpuMs = _gpu.Timer.Ms;
        Stats.CpuUpdateMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        Stats.CpuUpdateThreadMs = ThreadCpu.Ms() - c0;
        Stats.UpdateAllocBytes = GC.GetAllocatedBytesForCurrentThread() - a0;
    }

    private void SetUniforms(float dt, Camera cam, in Matrix4x4 vp, WorldEnvironment? env, float rms)
    {
        var m = _mat!;
        var a = Waves.Applied;
        float S = Math.Clamp((a.WindSpeed - 3f) / 21f, 0f, 1.1f);
        // shore map → texture (on change)
        var shore = Waves.Shore;
        if (shore != null && (shore != _shoreFor || shore.Version != _shoreVersion))
        {
            var rg = new float[shore.Width * shore.Height * 2];
            for (int i = 0; i < shore.Width * shore.Height; i++)
            {
                rg[i * 2] = shore.Depth[i];
                rg[i * 2 + 1] = shore.Openness[i];
            }
            _shoreTex?.Dispose();
            _shoreTex = Texture.CreateData("__ocean_shore", shore.Width, shore.Height, rg, TextureFormat.RG, register: false);
            m.Set("u_oceanShore", _shoreTex);
            _shoreFor = shore;
            _shoreVersion = shore.Version;
        }
        if (shore != null)
        {
            m.Set("u_oceanShoreXf", new Vector4(shore.Origin.X, shore.Origin.Y, 1f / shore.CellSize, 1));
            m.Set("u_oceanShoreDim", new Vector4(shore.Width, shore.Height, shore.OutsideDepth, 0));
        }
        else
            m.Set("u_oceanShoreXf", Vector4.Zero);
        // [wyrdmark-ocean] region looks: the weights → RGBA8 (filtered; on change), the looks packed every frame (live edits)
        var rgn = RegionMap;
        if (rgn != null && (rgn != _rgnFor || rgn.Version != _rgnVersion))
        {
            var px = new byte[rgn.Width * rgn.Height * 4];
            for (int i = 0; i < rgn.Width * rgn.Height; i++)
            {
                var wv = Vector4.Clamp(rgn.Weights[i], Vector4.Zero, Vector4.One) * 255f + new Vector4(0.5f);
                px[i * 4] = (byte)wv.X;
                px[i * 4 + 1] = (byte)wv.Y;
                px[i * 4 + 2] = (byte)wv.Z;
                px[i * 4 + 3] = (byte)wv.W;
            }
            _rgnTex?.Dispose();
            _rgnTex = Texture.CreateData("__ocean_regions", rgn.Width, rgn.Height, px, TextureFormat.RGBA,
                new TextureOptions { Srgb = false, Smooth = true, Mipmaps = false, Anisotropy = 1, Wrap = TextureWrap.Clamp }, register: false);
            m.Set("u_oceanRegion", _rgnTex);
            _rgnFor = rgn;
            _rgnVersion = rgn.Version;
        }
        if (rgn != null && _rgnTex != null)
        {
            m.Set("u_oceanRegionXf", new Vector4(rgn.Origin.X, rgn.Origin.Y, 1f / rgn.CellSize, 1));
            m.Set("u_oceanRegionDim", new Vector4(rgn.Width, rgn.Height, 0, 0));
            for (int k = 0; k < 4; k++)
                (Regions[k] ?? _noLook).Pack(_rgnPack.AsSpan(k * 10, 10), Regions[k] != null);
            m.Set("u_oceanRgn", _rgnPack);
        }
        else
            m.Set("u_oceanRegionXf", Vector4.Zero);
        m.Set("u_oceanL", new Vector4(OceanSpectrum.Sizes[0], OceanSpectrum.Sizes[1], OceanSpectrum.Sizes[2], SeaLevel));
        m.Set("u_oceanCasDepth", new Vector4(OceanShoreMap.CascadeDepth[0], OceanShoreMap.CascadeDepth[1], OceanShoreMap.CascadeDepth[2], _gpu!.Resolution));
        m.Set("u_oceanLod", _surface!.LodRanges);
        m.Set("u_oceanCam", new Vector4(cam.Position, (float)(Clock % 1024.0)));
        m.Set("u_oceanSea", new Vector4(S, rms, Math.Clamp(a.WindSpeed / 20f, 0f, 1f), Look.ScreenSpaceReflections ? 1 : 0));
        m.Set("u_oceanOpt", new Vector4(VertexCatmullRom ? 1 : 0, 0, 0, 0));
        if (Interaction != null && Interaction.Active && Interaction.Texture != null)
        {
            m.Set("u_oceanDyn", Interaction.Texture);
            m.Set("u_oceanDynXf", Interaction.Transform);
        }
        else
            m.Set("u_oceanDynXf", Vector4.Zero);
        m.SetUniform("u_oceanViewProj", vp);
        // sky
        Vector3 zen, hor;
        bool engineSky = false;
        if (SkyZenith is { } z && SkyHorizon is { } h)
        {
            zen = z;
            hor = h;
        }
        else if (env != null && env.SkyGradient.Enabled)
        {
            zen = env.SkyGradient.Zenith;
            hor = env.SkyGradient.Horizon;
            engineSky = true;
        }
        else
        {
            zen = env?.Sky ?? new Vector3(0.3f, 0.45f, 0.7f);
            hor = zen * 1.2f;
        }
        m.Set("u_oceanSkyZ", new Vector4(zen, Look.UseProbe ? 1 : 0));
        m.Set("u_oceanSkyH", new Vector4(hor, engineSky ? 1 : 0));
        var sunDir = env != null ? -Vector3.Normalize(env.Sun.Direction) : Vector3.UnitY;
        var sunCol = env?.Sun.Color ?? Vector3.One;
        m.Set("u_oceanSunDisc", new Vector4(sunDir, SunGlow));
        m.Set("u_oceanSunGlow", new Vector4(SunGlowColor ?? sunCol, Night));
        // water
        var L = Look;
        m.Set("u_oceanSigma", new Vector4(L.Absorption, L.Turbidity));
        m.Set("u_oceanShallow", new Vector4(L.ShallowColor, L.Refraction));
        m.Set("u_oceanDeep", new Vector4(L.DeepColor, L.Caustics));
        m.Set("u_oceanSss", new Vector4(L.CrestColor, L.CrestLight));
        m.Set("u_oceanFoamC", new Vector4(L.FoamColor, L.Foam));
        m.Set("u_oceanFoamW", new Vector4(L.WhitecapWeights, _dbgShore >= 0 ? _dbgShore : L.ShoreFoam));
        m.Set("u_oceanUnder", new Vector4(L.UnderwaterColor, L.UnderwaterDensity));
        m.Set("u_oceanObj", new Vector4(Waves.Shore != null ? L.ObjectGrid : 0, L.ObjectGridOrigin.X, L.ObjectGridOrigin.Y, 0));   // [ocean4]
        m.Set("u_oceanTs", new Vector4(L.RippleNormals, L.FoamSceneLit ? 0 : 1, L.TwoLobeGlitter ? 1 : 0, SunGlowCore));   // [wyrdmark-ocean]
        // [wyrdmark-ocean] surface.ts lighting (its glitter + its foam light): nothing of the engine's light loop is used — skip it
        if (L.TwoLobeGlitter && !L.FoamSceneLit)
            m.Define("SURFACE_SELF_LIT");
        else
            m.Undefine("SURFACE_SELF_LIT");
        float wa = a.WindDirection;
        m.Set("u_oceanWind", new Vector4(MathF.Cos(wa), MathF.Sin(wa), Rain, Flash));
        // texture scrolls, integrated (a wind change never makes them jump)
        float wx = MathF.Cos(wa), wz = MathF.Sin(wa), ws = 0.6f + 0.8f * Math.Clamp(a.WindSpeed / 20f, 0f, 1f);
        Span<float> inc = stackalloc float[10] { wx * 0.045f * ws, wz * 0.045f * ws, (-wz * 0.07f + wx * 0.05f) * ws, (wx * 0.07f + wz * 0.05f) * ws, 0.01f, 0.18f, 0.031f, -0.021f,
            wx * 0.12f * ws, wz * 0.12f * ws };   // [wyrdmark-ocean] (+ the near ripple tile's scroll: surface.ts uScrB.xy)
        for (int i = 0; i < 10; i++)
        {
            _scroll[i] += inc[i] * dt;
            _scroll[i] -= Math.Floor(_scroll[i]);
        }
        m.Set("u_oceanScrA", new Vector4((float)_scroll[0], (float)_scroll[1], (float)_scroll[2], (float)_scroll[3]));
        m.Set("u_oceanScrB", new Vector4((float)_scroll[4], (float)_scroll[5], (float)_scroll[6], (float)_scroll[7]));
        m.Set("u_oceanScrC", new Vector4((float)_scroll[8], (float)_scroll[9], L.SunShadow ? 1 : 0, AmbientScale));   // [wyrdmark-ocean] [ocean4] .z
        m.Set("u_oceanDbg", _abDbg).Set("u_oceanDbg2", _abDbg2);   // [ocean4] (measurement only: zero unless BDV_OCEAN_AB s:…)
        // unresolved slope variance per octave (on spectrum change)
        if (_varVersion != Waves.AppliedVersion)
        {
            OceanSpectrum.SlopeVarianceOctaves(Waves.AppliedParams, OceanSpectrum.RadialK0, _var);
            for (int i = 0; i < 3; i++)
                _var4[i] = new Vector4(_var[i * 4], _var[i * 4 + 1], _var[i * 4 + 2], _var[i * 4 + 3]);
            _varVersion = Waves.AppliedVersion;
        }
        m.Set("u_oceanVar", _var4);
        bool under = cam.Position.Y < Waves.HeightAt(cam.Position.X, cam.Position.Z);
        m.Set("u_oceanMisc", new Vector4((float)OceanSpectrum.RadialK0, L.BaseRoughness, under ? 1 : 0, L.DetailNormals));
        Underwater = under;
        SelectVariant(NeededBlocks(S, under, rgn != null && _rgnTex != null));   // [wyrdmark-perf-render]
    }

    // ── [wyrdmark-perf-render] specialised variants of the water shader ──
    // The surface shader has blocks only some frames run, each behind a uniform-driven guard: the view from below (camera under
    // water), the roughness variance loop (without surface.ts's glitter) / the glitter, whitecaps and wind streaks (rough seas),
    // rain rings, capillary detail, the region looks' boiling / scum / ice. A variant leaves out (#if OC_*) the blocks whose
    // guard is false for this frame — every pixel the same — and draws ~0.4 ms faster at the coast board (the full shader's
    // register footprint is sized for all of them). The switch waits until the variant's programs are made on a worker thread
    // (Material.PrepareSurfaceHook); a frame that needs a left-out block draws the full shader at once.
    internal const int OcUnder = 1, OcVar = 2, OcGlitter = 4, OcCaps = 8, OcStreak = 16, OcRain = 32, OcDetail = 64, OcBoil = 128, OcScum = 256, OcIce = 512, OcFull = 1023;
    private static readonly string[] OcNames = { "OC_UNDER", "OC_VAR", "OC_GLITTER", "OC_CAPS", "OC_STREAK", "OC_RAIN", "OC_DETAIL", "OC_BOIL", "OC_SCUM", "OC_ICE" };
    internal static string VariantDefines(int mask)
    {
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < OcNames.Length; i++)
            sb.Append("#define ").Append(OcNames[i]).Append((mask & (1 << i)) != 0 ? " 1\n" : " 0\n");
        return sb.ToString();
    }
    /// <summary>Off: <c>BDV_OCEAN_VARIANTS=0</c> (and under the measurement switches); <see cref="FullVariantAB"/> (bench "oceanfull").</summary>
    internal static readonly bool VariantsEnv = Environment.GetEnvironmentVariable("BDV_OCEAN_VARIANTS") != "0";
    internal static bool FullVariantAB;
    private readonly Dictionary<int, SurfaceHook> _ocVariants = new();
    private int _ocCur = OcFull, _ocWant = OcFull;
    private double _ocWantSince;
    /// <summary>The variant drawn (<see cref="OcFull"/> = every block) and the switches so far.</summary>
    public int Variant => _ocCur;
    public int VariantSwitches
    {
        get; private set;
    }

    private int NeededBlocks(float S, bool under, bool regions)
    {
        var L = Look;
        int f = 0;
        if (under)
            f |= OcUnder;
        if (L.TwoLobeGlitter)
            f |= OcGlitter;
        else
            f |= OcVar;
        if (S > 0.15f)
            f |= OcCaps;
        if (S > 0.35f)
            f |= OcStreak;
        if (Rain > 0.01f)
            f |= OcRain;
        if (L.DetailNormals > 0f)
            f |= OcDetail;
        if (regions)
            for (int k = 0; k < 4; k++)
                if (Regions[k] is { } r)
                {
                    if (r.Boil > 0f)
                        f |= OcBoil;
                    if (r.Scum > 0f)
                        f |= OcScum;
                    if (r.Ice > 0f)
                        f |= OcIce;
                }
        return f;
    }

    private void SelectVariant(int need)
    {
        if (_mat == null || _hook == null)
            return;
        if (!VariantsEnv || FullVariantAB || DebugShading != null || AbFeature != null)
        {
            UseVariant(OcFull);
            return;
        }   // (the wanted variant keeps its settle time)
        double now = System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;
        if ((need & ~_ocCur) != 0)
        {
            UseVariant(OcFull);
            _ocWant = need;
            _ocWantSince = now;
            return;
        }   // a needed block left out: the full shader at once
        if (need == _ocCur)
        {
            _ocWant = need;
            return;
        }
        if (need != _ocWant)
        {
            _ocWant = need;
            _ocWantSince = now;
            return;
        }
        if (now - _ocWantSince < 0.75)
            return;
        if (!_ocVariants.TryGetValue(need, out var h))
            _ocVariants[need] = h = VariantHook(need);
        if (_mat.PrepareSurfaceHook(h))
            UseVariant(need);   // (made on a worker; until then the current one draws)
    }

    private SurfaceHook VariantHook(int mask) => new("bdv.ocean." + mask.ToString("x3", System.Globalization.CultureInfo.InvariantCulture))
    {
        Uniforms = _hook!.Uniforms,
        Varyings = _hook.Varyings,
        Attributes = _hook.Attributes,
        VertexHelpers = _hook.VertexHelpers,
        Vertex = _hook.Vertex,
        FragmentHelpers = VariantDefines(mask) + OceanShader.FragmentHelpers,
        Fragment = OceanShader.Fragment,
        Final = OceanShader.Final,
    };

    private static readonly List<OceanComponent> _live = new();
    private int _ocAbSaved = -1;
    /// <summary>(in-frame proof, BDV_AB=oceanfull) B = the full water shader this very frame.</summary>
    private static void AbFull(bool on)
    {
        FullVariantAB = on;
        foreach (var o in _live)
        {
            if (on)
            {
                o._ocAbSaved = o._ocCur;
                o.UseVariant(OcFull);
            }
            else if (o._ocAbSaved >= 0)
            {
                if (o._ocAbSaved != OcFull)
                    o.UseVariant(o._ocAbSaved);
                o._ocAbSaved = -1;
            }
        }
    }
    static OceanComponent()
    {
        RenderAB.Register("oceanfull", AbFull);
    }

    private void UseVariant(int mask)
    {
        if (mask == _ocCur)
            return;
        _mat!.SurfaceHook = mask == OcFull ? _hook : _ocVariants[mask];
        _ocCur = mask;
        VariantSwitches++;
        if (VariantLog)
            Console.WriteLine($"[ocean] variant {mask:x3} ({VariantSwitches} switches)");
    }
    internal static readonly bool VariantLog = Environment.GetEnvironmentVariable("BDV_OCEAN_VARIANTS") == "log";

    /// <summary>[gate] Cascade <paramref name="c"/>'s displacement texture as drawn this frame (mip 0): RGBA floats (Dx, Dy, Dz,
    /// foam), row-major, <see cref="GpuResolution"/>² texels. WebGPU: a blocking readback; GL: the uploaded CPU field.</summary>
    public float[]? DebugReadDisplacement(int c)
    {
        if (_gpu == null || !_gpu.Ready)
            return null;
        if (Gfx.Rhi is { } rhi)
        {
            rhi.Flush();
            var raw = rhi.ReadTextureLevel(_gpu.Displacement.GlHandle, 0, c);
            int n = _gpu.Resolution * _gpu.Resolution * 4;
            var f = new float[n];
            if (raw.Length >= n * 4)
            {
                for (int i = 0; i < n; i++)
                    f[i] = BitConverter.ToSingle(raw, i * 4);
                return f;
            }
            if (raw.Length >= n * 2)
            {
                for (int i = 0; i < n; i++)
                    f[i] = (float)BitConverter.ToHalf(raw, i * 2);
                return f;
            }
            return null;
        }
        return _gpu.GlLast[c] is { } gl ? (float[])gl.Clone() : null;
    }
    public int GpuResolution => _gpu?.Resolution ?? 0;
    /// <summary>[gate] Wave time of the field the GPU draws now (WebGPU: this frame's clock; GL: the uploaded snapshot's).</summary>
    public double GpuFieldTime => _gpu is { Compute: false } g ? g.GlTime : Waves.Time;
    public bool GpuCompute => _gpu?.Compute ?? false;

    /// <summary>The camera was below the surface last frame (the underwater effect reads it).</summary>
    public bool Underwater
    {
        get; private set;
    }

    /// <summary>[stats] BDV_OCEAN_ALLOC=1: bytes the last update allocated per section (waves, field, wakes, CDLOD,
    /// uniforms, under-water effect), in <see cref="OceanStats.AllocBySection"/>.</summary>
    private static readonly bool AllocTrace = Environment.GetEnvironmentVariable("BDV_OCEAN_ALLOC") == "1";
    private void AllocMark(int i, long since)
    {
        if (AllocTrace)
            Stats.AllocBySection[i] = GC.GetAllocatedBytesForCurrentThread() - since;
    }

    public override void Unload()
    {
        if (_surface != null)
            Owner?.RemoveComponent(_surface.Instances);
        lock (_live)
            _live.Remove(this);   // [wyrdmark-perf-render]
    }
}
