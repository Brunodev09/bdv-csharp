#:project GateKit/GateKit.csproj
// Live host gate (tools/Live, AGENTS.md "Live reload").
//
//   dotnet run tools/check_live.cs            (from the repo root; headless, no window)
//
// Starts a headless live host on a scratch copy of a tiny sketch and drives it over HTTP like an agent would:
// first shot → edit the file → re-shot within a time budget and check the picture changed the way the edit
// says → compile error: reported with file:line, the last good build still serves (with the overlay) →
// fix: recovers, picture identical to before (fixed dt = deterministic) → runtime crash: exception with
// file:line, host stays up → recover → finished runs' load contexts unload → --keep: shots continue the running
// program (same run, frames add up, 12 + 12 kept frames == a fresh 24-frame shot), other app args say "not continued",
// a kept program survives an edit → switch the same host to a project dev view (Netherreign --view smoke) and shoot it → stop.
using System.Diagnostics;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using GateKit;

Gate.TimeoutSeconds = 900;
const double WarmBudgetMs = 6000;   // edit → PNG for a sketch, warm host (~1 s unloaded; generous for a loaded machine)

var root = Gate.Root;
var tmp = Path.Combine(Path.GetTempPath(), $"bdv-live-gate-{Environment.ProcessId}");
Directory.CreateDirectory(tmp);
var sketch = Path.Combine(tmp, "live_gate.cs");
var engineProj = Path.Combine(root, "src", "BdvEngine", "BdvEngine.csproj");
var editorProj = Path.Combine(root, "src", "BdvEngine.Editor", "BdvEngine.Editor.csproj");
string Source(string color, string update = "") => $$"""
    #:project {{engineProj}}
    #:project {{editorProj}}
    using BdvEngine;
    using System.Numerics;

    var color = {{color}};
    Sketch.Run(w =>
    {
        w.Camera.Perspective(50); w.Camera.Position = new Vector3(0, 0, 4); w.Camera.LookAt(Vector3.Zero);
        w.Environment.Sky = new Vector3(0.1f, 0.1f, 0.12f);
        w.Add(new DirectionalLight(new Vector3(0, 0, -1)));
        w.Add(Primitives.Cube()).Scale(2f).Material(Materials.Unlit(color));
        Console.WriteLine("LIVE_GATE setup");
    }, update: (w, dt) => { {{update}} });
    """;
void WriteSketch(string src) { File.WriteAllText(sketch, src); File.SetLastWriteTimeUtc(sketch, DateTime.UtcNow); }
WriteSketch(Source("new Color(220, 40, 40)"));

Console.WriteLine("live gate — building tools/Live (Release)");
var build = Process.Start(new ProcessStartInfo("dotnet", $"build \"{Path.Combine(root, "tools", "Live")}\" -c Release -v q --nologo") { RedirectStandardOutput = true, RedirectStandardError = true })!;
var buildOut = build.StandardOutput.ReadToEndAsync(); var buildErr = build.StandardError.ReadToEndAsync();
build.WaitForExit();
if (build.ExitCode != 0) { Console.Error.WriteLine(buildOut.Result + buildErr.Result); return 1; }
var live = Path.Combine(root, "tools", "Live", "bin", "Release", "net10.0", "Live");

