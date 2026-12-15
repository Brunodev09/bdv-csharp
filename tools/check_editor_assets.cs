#:project GateKit/GateKit.csproj
// Editor feature-panel gate: Assets, Dev Views, Data Tables, Code
// (src/BdvEngine.Editor/Editor/{Assets,DevViews,Data,Code};
// docs/EDITOR_ASSETS.md).
//
//   dotnet run tools/check_editor_assets.cs            (from the repo root; headless, no window)
//
// Starts a headless editor host on Netherreign and drives the new panels over HTTP like an agent would:
//   assets   list counts per kind; a model thumbnail rendered, non-trivial, cached on disk and served from the cache;
//            texture / material / audio thumbnails; model facts; the game-style C# snippet; instance + undo;
//            60 thumbnails through the frame-sliced pipeline stay cheap per frame
//   views    the dev-view list (every [DevView] class) + presets ≥ 100; running one returns a screenshot; back to game
//   data     a power's mana cost: set → saved (one line changed) → applied in the running game → undo restores the
//            bytes and the live value (on a temp copy of powers.json: the game's assets are shared originals)
//   code     go to definition of CharacterModels = its file:line; references of GameData.Load ≥ the call sites
//   Starter  (a temp copy) its .res.json resource: typed schema, set → live resource updated → undo
// The editor home (layout, thumbnails) is a fresh temp folder: the user's ~/.bdv-editor is never touched.
using System.Diagnostics;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using GateKit;

Gate.TimeoutSeconds = 1800;
var root = Gate.Root;
var tmp = Path.Combine(Path.GetTempPath(), $"bdv-editor-assets-gate-{Environment.ProcessId}");
Directory.CreateDirectory(tmp);
var home = Path.Combine(tmp, "home");
var netherSrc = Path.Combine(root, "src", "Examples", "Netherreign");

Console.WriteLine("editor assets gate — building tools/Live (Release)");
var build = Process.Start(new ProcessStartInfo("dotnet", $"build \"{Path.Combine(root, "tools", "Live")}\" -c Release -v q --nologo") { RedirectStandardOutput = true, RedirectStandardError = true })!;
var bo = build.StandardOutput.ReadToEndAsync(); var be = build.StandardError.ReadToEndAsync();
build.WaitForExit();
if (build.ExitCode != 0) { Console.Error.WriteLine(bo.Result + be.Result); return 1; }
var live = Path.Combine(root, "tools", "Live", "bin", "Release", "net10.0", "Live");

// ── fixtures: a temp copy of powers.json (data edits) and of the Starter project (resource edits) ──
var powers = Path.Combine(tmp, "data", "powers.json");
Directory.CreateDirectory(Path.GetDirectoryName(powers)!);
File.Copy(Path.Combine(netherSrc, "assets", "data", "powers.json"), powers);
var starter = Path.Combine(tmp, "Starter");
CopyTree(Path.Combine(root, "src", "Examples", "Starter"), starter);

int port = FreePort();
var log = new List<string>();
var psi = new ProcessStartInfo(live) { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = root };
psi.Environment["BDV_EDITOR_HOME"] = home;
foreach (var a in new[] { "src/Examples/Netherreign", "--editor", "--offscreen", "--size", "1600x1000", "--port", port.ToString(), "--", "--quick", "--seed", "7" })
    psi.ArgumentList.Add(a);
var host = LiveGuard.Start(psi, "editor host", maxSeconds: 1200);   // [wyrdmark-kernel] bounded
host.OutputDataReceived += (_, e) => { if (e.Data != null) lock (log) log.Add(e.Data); };
host.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (log) log.Add(e.Data); };
host.BeginOutputReadLine(); host.BeginErrorReadLine();
var http = new HttpClient { Timeout = TimeSpan.FromSeconds(600) };
string Esc(string s) => Uri.EscapeDataString(s);
JsonObject Get(string q) => JsonNode.Parse(http.GetStringAsync($"http://127.0.0.1:{port}{q}").GetAwaiter().GetResult())!.AsObject();
JsonObject E(string q) => Get("/editor/" + q);
bool Ok(JsonObject j) => j["ok"]?.GetValue<bool>() == true;
string S(JsonNode? n) => n?.ToString() ?? "";
double D(JsonNode? n) => n == null ? double.NaN : double.Parse(n.ToString(), System.Globalization.CultureInfo.InvariantCulture);
string Md5(string f) => Convert.ToHexString(MD5.HashData(File.ReadAllBytes(f)));

