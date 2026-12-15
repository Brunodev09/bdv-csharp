#:project GateKit/GateKit.csproj
#:project ../src/BdvEngine.Core/BdvEngine.Core.csproj
// [wyrdmark-physics] BdvEngine.Physics3D gate (Jolt inside BdvEngine.Core).
//
//   dotnet run -c Release tools/check_physics3d.cs            (-- --only character,heightfield …  to run some sections)
//
// In-process, CPU only, Core only (what a dedicated server links): every feature of the package against a scene made to break it.
//   bodies       a box falls and rests on a ground box; a rotated box tilts what lands on it; sleeping; teleport; mass override
//   shapes       sphere / capsule / cylinder / hull / mesh / compound: rest heights, compound child ids on hits, mutable compounds
//   queries      ray (point, normal, distance, filters, ignore), sweeps (sphere / capsule / shape), overlaps (sphere, box,
//                bounds), batches == single casts, queries from 8 threads while the world steps
//   contacts     impact speed of a drop, ended events, sensors enter / exit once per body pair, removal ends a sensor overlap
//   joints       hinge limits + motor, distance (rope) length, fixed weld, ball, slider, break force
//   ccd          a 0.05 m bullet at 300 m/s through a 0.1 m wall: stopped with CCD, through without
//   buoyancy     a half-density crate floats half under (volume model); a hull of probe points floats level at its draft
//   heightfield  HeightAt == ray hits; a sphere rests on it; an in-place edit (dig) under a resting box: same body, box settles
//                in the pit; holes; prepare on a worker thread
//   character    walk on flat ground, slope limit, step up, ground snap down a ramp, no walking up a wall, jump height,
//                a kinematic lift and a moving platform carry it (velocity inherited), a heaving dynamic deck carries a crew,
//                never stands on another character, pushes a crate, is pushed by another, swims at depth, crouch blocked
//                under a low roof, flies to a target height
//   karve        the EXPORTED WYRDMARK karve (port-assets GLB) → OpenHull: floats at its design draft, carries a crew on waves
//   components   RigidBody + colliders on SimObjects in a Scene: the node follows its body on the tree's fixed ticks
//   determinism  a scene with debris, joints, characters, buoyancy and an edit run twice → identical state hash; and with
//                1 thread vs the default count → identical
//   alloc        0 B per step (caller + all threads) once warm, with contacts, characters, buoyancy
//   perf         step cost of the stress mix (numbers; the sketch has the full stress)
using GateKit;
using BdvEngine;
using BdvEngine.Physics3D;
using System.Diagnostics;
using System.Numerics;

var only = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
for (int i = 0; i < args.Length; i++) if (args[i] == "--only" && i + 1 < args.Length) foreach (var s in args[++i].Split(',')) only.Add(s.Trim());
bool Run(string name) => only.Count == 0 || only.Contains(name);
const float DT = 1 / 60f;
static PhysicsWorld3D NewWorld(int threads = -1, bool det = false) => new(new Physics3DSettings { Threads = threads, Deterministic = det });
static BodyHandle Ground(PhysicsWorld3D w, float y = 0, float half = 50) => w.CreateBody(RigidBodyDesc.Static(PhysicsShape.Box(new Vector3(half, 0.5f, half)), new Vector3(0, y - 0.5f, 0)));
static void Steps(PhysicsWorld3D w, int n) { for (int i = 0; i < n; i++) w.Step(1 / 60f); }
static string V(Vector3 v) => $"({v.X:F3}, {v.Y:F3}, {v.Z:F3})";

// ─────────────────────────────── bodies ───────────────────────────────
if (Run("bodies"))
{
    using var w = NewWorld();
    var g = Ground(w);
    var box = w.CreateBody(RigidBodyDesc.Dynamic(PhysicsShape.Box(new Vector3(0.5f)), new Vector3(0, 3, 0), mass: 40));
    float mass = w.GetMass(box);
    Steps(w, 180);
    var p = w.GetPosition(box);
    Gate.Info($"bodies      : box rests at y {p.Y:F4} (0.5 expected), mass {mass:F2} kg, awake {w.IsAwake(box)}, first id {box}");
    Gate.Check("a box falls and rests (≤ 5 mm contact slop)", MathF.Abs(p.Y - 0.5f) < 0.006f && MathF.Abs(p.X) < 0.01f, $"y {p.Y:F4}");
    Gate.Check("mass override", MathF.Abs(mass - 40) < 0.01f, $"{mass}");
    Steps(w, 120);
    Gate.Check("a resting body falls asleep", !w.IsAwake(box), "still awake after 5 s");
    // a 30° tilted static box: a ball landing on it rolls off downhill (+X)
    var tilt = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 30 * MathF.PI / 180);
    w.CreateBody(RigidBodyDesc.Static(PhysicsShape.Box(new Vector3(2, 0.1f, 2), tilt), new Vector3(10, 1.5f, 0)));
    var ball = w.CreateBody(RigidBodyDesc.Dynamic(PhysicsShape.Sphere(0.2f), new Vector3(10, 3, 0)) with { Restitution = 0 });
    Steps(w, 120);
    var bp = w.GetPosition(ball);
    Gate.Info($"bodies      : ball dropped on a 30° oriented box ends at x {bp.X:F2} (rolled {(bp.X > 10 ? "-x" : "+x")}… {V(bp)})");
    Gate.Check("oriented boxes collide as rotated", MathF.Abs(bp.X - 10) > 1.0f, $"ball at {V(bp)}");
    w.SetPose(box, new Vector3(5, 5, 5), Quaternion.Identity);
    Gate.Check("teleport", Vector3.Distance(w.GetPosition(box), new Vector3(5, 5, 5)) < 1e-4f && w.IsAwake(box), V(w.GetPosition(box)));
    w.RemoveBody(box);
    Gate.Check("remove", !w.IsAlive(box) && w.BodyCount == 3, $"{w.BodyCount} bodies");
}

// ─────────────────────────────── shapes ───────────────────────────────
if (Run("shapes"))
{
    using var w = NewWorld();
    Ground(w);
    var shapes = new (string Name, PhysicsShape S, float RestY)[]
    {
        ("sphere r0.3", PhysicsShape.Sphere(0.3f), 0.3f),
        ("capsule (lying)", PhysicsShape.CapsuleBetween(new Vector3(-0.5f, 0, 0), new Vector3(0.5f, 0, 0), 0.25f), 0.25f),
        ("cylinder h1 r0.4", PhysicsShape.Cylinder(0.5f, 0.4f), 0.5f),
        ("hull (tetra-cube)", PhysicsShape.ConvexHull([new(-0.4f, -0.4f, -0.4f), new(0.4f, -0.4f, -0.4f), new(-0.4f, -0.4f, 0.4f), new(0.4f, -0.4f, 0.4f), new(0, 0.4f, 0)]), 0.4f),
    };
    var ids = new List<BodyHandle>();
    for (int i = 0; i < shapes.Length; i++) ids.Add(w.CreateBody(RigidBodyDesc.Dynamic(shapes[i].S, new Vector3(i * 3, 2, 0)) with { AngularDamping = 2 }));
    // a compound "boat": 5 boxes, each child a different id
    var cb = PhysicsShape.Compound();
    for (int k = 0; k < 5; k++) cb.Box(new Vector3(0.2f, 0.2f, 0.2f), new Vector3(k * 0.5f - 1, 0, 0), Quaternion.Identity);
    var comp = cb.Build();
    var cbody = w.CreateBody(RigidBodyDesc.Static(comp, new Vector3(0, 5, 20)));
    // a static triangle mesh ramp (2 triangles)
    var mesh = PhysicsShape.Mesh([new(-2, 0, -2), new(2, 1, -2), new(2, 1, 2), new(-2, 0, 2)], [0, 2, 1, 0, 3, 2]);
    w.CreateBody(RigidBodyDesc.Static(mesh, new Vector3(0, 0.01f, -20)));
    Steps(w, 240);
    for (int i = 0; i < shapes.Length; i++)
    {
        var p = w.GetPosition(ids[i]);
        Gate.Info($"shapes      : {shapes[i].Name,-18} rests with its origin at y {p.Y:F3} (≈{shapes[i].RestY})");
    }
    bool restOk = true;
    for (int i = 0; i < shapes.Length; i++) restOk &= MathF.Abs(w.GetPosition(ids[i]).Y - shapes[i].RestY) < (i == 3 ? 0.12f : 0.03f);
    Gate.Check("shapes rest on the ground at their size", restOk, "see lines above");
    var childHits = new int[5];
    for (int k = 0; k < 5; k++)
    {
        if (w.Raycast(new Vector3(k * 0.5f - 1, 10, 20), -Vector3.UnitY, 20, out var h)) childHits[k] = comp.ChildOf(h.SubShape);
        else childHits[k] = -9;
    }
    Gate.Info($"shapes      : compound child of a ray hit on each of 5 boxes: [{string.Join(",", childHits)}]");
    Gate.Check("compound sub-shape ids name the child", childHits.SequenceEqual([0, 1, 2, 3, 4]), string.Join(",", childHits));
    bool meshHit = w.Raycast(new Vector3(1, 5, -20), -Vector3.UnitY, 10, out var mh);
    Gate.Check("triangle mesh is hit at its surface", meshHit && MathF.Abs(mh.Point.Y - (0.75f + 0.01f)) < 0.01f && mh.Normal.Y > 0.9f, $"{V(mh.Point)} n {V(mh.Normal)}");
    // mutable compound: add a child, the ray sees it
    var mb = PhysicsShape.Compound().Box(new Vector3(0.5f), Vector3.Zero, Quaternion.Identity).BuildMutable();
    var mbody = w.CreateBody(RigidBodyDesc.Static(mb.Shape, new Vector3(0, 0.5f, 40)));
    bool before = w.Raycast(new Vector3(3, 10, 40), -Vector3.UnitY, 20, out var hb);
    mb.Add(PhysicsShape.Box(new Vector3(0.5f)), new Vector3(3, 0, 0), Quaternion.Identity);
    w.NotifyShapeChanged(mbody, Vector3.Zero, false);
    bool after = w.Raycast(new Vector3(3, 10, 40), -Vector3.UnitY, 20, out var ha);
    Gate.Check("a mutable compound grows in place", (!before || hb.Point.Y < 0.1f) && after && MathF.Abs(ha.Point.Y - 1) < 0.01f, $"before {before} {hb.Point.Y:F2}, after {after} {ha.Point.Y:F2}");
}

