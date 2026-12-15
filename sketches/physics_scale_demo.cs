#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// Physics at scale: a 5,000+ collider dungeon with characters walking it.
//
//   dotnet run sketches/physics_scale_demo.cs                         # interactive
//   dotnet run sketches/physics_scale_demo.cs -- --shot out.png --frames 120
//   dotnet run sketches/physics_scale_demo.cs -- --maze 60            # 60x60 maze (~11k colliders)
//
// Every wall, pillar and floor tile is an ordinary scene object with a BoxCollider — the way a
// prototype would build it — and they all render through instancing. The navmesh is baked from
// that collision, characters path across it with CharacterControllers, and the console prints what
// it all costs, with the original linear scan alongside for comparison.
using BdvEngine;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;

var cli = Environment.GetCommandLineArgs();
int mazeN = int.TryParse(Arg("--maze"), out var n) ? n : 42;
const float Cell = 2f, Wall = 0.4f, WallH = 2.5f;
const int Walkers = 40;
float half = mazeN * Cell * 0.5f;

NavMesh nav = null!;
var walkers = new List<Walker>();
var rng = new Random(5);
double moveMs = 0;
int moveCount = 0, frame = 0;

Sketch.Run(
    setup: w =>
    {
        w.Camera.Perspective(fovDegrees: 50, near: 0.3f, far: 400f);
        w.Camera.AddControls(new OrbitControls(target: new Vector3(-half * 0.35f, 0, -half * 0.35f),
                                               distance: half * 0.95f, yaw: 0.6f, pitch: 0.85f));
        w.Environment.Sky = new Vector3(0.20f, 0.22f, 0.27f);
        w.Environment.Ambient = new Vector3(0.36f, 0.34f, 0.33f);
        w.Add(new DirectionalLight(new Vector3(-0.45f, -1f, -0.3f)));
        w.Environment.Shadows.Distance = half * 0.7f;

        string stone = Materials.Standard("stone", new Color(150, 136, 118));
        string pillar = Materials.Standard("pillar", new Color(112, 100, 92));
        string floor = Materials.Standard("floor", new Color(66, 64, 70));
        string body = Materials.Standard("walker", new Color(255, 150, 60));

        // ── build: one scene object + BoxCollider per maze box ──
        var sw = Stopwatch.StartNew();
        var boxes = BuildMaze(mazeN, new Random(7));
        foreach (var (center, size, kind) in boxes)
        {
            var h = w.Add(Primitives.Cube()).At(center).Scale(size.X, size.Y, size.Z)
                     .Material(kind == 0 ? pillar : kind == 1 ? stone : floor);
            h.Object.AddComponent(new BoxCollider(Vector3.One));
        }
        double buildMs = sw.Elapsed.TotalMilliseconds;
        sw.Restart();
        w.Scene.RebakeMatrices();
        PhysicsWorld.Raycast(new Vector3(0, 10, 0), -Vector3.UnitY, 20f, out _);   // builds the grid
        double gridMs = sw.Elapsed.TotalMilliseconds;
        var st = PhysicsWorld.Stats;
        Console.WriteLine($"SCALE colliders={PhysicsWorld.Count} build_ms={buildMs:F1} rebake+grid_ms={gridMs:F1} " +
                          $"cells={st.Cells} cell_size={st.CellSize:F2}");

        // ── navmesh from the collision ──
        sw.Restart();
        nav = NavMeshBuilder.Build(new NavBakeSettings
        {
            Bounds = new Bounds(new Vector3(-half, -2, -half), new Vector3(half, WallH + 3, half)),
            // Sample spacing must be finer than the thinnest wall, or rays fall between walls and the
            // bake never sees them: the bake point-samples the collision world.
            CellSize = 0.3f, AgentRadius = 0.35f, AgentHeight = 1.8f, StepHeight = 0.35f, Verbose = false,
        });
        Console.WriteLine($"SCALE navmesh polys={nav.Polys.Count} cells={nav.WalkableCells} bake_ms={sw.Elapsed.TotalMilliseconds:F0}");

        // ── A/B: the same rays through the grid and through the original linear scan ──
        var rays = new List<(Vector3 o, Vector3 d)>();
        for (int i = 0; i < 1000; i++)
        {
            var o = new Vector3(R(-half, half), R(0.2f, 2.4f), R(-half, half));
            var d = Vector3.Normalize(new Vector3(R(-1, 1), R(-0.3f, 0.1f), R(-1, 1)));
            rays.Add((o, d));
        }
        double gridRays = TimeRays(rays, BroadphaseMode.SpatialHash, out int hitsGrid);
        double linRays = TimeRays(rays, BroadphaseMode.Linear, out int hitsLin);
        Console.WriteLine($"SCALE rays_per_ms grid={rays.Count / gridRays:F0} linear={rays.Count / linRays:F1} " +
                          $"speedup={linRays / gridRays:F0}x hits={hitsGrid}/{hitsLin}");

        // ── walkers: capsule + CharacterController, steered along navmesh paths ──
        for (int i = 0; i < Walkers; i++)
        {
            var o = new SimObject(w.NextId(), $"walker{i}");
            o.Transform.Position = RandomCell() + new Vector3(0, 0.1f, 0);
            var cap = new CapsuleCollider(0.35f, 1.8f, new Vector3(0, 0.9f, 0));
            o.AddComponent(cap);
            var cc = new CharacterController(cap);
            o.AddComponent(cc);
            var vis = new SimObject(w.NextId(), "body");
            vis.Transform.Position = new Vector3(0, 0.9f, 0);
            vis.Transform.Scale = new Vector3(0.7f, 1.8f, 0.7f);
            vis.AddComponent(new MeshComponent(Primitives.Sphere(14, 10).Mesh, body));
            o.AddChild(vis);
            w.Add(o);
            walkers.Add(new Walker(o, cc));
        }
        w.Scene.RebakeMatrices();

        // Linear-scan cost of the same controller work, measured once for the printout.
        PhysicsWorld.Broadphase = BroadphaseMode.Linear;
        var lt = Stopwatch.StartNew();
        for (int i = 0; i < 5; i++) StepWalkers(1f / 60f);
        double linMoveMs = lt.Elapsed.TotalMilliseconds / (5 * Walkers);
        PhysicsWorld.Broadphase = BroadphaseMode.SpatialHash;
        lt.Restart();
        for (int i = 0; i < 5; i++) StepWalkers(1f / 60f);
        double gridMoveMs = lt.Elapsed.TotalMilliseconds / (5 * Walkers);
        Console.WriteLine($"SCALE move_us grid={gridMoveMs * 1000:F1} linear={linMoveMs * 1000:F0} " +
                          $"speedup={linMoveMs / gridMoveMs:F0}x");
    },
    update: (w, dt) =>
    {
        var t = Stopwatch.StartNew();
        StepWalkers((float)Math.Min(dt, 1.0 / 30.0));
        moveMs += t.Elapsed.TotalMilliseconds;
        moveCount += walkers.Count;

        if (++frame % 60 == 0)
        {
            var st = PhysicsWorld.Stats;
            Console.WriteLine($"SCALE frame={frame} walkers={walkers.Count} avg_move_us={moveMs / moveCount * 1000:F1} " +
                              $"sync_ms={st.LastSyncMs:F3} live={st.Live} grid={st.Grid}");
        }
    }
);

