#:project GateKit/GateKit.csproj
// [wyrdmark-kernel] Live host gate: a game split into a simulation LIBRARY and its views (WYRDMARK: Wyrdmark → Wyrdmark.Sim,
// MALLEUS: Malleus → Malleus.Sim) compiles in the editor's live host like MSBuild builds it — the library into its OWN
// in-memory assembly (its AssemblyName, usings, InternalsVisibleTo), the game against its image — and a save of a library
// file hot-rebuilds the library and then the game.
//
//   dotnet run tools/check_live_libs.cs                        (from the repo root; WebGPU, offscreen, ~1–2 min)
//   dotnet run tools/check_live_libs.cs -- --port 5340
//
// On a scratch pair GateGame (Exe) → GateSim (library, InternalsVisibleTo GateGame) it checks:
//   * the library is its own assembly (typeof(Gate.SimInfo).Assembly is "GateSim"), the game is "GateGame";
//   * the game reads the library's internals (InternalsVisibleTo) and keeps its OWN internal class of the same name
//     (MALLEUS: Burials.AO3 is declared in both assemblies — one merged assembly failed with CS0101);
//   * saving the library's file rebuilds both and the new run sees the change (twice);
//   * a compile error in the library is reported with its own file path, the last good build keeps running, the fix recovers;
//   * physics (Jolt) runs inside a run, and again in a later run;
//   * a program that crashes is not started again by evals (error "crashed", the run count stays), and a saved fix restarts it;
//   * every finished run's load context unloads.
// Every step is bounded (120 s; HTTP calls ≤ 30 s), the host by GateKit.LiveGuard (footprint ceiling, deadline, dies with the
// gate); its output and every /status poll are logged, timestamped, to host.log / status.log in the gate folder.
// Diagnostics: --raw-evals N (evals straight to /eval, as before 2026-11-26), --evals N (an eval storm), --hold S (idle S s).
using System.Diagnostics;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using GateKit;

Gate.TimeoutSeconds = 600;
var root = Gate.Root;
var argv = Environment.GetCommandLineArgs();
int ArgInt(string name, int dflt) { int i = Array.IndexOf(argv, name); return i >= 0 && i + 1 < argv.Length && int.TryParse(argv[i + 1], out var v) ? v : dflt; }
int port = ArgInt("--port", 0);
string? ArgStr(string name) { int i = Array.IndexOf(argv, name); return i >= 0 && i + 1 < argv.Length ? argv[i + 1] : null; }
var liveArg = ArgStr("--live");          // another Live build to run (e.g. a base copy, for A/B); default: this repo's tools/Live
int hold = ArgInt("--hold", 0);          // after the checks: keep the host idle this many seconds, sampling its footprint
const int StepSeconds = 120;             // [wyrdmark-kernel] hard deadline of every step (calls included)
if (port == 0) { var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0); l.Start(); port = ((System.Net.IPEndPoint)l.LocalEndpoint).Port; l.Stop(); }

string live;
if (liveArg != null) live = Path.GetFullPath(liveArg);
else
{
    Console.WriteLine("live libs gate — building tools/Live (Release)");
    var build = Gate.Exec("dotnet", new[] { "build", Path.Combine(root, "tools", "Live"), "-c", "Release", "-v", "q", "--nologo" }, root);
    if (build.ExitCode != 0) { Console.Error.WriteLine(build.Output); return 1; }
    live = Path.Combine(root, "tools", "Live", "bin", "Release", "net10.0", "Live");
}
var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };   // (every call has its own deadline: Call)

// ── the scratch split project ──
var dir = Path.Combine(Gate.RunDir, "libs");
if (Directory.Exists(dir)) Directory.Delete(dir, true);
var simDir = Path.Combine(dir, "GateSim"); var gameDir = Path.Combine(dir, "GateGame");
Directory.CreateDirectory(simDir); Directory.CreateDirectory(gameDir);
File.WriteAllText(Path.Combine(simDir, "GateSim.csproj"), $"""
    <Project Sdk="Microsoft.NET.Sdk">
      <PropertyGroup><TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable><AllowUnsafeBlocks>true</AllowUnsafeBlocks></PropertyGroup>
      <ItemGroup>
        <ProjectReference Include="{Path.Combine(root, "src", "BdvEngine.Core", "BdvEngine.Core.csproj")}" />
        <InternalsVisibleTo Include="GateGame" />
        <Using Include="System.Numerics" />
      </ItemGroup>
    </Project>
    """);
