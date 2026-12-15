#:project GateKit/GateKit.csproj
#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// Physics-at-scale gate.
//
//   dotnet run tools/check_physics_scale.cs
//
// Builds a 5,000+ collider dungeon (a 42x42 maze: pillars, wall segments and floor tiles, plus
// barrels, columns, trigger volumes and a second collision layer) entirely in-process — no window,
// no GL — and holds the spatial-hash broadphase to two promises:
//
//   1. IDENTICAL results to the original linear scan. Not "close": the same collider, the same
//      distance and normal bit for bit, the same overlap lists in the same order, and the same
//      character positions after hundreds of controller moves. That includes ties (a ground ray
//      landing exactly on the seam between two floor tiles), triggers, layer masks, a door that
//      moves, a door that is disabled, bulk removal and re-registration, and a navmesh bake.
//   2. At least 10x faster at this size, for raycasts and for CharacterController.Move.
//
// The linear scan is still in the engine (PhysicsWorld.Broadphase = BroadphaseMode.Linear) exactly
// so this comparison can be made.
using GateKit;
using BdvEngine;
using System.Diagnostics;
using System.Numerics;

const int MazeN = 42;              // 42x42 cells -> 5,462 maze boxes
const float Cell = 2f, Wall = 0.3f, WallH = 2.5f;
float half = MazeN * Cell * 0.5f;

int nextId = 1;
var rng = new Random(1234);

// ── build ────────────────────────────────────────────────────────────────────
var sw = Stopwatch.StartNew();
var root = new SimObject(nextId++, "dungeon");
var boxes = BuildMaze(MazeN, new Random(7));
foreach (var (center, size, layer) in boxes)
{
    var o = new SimObject(nextId++, "wall");
    o.Transform.Position = center;
    o.Transform.Scale = size;
    o.AddComponent(new BoxCollider(Vector3.One) { Layer = layer });   // size LOCAL, scale carries it
    root.AddChild(o);
}
// Other shapes go through the grid too: barrels, columns, and trigger volumes.
var props = new List<SimObject>();
for (int i = 0; i < 300; i++)
{
    var o = new SimObject(nextId++, "barrel");
    o.Transform.Position = RandomFloor(rng) + new Vector3(0, 0.4f, 0);
    o.AddComponent(new SphereCollider(0.4f));
    root.AddChild(o); props.Add(o);
}
for (int i = 0; i < 100; i++)
{
    var o = new SimObject(nextId++, "column");
    o.Transform.Position = RandomFloor(rng);
    o.AddComponent(new CapsuleCollider(0.25f, 2.2f, new Vector3(0, 1.1f, 0)));
    root.AddChild(o); props.Add(o);
}
for (int i = 0; i < 150; i++)
{
    var o = new SimObject(nextId++, "trigger");
    o.Transform.Position = RandomFloor(rng) + new Vector3(0, 1f, 0);
    o.AddComponent(new SphereCollider(0.9f) { IsTrigger = true });
    root.AddChild(o); props.Add(o);
}
double buildMs = sw.Elapsed.TotalMilliseconds;

sw.Restart();
root.RebakeMatrices();
double bakeMs = sw.Elapsed.TotalMilliseconds;

int total = PhysicsWorld.Count;
sw.Restart();
PhysicsWorld.Raycast(new Vector3(0, 10, 0), -Vector3.UnitY, 20f, out _);   // first query builds the grid
double gridMs = sw.Elapsed.TotalMilliseconds;
var st = PhysicsWorld.Stats;

Gate.Info($"dungeon     : {boxes.Count:N0} maze boxes + {props.Count} props = {total:N0} colliders");
Gate.Info($"register    : {buildMs:F1} ms to create + register, {bakeMs:F1} ms RebakeMatrices, " +
          $"{gridMs:F1} ms first query (grid build)");
Gate.Info($"grid        : {st.Grid:N0} in grid, {st.Large} large, {st.Cells:N0} cells of {st.CellSize:F2}m");

// ── 1. raycasts ──────────────────────────────────────────────────────────────
var rays = new List<(Vector3 o, Vector3 d, float max, int mask, bool trig)>();
for (int i = 0; i < 4000; i++)
{
    var o = new Vector3(Rand(rng, -half, half), Rand(rng, 0.1f, 4f), Rand(rng, -half, half));
    Vector3 d = (i % 4) switch
    {
        0 => -Vector3.UnitY,                                                   // ground probe
        1 => Vector3.Normalize(new Vector3(Rand(rng, -1, 1), 0, Rand(rng, -1, 1))),   // line of sight
        _ => Vector3.Normalize(new Vector3(Rand(rng, -1, 1), Rand(rng, -1, 1), Rand(rng, -1, 1))),
    };
    if (d.LengthSquared() < 0.5f) d = Vector3.UnitX;
    // A share of ground rays start exactly on tile seams, where two tiles tie on distance.
    if (i % 16 == 0) o = new Vector3(MathF.Round(o.X / Cell) * Cell - half, 3f, o.Z);
    int mask = (i % 7) switch { 0 => 2, 1 => 1, _ => ~0 };
    rays.Add((o, d, Rand(rng, 0.5f, 80f), mask, i % 5 == 0));
}

