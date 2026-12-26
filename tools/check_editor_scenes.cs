#:project GateKit/GateKit.csproj
// Game Scenes gate (docs/EDITOR.md "Game scenes"): the editor on a Phaser-style game, a copy of tools/EditorSceneRig,
// driven over HTTP as an agent would drive it.
//   state   the running stack, fields, timers, listeners; pause, resume, restart, launch, stop; a scene that throws
//   code    what each scene's code does (which scenes it starts, what it hears, loads and times), at the right lines
//   write   an object moved, scaled or lit differently in the inspector changes its .At(…), .Scale(…) or argument in
//           the code; a new object is written into Create(); each is proved by the reload and undone by one undo
//   new     a scene made from the template compiles and can be the one the game starts at
//   memory  a reload lets the run before it go
//
//   dotnet run tools/check_editor_scenes.cs [-- --window] [--keep DIR]      (--window: watch it; --keep: screenshots)
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using GateKit;

Gate.TimeoutSeconds = 900;
bool window = args.Contains("--window");
int keepAt = Array.IndexOf(args, "--keep");
string? keep = keepAt >= 0 && keepAt + 1 < args.Length ? args[keepAt + 1] : null;
if (keep != null)
    Directory.CreateDirectory(keep);

string game = CopyRig();
string yardPath = Path.Combine(game, "YardScene.cs");

string live = BuildHost();
int port = FreePort();
int runsKept = 0;   // runs the host still found in memory after a reload
var host = StartHost();
var http = new HttpClient { Timeout = TimeSpan.FromSeconds(200) };
int exit = 1;
try
{
    Gate.Check("a game of scenes opens in the editor", WaitTicks(30, 240), $"port {port}");
    CheckState();
    CheckCode();
    CheckWriteBack();
    CheckNewObject();
    CheckNewScene();
    Picture("end");
    Thread.Sleep(3000);   // the host looks half a second after a reload
    Gate.Check("a reload lets the run before it go", runsKept == 0, $"{runsKept} kept");
}
catch (Exception problem)
{
    Gate.Check("the gate ran to its end", false, problem.Message);
}
finally
{
    if (!host.HasExited)
        host.Kill(entireProcessTree: true);
    Directory.Delete(game, recursive: true);
    exit = Gate.Report("EDITOR SCENES PASS", "EDITOR SCENES FAIL");
}
return exit;

// ── what runs ────────────────────────────────────────────────────────────

void CheckState()
{
    var scenes = List();
    string states = string.Join(" ", scenes.Select(pair => $"{pair.Key}:{pair.Value}"));
    bool stack = StateOf("YardScene") == "active" && StateOf("HudScene") == "active" && StateOf("PauseScene") == "idle";
    Gate.Check("the scene stack, resting scenes included", stack && scenes.Count == 3, states);

    var yard = Detail("YardScene");
    var timer = First(yard["timers"]);
    bool timed = Text(timer["calls"]) == "YardScene.DropCrate" && Number(timer["interval"]) == 1.5;
    bool held = Field(yard, "_crates") != null && Text(yard["objects"]?.ToJsonString()).Contains("pillar");
    Gate.Check("a scene's private fields, objects and timers", timed && held, $"_crates {Field(yard, "_crates")}");
    var heard = First(Detail("HudScene")["listeners"]);
    Gate.Check("a scene's listeners", Text(heard["data"]) == "CrateDropped", Text(heard["event"]));

    // a scene that pauses another by its own code: launched from the editor, it does what it does in the game
    Editor("scenes/act?scene=PauseScene&do=launch");
    int before = Crates();
    Thread.Sleep(2500);
    bool frozen = StateOf("YardScene") == "paused" && Crates() == before;
    Editor("scenes/act?scene=YardScene&do=resume");
    Editor("scenes/act?scene=PauseScene&do=stop");
    bool back = StateOf("YardScene") == "active" && StateOf("PauseScene") == "stopped";
    Gate.Check("launch the pause scene, then resume", frozen && back, $"frozen {frozen}, back {back}");

    Editor("scenes/set?scene=YardScene&field=_crates&value=20");
    Editor("scenes/timer?scene=YardScene&index=0&do=fire");
    int crates = Crates();
    Gate.Check("set a field, fire a timer", crates is 21 or 22, $"20 → {crates}");
    var sent = Editor("scenes/send?scene=HudScene&event=CrateDropped&data=" + Escape("{\"total\": 99}"));
    Gate.Check("send an event with data", Text(sent["data"]).Contains("99"), Text(sent["data"]) + Text(sent["error"]));

    Editor("scenes/act?scene=YardScene&do=restart");
    var order = List().Keys.Take(2).ToArray();
    bool restarted = Crates() <= 1 && order is ["HudScene", "YardScene"];
    Gate.Check("restart keeps the scene's place in the stack", restarted,
        $"{Crates()} crates, {string.Join(" over ", order)}");

    int run = Run();
    string brokenPath = Path.Combine(game, "BrokenScene.cs");
    File.WriteAllText(brokenPath, """
        using BdvEngine;

        namespace EditorSceneRig;

        public sealed class BrokenScene : GameScene
        {
            public override void Create() => throw new InvalidOperationException("no level 7");
        }
        """);
    WaitReload(run);
    var broken = Editor("scenes/act?scene=BrokenScene&do=launch");
    bool told = Text(broken["error"]).Contains("no level 7") && Text(broken["error"]).Contains("BrokenScene");
    bool alive = StateOf("BrokenScene") == "stopped" && StateOf("YardScene") == "active" && WaitTicks(10, 20);
    Gate.Check("a scene that throws is stopped and reported", told && alive, Text(broken["error"]));
    run = Run();
    File.Delete(brokenPath);
    WaitReload(run);
}

