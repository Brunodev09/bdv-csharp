#:project GateKit/GateKit.csproj
// WebGPU backend gate (wgpu-native v29): the generated bindings against the release's webgpu.h, device, offscreen render +
// readback on both RHI backends, the GLSL translator on the shaders the engine really compiles (+ its built-in cases and
// the C# layout vs SPIR-V cross-check), std140 layouts and buffer textures (storage buffers) read back from the GPU, the
// on-disk shader cache, compute culling + indirect draws, and (phase B) the engine's NORMAL render path on WebGPU —
// MeshRenderer, textures, meshes, render targets, shadows, post-fx, snapshots — with the same pictures as OpenGL, scene by
// scene; [wave 2] the 2D lane, game UI, DOM, three.js renderer, point sprites and multi-draw-indirect. Also prints what naga accepts today (webgpu_test --mode naga: which translator workarounds an upgrade could drop).
//
//   dotnet run tools/check_webgpu.cs            (about 6 minutes; writes /tmp/webgpu_gate_*)
using GateKit;

string T(string n) => Path.Combine(Path.GetTempPath(), "webgpu_gate_" + n);

// 0. the generated wgpu-native bindings are current and still match the release's webgpu.h (tools/wgpu_bindgen.cs)
string bind = Gate.RunSketch("tools/wgpu_bindgen.cs", "--check");
Gate.Info(bind.Split('\n').FirstOrDefault(l => l.StartsWith("wgpu_bindgen"))?.Trim() ?? "no bindgen line");

// 1. device + compute
string dev = Gate.RunSketch("sketches/webgpu_test.cs", "--mode", "device");
Gate.Info(dev.Split('\n').FirstOrDefault(l => l.StartsWith("DEVICE"))?.Trim() ?? "no DEVICE line");
Gate.Info(Gate.Text(dev, @"(FEATURES \S+)") ?? "no FEATURES line");
// what naga accepts / lays out right today (informational: tells an upgrade which translator workarounds can go, §5)
string naga = Gate.RunSketch("sketches/webgpu_test.cs", "--mode", "naga");
foreach (var l in naga.Split('\n').Where(l => l.StartsWith("NAGA std140"))) Gate.Info(l.Trim().Length > 160 ? l.Trim()[..160] + "…" : l.Trim());

// 2. offscreen render + readback, both backends: the same triangle/quad scene, pixel for pixel
string triW = Gate.RunSketch("sketches/webgpu_triangle.cs", "--backend", "webgpu", "--headless", "--shot", T("tri_webgpu.png"), "--frames", "3");
string triG = Gate.RunSketch("sketches/webgpu_triangle.cs", "--backend", "gl", "--headless", "--shot", T("tri_gl.png"), "--frames", "3");
string? pixW = Gate.Text(triW, @"PIXELS (.*)"), pixG = Gate.Text(triG, @"PIXELS (.*)");
bool triExpected = pixW != null && pixW.Contains("top=<255, 0, 0, 255>") && pixW.Contains("bottomLeft=<0, 255, 0, 255>") && pixW.Contains("clear=<26, 26, 31, 255>");
double triDiff = File.Exists(T("tri_webgpu.png")) && File.Exists(T("tri_gl.png"))
    ? 100.0 * GateImage.CountDiffering(GateImage.Load(T("tri_webgpu.png")), GateImage.Load(T("tri_gl.png")), 2) / GateImage.Load(T("tri_gl.png")).PixelCount : 100;

// 3. std140 layouts through the GLSL bridge, read back from the GPU (scalar/vec2 arrays, mat3, mat2, structs, bools)
string layW = Gate.RunSketch("sketches/webgpu_test.cs", "--mode", "layout", "--backend", "webgpu");
string layG = Gate.RunSketch("sketches/webgpu_test.cs", "--mode", "layout", "--backend", "gl");

// 4. the translator on a fresh corpus: every program the GL backend links while rendering these sketches
string corpus = T("corpus");
if (Directory.Exists(corpus)) Directory.Delete(corpus, true);
Environment.SetEnvironmentVariable("BDV_DUMP_GLSL", corpus);
foreach (var sk in new[] { "render_test", "shaderhook_test", "three_materials", "three_lights", "three_pmrem", "three_points", "shadow_test",
                           "skin_test", "postfx_test", "particles_test", "sky_test", "battlemap_test", "canvas2d_demo" })
    Gate.RunSketch($"sketches/{sk}.cs", "--shot", T($"corpus_{sk}.png"), "--frames", "4");
