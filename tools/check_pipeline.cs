#:project GateKit/GateKit.csproj
// [pipeline] The native frame pipeline (docs/native/pipeline.md): frame graph, MSAA scene target, camera passes (FX layer,
// view model), scene colour / depth for materials, fused post chain with compute bloom, render-to-volume bakes, planar
// reflections — against three.js r186 rendering the same scenes in Chrome, on WebGPU and on GL, plus a cost breakdown.
//
//   dotnet run tools/check_pipeline.cs                 (~2-3 min)
//   dotnet run tools/check_pipeline.cs -- --diff a.png b.png     (mean |Δ|, >32 share, peak of two images)
//   dotnet run tools/check_pipeline.cs -- --only composer,mirror  --skip-perf
//
// References: tools/baselines/three/ts_pipeline_<mode>.png from tools/baselines/three/pages/pipeline_<mode>.js
// (node tools/baselines/three/ref.mjs pipeline_<mode>), ts_volume.png from pages/volume.js.
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using GateKit;

var argv = Environment.GetCommandLineArgs().Skip(1).ToArray();
int di = Array.IndexOf(argv, "--diff");
if (di >= 0)
{
    var (m, f, p) = Compare(GateImage.Load(argv[di + 1]), GateImage.Load(argv[di + 2]));
    Console.WriteLine($"mean |d| {m:F3}, >32: {f:F3}%, peak {p}");
    if (argv.Length > di + 3) GateImage.WriteComparison(GateImage.Load(argv[di + 1]), GateImage.Load(argv[di + 2]), null, argv[di + 3], "A", "B");
    return 0;
}
string? only = Opt("--only");
bool skipPerf = argv.Contains("--skip-perf");
string tmp = Path.Combine(Path.GetTempPath(), "bdv_pipeline_gate");
Directory.CreateDirectory(tmp);
string shots = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
    + "/Desktop/Work/bdv-architect/malleus/shots/native/pipeline";
Directory.CreateDirectory(shots);

var dll = Build("sketches/pipeline_test.cs");

// ── 1. render parity vs three.js r186, both backends ─────────────────────────────────────────────
Gate.Info("parity vs three.js r186 (800x450, dpr 1; mean |Δ| per channel 0-255, share of pixels off by > 32, peak)");
foreach (var (mode, refName, extra, maxMean, maxFar) in new (string, string, string[], double, double)[]
{
    ("composer", "pipeline_composer", [], 1.0, 0.5),             // bloom + warp + chromatic split + dread + AgX output + FXAA
    ("composer", "pipeline_composer_4", ["--msaa", "4"], 1.0, 0.5), // the same chain on a 4× MSAA scene (no FXAA)
    ("viewmodel", "pipeline_viewmodel", [], 0.5, 0.5),           // view-model camera pass: own FOV / near / far, depth cleared
    ("soft", "pipeline_soft", [], 0.5, 0.5),                     // FX-layer soft particles reading the resolved scene depth
    ("ripple", "pipeline_ripple", [], 0.6, 0.5),                 // refraction: an FX-layer ripple sampling the scene colour
    ("mirror", "pipeline_mirror", ["--fixedres"], 0.6, 0.6),     // planar reflection, three's fixed 384² target
    ("volume", "volume", [], 0.3, 0.3),                          // compute bake of a 16³ volume + Data3DTexture + 2D bake
})
{
    if (only != null && !only.Split(',').Contains(mode)) continue;
    var refPath = Path.Combine(Gate.Root, "tools", "baselines", "three", $"ts_{refName}.png");
    if (!File.Exists(refPath)) { Gate.Check(refName, false, "missing " + refPath); continue; }
    var refImg = GateImage.Load(refPath);
    GateImage? glImg = null, wgImg = null;
    foreach (var gl in new[] { false, true })
    {
        var runArgs = extra.Concat(new[] { "--mode", mode, gl ? "--gl" : "--webgpu" }).ToArray();
        var png = RunOut(dll, refName + (gl ? "_gl" : "_wgpu"), out var output, "800x450", runArgs);
        var img = GateImage.Load(png);
        if (gl) glImg = img; else wgImg = img;
        var (mean, far, peak) = Compare(refImg, img);
        Gate.Check($"{refName,-20} {(gl ? "GL" : "WebGPU"),-6} vs three.js", mean <= maxMean && far <= maxFar, $"mean |d| {mean:F3}, >32: {far:F3}%, peak {peak}");
        File.Copy(png, Path.Combine(shots, $"{refName}_{(gl ? "gl" : "webgpu")}.png"), true);
        if (mode == "mirror")
        {
            var m = Regex.Match(output, @"\[mirror\] (\d+)x(\d+) rendered=(\w+)");
            Gate.Check($"  mirror rendered ({(gl ? "GL" : "WebGPU")})", m.Success && m.Groups[3].Value == "True", m.Success ? m.Value : "no [mirror] line");
        }
    }
    var (gm, gf, gp) = Compare(glImg!, wgImg!);
    Gate.Check($"{refName,-20} GL == WebGPU", gm <= 0.25, $"mean |d| {gm:F3}, peak {gp}");
}
Gate.Blank();

