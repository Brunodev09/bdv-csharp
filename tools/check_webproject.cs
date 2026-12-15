#:project GateKit/GateKit.csproj
// Web project gate (docs/PROJECTS.md "Web games", docs/EDITOR.md "Web games in the editor").
//
//   dotnet run tools/check_webproject.cs                 (from the repo root; headless, no window; GL)
//   dotnet run tools/check_webproject.cs -- --webgpu     (the same on WebGPU)
//
// A scratch copy of the web fixture tools/tsnet/tests/web/hello (three.js scene + DOM menu) is imported as an engine project
// with tools/bdv import (the game folder must stay untouched), built with dotnet build, and opened in a headless editor host
// from its Project Manager over HTTP. Then: the three bridge lists the page's scene; a pick through the page's camera hits the
// box; the Inspector's data says where it was created (src/main.ts, the line of `new THREE.Mesh`); a transform edit and a
// gizmo drag apply and undo; a material edit, Reset, Copy as code; the Elements view finds and edits a HUD element (undoable);
// saving a .ts of the scratch game reloads the page (the new constant shows, the selection comes back by path) and the
// save → first-frame time is reported. A scratch editor home (BDV_EDITOR_HOME): nothing of the user's is touched.
using System.Diagnostics;
using System.Globalization;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using GateKit;

Gate.TimeoutSeconds = 1200;
var root = Gate.Root;
var tmp = Path.Combine(Path.GetTempPath(), $"bdv-webproject-gate-{Environment.ProcessId}");
Directory.CreateDirectory(tmp);
string S(JsonNode? n) => n?.ToString() ?? "";
double D(JsonNode? n) => n == null ? double.NaN : double.Parse(n.ToString(), CultureInfo.InvariantCulture);

(int Code, string Out) Run(string file, string args, string? cwd = null, int timeoutS = 900)
{
    var psi = new ProcessStartInfo(file, args) { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = cwd ?? root };
    var p = Process.Start(psi)!;
    var o = p.StandardOutput.ReadToEndAsync(); var e = p.StandardError.ReadToEndAsync();
    if (!p.WaitForExit(timeoutS * 1000)) { try { p.Kill(true); } catch { } return (-1, "timeout"); }
    return (p.ExitCode, o.Result + e.Result);
}

Console.WriteLine($"web project gate ({Gate.Backend}) — building tools/Live (Release)");
var lb = Run("dotnet", $"build \"{Path.Combine(root, "tools", "Live")}\" -c Release -v q --nologo");
if (lb.Code != 0) { Console.Error.WriteLine(lb.Out); return 1; }
var live = Path.Combine(root, "tools", "Live", "bin", "Release", "net10.0", "Live");

// ── the scratch game (a copy: the gate edits it) and its import ──
var game = Path.Combine(tmp, "hello-game");
foreach (var f in Directory.GetFiles(Path.Combine(root, "tools/tsnet/tests/web/hello"), "*", SearchOption.AllDirectories))
{
    var rel = Path.GetRelativePath(Path.Combine(root, "tools/tsnet/tests/web/hello"), f);
    if (rel.StartsWith("cs" + Path.DirectorySeparatorChar)) continue;   // (the fixture's expected C#: not part of the game)
    var dst = Path.Combine(game, rel);
    Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
    File.Copy(f, dst);
}
// a Vite project needs three's typings: the fixture has none of its own, so the scratch game gets a tsconfig and the
// node_modules of one of the TypeScript games in ~/Desktop/Work/bdv-architect (like check_tsnet_web, which runs those games)
var gamesRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Desktop", "Work", "bdv-architect");
var modules = new[] { "dive-or-die", "cult-lamb", "rocket-shop", "delvehold", "netherreign", "darker-below", "nova-roma" }
    .Select(g => Path.Combine(gamesRoot, g, "node_modules")).FirstOrDefault(d => Directory.Exists(Path.Combine(d, "three")) && Directory.Exists(Path.Combine(d, "@types", "three")));
if (modules == null) { Console.WriteLine("SKIP: no TypeScript game with node_modules/three + @types/three in ~/Desktop/Work/bdv-architect (needed for three's typings)"); return 0; }
Directory.CreateSymbolicLink(Path.Combine(game, "node_modules"), modules);
File.WriteAllText(Path.Combine(game, "tsconfig.json"), """
    {
      "compilerOptions": {
        "target": "ES2022", "useDefineForClassFields": true, "lib": ["ES2022", "DOM", "DOM.Iterable"], "module": "ESNext",
        "skipLibCheck": true, "moduleResolution": "bundler", "isolatedModules": true, "moduleDetection": "force", "noEmit": true, "strict": true
      },
      "include": ["src"]
    }
    """);
