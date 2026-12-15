#:project GateKit/GateKit.csproj
// Automatic batching gate (WebGLRenderer.autoBatch / WorldEnvironment.AutoBatch; AGENTS.md "three.js API → How it maps").
//
//   dotnet run tools/check_autobatch.cs              (~2-4 min; the Netherreign part needs ~/Desktop/Work/bdv-architect/netherreign)
//   dotnet run tools/check_autobatch.cs -- --quick   (sketch scenes only)
//
// 1. sketches/three_autobatch.cs, a static scene built to stress batching (shared materials over many geometries, shared
//    geometries, indexed / non-indexed / draw ranges, vertex colours, non-uniform and mirrored scales, coplanar same-material
//    planes, textured / flat-shaded / physical materials (screen-space derivatives), an onBeforeCompile material with its own
//    vertex attribute, InstancedMeshes, a BatchedMesh, cast / receive shadow mixes, an alphaTest cutout caster, transparent
//    objects, renderOrder ±1, onBeforeRender hooks, a render-target pass): autoBatch on must draw EXACTLY the pixels of
//    the one-by-one path (BDV_THREE_INSTANCING=0: every object with three's own per-object matrices) — 0 differing pixels
//    — in a fraction of the draw calls. The legacy path (autoBatch off with the engine's (geometry, material) instancing)
//    is reported for reference.
// 2. The same scene changing every frame (`--dynamic 1`: objects added / removed / hidden, InstancedMesh counts and
//    matrices, a geometry attribute updated with update ranges, moving objects, BatchedMesh instances hidden): identical
//    pixels at frames 12, 37 and 60, batches rebuilt along the way.
// 3. Netherreign compiled from its TypeScript (tools/tsnet), ?quick=1&seed=7 under the deterministic protocol of
//    check_tsnet_web: autoBatch on == BDV_AUTOBATCH=0, pixel for pixel, and the window frame's draw calls fall below 600.
using System.Diagnostics;
using System.Text.RegularExpressions;
using GateKit;

bool quick = args.Contains("--quick");
string tmp = Gate.RunDir;   // per-run scratch (concurrent runs never share pictures)
Directory.CreateDirectory(tmp);
string dll = Build("sketches/three_autobatch.cs");

(string png, string output) Run(string name, int frames, Dictionary<string, string>? env, params string[] args)
{
    string png = Path.Combine(tmp, name + ".png");
    if (File.Exists(png)) File.Delete(png);
    var psi = new ProcessStartInfo("dotnet") { WorkingDirectory = Gate.Root, RedirectStandardOutput = true, RedirectStandardError = true };
    psi.Environment["BDV_FIXED_DT"] = "0.016667";
    if (env != null) foreach (var (k, v) in env) psi.Environment[k] = v;
    psi.ArgumentList.Add(dll);
    foreach (var a in args) psi.ArgumentList.Add(a);
    foreach (var a in new[] { "--frames", frames.ToString(), "--shot", png, "--size", "960x540", "--nostats", "--offscreen", "--dpr", "1" }) psi.ArgumentList.Add(a);
    using var p = Process.Start(psi)!;
    var o = p.StandardOutput.ReadToEndAsync(); var e = p.StandardError.ReadToEndAsync();
    if (!p.WaitForExit(Gate.TimeoutSeconds * 1000)) { try { p.Kill(true); } catch { } Console.Error.WriteLine($"  gate: {name} timed out"); Environment.Exit(1); }
    string output = o.Result + e.Result;
    if (!File.Exists(png) || p.ExitCode != 0) { Console.Error.WriteLine($"  gate: {name} produced no frame:\n{output}"); Environment.Exit(1); }
    return (png, output);
}
static (long draws, long sub, long builds, long hooks) Stats(string output, int frame)
{
    var m = Regex.Match(output, $@"AUTOBATCH frame={frame} draws=(\d+) sub=(\d+) builds=(\d+) hooks=(\d+)");
    return m.Success ? (long.Parse(m.Groups[1].Value), long.Parse(m.Groups[2].Value), long.Parse(m.Groups[3].Value), long.Parse(m.Groups[4].Value)) : (-1, -1, -1, -1);
}
var exact = new Dictionary<string, string> { ["BDV_THREE_INSTANCING"] = "0" };

