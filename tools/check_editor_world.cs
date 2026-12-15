#:project GateKit/GateKit.csproj
// [wyrdmark-editor] Open-world editor tools gate (docs/native/editor_world.md): World Map, Streaming, Physics 3D, Navigation,
// Instancing, Gallery and the Data Tables workflows, driven over HTTP like an agent, on three projects in turn:
//   wyrdmark  the WYRDMARK P0 game (its EditorExt providers): every panel opens without an error; the map is WYRDMARK's
//             (727 placed locations, the mapgen raster); teleport to a pin and to coordinates moves the editor camera onto
//             the ground; data: an edit lands in the live registry (the running sim reads it, POST /eval) and undo restores the
//             file's bytes and the live value; a row added → the registry has it; every table round-trips through its C#
//             records; the diff against a reference copy finds exactly the changes; "take" applies one; the gallery lists
//             every manifest (counts = port-assets) and renders an exported model's thumbnail; spawn + undo
//   malleus   MALLEUS (no providers: the generic fallbacks): every panel opens; the map is a top-down capture of the scene;
//             teleport works
//   rig       tools/EditorWorldRig (WYRDMARK's real worldgen + exported veg on the engine terrain, streamer, InstancePool,
//             Physics3D, nav, ChunkStore): every system shows real numbers, every overlay draws lines, GPU-vs-CPU visible sets
//             match, a ray probe hits the ground, a nav path is found, the editor camera streams the world where it flies
//   rig-gl    the rig again on OpenGL (--gl): the overlays and panels on the fallback backend
// Shots (editor window + viewport) go to --shots (default: wyrdmark/shots/engine-editor). Every phase runs on --port (5342).
//
//   ~/dev/bdv-mal/tools/onelock.sh build dotnet build tools/Live -c Release       (first: the gate does not build)
//   ~/dev/bdv-mal/tools/onelock.sh game dotnet run tools/check_editor_world.cs -- [--only wyrdmark,malleus,rig,rig-gl] [--ts-export]
using System.Diagnostics;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using GateKit;

Gate.TimeoutSeconds = 3600;
var root = Gate.Root;
var argv = Environment.GetCommandLineArgs();
string? Arg(string k) { int i = Array.IndexOf(argv, k); return i >= 0 && i + 1 < argv.Length ? argv[i + 1] : null; }
var only = (Arg("--only") ?? "wyrdmark,malleus,rig,rig-gl").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet();
int port = int.TryParse(Arg("--port"), out var pp) ? pp : 5342;
var shots = Arg("--shots") ?? Path.Combine(Environment.GetEnvironmentVariable("HOME")!, "Desktop/Work/bdv-architect/wyrdmark/shots/engine-editor");
bool tsExport = argv.Contains("--ts-export");
Directory.CreateDirectory(shots);
var tmp = Path.Combine(Path.GetTempPath(), $"bdv-editor-world-gate-{Environment.ProcessId}");
Directory.CreateDirectory(tmp);
var live = Path.Combine(root, "tools", "Live", "bin", "Release", "net10.0", "Live");
if (!File.Exists(live)) { Console.Error.WriteLine($"build tools/Live first (onelock build): {live} missing"); return 2; }
var http = new HttpClient { Timeout = TimeSpan.FromSeconds(600) };
string Esc(string s) => Uri.EscapeDataString(s);
string S(JsonNode? n) => n?.ToString() ?? "";
double D(JsonNode? n) => n == null || !double.TryParse(n.ToString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) ? double.NaN : v;
int I(JsonNode? n) => n == null || !int.TryParse(n.ToString(), out var v) ? 0 : v;
bool B(JsonNode? n) => n?.ToString() is "true" or "True";
string Md5(string f) => Convert.ToHexString(MD5.HashData(File.ReadAllBytes(f)));
var log = new List<string>();

JsonObject Get(string q)
{
    var r = http.GetAsync($"http://127.0.0.1:{port}{q}").GetAwaiter().GetResult();
    var body = r.Content.ReadAsStringAsync().GetAwaiter().GetResult();
    try { return JsonNode.Parse(body)!.AsObject(); } catch { return new JsonObject { ["ok"] = false, ["error"] = body.Length > 300 ? body[..300] : body }; }
}
JsonObject E(string q) => Get("/editor/" + q);
bool Get0(string url) { try { http.GetAsync(url).Wait(TimeSpan.FromSeconds(2)); return true; } catch { return false; } }
JsonObject Eval(string code)
{
    var r = http.PostAsync($"http://127.0.0.1:{port}/eval?timeout=20", new StringContent(code)).GetAwaiter().GetResult();
    var body = r.Content.ReadAsStringAsync().GetAwaiter().GetResult();
    JsonObject res;
    try { res = JsonNode.Parse(body)!.AsObject(); } catch { res = new JsonObject { ["ok"] = false, ["error"] = body }; }
    // a run that died on the eval (main's 2026-11-26 warning: a stale Live.deps.json without Jolt) must not be fed more evals:
    // a headless host would start a fresh crashing run per eval. Check the host's /status and stop here.
    if (res["ok"]?.GetValue<bool>() != true)
    {
        var st = Get("/status");
        if (S(st["state"]) != "running") throw new Exception($"the run is '{st["state"]}' after an eval ({S(res["error"])}) — rebuild tools/Live (delete Live.deps.json first)");
    }
    return res;
}
bool Ok(JsonObject j) => j["ok"]?.GetValue<bool>() != false && j["error"] == null;
void Frames(int n) => Thread.Sleep(Math.Clamp(n * 40, 80, 3000));   // (real frames: the game keeps playing; /editor/step would pause it)
void Wait(double s) => Thread.Sleep((int)(s * 1000));