// ── what the code says ───────────────────────────────────────────────────

void CheckCode()
{
    var read = Editor("scenes/code");
    var yard = SceneCode(read, "YardScene");
    var goes = Calls(yard, "scene").Select(call
        => $"{Text(call["method"])}:{Text(call["call"])}:{Text(call["target"])}").ToList();
    bool flow = goes.Contains("Create:Launch:HudScene") && goes.Contains("Update:Launch:PauseScene")
        && goes.Contains("Update:Start:YardScene");
    Gate.Check("where a scene leads", flow, string.Join(" ", goes));
    bool sends = Calls(yard, "send").Any(call => Text(call["target"]) == "CrateDropped");
    bool hears = Calls(SceneCode(read, "HudScene"), "listen").Any(call => Text(call["target"]) == "CrateDropped");
    bool timed = Calls(yard, "timer").Any(call
        => Text(call["target"]) == "DropCrate" && Text(call["detail"]) == "1.5f");
    bool adds = Calls(yard, "add").Any(call => Text(call["target"]) == "pillar" && Text(call["call"]) == "Box");
    Gate.Check("events, timers and objects in the code", sends && hears && timed && adds,
        $"sends {sends}, hears {hears}, timer {timed}, adds {adds}");
    var launch = Calls(yard, "scene").First(call => Text(call["target"]) == "PauseScene");
    string line = File.ReadAllLines(Text(launch["file"]))[(int)Number(launch["line"]) - 1].Trim();
    Gate.Check("each at its line", line.Contains("Launch<PauseScene>"), line);
}

// ── inspector edits into the scene's code ────────────────────────────────

void CheckWriteBack()
{
    string before = File.ReadAllText(yardPath);
    // twice started: the same lines have made everything twice, and still each line stands for one object
    Editor("scenes/act?scene=YardScene&do=restart");
    Set("scene:YardScene/pillar", "Transform.Position.X", "2.25");
    Set("scene:YardScene/ground", "Transform.Scale", "[2,1,2]");
    Set("scene:YardScene/cap", "Transform.Scale", "[1.5,1.5,1.5]");
    Set("scene:YardScene/pillar/lamp", "LightComponent.Intensity", "9");
    Set("scene:YardScene/post", "Transform.Position.Y", "0.75");
    var pending = Editor("edits/list");
    var hows = Items(pending["edits"])
        .Select(edit => (Edit: edit, Trace: edit["trace"]))
        .Select(item => $"{Text(item.Edit["member"])} → {Text(item.Edit["to"])}: "
            + Text(item.Trace?["how"]) + Text(item.Trace?["why"]));
    Gate.Info(string.Join("\n       ", hows));
    var post = Items(pending["edits"]).First(edit => Text(edit["node"]).Contains("/post"));
    bool shared = Text(post["to"]) == "override" && Number(post["siteCount"]) == 3;
    Gate.Check("one of three a loop makes is not written into the loop", shared,
        $"{post["to"]}, {post["siteCount"]} per line");
    Editor($"edits/choose?i={post["i"]}&to=skip");
    Editor("scenes/show?scene=YardScene");
    Picture("edits");
    int run = Run();
    Editor("edits/save?mode=auto");
    bool reloaded = WaitReload(run);
    string after = File.ReadAllText(yardPath);
    bool moved = after.Contains("\"pillar\").At(2.25f, 1.5f, 0)");
    bool scaled = after.Contains("\"ground\").Scale(2, 1, 2)");
    bool uniform = after.Contains("\"cap\").Scale(1.5f).At(0, 3.6f, 0)");
    bool lit = after.Contains("intensity: 9f");
    Gate.Check("a moved object changes its .At(…)", moved, LineWith(after, "\"pillar\""));
    Gate.Check("a scale the code did not set is added", scaled && uniform, LineWith(after, "\"cap\""));
    Gate.Check("a light's argument in Add.Light(…)", lit, LineWith(after, "LightType.Point"));
    Thread.Sleep(1500);
    var results = Items(Editor("edits/verify")["results"]).ToList();
    bool proved = reloaded && results.Count >= 4 && results.All(result => Text(result["ok"]) == "true");
    Gate.Check("the reload gives the edited values", proved, $"{results.Count} checked");
    run = Run();
    Editor("undo");
    WaitReload(run);
    Gate.Check("one undo puts the file back", File.ReadAllText(yardPath) == before, "");
}