var linRays = CastAll(BroadphaseMode.Linear, rays, out double linRayMs);
var gridRays = CastAll(BroadphaseMode.SpatialHash, rays, out double gridRayMs);
int rayMismatch = CountMismatch(linRays, gridRays);
int rayHits = linRays.Count(r => r.hit);

// ── 2. overlaps and ground heights ───────────────────────────────────────────
var overlapQueries = new List<(Vector3 a, Vector3 b, float r, bool capsule, int mask)>();
for (int i = 0; i < 3000; i++)
{
    var a = RandomFloor(rng) + new Vector3(Rand(rng, -1, 1), Rand(rng, 0, 2), Rand(rng, -1, 1));
    bool cap = i % 2 == 0;
    var b = cap ? a + new Vector3(0, Rand(rng, 0.5f, 1.6f), 0) : a;
    overlapQueries.Add((a, b, Rand(rng, 0.2f, i % 50 == 0 ? 12f : 1.2f), cap, i % 9 == 0 ? 2 : ~0));
}
var linOv = OverlapAll(BroadphaseMode.Linear, overlapQueries, out double linOvMs);
var gridOv = OverlapAll(BroadphaseMode.SpatialHash, overlapQueries, out double gridOvMs);
int ovMismatch = 0;
for (int i = 0; i < linOv.Count; i++) if (!linOv[i].SequenceEqual(gridOv[i])) ovMismatch++;

int groundMismatch = 0;
for (int i = 0; i < 1500; i++)
{
    var p = new Vector3(Rand(rng, -half, half), 5f, Rand(rng, -half, half));
    PhysicsWorld.Broadphase = BroadphaseMode.Linear;
    bool a = PhysicsWorld.GroundHeight(p, 10f, out float ya, out var na);
    PhysicsWorld.Broadphase = BroadphaseMode.SpatialHash;
    bool b = PhysicsWorld.GroundHeight(p, 10f, out float yb, out var nb);
    if (a != b || ya != yb || na != nb) groundMismatch++;
}

// ── 3. character controllers ─────────────────────────────────────────────────
const int Chars = 16, Frames = 120;
var linMoves = RunCharacters(BroadphaseMode.Linear, Chars, Frames, out double linMoveMs);
var gridMoves = RunCharacters(BroadphaseMode.SpatialHash, Chars, Frames, out double gridMoveMs);
int moveMismatch = 0;
for (int i = 0; i < linMoves.Count; i++) if (linMoves[i] != gridMoves[i]) moveMismatch++;
float travelled = 0;   // total path length, all characters
for (int f = 1; f < Frames; f++)
for (int c = 0; c < Chars; c++)
    travelled += Vector3.Distance(linMoves[(f - 1) * Chars + c], linMoves[f * Chars + c]);

// ── 4. a door that moves, a door that is disabled, bulk removal ──────────────
var doorObj = root.Children.First(o => o.Components.OfType<BoxCollider>().Any(c => c.Layer == 1)
                                       && o.Transform.Scale.Y > 2f && o.Transform.Scale.X > 1f);
var door = doorObj.GetComponent<BoxCollider>()!;
var probeRays = rays.Take(1500).ToList();

doorObj.Transform.Position += new Vector3(0, 0, Cell * 0.5f);   // slide it half a cell
doorObj.RebakeMatrices();
PhysicsWorld.SyncTransforms();
bool doorPromoted = door.Dynamic == false && PhysicsWorld.Stats.Live >= 1;
int movedMismatch = CountMismatch(CastAll(BroadphaseMode.Linear, probeRays, out _),
                                  CastAll(BroadphaseMode.SpatialHash, probeRays, out _));
for (int i = 0; i < PhysicsWorld.RestSyncsBeforeDemotion + 1; i++) PhysicsWorld.SyncTransforms();
bool doorDemoted = PhysicsWorld.Stats.Live == 0 && PhysicsWorld.CountStale() == 0;
int restedMismatch = CountMismatch(CastAll(BroadphaseMode.Linear, probeRays, out _),
                                   CastAll(BroadphaseMode.SpatialHash, probeRays, out _));