// ─────────────────────────────── queries ───────────────────────────────
if (Run("queries"))
{
    using var w = NewWorld();
    var g = Ground(w);
    var wall = w.CreateBody(RigidBodyDesc.Static(PhysicsShape.Box(new Vector3(0.5f, 2, 5)), new Vector3(5, 2, 0)) with { UserData = 77 });
    var crate = w.CreateBody(RigidBodyDesc.Dynamic(PhysicsShape.Box(new Vector3(0.5f)), new Vector3(0, 0.5f, 3)) with { AllowSleep = false });
    var sensor = w.CreateBody(RigidBodyDesc.Sensor(PhysicsShape.Sphere(1), new Vector3(-5, 1, 0)));
    w.Step(DT);
    bool hit = w.Raycast(new Vector3(0, 1, 0), Vector3.UnitX, 20, out var r);
    Gate.Info($"queries     : ray → wall at {V(r.Point)} normal {V(r.Normal)} dist {r.Distance:F3} userData {r.UserData}");
    Gate.Check("ray: point, normal, distance, user data", hit && r.Body == wall && MathF.Abs(r.Point.X - 4.5f) < 1e-3f && r.Normal.X < -0.99f && MathF.Abs(r.Distance - 4.5f) < 1e-3f && r.UserData == 77, $"{r.Body} {V(r.Point)}");
    bool down = w.Raycast(new Vector3(1, 3, 1), -Vector3.UnitY, 10, out var rd);
    Gate.Check("ray down hits the ground's top", down && rd.Body == g && MathF.Abs(rd.Point.Y) < 1e-3f && rd.Normal.Y > 0.99f, V(rd.Point));
    bool masked = w.Raycast(new Vector3(0, 1, 0), Vector3.UnitX, 20, out _, QueryFilter.Only(CollisionGroups.Dynamic));
    Gate.Check("ray mask skips groups", !masked, "hit the static wall with a Dynamic-only mask");
    bool ign = w.Raycast(new Vector3(0, 3, 3), -Vector3.UnitY, 10, out var ri, QueryFilter.Default.Except(crate));
    Gate.Check("ray ignores a body", ign && ri.Body == g, ri.Body.ToString());
    bool sens = w.Raycast(new Vector3(-5, 5, 0), -Vector3.UnitY, 10, out var rs);
    Gate.Check("rays skip sensors by default", sens && rs.Body == g, rs.Body.ToString());
    bool sph = w.SphereCast(new Vector3(0, 1, 0), 0.5f, Vector3.UnitX, 20, out var sc);
    Gate.Info($"queries     : sphere sweep r0.5 → wall at fraction {sc.Fraction:F4} dist {sc.Distance:F3} point {V(sc.Point)} normal {V(sc.Normal)}");
    Gate.Check("sphere sweep stops radius short of the wall", sph && sc.Body == wall && MathF.Abs(sc.Distance - 4.0f) < 0.02f && sc.Normal.X < -0.9f, $"{sc.Distance:F3}");
    bool cap = w.CapsuleCast(new Vector3(0, 1.2f, 0), Quaternion.Identity, 0.5f, 0.3f, Vector3.UnitX, 20, out var cc);
    Gate.Check("capsule sweep", cap && cc.Body == wall && MathF.Abs(cc.Distance - 4.2f) < 0.03f, $"{cc.Distance:F3}");
    Span<BodyHandle> res = stackalloc BodyHandle[16];
    int no = w.OverlapSphere(new Vector3(0, 0.5f, 3), 0.8f, res);
    bool hasCrate = false, hasGround = false; for (int i = 0; i < no; i++) { hasCrate |= res[i] == crate; hasGround |= res[i] == g; }
    Gate.Check("sphere overlap finds the crate and the ground", hasCrate && hasGround && no == 2, $"{no}");
    int nb = w.OverlapBox(new Vector3(5, 2, 0), new Vector3(0.2f), Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.7f), res);
    Gate.Check("box overlap", nb == 1 && res[0] == wall, $"{nb}");
    int nbnd = w.OverlapBounds(new Vector3(-1, 0, 2), new Vector3(1, 1, 4), res, QueryFilter.Only(CollisionGroups.Dynamic));
    Gate.Check("bounds query (broadphase)", nbnd == 1 && res[0] == crate, $"{nbnd}");
    // batches == singles
    var rng = new Random(5);
    var rays = new RayQuery[2000]; var hits = new PhysicsHit[2000];
    for (int i = 0; i < rays.Length; i++)
        rays[i] = new RayQuery(new Vector3(rng.NextSingle() * 20 - 10, rng.NextSingle() * 4 + 0.2f, rng.NextSingle() * 20 - 10), new Vector3(rng.NextSingle() - 0.5f, rng.NextSingle() - 0.7f, rng.NextSingle() - 0.5f), 30);
    w.RaycastBatch(rays, hits);
    int same = 0;
    for (int i = 0; i < rays.Length; i++)
    {
        bool h1 = w.Raycast(rays[i].Origin, rays[i].Direction, rays[i].MaxDistance, out var s1);
        if (h1 == hits[i].Hit && (!h1 || (s1.Body == hits[i].Body && s1.Point == hits[i].Point && s1.Normal == hits[i].Normal))) same++;
    }
    Gate.Check("ray batch == single rays, bit for bit", same == rays.Length, $"{same}/{rays.Length}");
    var blocked = new bool[2000];
    w.RayBlockedBatch(rays, blocked);
    int sameB = 0; for (int i = 0; i < rays.Length; i++) if (blocked[i] == hits[i].Hit) sameB++;
    Gate.Check("line-of-sight batch", sameB == rays.Length, $"{sameB}/{rays.Length}");
    // queries from 8 threads while the world steps (no crash, results stay plausible)
    var debris = new List<BodyHandle>();
    for (int i = 0; i < 100; i++) debris.Add(w.CreateBody(RigidBodyDesc.Dynamic(PhysicsShape.Box(new Vector3(0.2f)), new Vector3((i % 10) - 5, 2 + i / 10 * 0.5f, -3))));
    long bad = 0, total = 0; bool stop = false;
    var threads = Enumerable.Range(0, 8).Select(t => new Thread(() =>
    {
        var rr = new Random(t);
        while (!Volatile.Read(ref stop))
        {
            var o = new Vector3(rr.NextSingle() * 20 - 10, 8, rr.NextSingle() * 20 - 10);
            if (w.Raycast(o, -Vector3.UnitY, 20, out var h)) { if (h.Point.Y < -0.01f || h.Point.Y > 8) Interlocked.Increment(ref bad); }
            else Interlocked.Increment(ref bad);
            Interlocked.Increment(ref total);
        }
    })).ToArray();
    foreach (var t in threads) t.Start();
    var sw = Stopwatch.StartNew();
    Steps(w, 120);
    Volatile.Write(ref stop, true);
    foreach (var t in threads) t.Join();
    Gate.Info($"queries     : {total} rays from 8 threads while 120 steps ran ({sw.ElapsedMilliseconds} ms), {bad} implausible");
    Gate.Check("queries from many threads while stepping", bad == 0 && total > 200, $"{bad} bad of {total}");
    // throughput
    var t0 = Stopwatch.GetTimestamp(); int nh = 0;
    for (int i = 0; i < 100_000; i++) if (w.Raycast(new Vector3((i % 200) * 0.1f - 10, 5, (i / 200 % 200) * 0.1f - 10), -Vector3.UnitY, 10, out _)) nh++;
    double rayUs = (Stopwatch.GetTimestamp() - t0) * 1e6 / Stopwatch.Frequency / 100_000;
    var bt = Stopwatch.GetTimestamp();
    var many = new RayQuery[100_000]; var manyHits = new PhysicsHit[100_000];
    for (int i = 0; i < many.Length; i++) many[i] = new RayQuery(new Vector3((i % 200) * 0.1f - 10, 5, (i / 200 % 200) * 0.1f - 10), -Vector3.UnitY, 10);
    bt = Stopwatch.GetTimestamp();
    w.RaycastBatch(many, manyHits);
    double batchUs = (Stopwatch.GetTimestamp() - bt) * 1e6 / Stopwatch.Frequency / 100_000;
    Gate.Info($"queries     : single ray {rayUs:F3} µs (with normal), batched {batchUs:F3} µs per ray on {Jobs.Workers + 1} threads");
}