void StepWalkers(float dt)
{
    foreach (var wk in walkers)
    {
        var p = wk.Obj.Transform.Position;
        if (wk.Path.Count == 0 || wk.Index >= wk.Path.Count)
        {
            wk.Path.Clear();
            wk.Index = 0;
            if (!nav.FindPath(p, RandomCell(), wk.Path)) { wk.Cc.Move(Vector3.Zero, dt); continue; }
        }
        var to = wk.Path[wk.Index] - p;
        to.Y = 0;
        if (to.Length() < 0.4f) { wk.Index++; wk.Cc.Move(Vector3.Zero, dt); continue; }
        wk.Cc.Move(Vector3.Normalize(to) * 3.5f, dt);
    }
}

double TimeRays(List<(Vector3 o, Vector3 d)> list, BroadphaseMode mode, out int hits)
{
    PhysicsWorld.Broadphase = mode;
    hits = 0;
    var t = Stopwatch.StartNew();
    foreach (var (o, d) in list) if (PhysicsWorld.Raycast(o, d, 40f, out _)) hits++;
    double ms = t.Elapsed.TotalMilliseconds;
    PhysicsWorld.Broadphase = BroadphaseMode.SpatialHash;
    return ms;
}

float R(float a, float b) => a + (float)rng.NextDouble() * (b - a);