door.Enabled = false;   // no sync needed: Enabled is read per query
int disabledMismatch = CountMismatch(CastAll(BroadphaseMode.Linear, probeRays, out _),
                                     CastAll(BroadphaseMode.SpatialHash, probeRays, out _));
door.Enabled = true;

var removed = root.Children.Where((o, i) => i % 5 == 0)
                  .SelectMany(o => o.Components.OfType<Collider>()).ToList();
sw.Restart();
PhysicsWorld.Unregister(removed);
double removeMs = sw.Elapsed.TotalMilliseconds;
int removedMismatch = CountMismatch(CastAll(BroadphaseMode.Linear, probeRays, out _),
                                    CastAll(BroadphaseMode.SpatialHash, probeRays, out _));
sw.Restart();
PhysicsWorld.Register(removed);
double reAddMs = sw.Elapsed.TotalMilliseconds;
int readdedMismatch = CountMismatch(CastAll(BroadphaseMode.Linear, probeRays, out _),
                                    CastAll(BroadphaseMode.SpatialHash, probeRays, out _));

// ── 5. navmesh bakes the same from both ──────────────────────────────────────
var bake = new NavBakeSettings
{
    // Finer than the 0.3m walls, so the bake actually sees them (it point-samples the world).
    Bounds = new Bounds(new Vector3(-9, -2, -9), new Vector3(9, 6, 9)),
    CellSize = 0.25f, AgentRadius = 0.35f, AgentHeight = 1.8f, Verbose = false,
};
PhysicsWorld.Broadphase = BroadphaseMode.Linear;
sw.Restart();
var navLin = NavMeshBuilder.Build(bake);
double navLinMs = sw.Elapsed.TotalMilliseconds;
PhysicsWorld.Broadphase = BroadphaseMode.SpatialHash;
sw.Restart();
var navGrid = NavMeshBuilder.Build(bake);
double navGridMs = sw.Elapsed.TotalMilliseconds;
bool navSame = navLin.Polys.Count == navGrid.Polys.Count && navLin.WalkableCells == navGrid.WalkableCells
            && navLin.PortalCount() == navGrid.PortalCount()
            && navLin.Polys.Zip(navGrid.Polys).All(p => p.First.MinX == p.Second.MinX && p.First.MaxZ == p.Second.MaxZ
                                                        && p.First.Y == p.Second.Y);

// ── report ───────────────────────────────────────────────────────────────────
double raySpeedup = linRayMs / gridRayMs;
double ovSpeedup = linOvMs / gridOvMs;
double moveSpeedup = linMoveMs / gridMoveMs;
int moves = Chars * Frames;

Gate.Info($"raycasts    : {rays.Count} ({rayHits} hit)  linear {rays.Count / linRayMs:F0}/ms  " +
          $"grid {rays.Count / gridRayMs:F0}/ms  ({raySpeedup:F0}x)");
Gate.Info($"overlaps    : {overlapQueries.Count}  linear {overlapQueries.Count / linOvMs:F0}/ms  " +
          $"grid {overlapQueries.Count / gridOvMs:F0}/ms  ({ovSpeedup:F0}x)");
Gate.Info($"controller  : {moves} moves  linear {moves / linMoveMs:F2}/ms  grid {moves / gridMoveMs:F1}/ms  " +
          $"({moveSpeedup:F0}x); {Chars} characters walked {travelled:F0}m in total");
Gate.Info($"navmesh     : {navGrid.Polys.Count} polys; bake linear {navLinMs:F0} ms, grid {navGridMs:F0} ms " +
          $"({navLinMs / navGridMs:F0}x)");
Gate.Info($"bulk remove : {removed.Count} colliders in {removeMs:F2} ms, re-register {reAddMs:F2} ms");
Gate.Info($"frame sync  : {PhysicsWorld.Stats.LastSyncMs:F3} ms to re-check {PhysicsWorld.Stats.Grid:N0} statics");
Gate.Blank();

Gate.Check("5,000+ colliders registered", total >= 5000, $"{total:N0}");
Gate.Check("raycasts identical to linear", rayMismatch == 0, $"{rayMismatch} of {rays.Count} differ");
Gate.Check("overlaps identical (incl. order)", ovMismatch == 0, $"{ovMismatch} of {overlapQueries.Count} differ");
Gate.Check("ground heights identical", groundMismatch == 0, $"{groundMismatch} of 1500 differ");
Gate.Check("controller moves identical", moveMismatch == 0 && travelled > Chars * 2f,
           $"{moveMismatch} of {linMoves.Count} positions differ, {travelled:F0}m walked");