JsonObject? WaitEditor(Func<JsonObject, bool> ready, int seconds)
{
    var sw = Stopwatch.StartNew();
    while (sw.Elapsed.TotalSeconds < seconds)
    {
        try { var st = E("state"); if (Ok(st) && ready(st)) return st; } catch { }
        Thread.Sleep(1000);
    }
    return null;
}

int exit = 1;
try
{
    var sw0 = Stopwatch.StartNew();
    var state = WaitEditor(st => (st["nodes"]?.GetValue<int>() ?? 0) > 1000, 1500);
    Gate.Info($"editor up after {sw0.Elapsed.TotalSeconds:0} s");
    Gate.Check("Netherreign opens in the editor", state != null, state != null ? $"{state["nodes"]} nodes" : "timed out");
    var routes = E("routes")["routes"] as JsonObject;
    Gate.Check("feature routes registered", routes != null && new[] { "assets", "devviews", "data", "code" }.All(r => routes.ContainsKey(r)), string.Join(" ", routes?.Select(kv => kv.Key) ?? Array.Empty<string>()));

    // ═══ assets ═══
    var list = E("assets/list?limit=0");
    var counts = list["allCounts"] as JsonObject ?? new JsonObject();
    int C(string k) => counts[k]?.GetValue<int>() ?? 0;
    Gate.Check("asset list: counts per kind", C("model") >= 800 && C("texture") >= 1000 && C("material") >= 500 && C("audio") >= 300 && C("data") >= 300,
        $"{list["total"]} files in {list["scanMs"]} ms — " + string.Join(", ", counts.Select(kv => $"{kv.Key} {kv.Value}")));
    var oak = E("assets/list?filter=models/bst_bear_v&kind=model&limit=5");
    Gate.Check("asset filter (text + kind)", (oak["matched"]?.GetValue<int>() ?? 0) == 4, $"{oak["matched"]} matches for models/bst_bear_v");

    const string model = "assets/models/bst_bear_v0.glb";
    // regen=1: the Assets panel is open from the start and may have made this one in the background already
    var t1 = E($"assets/thumb?path={Esc(model)}&regen=1");
    var thumbFile = S(t1["thumb"]);
    Gate.Check("model thumbnail rendered, non-trivial", Ok(t1) && t1["cached"]?.GetValue<bool>() == false && D(t1["stddev"]) > 10 && D(t1["coverage"]) > 0.05,
        $"{t1["width"]}x{t1["height"]}, luminance σ {t1["stddev"]}, {D(t1["coverage"]) * 100:0}% covered, {t1["renderMs"]} ms");
    var t2 = E($"assets/thumb?path={Esc(model)}");
    Gate.Check("thumbnail cached on disk by content hash", File.Exists(thumbFile) && thumbFile.StartsWith(Path.Combine(home, "thumbs"), StringComparison.Ordinal)
        && t2["cached"]?.GetValue<bool>() == true && S(t2["thumb"]) == thumbFile, $"{Path.GetFileName(thumbFile)} (hash {t1["hash"]}), second call cached={t2["cached"]}");
    foreach (var (kind, filter) in new[] { ("texture", "textures/"), ("material", "materials/"), ("audio", "audio/") })
    {
        var first = E($"assets/list?kind={kind}&filter={Esc(filter)}&limit=1")["items"]?[0]?["rel"];
        var t = E($"assets/thumb?path={Esc(S(first))}");
        Gate.Check($"{kind} thumbnail", Ok(t) && File.Exists(S(t["thumb"])) && D(t["coverage"]) > 0.01, $"{S(first)} → {t["width"]}x{t["height"]} {t["info"]}");
    }
    var info = E($"assets/info?path={Esc(model)}");
    int tris = info["model"]?["triangles"]?.GetValue<int>() ?? 0;
    Gate.Check("model facts (tris, materials)", tris > 100 && (info["model"]?["materials"] as JsonArray)?.Count > 0, $"{tris} tris, {info["model"]?["meshes"]} meshes, {(info["model"]?["materials"] as JsonArray)?.Count} materials");
    var snip = S(E($"assets/snippet?path={Esc(model)}")["csharp"]);
    Gate.Check("C# snippet in the game's style", snip == "Assets.Model(\"bst_bear_v0\", Ids.Gen)", snip);
    int undoBefore = E("state")["undo"]!.GetValue<int>();
    var inst = E($"assets/instance?path={Esc(model)}");
    var instPath = S(inst["node"]);
    bool existed = instPath.Length > 0 && Ok(E($"inspect?path={Esc(instPath)}"));
    E("undo");
    bool gone;
    try { gone = !Ok(E($"inspect?path={Esc(instPath)}")); } catch { gone = true; }
    Gate.Check("instance into the scene + undo", existed && gone && E("state")["undo"]!.GetValue<int>() == undoBefore, $"{instPath} at {inst["position"]?.ToJsonString()}, removed by undo");
    var ctx = S(E($"assets/context?path={Esc(model)}&nousages=1")["markdown"]);
    Gate.Check("asset context for Claude", ctx.Contains("## Asset: `res://assets/models/bst_bear_v0.glb`") && ctx.Contains("triangles"), $"{ctx.Length} chars");

    // frame-sliced pipeline: 60 model thumbnails requested like visible grid tiles
    E("assets/stats?reset=1");
    E("assets/prefetch?kind=model&offset=200&limit=60");
    var swp = Stopwatch.StartNew();
    JsonObject stats;
    do { Thread.Sleep(500); stats = E("assets/stats"); } while ((stats["pending"]?.GetValue<int>() ?? 0) > 0 && swp.Elapsed.TotalSeconds < 120);
    Gate.Check("60 thumbnails, one render per frame", (stats["pending"]?.GetValue<int>() ?? 1) == 0 && D(stats["avgRenderMs"]) < 8,
        $"in {swp.Elapsed.TotalSeconds:0.0} s; per render avg {stats["avgRenderMs"]} ms, max {stats["maxRenderMs"]} ms ({stats["phases"]}); panel {stats["panelMs"]} ms");

    // ═══ dev views ═══
    var dv = E("devviews");
    int views = dv["count"]?.GetValue<int>() ?? 0, presets = dv["presets"]?.GetValue<int>() ?? 0;
    int declared = Directory.EnumerateFiles(netherSrc, "*.cs", SearchOption.AllDirectories)
        .Where(f => !f.Contains("/bin/") && !f.Contains("/obj/")).Sum(f => File.ReadLines(f).Count(l => l.TrimStart().StartsWith("[DevView(", StringComparison.Ordinal)));
    Gate.Check("dev-view list = every [DevView] class", views == declared && views >= 40, $"{views} views (sources declare {declared}) in {(dv["modules"] as JsonObject)?.Count} modules");
    Gate.Check("views + presets ≥ 100 runnable entries", views + presets >= 100, $"{views} views + {presets} presets parsed from descriptions = {views + presets}");
    var shot = Path.Combine(tmp, "view_smoke.png");
    var run = E($"devviews/run?name=smoke&shot={Esc(shot)}");
    JsonObject? shotState = null;
    var swv = Stopwatch.StartNew();
    while (swv.Elapsed.TotalSeconds < 300)
    {
        Thread.Sleep(1500);
        try { var st = E("devviews/status"); if (st["shot"]?["done"]?.GetValue<bool>() == true && S(st["shot"]?["path"]) == shot) { shotState = st["shot"]!.AsObject(); break; } } catch { }
    }
    Gate.Check("running a dev view returns a screenshot", Ok(run) && shotState != null && File.Exists(shot) && D(shotState["stddev"]) > 8,
        shotState != null ? $"view smoke {shotState["width"]}x{shotState["height"]}, σ {shotState["stddev"]}, after {swv.Elapsed.TotalSeconds:0.0} s; thumb cached: {File.Exists(S(shotState["thumb"]))}" : "no shot");
    var back = E("devviews/back");
    var game = WaitEditor(st => (st["nodes"]?.GetValue<int>() ?? 0) > 1000, 600);
    var runArgs = S(E("devviews/status")["args"]);
    Gate.Check("back to the game", Ok(back) && game != null && runArgs == "--quick --seed 7", $"args {runArgs}");

    // ═══ data tables ═══
    string F = Esc(powers);
    string md5Before = Md5(powers);
    var schema = E($"data/schema?file={F}&path={Esc("POWER_LIST[0].levels[0]")}");
    Gate.Check("data schema from the game's classes", S(schema["clrType"]).EndsWith("GameData+PowersFile", StringComparison.Ordinal) && S(schema["fields"]?["mana"]) == "float",
        $"{schema["clrType"]} → {schema["type"]} (mana: {schema["fields"]?["mana"]}), loader {schema["loader"]}");
    var g0 = E($"data/get?file={F}&path={Esc("POWER_LIST[meteor].levels[0].mana")}");
    double mana0 = D(g0["value"]);
    var set = E($"data/set?file={F}&path={Esc("POWER_LIST[meteor].levels[0].mana")}&value={mana0 + 1}");
    var diff = File.ReadAllLines(powers).Zip(File.ReadAllLines(Path.Combine(netherSrc, "assets", "data", "powers.json"))).Count(p => p.First != p.Second);
    var g1 = E($"data/get?file={F}&path={Esc("POWER_LIST[meteor].levels[0].mana")}");
    Gate.Check("data edit saves (formatting kept)", Ok(set) && set["saved"]?.GetValue<bool>() == true && D(g1["onDisk"]) == mana0 + 1 && diff == 1,
        $"mana {mana0} → {g1["onDisk"]} on disk, {diff} line(s) differ");
    Gate.Check("data edit applies to the running game", S(set["applied"]) == "in-place" && D(set["live"]) == mana0 + 1 && D(g1["live"]) == mana0 + 1,
        $"applied {set["applied"]}, live GameData value {g1["live"]}");
    var undo = E("undo");
    var g2 = E($"data/get?file={F}&path={Esc("POWER_LIST[meteor].levels[0].mana")}");
    Gate.Check("data undo restores file + game", Ok(undo) && Md5(powers) == md5Before && D(g2["live"]) == mana0 && D(g2["onDisk"]) == mana0,
        $"{S(undo["undone"])}: disk {g2["onDisk"]}, live {g2["live"]}, bytes identical {Md5(powers) == md5Before}");
    var dup = E($"data/duplicate?file={F}&path={Esc("POWER_LIST[meteor]")}");
    int rows = dup["count"]?.GetValue<int>() ?? 0;
    E("undo");
    Gate.Check("duplicate a row + undo", rows > 0 && Md5(powers) == md5Before, $"{rows} rows after duplicate, bytes restored {Md5(powers) == md5Before}");
    var val = E($"data/validate?file={F}");
    Gate.Check("validation runs", Ok(val) && (val["errors"]?.GetValue<int>() ?? 1) == 0, $"{val["errors"]} errors, {val["warnings"]} warnings");

    // ═══ code navigation ═══
    var def = E("code/def?symbol=CharacterModels");
    var d0 = def["definitions"]?[0];
    var cmFile = Path.Combine(netherSrc, "Characters", "CharacterModels.cs");
    int cmLine = File.ReadLines(cmFile).Select((l, i) => (l, i)).First(x => x.l.Contains("class CharacterModels")).i + 1;
    Gate.Check("go to definition: CharacterModels", S(d0?["file"]) == cmFile && d0?["line"]?.GetValue<int>() == cmLine, $"{S(d0?["file"]).Replace(root + "/", "")}:{d0?["line"]} (expected :{cmLine})");
    var refs = E("code/refs?symbol=GameData.Load");
    int calls = Directory.EnumerateFiles(netherSrc, "*.cs", SearchOption.AllDirectories).Where(f => !f.Contains("/bin/") && !f.Contains("/obj/"))
        .Sum(f => File.ReadLines(f).Count(l => l.Contains("GameData.Load()", StringComparison.Ordinal)));
    int usages = refs["usages"]?.GetValue<int>() ?? 0;
    Gate.Check("find references: GameData.Load", usages >= calls && usages >= 5, $"{usages} usages (grep: {calls} call sites), {refs["filesBound"]}/{refs["filesScanned"]} files bound, {refs["ms"]} ms");
    var sym = E("code/symbols?q=CharacterMod&limit=5");
    Gate.Check("symbol search", S(sym["symbols"]?[0]?["name"]) == "CharacterModels", string.Join(", ", (sym["symbols"] as JsonArray ?? new JsonArray()).Select(s => S(s?["name"]))));
    var eng = E("code/def?symbol=Snapshot.Icon");
    Gate.Check("engine symbols resolve to engine sources", S(eng["definitions"]?[0]?["file"]).EndsWith("Graphics/Snapshot.cs", StringComparison.Ordinal), S(eng["definitions"]?[0]?["file"]).Replace(root + "/", ""));

    // ═══ Starter: a standard .res.json ═══
    var sw1 = Stopwatch.StartNew();
    var sr = Get($"/run?target={Esc(starter)}&args=&timeout=900");
    var sst = WaitEditor(st => S(st["project"]) == starter && (st["nodes"]?.GetValue<int>() ?? 0) > 5, 600);
    Gate.Check("Starter (temp copy) opens", sst != null, sst != null ? $"{sst["nodes"]} nodes after {sw1.Elapsed.TotalSeconds:0} s" : S(sr["error"]));
    var brute = Path.Combine(starter, "resources", "brute.res.json");
    string bmd5 = Md5(brute);
    var bs = E($"data/schema?file={Esc("resources/brute.res.json")}");
    var bg = E($"data/get?file={Esc("resources/brute.res.json")}&path=health");
    var bset = E($"data/set?file={Esc("resources/brute.res.json")}&path=health&value=12");
    var bg2 = E($"data/get?file={Esc("resources/brute.res.json")}&path=health");
    Gate.Check("Starter .res.json typed by its Resource", S(bs["resourceType"]).EndsWith("EnemyStats", StringComparison.Ordinal) && S(bs["fields"]?["health"]) == "int",
        $"{bs["resourceType"]}: {string.Join(", ", (bs["fields"] as JsonObject ?? new JsonObject()).Select(kv => $"{kv.Key} {kv.Value}"))}");
    Gate.Check("Starter .res.json edit: saved + live resource", Ok(bset) && D(bg2["onDisk"]) == 12 && S(bset["applied"]) == "resource" && D(bg2["live"]) == 12,
        $"health {bg["value"]} → disk {bg2["onDisk"]}, live {bg2["live"]} ({bset["applied"]}: {bset["note"]})");
    E("undo");
    var bg3 = E($"data/get?file={Esc("resources/brute.res.json")}&path=health");
    Gate.Check("Starter edit undone", Md5(brute) == bmd5 && D(bg3["live"]) == D(bg["value"]), $"bytes restored {Md5(brute) == bmd5}, live {bg3["live"]}");
    var sa = E("assets/list?limit=0");
    Gate.Check("Starter res:// assets listed", (sa["allCounts"]?["scene"]?.GetValue<int>() ?? 0) >= 5 && (sa["allCounts"]?["material"]?.GetValue<int>() ?? 0) >= 10,
        string.Join(", ", (sa["allCounts"] as JsonObject ?? new JsonObject()).Select(kv => $"{kv.Key} {kv.Value}")));
    var ssnip = S(E($"assets/snippet?path={Esc("scenes/enemy.scene.json")}")["csharp"]);
    Gate.Check("standard-project snippet", ssnip == "PackedScene.Load(\"res://scenes/enemy.scene.json\").Instantiate()", ssnip);
    var sctx = S(E($"data/context?file={Esc("resources/brute.res.json")}")["markdown"]);
    Gate.Check("data context for Claude", sctx.Contains("EnemyStats") && sctx.Contains("```json"), $"{sctx.Length} chars");

    var shotE = E($"screenshot?what=editor&out={Esc(Path.Combine(tmp, "editor.png"))}");
    Gate.Info($"screenshots and fixtures in {tmp}");
    // [wave 3] a WebGPU run of this gate must really host its runs on WebGPU (BDV_BACKEND=webgpu reaches the hosted engine)
    if (Gate.IsWebGpu) { bool wg; lock (log) wg = log.Any(l => l.Contains("hosted (headless device")); Gate.Check("runs on WebGPU (hosted)", wg, wg ? "[webgpu] hosted runs (headless device)" : "no [webgpu] hosted line in the host log"); }
    exit = Gate.Report("EDITOR ASSETS GATE PASS", "EDITOR ASSETS GATE FAIL");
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

static int FreePort()
{
    for (int p = 5460; p < 5560; p++)
    {
        try { var l = new TcpListener(System.Net.IPAddress.Loopback, p); l.Start(); l.Stop(); return p; } catch { }
    }
    return 5599;
}

static void CopyTree(string from, string to)
{
    foreach (var d in Directory.EnumerateDirectories(from, "*", SearchOption.AllDirectories))
    {
        var rel = Path.GetRelativePath(from, d);
        if (rel.Split('/').Any(s => s is "bin" or "obj" || s.StartsWith('.'))) continue;
        Directory.CreateDirectory(Path.Combine(to, rel));
    }
    Directory.CreateDirectory(to);
    foreach (var f in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
    {
        var rel = Path.GetRelativePath(from, f);
        if (rel.Split('/').Any(s => s is "bin" or "obj" || s.StartsWith('.'))) continue;
        File.Copy(f, Path.Combine(to, rel), true);
    }
}
