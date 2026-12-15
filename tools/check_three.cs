#:project GateKit/GateKit.csproj
#:project ThreeGate/ThreeGate.csproj
// BdvEngine.Three (the three.js r186 API on the engine) + the engine's custom / per-instance vertex attributes.
//
//   dotnet run tools/check_three.cs          (~2-4 min: builds ~13 sketches once, then runs them)
//
// 1. In-process parity with three.js r186 itself — reference values recorded by node + three (tools/ThreeGate/ref/*.mjs):
//    math, scene graph, cameras, bounds, Raycaster (incl. instanceId / points / lines); every core geometry and the
//    addons (attributes bit-identical, index order, groups) + curves, shapes, earcut, noise; AnimationMixer scenarios
//    (every animated value per frame, events, stats); API smoke (dynamic uniforms, JS strings, typed arrays, clone rules).
// 2. Engine attributes (sketches/attributes_test.cs): Mesh.SetAttribute + SurfaceHook.Attributes, a missing attribute
//    reads 0, Materials.Shader `in` attributes, InstancedMeshComponent colours × per-instance attributes, auto-instancing.
// 3. Render parity: sketches/three_*.cs at 800x450 against three.js r186 captures of the same scenes
//    (tools/baselines/three/ts_*.png, Chrome, aa=0, from threejs-ref/pages/three_*.js): mean |Δ| and share of pixels
//    off by more than 32/255. Covers lights + shadows, transparency/side/alphaTest, fog + tone mapping, composer +
//    UnrealBloom, InstancedMesh colours, ShaderMaterial / RawShaderMaterial / onBeforeCompile, skinning + mixer,
//    material grid, geometry gallery (shaded + wireframe), points/lines/sprites, clipping/LOD/background, a real
//    model-builder port (darker-below's SDF skull), render state (blending / polygonOffset / colorWrite / depthFunc /
//    float textures / drawRange), ShaderPass + AgX in the composer, CanvasTexture with partial re-uploads, PMREM
//    environments (RoomEnvironment, blurred scenes, equirect envMaps, environmentIntensity / envMapRotation), BatchedMesh,
//    DataArrayTexture + texture update ranges. 2b: renderer options / getContext().readPixels / portrait renderers.
//    3c (MALLEUS, both backends; tools/baselines/three/pages/{sun,volume,globals,reflector}.js captured by ref.mjs):
//    SunLight + SunLightShadow cascades, point-light shadows, customDepthMaterial / customDistanceMaterial, Data3DTexture +
//    WebGL3DRenderTarget (sampler3D), ShaderLib-injected globals (plain {x,y,z,w} / Float32Array uniforms), DataTexture.mipmaps,
//    MeshSurfaceSampler, DecalGeometry, a bare Camera pass, Reflector.
// 4. 10k-instance InstancedMesh update cost.
using System.Diagnostics;
using System.Text.RegularExpressions;
using GateKit;

// ── 1. in-process parity ─────────────────────────────────────────────────────────────────────────
Gate.Info("in-process parity with three.js r186 (tools/ThreeGate/ref)");
var results = KitTests.Run();
foreach (var group in new[] { ("math:", "math / scene graph / cameras / raycaster / OrbitControls"), ("geo:", "geometries + addons"), ("curve:", "curves / shapes / ShapePath"),
                               ("earcut", "earcut"), ("noise", "noise"), ("anim:", "animation"), ("api:", "API smoke") })
{
    var rs = results.Where(r => r.name.StartsWith(group.Item1)).ToList();
    var bad = rs.Where(r => !r.ok).ToList();
    foreach (var b in bad) Gate.Info($"  FAIL {b.name}: {b.error}");
    if (rs.Count > 0) Gate.Check($"{group.Item2} ({rs.Count} cases)", bad.Count == 0, bad.Count == 0 ? (group.Item1 == "math:" ? $"max rel diff {MathTests.MaxDiff:E1}" : "match") : $"{bad.Count} differ");
}
var other = results.Where(r => !new[] { "math:", "geo:", "curve:", "earcut", "noise", "anim:", "api:" }.Any(p => r.name.StartsWith(p))).ToList();
if (other.Count > 0) Gate.Check($"other in-process checks ({other.Count})", other.All(r => r.ok), string.Join(", ", other.Where(r => !r.ok).Select(r => r.name)));
Gate.Blank();

