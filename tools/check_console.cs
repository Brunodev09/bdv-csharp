#:project GateKit/GateKit.csproj
// C# console gate (docs/native/console.md): a live C# command channel into a running game.
//
//   dotnet run tools/check_console.cs                      (from the repo root; hidden, both backends, ~3-5 min)
//   dotnet run tools/check_console.cs -- --port 5342 --keep-shots ~/shots   (ports P and P-1 are used; shots copied there)
//   dotnet run tools/check_console.cs -- --only webgpu     (one backend: webgpu | gl; skips the window and editor hosts)
//
// Starts live hosts on sketches/console_test.cs (a first-person player with a CharacterController, a wall 6 m ahead, input
// counters, a Dbg surface over internal types) and drives them over HTTP and tools/bdv like an agent would:
//   * headless (--offscreen, frames only while an eval needs them), WebGPU and --gl: values and JSON (vectors, nodes, cycles,
//     depth / item limits), REPL state (variables, methods, usings), internal / private access, Dbg (typed view, help, hints),
//     compile errors with line:col, exceptions with stacks (snippet + game file:line), async waits (Frames, Seconds, Until),
//     timeouts (a runaway loop, a never-ending wait; the host stays up and the REPL keeps its state), input that walks the
//     player like a human (hold W 1 s = 4 m; into the wall: stops at it; turn 30° = 30°; WalkTo; keys, text, wheel, clicks;
//     the input script over POST /input), time control (pause / step / scale, /time), screenshots (Shot, sizes, /eval?shot=),
//     completions, the F12 console's C# prompt (typed into with injected keys), and speed (round trips of small evals);
//   * a hidden-window host (frames in real time): real-time waits, the per-frame pump's allocations (none when idle);
//   * the editor host (tools/bdv-editor's --editor): evals, dbg, input reaching the game under the editor, shots;
//   * the CLI: tools/bdv eval (argument, stdin, file, -v), tools/bdv input, tools/bdv time.
using System.Diagnostics;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using GateKit;

Gate.TimeoutSeconds = 1200;
var root = Gate.Root;
var argv = Environment.GetCommandLineArgs();
int ArgInt(string name, int dflt) { int i = Array.IndexOf(argv, name); return i >= 0 && i + 1 < argv.Length && int.TryParse(argv[i + 1], out var v) ? v : dflt; }
string? ArgStr(string name) { int i = Array.IndexOf(argv, name); return i >= 0 && i + 1 < argv.Length ? argv[i + 1] : null; }
int portA = ArgInt("--port", 5342), portB = portA - 1;
string? keepShots = ArgStr("--keep-shots");
string? only = ArgStr("--only");
var sketch = Path.Combine(root, "sketches", "console_test.cs");
var tmp = Gate.RunDir;

Console.WriteLine("console gate — building tools/Live (Release)");
var build = Gate.Exec("dotnet", new[] { "build", Path.Combine(root, "tools", "Live"), "-c", "Release", "-v", "q", "--nologo" }, root);
if (build.ExitCode != 0) { Console.Error.WriteLine(build.Output); return 1; }
var live = Path.Combine(root, "tools", "Live", "bin", "Release", "net10.0", "Live");
var http = new HttpClient { Timeout = TimeSpan.FromSeconds(300) };

// ── a host ──
Process StartHost(int port, string backend, bool offscreen, bool editor, List<string> log)
{
    var psi = new ProcessStartInfo(live) { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = tmp };
    var args = new List<string> { sketch, "--port", port.ToString() };
    if (editor) { args.Add("--editor"); args.Add("--size"); args.Add("1280x800"); }
    if (offscreen) args.Add("--offscreen");
    args.Add("--"); args.Add("--nostats");
    if (backend == "gl") args.Add("--gl");
    foreach (var a in args) psi.ArgumentList.Add(a);
    foreach (var (k, v) in Gate.BackendEnvironment(backend)) psi.Environment[k] = v;
    psi.Environment["BDV_HIDDEN"] = "1";
    var p = LiveGuard.Start(psi, $"live host :{port}", maxSeconds: 900);   // [wyrdmark-kernel] bounded
    p.OutputDataReceived += (_, e) => { if (e.Data != null) lock (log) log.Add(e.Data); };
    p.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (log) log.Add(e.Data); };
    p.BeginOutputReadLine(); p.BeginErrorReadLine();
    var sw = Stopwatch.StartNew();
    while (true)
    {
        try { if (Get(port, "/status")["state"]?.ToString() == "running") break; } catch { }
        if (p.HasExited || sw.Elapsed.TotalSeconds > 300) throw new Exception($"host on {port} did not come up:\n" + string.Join("\n", log.TakeLast(40)));
        Thread.Sleep(200);
    }
    Gate.Info($"host :{port} {backend}{(offscreen ? " offscreen" : " hidden window")}{(editor ? " editor" : "")} up in {sw.ElapsedMilliseconds} ms (pid {p.Id})");
    return p;
}