// ─────────────────────────────── contacts ───────────────────────────────
if (Run("contacts"))
{
    using var w = NewWorld();
    var g = Ground(w);
    var ball = w.CreateBody(RigidBodyDesc.Dynamic(PhysicsShape.Sphere(0.25f), new Vector3(0, 5.25f, 0)) with { ReportContacts = true, Restitution = 0 });
    float impact = 0; int began = 0, ended = 0;
    w.ContactBegan += (PhysicsWorld3D _, in ContactEvent e) => { if (e.Involves(ball)) { began++; impact = MathF.Max(impact, e.ImpactSpeed); } };
    w.ContactEnded += (PhysicsWorld3D _, in ContactEvent e) => { if (e.Involves(ball)) ended++; };
    Steps(w, 120);
    float expect = MathF.Sqrt(2 * 9.81f * 5);
    Gate.Info($"contacts    : 5 m drop → impact speed {impact:F2} m/s (free fall {expect:F2}), began {began}");
    Gate.Check("impact speed of a drop", began >= 1 && MathF.Abs(impact - expect) < 0.6f, $"{impact:F2} vs {expect:F2}");
    w.SetPose(ball, new Vector3(0, 3, 0), Quaternion.Identity);
    Steps(w, 2);
    Gate.Check("a contact that ends is reported", ended >= 1, $"ended {ended}");
    // sensor: a compound crate (3 children) enters a sensor → one enter, one exit
    var sensor = w.CreateBody(RigidBodyDesc.Sensor(PhysicsShape.Box(new Vector3(1, 1, 1)), new Vector3(10, 1, 0)));
    var cb = PhysicsShape.Compound();
    for (int k = 0; k < 3; k++) cb.Box(new Vector3(0.15f), new Vector3(k * 0.3f - 0.3f, 0, 0), Quaternion.Identity);
    var crate = w.CreateBody(RigidBodyDesc.Dynamic(cb.Build(), new Vector3(7, 1, 0)) with { GravityScale = 0, LinearVelocity = new Vector3(3, 0, 0), LinearDamping = 0 });
    int enter = 0, exit = 0;
    w.SensorEntered += (_, s, o) => { if (s == sensor && o == crate) enter++; };
    w.SensorExited += (_, s, o) => { if (s == sensor && o == crate) exit++; };
    int inside = 0;
    for (int i = 0; i < 150; i++) { w.Step(DT); if (i == 50) inside = w.SensorCount(sensor); }
    Gate.Info($"contacts    : compound crate through a sensor: enter {enter}, exit {exit}, inside at 0.85 s: {inside}");
    Gate.Check("sensor enter / exit once per body pair", enter == 1 && exit == 1 && inside == 1, $"enter {enter} exit {exit} inside {inside}");
    // removal ends an overlap now
    w.SetPose(crate, new Vector3(10, 1, 0), Quaternion.Identity); w.SetLinearVelocity(crate, Vector3.Zero);
    Steps(w, 3);
    int before = w.SensorCount(sensor);
    w.RemoveBody(crate);
    Gate.Check("removing a body ends its sensor overlap", before == 1 && w.SensorCount(sensor) == 0 && exit == 2, $"before {before} exit {exit}");
}

// ─────────────────────────────── joints ───────────────────────────────
if (Run("joints"))
{
    using var w = NewWorld();
    Ground(w);
    // a door on a hinge (vertical axis) limited to ±60°, pushed hard
    var door = w.CreateBody(RigidBodyDesc.Dynamic(PhysicsShape.Box(new Vector3(0.5f, 1, 0.05f)), new Vector3(0.5f, 1.1f, 0), mass: 20) with { AllowSleep = false });
    var hinge = w.CreateConstraint(ConstraintDesc.Hinge(door, default, new Vector3(0, 1.1f, 0), Vector3.UnitY, -MathF.PI / 3, MathF.PI / 3));
    for (int i = 0; i < 120; i++) { w.AddForce(door, new Vector3(0, 0, 400), new Vector3(1, 1.1f, 0)); w.Step(DT); }
    float ang = w.GetJointPosition(hinge) * 180 / MathF.PI;
    var dp = w.GetPosition(door);
    Gate.Info($"joints      : hinge pushed against its +60° limit: {ang:F1}°, door centre {V(dp)}");
    Gate.Check("hinge limit holds", MathF.Abs(MathF.Abs(ang) - 60) < 3 && MathF.Abs(dp.Y - 1.1f) < 0.02f, $"{ang:F1}°");
    w.SetJointTarget(hinge, 0, 2, 1, 2000);
    Steps(w, 240);
    float ang2 = w.GetJointPosition(hinge) * 180 / MathF.PI;
    Gate.Check("hinge motor closes the door", MathF.Abs(ang2) < 3, $"{ang2:F1}°");
    // a rope (distance) holding a 50 kg weight, 3 m below an anchor
    var weight = w.CreateBody(RigidBodyDesc.Dynamic(PhysicsShape.Sphere(0.2f), new Vector3(5, 7, 0), mass: 50));
    var rope = w.CreateConstraint(ConstraintDesc.Distance(default, weight, new Vector3(5, 10, 0), new Vector3(5, 7, 0)));
    w.SetLinearVelocity(weight, new Vector3(4, 0, 0));
    float worst = 0;
    for (int i = 0; i < 300; i++) { w.Step(DT); worst = MathF.Max(worst, MathF.Abs(Vector3.Distance(w.GetPosition(weight), new Vector3(5, 10, 0)) - 3)); }
    Steps(w, 600);
    float tension = w.GetJointForce(rope);
    Gate.Info($"joints      : rope 3 m: worst length error {worst * 1000:F1} mm while swinging; tension at rest {tension:F0} N (weight {50 * 9.81f:F0} N)");
    Gate.Check("rope keeps its length", worst < 0.02f, $"{worst * 1000:F1} mm");
    Gate.Check("joint force = load", MathF.Abs(tension - 50 * 9.81f) < 50, $"{tension:F0} N");
    // fixed weld: two boxes welded fall as one
    var a = w.CreateBody(RigidBodyDesc.Dynamic(PhysicsShape.Box(new Vector3(0.25f)), new Vector3(-5, 3, 0)));
    var b = w.CreateBody(RigidBodyDesc.Dynamic(PhysicsShape.Box(new Vector3(0.25f)), new Vector3(-4.5f, 3, 0)));
    w.CreateConstraint(ConstraintDesc.Fixed(a, b));
    Steps(w, 180);
    float gap = Vector3.Distance(w.GetPosition(a), w.GetPosition(b));
    Gate.Check("fixed weld", MathF.Abs(gap - 0.5f) < 0.01f, $"{gap:F3}");
    // slider: a portcullis on a vertical slider limited 0..2 m, motor up
    var gate = w.CreateBody(RigidBodyDesc.Dynamic(PhysicsShape.Box(new Vector3(1, 1, 0.1f)), new Vector3(10, 1.01f, 0), mass: 200) with { AllowSleep = false });
    var sl = w.CreateConstraint(ConstraintDesc.Slider(default, gate, new Vector3(10, 1.01f, 0), Vector3.UnitY, 0, 2));
    w.SetJointTarget(sl, 1.5f, 8, 1, 1e5f);    // (a position motor is a spring: at 8 Hz a 200 kg gate sags 4 mm under its weight)
    Steps(w, 300);
    float sp1 = w.GetJointPosition(sl);
    w.SetJointTarget(sl, 5, 8, 1, 1e5f);       // (Jolt clamps the target to the limit)
    Steps(w, 300);
    float sp = w.GetJointPosition(sl);
    Gate.Info($"joints      : slider motor to 1.5 m → {sp1:F3} m; to 5 m against a 2 m limit → {sp:F3} m; drift off the axis {MathF.Abs(w.GetPosition(gate).X - 10) * 1000:F1} mm");
    Gate.Check("slider motor + limit", MathF.Abs(sp1 - 1.5f) < 0.01f && MathF.Abs(sp - 2) < 0.01f && MathF.Abs(w.GetPosition(gate).X - 10) < 0.01f, $"{sp1:F3} / {sp:F3} m");
    // break force: a plank hanging from a ball joint rated 300 N with 50 kg on it → breaks
    var plank = w.CreateBody(RigidBodyDesc.Dynamic(PhysicsShape.Box(new Vector3(0.1f, 0.5f, 0.1f)), new Vector3(15, 5, 0), mass: 50));
    var weak = w.CreateConstraint(ConstraintDesc.Ball(plank, default, new Vector3(15, 5.5f, 0)) with { BreakForce = 300 });
    int broke = 0; w.ConstraintBroke += (_, j, f) => { if (j == weak) broke++; };
    Steps(w, 60);
    Gate.Check("a joint over its break force breaks", broke == 1 && w.IsBroken(weak) && w.GetPosition(plank).Y < 4.8f, $"broke {broke}, y {w.GetPosition(plank).Y:F2}");
}