File.WriteAllText(Path.Combine(gameDir, "GateGame.csproj"), $"""
    <Project Sdk="Microsoft.NET.Sdk">
      <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup>
      <ItemGroup>
        <ProjectReference Include="{Path.Combine(root, "src", "BdvEngine", "BdvEngine.csproj")}" />
        <ProjectReference Include="{Path.Combine(root, "src", "BdvEngine.Editor", "BdvEngine.Editor.csproj")}" />
        <ProjectReference Include="..\GateSim\GateSim.csproj" />
      </ItemGroup>
    </Project>
    """);
var simFile = Path.Combine(simDir, "Sim.cs");
void WriteSim(string version, bool broken = false)
{
    File.WriteAllText(simFile, $$"""
        namespace Gate;
        public static class SimInfo { public static string Text => "SIM {{version}}"; public static Vector3 Up => Vector3.UnitY; }
        internal static class Secret { public static int Value => 7; }
        internal static class Shared { public static string Who => "sim"; }
        {{(broken ? "internal static class Broken { public static int X => undefinedName; }" : "")}}
        """);
    File.SetLastWriteTimeUtc(simFile, DateTime.UtcNow);
}
WriteSim("v1");
File.WriteAllText(Path.Combine(gameDir, "Program.cs"), """
    using BdvEngine;
    using System.Numerics;
    Sketch.Run(w =>
    {
        w.Camera.Perspective(50); w.Camera.Position = new Vector3(0, 0, 4); w.Camera.LookAt(Vector3.Zero);
        w.Add(new DirectionalLight(new Vector3(0, -1, -1)));
        w.Add(Primitives.Cube()).Scale(1.5f).Material(Materials.Unlit(new Color(90, 140, 200)));
        Console.WriteLine("LIBS_GATE " + Gate.SimInfo.Text + " · " + Gate.GameInfo.Probe());
    });
    namespace Gate
    {
        public static class GameInfo { public static string Probe() => Secret.Value + " " + Shared.Who; }
        // the same internal name as the library's (MALLEUS Burials.AO3): the game's own wins, as with MSBuild (CS0436)
        internal static class Shared { public static string Who => "game"; }
    }
    """);

