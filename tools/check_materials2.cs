#:project GateKit/GateKit.csproj
// Native materials gate (docs/native/materials.md), on WebGPU AND OpenGL: every scene of sketches/materials2_test.cs is
// diffed against a three.js r186 render of the same scene in Chrome (tools/baselines/three/ts_materials2_<scene>.png, from
// pages/materials2.js via ref.mjs), plus engine-only checks.
//
//   dotnet run tools/check_materials2.cs                 (both backends; -- --gl or -- --webgpu for one)
//
//   env       the physical model under image-based light: metal / dielectric roughness sweeps, clearcoat, sheen,
//             iridescence, specular colour + IOR, Lambert — EnvironmentProbe.FromEquirect (GGX-prefiltered cube)
//   envcap    the same sky captured from a dome mesh by EnvironmentProbe.Capture (scene renderer → cube): == env
//   lights    the same spheres under a directional + point + spot + hemisphere light (physical units and falloff)
//   fog       FogMode.Exp2 (three FogExp2 exactly: view depth)
//   prims     PointsComponent (attenuated + fixed size, vertex colours, map), LineComponent (thin, dashed, 8 px wide),
//             Sprite3DComponent (rotation, centre, size attenuation)
//   hooks     SurfaceHook vs onBeforeCompile: object-space vertex code, surface edits, a per-light (Light) hook, Final,
//             ShaderGlobals uniforms, an InstancedMeshComponent with instance colours + an instanced attribute
//   hooks2    scene-wide ShaderGlobals.Fog (height fog) + ShaderGlobals.Hook opted out by Material.Define vs ShaderChunk
//             patches, MaterialShading.Normal vs MeshNormalMaterial, a PointsComponent hook vs a ShaderMaterial point shader
//   glass     transmission + volume (thin, attenuated thick, rough tinted) refracting the opaque scene
//   textures  texture arrays and 3D textures sampled by custom shaders
//   lanes     the same physical (+ hooked) materials static / auto-instanced / InstancedMeshComponent / skinned: identical
//   furnace   white furnace: white metal and dielectric spheres at every roughness in a uniform environment return it (energy
//             conservation of the BRDF + IBL, multiple scattering included)
using GateKit;

var argv = Environment.GetCommandLineArgs();
var backends = argv.Contains("--gl") ? new[] { "gl" } : argv.Contains("--webgpu") ? new[] { "webgpu" } : new[] { "gl", "webgpu" };
string Ref(string scene) => Path.Combine(Gate.Root, "tools", "baselines", "three", $"ts_materials2_{scene}.png");
string Png(string backend, string tag) => Gate.TempFile($"m2_{backend}_{tag}.png");

string Render(string backend, string tag, params string[] extra)
{
    var a = new List<string> { "--shot", Png(backend, tag), "--size", "800x450", "--dpr", "1", "--nostats" };
    if (!extra.Contains("--frames")) a.AddRange(new[] { "--frames", "4" });
    a.AddRange(extra);
    return Gate.RunSketchOn(backend, "sketches/materials2_test.cs", a.ToArray());
}

(double mean, int max, double over8) Diff(GateImage a, GateImage b)
{
    long sum = 0; int max = 0;
    for (int y = 0; y < a.Height; y++)
        for (int x = 0; x < a.Width; x++)
        {
            var p = a[x, y]; var q = b[x, y];
            int d0 = Math.Abs(p.R - q.R), d1 = Math.Abs(p.G - q.G), d2 = Math.Abs(p.B - q.B);
            sum += d0 + d1 + d2; max = Math.Max(max, Math.Max(d0, Math.Max(d1, d2)));
        }
    return (sum / (3.0 * a.PixelCount), max, GateImage.Compare(a, b, 8).PercentOver(8));
}
string F((double mean, int max, double over8) d) => $"mean {d.mean:F2} max {d.max} >8: {d.over8:F2}%";

// scene → (mean, % over 8) limits against three.js. Physical IBL differs by design (GGX-filtered probe vs three's PMREM
// blur, an exact sheen albedo table): its limits are looser; analytic scenes must match closely.
var vsThree = new (string Scene, string[] Args, double Mean, double Over8)[]
{
    ("env", new[] { "--scene", "env" }, 2.5, 12),
    ("envcap", new[] { "--scene", "env", "--source", "capture" }, 2.5, 12),
    ("lights", new[] { "--scene", "lights" }, 0.5, 1),
    ("fog", new[] { "--scene", "fog" }, 0.3, 0.5),
    ("prims", new[] { "--scene", "prims" }, 0.3, 0.5),
    ("hooks", new[] { "--scene", "hooks" }, 0.3, 0.5),
    ("hooks2", new[] { "--scene", "hooks2" }, 0.3, 0.5),
    ("glass", new[] { "--scene", "glass" }, 2.0, 12),
    ("textures", new[] { "--scene", "textures" }, 0.2, 0.2),
};

