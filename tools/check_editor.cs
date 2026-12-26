#:project GateKit/GateKit.csproj
// Editor gate (BdvEngine/Editor, tools/bdv-editor; AGENTS.md "Editor", docs/EDITOR.md).
//
//   dotnet run tools/check_editor.cs            (from the repo root; headless editor host; the input part opens a window briefly)
//
// Starts a headless editor host on Netherreign (--quick --seed 7) and drives the editor over HTTP exactly like an
// agent would: node count, select by path, pick in the viewport, inspect a villager (creation site in the game's own
// sources), set a material colour and undo it, a gizmo drag and its undo, step frames while paused, copy-context
// markdown, an editor screenshot that is not blank, a hot reload after touching a source file that keeps the
// selection — then switches the same host to NovaRoma and DarkerBelow and checks their worlds render in the viewport,
// each game's editor extension (Game panel lists / commands), and finally the standard project Starter: edit mode,
// export override → save → revert round trip (byte-identical file), a data resource, a signal connected over the
// API, an input action, an instance dropped at a point, multi-select + group gizmo, copy/paste, box select, shading,
// and Play → Stop restoring the edited scene. Starter's files are restored at the end. Then the editor's keyboard input
// (sketches/editor_input_test.cs: Ctrl/Cmd shortcuts, typing, F1; opens a window for a few seconds). Last, the consoles of
// graceful engine gaps (docs/TSNET.md §12) on the tsnet web fixture tools/tsnet/tests/web/gaps: the editor Console's Gaps
// category (`tsnet run … --editor --status-port`: each gap site once at its .ts line, hit counts, outcomes, links, Clear)
// and the F12 overlay console of a plain run (scripted `--input "10:key F12"` opens it; closed again, the frame is
// pixel-identical to a run that never opened it).
//
//   dotnet run tools/check_editor.cs -- --console-only   (just that last part: ~1 min, no editor host; needs Node ≥ 22.18)
//
// [editor-save] Then the code editor, inspector write-back and overrides on a code-first fixture written into the temp folder
// (SaveChecks below): typing with completion, signature help, live errors, undo, comment, find/replace, Ctrl+S → hot reload,
// tabs across the reload, external changes, the close prompt; an inspector edit traced to its literal → diff → saved → the
// reload proves it → Ctrl+Z restores the file; a light's initializer; a static tunable's declaration; one post of a loop →
// an override → reload → robust to unrelated nodes → a plain `dotnet run` applies it → revert → orphans. Also: a Netherreign edit is pending for Ctrl+S and undo drops it; a
// Starter play edit kept in the scene with Ctrl+S.
//
//   dotnet run tools/check_editor.cs -- --save-only      (just that part: ~3–4 min)
using System.Diagnostics;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using GateKit;

Gate.TimeoutSeconds = 1800;
var root = Gate.Root;
var tmp = Path.Combine(Path.GetTempPath(), $"bdv-editor-gate-{Environment.ProcessId}");
Directory.CreateDirectory(tmp);

if (args.Contains("--console-only"))
{
    try { ConsoleChecks(); }
    catch (Exception e) { Console.Error.WriteLine($"gate error: {e}"); Gate.Check("consoles part ran", false, e.Message); }
    Gate.Info($"screenshots in {tmp}");
    return Gate.Report("EDITOR GATE PASS", "EDITOR GATE FAIL");
}

Console.WriteLine("editor gate — building tools/Live (Release)");
var build = Process.Start(new ProcessStartInfo("dotnet", $"build \"{Path.Combine(root, "tools", "Live")}\" -c Release -v q --nologo") { RedirectStandardOutput = true, RedirectStandardError = true })!;
var bo = build.StandardOutput.ReadToEndAsync(); var be = build.StandardError.ReadToEndAsync();
build.WaitForExit();
if (build.ExitCode != 0) { Console.Error.WriteLine(bo.Result + be.Result); return 1; }
var live = Path.Combine(root, "tools", "Live", "bin", "Release", "net10.0", "Live");

int port = FreePort();
var log = new List<string>();
var psi = new ProcessStartInfo(live) { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = root };
psi.Environment["BDV_EDITOR_HOME"] = Path.Combine(tmp, "home");   // fresh layout / state: the gate never reads the user's
bool saveOnly = args.Contains("--save-only");   // [editor-save]
foreach (var a in saveOnly ? new[] { "src/Examples/Starter", "--editor", "--offscreen", "--size", "1600x1000", "--port", port.ToString() }
                           : new[] { "src/Examples/Netherreign", "--editor", "--offscreen", "--size", "1600x1000", "--port", port.ToString(), "--", "--quick", "--seed", "7" })
    psi.ArgumentList.Add(a);
var host = LiveGuard.Start(psi, "editor host", maxSeconds: 1500);   // [wyrdmark-kernel] bounded: footprint ceiling, deadline, dies with the gate
host.OutputDataReceived += (_, e) => { if (e.Data != null) lock (log) log.Add(e.Data); };
host.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (log) log.Add(e.Data); };
host.BeginOutputReadLine(); host.BeginErrorReadLine();
var http = new HttpClient { Timeout = TimeSpan.FromSeconds(Gate.TimeoutSeconds) };
string Esc(string s) => Uri.EscapeDataString(s);
JsonObject Get(string q)
{
    var text = http.GetStringAsync($"http://127.0.0.1:{port}{q}").GetAwaiter().GetResult();
    return JsonNode.Parse(text)!.AsObject();
}
JsonObject E(string q) => Get("/editor/" + q);
bool Ok(JsonObject j) => j["ok"]?.GetValue<bool>() == true;
string S(JsonNode? n) => n?.ToString() ?? "";

