#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
#:property AllowUnsafeBlocks=true
// [wyrdmark-post] The post-2 gate scenes (tools/check_postfx2.cs): froxel volumetric fog, GTAO, TAA, auto-exposure, bokeh
// DOF and the baked 3D-LUT grade, on a WYRDMARK-like test set (the post agent's /viewer.html?view=post: a grove with a
// canopy for god rays, rocks and crates for contact AO, a campfire for bloom and light in the fog, eyes in the tree line).
//
//   dotnet run sketches/postfx2_test.cs -- --shot /tmp/p.png --size 1280x720 --nostats --scene forest --tod 16.6
//   scenes: forest | open | camp        biomes: --biome hearth|gloam|fen|peaks|steppe|veil|cinder|frost|sea
//   toggles: --nofog --noao --nodof --taa --noae --nolut --nobloom --mist D --lantern R --debug N --stats --msaa N
using BdvEngine;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Text.Json;
using System.IO;

var cli = Environment.GetCommandLineArgs();
string scene = Arg("--scene") ?? "forest";
string biome = Arg("--biome") ?? (scene == "forest" ? "gloam" : "hearth");
float tod = Num("--tod", scene == "camp" ? 21.5f : 16.6f);
bool stats = Has("--stats");
int frame = 0;
AutoExposureEffect? ae = null;
GtaoEffect? gtao = null;
DepthOfFieldEffect? dof = null;
TaaEffect? taa = null;
SunShaftsEffect? shafts = null;
VolumetricSunEffect? sunFx = null;   // [look2] the sun march (off unless a variant turns it on)
ColorGradingLut? grade = null;
var rng = new Random(7);
// --batch DIR: render every gate variant of this scene in ONE process (settings toggled at run time, each captured as
// DIR/<name>.ppm) — tools/check_postfx2.cs runs three of these per backend instead of ~30 launches
string? batchDir = Arg("--batch");
ColorGradingLut? lutNeutral = null; ToneMapEffect? curveFx = null; ShaderEffect? vignette = null; BloomEffect? bloomFx = null;
ObjectHandle? glassObj = null;
ObjectHandle? veilObj = null; Material? veilMat = null; var starObjs = new List<SimObject>();   // [wyrdmark-fp-look]
LutLayer? invLayer = null, cubeLayer = null;
var steps = new List<(string name, Action<World> apply, int settle)>();
int stepIdx = -1, stepAt = 0;
bool batchNext = false;
var particleObjs = new List<SimObject>();
VolumetricFogSettings? fogS = null;