// ─────────────────────────────── ccd ───────────────────────────────
if (Run("ccd"))
{
    float Shoot(bool ccd)
    {
        using var w = NewWorld();
        w.Gravity = Vector3.Zero;
        w.CreateBody(RigidBodyDesc.Static(PhysicsShape.Box(new Vector3(0.05f, 2, 2)), new Vector3(5, 0, 0)));
        var b = w.CreateBody(RigidBodyDesc.Dynamic(PhysicsShape.Sphere(0.025f), Vector3.Zero) with { Ccd = ccd, LinearVelocity = new Vector3(300, 0, 0), LinearDamping = 0, MaxLinearVelocity = 1000 });
        Steps(w, 10);
        return w.GetPosition(b).X;
    }
    float withCcd = Shoot(true), without = Shoot(false);
    Gate.Info($"ccd         : 5 cm bullet at 300 m/s at a 10 cm wall: CCD stops at x {withCcd:F2}, without CCD at x {without:F2}");
    Gate.Check("CCD stops a bullet at a thin wall", withCcd < 5f && without > 5.1f, $"ccd {withCcd:F2}, plain {without:F2}");
}

// ─────────────────────────────── buoyancy ───────────────────────────────
if (Run("buoyancy"))
{
    using var w = NewWorld();
    w.Water = new FlatWater(0);
    // 1 m crate of 500 kg (half water's density): floats with its centre at the waterline
    var crate = w.CreateBody(RigidBodyDesc.Dynamic(PhysicsShape.Box(new Vector3(0.5f)), new Vector3(0, 2, 0), mass: 500) with { AllowSleep = false });
    w.SetBuoyancy(crate, BuoyancyDesc.Volumetric(linearDrag: 0.5f, angularDrag: 0.05f));
    // a 3 × 1 × 8 m hull of probe points, 6 t, volume 24 m³ → draft 0.25 of FullDepth
    var hullShape = PhysicsShape.Box(new Vector3(1.5f, 0.5f, 4));
    var hull = w.CreateBody(RigidBodyDesc.Dynamic(hullShape, new Vector3(10, 1, 0), mass: 6000) with { AllowSleep = false, AngularDamping = 0.5f });
    var pts = new List<Vector3>();
    foreach (var x in new[] { -1.4f, 1.4f }) foreach (var z in new[] { -3.8f, -1.3f, 1.3f, 3.8f }) pts.Add(new Vector3(x, -0.5f, z));
    w.SetBuoyancy(hull, BuoyancyDesc.Hull(pts.ToArray(), volume: 24, fullDepth: 1f, damping: 2.4f, drag: 0.3f, lateral: 0.5f));
    Steps(w, 900);
    var cp = w.GetPosition(crate); var hp = w.GetPosition(hull); var hq = w.GetRotation(hull);
    float tiltDeg = MathF.Acos(Math.Clamp(Vector3.Transform(Vector3.UnitY, hq).Y, -1, 1)) * 180 / MathF.PI;
    // hull: 6000 kg needs 6 m³: 8 points × 3 m³ each × f → f = 0.25 → each point 0.25 m under → keel (-0.5) at -0.25 → centre at y 0.25
    Gate.Info($"buoyancy    : crate (½ density) centre at y {cp.Y:F3} (≈ 0); hull centre at y {hp.Y:F3} (≈ 0.25), tilt {tiltDeg:F2}°, submerged {w.GetSubmerged(hull):F2}");
    Gate.Check("a half-density crate floats half under", MathF.Abs(cp.Y) < 0.06f, $"{cp.Y:F3}");
    Gate.Check("a hull of probe points floats level at its draft", MathF.Abs(hp.Y - 0.25f) < 0.04f && tiltDeg < 1, $"y {hp.Y:F3} tilt {tiltDeg:F2}°");
    // a heavy crate sinks
    var rock = w.CreateBody(RigidBodyDesc.Dynamic(PhysicsShape.Box(new Vector3(0.3f)), new Vector3(-5, 1, 0), mass: 600) with { AllowSleep = false });
    w.SetBuoyancy(rock, BuoyancyDesc.Volumetric(1.0f));
    Steps(w, 240);
    Gate.Check("a dense body sinks", w.GetPosition(rock).Y < -3, $"{w.GetPosition(rock).Y:F2}");
}

// ─────────────────────────────── heightfield ───────────────────────────────
if (Run("heightfield"))
{
    using var w = NewWorld();
    int n = 65; float cell = 1;
    var hts = new float[n * n];
    for (int z = 0; z < n; z++) for (int x = 0; x < n; x++) hts[z * n + x] = 2 + MathF.Sin(x * 0.21f) * 1.5f + MathF.Cos(z * 0.17f) * 1.2f;
    HeightfieldData? data = null;
    var th = new Thread(() => data = HeightfieldData.Prepare(new Vector2(-32, -32), cell, n, hts));   // a streaming worker
    th.Start(); th.Join();
    var hf = w.AddHeightfield(data!);
    var rng = new Random(3); float worst = 0; int hits = 0;
    for (int i = 0; i < 2000; i++)
    {
        float x = rng.NextSingle() * 62 - 31, z = rng.NextSingle() * 62 - 31;
        if (w.Raycast(new Vector3(x, 20, z), -Vector3.UnitY, 40, out var h)) { hits++; worst = MathF.Max(worst, MathF.Abs(h.Point.Y - data!.HeightAt(x, z))); }
    }
    Gate.Info($"heightfield : 65² chunk: HeightAt vs ray hits, worst {worst * 1000:F2} mm over {hits} rays");
    Gate.Check("HeightAt matches what collides", hits == 2000 && worst < 0.005f, $"{worst * 1000:F2} mm, {hits} hits");
    var ball = w.CreateBody(RigidBodyDesc.Dynamic(PhysicsShape.Sphere(0.3f), new Vector3(3.2f, 10, 4.1f)) with { AngularDamping = 3, LinearDamping = 0.3f });
    var box = w.CreateBody(RigidBodyDesc.Dynamic(PhysicsShape.Box(new Vector3(0.3f)), new Vector3(-10.5f, 10, -10.5f), mass: 30));
    Steps(w, 300);
    var bpos = w.GetPosition(box);
    float groundAtBox = data!.HeightAt(bpos.X, bpos.Z);
    Gate.Check("bodies rest on the heightfield", w.GetPosition(ball).Y > data.HeightAt(w.GetPosition(ball).X, w.GetPosition(ball).Z) + 0.2f && bpos.Y > groundAtBox, $"box {V(bpos)} ground {groundAtBox:F2}");
    // dig a 5×5 pit 2 m deep under the resting box, in place
    int px = (int)MathF.Round(bpos.X + 32), pz = (int)MathF.Round(bpos.Z + 32);
    var pit = new float[25];
    for (int z = 0; z < 5; z++) for (int x = 0; x < 5; x++) pit[z * 5 + x] = data.Heights[(pz - 2 + z) * n + px - 2 + x] - 2;
    var before = hf.Body; float y0 = bpos.Y;
    var warm = new float[4]; for (int i = 0; i < 4; i++) warm[i] = data.Heights[(n - 3) * n + n - 3 + i % 2];
    w.EditHeightfield(hf, n - 3, n - 3, 2, 2, warm);   // (a first edit far away: JIT, not the measure)
    var esw = Stopwatch.GetTimestamp();
    w.EditHeightfield(hf, px - 2, pz - 2, 5, 5, pit);
    double editMs = (Stopwatch.GetTimestamp() - esw) * 1000.0 / Stopwatch.Frequency;
    Steps(w, 240);
    var after = w.GetPosition(box);
    Gate.Info($"heightfield : dig a 5×5 m pit 2 m deep under a resting box: edit {editMs:F3} ms on the main thread; box {y0:F2} → {after.Y:F2}");
    Gate.Check("an in-place edit wakes and lowers what rests on it", w.IsAlive(before) && w.GetHeightfield(hf) != null && after.Y < y0 - 1.5f, $"{y0:F2} → {after.Y:F2}");
    bool hitPit = w.Raycast(new Vector3(px - 32, 20, pz - 32), -Vector3.UnitY, 40, out var ph);
    Gate.Check("rays see the edited ground", hitPit && MathF.Abs(ph.Point.Y - data.HeightAt(px - 32, pz - 32)) < 0.01f, $"{ph.Point.Y:F3} vs {data.HeightAt(px - 32, pz - 32):F3}");
    // a hole: a 3×3 patch of no-collision samples; a ball dropped into it falls through
    var hole = new float[9]; Array.Fill(hole, HeightfieldData.Hole);
    w.EditHeightfield(hf, 50, 50, 3, 3, hole);
    var hb = w.CreateBody(RigidBodyDesc.Dynamic(PhysicsShape.Sphere(0.1f), new Vector3(51 - 32, 10, 51 - 32)));
    Steps(w, 180);
    Gate.Check("holes let things through", w.GetPosition(hb).Y < -5, $"{w.GetPosition(hb).Y:F2}");
    // build cost
    var t0 = Stopwatch.GetTimestamp();
    for (int i = 0; i < 50; i++) HeightfieldData.Prepare(new Vector2(0, 0), 1, 33, hts.AsSpan(0, 33 * 33));
    double p33 = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency / 50;
    t0 = Stopwatch.GetTimestamp();
    for (int i = 0; i < 20; i++) HeightfieldData.Prepare(new Vector2(0, 0), 1, 65, hts);
    double p65 = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency / 20;
    Gate.Info($"heightfield : prepare 33² {p33:F3} ms, 65² {p65:F3} ms (any thread)");
}