// ── 2. engine attributes ─────────────────────────────────────────────────────────────────────────
string tmp = Path.Combine(Path.GetTempPath(), "three_gate");
Directory.CreateDirectory(tmp);
Gate.Info("engine custom + per-instance vertex attributes (sketches/attributes_test.cs)");
{
    var dll = Build("sketches/attributes_test.cs");
    var png = RunOut(dll, "attributes", out var outp, "1600x900", "--frames", "6");
    var im = GateImage.Load(png);
    var probes = Regex.Matches(outp, @"PROBE (\S+) (\d+) (\d+)").ToDictionary(m => m.Groups[1].Value, m => im[int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value)]);
    (byte R, byte G, byte B) P(string n) => probes.TryGetValue(n, out var c) ? c : ((byte)0, (byte)0, (byte)0);
    string S((byte R, byte G, byte B) c) => $"({c.R},{c.G},{c.B})";
    Gate.Check("per-vertex attribute (static draw)", P("A_left").B > 200 && P("A_left").R < 60 && P("A_right").R > 200 && P("A_right").B < 60,
               $"left {S(P("A_left"))} right {S(P("A_right"))}");
    Gate.Check("missing attribute reads 0", P("E_mid").B > 200 && P("E_mid").R < 10, $"{S(P("E_mid"))}");
    Gate.Check("Materials.Shader `in` attribute", P("B_top").G > 200 && P("B_bottom").G < 60 && P("B_top").R < 10, $"bottom {S(P("B_bottom"))} top {S(P("B_top"))}");
    bool inst = true; var detail = new List<string>();
    for (int i = 0; i < 3; i++)
    {
        var c0 = P($"C_{i}_0"); var c2 = P($"C_{i}_2");
        byte Ch((byte R, byte G, byte B) c) => i == 0 ? c.R : i == 1 ? c.G : c.B;
        int others((byte R, byte G, byte B) c) => c.R + c.G + c.B - Ch(c);
        inst &= Ch(c0) > 200 && others(c0) < 20 && Ch(c2) < Ch(c0) * 0.6 && Ch(c2) > 30;
        detail.Add($"{S(c0)}→{S(c2)}");
    }
    Gate.Check("instance colours × per-instance attribute", inst, string.Join(" ", detail));
    var fo = P("F_overlap");
    Gate.Check("transparent instances sort with the others", fo.B > fo.R + 30, $"overlap {S(fo)} (blue in front → B > R)");
    Gate.Check("per-vertex attribute (auto-instanced lane)", P("D0_left").B > 200 && P("D0_right").R > 200 && P("D4_left").B > 200 && P("D4_right").R > 200,
               $"{S(P("D0_left"))} {S(P("D0_right"))} … {S(P("D4_left"))} {S(P("D4_right"))}");
}
Gate.Blank();

// ── 2b. renderer options / getContext / readPixels / extra renderers ─────────────────────────────
Gate.Info("WebGLRenderer options, getContext().readPixels, portrait renderers (sketches/three_context.cs)");
{
    RunOut(Build("sketches/three_context.cs"), "context", out var ctx, "800x450", "--frames", "6");
    var lines = Regex.Matches(ctx, @"^CTX (ok|FAIL) (.+)$", RegexOptions.Multiline);
    foreach (Match m in lines) Gate.Check(m.Groups[2].Value.Split(':')[0], m.Groups[1].Value == "ok", m.Groups[1].Value == "ok" ? "" : m.Groups[2].Value);
    Gate.Check("context checks ran", lines.Count >= 10 && ctx.Contains("CTX done"), $"{lines.Count} checks");
}
Gate.Blank();

