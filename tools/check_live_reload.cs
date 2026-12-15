#:project GateKit/GateKit.csproj
// [malleus-glue] Live host reload gate (REQUESTS #50 / #51): a headless host keeps stepping frames across hot reloads and
// eval timeouts, and every finished run's load context unloads.
//
//   dotnet run tools/check_live_reload.cs                         (from the repo root; both backends, ~2-4 min)
//   dotnet run tools/check_live_reload.cs -- --port 5356 --only webgpu
//
// On a scratch sketch that renders on the GPU (so the pipeline precache records its pipelines) and registers an end-of-run
// hook with LiveHosting.AtExit, it checks, per backend:
//   * frames step for an eval (Frames) on a fresh run;
//   * an eval that times out while it waits (Until(false)) leaves the host stepping frames for the next one;
//   * an eval still waiting when a save reloads the program is answered at once ("run-ended"), not after its timeout;
//   * after each of three reloads, frames step on the new run (the host never stops stepping);
//   * the run's AtExit hooks ran at its own teardown (not at the host's exit);
//   * every finished run's load context unloads (/status contextsAwaitingUnload = 0, no "still referenced" warning) —
//     a process-wide handler (AppDomain.ProcessExit) or a framework cache holding a run type kept them all alive;
//   * the host's memory after the reloads stays within a small margin of the first run's.
using System.Diagnostics;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using GateKit;

Gate.TimeoutSeconds = 900;
var root = Gate.Root;
var argv = Environment.GetCommandLineArgs();
int ArgInt(string name, int dflt) { int i = Array.IndexOf(argv, name); return i >= 0 && i + 1 < argv.Length && int.TryParse(argv[i + 1], out var v) ? v : dflt; }
string? ArgStr(string name) { int i = Array.IndexOf(argv, name); return i >= 0 && i + 1 < argv.Length ? argv[i + 1] : null; }
int port = ArgInt("--port", 0);
var only = ArgStr("--only");
var engineProj = Path.Combine(root, "src", "BdvEngine", "BdvEngine.csproj");
var editorProj = Path.Combine(root, "src", "BdvEngine.Editor", "BdvEngine.Editor.csproj");

// [wyrdmark-kernel] --live <bin>: run another Live build (a base copy, for A/B); the host is bounded by GateKit.LiveGuard
var liveArg = ArgStr("--live");
string live;
if (liveArg != null) live = Path.GetFullPath(liveArg);
else
{
    Console.WriteLine("live reload gate — building tools/Live (Release)");
    var build = Gate.Exec("dotnet", new[] { "build", Path.Combine(root, "tools", "Live"), "-c", "Release", "-v", "q", "--nologo" }, root);
    if (build.ExitCode != 0) { Console.Error.WriteLine(build.Output); return 1; }
    live = Path.Combine(root, "tools", "Live", "bin", "Release", "net10.0", "Live");
}
var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };   // [wyrdmark-kernel] (was 300 s per call)

