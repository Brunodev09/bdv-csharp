#:project GateKit/GateKit.csproj
// TypeScript scripts gate (docs/PROJECTS.md "Scripts in TypeScript", docs/TSNET.md "Script projects").
//
//   dotnet run tools/check_tsscripts.cs              (from the repo root; headless; needs Node >= 22.18 on PATH)
//   dotnet run tools/check_tsscripts.cs -- --quick   (no live host / editor parts)
//
// 1. bdv.d.ts: regenerated from the engine API and type-checks on its own (no skipLibCheck).
// 2. Phase-5 tests (tools/tsnet/scripts-tests): an engine project of TS test scripts — exports (C# types, ranges, enums,
//    scene values), signals (TS ↔ C#, scene connections, numeric conversions), vectors (methods, value semantics,
//    write-back), generics / Out<T>, resources, the event loop, inheritance / @Tool, numbers, accessors — built with
//    dotnet build (BdvTsScripts.targets), run headless; each test's lines must equal the expected block in its file.
// 3. The sample (src/Examples/TsGame, "Lantern Gate"): bdv validate; an --autoplay run — the player moves through the
//    input map, coins pay out from a TS resource, the key's signal opens the gate (a scene connection), the gate's
//    Opened reaches the TS autoload (absolute path), the @Tool fence built its posts, exported values from the scene
//    file, the C# HUD saw the TS autoload's signals.
// 4. Hot reload (live host on a scratch copy of the sample): editing a .ts recompiles only what's needed and restarts
//    within the budget; a TypeScript error is reported at its .ts line and the last good build keeps running; fixing it
//    recovers.
// 5. The editor (a headless editor on the copy): the TS scripts' exported fields with their types / ranges / enum
//    names, the @Tool script ran in edit mode, setting an exported value and saving the scene round-trips.
// 6. tools/bdv new-script --ts / new-resource --ts / new-scene --script set a project up for TypeScript.
using System.Diagnostics;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using GateKit;

Gate.TimeoutSeconds = 900;
bool quick = args.Contains("--quick");
const double ReloadBudgetMs = 1500;     // .ts save → rebuilt (tsnet + Roslyn) on a warm host; the target in the brief

string root = Gate.Root;
string tsnet = Path.Combine(root, "tools", "tsnet", "tsnet");
string bdv = Path.Combine(root, "tools", "bdv");
var tmp = Path.Combine(Path.GetTempPath(), $"bdv-tsscripts-gate-{Environment.ProcessId}");
Directory.CreateDirectory(tmp);
var started = new List<Process>();

