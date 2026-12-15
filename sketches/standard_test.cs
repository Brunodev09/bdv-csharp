#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// Self-check of the standard project model (AGENTS.md "Making a game"): lifecycle order, pause modes, exports
// round-trip, signals from file and code, nested scenes with overrides (+ editing the source), resources (cache,
// hot reload), autoload order, the input map. Prints "CHECK <name> ok|FAIL <detail>" lines and STANDARD_TEST PASS/FAIL.
//   dotnet run sketches/standard_test.cs -- --shot /tmp/std.png
using BdvEngine;
using System.Numerics;
using System.Text.Json.Nodes;

int fails = 0;
void Check(string name, bool ok, string detail = "")
{
    Console.WriteLine($"CHECK {name} {(ok ? "ok" : "FAIL " + detail)}");
    if (!ok) fails++;
}

var dir = Path.Combine(Path.GetTempPath(), $"bdv-std-test-{Environment.ProcessId}");
Directory.CreateDirectory(Path.Combine(dir, "scenes"));
Directory.CreateDirectory(Path.Combine(dir, "resources"));
void Write(string rel, string text) { File.WriteAllText(Path.Combine(dir, rel), text); }
string Read(string rel) => File.ReadAllText(Path.Combine(dir, rel));

Write("project.json", """
{ "name": "StdTest", "mainScene": "res://scenes/level.scene.json",
  "physics": { "tickRate": 60, "layers": ["world", "player", "enemies"] },
  "autoload": [ { "name": "Game", "script": "TestGame" }, { "name": "Second", "script": "TestSecond" } ],
  "input": { "jump": ["Space", "Pad:A"], "left": ["A", "Left", "Pad:LeftX-"], "right": ["D", "Right", "Pad:LeftX+"],
             "up": ["W"], "down": ["S"] } }
""");
Write("resources/grunt.res.json", """{ "type": "TestStats", "health": 7, "speed": 2.5 }""");
Write("scenes/enemy.scene.json", """
{ "version": 1, "name": "Enemy",
  "script": { "type": "TestEnemy", "speed": 3, "stats": "res://resources/grunt.res.json" },
  "groups": ["enemies"],
  "materials": [ { "name": "enemy_body", "shading": "Lit", "color": "#AA3322" } ],
  "nodes": [
    { "name": "Body", "mesh": { "primitive": "cube" }, "material": "enemy_body", "position": {"x":0,"y":0.5,"z":0},
      "children": [ { "name": "Eye", "mesh": { "primitive": "sphere", "segments": 8, "rings": 6 }, "material": "enemy_body" } ] },
    { "name": "Emitter", "script": { "type": "TestEmitter" } }
  ],
  "connections": [ { "from": "Emitter", "signal": "Fired", "to": ".", "method": "OnFired" } ]
}
""");
Write("scenes/level.scene.json", """
{ "version": 1, "name": "Level",
  "script": { "type": "TestLevel", "target": "Grunt2" },
  "materials": [ { "name": "ground", "shading": "Lit", "color": "#556644" }, { "name": "red", "shading": "Lit", "color": "#FF0000" } ],
  "nodes": [
    { "name": "Ground", "mesh": { "primitive": "plane", "size": 20 }, "material": "ground" },
    { "name": "Grunt1", "scene": "res://scenes/enemy.scene.json", "position": {"x":2,"y":0,"z":0} },
    { "name": "Grunt2", "scene": "res://scenes/enemy.scene.json", "position": {"x":-2,"y":0,"z":1},
      "script": { "speed": 5 },
      "overrides": { "Body": { "material": "red", "scale": {"x":2,"y":2,"z":2} }, "Body/Eye": { "visible": false } },
      "children": [ { "name": "Hat", "mesh": { "primitive": "cone", "height": 0.5 }, "material": "red", "position": {"x":0,"y":1.2,"z":0} } ] },
    { "name": "Logic", "script": { "type": "TestReceiver" } }
  ],
  "connections": [ { "from": "Grunt1/Emitter", "signal": "Fired", "to": "Logic", "method": "OnAnyFired" },
                   { "from": "Grunt1/Emitter", "signal": "Fired", "to": "/root/Game", "method": "OnFired" } ]
}
""");