Environment.SetEnvironmentVariable("BDV_DUMP_GLSL", null);
string shW = Gate.RunSketch("sketches/webgpu_test.cs", "--mode", "shaders", "--corpus", corpus);
string shG = Gate.RunSketch("sketches/webgpu_test.cs", "--mode", "shaders-gl", "--corpus", corpus);
int total = Gate.Int(shW, @"SHADERS backend=WebGpu total=(\d+)"), okW = Gate.Int(shW, @"SHADERS backend=WebGpu total=\d+ ok=(\d+)");
int totalG = Gate.Int(shG, @"SHADERS backend=Gl total=(\d+)"), okG = Gate.Int(shG, @"SHADERS backend=Gl total=\d+ ok=(\d+)");
string mand = Gate.Text(shW, @"MANDATORY (.*)") ?? "";
Gate.Info($"corpus: {total} programs; WebGPU pipelines {okW}/{total}, GL flavour {okG}/{totalG}; {mand}");
Gate.Info(Gate.Text(shW, @"(ISSUES .*)") ?? "");
foreach (var l in shW.Split('\n').Where(l => l.TrimStart().StartsWith("FAIL")).Take(5)) Gate.Info(l.Trim());
// built-in translator cases (buffer textures: samplerBuffer → read-only storage buffer) + every corpus program's C#
// std140/std430 layout against its SPIR-V reflection; buffer textures read back through translated shaders on both backends
string trW = Gate.RunSketch("sketches/webgpu_test.cs", "--mode", "translator", "--corpus", corpus);
int nCases = Gate.Int(trW, @"TRANSLATOR cases=(\d+)"), okCases = Gate.Int(trW, @"TRANSLATOR cases=\d+ passed=(\d+)");
int lcTotal = Gate.Int(trW, @"LAYOUTCHECK total=(\d+)"), lcOk = Gate.Int(trW, @"LAYOUTCHECK total=\d+ spirv=\d+ layout_ok=(\d+)");
foreach (var l in trW.Split('\n').Where(l => l.Contains("CASE FAIL") || l.Contains("MISMATCH")).Take(5)) Gate.Info(l.Trim());
// 4b. the on-disk shader cache (GlslProgramCache): the corpus cold (empty cache dir) then warm (from disk) in one process —
//     every hit must serialise exactly like a fresh translation (also renamed programs, 4 threads, option keying, delegate
//     options, corrupt entries) — then a second process on the warm directory: what a second launch pays.
string scDir = T("shadercache");
if (Directory.Exists(scDir)) Directory.Delete(scDir, true);
string sc = Gate.RunSketch("sketches/webgpu_test.cs", "--mode", "cache", "--corpus", corpus, "--cache-dir", scDir);
string scW = Gate.RunSketch("sketches/webgpu_test.cs", "--mode", "cache", "--corpus", corpus, "--cache-dir", scDir, "--warm-only");
Gate.Info(Gate.Text(sc, @"(SHADERCACHE programs.*)") ?? "no SHADERCACHE line");
Gate.Info(Gate.Text(scW, @"(SHADERCACHE-WARM .*)") ?? "no SHADERCACHE-WARM line");
foreach (var l in sc.Split('\n').Where(l => l.TrimStart().StartsWith("FAIL")).Take(5)) Gate.Info(l.Trim());
float scCold = Gate.Float(sc, @"cold_ms=([\d.]+)"), scWarm = Gate.Float(scW, @"warm_ms=([\d.]+)");
string stW = Gate.RunSketch("sketches/webgpu_test.cs", "--mode", "storage", "--backend", "webgpu");
string stG = Gate.RunSketch("sketches/webgpu_test.cs", "--mode", "storage", "--backend", "gl");

