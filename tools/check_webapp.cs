#:project GateKit/GateKit.csproj
// Web app host gate (BdvEngine.Web.WebApp + TsnetRunner --web): a compiled web page runs like in a browser.
//
//   dotnet run tools/check_webapp.cs
//
// The fixture is tools/tsnet/tests/web/hello: index.html (Google Fonts link, inline style), src/main.ts (three.js scene +
// DOM menu + timers + listeners) and cs/ — the C# tsnet should make of main.ts (until the compiler emits it). Each run
// goes through the runner's --web mode headless (--offscreen --size 1600x900 --shot), and checks:
//   page load (title, styles, fonts report), the event loop (timer at 250 ms, rAF timestamps = frame time under
//   --fixed-dt, deterministic pictures), the app-created WebGL canvas in the DOM (3D + DOM overlay in the shot; the DOM
//   surface path = the engine's window copy, pixel for pixel), real input (--input: clicks on a button and on the canvas,
//   wheel, keys reach the page's listeners), location.search from app args minus engine flags / --query / BDV_QUERY,
//   uncaught errors (timer, promise, module script) reported with TS file:line and the page keeps running (exit 1),
//   window.close() exits cleanly, WebApp.ResolveUrl / ModuleUrl / QueryFromArgs.
using System.Diagnostics;
using GateKit;

string root = Gate.Root;
string fixture = Path.Combine(root, "tools/tsnet/tests/web/hello");
string runner = Path.Combine(root, "tools/tsnet/runner/bin/Release/net10.0/TsnetRunner.dll");
string tmp = Path.Combine(Path.GetTempPath(), "bdv_check_webapp_" + Environment.ProcessId);
Directory.CreateDirectory(tmp);

(int Code, string Out) Run(string exe, IEnumerable<string> args, string? cwd = null, Dictionary<string, string>? env = null, int timeoutS = 180)
{
    var psi = new ProcessStartInfo(exe) { WorkingDirectory = cwd ?? root, RedirectStandardOutput = true, RedirectStandardError = true };
    foreach (var a in args) psi.ArgumentList.Add(a);
    if (env != null) foreach (var (k, v) in env) psi.Environment[k] = v;
    using var p = Process.Start(psi)!;
    var o = p.StandardOutput.ReadToEndAsync();
    var e = p.StandardError.ReadToEndAsync();
    if (!p.WaitForExit(timeoutS * 1000)) { try { p.Kill(true); } catch { } return (-1, "TIMEOUT\n" + o.Result + e.Result); }
    return (p.ExitCode, o.Result + e.Result);
}

Console.WriteLine("web app host gate");
var (bc, bo) = Run("dotnet", new[] { "build", "tools/tsnet/runner/TsnetRunner.csproj", "-c", "Release", "-nologo", "-v", "q" }, timeoutS: 900);
Gate.Check("runner builds", bc == 0, bc == 0 ? "TsnetRunner + BdvEngine" : bo.Split('\n').FirstOrDefault(l => l.Contains(" error ")) ?? "build failed");
if (bc != 0) return Gate.Report("WEBAPP PASS", "WEBAPP FAIL");

(int Code, string Out) Page(string programDir, string webDir, string[] runnerArgs, string[] appArgs, Dictionary<string, string>? env = null)
    => Run("dotnet", new[] { runner, programDir, "--web", webDir }.Concat(runnerArgs).Append("--").Concat(appArgs), env: env);
string[] Shot(string png, int frames = 40, bool fixedDt = true)
    => new[] { "--shot", png, "--frames", frames.ToString(), "--size", "1600x900", "--offscreen", "--nostats" }.Concat(fixedDt ? new[] { "--fixed-dt", "0.016667" } : Array.Empty<string>()).ToArray();
string cs = Path.Combine(fixture, "cs");

// ── 1. page + event loop + canvas + input ──
var a = Path.Combine(tmp, "a.png");
var (c1, o1) = Page(cs, fixture, Array.Empty<string>(),
    new[] { "--quick", "1", "--seed", "7" }.Concat(Shot(a)).Concat(new[] { "--input", "5:click #start; 8:click #start; 10:click 1000 600; 12:move 900 500; 13:wheel 1; 15:key Space" }).ToArray());