int port = FreePort();
var log = new List<string>();
var psi = new ProcessStartInfo(live) { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = tmp };
foreach (var a in new[] { sketch, "--offscreen", "--port", port.ToString() }) psi.ArgumentList.Add(a);
var host = Process.Start(psi)!;
host.OutputDataReceived += (_, e) => { if (e.Data != null) lock (log) log.Add(e.Data); };
host.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (log) log.Add(e.Data); };
host.BeginOutputReadLine(); host.BeginErrorReadLine();
var http = new HttpClient { Timeout = TimeSpan.FromSeconds(Gate.TimeoutSeconds) };
JsonObject Get(string q) => JsonNode.Parse(http.GetStringAsync($"http://127.0.0.1:{port}{q}").GetAwaiter().GetResult())!.AsObject();
JsonObject Shot(string name, string extra = "")
{
    var j = Get($"/shot?out={Uri.EscapeDataString(Path.Combine(tmp, name))}&frames=12&size=640x360&arg=--nostats{extra}");
    Gate.Info($"{name}: ok={j["ok"]} total {j["totalMs"]} ms (compile {j["compileMs"]}, load {j["loadMs"]}, step {j["stepMs"]}, capture {j["captureMs"]})");
    return j;
}
int exit = 1;
try
{
    var sw = Stopwatch.StartNew();
    while (true)
    {
        try { if (Get("/status")["build"] != null) break; } catch { }
        if (host.HasExited || sw.Elapsed.TotalSeconds > Gate.TimeoutSeconds) throw new Exception("host did not come up:\n" + string.Join("\n", log));
        Thread.Sleep(200);
    }
    Gate.Info($"host up, first build in {sw.ElapsedMilliseconds} ms (cold Roslyn)");

    // ── 1. first shot ──
    var a = Shot("a.png");
    var imgA = GateImage.Load(Path.Combine(tmp, "a.png"));
    var ca = imgA[320, 180];
    Gate.Check("first shot", a["ok"]?.GetValue<bool>() == true && imgA.Width == 640 && imgA.Height == 360 && ca.R > 150 && ca.G < 90,
               $"{imgA.Width}x{imgA.Height}, centre rgb({ca.R},{ca.G},{ca.B}) = the red cube, {a["totalMs"]} ms");

    // ── 2. edit → re-shot within budget, picture follows the edit ──
    WriteSketch(Source("new Color(40, 60, 220)"));
    var b = Shot("b.png");
    var imgB = GateImage.Load(Path.Combine(tmp, "b.png"));
    var cb = imgB[320, 180];
    double warm = b["totalMs"]!.GetValue<double>();
    Gate.Check("edit -> new picture", b["ok"]?.GetValue<bool>() == true && cb.B > 150 && cb.R < 90 && GateImage.CountDiffering(imgA, imgB, 30) > 20000,
               $"centre rgb({cb.R},{cb.G},{cb.B}) = blue now, {GateImage.CountDiffering(imgA, imgB, 30)} px changed");
    Gate.Check("edit -> PNG time", warm < WarmBudgetMs, $"{warm:0} ms (budget {WarmBudgetMs:0}; compile {b["compileMs"]} + load {b["loadMs"]} + 12 frames {b["stepMs"]} + capture {b["captureMs"]})");

    // ── 3. compile error: reported with file:line, old build keeps serving ──
    string brokenSource = Source("new Color(40, 60, 220) + undefinedThing");
    int brokenLine = Array.FindIndex(brokenSource.Split('\n'), line => line.Contains("undefinedThing")) + 1;
    WriteSketch(brokenSource);
    var c = Shot("c.png");
    var errs = c["errors"] as JsonArray;
    string firstErr = errs?.Count > 0 ? errs[0]!.GetValue<string>() : "";
    var imgC = GateImage.Load(Path.Combine(tmp, "c.png"));
    int bottomRightDiff = GateImage.CountDifferingIn(imgB, imgC, 0.55f, 0.55f, 1f, 1f, 6);
    Gate.Check("compile error reported", c["ok"]?.GetValue<bool>() == false && firstErr.Contains($"live_gate.cs({brokenLine},") && firstErr.Contains("error CS0103"),
               firstErr.Length > 0 ? firstErr : "(no errors in the response)");
    Gate.Check("old build still serving", c["stale"]?.GetValue<bool>() == true && File.Exists(Path.Combine(tmp, "c.png")) && bottomRightDiff == 0
                                         && GateImage.CountDifferingIn(imgB, imgC, 0f, 0f, 0.5f, 0.3f, 6) > 200,
               $"stale picture of the blue build ({bottomRightDiff} px differ away from the overlay; overlay drawn top-left)");

    // ── 4. fix → recovers, identical to the pre-error picture (fixed dt) ──
    WriteSketch(Source("new Color(40, 60, 220)"));
    var d = Shot("d.png");
    var imgD = GateImage.Load(Path.Combine(tmp, "d.png"));
    Gate.Check("fix -> recovers", d["ok"]?.GetValue<bool>() == true && GateImage.PeakDelta(imgB, imgD) == 0,
               $"peak delta vs the pre-error shot {GateImage.PeakDelta(imgB, imgD)} (deterministic: fixed 1/60 s steps)");

    // ── 5. runtime crash: exception with file:line, host stays up ──
    WriteSketch(Source("new Color(40, 60, 220)", "if (Time.Total > 0.1) throw new InvalidOperationException(\"live gate crash\");"));
    var e = Shot("e.png");
    var crash = e["crash"]?.GetValue<string>() ?? "";
    bool alive = Get("/status")["ok"]?.GetValue<bool>() == true;
    Gate.Check("crash reported, host alive", e["ok"]?.GetValue<bool>() == false && crash.Contains("live gate crash") && crash.Contains("live_gate.cs:line") && alive,
               crash.Split('\n').FirstOrDefault(l => l.Contains("live_gate.cs:line"))?.Trim() ?? crash.Split('\n')[0]);
    WriteSketch(Source("new Color(40, 220, 60)"));
    var f = Shot("f.png");
    var cf = GateImage.Load(Path.Combine(tmp, "f.png"))[320, 180];
    Gate.Check("crash -> recovers", f["ok"]?.GetValue<bool>() == true && cf.G > 150 && cf.R < 90, $"centre rgb({cf.R},{cf.G},{cf.B}) = green");

    // ── 6. finished runs unload (fresh engine copy per run must not leak) ──
    Thread.Sleep(1500);
    var st = Get("/status");
    Gate.Check("runs unload", st["contextsAwaitingUnload"]?.GetValue<int>() == 0,
               $"{st["runs"]} runs so far, {st["contextsAwaitingUnload"]} load contexts still alive, {st["memoryMB"]} MB");

    // ── 6b. --keep (keep=1) continues the running program — N more frames from where it is — and says so when it can't.
    //        The sky brightens with the program's time, so a picture's corner tells which frame it shows.
    const string Brighten = "t += dt; w.Environment.Sky = new Vector3((float)Math.Min(1.0, t * 1.5), 0.1f, 0.12f);";
    WriteSketch(Source("new Color(40, 220, 60); double t = 0", Brighten));
    string KQ(string name, string q) => $"/shot?out={Uri.EscapeDataString(Path.Combine(tmp, name))}&size=640x360{q}";
    int I(JsonNode? n) => n?.GetValue<int>() ?? -1;
    bool B(JsonNode? n) => n?.GetValue<bool>() == true;
    int SkyR(string png) => GateImage.Load(Path.Combine(tmp, png))[8, 8].R;
    var k1 = Get(KQ("k1.png", "&frames=12&arg=--nostats"));          // a fresh program at frame 12
    var k2 = Get(KQ("k2.png", "&frames=12&keep=1&arg=--nostats"));   // the same app args: 12 more → 24
    var k3 = Get(KQ("k3.png", "&frames=6&keep=1"));                  // no args: the running program's own → 30
    int r1 = SkyR("k1.png"), r2 = SkyR("k2.png"), r3 = SkyR("k3.png");
    Gate.Check("--keep continues the running program",
               B(k1["ok"]) && B(k2["ok"]) && B(k3["ok"]) && I(k2["run"]) == I(k1["run"]) && I(k3["run"]) == I(k1["run"])
               && B(k2["kept"]) && B(k3["kept"]) && !B(k2["restarted"]) && !B(k3["restarted"])
               && I(k1["frame"]) == 12 && I(k2["frame"]) == 24 && I(k2["stepped"]) == 12 && I(k3["frame"]) == 30 && r1 < r2 && r2 < r3,
               $"run {k1["run"]}: frame {k1["frame"]} → {k2["frame"]} → {k3["frame"]} (kept {k2["kept"]}, {k3["kept"]}; restarted {k2["restarted"]}, {k3["restarted"]}), sky R {r1} → {r2} → {r3}");
    var k24 = Get(KQ("k24.png", "&frames=24&arg=--nostats"));        // no --keep: a fresh program (a kept one is never reused)
    int kd = File.Exists(Path.Combine(tmp, "k24.png")) ? GateImage.PeakDelta(GateImage.Load(Path.Combine(tmp, "k2.png")), GateImage.Load(Path.Combine(tmp, "k24.png"))) : -1;
    Gate.Check("--keep 12 + 12 frames == a fresh 24-frame shot", B(k24["ok"]) && B(k24["restarted"]) && I(k24["run"]) != I(k1["run"]) && kd == 0,
               $"run {k24["run"]} (restarted {k24["restarted"]}): peak delta vs the kept frame 24 = {kd}");
    var k4 = Get(KQ("k4.png", "&frames=6&keep=1&arg=--nostats&arg=--title&arg=kept"));   // other app args: a running program can't take them
    string note4 = k4["keepNote"]?.GetValue<string>() ?? "";
    Gate.Check("--keep with other app args says it restarted", B(k4["ok"]) && !B(k4["kept"]) && B(k4["restarted"]) && I(k4["frame"]) == 6 && note4.Contains("app args differ"),
               $"kept {k4["kept"]}, restarted {k4["restarted"]}, frame {k4["frame"]}: {note4}");
    // a headless host leaves a program --keep shots drive alone when the code changes; a shot without --keep restarts on the edit
    int buildBefore = I(Get("/status")["goodBuild"]);
    WriteSketch(Source("new Color(220, 40, 220); double t = 0", Brighten));
    var kw = Stopwatch.StartNew();
    while (I(Get("/status")["goodBuild"]) <= buildBefore && kw.Elapsed.TotalSeconds < 120) Thread.Sleep(200);
    Thread.Sleep(300);
    var k5 = Get(KQ("k5.png", "&frames=6&keep=1"));
    var k6 = Get(KQ("k6.png", "&frames=6&arg=--nostats"));
    var c5 = GateImage.Load(Path.Combine(tmp, "k5.png"))[320, 180]; var c6 = GateImage.Load(Path.Combine(tmp, "k6.png"))[320, 180];
    string note5 = k5["keepNote"]?.GetValue<string>() ?? "";
    Gate.Check("--keep program survives an edit; no --keep restarts on it",
               B(k5["kept"]) && I(k5["run"]) == I(k4["run"]) && I(k5["frame"]) == 12 && note5.Contains("newer code") && c5.G > 150 && c5.R < 90
               && B(k6["restarted"]) && c6.R > 150 && c6.B > 150 && c6.G < 90,
               $"after the edit: --keep run {k5["run"]} frame {k5["frame"]} centre rgb({c5.R},{c5.G},{c5.B}) (\"{note5}\"); without --keep run {k6["run"]} centre rgb({c6.R},{c6.G},{c6.B})");

    // ── 7. same host → a project dev view ──
    var nh = Path.Combine(root, "src", "Examples", "Netherreign");
    var r = Get($"/run?target={Uri.EscapeDataString(nh)}&args={Uri.EscapeDataString("--view smoke --nostats")}");
    Gate.Info($"switched to Netherreign: ok={r["ok"]} compile {r["compileMs"]} ms, load {r["loadMs"]} ms");
    var g = Get($"/shot?out={Uri.EscapeDataString(Path.Combine(tmp, "nh.png"))}&args={Uri.EscapeDataString("--view smoke --nostats")}");
    var imgG = File.Exists(Path.Combine(tmp, "nh.png")) ? GateImage.Load(Path.Combine(tmp, "nh.png")) : null;
    bool smoke = (g["console"] as JsonArray)?.Any(l => l!.GetValue<string>().Contains("SMOKE PASS")) == true;
    Gate.Check("project dev view", g["ok"]?.GetValue<bool>() == true && imgG is { Width: 1600, Height: 900 } && imgG.ChannelSpread() > 10 && smoke,
               $"Netherreign --view smoke: {imgG?.Width}x{imgG?.Height}, SMOKE PASS={smoke}, shot {g["totalMs"]} ms, {g["drawCalls"]} draw calls");
    var g2 = Get($"/shot?out={Uri.EscapeDataString(Path.Combine(tmp, "nh2.png"))}&args={Uri.EscapeDataString("--view smoke --nostats")}");
    Gate.Info($"Netherreign re-shot (no change): {g2["totalMs"]} ms");

    // ── 7b. [wave 4] GPU memory stays flat across 20 hot reloads (each run renders 12 frames). Every run is a fresh engine
    //        copy: what it doesn't free leaks for the host's lifetime. WebGPU used to grow ~6 MB/reload (pipelines, bind
    //        groups … each holding the device alive past wgpuDeviceDestroy); hosted devices now release what they made.
    //        IOAccelerator memory from vmmap (macOS); reloads 2 → 20, so the first run's one-time allocations don't count.
    if (OperatingSystem.IsMacOS())
    {
        var mem = new List<(int reload, double mb)>();
        string nhArgs = Uri.EscapeDataString("--view smoke --nostats");
        bool allOk = true;
        for (int i = 1; i <= 20; i++)
        {
            var rr = Get($"/run?target={Uri.EscapeDataString(nh)}&args={nhArgs}");
            var rs = Get($"/shot?out={Uri.EscapeDataString(Path.Combine(tmp, "reload.png"))}&keep=1&frames=12&args={nhArgs}");
            allOk &= rr["ok"]?.GetValue<bool>() == true && rs["ok"]?.GetValue<bool>() == true;
            if (i is 2 or 5 or 10 or 15 or 20) { Thread.Sleep(2500); mem.Add((i, GpuMemoryMB(host.Id))); }
        }
        double growth = mem.Count >= 2 ? mem[^1].mb - mem[0].mb : double.NaN;
        double perReload = growth / 18;
        Gate.Check("GPU memory flat over 20 reloads", allOk && mem.All(m => m.mb > 0) && perReload <= 0.5,
                   $"IOAccelerator {string.Join(" → ", mem.Select(m => $"{m.mb:0.0}"))} MB at reloads {string.Join(", ", mem.Select(m => m.reload))}: {growth:+0.0;-0.0} MB ({perReload:+0.00;-0.00} MB/reload, limit 0.5)");
    }
    else Gate.Info("skip GPU memory over reloads: needs macOS (vmmap)");

    // ── 8. csproj <Using> items (no implicit usings): the host writes MSBuild's GlobalUsings.g.cs itself ──
    var up = Path.Combine(tmp, "UsingsProj");
    Directory.CreateDirectory(up);
    File.WriteAllText(Path.Combine(up, "UsingsProj.csproj"), """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework><ImplicitUsings>disable</ImplicitUsings></PropertyGroup>
          <ItemGroup>
            <Using Include="System;System.Collections.Generic" />
            <Using Include="System.Linq" />
            <Using Include="System.Math" Static="true" />
            <Using Include="System.Text.StringBuilder" Alias="Sb" />
          </ItemGroup>
        </Project>
        """);
    File.WriteAllText(Path.Combine(up, "Program.cs"), "var xs = new List<int> { 1, 2, 3 };\nConsole.WriteLine($\"usings {xs.Sum()} {Sqrt(16)} {new Sb().Append('x')}\");\n");
    var bench = Process.Start(new ProcessStartInfo(live, $"bench \"{up}\" 0") { RedirectStandardOutput = true, RedirectStandardError = true })!;
    var benchOut = bench.StandardOutput.ReadToEnd() + bench.StandardError.ReadToEnd();
    bench.WaitForExit();
    Gate.Check("csproj <Using> items", benchOut.Contains(", ok"), benchOut.Trim().Split('\n').Last().Trim());

    // ── 8b. [malleus-fauna] Exists() / !Exists() group conditions are evaluated (a file compiled only where an optional
    //        folder is present); any other condition still skips its group ──
    var cp = Path.Combine(tmp, "CondProj");
    Directory.CreateDirectory(Path.Combine(cp, "Opt"));
    File.WriteAllText(Path.Combine(cp, "CondProj.csproj"), """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings></PropertyGroup>
          <ItemGroup Condition="!Exists('Missing\Dep.cs')"><Compile Remove="NeedsMissing.cs" /></ItemGroup>
          <ItemGroup Condition="Exists('Opt')"><Compile Remove="Opt\Broken.cs" /></ItemGroup>
          <ItemGroup Condition="'$(Foo)' == 'x'"><Compile Remove="Program.cs" /></ItemGroup>
        </Project>
        """);
    File.WriteAllText(Path.Combine(cp, "NeedsMissing.cs"), "class NeedsMissing { MissingType _x; }\n");
    File.WriteAllText(Path.Combine(cp, "Opt", "Broken.cs"), "class Broken { int f() => missingName; }\n");
    File.WriteAllText(Path.Combine(cp, "Program.cs"), "Console.WriteLine(\"conditions ok\");\n");
    var cbProc = Process.Start(new ProcessStartInfo(live, $"bench \"{cp}\" 0") { RedirectStandardOutput = true, RedirectStandardError = true })!;
    var cbOut = cbProc.StandardOutput.ReadToEnd() + cbProc.StandardError.ReadToEnd();
    cbProc.WaitForExit();
    Gate.Check("csproj Exists() conditions", cbOut.Contains(", ok"), cbOut.Trim().Split('\n').Last().Trim());

    // ── 9. [wave 4] visible hosts show the run's frames through the shared IOSurface (macOS): an editor host on both
    //       backends (GL renders into it; WebGPU copies each frame into it on the GPU), and a plain live host on WebGPU
    //       (GL plain hosts keep presenting by readback). The window must show the run's picture: the window's pixels vs
    //       the run's own frame (a still scene; the fps text is masked).
    if (OperatingSystem.IsMacOS() && Environment.GetEnvironmentVariable("BDV_GATE_NO_WINDOW") != "1")
        foreach (var (name, ok, detail) in VisibleHosts(live, Source("new Color(220, 40, 40)"), tmp)) Gate.Check(name, ok, detail);
    else Gate.Info("skip visible-host presenting (needs macOS and a window; BDV_GATE_NO_WINDOW=1)");

    // [wave 3] a WebGPU run of this gate must really host its runs on WebGPU (BDV_BACKEND=webgpu reaches the hosted engine)
    if (Gate.IsWebGpu) { bool wg; lock (log) wg = log.Any(l => l.Contains("hosted (headless device")); Gate.Check("runs on WebGPU (hosted)", wg, wg ? "[webgpu] hosted runs (headless device)" : "no [webgpu] hosted line in the host log"); }
    exit = Gate.Report("LIVE PASS", "LIVE FAIL");
}
catch (Exception ex)
{
    Console.Error.WriteLine($"  gate: {ex.Message}");
    lock (log) Console.Error.WriteLine(string.Join("\n", log.TakeLast(60).Select(l => "    " + l)));
    Gate.Check("gate ran to completion", false, ex.GetType().Name);
    exit = Gate.Report("LIVE PASS", "LIVE FAIL");
}
finally
{
    try { http.GetStringAsync($"http://127.0.0.1:{port}/stop").Wait(10_000); } catch { }
    if (!host.WaitForExit(20_000)) { try { host.Kill(true); } catch { } }
    try { Directory.Delete(tmp, true); } catch { }
}
return exit;