Sketch.Run(setup: w =>
{
    GlslMeshShader.TimeOverride = 1.25f;
    var cam = w.Camera;
    cam.Perspective(fovDegrees: Num("--fov", 55), near: 0.2f, far: 6000f);
    float yaw = Num("--yaw", 0) * MathF.PI / 180f, pitch = Num("--pitch", 4) * MathF.PI / 180f;
    var eye = new Vector3(Num("--cx", 0), Num("--cy", 2.0f), Num("--cz", 11));
    cam.Position = eye;
    cam.Target = eye + new Vector3(MathF.Sin(yaw) * MathF.Cos(pitch), MathF.Sin(pitch), -MathF.Cos(yaw) * MathF.Cos(pitch)) * 10f;

    var env = w.Environment;
    var rp = env.Pipeline;
    rp.Enabled = true;
    rp.Msaa = (int)Num("--msaa", 4);
    rp.Stats.GpuTiming = stats;

    // time of day → WYRDMARK's ENV (sun / moon direction, day / dusk / night weights) and its biome palette (atmos/envs.ts
    // PAL, kernel/env.ts applyPalette: sun 3.6 × colour, hemisphere 4.2 × ambient — three's lights, so ÷ π for the engine's
    // ambient term which has no 1/π — fog colour × (0.45 + 0.55 light), FOGU densities, post/look.ts LOOKS)
    float dayT = (tod - 6f) / 12f;
    float sunUp = MathF.Sin(dayT * MathF.PI) * 0.88f;                 // sin(elevation)
    float night = 1f - SmoothStep(-0.12f, 0.05f, sunUp);
    float dusk = (1f - night) * (1f - SmoothStep(0.06f, 0.42f, sunUp));
    float az = (Num("--sunaz", 180) + (dayT - 0.5f) * 140f) * MathF.PI / 180f;   // 180 = in front of the camera (−Z)
    float elev = night > 0.5f ? 0.62f : MathF.Asin(Math.Clamp(sunUp, 0.03f, 1f));
    var toward = Vector3.Normalize(new Vector3(MathF.Sin(az) * MathF.Cos(elev), MathF.Sin(elev), MathF.Cos(az) * MathF.Cos(elev)));
    if (Arg("--face") is { } face)
    {
        // WYRDMARK's own sun (kernel/env.ts: east +x, south +z) and its night / dusk weights, for a camera that faced `face`
        // in the game (the rig's camera looks −Z): same hour → same light direction relative to the view as the Chrome shot
        float faceA = (tod / 24f - 0.25f) * MathF.PI * 2f, faceEl = MathF.Sin(faceA);
        var faceSd = Vector3.Normalize(new Vector3(MathF.Cos(faceA), faceEl * 0.86f, faceEl * 0.5f + 0.12f));
        var faceF = Vector3.Normalize(new Vector3((face.Contains('E') ? 1 : 0) - (face.Contains('W') ? 1 : 0), 0, (face.Contains('S') ? 1 : 0) - (face.Contains('N') ? 1 : 0)));
        var faceR = Vector3.Cross(faceF, Vector3.UnitY);
        toward = Vector3.Normalize(new Vector3(Vector3.Dot(faceSd, faceR), faceSd.Y, -Vector3.Dot(faceSd, faceF)));
        sunUp = faceSd.Y;
        night = 1f - SmoothStep(-0.3f, 0.1f, sunUp);
        dusk = MathF.Max(0f, 1f - MathF.Abs(sunUp - 0.02f) / 0.22f) * (sunUp > -0.25f ? 1f : 0f);
        if (night > 0.5f) toward = Vector3.Normalize(new Vector3(-toward.X, MathF.Abs(toward.Y) * 0.9f + 0.05f, -toward.Z));   // moonDir
    }
    env.Sun.Direction = -toward;
    var P = Pal(biome);
    var L = Look(biome);
    Vector3 Mix3(Vector3 a, Vector3 b, float t) => Vector3.Lerp(a, b, Math.Clamp(t, 0, 1));
    float light = Num("--light", 1f), fogMul = Num("--fogmul", 1f);   // the weather env (atmos/envs.ts: light, fogMul, fogColor)
    var fogC = Mix3(Mix3(Hex(P.fogDay), Hex(P.fogDusk), dusk * 0.8f), Hex(P.fogNight), night);
    if (Arg("--wfog") is { } wf) fogC = Mix3(fogC, Hex(Convert.ToInt32(wf, 16)), 0.5f * (1 - night));
    fogC *= 0.45f + 0.55f * light;
    var sunC = Mix3(Hex(P.sunDay), Hex(P.sunDusk), dusk * 1.2f);
    bool useSun = night < 0.5f;
    float k = useSun ? SmoothStep(-0.05f, 0.25f, sunUp) : SmoothStep(0f, 0.3f, toward.Y);
    float lightI = useSun ? 3.6f * (0.15f + 0.85f * k) * (0.35f + 0.65f * light) : 1.3f * k * 0.7f * (0.5f + 0.5f * light);
    env.Sun.Color = (useSun ? sunC : Hex(P.moon)) * lightI;
    var amb = Mix3(Mix3(Hex(P.ambDay), Hex(P.ambDusk), dusk * 0.7f), Hex(P.ambNight), night) * (0.5f + 0.5f * light);
    env.Ambient = amb * 4.2f / MathF.PI; env.AmbientGround = amb * 0.45f * 4.2f / MathF.PI;
    var skyTop = Mix3(Hex(P.skyTop), new Vector3(0.0016f, 0.0024f, 0.005f), night * 0.97f);
    var skyHor = Mix3(Mix3(Hex(P.skyHorizon), Hex(P.fogDusk), dusk * 0.85f), Hex(P.fogNight), night);
    env.SkyGradient.Enabled = true;
    env.SkyGradient.Horizon = skyHor; env.SkyGradient.Zenith = skyTop; env.SkyGradient.Ground = skyHor * 0.6f;
    env.SkyGradient.SunGlow = night > 0.5f ? 0.2f : Num("--sunglow", 0.9f);
    env.Sky = skyHor;
    env.Fog.Enabled = Has("--classicfog");
    env.Fog.Density = P.fogDensity; env.Fog.UseSkyColor = false; env.Fog.Color = fogC;
    var sh = env.Shadows;
    sh.Enabled = true; sh.Cascades = 3; sh.MaxDistance = 140f; sh.Resolution = 2048; sh.Strength = 1f; sh.SoftnessTexels = 1.5f;

    // ── the volumetric fog = WYRDMARK's FOGU + LOOKS (post/pipeline.ts VOL_FS + FOG_FS) ──
    var fog = rp.VolumetricFog;
    fog.Enabled = !Has("--nofog");
    fog.FogColor = fogC;
    fog.FogSunColor = Mix3(sunC * (useSun ? 1 : 0.2f), fogC, 0.3f);
    fog.DistanceDensity = P.fogDensity * fogMul * (1 + night * 0.4f);
    fog.HeightDensity = P.fogHeightDensity * fogMul; fog.HeightFalloff = 1f / MathF.Max(1, P.fogHeight); fog.HeightBase = 0;
    fog.HazeDensity = L.haze * (0.75f + 0.25f * MathF.Min(4, fogMul)) * (1 - 0.3f * night);
    fog.HazeColor = Mix3(skyHor, fogC, L.hazeFog);
    fog.NoiseAmount = L.wisps;
    fog.AirDensity = L.air; fog.AirFalloff = 0.03f; fog.AirBase = 0;
    fog.SunIntensity = MathF.Min(4f, lightI) * 0.3f / MathF.Max(lightI, 1e-3f) * L.shafts * (1 - 0.6f * night);   // uSunCol = lightColor·min(4, I)·0.3 · shaftStr
    fog.SkyFog = P.skyFog;
    fog.MistDensity = Num("--mist", biome == "veil" ? 0.2f * 0.72f : 0f); fog.MistTop = Num("--misttop", 30);
    fog.Range = Num("--range", 160);
    fog.TileSize = (int)Num("--tile", 8);
    fog.Slices = (int)Num("--slices", 64);
    fog.Debug = (int)Num("--debug", 0);
    if (Has("--notemporal")) fog.TemporalBlend = 1f;
    fog.Shadows = !Has("--nofogshadow");
    fog.GpuTiming = stats || Has("--fogtime");
    if (Has("--nolightfog")) fog.LightScatter = 0;
    bool isNight = night > 0.5f;

    if (Has("--assets") && WmKit.Available) AssetScenery(w, scene, biome, isNight);
    else Scenery(w, scene, biome, isNight);
    if (Has("--glass") || (batchDir != null && scene == "forest"))   // a transparent pane far down the clearing: fogged like the opaque world behind it
    {
        var glass = Materials.New("glasspane").WithColor(new Vector3(0.9f, 0.2f, 0.15f), 0.6f).WithBlend(BlendMode.Alpha);
        glassObj = w.Add(Geometry.Box(3, 2, 0.1f).ToMesh(), glass).At(0, 2.6f, -2);
        if (batchDir != null) glassObj.Object.Visible = false;
    }
    if (batchDir != null && scene == "camp")
    {
        // [wyrdmark-fp-look] Material.BeforeOpaqueGrab: bright points far past the DOF's far end (stars) under a dark alpha veil
        // (WYRDMARK's eclipse over the atmos sky); hidden until the dofveil* variants
        var starM = Materials.New("dofstar").WithColor(new Vector3(0f, 0f, 0f)).WithEmissive(new Vector3(1f, 1f, 0.9f), 9f);
        for (int i = 0; i < 9; i++)
        {
            var so = w.Add(Geometry.Box(1.5f, 1.5f, 1.5f).ToMesh(), starM).At(-40 + i * 10, 58 + (i % 3) * 7, -150);
            so.Object.Visible = false; starObjs.Add(so.Object);
        }
        veilMat = Materials.New("dofveil").WithColor(new Vector3(0.01f, 0.008f, 0.02f), 0.8f).WithBlend(BlendMode.Alpha).AsUnlit();
        veilMat.DepthWrite = false;
        veilObj = w.Add(Geometry.Box(170, 80, 0.1f).ToMesh(), veilMat).At(0, 62, -100);
        veilObj.Object.Visible = false;
    }

    // ── post: WYRDMARK's chain (post/pipeline.ts FINAL_FS): bloom, eye adaptation, the graded tone curve, vignette ──
    var post = rp.Post;
    if (Has("--taa")) { rp.Msaa = (int)Num("--msaa", 0); taa = post.Add(new TaaEffect { Debug = (int)Num("--taadebug", 0) }); }
    if (!Has("--noao")) gtao = post.Add(new GtaoEffect { Radius = 1.15f, Strength = biome == "gloam" ? 0.95f : 0.8f, Steps = 8, Debug = Has("--aodebug") ? 1 : 0, GpuTiming = stats, BeforeTransparents = !Has("--aopost") });
    if (!Has("--nodof"))
    {
        var (ds, de) = DofRange(biome);
        if (Arg("--dofstart") != null) { ds = Num("--dofstart", ds); de = Num("--dofend", de); }
        dof = post.Add(new DepthOfFieldEffect { FarStart = ds, FarEnd = de, MaxRadius = 0.0125f, Taps = 36, SkyBlur = 0.85f + (0.15f - 0.85f) * night,
                                                 NearStart = Has("--near") ? 0.5f : 0, NearEnd = Has("--near") ? 2f : 0, Debug = Has("--dofdebug") ? 1 : 0 });
    }
    if (!Has("--noshafts")) shafts = post.Add(new SunShaftsEffect { Intensity = 0.4f * (1 - 0.6f * night) * Look(biome).shafts / 1.6f * 0.5f, Debug = Has("--shaftdebug") ? 1 : 0 });
    sunFx = post.Add(new VolumetricSunEffect { Enabled = false });   // [look2]
    if (!Has("--nobloom")) bloomFx = post.Add(new BloomEffect { Strength = isNight ? 0.35f : 0.22f, Radius = 0.55f, Threshold = 1.0f, MaxLuminance = 40 });
    if (!Has("--noae"))
        ae = post.Add(new AutoExposureEffect { Key = 0.16f, Strength = Num("--aestrength", 0.3f), MinExposure = Num("--aemin", 0.8f), MaxExposure = Num("--aemax", 1.42f - 0.36f * night * night), LowPercent = 0.1f, HighPercent = 0.02f, ReadBack = Has("--aeread") });
    if (Has("--lutneutral"))
        grade = post.Add(new ColorGradingLut { Curve = TonemapMode.AcesFilmic, Exposure = Num("--exposure", 1.8f * 0.6f), Dither = false });
    else if (!Has("--nolut"))
    {
        var G = Grade(biome);
        grade = post.Add(new ColorGradingLut
        {
            Curve = TonemapMode.AcesFilmic, Exposure = G.exposure * 1.8f * 0.6f, Toe = 0.28f, HuePreserve = 0.42f,   // uPre 1.8, Hill ACES (three's ÷0.6)
            Temperature = G.temperature, Tint = G.tint, Lift = G.lift,
            Saturation = G.saturation, Contrast = G.contrast,
        });
        // post/look.ts updateLook: the biome's look at this hour
        var Lk = LookTints(biome);
        float wet = 0, overcast = 0;
        grade.ShadowTint = new Vector3(Lk.st.X * (1 - 0.12f * night), Lk.st.Y * (1 - 0.03f * night), Lk.st.Z * (1 + 0.16f * night));
        grade.HighlightTint = new Vector3(Lk.ht.X * (1 + 0.07f * dusk * (1 - night)), Lk.ht.Y * (1 - 0.005f * dusk), Lk.ht.Z * (1 - 0.1f * dusk * (1 - night)));
        grade.GreenSaturation = 1 + (Lk.greenSat - 1) * (1 - 0.6f * overcast) * (1 - 0.7f * night) * (1 - 0.5f * wet);
        grade.GreenShift = Lk.greenShift * (1 - 0.5f * night);
        grade.LookSaturation = Lk.sat; grade.LookContrast = Lk.con * (1 + 0.04f * night);
        float fogginess = MathF.Min(1, fog.HazeDensity * 220 + 0) * Lk.lift;
        float liftAmt = MathF.Min(0.06f, 0.035f * fogginess) * (1 - night);
        grade.FogLift = fogC / MathF.Max(0.05f, MathF.Max(fogC.X, MathF.Max(fogC.Y, fogC.Z))) * liftAmt;
        grade.Crush = 0.022f * night * Lk.crush;
        if (Arg("--lutlayer") is { } ll)   // e.g. invert:0.5 / warm:1 / identity:1 (an authored LUT blended in)
        {
            var parts = ll.Split(':'); float wgt = parts.Length > 1 ? float.Parse(parts[1], CultureInfo.InvariantCulture) : 1f;
            var lut = parts[0] switch
            {
                "invert" => Lut3D.FromFunction("invert", 17, c => Vector3.One - c),
                "warm" => Lut3D.FromFunction("warm", 17, c => new Vector3(MathF.Min(1, c.X * 1.12f), c.Y, c.Z * 0.85f)),
                "cube" => Lut3D.ParseCube("cube", CubeText()),
                _ => Lut3D.Identity(17),
            };
            grade.Layers.Add(new LutLayer(lut, wgt));
        }
    }
    else post.Add(new ToneMapEffect { Curve = TonemapMode.AcesFilmic, Exposure = Num("--exposure", 1.8f * 0.6f) });
    if (!Has("--novignette")) vignette = post.Add(new ShaderEffect("vignette", EffectStage.Color, "uniform float $v; vec3 $apply(vec3 c, vec2 uv) { vec2 q = uv - 0.5; return c * (1.0 - dot(q, q) * $v * 2.0); }")).Set("v", 0.36f);
    if ((rp.Msaa <= 1 && !Has("--taa")) || Has("--fxaa")) post.Add(new FxaaEffect());
    fogS = fog;
    if (batchDir != null) BatchSetup(w, rp);
}, update: (w, dt) =>
{
    frame++;
    if (batchDir != null) BatchTick(w);
    var fog = w.Environment.Pipeline.VolumetricFog;
    if (Has("--lantern"))
    {
        fog.Volumes.Clear();
        fog.Volumes.Add(FogVolume.ClearSphere(w.Camera.Position + new Vector3(0, -0.5f, -4), Num("--lantern", 14)));
    }
    if ((stats || Has("--fogtime")) && frame % 30 == 0)
    {
        Console.WriteLine($"[fog] grid {fog.GridX}x{fog.GridY}x{fog.GridZ} compute={fog.UsedCompute} recordMs={fog.RecordMs:F3} gpuMs={fog.GpuMs:F3} MB={fog.Bytes / 1048576.0:F1}");
        Console.WriteLine("[pipe] " + w.Environment.Pipeline.Stats);
        if (ae != null) Console.WriteLine($"[exposure] {ae.LastExposure:F3} mean {ae.LastMean:F4}");
        if (grade != null) Console.WriteLine($"[grade] bakes {grade.Bakes}");
        if (gtao != null) Console.WriteLine($"[gtao] compute={gtao.UsedCompute} gpuMs={gtao.GpuMs:F3}");
    }
});