Process? host = null;
bool plainHost = false;
Process Start(string target, string[] gameArgs, int nodesAtLeast, string home)
{
    var psi = new ProcessStartInfo(live) { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = root };
    psi.Environment["BDV_EDITOR_HOME"] = home;
    // the backend is this phase's, not GateKit's default (it exports BDV_BACKEND=gl to children unless BDV_GATE_BACKEND says otherwise)
    psi.Environment["BDV_BACKEND"] = gameArgs.Contains("--gl") ? "gl" : "webgpu";
    foreach (var a in new[] { target, "--editor", "--offscreen", "--size", "1600x1000", "--port", port.ToString(), "--" }.Concat(gameArgs)) psi.ArgumentList.Add(a);
    var p = Process.Start(psi)!;
    host = p;   // (assigned at once: the finally's Stop() ends it even when it never comes up)
    p.OutputDataReceived += (_, e) => { if (e.Data != null) lock (log) log.Add(e.Data); };
    p.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (log) log.Add(e.Data); };
    p.BeginOutputReadLine(); p.BeginErrorReadLine();
    var sw = Stopwatch.StartNew();
    while (sw.Elapsed.TotalSeconds < 900)
    {
        if (p.HasExited) throw new Exception($"the host exited ({p.ExitCode})");
        try { var st = E("state"); if (Ok(st) && I(st["nodes"]) >= nodesAtLeast && I(st["frame"]) > 30) { Gate.Info($"{target} up after {sw.Elapsed.TotalSeconds:0} s ({st["nodes"]} nodes, backend {Get("/status")["run"]?["backend"]})"); return p; } } catch { }
        Thread.Sleep(1000);
    }
    throw new Exception($"{target}: the editor did not come up");
}
/// <summary>A game's own build run with its in-process editor (--editor) and the editor API on BDV_STATUS_PORT (no live host):
/// MALLEUS, whose split Sim does not compile into one assembly under this snapshot's live host (Target.cs, port-kernel).</summary>
Process StartPlain(string exe, string cwd, string[] gameArgs, int nodesAtLeast, string home)
{
    // (2026-11-27, main) build the game's Release first: the gate only checked that the exe existed, and main's was a day old —
    // from before BDV_STATUS_PORT — so the editor never answered. Incremental: a no-op when it is up to date. Through onelock's
    // build lock (this gate holds a game slot; builds have their own).
    var csproj = Directory.GetFiles(cwd, "*.csproj").FirstOrDefault();
    if (csproj != null)
    {
        var onelock = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "dev/bdv-mal/tools/onelock.sh");
        var bpsi = File.Exists(onelock) ? new ProcessStartInfo(onelock) : new ProcessStartInfo("dotnet");
        if (File.Exists(onelock)) { bpsi.ArgumentList.Add("build"); bpsi.ArgumentList.Add("dotnet"); }
        foreach (var a in new[] { "build", csproj, "-c", "Release", "-v", "q", "-nologo" }) bpsi.ArgumentList.Add(a);
        bpsi.RedirectStandardOutput = true; bpsi.RedirectStandardError = true;
        using var b = Process.Start(bpsi)!;
        string bout = b.StandardOutput.ReadToEnd() + b.StandardError.ReadToEnd();
        b.WaitForExit();
        if (b.ExitCode != 0) throw new Exception($"building {Path.GetFileName(csproj)} -c Release failed:\n" + string.Join("\n", bout.Split('\n').Where(l => l.Contains(" error ")).Take(8)));
        Gate.Info($"{Path.GetFileName(csproj)} Release built (up to date or rebuilt)");
    }
    if (!File.Exists(exe)) throw new Exception($"{exe} missing: build it first (onelock build dotnet build … -c Release)");
    var psi = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = cwd };
    psi.Environment["BDV_EDITOR_HOME"] = home;
    psi.Environment["BDV_STATUS_PORT"] = port.ToString();
    psi.Environment["BDV_HIDDEN"] = "1";
    psi.Environment["BDV_BACKEND"] = "webgpu";
    foreach (var a in gameArgs) psi.ArgumentList.Add(a);
    var p = Process.Start(psi)!;
    host = p; plainHost = true;   // (the finally's Stop() kills it, by PID, even when it never comes up)
    p.OutputDataReceived += (_, e) => { if (e.Data != null) lock (log) log.Add(e.Data); };
    p.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (log) log.Add(e.Data); };
    p.BeginOutputReadLine(); p.BeginErrorReadLine();
    var sw = Stopwatch.StartNew();
    while (sw.Elapsed.TotalSeconds < 600)
    {
        if (p.HasExited) throw new Exception($"{Path.GetFileName(exe)} exited ({p.ExitCode})");
        try { var st = E("state"); if (Ok(st) && I(st["nodes"]) >= nodesAtLeast && I(st["frame"]) > 30) { Gate.Info($"{Path.GetFileName(exe)} (plain run, in-process editor) up after {sw.Elapsed.TotalSeconds:0} s ({st["nodes"]} nodes)"); return p; } } catch { }
        Thread.Sleep(1000);
    }
    throw new Exception($"{exe}: the editor did not come up");
}
void Stop()
{
    if (plainHost && host != null) { try { host.Kill(true); } catch { } host.WaitForExit(20_000); host = null; plainHost = false; return; }   // (our own child, by PID)
    if (host == null) return;
    try { http.GetStringAsync($"http://127.0.0.1:{port}/stop").Wait(TimeSpan.FromSeconds(20)); } catch { }
    if (!host.WaitForExit(30_000)) { try { host.Kill(true); } catch { } }   // (our own child: by PID)
    host = null;
}