void StopHost(Process p, int port)
{
    try { Get(port, "/stop"); } catch { }
    if (!p.WaitForExit(20_000)) { try { p.Kill(entireProcessTree: true); } catch { } p.WaitForExit(5000); }   // our own child only
}

JsonObject Get(int port, string q) => JsonNode.Parse(http.GetStringAsync($"http://127.0.0.1:{port}{q}").GetAwaiter().GetResult())!.AsObject();
JsonObject Post(int port, string path, string body)
{
    using var content = new StringContent(body, Encoding.UTF8, "text/plain");
    var r = http.PostAsync($"http://127.0.0.1:{port}{path}", content).GetAwaiter().GetResult();
    return JsonNode.Parse(r.Content.ReadAsStringAsync().GetAwaiter().GetResult())!.AsObject();
}
bool Ok(JsonObject j) => j["ok"]?.GetValue<bool>() == true;
string Short(JsonNode? j, int n = 300) { var s = j?.ToJsonString() ?? "null"; return s.Length > n ? s[..n] + "…" : s; }
double D(JsonNode? n) => n == null ? double.NaN : n.GetValueKind() == System.Text.Json.JsonValueKind.Number ? n.GetValue<double>() : double.NaN;
var shotsToKeep = new List<(string Path, string Name)>();