Gate.Check("moved door: promoted, exact", doorPromoted && movedMismatch == 0,
           $"live after sync, {movedMismatch} rays differ");
Gate.Check("rested door returns to grid", doorDemoted && restedMismatch == 0,
           $"{restedMismatch} rays differ after demotion");
Gate.Check("disabled collider ignored", disabledMismatch == 0, $"{disabledMismatch} rays differ");
Gate.Check("bulk remove / re-add exact", removedMismatch == 0 && readdedMismatch == 0,
           $"{removedMismatch} / {readdedMismatch} rays differ");
Gate.Check("navmesh bake identical", navSame,
           $"{navLin.Polys.Count} vs {navGrid.Polys.Count} polys, {navLin.WalkableCells} vs {navGrid.WalkableCells} cells");
Gate.Check("raycasts >= 10x faster", raySpeedup >= 10, $"{raySpeedup:F0}x");
Gate.Check("controller moves >= 10x faster", moveSpeedup >= 10, $"{moveSpeedup:F0}x");
Gate.Check("overlaps >= 10x faster", ovSpeedup >= 10, $"{ovSpeedup:F0}x");

return Gate.Report("PHYSICS SCALE PASS — grid matches the linear scan exactly, and is fast",
                   "PHYSICS SCALE FAIL");

// ── helpers ──────────────────────────────────────────────────────────────────

List<(bool hit, Collider? c, float d, Vector3 n, Vector3 p)> CastAll(
    BroadphaseMode mode, List<(Vector3 o, Vector3 d, float max, int mask, bool trig)> list, out double ms)
{
    PhysicsWorld.Broadphase = mode;
    PhysicsWorld.Raycast(Vector3.Zero, Vector3.UnitY, 1f, out _);   // settle anything pending first
    var outp = new List<(bool, Collider?, float, Vector3, Vector3)>(list.Count);
    var t = Stopwatch.StartNew();
    foreach (var r in list)
    {
        bool h = PhysicsWorld.Raycast(r.o, r.d, r.max, out var hit, r.mask, null, r.trig);
        outp.Add((h, hit.Collider, hit.Distance, hit.Normal, hit.Point));
    }
    ms = t.Elapsed.TotalMilliseconds;
    PhysicsWorld.Broadphase = BroadphaseMode.SpatialHash;
    return outp;
}

static int CountMismatch(List<(bool hit, Collider? c, float d, Vector3 n, Vector3 p)> a,
                         List<(bool hit, Collider? c, float d, Vector3 n, Vector3 p)> b)
{
    int n = 0;
    for (int i = 0; i < a.Count; i++)
        if (a[i].hit != b[i].hit || !ReferenceEquals(a[i].c, b[i].c) || a[i].d != b[i].d
            || a[i].n != b[i].n || a[i].p != b[i].p) n++;
    return n;
}

List<List<Collider>> OverlapAll(BroadphaseMode mode,
                                List<(Vector3 a, Vector3 b, float r, bool capsule, int mask)> list, out double ms)
{
    PhysicsWorld.Broadphase = mode;
    var outp = new List<List<Collider>>(list.Count);
    var t = Stopwatch.StartNew();
    foreach (var q in list)
        outp.Add(q.capsule ? PhysicsWorld.OverlapCapsule(q.a, q.b, q.r, q.mask)
                           : PhysicsWorld.OverlapSphere(q.a, q.r, q.mask));
    ms = t.Elapsed.TotalMilliseconds;
    PhysicsWorld.Broadphase = BroadphaseMode.SpatialHash;
    return outp;
}

