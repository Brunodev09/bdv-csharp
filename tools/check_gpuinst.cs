#:project GateKit/GateKit.csproj
// [wyrdmark-gpuinst] InstancePool — GPU-driven instancing (docs/native/gpuinst.md). Scene: sketches/gpuinst_gate.cs (an
// engine test rig: three prototypes with 3 mesh LODs + an impostor level, hooked bark with per-instance data, cut-out leaves,
// 3 sun cascades; optionally a shadowed point light and spot light).
//
//   dotnet run tools/check_gpuinst.cs                 (WebGPU checks + a GL run; -- --quick skips the 100k case)
//
// WebGPU: for every view of a render (camera, 3 cascades, a spot, 6 point-light faces) the GPU's compacted lists equal the
// CPU reference instance for instance (GPUINSTCHECK mismatches=0, no list overflow, every draw's arguments right) — default
// camera, far + top cameras (bands, impostors, distance cull), per-cascade caster rules, hide bits + chunk churn, lights,
// 100 000 instances. Pictures: the GPU path draws exactly what the CPU path draws (same entries, same programs); hide bits
// hide; the pool casts sun shadows; draws per frame = material groups (one MultiDrawIndexedIndirect each); no per-frame
// garbage. GL 4.1 (no compute: the CPU path) draws the same picture.
using GateKit;

Gate.TimeoutSeconds = 1200;
bool quick = args.Contains("--quick");
const string Sk = "sketches/gpuinst_gate.cs";
string[] Common(string png, params string[] extra) => new[] { "--shot", png, "--size", "960x540", "--dpr", "1", "--frames", "30", "--fixed-dt", "0.016667", "--nostats" }.Concat(extra).ToArray();

// ── 1. visible sets: GPU lists == CPU reference, every pass ──
void CheckCase(string name, params string[] extra)
{
    string png = Gate.TempFile($"gi_check_{name}.png");
    var o = Gate.RunSketchOn("webgpu", Sk, Common(png, extra.Concat(new[] { "--check", "--stats" }).ToArray()));
    string? line = Gate.Text(o, "GPUINSTCHECK ([^\\n]*)");
    string? st = Gate.Text(o, "GPUINSTSTATS ([^\\n]*)");
    Gate.Info($"{name}: {st}");
    Gate.Check($"visible sets, GPU == CPU reference: {name}", line != null && line.EndsWith("PASS"), line ?? "no GPUINSTCHECK line");
}
CheckCase("default");
CheckCase("far camera (bands, impostors)", "--cam", "far");
CheckCase("top camera", "--cam", "top");
CheckCase("cascade rules", "--rules");
CheckCase("hide bits + chunk churn", "--hide", "--churn");
CheckCase("a hidden prototype", "--hideproto", "--lights");
CheckCase("a custom-GLSL material (Materials.Shader)", "--custom");
CheckCase("point + spot lights (6 cube faces)", "--lights");
CheckCase("no band (levels pop)", "--band", "0", "--cam", "far");
if (!quick) CheckCase("100 000 instances", "--count", "100000", "--cam", "far");