int exit = 1;
try
{
    if (saveOnly)   // [editor-save]
    {
        var w0 = Stopwatch.StartNew();
        while (w0.Elapsed.TotalSeconds < 600) { try { if (Ok(E("state"))) break; } catch { } Thread.Sleep(1000); }
        SaveChecks(Get);
        Gate.Info($"screenshots in {tmp}");
        exit = Gate.Report("EDITOR GATE PASS", "EDITOR GATE FAIL");
        return exit;
    }
    // ── wait for the editor to come up and the world to be generated ──
    var sw = Stopwatch.StartNew();
    JsonObject? state = null;
    while (sw.Elapsed.TotalSeconds < 1500)
    {
        try { state = E("state"); if (Ok(state) && (state["nodes"]?.GetValue<int>() ?? 0) > 1000) break; } catch { }
        Thread.Sleep(2000);
    }
    var hostStatus = Get("/status");
    Gate.Info($"editor up after {sw.Elapsed.TotalSeconds:0} s (build {S(hostStatus["build"]?["ms"])} ms)");
    int nodes = state?["nodes"]?.GetValue<int>() ?? 0;
    Gate.Check("Netherreign opens in the editor", state != null && Ok(state) && S(state["model"]).Length > 0, $"camera {S(state?["camera"])}, viewport {S(state?["viewport"])}");
    Gate.Check("node count > 1000", nodes > 1000, $"{nodes:N0} nodes");

    // ── a villager: prefer one the game is drawing (it culls what its own camera can't see) ──
    var chars = E("tree?path=views/chars&depth=1&limit=500");
    var villagers = (chars["nodes"] as JsonArray ?? new JsonArray()).Select(n => n!.AsObject())
        .Where(n => S(n["name"]) == "villager").ToList();
    var villager = villagers.FirstOrDefault(n => n["visible"]?.GetValue<bool>() == true) ?? villagers.FirstOrDefault();
    string vpath = villager != null ? S(villager["path"]) : "";
    Gate.Check("tree finds villagers", villagers.Count > 0, $"{villagers.Count} villager nodes under views/chars");

    var sel = E($"select?path={Esc(vpath)}");
    Gate.Check("select by path", Ok(sel) && S(sel["selected"]) == vpath, S(sel["selected"]));

    // ── inspect: creation site in the game's own sources ──
    var ins = E($"inspect?path={Esc(vpath)}");
    var file = S(ins["creation"]?["file"]);
    var netherSrc = Path.Combine(root, "src", "Examples", "Netherreign");
    Gate.Check("inspect a villager", Ok(ins) && (ins["childCount"]?.GetValue<int>() ?? 0) > 0, $"{ins["childCount"]} children, {(ins["components"] as JsonArray)?.Count} components on the root");
    Gate.Check("creation site in Netherreign/…", file.StartsWith(netherSrc, StringComparison.Ordinal) && File.Exists(file), S(ins["creation"]?["describe"]));
    var src = E($"source?path={Esc(vpath)}&radius=3");
    Gate.Check("source around the creation line", Ok(src) && (src["lines"] as JsonArray)?.Count == 7, S((src["lines"] as JsonArray)?[3]).Trim());

    // ── pick: a character the game draws (skinned), framed by the editor camera, clicked in the middle of the
    //    viewport. Trees and the terrain are hidden first (undoably) so nothing else is under the cursor. ──
    E("pause");
    var allChars = (chars["nodes"] as JsonArray ?? new JsonArray()).Select(n => n!.AsObject()).ToList();
    var shown = allChars.Where(n => n["visible"]?.GetValue<bool>() == true).ToList();
    var target = shown.FirstOrDefault(n => S(n["name"]) == "villager") ?? shown.FirstOrDefault();
    string tpath = target != null ? S(target["path"]) : vpath;
    int hidden = 0;
    foreach (var occ in new[] { "views/NatureLayer", "terrain", "views/structures", "views/objects", "views/furniture-layer" })
        if (Ok(E($"set?path={Esc(occ)}&member=Visible&value=false"))) hidden++;
    // [wave 3] and the other characters: a herd member standing in front of the framed target was hit instead (the game
    // keeps running until the pause above, so who stands where depends on the machine's speed — 1 run in 3 on WebGPU)
    foreach (var other in shown)
        if (S(other["path"]) != tpath && Ok(E($"set?path={Esc(S(other["path"]))}&member=Visible&value=false"))) hidden++;
    E($"select?path={Esc(tpath)}");
    E("camera?mode=editor&pitch=-50&yaw=30");
    E($"select?path={Esc(tpath)}&frame=1");
    var vs = S(E("state")["viewport"]).Split('x');
    int vw = int.Parse(vs[0]), vh = int.Parse(vs[1]);
    Get("/editor/frames?n=2");
    E($"screenshot?what=viewport&out={Esc(Path.Combine(tmp, "pick.png"))}");
    var pick = E($"pick?x={vw / 2}&y={vh / 2}");
    var picked = S(pick["selected"]);
    Gate.Check("picking selects the entity", Ok(pick) && picked == tpath, $"clicked ({vw / 2},{vh / 2}) → {(picked.Length > 0 ? picked : "nothing")}");
    var pickExact = E($"pick?x={vw / 2}&y={vh / 2}&exact=1");
    var exact = S(pickExact["selected"]);
    Gate.Check("Ctrl+click picks the skinned mesh", Ok(pickExact) && exact.StartsWith(tpath + "/", StringComparison.Ordinal), exact);
    for (int i = 0; i < hidden; i++) E("undo");
    E("camera?mode=game");

    // ── material colour: set, check, undo ──
    var meshPath = (ins["children"] as JsonArray)?.Select(c => $"{vpath}/{S(c)}").FirstOrDefault(p => S(E($"get?path={Esc(p)}&member=material.Color")["value"]).StartsWith('#')) ?? "";
    var before = S(E($"get?path={Esc(meshPath)}&member=material.Color")["value"]);
    var set = E($"set?path={Esc(meshPath)}&member=material.Color&value={Esc("#FF2020")}");
    var mid = S(E($"get?path={Esc(meshPath)}&member=material.Color")["value"]);
    var undo = E("undo");
    var after = S(E($"get?path={Esc(meshPath)}&member=material.Color")["value"]);
    Gate.Check("set a material colour", Ok(set) && mid == "#FF2020FF", $"{meshPath}: {before} → {mid}");
    Gate.Check("undo restores it", Ok(undo) && after == before, $"→ {after} ({S(undo["undone"])})");
    // [editor-save] a code-first game: the edit waits for Ctrl+S (into the code or an override); undo drops it
    E($"set?path={Esc(meshPath)}&member=material.Color&value={Esc("#20FF20")}");
    int pending1 = (E("edits/list")["edits"] as JsonArray)?.Count ?? -1;
    bool dirty1c = E("state")["dirty"]?.GetValue<bool>() == true;
    E("undo");
    int pending0 = (E("edits/list")["edits"] as JsonArray)?.Count ?? -1;
    Gate.Check("code-first: an inspector edit is pending for Ctrl+S (dirty); undo drops it", pending1 == 1 && dirty1c && pending0 == 0 && E("state")["dirty"]?.GetValue<bool>() == false,
        $"pending {pending1} → {pending0}");

    // ── gizmo drag (translate along X) and undo ──
    E($"select?path={Esc(vpath)}");
    var g = E($"gizmo?path={Esc(vpath)}&mode=translate&handle=x&dx=120&dy=0");
    float x0 = g["before"]?["position"]?[0]?.GetValue<float>() ?? 0, x1 = g["after"]?["position"]?[0]?.GetValue<float>() ?? 0;
    var gu = E("undo");
    float x2 = E($"inspect?path={Esc(vpath)}")["transform"]?["position"]?[0]?.GetValue<float>() ?? 0;
    Gate.Check("translate gizmo drag", Ok(g) && MathF.Abs(x1 - x0) > 0.05f, $"x {x0:0.###} → {x1:0.###}");
    Gate.Check("gizmo undo", Ok(gu) && MathF.Abs(x2 - x0) < 1e-3f, $"→ {x2:0.###}");
    var gr = E($"gizmo?path={Esc(vpath)}&mode=rotate&handle=y&dx=260&dy=160&snap=1");
    E("undo");
    float Qd(JsonNode? a, JsonNode? b)   // angle between two quaternions, degrees
    {
        double dot = 0;
        for (int i = 0; i < 4; i++) dot += (a?[i]?.GetValue<double>() ?? 0) * (b?[i]?.GetValue<double>() ?? 0);
        return (float)(2 * Math.Acos(Math.Min(1, Math.Abs(dot))) * 180 / Math.PI);
    }
    float dAng = Qd(gr["before"]?["rotation"]?["quat"], gr["after"]?["rotation"]?["quat"]);
    bool snapped = dAng >= 14.9f && MathF.Abs(dAng / 15f - MathF.Round(dAng / 15f)) < 0.02f;
    Gate.Check("rotate gizmo drag (snapped)", Ok(gr) && snapped, $"turned {dAng:0.#}° about Y (15° steps)");
    E("gizmo?mode=translate&handle=center&dx=0&dy=0");   // back to the move tool (harmless click on the centre)

    // ── paused: step exactly N frames ──
    E("pause");
    long t0 = E("state")["ticks"]!.GetValue<long>();
    var st = E("step?n=5");
    long t1 = st["ticks"]!.GetValue<long>();
    Thread.Sleep(600);
    long t2 = E("state")["ticks"]!.GetValue<long>();
    Gate.Check("step frames while paused", t1 - t0 == 5 && t2 == t1, $"ticks {t0} → {t1} (step 5), {t2} after 0.6 s paused");
    E("play");

    // ── copy context for Claude ──
    E($"select?path={Esc(vpath)}");
    var ctx = S(E($"context?path={Esc(vpath)}")["markdown"]);
    Gate.Check("copy context (markdown)", ctx.Contains("### Created at", StringComparison.Ordinal) && ctx.Contains("```csharp", StringComparison.Ordinal),
        $"{ctx.Length:N0} chars, {ctx.Split('\n').Length} lines");

    // ── the game's editor extension: lists, a command, the entity linked to a view ──
    var ext = E("ext");
    var nx = (ext["extensions"] as JsonArray)?.FirstOrDefault()?.AsObject();
    var lists = (nx?["lists"] as JsonArray ?? new JsonArray()).Select(l => $"{S(l?["name"])} {S(l?["count"])}").ToList();
    Gate.Check("Netherreign editor extension", Ok(ext) && S(nx?["name"]) == "Netherreign" && lists.Count >= 5, string.Join(", ", lists.Take(6)));
    var vl = E("ext/list?ext=Netherreign&list=Villagers&limit=3");
    var stepCmd = E("ext/run?ext=Netherreign&cmd=Step%20hours&hours=1");
    Gate.Check("extension list + command", Ok(vl) && (vl["count"]?.GetValue<int>() ?? 0) > 0 && Ok(stepCmd) && S(stepCmd["message"]).StartsWith("now", StringComparison.Ordinal),
        $"{S(vl["count"])} villagers; step 1 h → {S(stepCmd["message"])}");
    var vlinks = E($"inspect?path={Esc(vpath)}")["links"] as JsonArray;
    Gate.Check("view → entity link ([Inspectable] + Inspectables.Link)", vlinks?.Any(l => S(l?["type"]) == "Netherreign.Character") == true,
        string.Join(", ", vlinks?.Select(l => S(l?["label"])) ?? Array.Empty<string>()));

    // ── screenshots ──
    E("camera?mode=game");
    Get("/editor/frames?n=3");
    var shotE = E($"screenshot?what=editor&out={Esc(Path.Combine(tmp, "editor.png"))}");
    var shotV = E($"screenshot?what=viewport&out={Esc(Path.Combine(tmp, "viewport.png"))}");
    double sdE = shotE["stddev"]?.GetValue<double>() ?? 0, sdV = shotV["stddev"]?.GetValue<double>() ?? 0;
    Gate.Check("editor screenshot is not trivial", Ok(shotE) && sdE > 12 && new FileInfo(S(shotE["path"])).Length > 50_000, $"{shotE["width"]}x{shotE["height"]}, luminance σ {sdE:0.0}");
    Gate.Check("viewport shows the game", Ok(shotV) && sdV > 8, $"{shotV["width"]}x{shotV["height"]}, σ {sdV:0.0}");

    // ── hot reload: touch a source file; the selection survives the restart ──
    E($"select?path={Esc(vpath)}");
    var runBefore = Get("/status")["run"]?["id"]?.GetValue<int>() ?? 0;
    var touched = Path.Combine(netherSrc, "Game", "MapCamera.cs");
    var oldStamp = File.GetLastWriteTimeUtc(touched);
    File.SetLastWriteTimeUtc(touched, DateTime.UtcNow);
    var rsw = Stopwatch.StartNew();
    int runAfter = runBefore;
    string selAfter = "";
    while (rsw.Elapsed.TotalSeconds < 600)
    {
        Thread.Sleep(1000);
        try
        {
            runAfter = Get("/status")["run"]?["id"]?.GetValue<int>() ?? runBefore;
            if (runAfter == runBefore) continue;
            var s2 = E("state");
            selAfter = S(s2["selection"]);
            if (selAfter == vpath) break;
        }
        catch { }
    }
    File.SetLastWriteTimeUtc(touched, oldStamp);   // leave the game's file as it was
    Gate.Check("hot reload after a touch", runAfter > runBefore, $"run {runBefore} → {runAfter} in {rsw.Elapsed.TotalSeconds:0.0} s");
    Gate.Check("reload keeps the selection", selAfter == vpath, selAfter.Length > 0 ? selAfter : "(none)");
    var shotR = E($"screenshot?what=editor&out={Esc(Path.Combine(tmp, "editor_after_reload.png"))}");
    Gate.Check("editor renders after reload", Ok(shotR) && (shotR["stddev"]?.GetValue<double>() ?? 0) > 12, $"σ {shotR["stddev"]}");

    // ── the other two games open and render ──
    foreach (var (game, gameArgs) in new[] { ("NovaRoma", "--quick --seed 1234"), ("DarkerBelow", "--quick crypts --seed 3") })
    {
        var gsw = Stopwatch.StartNew();
        var run = Get($"/run?target={Esc(Path.Combine(root, "src", "Examples", game))}&args={Esc(gameArgs)}&timeout=1500");
        bool up = false;
        JsonObject? gs = null;
        while (gsw.Elapsed.TotalSeconds < 900)
        {
            try { gs = E("state"); if (Ok(gs) && S(gs["project"]).EndsWith(game, StringComparison.Ordinal)) { up = true; break; } } catch { }
            Thread.Sleep(1500);
        }
        Get("/editor/frames?n=120");
        var shot = up ? E($"screenshot?what=viewport&out={Esc(Path.Combine(tmp, game + ".png"))}") : new JsonObject();
        double sd = shot["stddev"]?.GetValue<double>() ?? 0;
        Gate.Check($"{game} opens", up && Ok(run), up ? $"{S(gs!["nodes"])} nodes after {gsw.Elapsed.TotalSeconds:0} s" : S(run["error"]));
        Gate.Check($"{game} renders in the viewport", sd > 8, $"σ {sd:0.0}");
        if (up) E($"screenshot?what=editor&out={Esc(Path.Combine(tmp, game + "_editor.png"))}");
        var gx = (E("ext")["extensions"] as JsonArray)?.FirstOrDefault()?.AsObject();
        var listName = game == "NovaRoma" ? "Player" : "Monsters";
        int count = 0;
        for (int i = 0; i < 20 && count == 0; i++) { try { count = E($"ext/list?list={listName}&limit=1")["count"]?.GetValue<int>() ?? 0; } catch { } if (count == 0) Get("/editor/frames?n=30"); }
        Gate.Check($"{game} editor extension", gx != null && count > 0, $"{S(gx?["name"])}: {listName} {count}, {(gx?["commands"] as JsonArray)?.Count} commands");
    }

    // ── the standard project: Starter (Ember Grove) ──
    var starter = Path.Combine(root, "src", "Examples", "Starter");
    string[] kept = { "project.json", "scenes/main.scene.json", "resources/slime.res.json" };
    var originals = kept.ToDictionary(f => f, f => File.ReadAllText(Path.Combine(starter, f)));
    try { StarterChecks(); }
    finally { foreach (var (f, text) in originals) File.WriteAllText(Path.Combine(starter, f), text); }

    // ── [editor-save] the code editor, write-back, overrides (a code-first fixture in the temp folder) ──
    try { SaveChecks(Get); }
    catch (Exception e) { Gate.Check("code editor / write-back / overrides part ran", false, e.Message); }

    Gate.Info($"screenshots in {tmp}");
    // ── [wave 3] editor input (sketches/editor_input_test.cs, a window for ~2 s each): key events injected into the GLFW
    //    keyboard → Ctrl/Cmd shortcuts fire (ImGuiMod_* events), typing edits a field, F1 opens the editor (font atlas rebuild) ──
    foreach (var mode in new[] { "", "--f1" })
    {
        // (keys are injected into a real window: this one shows, for ~2 s)
        var env = new Dictionary<string, string?>(Gate.BackendEnvironment(Gate.Backend)) { ["BDV_EDITOR_HOME"] = Path.Combine(tmp, "home-input"), ["BDV_HIDDEN"] = "0" };
        string[] cmd = mode.Length > 0 ? ["run", "sketches/editor_input_test.cs", "--", mode] : ["run", "sketches/editor_input_test.cs"];
        var r = Gate.Exec("dotnet", cmd, root, env, 300);
        var lines = r.Output.Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith("ok ") || l.StartsWith("FAIL")).ToList();
        Gate.Check(mode.Length == 0 ? "editor keys: Ctrl/Cmd shortcuts, typing" : "editor keys: F1 opens the editor (+ fonts)",
                   r.Ok && r.Output.Contains("EDITOR INPUT PASS"),
                   lines.Count > 0 ? string.Join(" | ", lines.Select(l => System.Text.RegularExpressions.Regex.Replace(l, @"\s{2,}", " "))) : r.Output.Trim().Split('\n').LastOrDefault() ?? "");
    }

    // graceful engine gaps: the editor Console's Gaps category and the F12 overlay console (a tsnet web fixture)
    try { ConsoleChecks(); }
    catch (Exception e) { Gate.Check("consoles part ran", false, e.Message); }

    // [wave 3] a WebGPU run of this gate must really host its runs on WebGPU (BDV_BACKEND=webgpu reaches the hosted engine)
    if (Gate.IsWebGpu) { bool wg; lock (log) wg = log.Any(l => l.Contains("hosted (headless device")); Gate.Check("runs on WebGPU (hosted)", wg, wg ? "[webgpu] hosted runs (headless device)" : "no [webgpu] hosted line in the host log"); }
    exit = Gate.Report("EDITOR GATE PASS", "EDITOR GATE FAIL");

    void StarterChecks()
    {
        string Main() => File.ReadAllText(Path.Combine(starter, "scenes", "main.scene.json"));
        var mainBefore = Main();
        var ssw = Stopwatch.StartNew();
        var srun = Get($"/run?target={Esc(starter)}&timeout=600");
        JsonObject? ss = null;
        while (ssw.Elapsed.TotalSeconds < 300)
        {
            try { ss = E("state"); if (Ok(ss) && S(ss["project"]).EndsWith("Starter", StringComparison.Ordinal) && S(ss["mode"]) == "edit") break; } catch { }
            Thread.Sleep(1000);
        }
        Get("/editor/frames?n=5");
        var mode = E("mode");
        Gate.Check("Starter opens in edit mode (scripts off)", Ok(srun) && S(mode["mode"]) == "edit" && mode["scriptsActive"]?.GetValue<bool>() == false,
            $"{S(ss?["scene"])}, {S(ss?["nodes"])} nodes, model {S(ss?["model"])}");

        // export override → save → revert → save: the file comes back byte for byte
        const string slime = "Grove/Enemies/Slime1";
        var setE = E($"set?path={Esc(slime)}&member=Enemy.AggroRange&value=12");
        var ov = E($"overrides?path={Esc(slime)}");
        bool dirty1 = E("scene")["dirty"]?.GetValue<bool>() == true;
        Gate.Check("export edit = instance override, scene dirty", Ok(setE) && dirty1 && (ov["keys"] as JsonArray)?.Any(k => S(k) == "script.aggroRange") == true,
            $"keys {(ov["keys"] as JsonArray)?.ToJsonString()}");
        var save1 = E("save");
        var mainSaved = Main();
        bool clean1 = E("scene")["dirty"]?.GetValue<bool>() == false;
        Gate.Check("save writes only the override", Ok(save1) && clean1 && mainSaved.Contains("\"aggroRange\": 12", StringComparison.Ordinal)
            && mainSaved.Split('\n').Length == mainBefore.Split('\n').Length + 1, $"{mainSaved.Split('\n').Length - mainBefore.Split('\n').Length:+0;-0} line(s)");
        var rev = E($"revert?path={Esc(slime)}&member=script.aggroRange");
        E("save");
        Gate.Check("revert to scene value + save → identical file", Ok(rev) && S(rev["value"]) == "40" && Main() == mainBefore, $"aggroRange → {S(rev["value"])}");

        // a shared data resource: edit through the export, Ctrl+S writes the .res.json
        var resPath = Path.Combine(starter, "resources", "slime.res.json");
        var resBefore = File.ReadAllText(resPath);
        E($"set?path={Esc(slime)}&member=Enemy.Stats.Speed&value=3.5");
        var dres = E("scene")["dirtyResources"] as JsonArray;
        E("save");
        var resAfter = File.ReadAllText(resPath);
        bool minimal = resAfter.Contains("\"health\": 3") && resAfter.Contains("\"score\": 10");   // untouched values keep their place
        Gate.Check("data resource edit saved (minimal diff)", dres?.Any(r => S(r).Contains("slime.res.json")) == true && resAfter.Contains("3.5") && minimal,
            resAfter.Trim());
        File.WriteAllText(resPath, resBefore);

        // a signal connected through the API (saved in "connections"), then undone
        int Conns() => (JsonNode.Parse(S(E("scene?json=1")["json"]))?["connections"] as JsonArray)?.Count ?? -1;
        int c0 = Conns();
        var con = E($"connect?path={Esc("Grove/Pickups/Coin1")}&signal=Collected&to={Esc("Grove/Treasury/Gate")}&method=Open");
        int c1 = Conns();
        var sig = E($"signals?path={Esc("Grove/Pickups/Coin1")}");
        bool listed = (sig["signals"] as JsonArray)?.Any(x => S(x?["name"]) == "Collected" && (x?["connections"] as JsonArray)?.Any(c => S(c?["method"]) == "Open" && c?["persistent"]?.GetValue<bool>() == true) == true) == true;
        E("undo");
        int c2 = Conns();
        Gate.Check("connect a signal via the API (+ undo)", Ok(con) && listed && c1 == c0 + 1 && c2 == c0, $"connections {c0} → {c1} → {c2}");

        // an input action: one line of project.json changes, the running game gets it
        var projPath = Path.Combine(starter, "project.json");
        var projBefore = File.ReadAllText(projPath);
        var inp = E("project/input?action=dash&bindings=ShiftLeft,E,Mouse:Right,Pad:RightBumper");
        var projAfter = File.ReadAllText(projPath);
        int changed = projBefore.Split('\n').Zip(projAfter.Split('\n')).Count(p => p.First != p.Second);
        Gate.Check("edit an input action", Ok(inp) && (inp["bindings"] as JsonArray)?.Any(b => S(b) == "E") == true && changed == 1
            && projAfter.Split('\n').Length == projBefore.Split('\n').Length, $"{changed} line changed; live: {(inp["bindings"] as JsonArray)?.ToJsonString()}");
        File.WriteAllText(projPath, projBefore);

        // add a pickup instance at a point
        int Kids(string p) => (E($"tree?path={Esc(p)}&depth=1")["nodes"] as JsonArray)?.Count ?? -1;
        int k0 = Kids("Grove/Pickups");
        var inst = E($"instance?scene={Esc("res://scenes/coin.scene.json")}&parent=Grove/Pickups&at=3,0,4");
        var ipos = E($"get?path={Esc(S(inst["path"]))}&member=Transform.Position")["value"]?.ToJsonString();
        Gate.Check("instance a pickup at a point", Ok(inst) && Kids("Grove/Pickups") == k0 + 1 && ipos == "[3,0,4]" && E("scene")["dirty"]?.GetValue<bool>() == true,
            $"{S(inst["path"])} at {ipos}");

        // multi-select: the gizmo moves the selection together, one undo step
        float X(string p) => E($"get?path={Esc(p)}&member=Transform.Position.X")["value"]?.GetValue<float>() ?? float.NaN;
        E($"multiselect?paths={Esc("Grove/Enemies/Slime1;Grove/Enemies/Slime2;Grove/Enemies/Brute")}");
        float a0 = X("Grove/Enemies/Slime1"), b0 = X("Grove/Enemies/Brute");
        E("camera?frame=scene&pitch=-55");
        Get("/editor/frames?n=2");
        var gm = E("gizmo?path=Grove/Enemies/Brute&mode=translate&handle=x&dx=80&dy=0");
        float a1 = X("Grove/Enemies/Slime1"), b1 = X("Grove/Enemies/Brute");
        var gmu = E("undo");
        float a2 = X("Grove/Enemies/Slime1");
        Gate.Check("multi-select gizmo drag (+ undo)", Ok(gm) && MathF.Abs((a1 - a0) - (b1 - b0)) < 1e-3f && MathF.Abs(b1 - b0) > 0.05f && MathF.Abs(a2 - a0) < 1e-4f && S(gmu["undone"]).Contains("3 nodes"),
            $"brute Δx {b1 - b0:0.###}, slime Δx {a1 - a0:0.###}, undo → {S(gmu["undone"])}");

        // copy / paste, box select, drop to ground, shading
        E($"select?path={Esc("Grove/Rocks/Rock1")}");
        E("copy");
        int r0 = Kids("Grove");
        var pst = E("paste?parent=Grove");
        Gate.Check("copy / paste", Ok(pst) && Kids("Grove") == r0 + 1, (pst["pasted"] as JsonArray)?.ToJsonString() ?? "");
        var box = E("box?x0=100&y0=80&x1=700&y1=500");
        Gate.Check("box select", Ok(box) && (box["found"]?.GetValue<int>() ?? 0) > 3, $"{S(box["found"])} nodes");
        E($"select?path={Esc(S(inst["path"]))}");
        E("set?member=Transform.Position.Y&value=3");
        var drop = E("drop");
        float yd = E("get?member=Transform.Position.Y")["value"]?.GetValue<float>() ?? 99;
        Gate.Check("drop to ground", Ok(drop) && yd < 2.9f, $"y 3 → {yd:0.###}");
        // snap to surface: a free (view-plane) drag lands the node on the ground under the mouse
        E("set?member=Transform.Position.Y&value=2");
        Get("/editor/frames?n=2");
        E("snap?surface=1");
        var sdrag = E($"gizmo?path={Esc(S(inst["path"]))}&mode=translate&handle=center&dx=40&dy=25");
        E("snap?surface=0");
        float ys = E("get?member=Transform.Position.Y")["value"]?.GetValue<float>() ?? 99;
        Gate.Check("snap to surface while moving", Ok(sdrag) && MathF.Abs(ys) < 0.3f, $"y 2 → {ys:0.###} (the ground is y 0)");
        E("viewmode?shading=unlit");
        Get("/editor/frames?n=2");
        var unlit = E($"screenshot?what=viewport&out={Esc(Path.Combine(tmp, "starter_unlit.png"))}");
        E("viewmode?shading=wireframe");
        Get("/editor/frames?n=2");
        var wire = E($"screenshot?what=viewport&out={Esc(Path.Combine(tmp, "starter_wire.png"))}");
        E("viewmode?shading=lit");
        Gate.Check("shading: unlit / wireframe", (unlit["stddev"]?.GetValue<double>() ?? 0) > 8 && (wire["stddev"]?.GetValue<double>() ?? 0) > 3,
            $"σ {S(unlit["stddev"])} / {S(wire["stddev"])}");

        // play → the scene runs (scripts on); stop → the edited scene comes back as it was
        var editJson = S(E("scene?json=1")["json"]);
        var ppos0 = E($"get?path={Esc("Grove/Player")}&member=Transform.Position")["value"]?.ToJsonString();
        var play = E("play");
        Get("/editor/frames?n=90");
        var pm = E("mode");
        int hp = E($"get?path={Esc("Grove/Enemies/Brute")}&member=Enemy.Health")["value"]?.GetValue<int>() ?? 0;
        E($"set?path={Esc("Grove/Player")}&member=Transform.Position&value=9,0,9");
        var shotP = E($"screenshot?what=editor&out={Esc(Path.Combine(tmp, "starter_playing.png"))}");
        Gate.Check("play: scripts run on a copy", Ok(play) && S(pm["mode"]) == "play" && pm["scriptsActive"]?.GetValue<bool>() == true && hp > 0,
            $"brute health {hp} (set in Ready), σ {S(shotP["stddev"])}");
        var stop = E("stop");
        Get("/editor/frames?n=3");
        var sm = E("mode");
        var ppos1 = E($"get?path={Esc("Grove/Player")}&member=Transform.Position")["value"]?.ToJsonString();
        var editJson2 = S(E("scene?json=1")["json"]);
        Gate.Check("stop restores the edited scene", Ok(stop) && S(sm["mode"]) == "edit" && sm["scriptsActive"]?.GetValue<bool>() == false && ppos1 == ppos0 && editJson2 == editJson,
            $"player {ppos0} → {ppos1}; scene text {(editJson2 == editJson ? "identical" : "CHANGED")}, still dirty: {S(E("scene")["dirty"])}");
        E($"screenshot?what=editor&out={Esc(Path.Combine(tmp, "starter_stopped.png"))}");
        // [editor-save] while playing, Ctrl+S keeps the play edits in the edited scene (same node paths) and saves it
        E("play");
        Get("/editor/frames?n=20");
        E($"set?path={Esc("Grove/Rocks/Rock1")}&member=Transform.Position.Y&value=1.25");
        var keep = E("edits/save");
        E("stop");
        Get("/editor/frames?n=3");
        var ky = E($"get?path={Esc("Grove/Rocks/Rock1")}&member=Transform.Position.Y")["value"]?.GetValue<float>() ?? -1;
        bool inFile = Main().Contains("1.25", StringComparison.Ordinal);
        Gate.Check("play: Ctrl+S keeps a play edit in the edited scene (saved)", (keep["kept"] as JsonArray)?.Count == 1 && MathF.Abs(ky - 1.25f) < 1e-4f && inFile,
            $"kept {(keep["kept"] as JsonArray)?.ToJsonString()}, after Stop y {ky}, in the file {inFile}");
        E("open?scene=res://scenes/main.scene.json&force=1");   // drop the test edits before the files are restored
    }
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
return exit;

// ── graceful engine gaps (docs/TSNET.md §12, docs/EDITOR.md "Console"): the web fixture tools/tsnet/tests/web/gaps has 8 gap
//    sites (navigator.vibrate ×4 sites, one of them run 5×; Navigator.webdriver; Window.speechSynthesis; a number for a
//    canvas colour; '.shout' on a string), console.warn / error and one uncaught TypeError ──
void ConsoleChecks()
{
    Console.WriteLine("editor gate — graceful gaps: the editor Console's Gaps (tsnet run tools/tsnet/tests/web/gaps --editor), the F12 overlay");
    var tsnet = Path.Combine(root, "tools", "tsnet", "tsnet");
    var fixture = Path.Combine(root, "tools", "tsnet", "tests", "web", "gaps");
    var mainTs = File.ReadAllLines(Path.Combine(fixture, "src", "main.ts"));
    int LineOf(string needle) => Array.FindIndex(mainTs, l => l.Contains(needle, StringComparison.Ordinal)) + 1;
    string Str(JsonNode? n) => n?.ToString() ?? "";
    int lVibrate = LineOf("navigator.vibrate(30)"), lDetect = LineOf("typeof navigator.vibrate"), lWebdriver = LineOf("navigator.webdriver"),
        lSpeech = LineOf("window.speechSynthesis"), lFill = LineOf("ctx.fillStyle = 0x334455"), lShout = LineOf("s.shout()"),
        lLoop = LineOf("navigator.vibrate(i)"), lTask = LineOf("navigator.vibrate(1)");
    var expected = new[] { lVibrate, lDetect, lWebdriver, lSpeech, lFill, lShout, lLoop, lTask }.OrderBy(x => x).ToList();

    // ── 1. the editor's Console (the page in the docked editor; its HTTP API through the web host's --status-port) ──
    int sp = FreePort();
    var glog = new List<string>();
    var gpsi = new ProcessStartInfo(tsnet) { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = root };
    gpsi.Environment["BDV_EDITOR_HOME"] = Path.Combine(tmp, "home-gaps");
    foreach (var a in new[] { "run", fixture, "--editor", "--offscreen", "--size", "1280x800", "--status-port", sp.ToString() }) gpsi.ArgumentList.Add(a);
    var run = Process.Start(gpsi)!;
    run.OutputDataReceived += (_, e) => { if (e.Data != null) lock (glog) glog.Add(e.Data); };
    run.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (glog) glog.Add(e.Data); };
    run.BeginOutputReadLine(); run.BeginErrorReadLine();
    var gh = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
    JsonObject G(string q) => JsonNode.Parse(gh.GetStringAsync($"http://127.0.0.1:{sp}{q}").GetAwaiter().GetResult())!.AsObject();
    try
    {
        var sw = Stopwatch.StartNew();
        int frames = 0;
        while (sw.Elapsed.TotalSeconds < 420 && !run.HasExited)   // first run: compile the fixture (+ the runner after engine changes)
        {
            try { frames = G("/status")["frames"]?.GetValue<int>() ?? 0; if (frames > 30) break; } catch { }
            Thread.Sleep(500);
        }
        string Tail() { lock (glog) return string.Join(" | ", glog.TakeLast(8)); }
        Gate.Check("gaps fixture runs with the editor (tsnet run --editor --status-port)", frames > 30, frames > 30 ? $"{frames} frames after {sw.Elapsed.TotalSeconds:0} s" : Tail());
        if (frames <= 30) return;

        var con = G("/editor/console?gaps=1&n=400&show=gaps,errors,warnings");
        var gaps = con["gaps"]?.AsArray().Select(x => x!.AsObject()).ToList() ?? new();
        JsonObject? At(int line) => gaps.FirstOrDefault(g => g["line"]?.GetValue<int>() == line);
        var lines = gaps.Select(g => g["line"]!.GetValue<int>()).OrderBy(x => x).ToList();
        bool located = gaps.All(g => Str(g["relative"]) == "src/main.ts" && Str(g["site"]) == $"src/main.ts:{g["line"]}:{g["col"]}"
                                     && Str(g["resolved"]).EndsWith("/tests/web/gaps/src/main.ts", StringComparison.Ordinal) && File.Exists(Str(g["resolved"]))
                                     && g["col"]!.GetValue<int>() > 0 && g["count"]!.GetValue<int>() >= 1);
        Gate.Check("Console › Gaps: each gap site once, at its .ts line:col, linked to the .ts",
            con["gapCount"]?.GetValue<int>() == 8 && gaps.Count == 8 && gaps.Select(g => Str(g["site"])).Distinct().Count() == 8 && lines.SequenceEqual(expected) && located,
            $"{gaps.Count} sites at lines {string.Join(",", lines)} (want {string.Join(",", expected)}); {Str(gaps.FirstOrDefault()?["site"])} → {Str(gaps.FirstOrDefault()?["resolved"])}");

        var loop = At(lLoop); var first = At(lVibrate); var shout = At(lShout); var wd = At(lWebdriver); var fill = At(lFill);
        Gate.Check("Console › Gaps: live hit counts and what happened (TypeError only for calls)",
            loop?["count"]?.GetValue<int>() == 5 && Str(loop?["note"]) == "TypeError: navigator.vibrate is not a function"
            && Str(first?["note"]).StartsWith("TypeError: navigator.vibrate is not a function", StringComparison.Ordinal)
            && Str(shout?["note"]).Contains("is not a function", StringComparison.Ordinal) && Str(shout?["kind"]) == "builtin"
            && Str(wd?["member"]) == "Navigator.webdriver" && wd?["note"] == null && Str(fill?["kind"]) == "conversion",
            $"loop ×{loop?["count"]} → {loop?["note"]} · shout → {shout?["note"]} · webdriver {wd?["member"]} (note {(wd?["note"] == null ? "none" : wd["note"])}) · fillStyle {fill?["kind"]}");

        // the stream: one line per site (JsDiag's terminal line is replaced by the live entry), console.error + the uncaught error are Err
        var all = G("/editor/console?n=400");
        var text = all["lines"]?.AsArray().Select(Str).ToList() ?? new();
        int gapLines = text.Count(l => l.StartsWith("[gap] ", StringComparison.Ordinal));
        bool printedDup = text.Any(l => l.Contains("(graceful engine gap", StringComparison.Ordinal));
        int vib = text.FindIndex(l => l.StartsWith($"[gap] src/main.ts:{lVibrate}:", StringComparison.Ordinal));
        bool inPlace = vib >= 0 && vib + 1 < text.Count && text[vib + 1].StartsWith("vibrate TypeError", StringComparison.Ordinal);   // where it first ran
        Gate.Check("Console stream: a gap site appears once where it first ran; console.error and uncaught errors count as Err",
            gapLines == 8 && !printedDup && inPlace && all["errors"]?.GetValue<int>() >= 2,
            $"{gapLines} gap lines, printed duplicates {printedDup}, in place {inPlace}, Err {all["errors"]}");

        G("/editor/focus?panel=console");
        var shot = G($"/editor/screenshot?what=editor&out={Uri.EscapeDataString(Path.Combine(tmp, "console_gaps.png"))}");
        Gate.Check("editor screenshot with the Console's Gaps", shot["ok"]?.GetValue<bool>() == true && (shot["stddev"]?.GetValue<double>() ?? 0) > 8, $"σ {shot["stddev"]}");

        var cleared = G("/editor/console?clear=1&gaps=1&n=5");
        var st = G("/status")["console"];
        Gate.Check("Clear empties the Console and the run-time console (JsDiag)",
            cleared["gapCount"]?.GetValue<int>() == 0 && (cleared["gaps"] as JsonArray)?.Count == 0 && st?["gaps"]?.GetValue<int>() == 0 && st?["errors"]?.GetValue<int>() == 0,
            $"Console gaps {cleared["gapCount"]}, /status console gaps {st?["gaps"]} errors {st?["errors"]}");
    }
    finally
    {
        try { if (!run.HasExited) run.Kill(entireProcessTree: true); } catch { }   // the process this gate started (and its runner)
        run.WaitForExit(15_000);
    }

    // ── 2. the F12 overlay console of a plain run (no editor), opened by scripted input ──
    string Shot(string name, string? input)
    {
        var path = Path.Combine(tmp, name);
        var a = new List<string> { "run", fixture, "--shot", path, "--frames", "40", "--size", "960x540", "--offscreen", "--nostats", "--fixed-dt", "0.016667" };
        if (input != null) { a.Add("--input"); a.Add(input); }
        var r = Gate.Exec(tsnet, a, root, null, 420);
        if (!File.Exists(path)) throw new Exception($"no screenshot from tsnet run ({name}): {string.Join(" | ", r.Output.Split('\n').Where(l => l.Trim().Length > 0).TakeLast(6))}");
        return path;
    }
    var plain = GateImage.Load(Shot("overlay_hidden.png", null));
    var open = GateImage.Load(Shot("overlay_open.png", "10:key F12"));
    var closed = GateImage.Load(Shot("overlay_closed.png", "10:key F12; 20:key F12"));
    int band = GateImage.CountDifferingIn(plain, open, 0f, 0.66f, 1f, 1f, 12);
    int bandTotal = (int)(plain.Width * plain.Height * 0.34f);
    int above = GateImage.CountDifferingIn(plain, open, 0f, 0f, 1f, 0.5f, 12);
    Gate.Check("F12 (scripted --input \"10:key F12\") opens the overlay console along the bottom",
        band > bandTotal / 4 && above == 0, $"{band}/{bandTotal} px changed in the bottom third, {above} in the top half");
    int diff = GateImage.CountDiffering(plain, closed, 0);
    Gate.Check("the overlay closed again draws nothing (pixel-identical to a run that never opened it)", diff == 0, $"{diff} px differ");
}

// ── [editor-save] the code editor, inspector write-back and overrides (docs/EDITOR.md "The code editor", "Saving inspector
//    edits"), on a small code-first fixture written into the gate's temp folder: a material colour and a light written as
//    literals, a row of 12 posts one loop builds, a log line. Drives the host exactly like a user: types in the Source
//    editor (completion, signature help, live errors, undo, comment, find/replace, save → hot reload, tabs survive it,
//    external changes, the close prompt), edits values in the Inspector and saves them (a traced literal rewritten → diff →
//    reload proves it → undo restores the file; a post of the loop → an override → reload re-applies it → unrelated nodes
//    added → still the same post → a plain `dotnet run` applies it → revert → the file goes away; an orphan is listed and
//    removed). Returns false when the fixture can't run.
string SaveFixtureDir() => Path.Combine(tmp, "savegate");

void SaveChecks(Func<string, JsonObject> get)
{
    Console.WriteLine("editor gate — code editor, write-back, overrides (fixture SaveGate)");
    var dir = SaveFixtureDir();
    Directory.CreateDirectory(dir);
    var engineProj = Path.Combine(root, "src", "BdvEngine", "BdvEngine.csproj");
    var editorProj = Path.Combine(root, "src", "BdvEngine.Editor", "BdvEngine.Editor.csproj");
    File.WriteAllText(Path.Combine(dir, "SaveGate.csproj"), $"""
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup>
          <ItemGroup><ProjectReference Include="{engineProj}" /><ProjectReference Include="{editorProj}" /></ItemGroup>
        </Project>
        """);
    const string program = """
        using System.Numerics;
        using BdvEngine;

        // The editor gate's code-first fixture (tools/check_editor.cs): literals the inspector writes back, a loop of posts.
        int frame = 0;
        Sketch.Run(setup: w =>
        {
            w.Camera.Perspective(fovDegrees: 55);
            w.Camera.AddControls(new OrbitControls(target: new Vector3(0, 0.5f, -1), distance: 16, yaw: 0.4f, pitch: 0.45f));
            w.Add(new DirectionalLight(new Vector3(-0.5f, -1f, -0.35f)));
            var cube = Mesh.Cube();
            var red = Materials.New("gate.red").WithPhysical(0, 0.5f).WithColor(new Vector3(0.8f, 0.1f, 0.1f));
            var box = new SimObject(w.NextId(), "box");
            box.Transform.Position = new Vector3(0, 1, 0);
            box.AddComponent(new MeshComponent(cube, red));
            w.Scene.AddObject(box);
            var lamp = new SimObject(w.NextId(), "lamp");
            lamp.Transform.Position = new Vector3(2, 3, 2);
            lamp.AddComponent(new LightComponent { Type = LightType.Point, Intensity = 4f, Range = 12 });
            w.Scene.AddObject(lamp);
            var row = new SimObject(w.NextId(), "row");
            w.Scene.AddObject(row);
            var grey = Materials.New("gate.grey").WithColor(new Vector3(0.5f, 0.5f, 0.5f));
            for (int i = 0; i < 12; i++)
            {
                var post = new SimObject(w.NextId(), "post");
                post.Transform.Position = new Vector3(i * 1.5f - 8, 0.5f, -3);
                post.AddComponent(new MeshComponent(cube, grey));
                row.AddChild(post);
            }
            Console.WriteLine("[savegate] built v1");
        },
        update: (w, dt) =>
        {
            if (++frame != 20) return;
            var row = w.Scene.Root.Children.First(c => c.Name == "row");
            foreach (var p in row.Children.Where(c => c.Name == "post" && c.Transform.Scale != Vector3.One))
                Console.WriteLine($"[savegate] post at x {p.Transform.Position.X:0.0} scale {p.Transform.Scale.X:0.0}");
        });

        static class Tune
        {
            public static float Spin = 1.5f;   // a tunable (the Objects panel's statics)
        }
        """;
    var programPath = Path.Combine(dir, "Program.cs");
    File.WriteAllText(programPath, program);
    var notesPath = Path.Combine(dir, "notes.md");   // (not compiled: changing it on disk reloads nothing)
    const string notes = "# SaveGate notes\n\nA second file for the external-change checks.\n\nAnswer = 42\n";
    File.WriteAllText(notesPath, notes);
    var overridesPath = Path.Combine(dir, "editor", "overrides.json");

    string Esc2(string s) => Uri.EscapeDataString(s);
    JsonObject E2(string q) => get("/editor/" + q);
    bool Ok2(JsonObject j) => j["ok"]?.GetValue<bool>() == true;
    string S2(JsonNode? n) => n?.ToString() ?? "";
    int RunId() { try { return get("/status")["run"]?["id"]?.GetValue<int>() ?? 0; } catch { return 0; } }
    bool WaitUp(Func<JsonObject, bool> ready, int seconds)
    {
        var w = Stopwatch.StartNew();
        while (w.Elapsed.TotalSeconds < seconds) { try { if (ready(E2("state"))) return true; } catch { } Thread.Sleep(500); }
        return false;
    }
    bool WaitReload(int before, int seconds = 240)
    {
        var w = Stopwatch.StartNew();
        while (w.Elapsed.TotalSeconds < seconds) { if (RunId() > before && WaitUp(s => Ok2(s) && (s["ticks"]?.GetValue<long>() ?? 0) > 30, 60)) return true; Thread.Sleep(500); }
        return false;
    }
    void WaitCode() { var w = Stopwatch.StartNew(); while (w.Elapsed.TotalSeconds < 180) { try { if (E2("code/status")["ready"]?.GetValue<bool>() == true) return; } catch { } Thread.Sleep(500); } }
    string Console2() => string.Join("\n", (E2("console?n=400")["lines"] as JsonArray ?? new JsonArray()).Select(S2));

    // ── open the fixture ──
    var sw = Stopwatch.StartNew();
    var run = get($"/run?target={Esc2(dir)}&timeout=600");
    bool up = WaitUp(s => Ok2(s) && S2(s["project"]).EndsWith("savegate", StringComparison.Ordinal) && (s["ticks"]?.GetValue<long>() ?? 0) > 30, 300);
    Gate.Check("code-first fixture opens in the editor", up, up ? $"{sw.Elapsed.TotalSeconds:0} s" : S2(run["error"]));
    if (!up) return;
    WaitCode();

    // ══ 1. the code editor ══
    var open = E2($"buffer/open?file={Esc2(programPath)}&line=14&col=1");
    Gate.Check("Source: a file opens as an editable tab", Ok2(open) && open["dirty"]?.GetValue<bool>() == false && open["readOnly"]?.GetValue<bool>() == false, S2(open["relative"]));
    // typing + auto-indent + completion after '.'
    var lineRed = Array.FindIndex(program.Split('\n'), l => l.Contains("var red = ")) + 1;
    E2($"buffer/caret?file={Esc2(programPath)}&line={lineRed}&col={program.Split('\n')[lineRed - 1].Length + 1}");
    E2($"buffer/key?file={Esc2(programPath)}&key=enter");   // a new line, indented like the one above
    var typed = E2($"buffer/type?file={Esc2(programPath)}&text={Esc2("var probe = red.WithCol")}");
    var comp = typed["completion"] as JsonArray;
    Gate.Check("Source: completion offers members after '.' (Roslyn on the project)", Ok2(typed) && typed["dirty"]?.GetValue<bool>() == true && comp?.Any(c => S2(c) == "WithColor") == true,
        $"'{S2(typed["line"]).Trim()}' → {string.Join(", ", comp?.Take(5).Select(S2) ?? Array.Empty<string>())}");
    var acc = E2($"buffer/complete?file={Esc2(programPath)}&accept=WithColor");
    var sig = E2($"buffer/type?file={Esc2(programPath)}&text={Esc2("(")}");
    var sigLabels = (sig["signature"]?["signatures"] as JsonArray)?.Select(x => S2(x?["label"])).ToList() ?? new();
    Gate.Check("Source: accept a completion; signature help after '('", S2(acc["line"]).Trim() == "var probe = red.WithColor" && sigLabels.Any(l => l.Contains("WithColor(")),
        $"{S2(acc["line"]).Trim()} · {string.Join(" | ", sigLabels)}");
    E2($"buffer/type?file={Esc2(programPath)}&text={Esc2("undefinedTint);")}&settle=0");
    var diag = E2($"buffer/diagnostics?file={Esc2(programPath)}");
    var d0 = (diag["diagnostics"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(d => S2(d["id"]) == "CS0103");
    Gate.Check("Source: live errors as you type (CS0103 at the right line)", d0 != null && d0["line"]?.GetValue<int>() == lineRed + 1 && S2(d0["message"]).Contains("undefinedTint"),
        d0 != null ? $"{d0["line"]}:{d0["col"]} {d0["id"]} {d0["message"]}" : diag.ToJsonString()[..Math.Min(200, diag.ToJsonString().Length)]);
    for (int i = 0; i < 12 && E2($"buffer/text?file={Esc2(programPath)}")["dirty"]?.GetValue<bool>() == true; i++) E2($"buffer/undo?file={Esc2(programPath)}");
    var clean = E2($"buffer/diagnostics?file={Esc2(programPath)}");
    var after = E2($"buffer/text?file={Esc2(programPath)}");
    Gate.Check("Source: undo back to the saved text → clean, no errors", after["dirty"]?.GetValue<bool>() == false && S2(after["text"]) == program.Replace("\r\n", "\n").TrimEnd('\n') && clean["errors"]?.GetValue<int>() == 0,
        $"dirty {after["dirty"]}, errors {clean["errors"]}");
    // comment toggle, Enter's indentation, find/replace (all undone afterwards)
    var lineLog = Array.FindIndex(program.Split('\n'), l => l.Contains("built v1")) + 1;
    var cm = E2($"buffer/comment?file={Esc2(programPath)}&line={lineLog}");
    var un = E2($"buffer/comment?file={Esc2(programPath)}&line={lineLog}");
    E2($"buffer/caret?file={Esc2(programPath)}&line={lineRed}&col={program.Split('\n')[lineRed - 1].Length + 1}");
    var nl = E2($"buffer/key?file={Esc2(programPath)}&key=enter");
    Gate.Check("Source: comment toggle and Enter keeps the indentation", S2(cm["line"]).TrimStart().StartsWith("// Console.WriteLine") && S2(un["line"]).TrimStart().StartsWith("Console.WriteLine")
        && nl["caret"]?[1]?.GetValue<int>() == 5, $"'{S2(cm["line"]).Trim()}' · Enter → column {nl["caret"]?[1]}");
    E2($"buffer/undo?file={Esc2(programPath)}");
    // typing over a selection is one undo step
    var lineLamp = Array.FindIndex(program.Split('\n'), l => l.Contains("Intensity = 4f")) + 1;
    int c4 = program.Split('\n')[lineLamp - 1].IndexOf("4f", StringComparison.Ordinal) + 1;
    E2($"buffer/caret?file={Esc2(programPath)}&line={lineLamp}&col={c4}&endLine={lineLamp}&endCol={c4 + 2}");
    var over = E2($"buffer/type?file={Esc2(programPath)}&text=6.5f&settle=0");
    var one = E2($"buffer/undo?file={Esc2(programPath)}");
    Gate.Check("Source: typing over a selection, then one Ctrl+Z", S2(over["line"]).Contains("Intensity = 6.5f") && S2(one["line"]).Contains("Intensity = 4f") && one["dirty"]?.GetValue<bool>() == false,
        $"'{S2(over["line"]).Trim()}' → undo → '{S2(one["line"]).Trim()}'");
    var rep = E2($"buffer/replace?file={Esc2(programPath)}&find={Esc2("built v1")}&with={Esc2("built v2")}");
    Gate.Check("Source: find / replace", rep["replaced"]?.GetValue<int>() == 1 && rep["dirty"]?.GetValue<bool>() == true, $"{rep["replaced"]} replaced");
    // save → the host hot-reloads with the change; the tab (caret, undo) comes back
    int r0 = RunId();
    var saved = E2($"buffer/save?file={Esc2(programPath)}");
    bool reloaded = WaitReload(r0);
    var log = Console2();
    var tabs = E2("buffer/tabs");
    var tab = (tabs["tabs"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(t => S2(t["file"]) == programPath);
    Gate.Check("Source: Ctrl+S writes the file → hot reload runs the new code", Ok2(saved) && File.ReadAllText(programPath).Contains("built v2") && reloaded && log.Contains("[savegate] built v2"),
        $"run {r0} → {RunId()}, console has 'built v2': {log.Contains("[savegate] built v2")}");
    Gate.Check("Source: tabs survive the reload (clean, caret, undo history)", tab != null && tab["dirty"]?.GetValue<bool>() == false && tab["canUndo"]?.GetValue<bool>() == true,
        tab != null ? $"caret {tab["caret"]?.ToJsonString()}, canUndo {tab["canUndo"]}" : "tab missing");
    // undo the replace across the reload, save again → back to v1
    r0 = RunId();
    E2($"buffer/undo?file={Esc2(programPath)}");
    E2($"buffer/save?file={Esc2(programPath)}");
    WaitReload(r0);
    Gate.Check("Source: Ctrl+Z after the reload, save → the file as it was", File.ReadAllText(programPath) == program, File.ReadAllText(programPath) == program ? "identical" : "DIFFERENT");
    // external changes: a clean tab follows the file; a dirty one is flagged
    E2($"buffer/open?file={Esc2(notesPath)}&line=5");
    File.WriteAllText(notesPath, notes.Replace("42", "43"));
    Thread.Sleep(1600); get("/editor/frames?n=4");
    var ext = E2($"buffer/text?file={Esc2(notesPath)}");
    E2($"buffer/type?file={Esc2(notesPath)}&line=1&col=1&text={Esc2("// mine\n")}&settle=0");
    File.WriteAllText(notesPath, notes.Replace("42", "44"));
    Thread.Sleep(1600); get("/editor/frames?n=4");
    var conf = E2($"buffer/text?file={Esc2(notesPath)}");
    Gate.Check("Source: a file changed on disk reloads a clean tab; a dirty one is flagged (not overwritten)",
        S2(ext["text"]).Contains("Answer = 43") && ext["dirty"]?.GetValue<bool>() == false && conf["conflict"]?.GetValue<bool>() == true && S2(conf["text"]).Contains("// mine"),
        $"clean → {(S2(ext["text"]).Contains("43") ? "43" : "?")}, dirty → conflict {conf["conflict"]}");
    var ask = E2($"buffer/close?file={Esc2(notesPath)}");
    var forced = E2($"buffer/close?file={Esc2(notesPath)}&force=1");
    Gate.Check("Source: closing a dirty tab asks; force discards", ask["asking"]?.GetValue<bool>() == true && forced["closed"]?.GetValue<bool>() == true && File.ReadAllText(notesPath).Contains("44"),
        $"asking {ask["asking"]}, closed {forced["closed"]}");
    File.WriteAllText(notesPath, notes);
    E2("focus?panel=source");
    E2($"buffer/open?file={Esc2(programPath)}&line={lineRed}");
    get("/editor/frames?n=3");
    E2($"screenshot?what=window&out={Esc2(Path.Combine(tmp, "code_editor.png"))}");

    // ══ 2. write-back: an inspector edit of a literal → the code ══
    r0 = RunId();
    var setC = E2($"set?path=box&member=material.ColorLinear&value={Esc2("0.2,0.6,0.3,1")}");
    var list = E2("edits/list");
    var pe = (list["edits"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(e => S2(e["member"]).EndsWith("ColorLinear"));
    Gate.Check("Write-back: the edit traces to its literal (the creation site's fluent .WithColor)", Ok2(setC) && pe != null && S2(pe["to"]) == "code"
        && S2(pe["trace"]?["oldText"]) == "new Vector3(0.8f, 0.1f, 0.1f)" && S2(pe["trace"]?["newText"]) == "new Vector3(0.2f, 0.6f, 0.3f)",
        pe != null ? $"{S2(pe["trace"]?["oldText"])} → {S2(pe["trace"]?["newText"])} at line {pe["trace"]?["line"]}" : list.ToJsonString()[..Math.Min(300, list.ToJsonString().Length)]);
    Gate.Check("Write-back: the diff preview", pe != null && S2(pe["diff"]).Contains("- var red") && S2(pe["diff"]).Contains("+ var red") && S2(pe["diff"]).Contains("0.2f, 0.6f, 0.3f"), S2(pe?["diff"]).Replace("\n", " ⏎ "));
    E2("edits/dialog?open=1");
    get("/editor/frames?n=3");
    var shownD = E2("edits/dialog");
    E2($"screenshot?what=window&out={Esc2(Path.Combine(tmp, "save_dialog.png"))}");
    E2("edits/dialog?open=0");
    get("/editor/frames?n=2");
    Gate.Check("Write-back: Ctrl+S opens the dialog with the diffs (drawn whatever tab is in front)", shownD["shown"]?.GetValue<bool>() == true && E2("edits/dialog?open=0")["shown"]?.GetValue<bool>() == false,
        $"shown {shownD["shown"]}");
    var sv = E2("edits/save");
    var nowText = File.ReadAllText(programPath);
    var changedLines = program.Split('\n').Zip(nowText.Split('\n')).Count(p => p.First != p.Second);
    Gate.Check("Write-back: Ctrl+S rewrites that one literal (formatting kept)", Ok2(sv) && changedLines == 1 && nowText.Split('\n').Length == program.Split('\n').Length && nowText.Contains("WithColor(new Vector3(0.2f, 0.6f, 0.3f))"),
        $"{changedLines} line(s) changed");
    bool rl = WaitReload(r0);
    JsonObject? ver = null;
    for (int i = 0; i < 60; i++) { ver = E2("edits/verify"); if ((ver["results"] as JsonArray)?.Count > 0) break; Thread.Sleep(500); }
    var vr = (ver?["results"] as JsonArray)?.OfType<JsonObject>().LastOrDefault();
    var persisted = E2("get?path=box&member=material.ColorLinear")["value"]?.ToJsonString();
    Gate.Check("Write-back: the reload proves it (the rebuilt game gives the edited value)", rl && vr?["ok"]?.GetValue<bool>() == true && persisted == "[0.2,0.6,0.3,1]", $"verify {vr?["ok"]}, now {persisted}");
    r0 = RunId();
    var ud = E2("undo");
    bool rl2 = WaitReload(r0);
    var back = E2("get?path=box&member=material.ColorLinear")["value"]?.ToJsonString();
    Gate.Check("Write-back: Ctrl+Z restores the file (across the reload) and the game's value", S2(ud["undone"]).StartsWith("Save to code") && File.ReadAllText(programPath) == program && rl2 && back == "[0.8,0.1,0.1,1]",
        $"{S2(ud["undone"])}; file {(File.ReadAllText(programPath) == program ? "identical" : "DIFFERENT")}; value {back}");
    // a light's intensity: an object-initializer literal
    r0 = RunId();
    E2("set?path=lamp&member=LightComponent.Intensity&value=7.5");
    var pl = (E2("edits/list")["edits"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault();
    var sl = E2("edits/save");
    WaitReload(r0);
    var li = E2("get?path=lamp&member=LightComponent.Intensity")["value"]?.ToJsonString();
    Gate.Check("Write-back: a light's intensity (object initializer) → code → reload keeps it", S2(pl?["trace"]?["oldText"]) == "4f" && File.ReadAllText(programPath).Contains("Intensity = 7.5f") && li == "7.5",
        $"{S2(pl?["trace"]?["how"])}; after reload {li}");
    r0 = RunId(); E2("undo"); WaitReload(r0);
    // a static tunable (Objects panel): its declaration's initializer
    r0 = RunId();
    E2("setstatic?type=Tune&member=Spin&value=3.25");
    var ps = (E2("edits/list")["edits"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault();
    E2("edits/save");
    bool rls = WaitReload(r0);
    JsonObject? vs = null;
    for (int i = 0; i < 40; i++) { vs = E2("edits/verify"); if ((vs["results"] as JsonArray)?.OfType<JsonObject>().Any(x => S2(x["member"]) == "Spin") == true) break; Thread.Sleep(500); }
    var vsr = (vs?["results"] as JsonArray)?.OfType<JsonObject>().LastOrDefault(x => S2(x["member"]) == "Spin");
    Gate.Check("Write-back: a static tunable → its declaration (public static float Spin = 1.5f) → reload keeps it",
        S2(ps?["identity"]) == "static:Tune" && S2(ps?["trace"]?["oldText"]) == "1.5f" && File.ReadAllText(programPath).Contains("Spin = 3.25f;") && rls && vsr?["ok"]?.GetValue<bool>() == true,
        $"{S2(ps?["trace"]?["how"])}; verify {vsr?["ok"]} ({vsr?["got"]?.ToJsonString()})");
    r0 = RunId(); E2("undo"); WaitReload(r0);

    // ══ 3. overrides: one post of the loop (a line that makes 12) ══
    E2("set?path=row/post%237&member=Transform.Scale&value=2,2,2");
    var po = (E2("edits/list")["edits"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault();
    Gate.Check("Override: an edit of one of many (one line builds 12) defaults to an override", S2(po?["to"]) == "override" && po?["siteCount"]?.GetValue<int>() == 12 && S2(po?["identity"]) == "row/post#7",
        $"to {po?["to"]}, site ×{po?["siteCount"]}, identity {po?["identity"]}");
    E2("edits/save");
    var ovText = File.Exists(overridesPath) ? File.ReadAllText(overridesPath) : "";
    var ovJ = File.Exists(overridesPath) ? JsonNode.Parse(ovText) : null;
    var ent = (ovJ?["overrides"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault();
    Gate.Check("Override: saved in <project>/editor/overrides.json (path + creation site + values)", S2(ent?["node"]) == "row/post#7" && S2(ent?["site"]).StartsWith("Program.cs:") && ent?["values"]?["Transform.Scale"]?.ToJsonString() == "[2,2,2]",
        ent?.ToJsonString() ?? "no file");
    var ins = E2("overrides?path=row/post%237");
    Gate.Check("Override: the inspector shows it (orange keys)", (ins["keys"] as JsonArray)?.Any(k => S2(k) == "Transform.Scale") == true, (ins["keys"] as JsonArray)?.ToJsonString() ?? "");
    E2("select?path=row/post%237"); E2("focus?panel=inspector"); get("/editor/frames?n=3");
    E2($"screenshot?what=window&out={Esc2(Path.Combine(tmp, "override_orange.png"))}");
    r0 = RunId(); E2("reload"); WaitReload(r0);
    float ScaleOf(string p) => E2($"get?path={Esc2(p)}&member=Transform.Scale.X")["value"]?.GetValue<float>() ?? -1;
    Gate.Check("Override: re-applied when the game builds the node again (reload)", ScaleOf("row/post#7") == 2 && ScaleOf("row/post#6") == 1, $"post#7 {ScaleOf("row/post#7")}, post#6 {ScaleOf("row/post#6")}");
    // unrelated nodes: another name, and the same name made by another line, both added before the posts
    var robust = program.Replace("    var grey =", "    row.AddChild(new SimObject(w.NextId(), \"fence\"));\n    row.AddChild(new SimObject(w.NextId(), \"post\"));   // the same name, another line\n    var grey =");
    if (robust == program) throw new InvalidOperationException("the robustness edit did not apply to the fixture");
    r0 = RunId(); File.WriteAllText(programPath, robust); WaitReload(r0);
    var x7 = E2($"get?path={Esc2("row/post#8")}&member=Transform.Position.X")["value"]?.GetValue<float>();
    Gate.Check("Override: robust to unrelated nodes (another name; the same name from another line)", ScaleOf("row/post#8") == 2 && MathF.Abs((x7 ?? 0) - 2.5f) < 1e-3f && ScaleOf("row/post#0") == 1 && ScaleOf("row/post#7") == 1,
        $"the loop's 8th post (x {x7}) scale {ScaleOf("row/post#8")}; the new 'post' scale {ScaleOf("row/post#0")}");
    r0 = RunId(); File.WriteAllText(programPath, program); WaitReload(r0);
    // a plain run (no editor): the engine applies it too
    var plain = Gate.Exec("dotnet", new[] { "run", "--project", dir, "--", "--hidden", "--exit-after", "40", "--nostats" }, dir, Gate.BackendEnvironment(Gate.Backend), 600);
    var plainApplied = plain.Output.Split('\n').FirstOrDefault(l => l.Contains("[overrides] row/post#7"))?.Trim();
    Gate.Check("Override: a normal `dotnet run` applies it (no editor)", plainApplied != null && plain.Output.Contains("[savegate] post at x 2.5 scale 2.0") && !plain.Output.Contains("scale 2.0\n[savegate] post at x 1.0"),
        plainApplied ?? plain.Output.Split('\n').FirstOrDefault(l => l.Contains("error", StringComparison.OrdinalIgnoreCase))
            ?? plain.Output.Trim().Split('\n').LastOrDefault() ?? "");
    // revert → the game's value now, Ctrl+S removes it from the file (the file goes away when empty)
    var rv = E2("overrides/revert?path=row/post%237&member=Transform.Scale");
    float sNow = ScaleOf("row/post#7");
    E2("edits/save");
    Gate.Check("Override: Revert → the game's value; Ctrl+S writes the file (gone when empty)", rv["reverted"]?.GetValue<bool>() == true && sNow == 1 && !File.Exists(overridesPath), $"scale {sNow}, file {(File.Exists(overridesPath) ? "still there" : "removed")}");
    // an orphan (its node no longer exists) is listed and removed
    Directory.CreateDirectory(Path.GetDirectoryName(overridesPath)!);
    File.WriteAllText(overridesPath, "{ \"version\": 1, \"overrides\": [ { \"node\": \"row/gone\", \"site\": \"Program.cs:99\", \"values\": { \"Visible\": false } } ] }");
    E2("overrides/reload");
    var ol = E2("overrides/list");
    bool orphan = (ol["entries"] as JsonArray)?.OfType<JsonObject>().Any(e => S2(e["node"]) == "row/gone" && e["orphan"]?.GetValue<bool>() == true) == true;
    E2("overrides/removeorphans"); E2("edits/save");
    Gate.Check("Override: an orphan is listed, removed, saved", orphan && !File.Exists(overridesPath), $"orphan {orphan}, file {(File.Exists(overridesPath) ? "still there" : "removed")}");
    Gate.Check("Fixture files restored", File.ReadAllText(programPath) == program && File.ReadAllText(notesPath) == notes, "Program.cs, notes.md");
    foreach (var b in new[] { "bin", "obj" }) { try { Directory.Delete(Path.Combine(dir, b), recursive: true); } catch { } }   // the plain run's build (~130 MB)
}

static int FreePort()
{
    for (int p = 5390; p < 5490; p++)
    {
        try { var l = new TcpListener(System.Net.IPAddress.Loopback, p); l.Start(); l.Stop(); return p; } catch { }
    }
    return 5499;
}
