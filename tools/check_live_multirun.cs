#:project GateKit/GateKit.csproj
// [malleus-sweep] Live host multi-run gate (MALLEUS REQUESTS #101): THREE full MALLEUS games, one after the other, in ONE
// headless live host — the case that corrupted memory on the 3rd run (a Bus error, an AccessViolation in a managed HashSet
// lookup, NullReferenceExceptions in static lookups just before).
//
//   dotnet run tools/check_live_multirun.cs                          (WebGPU; ~4-6 min, ~5-6 GB while a game runs)
//   dotnet run tools/check_live_multirun.cs -- --port 5348 --runs 3 [--gl] [--heapverify]
//
// Per run: /run starts the game (--quick village), an eval begins the vigil as a player (TestKit) and walks and turns for a
// few seconds (villagers spawn, the mill folk and the herds animate), and checks
//   * the run played: the eval returned, no "[error]" / exception / fatal line in the host's log for that run;
//   * the run before it UNLOADED before this one got going (/status contextsAwaitingUnload = 0): a finished run's collectible
//     load context left loaded stays 1.5–2 GB on the heap and is let go at an arbitrary moment of a later run — what #101 was;
//   * the host's footprint after the run stays within a margin of the first run's (no run piles onto the next);
// and at the end that the host never crashed. --heapverify runs the host with DOTNET_HeapVerify=1 and a 64 MB gen0 budget
// (the GC verifies the whole heap at every collection: a corrupting write stops it at the next GC).
using System.Diagnostics;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using GateKit;

Gate.TimeoutSeconds = 2400;
var root = Gate.Root;
var argv = Environment.GetCommandLineArgs();
int ArgInt(string name, int dflt) { int i = Array.IndexOf(argv, name); return i >= 0 && i + 1 < argv.Length && int.TryParse(argv[i + 1], out var v) ? v : dflt; }
bool Has(string name) => Array.IndexOf(argv, name) >= 0;
int port = ArgInt("--port", 0), runs = ArgInt("--runs", 3);
string backend = Has("--gl") ? "gl" : Gate.Backend == "gl" && !Has("--webgpu") ? "gl" : "webgpu";
var project = Path.Combine(root, "src", "Examples", "Malleus");

Console.WriteLine("live multi-run gate — building tools/Live (Release)");
var build = Gate.Exec("dotnet", new[] { "build", Path.Combine(root, "tools", "Live"), "-c", "Release", "-v", "q", "--nologo" }, root);
if (build.ExitCode != 0) { Console.Error.WriteLine(build.Output); return 1; }
var live = Path.Combine(root, "tools", "Live", "bin", "Release", "net10.0", "Live");
var http = new HttpClient { Timeout = TimeSpan.FromSeconds(1800) };
int p = port > 0 ? port : FreePort();

var log = new List<string>();
var psi = new ProcessStartInfo(live) { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = project };
foreach (var a in new[] { project, "--offscreen", "--port", p.ToString(), "--", "--quick", "village", "--nostats" }) psi.ArgumentList.Add(a);
if (backend == "gl") psi.ArgumentList.Add("--gl");
foreach (var (k, v) in Gate.BackendEnvironment(backend)) psi.Environment[k] = v;
if (Has("--heapverify")) { psi.Environment["DOTNET_HeapVerify"] = "1"; psi.Environment["DOTNET_GCgen0size"] = "0x4000000"; }
var host = LiveGuard.Start(psi, "live host", maxSeconds: 900);   // [wyrdmark-kernel] bounded: footprint ceiling, deadline, dies with the gate
host.OutputDataReceived += (_, e) => { if (e.Data != null) lock (log) log.Add(e.Data); };
host.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (log) log.Add(e.Data); };
host.BeginOutputReadLine(); host.BeginErrorReadLine();
Gate.Info($"[{backend}] host :{p} pid {host.Id}{(Has("--heapverify") ? " (DOTNET_HeapVerify=1)" : "")}");
const string PLAY = """
    await Malleus.TestKit.BeginVigilAsync();
    var p0 = Player.Pos;
    for (int i = 0; i < 4; i++) { await Hold(Key.W, 2.5); await Turn(70); }
    await Seconds(3);
    $"walked {Vector3.Distance(p0, Player.Pos):F1} m · errors {Malleus.Log.Errors} · heap {GC.GetTotalMemory(false) >> 20} MB"
    """;