// ─────────────────────────────── character ───────────────────────────────
if (Run("character"))
{
    using var w = NewWorld();
    Ground(w, 0, 200);
    var desc = new CharacterDesc();
    // walk on flat ground at 4 m/s for 2 s
    var c = w.CreateCharacter(desc, new Vector3(0, 0.01f, -30));
    for (int i = 0; i < 120; i++) { c.Move(new Vector3(0, 0, 4)); w.Step(DT); }
    Gate.Info($"character   : walk 2 s at 4 m/s → {V(c.Position)} grounded {c.Grounded}, v {V(c.Velocity)}");
    Gate.Check("walks on flat ground", c.Grounded && MathF.Abs(c.Position.Z - (-30 + 7.6f)) < 0.6f && MathF.Abs(c.Position.Y) < 0.03f, V(c.Position));
    // jump height (gravity 9.81, jump 5 m/s → 1.27 m)
    float peak = 0; c.Move(Vector3.Zero, 5);
    for (int i = 0; i < 90; i++) { w.Step(DT); peak = MathF.Max(peak, c.Position.Y); c.Move(Vector3.Zero); }
    Gate.Info($"character   : jump at 5 m/s → peak {peak:F3} m (v²/2g = {25 / (2 * 9.81f):F3}), landed {c.Grounded}, fall {c.LastFall:F2} m");
    Gate.Check("jump height", MathF.Abs(peak - 25 / (2 * 9.81f)) < 0.06f && c.Grounded, $"{peak:F3}");
    // slopes: a 30° ramp is walked up, a 60° one is not
    w.CreateBody(RigidBodyDesc.Static(PhysicsShape.Box(new Vector3(2, 0.1f, 6), Quaternion.CreateFromAxisAngle(Vector3.UnitX, -30 * MathF.PI / 180)), new Vector3(10, 2.9f, 5)));
    w.CreateBody(RigidBodyDesc.Static(PhysicsShape.Box(new Vector3(2, 0.1f, 6), Quaternion.CreateFromAxisAngle(Vector3.UnitX, -60 * MathF.PI / 180)), new Vector3(20, 5.1f, 3)));
    var c30 = w.CreateCharacter(desc, new Vector3(10, 0.01f, -2));
    var c60 = w.CreateCharacter(desc, new Vector3(20, 0.01f, -2));
    for (int i = 0; i < 240; i++) { c30.Move(new Vector3(0, 0, 3)); c60.Move(new Vector3(0, 0, 3)); w.Step(DT); }
    Gate.Info($"character   : 30° ramp → y {c30.Position.Y:F2}; 60° ramp → y {c60.Position.Y:F2}");
    Gate.Check("walks up a 30° ramp", c30.Position.Y > 2.5f, $"{c30.Position.Y:F2}");
    Gate.Check("can't walk up a 60° ramp", c60.Position.Y < 0.6f, $"{c60.Position.Y:F2}");
    // steps: 0.3 m step climbed, 0.7 m step not
    w.CreateBody(RigidBodyDesc.Static(PhysicsShape.Box(new Vector3(1, 0.15f, 2)), new Vector3(30, 0.15f, 2)));
    w.CreateBody(RigidBodyDesc.Static(PhysicsShape.Box(new Vector3(1, 0.35f, 2)), new Vector3(35, 0.35f, 2)));
    var cs1 = w.CreateCharacter(desc, new Vector3(30, 0.01f, -2));
    var cs2 = w.CreateCharacter(desc, new Vector3(35, 0.01f, -2));
    for (int i = 0; i < 120; i++) { cs1.Move(new Vector3(0, 0, 3)); cs2.Move(new Vector3(0, 0, 3)); w.Step(DT); }
    Gate.Info($"character   : 0.3 m step → y {cs1.Position.Y:F3} z {cs1.Position.Z:F2}; 0.7 m step → y {cs2.Position.Y:F3} z {cs2.Position.Z:F2}");
    Gate.Check("climbs a 0.3 m step", MathF.Abs(cs1.Position.Y - 0.3f) < 0.03f && cs1.Position.Z > 0.5f, V(cs1.Position));
    Gate.Check("stopped by a 0.7 m step", cs2.Position.Y < 0.05f && cs2.Position.Z < 0.0f, V(cs2.Position));
    // ground snap: walking down a 20° ramp stays grounded every step
    w.CreateBody(RigidBodyDesc.Static(PhysicsShape.Box(new Vector3(2, 0.1f, 6), Quaternion.CreateFromAxisAngle(Vector3.UnitX, 20 * MathF.PI / 180)), new Vector3(40, 2.05f, 5)));
    var cd = w.CreateCharacter(desc, new Vector3(40, 4.2f, 0.5f));
    Steps(w, 30);
    int airborne = 0;
    for (int i = 0; i < 150; i++) { cd.Move(new Vector3(0, 0, 4)); w.Step(DT); if (!cd.Grounded && cd.Position.Z < 10) airborne++; }
    Gate.Info($"character   : down a 20° ramp at 4 m/s: {airborne} airborne steps (snap {desc.SnapDown} m), ends at {V(cd.Position)}");
    Gate.Check("snaps to the ground walking downhill", airborne <= 2, $"{airborne} airborne steps");
    // moving platform: a kinematic lift rising 1 m/s and moving +x 2 m/s carries a character standing still on it
    var lift = w.CreateBody(RigidBodyDesc.Kinematic(PhysicsShape.Box(new Vector3(2, 0.1f, 2)), new Vector3(-20, 0.5f, 0), group: CollisionGroups.Static));
    var rider = w.CreateCharacter(desc, new Vector3(-20, 0.62f, 0));
    Steps(w, 20);
    var lp0 = w.GetPosition(lift); var rp0 = rider.Position;
    for (int i = 0; i < 120; i++) { var lp = w.GetPosition(lift); w.MoveKinematic(lift, lp + new Vector3(2, 1, 0) * DT, Quaternion.Identity, DT); rider.Move(Vector3.Zero); w.Step(DT); }
    var dl = w.GetPosition(lift) - lp0; var dr = rider.Position - rp0;
    Gate.Info($"character   : lift moved {V(dl)}, rider moved {V(dr)}, grounded {rider.Grounded}, ground velocity {V(rider.GroundVelocity)}");
    Gate.Check("a moving platform carries a character (velocity inherited)", Vector3.Distance(dl, dr) < 0.1f && rider.Grounded, $"lift {V(dl)} rider {V(dr)}");
    // jumping off keeps the platform's velocity
    rider.Move(Vector3.Zero, 4); w.Step(DT);
    Gate.Check("jumping off keeps the platform's momentum", rider.Velocity.X > 1.5f, V(rider.Velocity));
    // never stands on another character: drop one on another's head
    var under = w.CreateCharacter(desc, new Vector3(-40, 0.01f, 0));
    var top = w.CreateCharacter(desc, new Vector3(-40.05f, 2.6f, 0));
    int onHead = 0;
    for (int i = 0; i < 120; i++) { under.Move(Vector3.Zero); top.Move(Vector3.Zero); w.Step(DT); if (top.Position.Y > 1.5f && top.Grounded) onHead++; }
    float sep = Vector2.Distance(new Vector2(top.Position.X, top.Position.Z), new Vector2(under.Position.X, under.Position.Z));
    Gate.Info($"character   : dropped on another's head: grounded-on-head steps {onHead}, ends at y {top.Position.Y:F2}, {sep:F2} m apart");
    Gate.Check("never stands on another character", onHead == 0 && MathF.Abs(top.Position.Y) < 0.05f && top.Grounded && sep > 0.7f, $"y {top.Position.Y:F2} sep {sep:F2}");
    // pushes a crate (through its proxy: momentum)
    var crate = w.CreateBody(RigidBodyDesc.Dynamic(PhysicsShape.Box(new Vector3(0.4f)), new Vector3(-60, 0.4f, 1.2f), mass: 30) with { Friction = 0.4f });
    var pusher = w.CreateCharacter(desc, new Vector3(-60, 0.01f, 0));
    for (int i = 0; i < 120; i++) { pusher.Move(new Vector3(0, 0, 2)); w.Step(DT); }
    var cpos = w.GetPosition(crate);
    Gate.Info($"character   : walked into a 30 kg crate for 2 s: crate at {V(cpos)} (from z 1.2), pusher at {V(pusher.Position)}");
    Gate.Check("pushes a crate", cpos.Z > 2.2f && pusher.Position.Z > 1.0f && MathF.Abs(cpos.Y - 0.4f) < 0.05f && MathF.Abs(pusher.Position.Y) < 0.05f, $"crate {V(cpos)}");
    // is pushed by another character walking into it
    var standing = w.CreateCharacter(desc, new Vector3(-80, 0.01f, 1));
    var walker = w.CreateCharacter(desc, new Vector3(-80, 0.01f, 0));
    for (int i = 0; i < 120; i++) { standing.Move(Vector3.Zero); walker.Move(new Vector3(0, 0, 2)); w.Step(DT); }
    Gate.Info($"character   : a character walking into a standing one for 2 s: standing at {V(standing.Position)} (from z 1), walker at {V(walker.Position)}");
    Gate.Check("is pushed by another character", standing.Position.Z > 2 && walker.Position.Z > 1.0f && MathF.Abs(standing.Position.Y) < 0.05f, $"standing {V(standing.Position)}");
    // swimming: water at y 5 over a deep pool floor at 0 — swims at depth, doesn't sink
    w.Water = new FlatWater(-100);
    var pool = new SwimPool(new Vector2(-100, 0), 10, 5);
    w.Water = pool;
    var swimmer = w.CreateCharacter(desc, new Vector3(-100, 3, 0));
    for (int i = 0; i < 300; i++) { swimmer.Move(new Vector3(1, 0, 0)); w.Step(DT); }
    Gate.Info($"character   : in 5 m deep water: mode {swimmer.Mode}, feet y {swimmer.Position.Y:F2} (target {5 - 1.8f * 0.72f:F2}), depth {swimmer.WaterDepth:F2}");
    Gate.Check("swims at depth", swimmer.Swimming && MathF.Abs(swimmer.Position.Y - (5 - 1.8f * 0.72f)) < 0.15f, $"{swimmer.Mode} y {swimmer.Position.Y:F2}");
    w.Water = null;
    // crouch: shrinks; can't stand up under a 1.4 m roof
    w.CreateBody(RigidBodyDesc.Static(PhysicsShape.Box(new Vector3(2, 0.1f, 2)), new Vector3(-120, 1.5f, 0)));
    var crouch = w.CreateCharacter(desc, new Vector3(-120, 0.01f, -4));
    bool down1 = crouch.SetHeight(1.1f);
    for (int i = 0; i < 120; i++) { crouch.Move(new Vector3(0, 0, 2)); w.Step(DT); }
    Span<BodyHandle> ov = stackalloc BodyHandle[8];
    int overl = w.Overlap(PhysicsShape.Capsule(0.5f, 0.4f), crouch.Position + new Vector3(0, 0.9f, 0), Quaternion.Identity, ov);
    Gate.Info($"character   : (a standing capsule there overlaps {overl} bodies)");
    bool standUp = crouch.SetHeight(1.8f);
    Gate.Info($"character   : crouched {down1}, walked under a 1.4 m roof to {V(crouch.Position)} (height {crouch.CurrentHeight:F2}), stand up there: {standUp}");
    Gate.Check("crouches under a roof, can't stand up there", down1 && crouch.Position.Z > -1 && !standUp && crouch.CurrentHeight < 1.2f, $"z {crouch.Position.Z:F2} stand {standUp}");
    // fly to a target height
    var bat = w.CreateCharacter(desc, new Vector3(-140, 0.01f, 0)); bat.SetMode(CharacterMode.Fly); bat.FlyTargetY = 6;
    for (int i = 0; i < 180; i++) { bat.Move(new Vector3(1, 0, 0)); w.Step(DT); }
    Gate.Check("flies to its target height", MathF.Abs(bat.Position.Y - 6) < 0.1f, $"{bat.Position.Y:F2}");
}