string[] WorldPanels = { "worldmap", "streaming", "physics3d", "nav", "instancing", "gallery", "datatables" };

/// <summary>Focus each world panel (every one draws a few frames) and check none threw.</summary>
void PanelsOpen(string project)
{
    foreach (var k in WorldPanels) { E($"focus?panel={k}"); Frames(4); }
    E("focus?panel=viewport"); Frames(4);   // (World Map and Gallery share the Viewport's dock: the game renders only while it shows)
    var ps = E("world/panels")["panels"] as JsonArray ?? new JsonArray();
    var mine = ps.Where(p => WorldPanels.Contains(S(p?["key"]))).ToList();
    var errs = mine.Where(p => S(p?["error"]).Length > 0).Select(p => $"{p!["key"]}: {p["error"]}").ToList();
    Gate.Check($"{project}: the world panels open", mine.Count == WorldPanels.Length && mine.All(p => I(p?["draws"]) > 0) && errs.Count == 0,
        errs.Count > 0 ? string.Join(" | ", errs) : string.Join(", ", mine.Select(p => $"{p!["key"]} {p["draws"]}")));
}

string Shot(string name, string what = "editor")
{
    var outp = Path.Combine(shots, name + ".png");
    var r = E($"screenshot?what={what}&out={Esc(outp)}");
    Gate.Info($"shot {name}: {r["width"]}×{r["height"]} σ {r["stddev"]}");
    return outp;
}