Sketch.Run(setup: w =>
{
    Project.Load(dir);
    Directory.SetCurrentDirectory(dir);
    SceneTree.StandardMode = true;
    var tree = w.Scene.Tree;
    w.Scene.Root.Load();
    void Step(int frames = 1, double dt = 1.0 / 60) { for (int i = 0; i < frames; i++) { Time.Advance(dt); w.Scene.Update(dt); BdvEngine.InputManager.EndFrame(); } }

    // ── 1. lifecycle order ────────────────────────────────────────────────────────────────
    Log.Clear();
    SimObject Node(string name, params SimObject[] kids)
    {
        var n = new SimObject(w.NextId(), name);
        n.AddScript(new LogScript { Tag = name });
        foreach (var k in kids) n.AddChild(k);
        return n;
    }
    var a = Node("A", Node("B", Node("D")), Node("C"));
    w.Scene.Root.AddChild(a);
    Check("lifecycle.enter", string.Join(",", Log.Where(l => l.StartsWith("enter:"))) == "enter:A,enter:B,enter:D,enter:C", Log.Join());
    Check("lifecycle.ready", string.Join(",", Log.Where(l => l.StartsWith("ready:"))) == "ready:D,ready:B,ready:C,ready:A", Log.Join());
    Log.Clear();
    Step(1);
    var procOrder = string.Join(",", Log.Where(l => l.StartsWith("process:")));
    var physOrder = string.Join(",", Log.Where(l => l.StartsWith("physics:")));
    Check("lifecycle.process_order", procOrder == "process:A,process:B,process:D,process:C", procOrder);
    Check("lifecycle.physics_before_process", Log.FindIndex(l => l.StartsWith("physics:")) < Log.FindIndex(l => l.StartsWith("process:")), Log.Join());
    Check("lifecycle.physics_order", physOrder == "physics:A,physics:B,physics:D,physics:C", physOrder);
    Log.Clear();
    tree.PhysicsTicksPerSecond = 30;
    Step(60);
    int physA = Log.Count(l => l == "physics:A"), procA = Log.Count(l => l == "process:A");
    Check("lifecycle.fixed_step", procA == 60 && physA == 30, $"process {procA} physics {physA}");
    tree.PhysicsTicksPerSecond = 60;
    // input order: reverse tree order (C, D, B, A)
    Log.Clear();
    Input.ParseInputEvent(new InputEventKey { Key = Key.K, Pressed = true });
    Step(1);
    var inOrder = string.Join(",", Log.Where(l => l.StartsWith("input:")));
    Check("lifecycle.input_order", inOrder == "input:C,input:D,input:B,input:A", inOrder);
    var unh = string.Join(",", Log.Where(l => l.StartsWith("unhandled:")));
    Check("lifecycle.unhandled_after_input", unh == "unhandled:C,unhandled:D,unhandled:B,unhandled:A", unh);
    // queue_free: exit children-first, freed at end of frame
    Log.Clear();
    a.QueueFree();
    Check("lifecycle.queue_free_deferred", a.IsInsideTree && a.IsQueuedForDeletion);
    Step(1);
    var exitOrder = string.Join(",", Log.Where(l => l.StartsWith("exit:")));
    Check("lifecycle.exit_order", exitOrder == "exit:C,exit:D,exit:B,exit:A", exitOrder);
    Check("lifecycle.freed", a.IsFreed && !a.IsInsideTree && a.Parent == null);
    // unique names among siblings
    var p1 = new SimObject(w.NextId(), "Box"); var p2 = new SimObject(w.NextId(), "Box"); var p3 = new SimObject(w.NextId(), "Box");
    var holder = new SimObject(w.NextId(), "Holder");
    holder.AddChild(p1); holder.AddChild(p2); holder.AddChild(p3);
    Check("names.unique", p1.Name == "Box" && p2.Name == "Box2" && p3.Name == "Box3", $"{p1.Name},{p2.Name},{p3.Name}");
    w.Scene.Root.AddChild(holder);
    Check("paths.absolute", p2.GetPath() == "/root/Holder/Box2" && tree.FindByPath("/root/Holder/Box3") == p3, p2.GetPath());
    Check("paths.relative", p1.GetPathTo(p3) == "../Box3" && p1.GetNode("../Box3") == p3);
    holder.Free();

    // ── 2. pause modes ───────────────────────────────────────────────────────────────────
    var pausable = new SimObject(w.NextId(), "Pausable"); var cP = pausable.AddScript(new Counter());
    var always = new SimObject(w.NextId(), "Always") { ProcessMode = ProcessMode.Always }; var cA = always.AddScript(new Counter());
    var whenPaused = new SimObject(w.NextId(), "WhenPaused") { ProcessMode = ProcessMode.WhenPaused }; var cW = whenPaused.AddScript(new Counter());
    var disabled = new SimObject(w.NextId(), "Disabled") { ProcessMode = ProcessMode.Disabled }; var cD = disabled.AddScript(new Counter());
    var inherits = new SimObject(w.NextId(), "Child"); var cI = inherits.AddScript(new Counter()); always.AddChild(inherits);
    foreach (var n in new[] { pausable, always, whenPaused, disabled }) w.Scene.Root.AddChild(n);
    Step(5);
    tree.Paused = true;
    Step(5);
    tree.Paused = false;
    Check("pause.pausable", cP.Frames == 5 && cP.Physics == 5, $"{cP.Frames}/{cP.Physics}");
    Check("pause.always", cA.Frames == 10 && cI.Frames == 10, $"{cA.Frames} child {cI.Frames}");
    Check("pause.when_paused", cW.Frames == 5, $"{cW.Frames}");
    Check("pause.disabled", cD.Frames == 0, $"{cD.Frames}");
    foreach (var n in new[] { pausable, always, whenPaused, disabled }) n.Free();

    // edit mode: scripts off (only [Tool] scripts run), then "play from here"
    tree.ScriptsActive = false;
    var edited = new SimObject(w.NextId(), "Edited"); var ce = edited.AddScript(new Counter());
    var tool = new SimObject(w.NextId(), "Tool"); var ct = tool.AddScript(new ToolCounter());
    w.Scene.Root.AddChild(edited); w.Scene.Root.AddChild(tool);
    Step(3);
    Check("editmode.scripts_off", ce.Frames == 0 && !ce.IsReadyForTest && ct.Frames == 3, $"{ce.Frames} {ct.Frames}");
    tree.ScriptsActive = true;
    Check("editmode.play_starts_ready", ce.IsReadyForTest);
    Step(2);
    Check("editmode.play_processes", ce.Frames == 2, $"{ce.Frames}");
    edited.Free(); tool.Free();

    // ── 3. resources: cache and sharing ───────────────────────────────────────────────────
    var stats1 = Resources.Load<TestStats>("res://resources/grunt.res.json");
    var stats2 = Resources.Load<TestStats>("res://resources/grunt.res.json");
    Check("resource.load", stats1.Health == 7 && stats1.Speed == 2.5f && stats1.Tint.Equals(Color.White), $"{stats1.Health} {stats1.Speed}");
    Check("resource.cached", ReferenceEquals(stats1, stats2));
    var dup = stats1.Duplicate<TestStats>();
    Check("resource.duplicate", !ReferenceEquals(dup, stats1) && dup.Health == 7 && dup.ResourcePath == null);

    // ── 4. scenes: instances, overrides, connections, node refs ───────────────────────────
    TestReceiver.Calls = 0; TestEnemy.Fired = 0;
    var level = ProjectGame.Boot(w, Project.Settings)!;   // autoloads (in order), then the main scene
    var g1 = level.GetNode<TestEnemy>("Grunt1");
    var g2 = level.GetNode<TestEnemy>("Grunt2");
    Check("instance.defaults", g1.Speed == 3 && g1.Stats == stats1, $"{g1.Speed}");
    Check("instance.override_export", g2.Speed == 5, $"{g2.Speed}");
    Check("instance.override_child", level.GetNode("Grunt2/Body").Transform.Scale == new Vector3(2) && !level.GetNode("Grunt2/Body/Eye").Visible
          && level.GetNode("Grunt2/Body").GetComponent<MeshComponent>()!.Material.Name == "red");
    Check("instance.added_child", level.GetNodeOrNull("Grunt2/Hat") is { } hat && hat.Owner == level);
    Check("instance.owner", level.GetNode("Grunt2/Body").Owner == level.GetNode("Grunt2") && level.GetNode("Grunt2").Owner == level);
    Check("instance.groups", tree.GetNodesInGroup("enemies").Count == 2 && tree.GetNodesInGroup<TestEnemy>("enemies").Count == 2);
    Check("noderef.export", level.Script is TestLevel tl && tl.Target == level.GetNode("Grunt2"));
    Check("autoload.order", TestGame.Log == "Game.ready,Second.ready(sees Game),Level.ready(sees Game)", TestGame.Log);
    // file connections: inside the enemy scene (Emitter → Enemy.OnFired) and from the level into an instance
    level.GetNode<TestEmitter>("Grunt1/Emitter").Fire(3);
    Check("signal.file_inner", TestEnemy.Fired == 3, $"{TestEnemy.Fired}");
    Check("signal.file_outer", TestReceiver.Calls == 1 && TestReceiver.LastValue == 3, $"{TestReceiver.Calls}");
    Check("signal.file_absolute", TestGame.FiredSum == 3, $"{TestGame.FiredSum}");
    // code connections
    int got = 0, once = 0, deferred = 0;
    var em = level.GetNode<TestEmitter>("Grunt2/Emitter");
    Action<int> h = v => got += v;
    em.Fired.Connect(h);
    em.Fired.Connect(v => once++, ConnectFlags.OneShot);
    em.Fired.Connect(v => deferred++, ConnectFlags.Deferred);
    em.Fire(2); em.Fire(2);
    Check("signal.code", got == 4 && once == 1, $"{got} {once}");
    Check("signal.deferred", deferred == 0);
    Step(1);
    Check("signal.deferred_ran", deferred == 2, $"{deferred}");
    em.Fired.Disconnect(h);
    em.Fire(1);
    Check("signal.disconnect", got == 4);
    Check("signal.introspect", Signals.ConnectionsFrom(level.GetNode("Grunt1/Emitter")).Count() == 3
          && ClassDB.SignalsOf(typeof(TestEmitter)).Any(s => s.Name == "Fired" && s.ParameterTypes.SequenceEqual(new[] { typeof(int) })));
    Check("signal.event_style", ClassDB.SignalsOf(typeof(TestEmitter)).Any(s => s.Name == "Pinged" && s.Kind == "event"));
    // queue_free of an instance drops connections into it on emit
    var callsBefore = TestReceiver.Calls;

    // ── 5. round-trip: save → load → save identical ───────────────────────────────────────
    var saved1 = SceneFiles.ToJson(level);
    if (Environment.GetEnvironmentVariable("STD_DUMP") != null) Console.WriteLine(saved1);
    Write("scenes/level_rt.scene.json", saved1);
    var rt = tree.ChangeSceneNow(PackedScene.Load("res://scenes/level_rt.scene.json"));
    var saved2 = SceneFiles.ToJson(rt);
    Check("roundtrip.identical", saved1 == saved2, Diff(saved1, saved2));
    Check("roundtrip.absolute_connection", saved1.Contains("\"to\": \"/root/Game\""));
    // a scene that never entered the tree (absolute connections not wired yet) saves the same text
    var detached = PackedScene.Load("res://scenes/level_rt.scene.json").Instantiate(w);
    Check("roundtrip.detached_same", SceneFiles.ToJson(detached) == saved2, Diff(saved2, SceneFiles.ToJson(detached)));
    detached.Free();
    var j1 = JsonNode.Parse(saved1)!;
    var g2j = j1["nodes"]!.AsArray().First(n => n!["name"]!.ToString() == "Grunt2")!;
    Check("roundtrip.overrides_only", j1["nodes"]!.AsArray().First(n => n!["name"]!.ToString() == "Grunt1")!.AsObject().Count == 3   // name, scene, position
          && g2j["script"]!.AsObject().Count == 1 && g2j["overrides"]!["Body"]!["scale"] != null && g2j["children"]!.AsArray().Count == 1,
          g2j.ToJsonString());
    var enemyProbe = PackedScene.Load("res://scenes/enemy.scene.json").Instantiate(w);
    var enemySaved = SceneFiles.ToJson(enemyProbe);
    enemyProbe.Free();
    Check("roundtrip.non_default_exports", enemySaved.Contains("\"stats\": \"res://resources/grunt.res.json\"")
          && !enemySaved.Contains("\"speed\"") && !enemySaved.Contains("\"kind\""), enemySaved.Split('\n')[3]);
    // a runtime-spawned node is not saved
    rt.AddChild(new SimObject(w.NextId(), "Bullet"));
    Check("save.owned_only", !SceneFiles.ToJson(rt).Contains("Bullet"));

    // ── 6. editing the source scene updates every instance (overrides kept) ───────────────
    var enemyText = Read("scenes/enemy.scene.json").Replace("\"speed\": 3", "\"speed\": 4").Replace("\"y\":0.5", "\"y\":0.75");
    Write("scenes/enemy.scene.json", enemyText);
    File.SetLastWriteTimeUtc(Path.Combine(dir, "scenes/enemy.scene.json"), DateTime.UtcNow.AddSeconds(2));
    Resources.ReloadIfChanged("res://scenes/enemy.scene.json");
    var r1 = rt.GetNode<TestEnemy>("Grunt1");
    var r2 = rt.GetNode<TestEnemy>("Grunt2");
    Check("source_edit.plain_instance", r1.Speed == 4 && r1.Node.GetNode("Body").Transform.Position.Y == 0.75f, $"{r1.Speed} {r1.Node.GetNode("Body").Transform.Position}");
    Check("source_edit.override_kept", r2.Speed == 5 && r2.Node.GetNode("Body").Transform.Scale == new Vector3(2) && r2.Node.GetNodeOrNull("Hat") != null
          && r2.Node.GetNode("Body").Transform.Position.Y == 0.75f, $"{r2.Speed}");
    Check("source_edit.noderef_rebound", rt.Script is TestLevel tl2 && tl2.Target == r2.Node);
    TestReceiver.Calls = 0;
    r1.Node.GetNode<TestEmitter>("Emitter").Fire(1);
    Check("source_edit.outer_connection_rewired", TestReceiver.Calls == 1, $"{TestReceiver.Calls}");

    // revert / unpack
    var rev = SceneFiles.RevertOverrides(rt.GetNode("Grunt2"));
    Check("instance.revert", rev.GetScript<TestEnemy>()!.Speed == 4 && rev.GetNodeOrNull("Hat") == null
          && rev.GetNode("Body").Transform.Scale == Vector3.One && rev.Transform.Position == new Vector3(-2, 0, 1), $"{rev.GetScript<TestEnemy>()!.Speed}");
    SceneFiles.Unpack(rev);
    var unpacked = SceneFiles.ToJson(rt);
    Check("instance.unpack", rev.SceneFilePath == null && unpacked.Contains("\"name\": \"Eye\"") && rev.GetNode("Body").Owner == rt);

    // ── 7. resource hot reload in place ───────────────────────────────────────────────────
    int changed = 0;
    stats1.Changed.Connect(() => changed++);
    Write("resources/grunt.res.json", """{ "type": "TestStats", "health": 9 }""");
    File.SetLastWriteTimeUtc(Path.Combine(dir, "resources/grunt.res.json"), DateTime.UtcNow.AddSeconds(3));
    Resources.ReloadIfChanged("res://resources/grunt.res.json");
    Check("resource.hot_reload", stats1.Health == 9 && stats1.Speed == 1f && changed == 1 && ReferenceEquals(r1.Stats, stats1), $"{stats1.Health} {stats1.Speed} {changed}");
    var saveRes = new TestStats { Health = 1 };
    Resources.Save(saveRes, "res://resources/one.res.json");
    Check("resource.save_non_default", Read("resources/one.res.json").Contains("\"health\": 1") && !Read("resources/one.res.json").Contains("speed"));

    // ── 8. input map ──────────────────────────────────────────────────────────────────────
    Step(1);
    Input.ActionPress("jump");
    Step(1);
    Check("input.just_pressed", Input.IsActionPressed("jump") && Input.IsActionJustPressed("jump"));
    Step(1);
    Check("input.held", Input.IsActionPressed("jump") && !Input.IsActionJustPressed("jump"));
    Input.ActionRelease("jump");
    Step(1);
    Check("input.released", !Input.IsActionPressed("jump") && Input.IsActionJustReleased("jump"));
    Input.ActionPress("right"); Input.ActionPress("up", 0.5f);
    Step(1);
    var v = Input.GetVector("left", "right", "up", "down");
    Check("input.vector", MathF.Abs(v.X - 0.894f) < 0.01f && MathF.Abs(v.Y + 0.447f) < 0.01f, $"{v}");
    Input.ReleaseAllSimulated();
    Check("input.bindings", Input.BindingsOf("left").SequenceEqual(new[] { "A", "Left", "Pad:LeftX-" }), string.Join(",", Input.BindingsOf("left")));
    Check("layers", Project.Layer("enemies") == 4 && Project.LayerMask("world", "player") == 3);

    // ── 9. exports introspection ─────────────────────────────────────────────────────────
    var ex = ClassDB.ExportsOf(typeof(TestEnemy));
    var speed = ex.First(e => e.Name == "Speed");
    Check("exports.introspect", speed.Kind == ExportKind.Float && speed.Min == 0 && speed.Max == 10 && (float)speed.Default! == 3f
          && ex.Any(e => e.Name == "Kind" && e.EnumNames!.Contains("Big")) && ex.Any(e => e.Name == "Stats" && e.Kind == ExportKind.Resource), string.Join(", ", ex));
    speed.SetValue(r1, 6.0);   // loosely typed (double) from a tool
    Check("exports.set_coerce", r1.Speed == 6f);
    Check("inspectable", Inspectables.MembersOf(typeof(TestEntity)).Select(m => m.Name).SequenceEqual(new[] { "Name", "Hunger", "Id" })
          && Inspectables.MembersOf(typeof(TestEntity)).Last().ReadOnly);

    Console.WriteLine(fails == 0 ? "STANDARD_TEST PASS" : $"STANDARD_TEST FAIL ({fails})");
    try { Directory.Delete(dir, true); } catch { }
});

