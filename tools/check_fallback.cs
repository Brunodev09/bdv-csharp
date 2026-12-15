#:project GateKit/GateKit.csproj
// [wave 4] Backend selection + the automatic GL fallback (docs/WEBGPU.md §14).
//
//   dotnet run tools/check_fallback.cs            (about 1–2 minutes; opens no window except briefly for the "window" case)
//
// An automatic start (GraphicsBackend.Auto: BDV_BACKEND=auto, or no setting once WebGPU is the default) probes WebGPU
// before any window exists and falls back to OpenGL with ONE "[webgpu] unavailable (<stage>: …)" line. Every failure
// stage is forced in turn (BDV_WEBGPU_FORCE_FAIL=library|adapter|limits|device|surface|window, and a real one:
// BDV_WGPU_LIB=/nonexistent): each run must print that one line, run on GL, and give exactly the plain GL run's picture.
// Also: an automatic start that can use WebGPU does (same picture as GL), no setting at all is such a start (the default),
// an explicit WebGPU start fails loudly instead of falling back, --gl / BDV_BACKEND=gl never probes, and a live-host run
// falls back the same way (hosted path).
using System.Diagnostics;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using GateKit;

Gate.TimeoutSeconds = 300;
string sketch = "sketches/webgpu_demo.cs";
string[] baseArgs = ["--size", "960x540", "--offscreen", "--frames", "4", "--nostats"];
string T(string n) => Gate.TempFile(n);

GateRun Run(string name, IDictionary<string, string?> env, params string[] extra)
{
    var e = new Dictionary<string, string?>
    {
        ["BDV_BACKEND"] = null, ["BDV_WEBGPU_FORCE_FAIL"] = null, ["BDV_WGPU_LIB"] = null, ["BDV_GATE_BACKEND"] = null,
    };
    foreach (var (k, v) in env) e[k] = v;
    string shot = T(name + ".png");
    if (File.Exists(shot)) File.Delete(shot);
    return Gate.Exec("dotnet", ["run", sketch, "--", "--shot", shot, .. baseArgs, .. extra], Gate.Root, e);
}

static string[] Lines(string output, string prefix) => output.Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
(double gt8, int peak) Cmp(string a, string b)
{
    if (!File.Exists(a) || !File.Exists(b)) return (100, 255);
    var x = GateImage.Load(a); var y = GateImage.Load(b);
    if (x.Width != y.Width || x.Height != y.Height) return (100, 255);
    return (100.0 * GateImage.CountDiffering(x, y, 8) / x.PixelCount, GateImage.PeakDelta(x, y));
}

// ── the references: plain GL, and an automatic start that can use WebGPU ──
var gl = Run("gl", new Dictionary<string, string?> { ["BDV_BACKEND"] = "gl" });
Gate.Check("GL reference run", gl.Ok && Gate.Has(gl.Output, "GL_RENDERER") && File.Exists(T("gl.png")), gl.Ok ? "GL" : gl.Output.Trim().Split('\n').LastOrDefault() ?? "");
var auto = Run("auto", new Dictionary<string, string?> { ["BDV_BACKEND"] = "auto" });
var autoVsGl = Cmp(T("gl.png"), T("auto.png"));
Gate.Check("automatic start → WebGPU when it can", auto.Ok && Lines(auto.Output, "[webgpu] WebGPU (").Length == 1 && Lines(auto.Output, "[webgpu] unavailable").Length == 0
                                                && !Gate.Has(auto.Output, "GL_RENDERER") && autoVsGl.gt8 < 1.0,
           $"{(Lines(auto.Output, "[webgpu] WebGPU (").FirstOrDefault() ?? "no WebGPU line")}; {autoVsGl.gt8:F3}% > 8 vs GL");

// ── every failure stage, forced: one line, GL, GL's picture ──
var cases = new List<(string name, string stage, Dictionary<string, string?> env)>();
foreach (var f in new[] { "library", "adapter", "limits", "device", "surface", "window" })
    cases.Add(($"force_{f}", f == "window" ? "surface" : f, new() { ["BDV_BACKEND"] = "auto", ["BDV_WEBGPU_FORCE_FAIL"] = f }));
cases.Add(("missing_library", "library", new() { ["BDV_BACKEND"] = "auto", ["BDV_WGPU_LIB"] = "/nonexistent/libwgpu_native.dylib" }));
foreach (var (name, stage, env) in cases)
{
    var r = Run(name, env);
    var un = Lines(r.Output, "[webgpu] unavailable (");
    var d = Cmp(T("gl.png"), T(name + ".png"));
    bool oneLine = un.Length == 1 && un[0].StartsWith($"[webgpu] unavailable ({stage}:", StringComparison.Ordinal) && un[0].EndsWith("running on OpenGL", StringComparison.Ordinal);
    bool onGl = Gate.Has(r.Output, "GL_RENDERER") && Lines(r.Output, "[webgpu] WebGPU (").Length == 0;
    bool quiet = Lines(r.Output, "[wgpu]").Length == 0 && !Gate.Has(r.Output, "Unhandled exception");
    Gate.Check($"fallback: {name.Replace('_', ' ')} → GL, GL's picture", r.Ok && oneLine && onGl && quiet && d.peak == 0,
               $"{(un.FirstOrDefault() ?? "no \"[webgpu] unavailable\" line")}{(un.Length > 1 ? $" (+{un.Length - 1} more)" : "")}; exit {r.ExitCode}; peak delta vs GL {d.peak}{(quiet ? "" : "; extra wgpu output")}");
}