// ── 1. static scene ──────────────────────────────────────────────────────────────────────────────────────────────────
Gate.Info("static scene (960x540, frame 30): autoBatch on vs the one-by-one path");
{
    var (pOn, oOn) = Run("static_on", 30, null, "--autobatch", "1");
    var (pExact, oExact) = Run("static_exact", 30, exact, "--autobatch", "0");
    var (pLegacy, oLegacy) = Run("static_legacy", 30, null, "--autobatch", "0");
    var on = Stats(oOn, 30); var ex = Stats(oExact, 30); var lg = Stats(oLegacy, 30);
    var d = Diff(pOn, pExact); var dl = Diff(pOn, pLegacy);
    Gate.Info($"draws: one-by-one {ex.draws}, legacy instancing {lg.draws}, autoBatch {on.draws} ({on.sub} sub-draws in multi-draws), {on.builds} batch builds; vs legacy: {dl.differing} px differ (peak {dl.peak})");
    Gate.Check("static: identical to one-by-one", Same(d), Show(d));
    Gate.Check("static: draw calls fall", on.draws > 0 && ex.draws > 0 && on.draws * 3 <= ex.draws && on.builds > 0, $"{ex.draws} → {on.draws}");
    Gate.Check("static: hooks run alike", on.hooks == ex.hooks && on.hooks > 0, $"onBeforeRender calls {on.hooks} vs {ex.hooks}");
}

// ── 2. dynamic scene ─────────────────────────────────────────────────────────────────────────────────────────────────
Gate.Info("dynamic scene (objects added / removed / hidden, instance counts, attribute update ranges, motion)");
foreach (int f in new[] { 12, 37, 60 })
{
    var (pOn, oOn) = Run($"dyn{f}_on", f, null, "--autobatch", "1", "--dynamic", "1");
    var (pEx, oEx) = Run($"dyn{f}_exact", f, exact, "--autobatch", "0", "--dynamic", "1");
    var on = Stats(oOn, f); var ex = Stats(oEx, f);
    var d = Diff(pOn, pEx);
    Gate.Check($"dynamic frame {f}: identical", Same(d), $"{Show(d)}; draws {ex.draws} → {on.draws}, builds {on.builds}");
    if (f == 60) Gate.Check("dynamic: batches rebuilt, fewer draws", on.builds > 0 && on.draws < ex.draws, $"builds {on.builds}, draws {ex.draws} → {on.draws}");
}