void CheckNewObject()
{
    string before = File.ReadAllText(yardPath);
    var preview = Editor("scenes/add?scene=YardScene&kind=box&name=chest&at=3,0,2&preview=1");
    bool only = File.ReadAllText(yardPath) == before;
    Gate.Check("a preview writes nothing", only, Added(preview));
    int run = Run();
    var written = Editor("scenes/add?scene=YardScene&kind=box&name=chest&at=3,0,2");
    bool reloaded = WaitReload(run);
    string text = Added(written);
    bool exists = Text(Detail("YardScene")["objects"]?.ToJsonString()).Contains("chest");
    Gate.Check("a new object is written into Create()", reloaded && exists, text + Text(written["error"]));
    Thread.Sleep(800);
    string selected = Text(Editor("state")["selection"]);
    Gate.Check("and selected after the reload", selected.Contains("/chest"), selected);
    Picture("chest");
    run = Run();
    Editor("undo");
    WaitReload(run);
    Gate.Check("undo takes it out again", File.ReadAllText(yardPath) == before, "");
    // PauseScene has no Preload yet: loading the model's file makes one
    var model = Editor("scenes/add?scene=PauseScene&kind=model&name=coach&asset=models/coach.glb&at=0,0,0&preview=1");
    string code = Added(model);
    bool loads = code.Contains("override void Preload()")
        && code.Contains("Load.Model(\"coach\", \"models/coach.glb\")");
    Gate.Check("a file to load gets its Preload", loads && code.Contains("Add.Model("), code.Replace("\n", " "));
}

void CheckNewScene()
{
    int run = Run();
    var made = Editor("new?kind=gamescene&name=BonusScene");
    WaitReload(run);
    Gate.Check("a scene from the template compiles", StateOf("BonusScene") == "idle", Text(made["file"])
        + Text(made["error"]));
    Editor("scenes/startat?scene=BonusScene");
    run = Run();
    Editor("reload");
    WaitReload(run);
    bool there = StateOf("BonusScene") == "active" && StateOf("YardScene") == "idle";
    Gate.Check("the game starts at it after a reload", there, $"BonusScene {StateOf("BonusScene")}");
    Picture("bonus");
    Editor("scenes/startat");
    run = Run();
    File.Delete(Path.Combine(game, "BonusScene.cs"));
    WaitReload(run);
    Gate.Check("and as before once that is off", StateOf("YardScene") == "active", $"YardScene {StateOf("YardScene")}");
}

// ── helpers ──────────────────────────────────────────────────────────────

JsonObject Get(string path) => JsonNode.Parse(http.GetStringAsync($"http://127.0.0.1:{port}{path}").Result)!.AsObject();

JsonObject Editor(string command) => Get("/editor/" + command);

void Set(string path, string member, string value)
{
    var answer = Editor($"set?path={Escape(path)}&member={Escape(member)}&value={Escape(value)}");
    if (Text(answer["ok"]) != "true")
        Gate.Info($"set {path} {member}: {answer["error"]}");
}

JsonObject Detail(string scene) => Editor("scenes/detail?scene=" + scene);

Dictionary<string, string> List()
    => Items(Editor("scenes")["scenes"]).ToDictionary(scene => Text(scene["name"]), scene => Text(scene["state"]));

string StateOf(string scene) => List().GetValueOrDefault(scene) ?? "missing";

int Crates() => int.Parse(Field(Detail("YardScene"), "_crates") ?? "-1");

string? Field(JsonObject detail, string name)
    => Items(detail["fields"]).FirstOrDefault(field => Text(field["name"]) == name)?["value"]?.ToString();

JsonObject SceneCode(JsonObject read, string name) => Items(read["scenes"]).First(scene => Text(scene["name"]) == name);

IEnumerable<JsonObject> Calls(JsonObject scene, string kind)
    => Items(scene["calls"]).Where(call => Text(call["kind"]) == kind);