// ── 3. render parity vs three.js ─────────────────────────────────────────────────────────────────
Gate.Info("render parity vs three.js r186 (800x450, mean |Δ| per channel 0-255, share of pixels off by > 32)");
foreach (var (name, extra, maxMean, maxFar) in new (string, string[], double, double)[]
{
    ("lights", [], 0.3, 0.3),             // directional shadow (PCF) + point + spot + hemi + ambient
    ("transparency", [], 0.3, 0.3),       // transparent sorting, two-pass DoubleSide, BackSide, alphaTest, depthWrite
    ("fog", [], 0.3, 0.3),                // Fog + per-material tone mapping (ACES)
    ("bloom", [], 1.5, 0.5),              // EffectComposer + RenderPass + UnrealBloomPass + OutputPass
    ("instancing", ["--n", "40"], 0.3, 0.3),   // InstancedMesh setColorAt + InstancedBufferAttribute via onBeforeCompile
    ("shaders", [], 0.3, 0.3),            // ShaderMaterial / RawShaderMaterial (GLSL3) / onBeforeCompile
    ("skinning", [], 0.3, 0.3),           // SkinnedMesh + Skeleton + AnimationMixer (blend) + property tracks + shadows
    ("materials", [], 0.5, 0.5),          // Standard roughness × metalness, Basic/Lambert/Phong/Toon/Normal/Physical
    ("geometries", [], 0.5, 0.5),         // every geometry + addons, shaded + wireframe
    ("points", [], 1.0, 1.0),             // points (size attenuation), lines, dashed, loops, sprites
    ("misc", [], 0.3, 0.3),               // clipping planes, LOD, texture background, material arrays, draw range
    ("skull", [], 0.5, 0.5),              // REAL model builder port (darker-below SDF skull + magma onBeforeCompile)
    ("state", [], 0.3, 0.3),              // blending modes, polygonOffset, colorWrite, depthFunc, float/half DataTextures, wrapS≠wrapT, drawRange
    ("passes", ["--tm", "agx"], 1.0, 0.5), // composer: ShaderPass before (HDR) and after (display) OutputPass, AgX tone mapping
    ("canvas", [], 0.5, 0.5),             // CanvasTexture: repeat / mipmaps / sprite; the last paint re-uploads only its rows
    ("pmrem", [], 0.3, 0.3),
    ("batched", [], 0.3, 0.3),
    ("arraytex", [], 0.3, 0.3),           // DataArrayTexture (sampler2DArray, sRGB, mipmaps, addLayerUpdate) + DataTexture addUpdateRange            // BatchedMesh: add/delete/re-point/hide instances, colours, getIndirectIndex data texture, shadows, growth              // PMREMGenerator.fromScene(RoomEnvironment) + blurred custom scene + equirect envMap, IBL on Standard/Physical/Lambert/Phong
})
{
    var refPath = Path.Combine(Gate.Root, "tools", "baselines", "three", $"ts_{name}.png");
    if (!File.Exists(refPath)) { Gate.Check($"{name}", false, "missing " + refPath); continue; }
    var png = RunOut(Build($"sketches/three_{name}.cs"), name, out _, "800x450", extra);
    var (mean, far, peak) = Compare(GateImage.Load(refPath), GateImage.Load(png));
    Gate.Check($"{name,-13} vs three.js", mean <= maxMean && far <= maxFar, $"mean |d| {mean:F2}, >32: {far:F2}%, peak {peak}");
}
Gate.Blank();

// ── 3c. MALLEUS's three features, WebGPU and GL ──────────────────────────────────────────────────
Gate.Info("SunLight cascades / point shadows / custom depth + distance materials, Data3DTexture + WebGL3DRenderTarget, ShaderLib");
Gate.Info("globals + DataTexture.mipmaps + MeshSurfaceSampler + DecalGeometry, Reflector — vs three.js r186, WebGPU and GL (800x450)");
foreach (var (sketch, refName, extra, maxMean, maxFar) in new (string, string, string[], double, double)[]
{
    ("sun", "sun", [], 0.3, 0.3),                       // SunLight + SunLightShadow (2 cascades), customDepthMaterial, InstancedMesh casters
    ("sun", "sun_point", ["--mode", "point"], 0.3, 0.3),  // + PointLight shadow (cube faces), customDistanceMaterial
    ("volume", "volume", [], 0.3, 0.3),                 // Data3DTexture + WebGL3DRenderTarget slices as sampler3D, bare Camera pass
    ("globals", "globals", [], 0.3, 0.3),               // ShaderLib / UniformsLib.fog globals ({x,y,z,w}, Float32Array mat4), mipmaps, sampler, decals
    ("reflector", "reflector", [], 0.3, 0.3),           // Reflector (two mirrors reflecting each other) under a shadowing SunLight
})
{
    var refPath = Path.Combine(Gate.Root, "tools", "baselines", "three", $"ts_{refName}.png");
    if (!File.Exists(refPath)) { Gate.Check($"{refName}", false, "missing " + refPath); continue; }
    var dll = Build($"sketches/three_{sketch}.cs");
    foreach (var gl in new[] { false, true })
    {
        var args2 = gl ? extra.Append("--gl").ToArray() : extra;
        var png = RunOut(dll, refName + (gl ? "_gl" : "_wgpu"), out _, "800x450", args2);
        var (mean, far, peak) = Compare(GateImage.Load(refPath), GateImage.Load(png));
        Gate.Check($"{refName,-10} {(gl ? "GL" : "WebGPU"),-6} vs three.js", mean <= maxMean && far <= maxFar, $"mean |d| {mean:F2}, >32: {far:F2}%, peak {peak}");
    }
}
Gate.Blank();

