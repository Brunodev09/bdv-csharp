#:project GateKit/GateKit.csproj
// [malleus-perf] GC stress: a blocking, compacting collection with the large-object heap compacted (BDV_GC_STRESS=N: every N
// frames, between frames — what MALLEUS's terrain, villages and flora do once after loading) while varied scenes render.
// Compaction moves every managed array: a renderer that kept a raw pointer into managed memory across frames, or a pass
// wrapper used after something ended it, fails here (the church route's "invalid render pass" abort in
// wgpuRenderPassEncoderSetBindGroup). Scenes: the frame pipeline (composer: passes, compute bloom, MSAA resolve when
// --msaa), mirror (a planar reflection), the mesh-memory scene (released CPU copies read back from the GPU, compact
// formats, a mesh updated after the upload), and the rendering-features scene.
//
//   dotnet run tools/check_gcstress.cs            (GL; BDV_GATE_BACKEND=webgpu or -- --webgpu for WebGPU)
//
// Each scene runs 90 frames with a compacting collection every 2nd frame and once without: both must finish (the shot is
// written), print no wgpu error and no "[webgpu] … ended … pass" / "encoder is finished" / "submit requested" report, and
// render the same picture.
using GateKit;

string be = Gate.Backend;
Gate.TimeoutSeconds = 900;
var scenes = new (string name, string sketch, string[] args)[]
{
    ("composer", "sketches/pipeline_test.cs", new[] { "--mode", "composer" }),
    ("mirror", "sketches/pipeline_test.cs", new[] { "--mode", "mirror" }),
    ("meshmemory", "sketches/meshmemory_gate.cs", new[] { "--format", "compact", "--cpu", "release" }),
    ("render", "sketches/render_test.cs", Array.Empty<string>()),
};
string[] bad = { "[wgpu]", "ended render pass", "ended compute pass", "an encoder is finished", "submit requested", "panicked", "fatal runtime" };
foreach (var (name, sketch, extra) in scenes)
{
    (GateImage? im, string log, int code) Run(bool stress)
    {
        string png = Gate.TempFile($"gcstress_{name}_{(stress ? "on" : "off")}.png");
        var a = new List<string> { "--shot", png, "--size", "640x360", "--dpr", "1", "--frames", "90", "--nostats", "--fixed-dt", "0.016" };
        a.AddRange(extra);
        var env = new Dictionary<string, string?> { ["BDV_GC_STRESS"] = stress ? "2" : null };
        foreach (var kv in Gate.BackendEnvironment(be)) env[kv.Key] = kv.Value;
        var r = Gate.Exec("dotnet", new[] { "run", sketch, "--" }.Concat(a), Gate.Root, env, Gate.TimeoutSeconds);
        return (File.Exists(png) ? GateImage.Load(png) : null, r.Output, r.ExitCode);
    }
    var (on, logOn, codeOn) = Run(true);
    var (off, _, _) = Run(false);
    var hits = bad.Where(b => logOn.Contains(b, StringComparison.Ordinal)).ToArray();
    int diff = on != null && off != null && on.Width == off.Width ? GateImage.CountDiffering(on, off, 3) : -1;
    Gate.Check($"{name}: survives a compacting GC every 2nd frame ({be})", on != null && codeOn == 0 && hits.Length == 0,
        on == null ? $"no picture (exit {codeOn}): {string.Join(" | ", logOn.Split('\n').Where(l => bad.Any(b => l.Contains(b))).Take(4))}" : hits.Length > 0 ? "reported: " + string.Join(", ", hits) : "clean");
    Gate.Check($"{name}: the same picture with and without the collections", diff >= 0 && diff <= (on?.Width ?? 0) * (on?.Height ?? 0) / 200, $"{diff} px differ by > 3 levels");
}
// [malleus-glue2] GPU resources released from worker threads while frames render (sketches/workerdispose_gate.cs): a streamed
// cache that rebuilds an entry in its Prepare on the thread pool disposes the old meshes there. On GL a glDelete* off the
// context's thread segfaulted the process (MALLEUS REQUESTS #84, the `--gl` dbtest / demons-a-play exit 139), and on WebGPU it
// corrupted the RHI's name tables while the main thread drew (abort, 2 runs in 3); the deletes now wait for the context's
// thread on both backends (GfxContext.DrainDeferredDeletes).
{
    string png = Gate.TempFile("workerdispose.png");
    var env = new Dictionary<string, string?>(); foreach (var kv in Gate.BackendEnvironment(be)) env[kv.Key] = kv.Value;
    var r = Gate.Exec("dotnet", new[] { "run", "sketches/workerdispose_gate.cs", "--", "--shot", png, "--size", "640x360", "--frames", "120", "--nostats" }, Gate.Root, env, Gate.TimeoutSeconds);
    var m = System.Text.RegularExpressions.Regex.Match(r.Output, @"\[workerdispose\] made=(\d+) disposed=(\d+) pending=(\d+)");
    Gate.Check($"meshes disposed from worker threads while frames render ({be})", r.ExitCode == 0 && m.Success && int.Parse(m.Groups[2].Value) > 100 && m.Groups[3].Value == "0",
        m.Success ? m.Value + $" (exit {r.ExitCode})" : $"no [workerdispose] line (exit {r.ExitCode})");
}
return Gate.Report("GCSTRESS PASS — rendering survives compacting collections between frames", "GCSTRESS FAIL");