// ── the test set ───────────────────────────────────────────────────────────────────────────────────────────────────────

void Scenery(World w, string kind, string b, bool night, bool noTrees = false)
{
    var n = new Noise(3);
    float Height(float x, float z)
    {
        float r = MathF.Sqrt(x * x + (z + 6) * (z + 6));
        float hills = n.Fbm(new Vector3(x * 0.012f, 0, z * 0.012f)) * 14f * Math.Clamp((r - 30f) / 60f, 0f, 1f);
        return hills + n.Fbm(new Vector3(x * 0.08f, 3, z * 0.08f)) * 0.6f - 0.3f;
    }
    var groundCol = b switch { "fen" => new Vector3(0.20f, 0.22f, 0.12f), "steppe" => new Vector3(0.42f, 0.36f, 0.16f), "frost" or "peaks" => new Vector3(0.75f, 0.78f, 0.82f), "cinder" => new Vector3(0.12f, 0.08f, 0.07f), _ => new Vector3(0.20f, 0.30f, 0.11f) };
    var ground = Geometry.Ground(900, 900, 180, 180).Warp(p => new Vector3(p.X, Height(p.X, p.Z), p.Z)).ComputeNormals()
        .ColorBy((p, nr) => { float v = 0.8f + 0.4f * n.Fbm(p * 0.15f); return new Vector4(v, v, v * 0.95f, 1); });
    w.Add(ground.ToMesh(), Mat("ground", groundCol, 0f, 0.95f).WithColor(groundCol, 1));

    // far mountains (haze)
    for (int i = 0; i < 9; i++)
    {
        float a = (i / 9f) * MathF.PI * 2 + 0.3f, d = 700 + (i % 3) * 180;
        var m = Geometry.Cone(160 + i % 4 * 40, 120 + (i * 37) % 90, 9, 4).Displace((p, nr) => 18f * n.Fbm(p * 0.01f));
        w.Add(m.ToMesh(), Mat("mtn" + i, new Vector3(0.32f, 0.33f, 0.36f), 0, 1)).At(MathF.Sin(a) * d, 40, -MathF.Cos(a) * d - 200);
    }

    var bark = Mat("bark", new Vector3(0.18f, 0.12f, 0.08f), 0, 0.9f);
    var needles = Mat("needles", b == "gloam" ? new Vector3(0.06f, 0.14f, 0.08f) : new Vector3(0.07f, 0.17f, 0.07f), 0, 0.85f);
    var leaves = Mat("leaves", new Vector3(0.12f, 0.24f, 0.07f), 0, 0.8f);
    var trunkG = Geometry.Cylinder(0.32f, 0.5f, 1f, 7).Translate(0, 0.5f, 0);
    var coneG = Geometry.Cone(1f, 1f, 8).Translate(0, 0.5f, 0);
    var blobG = Geometry.Icosahedron(1f, 2).Displace((p, nr) => 0.25f * n.Fbm(p * 2.1f));
    int trees = noTrees ? 0 : kind == "open" ? 18 : b == "gloam" ? 60 : 36;
    for (int i = 0; i < trees; i++)
    {
        float a = (float)rng.NextDouble() * MathF.PI * 2, d = 8 + (float)rng.NextDouble() * (kind == "open" ? 70 : 38);
        float x = MathF.Cos(a) * d, z = MathF.Sin(a) * d - 6;
        if (MathF.Abs(x) < 6 && z > -4) continue;
        float h = (8 + (float)rng.NextDouble() * 9) * (b == "gloam" ? 1.6f : 1f), y = Height(x, z);
        bool conifer = b is "gloam" or "peaks" or "frost" || rng.NextDouble() > 0.6;
        w.Add(trunkG.ToMesh(), bark).At(x, y, z).Scale(1, h, 1);
        if (conifer)
            for (int k = 0; k < 5; k++) { float r = 2.8f - k * 0.45f; w.Add(coneG.ToMesh(), needles).At(x, y + h * 0.32f + k * h * 0.13f, z).Scale(r, 2.4f, r); }
        else
            for (int k = 0; k < 6; k++) { float aa = k * 2.1f + i, rr = k == 0 ? 0 : 1.6f; w.Add(blobG.ToMesh(), leaves).At(x + MathF.Cos(aa) * rr, y + h - 1 + (k % 3) * 0.9f, z + MathF.Sin(aa) * rr).Scale(2f - (k == 0 ? 0 : 0.5f), 1.5f, 2f); }
    }
    // rocks + crates (contact AO)
    var stone = Mat("stone", new Vector3(0.36f, 0.35f, 0.34f), 0, 0.9f);
    var rock = Geometry.Icosahedron(1f, 3).Displace((p, nr) => 0.3f * n.Fbm(p * 1.7f)).Scale(1.4f, 0.8f, 1.1f).PlaceOnGround();
    if (!noTrees)
    {
        w.Add(rock.ToMesh(), stone).At(3.4f, Height(3.4f, 0.5f) - 0.1f, 0.5f).Scale(1.3f);
        w.Add(rock.ToMesh(), stone).At(4.6f, Height(4.6f, 1.1f) - 0.1f, 1.1f).Scale(0.6f);
    }
    var plank = Mat("plank", new Vector3(0.45f, 0.28f, 0.14f), 0, 0.8f);
    w.Add(Geometry.Box(1, 1, 1).Translate(0, 0.5f, 0).ToMesh(), plank).At(-3.2f, Height(-3.2f, 1.5f), 1.5f);
    w.Add(Geometry.Box(0.7f, 0.7f, 0.7f).Translate(0, 0.35f, 0).ToMesh(), plank).At(-3.05f, Height(-3.2f, 1.5f) + 1f, 1.6f).RotateEuler(0, 0.3f, 0);
    // campfire: stones, glowing logs, a point light (bloom + light in the fog)
    float fy = Height(0, 2.5f);
    for (int i = 0; i < 8; i++) { float a = i / 8f * MathF.PI * 2; w.Add(Geometry.Icosahedron(0.22f, 1).ToMesh(), stone).At(MathF.Cos(a) * 0.7f, fy + 0.12f, 2.5f + MathF.Sin(a) * 0.7f); }
    var glow = Mat("glow", new Vector3(1f, 0.5f, 0.15f), 0, 0.8f).WithEmissive(new Vector3(1f, 0.48f, 0.12f), intensity: 4f);
    var glow2 = Mat("glow2", new Vector3(1f, 0.75f, 0.35f), 0, 0.8f).WithEmissive(new Vector3(1f, 0.75f, 0.38f), intensity: 6f);
    w.Add(Geometry.Icosahedron(0.32f, 2).ToMesh(), glow).At(0, fy + 0.42f, 2.5f).Scale(0.8f, 1.4f, 0.8f);
    w.Add(Geometry.Icosahedron(0.18f, 2).ToMesh(), glow2).At(0, fy + 0.75f, 2.5f).Scale(0.6f, 1.5f, 0.6f);
    w.AddPointLight(new Vector3(0, fy + 1.2f, 2.5f), new Color(255, 138, 58), intensity: night ? 32f : 18f, range: 14f, LightFalloff.Physical);
    // eyes in the tree line
    Vector3[] eyeCol = { new(0.85f, 0.85f, 0.78f), new(0.55f, 1f, 0.38f), new(0.6f, 0.8f, 1f), new(1f, 0.25f, 0.12f) };
    for (int i = 0; i < 4; i++)
    {
        var em = Mat("eye" + i, eyeCol[i], 0, 0.8f).WithEmissive(eyeCol[i], 3f);
        float x = -9 + i * 6, z = -14 - i * 2, y = Height(x, z) + 1.1f;
        w.Add(Geometry.Box(0.09f, 0.05f, 0.03f).ToMesh(), em).At(x - 0.13f, y, z);
        w.Add(Geometry.Box(0.09f, 0.05f, 0.03f).ToMesh(), em).At(x + 0.13f, y, z);
    }
    // fire sparks (additive) and smoke (alpha): engine particles fog through the volume too (camp scene only: the forest
    // scene stays static for the gate's frame-to-frame stability check)
    if (kind == "camp" || Has("--particles")) AddFireParticles(w, fy);
}