// ── 2. frame graph, render targets, readbacks, MSAA counts ───────────────────────────────────────
if (only == null || only.Split(',').Contains("targets"))
{
    Gate.Info("render-to-texture (2D MSAA + depth, 2D-array layers, 3D slices), compute bake, sync + async readback; fusion; MSAA");
    foreach (var gl in new[] { false, true })
    {
        string be = gl ? "GL" : "WebGPU";
        RunOut(dll, "targets_" + be, out var o, "800x450", "--mode", "targets", gl ? "--gl" : "--webgpu");
        Gate.Check($"2D target, 4x MSAA resolved ({be})", Regex.IsMatch(o, @"\[targets\] 2d msaa=4 .*floor=True"), Line(o, "[targets] 2d"));
        Gate.Check($"2D-array layers ({be})", o.Contains("[targets] array layers=True"), Line(o, "[targets] array"));
        Gate.Check($"3D slices ({be})", o.Contains("[targets] volume slices=True"), Line(o, "[targets] volume"));
        Gate.Check($"volume bake == CPU ({be}, {(gl ? "slice passes" : "one compute dispatch")})", o.Contains($"[targets] bake compute={(!gl ? "True" : "False")} mismatches=0"), Line(o, "[targets] bake"));
        Gate.Check($"async readback == sync ({be})", Regex.IsMatch(o, @"\[targets\] async frames=\d+ equal=True"), Line(o, "[targets] async"));
        RunOut(dll, "fused_" + be, out var f, "800x450", "--mode", "composer", gl ? "--gl" : "--webgpu", "--stats", "--bench", "20", "--frames", "24");
        var st = LastJson(f);
        Gate.Check($"post chain of 6 effects in 3 passes ({be})", st.Contains("\"fused\":3"), Regex.Match(st, "\"fused\":\\d+").Value);
        Gate.Check($"bloom on {(gl ? "fragment" : "compute")} passes ({be})", gl ? st.Contains("bloom.bright") : st.Contains("\"kind\":\"Compute\""), gl ? "bloom.bright + 10 blur passes" : "10 compute dispatches, no bright-pass texture");
        var lit = GateImage.Load(RunOut(dll, "vmlit_" + be, out _, "800x450", "--mode", "vmlit", gl ? "--gl" : "--webgpu"));
        var dark = GateImage.Load(RunOut(dll, "vmdark_" + be, out _, "800x450", "--mode", "vmlit", "--nolight", gl ? "--gl" : "--webgpu"));
        double bl = lit.Crop(0.55f, 0.62f, 0.75f, 0.85f).MeanBrightness(), bd = dark.Crop(0.55f, 0.62f, 0.75f, 0.85f).MeanBrightness();
        Gate.Check($"view-model pass lit by the world pass's lamp ({be})", bl > bd + 20, $"held box mean brightness {bl:F1} lit vs {bd:F1} without the lamp");
        // [malleus-glue2] the world pass's last draw a colour-masked skinned body (a shadow proxy): the view-model pass must still
        // write colour — no raw per-material state may leak from one renderer into the next (MALLEUS REQUESTS #40/#70)
        var leak = GateImage.Load(RunOut(dll, "vmleak_" + be, out _, "800x450", "--mode", "vmlit", "--maskleak", gl ? "--gl" : "--webgpu"));
        double bk = leak.Crop(0.55f, 0.62f, 0.75f, 0.85f).MeanBrightness();
        Gate.Check($"view-model pass after a colour-masked world draw ({be})", bk > bd + 20 && Math.Abs(bk - bl) < 25, $"held box mean brightness {bk:F1} (lit {bl:F1}, no lamp {bd:F1})");
        foreach (var light in new[] { "sun", "point" })   // [merge] view passes share the world pass's cascades and point cubes
        {
            var open = GateImage.Load(RunOut(dll, $"vms_{light}_open_" + be, out _, "800x450", "--mode", "vmshadow", "--light", light, "--nooccluder", gl ? "--gl" : "--webgpu"));
            var shut = GateImage.Load(RunOut(dll, $"vms_{light}_shut_" + be, out _, "800x450", "--mode", "vmshadow", "--light", light, gl ? "--gl" : "--webgpu"));
            double bo = open.Crop(0.55f, 0.62f, 0.75f, 0.85f).MeanBrightness(), bs = shut.Crop(0.55f, 0.62f, 0.75f, 0.85f).MeanBrightness();
            Gate.Check($"view-model pass shadowed by the world pass's {(light == "sun" ? "sun cascades" : "point-light cube")} ({be})", bo > 20 && bs < bo * 0.5,
                $"held box mean brightness {bs:F1} shadowed vs {bo:F1} without the caster");
        }
        RunOut(dll, "dread_" + be, out var dr, "1600x900", "--mode", "dread", gl ? "--gl" : "--webgpu", "--stats", "--bench", "20", "--frames", "24");
        var dst = LastJson(dr);
        Gate.Check($"MALLEUS-shaped stack, 12 effects (warp, split+blur+sharpen, bloom, 5 dread layers, grade, AgX, melt, FXAA) in 2 passes ({be})", dst.Contains("\"fused\":2"), Regex.Match(dst, "\"fused\":\\d+").Value + ", " + Regex.Match(dst, "\"executed\":\\d+").Value + " graph passes");
        File.Copy(Path.Combine(tmp, "dread_" + be + ".png"), Path.Combine(shots, "dread_stack_" + be.ToLowerInvariant() + ".png"), true);
        RunOut(dll, "msaa8_" + be, out var m8, "800x450", "--mode", "composer", gl ? "--gl" : "--webgpu", "--msaa", "8", "--stats", "--bench", "20", "--frames", "24");
        Gate.Info($"  Msaa = 8 renders {Regex.Match(LastJson(m8), "\"msaa\":(\\d+)").Groups[1].Value}x on {be} (the device's maximum)");
    }
    Gate.Blank();
}