var gameFiles = Directory.GetFiles(game, "*", SearchOption.TopDirectoryOnly).Concat(Directory.GetFiles(Path.Combine(game, "src"), "*", SearchOption.AllDirectories))
    .Select(f => (f, File.GetLastWriteTimeUtc(f))).ToList();
var projects = Path.Combine(tmp, "projects");
var imp = Run(Path.Combine(root, "tools", "bdv"), $"import \"{game}\" --into \"{projects}\" --name HelloWeb --args \"--gate 1\"");
var proj = Path.Combine(projects, "HelloWeb");
var pj = File.Exists(Path.Combine(proj, "project.json")) ? JsonNode.Parse(File.ReadAllText(Path.Combine(proj, "project.json")))!.AsObject() : null;
Gate.Check("tools/bdv import makes a web project", imp.Code == 0 && pj != null && S(pj["kind"]) == "web" && S(pj["game"]) == game && S(pj["entry"]) == "src/main.ts"
           && File.Exists(Path.Combine(proj, "HelloWeb.csproj")), imp.Code == 0 ? $"{proj}: kind {S(pj?["kind"])}, game {S(pj?["game"])}, entry {S(pj?["entry"])}" : imp.Out.Trim());
bool untouched = Directory.GetFiles(game, "*", SearchOption.TopDirectoryOnly).Length + Directory.GetFiles(Path.Combine(game, "src"), "*", SearchOption.AllDirectories).Length == gameFiles.Count
                 && gameFiles.All(x => File.GetLastWriteTimeUtc(x.f) == x.Item2);
Gate.Check("the game's folder is not written to", untouched, untouched ? $"{gameFiles.Count} files as they were" : "the import changed the game folder");
var bad = Run(Path.Combine(root, "tools", "bdv"), $"import \"{tmp}\" --into \"{projects}\"");
Gate.Check("a folder that is not a web game is refused", bad.Code != 0 && bad.Out.Contains("index.html"), bad.Out.Trim().Split('\n').LastOrDefault() ?? "");

// ── dotnet build (tsnet through BdvWebGame.targets, then C#) ──
var sw = Stopwatch.StartNew();
var db = Run("dotnet", "build -v q --nologo", proj, 1200);
var webmain = Path.Combine(proj, "obj", "tsnet-web", "__webmain.cs");
Gate.Check("dotnet build compiles the web project", db.Code == 0 && File.Exists(webmain) && File.Exists(Path.Combine(proj, "bin", "Debug", "net10.0", "HelloWeb.dll")),
    db.Code == 0 ? $"{sw.Elapsed.TotalSeconds:0} s, {Directory.GetFiles(Path.Combine(proj, "obj", "tsnet-web"), "*.cs").Length} generated files" : string.Join("\n", db.Out.Split('\n').Where(l => l.Contains("error")).Take(8)));
var shot = Path.Combine(tmp, "dotnet-run.png");
var dr = !File.Exists(Path.Combine(proj, "bin/Debug/net10.0/HelloWeb.dll")) ? (Code: 1, Out: "not built") : Run("dotnet", $"bin/Debug/net10.0/HelloWeb.dll --shot \"{shot}\" --frames 40 --size 800x500 --offscreen --nostats", proj, 300);
Gate.Check("dotnet run plays it (the page renders)", dr.Code == 0 && File.Exists(shot) && new FileInfo(shot).Length > 5000, dr.Code == 0 ? $"{new FileInfo(shot).Length / 1024} KB shot" : dr.Out.Trim().Split('\n').TakeLast(4).Aggregate((a, b) => a + " | " + b));