// 5. GPU-driven: compute frustum culling writes indirect args; the GPU's visible set must equal the CPU's, and the
//    picture must equal the per-object path's
string cull = Gate.RunSketch("sketches/webgpu_bench.cs", "--backend", "webgpu", "--mode", "gpu", "--objects", "20000", "--warmup", "4", "--measure", "4", "--check", "--shot", T("cull_gpu.png"));
string cullM = Gate.RunSketch("sketches/webgpu_bench.cs", "--backend", "webgpu", "--mode", "gpu-multi", "--objects", "20000", "--warmup", "4", "--measure", "4", "--check");
string plain = Gate.RunSketch("sketches/webgpu_bench.cs", "--backend", "webgpu", "--mode", "plain", "--objects", "20000", "--warmup", "4", "--measure", "4", "--shot", T("cull_plain.png"));
double cullDiff = File.Exists(T("cull_gpu.png")) && File.Exists(T("cull_plain.png"))
    ? 100.0 * GateImage.CountDiffering(GateImage.Load(T("cull_gpu.png")), GateImage.Load(T("cull_plain.png")), 4) / GateImage.Load(T("cull_plain.png")).PixelCount : 100;
Gate.Info(cull.Split('\n').FirstOrDefault(l => l.StartsWith("CULLCHECK"))?.Trim() ?? "no CULLCHECK");

// 6. the engine on WebGPU vs OpenGL: the same lit, textured, shadowed scene
string eGl = Gate.RunSketch("sketches/webgpu_demo.cs", "--shot", T("demo_gl.png"), "--size", "960x540", "--offscreen", "--frames", "4", "--nostats");
string eWg = Gate.RunSketch("sketches/webgpu_demo.cs", "--webgpu", "--shot", T("demo_webgpu.png"), "--size", "960x540", "--offscreen", "--frames", "4", "--nostats");
string rGl = Gate.RunSketch("sketches/webgpu_demo.cs", "--rhi", "gl", "--shot", T("demo_rhi_gl.png"), "--size", "960x540");
string rWg = Gate.RunSketch("sketches/webgpu_demo.cs", "--rhi", "webgpu", "--shot", T("demo_rhi_webgpu.png"), "--size", "960x540");
(double gt8, double gt24) Cmp(string a, string b)
{
    if (!File.Exists(a) || !File.Exists(b)) return (100, 100);
    var x = GateImage.Load(a); var y = GateImage.Load(b);
    if (x.Width != y.Width || x.Height != y.Height) return (100, 100);
    return (100.0 * GateImage.CountDiffering(x, y, 8) / x.PixelCount, 100.0 * GateImage.CountDiffering(x, y, 24) / x.PixelCount);
}
var engineVs = Cmp(T("demo_gl.png"), T("demo_webgpu.png"));
var rhiGlVsEngine = Cmp(T("demo_gl.png"), T("demo_rhi_gl.png"));
var rhiVs = Cmp(T("demo_rhi_gl.png"), T("demo_rhi_webgpu.png"));
Gate.Info($"engine GL vs engine WebGPU: {engineVs.gt8:F2}% of pixels differ by > 8, {engineVs.gt24:F2}% by > 24");

// 6b. present capture (--present-capture): the image each backend hands the OS at present time, from a REAL window, must
//     equal the --shot of the same frame (WebGPU: the swap-chain texture read back before present; GL: the default
//     framebuffer before the swap). Skipped with a note when no window can be created (headless CI).
var present = new List<(string backend, string note, double gt8, bool ran)>();
foreach (var backend in new[] { "webgpu", "gl" })
{
    string pc = T($"present_{backend}.png"), ps = T($"present_shot_{backend}.png");
    foreach (var f in new[] { pc, ps }) if (File.Exists(f)) File.Delete(f);
    var pargs = new List<string>();
    if (backend == "webgpu") pargs.Add("--webgpu");
    pargs.AddRange(new[] { "--present-capture", pc, "--present-capture-frame", "4", "--shot", ps, "--frames", "4", "--size", "960x540", "--nostats" });
    string po = Gate.RunSketch("sketches/webgpu_demo.cs", pargs.ToArray());
    bool noWindow = !Gate.Has(po, "[capture]") && (po.Contains("window", StringComparison.OrdinalIgnoreCase) || po.Contains("display", StringComparison.OrdinalIgnoreCase));
    if (noWindow || Gate.Has(po, "[present-capture] unavailable")) { present.Add((backend, Gate.Text(po, @"(\[present-capture\] unavailable[^\n]*)") ?? "no window could be created", 0, false)); continue; }
    present.Add((backend, Gate.Text(po, @"\[present-capture\] saved \S+ \((\d+x\d+)\)") ?? "no capture", File.Exists(pc) && File.Exists(ps) ? Cmp(ps, pc).gt8 : 100, true));
}
foreach (var p in present) Gate.Info($"present capture ({p.backend}, window): {(p.ran ? $"{p.note}, {p.gt8:F3}% of pixels differ from the --shot by > 8" : "SKIPPED — " + p.note)}");