Gate.Check("page runs", c1 == 0 && File.Exists(a), $"exit {c1}{(File.Exists(a) ? ", shot saved" : ", no shot")}");
if (c1 != 0 || !File.Exists(a)) foreach (var l in o1.Split('\n').Take(30)) Gate.Info(l);
Gate.Check("location.search = app args - engine flags", Gate.Has(o1, "module evaluated ?quick=1&seed=7\n"), Gate.Text(o1, @"(module evaluated[^\n]*)") ?? "no log");
Gate.Check("fonts mapped, one line per family", Gate.Has(o1, "[web] font 'Cinzel' 600,700 →") && Gate.Has(o1, "[web] font 'Lora' 400,600,400i →"),
    string.Join(" | ", o1.Split('\n').Where(l => l.StartsWith("[web] font")).Select(l => l[6..Math.Min(l.Length, 60)])));
Gate.Check("setTimeout(250) at performance.now 250", Gate.Has(o1, "timeout fired at 250\n"), Gate.Text(o1, @"(timeout fired at \d+)") ?? "never fired");
Gate.Check("rAF timestamp = frame time", Gate.Has(o1, "frame 30 at 500.0 ms"), Gate.Text(o1, @"(frame 30 at [\d.]+ ms)") ?? "no frame 30");
Gate.Check("click on a DOM button", Gate.Has(o1, "start clicked 1") && Gate.Has(o1, "start clicked 2"), Gate.Text(o1, @"(start clicked \d)") ?? "no click");
Gate.Check("pointerdown on the WebGL canvas", Gate.Has(o1, "canvas pointerdown 1000,600 #1"), Gate.Text(o1, @"(canvas pointerdown [^\n]*)") ?? "none");
Gate.Check("wheel on the canvas, key on window", Gate.Has(o1, "canvas wheel down") && Gate.Has(o1, "keydown  \n"), (Gate.Has(o1, "canvas wheel") ? "wheel " : "no wheel ") + (Gate.Has(o1, "keydown") ? "key" : "no key"));
Gate.Check("Space stopped the spin (input order)", Gate.Has(o1, "box.rotation.y 0.3000"), Gate.Text(o1, @"box\.rotation\.y ([\d.]+)") ?? "?");
if (File.Exists(a))
{
    var img = GateImage.Load(a);
    var box = img[800, 470]; var sky = img[1400, 150]; var panel = img[300, 260]; var btn = img[100, 160];
    Gate.Check("3D in the shot (box, sky)", box.R > 120 && box.G < 90 && sky.B > sky.R && sky.B > 35 && sky.B < 70, $"box {box} sky {sky}");
    Gate.Check("DOM over the 3D (panel, button)", panel.R < 50 && panel.B < 55 && btn.R > 90 && btn.G < 40, $"panel {panel} button {btn}");
}

// ── 2. determinism + the DOM surface = the window copy ──
var a2 = Path.Combine(tmp, "a2.png");
Page(cs, fixture, Array.Empty<string>(), new[] { "--quick", "1", "--seed", "7" }.Concat(Shot(a2)).Concat(new[] { "--input", "5:click #start; 8:click #start; 10:click 1000 600; 12:move 900 500; 13:wheel 1; 15:key Space" }).ToArray());
if (File.Exists(a) && File.Exists(a2))
    Gate.Check("--fixed-dt runs identical", GateImage.CountDiffering(GateImage.Load(a), GateImage.Load(a2)) == 0, $"{GateImage.CountDiffering(GateImage.Load(a), GateImage.Load(a2))} px differ");
