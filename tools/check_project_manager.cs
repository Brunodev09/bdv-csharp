#:project GateKit/GateKit.csproj
// Project Manager gate (tools/bdv-editor with no project; docs/EDITOR.md "Project Manager").
//
//   dotnet run tools/check_project_manager.cs            (from the repo root; headless, no window)
//
// Starts a headless editor host WITHOUT a target and drives the Project Manager over HTTP: the host is in manager
// mode, the list finds the engine's examples (kinds, csproj launch arguments, test projects left out), the window
// is not blank; opens Starter (edit mode), takes its picture, closes back to the manager; creates a project from
// the 2d template and opens it; breaks it → the manager shows the build errors, fixing the file opens it by itself;
// switches project → project; forgets a project. A scratch editor home (BDV_EDITOR_HOME): nothing of the user's.
using System.Diagnostics;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using GateKit;

Gate.TimeoutSeconds = 900;
var root = Gate.Root;
var tmp = Path.Combine(Path.GetTempPath(), $"bdv-pm-gate-{Environment.ProcessId}");
Directory.CreateDirectory(tmp);

Console.WriteLine("project manager gate — building tools/Live (Release)");
var build = Process.Start(new ProcessStartInfo("dotnet", $"build \"{Path.Combine(root, "tools", "Live")}\" -c Release -v q --nologo") { RedirectStandardOutput = true, RedirectStandardError = true })!;
var bo = build.StandardOutput.ReadToEndAsync(); var be = build.StandardError.ReadToEndAsync();
build.WaitForExit();
if (build.ExitCode != 0) { Console.Error.WriteLine(bo.Result + be.Result); return 1; }
var live = Path.Combine(root, "tools", "Live", "bin", "Release", "net10.0", "Live");

int port = FreePort();
var log = new List<string>();
var psi = new ProcessStartInfo(live) { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = root };
var home = Path.Combine(tmp, "home");
psi.Environment["BDV_EDITOR_HOME"] = home;
foreach (var a in new[] { "--editor", "--offscreen", "--size", "1400x900", "--port", port.ToString() }) psi.ArgumentList.Add(a);
var host = LiveGuard.Start(psi, "editor host", maxSeconds: 900);   // [wyrdmark-kernel] bounded
host.OutputDataReceived += (_, e) => { if (e.Data != null) lock (log) log.Add(e.Data); };
host.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (log) log.Add(e.Data); };
host.BeginOutputReadLine(); host.BeginErrorReadLine();
var http = new HttpClient { Timeout = TimeSpan.FromSeconds(Gate.TimeoutSeconds) };
string Esc(string s) => Uri.EscapeDataString(s);
JsonObject Get(string q) => JsonNode.Parse(http.GetStringAsync($"http://127.0.0.1:{port}{q}").GetAwaiter().GetResult())!.AsObject();
JsonObject E(string q) => Get("/editor/" + q);
bool Ok(JsonObject j) => j["ok"]?.GetValue<bool>() == true;
string S(JsonNode? n) => n?.ToString() ?? "";
JsonObject? Until(Func<JsonObject?> probe, double seconds)
{
    var sw = Stopwatch.StartNew();
    while (sw.Elapsed.TotalSeconds < seconds)
    {
        try { if (probe() is { } r) return r; } catch { }
        Thread.Sleep(300);
    }
    return null;
}
// the host runs a project (not the Project Manager's idle run) whose target is <dir>
JsonObject? Running(string dir, double s = 120) => Until(() =>
{
    var st = Get("/status");
    return S(st["target"]) == dir && st["run"]?["idle"]?.GetValue<bool>() == false && st["run"]?["loaded"]?.GetValue<bool>() == true
           && (st["run"]?["frames"]?.GetValue<int>() ?? 0) > 3 ? st : null;
}, s);
JsonObject? Manager(double s = 30) => Until(() =>
{
    var st = Get("/status");
    if (st["manager"]?.GetValue<bool>() != true || st["run"]?["idle"]?.GetValue<bool>() != true || st["run"]?["loaded"]?.GetValue<bool>() != true) return null;
    var ps = E("projects/state");
    return S(ps["mode"]) == "manager" ? ps : null;
}, s);