static string Diff(string a, string b)
{
    var la = a.Split('\n'); var lb = b.Split('\n');
    for (int i = 0; i < Math.Min(la.Length, lb.Length); i++)
        if (la[i] != lb[i]) return $"line {i + 1}: '{la[i].Trim()}' vs '{lb[i].Trim()}'";
    return la.Length == lb.Length ? "" : $"lengths {la.Length} vs {lb.Length}";
}

static class Log
{
    static readonly List<string> _l = new();
    public static void Add(string s) => _l.Add(s);
    public static void Clear() => _l.Clear();
    public static IEnumerable<string> Where(Func<string, bool> f) => _l.Where(f);
    public static int Count(Func<string, bool> f) => _l.Count(f);
    public static int FindIndex(Predicate<string> f) => _l.FindIndex(f);
    public static string Join() => string.Join(",", _l);
}

sealed class LogScript : NodeScript
{
    public string Tag = "";
    public override void EnterTree() => Log.Add("enter:" + Tag);
    public override void Ready() => Log.Add("ready:" + Tag);
    public override void Process(float dt) => Log.Add("process:" + Tag);
    public override void PhysicsProcess(float dt) => Log.Add("physics:" + Tag);
    public override void OnInput(InputEvent e) => Log.Add("input:" + Tag);
    public override void OnUnhandledInput(InputEvent e) => Log.Add("unhandled:" + Tag);
    public override void ExitTree() => Log.Add("exit:" + Tag);
}