// 7. [phase B] the engine's normal render path on WebGPU (World → MeshRenderer / PostProcess / Snapshot through Gfx.Ctx on the
//    RHI) against OpenGL, scene by scene: package 1 (textures: formats, arrays, mips by blit, sub-rect updates; render targets;
//    readback), package 2 (meshes: dynamic updates, draw ranges, instancing, custom / per-instance attributes, lines) and
//    package 3 (every Shader through the GLSL bridge: surface families, hooks, custom materials, skinning, depth, post-fx).
var phaseB = new (string name, string sketch, string[] args)[]
{
    ("resources", "sketches/webgpu_resources.cs", new[] { "--size", "1280x720", "--offscreen", "--frames", "12", "--fixed-dt", "0.016667" }),
    ("render", "sketches/render_test.cs", new[] { "--size", "1280x720", "--offscreen", "--frames", "20", "--snapshot", "SNAP" }),
    ("shadows", "sketches/shadow_test.cs", new[] { "--size", "1280x720", "--offscreen", "--frames", "20", "--fixed-dt", "0.016667" }),
    ("skinning", "sketches/skin_test.cs", new[] { "--size", "1280x720", "--offscreen", "--frames", "20", "--fixed-dt", "0.016667" }),
    ("hooks", "sketches/shaderhook_test.cs", new[] { "--size", "1280x720", "--offscreen", "--frames", "20", "--fixed-dt", "0.016667" }),
    ("postfx", "sketches/postfx_test.cs", new[] { "--size", "1280x720", "--offscreen", "--frames", "20", "--fixed-dt", "0.016667" }),
    ("particles", "sketches/particles_test.cs", new[] { "--size", "1280x720", "--offscreen", "--frames", "20", "--fixed-dt", "0.016667" }),
    ("transparency", "sketches/transparency_test.cs", new[] { "--size", "1280x720", "--offscreen", "--frames", "20", "--fixed-dt", "0.016667" }),
    // [wave 2] package 6 (2D lane, game UI, font atlases), 7 (DOM painters over three) and 8 (three.js renderer, point sprites)
    ("2d", "sketches/hello2d.cs", new[] { "--size", "960x540", "--offscreen", "--dpr", "1", "--frames", "30", "--fixed-dt", "0.016667" }),
    ("game-ui", "sketches/ui_game_demo.cs", new[] { "--size", "960x540", "--offscreen", "--dpr", "1", "--frames", "30", "--fixed-dt", "0.016667" }),
    ("dom", "sketches/dom_three.cs", new[] { "--size", "960x540", "--offscreen", "--dpr", "1", "--frames", "30", "--fixed-dt", "0.016667" }),
    ("three", "sketches/three_materials.cs", new[] { "--size", "960x540", "--offscreen", "--dpr", "1", "--frames", "30", "--fixed-dt", "0.016667" }),
    ("points", "sketches/three_points.cs", new[] { "--size", "960x540", "--offscreen", "--dpr", "1", "--frames", "10", "--fixed-dt", "0.016667" }),
};
var phaseBResults = new List<(string name, (double gt8, double gt24) d, string wgOut, bool snapSame)>();
foreach (var (name, sketch, args0) in phaseB)
{
    string snapGl = T($"pb_{name}_snap_gl.png"), snapWg = T($"pb_{name}_snap_webgpu.png");
    string[] A(string png, string snap, bool wg)
    {
        var l = new List<string>();
        if (wg) l.Add("--webgpu");
        l.AddRange(new[] { "--shot", png, "--nostats" });
        foreach (var a in args0) l.Add(a == "SNAP" ? snap : a);
        return l.ToArray();
    }
    Gate.RunSketch(sketch, A(T($"pb_{name}_gl.png"), snapGl, false));
    string wgOut = Gate.RunSketch(sketch, A(T($"pb_{name}_webgpu.png"), snapWg, true));
    bool snapSame = !args0.Contains("SNAP") || (File.Exists(snapGl) && File.Exists(snapWg) && Cmp(snapGl, snapWg).gt8 < 0.01);
    phaseBResults.Add((name, Cmp(T($"pb_{name}_gl.png"), T($"pb_{name}_webgpu.png")), wgOut, snapSame));
}
foreach (var r in phaseBResults)
    Gate.Info($"phase B {r.name,-12} GL vs WebGPU: {r.d.gt8:F3}% > 8, {r.d.gt24:F3}% > 24; {Gate.Text(r.wgOut, @"\[webgpu\] (draws=\d+ gpu_draws=\d+)") ?? "no capture"} {Gate.Text(r.wgOut, @"(unsupported=\d+)")}{(r.snapSame ? "" : "; SNAPSHOT DIFFERS")}");