// the test set with WYRDMARK's exported vegetation and rocks (same layout as Scenery's grove; ground, crates and the fire stay)
void AssetScenery(World w, string kind, string b, bool night)
{
    Scenery(w, kind, b, night, noTrees: true);
    var n = new Noise(3);
    float Height(float x, float z)
    {
        float r = MathF.Sqrt(x * x + (z + 6) * (z + 6));
        float hills = n.Fbm(new Vector3(x * 0.012f, 0, z * 0.012f)) * 14f * Math.Clamp((r - 30f) / 60f, 0f, 1f);
        return hills + n.Fbm(new Vector3(x * 0.08f, 3, z * 0.08f)) * 0.6f - 0.3f;
    }
    string[] trees = b switch
    {
        "gloam" => new[] { "fir", "fir_b", "pine_old", "pine", "fir", "pine_b" },
        "fen" => new[] { "swamp_dead", "fen_ancient", "swamp_dead" },
        "peaks" or "frost" => new[] { "fir_snow", "pine_frost", "birch_rime" },
        "steppe" => new[] { "steppe_tree" },
        "veil" => new[] { "veil_dead", "loomwood" },
        "cinder" => new[] { "charwood" },
        _ => new[] { "beech", "birch", "oak", "beech_b" },
    };
    string[] under = b switch { "gloam" => new[] { "bush_gloam", "fern", "fern_big", "mossy_log" }, "fen" => new[] { "reeds", "swamp_grass", "fen_log" }, "veil" => new[] { "mist_fern" }, "steppe" => new[] { "shrub_steppe" }, _ => new[] { "bush", "fern" } };
    string rock = b switch { "gloam" => "nature_rock_gloam_a", "peaks" => "nature_rock_peaks_a", "frost" => "nature_rock_frost_a", "steppe" => "nature_rock_steppe_a", "veil" => "nature_rock_veil_a", "cinder" => "nature_rock_cinder_a", "fen" => "nature_mudstone_a", _ => "nature_rock_hearth_a" };
    void Place(string id, float x, float z, float yaw, float s)
    {
        foreach (var (mesh, mat) in WmKit.Veg(id)) w.Add(mesh, mat).At(x, Height(x, z), z).RotateEuler(0, yaw, 0).Scale(s);
    }
    int count = (int)Num("--trees", kind == "open" ? 18 : b == "gloam" ? 60 : 36);   // --trees 220 --treemin 7: a closed canopy (Gloamwood)
    float dMin = Num("--treemin", 8);
    for (int i = 0; i < count; i++)
    {
        float a = (float)rng.NextDouble() * MathF.PI * 2, d = dMin + (float)rng.NextDouble() * (kind == "open" ? 70 : 38 + (count > 100 ? 30 : 0));
        float x = MathF.Cos(a) * d, z = MathF.Sin(a) * d - 6;
        if (MathF.Abs(x) < 6 && z > -4) continue;
        Place(trees[i % trees.Length], x, z, (float)rng.NextDouble() * 6.28f, 0.9f + (float)rng.NextDouble() * 0.4f);
    }
    for (int i = 0; i < 90; i++)
    {
        float a = (float)rng.NextDouble() * MathF.PI * 2, d = 4 + (float)rng.NextDouble() * 30;
        float x = MathF.Cos(a) * d, z = MathF.Sin(a) * d - 4;
        if (MathF.Abs(x) < 2.5f && z > 0 && z < 5) continue;
        Place(under[i % under.Length], x, z, (float)rng.NextDouble() * 6.28f, 0.8f + (float)rng.NextDouble() * 0.5f);
    }
    Place(rock, 3.6f, 0.6f, 0.4f, 1.1f);
    Place(rock, 4.8f, 1.4f, 2.1f, 0.6f);
}