class Counter : NodeScript
{
    public int Frames, Physics;
    public bool IsReadyForTest;
    public override void Ready() => IsReadyForTest = true;
    public override void Process(float dt) => Frames++;
    public override void PhysicsProcess(float dt) => Physics++;
}

[Tool] sealed class ToolCounter : Counter { }

public sealed class TestStats : Resource
{
    [Export] public int Health = 3;
    [Export] public float Speed = 1f;
    [Export] public Color Tint = Color.White;
}

public enum EnemyKind { Small, Big }

public sealed class TestEnemy : NodeScript
{
    public static int Fired;
    [Export(Min = 0, Max = 10)] public float Speed = 3f;
    [Export] public EnemyKind Kind = EnemyKind.Small;
    [Export] public TestStats? Stats;
    public void OnFired(int v) => Fired += v;
}

public sealed class TestEmitter : NodeScript
{
    public readonly Signal<int> Fired = new();
    [Signal] public event Action? Pinged;
    public void Fire(int v) { Fired.Emit(v); Pinged?.Invoke(); }
}

public sealed class TestReceiver : NodeScript
{
    public static int Calls, LastValue;
    public void OnAnyFired(int v) { Calls++; LastValue = v; }
}

public sealed class TestLevel : NodeScript
{
    [Export] public SimObject? Target;
    public override void Ready() => TestGame.Log += GetNodeOrNull("/root/Game") != null ? ",Level.ready(sees Game)" : ",Level.ready(NO Game)";
}

public sealed class TestGame : NodeScript
{
    public static string Log = "";
    public static int FiredSum;
    public override void Ready() => Log += "Game.ready";
    public void OnFired(int v) => FiredSum += v;
}

public sealed class TestSecond : NodeScript
{
    public override void Ready() => TestGame.Log += GetNodeOrNull("/root/Game") != null ? ",Second.ready(sees Game)" : ",Second.ready(NO Game)";
}

[Inspectable]
public sealed class TestEntity
{
    public string Name = "";
    public float Hunger;
    public int Id { get; } = 3;
    public object? NotShown;
}