foreach (var backend in new[] { "webgpu", "gl" })
{
    if (only != null && Gate.NormalizeBackend(only) != backend) continue;
    int p = port > 0 ? port : FreePort();
    var dir = Path.Combine(Gate.RunDir, backend); Directory.CreateDirectory(dir);
    var sketch = Path.Combine(dir, "reload_gate.cs");
    var marker = Path.Combine(dir, "atexit.txt"); File.WriteAllText(marker, "");
    string Source(string tag) => $$"""
        #:project {{engineProj}}
        #:project {{editorProj}}
        using BdvEngine;
        using System.Numerics;

        var tag = "{{tag}}";
        Sketch.Run(w =>
        {
            w.Camera.Perspective(50); w.Camera.Position = new Vector3(0, 0, 4); w.Camera.LookAt(Vector3.Zero);
            w.Add(new DirectionalLight(new Vector3(0, -1, -1)));
            w.Add(Primitives.Cube()).Scale(1.5f).Material(Materials.Unlit(new Color(200, 120, 60)));
            BdvEngine.Dev.LiveHosting.AtExit(() => System.IO.File.AppendAllText(@"{{marker}}", "exit " + tag + "\n"));
            Console.WriteLine("RELOAD_GATE setup " + tag);
        });
        """;
    void Write(string tag) { File.WriteAllText(sketch, Source(tag)); File.SetLastWriteTimeUtc(sketch, DateTime.UtcNow); }
    Write("v0");

    var log = new List<string>();
    var psi = new ProcessStartInfo(live) { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = dir };
    foreach (var a in new[] { sketch, "--offscreen", "--port", p.ToString(), "--", "--nostats" }) psi.ArgumentList.Add(a);
    if (backend == "gl") psi.ArgumentList.Add("--gl");
    foreach (var (k, v) in Gate.BackendEnvironment(backend)) psi.Environment[k] = v;
    var host = LiveGuard.Start(psi, $"[{backend}] live host", maxSeconds: 600);   // [wyrdmark-kernel] bounded: footprint ceiling, deadline, dies with the gate
    host.OutputDataReceived += (_, e) => { if (e.Data != null) lock (log) log.Add(e.Data); };
    host.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (log) log.Add(e.Data); };
    host.BeginOutputReadLine(); host.BeginErrorReadLine();
    Gate.Info($"[{backend}] host :{p} pid {host.Id}");
    try
    {
        JsonObject Eval(string code, double timeout = 30)
        {
            using var content = new StringContent(code, Encoding.UTF8, "text/plain");
            var r = http.PostAsync($"http://127.0.0.1:{p}/eval?timeout={timeout}", content).GetAwaiter().GetResult();
            return JsonNode.Parse(r.Content.ReadAsStringAsync().GetAwaiter().GetResult())!.AsObject();
        }
        JsonObject Status() => JsonNode.Parse(http.GetStringAsync($"http://127.0.0.1:{p}/status").GetAwaiter().GetResult())!.AsObject();
        int Run(JsonObject j) => j["run"]?.GetValue<int>() ?? -1;
        // frames step on run >= minRun: (ok, frames stepped, run, ms)
        (bool Ok, int Frames, int Run, long Ms) StepCheck(int minRun)
        {
            var sw = Stopwatch.StartNew();
            JsonObject j;
            do { j = Eval("var f0 = Engine.FramesRendered; await Frames(10); Engine.FramesRendered - f0", 30); }
            while ((j["ok"]?.GetValue<bool>() != true || Run(j) < minRun) && sw.Elapsed.TotalSeconds < 240);
            return (j["ok"]?.GetValue<bool>() == true && j["value"]?.ToString() == "10" && Run(j) >= minRun, j["frames"]?.GetValue<int>() ?? -1, Run(j), sw.ElapsedMilliseconds);
        }
        long Mem() => Status()["memoryMB"]?.GetValue<long>() ?? 0;

        var up = Stopwatch.StartNew();
        while (true)
        {
            try { Status(); break; } catch { }
            if (host.HasExited || up.Elapsed.TotalSeconds > 300) throw new Exception($"host on {p} did not come up:\n" + string.Join("\n", log.TakeLast(30)));
            Thread.Sleep(250);
        }
        var s0 = StepCheck(1);
        Gate.Info($"[footprint] first run: {LiveGuard.Of(host).NowMb} MB");
        Gate.Check($"[{backend}] frames step for an eval (fresh run)", s0.Ok, $"run {s0.Run}, 10 frames in {s0.Ms} ms");
        long mem0 = Mem();

        var to = Eval("await Until(() => false); 1", 2);
        var s1 = StepCheck(1);
        Gate.Check($"[{backend}] after an eval timed out while waiting, frames still step", to["error"]?.ToString() == "timeout" && s1.Ok,
                   $"timeout reply '{to["error"]}', then 10 frames in {s1.Ms} ms");

        // a save while an eval waits: the eval is answered when its run ends, the next one runs on the new run
        var pending = Task.Run(() => { var sw = Stopwatch.StartNew(); var j = Eval("await Until(() => false, 300); 1", 300); return (j, sw.ElapsedMilliseconds); });
        Thread.Sleep(1500);
        Write("v1");
        var (pj, pms) = pending.GetAwaiter().GetResult();
        Gate.Check($"[{backend}] an eval waiting through a reload is answered at once", pj["error"]?.ToString() is "run-ended" && pms < 120_000,
                   $"'{pj["error"]}' after {pms} ms: {pj["message"]}");
        int last = s1.Run;   // (run 1 may be the host's own first shot: count from what the evals saw)
        var s2 = StepCheck(last + 1);
        Gate.Check($"[{backend}] reload 1: frames step on the new run", s2.Ok, $"run {s2.Run}, 10 frames, {s2.Ms} ms after the reply");
        Gate.Info($"[footprint] after reload 1: {LiveGuard.Of(host).NowMb} MB (peak {LiveGuard.Of(host).PeakMb} MB)");
        last = s2.Run;
        for (int k = 2; k <= 3; k++)
        {
            Write("v" + k);
            var sk = StepCheck(last + 1);
            Gate.Check($"[{backend}] reload {k}: frames step on the new run", sk.Ok, $"run {sk.Run} (was {last}), {sk.Ms} ms");
            Gate.Info($"[footprint] after reload {k}: {LiveGuard.Of(host).NowMb} MB (peak {LiveGuard.Of(host).PeakMb} MB)");
            last = sk.Run;
        }
        // finished runs unload (the host's housekeeping collects ~0.5 s after a run ends)
        var swu = Stopwatch.StartNew(); int alive = -1;
        while (swu.Elapsed.TotalSeconds < 60) { alive = Status()["contextsAwaitingUnload"]?.GetValue<int>() ?? -1; if (alive == 0) break; Thread.Sleep(500); }
        bool warned; lock (log) warned = log.Any(l => l.Contains("still referenced"));
        Gate.Check($"[{backend}] every finished run's load context unloads", alive == 0 && !warned,
                   $"awaiting unload {alive} after {swu.ElapsedMilliseconds} ms; 'still referenced' warnings: {(warned ? "yes" : "none")}");
        var exits = File.ReadAllText(marker).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        // every run that ended ran its hook at its teardown (runs 1 … last − 1), in order, the edits' tags among them
        Gate.Check($"[{backend}] LiveHosting.AtExit ran at each run's own teardown", exits.Length == last - 1 && exits[^1] == "exit v2" && exits.Contains("exit v1"),
                   $"{exits.Length} hooks for {last - 1} finished runs: [{string.Join(", ", exits)}]");
        long mem1 = Mem();
        Gate.Check($"[{backend}] host memory flat over the reloads", mem1 - mem0 < 400, $"{mem0} MB after the first run → {mem1} MB after three reloads");
    }
    catch (Exception e) { Gate.Check($"[{backend}] the gate ran to the end", false, e.GetType().Name + ": " + e.Message); }
    finally
    {
        try { http.GetStringAsync($"http://127.0.0.1:{p}/stop").Wait(20_000); } catch { }
        if (!host.WaitForExit(20_000)) { try { host.Kill(); } catch { } host.WaitForExit(5000); }   // our own child only
        lock (log) if (log.Any(l => l.Contains("panicked") || l.Contains("CRASHED"))) Gate.Check($"[{backend}] the host never crashed", false, string.Join("\n", log.Where(l => l.Contains("panicked") || l.Contains("CRASHED")).Take(5)));
    }
}
return Gate.Report("LIVE RELOAD PASS — frames step across reloads and eval timeouts; finished runs unload", "LIVE RELOAD FAIL");

static int FreePort()
{
    var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
    l.Start();
    int p = ((System.Net.IPEndPoint)l.LocalEndpoint).Port;
    l.Stop();
    return p;
}