string[] bad = { "[error]", "Unhandled exception", "NullReferenceException", "AccessViolation", "Fatal error", "panicked", "CRASHED", "Bus error", "Segmentation", "GC heap", "heap corruption" };
try
{
    JsonObject Status() => JsonNode.Parse(http.GetStringAsync($"http://127.0.0.1:{p}/status").GetAwaiter().GetResult())!.AsObject();
    JsonObject Eval(string code, double timeout)
    {
        using var content = new StringContent(code, Encoding.UTF8, "text/plain");
        var r = http.PostAsync($"http://127.0.0.1:{p}/eval?timeout={timeout}", content).GetAwaiter().GetResult();
        return JsonNode.Parse(r.Content.ReadAsStringAsync().GetAwaiter().GetResult())!.AsObject();
    }
    var up = Stopwatch.StartNew();
    while (true)
    {
        try { var s = Status(); if (s["run"]?["loaded"]?.GetValue<bool>() == true) break; } catch { }
        if (host.HasExited || up.Elapsed.TotalSeconds > 600) throw new Exception($"host on {p} did not come up:\n" + string.Join("\n", log.TakeLast(30)));
        Thread.Sleep(500);
    }
    long mem1 = 0;
    for (int r = 1; r <= runs; r++)
    {
        int from; lock (log) from = log.Count;
        if (r > 1)
        {
            // the run before must have unloaded (the host collects ~0.5 s after a run ends; give it the boot's head start)
            var j = JsonNode.Parse(http.GetStringAsync($"http://127.0.0.1:{p}/run?args=--quick%20village%20--nostats{(backend == "gl" ? "%20--gl" : "")}&wait=load&timeout=1200").GetAwaiter().GetResult())!.AsObject();
            if (j["ok"]?.GetValue<bool>() != true) throw new Exception("/run failed: " + j.ToJsonString());
            var swu = Stopwatch.StartNew(); int alive = -1;
            while (swu.Elapsed.TotalSeconds < 120) { alive = Status()["contextsAwaitingUnload"]?.GetValue<int>() ?? -1; if (alive == 0) break; Thread.Sleep(500); }
            Gate.Check($"[{backend}] run {r}: the run before it unloaded", alive == 0, $"contexts awaiting unload {alive} ({swu.ElapsedMilliseconds} ms after the new run loaded)");
        }
        var sw = Stopwatch.StartNew();
        var e = Eval(PLAY, 1500);
        bool ok = e["ok"]?.GetValue<bool>() == true;
        List<string> errs; lock (log) errs = log.Skip(from).Where(l => bad.Any(b => l.Contains(b, StringComparison.Ordinal))).Take(6).ToList();
        Gate.Check($"[{backend}] run {r}: the game booted and played", ok && !host.HasExited, $"{sw.ElapsedMilliseconds / 1000} s · {(ok ? e["value"] : e["message"] ?? e["error"])}");
        Gate.Check($"[{backend}] run {r}: no error, exception or fatal line", errs.Count == 0, errs.Count == 0 ? "clean" : string.Join(" ‖ ", errs));
        long mem = Status()["memoryMB"]?.GetValue<long>() ?? 0;
        if (r == 1) mem1 = mem;
        else Gate.Check($"[{backend}] run {r}: the host's memory stays near the first run's", mem - mem1 < 1500, $"{mem1} MB after run 1 → {mem} MB after run {r}");
        if (host.HasExited) break;
    }
}
catch (Exception e) { Gate.Check($"[{backend}] the gate ran to the end", false, e.GetType().Name + ": " + e.Message); }
finally
{
    try { http.GetStringAsync($"http://127.0.0.1:{p}/stop").Wait(20_000); } catch { }
    if (!host.WaitForExit(30_000)) { try { host.Kill(); } catch { } host.WaitForExit(5000); }   // our own child only
    List<string> fatal; lock (log) fatal = log.Where(l => l.Contains("Fatal error") || l.Contains("Bus error") || l.Contains("panicked") || l.Contains("CRASHED") || l.Contains("AccessViolation")).Take(4).ToList();
    Gate.Check($"[{backend}] the host never crashed", fatal.Count == 0 && (host.ExitCode == 0 || host.ExitCode == 143), fatal.Count == 0 ? $"exit {host.ExitCode}" : string.Join(" ‖ ", fatal));
    File.WriteAllLines(Path.Combine(Gate.RunDir, $"multirun_{backend}.log"), log);
}
return Gate.Report($"LIVE MULTI-RUN PASS — {runs} MALLEUS games in one host: each played clean and unloaded", "LIVE MULTI-RUN FAIL");

static int FreePort()
{
    var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
    l.Start();
    int p = ((System.Net.IPEndPoint)l.LocalEndpoint).Port;
    l.Stop();
    return p;
}