// ─────────────────────────────── ship ───────────────────────────────
if (Run("ship"))
{
    using var w = NewWorld();
    var sea = new WaveWater(0.6f, 14, 1.1f);
    w.Water = sea;
    var ship = Ship(w, new Vector3(0, 0.5f, 0), out var deckY);
    Steps(w, 180);
    var crew = new List<PhysicsCharacter>();
    for (int i = 0; i < 6; i++)
    {
        var sp = w.GetPosition(ship);
        var at = sp + Vector3.Transform(new Vector3((i % 2) * 1.2f - 0.6f, deckY + 0.05f, i / 2 * 2f - 2), w.GetRotation(ship));
        crew.Add(w.CreateCharacter(new CharacterDesc(), at));
    }
    // sail: push the ship forward; the crew stands still on deck (one walks to the bow)
    int lost = 0; float maxRel = 0;
    var local0 = crew.Select(c => ToLocal(w, ship, c.Position)).ToArray();
    for (int i = 0; i < 600; i++)
    {
        var q = w.GetRotation(ship);
        w.AddForce(ship, Vector3.Transform(new Vector3(0, 0, 2500), q));
        for (int k = 0; k < crew.Count; k++) crew[k].Move(k == 0 ? Vector3.Transform(new Vector3(0, 0, 0.6f), q) with { Y = 0 } : Vector3.Zero);
        w.Step(DT);
        for (int k = 1; k < crew.Count; k++)
        {
            if (k % 2 == 0) continue;   // (the walker's own lane: it pushes those two forward, by design)
            var lp = ToLocal(w, ship, crew[k].Position);
            if (lp.Y < deckY - 0.3f) { lost++; if (lost < 4) Gate.Info($"ship        : step {i} crew {k} local {V(lp)} grounded {crew[k].Grounded} ground {crew[k].Ground} ship {crew[k].Ground == ship} mode {crew[k].Mode}"); }
            maxRel = MathF.Max(maxRel, Vector3.Distance(lp with { Y = 0 }, local0[k] with { Y = 0 }));
        }
    }
    var shipMoved = w.GetPosition(ship);
    var bow = ToLocal(w, ship, crew[0].Position);
    Gate.Info($"ship        : 600 steps on 0.6 m waves: ship at {V(shipMoved)} speed {w.GetLinearVelocity(ship).Length():F2} m/s; crew that fell through {lost}; worst crew drift on deck {maxRel:F2} m; walker reached local z {bow.Z:F2}");
    Gate.Check("a heaving deck carries its crew", lost == 0 && maxRel < 0.35f && shipMoved.Z > 10, $"lost {lost} drift {maxRel:F2} ship z {shipMoved.Z:F1}");
    Gate.Check("walking on a moving deck is relative to it", bow.Z > local0[0].Z + 2, $"{local0[0].Z:F2} → {bow.Z:F2}");
}

// ─────────────────────────────── karve (the exported WYRDMARK hull) ───────────────────────────────
if (Run("karve"))
{
    string dir = Environment.GetEnvironmentVariable("BDV_WYRDMARK_ASSETS") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Desktop/Work/bdv-architect/wyrdmark/port-assets");
    var glb = Directory.Exists(Path.Combine(dir, "glb/pieces")) ? Directory.GetFiles(Path.Combine(dir, "glb/pieces"), "karve.*.glb").FirstOrDefault() : null;
    if (glb == null) Gate.Info($"karve       : skipped (no exported karve under {dir}; set BDV_WYRDMARK_ASSETS)");
    else
    {
        var pos = GlbPositions(glb);
        // WYRDMARK's karve (sailing/defs.ts): mass 1800, draft 0.42, depthFull 0.85, deckY 0.5, damping 2.4, drag 0.06, clat 1.6
        var hull = OpenHull.FromMesh(pos, new OpenHullOptions { DeckY = 0.5f, MaxHullY = 2.6f, Sections = 12, Mass = 1800, Draft = 0.42f, FullDepth = 0.85f });
        Gate.Info($"karve       : {Path.GetFileName(glb)}: {pos.Length} vertices → {hull.Parts} hull parts, {hull.ProbePoints.Length} probes, volume {hull.Volume:F2} m³, keel {hull.KeelY:F2} gunwale {hull.GunwaleY:F2}, {hull.Length:F1} × {hull.Beam:F2} m");
        using var w = NewWorld();
        w.Water = new FlatWater(0);
        var ship = w.CreateBody(RigidBodyDesc.Dynamic(hull.Shape, new Vector3(0, 0.2f, 0), mass: 1800) with { AllowSleep = false, AngularDamping = 0.55f, LinearDamping = 0.02f });
        w.SetBuoyancy(ship, hull.Buoyancy(damping: 2.4f, drag: 0.06f, lateral: 1.6f, fullDepth: 0.85f));
        Steps(w, 600);
        var sp = w.GetPosition(ship); var sq = w.GetRotation(ship);
        float tilt = MathF.Acos(Math.Clamp(Vector3.Transform(Vector3.UnitY, sq).Y, -1, 1)) * 180 / MathF.PI;
        Gate.Info($"karve       : floats on still water with the waterline at mesh y {-sp.Y:F3} (design draft 0.42), tilt {tilt:F2}°");
        Gate.Check("the exported karve floats at its design draft, level", MathF.Abs(-sp.Y - 0.42f) < 0.05f && tilt < 1.5f, $"waterline {-sp.Y:F3}, tilt {tilt:F2}°");
        // a crew of 4 on the floor boards, sailing on waves
        w.Water = new WaveWater(0.5f, 14, 1.1f);
        var crew = new List<PhysicsCharacter>();
        foreach (var lp in new[] { new Vector3(0.45f, 0.55f, 1.5f), new Vector3(-0.45f, 0.55f, 0.5f), new Vector3(0.45f, 0.55f, -0.8f), new Vector3(-0.45f, 0.55f, -2.2f) })
            crew.Add(w.CreateCharacter(new CharacterDesc(), w.GetPosition(ship) + Vector3.Transform(lp, w.GetRotation(ship))));
        var local0 = crew.Select(c => ToLocal(w, ship, c.Position)).ToArray();
        int lost = 0; float drift = 0;
        for (int i = 0; i < 900; i++)
        {
            w.AddForce(ship, Vector3.Transform(new Vector3(0, 0, 600), w.GetRotation(ship)) with { Y = 0 });
            foreach (var c in crew) c.Move(Vector3.Zero);
            w.Step(DT);
            for (int k = 0; k < crew.Count; k++)
            {
                var lp = ToLocal(w, ship, crew[k].Position);
                if (lp.Y < 0.5f - 0.3f) lost++;
                drift = MathF.Max(drift, Vector2.Distance(new Vector2(lp.X, lp.Z), new Vector2(local0[k].X, local0[k].Z)));
            }
        }
        Gate.Info($"karve       : 15 s sailing on 0.5 m waves at {w.GetLinearVelocity(ship).Length():F1} m/s with 4 crew: below the floor {lost} crew-steps, worst drift on deck {drift:F2} m, submerged {w.GetSubmerged(ship):F2}");
        Gate.Check("the karve carries its crew on waves", lost == 0 && drift < 0.4f, $"lost {lost}, drift {drift:F2} m");
    }
}