void AddFireParticles(World w, float fy)
{
    var sparks = new SimObject(w.NextId(), "sparks"); sparks.Transform.Position = new Vector3(0, fy + 0.5f, 2.5f);
    sparks.AddComponent(new ParticleSystem3D { Shape = EmitterShape.Cone, ConeAngle = 14f, Radius = 0.2f, EmissionRate = 60f, MaxParticles = 200, SpeedMin = 0.7f, SpeedMax = 1.4f,
        LifetimeMin = 0.5f, LifetimeMax = 1.0f, SizeStart = 0.28f, SizeEnd = 0.05f, ColorStart = new Color(255, 190, 90), ColorEnd = new Color(190, 40, 10, 0),
        Gravity = new Vector3(0, 0.9f, 0), Blend = ParticleBlend.Additive, Seed = 3 });
    w.Add(sparks); particleObjs.Add(sparks);
    var smoke = new SimObject(w.NextId(), "smoke"); smoke.Transform.Position = new Vector3(0, fy + 1.4f, 2.5f);
    smoke.AddComponent(new ParticleSystem3D { Shape = EmitterShape.Cone, ConeAngle = 10f, Radius = 0.25f, EmissionRate = 14f, MaxParticles = 120, SpeedMin = 0.5f, SpeedMax = 0.9f,
        LifetimeMin = 3f, LifetimeMax = 5f, SizeStart = 0.6f, SizeEnd = 3.2f, ColorStart = new Color(80, 76, 72, 110), ColorEnd = new Color(120, 118, 115, 0),
        Gravity = new Vector3(0.15f, 0.35f, 0), Drag = 0.6f, Blend = ParticleBlend.Alpha, Seed = 5 });
    w.Add(smoke); particleObjs.Add(smoke);
}

// WYRDMARK atmos/envs.ts PAL (sRGB hex) and post/look.ts LOOKS
(int fogDay, int fogDusk, int fogNight, float fogDensity, float fogHeight, float fogHeightDensity, int sunDay, int sunDusk, int moon, int ambDay, int ambDusk, int ambNight, int skyTop, int skyHorizon, float skyFog) Pal(string b) => b switch
{
    "gloam" => (0x8298a8, 0x9a7a6c, 0x0e1628, 0.0024f, 22, 0.022f, 0xf0ecdc, 0xff9050, 0x6a86c4, 0x7a8c9e, 0x726878, 0x1a2a48, 0x48698e, 0x9cb0bc, 0.72f),
    "fen" => (0x6c7850, 0x75683e, 0x101810, 0.0055f, 14, 0.015f, 0xc8caa0, 0xb88a50, 0x5c7a5c, 0x5e6a4c, 0x5c5a44, 0x18221a, 0x4c5842, 0x7a8660, 0.95f),
    "peaks" => (0xd6e0ec, 0xe2aa90, 0x0c1428, 0.001f, 70, 0.005f, 0xffffff, 0xffa070, 0x93aee8, 0xb4c6de, 0x9a8094, 0x16223e, 0x306ec6, 0xd6e4f2, 0.45f),
    "steppe" => (0xd2c39e, 0xf09a58, 0x0c0f1a, 0.00095f, 36, 0.0032f, 0xffe6b0, 0xff8a38, 0x8890c0, 0xbca880, 0xa47050, 0x1a2034, 0x487cc2, 0xdcd6c2, 0.5f),
    "veil" => (0x8e8aa4, 0x8c7090, 0x0e0e20, 0.0032f, 18, 0.05f, 0xd4d0e4, 0xc88898, 0x7c7cc0, 0x72708c, 0x6a5c74, 0x1c1c40, 0x585680, 0x9c98b4, 0.95f),
    "cinder" => (0x4c2216, 0x5c2612, 0x170605, 0.0026f, 30, 0.014f, 0xff9a6a, 0xff6020, 0xa85440, 0x5c362a, 0x5c2a16, 0x1e0806, 0x1a0705, 0x7a2a12, 0.6f),
    "frost" => (0xdce8f4, 0xc4a4b8, 0x0a1226, 0.0015f, 45, 0.009f, 0xf2f6ff, 0xffb090, 0x9cb4ec, 0xc0d2ea, 0x8a8098, 0x14203a, 0x5282c4, 0xe2eefa, 0.6f),
    "sea" => (0xa6c0d2, 0xd8946c, 0x08101e, 0.0009f, 25, 0.0035f, 0xfff4e0, 0xff9448, 0x7c94cc, 0x9cb6cc, 0x8a6c72, 0x111e36, 0x3674c2, 0xb6d0e6, 0.48f),
    _ => (0xb2c6d2, 0xe09a6e, 0x0a1222, 0.0009f, 34, 0.0035f, 0xfff1d8, 0xff8f45, 0x7d9ad8, 0x9fb6cc, 0x8a6c70, 0x16244a, 0x3a74c4, 0xbcd4e6, 0.45f),
};
(float haze, float hazeFog, float shafts, float air, float wisps) Look(string b) => b switch
{
    "gloam" => (0.0013f, 0.7f, 1.6f, 0.011f, 0.8f),
    "fen" => (0.0018f, 0.85f, 0.55f, 0.0035f, 1.0f),
    "peaks" => (0.00045f, 0.4f, 0.8f, 0.0008f, 0.5f),
    "steppe" => (0.0005f, 0.6f, 1.1f, 0.0014f, 0.35f),
    "veil" => (0.0015f, 0.85f, 0.75f, 0.004f, 1.0f),
    "cinder" => (0.0012f, 0.8f, 0.85f, 0.0035f, 0.7f),
    "frost" => (0.0006f, 0.45f, 0.8f, 0.001f, 0.55f),
    "sea" => (0.00055f, 0.4f, 1.0f, 0.0004f, 0.4f),
    _ => (0.00062f, 0.45f, 1.0f, 0.0011f, 0.55f),
};
// atmos/envs.ts grades (GU) and post/look.ts tints
(float exposure, float contrast, float saturation, float temperature, float tint, Vector3 lift) Grade(string b) => b switch
{
    "gloam" => (1f, 1.1f, 0.9f, -0.14f, 0f, new Vector3(0, 0.004f, 0.012f)),
    "fen" => (1f, 1.08f, 0.72f, -0.02f, -0.3f, new Vector3(0.006f, 0.01f, 0)),
    "peaks" => (0.98f, 1.04f, 0.88f, -0.25f, 0f, Vector3.Zero),
    "steppe" => (1f, 1.06f, 1.12f, 0.27f, 0f, Vector3.Zero),
    "veil" => (1f, 1.06f, 0.76f, -0.1f, 0.15f, Vector3.Zero),
    "cinder" => (1f, 1.15f, 1.0f, 0.36f, 0.08f, new Vector3(0.008f, 0, 0)),
    "frost" => (1.02f, 1.06f, 0.8f, -0.38f, 0f, Vector3.Zero),
    "sea" => (1f, 1.06f, 1.04f, 0f, 0f, Vector3.Zero),
    _ => (1f, 1.06f, 1.16f, 0.1f, 0f, Vector3.Zero),
};
(Vector3 st, Vector3 ht, float greenSat, float greenShift, float sat, float con, float lift, float crush) LookTints(string b) => b switch
{
    "gloam" => (new(0.9f, 0.97f, 1.1f), new(1.04f, 1.01f, 0.95f), 0.98f, -0.05f, 1f, 1f, 1.1f, 0.6f),
    "fen" => (new(0.97f, 1.04f, 0.92f), new(1.0f, 1.03f, 0.9f), 0.86f, 0.1f, 0.95f, 1f, 1.3f, 0.6f),
    "peaks" => (new(0.9f, 0.97f, 1.12f), new(1.0f, 1.0f, 1.03f), 0.9f, 0f, 1f, 1f, 1f, 1f),
    "steppe" => (new(0.98f, 0.97f, 1.03f), new(1.06f, 1.015f, 0.91f), 0.95f, 0.28f, 1.06f, 1f, 1f, 1f),
    "veil" => (new(0.95f, 0.94f, 1.09f), new(1.02f, 1.0f, 1.03f), 0.8f, -0.03f, 0.94f, 1f, 1.25f, 0.7f),
    "cinder" => (new(1.07f, 0.94f, 0.9f), new(1.08f, 0.98f, 0.86f), 0.6f, 0f, 1f, 1.05f, 1f, 1.4f),
    "frost" => (new(0.9f, 0.97f, 1.13f), new(1.0f, 1.01f, 1.04f), 0.85f, 0f, 1f, 1f, 1f, 1f),
    "sea" => (new(0.95f, 0.99f, 1.06f), new(1.04f, 1.01f, 0.96f), 1.12f, 0f, 1f, 1f, 1f, 1f),
    _ => (new(0.95f, 0.99f, 1.06f), new(1.05f, 1.02f, 0.94f), 1.32f, 0.04f, 1.06f, 1f, 1f, 1f),
};
(float, float) DofRange(string b) => b switch { "gloam" => (55f, 260f), "fen" => (40f, 200f), "peaks" => (150f, 750f), "steppe" => (80f, 380f), "veil" => (40f, 190f), "cinder" => (60f, 280f), "frost" => (120f, 600f), "sea" => (90f, 420f), _ => (70f, 330f) };
static Vector3 Hex(int h)
{
    static float L(int c) { float v = c / 255f; return v <= 0.04045f ? v / 12.92f : MathF.Pow((v + 0.055f) / 1.055f, 2.4f); }
    return new Vector3(L((h >> 16) & 255), L((h >> 8) & 255), L(h & 255));
}
static float SmoothStep(float a, float b, float x) { float t = Math.Clamp((x - a) / (b - a), 0, 1); return t * t * (3 - 2 * t); }