var log = new List<string>();
// [wyrdmark-kernel] the host's output and every /status poll go to files in the gate folder as they happen (timestamped,
// flushed per line): a run that dies or is killed leaves them behind (the gate folder survives a failure)
var hostLog = new StreamWriter(Path.Combine(dir, "host.log")) { AutoFlush = true };
var statusLog = new StreamWriter(Path.Combine(dir, "status.log")) { AutoFlush = true };
void HostLine(string l) { lock (hostLog) hostLog.WriteLine($"{DateTime.Now:HH:mm:ss.fff} {l}"); }
Gate.Info($"host log: {Path.Combine(dir, "host.log")} · status log: {Path.Combine(dir, "status.log")}");
var psi = new ProcessStartInfo(live) { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = gameDir };
foreach (var a in new[] { gameDir, "--offscreen", "--port", port.ToString(), "--", "--nostats" }) psi.ArgumentList.Add(a);
foreach (var (k, v) in Gate.BackendEnvironment("webgpu")) psi.Environment[k] = v;
var host = LiveGuard.Start(psi, "GateGame live host", maxSeconds: 600);   // [wyrdmark-kernel] footprint ceiling, deadline, dies with the gate
host.OutputDataReceived += (_, e) => { if (e.Data != null) { lock (log) log.Add(e.Data); HostLine(e.Data); } };
host.ErrorDataReceived += (_, e) => { if (e.Data != null) { lock (log) log.Add(e.Data); HostLine("! " + e.Data); } };
host.BeginOutputReadLine(); host.BeginErrorReadLine();
Gate.Info($"host :{port} pid {host.Id}");
try
{
    // [wyrdmark-kernel] every HTTP call is bounded (min(30 s, what is left of its step)); a step past its deadline throws
    DateTime stepEnd = DateTime.UtcNow.AddSeconds(StepSeconds);
    void Step(string name) { stepEnd = DateTime.UtcNow.AddSeconds(StepSeconds); Trace(name); }
    void Trace(string what) { var (now, peak, ab) = LiveGuard.Of(host); var line = $"[footprint] {what}: {now} MB (peak {peak} MB){(ab != null ? " — ABORTED " + ab : "")}"; Gate.Info(line); lock (statusLog) statusLog.WriteLine($"{DateTime.Now:HH:mm:ss.fff} {line}"); }
    string Call(Func<CancellationToken, Task<HttpResponseMessage>> send)
    {
        if (LiveGuard.Of(host).Aborted is { } why) throw new Exception("the guard killed the host: " + why);
        double left = (stepEnd - DateTime.UtcNow).TotalSeconds;
        if (left <= 0) throw new TimeoutException($"step deadline ({StepSeconds} s) passed");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Min(30, left)));
        using var r = send(cts.Token).GetAwaiter().GetResult();
        return r.Content.ReadAsStringAsync(cts.Token).GetAwaiter().GetResult();
    }
    JsonObject Eval(string code, double timeout = 20)
        => JsonNode.Parse(Call(ct => http.PostAsync($"http://127.0.0.1:{port}/eval?timeout={timeout}", new StringContent(code, Encoding.UTF8, "text/plain"), ct)))!.AsObject();
    JsonObject Get(string path)
    {
        var j = JsonNode.Parse(Call(ct => http.GetAsync($"http://127.0.0.1:{port}{path}", ct)))!.AsObject();
        if (path == "/status")
        {
            var (now, peak, _) = LiveGuard.Of(host);
            lock (statusLog) statusLog.WriteLine($"{DateTime.Now:HH:mm:ss.fff} state {j["state"]} runs {j["runs"]} goodBuild {j["goodBuild"]} awaitingUnload {j["contextsAwaitingUnload"]} footprint {j["footprintMB"]} MB (guard {now} MB, peak {peak} MB) rss {j["memoryMB"]} MB");
        }
        return j;
    }
    int Run(JsonObject j) => j["run"]?.GetValue<int>() ?? -1;
    // the value of an expression on a run >= minRun (waits for the rebuild + reload) — within the step's deadline
    // (polls the cheap /status until a run >= minRun is running, and only then compiles an eval — an eval storm against a host
    //  whose run is not up compiled hundreds of scripts; at most 40 evals per call, 1 s apart)
    (string Value, int Run, long Ms) On(int minRun, string expr, string? want = null)
    {
        var sw = Stopwatch.StartNew(); JsonObject j = new(); int evals = 0;
        while (true)
        {
            var st = Get("/status");
            bool up = st["state"]?.ToString() == "running" && (st["runs"]?.GetValue<int>() ?? 0) >= minRun;
            if (up)
            {
                j = Eval(expr, 20); evals++;
                if (j["ok"]?.GetValue<bool>() == true && Run(j) >= minRun && (want == null || j["value"]?.ToString() == want)) break;
                // a run that crashed does not come back by itself: fail now, not at the step's deadline
                if (j["ok"]?.GetValue<bool>() != true && ((j["message"]?.ToString() ?? "").Contains("crashed") || j["error"]?.ToString() == "crashed")) break;
            }
            if (DateTime.UtcNow.AddSeconds(1) > stepEnd || evals >= 40) break;
            Thread.Sleep(up ? 1000 : 300);
        }
        return (j["ok"]?.GetValue<bool>() == true ? j["value"]?.ToString() ?? "" : "error: " + (j["error"] ?? "") + " " + Short(j["message"]?.ToString() ?? (j["error"] == null ? "no running run" : "")), Run(j), sw.ElapsedMilliseconds);
    }

    static string Short(string m) => m.Length > 200 ? m[..200] + "…" : m;
    int Runs() => Get("/status")["runs"]?.GetValue<int>() ?? -1;
    // physics in a run: BdvEngine.Core's Jolt binding resolves inside the host's runs (each run binds its own copy)
    const string PhysicsExpr = "((System.Func<float>)(() => { using var w = new BdvEngine.Physics3D.PhysicsWorld3D(); " +
        "var b = w.CreateBody(BdvEngine.Physics3D.RigidBodyDesc.Dynamic(BdvEngine.Physics3D.PhysicsShape.Sphere(0.5f), new System.Numerics.Vector3(0, 10, 0))); " +
        "for (int i = 0; i < 60; i++) w.Step(1 / 60f); return w.GetPosition(b).Y; }))()";
    bool Fell(string v) => float.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var y) && y > 3 && y < 9.5f;

    var up = Stopwatch.StartNew();
    while (true)
    {
        try { Get("/status"); break; } catch { }
        if (host.HasExited || up.Elapsed.TotalSeconds > StepSeconds) throw new Exception($"host on {port} did not come up:\n" + string.Join("\n", log.TakeLast(30)));
        Thread.Sleep(250);
    }
    Step("host up");
    // --raw-evals N (diagnostic): N evals sent the way the gate sent them before 2026-11-26 — straight to /eval, no /status
    // wait — tracing the host's runs and footprint (against a program that crashes on every eval this replays the runaway)
    int raw = ArgInt("--raw-evals", 0);
    for (int k = 1; k <= raw; k++)
    {
        stepEnd = DateTime.UtcNow.AddSeconds(StepSeconds);
        var j = Eval("Gate.SimInfo.Text", 20);
        if (k == 1 || k % 10 == 0) Trace($"raw eval {k}: runs {Runs()}, {(j["ok"]?.GetValue<bool>() == true ? "ok" : "error " + j["error"])}");
    }
    var a0 = On(1, "typeof(Gate.SimInfo).Assembly.GetName().Name + \"|\" + typeof(Gate.GameInfo).Assembly.GetName().Name");
    Gate.Check("the library compiles into its own assembly, the game into its own", a0.Value == "GateSim|GateGame", $"'{a0.Value}' on run {a0.Run} after {a0.Ms} ms");
    var p0 = On(1, "Gate.GameInfo.Probe()");
    Gate.Check("the game reads the library's internals (InternalsVisibleTo) and keeps its own same-named internal class", p0.Value == "7 game", $"'{p0.Value}'");
    var v1 = On(1, "Gate.SimInfo.Text");
    Gate.Check("the first run sees the library", v1.Value == "SIM v1", $"'{v1.Value}' on run {v1.Run}");
    var ph1 = On(1, PhysicsExpr);
    Gate.Check("physics (Jolt) runs inside a live run", Fell(ph1.Value), $"a sphere dropped from y 10 is at y '{ph1.Value}' after 1 s, run {ph1.Run}");
    int last = v1.Run;
    Step("first run checked");
    foreach (var ver in new[] { "v2", "v3" })
    {
        int b0 = Get("/status")["goodBuild"]?.GetValue<int>() ?? 0;
        WriteSim(ver);
        var v = On(last + 1, "Gate.SimInfo.Text", "SIM " + ver);
        int b1 = Get("/status")["goodBuild"]?.GetValue<int>() ?? 0;
        Gate.Check($"saving the library file rebuilds library + game and reloads ({ver})", v.Value == "SIM " + ver && b1 > b0, $"'{v.Value}' on run {v.Run} (was {last}), build {b0} → {b1}, {v.Ms} ms after the save");
        last = v.Run;
        Step($"after the {ver} reload");
    }
    // a broken library: the error names the library's own file; the game keeps running its last good build
    Step("before the broken library");
    WriteSim("v4", broken: true);
    var swe = Stopwatch.StartNew(); string errs = "";
    while (swe.Elapsed.TotalSeconds < 120)
    {
        var e = Get("/errors"); errs = e.ToJsonString();
        if (errs.Contains("undefinedName")) break;
        Thread.Sleep(300);
    }
    var still = On(last, "Gate.SimInfo.Text");
    Gate.Check("a library compile error is reported at the library's file; the last good build keeps running",
        errs.Contains("GateSim/Sim.cs(") && errs.Contains("CS0103") && still.Value == "SIM v3", $"errors {(errs.Length > 220 ? errs[..220] + "…" : errs)} · running '{still.Value}'");
    Step("before the fix");
    WriteSim("v5");
    var v5 = On(last + 1, "Gate.SimInfo.Text", "SIM v5");
    Gate.Check("fixing the library recovers", v5.Value == "SIM v5", $"'{v5.Value}' on run {v5.Run}");
    var ph5 = On(v5.Run, PhysicsExpr);
    Gate.Check("physics still runs after reloads (a later run binds Jolt again)", Fell(ph5.Value), $"y '{ph5.Value}' on run {ph5.Run}");
    last = Math.Max(last, v5.Run);

    // a program that crashes: a headless host's /eval reports the crash and does NOT start it again (2026-11-26 runaway: each
    // eval relaunched a crashing run — hundreds of runs that never unloaded); saving a fix starts it again
    Step("before the crashing program");
    var programFile = Path.Combine(gameDir, "Program.cs");
    var program = File.ReadAllText(programFile);
    File.WriteAllText(programFile, program.Replace("Console.WriteLine(\"LIBS_GATE \"", "throw new InvalidOperationException(\"GATE CRASH\"); Console.WriteLine(\"LIBS_GATE \""));
    var swc = Stopwatch.StartNew(); bool crashed = false;
    while (swc.Elapsed.TotalSeconds < 60) { bool seen; lock (log) seen = log.Any(l => l.Contains("CRASHED") && l.Contains("GATE CRASH")); if (seen) { crashed = true; break; } Thread.Sleep(300); }
    int runsAtCrash = Runs();
    var errors = new List<string>();
    for (int k = 0; k < 8; k++) { var j = Eval("1 + 1", 10); errors.Add(j["ok"]?.GetValue<bool>() == true ? "ok" : j["error"]?.ToString() ?? "?"); Thread.Sleep(250); }
    int runsAfter = Runs();
    Gate.Check("evals against a crashed program do not relaunch it", crashed && runsAfter == runsAtCrash && errors.All(e => e == "crashed"),
        $"crashed {crashed} · runs {runsAtCrash} → {runsAfter} over 8 evals · replies {string.Join(",", errors.Distinct())}");
    File.WriteAllText(programFile, program); File.SetLastWriteTimeUtc(programFile, DateTime.UtcNow);
    var back = On(runsAfter + 1, "Gate.SimInfo.Text", "SIM v5");
    Gate.Check("saving a fix starts the program again", back.Value == "SIM v5", $"'{back.Value}' on run {back.Run}");
    // finished runs unload (2026-11-26: they never did — the engine's GC watchdog thread outlived every run; the host now turns
    // it off for hosted runs, see tools/Live/Program.cs)
    var swu = Stopwatch.StartNew(); int alive = -1;
    while (swu.Elapsed.TotalSeconds < 20) { alive = Get("/status")["contextsAwaitingUnload"]?.GetValue<int>() ?? -1; if (alive == 0) break; Thread.Sleep(500); }
    string[] stuck; lock (log) stuck = log.Where(l => l.Contains("still referenced after GC")).ToArray();
    Gate.Check("every finished run's load context unloads", alive == 0 && stuck.Length == 0, $"awaiting unload {alive} after {swu.ElapsedMilliseconds} ms; 'still referenced' warnings: {stuck.Length}");
    Step("checks done");
    // --evals N: N trivial evals in a row — does each eval leave memory behind? (diagnostic)
    int storm = ArgInt("--evals", 0);
    for (int k = 1; k <= storm; k++) { stepEnd = DateTime.UtcNow.AddSeconds(StepSeconds); Eval("1 + " + k, 20); if (k % 50 == 0) Trace($"after {k} evals"); }
    // --hold S: the host idles S seconds (no saves, no evals) — does its footprint grow by itself?
    for (int t = 0; t < hold; t += 10) { Thread.Sleep(10_000); Trace($"idle +{t + 10} s"); }
}
catch (Exception e) { Gate.Check("the gate ran to the end", false, e.GetType().Name + ": " + e.Message); }
finally
{
    try { using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15)); http.GetAsync($"http://127.0.0.1:{port}/stop", cts.Token).Wait(16_000); } catch { }
    if (!host.WaitForExit(15_000)) { try { host.Kill(entireProcessTree: true); } catch { } host.WaitForExit(5000); }   // our own child only
    lock (log) foreach (var l in log.Where(l => l.Contains("[live] note: ProjectReference") || l.Contains("FAILED") || l.Contains("guard:")
                                            || l.Contains("root") || l.Contains("still referenced") || l.Contains("leak")).Take(40)) Gate.Info(l);
}
return Gate.Report("LIVE LIBS PASS — a referenced library compiles as its own in-memory assembly and hot-rebuilds with the game", "LIVE LIBS FAIL");