Vector3 CellCenter(int x, int z) => new(-half + (x + 0.5f) * Cell, 0f, -half + (z + 0.5f) * Cell);
Vector3 RandomCell() => CellCenter(rng.Next(mazeN), rng.Next(mazeN));

// Recursive-backtracker maze: kind 0 = pillar, 1 = wall segment, 2 = floor tile.
List<(Vector3 center, Vector3 size, int kind)> BuildMaze(int size, Random r)
{
    var hWall = new bool[size, size + 1];
    var vWall = new bool[size + 1, size];
    for (int x = 0; x < size; x++) for (int z = 0; z <= size; z++) hWall[x, z] = true;
    for (int x = 0; x <= size; x++) for (int z = 0; z < size; z++) vWall[x, z] = true;
    var seen = new bool[size, size];
    var stack = new Stack<(int x, int z)>();
    stack.Push((0, 0)); seen[0, 0] = true;
    while (stack.Count > 0)
    {
        var (cx, cz) = stack.Peek();
        var opts = new List<(int x, int z)>();
        if (cx > 0 && !seen[cx - 1, cz]) opts.Add((cx - 1, cz));
        if (cx < size - 1 && !seen[cx + 1, cz]) opts.Add((cx + 1, cz));
        if (cz > 0 && !seen[cx, cz - 1]) opts.Add((cx, cz - 1));
        if (cz < size - 1 && !seen[cx, cz + 1]) opts.Add((cx, cz + 1));
        if (opts.Count == 0) { stack.Pop(); continue; }
        var (nx, nz) = opts[r.Next(opts.Count)];
        if (nx != cx) vWall[Math.Max(nx, cx), cz] = false; else hWall[cx, Math.Max(nz, cz)] = false;
        seen[nx, nz] = true;
        stack.Push((nx, nz));
    }
    // A few extra openings so there are loops, and walkers don't all queue down one corridor.
    for (int i = 0; i < size * size / 8; i++)
    {
        int x = r.Next(1, size), z = r.Next(0, size);
        vWall[x, z] = false;
    }

    var list = new List<(Vector3, Vector3, int)>();
    float y = WallH * 0.5f;
    for (int x = 0; x <= size; x++)
    for (int z = 0; z <= size; z++)
        list.Add((new Vector3(-half + x * Cell, y, -half + z * Cell), new Vector3(Wall, WallH, Wall), 0));
    for (int x = 0; x < size; x++)
    for (int z = 0; z <= size; z++)
        if (hWall[x, z])
            list.Add((new Vector3(-half + (x + 0.5f) * Cell, y, -half + z * Cell), new Vector3(Cell - Wall, WallH, Wall), 1));
    for (int x = 0; x <= size; x++)
    for (int z = 0; z < size; z++)
        if (vWall[x, z])
            list.Add((new Vector3(-half + x * Cell, y, -half + (z + 0.5f) * Cell), new Vector3(Wall, WallH, Cell - Wall), 1));
    for (int x = 0; x < size; x++)
    for (int z = 0; z < size; z++)
        list.Add((CellCenter(x, z) - new Vector3(0, 0.1f, 0), new Vector3(Cell, 0.2f, Cell), 2));
    return list;
}

string? Arg(string flag)
{
    int i = Array.IndexOf(cli, flag);
    return i >= 0 && i + 1 < cli.Length ? cli[i + 1] : null;
}

sealed class Walker(SimObject obj, CharacterController cc)
{
    public SimObject Obj = obj;
    public CharacterController Cc = cc;
    public List<Vector3> Path = new();
    public int Index;
}