// a copy of the page without a page background: once with the canvas in the DOM (DOM paints the drawing buffer), once
// without (the engine's window copy under the page)
var fx = Path.Combine(tmp, "fx");
CopyDir(fixture, fx);
File.WriteAllText(Path.Combine(fx, "index.html"), File.ReadAllText(Path.Combine(fx, "index.html")).Replace("background: #0b0810; ", ""));
var s1 = Path.Combine(tmp, "surface.png"); var s2 = Path.Combine(tmp, "legacy.png");
Page(Path.Combine(fx, "cs"), fx, Array.Empty<string>(), Shot(s1));
File.WriteAllText(Path.Combine(fx, "cs", "main.cs"), File.ReadAllText(Path.Combine(fx, "cs", "main.cs")).Replace("app.appendChild((HTMLCanvasElement)renderer.domElement);", ";"));
var (_, ol) = Page(Path.Combine(fx, "cs"), fx, Array.Empty<string>(), Shot(s2));
if (File.Exists(s1) && File.Exists(s2))
{
    int diff = GateImage.CountDiffering(GateImage.Load(s1), GateImage.Load(s2));
    Gate.Check("DOM canvas = engine window copy", diff == 0, $"{diff} px differ (1600x900)");
}
else Gate.Check("DOM canvas = engine window copy", false, "missing shots");
Gate.Check("detached canvas warned", Gate.Has(ol, "is not in the document"), Gate.Has(ol, "is not in the document") ? "yes" : "no warning");

// ── 3. errors keep the page running ──
var (c3, o3) = Page(cs, fixture, Array.Empty<string>(), new[] { "--throw", "1", "--reject", "1" }.Concat(Shot(Path.Combine(tmp, "e.png"), 30)).ToArray());
Gate.Check("timer exception reported with TS line", Gate.Has(o3, "Uncaught Error: boom from a timer") && Gate.Has(o3, "src/main.ts:line 74"), Gate.Text(o3, @"(Uncaught Error: boom from a timer)") ?? "not reported");
Gate.Check("unhandled rejection reported", Gate.Has(o3, "Uncaught (in promise) Error: boom from a promise"), Gate.Text(o3, @"(Uncaught \(in promise\)[^\n]*)") ?? "not reported");
Gate.Check("page keeps running, exit 1", Gate.Has(o3, "frame 30 at") && Gate.Has(o3, "[capture] saved") && c3 == 1, $"exit {c3}");
var (c3b, o3b) = Page(cs, fixture, Array.Empty<string>(), Shot(Path.Combine(tmp, "l.png"), 12).Concat(new[] { "--input", "5:click #options; 7:click #start" }).ToArray());
Gate.Check("listener exception reported, page goes on", Gate.Has(o3b, "Uncaught Error: options are not implemented") && Gate.Has(o3b, "src/main.ts:line 44")
    && !Gate.Has(o3b, "EventTarget.Invoke") && Gate.Has(o3b, "start clicked 1") && c3b == 1, $"exit {c3b}{(Gate.Has(o3b, "EventTarget.Invoke") ? ", host frames not trimmed" : "")}");
var (c4, o4) = Page(cs, fixture, new[] { "--query", "entrythrow=1&x=2" }, Shot(Path.Combine(tmp, "m.png"), 10));
Gate.Check("module script exception reported", Gate.Has(o4, "Uncaught Error: boom from the module script") && Gate.Has(o4, "src/main.ts:line 90") && Gate.Has(o4, "[capture] saved") && c4 == 1,
    $"exit {c4}, search {Gate.Text(o4, @"module evaluated ([^\n]*)") ?? "?"}");
Gate.Check("--query verbatim", Gate.Has(o4, "module evaluated ?entrythrow=1&x=2"), Gate.Text(o4, @"(module evaluated[^\n]*)") ?? "?");
var (_, o5) = Page(cs, fixture, Array.Empty<string>(), Shot(Path.Combine(tmp, "q.png"), 3), new() { ["BDV_QUERY"] = "from=env&n=2" });
Gate.Check("BDV_QUERY verbatim", Gate.Has(o5, "module evaluated ?from=env&n=2"), Gate.Text(o5, @"(module evaluated[^\n]*)") ?? "?");