// [wave 4] the process's GPU memory: IOAccelerator + IOAccelerator (graphics) virtual sizes from vmmap, in MB (0 = unknown)
static double GpuMemoryMB(int pid)
{
    try
    {
        var p = Process.Start(new ProcessStartInfo("vmmap", $"-summary {pid}") { RedirectStandardOutput = true, RedirectStandardError = true })!;
        string o = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        double total = 0;
        foreach (var line in o.Split('\n'))
        {
            string? rest = line.StartsWith("IOAccelerator (graphics) ") ? line["IOAccelerator (graphics) ".Length..]
                         : line.StartsWith("IOAccelerator ") ? line["IOAccelerator ".Length..] : null;
            if (rest == null) continue;
            string v = rest.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];
            double k = v[^1] switch { 'K' => 1.0 / 1024, 'M' => 1, 'G' => 1024, _ => 1.0 / (1024 * 1024) };
            if (double.TryParse(char.IsDigit(v[^1]) ? v : v[..^1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var x)) total += x * k;
        }
        return total;
    }
    catch { return 0; }
}

// [wave 4] Visible hosts (a window for a few seconds each): the editor host on both backends and a plain live host on WebGPU
// present through the shared IOSurface; the window shows the run's frame.
static List<(string, bool, string)> VisibleHosts(string live, string source, string tmp)
{
    var results = new List<(string, bool, string)>();
    // a still scene (the gate's red cube): the window (one or two frames behind on WebGPU) equals the latest frame
    string still = Path.Combine(tmp, "live_still.cs");
    File.WriteAllText(still, source);
    foreach (var backend in Gate.IsWebGpu ? new[] { "webgpu" } : new[] { "gl", "webgpu" })
    foreach (bool editor in new[] { true, false })
    {
        if (!editor && backend == "gl") continue;   // GL plain hosts present by readback, as before
        string label = $"{(editor ? "editor host" : "live host")} window shows the run's frame ({backend})";
        int port = FreePort();
        var log = new List<string>();
        var psi = new ProcessStartInfo(live) { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = tmp };
        foreach (var a in editor ? new[] { "--editor", still, "--size", "900x560", "--port", port.ToString() } : new[] { still, "--port", port.ToString(), "--", "--size", "640x360", "--nostats" })
            psi.ArgumentList.Add(a);
        psi.Environment["BDV_BACKEND"] = backend;
        psi.Environment.Remove("BDV_GATE_BACKEND");
        var h = Process.Start(psi)!;
        h.OutputDataReceived += (_, e) => { if (e.Data != null) lock (log) log.Add(e.Data); };
        h.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (log) log.Add(e.Data); };
        h.BeginOutputReadLine(); h.BeginErrorReadLine();
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(120) };
        JsonObject G(string q) => JsonNode.Parse(http.GetStringAsync($"http://127.0.0.1:{port}{q}").GetAwaiter().GetResult())!.AsObject();
        try
        {
            var sw = Stopwatch.StartNew();
            JsonObject? st = null;
            while (sw.Elapsed.TotalSeconds < 90)
            {
                Thread.Sleep(500);
                try { st = G("/status"); if (S(st["state"]) == "running" && S(st["presentPath"]) == "surface" && (st["run"]?["frames"]?.GetValue<int>() ?? 0) > 60) break; } catch { }
            }
            Thread.Sleep(800);
            st = G("/status");
            string path = S(st?["presentPath"]), runBackend = S(st?["run"]?["backend"]);
            string win = Path.Combine(tmp, $"win_{backend}_{(editor ? "editor" : "live")}.png");
            var wj = G($"/window?out={Uri.EscapeDataString(win)}");
            string frame;
            if (editor)
            {
                var ej = G("/editor/screenshot?what=editor");
                frame = S(ej["path"]);
            }
            else
            {
                frame = Path.Combine(tmp, $"frame_{backend}.png");
                G($"/shot?out={Uri.EscapeDataString(frame)}&keep=1&frames=1&args={Uri.EscapeDataString("--size 640x360 --nostats")}");
            }
            bool have = File.Exists(win) && File.Exists(frame);
            var a = have ? GateImage.Load(win) : null;
            var b = have ? GateImage.Load(frame) : null;
            string detail;
            bool ok;
            if (a == null || b == null) { ok = false; detail = $"window {File.Exists(win)}, frame {File.Exists(frame)}"; }
            else if (editor)
            {
                // the editor fills the window 1:1; its menu bar's fps text (top right) changes every frame: mask it
                bool same = a.Width == b.Width && a.Height == b.Height;
                int diff = same ? GateImage.CountDiffering(a, b, 8) - GateImage.CountDifferingIn(a, b, 0.75f, 0f, 1f, 0.04f, 8) : -1;
                double pct = same ? 100.0 * diff / a.PixelCount : 100;
                ok = path == "surface" && runBackend == backend && same && pct < 0.05;
                detail = $"present path {path}, run on {runBackend}, window {a.Width}x{a.Height} vs frame {b.Width}x{b.Height}: {pct:0.000}% of pixels differ by > 8 (fps text masked)";
            }
            else
            {
                // the plain host letterboxes the run's frame into its window: compare the centre (the cube) only
                var cw = a[a.Width / 2, a.Height / 2]; var cf = b[b.Width / 2, b.Height / 2];
                ok = path == "surface" && runBackend == backend && Math.Abs(cw.R - cf.R) <= 8 && Math.Abs(cw.G - cf.G) <= 8 && Math.Abs(cw.B - cf.B) <= 8 && cf.R > 150;
                detail = $"present path {path}, run on {runBackend}, centre: window rgb({cw.R},{cw.G},{cw.B}) vs frame rgb({cf.R},{cf.G},{cf.B})";
            }
            results.Add((label, ok, detail + $"; main thread frame {st?["frameCpuMs"]} + present {st?["presentCpuMs"]} ms CPU"));
        }
        catch (Exception e) { results.Add((label, false, e.Message + " | " + string.Join(" | ", log.TakeLast(4)))); }
        finally
        {
            try { http.GetStringAsync($"http://127.0.0.1:{port}/stop").Wait(10_000); } catch { }
            if (!h.WaitForExit(20_000)) { try { h.Kill(true); } catch { } }
        }
    }
    return results;

    static string S(JsonNode? n) => n?.ToString() ?? "";
}

static int FreePort()
{
    var l = new TcpListener(System.Net.IPAddress.Loopback, 0);
    l.Start();
    int p = ((System.Net.IPEndPoint)l.LocalEndpoint).Port;
    l.Stop();
    return p;
}