int exit = 1;
try
{
    // ── 1. typings ──────────────────────────────────────────────────────────────────────────────
    Console.WriteLine("ts scripts gate — 1. bdv.d.ts");
    var dts = Gate.Exec(tsnet, new[] { "dts", "--check" });
    Gate.Info(Gate.Text(dts.Output, @"(BDV DTS CHECK: [^\n]*)") ?? dts.Output.Trim());
    Gate.Check("bdv.d.ts generated from the engine and type-checks clean", dts.Ok && Gate.Has(dts.Output, "BDV DTS CHECK: 0 diagnostic"),
        Gate.Text(dts.Output, @"BDV DTS CHECK: ([^\n]*)") ?? "no verdict");

    // ── 2. phase-5 tests ────────────────────────────────────────────────────────────────────────
    Console.WriteLine("ts scripts gate — 2. phase-5 tests (tools/tsnet/scripts-tests)");
    var testsDir = Path.Combine(root, "tools", "tsnet", "scripts-tests");
    var tb = Gate.Exec("dotnet", new[] { "build", "-nologo", "-v", "q" }, testsDir);
    Gate.Check("test project builds (TS → C# through dotnet build)", tb.Ok, tb.Ok ? $"{tb.Seconds:0.0} s" : Errors(tb.Output));
    if (tb.Ok)
    {
        var run = Gate.Exec("dotnet", new[] { "run", "--no-build", "--", "--offscreen", "--size", "320x180", "--fixed-dt", "0.016667" }, testsDir, timeoutSeconds: 300);
        Gate.Check("tests ran to the end", Gate.Has(run.Output, "PHASE5 DONE"), run.Ok ? "PHASE5 DONE" : $"exit {run.ExitCode}: {Tail(run.Output)}");
        var got = run.Output.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.StartsWith('[')).ToList();
        int pass = 0, total = 0;
        foreach (var f in Directory.GetFiles(Path.Combine(testsDir, "scripts"), "phase5_*.ts").OrderBy(x => x, StringComparer.Ordinal))
        {
            total++;
            var text = File.ReadAllText(f);
            var m = Regex.Match(text, @"/\* expected:\n(.*?)\*/", RegexOptions.Singleline);
            var want = m.Success ? m.Groups[1].Value.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0).ToList() : new List<string>();
            var tag = want.Count > 0 ? want[0][..(want[0].IndexOf(']') + 1)] : "?";
            var have = got.Where(l => l.StartsWith(tag + " ") || l == tag).ToList();
            bool ok = want.Count > 0 && want.SequenceEqual(have);
            if (ok) pass++;
            else
            {
                Gate.Info($"FAIL {Path.GetFileName(f)}");
                for (int i = 0; i < Math.Max(want.Count, have.Count); i++)
                    if (i >= want.Count || i >= have.Count || want[i] != have[i]) { Gate.Info($"  want: {(i < want.Count ? want[i] : "(nothing)")}"); Gate.Info($"  have: {(i < have.Count ? have[i] : "(nothing)")}"); break; }
            }
        }
        Gate.Check("phase-5 script tests match their expected output", pass == total && total >= 8, $"{pass}/{total}");
    }

    // ── 3. the sample ───────────────────────────────────────────────────────────────────────────
    Console.WriteLine("ts scripts gate — 3. the sample (src/Examples/TsGame)");
    var sample = Path.Combine(root, "src", "Examples", "TsGame");
    var val = Gate.Exec(bdv, new[] { "validate", sample });
    Gate.Check("bdv validate understands the TS scripts", val.Ok && Gate.Has(val.Output, "VALIDATE PASS"), Gate.Text(val.Output, @"(VALIDATE [^\n]*)") ?? Errors(val.Output));
    var play = Gate.Exec("dotnet", new[] { "run", "--no-build", "--", "--offscreen", "--size", "640x360", "--fixed-dt", "0.016667", "--autoplay", "--report", "590",
        "--shot", Path.Combine(tmp, "sample.png"), "--frames", "600" }, sample, timeoutSeconds: 300);
    var rep = Gate.Text(play.Output, @"TSGAME (\{[^\n]*\})");
    Gate.Check("autoplay run reports its state", rep != null, rep != null ? "" : Tail(play.Output));
    if (rep != null)
    {
        var s = JsonNode.Parse(rep)!.AsObject();
        Gate.Info("state: " + rep);
        double pz = s["player"]?["z"]?.GetValue<double>() ?? 99;
        Gate.Check("player moved through the input map (Input.ActionPress → GetVector → CharacterController)", pz < -8, $"player z {pz} (start 5, past the gate at -6)");
        Gate.Check("coins collected (Area3D signal → TS handler, TS resource loot)", s["coins"]?.GetValue<double>() == 4 && s["score"]?.GetValue<double>() >= 4, $"coins {s["coins"]}, score {s["score"]}");
        Gate.Check("the key's signal opened the gate (scene connection, TS → TS, int → number)", s["gate"]?["state"]?.GetValue<string>() == "Open" && s["doorY"]?.GetValue<double>() > 3, $"gate {s["gate"]}, panel y {s["doorY"]}");
        Gate.Check("gate.Opened reached the TS autoload (connection to /root/Game)", s["doorsOpened"]?.GetValue<double>() == 1, $"doorsOpened {s["doorsOpened"]}");
        Gate.Check("exported values from the scene file", s["gate"]?["openTime"]?.GetValue<double>() == 0.8 && s["gate"]?["label"]?.GetValue<string>() == "North gate", $"{s["gate"]}");
        Gate.Check("the @Tool fence built its posts; groups", s["fencePosts"]?.GetValue<double>() == 6 && s["spinners"]?.GetValue<double>() == 1, $"posts {s["fencePosts"]}, spinners {s["spinners"]}");
        var msgs = s["messages"]?.AsArray().Select(x => x!.GetValue<string>()).ToList() ?? new();
        Gate.Check("promise + setTimeout on the engine's frames; signals to the C# HUD", msgs.Contains("Find the key, open the gate") && msgs.Contains("The gate is open") && msgs.Contains("All coins!"), string.Join(" | ", msgs));
    }

    if (!quick)
    {
        // ── 4. hot reload ───────────────────────────────────────────────────────────────────────
        Console.WriteLine("ts scripts gate — 4. hot reload (live host, scratch copy of the sample)");
        var copy = Path.Combine(tmp, "TsGame");
        CopyDir(sample, copy);
        var live = Path.Combine(root, "tools", "Live", "bin", "Release", "net10.0", "Live");
        var lb = Gate.Exec("dotnet", new[] { "build", Path.Combine(root, "tools", "Live"), "-c", "Release", "-v", "q", "--nologo" });
        if (!lb.Ok) throw new Exception("tools/Live build failed:\n" + Errors(lb.Output));
        int port = FreePort();
        var log = new List<string>();
        var host = Start(live, new[] { copy, "--offscreen", "--port", port.ToString(), "--", "--autoplay", "--report", "20", "--fixed-dt", "0.016667", "--size", "320x180" }, copy, log);
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(120) };
        JsonObject Get(string q) => JsonNode.Parse(http.GetStringAsync($"http://127.0.0.1:{port}{q}").GetAwaiter().GetResult())!.AsObject();
        int Count(string needle) { lock (log) return log.Count(l => l.Contains(needle)); }
        bool WaitFor(Func<bool> cond, double seconds) { var sw = Stopwatch.StartNew(); while (sw.Elapsed.TotalSeconds < seconds) { if (cond()) return true; if (host.HasExited) return false; Thread.Sleep(50); } return cond(); }
        // a headless host loads each build and steps it on /shot (the report prints at frame 20)
        void Shoot() { try { Get($"/shot?out={Uri.EscapeDataString(Path.Combine(tmp, "live.png"))}&frames=30&size=320x180"); } catch (Exception e) { lock (log) log.Add("[gate] shot: " + e.Message); } }
        var cold = Stopwatch.StartNew();
        WaitFor(() => { try { return Get("/status")["build"] != null; } catch { return false; } }, 180);
        Shoot();
        bool up = WaitFor(() => Count("TSGAME ") > 0, 30);
        Gate.Check("live host builds and runs the TS project", up, up ? $"first report after {cold.ElapsedMilliseconds} ms ({LastLine(log, "] build ")})" : string.Join("\n", log.TakeLast(15)));
        if (up)
        {
            var gm = Path.Combine(copy, "scripts", "GameManager.ts");
            var original = File.ReadAllText(gm);
            int builds = Count("] build ");
            File.WriteAllText(gm, original.Replace("'Find the key, open the gate'", "'Hot reloaded!'"));
            var sw = Stopwatch.StartNew();
            bool rebuilt = WaitFor(() => Count("] build ") > builds, 30);
            double buildMs = sw.Elapsed.TotalMilliseconds;
            var buildLine = LastLine(log, "] build ");
            var ms = Gate.Float(buildLine, @"build \d+ ok\s+(\d+) ms");
            Shoot();
            bool reloaded = WaitFor(() => { lock (log) return log.Any(l => l.Contains("TSGAME ") && l.Contains("Hot reloaded!")); }, 30);
            Gate.Info($"edit → rebuilt in {buildMs:0} ms wall ({buildLine.Trim()}); new code reporting after {sw.ElapsedMilliseconds} ms");
            Gate.Check("a .ts save rebuilds incrementally within the budget", rebuilt && ms > 0 && ms < ReloadBudgetMs && Regex.IsMatch(buildLine, @"\b[12]/\d+ files parsed"), $"{ms:0} ms build (budget {ReloadBudgetMs}), {buildLine.Trim()}");
            Gate.Check("hot reload: the new code runs", reloaded, reloaded ? "report shows the edited message" : "no report with the edit");

            // a TypeScript error at a known line
            var lines = original.Split('\n').ToList();
            int target = lines.FindIndex(l => l.Contains("this.frames++;"));
            lines[target] = lines[target].Replace("this.frames++;", "this.frames = 'many';");
            builds = Count("] build ");
            File.WriteAllText(gm, string.Join('\n', lines));
            WaitFor(() => Count("] build ") > builds, 30);
            var errs = Get("/errors");
            var errText = errs["errors"]?.ToJsonString() ?? "";
            var want = $"scripts/GameManager.ts({target + 1},";
            Gate.Check("a TS type error is reported at its .ts line", errs["ok"]?.GetValue<bool>() == false && errText.Contains(want) && errText.Contains("TS2322"), Gate.Text(errText, @"(scripts/GameManager\.ts\([^""]*)") ?? errText);
            // the last good build still serves shots (marked stale)
            JsonObject? shot = null;
            try { shot = Get($"/shot?out={Uri.EscapeDataString(Path.Combine(tmp, "stale.png"))}&frames=5&size=320x180"); } catch (Exception e) { lock (log) log.Add("[gate] " + e.Message); }
            Gate.Check("the last good build keeps running", shot?["stale"]?.GetValue<bool>() == true && shot?["build"] != null && !host.HasExited, shot?.ToJsonString() is { } sj ? sj[..Math.Min(200, sj.Length)] : string.Join(" | ", log.TakeLast(5)));
            builds = Count("] build ");
            File.WriteAllText(gm, original);
            bool fixedOk = WaitFor(() => { var l = LastLine(log, "] build "); return Count("] build ") > builds && l.Contains(" ok "); }, 30);
            Gate.Check("fixing the error recovers", fixedOk, LastLine(log, "] build ").Trim());
        }
        try { http.GetStringAsync($"http://127.0.0.1:{port}/stop").Wait(5000); } catch { }
        if (!host.WaitForExit(10000)) { try { host.Kill(true); } catch { } }

        // ── 5. the editor ───────────────────────────────────────────────────────────────────────
        Console.WriteLine("ts scripts gate — 5. the editor (headless editor on the scratch copy)");
        EditorChecks(copy, live);

        // ── 6. tools/bdv ────────────────────────────────────────────────────────────────────────
        Console.WriteLine("ts scripts gate — 6. tools/bdv new-script --ts");
        var ns = Gate.Exec(bdv, new[] { "new-script", copy, "Lamp", "--ts" });
        var nr = Gate.Exec(bdv, new[] { "new-resource", copy, "LampColor", "warm", "--ts" });
        var nc = Gate.Exec(bdv, new[] { "new-scene", copy, "lamp", "--script", "Lamp" });
        bool files = File.Exists(Path.Combine(copy, "scripts", "Lamp.ts")) && File.Exists(Path.Combine(copy, "scripts", "LampColor.ts")) && File.Exists(Path.Combine(copy, "resources", "warm.res.json"));
        Gate.Check("new-script / new-resource --ts and new-scene --script", ns.Ok && nr.Ok && nc.Ok && files, $"{ns.Output.Trim().Split('\n')[0]} · {nr.Output.Trim().Split('\n').Last()}");
        // the copy's csproj references the engine by a path relative to src/Examples: point it at the engine
        var csproj = Directory.GetFiles(copy, "*.csproj")[0];
        File.WriteAllText(csproj, File.ReadAllText(csproj).Replace("../../BdvEngine/BdvEngine.csproj", Path.Combine(root, "src", "BdvEngine", "BdvEngine.csproj"))
            .Replace("../../BdvEngine.Editor/BdvEngine.Editor.csproj",
                Path.Combine(root, "src", "BdvEngine.Editor", "BdvEngine.Editor.csproj"))
            .Replace("../../../tools/tsnet/BdvTsScripts.targets", Path.Combine(root, "tools", "tsnet", "BdvTsScripts.targets")));
        var v2 = Gate.Exec(bdv, new[] { "validate", copy });
        Gate.Check("the new TS script + resource validate", v2.Ok && Gate.Has(v2.Output, "VALIDATE PASS"), Gate.Text(v2.Output, @"(VALIDATE [^\n]*)") ?? Errors(v2.Output));
    }

    exit = Gate.Report("TSSCRIPTS PASS", "TSSCRIPTS FAIL");
}
catch (Exception e)
{
    Console.Error.WriteLine("gate error: " + e);
    Gate.Check("gate ran", false, e.Message);
    exit = Gate.Report("TSSCRIPTS PASS", "TSSCRIPTS FAIL");
}
finally
{
    foreach (var p in started) { try { if (!p.HasExited) p.Kill(true); } catch { } }
    try { Directory.Delete(tmp, true); } catch { }
}
return exit;