var shots = new Dictionary<string, GateImage>();
foreach (var b in backends)
{
    Console.WriteLine($"\n  {b}");
    foreach (var (scene, sargs, mean, over8) in vsThree)
    {
        string o = Render(b, scene, sargs);
        var img = GateImage.Load(Png(b, scene));
        shots[b + ":" + scene] = img;
        var refScene = scene == "envcap" ? "env" : scene;
        var d = Diff(GateImage.Load(Ref(refScene)), img);
        Gate.Check($"{b} {scene} vs three.js", d.mean <= mean && d.over8 <= over8, F(d) + $" (limit mean {mean}, >8 {over8}%)");
        if (scene == "env" && Gate.Text(o, @"PROBE bake_cpu_ms=([\d.]+)") is { } ms) Gate.Info($"probe bake (256², first use incl. program builds) {ms} ms CPU");
        if (scene == "env") Gate.Check($"{b} probe prefilter path", Gate.Has(o, b == "webgpu" ? "compute=1" : "compute=0"), b == "webgpu" ? "compute shader (storage texture arrays)" : "fragment passes (GL 4.1 has no compute)");
    }
    var dCap = Diff(shots[b + ":env"], shots[b + ":envcap"]);
    Gate.Check($"{b} probe capture == equirect", dCap.mean <= 0.3, F(dCap));
    // a time-sliced bake (one stage per frame, double-buffered) lands on the same environment
    string so = Render(b, "envslice", "--scene", "env", "--source", "capture", "--sliced", "--frames", "14");
    var dSlice = Diff(shots[b + ":envcap"], GateImage.Load(Png(b, "envslice")));
    Gate.Check($"{b} time-sliced bake == synchronous", Gate.Has(so, "SLICED done") && dSlice.max <= 2, F(dSlice) + (Gate.Text(so, @"SLICED done at frame (\d+)") is { } fr ? $", finished at frame {fr}" : ""));

    // lanes: identical pictures on every mesh lane
    var lanes = new[] { "static", "instanced", "imesh", "skinned" };
    foreach (var ln in lanes) { Render(b, "lane_" + ln, "--scene", "lanes", "--lane", ln); shots[b + ":lane_" + ln] = GateImage.Load(Png(b, "lane_" + ln)); }
    foreach (var ln in lanes[1..])
    {
        var d = Diff(shots[b + ":lane_static"], shots[b + ":lane_" + ln]);
        Gate.Check($"{b} lane {ln} == static", d.max <= 2 && d.over8 <= 0.01, F(d));
    }

    // white furnace: 0.5 in, 0.5 out (128 ± 3) at the centre of every sphere
    Render(b, "furnace", "--scene", "furnace");
    var fu = GateImage.Load(Png(b, "furnace"));
    int worst = 0; string worstAt = "";
    for (int k = 0; k < 5; k++)
        foreach (var (row, y) in new[] { ("metal", 166), ("dielectric", 284) })
        {
            int x = (int)Math.Round(400 + (k - 2) * 1.15 / 7.2 * 713.6);
            var p = fu[x, y];
            int dev = Math.Max(Math.Abs(p.R - 128), Math.Max(Math.Abs(p.G - 128), Math.Abs(p.B - 128)));
            if (dev >= worst) { worst = dev; worstAt = $"{row} roughness {k / 4.0:F2} = {p.R}"; }
        }
    Gate.Check($"{b} white furnace conserves energy", worst <= 3, $"worst |Δ| {worst}/255 ({worstAt})");
}

if (backends.Length == 2)
{
    Console.WriteLine("\n  WebGPU vs OpenGL");
    foreach (var key in shots.Keys.Where(k => k.StartsWith("gl:")).ToList())
    {
        var tag = key[3..];
        if (!shots.TryGetValue("webgpu:" + tag, out var wg)) continue;
        var d = Diff(shots[key], wg);
        Gate.Check($"{tag}: WebGPU == GL", d.mean <= 0.1 && d.over8 <= 0.05, F(d));
    }
}

return Gate.Report("MATERIALS2 PASS — the physical model, probes, lights, fog, primitives, hooks, transmission and volume textures match three.js r186 on both backends",
                   "MATERIALS2 FAIL");