Gate.Info($"engine GL vs RHI-on-GL: {rhiGlVsEngine.gt8:F2}% > 8; RHI GL vs RHI WebGPU: {rhiVs.gt8:F2}% > 8, {rhiVs.gt24:F2}% > 24");

// 8. [wave 2] glMultiDrawElements on WebGPU: merged ranges + one MultiDrawIndexedIndirect per multi-draw must give the
//    same picture as separate draws (BDV_WEBGPU_MDI=0) with fewer WebGPU draw calls (three_autobatch: automatic batches)
string[] abArgs = { "--webgpu", "--autobatch", "1", "--nostats", "--size", "960x540", "--offscreen", "--dpr", "1", "--frames", "30", "--fixed-dt", "0.016667" };
string mdiOut = Gate.RunSketch("sketches/three_autobatch.cs", [.. abArgs, "--shot", T("mdi_on.png")]);
Environment.SetEnvironmentVariable("BDV_WEBGPU_MDI", "0");
string loopOut = Gate.RunSketch("sketches/three_autobatch.cs", [.. abArgs, "--shot", T("mdi_off.png")]);
Environment.SetEnvironmentVariable("BDV_WEBGPU_MDI", null);
int mdiDraws = int.TryParse(Gate.Text(mdiOut, @"gpu_draws=(\d+)"), out var md) ? md : -1, loopDraws = int.TryParse(Gate.Text(loopOut, @"gpu_draws=(\d+)"), out var ld) ? ld : -1;
var mdiDiff = File.Exists(T("mdi_on.png")) && File.Exists(T("mdi_off.png")) ? Cmp(T("mdi_on.png"), T("mdi_off.png")) : (100.0, 100.0);
Gate.Info($"multi-draw: {Gate.Text(mdiOut, @"(multidraw=\S+)") ?? "?"}, WebGPU draws {mdiDraws} with multi-draw-indirect vs {loopDraws} looped");

// 9. [wave 3 perf] the GPU scene (MeshRenderer.GpuScene: persistent object data, GPU culling, indirect draws, the static
//    shadow cache) on a ~3 200-object field with moving objects and a moving caster: the GPU's visible sets equal
//    MeshRenderer's CPU frustum test object for object (camera and light frustums); the cached shadow map gives the
//    uncached picture bit for bit; the GPU-scene picture equals the CPU lanes' (BDV_WEBGPU_GPUSCENE=0) and GL's
string[] gsArgs = { "--nostats", "--size", "960x540", "--offscreen", "--dpr", "1", "--frames", "40", "--fixed-dt", "0.016667" };
string gsOn = Gate.RunSketch("sketches/gpuscene_check.cs", [.. gsArgs, "--webgpu", "--cull-check", "--shot", T("gs_on.png")]);
Environment.SetEnvironmentVariable("BDV_WEBGPU_SHADOWCACHE", "0");
string gsNoCache = Gate.RunSketch("sketches/gpuscene_check.cs", [.. gsArgs, "--webgpu", "--shot", T("gs_nocache.png")]);
Environment.SetEnvironmentVariable("BDV_WEBGPU_SHADOWCACHE", null);
Environment.SetEnvironmentVariable("BDV_WEBGPU_GPUSCENE", "0");
string gsCpu = Gate.RunSketch("sketches/gpuscene_check.cs", [.. gsArgs, "--webgpu", "--shot", T("gs_cpu.png")]);
Environment.SetEnvironmentVariable("BDV_WEBGPU_GPUSCENE", null);
Gate.RunSketch("sketches/gpuscene_check.cs", [.. gsArgs, "--shot", T("gs_gl.png")]);
var gsCache = File.Exists(T("gs_on.png")) && File.Exists(T("gs_nocache.png")) ? GateImage.PeakDelta(GateImage.Load(T("gs_on.png")), GateImage.Load(T("gs_nocache.png"))) : 255;
var gsVsCpu = Cmp(T("gs_on.png"), T("gs_cpu.png"));
var gsVsGl = Cmp(T("gs_gl.png"), T("gs_on.png"));
long gsBakes = Gate.Int(gsOn, @"SHADOWCACHE bakes=(\d+)"), gsHits = Gate.Int(gsOn, @"SHADOWCACHE bakes=\d+ hits=(\d+)");
Gate.Info(Gate.Text(gsOn, @"(GPUCULLCHECK .*)") ?? "no GPUCULLCHECK line");
Gate.Info($"GPU scene: draws {Gate.Text(gsOn, @"\[webgpu\] draws=(\d+)")} (CPU lanes: {Gate.Text(gsCpu, @"\[webgpu\] draws=(\d+)")}); static shadow cache: {gsBakes} bakes, {gsHits} hits, cached vs uncached peak {gsCache}; vs CPU lanes {gsVsCpu.gt8:F3}% > 8; GL vs WebGPU {gsVsGl.gt8:F3}% > 8");
Gate.Blank();