// ── 2. pictures ──
GateImage Shot(string name, string backend, params string[] extra)
{
    string png = Gate.TempFile($"gi_{name}_{backend}.png");
    Gate.RunSketchOn(backend, Sk, Common(png, extra));
    return GateImage.Load(png);
}
var gpu = Shot("main", "webgpu"); var cpu = Shot("main_cpu", "webgpu", "--cpu");
// (the two paths emit each list in a different order: overlapping instances at equal depth may swap — a pixel or two)
int tieTol = gpu.PixelCount / 100_000;
int d0 = GateImage.CountDiffering(gpu, cpu, 8);
Gate.Check("GPU path == CPU path (same entries, same programs)", d0 <= tieTol, $"{d0} px differ > 8 of {gpu.PixelCount} (exactly equal: {GateImage.CountDiffering(gpu, cpu, 0) == 0})");
var gpuL = Shot("lights", "webgpu", "--lights", "--cam", "near"); var cpuL = Shot("lights_cpu", "webgpu", "--lights", "--cpu");
int d1 = GateImage.CountDiffering(gpuL, cpuL, 8);
Gate.Check("GPU path == CPU path with point + spot shadows", d1 <= tieTol, $"{d1} px differ > 8");
var custom = Shot("custom", "webgpu", "--custom"); var customCpu = Shot("custom_cpu", "webgpu", "--custom", "--cpu");
int dcu = GateImage.CountDiffering(custom, customCpu, 8), dcg = GateImage.CountDiffering(custom, gpu, 8);
Gate.Check("Materials.Shader twin draws (GPU == CPU, and not the default look)", dcu <= tieTol && dcg > gpu.PixelCount / 200, $"GPU vs CPU {dcu} px, vs the hooked conifers {100.0 * dcg / gpu.PixelCount:F1}% px");
var hidden = Shot("hide", "webgpu", "--hide"); var hiddenCpu = Shot("hide_cpu", "webgpu", "--hide", "--cpu");
int dh = GateImage.CountDiffering(hidden, gpu, 8), dhc = GateImage.CountDiffering(hidden, hiddenCpu, 8);
Gate.Check("hide bits hide (a third of the instances), GPU == CPU", dh > gpu.PixelCount / 50 && dhc <= tieTol, $"{100.0 * dh / gpu.PixelCount:F1}% px changed by hiding, GPU vs CPU {dhc} px");
// the pool casts: ground darker than the same view with the pool's shadows off (the sketch's --noshadow) under the trees
var noPool = Shot("nopool", "webgpu", "--nopool");
var noSh = Shot("noshadow", "webgpu", "--noshadow");
int shadowPx = 0;
for (int y = gpu.Height / 2; y < gpu.Height; y++)
    for (int x = 0; x < gpu.Width; x++)
    {
        var (r0, g0, b0) = noPool[x, y]; var (r1, g1, b1) = gpu[x, y]; var (r2, g2, b2) = noSh[x, y];
        bool ground = Math.Abs(r1 - r2) + Math.Abs(g1 - g2) + Math.Abs(b1 - b2) > 24 && Math.Abs(r0 - r2) + Math.Abs(g0 - g2) + Math.Abs(b0 - b2) < 6;
        if (ground && r1 + g1 + b1 < r2 + g2 + b2) shadowPx++;
    }
Gate.Check("the pool casts sun shadows (cascades)", shadowPx > gpu.PixelCount / 100, $"{shadowPx} shadowed ground px in the lower half");