// ── 4. instancing cost ───────────────────────────────────────────────────────────────────────────
Gate.Info("InstancedMesh: 10 000 instances re-posed every frame (compose + setMatrixAt + sync; Debug build)");
{
    RunOut(Build("sketches/three_instancing.cs"), "inst_perf", out var perf, "960x540", "--perf", "--frames", "160");
    var ms = Gate.Text(perf, @"update\+sync ([\d.]+) ms");
    double v = ms != null ? double.Parse(ms, System.Globalization.CultureInfo.InvariantCulture) : double.NaN;
    Gate.Check("10k instances update + sync < 8 ms/frame", v < 8, $"{v:F2} ms/frame");
}

return Gate.Report("THREE PASS", "THREE FAIL");

// ── helpers ──────────────────────────────────────────────────────────────────────────────────────
static string Build(string sketch)
{
    var psi = new ProcessStartInfo("dotnet") { WorkingDirectory = Gate.Root, RedirectStandardOutput = true, RedirectStandardError = true };
    psi.ArgumentList.Add("build"); psi.ArgumentList.Add(sketch);
    using var p = Process.Start(psi)!;
    var o = p.StandardOutput.ReadToEndAsync(); var e = p.StandardError.ReadToEndAsync();
    p.WaitForExit();
    var m = Regex.Match(o.Result, @"-> (.+\.dll)\s*$", RegexOptions.Multiline | RegexOptions.RightToLeft);
    if (p.ExitCode != 0 || !m.Success) { Console.Error.WriteLine($"  gate: building {sketch} failed:\n{o.Result}{e.Result}"); Environment.Exit(1); }
    return m.Groups[1].Value.Trim();
}

string RunOut(string dll, string name, out string output, string size, params string[] args)
{
    string png = Path.Combine(tmp, name + ".png");
    if (File.Exists(png)) File.Delete(png);
    var psi = new ProcessStartInfo("dotnet") { WorkingDirectory = Gate.Root, RedirectStandardOutput = true, RedirectStandardError = true };
    psi.Environment["BDV_FIXED_DT"] = "0.016667";
    psi.ArgumentList.Add(dll);
    foreach (var a in args) psi.ArgumentList.Add(a);
    if (!args.Contains("--frames")) { psi.ArgumentList.Add("--frames"); psi.ArgumentList.Add("8"); }
    foreach (var a in new[] { "--shot", png, "--size", size, "--nostats", "--offscreen", "--dpr", "1" }) psi.ArgumentList.Add(a);
    using var p = Process.Start(psi)!;
    var o = p.StandardOutput.ReadToEndAsync(); var e = p.StandardError.ReadToEndAsync();
    if (!p.WaitForExit(Gate.TimeoutSeconds * 1000)) { try { p.Kill(true); } catch { } Console.Error.WriteLine($"  gate: {name} timed out"); Environment.Exit(1); }
    output = o.Result + e.Result;
    if (!File.Exists(png) || p.ExitCode != 0) { Console.Error.WriteLine($"  gate: {name} produced no frame:\n{output}"); Environment.Exit(1); }
    return png;
}

static (double Mean, double FarPct, int Peak) Compare(GateImage a, GateImage b)
{
    long sum = 0, far = 0; int peak = 0;
    int w = Math.Min(a.Width, b.Width), h = Math.Min(a.Height, b.Height);
    for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            var (r0, g0, b0) = a[x, y]; var (r1, g1, b1) = b[x, y];
            int dr = Math.Abs(r0 - r1), dg = Math.Abs(g0 - g1), db = Math.Abs(b0 - b1);
            sum += dr + dg + db;
            int m = Math.Max(dr, Math.Max(dg, db));
            if (m > 32) far++;
            if (m > peak) peak = m;
        }
    return (sum / (3.0 * w * h), 100.0 * far / (w * h), peak);
}