IEnumerable<JsonObject> Items(JsonNode? list) => (list as JsonArray ?? new JsonArray()).OfType<JsonObject>();

JsonObject First(JsonNode? list) => Items(list).FirstOrDefault() ?? new JsonObject();

string Text(JsonNode? node) => node?.ToString() ?? "";

double Number(JsonNode? node)
    => double.TryParse(Text(node), System.Globalization.CultureInfo.InvariantCulture, out double value) ? value
        : double.NaN;

string Escape(string text) => Uri.EscapeDataString(text);

string Added(JsonObject answer)
    => string.Join(" | ", (First(answer["changes"])["added"] as JsonArray ?? new JsonArray()).Select(Text));

string LineWith(string text, string part)
    => text.Split('\n').FirstOrDefault(line => line.Contains(part))?.Trim() ?? "(none)";

int Run()
{
    var status = Get("/status");
    return int.Parse(Text(status["run"]?["id"] ?? status["runs"] ?? status["runId"] ?? "0"));
}

bool WaitTicks(int ticks, int seconds)
{
    var clock = Stopwatch.StartNew();
    while (clock.Elapsed.TotalSeconds < seconds)
    {
        try
        {
            var state = Editor("state");
            if (Text(state["ok"]) == "true" && Number(state["ticks"]) > ticks)
                return true;
        }
        catch (Exception)
        {
            // not up yet, or between two runs
        }
        Thread.Sleep(250);
    }
    return false;
}

// false at once when the code written does not compile
bool WaitReload(int run)
{
    var clock = Stopwatch.StartNew();
    while (clock.Elapsed.TotalSeconds < 40)
    {
        try
        {
            if (Run() > run && WaitTicks(20, 40))
                return true;
            bool failed = clock.Elapsed.TotalSeconds > 2 && Text(Get("/status")["build"]?["ok"]) == "false";
            if (failed)
                return false;
        }
        catch (Exception)
        {
            // between two runs
        }
        Thread.Sleep(250);
    }
    return false;
}

void Picture(string name)
{
    if (keep != null)
        Editor("screenshot?what=editor&out=" + Escape(Path.Combine(keep, name + ".png")));
}

// a copy with the engine's projects named by their full paths, so the check can write into it
static string CopyRig()
{
    string rig = Path.Combine(Gate.Root, "tools", "EditorSceneRig");
    string copy = Path.Combine(Path.GetTempPath(), $"bdv-scene-gate-{Environment.ProcessId}", "EditorSceneRig");
    Directory.CreateDirectory(copy);
    foreach (string file in Directory.GetFiles(rig, "*.cs"))
        File.Copy(file, Path.Combine(copy, Path.GetFileName(file)));
    string project = File.ReadAllText(Path.Combine(rig, "EditorSceneRig.csproj"));
    string engine = Path.Combine(Gate.Root, "src");
    File.WriteAllText(Path.Combine(copy, "EditorSceneRig.csproj"), project.Replace(@"..\..\src", engine));
    return copy;
}

static int FreePort()
{
    var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    int free = ((IPEndPoint)listener.LocalEndpoint).Port;
    listener.Stop();
    return free;
}

static string BuildHost()
{
    string project = Path.Combine(Gate.Root, "tools", "Live");
    var build = Process.Start(new ProcessStartInfo("dotnet", $"build \"{project}\" -c Release -v q --nologo")
    {
        RedirectStandardOutput = true,
    })!;
    string output = build.StandardOutput.ReadToEnd();
    build.WaitForExit();
    if (build.ExitCode != 0)
        throw new InvalidOperationException(output);
    return Path.Combine(project, "bin", "Release", "net10.0", "Live");
}

Process StartHost()
{
    var start = new ProcessStartInfo(live)
    {
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        WorkingDirectory = Gate.Root,
    };
    start.Environment["BDV_EDITOR_HOME"] = Gate.TempFile("editor-home");
    var arguments = new List<string> { game, "--editor", "--size", "1600x1000", "--port", port.ToString() };
    if (!window)
        arguments.Add("--offscreen");
    foreach (string argument in arguments)
        start.ArgumentList.Add(argument);
    var started = LiveGuard.Start(start, "editor host", maxSeconds: 800);
    started.OutputDataReceived += (_, line) => Echo(line.Data);
    started.ErrorDataReceived += (_, line) => Echo(line.Data);
    started.BeginOutputReadLine();
    started.BeginErrorReadLine();
    return started;
}

void Echo(string? line)
{
    if (line != null && line.Contains("load context is still referenced"))
        Interlocked.Increment(ref runsKept);
    if (line != null && (line.Contains("error") || line.Contains("[editor]") || line.Contains("Exception")))
        Console.WriteLine("  host: " + line);
}