Gate.Check("wgpu bindings == the release's webgpu.h", Gate.Has(bind, "up to date") && Gate.Has(bind, "): ok"), Gate.Text(bind, @"header check \((.*?)\)") ?? "no report");
Gate.Check("WebGPU device on Metal", Gate.Has(dev, "DEVICE ok") && Gate.Has(dev, "Metal"), Gate.Text(dev, "adapter=\"([^\"]+)\"") ?? "no device");
Gate.Check("compute dispatch reads back", Gate.Has(dev, "COMPUTE ok"), Gate.Text(dev, @"(COMPUTE .*)") ?? "no report");
Gate.Check("offscreen render + readback (WebGPU)", triExpected, pixW ?? "no pixels");
Gate.Check("same picture on GL and WebGPU (RHI)", pixW != null && pixW == pixG && triDiff < 0.01, $"{triDiff:F3}% differ; GL {pixG}");
Gate.Check("std140 layouts read back right (WebGPU)", Gate.Has(layW, "PASS"), Gate.Text(layW, @"(LAYOUT backend.*)") ?? "no report");
Gate.Check("std140 layouts read back right (GL)", Gate.Has(layG, "PASS"), Gate.Text(layG, @"(LAYOUT backend.*)") ?? "no report");
Gate.Check("corpus translates to WebGPU pipelines", total >= 50 && okW == total, $"{okW}/{total}");
Gate.Check("GL flavour of the corpus links", totalG == total && okG == totalG, $"{okG}/{totalG}");
Gate.Check("engine / three / hook shaders all pass", mand.Length > 0 && !mand.Contains("FAIL") && mand.Contains("mesh_lit=ok") && mand.Contains("MeshStandardMaterial=ok") && mand.Contains("hook_=ok"), mand);
Gate.Check("translator cases (buffer textures)", nCases >= 4 && okCases == nCases, $"{okCases}/{nCases}");
Gate.Check("C# layouts == SPIR-V reflection (corpus)", lcTotal == total && lcOk == lcTotal, $"{lcOk}/{lcTotal}");
Gate.Check("buffer textures read back (storage / GL)", Gate.Has(stW, "STORAGE backend=WebGpu") && Gate.Has(stW, "PASS") && Gate.Has(stW, "errors=0") && Gate.Has(stG, "STORAGE backend=Gl") && Gate.Has(stG, "PASS"),
           Gate.Text(stW, @"(STORAGE backend.*)") + " | " + Gate.Text(stG, @"(STORAGE backend.*)"));