var examples = Path.Combine(root, "src", "Examples");
var starter = Path.Combine(examples, "Starter");
int exit = 1;
try
{
    // ── no project: the Project Manager ──
    var st0 = Until(() => { var s = Get("/status"); return s["run"]?["loaded"]?.GetValue<bool>() == true ? s : null; }, 60);
    var ps0 = E("projects/state");
    Gate.Check("starts without a project", st0 != null && S(st0["kind"]) == "none" && st0["manager"]?.GetValue<bool>() == true && S(ps0["mode"]) == "manager",
        $"kind {S(st0?["kind"])}, manager {S(st0?["manager"])}, mode {S(ps0["mode"])}");
    var tpls = (ps0["templates"] as JsonArray)?.Select(S).ToList() ?? new();
    Gate.Check("engine + templates found", S(ps0["engineRoot"]) == root && tpls.Contains("topdown") && tpls.Contains("3d") && tpls.Contains("2d"),
        $"{S(ps0["engineRoot"])}  [{string.Join(", ", tpls)}]");

    var list = E("projects");
    var projects = (list["projects"] as JsonArray ?? new()).Select(p => p!.AsObject()).ToList();
    JsonObject? P(string name) => projects.FirstOrDefault(p => S(p["path"]) == Path.Combine(examples, name));
    Gate.Check("lists the examples", P("Starter") != null && P("Netherreign") != null && P("NovaRoma") != null && P("DarkerBelow") != null,
        $"{projects.Count} projects: {string.Join(" ", projects.Take(8).Select(p => S(p["name"])))}…");
    Gate.Check("kinds + csproj launch args", S(P("Starter")?["kind"]) == "standard" && S(P("Netherreign")?["kind"]) == "code"
                                            && S(P("Netherreign")?["args"]) == "--quick --seed 7" && S(P("Netherreign")?["description"]).Length > 10,
        $"Starter {S(P("Starter")?["kind"])}, Netherreign {S(P("Netherreign")?["kind"])} \"{S(P("Netherreign")?["args"])}\"");
    bool noTests = projects.All(p => !S(p["path"]).EndsWith(".AITests", StringComparison.Ordinal));
    Gate.Check("libraries/tests left out", noTests, noTests ? "no test projects" : "a test project is listed");

    var shot0 = E($"screenshot?what=editor&out={Esc(Path.Combine(tmp, "pm_start.png"))}");
    Gate.Check("the manager draws", Ok(shot0) && (shot0["stddev"]?.GetValue<double>() ?? 0) > 5, $"σ {S(shot0["stddev"])}");
    var rl = E("reload");
    Gate.Check("reload without a project", !Ok(rl) && S(rl["error"]).Contains("no project"), S(rl["error"]));

    // ── open Starter, picture, close ──
    var op = E($"projects/open?path={Esc(starter)}");
    var stS = Running(starter);
    var stateS = stS != null ? E("state") : null;
    Gate.Check("open Starter", Ok(op) && stS != null && S(stateS?["project"]) == starter && S(stateS?["model"]).StartsWith("standard", StringComparison.Ordinal),
        $"model {S(stateS?["model"])}, {S(stateS?["nodes"])} nodes, build {S(stS?["build"]?["ms"])} ms");
    Get("/editor/frames?n=20");
    var thumb = E("projects/thumbnail");
    var thumbFile = S(thumb["path"]);
    Gate.Check("project picture", Ok(thumb) && File.Exists(thumbFile) && thumbFile.StartsWith(home, StringComparison.Ordinal), thumbFile.Replace(tmp, "$tmp"));
    var reg = File.Exists(Path.Combine(home, "projects.json")) ? JsonNode.Parse(File.ReadAllText(Path.Combine(home, "projects.json")))!.AsObject() : null;
    Gate.Check("recent list remembers it", (reg?["projects"] as JsonArray)?.Any(p => S(p?["path"]) == starter) == true, "projects.json in the editor home");
    E("projects/close");
    var m1 = Manager();
    var starterEntry = (E("projects")["projects"] as JsonArray)?.Select(p => p!.AsObject()).FirstOrDefault(p => S(p["path"]) == starter);
    Gate.Check("close → Project Manager", m1 != null && starterEntry?["known"]?.GetValue<bool>() == true && S(starterEntry?["thumbnail"]).Length > 0,
        $"Starter {S(starterEntry?["lastOpened"])}, picture {(S(starterEntry?["thumbnail"]).Length > 0 ? "yes" : "no")}");

    // ── new project (2d template) ──
    var projDir = Path.Combine(tmp, "projects");
    var nw = E($"projects/new?name=GateGame&template=2d&dir={Esc(projDir)}");
    var dest = Path.Combine(projDir, "GateGame");
    var stN = Running(dest);
    var stateN = stN != null ? E("state") : null;
    Gate.Check("new project opens", Ok(nw) && File.Exists(Path.Combine(dest, "project.json")) && stN != null && S(stateN?["project"]) == dest,
        $"{S(nw["created"]).Replace(tmp, "$tmp")}: {S(stateN?["nodes"])} nodes, model {S(stateN?["model"])}");

    // ── a project that doesn't compile: errors in the manager, a fix opens it ──
    var script = Directory.GetFiles(Path.Combine(dest, "scripts"), "*.cs").OrderBy(f => f, StringComparer.Ordinal).First();
    var original = File.ReadAllText(script);
    E("projects/close");
    Manager();
    int brace = original.IndexOf('{');
    File.WriteAllText(script, original[..(brace + 1)] + "\n    int gateBroken = \"not a number\";\n" + original[(brace + 1)..]);
    E($"projects/open?path={Esc(dest)}");
    var failed = Until(() =>
    {
        var s = Get("/status");
        return S(s["target"]) == dest && s["manager"]?.GetValue<bool>() == true && s["build"]?["ok"]?.GetValue<bool>() == false ? s : null;
    }, 90);
    var psF = E("projects/state");
    var errs = (psF["build"]?["errors"] as JsonArray)?.Select(S).ToList() ?? new();
    var shotF = E($"screenshot?what=editor&out={Esc(Path.Combine(tmp, "pm_errors.png"))}");
    Gate.Check("build errors in the manager", failed != null && S(psF["mode"]) == "manager" && S(psF["opening"]) == dest && errs.Any(e => e.Contains("CS0029")),
        errs.FirstOrDefault()?.Replace(dest + "/", "") ?? "(no errors)");
    File.WriteAllText(script, original);
    var fixedRun = Running(dest, 90);
    Gate.Check("fixing the file opens it", fixedRun != null && S(E("projects/state")["mode"]) == "project", fixedRun != null ? $"run {S(fixedRun["run"]?["id"])}" : "still not running");

    // ── project → project ──
    E($"projects/open?path={Esc(starter)}");
    var stSw = Running(starter);
    Gate.Check("switch project → project", stSw != null && S(E("state")["project"]) == starter, stSw != null ? "Starter running" : "no");

    // ── forget ──
    E($"projects/forget?path={Esc(dest)}");
    E("projects/scan?rescan=1");
    var after = (E("projects")["projects"] as JsonArray)?.Select(p => S(p!["path"])).ToList() ?? new();
    Gate.Check("forget takes it off the list", !after.Contains(dest) && after.Contains(starter), $"{after.Count} projects, GateGame {(after.Contains(dest) ? "still listed" : "gone")}");
    E("projects/close");
    Gate.Check("back to the manager at the end", Manager() != null, "ok");

    // [wave 3] a WebGPU run of this gate must really host its runs on WebGPU (BDV_BACKEND=webgpu reaches the hosted engine)
    if (Gate.IsWebGpu) { bool wg; lock (log) wg = log.Any(l => l.Contains("hosted (headless device")); Gate.Check("runs on WebGPU (hosted)", wg, wg ? "[webgpu] hosted runs (headless device)" : "no [webgpu] hosted line in the host log"); }
    exit = Gate.Report("PROJECT MANAGER GATE PASS", "PROJECT MANAGER GATE FAIL");
}
catch (Exception e)
{
    Console.Error.WriteLine($"gate error: {e}");
    lock (log) foreach (var l in log.TakeLast(60)) Console.Error.WriteLine("  | " + l);
    exit = 1;
}
finally
{
    try { http.GetStringAsync($"http://127.0.0.1:{port}/stop").Wait(TimeSpan.FromSeconds(20)); } catch { }
    if (!host.WaitForExit(30_000)) { try { host.Kill(true); } catch { } }
}
if (exit != 0) lock (log) foreach (var l in log.TakeLast(40)) Console.Error.WriteLine("  | " + l);
else try { Directory.Delete(tmp, true); } catch { }
return exit;

static int FreePort()
{
    for (int p = 5390; p < 5490; p++)
    {
        try { var l = new TcpListener(System.Net.IPAddress.Loopback, p); l.Start(); l.Stop(); return p; } catch { }
    }
    return 5499;
}