void BatchSetup(World w, RenderPipelineSettings rp)
{
    var post = rp.Post;
    if (taa == null) taa = post.Insert(0, new TaaEffect());
    taa.Enabled = false;
    if (grade != null)
    {
        lutNeutral = post.InsertAfter(grade, new ColorGradingLut { Curve = TonemapMode.AcesFilmic, Exposure = 1.8f * 0.6f, Dither = false });
        curveFx = post.InsertAfter(lutNeutral, new ToneMapEffect { Curve = TonemapMode.AcesFilmic, Exposure = 1.8f * 0.6f });
        lutNeutral.Enabled = false; curveFx.Enabled = false;
        invLayer = new LutLayer(Lut3D.FromFunction("invert", 17, c => Vector3.One - c), 0);
        cubeLayer = new LutLayer(Lut3D.ParseCube("cube", CubeText()), 0);
        grade.Layers.Add(invLayer); grade.Layers.Add(cubeLayer);
    }
    if (ae != null) { ae.ReadBack = true; ae.SpeedUp = ae.SpeedDown = 20f; }
    rp.VolumetricFog.GpuTiming = true; if (gtao != null) gtao.GpuTiming = true;
    rp.Stats.GpuTiming = true;
    var fog = rp.VolumetricFog;
    float fogHeight0 = fog.HeightDensity, fogSun0 = fog.SunIntensity;
    void Defaults(World ww)
    {
        fog.SunMarch = false; fog.SunIntensity = fogSun0; if (sunFx != null) { sunFx.Enabled = false; sunFx.Debug = 0; }   // [look2]
        if (gtao != null) gtao.Method = AoMethod.Gtao;
        fog.Enabled = true; fog.Debug = 0; fog.Shadows = true; fog.LightScatter = 1; fog.TemporalBlend = 0.1f; fog.Volumes.Clear();
        fog.HeightDensity = fogHeight0;
        foreach (var po in particleObjs) po.Visible = true;
        if (gtao != null) { gtao.Enabled = true; gtao.BeforeTransparents = true; } if (dof != null) dof.Enabled = true; if (shafts != null) shafts.Enabled = true;
        if (taa != null) taa.Enabled = false; rp.Msaa = 4;
        if (ae != null) { ae.Enabled = true; ae.Strength = 0.3f; ae.MinExposure = 0.8f; ae.MaxExposure = 1.42f; }
        if (grade != null) { grade.Enabled = true; grade.Dither = true; } if (lutNeutral != null) lutNeutral.Enabled = false; if (curveFx != null) curveFx.Enabled = false;
        if (bloomFx != null) bloomFx.Enabled = true; if (vignette != null) vignette.Enabled = true;
        if (invLayer != null) invLayer.Weight = 0; if (cubeLayer != null) cubeLayer.Weight = 0;
        if (glassObj != null) glassObj.Object.Visible = false;
    }
    void Bare(World ww) { Defaults(ww); if (gtao != null) gtao.Enabled = false; if (dof != null) dof.Enabled = false; if (shafts != null) shafts.Enabled = false; }
    void S(string n, Action<World> a, int settle) => steps.Add((n, a, settle));
    if (Has("--perf"))
    {
        // GPU cost of the post-2 work: whole-frame GPU time (one timer around the pipeline frame) with each part on, against
        // the bare frame (scene + a tone curve); configurations interleaved over rounds, medians reported by the gate / by hand
        rp.Stats.GpuTiming = false; rp.Stats.FrameGpuTiming = true;
        rp.VolumetricFog.GpuTiming = false; if (gtao != null) gtao.GpuTiming = false;
        void Off(World ww)
        {
            Bare(ww); fog.Enabled = false; if (ae != null) ae.Enabled = false; if (grade != null) grade.Enabled = false;
            if (bloomFx != null) bloomFx.Enabled = false; if (vignette != null) vignette.Enabled = false; if (curveFx != null) curveFx.Enabled = true;
        }
        for (int r = 0; r < 4; r++)
        {
            S("perf.bare", Off, 50);
            S("perf.full", Defaults, 50);
            S("perf.fog", ww => { Off(ww); fog.Enabled = true; }, 50);
            S("perf.gtao", ww => { Off(ww); gtao!.Enabled = true; }, 50);
            S("perf.gtaopost", ww => { Off(ww); gtao!.Enabled = true; gtao.BeforeTransparents = false; }, 50);
            S("perf.fullpost", ww => { Defaults(ww); gtao!.BeforeTransparents = false; }, 50);
            S("perf.dof", ww => { Off(ww); dof!.Enabled = true; }, 50);
            S("perf.grade", ww => { Off(ww); bloomFx!.Enabled = true; ae!.Enabled = true; grade!.Enabled = true; curveFx!.Enabled = false; vignette!.Enabled = true; }, 50);
            S("perf.shafts", ww => { Off(ww); shafts!.Enabled = true; }, 50);
            S("perf.taa", ww => { Off(ww); taa!.Enabled = true; }, 50);
        }
    }
    else if (scene == "forest")
    {
        S("base", Defaults, 40);
        S("nofog", ww => { Defaults(ww); fog.Enabled = false; }, 6);
        S("scat", ww => { Bare(ww); fog.Debug = 2; }, 30);
        S("scatnosh", ww => { Bare(ww); fog.Debug = 2; fog.Shadows = false; }, 30);
        S("trans", ww => { Bare(ww); fog.Debug = 1; }, 30);
        S("f60", ww => { Bare(ww); if (shafts != null) shafts.Enabled = true; }, 30);
        S("f61", ww => { }, 1);
        S("nt60", ww => { Bare(ww); if (shafts != null) shafts.Enabled = true; fog.TemporalBlend = 1f; }, 6);
        S("nt61", ww => { }, 1);
        // the pane in thick fog vs the same view without it, and both without fog: the pane's contrast must drop with the fog
        float hd = fog.HeightDensity;
        S("glass", ww => { Bare(ww); glassObj!.Object.Visible = true; fog.HeightDensity = hd * 4; }, 30);
        S("glassref", ww => { Bare(ww); fog.HeightDensity = hd * 4; }, 30);
        S("glassno", ww => { Bare(ww); glassObj!.Object.Visible = true; fog.Enabled = false; }, 6);
        S("glassnoref", ww => { Bare(ww); fog.Enabled = false; }, 6);
        S("ao", ww => { Bare(ww); fog.Enabled = false; if (ae != null) ae.Enabled = false; gtao!.Enabled = true; }, 6);
        S("noao", ww => { Bare(ww); fog.Enabled = false; if (ae != null) ae.Enabled = false; }, 6);
        // [look2] SAO (TS post AO_FS) instead of the horizon search
        S("aosao", ww => { Bare(ww); fog.Enabled = false; if (ae != null) ae.Enabled = false; gtao!.Enabled = true; gtao.Method = AoMethod.Sao; }, 6);
        // [look2] the sun march: its light alone (debug) with / without the cascades, and the frame lit by the march, by the froxels
        // and by no sun at all (the march replaces the froxels' sun: same order of light, not twice)
        S("sunmdbg", ww => { Bare(ww); fog.SunMarch = true; sunFx!.Enabled = true; sunFx.Debug = 1; if (ae != null) ae.Enabled = false; }, 20);
        S("sunmdbgnosh", ww => { Bare(ww); fog.SunMarch = true; sunFx!.Enabled = true; sunFx.Debug = 1; fog.Shadows = false; if (ae != null) ae.Enabled = false; }, 20);
        S("sunm", ww => { Bare(ww); fog.SunMarch = true; sunFx!.Enabled = true; if (ae != null) ae.Enabled = false; }, 30);
        S("sunfro", ww => { Bare(ww); if (ae != null) ae.Enabled = false; }, 30);
        S("sunnone", ww => { Bare(ww); fog.SunIntensity = 0; if (ae != null) ae.Enabled = false; }, 30);
        S("aopost", ww => { Bare(ww); fog.Enabled = false; if (ae != null) ae.Enabled = false; gtao!.Enabled = true; gtao.BeforeTransparents = false; }, 6);
        S("msaa", ww => { Bare(ww); rp.Msaa = 4; }, 30);
        S("noaa", ww => { Bare(ww); rp.Msaa = 0; }, 30);
        S("taa", ww => { Bare(ww); rp.Msaa = 0; taa!.Enabled = true; }, 48);
        S("shafts", ww => { Bare(ww); shafts!.Enabled = true; }, 20);
        S("noshafts", ww => { Bare(ww); }, 6);
        S("lutn", ww => { Bare(ww); if (ae != null) ae.Enabled = false; bloomFx!.Enabled = false; vignette!.Enabled = false; grade!.Enabled = false; lutNeutral!.Enabled = true; }, 6);
        S("curve", ww => { Bare(ww); if (ae != null) ae.Enabled = false; bloomFx!.Enabled = false; vignette!.Enabled = false; grade!.Enabled = false; curveFx!.Enabled = true; }, 6);
        S("lutl0", ww => { Bare(ww); if (ae != null) ae.Enabled = false; }, 6);
        S("lutl", ww => { Bare(ww); if (ae != null) ae.Enabled = false; invLayer!.Weight = 0.5f; }, 6);
        S("lutc", ww => { Bare(ww); if (ae != null) ae.Enabled = false; cubeLayer!.Weight = 1f; }, 6);
        S("aeday", ww => { Bare(ww); ae!.Strength = 1; ae.MinExposure = 0.05f; ae.MaxExposure = 20; }, 45);
    }
    else if (scene == "camp")
    {
        S("camps", ww => { Bare(ww); fog.Debug = 2; }, 30);
        S("campsno", ww => { Bare(ww); fog.Debug = 2; fog.LightScatter = 0; }, 30);
        // (particles hidden: they move between the two captures)
        // (the grade's dither off: per-pixel noise added after the blur would read as detail)
        S("dof", ww => { Bare(ww); foreach (var po in particleObjs) po.Visible = false; dof!.Enabled = true; dof.FarStart = 12; dof.FarEnd = 30; if (grade != null) grade.Dither = false; }, 10);
        S("nodof", ww => { Bare(ww); foreach (var po in particleObjs) po.Visible = false; if (grade != null) grade.Dither = false; }, 6);
        S("aenight", ww => { Bare(ww); ae!.Strength = 1; ae.MinExposure = 0.05f; ae.MaxExposure = 20; }, 45);
        S("aecap", ww => { Bare(ww); ae!.Strength = 1; ae.MinExposure = 0.05f; ae.MaxExposure = 1.3f; }, 45);
        // [wyrdmark-fp-look] far points (DOF-blurred) under a dark alpha veil: in the transparent lane (kept sharp, composited
        // as c + (blur − opaque)) vs in the world image (Material.BeforeOpaqueGrab: blurred with the world, like three's main scene)
        void Stars(World ww, bool veil, bool world)
        {
            Bare(ww); foreach (var po in particleObjs) po.Visible = false; if (ae != null) ae.Enabled = false;
            dof!.Enabled = true; dof.FarStart = 12; dof.FarEnd = 30; if (grade != null) grade.Dither = false;
            foreach (var so in starObjs) so.Visible = true;
            veilObj!.Object.Visible = veil; veilMat!.BeforeOpaqueGrab = world;
        }
        S("dofveilref", ww => Stars(ww, false, false), 10);
        S("dofveil", ww => Stars(ww, true, false), 10);
        S("dofveilw", ww => Stars(ww, true, true), 10);
    }
    else
    {
        S("mist", ww => { Bare(ww); fog.Debug = 1; fog.MistDensity = 0.15f; fog.MistTop = 6; }, 30);
        S("mistl", ww => { Bare(ww); fog.Debug = 1; fog.MistDensity = 0.15f; fog.MistTop = 6; fog.Volumes.Add(FogVolume.ClearSphere(ww.Camera.Position + new Vector3(0, -0.5f, -4), 9)); }, 30);
        // [wyrdmark-fp-look] FogVolume.Glow: the bubble's mist wall lit (TS FOG_FS uGlowCol · glow, the Wisplantern), shaded frame
        void Bubble(World ww, bool glow)
        {
            Bare(ww); if (ae != null) ae.Enabled = false; fog.MistDensity = 0.15f; fog.MistTop = 6;
            var v = FogVolume.ClearSphere(ww.Camera.Position + new Vector3(0, -0.5f, -4), 9);
            if (glow) { v.Glow = new Vector3(0.55f, 0.8f, 1.0f); v.GlowInner = 0.68f; v.GlowFalloff = 0.41f; }
            fog.Volumes.Add(v);
        }
        S("mistg0", ww => Bubble(ww, false), 30);
        S("mistg", ww => Bubble(ww, true), 30);
    }
}