// ── 3. Netherreign compiled ──────────────────────────────────────────────────────────────────────────────────────────
string nr = Environment.GetEnvironmentVariable("NETHERREIGN_DIR") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Desktop/Work/bdv-architect/netherreign");
if (quick) Gate.Info("Netherreign: skipped (--quick)");
else if (!File.Exists(Path.Combine(nr, "index.html")) || !Directory.Exists(Path.Combine(nr, "node_modules/three"))) Gate.Info($"Netherreign: skipped (no game at {nr})");
else
{
    Gate.Info("Netherreign ?quick=1&seed=7 (tsnet, deterministic protocol, 1600x900): autoBatch on vs off");
    (int code, string output, string png) Nr(string name, string? autobatch)
    {
        string png = Path.Combine(tmp, name + ".png");
        if (File.Exists(png)) File.Delete(png);
        var psi = new ProcessStartInfo(Path.Combine(Gate.Root, "tools/tsnet/tsnet")) { WorkingDirectory = Gate.Root, RedirectStandardOutput = true, RedirectStandardError = true };
        if (autobatch != null) psi.Environment["BDV_AUTOBATCH"] = autobatch;
        psi.Environment["BDV_DRAWSTATS"] = "1";
        foreach (var a in new[] { "run", nr, "--shot", png, "--frames", "4000", "--size", "1600x900", "--offscreen", "--nostats", "--fixed-dt", "0.016667",
                                  "--vt", "seed=1;uuidSeed=0x5eed;frames=60;hold=420;maxFrames=1500", "--", "--quick", "1", "--seed", "7" }) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var o = p.StandardOutput.ReadToEndAsync(); var e = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(1200 * 1000)) { try { p.Kill(true); } catch { } return (-1, "timeout", png); }
        return (p.ExitCode, o.Result + e.Result, png);
    }
    var (c1, o1, png1) = Nr("nr_on", null);
    var (c0, o0, png0) = Nr("nr_off", "0");
    if (c1 != 0 || c0 != 0 || !File.Exists(png1) || !File.Exists(png0)) Gate.Check("netherreign: captures", false, $"exit {c1} / {c0}");
    else
    {
        var d = Diff(png1, png0);
        Gate.Check("netherreign: identical on / off", Same(d), Show(d));
    }
    Gate.Check("netherreign: reaches gameplay", Regex.IsMatch(o1, "\"mark\":\"settled60\"") && Regex.IsMatch(o0, "\"mark\":\"settled60\""), "settled60 marks");
    // draw calls per frame in steady state (--bench: page JS + window frame, every pass)
    long BenchDraws(string? autobatch)
    {
        var psi = new ProcessStartInfo(Path.Combine(Gate.Root, "tools/tsnet/tsnet")) { WorkingDirectory = Gate.Root, RedirectStandardOutput = true, RedirectStandardError = true };
        if (autobatch != null) psi.Environment["BDV_AUTOBATCH"] = autobatch;
        foreach (var a in new[] { "run", nr, "--bench", "60", "--bench-warm", "3000", "--size", "1600x900", "--", "--quick", "1", "--seed", "7" }) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var o = p.StandardOutput.ReadToEndAsync(); var e = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(600 * 1000)) { try { p.Kill(true); } catch { } return -1; }
        var m = Regex.Match(o.Result, @"\[bench\].*?""drawCalls"":\{""median"":([\d.]+)");
        return m.Success ? (long)double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) : -1;
    }
    long dOn = BenchDraws(null), dOff = BenchDraws("0");
    Gate.Check("netherreign: draw calls ≤ 600", dOn > 0 && dOn <= 600 && dOff > dOn, $"{dOff} → {dOn} per frame");
}

return Gate.Report("AUTOBATCH PASS — batches draw the one-by-one pixels in far fewer draw calls", "AUTOBATCH FAIL");

// ── helpers ──────────────────────────────────────────────────────────────────────────────────────────────────────────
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

static (long differing, int peak, long over8, long pixels) Diff(string a, string b)
{
    var A = GateImage.Load(a); var B = GateImage.Load(b);
    if (A.Width != B.Width || A.Height != B.Height) return (long.MaxValue, 255, long.MaxValue, 1);
    long n = 0, n8 = 0; int peak = 0;
    for (int y = 0; y < A.Height; y++)
        for (int x = 0; x < A.Width; x++)
        {
            var (r0, g0, b0) = A[x, y]; var (r1, g1, b1) = B[x, y];
            int m = Math.Max(Math.Abs(r0 - r1), Math.Max(Math.Abs(g0 - g1), Math.Abs(b0 - b1)));
            if (m > 0) n++;
            if (m > 8) n8++;
            if (m > peak) peak = m;
        }
    return (n, peak, n8, (long)A.Width * A.Height);
}

// "The same pixels". GL: exactly (0 px differ). [webgpu wave 2] WebGPU: Metal compiles the batched programs (matrices read
// from a storage buffer) and the one-by-one programs (uniform matrices) with fast math, and the two land a few triangle-edge
// pixels differently (271–331 of 518 400 px, peak 56, at 960x540; `invariant gl_Position` does not change it, and wgpu-native
// v29 has no switch for Metal's fast math): there, at most 0.05 % of the pixels may differ by > 8 and none by > 64.
static bool Same((long differing, int peak, long over8, long pixels) d)
    => Gate.IsWebGpu ? d.over8 * 2000 <= d.pixels && d.peak <= 64 : d.differing == 0;
static string Show((long differing, int peak, long over8, long pixels) d)
    => $"{d.differing} px differ (peak {d.peak}{(Gate.IsWebGpu ? $", {d.over8} by > 8: WebGPU tolerates ≤ {d.pixels / 2000} and peak ≤ 64" : "")})";