// ── [wyrdmark-flora] draw order + plan-gated indirect draws: the same picture, fewer indirect draws ──
{
    var proto = Shot("protoorder", "webgpu", "--protoorder");
    var all = Shot("allentries", "webgpu", "--allentries");
    int dpo = GateImage.CountDiffering(proto, gpu, 8), dal = GateImage.CountDiffering(all, gpu, 8);
    Gate.Check("near-first draw order (level-major) draws the prototype-order picture", dpo <= tieTol, $"{dpo} px differ > 8");
    Gate.Check("plan-gated indirect draws: skipping the entries with no room draws the every-entry picture", dal <= tieTol, $"{dal} px differ > 8");
    // (with the cascade caster rules the far cascades' LOD-0 entries get no room: the plan has empty entries to skip)
    var o = Gate.RunSketchOn("webgpu", Sk, Common(Gate.TempFile("gi_indirect.png"), "--stats", "--rules"));
    int issued = Gate.Int(o, "GPUINSTINDIRECT issued=([0-9]+)"), entries = Gate.Int(o, "GPUINSTINDIRECT issued=[0-9]+ entries=([0-9]+)");
    Gate.Check("plan-gated indirect draws: fewer indirect draws than entries (cascade rules)", issued > 0 && issued < entries, $"{issued} of {entries} entries issued in a frame");
    // the empty-gap merge: every split (gap 1) and trim-only (one call per group) draw the default picture; trim-only issues the fewest calls
    var rDef = Shot("rules_gapdefault", "webgpu", "--rules");
    var sg1 = Shot("rules_skipgap1", "webgpu", "--rules", "--skipgap", "1");
    var gt = Shot("rules_skiptrim", "webgpu", "--rules", "--skipgap", "1000000");
    var rAll = Shot("rules_allentries", "webgpu", "--rules", "--allentries");
    int dg1 = GateImage.CountDiffering(sg1, rDef, 8), dgt = GateImage.CountDiffering(gt, rDef, 8), dra = GateImage.CountDiffering(rAll, rDef, 8);
    Gate.Check("plan-gated draws with empty entries (cascade rules) draw the every-entry picture", dra <= tieTol, $"{dra} px differ > 8");
    Gate.Check("empty-gap merge: splitting at every empty entry draws the default picture", dg1 <= tieTol, $"{dg1} px differ > 8");
    Gate.Check("empty-gap merge: trim-only (one call per group) draws the default picture", dgt <= tieTol, $"{dgt} px differ > 8");
    int calls = Gate.Int(o, "GPUINSTINDIRECT .* calls=([0-9]+)");
    var ot = Gate.RunSketchOn("webgpu", Sk, Common(Gate.TempFile("gi_indirect_trim.png"), "--stats", "--rules", "--skipgap", "1000000"));
    int callsT = Gate.Int(ot, "GPUINSTINDIRECT .* calls=([0-9]+)"), issuedT = Gate.Int(ot, "GPUINSTINDIRECT issued=([0-9]+)");
    Gate.Check("empty-gap merge: trim-only issues no more calls than the default, and at least the default's draws", callsT > 0 && callsT <= calls && issuedT >= issued, $"calls {callsT} vs {calls}, draws {issuedT} vs {issued}");
}

// ── 3. cost: one draw per material group and pass, no garbage ──
{
    var o = Gate.RunSketchOn("webgpu", Sk, "--bench", "240", "--size", "960x540", "--dpr", "1", "--nostats", "--stats", "--frames", "240");
    float kb = Gate.Float(o, "\"allocKBPerFrame\":([0-9.]+)");
    string? st = Gate.Text(o, "GPUINSTSTATS ([^\\n]*)");
    int draws = Gate.Int(o, "draws=([0-9]+)"), sdraws = Gate.Int(o, "shadowDraws=([0-9]+)"), groups = Gate.Int(o, "groups=([0-9]+)");
    Gate.Info($"bench: {st}");
    Gate.Check("colour pass: one draw per material group", draws == groups, $"{draws} draws, {groups} groups");
    Gate.Check("shadow passes: one draw per casting group per cascade", sdraws > 0 && sdraws <= groups * 3, $"{sdraws} shadow draws");
    Gate.Check("no per-frame garbage (WebGPU)", kb < 2, $"{kb:F2} KB allocated per frame");
}

// ── 4. GL 4.1: the CPU path, the same picture ──
{
    var gl = Shot("main", "gl");
    var diff = GateImage.Compare(gpu, gl, 8, 32);
    int d8 = GateImage.CountDiffering(gpu, gl, 8);
    Gate.Check("GL (CPU culling, no compute) draws the WebGPU picture", d8 < gpu.PixelCount / 500, $"{100.0 * d8 / gpu.PixelCount:F3}% px differ > 8");
    GateImage.WriteComparison(gpu, gl, Gate.TempFile("gi_gl_vs_webgpu_diff.png"), Gate.TempFile("gi_gl_vs_webgpu.png"));
}
return Gate.Report("GPUINST PASS — GPU-driven instance pools: identical visible sets in every pass, GPU == CPU pictures", "GPUINST FAIL");