Gate.Check("GPU culling == CPU culling", Gate.Has(cull, "CULLCHECK") && Gate.Has(cull, "PASS") && Gate.Has(cullM, "PASS"), Gate.Text(cull, @"(CULLCHECK .*)") ?? "no check");
Gate.Check("indirect draws = per-object draws", cullDiff < 0.05, $"{cullDiff:F3}% of pixels differ");
Gate.Check("no WebGPU validation errors", Gate.Has(cull, "errors=0") && Gate.Has(plain, "errors=0") && Gate.Has(eWg, "errors=0") && Gate.Has(rWg, "errors=0"), Gate.Text(eWg, @"\[webgpu\] (draws=.*)") ?? "no report");
Gate.Check("RHI on GL == the engine's GL renderer", rhiGlVsEngine.gt8 < 0.1, $"{rhiGlVsEngine.gt8:F3}% > 8");
Gate.Check("RHI WebGPU == RHI GL", rhiVs.gt8 < 1.0 && rhiVs.gt24 < 0.2, $"{rhiVs.gt8:F2}% > 8, {rhiVs.gt24:F2}% > 24");
Gate.Check("engine boots on WebGPU, same picture", Gate.Has(eWg, "[capture]") && engineVs.gt8 < 1.0 && engineVs.gt24 < 0.2, $"{engineVs.gt8:F2}% > 8, {engineVs.gt24:F2}% > 24");
Gate.Check("shader cache: hits == fresh translations", Gate.Has(sc, " PASS") && Gate.Text(sc, @"SHADERCACHE programs=(\d+)") == total.ToString(),
           Gate.Text(sc, @"(identical=\S+ renamed=\S+ parallel=\S+ keyed=\S+ delegates=\S+ corrupt=\S+)") ?? "no report");
// (wave 2: SPIR-V is compiled at -O0 now, ~5x faster cold: an order of magnitude is the bar, not 20x)
Gate.Check("shader cache: warm launch << cold", Gate.Has(scW, "SHADERCACHE-WARM") && Gate.Has(scW, " PASS") && scWarm < 0.10f * scCold,
           $"{scWarm:F0} ms warm (new process, {Gate.Text(scW, @"per_program_ms=([\d.]+)")} ms/program) vs {scCold:F0} ms cold");
foreach (var p in present)
    if (p.ran) Gate.Check($"present capture == shot ({p.backend} window)", p.gt8 < 0.01, $"{p.note}, {p.gt8:F3}% > 8");
    else Gate.Info($"  skip present capture ({p.backend}): {p.note}");
foreach (var r in phaseBResults)
{
    bool clean = Gate.Has(r.wgOut, "[capture]") && Gate.Has(r.wgOut, " unsupported=0 ") && Gate.Has(r.wgOut, "errors=0") && Gate.Has(r.wgOut, "shader_failed=0");
    Gate.Check($"normal path on WebGPU: {r.name}", clean && r.d.gt8 < 0.5 && r.d.gt24 < 0.2 && r.snapSame,
               $"{r.d.gt8:F3}% > 8, {r.d.gt24:F3}% > 24{(clean ? "" : " — " + (Gate.Text(r.wgOut, @"\[webgpu\] (draws=.*)") ?? "no capture"))}{(r.snapSame ? "" : ", snapshot differs")}");
}

Gate.Check("multi-draw-indirect == separate draws (autobatch)", mdiDiff.Item1 == 0 && mdiDraws > 0 && loopDraws > mdiDraws && Gate.Has(mdiOut, "errors=0"),
           $"{mdiDiff.Item1:F3}% of pixels differ, WebGPU draws {mdiDraws} vs {loopDraws}");

Gate.Check("GPU scene: GPU culling == MeshRenderer's CPU culling (camera + light, per object)", Gate.Has(gsOn, "GPUCULLCHECK") && Gate.Has(gsOn, " mismatches=0 PASS") && Gate.Has(gsOn, "errors=0"),
           Gate.Text(gsOn, @"GPUCULLCHECK (.*)") ?? "no check");
Gate.Check("static shadow cache == uncached (moving caster)", gsCache == 0 && gsBakes > 0 && gsHits > gsBakes, $"peak {gsCache}, {gsBakes} bakes, {gsHits} hits");
Gate.Check("GPU scene picture == CPU lanes (WebGPU)", gsVsCpu.gt8 < 0.05 && gsVsCpu.gt24 < 0.05, $"{gsVsCpu.gt8:F3}% > 8, {gsVsCpu.gt24:F3}% > 24");
Gate.Check("GPU scene picture == GL", gsVsGl.gt8 < 0.5 && gsVsGl.gt24 < 0.1, $"{gsVsGl.gt8:F3}% > 8, {gsVsGl.gt24:F3}% > 24");

return Gate.Report("WEBGPU PASS — device, readback, shaders, layouts, GPU culling and the engine on WebGPU", "WEBGPU FAIL");