void BatchTick(World w)
{
    if (stepIdx >= steps.Count) return;
    // a capture requested last frame showed step i's settings; only now switch to the next step
    if (batchNext || stepIdx < 0)
    {
        batchNext = false;
        stepIdx++;
        if (stepIdx >= steps.Count) { Console.WriteLine("[batch] done"); return; }
        steps[stepIdx].apply(w);
        stepAt = frame;
        return;
    }
    if (frame < stepAt + steps[stepIdx].settle) return;
    var name = steps[stepIdx].name;
    if (!name.StartsWith("perf.")) Screenshot.PendingPath = System.IO.Path.Combine(batchDir!, name + ".ppm");   // captured after THIS frame renders
    if (ae != null) Console.WriteLine($"[batch] {name} exposure={ae.LastExposure:F4}");
    var fg = w.Environment.Pipeline.VolumetricFog;
    Console.WriteLine($"[batch] {name} fogGpuMs={fg.GpuMs:F3} compute={fg.UsedCompute} gtaoMs={gtao?.GpuMs ?? 0:F3}");
    if (name is "base" or "camps") Console.WriteLine($"[batch] {name} pipe={w.Environment.Pipeline.Stats}");
    if (name.StartsWith("perf.")) Console.WriteLine($"[perf] {name[5..]} frameGpuMs={w.Environment.Pipeline.Stats.FrameGpuMs:F3}");
    batchNext = true;
}

// a 2³ .cube LUT (warm the reds, cool the blues): the parser + layer path
static string CubeText() => "TITLE \"test\"\nLUT_3D_SIZE 2\n0 0 0.05\n1 0 0.05\n0 0.95 0.05\n1 0.95 0.05\n0 0 0.9\n1 0 0.9\n0 0.95 0.9\n1 0.95 0.9\n";
Material Mat(string name, Vector3 col, float metal, float rough) => Materials.New(name).WithPbr(metal, rough).WithColor(col, 1f);

string? Arg(string name) { int i = Array.IndexOf(cli, name); return i >= 0 && i + 1 < cli.Length ? cli[i + 1] : null; }
float Num(string name, float def) => Arg(name) is { } s && float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : def;
bool Has(string name) => Array.IndexOf(cli, name) >= 0;

// ── [wyrdmark-post] WYRDMARK's EXPORTED kit assets (port-assets: glb/veg + the swatch array), never remodelled: the exporter's
// geometry drawn with the kit material's maths (diffuse × swatch × vertex tint, alpha-tested foliage, emissive × aMat.y) as a
// SurfaceHook on the engine PBR (lights, CSM, volumetric fog apply). The port's own loader supersedes this.
static class WmKit
{
    public static readonly string Root = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
        + "/Desktop/Work/bdv-architect/wyrdmark/port-assets";
    static Texture? _swatches;
    static Material? _solid, _foliage, _metal;
    static readonly Dictionary<string, List<(Mesh mesh, Material mat)>> _cache = new();