// a platform without any wgpu-native binary: GL without a word
var nob = Run("nobinary", new Dictionary<string, string?> { ["BDV_BACKEND"] = "auto", ["BDV_WEBGPU_FORCE_FAIL"] = "nobinary" });
Gate.Check("no wgpu binary for the platform → GL silently", nob.Ok && !Gate.Has(nob.Output, "[webgpu]") && Lines(nob.Output, "[wgpu]").Length == 0
                                                         && Gate.Has(nob.Output, "GL_RENDERER") && Cmp(T("gl.png"), T("nobinary.png")).peak == 0,
           Gate.Has(nob.Output, "[webgpu]") ? Lines(nob.Output, "[webgpu]").FirstOrDefault() ?? "" : "no [webgpu] line, GL's picture");

// ── explicit WebGPU never falls back; GL never probes ──
var loud = Run("explicit", new Dictionary<string, string?> { ["BDV_BACKEND"] = "webgpu", ["BDV_WEBGPU_FORCE_FAIL"] = "device" });
Gate.Check("explicit WebGPU fails loudly (no fallback)", !loud.Ok && Gate.Has(loud.Output, "WebGPU unavailable (device:") && !Gate.Has(loud.Output, "GL_RENDERER"),
           $"exit {loud.ExitCode}: {Gate.Text(loud.Output, @"(WebGPU unavailable \([^\n]*)") ?? "no error"}");
var noProbe = Run("gl_noprobe", new Dictionary<string, string?> { ["BDV_BACKEND"] = "gl", ["BDV_WEBGPU_FORCE_FAIL"] = "library", ["BDV_WGPU_LIB"] = "/nonexistent/libwgpu_native.dylib" });
var noProbeArg = Run("gl_flag", new Dictionary<string, string?> { ["BDV_BACKEND"] = "auto", ["BDV_WEBGPU_FORCE_FAIL"] = "library" }, "--gl");
Gate.Check("--gl / BDV_BACKEND=gl: no probe", noProbe.Ok && noProbeArg.Ok && !Gate.Has(noProbe.Output, "[webgpu]") && !Gate.Has(noProbeArg.Output, "[webgpu]")
                                            && Cmp(T("gl.png"), T("gl_noprobe.png")).peak == 0 && Cmp(T("gl.png"), T("gl_flag.png")).peak == 0,
           "no [webgpu] line with BDV_BACKEND=gl or --gl, even with the library missing; GL's picture");
var dflt = Run("default", new Dictionary<string, string?>());
string dfltBackend = Lines(dflt.Output, "[webgpu] WebGPU (").Length == 1 ? "webgpu" : Gate.Has(dflt.Output, "GL_RENDERER") ? "gl" : "?";
// [wave 4] the flip: no setting = GraphicsBackend.Auto = WebGPU on this machine (the gate itself pins GL for everything else)
Gate.Check("no backend setting → WebGPU (the default)", dflt.Ok && dfltBackend == "webgpu" && Lines(dflt.Output, "[webgpu] unavailable").Length == 0,
           $"no --gl / --webgpu / BDV_BACKEND → {dfltBackend}");

// ── the live host (hosted runs decide the backend the same way) ──
var hostedResults = new List<(string name, bool ok, string detail)>();
var live = BuildLive();
if (live == null) Gate.Check("live host builds", false, "dotnet build tools/Live failed");
else
{
    foreach (var (name, force, want) in new[] { ("hosted fallback (device)", "device", "gl"), ("hosted automatic → WebGPU", (string?)null, "webgpu") })
        hostedResults.Add(Hosted(live, name, force, want));
    foreach (var h in hostedResults) Gate.Check(h.name, h.ok, h.detail);
}

return Gate.Report("FALLBACK PASS — automatic start: WebGPU when it can, else GL with one line and GL's picture", "FALLBACK FAIL");

string? BuildLive()
{
    var b = Gate.Exec("dotnet", ["build", Path.Combine(Gate.Root, "tools", "Live"), "-c", "Release", "-v", "q", "--nologo"], Gate.Root);
    return b.Ok ? Path.Combine(Gate.Root, "tools", "Live", "bin", "Release", "net10.0", "Live") : null;
}

(string, bool, string) Hosted(string live, string name, string? force, string want)
{
    string dir = Path.Combine(Gate.RunDir, "live_" + (force ?? "auto"));
    Directory.CreateDirectory(dir);
    string sk = Path.Combine(dir, "fallback_live.cs");
    File.WriteAllText(sk, $$"""
        #:project {{Path.Combine(Gate.Root, "src", "BdvEngine", "BdvEngine.csproj")}}
        #:project {{Path.Combine(Gate.Root, "src", "BdvEngine.Editor", "BdvEngine.Editor.csproj")}}
        using BdvEngine;
        using System.Numerics;
        Sketch.Run(w =>
        {
            w.Camera.Perspective(50); w.Camera.Position = new Vector3(0, 0, 4); w.Camera.LookAt(Vector3.Zero);
            w.Environment.Sky = new Vector3(0.1f, 0.1f, 0.12f);
            w.Add(Primitives.Cube()).Scale(2f).Material(Materials.Unlit(new Color(220, 40, 40)));
        });
        """);
    int port = FreePort();
    var log = new List<string>();
    var psi = new ProcessStartInfo(live) { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = dir };
    foreach (var a in new[] { sk, "--offscreen", "--port", port.ToString() }) psi.ArgumentList.Add(a);
    psi.Environment["BDV_BACKEND"] = "auto";
    psi.Environment.Remove("BDV_GATE_BACKEND");
    if (force != null) psi.Environment["BDV_WEBGPU_FORCE_FAIL"] = force; else psi.Environment.Remove("BDV_WEBGPU_FORCE_FAIL");
    var host = LiveGuard.Start(psi, "live host", maxSeconds: 600);   // [wyrdmark-kernel] bounded
    host.OutputDataReceived += (_, e) => { if (e.Data != null) lock (log) log.Add(e.Data); };
    host.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (log) log.Add(e.Data); };
    host.BeginOutputReadLine(); host.BeginErrorReadLine();
    var http = new HttpClient { Timeout = TimeSpan.FromSeconds(240) };
    JsonObject Get(string q) => JsonNode.Parse(http.GetStringAsync($"http://127.0.0.1:{port}{q}").GetAwaiter().GetResult())!.AsObject();
    try
    {
        var sw = Stopwatch.StartNew();
        while (true)
        {
            try { if (Get("/status")["build"] != null) break; } catch { }
            if (host.HasExited || sw.Elapsed.TotalSeconds > 180) return (name, false, "host did not come up: " + string.Join(" | ", log.TakeLast(5)));
            Thread.Sleep(200);
        }
        string png = Path.Combine(dir, "shot.png");
        var j = Get($"/shot?out={Uri.EscapeDataString(png)}&frames=6&size=320x180&arg=--nostats");
        string backend = j["backend"]?.GetValue<string>() ?? "?";
        // the shot's own run (each hosted run is a fresh engine that decides its backend, and says so once)
        string[] un = (j["console"] as JsonArray)?.Select(l => l!.GetValue<string>()).Where(l => l.Contains("[webgpu] unavailable (")).ToArray() ?? [];
        var c = File.Exists(png) ? GateImage.Load(png)[160, 90] : default;
        bool red = File.Exists(png) && c.R > 150 && c.G < 90;
        bool ok = j["ok"]?.GetValue<bool>() == true && red && backend == want && (want == "gl" ? un.Length == 1 && un[0].Contains($"({force}:") : un.Length == 0);
        return (name, ok, $"run backend {backend}, {un.Length} unavailable line(s){(un.Length > 0 ? ": " + un[0].Trim() : "")}, centre rgb({c.R},{c.G},{c.B})");
    }
    catch (Exception e) { return (name, false, e.Message + " | " + string.Join(" | ", log.TakeLast(5))); }
    finally
    {
        try { http.GetStringAsync($"http://127.0.0.1:{port}/stop").Wait(10_000); } catch { }
        if (!host.WaitForExit(20_000)) { try { host.Kill(true); } catch { } }
    }
}

static int FreePort()
{
    var l = new TcpListener(System.Net.IPAddress.Loopback, 0);
    l.Start();
    int p = ((System.Net.IPEndPoint)l.LocalEndpoint).Port;
    l.Stop();
    return p;
}