// Spawn characters at fixed spots, drive them with a seeded random walk (some jumping), record
// every position every frame. Time advances like the engine's, so the per-frame sync runs too.
List<Vector3> RunCharacters(BroadphaseMode mode, int count, int frames, out double ms)
{
    PhysicsWorld.Broadphase = mode;
    var r = new Random(99);
    var ccs = new List<(SimObject o, CharacterController cc)>();
    for (int i = 0; i < count; i++)
    {
        var o = new SimObject(nextId++, $"char{i}");
        // Cell centres, so nobody spawns inside a wall; neighbours close enough to bump.
        o.Transform.Position = CellCenter(3 + (i % 4), 3 + (i / 4)) + new Vector3(0, 0.6f, 0);
        var cap = new CapsuleCollider(0.35f, 1.8f, new Vector3(0, 0.9f, 0));
        o.AddComponent(cap);
        var cc = new CharacterController(cap);
        o.AddComponent(cc);
        o.RebakeMatrices();
        ccs.Add((o, cc));
    }

    var trace = new List<Vector3>(count * frames);
    var heading = new Vector3[count];
    var t = Stopwatch.StartNew();
    for (int f = 0; f < frames; f++)
    {
        Time.Advance(1.0 / 60.0);
        for (int i = 0; i < ccs.Count; i++)
        {
            var (o, cc) = ccs[i];
            // Hold a heading for a while, like someone walking: into walls, along them, round corners.
            if (f % 30 == 0 || heading[i] == Vector3.Zero)
            {
                float a = (float)(r.NextDouble() * Math.Tau);
                heading[i] = new Vector3(MathF.Cos(a), 0, MathF.Sin(a)) * 4.5f;
            }
            if (r.NextDouble() < 0.02) cc.Jump(6f);
            cc.Move(heading[i], 1.0 / 60.0);
            trace.Add(o.Transform.Position);
        }
    }
    ms = t.Elapsed.TotalMilliseconds;

    foreach (var (o, cc) in ccs) PhysicsWorld.Unregister(cc.Capsule);
    PhysicsWorld.Broadphase = BroadphaseMode.SpatialHash;
    return trace;
}

Vector3 CellCenter(int x, int z) => new(-half + (x + 0.5f) * Cell, 0f, -half + (z + 0.5f) * Cell);

Vector3 RandomFloor(Random r) => CellCenter(r.Next(MazeN), r.Next(MazeN))
                                 + new Vector3(Rand(r, -0.5f, 0.5f), 0, Rand(r, -0.5f, 0.5f));

static float Rand(Random r, float a, float b) => a + (float)r.NextDouble() * (b - a);

// Recursive-backtracker maze: one box per pillar, per remaining wall segment and per floor tile.
// Every 9th wall segment is on layer 2, so layer masks get exercised at scale.
List<(Vector3 center, Vector3 size, int layer)> BuildMaze(int n, Random r)
{
    var hWall = new bool[n, n + 1];   // wall on the -z side of cell (x, z)
    var vWall = new bool[n + 1, n];   // wall on the -x side of cell (x, z)
    for (int x = 0; x < n; x++) for (int z = 0; z <= n; z++) hWall[x, z] = true;
    for (int x = 0; x <= n; x++) for (int z = 0; z < n; z++) vWall[x, z] = true;
    var seen = new bool[n, n];
    var stack = new Stack<(int x, int z)>();
    stack.Push((0, 0)); seen[0, 0] = true;
    while (stack.Count > 0)
    {
        var (cx, cz) = stack.Peek();
        var opts = new List<(int x, int z)>();
        if (cx > 0 && !seen[cx - 1, cz]) opts.Add((cx - 1, cz));
        if (cx < n - 1 && !seen[cx + 1, cz]) opts.Add((cx + 1, cz));
        if (cz > 0 && !seen[cx, cz - 1]) opts.Add((cx, cz - 1));
        if (cz < n - 1 && !seen[cx, cz + 1]) opts.Add((cx, cz + 1));
        if (opts.Count == 0) { stack.Pop(); continue; }
        var (nx, nz) = opts[r.Next(opts.Count)];
        if (nx != cx) vWall[Math.Max(nx, cx), cz] = false; else hWall[cx, Math.Max(nz, cz)] = false;
        seen[nx, nz] = true;
        stack.Push((nx, nz));
    }

    var list = new List<(Vector3, Vector3, int)>();
    float y = WallH * 0.5f;
    for (int x = 0; x <= n; x++)
    for (int z = 0; z <= n; z++)
        list.Add((new Vector3(-half + x * Cell, y, -half + z * Cell), new Vector3(Wall, WallH, Wall), 1));
    int k = 0;
    for (int x = 0; x < n; x++)
    for (int z = 0; z <= n; z++)
        if (hWall[x, z])
            list.Add((new Vector3(-half + (x + 0.5f) * Cell, y, -half + z * Cell),
                      new Vector3(Cell - Wall, WallH, Wall), ++k % 9 == 0 ? 2 : 1));
    for (int x = 0; x <= n; x++)
    for (int z = 0; z < n; z++)
        if (vWall[x, z])
            list.Add((new Vector3(-half + x * Cell, y, -half + (z + 0.5f) * Cell),
                      new Vector3(Wall, WallH, Cell - Wall), ++k % 9 == 0 ? 2 : 1));
    for (int x = 0; x < n; x++)
    for (int z = 0; z < n; z++)
        list.Add((CellCenter(x, z) - new Vector3(0, 0.1f, 0), new Vector3(Cell, 0.2f, Cell), 1));
    return list;
}