// ── the editor host: Project Manager → open it ──
int port = FreePort();
var log = new List<string>();
var psi = new ProcessStartInfo(live) { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = root };
psi.Environment["BDV_EDITOR_HOME"] = Path.Combine(tmp, "home");
foreach (var a in new[] { "--editor", "--offscreen", "--size", "1400x900", "--port", port.ToString() }) psi.ArgumentList.Add(a);
var host = Process.Start(psi)!;
host.OutputDataReceived += (_, e) => { if (e.Data != null) lock (log) log.Add(e.Data); };
host.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (log) log.Add(e.Data); };
host.BeginOutputReadLine(); host.BeginErrorReadLine();
var http = new HttpClient { Timeout = TimeSpan.FromSeconds(300) };
string Esc(string s) => Uri.EscapeDataString(s);
double Bright(string png) { try { return GateImage.Load(png).MeanBrightness(); } catch { return 0; } }
JsonObject Get(string q) => JsonNode.Parse(http.GetStringAsync($"http://127.0.0.1:{port}{q}").GetAwaiter().GetResult())!.AsObject();
JsonObject E(string q) => Get("/editor/" + q);
JsonObject? Until(Func<JsonObject?> probe, double seconds)
{
    var w = Stopwatch.StartNew();
    while (w.Elapsed.TotalSeconds < seconds)
    {
        try { if (probe() is { } r) return r; } catch { }
        Thread.Sleep(300);
    }
    return null;
}
int exit = 1;
try
{
    var st0 = Until(() => { var s = Get("/status"); return s["run"]?["loaded"]?.GetValue<bool>() == true ? s : null; }, 90);
    Gate.Check("the editor starts on its Project Manager", st0 != null && S(st0["kind"]) == "none", $"kind {S(st0?["kind"])}");
    E($"projects/scan?add={Esc(projects)}");
    var listed = Until(() => (E("projects")["projects"] as JsonArray)?.FirstOrDefault(p => S(p!["path"]) == proj) is JsonObject p ? p : null, 30);
    Gate.Check("the Project Manager lists it as a web game", listed != null && S(listed["kind"]) == "web" && S(listed["gameDir"]) == game && S(listed["args"]) == "--gate 1",
        listed != null ? $"kind {S(listed["kind"])}, args '{S(listed["args"])}', game {S(listed["gameDir"])}" : "not listed");
    sw.Restart();
    E($"projects/open?path={Esc(proj)}&args={Esc("--gate 1")}");
    var st1 = Until(() =>
    {
        var s = Get("/status");
        return S(s["kind"]) == "web" && s["run"]?["idle"]?.GetValue<bool>() == false && s["run"]?["loaded"]?.GetValue<bool>() == true && (s["run"]?["frames"]?.GetValue<int>() ?? 0) > 5 ? s : null;
    }, 600);
    Gate.Check("it opens in the editor (tsnet + Roslyn in the host)", st1 != null, st1 != null ? $"{sw.Elapsed.TotalSeconds:0.0} s to the first frames; build {S(st1["build"]?["ms"])} ms" : "never ran");
    if (st1 == null) throw new Exception("the web project did not open");
    if (Gate.IsWebGpu) { bool wg; lock (log) wg = log.Any(l => l.Contains("hosted (headless device")); Gate.Check("runs on WebGPU (hosted)", wg, wg ? "hosted WebGPU" : "no hosted WebGPU line"); }

    // ── the three bridge ──
    var scenes = Until(() => E("three/scenes") is var j && (j["scenes"] as JsonArray)?.Count > 0 ? j : null, 30);
    var sc = scenes?["scenes"]?[0];
    Gate.Check("the Scene panel lists the page's three.js scene", sc != null && D(sc["objects"]) >= 4 && (sc["cameras"] as JsonArray)?.Count == 1 && S(sc["targets"]).Contains("screen"),
        sc != null ? $"{S(sc["label"])}: {S(sc["objects"])} objects, camera {S(sc["cameras"]?[0]?["type"])}, to {S(sc["targets"])}" : "no scene");
    var tree = E("three/tree?depth=1");
    var nodes = (tree["nodes"] as JsonArray)!.Select(n => S(n!["path"]) + ":" + S(n!["type"])).ToList();
    Gate.Check("the tree has the box, the ground and the lights", nodes.Contains("Scene/Mesh:Mesh") && nodes.Contains("Scene/Mesh#1:Mesh") && nodes.Any(n => n.EndsWith(":DirectionalLight")),
        string.Join(", ", nodes.Take(8)));
    int boxLine = Array.FindIndex(File.ReadAllLines(Path.Combine(game, "src", "main.ts")), l => l.Contains("new THREE.Mesh(new THREE.BoxGeometry")) + 1;
    var insp = E("three/inspect?path=Scene/Mesh");
    var screen = insp["screen"] as JsonArray;
    var site = insp["site"];
    Gate.Check("Created at: the line that built the box", S(site?["file"]).EndsWith("src/main.ts") && D(site?["line"]) == boxLine,
        $"{S(site?["where"])} ({S(site?["chain"]?[0])})");
    Gate.Check("the material's creation site too", S(insp["materials"]?[0]?["site"]?["where"]) == $"src/main.ts:{boxLine}", S(insp["materials"]?[0]?["site"]?["where"]));
    var pick = screen != null ? E($"three/pick?x={D(screen[0]):0.#}&y={D(screen[1]):0.#}") : null;
    Gate.Check("a pick through the page's camera hits the box", S(pick?["hit"]?["path"]) == "Scene/Mesh", $"at {screen?.ToJsonString()}: {S(pick?["hit"]?["path"])} ({S(pick?["distance"])} away)");
    var sel = screen != null ? E($"three/select?x={D(screen[0]):0.#}&y={D(screen[1]):0.#}&exact=1") : null;
    Gate.Check("a viewport click selects it", S(sel?["selected"]?["path"]) == "Scene/Mesh" && S(E("state")["inspecting"]).EndsWith(".Mesh"), S(sel?["selected"]?["path"]));
    var shots = Path.Combine(tmp, "shots");
    Directory.CreateDirectory(shots);
    E($"screenshot?what=editor&out={Esc(Path.Combine(shots, "selected.png"))}");

    // edit a transform + undo
    double y0 = D(E("three/get?member=position")["value"]?[1]);
    var set = E("three/set?member=position.y&value=1.5");
    double y1 = D(E("three/get?member=position")["value"]?[1]);
    E("undo");
    double y2 = D(E("three/get?member=position")["value"]?[1]);
    Gate.Check("a transform edit applies and undoes", Math.Abs(y0 - 0.6) < 1e-9 && Math.Abs(y1 - 1.5) < 1e-9 && Math.Abs(y2 - 0.6) < 1e-9, $"y {y0} → {y1} → undo {y2}");
    // paused, the viewport keeps showing the page's last picture (the page draws only in its own frames)
    E($"screenshot?what=viewport&out={Esc(Path.Combine(shots, "playing.png"))}");
    E("pause");
    Thread.Sleep(400);
    E($"screenshot?what=viewport&out={Esc(Path.Combine(shots, "paused.png"))}");
    double bPlay = Bright(Path.Combine(shots, "playing.png")), bPause = Bright(Path.Combine(shots, "paused.png"));
    Gate.Check("paused, the viewport keeps the page's last picture", bPlay > 8 && bPause > 0.6 * bPlay, $"mean brightness {bPlay:0.#} playing → {bPause:0.#} paused");
    // gizmo drag through the page camera + undo
    var gz = E("three/gizmo?mode=translate&handle=x&dx=80&dy=0");
    double x1 = D(E("three/get?member=position")["value"]?[0]);
    E("undo");
    double x2 = D(E("three/get?member=position")["value"]?[0]);
    Gate.Check("a gizmo drag moves it along x, undo puts it back", gz["moved"]?.GetValue<bool>() == true && x1 > 0.05 && Math.Abs(x2) < 1e-9, $"x {x1:0.###} → undo {x2}");
    E("play");
    // material edit, Reset, Copy as code
    E("three/set?member=material.color&value=%2300ff00");
    E("three/set?member=material.roughness&value=0.2");
    var code = S(E("three/code")["code"]);
    var mcol = S(E("three/get?member=material.color")["value"]);
    var rs = E("three/reset");
    var mcol2 = S(E("three/get?member=material.color")["value"]);
    var rough2 = D(E("three/get?member=material.roughness")["value"]);
    Gate.Check("material edits, Copy as code, Reset", mcol == "#00ff00" && code.Contains(".color.set('#00ff00')") && code.Contains("roughness = 0.2") && mcol2 == "#c95a30" && Math.Abs(rough2 - 0.55) < 1e-9,
        $"color {mcol} → reset {mcol2}, roughness reset {rough2}; code: {code.Split('\n').Skip(2).FirstOrDefault()}");
    // a light
    var dl = (tree["nodes"] as JsonArray)!.First(n => S(n!["type"]) == "DirectionalLight")!;
    var li = E($"three/inspect?path={Esc(S(dl["path"]))}");
    Gate.Check("a light inspects (intensity, colour)", Math.Abs(D(li["light"]?["intensity"]) - 2.2) < 1e-6 && S(li["light"]?["color"]) == "#ffffff", $"intensity {S(li["light"]?["intensity"])}, color {S(li["light"]?["color"])}");
    E("three/select?path=Scene/Mesh");

    // ── the Elements view ──
    var el = E("elements/select?selector=%23status");
    var ei = E("elements/inspect?props=color,font-style");
    string elText = S(ei["text"]), col0 = S(ei["computed"]?["color"]);
    E("elements/style?name=color&value=rgb(255,%200,%200)");
    var col1 = S(E("elements/inspect?props=color")["computed"]?["color"]);
    E("undo");
    var col2 = S(E("elements/inspect?props=color")["computed"]?["color"]);
    Gate.Check("Elements: a HUD element, a style edit, undo", elText.Contains("Ready when you are") && col1 == "rgb(255, 0, 0)" && col2 == col0 && col0.Length > 0,
        $"#status '{elText}', color {col0} → {col1} → undo {col2}");
    var ep = E("elements/select?x=120&y=70");
    Gate.Check("Elements: pick by x,y finds the menu", S(ep["selector"]).Length > 0 && (S(ep["element"]).Contains("menu") || S(ep["selector"]).Contains("menu") || S(ep["selector"]).Contains("h1")), $"{S(ep["selector"])}");

    // ── hot reload: save a .ts of the scratch game ──
    var main = Path.Combine(game, "src", "main.ts");
    var text = File.ReadAllText(main);
    if (!text.Contains("box.position.y = 0.6;")) throw new Exception("the fixture changed: no `box.position.y = 0.6;`");
    var run0 = (int)D(Get("/status")["run"]?["id"]);
    File.WriteAllText(main, text.Replace("box.position.y = 0.6;", "box.position.y = 0.95;"));
    sw.Restart();
    var st2 = Until(() =>
    {
        var s = Get("/status");
        return (int)D(s["run"]?["id"]) > run0 && s["run"]?["loaded"]?.GetValue<bool>() == true && (s["run"]?["frames"]?.GetValue<int>() ?? 0) > 5 ? s : null;
    }, 300);
    double yr = st2 != null ? D(E("three/get?path=Scene/Mesh&member=position")["value"]?[1]) : double.NaN;
    var rl = (st2?["reloads"] as JsonArray)?.LastOrDefault();
    Gate.Check("saving a .ts reloads the page with the change", st2 != null && Math.Abs(yr - 0.95) < 1e-9,
        st2 != null ? $"box y {yr}; save → first frame {S(rl?["saveToFrameMs"])} ms (tsnet {S(rl?["tsnetMs"])}, Roslyn {S(rl?["roslynMs"])}, load {S(rl?["loadMs"])})" : "no new run");
    var back = Until(() => S(E("state")["inspecting"]).EndsWith(".Mesh") && S(E("three/inspect")["path"]) == "Scene/Mesh" ? new JsonObject() : null, 30);
    Gate.Check("the selection comes back by path", back != null, back != null ? "Scene/Mesh selected again" : $"inspecting {S(E("state")["inspecting"])}");
    // a compile error keeps the last good build running, its line in the build errors
    File.WriteAllText(main, File.ReadAllText(main).Replace("console.log('module evaluated', location.search);", "console.log('module evaluated', location.search);\neval('1 + 1');"));
    var bErr = Until(() => Get("/status")["build"] is JsonObject b && b["ok"]?.GetValue<bool>() == false ? b : null, 300);
    Gate.Check("a tsnet error: the last good build keeps running", bErr != null && S(bErr["errors"]).Contains("main.ts") && Get("/status")["run"]?["loaded"]?.GetValue<bool>() == true,
        S(bErr?["errors"]?[0]));
    File.WriteAllText(main, File.ReadAllText(main).Replace("\neval('1 + 1');", ""));
    var bOk = Until(() => Get("/status")["build"] is JsonObject b && b["ok"]?.GetValue<bool>() == true ? b : null, 300);
    Gate.Check("fixing it builds again", bOk != null, bOk != null ? $"build {S(bOk["id"])}" : "still failing");

    exit = Gate.Report("WEB PROJECT GATE PASS", "WEB PROJECT GATE FAIL");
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
    for (int p = 5395; p < 5490; p++)
    {
        try { var l = new TcpListener(System.Net.IPAddress.Loopback, p); l.Start(); l.Stop(); return p; } catch { }
    }
    return 5499;
}