// ═════════════════════════════════════════════════════════════════════
//  the full battery (headless host)
// ═════════════════════════════════════════════════════════════════════
void Battery(int port, string tag)
{
    JsonObject E(string code, string q = "") => Post(port, "/eval" + (q.Length > 0 ? "?" + q : ""), code);
    string P(string name) => Path.Combine(tmp, $"{tag}_{name}");

    // ── basics + speed ──
    var sw = Stopwatch.StartNew();
    var first = E("1 + 2");
    double firstMs = sw.Elapsed.TotalMilliseconds;
    Gate.Check($"{tag}: eval", Ok(first) && D(first["value"]) == 3 && first["type"]?.ToString() == "int", $"1 + 2 → {Short(first["value"])} ({firstMs:0} ms round trip, cold)");
    var times = new List<double>();
    for (int i = 0; i < 20; i++)
    {
        sw.Restart();
        var r = E($"{i} * 2");
        times.Add(sw.Elapsed.TotalMilliseconds);
        if (!Ok(r) || D(r["value"]) != i * 2) { times.Add(double.MaxValue); break; }
    }
    times.Sort();
    Gate.Check($"{tag}: small eval round trip", times[^1] < 1000 && times[times.Count / 2] < 250,
        $"20 warm evals over HTTP: min {times[0]:0.0} / median {times[times.Count / 2]:0.0} / max {times[^1]:0.0} ms (cold first {firstMs:0} ms)");

    // ── REPL state ──
    E("var x = 41;");
    var x1 = E("x + 1");
    E("int Sq(int a) => a * a;");
    var sq = E("Sq(7)");
    E("using System.Text;");
    var sb = E("new StringBuilder(\"ab\").Append('c').ToString()");
    var cls = E("record Pt(int X, int Y); new Pt(2, 3) with { Y = 9 }");
    var cls2 = E("new Pt(1, 1).X + x");
    Gate.Check($"{tag}: REPL state", D(x1["value"]) == 42 && D(sq["value"]) == 49 && sb["value"]?.ToString() == "abc" && Ok(cls) && D(cls2["value"]) == 42,
        $"var x → x + 1 = {Short(x1["value"])}; method Sq(7) = {Short(sq["value"])}; using → {Short(sb["value"])}; record → {Short(cls["value"])}, later {Short(cls2["value"])}");
    E("var count = 0; Action inc = () => count++;");
    var clo = E("inc(); inc(); count");
    E("var y = 5;");
    var ry = E("y = 7; y += 1; y");
    E("var y = \"str\";");
    var ry2 = E("y.Length");
    E("T Id<T>(T v) => v; int Twice(ref int a) { a *= 2; return a; }");
    var gid = E("var tw = 4; Twice(ref tw); Id(\"z\") + Id(tw)");
    Gate.Check($"{tag}: REPL state across evals (closures, assignment, redeclaration, generic / ref methods)",
        D(clo["value"]) == 2 && D(ry["value"]) == 8 && D(ry2["value"]) == 3 && gid["value"]?.ToString() == "z8",
        $"closure over a REPL variable → {Short(clo["value"])}; y = 7; y += 1 → {Short(ry["value"])}; y redeclared as string → Length {Short(ry2["value"])}; Id<T> + Twice(ref) → {Short(gid["value"])}");

    // ── memory: REPL state must not grow per eval (a Roslyn submission chain would: ~2 MB more per eval, quadratic) ──
    const string Heap = "GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); Math.Round(GC.GetTotalMemory(true) / 1048576.0, 1)";
    E(Heap);
    var h0 = D(E(Heap)["value"]);
    var late = new List<double>();
    for (int i = 0; i < 300; i++)
    {
        sw.Restart();
        int jw = (i + 7) % 20 < i % 20 ? (i + 7) % 20 : i % 20;
        var r = E($"var w{i % 20} = {i}; w{i % 20} + w{jw}");
        if (i >= 250) late.Add(sw.Elapsed.TotalMilliseconds);
        if (!Ok(r)) { late.Add(9999); Gate.Info("memory loop: " + Short(r)); break; }
    }
    var h1 = D(E(Heap)["value"]);
    late.Sort();
    Gate.Check($"{tag}: 300 evals: heap flat, evals stay fast", h1 - h0 < 40 && late[late.Count / 2] < 100,
        $"managed heap {h0} MB → {h1} MB after 300 evals (+{h1 - h0:0.0} MB); evals 250-300 median {late[late.Count / 2]:0.0} ms round trip");

    // ── values as JSON ──
    var v3 = E("new Vector3(1, 2, 3)");
    var q = E("Quaternion.CreateFromYawPitchRoll(0.5f, 0, 0)");
    var node = E("Find(\"wall\")");
    var cyc = E("dbg.level");
    var shallow = E("dbg.level", "depth=1");
    var nan = E("float.NaN");
    var list = E("Enumerable.Range(0, 500).ToList()", "items=10");
    var dict = E("new Dictionary<string, int> { [\"a\"] = 1, [\"b\"] = 2 }");
    var la = list["value"] as JsonArray;
    Gate.Check($"{tag}: JSON values",
        Short(v3["value"]) == "{\"x\":1,\"y\":2,\"z\":3}" && q["value"]?["w"] != null
        && node["value"]?["$node"]?.ToString() == "wall" && node["value"]?["components"] is JsonArray { Count: 2 }
        && cyc["value"]?["Self"]?["$cycle"]?.ToString() == "$" && shallow["value"]?["WallMaterial"]?["$depth"]?.GetValue<bool>() == true
        && nan["value"]?.ToString() == "NaN" && la?.Count == 11 && D(la[10]?["$more"]) == 490 && D(dict["value"]?["b"]) == 2,
        $"Vector3 {Short(v3["value"])}; Quaternion {Short(q["value"])}; node {Short(node["value"], 120)}; cycle {Short(cyc["value"]?["Self"])}; " +
        $"depth=1 {Short(shallow["value"]?["WallMaterial"])}; NaN {Short(nan["value"])}; items=10 → {la?.Count} entries, last {Short(la?[^1])}; dict {Short(dict["value"])}");

    // ── internal / private access ──
    var priv = E("dbg.lunges._secret + Lunges.Hidden");
    var privM = E("dbg.lunges.Twice(4)");
    var privList = E("dbg.lunges._drags.Count");
    Gate.Check($"{tag}: internal + private members", D(priv["value"]) == 1311 && D(privM["value"]) == 8 && Ok(privList),
        $"private field + internal static = {Short(priv["value"])}; private method {Short(privM["value"])}; private readonly list {Short(privList["value"])}");

    // ── Dbg ──
    var drag = E("dbg.lunges.Drag(8)");
    var cast = E("dbg.castWords(3)");
    var live = E("dbg.player.Pos");
    var help = E("dbg.help()");
    var bad = E("dbg.lunge");
    string h = help["value"]?.ToString() ?? "";
    Gate.Check($"{tag}: Dbg (typed view, functions, live values, help)",
        D(drag["value"]) == 16 && cast["value"]?.ToString() == "cast 3 words" && live["type"]?.ToString() == "Vector3"
        && h.Contains("dbg.lunges : Lunges") && h.Contains("int Drag(int frames)") && h.Contains("dbg.castWords(int n)") && h.Contains("(live)")
        && bad["error"]?.ToString() == "compile" && (bad["hint"]?.ToString() ?? "").Contains("lunges, level, dawn"),
        $"Drag(8) {Short(drag["value"])}; castWords(3) {Short(cast["value"])}; dbg.player.Pos {Short(live["value"])}; unknown name → hint \"{bad["hint"]}\"");

    // ── errors ──
    var ce = E("var a = 1;\nb + 1");
    var d0 = (ce["diagnostics"] as JsonArray)?[0];
    var ex = E("throw new InvalidOperationException(\"boom\")");
    var gex = E("dbg.lunges.Boom()");
    var st = ex["exception"]?["stack"] as JsonArray;
    var gst = gex["exception"]?["stack"] as JsonArray;
    Gate.Check($"{tag}: compile errors with line:col", ce["error"]?.ToString() == "compile" && D(d0?["line"]) == 2 && D(d0?["col"]) == 1 && d0?["id"]?.ToString() == "CS0103",
        ce["message"]?.ToString() ?? Short(ce));
    Gate.Check($"{tag}: exceptions with stacks", ex["error"]?.ToString() == "exception" && (st?[0]?.ToString() ?? "").Contains("<eval>:line 1")
        && gex["exception"]?["type"]?.ToString() == "System.InvalidOperationException" && gst != null && gst.Any(s => (s?.ToString() ?? "").Contains("console_test.cs:line")),
        $"{ex["message"]} [{st?[0]}]; game code: {gex["message"]} [{string.Join(" ← ", gst?.Select(s => s?.ToString()) ?? Array.Empty<string>())}]");

    // ── async ──
    var fr = E("var f0 = Engine.FramesRendered; await Frames(30); Engine.FramesRendered - f0");
    var sec = E("var t0 = Time.Total; await Seconds(1); Time.Total - t0");
    var until = E("var u0 = dbg.player.Updates; await Until(() => dbg.player.Updates >= u0 + 20, 10); dbg.player.Updates - u0");
    var untilBad = E("await Until(() => false, 0.3, \"never\")");
    Gate.Check($"{tag}: async waits (Frames, Seconds, Until)", D(fr["value"]) == 30 && Math.Abs(D(sec["value"]) - 1) < 0.05 && D(until["value"]) >= 20
        && untilBad["exception"]?["type"]?.ToString() == "System.TimeoutException",
        $"Frames(30) → {Short(fr["value"])} frames ({fr["ms"]?["run"]} ms); Seconds(1) → {D(sec["value"]):0.###} s game time in {sec["frames"]} frames, {sec["ms"]?["run"]} ms; " +
        $"Until → {Short(until["value"])} updates; never → {untilBad["message"]}");

    // ── runaway snippets: reported, the host stays up, the REPL keeps its state ──
    sw.Restart();
    var spin = E("while (true) { }", "timeout=1");
    double spinMs = sw.Elapsed.TotalMilliseconds;
    var after = E("x");
    var wait = E("await Seconds(100000)", "timeout=1");
    var after2 = E("x + 1");
    Gate.Check($"{tag}: runaway loop / endless wait time out", spin["error"]?.ToString() == "timeout" && spinMs < 5000 && D(after["value"]) == 41
        && wait["error"]?.ToString() == "timeout" && (wait["message"]?.ToString() ?? "").Contains("Seconds(100000)") && D(after2["value"]) == 42,
        $"while(true) → {spin["message"]} ({spinMs:0} ms); then x = {Short(after["value"])}; await Seconds(100000) → {wait["message"]}; then x + 1 = {Short(after2["value"])}");

    // ── screenshots (before walking: the camera faces the wall from the start) ──
    var a = E($"await Shot(@\"{P("shot_red.png")}\")");
    var dawn = E("dbg.dawn(); dbg.level.Dawns", $"shot={Uri.EscapeDataString(P("shot_blue.png"))}");
    var small = E($"await Shot(@\"{P("shot_small.png")}\", 320)");
    var sized = E($"await Shot(@\"{P("shot_sized.png")}\", 200, 300)");
    bool shotsOk = File.Exists(P("shot_red.png")) && File.Exists(P("shot_blue.png")) && File.Exists(P("shot_small.png"));
    string shotDetail = "";
    if (shotsOk)
    {
        var red = GateImage.Load(P("shot_red.png")); var blue = GateImage.Load(P("shot_blue.png")); var sm = GateImage.Load(P("shot_small.png")); var sz = GateImage.Load(P("shot_sized.png"));
        var cr = red[red.Width / 2, red.Height / 2]; var cb = blue[blue.Width / 2, blue.Height / 2];
        shotsOk = red.Width == 1280 && red.Height == 720 && cr.R > 150 && cr.B < 90 && cb.B > 150 && cb.R < 90 && sm.Width == 320 && sm.Height == 180 && sz.Width == 200 && sz.Height == 300
                  && dawn["shot"]?["path"] != null;
        shotDetail = $"Shot {red.Width}x{red.Height} centre rgb({cr.R},{cr.G},{cr.B}); after dbg.dawn() (/eval?shot=) rgb({cb.R},{cb.G},{cb.B}); Shot(path, 320) {sm.Width}x{sm.Height}; Shot(path, 200, 300) {sz.Width}x{sz.Height}";
        shotsToKeep.Add((P("shot_red.png"), $"{tag}_shot_red.png")); shotsToKeep.Add((P("shot_blue.png"), $"{tag}_shot_after_dawn.png"));
    }
    Gate.Check($"{tag}: screenshots (Shot, sizes, /eval?shot=)", shotsOk, shotDetail.Length > 0 ? shotDetail : Short(a) + Short(dawn));

    // ── walking like a player: colliders apply ──
    var walk = E("var p0 = dbg.player.Pos; await Hold(Key.W, 1); dbg.player.Pos - p0");
    var turn = E("var y0 = CameraYaw; await Turn(30); CameraYaw - y0");
    var back = E("await Turn(-30); CameraYaw");
    var wall = E("await Hold(Key.W, 3); dbg.player.Pos");
    double wz = D(wall["value"]?["z"]);
    Gate.Check($"{tag}: walk (hold W) and turn (mouse look)", Math.Abs(D(walk["value"]?["z"]) + 4) < 0.3 && Math.Abs(D(walk["value"]?["x"])) < 0.05
        && Math.Abs(D(turn["value"]) - 30) < 0.5 && Math.Abs(D(back["value"])) < 0.5,
        $"Hold(W, 1 s) moved {Short(walk["value"])} (4 m/s); Turn(30) turned {D(turn["value"]):0.##}°, back to {D(back["value"]):0.##}° ({turn["frames"]} frames)");
    Gate.Check($"{tag}: walking into the wall stops at it", wz > -5.5 && wz < -5.0,
        $"Hold(W, 3 s) from z {D(walk["value"]?["z"]):0.0}: stopped at z = {wz:0.###} (wall face -5.5, capsule radius 0.35)");
    var walkTo = E("(await WalkTo(new Vector3(3, 0, -2))).ToString()");
    var blocked = E("var r = await WalkTo(new Vector3(0, 0, -12)); new { r.Blocked, r.Reached, z = r.Position.Z }");
    Gate.Check($"{tag}: WalkTo (hold W, steer with the mouse)", (walkTo["value"]?.ToString() ?? "").StartsWith("reached")
        && blocked["value"]?["Blocked"]?.GetValue<bool>() == true && D(blocked["value"]?["z"]) > -5.5,
        $"to (3, -2): {walkTo["value"]}; through the wall to (0, -12): {Short(blocked["value"])}");

    // ── keys, text, wheel, clicks ──
    var keys = E("var j0 = dbg.player.Jumps; await Press(Key.Space); TypeText(\"hi\"); Wheel(-2); await Click(100, 120); await Click(RightButton); await Frames(1); " +
                 "new { jumps = dbg.player.Jumps - j0, dbg.player.Typed, dbg.player.Wheel, dbg.player.Clicks, dbg.player.RightClicks, dbg.player.LastClick }");
    var kv = keys["value"];
    Gate.Check($"{tag}: keys, text, wheel, buttons", D(kv?["jumps"]) == 1 && (kv?["Typed"]?.ToString() ?? "").EndsWith("hi") && D(kv?["Wheel"]) == -2
        && D(kv?["Clicks"]) == 1 && D(kv?["RightClicks"]) == 1 && Short(kv?["LastClick"]) == "{\"x\":100,\"y\":120}", Short(kv));
    var dsl = Post(port, "/input", "hold W 0.25s; look 40 0; press Space; type ok; wheel 1; click 50 60 right; wait 2f");
    var after3 = E("new { dbg.player.Jumps, dbg.player.Typed, dbg.player.Wheel, dbg.player.RightClicks }");
    Gate.Check($"{tag}: POST /input (the input script)", Ok(dsl) && D(dsl["value"]?["steps"]) == 7 && D(after3["value"]?["Jumps"]) == 2
        && (after3["value"]?["Typed"]?.ToString() ?? "").EndsWith("hiok") && D(after3["value"]?["Wheel"]) == -1 && D(after3["value"]?["RightClicks"]) == 2,
        $"{Short(dsl["value"])} → {Short(after3["value"])}");

    // ── time control ──
    var pause = E("Pause(); var tp = Time.Total; await Frames(10); new { dt = Time.Total - tp, Time.Paused }");
    var step = E("var ts = Time.Total; await Step(3); Math.Round((Time.Total - ts) * 60, 3)");
    var scale = E("Resume(); TimeScale = 0.5f; var tsc = Time.Total; await Frames(10); TimeScale = 1; Math.Round((Time.Total - tsc) * 60, 3)");
    var tPause = Get(port, "/time?pause=1"); var tResume = Get(port, "/time?pause=0&scale=1");
    Gate.Check($"{tag}: time control (pause, step, scale, /time)", D(pause["value"]?["dt"]) == 0 && D(step["value"]) == 3 && Math.Abs(D(scale["value"]) - 5) < 0.6
        && tPause["value"]?["paused"]?.GetValue<bool>() == true && tResume["value"]?["paused"]?.GetValue<bool>() == false,
        $"paused 10 frames: game time +{D(pause["value"]?["dt"])}; Step(3): +{Short(step["value"])} ticks; scale 0.5 over 10 frames: +{Short(scale["value"])} ticks of 1/60; /time ok");

    // ── completions ──
    var c1 = Post(port, "/complete?pos=7", "dbg.lun");
    var c2 = Post(port, "/complete?pos=11", "camera.Posi");
    var c3 = Post(port, "/complete?pos=10", "Lunges.Hid");
    var c4 = Post(port, "/complete?pos=1", "S");
    bool Has(JsonObject j, string l) => (j["items"] as JsonArray)?.Any(i => i?["label"]?.ToString() == l) == true;
    Gate.Check($"{tag}: completions (POST /complete)", Has(c1, "lunges") && Has(c2, "Position") && Has(c3, "Hidden") && Has(c4, "Sq") && Has(c4, "Seconds"),
        $"dbg.lun → {Short(c1["items"]?[0])}; camera.Posi → {Short(c2["items"]?[0])}; Lunges.Hid → {Short(c3["items"]?[0])}; S → {(c4["items"] as JsonArray)?.Count} items incl. Sq, Seconds");

    // ── the F12 console's C# prompt, typed into with injected keys ──
    var f12 = E("await Act(\"press F12\"); await Frames(2); TypeText(\"dbg.lunges.Drag(21) + 1\"); await Press(Key.Enter); " +
                "await Until(() => DevConsole.Transcript.Count > 0 && DevConsole.Transcript[^1].Reply != null, 10); TypeText(\"dbg.lun\"); await Press(Key.Tab); " +
                "await Until(() => DevConsole._cs == \"dbg.lunges\", 10); await Frames(2); " +
                $"await Shot(@\"{P("f12.png")}\"); new {{ DevConsole.Visible, code = DevConsole.Transcript[^1].Code, reply = DevConsole.Transcript[^1].Reply, prompt = DevConsole._cs }}");
    var fr12 = f12["value"];
    var replyJ = fr12?["reply"] is { } rj ? JsonNode.Parse(rj.ToString()) : null;
    Gate.Check($"{tag}: F12 console C# prompt", fr12?["Visible"]?.GetValue<bool>() == true && fr12?["code"]?.ToString() == "dbg.lunges.Drag(21) + 1"
        && D(replyJ?["value"]) == 43 && fr12?["prompt"]?.ToString() == "dbg.lunges" && File.Exists(P("f12.png")),
        $"typed + Enter → {Short(replyJ?["value"])}; Tab completed \"dbg.lun\" → \"{fr12?["prompt"]}\"; {(f12["error"] != null ? f12["message"] : "")}");
    if (File.Exists(P("f12.png"))) shotsToKeep.Add((P("f12.png"), $"{tag}_f12_console.png"));
    E("await Act(\"press F12\")");   // close it

    // ── the CLI ──
    var bdv = Path.Combine(root, "tools", "bdv");
    var cArg = Gate.Exec(bdv, new[] { "eval", "--port", port.ToString(), "x * 2" }, root);
    var stdinFile = Path.Combine(tmp, "snippet.csx");
    File.WriteAllText(stdinFile, "var fromFile = dbg.lunges.Reach;\nfromFile * 2\n");
    var cFile = Gate.Exec(bdv, new[] { "eval", "--port", port.ToString(), "-v", "--file", stdinFile }, root);
    var cStdin = Gate.Exec("/bin/bash", new[] { "-c", $"echo 'fromFile + 1' | \"{bdv}\" eval --port {port} -v" }, root);
    var cErr = Gate.Exec(bdv, new[] { "eval", "--port", port.ToString(), "-v", "nope" }, root);
    var cIn = Gate.Exec(bdv, new[] { "input", "--port", port.ToString(), "press Space" }, root);
    var cTime = Gate.Exec(bdv, new[] { "time", "--port", port.ToString(), "--scale", "1" }, root);
    var cliTimes = new List<double>();
    for (int i = 0; i < 5; i++) { var t = Stopwatch.StartNew(); Gate.Exec(bdv, new[] { "eval", "--port", port.ToString(), $"{i} + 1" }, root); cliTimes.Add(t.Elapsed.TotalMilliseconds); }
    cliTimes.Sort();
    Gate.Check($"{tag}: tools/bdv eval / input / time", cArg.ExitCode == 0 && cArg.Output.Contains("\"value\":82") && cFile.ExitCode == 0 && cFile.Output.Trim() == "5"
        && cStdin.ExitCode == 0 && cStdin.Output.Trim() == "3.5" && cErr.ExitCode == 1 && cErr.Output.Contains("CS0103") && cIn.ExitCode == 0 && cTime.ExitCode == 0,
        $"arg {cArg.Output.Trim()[..Math.Min(60, cArg.Output.Trim().Length)]}…; --file -v → {cFile.Output.Trim()}; stdin -v → {cStdin.Output.Trim()}; error → exit {cErr.ExitCode}; " +
        $"CLI wall time min/median/max {cliTimes[0]:0}/{cliTimes[2]:0}/{cliTimes[4]:0} ms");
}

