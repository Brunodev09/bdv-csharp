#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// The C# console's test scene (tools/check_console.cs, docs/native/console.md): a first-person player that walks with WASD
// through a CharacterController (colliders apply) and looks with the mouse, a wall 6 m ahead, input counters, and a debug
// surface exposed through Dbg — internal types with private members, a function, a live value.
//   tools/bdv-live sketches/console_test.cs --offscreen --port 5341      then   tools/bdv eval --port 5341 'dbg.help()'
using BdvEngine;
using BdvEngine.Dev;
using System.Numerics;

var level = new Level();
var player = new Player();
var lunges = new Lunges();

Sketch.Run(title: "console test", setup: w =>
{
    w.Camera.Perspective(70);
    w.Environment.Sky = new Vector3(0.10f, 0.11f, 0.14f);
    w.Environment.Ambient = new Vector3(0.6f);
    w.Add(new DirectionalLight(new Vector3(-0.3f, -1f, -0.4f)));

    // floor (a collider box under y = 0) and a wall across the corridor, 6 m ahead (its face at z = -5.5)
    var floor = new SimObject(w.NextId(), "floor");
    floor.Transform.Position = new Vector3(0, -0.5f, 0);
    floor.Transform.Scale = new Vector3(40, 1, 40);
    floor.AddComponent(new MeshComponent(Primitives.Cube().Mesh, Materials.New("ct_floor", new Color(70, 72, 80))));
    floor.AddComponent(new BoxCollider(Vector3.One));
    w.Add(floor);
    level.WallMaterial = Materials.New("ct_wall", new Color(200, 40, 40));
    level.WallMaterial.Shading = MaterialShading.Unlit;
    var wall = new SimObject(w.NextId(), "wall");
    wall.Transform.Position = new Vector3(0, 2, -6);
    wall.Transform.Scale = new Vector3(20, 4, 1);
    wall.AddComponent(new MeshComponent(Primitives.Cube().Mesh, level.WallMaterial));
    wall.AddComponent(new BoxCollider(Vector3.One));
    w.Add(wall);
    level.Wall = wall;

    // the player: capsule + character controller, feet at the origin of its node
    var body = new SimObject(w.NextId(), "player");
    var capsule = new CapsuleCollider(0.35f, 1.8f, new Vector3(0, 0.9f, 0));
    body.AddComponent(capsule);
    player.Controller = new CharacterController(capsule);
    body.AddComponent(player.Controller);
    body.Transform.Position = new Vector3(0, 0.05f, 0);
    w.Add(body);
    player.Body = body;
    level.Self = level;   // a cycle for the console's JSON

    Dbg.Expose("lunges", lunges, "lunge tuning: Drag(frames), Reach");
    Dbg.Expose("level", level);
    Dbg.Expose("dawn", () => { level.Dawns++; level.WallMaterial!.Color = new Color(40, 60, 220); }, "skip to dawn (the wall turns blue)");
    Dbg.Expose("castWords", (int n) => lunges.Cast(n));
    Dbg.Live("player", () => player);
    Console.WriteLine("CONSOLE_TEST setup");
},
update: (w, dt) =>
{
    // mouse look from the raw delta (no pointer lock needed): yaw + = left, like PointerLockControls
    var d = InputManager.MouseDelta;
    player.Yaw -= d.X * 0.0025f;
    player.Pitch = Math.Clamp(player.Pitch - d.Y * 0.0025f, -1.5f, 1.5f);
    var fwd = new Vector3(-MathF.Sin(player.Yaw), 0, -MathF.Cos(player.Yaw));
    var right = new Vector3(MathF.Cos(player.Yaw), 0, -MathF.Sin(player.Yaw));
    float f = (InputManager.IsKeyDown(Key.W) ? 1 : 0) - (InputManager.IsKeyDown(Key.S) ? 1 : 0);
    float r = (InputManager.IsKeyDown(Key.D) ? 1 : 0) - (InputManager.IsKeyDown(Key.A) ? 1 : 0);
    var wish = fwd * f + right * r;
    if (wish.LengthSquared() > 1) wish = Vector3.Normalize(wish);
    player.Controller!.Move(wish * Player.Speed, dt);
    if (wish.LengthSquared() > 0) player.WalkedSeconds += dt;

    if (InputManager.WasKeyPressed(Key.Space)) player.Jumps++;
    player.Typed += InputManager.ConsumeTypedString();
    player.Wheel += InputManager.ConsumeWheelDelta();
    if (InputManager.WasLeftClicked) { player.Clicks++; player.LastClick = InputManager.GetMousePosition(); }
    if (InputManager.WasRightClicked) player.RightClicks++;
    player.Updates++;

    var eye = player.Body!.Transform.Position + new Vector3(0, 1.6f, 0);
    var look = new Vector3(-MathF.Sin(player.Yaw) * MathF.Cos(player.Pitch), MathF.Sin(player.Pitch), -MathF.Cos(player.Yaw) * MathF.Cos(player.Pitch));
    w.Camera.Position = eye;
    w.Camera.Target = eye + look;
    w.Camera.Up = Vector3.UnitY;

    // the allocation probe (check_console): with no eval pending, the console's per-frame pump allocates nothing
    if (level.ProbeIn > 0 && --level.ProbeIn == 0)
    {
        long a0 = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100_000; i++) EvalService.Pump();
        int st = EvalService.HostState();
        level.ProbeBytes = GC.GetAllocatedBytesForCurrentThread() - a0;
        level.ProbeState = st;
        level.ProbeDone = true;
    }
});

/// <summary>Internal on purpose: the console reaches internal types and private members.</summary>
internal sealed class Lunges
{
    internal static int Hidden = 77;
    private int _secret = 1234;
    private readonly List<int> _drags = new();
    public float Reach { get; set; } = 2.5f;
    public int Drag(int frames) { _drags.Add(frames); return frames * 2; }
    private int Twice(int x) => 2 * x;
    internal string Cast(int words) => $"cast {words} word{(words == 1 ? "" : "s")}";
    public void Boom() => throw new InvalidOperationException("lunges went boom");
}

internal sealed class Player
{
    public const float Speed = 4f;
    public SimObject? Body;
    public CharacterController? Controller;
    public float Yaw, Pitch;
    public int Jumps, Clicks, RightClicks, Updates;
    public float Wheel;
    public string Typed = "";
    public Vector2 LastClick;
    public double WalkedSeconds;
    public Vector3 Pos => Body!.Transform.Position;
}

internal sealed class Level
{
    public Material? WallMaterial;
    public SimObject? Wall;
    public Level? Self;
    public int Dawns;
    // allocation probe
    public int ProbeIn;
    public long ProbeBytes = -1;
    public int ProbeState = -1;
    public bool ProbeDone;
}