// ── 4. clean exit without --shot ──
var sw = Stopwatch.StartNew();
var (c6, o6) = Page(cs, fixture, Array.Empty<string>(), new[] { "--close", "1", "--size", "800x600", "--offscreen", "--nostats", "--fixed-dt", "0.016667" });
Gate.Check("window.close() ends the app", c6 == 0 && Gate.Has(o6, "timeout fired"), $"exit {c6} in {sw.Elapsed.TotalSeconds:F1} s");

// ── 5. URL / query helpers (a tiny program as the module script) ──
var api = Path.Combine(tmp, "api");
Directory.CreateDirectory(api);
File.WriteAllText(Path.Combine(api, "__program.cs"), """
    namespace ApiProbe;
    public static class __Program
    {
        public static void Init()
        {
            string P(string u) { var r = BdvEngine.Web.WebApp.ResolveUrl(u); var d = BdvEngine.Web.WebApp.ProjectDir; return r.StartsWith(d) ? "<root>" + r[d.Length..] : r; }
            System.Console.WriteLine("R1 " + P("/src/style.css"));
            System.Console.WriteLine("R2 " + P("src/../src/style.css?v=3#x"));
            System.Console.WriteLine("R3 " + P(BdvEngine.Web.WebApp.ModuleUrl("src/main.ts")));
            System.Console.WriteLine("R4 " + P("assets/missing.png"));
            System.Console.WriteLine("R5 " + P("data:image/png;base64,AAAA"));
            System.Console.WriteLine("M1 " + BdvEngine.Web.WebApp.ModuleUrl("src/audio/bank.ts") + " " + BdvEngine.Dom.DOM.location.href);
            System.Console.WriteLine("Q1 " + BdvEngine.Web.WebApp.QueryFromArgs(new[] { "--quick", "1", "--shot", "a.png", "--nostats", "--fixed-dt", "0.016", "--debug", "--seed=7" }));
            System.Console.WriteLine("Q2 " + BdvEngine.Web.WebApp.QueryFromArgs(new[] { "--query", "a=1&b=2", "--quick", "1" }));
            System.Console.WriteLine("T " + BdvEngine.Dom.DOM.document.title + " | " + BdvEngine.Web.WebApp.EntryScript);
        }
    }
    """);
var (_, o7) = Page(api, fixture, Array.Empty<string>(), Shot(Path.Combine(tmp, "api.png"), 2));
bool urls = Gate.Has(o7, "R1 <root>/src/style.css") && Gate.Has(o7, "R2 <root>/src/style.css") && Gate.Has(o7, "R3 <root>/src/main.ts")
         && Gate.Has(o7, "R4 <root>/assets/missing.png") && Gate.Has(o7, "R5 data:image/png;base64,AAAA");
Gate.Check("ResolveUrl (Vite rules)", urls, urls ? "page paths, origin URLs, query/hash, data:" : string.Join(" | ", o7.Split('\n').Where(l => l.StartsWith('R'))));
Gate.Check("ModuleUrl / location.href same origin", Gate.Has(o7, "M1 http://localhost/src/audio/bank.ts http://localhost/"), Gate.Text(o7, @"(M1 [^\n]*)") ?? "?");
Gate.Check("QueryFromArgs", Gate.Has(o7, "Q1 ?quick=1&debug=1&seed=7") && Gate.Has(o7, "Q2 ?a=1&b=2"), (Gate.Text(o7, @"(Q1 [^\n]*)") ?? "?") + " " + (Gate.Text(o7, @"(Q2 [^\n]*)") ?? "?"));
Gate.Check("title + module script recorded", Gate.Has(o7, "T Hello Web | /src/main.ts"), Gate.Text(o7, @"(T [^\n]*)") ?? "?");

try { Directory.Delete(tmp, true); } catch { }
return Gate.Report("WEBAPP PASS", "WEBAPP FAIL");

static void CopyDir(string from, string to)
{
    foreach (var d in Directory.GetDirectories(from, "*", SearchOption.AllDirectories)) Directory.CreateDirectory(d.Replace(from, to));
    Directory.CreateDirectory(to);
    foreach (var f in Directory.GetFiles(from, "*", SearchOption.AllDirectories)) File.Copy(f, f.Replace(from, to), true);
}