// ── 3. cost vs three.js r186 in Chrome, 1600x900 ─────────────────────────────────────────────────
if (!skipPerf)
{
    Gate.Info("cost vs three.js in Chrome (1600x900, dpr 1, medians of 150 frames; min of 2 interleaved rounds; machine shared with other agents)");
    Gate.Info("  GPU ms = the frame's rendering (Chrome: EXT_disjoint_timer_query around composer.render; native: one timer around the pipeline)");
    Gate.Info("  CPU ms = every thread of every process per frame (Chrome: browser + GPU + renderer processes; native: the process)");
    Gate.Info("  MB = render targets (Chrome: every target the frame bound, as WebGL allocates them; native: graph pool + grab + reflections)");
    Gate.Info($"  {"scene",-10} {"",-7} {"GPU ms",8} {"CPU ms",8} {"MB",8}");
    foreach (var mode in new[] { "composer", "viewmodel", "soft", "ripple", "mirror" })
    {
        if (only != null && !only.Split(',').Contains(mode)) continue;
        double[] cg = { 1e9, 1e9, 1e9 }, cc = { 1e9, 1e9, 1e9 }, mb = new double[3];
        for (int round = 0; round < 2; round++)
        {
            var c = Chrome(mode);
            cg[0] = Math.Min(cg[0], c.gpu); cc[0] = Math.Min(cc[0], c.cpu); mb[0] = c.mb;
            for (int k = 1; k <= 2; k++)
            {
                var n = Native(mode, k == 2);
                cg[k] = Math.Min(cg[k], n.gpu); cc[k] = Math.Min(cc[k], n.cpu); mb[k] = n.mb;
            }
        }
        string[] who = { "Chrome", "WebGPU", "GL" };
        for (int k = 0; k < 3; k++) Gate.Info($"  {(k == 0 ? mode : ""),-10} {who[k],-7} {cg[k],8:F2} {cc[k],8:F2} {mb[k],8:F1}");
        Gate.Check($"{mode}: WebGPU GPU ms <= Chrome", cg[1] <= cg[0], $"{cg[1]:F2} vs {cg[0]:F2}");
        Gate.Check($"{mode}: target memory <= Chrome", mb[1] <= mb[0] + 0.01, $"{mb[1]:F1} MB vs {mb[0]:F1} MB");
    }
    Gate.Blank();
}