// ── the editor part ─────────────────────────────────────────────────────────────────────────────
void EditorChecks(string project, string live)
{
    int port = FreePort();
    var log = new List<string>();
    var ed = Start(live, new[] { "--editor", project, "--offscreen", "--port", port.ToString() }, project, log);
    var http = new HttpClient { Timeout = TimeSpan.FromSeconds(120) };
    string GetText(string q) => http.GetStringAsync($"http://127.0.0.1:{port}{q}").GetAwaiter().GetResult();
    try
    {
        var sw = Stopwatch.StartNew();
        string tree = "";
        while (sw.Elapsed.TotalSeconds < 180)
        {
            try { tree = GetText("/editor/tree"); if (tree.Contains("Fence")) break; } catch { }
            if (ed.HasExited) break;
            Thread.Sleep(300);
        }
        Gate.Check("editor opens the TS project", tree.Contains("Fence"), tree.Length > 0 ? $"tree {tree.Length} chars" : string.Join("\n", log.TakeLast(10)));
        Gate.Check("the @Tool fence ran in edit mode (its posts are in the tree)", Regex.Matches(tree, "Post\\d").Count >= 6, $"{Regex.Matches(tree, "Post\\d").Count} posts");
        EditorExtra(GetText, http, port, project);
    }
    finally
    {
        try { http.GetStringAsync($"http://127.0.0.1:{port}/stop").Wait(5000); } catch { }
        if (!ed.WaitForExit(10000)) { try { ed.Kill(true); } catch { } }
    }
}