int exit = 0;
try
{
    if (Get0($"http://127.0.0.1:{port}/status")) throw new Exception($"port {port} is in use (another host?) — stop it first");
    // ═══════════════════════════════════════════ WYRDMARK ═══════════════════════════════════════════
    if (only.Contains("wyrdmark"))
    {
        Console.WriteLine("── WYRDMARK (src/Examples/Wyrdmark, its EditorExt providers)");
        host = Start("src/Examples/Wyrdmark", new[] { "--quick", "gloam", "--seed", "1234" }, 1, Path.Combine(tmp, "home-wm"));
        var routes = E("routes")["routes"] as JsonObject;
        Gate.Check("routes registered", routes != null && new[] { "world", "worldmap", "streaming", "physics3d", "nav", "instancing", "gallery", "data" }.All(r => routes.ContainsKey(r)), string.Join(" ", routes?.Select(kv => kv.Key) ?? Array.Empty<string>()));
        var ws = E("world/state");
        Gate.Check("providers found in the game", S(ws["maps"]).Contains("WYRDMARK world") && S(ws["galleries"]).Contains("WYRDMARK port-assets") && S(ws["dataSources"]).Contains("WYRDMARK data"),
            $"maps {ws["maps"]?.ToJsonString()} · galleries {ws["galleries"]?.ToJsonString()} · data {ws["dataSources"]?.ToJsonString()} · assemblies {ws["assemblies"]?.ToJsonString()}");
        PanelsOpen("WYRDMARK");

        // ── world map ──
        E("focus?panel=worldmap");
        JsonObject map = E("worldmap");
        var sw = Stopwatch.StartNew();
        while (!B(map["raster"]) && sw.Elapsed.TotalSeconds < 120) { Wait(1); map = E("worldmap"); }
        var cats = map["categories"] as JsonObject ?? new JsonObject();
        int locs = cats.Where(kv => kv.Key != "spawn").Sum(kv => I(kv.Value));
        Gate.Check("map: WYRDMARK's disc, 727 locations", !B(map["fallback"]) && S(map["provider"]).Contains("seed 1234") && locs == 727 && I(cats["spawn"]) == 1,
            $"{map["provider"]}: {locs} location pins in {cats.Count} categories + spawn; bounds {map["bounds"]?.ToJsonString()}");
        Gate.Check("map: the mapgen raster", B(map["raster"]) && D(map["rasterStddev"]) > 10, $"{map["size"]}² in {map["rasterMs"]} ms (cached {map["rasterCached"]}), luminance σ {map["rasterStddev"]}");
        var rasterPng = Path.Combine(tmp, "wm_raster.png");
        E($"worldmap/raster?out={Esc(rasterPng)}");
        var desc = E("worldmap/describe?x=0&z=0");
        Gate.Check("map: hover describes the spot", S(desc["describe"]).Length > 3 && !double.IsNaN(D(desc["height"])), $"(0, 0): {desc["describe"]} · ground {desc["height"]}");
        var pin = (E("worldmap/pins?filter=loomstones&limit=1")["pins"] as JsonArray)?[0];
        var tp = E($"worldmap/teleport?pin={Esc(S(pin?["id"]))}");
        var cam = E("camera");
        var tgt = cam["orbitTarget"] as JsonArray;
        double px = D(pin?["x"]), pz = D(pin?["z"]);
        bool atPin = tgt != null && Math.Abs(D(tgt[0]) - px) < 0.5 && Math.Abs(D(tgt[2]) - pz) < 0.5;
        Gate.Check("teleport to a pin (editor camera)", S(tp["moved"]) == "camera" && atPin && S(cam["mode"]) == "editor", $"{pin?["label"]} ({px:0.0}, {pz:0.0}) → orbit target {tgt?.ToJsonString()}, camera {cam["position"]?.ToJsonString()}");
        var tp2 = E("worldmap/teleport?x=-3200&z=2600&player=1");
        var h2 = D(E("worldmap/describe?x=-3200&z=2600")["height"]);
        var tgt2 = E("camera")["orbitTarget"] as JsonArray;
        Gate.Check("teleport to coordinates, onto the ground", tgt2 != null && Math.Abs(D(tgt2[0]) + 3200) < 0.5 && Math.Abs(D(tgt2[2]) - 2600) < 0.5 && Math.Abs(D(tgt2[1]) - h2) < 0.6,
            $"player=1 → moved {tp2["moved"]} (P0 has no player) · target {tgt2?.ToJsonString()} · ground {h2:0.00}");
        E("worldmap/view?fit=1"); Frames(6);
        Shot("editor_worldmap_wyrdmark");

        // ── data: a live edit reaches the running sim ──
        var items = Path.Combine(root, "src/Examples/Wyrdmark/Data/items.json");
        var backup = Path.Combine(tmp, "items.json.bak");
        File.Copy(items, backup, true);
        var md5 = Md5(items);
        try
        {
            var schema = E($"data/schema?file={Esc(items)}");
            Gate.Check("data: typed by the C# records", S(schema["clrType"]).EndsWith("ItemsFile"), $"{schema["clrType"]} (match {schema["match"]})");
            var before = Eval("Reg.Items.Get(\"chest_rags\").Equip.Armor");
            var set = E($"data/set?file={Esc(items)}&path={Esc("items[chest_rags].equip.armor")}&value=3");
            var after = Eval("Reg.Items.Get(\"chest_rags\").Equip.Armor");
            Gate.Check("data: an edit lands in the live registry", S(set["applied"]) == "in-place" && D(after["value"]) == 3 && D(before["value"]) == 1,
                $"items[chest_rags].equip.armor {before["value"]} → set ({set["applied"]}: {set["note"]}) → the sim reads {after["value"]}");
            var set2 = E($"data/set?file={Esc(items)}&path={Esc("items[chest_rags].durability")}&value=333");
            var dur = Eval("Reg.Items.Get(\"chest_rags\").Durability");
            Gate.Check("data: a top-level field too", S(set2["applied"]) == "in-place" && D(dur["value"]) == 333, $"durability → {dur["value"]}");
            var rt = E($"data/roundtrip?file={Esc(items)}");
            Gate.Check("data: the edited file still round-trips", B(rt["equal"]), $"{rt["type"]}: {rt["count"]} differences in {rt["ms"]} ms");
            E("undo"); E("undo");
            var restored = Eval("Reg.Items.Get(\"chest_rags\").Equip.Armor");
            Gate.Check("data: undo restores the file and the live value", Md5(items) == md5 && D(restored["value"]) == 1, $"md5 {(Md5(items) == md5 ? "equal" : "DIFFERENT")} · armor {restored["value"]}");
            var dup = E($"data/duplicate?file={Esc(items)}&path={Esc("items[chest_rags]")}&id=chest_rags_gate");
            var has = Eval("Reg.Items.Has(\"chest_rags_gate\")");
            Gate.Check("data: an added row enters the registry", B(has["value"]) && S(dup["applied"]) == "reload", $"duplicate → {dup["applied"]} · Reg.Items.Has(chest_rags_gate) = {has["value"]}");
            E("undo");
            Gate.Check("data: undo removes the row from the file", Md5(items) == md5, Md5(items) == md5 ? "bytes equal" : "bytes differ");

            // every table round-trips through its records (the editor's check = the game's --selftest data)
            var files = (E("data/files")["files"] as JsonArray ?? new JsonArray()).Select(f => S(f?["path"])).Where(f => f.Contains("/Wyrdmark/Data/") && !f.EndsWith("_export.json")).ToList();
            var bad = new List<string>(); int rows = 0;
            foreach (var f in files)
            {
                var r = E($"data/roundtrip?file={Esc(f)}");
                if (!B(r["equal"])) bad.Add($"{Path.GetFileName(f)}: {r["count"]} {r["error"]} {(r["diffs"] as JsonArray)?.FirstOrDefault()?.ToJsonString()}");
                rows++;
            }
            Gate.Check("data: every table round-trips (C#)", files.Count >= 25 && bad.Count == 0, bad.Count > 0 ? string.Join(" | ", bad.Take(4)) : $"{files.Count} tables JSON-equal through their records");

            // the diff against a reference copy: one changed value + one removed row, exactly
            var refDir = Path.Combine(tmp, "ref");
            Directory.CreateDirectory(refDir);
            var refText = File.ReadAllText(items).Replace("\"id\":\"legs_rags\",\"name\":\"Rag Breeches\"", "\"id\":\"legs_rags\",\"name\":\"Rag Breeches (TS)\"");
            var lines = refText.Split('\n').ToList();
            int helm = lines.FindIndex(l => l.Contains("\"id\":\"helm_leather\""));
            if (helm > 0) lines.RemoveAt(helm);
            File.WriteAllText(Path.Combine(refDir, "items.json"), string.Join('\n', lines));
            E($"data/reference?dir={Esc(refDir)}");
            var diff = E($"data/diff?file={Esc(items)}");
            var ch = diff["changes"] as JsonArray ?? new JsonArray();
            bool named = ch.Any(c => S(c?["path"]) == "items[legs_rags].name" && S(c?["kind"]) == "changed");
            bool row = ch.Any(c => S(c?["path"]) == "items[helm_leather]" && S(c?["kind"]) == "row only ours");
            Gate.Check("data: diff vs the reference copy", I(diff["count"]) == 2 && named && row, string.Join(" · ", ch.Select(c => $"{c?["path"]} {c?["kind"]}")));
            var take = E($"data/take?file={Esc(items)}&path={Esc("items[legs_rags].name")}");
            var nameLive = Eval("Reg.Items.Get(\"legs_rags\").Name");
            Gate.Check("data: take the reference value", S(nameLive["value"]) == "Rag Breeches (TS)" && I(E($"data/diff?file={Esc(items)}")["count"]) == 1, $"{take["applied"]} → the sim reads \"{nameLive["value"]}\"");
            E("undo");
            E("data/reference?clear=1");
            Gate.Check("data: undo after take", Md5(items) == md5, Md5(items) == md5 ? "bytes equal" : "bytes differ");
            if (tsExport)
            {
                E("data/reference?refresh=1");
                var sw2 = Stopwatch.StartNew(); JsonObject rs;
                do { Wait(2); rs = E("data/reference"); } while (B(rs["refreshing"]) && sw2.Elapsed.TotalSeconds < 300);
                var td = E($"data/diff?file={Esc(items)}");
                Gate.Check("data: diff vs the TS game's export", !B(rs["refreshing"]) && td["count"] != null, $"{rs["note"]} · items.json: {td["count"]} differences vs the TS export ({td["kinds"]?.ToJsonString()})");
            }
            E($"data/open?file={Esc(items)}&path={Esc("items[chest_rags]")}");
            E("focus?panel=datatables"); Frames(4);
            Shot("editor_datatables_wyrdmark");
        }
        finally
        {
            if (Md5(items) != md5) { File.Copy(backup, items, true); Gate.Info("items.json restored from the backup"); }
        }

        // ── gallery: the exported assets ──
        var gal = E("gallery?wait=1");
        var src = (gal["sources"] as JsonArray)?.FirstOrDefault(s => S(s?["name"]) == "WYRDMARK port-assets");
        var gc = src?["categories"] as JsonObject ?? new JsonObject();
        var expect = new Dictionary<string, int> { ["pieces"] = 241, ["creatures"] = 87, ["veg"] = 106, ["items"] = 513, ["props"] = 186, ["projectiles"] = 48, ["ships"] = 4, ["dungeons"] = 8, ["hero"] = 2 };
        Gate.Check("gallery: every manifest of port-assets", expect.All(kv => I(gc[kv.Key]) == kv.Value), string.Join(" · ", gc.Select(kv => $"{kv.Key} {kv.Value}")));
        var th = E("gallery/thumb?source=WYRDMARK%20port-assets&category=veg&id=birch");
        Gate.Check("gallery: an exported model's thumbnail", File.Exists(S(th["file"])) && D(th["stddev"]) > 4 && D(th["coverage"]) > 0.03, $"birch → {Path.GetFileName(S(th["file"]))} σ {th["stddev"]}, {D(th["coverage"]) * 100:0}% covered ({th["state"]})");
        var th2 = E("gallery/thumb?source=WYRDMARK%20port-assets&category=creatures&id=storvald");
        Gate.Check("gallery: a creature thumbnail", File.Exists(S(th2["file"])) && D(th2["stddev"]) > 4, $"storvald σ {th2["stddev"]}");
        int undo0 = I(E("state")["undo"]);
        var sp = E("gallery/spawn?source=WYRDMARK%20port-assets&category=pieces&id=wood_wall_2x2");
        bool spawned = S(sp["node"]).Length > 0 && Ok(E($"inspect?path={Esc(S(sp["node"]))}"));
        E("undo");
        Gate.Check("gallery: spawn into the scene + undo", spawned && I(E("state")["undo"]) == undo0, $"{sp["by"]} → {sp["node"]} at {sp["at"]?.ToJsonString()}");
        E("gallery/select?source=WYRDMARK%20port-assets&category=creatures&id=storvald"); Frames(30);
        Shot("editor_gallery_wyrdmark");
        E("focus?panel=streaming"); E("focus?panel=viewport"); Frames(4); Shot("editor_streaming_wyrdmark");
        Stop();
    }

    // ═══════════════════════════════════════════ MALLEUS ═══════════════════════════════════════════
    if (only.Contains("malleus"))
    {
        Console.WriteLine("── MALLEUS (src/Examples/Malleus, no providers: the generic fallbacks)");
        // (the live host cannot compile MALLEUS in this snapshot: Malleus.Sim's sources go into the game's assembly and
        //  duplicate an internal type — port-kernel's Target.cs change compiles siblings as their own assembly. Its own build runs
        //  the same editor in-process.)
        host = StartPlain(Path.Combine(root, "src/Examples/Malleus/bin/Release/net10.0/Malleus"), Path.Combine(root, "src/Examples/Malleus"),
            new[] { "--editor", "--quick", "church", "--size", "1600x1000" }, 300, Path.Combine(tmp, "home-mal"));
        plainHost = true;
        PanelsOpen("MALLEUS");
        E("focus?panel=worldmap");
        var map = E("worldmap"); var sw = Stopwatch.StartNew();
        while (!B(map["raster"]) && sw.Elapsed.TotalSeconds < 60) { Frames(3); map = E("worldmap"); }
        Gate.Check("MALLEUS map: the scene from above", B(map["fallback"]) && B(map["raster"]) && D(map["rasterStddev"]) > 5, $"{map["provider"]}: bounds {map["bounds"]?.ToJsonString()}, {map["rasterMs"]} ms, σ {map["rasterStddev"]} · {map["pins"]} pins");
        var b = map["bounds"] as JsonArray;
        double cx = (D(b?[0]) + D(b?[2])) / 2, cz = (D(b?[1]) + D(b?[3])) / 2;
        var tp = E($"worldmap/teleport?x={cx:0.#}&z={cz:0.#}");
        var tgt = E("camera")["orbitTarget"] as JsonArray;
        Gate.Check("MALLEUS teleport (editor camera)", S(tp["moved"]) == "camera" && tgt != null && Math.Abs(D(tgt[0]) - cx) < 1 && Math.Abs(D(tgt[2]) - cz) < 1, $"→ {tgt?.ToJsonString()}");
        E("focus?panel=viewport");
        var st = E("streaming"); var ph = E("physics3d"); var gal = E("gallery?wait=1");
        Gate.Check("MALLEUS: the debug panels answer", st["streamers"] is JsonArray && ph["worlds"] is JsonArray && gal["sources"] is JsonArray,
            $"{(st["streamers"] as JsonArray)?.Count} streamers · {(ph["worlds"] as JsonArray)?.Count} physics worlds · gallery {(gal["sources"] as JsonArray)?.Select(x => x?["name"]?.ToString()).FirstOrDefault()}");
        E("focus?panel=worldmap"); E("worldmap/view?fit=1"); Frames(8);
        Shot("editor_worldmap_malleus");
        Stop();
    }

    // ═══════════════════════════════════════════ the rig ═══════════════════════════════════════════
    foreach (var backend in new[] { "rig", "rig-gl" })
    {
        if (!only.Contains(backend)) continue;
        bool gl = backend == "rig-gl";
        string tag = gl ? "rig/GL" : "rig";
        Console.WriteLine($"── {tag} (tools/EditorWorldRig: WYRDMARK's worldgen + exported veg on the engine's open-world systems){(gl ? " — OpenGL" : "")}");
        var rigArgs = new List<string> { "--seed", "1234", "--biome", "gloam", "--still" };
        if (gl) rigArgs.Add("--gl");
        host = Start("tools/EditorWorldRig", rigArgs.ToArray(), 50, Path.Combine(tmp, "home-rig" + (gl ? "-gl" : "")));
        Frames(30);
        if (!gl) PanelsOpen("rig");
        var st = E("streaming");
        var stream = (st["streamers"] as JsonArray)?.FirstOrDefault(s => S(s?["name"]) == "rig");
        var layers = stream?["layers"] as JsonArray ?? new JsonArray();
        int res(string id) => I(layers.FirstOrDefault(l => S(l?["id"]) == id)?["resident"]);
        Gate.Check($"{tag}: streamer layers resident", res("physics.hf") > 20 && res("veg.zones") > 40, string.Join(" · ", layers.Select(l => $"{l?["id"]} {l?["resident"]}/{l?["wanted"]} (prep {l?["prepareMsAvg"]} ms, build {l?["buildMsAvg"]} ms)")) + $" · frame {stream?["frameMs"]} ms (p95 {stream?["frameMsP95"]}, budget {stream?["budgetMs"]})");
        Gate.Check($"{tag}: terrain + chunk store", I(st["terrains"]) == 1 && I(st["stores"]) == 1, $"{st["terrains"]} terrain, {st["stores"]} store");
        var stores = E("streaming/stores")["stores"] as JsonArray;
        Gate.Check($"{tag}: the store's saved chunks", I(stores?[0]?["chunks"]) > 0 && D(stores?[0]?["bytesOnDisk"]) > 0, $"{stores?[0]?["chunks"]} chunks ({stores?[0]?["sections"]?.ToJsonString()}), {stores?[0]?["bytesOnDisk"]} B on disk");
        var ph = (E("physics3d")["worlds"] as JsonArray)?.FirstOrDefault();
        Gate.Check($"{tag}: physics census", I(ph?["static"]) >= 7 && I(ph?["dynamic"]) >= 40 && I(ph?["heightfields"]) > 20 && I(ph?["characters"]) == 14,
            $"{ph?["bodies"]} bodies: {ph?["static"]} static ({ph?["heightfields"]} heightfields), {ph?["dynamic"]} dynamic ({ph?["sleeping"]} asleep), {ph?["characters"]} characters · step {ph?["stepMs"]} ms (characters {ph?["charactersMs"]})");
        var baseAt = Eval("EditorWorldRig.Rig.Base");
        var bp = baseAt["value"] as JsonObject;
        double bx = D(bp?["x"]), by = D(bp?["y"]), bz = D(bp?["z"]);
        var ray = E($"physics3d/rayworld?ox={bx + 10:0.##}&oy={by + 60:0.##}&oz={bz + 10:0.##}&dx=0&dy=-1&dz=0&mask=terrain");
        var hit = (ray["results"] as JsonArray)?[0];
        Gate.Check($"{tag}: ray probe hits the levelled ground", B(hit?["hit"]) && Math.Abs(D((hit?["point"] as JsonArray)?[1]) - by) < 0.25, $"{hit?["what"]} at {hit?["point"]?.ToJsonString()} (base y {by:0.00})");
        var instState = E("instancing");
        var inst = (instState["pools"] as JsonArray)?.FirstOrDefault();
        if (!gl && !B(inst?["gpu"])) Gate.Info($"(instancing: gpu={inst?["gpu"]?.ToJsonString()} forceCpu={instState["forceCpu"]} multiDraws={instState["multiDraws"]} backend={Get("/status")["run"]?["backend"]} state={E("state")["camera"]} viewport={E("state")["viewport"]})");
        Gate.Check($"{tag}: instance pool", I(inst?["instances"]) > 2000 && (inst?["prototypes"] as JsonArray)?.Count > 30 && I(inst?["draws"]) > 0,
            $"{inst?["instances"]} instances in {inst?["chunks"]} chunks, {(inst?["prototypes"] as JsonArray)?.Count} prototypes, {inst?["groups"]} groups, {inst?["draws"]} + {inst?["shadowDraws"]} draws ({(B(inst?["gpu"]) ? "GPU" : "CPU")} cull, prepare {inst?["prepareMs"]} ms)");
        E("instancing/check"); Frames(6);
        JsonObject ic = E("instancing"); var sw = Stopwatch.StartNew();
        while (B(ic["checkPending"]) && sw.Elapsed.TotalSeconds < 30) { Frames(3); ic = E("instancing"); }
        Gate.Check($"{tag}: visible sets GPU = CPU", S(ic["lastCheck"]).Contains("mismatches=0") && S(ic["lastCheck"]).Contains("overflow=0") || gl, gl ? $"(GL: CPU path) {ic["lastCheck"]}" : S(ic["lastCheck"]));
        var nav = E("nav");
        var path = E($"nav/path?ax={bx - 24:0.##}&ay={by:0.##}&az={bz - 24:0.##}&bx={bx + 24:0.##}&by={by:0.##}&bz={bz + 24:0.##}");
        Gate.Check($"{tag}: nav mesh, agents, a path", I((nav["meshes"] as JsonArray)?[0]?["polys"]) > 5 && I(nav["agents"]) == 10 && B(path["found"]),
            $"{(nav["meshes"] as JsonArray)?[0]?["polys"]} polys · {nav["agents"]} agents ({nav["arrived"]} arrived) · corner to corner: {path["corners"]} corners, {path["length"]} m in {path["ms"]} ms");
        // every overlay draws
        E("world/overlay?name=all&on=1"); E("camera?mode=editor"); E($"worldmap/teleport?x={bx:0.#}&z={bz:0.#}"); E("camera?distance=70&pitch=-38&yaw=35"); Frames(10);
        var ov = (E("world/state")["overlays"] as JsonArray ?? new JsonArray());
        var counts = ov.ToDictionary(o => S(o?["key"]), o => I(o?["lines"]));
        Gate.Check($"{tag}: every overlay draws", new[] { "streaming", "terrain", "physics", "instancing", "nav" }.All(k => counts.GetValueOrDefault(k) > 10), string.Join(" · ", counts.Select(kv => $"{kv.Key} {kv.Value:N0}")));
        var vshot = Shot(gl ? "rig_overlays_viewport_gl" : "rig_overlays_viewport", "viewport");
        // cost: the overlays' collection + the editor UI, sampled over a few seconds with everything on, then off
        (double Ui, double Frame, double Render, double Collect) Sample()
        {
            var ui = new List<double>(); var fr = new List<double>(); var rd = new List<double>(); var co = new List<double>();
            for (int k = 0; k < 12; k++)
            {
                Wait(0.25);
                var stt = E("stats"); ui.Add(D(stt["uiMs"])); fr.Add(D(stt["lastFrameMs"])); rd.Add(D(stt["gameRenderMs"]));
                co.Add((E("world/state")["overlays"] as JsonArray ?? new JsonArray()).Sum(o => D(o?["ms"])));
            }
            static double Med(List<double> v) { v.Sort(); return v[v.Count / 2]; }
            return (Med(ui), Med(fr), Med(rd), Med(co));
        }
        var on = Sample();
        int lines = I(E("world/state")["lines"]);
        E("world/overlay?name=all&on=0"); var off = Sample(); E("world/overlay?name=all&on=1");
        Gate.Info("overlay collection: " + string.Join(" · ", (E("world/state")["overlays"] as JsonArray ?? new JsonArray()).Select(o => $"{o?["key"]} {I(o?["lines"]):N0} lines {D(o?["ms"]):0.00} ms")));
        Gate.Info($"cost ({tag}, medians): overlays on — {lines:N0} lines, collect {on.Collect:0.00} ms, editor UI {on.Ui:0.00} ms, game render {on.Render:0.00} ms, frame {on.Frame:0.0} ms · off — UI {off.Ui:0.00} ms, render {off.Render:0.00} ms, frame {off.Frame:0.0} ms");
        if (!gl)
        {
            foreach (var (key, name) in new[] { ("physics", "physics"), ("nav", "nav"), ("instancing", "instancing"), ("streaming", "streaming") })
            {
                E("world/overlay?name=all&on=0"); E($"world/overlay?name={key}&on=1"); E($"focus?panel={(key == "physics" ? "physics3d" : key)}"); E("focus?panel=viewport"); Frames(8);
                Shot($"rig_editor_{name}");
            }
            E("world/overlay?name=all&on=0");
            // the editor camera streams the world where it goes
            E("streaming/focus?on=1");
            double fx = bx + 900, fz = bz - 300;
            E($"worldmap/teleport?x={fx:0.#}&z={fz:0.#}");
            var sw3 = Stopwatch.StartNew(); bool near = false; JsonArray? chunks = null;
            int zx = (int)Math.Floor(fx / 64), zz = (int)Math.Floor(fz / 64);
            while (sw3.Elapsed.TotalSeconds < 40 && !near)
            {
                Frames(10);
                chunks = E("streaming/chunks?layer=veg.zones&limit=5000")["chunks"] as JsonArray;
                near = chunks?.Any(c => I(c?["x"]) == zx && I(c?["z"]) == zz && S(c?["phase"]) == "ready") == true;
            }
            var st2 = (E("streaming")["streamers"] as JsonArray)?.FirstOrDefault();
            Gate.Check($"{tag}: the editor camera streams the world", near && B(st2?["editorFocus"]), $"zone ({zx}, {zz}) 950 m from the base ready after {sw3.Elapsed.TotalSeconds:0.0} s · foci {st2?["foci"]}");
            E("world/overlay?name=streaming&on=1"); E("focus?panel=worldmap"); E($"worldmap/view?x={bx:0}&z={bz:0}&ppm=0.35"); Frames(10);
            Shot("rig_editor_worldmap_streaming");
            E("streaming/focus?on=0");
        }
        Stop();
    }
}
catch (Exception e)
{
    Console.Error.WriteLine($"gate error: {e}");
    lock (log) foreach (var l in log.TakeLast(80)) Console.Error.WriteLine("  | " + l);
    exit = 1;
}
finally { Stop(); }
if (exit != 0) Gate.Check("the gate ran to its end", false, "an exception stopped it (above)");
int verdict = Gate.Report("check_editor_world: PASS", "check_editor_world: FAIL");
if (verdict != 0 || exit != 0) lock (log) foreach (var l in log.TakeLast(60).Where(l => l.Contains("rror") || l.Contains("xception") || l.Contains("[editor]"))) Console.Error.WriteLine("  | " + l);
return verdict != 0 ? verdict : exit;