// ─────────────────────────────── components ───────────────────────────────
if (Run("components"))
{
    var world = new PhysicsWorld3D(new Physics3DSettings(), "scene");
    var scene = new Scene();
    var ground = new SimObject(1, "ground");
    ground.Transform.Position = new Vector3(0, -0.5f, 0);
    ground.AddComponent(new BoxCollider3D(new Vector3(40, 1, 40)));
    ground.AddComponent(new RigidBody { Motion = BodyMotion.Static, World = world });
    var crate = new SimObject(2, "crate");
    crate.Transform.Position = new Vector3(0, 4, 0);
    crate.Transform.UseOrientation = true;
    crate.AddComponent(new BoxCollider3D(Vector3.One));
    var rb = new RigidBody { Mass = 20, World = world, ReportContacts = true };
    int contacts = 0; rb.Contact += (PhysicsWorld3D _, in ContactEvent e) => { if (e.Phase == ContactPhase.Began) contacts++; };
    crate.AddComponent(rb);
    var hero = new SimObject(3, "hero");
    hero.Transform.Position = new Vector3(3, 0.02f, 0);
    var cbody = new CharacterBody { World = world };
    hero.AddComponent(cbody);
    scene.AddObject(ground); scene.AddObject(crate); scene.AddObject(hero);
    scene.Load();
    for (int i = 0; i < 180; i++) { cbody.Move(new Vector3(1, 0, 0)); scene.Update(1 / 60.0); }
    Gate.Info($"components  : crate node at {V(crate.Transform.Position)} after 3 s (tree ticks {scene.Tree.PhysicsFrames}, world steps {world.StepCount}), contacts {contacts}; hero node at {V(hero.Transform.Position)}");
    Gate.Check("a RigidBody node follows its body on the tree's ticks", MathF.Abs(crate.Transform.Position.Y - 0.5f) < 0.03f && world.StepCount == scene.Tree.PhysicsFrames && contacts >= 1, V(crate.Transform.Position));
    Gate.Check("a CharacterBody node walks", hero.Transform.Position.X > 5.3f && cbody.Grounded, V(hero.Transform.Position));
    scene.Root.Unload();
    Gate.Check("unloading removes the bodies", world.BodyCount == 0 && world.CharacterCount == 0, $"{world.BodyCount} bodies, {world.CharacterCount} characters");
    world.Dispose();
}

// ─────────────────────────────── determinism ───────────────────────────────
if (Run("determinism"))
{
    ulong RunMix(int threads, int seed = 0x5eed)
    {
        using var w = new PhysicsWorld3D(new Physics3DSettings { Threads = threads, Deterministic = true });
        var mix = new Mix(w, 120, 600, 40, seed);
        for (int i = 0; i < 240; i++) { mix.Drive(i); w.Step(DT); if (i == 100) mix.Dig(); }
        return mix.Hash();
    }
    ulong a = RunMix(-1), b = RunMix(-1), c = RunMix(0);
    Gate.Info($"determinism : mix (120 debris, 600 statics, 40 characters, joints, buoyancy, a dig) 240 steps: {a:X16} / {b:X16} / 1 thread {c:X16}");
    Gate.Check("same inputs → same state, bit for bit", a == b, $"{a:X} vs {b:X}");
    Gate.Check("independent of the thread count", a == c, $"{a:X} vs {c:X}");
    ulong other = RunMix(-1, 0x5eee);
    Gate.Check("the hash sees the scene (another seed → another hash)", other != a, $"{other:X}");
}

// ─────────────────────────────── alloc + perf ───────────────────────────────
if (Run("alloc") || Run("perf"))
{
    using var w = NewWorld();
    var mix = new Mix(w, 300, 2000, 200, 7);
    for (int i = 0; i < 600; i++) { mix.Drive(i); w.Step(DT); }   // (warm: the JIT's tier-1 recompiles allocate on their own threads)
    int n = 300;
    var times = new double[n]; var chars = new double[n]; var solver = new double[n];   // (outside the measured window)
    long a0 = GC.GetTotalAllocatedBytes(true), c0 = GC.GetAllocatedBytesForCurrentThread();
    for (int i = 0; i < n; i++) { mix.Drive(600 + i); w.Step(DT); times[i] = w.Stats.StepMs; chars[i] = w.Stats.CharactersMs; solver[i] = w.Stats.SolverMs; }
    long a1 = GC.GetTotalAllocatedBytes(true), c1 = GC.GetAllocatedBytesForCurrentThread();
    Array.Sort(times); Array.Sort(chars); Array.Sort(solver);
    double perStep = (a1 - a0) / (double)n, perStepCaller = (c1 - c0) / (double)n;
    Gate.Info($"alloc       : {perStep:F1} B per step, all threads ({perStepCaller:F1} on the stepping thread) over {n} steps (300 debris, 2000 statics, 200 characters, buoyancy, contacts {w.Stats.ContactEvents}/step)");
    if (perStep >= 1)
    {
        w.MeasureAllocations = true; long[] sum = new long[5];
        for (int i = 0; i < 60; i++) { mix.Drive(1000 + i); w.Step(DT); sum[0] += w.Stats.AllocPre; sum[1] += w.Stats.AllocCharacters; sum[2] += w.Stats.AllocBuoyancy; sum[3] += w.Stats.AllocSolver; sum[4] += w.Stats.AllocAfter; }
        Gate.Info($"alloc       : by phase (B/step): pre {sum[0] / 60}, characters {sum[1] / 60}, buoyancy {sum[2] / 60}, Jolt {sum[3] / 60}, after {sum[4] / 60}");
        w.MeasureAllocations = false;
    }
    Gate.Check("0 B per step once warm (stepping thread and all threads)", perStep < 1 && perStepCaller < 1, $"{perStep:F1} B/step all, {perStepCaller:F1} caller");
    Gate.Info($"perf        : step median {times[n / 2]:F3} ms (p90 {times[n * 9 / 10]:F3}); characters {chars[n / 2]:F3} ms = {chars[n / 2] * 1000 / 200:F1} µs each; Jolt {solver[n / 2]:F3} ms; {w.Stats.ThreadCount} Jolt threads, {Jobs.Workers + 1} job threads");
}

return Gate.Report("PHYSICS3D PASS", "PHYSICS3D FAIL");

// ─────────────────────────────── helpers ───────────────────────────────
/// <summary>Every POSITION of every primitive in a GLB (float VEC3 accessors; enough for the exported pieces).</summary>
static Vector3[] GlbPositions(string path)
{
    var b = File.ReadAllBytes(path);
    int jl = BitConverter.ToInt32(b, 12);
    var j = System.Text.Json.JsonDocument.Parse(new ReadOnlyMemory<byte>(b, 20, jl)).RootElement;
    int bin = 20 + jl + 8;
    var list = new List<Vector3>();
    foreach (var mesh in j.GetProperty("meshes").EnumerateArray())
        foreach (var prim in mesh.GetProperty("primitives").EnumerateArray())
        {
            var acc = j.GetProperty("accessors")[prim.GetProperty("attributes").GetProperty("POSITION").GetInt32()];
            var bv = j.GetProperty("bufferViews")[acc.GetProperty("bufferView").GetInt32()];
            int off = bin + (bv.TryGetProperty("byteOffset", out var bo) ? bo.GetInt32() : 0) + (acc.TryGetProperty("byteOffset", out var ao) ? ao.GetInt32() : 0);
            int stride = bv.TryGetProperty("byteStride", out var st) ? st.GetInt32() : 12, count = acc.GetProperty("count").GetInt32();
            for (int i = 0; i < count; i++) list.Add(new Vector3(BitConverter.ToSingle(b, off + i * stride), BitConverter.ToSingle(b, off + i * stride + 4), BitConverter.ToSingle(b, off + i * stride + 8)));
        }
    return list.ToArray();
}