    public static bool Available => Directory.Exists(Path.Combine(Root, "glb", "veg")) && SwatchFile() != null;

    static string? SwatchFile()
    {
        var d = Path.Combine(Root, "tex", "swatches");
        if (!Directory.Exists(d)) return null;
        foreach (var f in Directory.GetFiles(d, "swatches_rgba8.*.bin")) return f;
        return null;
    }

    static Texture Swatches()
    {
        if (_swatches != null) return _swatches;
        var bytes = File.ReadAllBytes(SwatchFile()!);
        int layers = bytes.Length / (64 * 64 * 4);
        var t = Texture.CreateArray("wm_swatches", 64, 64, layers, new TextureOptions { Srgb = true, Smooth = false, Mipmaps = true, Anisotropy = 4, Wrap = TextureWrap.Repeat }, register: false);
        for (int l = 0; l < layers; l++) t.UpdateLayer(l, 0, 0, 64, 64, bytes.AsSpan(l * 64 * 64 * 4, 64 * 64 * 4), regenerateMipmaps: false);
        t.GenerateMipmaps();
        return _swatches = t;
    }

    static SurfaceHook Hook() => new("wm_kit")
    {
        Attributes = "vec3 aMat;",
        Varyings = "vec3 v_mat;",
        Vertex = "v_mat = aMat;",
        Uniforms = "uniform sampler2DArray u_wmSwatches;",
        Fragment = "vec4 wmSw = texture(u_wmSwatches, vec3(v_uv, v_mat.x + 0.1)); albedo *= wmSw.rgb; alpha *= wmSw.a; emissive += albedo * v_mat.y;",
    };

    static Material Mat(string group)
    {
        Material Make(string n, float rough, float metal, bool foliage)
        {
            var m = Materials.New("wm_" + n).WithPbr(metal, rough).WithColor(Vector3.One, 1f).WithSurfaceHook(Hook());
            m.Set("u_wmSwatches", Swatches());
            if (foliage) { m.AlphaCutoff = 0.5f; m.Side = MaterialSide.Double; }
            return m;
        }
        return group switch
        {
            "foliage" => _foliage ??= Make("foliage", 0.85f, 0f, true),
            "metal" => _metal ??= Make("metal", 0.42f, 0.55f, false),
            _ => _solid ??= Make("solid", 0.92f, 0f, false),
        };
    }

    /// <summary>The first LOD of a veg def from the veg manifest (meshes + kit materials, cached).</summary>
    public static List<(Mesh mesh, Material mat)> Veg(string id, int lod = 0)
    {
        string key = id + "#" + lod;
        if (_cache.TryGetValue(key, out var hit)) return hit;
        using var man = JsonDocument.Parse(File.ReadAllText(Path.Combine(Root, "manifests", "veg.json")));
        var def = man.RootElement.GetProperty("veg").GetProperty(id);
        var lods = def.GetProperty("lods");
        var file = lods[Math.Min(lod, lods.GetArrayLength() - 1)].GetProperty("file").GetString()!;
        var list = LoadGlb(Path.Combine(Root, file));
        _cache[key] = list;
        return list;
    }

    static List<(Mesh, Material)> LoadGlb(string path)
    {
        var b = File.ReadAllBytes(path);
        int jsonLen = BitConverter.ToInt32(b, 12);
        using var doc = JsonDocument.Parse(new ReadOnlyMemory<byte>(b, 20, jsonLen));
        int binStart = 20 + jsonLen + 8;
        var root = doc.RootElement;
        var acc = root.GetProperty("accessors"); var views = root.GetProperty("bufferViews");
        var mats = root.TryGetProperty("materials", out var ms) ? ms : default;
        var result = new List<(Mesh, Material)>();
        float[] F(int a, int comps)
        {
            var ac = acc[a]; int count = ac.GetProperty("count").GetInt32();
            var bv = views[ac.GetProperty("bufferView").GetInt32()];
            int off = binStart + (bv.TryGetProperty("byteOffset", out var bo) ? bo.GetInt32() : 0) + (ac.TryGetProperty("byteOffset", out var ao) ? ao.GetInt32() : 0);
            int stride = bv.TryGetProperty("byteStride", out var bs) ? bs.GetInt32() : comps * 4;
            var r = new float[count * comps];
            for (int i = 0; i < count; i++) for (int c = 0; c < comps; c++) r[i * comps + c] = BitConverter.ToSingle(b, off + i * stride + c * 4);
            return r;
        }
        uint[] I(int a)
        {
            var ac = acc[a]; int count = ac.GetProperty("count").GetInt32(); int ct = ac.GetProperty("componentType").GetInt32();
            var bv = views[ac.GetProperty("bufferView").GetInt32()];
            int off = binStart + (bv.TryGetProperty("byteOffset", out var bo) ? bo.GetInt32() : 0) + (ac.TryGetProperty("byteOffset", out var ao) ? ao.GetInt32() : 0);
            var r = new uint[count];
            for (int i = 0; i < count; i++) r[i] = ct == 5125 ? BitConverter.ToUInt32(b, off + i * 4) : ct == 5123 ? BitConverter.ToUInt16(b, off + i * 2) : b[off + i];
            return r;
        }
        foreach (var mesh in root.GetProperty("meshes").EnumerateArray())
            foreach (var prim in mesh.GetProperty("primitives").EnumerateArray())
            {
                if (prim.TryGetProperty("extras", out var ex) && ex.TryGetProperty("noMaterial", out _)) continue;
                var at = prim.GetProperty("attributes");
                var pos = F(at.GetProperty("POSITION").GetInt32(), 3);
                int n = pos.Length / 3;
                var nrm = at.TryGetProperty("NORMAL", out var na) ? F(na.GetInt32(), 3) : new float[n * 3];
                var uv = at.TryGetProperty("TEXCOORD_0", out var ua) ? F(ua.GetInt32(), 2) : new float[n * 2];
                var col = at.TryGetProperty("COLOR_0", out var ca) ? F(ca.GetInt32(), 3) : null;
                var amat = at.TryGetProperty("_AMAT", out var am) ? F(am.GetInt32(), 3) : new float[n * 3];
                var v = new float[n * 12];
                for (int i = 0; i < n; i++)
                {
                    int o = i * 12;
                    v[o] = pos[i * 3]; v[o + 1] = pos[i * 3 + 1]; v[o + 2] = pos[i * 3 + 2];
                    v[o + 3] = nrm[i * 3]; v[o + 4] = nrm[i * 3 + 1]; v[o + 5] = nrm[i * 3 + 2];
                    v[o + 6] = uv[i * 2]; v[o + 7] = uv[i * 2 + 1];
                    v[o + 8] = col?[i * 3] ?? 1; v[o + 9] = col?[i * 3 + 1] ?? 1; v[o + 10] = col?[i * 3 + 2] ?? 1; v[o + 11] = 1;
                }
                var idx = prim.TryGetProperty("indices", out var ia) ? I(ia.GetInt32()) : null;
                Mesh m;
                if (idx == null) { idx = new uint[n]; for (uint i = 0; i < n; i++) idx[i] = i; }
                if (n < 65535) { var s = new ushort[idx.Length]; for (int i = 0; i < idx.Length; i++) s[i] = (ushort)idx[i]; m = new Mesh(v, s, colors: true); }
                else m = new Mesh(v, idx, colors: true);
                m.SetAttribute("aMat", amat, 3);
                string mname = prim.TryGetProperty("material", out var mi) && mats.ValueKind == JsonValueKind.Array ? mats[mi.GetInt32()].GetProperty("name").GetString() ?? "" : "";
                string grp = mname.Contains("foliage") ? "foliage" : mname.Contains("metal") ? "metal" : "solid";
                result.Add((m, Mat(grp)));
            }
        return result;
    }
}