// The editor's HTTP API on TS scripts: exports (types / ranges / groups / enums / references), the @Tool script in edit
// mode, set → save → reload, sources opening the .ts, TS errors linked in the console, New Script (TypeScript).
void EditorExtra(Func<string, string> get, HttpClient http, int port, string project)
{
    JsonObject J(string q) => JsonNode.Parse(get(q))!.AsObject();
    string Str(JsonNode? n) => n?.ToString() ?? "";
    // an exported row of a node's script (or a resource): /editor/exports
    Dictionary<string, JsonObject> Rows(JsonObject script) => script["exports"]!.AsArray().Select(x => x!.AsObject()).ToDictionary(x => Str(x["name"]));
    JsonObject Script(string path, string type) => J($"/editor/exports?path={Uri.EscapeDataString(path)}&script={type}")["scripts"]![0]!.AsObject();
    string Names(JsonNode? arr) => string.Join(",", arr?.AsArray().Select(Str) ?? Enumerable.Empty<string>());
    bool Wait(Func<bool> cond, double seconds) { var sw = Stopwatch.StartNew(); while (sw.Elapsed.TotalSeconds < seconds) { try { if (cond()) return true; } catch { } Thread.Sleep(100); } try { return cond(); } catch { return false; } }
    int LineOf(string file, string needle) => Array.FindIndex(File.ReadAllLines(file), l => l.Contains(needle)) + 1;
    var doorTs = Path.Combine(project, "scripts", "Door.ts");
    bool IsDoorTs(JsonNode? f) => Str(f).EndsWith("/scripts/Door.ts") && File.Exists(Str(f));   // (/var vs /private/var: compare the tail)

    // ── (a) the Inspector's view of TS exports: types, ranges, groups, tooltips, enums, references ──
    var door = Script("Main/Gate", "Door");
    var d = Rows(door);
    var ot = d["OpenTime"]; var st = d["State"];
    Gate.Check("editor: a TS script's exports (Door: range, group, tooltip, enum, node ref)",
        Str(door["language"]) == "typescript" && Str(door["source"]?["relative"]) == "scripts/Door.ts" && Str(door["fullName"]) == "TsGame.Door"
        && Str(ot["type"]) == "float" && Math.Abs(ot["min"]!.GetValue<double>() - 0.1) < 1e-4 && ot["max"]!.GetValue<double>() == 5
        && Str(ot["group"]) == "Motion" && Str(ot["tooltip"]) == "Seconds to open" && Str(ot["widget"]) == "slider"
        && Str(st["kind"]) == "Enum" && Str(st["clrType"]) == "TsGame.DoorState" && Names(st["enumNames"]) == "Closed,Opening,Open" && Str(st["widget"]) == "combo"
        && Str(d["Panel"]["kind"]) == "Node" && Str(d["Panel"]["widget"]) == "node-picker",
        $"OpenTime {ot["type"]} {ot["min"]}..{ot["max"]} group {ot["group"]} · State {st["clrType"]} [{Names(st["enumNames"])}] · Panel {d["Panel"]["kind"]}");
    var coin = Rows(Script("Main/Coins/Coin1", "Coin"));
    var fence = Script("Main/Fence", "Fence");
    var loot = J("/editor/exports?res=res://resources/loot/key.res.json")["scripts"]![0]!.AsObject();
    var tags = Rows(loot)["Tags"];
    Gate.Check("editor: TS enum / TS resource class / string[] exports; @Tool flag",
        Names(coin["Kind"]["enumNames"]) == "Gold,Key" && Str(coin["Loot"]["kind"]) == "Resource" && Str(coin["Loot"]["type"]) == "LootTable"
        && Str(coin["Loot"]["file"]) == "res://resources/loot/common.res.json" && Str(coin["Loot"]["widget"]) == "resource-picker"
        && Str(loot["type"]) == "LootTable" && Str(tags["kind"]) == "Array" && Str(tags["type"]) == "string[]" && Str(tags["elementType"]) == "string"
        && Names(tags["value"]?["items"]) == "key,gold" && fence["tool"]?.GetValue<bool>() == true && Rows(fence)["Posts"]["type"]!.ToString() == "int",
        $"Coin.Kind [{Names(coin["Kind"]["enumNames"])}] · Coin.Loot {coin["Loot"]["type"]} = {coin["Loot"]["file"]} · LootTable.Tags {tags["type"]} = [{Names(tags["value"]?["items"])}] · Fence tool {fence["tool"]}");

    // ── (c) a @Tool script ran in edit mode: its posts exist, are not part of the scene file, and follow an edit ──
    var mode = J("/editor/mode");
    var posts = J("/editor/tree?filter=Post")["nodes"]!.AsArray().Select(x => x!.AsObject()).Where(x => Regex.IsMatch(Str(x["path"]), @"^Main/Fence/Post\d+$")).ToList();
    bool builtByTool = posts.Count == 6 && posts.All(p => p["toolBuilt"]?.GetValue<bool>() == true && Str(p["site"]).StartsWith("scripts/Fence.ts:"));
    J("/editor/set?path=Main/Fence&member=Fence.Posts&value=8");
    bool grew = Wait(() => J("/editor/tree?filter=Post8")["matched"]!.GetValue<int>() == 1, 10);
    J("/editor/undo");
    bool shrank = Wait(() => J("/editor/tree?filter=Post7")["matched"]!.GetValue<int>() == 0, 10);
    Gate.Check("editor: the @Tool script runs in edit mode (posts built from scripts/Fence.ts, rebuilt on an edit)",
        Str(mode["mode"]) == "edit" && mode["scriptsActive"]?.GetValue<bool>() == false && builtByTool && grew && shrank,
        $"mode {mode["mode"]}, scripts {(mode["scriptsActive"]?.GetValue<bool>() == true ? "on" : "off")}, {posts.Count} tool-built posts at {Str(posts.FirstOrDefault()?["site"])}, Posts=8 → Post8 {grew}, undo → {shrank}");

    // ── (b) edit exported values (a float, an enum, a TS resource's string[]), save, reload from disk ──
    J("/editor/set?path=Main/Gate&member=Door.OpenTime&value=2.5");
    J("/editor/set?path=Main/Gate&member=Door.State&value=Opening");
    J("/editor/set?path=Main/Coins/Coin1&member=Coin.Loot.Tags&value=" + Uri.EscapeDataString("[\"gold\",\"shiny\"]"));
    var tag1 = Str(J("/editor/get?path=Main/Coins/Coin1&member=" + Uri.EscapeDataString("Coin.Loot.Tags[1]"))["value"]);
    bool dirty = J("/editor/scene")["dirty"]?.GetValue<bool>() == true;
    J("/editor/save");
    var sceneText = File.ReadAllText(Path.Combine(project, "scenes", "main.scene.json"));
    var lootText = File.ReadAllText(Path.Combine(project, "resources", "loot", "common.res.json"));
    bool written = Regex.IsMatch(sceneText, @"""openTime""\s*:\s*2\.5") && Regex.IsMatch(sceneText, @"""state""\s*:\s*""Opening""") && Regex.IsMatch(lootText, @"""tags""\s*:\s*\[\s*""gold""\s*,\s*""shiny""\s*\]");
    J("/editor/open?scene=res://scenes/main.scene.json&force=1");
    var back = Rows(Script("Main/Gate", "Door"));
    bool reloaded = back["OpenTime"]["value"]!.GetValue<double>() == 2.5 && Str(back["State"]["value"]) == "Opening" && back["OpenTime"]["overridden"]?.GetValue<bool>() == true
                    && J("/editor/scene")["dirty"]?.GetValue<bool>() == false;
    Gate.Check("editor: set TS exports → save → file → reload round-trips (float, enum, string[] in a TS resource)",
        dirty && tag1 == "shiny" && written && reloaded,
        $"dirty {dirty}, Tags[1] {tag1}, file {(written ? "has openTime 2.5, state Opening, tags" : "missing values")}, reloaded OpenTime {back["OpenTime"]["value"]} State {back["State"]["value"]}");

    // ── (e) a script's source is its .ts (never obj/tsnet), at the class line; Ctrl+click across TS modules ──
    var src = J("/editor/scriptsource?type=Door&show=1");
    var fsrc = J("/editor/scriptsource?type=Fence");
    var esrc = J("/editor/scriptsource?type=DoorState");
    var hud = J("/editor/scriptsource?type=Hud");
    int smoothLine = LineOf(doorTs, "smoothstep(this");
    int smoothCol = File.ReadAllLines(doorTs)[smoothLine - 1].IndexOf("smoothstep(this", StringComparison.Ordinal) + 1;
    var def = J($"/editor/source?file={Uri.EscapeDataString(doorTs)}&line={smoothLine}&col={smoothCol}&radius=0&def=1");
    var site = J("/editor/inspect?path=Main/Fence/Post1");
    Gate.Check("editor: script sources open the .ts (class line; enums; C# next to TS; go to definition; creation sites)",
        Str(src["relative"]) == "scripts/Door.ts" && src["line"]!.GetValue<int>() == LineOf(doorTs, "export class Door") && Str(src["language"]) == "typescript"
        && IsDoorTs(src["panel"]?["file"]) && !Str(src["file"]).Contains("/obj/")
        && Str(fsrc["relative"]) == "scripts/Fence.ts" && Str(fsrc["text"]).StartsWith("export class Fence")
        && Str(esrc["relative"]) == "scripts/Door.ts" && esrc["line"]!.GetValue<int>() == LineOf(doorTs, "export enum DoorState")
        && Str(hud["relative"]) == "scripts/Hud.cs" && Str(hud["language"]) == "csharp"
        && def["definition"]?.GetValue<bool>() == true && Str(def["panel"]?["file"]).EndsWith("scripts/lib/ease.ts")
        && Str(site["creation"]?["where"]).StartsWith("scripts/Fence.ts:") && site["toolBuilt"]?.GetValue<bool>() == true,
        $"Door → {src["relative"]}:{src["line"]} · Fence → {fsrc["relative"]}:{fsrc["line"]} · DoorState → {esrc["relative"]}:{esrc["line"]} · Hud → {hud["relative"]} · smoothstep → {Path.GetFileName(Str(def["panel"]?["file"]))}:{def["panel"]?["line"]} · Post1 created at {site["creation"]?["where"]}");

    // ── (d) a TypeScript error in the editor's console: a link to its .ts line; fixing it recovers ──
    var original = File.ReadAllText(doorTs);
    int errLine = LineOf(doorTs, "this.t = Math.min(");
    var lines = original.Split('\n');
    lines[errLine - 1] = lines[errLine - 1].Replace("this.t = Math.min(", "this.t = 'oops' + Math.min(");
    int buildBefore = J("/editor/build")["id"]?.GetValue<int>() ?? 0;
    File.WriteAllText(doorTs, string.Join('\n', lines));
    JsonObject? broken = null;
    Wait(() => { var b = J("/editor/build"); if ((b["id"]?.GetValue<int>() ?? 0) > buildBefore && b["compiling"]?.GetValue<bool>() != true) { broken = b; return true; } return false; }, 60);
    var err = broken?["errors"]?.AsArray().Select(x => x!.AsObject()).FirstOrDefault(e => Str(e["file"]) == "scripts/Door.ts");
    var links = J("/editor/console?n=400&links=1")["links"]?.AsArray().Select(x => x!.AsObject()).ToList() ?? new();
    bool consoleLink = links.Any(l => Str(l["file"]) == "scripts/Door.ts" && l["line"]!.GetValue<int>() == errLine && IsDoorTs(l["resolved"]));
    Gate.Check("editor: a TS error links to its .ts line (build errors + console)",
        broken?["buildOk"]?.GetValue<bool>() == false && err != null && err["line"]!.GetValue<int>() == errLine && Str(err["code"]).StartsWith("TS")
        && err["link"]?.GetValue<bool>() == true && IsDoorTs(err["resolved"]) && consoleLink,
        err != null ? $"{err["text"]} → {err["relative"]}:{err["line"]}:{err["col"]}, console link {consoleLink}" : (broken?.ToJsonString() ?? "no new build"));
    int buildBroken = broken?["id"]?.GetValue<int>() ?? buildBefore;
    File.WriteAllText(doorTs, original);
    bool recovered = Wait(() => { var b = J("/editor/build"); return (b["id"]?.GetValue<int>() ?? 0) > buildBroken && b["buildOk"]?.GetValue<bool>() == true; }, 60)
                     && Wait(() => J("/editor/exports?path=Main/Gate&script=Door")["scripts"] != null, 60);
    Gate.Check("editor: fixing the .ts recovers", recovered, Str(J("/editor/build")["id"]));

    // ── (f) New Script in TypeScript: created from the template, compiled, attached; one class per name ──
    var taken = JsonNode.Parse(get("/editor/new?kind=script-ts&name=Hud"))!.AsObject();   // scripts/Hud.cs: C# and TS share the namespace
    var made = J("/editor/new?kind=script-ts&name=Lantern&attach=Main/Spinner");
    JsonObject? lantern = null;
    bool attached = Wait(() => (lantern = J("/editor/exports?path=Main/Spinner")["scripts"]!.AsArray().Select(x => x!.AsObject()).FirstOrDefault(x => Str(x["type"]) == "Lantern")) != null, 60);
    Gate.Check("editor: New Script (TypeScript) → scripts/Lantern.ts, compiled and attached; a taken name is refused",
        taken["ok"]?.GetValue<bool>() == false && Str(taken["error"]).Contains("scripts/Hud.cs") && !File.Exists(Path.Combine(project, "scripts", "Hud.ts"))
        && Str(made["language"]) == "typescript"
        && File.Exists(Path.Combine(project, "scripts", "Lantern.ts")) && attached && Str(lantern?["source"]?["relative"]) == "scripts/Lantern.ts"
        && lantern != null && Rows(lantern)["Speed"]["max"]!.GetValue<double>() == 10,
        $"Hud: {taken["error"]} · Lantern: scripts/{Path.GetFileName(Str(made["file"]))} attached {attached}");
}

Process Start(string exe, string[] a, string cwd, List<string> log)
{
    var psi = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = cwd };
    foreach (var x in a) psi.ArgumentList.Add(x);
    var p = Process.Start(psi)!;
    p.OutputDataReceived += (_, e) => { if (e.Data != null) lock (log) log.Add(e.Data); };
    p.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (log) log.Add(e.Data); };
    p.BeginOutputReadLine(); p.BeginErrorReadLine();
    started.Add(p);
    return p;
}

static string LastLine(List<string> log, string needle) { lock (log) return log.LastOrDefault(l => l.Contains(needle)) ?? ""; }
static string Errors(string output) => string.Join(" | ", output.Split('\n').Where(l => l.Contains("error")).Select(l => l.Trim()).Distinct().Take(6));
static string Tail(string output) => string.Join(" | ", output.Split('\n').Where(l => l.Trim().Length > 0).TakeLast(6));

static void CopyDir(string from, string to)
{
    Directory.CreateDirectory(to);
    foreach (var f in Directory.GetFiles(from)) File.Copy(f, Path.Combine(to, Path.GetFileName(f)), true);
    foreach (var d in Directory.GetDirectories(from))
    {
        var n = Path.GetFileName(d);
        if (n is "bin" or "obj" || n.StartsWith('.')) continue;
        CopyDir(d, Path.Combine(to, n));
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