static Vector3 ToLocal(PhysicsWorld3D w, BodyHandle b, Vector3 p) => Vector3.Transform(p - w.GetPosition(b), Quaternion.Conjugate(w.GetRotation(b)));

static BodyHandle Ship(PhysicsWorld3D w, Vector3 at, out float deckY)
{
    // an open hull of boxes: keel, floor boards, two sides, bow and stern walls (a compound) + probe points along the waterline
    deckY = 0.35f;
    var cb = PhysicsShape.Compound();
    cb.Box(new Vector3(1.4f, 0.12f, 4.5f), new Vector3(0, deckY - 0.12f, 0), Quaternion.Identity, 400);
    cb.Box(new Vector3(0.12f, 0.5f, 4.5f), new Vector3(1.5f, deckY + 0.3f, 0), Quaternion.Identity, 400);
    cb.Box(new Vector3(0.12f, 0.5f, 4.5f), new Vector3(-1.5f, deckY + 0.3f, 0), Quaternion.Identity, 400);
    cb.Box(new Vector3(1.5f, 0.5f, 0.12f), new Vector3(0, deckY + 0.3f, 4.6f), Quaternion.Identity, 400);
    cb.Box(new Vector3(1.5f, 0.5f, 0.12f), new Vector3(0, deckY + 0.3f, -4.6f), Quaternion.Identity, 400);
    cb.Box(new Vector3(0.3f, 0.3f, 4.2f), new Vector3(0, -0.2f, 0), Quaternion.Identity, 2000);
    var shape = PhysicsShape.WithCenterOfMass(cb.Build(), new Vector3(0, -0.3f, 0));
    var ship = w.CreateBody(RigidBodyDesc.Dynamic(shape, at, mass: 3000) with { AllowSleep = false, AngularDamping = 0.6f, LinearDamping = 0.1f, Filter = CollisionFilter.DynamicBody });
    var pts = new List<Vector3>();
    for (int i = 0; i < 6; i++) { float z = -4 + i * 1.6f; pts.Add(new(1.3f, -0.3f, z)); pts.Add(new(-1.3f, -0.3f, z)); }
    w.SetBuoyancy(ship, BuoyancyDesc.Hull(pts.ToArray(), volume: 12, fullDepth: 0.8f, damping: 2.4f, drag: 0.15f, lateral: 0.8f));
    return ship;
}

/// <summary>A test sea: two travelling sine waves (height, normal and orbital velocity), thread-safe.</summary>
sealed class WaveWater(float amp, float length, float speed) : IWaterSurface
{
    public bool Sample(Vector3 p, double t, out WaterSample s)
    {
        float k = 2 * MathF.PI / length, ph = k * (p.X * 0.6f + p.Z * 0.8f) - (float)t * speed * k * 2;
        float k2 = k * 1.7f, ph2 = k2 * (p.X * -0.8f + p.Z * 0.6f) - (float)t * speed * k2 * 1.6f;
        float h = amp * MathF.Sin(ph) + amp * 0.4f * MathF.Sin(ph2);
        float dhdx = amp * k * 0.6f * MathF.Cos(ph) + amp * 0.4f * k2 * -0.8f * MathF.Cos(ph2), dhdz = amp * k * 0.8f * MathF.Cos(ph) + amp * 0.4f * k2 * 0.6f * MathF.Cos(ph2);
        s = new WaterSample { Height = h, Normal = Vector3.Normalize(new Vector3(-dhdx, 1, -dhdz)), Velocity = new Vector3(0, -amp * speed * k * 2 * MathF.Cos(ph), 0) };
        return true;
    }
}

/// <summary>Water only inside a square pool.</summary>
sealed class SwimPool(Vector2 center, float half, float level) : IWaterSurface
{
    public bool Sample(Vector3 p, double t, out WaterSample s)
    {
        if (MathF.Abs(p.X - center.X) > half || MathF.Abs(p.Z - center.Y) > half) { s = WaterSample.Dry; return false; }
        s = new WaterSample { Height = level, Normal = Vector3.UnitY };
        return true;
    }
}

/// <summary>The stress / determinism mix: debris, statics, characters, a heightfield, joints, a buoyant raft.</summary>
sealed class Mix
{
    readonly PhysicsWorld3D _w;
    readonly List<BodyHandle> _debris = new();
    readonly List<PhysicsCharacter> _chars = new();
    readonly HeightfieldHandle _hf;
    readonly BodyHandle _raft;
    readonly Vector3[] _wish;
    public Mix(PhysicsWorld3D w, int debris, int statics, int chars, int seed)
    {
        _w = w;
        var rng = new Random(seed);
        int n = 129;
        var h = new float[n * n];
        for (int z = 0; z < n; z++) for (int x = 0; x < n; x++) h[z * n + x] = MathF.Sin(x * 0.09f) * 1.2f + MathF.Cos(z * 0.07f) * 0.9f;
        _hf = w.AddHeightfield(HeightfieldData.Prepare(new Vector2(-64, -64), 1, n, h));
        var data = w.GetHeightfield(_hf)!;
        var post = PhysicsShape.Cylinder(1, 0.25f); var rock = PhysicsShape.Box(new Vector3(0.6f, 0.5f, 0.6f));
        for (int i = 0; i < statics; i++)
        {
            float x = rng.NextSingle() * 120 - 60, z = rng.NextSingle() * 120 - 60;
            var y = data.HeightAt(x, z);
            w.CreateBody(RigidBodyDesc.Static(i % 2 == 0 ? post : rock, new Vector3(x, y + 0.5f, z), Quaternion.CreateFromAxisAngle(Vector3.UnitY, rng.NextSingle() * 6)));
        }
        var shapes = new[] { PhysicsShape.Box(new Vector3(0.25f, 0.15f, 0.4f)), PhysicsShape.Sphere(0.2f), PhysicsShape.CapsuleBetween(new(-0.4f, 0, 0), new(0.4f, 0, 0), 0.12f) };
        for (int i = 0; i < debris; i++)
        {
            float x = rng.NextSingle() * 60 - 30, z = rng.NextSingle() * 60 - 30;
            var b = w.CreateBody(RigidBodyDesc.Dynamic(shapes[i % 3], new Vector3(x, data.HeightAt(x, z) + 2 + rng.NextSingle() * 6, z), mass: 5 + i % 7) with { ReportContacts = i % 4 == 0 });
            _debris.Add(b);
        }
        // a chain of 6 links hanging from the world
        BodyHandle prev = default;
        for (int i = 0; i < 6; i++)
        {
            var l = w.CreateBody(RigidBodyDesc.Dynamic(PhysicsShape.Capsule(0.2f, 0.06f), new Vector3(40, 12 - i * 0.55f, 40), mass: 2));
            w.CreateConstraint(ConstraintDesc.Ball(prev, l, new Vector3(40, 12.27f - i * 0.55f, 40)));
            prev = l;
        }
        w.Water = new FlatWater(-0.5f);
        _raft = w.CreateBody(RigidBodyDesc.Dynamic(PhysicsShape.Box(new Vector3(1.5f, 0.2f, 2)), new Vector3(-50, 3, -50), mass: 400) with { AllowSleep = false });
        w.SetBuoyancy(_raft, BuoyancyDesc.Volumetric(1.4f));
        var desc = new CharacterDesc();
        _wish = new Vector3[chars];
        for (int i = 0; i < chars; i++)
        {
            float x = rng.NextSingle() * 100 - 50, z = rng.NextSingle() * 100 - 50;
            _chars.Add(w.CreateCharacter(desc, new Vector3(x, data.HeightAt(x, z) + 0.05f, z)));
            float a = rng.NextSingle() * MathF.Tau; _wish[i] = new Vector3(MathF.Cos(a), 0, MathF.Sin(a)) * (2 + rng.NextSingle() * 3);
        }
    }
    public void Drive(int step)
    {
        for (int i = 0; i < _chars.Count; i++)
        {
            var wsh = (step / 90 + i) % 3 == 0 ? -_wish[i] : _wish[i];
            _chars[i].Move(wsh, (step + i * 7) % 150 == 0 ? 5 : 0);
        }
    }
    public void Dig()
    {
        var pit = new float[8 * 8]; Array.Fill(pit, -2f);
        _w.EditHeightfield(_hf, 60, 60, 8, 8, pit);
    }
    public ulong Hash()
    {
        ulong h = 1469598103934665603;
        void Mixf(float f) { h ^= (uint)BitConverter.SingleToInt32Bits(f); h *= 1099511628211; }
        foreach (var b in _debris) { var p = _w.GetPosition(b); var q = _w.GetRotation(b); Mixf(p.X); Mixf(p.Y); Mixf(p.Z); Mixf(q.X); Mixf(q.Y); Mixf(q.Z); Mixf(q.W); }
        foreach (var c in _chars) { Mixf(c.Position.X); Mixf(c.Position.Y); Mixf(c.Position.Z); }
        var r = _w.GetPosition(_raft); Mixf(r.X); Mixf(r.Y); Mixf(r.Z);
        return h;
    }
}