// ── 4. per-frame cost breakdown (per pass, 1600x900) ────────────────────────────────────────────
if (!skipPerf)
{
    Gate.Info("per-frame breakdown, 1600x900 (median per pass over 150 frames; GPU per pass = GL timer queries / WebGPU pass timestamps —");
    Gate.Info("  on Apple GPUs WebGPU's per-pass timestamps overlap and include clock ramps: read them as shares; the frame totals above are exact)");
    foreach (var mode in new[] { "composer", "soft", "mirror" })
    {
        if (only != null && !only.Split(',').Contains(mode)) continue;
        foreach (var gl in new[] { false, true })
        {
            RunOut(dll, "breakdown_" + mode + (gl ? "_gl" : "_wgpu"), out var o, "1600x900", "--mode", mode, gl ? "--gl" : "--webgpu", "--stats", "--bench", "60", "--frames", "212");
            var per = new Dictionary<string, (string kind, List<double> cpu, List<double> gpu)>();
            var order = new List<string>();
            foreach (Match m in Regex.Matches(o, @"\{""name"":""([^""]+)"",""kind"":""(\w+)"",""cpu"":([\d.]+),""gpu"":([\d.]+)\}"))
            {
                string n = m.Groups[1].Value;
                if (!per.TryGetValue(n, out var e)) { per[n] = e = (m.Groups[2].Value, new(), new()); order.Add(n); }
                e.cpu.Add(D(m.Groups[3].Value)); e.gpu.Add(D(m.Groups[4].Value));
            }
            static double Med(List<double> v) { var s = v.OrderBy(x => x).ToList(); return s.Count == 0 ? 0 : s[s.Count / 2]; }
            var last = LastJson(o);
            Gate.Info($"  {mode} on {(gl ? "GL" : "WebGPU")}: {Regex.Match(last, @"""totalMB"":[\d.]+").Value}, {Regex.Match(last, @"""executed"":\d+").Value}, {Regex.Match(last, @"""msaa"":\d+").Value}");
            foreach (var n in order) Gate.Info($"    {n,-34} {per[n].kind,-8} cpu {Med(per[n].cpu),6:F3} ms   gpu {Med(per[n].gpu),6:F3} ms");
            var over = Regex.Matches(o, @"""frameCpuMs"":([\d.]+),""frameGpuMs"":[\d.]+,""cpuMs"":([\d.]+)").Select(m => D(m.Groups[1].Value) - D(m.Groups[2].Value)).ToList();
            Gate.Info($"    {"(graph: declare, cull, allocate, stats)",-34} {"",-8} cpu {Med(over),6:F3} ms");
            var alloc = Regex.Match(o, @"allocBytesPerFrame=([\d.]+)");
        }
    }
    // allocations in steady state: the main thread's bytes per frame with the pipeline, against the classic path's frame of
    // the same scene (what the rest of the engine allocates: window events, timers …)
    foreach (var mode in new[] { "composer", "soft", "mirror" })
        foreach (var gl in new[] { false, true })
        {
            RunOut(dll, "alloc_" + mode + (gl ? "_gl" : "_wgpu"), out var o, "800x450", "--mode", mode, gl ? "--gl" : "--webgpu", "--frametimer", "--quiet", "--bench", "60", "--frames", "212");
            RunOut(dll, "alloc0_" + mode + (gl ? "_gl" : "_wgpu"), out var o0, "800x450", "--mode", mode, "--legacy", gl ? "--gl" : "--webgpu", "--frametimer", "--quiet", "--bench", "60", "--frames", "212");
            double a = D(Regex.Match(o, @"allocBytesPerFrame=([\d.]+)").Groups[1].Value), a0 = D(Regex.Match(o0, @"allocBytesPerFrame=([\d.]+)").Groups[1].Value);
            Gate.Check($"{mode}: pipeline adds no per-frame allocations ({(gl ? "GL" : "WebGPU")})", a - a0 <= 160, $"{a:F0} B/frame vs {a0:F0} B/frame on the classic path ({a - a0:+0;-0} B)");
        }
    Gate.Blank();
}

// ── [wyrdmark-gpuprof] resolve in the pass (RhiGl.SetAutoResolve): TransparentAfterResolve's world pass resolves as it stores ──
if (only == null || only.Split(',').Contains("autoresolve"))
{
    Gate.Info("resolve in the pass (TransparentAfterResolve world pass, WebGPU): the same picture as the separate resolve pass");
    var odll = Build("sketches/ocean_test.cs");
    Environment.SetEnvironmentVariable("BDV_AUTO_RESOLVE", "0");
    var sep = GateImage.Load(RunOut(odll, "ar_separate", out _, "800x450", "--webgpu", "--frames", "40"));
    Environment.SetEnvironmentVariable("BDV_AUTO_RESOLVE", null);
    var inPass = GateImage.Load(RunOut(odll, "ar_inpass", out var ao, "800x450", "--webgpu", "--frames", "40"));
    var (am, af, ap) = Compare(sep, inPass);
    Gate.Check("in-pass resolve == separate resolve pass (WebGPU)", am <= 0.02 && ap <= 2, $"mean |d| {am:F4}, >32: {af:F3}%, peak {ap}");
    Gate.Check("the resolve blit was skipped (WebGPU)", ao.Contains("[webgpu] resolve in the pass:"), Line(ao, "[webgpu] resolve in the pass"));
    Gate.Blank();
}

return Gate.Report("pipeline: all checks passed", "pipeline: FAILURES above");

(double gpu, double cpu, double mb) Chrome(string mode)
{
    var r = Gate.Exec("node", new[] { "tools/baselines/three/perf.mjs", "pipeline_" + mode, "--size", "1600x900", "--frames", "150" }, Gate.Root);
    var j = Regex.Match(r.Output, @"\{""page"".*\}");
    if (!j.Success) { Gate.Info("  chrome perf failed: " + r.Output); return (double.NaN, double.NaN, double.NaN); }
    double gpu = D(Regex.Match(j.Value, @"""gpu"":\{""median"":([\d.]+)").Groups[1].Value);
    double cpu = D(Regex.Match(j.Value, @"""procCpuMsPerFrame"":([\d.]+)").Groups[1].Value);
    double mb = D(Regex.Match(j.Value, @"""targetBytes"":(\d+)").Groups[1].Value) / 1048576.0;
    return (gpu, cpu, mb);
}

(double gpu, double cpu, double mb) Native(string mode, bool gl)
{
    RunOut(dll, "perf_" + mode + (gl ? "_gl" : "_wgpu"), out var o, "1600x900", "--mode", mode, gl ? "--gl" : "--webgpu", "--frametimer", "--bench", "60", "--frames", "212");
    var gpus = Regex.Matches(o, @"""frameGpuMs"":([\d.]+)").Select(m => D(m.Groups[1].Value)).Where(v => v > 0).OrderBy(v => v).ToList();
    double gpu = gpus.Count > 0 ? gpus[gpus.Count / 2] : double.NaN;
    double cpu = D(Regex.Match(o, @"\[cpu\] procMsPerFrame=([\d.]+)").Groups[1].Value);
    double mb = D(Regex.Matches(o, @"""totalMB"":([\d.]+)").LastOrDefault()?.Groups[1].Value ?? "NaN");
    return (gpu, cpu, mb);
}

static double D(string s) => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : double.NaN;
static string Line(string o, string prefix) { foreach (var l in o.Split('\n')) if (l.StartsWith(prefix)) return l.Trim(); return "(missing)"; }
static string LastJson(string o) { string r = ""; foreach (var l in o.Split('\n')) if (l.StartsWith("[pipe] ")) r = l; return r; }

// ── helpers ───────────────────────────────────────────────────────────────────────────────────────

string? Opt(string name) { int i = Array.IndexOf(argv, name); return i >= 0 && i + 1 < argv.Length ? argv[i + 1] : null; }

static string Build(string sketch)
{
    var psi = new ProcessStartInfo("dotnet") { WorkingDirectory = Gate.Root, RedirectStandardOutput = true, RedirectStandardError = true };
    psi.ArgumentList.Add("build"); psi.ArgumentList.Add(sketch); psi.ArgumentList.Add("-c"); psi.ArgumentList.Add("Release");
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
    psi.Environment["BDV_HIDDEN"] = "1";
    psi.Environment.Remove("BDV_BACKEND");
    psi.ArgumentList.Add(dll);
    foreach (var a in args) psi.ArgumentList.Add(a);
    if (!args.Contains("--frames")) { psi.ArgumentList.Add("--frames"); psi.ArgumentList.Add("30"); }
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