// ═════════════════════════════════════════════════════════════════════
//  runs
// ═════════════════════════════════════════════════════════════════════
int exit = 1;
var backends = only != null ? new[] { only } : new[] { "webgpu", "gl" };
int port = portA;
try
{
    foreach (var be in backends)
    {
        Gate.Blank();
        Console.WriteLine($"── headless host, {be} ──");
        var log = new List<string>();
        var host = StartHost(port, be, offscreen: true, editor: false, log);
        try
        {
            Battery(port, be);
            var st = Get(port, "/status");
            Gate.Check($"{be}: the run really is on {be}", st["run"]?["backend"]?.ToString() == be, $"/status run.backend = {st["run"]?["backend"]}");
        }
        finally { StopHost(host, port); }
        port = port == portA ? portB : portA;
    }

    if (only == null)
    {
        // ── hidden window: frames run in real time; the idle pump allocates nothing ──
        Gate.Blank();
        Console.WriteLine("── hidden-window host (frames in real time), webgpu ──");
        var log = new List<string>();
        var host = StartHost(port, "webgpu", offscreen: false, editor: false, log);
        try
        {
            JsonObject E(string code, string q = "") => Post(port, "/eval" + (q.Length > 0 ? "?" + q : ""), code);
            var sw = Stopwatch.StartNew();
            var sec = E("var t0 = Time.Total; await Seconds(1); Time.Total - t0");
            double wall = sw.Elapsed.TotalMilliseconds;
            Gate.Check("window: Seconds(1) is a real second", Ok(sec) && D(sec["value"]) >= 0.98 && wall > 800 && wall < 3000,
                $"game time {D(sec["value"]):0.###} s in {wall:0} ms wall, {sec["frames"]} frames");
            var walk = E("var p0 = dbg.player.Pos; await Hold(Key.W, 0.5); dbg.player.Pos.Z - p0.Z");
            Gate.Check("window: walking in real time", Math.Abs(D(walk["value"]) + 2) < 0.3, $"Hold(W, 0.5 s) → Δz {D(walk["value"]):0.###}");
            E("dbg.level.ProbeIn = 5;");
            Thread.Sleep(1500);   // no eval pending: the game's own frames run the probe (100 000 idle pumps + HostState)
            var probe = E("new { dbg.level.ProbeDone, dbg.level.ProbeBytes, dbg.level.ProbeState }");
            Gate.Check("idle pump allocates nothing", probe["value"]?["ProbeDone"]?.GetValue<bool>() == true && D(probe["value"]?["ProbeBytes"]) == 0 && D(probe["value"]?["ProbeState"]) == 0,
                $"100 000 × EvalService.Pump() + HostState() with no eval pending: {D(probe["value"]?["ProbeBytes"])} bytes allocated, state {D(probe["value"]?["ProbeState"])}");
            var shot = E($"await Shot(@\"{Path.Combine(tmp, "window.png")}\")");
            Gate.Check("window: Shot", Ok(shot) && File.Exists(Path.Combine(tmp, "window.png")), Short(shot["value"], 160));
        }
        finally { StopHost(host, port); }
        port = port == portA ? portB : portA;

        // ── the editor host ──
        Gate.Blank();
        Console.WriteLine("── editor host (tools/bdv-editor --offscreen), webgpu ──");
        log = new List<string>();
        host = StartHost(port, "webgpu", offscreen: true, editor: true, log);
        try
        {
            JsonObject E(string code, string q = "") => Post(port, "/eval" + (q.Length > 0 ? "?" + q : ""), code);
            var basic = E("dbg.lunges.Drag(5) + Lunges.Hidden");
            var ed = E("BdvEngine.Editor.EditorShell.Current != null && BdvEngine.Editor.EditorShell.Current.Active");
            Gate.Check("editor: eval + dbg", D(basic["value"]) == 87 && ed["value"]?.GetValue<bool>() == true, $"{Short(basic["value"])}; editor shell active: {Short(ed["value"])}");
            var walk = E("await Frames(5); var p0 = dbg.player.Pos; await Hold(Key.W, 0.5); dbg.player.Pos.Z - p0.Z");
            Gate.Check("editor: injected input reaches the game", D(walk["value"]) < -1.5, $"Hold(W, 0.5 s) under the editor → Δz {D(walk["value"]):0.###} ({walk["frames"]} frames)");
            var pause = E("Pause(); var tp = Time.Total; await Frames(5); var d = Time.Total - tp; Resume(); d");
            Gate.Check("editor: Time.Paused combines with the editor's play state", D(pause["value"]) == 0, $"game time over 5 paused frames: {Short(pause["value"])}");
            var shotPath = Path.Combine(tmp, "editor.png");
            var shot = E($"await Shot(@\"{shotPath}\")");
            bool ok = Ok(shot) && File.Exists(shotPath);
            if (ok) { var img = GateImage.Load(shotPath); ok = img.Width >= 1280; shotsToKeep.Add((shotPath, "editor_host.png")); }
            Gate.Check("editor: Shot (the whole editor)", ok, Short(shot["value"], 200));
            var status = Get(port, "/editor/state");
            Gate.Check("editor: /editor/* still served", status["ok"]?.GetValue<bool>() != false, Short(status, 160));
        }
        finally { StopHost(host, port); }
    }
    exit = 0;
}
catch (Exception e) { Gate.Check("gate ran to the end", false, e.ToString()); }

if (keepShots != null)
{
    var dir = keepShots.StartsWith("~") ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), keepShots[2..]) : keepShots;
    Directory.CreateDirectory(dir);
    foreach (var (p, n) in shotsToKeep) if (File.Exists(p)) File.Copy(p, Path.Combine(dir, n), overwrite: true);
    Gate.Info($"{shotsToKeep.Count} screenshots copied to {dir}");
}
return Gate.Report("CONSOLE PASS", "CONSOLE FAIL") | (exit == 0 ? 0 : 1);
