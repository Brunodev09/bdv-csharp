#:project GateKit/GateKit.csproj
#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// [malleus-physics] Rigid-body dynamics gate.
//
//   dotnet run -c Release tools/check_dynamics.cs
//
// In-process, no window: the engine's 3D rigid bodies (BdvEngine.Dynamics) against scenes made to break them, with numbers.
//   stack      10 boxes stacked on the ground: they stay put (drift, sink) and fall asleep
//   pyramid    a 8-row pyramid (36 boxes) stands
//   chain      20 capsules on ball joints hanging from the world, released sideways: the joints hold (gap) and nothing explodes
//   hinge      a door on a limited hinge driven by a motor: the limit holds
//   hinge spin an arm hinged about its length on a turning hub, held up by the align rows: it stays out and never spins up
//              (their warm start follows the turning axes; a world-space sum drove the free axis: the wild goose)
//   friction   a box on a 20° slope stays, on a 40° slope slides
//   water      a half-density box floats half under
//   ccd        a 5 cm ball at 50 m/s at a 5 cm wall: no tunnelling
//   stairs     a 14-part human ragdoll dropped down a flight of stairs: it goes down, never through a step, joints hold, settles
//   determinism the stairs twice: the same result bit for bit (serial solver)
//   ragdoll sys the engine's ragdoll system: the switch keeps pose and motion, settle + final pose, the get-up blend,
//              powered drives follow a pose, a grab drags, a rope holds, the pose into a Skin pose buffer
//              [malleus-rites] partial ragdoll (Pin): an arm laid on the chest rests there; ties hold a bound body turned over;
//              MovePart turns a pinned trunk face down; start overlaps collide once apart (CollideApart)
//   thin parts a bird-like ragdoll (7 mm shins) dropped from folded poses: never blows up, settles
//   runaway    a part flung at 900 m/s among 3 300 posts, a box thrown to 10⁶ m: the step stays bounded, they are put back
//   perf       24 ragdolls falling on a plane: ms per step serial vs parallel islands; bytes allocated per step
using GateKit;
using BdvEngine.Dynamics;
using System.Diagnostics;
using System.Numerics;

// ─────────────────────────────── stack ───────────────────────────────
{
    var lv = new Level(); var w = new DynamicsWorld { Statics = lv };
    var ids = new List<BodyId>();
    for (int i = 0; i < 10; i++) ids.Add(w.CreateBody(BodyDesc.Dynamic(ShapeDef.Box(new Vector3(0.25f), 400), new Vector3(0, 0.25f + i * 0.5f, 0))));
    var top0 = w.Body(ids[^1]).Position;
    for (int s = 0; s < 240; s++) w.Step(1 / 60f);
    var top = w.Body(ids[^1]).Position;
    float drift = MathF.Sqrt((top.X - top0.X) * (top.X - top0.X) + (top.Z - top0.Z) * (top.Z - top0.Z)), sink = top0.Y - top.Y;
    int asleep = ids.Count(b => !w.Body(b).Awake);
    Gate.Info($"stack       : top drift {drift * 100:F2} cm, sink {sink * 100:F2} cm, asleep {asleep}/10 after 4 s");
    Gate.Check("stack holds", drift < 0.03f && sink / 10 < 0.005f && Ok(w, ids), $"drift {drift * 100:F2} cm, sink {sink * 1000 / 10:F1} mm per contact (soft contacts: < 5 mm)");
    Gate.Check("stack sleeps", asleep == 10, $"{asleep}/10 asleep after 4 s");
}
// ─────────────────────────────── pyramid ───────────────────────────────
{
    var lv = new Level(); var w = new DynamicsWorld { Statics = lv };
    var ids = new List<(BodyId Id, float Y)>();
    for (int row = 0; row < 8; row++)
        for (int k = 0; k < 8 - row; k++)
        {
            float x = (k - (7 - row) * 0.5f) * 0.52f, y = 0.25f + row * 0.5f;
            ids.Add((w.CreateBody(BodyDesc.Dynamic(ShapeDef.Box(new Vector3(0.25f), 400), new Vector3(x, y, 0))), y));
        }
    for (int s = 0; s < 360; s++) w.Step(1 / 60f);
    float worst = ids.Max(b => b.Y - w.Body(b.Id).Position.Y);
    Gate.Info($"pyramid     : 36 boxes, worst drop {worst * 100:F2} cm after 6 s, step {w.Stats.StepMs:F3} ms, contacts {w.Stats.Contacts}");
    Gate.Check("pyramid stands", worst < 0.05f && Ok(w, ids.Select(b => b.Id)), $"worst drop {worst * 100:F2} cm");
}
// ─────────────────────────────── chain ───────────────────────────────
(float Gap, float V, bool Ok) Chain(int substeps)
{
    var w = new DynamicsWorld { Substeps = substeps };
    var ids = new List<BodyId>();
    BodyId prev = BodyId.None;
    for (int i = 0; i < 20; i++)
    {
        var b = w.CreateBody(BodyDesc.Dynamic(ShapeDef.CapsuleBetween(new Vector3(0, 0, 0), new Vector3(0.25f, 0, 0), 0.04f, 600), new Vector3(i * 0.25f, 5, 0)));
        w.CreateJoint(JointDesc.Ball(prev, b, prev.IsNone ? new Vector3(0, 5, 0) : new Vector3(0.25f, 0, 0), Vector3.Zero));
        ids.Add(b); prev = b;
    }
    float maxGap = 0; float maxV = 0;
    for (int s = 0; s < 300; s++)
    {
        w.Step(1 / 60f);
        for (int i = 0; i < ids.Count; i++)
        {
            var a = i == 0 ? new Vector3(0, 5, 0) : w.Body(ids[i - 1]).Origin + Vector3.Transform(new Vector3(0.25f, 0, 0), w.Body(ids[i - 1]).Rotation);
            maxGap = MathF.Max(maxGap, Vector3.Distance(a, w.Body(ids[i]).Origin));
            maxV = MathF.Max(maxV, w.Body(ids[i]).LinearVelocity.Length());
        }
    }
    return (maxGap, maxV, Ok(w, ids));
}
{
    var c4 = Chain(4); var c8 = Chain(8);
    Gate.Info($"chain       : 20 links released sideways (the free end whips at {c4.V:F1} m/s; free fall from 5 m ≈ 9.9): worst joint gap {c4.Gap * 1000:F1} mm at 4 substeps, {c8.Gap * 1000:F1} mm at 8");
    Gate.Check("chain holds", c4.Gap < 0.015f && c8.Gap < 0.01f && c4.V < 30 && c4.Ok && c8.Ok, $"gap {c4.Gap * 1000:F1} / {c8.Gap * 1000:F1} mm");
}
// ─────────────────────────────── hinge ───────────────────────────────
{
    var w = new DynamicsWorld { Gravity = Vector3.Zero };
    var door = w.CreateBody(BodyDesc.Dynamic(ShapeDef.Box(new Vector3(0.45f, 1, 0.03f), 600), new Vector3(0.45f, 1, 0)));
    // hinge axis = world Y: the joint frame's X axis turned onto Y
    var f = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 2);
    var jd = JointDesc.Hinge(BodyId.None, door, new Vector3(0, 1, 0), new Vector3(-0.45f, 0, 0), f, f);
    jd.Limit = true; jd.Lower = -MathF.PI / 4; jd.Upper = MathF.PI / 4; jd.Motor = true; jd.MotorSpeed = 3; jd.MotorMaxTorque = 400;
    var j = w.CreateJoint(jd);
    float maxAng = 0;
    for (int s = 0; s < 240; s++)
    {
        w.Step(1 / 60f);
        var fwd = Vector3.Transform(Vector3.UnitX, w.Body(door).Rotation);
        maxAng = MathF.Max(maxAng, MathF.Abs(MathF.Atan2(-fwd.Z, fwd.X)));
    }
    Gate.Info($"hinge       : motor pushing against a ±45° limit: widest {maxAng * 180 / MathF.PI:F2}°");
    Gate.Check("hinge limit holds", maxAng < (45 + 2) * MathF.PI / 180 && maxAng > 40 * MathF.PI / 180, $"{maxAng * 180 / MathF.PI:F2}°");
}
// ─────────────────────────────── hinge spin (warm start along the turning axes) ───────────────────────────────
{
    // a hub turning at 5 rad/s about the vertical carries an 80 g arm straight out sideways on a hinge about the arm's own
    // length: the arm's weight is held by the hinge's align rows, and their impulse turns with the hub. The arm must stay out
    // and must not spin up about its length. (A world-space sum of that impulse leaked onto the turning hinge axis and drove
    // the free spin every substep: the arm tore loose at ~500 rad/s — the wild goose's knee.)
    var w = new DynamicsWorld();
    var hd = BodyDesc.Dynamic(ShapeDef.Capsule(0.05f, 0.2f), Vector3.Zero); hd.Type = BodyType.Kinematic; hd.AngularVelocity = new Vector3(0, 5, 0); hd.AllowSleep = false;
    var a = w.CreateBody(hd);
    var ad = BodyDesc.Dynamic(ShapeDef.Capsule(0.01f, 0.1f), new Vector3(0.18f, 0, 0), Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -MathF.PI / 2));
    ad.Mass = 0.08f; ad.AngularDamping = 0; ad.AllowSleep = false; ad.MinInertiaRatio = 0.3f;
    var b = w.CreateBody(ad);
    // the hinge axis (frame X) along the arm: the hub's X; in the arm (turned −90° about Z) world X is its local Y
    w.CreateJoint(JointDesc.Hinge(a, b, new Vector3(0.06f, 0, 0), new Vector3(0, -0.12f, 0), Quaternion.Identity, Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 2)));
    { ref var bb = ref w.Body(b); bb.AngularVelocity = new Vector3(0, 5, 0); bb.LinearVelocity = Vector3.Cross(bb.AngularVelocity, bb.Position); }
    float spin = 0, sag = 0;
    for (int s = 0; s < 600; s++)
    {
        w.Step(1 / 60f);
        ref var A = ref w.Body(a); ref var B = ref w.Body(b);
        var len = Vector3.Transform(Vector3.UnitY, B.Rotation);
        spin = MathF.Max(spin, MathF.Abs(Vector3.Dot(B.AngularVelocity - A.AngularVelocity, len)));
        sag = MathF.Max(sag, MathF.Abs(MathF.Asin(Math.Clamp(len.Y, -1, 1))));
    }
    Gate.Info($"hinge spin  : an 80 g arm on a hinge about its length, carried by a hub turning at 5 rad/s for 10 s: widest sag {sag * 180 / MathF.PI:F1}°, its spin about its length at most {spin:F2} rad/s");
    Gate.Check("a turning loaded hinge holds, no spin-up", sag < 2 * MathF.PI / 180 && spin < 5 && Ok(w, new[] { a, b }), $"sag {sag * 180 / MathF.PI:F1}°, spin {spin:F2} rad/s");
}
// ─────────────────────────────── friction on slopes ───────────────────────────────
float Slide(float deg)
{
    float a = deg * MathF.PI / 180;
    var lv = new Level { Slope = MathF.Tan(a) }; var w = new DynamicsWorld { Statics = lv };
    var q = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, a);
    var n = Vector3.Transform(Vector3.UnitY, q);
    var p0 = new Vector3(0, 0, 0) + n * 0.2f;
    var sh = ShapeDef.Box(new Vector3(0.2f), 500); sh.Friction = 0.6f;
    var b = w.CreateBody(BodyDesc.Dynamic(sh, p0, q));
    for (int s = 0; s < 120; s++) w.Step(1 / 60f);
    return Vector3.Distance(w.Body(b).Position, p0);
}
{
    float s20 = Slide(20), s40 = Slide(40);
    Gate.Info($"friction    : μ 0.6 box slid {s20 * 100:F1} cm on 20°, {s40:F2} m on 40° in 2 s");
    Gate.Check("friction holds and lets go", s20 < 0.05f && s40 > 1, $"20°: {s20 * 100:F1} cm, 40°: {s40:F2} m");
}
// ─────────────────────────────── water ───────────────────────────────
{
    var lv = new Level { WaterY = 2 }; var w = new DynamicsWorld { Statics = lv };
    var b = w.CreateBody(BodyDesc.Dynamic(ShapeDef.Box(new Vector3(0.2f), 500), new Vector3(0, 3, 0)) with { Buoyancy = 1 });
    for (int s = 0; s < 600; s++) w.Step(1 / 60f);
    ref var bb = ref w.Body(b);
    Gate.Info($"water       : a 500 kg/m³ box floats with its centre {(bb.Position.Y - 2) * 100:F1} cm from the surface, submerged {bb.Submerged:F2}");
    Gate.Check("buoyancy floats it half under", MathF.Abs(bb.Position.Y - 2) < 0.06f && MathF.Abs(bb.Submerged - 0.5f) < 0.15f, $"centre {bb.Position.Y - 2:F3} m, submerged {bb.Submerged:F2}");
}
// ─────────────────────────────── ccd ───────────────────────────────
{
    var lv = new Level(); lv.Boxes.Add(StaticShape.Box(new Vector3(2, 1, 0), new Vector3(0.025f, 1, 1), Quaternion.Identity, 7));
    var w = new DynamicsWorld { Statics = lv, Gravity = Vector3.Zero };
    var d = BodyDesc.Dynamic(ShapeDef.Sphere(0.05f, 2000), new Vector3(0, 1, 0)); d.LinearVelocity = new Vector3(50, 0, 0);
    var b = w.CreateBody(d);
    for (int s = 0; s < 60; s++) w.Step(1 / 60f);
    float x = w.Body(b).Position.X;
    Gate.Info($"ccd         : 5 cm ball at 50 m/s (0.83 m per step) at a 5 cm wall: ends at x = {x:F3} (wall face 1.975)");
    Gate.Check("no tunnelling", x < 1.975f, $"x = {x:F3}");
}
// ─────────────────────────────── stairs ───────────────────────────────
(Vector3 Hips, float MaxGap, float MaxPen, float Still, bool Ok, int Impacts) Stairs(bool parallel)
{
    var lv = new Level();
    for (int i = 0; i < 8; i++) lv.Boxes.Add(StaticShape.Box(new Vector3(0, (8 - i) * 0.3f * 0.5f, i * 0.35f + 0.175f), new Vector3(1.2f, (8 - i) * 0.3f * 0.5f, 0.175f), Quaternion.Identity, 100 + i));
    var w = new DynamicsWorld { Statics = lv, Parallel = parallel };
    var def = Human.Def();
    int n = def.Parts.Length;
    var pos = new Vector3[n]; var rot = new Quaternion[n]; var vel = new Vector3[n]; var av = new Vector3[n];
    var at = new Vector3(0, 2.4f + 1.0f, 0.2f); var face = Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.3f);
    for (int i = 0; i < n; i++) { pos[i] = at + Vector3.Transform(def.Parts[i].RestPos - new Vector3(0, 0.98f, 0), face); rot[i] = face; vel[i] = new Vector3(0, 0, 1.6f); }
    var rd = new Ragdoll(w, def, 1, pos, rot, vel, av);
    float maxGap = 0, maxPen = 0; int impacts = 0;
    var pp = new Vector3[n]; var pr = new Quaternion[n];
    for (int s = 0; s < 600; s++)
    {
        w.Step(1 / 60f); impacts += w.Impacts.Count;
        rd.Tick(1 / 60f);
        rd.Read(pp, pr);
        for (int i = 1; i < n; i++)
        {
            var p = def.Parts[i]; var par = def.Parts[p.Parent];
            var anchor = pp[p.Parent] + Vector3.Transform(p.RestPos - par.RestPos, pr[p.Parent]);
            maxGap = MathF.Max(maxGap, Vector3.Distance(anchor, pp[i]));
        }
        if (s > 30)
            foreach (var b in rd.Bodies)
            {
                var c = w.Body(b).Position;
                foreach (var box in lv.Boxes)
                {
                    var d = c - box.Center; var e = box.Half;
                    float inside = MathF.Min(e.X - MathF.Abs(d.X), MathF.Min(e.Y - MathF.Abs(d.Y), e.Z - MathF.Abs(d.Z)));
                    maxPen = MathF.Max(maxPen, inside);
                }
            }
    }
    return (pp[0], maxGap, maxPen, rd.StillTime, Ok(w, rd.Bodies), impacts);
}
Vector3 hipsStart = new(0, 3.4f, 0.2f);
var st1 = Stairs(true); var st2 = Stairs(false); var st3 = Stairs(false);
{
    float down = hipsStart.Y - st1.Hips.Y;
    Gate.Info($"stairs      : ragdoll hips {hipsStart.Y:F2} → {st1.Hips.Y:F2} m (z {st1.Hips.Z:F2}), worst joint gap {st1.MaxGap * 1000:F1} mm, worst centre inside a step {st1.MaxPen * 100:F1} cm, still {st1.Still:F1} s, {st1.Impacts} impacts");
    Gate.Check("ragdoll falls down the stairs", down > 1.0f && st1.Ok, $"{down:F2} m down");
    Gate.Check("never through a step", st1.MaxPen <= 0, $"deepest centre {st1.MaxPen * 100:F1} cm inside");
    Gate.Check("joints hold", st1.MaxGap < 0.01f, $"{st1.MaxGap * 1000:F1} mm");
    Gate.Check("it settles", st1.Still > 0.5f, $"still for {st1.Still:F1} s at 10 s");
    Gate.Check("deterministic (serial)", st2.Hips == st3.Hips, $"{st2.Hips} vs {st3.Hips}");
    Gate.Info($"             serial run: hips {st2.Hips.Y:F2} m (parallel islands only reorder independent work; one ragdoll is one island)");
}
// ─────────────────────────────── the ragdoll system (RagdollController, PoseBlend) ───────────────────────────────
{
    // a skeleton = the 14 parts as bones + a hand on each forearm (bones that ride along)
    var def = Human.Def(); int np = def.Parts.Length;
    var parents = new List<int>(); var rest = new List<Vector3>();
    for (int i = 0; i < np; i++) { parents.Add(def.Parts[i].Parent); rest.Add(def.Parts[i].RestPos); }
    int handL = parents.Count; parents.Add(def.IndexOf("forearm_l")); rest.Add(def.Parts[def.IndexOf("forearm_l")].RestPos + new Vector3(0, -0.28f, 0.02f));
    int handR = parents.Count; parents.Add(def.IndexOf("forearm_r")); rest.Add(def.Parts[def.IndexOf("forearm_r")].RestPos + new Vector3(0, -0.28f, 0.02f));
    var sk = new RagdollSkeleton(parents.ToArray(), rest.ToArray());
    var prof = new RagdollProfile(sk, def, Enumerable.Range(0, np).ToArray());
    int nb = sk.Count;
    var lv = new Level(); var w = new DynamicsWorld { Statics = lv };
    var rc = new RagdollController(w, prof);
    // an animated pose: the right arm raised forward, the left knee bent; the node at (2, 0, 1) turned 40°
    var local = new Quaternion[nb]; for (int b = 0; b < nb; b++) local[b] = Quaternion.Identity;
    local[def.IndexOf("upperarm_r")] = Quaternion.CreateFromAxisAngle(Vector3.UnitX, -1.2f);
    local[def.IndexOf("shin_l")] = Quaternion.CreateFromAxisAngle(Vector3.UnitX, 0.8f);
    var mq = new Quaternion[nb]; var mp = new Vector3[nb]; sk.Fk(local, rest[0], mq, mp);
    var node = Matrix4x4.CreateRotationY(0.7f) * Matrix4x4.CreateTranslation(2, 0, 1);
    var nodePrev = Matrix4x4.CreateRotationY(0.7f) * Matrix4x4.CreateTranslation(2 - 0.05f, 0, 1);   // 5 cm back, 1/60 s ago: 3 m/s
    var hist = new PoseHistory(nb); hist.Record(mq, mp, nodePrev, 0);
    rc.Begin(mq, mp, node, 1 / 60.0, hist);
    var oq = new Quaternion[nb]; var op = new Vector3[nb]; rc.ModelPose(node, oq, op);
    float worst = 0; for (int b = 0; b < nb; b++) worst = MathF.Max(worst, Vector3.Distance(op[b], mp[b]));
    float vx = w.Body(rc.Bodies!.Bodies[0]).LinearVelocity.X;
    Gate.Info($"ragdoll sys  : switch keeps the pose (worst bone {worst * 1000:F2} mm off) and the motion (pelvis {vx:F2} m/s, animated 3.00)");
    Gate.Check("switch keeps pose and motion", worst < 0.001f && MathF.Abs(vx - 3) < 0.15f, $"{worst * 1000:F2} mm, {vx:F2} m/s");
    // fall, settle, the final pose
    int steps = 0; while (!rc.Settled && steps < 900) { w.Step(1 / 60f); rc.Tick(1 / 60f); steps++; }
    rc.ModelPose(node, oq, op); var keep = (Vector3[])op.Clone();
    float hipsY = Vector3.Transform(op[0], node).Y;
    rc.End(); rc.ModelPose(node, oq, op); float same = 0; for (int b = 0; b < nb; b++) same = MathF.Max(same, Vector3.Distance(op[b], keep[b]));
    Gate.Info($"               settles in {steps / 60f:F1} s (hips {hipsY:F2} m over the ground); the final pose after the bodies go: {same * 1000:F2} mm off");
    Gate.Check("settles and keeps its final pose", steps < 900 && hipsY < 0.35f && same < 1e-4f, $"{steps / 60f:F1} s, {same * 1000:F3} mm");
    // the get-up blend: from the final pose to a kneel to standing
    var final = new Quaternion[nb]; sk.ToLocal(oq, final);
    var kneel = new Quaternion[nb]; for (int b = 0; b < nb; b++) kneel[b] = Quaternion.Identity; kneel[def.IndexOf("shin_l")] = kneel[def.IndexOf("shin_r")] = Quaternion.CreateFromAxisAngle(Vector3.UnitX, 1.6f);
    var stand = new Quaternion[nb]; for (int b = 0; b < nb; b++) stand[b] = Quaternion.Identity;
    var bl = new PoseBlend(sk); bl.Start(final, op[0]); bl.Then(kneel, new Vector3(0, 0.5f, 0), 0.6f).Then(stand, rest[0], 0.5f);
    var outL = new Quaternion[nb]; Vector3 outR = default; int frames = 0; float midErr = 0;
    while (bl.Update(1 / 60f, outL, out outR)) { frames++; if (bl.Stage == 1 && midErr == 0) { for (int b = 0; b < nb; b++) midErr = MathF.Max(midErr, 1 - MathF.Abs(Quaternion.Dot(outL[b], kneel[b]))); midErr += 1e-9f; } }
    float endErr = 0; for (int b = 0; b < nb; b++) endErr = MathF.Max(endErr, 1 - MathF.Abs(Quaternion.Dot(outL[b], stand[b])));
    Gate.Info($"               get-up blend: {frames} frames through the kneel to standing; at the kneel {midErr:E1}, at the end {endErr:E1} (1 − |q·q|)");
    Gate.Check("get-up blend reaches its stages", endErr < 1e-5f && Vector3.Distance(outR, rest[0]) < 1e-4f && midErr < 1e-4f, $"{endErr:E1}");
    // powered: the drives follow an animation pose (gravity off, the pelvis kinematic): the raised arm is held up
    var w2 = new DynamicsWorld { Gravity = Vector3.Zero }; var rc2 = new RagdollController(w2, prof);
    var stand2 = new Quaternion[nb]; var sp = new Vector3[nb]; sk.Fk(stand, rest[0], stand2, sp);
    rc2.Begin(stand2, sp, Matrix4x4.Identity); rc2.SetRootKinematic(true);
    var target = new Quaternion[nb]; var tp = new Vector3[nb]; sk.Fk(local, rest[0], target, tp);
    for (int s2 = 0; s2 < 90; s2++) { rc2.Drive(target, 6, 0.8f, 200); w2.Step(1 / 60f); rc2.Tick(1 / 60f); }
    rc2.ModelPose(Matrix4x4.Identity, oq, op);
    int ua = def.IndexOf("upperarm_r"); float armErr = 2 * MathF.Acos(Math.Clamp(MathF.Abs(Quaternion.Dot(oq[ua], target[ua])), 0, 1)) * 180 / MathF.PI;
    Gate.Info($"               powered: after 1.5 s the arm is {armErr:F1}° from the animation's pose");
    Gate.Check("powered drives follow the animation", armErr < 8, $"{armErr:F1}°");
    rc2.End();
    // a grab drags it by the hand; a rope holds it up
    var w3 = new DynamicsWorld { Statics = new Level() }; var rc3 = new RagdollController(w3, prof);
    var lying = new Quaternion[nb]; var lp2 = new Vector3[nb]; sk.Fk(stand, rest[0], lying, lp2);
    var flat = Matrix4x4.CreateRotationX(-MathF.PI / 2) * Matrix4x4.CreateTranslation(0, 0.15f, 0);
    rc3.Begin(lying, lp2, flat);
    var hips0 = rc3.PartPos[0]; int fr = def.IndexOf("forearm_r");
    for (int s3 = 0; s3 < 240; s3++) { var tgt = rc3.PartPos[fr] + new Vector3(2.0f / 60 * 30, 0, 0); rc3.Grab(fr, new Vector3(0, -0.28f, 0), new Vector3(hips0.X + s3 / 60f * 1.2f, 0.6f, hips0.Z)); w3.Step(1 / 60f); rc3.Tick(1 / 60f); }
    float dragged = Vector3.Distance(rc3.PartPos[0], hips0);
    rc3.Grab(fr, Vector3.Zero, null); rc3.End();
    var w4 = new DynamicsWorld { Statics = new Level() }; var rc4 = new RagdollController(w4, prof);
    var hangAt = Matrix4x4.CreateTranslation(0, 1.2f, 0); rc4.Begin(stand2, sp, hangAt);
    int headPart = def.IndexOf("head"); var top = Vector3.Transform(sp[headPart], hangAt) + new Vector3(0, 0.6f, 0);
    rc4.Rope(headPart, Vector3.Zero, top, 0.6f);
    float minDrop = 1e9f; for (int s4 = 0; s4 < 300; s4++) { w4.Step(1 / 60f); rc4.Tick(1 / 60f); }
    float neckFromTop = Vector3.Distance(rc4.PartPos[headPart], top), feet = MathF.Min(rc4.PartPos[def.IndexOf("foot_l")].Y, rc4.PartPos[def.IndexOf("foot_r")].Y);
    float weight = 0; foreach (var b in rc4.Bodies!.Bodies) weight += w4.Body(b).Mass * 9.81f;
    Gate.Info($"               grab: dragged by the hand {dragged:F2} m in 4 s; rope: the neck {neckFromTop:F2} m from the knot (rope 0.60), feet {feet:F2} m up, the rope pulls {rc4.RopeForce:F0} N (body {weight:F0} N)");
    Gate.Check("grab drags, rope holds", dragged > 1.5f && neckFromTop < 0.62f && feet > 0.1f && rc4.RopeForce > weight * 0.7f, $"{dragged:F2} m, {neckFromTop:F2} m, {rc4.RopeForce:F0} N");
    // [mal1211-gore] a part severed (a forearm torn off): its joint goes, it flies on its own with a blow; its bones either fly
    // with it (follow) or stay on the stump as they were (the default: the skin round the cut never stretches after the limb)
    {
        var w9 = new DynamicsWorld { Statics = new Level() }; var rc9 = new RagdollController(w9, prof);
        rc9.Begin(lying, lp2, flat);
        int fa9 = def.IndexOf("forearm_l"), ua9 = def.IndexOf("upperarm_l");
        for (int s9 = 0; s9 < 30; s9++) { w9.Step(1 / 60f); rc9.Tick(1 / 60f); }
        bool cut = rc9.Sever(fa9, follow: true), again = rc9.Sever(fa9), root = rc9.Sever(0);
        rc9.Push(fa9, new Vector3(0, 6f, 9f));
        for (int s9 = 0; s9 < 40; s9++) { w9.Step(1 / 60f); rc9.Tick(1 / 60f); }
        float apart = Vector3.Distance(rc9.PartPos[fa9], rc9.PartPos[ua9]);
        var oq9 = new Quaternion[nb]; var op9 = new Vector3[nb]; rc9.ModelPose(flat, oq9, op9);
        float follow = Vector3.Distance(Vector3.Transform(op9[fa9], flat), rc9.PartPos[fa9]);
        Gate.Info($"               sever (follow): the forearm cut free flies {apart:F2} m from the upper arm in 0.67 s; its bone {follow * 1000:F2} mm from its body");
        Gate.Check("a severed part flies free and its bone follows it", cut && !again && !root && rc9.Severed == 1ul << fa9 && rc9.Frozen == 0 && apart > 0.8f && follow < 0.001f, $"{apart:F2} m, {follow * 1000:F2} mm");
        // the default: the bones stay on the stump
        rc9.Begin(lying, lp2, flat);
        bool whole = rc9.Severed == 0 && rc9.Frozen == 0;
        for (int s9 = 0; s9 < 30; s9++) { w9.Step(1 / 60f); rc9.Tick(1 / 60f); }
        rc9.ModelPose(flat, oq9, op9);
        var rel0 = Quaternion.Normalize(Quaternion.Conjugate(oq9[ua9]) * oq9[fa9]); float len0 = Vector3.Distance(op9[fa9], op9[ua9]);
        bool cut2 = rc9.Sever(fa9);
        rc9.Push(fa9, new Vector3(0, 6f, 9f));
        for (int s9 = 0; s9 < 40; s9++) { w9.Step(1 / 60f); rc9.Tick(1 / 60f); }
        float apart2 = Vector3.Distance(rc9.PartPos[fa9], rc9.PartPos[ua9]);
        rc9.ModelPose(flat, oq9, op9);
        var rel1 = Quaternion.Normalize(Quaternion.Conjugate(oq9[ua9]) * oq9[fa9]); float len1 = Vector3.Distance(op9[fa9], op9[ua9]);
        float relErr = 1 - MathF.Abs(Quaternion.Dot(rel0, rel1)), lenErr = MathF.Abs(len1 - len0);
        Gate.Info($"               sever (stump): the forearm flies {apart2:F2} m off; its bone stays on the upper arm ({lenErr * 1000:F2} mm, {relErr:E1} (1 − |q·q|))");
        Gate.Check("a severed part flies free and its bones stay on the stump", whole && cut2 && rc9.Frozen == 1ul << fa9 && apart2 > 0.8f && lenErr < 1e-4f && relErr < 1e-5f, $"{apart2:F2} m, {lenErr * 1000:F2} mm, {relErr:E1}");
        rc9.End();
        bool kept = rc9.Severed == 1ul << fa9;
        rc9.Begin(lying, lp2, flat);
        Gate.Check("the cut stays readable after End, a new ragdoll starts whole", kept && rc9.Severed == 0 && rc9.Frozen == 0, $"{kept} {rc9.Severed}");
        rc9.End();
    }
    // the pose into a Skin pose buffer: a vertex at a bone's rest pivot lands on the bone's current pivot
    var skin = new BdvEngine.Skin(nb); rc4.ModelPose(Matrix4x4.Identity, oq, op); sk.WriteSkin(skin, oq, op);
    float skErr = 0; for (int b = 0; b < nb; b++) skErr = MathF.Max(skErr, Vector3.Distance(Vector3.Transform(rest[b], skin.JointMatrices[b]), op[b]));
    Gate.Check("pose written into the skin buffer", skErr < 1e-4f && skin.PoseVersion > 0, $"{skErr * 1000:F3} mm");
    rc4.End();
    // [malleus-rites] partial ragdoll (RagdollController.Pin): a body lying on its back, everything pinned but the right arm. A
    // hand takes the arm by the wrist, lifts it and carries it over the chest, lets go: the arm falls onto the chest and rests
    // there; the pinned parts never move. Let go beside the body instead, it falls back to the ground at its side.
    {
        var w5 = new DynamicsWorld { Statics = new Level() }; var rc5 = new RagdollController(w5, prof);
        var flat5 = Matrix4x4.CreateRotationX(-MathF.PI / 2) * Matrix4x4.CreateTranslation(0, 0.14f, 0);
        int ua5 = def.IndexOf("upperarm_r"), fa5 = def.IndexOf("forearm_r"), ch5 = def.IndexOf("chest");
        uint free5 = (1u << ua5) | (1u << fa5);
        float LayArm(Vector3 over, out float pinnedMoved, out float handY, out int settleSteps, bool laid)
        {
            rc5.Begin(lying, lp2, flat5); rc5.Pin(~free5 & ((1u << np) - 1)); rc5.Slack(0.15f);   // (a dead arm: limp as it is lifted)
            var start = (Vector3[])rc5.PartPos.Clone();
            var wrist = new Vector3(0, -0.28f, 0.02f);
            for (int s5 = 0; s5 < 150; s5++)
            {   // up off the ground first, then over the target
                float k = MathF.Min(1, (s5 - 40) / 90f); var at5 = Vector3.Transform(wrist, rc5.PartRot[fa5]) + rc5.PartPos[fa5];
                var tgt = s5 < 40 ? at5 with { Y = 0.45f } : Vector3.Lerp(at5 with { Y = 0.45f }, over, k);
                rc5.Grab(fa5, wrist, tgt, 6, 1, 600); w5.Step(1 / 60f); rc5.Tick(1 / 60f);
            }
            if (laid)
            {   // set down on the chest (not dropped from the hand's height): lowered onto its top over 0.45 s
                var from5 = Vector3.Transform(wrist, rc5.PartRot[fa5]) + rc5.PartPos[fa5]; var onto = rc5.PartPos[ch5] + new Vector3(0, 0.16f, 0.04f);
                for (int s5 = 0; s5 < 27; s5++) { float k = (s5 + 1) / 27f; rc5.Grab(fa5, wrist, Vector3.Lerp(from5, onto, k * k * (3 - 2 * k)), 6, 1, 600); w5.Step(1 / 60f); rc5.Tick(1 / 60f); }
            }
            rc5.Grab(fa5, wrist, null);
            if (laid) rc5.Slack(1.6f);   // laid on the breast: the arm stiffening holds where it is laid (let go aside, it stays limp and falls)
            settleSteps = 0; while (!rc5.Settled && settleSteps < 600) { w5.Step(1 / 60f); rc5.Tick(1 / 60f); settleSteps++; }
            pinnedMoved = 0; for (int i = 0; i < np; i++) if ((free5 & (1u << i)) == 0) pinnedMoved = MathF.Max(pinnedMoved, Vector3.Distance(rc5.PartPos[i], start[i]));
            var hand = Vector3.Transform(wrist, rc5.PartRot[fa5]) + rc5.PartPos[fa5]; handY = hand.Y;
            var chest = rc5.PartPos[ch5]; float off = new Vector2(hand.X - chest.X, hand.Z - chest.Z).Length();
            rc5.End(); return off;
        }
        var chest0 = Vector3.Transform(lp2[ch5], flat5);
        float onOff = LayArm(chest0 + new Vector3(0, 0.36f, 0.05f), out float pin1, out float hy1, out int st1s, true);
        float sideOff = LayArm(chest0 + new Vector3(-0.6f, 0.36f, 0), out float pin2, out float hy2, out int st2s, false);
        Gate.Info($"partial rag  : arm laid over the chest rests {onOff * 100:F1} cm from the chest's middle, the hand {hy1 * 100:F1} cm up (settled in {st1s / 60f:F1} s); let go beside the body it lies {sideOff * 100:F1} cm off, the hand {hy2 * 100:F1} cm up; pinned parts moved {MathF.Max(pin1, pin2) * 1000:F3} mm");
        Gate.Check("partial ragdoll: pinned parts hold, a lifted arm laid on the chest rests there, let go aside it falls aside", pin1 < 1e-4f && pin2 < 1e-4f && onOff < 0.22f && hy1 > 0.2f && sideOff > 0.3f && hy2 < 0.15f && st1s < 600, $"{onOff * 100:F1} cm / {sideOff * 100:F1} cm, pinned {MathF.Max(pin1, pin2) * 1000:F3} mm");
        // [malleus-rites] ties: a body bound — the wrists to the hips, the ankles together — rolled over by a grab at the far
        // shoulder: the ties hold (never longer than the cord), it settles
        var w6 = new DynamicsWorld { Statics = new Level() }; var rc6 = new RagdollController(w6, prof);
        rc6.Begin(lying, lp2, flat5);
        int fl6 = def.IndexOf("forearm_l"), fr6 = def.IndexOf("forearm_r"), hp6 = def.IndexOf("hips"), sl6 = def.IndexOf("shin_l"), sr6 = def.IndexOf("shin_r"), ul6 = def.IndexOf("upperarm_l");
        Vector3 wristA = new(0, -0.28f, 0.02f), ankle = new(0, -0.41f, 0);
        Vector3 Wp(int part, Vector3 a) => Vector3.Transform(a, rc6.PartRot[part]) + rc6.PartPos[part];
        float tl1 = Vector3.Distance(Wp(fl6, wristA), rc6.PartPos[hp6]) + 0.02f, tl2 = Vector3.Distance(Wp(fr6, wristA), rc6.PartPos[hp6]) + 0.02f, tl3 = Vector3.Distance(Wp(sl6, ankle), Wp(sr6, ankle)) + 0.02f;
        rc6.Tie(fl6, wristA, hp6, Vector3.Zero, tl1); rc6.Tie(fr6, wristA, hp6, Vector3.Zero, tl2); rc6.Tie(sl6, ankle, sr6, ankle, tl3);
        var sh0 = rc6.PartPos[ul6]; float over = 0; int st6 = 0;
        for (int s6 = 0; s6 < 120; s6++)
        {   // the far shoulder up and over the body's axis (a roll)
            float a = MathF.PI * MathF.Min(1, s6 / 90f);
            rc6.Grab(ul6, Vector3.Zero, new Vector3(sh0.X * MathF.Cos(a), 0.14f + MathF.Abs(sh0.X) * MathF.Sin(a) + 0.1f, sh0.Z), 6, 1, 1500);
            w6.Step(1 / 60f); rc6.Tick(1 / 60f);
            over = MathF.Max(over, MathF.Max(Vector3.Distance(Wp(fl6, wristA), rc6.PartPos[hp6]) - tl1, MathF.Max(Vector3.Distance(Wp(fr6, wristA), rc6.PartPos[hp6]) - tl2, Vector3.Distance(Wp(sl6, ankle), Wp(sr6, ankle)) - tl3)));
        }
        rc6.Grab(ul6, Vector3.Zero, null);
        while (!rc6.Settled && st6 < 900) { w6.Step(1 / 60f); rc6.Tick(1 / 60f); st6++; }
        bool down6 = !rc6.FaceUp(def.IndexOf("chest"), Vector3.UnitZ); int ties6 = rc6.Ties; rc6.End();
        Gate.Info($"ties        : bound (wrists to the hips, ankles together) and rolled by the far shoulder: the cords never more than {over * 1000:F1} mm past their length, {ties6} ties, face {(down6 ? "down" : "up")}, settled in {st6 / 60f:F1} s");
        Gate.Check("ties hold a bound body as it is turned over", over < 0.012f && ties6 == 3 && st6 < 900, $"{over * 1000:F1} mm, face {(down6 ? "down" : "up")}");
        // [malleus-rites] MovePart: the trunk pinned and carried over about the body's length (half a turn in 1.5 s), the head and
        // limbs free; let go, the body lies face down along where it lay
        var w7 = new DynamicsWorld { Statics = new Level() }; var rc7 = new RagdollController(w7, prof);
        rc7.Begin(lying, lp2, flat5);
        int[] trunk7 = { def.IndexOf("hips"), def.IndexOf("spine"), def.IndexOf("chest") }; uint tm = 0; foreach (int t in trunk7) tm |= 1u << t; rc7.Pin(tm);
        var p0 = trunk7.Select(t => rc7.PartPos[t]).ToArray(); var q0 = trunk7.Select(t => rc7.PartRot[t]).ToArray();
        var axis7 = new Vector3(0, 0.14f, 0); var len7 = Vector3.Normalize(rc7.PartPos[def.IndexOf("head")] - rc7.PartPos[def.IndexOf("hips")] with { Y = 0 });
        float lag = 0;
        for (int s7 = 0; s7 < 90; s7++)
        {
            var rot7 = Quaternion.CreateFromAxisAngle(len7, MathF.PI * (s7 + 1) / 90f);
            for (int k = 0; k < 3; k++) rc7.MovePart(trunk7[k], axis7 + Vector3.Transform(p0[k] - axis7, rot7) + new Vector3(0, 0.12f * MathF.Sin(MathF.PI * (s7 + 1) / 90f), 0), Quaternion.Normalize(rot7 * q0[k]), 1 / 60f);
            w7.Step(1 / 60f); rc7.Tick(1 / 60f);
            for (int k = 0; k < 3; k++) lag = MathF.Max(lag, Vector3.Distance(rc7.PartPos[trunk7[k]], axis7 + Vector3.Transform(p0[k] - axis7, rot7) + new Vector3(0, 0.12f * MathF.Sin(MathF.PI * (s7 + 1) / 90f), 0)));
        }
        rc7.Pin(0); int st7 = 0; while (!rc7.Settled && st7 < 900) { w7.Step(1 / 60f); rc7.Tick(1 / 60f); st7++; }
        bool down7 = !rc7.FaceUp(def.IndexOf("chest"), Vector3.UnitZ); var hd7 = rc7.PartPos[def.IndexOf("head")] - rc7.PartPos[def.IndexOf("hips")]; float yawOff = MathF.Acos(Math.Clamp(Vector3.Dot(Vector3.Normalize(hd7 with { Y = 0 }), len7), -1, 1)) * 180 / MathF.PI; rc7.End();
        Gate.Info($"move part   : the trunk carried half a turn about the body's length: it kept to the hands {lag * 1000:F1} mm, let go it lies face {(down7 ? "down" : "up")}, {yawOff:F0}° off its length, settled in {st7 / 60f:F1} s");
        Gate.Check("a pinned trunk carried over by MovePart turns the body face down along its length", lag < 0.02f && down7 && yawOff < 25 && st7 < 900, $"{lag * 1000:F1} mm, face {(down7 ? "down" : "up")}, {yawOff:F0}°");
        // [malleus-rites] start overlaps that come apart collide again (RagdollController.CollideApart): lying at rest, the right
        // forearm overlaps the hips' capsule (ignored from the start). Lifted off, carried over the belly and set down on it, it
        // rests on the hips; without CollideApart the pair stays ignored and the forearm sinks into them.
        float SetOnBelly(bool apart, out int pairsLeft, out int settleSteps)
        {
            var w8 = new DynamicsWorld { Statics = new Level() }; var rc8 = new RagdollController(w8, prof) { CollideApart = apart };
            rc8.Begin(lying, lp2, flat5);
            int fa8 = def.IndexOf("forearm_r"), hp8 = def.IndexOf("hips"); uint free8 = (1u << def.IndexOf("upperarm_r")) | (1u << fa8);
            rc8.Pin(~free8 & ((1u << np) - 1)); rc8.Slack(0.15f);
            var wrist = new Vector3(0, -0.28f, 0.02f); Vector3 Wr() => Vector3.Transform(wrist, rc8.PartRot[fa8]) + rc8.PartPos[fa8];
            var hips8 = rc8.PartPos[hp8]; var over8 = hips8 + new Vector3(0.0f, 0.34f, 0); var onto8 = hips8 + new Vector3(0.0f, 0.12f + 0.045f + 0.01f, 0);
            var w0 = Wr();
            for (int s8 = 0; s8 < 150; s8++)
            {   // up off the ground, then over the belly
                float k = MathF.Min(1, (s8 - 40) / 90f);
                var tgt = s8 < 40 ? w0 with { Y = 0.5f } : Vector3.Lerp(w0 with { Y = 0.5f }, over8, k);
                rc8.Grab(fa8, wrist, tgt, 6, 1, 600); w8.Step(1 / 60f); rc8.Tick(1 / 60f);
            }
            var from8 = Wr();
            for (int s8 = 0; s8 < 27; s8++) { float k = (s8 + 1) / 27f; rc8.Grab(fa8, wrist, Vector3.Lerp(from8, onto8, k * k * (3 - 2 * k)), 6, 1, 600); w8.Step(1 / 60f); rc8.Tick(1 / 60f); }
            rc8.Grab(fa8, wrist, null); rc8.Slack(1.6f);
            settleSteps = 0; while (!rc8.Settled && settleSteps < 600) { w8.Step(1 / 60f); rc8.Tick(1 / 60f); settleSteps++; }
            pairsLeft = (int)System.Numerics.BitOperations.PopCount(rc8.Bodies!.StartOverlapsOf(fa8));
            float h = Wr().Y - hips8.Y; rc8.End(); return h;
        }
        int start8; { var w9 = new DynamicsWorld { Statics = new Level() }; var rc9 = new RagdollController(w9, prof); rc9.Begin(lying, lp2, flat5); start8 = (int)System.Numerics.BitOperations.PopCount(rc9.Bodies!.StartOverlapsOf(def.IndexOf("forearm_r"))); rc9.End(); }
        float hOn = SetOnBelly(true, out int left8, out int st8), hOff = SetOnBelly(false, out int leftOff, out _);
        Gate.Info($"collide apart: the right forearm overlapped {start8} part(s) where it lay; lifted and set on the belly it rests with the wrist {hOn * 100:F1} cm over the hips' axis ({left8} pairs still ignored, settled in {st8 / 60f:F1} s); with the overlaps ignored for good it sinks to {hOff * 100:F1} cm ({leftOff} ignored)");
        Gate.Check("start overlaps collide once apart: an arm lifted off the hips and set on the belly rests on it", start8 > 0 && left8 == 0 && hOn > 0.13f && hOn > hOff + 0.03f && st8 < 600, $"{hOn * 100:F1} cm over the hips (ignored for good: {hOff * 100:F1} cm)");
    }
}
// ─────────────────────────────── thin parts: a bird dropped in folded poses ───────────────────────────────
{
    // [malleus-physics] an 11-part goose (7 mm shins, 1:370 masses) dropped 2.5 m onto the ground from folded poses (as a
    // sitting or pecking bird dies) with a tumble: a thin limb's spin about its own axis once fed the solver until the body
    // flew apart (the inertia floor, RagdollDef.MinInertiaRatio, stops it). 10 drops: none blows up, every one settles.
    var along = ShapeDef.FromTo(Vector3.UnitX, Vector3.UnitY);
    var bp = new List<RagdollPart>();
    int AddB(string nm, int parent, Vector3 a, Vector3 b, float rad, bool hinge, float swing)
    {
        var le = b - a; float len = le.Length(); var la = Vector3.Zero;
        if (len > rad * 2.2f) { var u = le / len; la += u * rad * 0.8f; le -= u * rad * 0.8f; }
        var sh = ShapeDef.CapsuleBetween(la, le, rad, 1000); sh.Friction = 0.8f; float m = sh.Volume * 950;
        bp.Add(new RagdollPart { Name = nm, Parent = parent, RestPos = a, Shape = sh, Mass = m, Joint = hinge ? JointKind.Hinge : JointKind.Ball, JointFrame = hinge ? Quaternion.Identity : along,
            SwingY = swing, SwingZ = swing * 0.7f, TwistMin = -0.3f, TwistMax = 0.3f, Lower = -1.9f, Upper = 1.9f, Friction = 0.15f * m });
        return bp.Count - 1;
    }
    int bBody = AddB("body", -1, new(0, 0.35f, -0.15f), new(0, 0.35f, 0.18f), 0.09f, false, 0);
    int bNeck = AddB("neck", bBody, new(0, 0.40f, 0.17f), new(0, 0.62f, 0.22f), 0.027f, false, 0.9f);
    AddB("head", bNeck, new(0, 0.62f, 0.22f), new(0, 0.66f, 0.32f), 0.0315f, false, 0.6f);
    foreach (float sd in new[] { 1f, -1f }) { int w0 = AddB("wing0", bBody, new(sd * 0.08f, 0.42f, 0.08f), new(sd * 0.1f, 0.42f, -0.08f), 0.0144f, false, 1.1f); AddB("wing1", w0, new(sd * 0.1f, 0.42f, -0.08f), new(sd * 0.1f, 0.41f, -0.28f), 0.0108f, true, 0); }
    foreach (float sd in new[] { 1f, -1f }) { int g0 = AddB("leg0", bBody, new(sd * 0.05f, 0.3f, 0), new(sd * 0.05f, 0.15f, 0.01f), 0.0108f, false, 0.8f); AddB("leg1", g0, new(sd * 0.05f, 0.15f, 0.01f), new(sd * 0.05f, 0.02f, 0), 0.0072f, true, 0); }
    for (int i = 3; i < bp.Count; i++) { bp[i].Ignore |= 1u; bp[0].Ignore |= 1u << i; }
    var bird = new RagdollDef { Parts = bp.ToArray() };
    int nb = bp.Count, blown = 0, settled = 0; float worstW = 0, worstSettle = 0;
    var rngB = new Random(11);
    for (int trial = 0; trial < 10; trial++)
    {
        float R() => (float)rngB.NextDouble();
        float bend = trial * 0.33f;
        var wB = new DynamicsWorld { Statics = new Level(), Substeps = 4 };
        var pos = new Vector3[nb]; var rot = new Quaternion[nb]; var vel = new Vector3[nb]; var av = new Vector3[nb];
        var v0 = new Vector3(R() * 4 - 2, 1.2f + R(), R() * 4 - 2); var spin = new Vector3((3 + R() * 3) * 0.5f, 0, (3 + R() * 3) * 0.25f);
        for (int i = 0; i < nb; i++)
        {
            int pa = bp[i].Parent;
            if (pa < 0) { rot[i] = Quaternion.Identity; pos[i] = bp[i].RestPos; continue; }
            rot[i] = rot[pa] * Quaternion.CreateFromAxisAngle(Vector3.UnitX, bend * (i % 2 == 0 ? 1 : -1));
            pos[i] = pos[pa] + Vector3.Transform(bp[i].RestPos - bp[pa].RestPos, rot[pa]);
        }
        for (int i = 0; i < nb; i++) { pos[i] += new Vector3(0, 2.5f, 0); vel[i] = v0 + Vector3.Cross(spin, pos[i] - pos[0]); av[i] = spin; }
        var rb = new Ragdoll(wB, bird, 1, pos, rot, vel, av);
        bool bad = false; float at = -1;
        for (int f = 0; f < 60 * 14 && !bad; f++)
        {
            wB.Step(1 / 60f); rb.Tick(1 / 60f, 0.12f);
            for (int i = 0; i < nb; i++) { ref var bb = ref wB.Body(rb.Bodies[i]); float wl = bb.AngularVelocity.Length(); if (!float.IsFinite(wl) || wl > 400 || bb.Position.Y > 6) bad = true; else worstW = MathF.Max(worstW, wl); }
            if (at < 0 && rb.StillTime > 0.8f) at = f / 60f;
        }
        if (bad) blown++; if (at >= 0) { settled++; worstSettle = MathF.Max(worstSettle, at); }
    }
    Gate.Info($"thin parts   : a goose dropped 10× from folded poses: {blown} blew up, {settled}/10 settled (slowest {worstSettle:F1} s), fastest spin {worstW:F0} rad/s");
    Gate.Check("thin parts never blow up and settle", blown == 0 && settled == 10, $"{blown} blew up, {settled}/10 settled");
}
// ─────────────────────────────── runaway: bounded work ───────────────────────────────
{
    // [malleus-physics] what the game once hit (a goose's part flung: 36 M static pieces tested, a 20.8 s step): a 14-part
    // ragdoll among 3 300 posts (a cluttered village), one forearm given 900 m/s and 30 000 rad/s every step for half a
    // second (a solver gone wild), and a box thrown off to 10⁶ m. The step's work stays bounded (swept boxes by the clamped
    // speeds, ≤ 48 static pieces per body), the part is put back at rest, the controller ends the ragdoll in its last sane
    // pose, the far box is put to sleep.
    var def = Human.Def(); int np = def.Parts.Length;
    var parents = new int[np]; var rest = new Vector3[np];
    for (int i = 0; i < np; i++) { parents[i] = def.Parts[i].Parent; rest[i] = def.Parts[i].RestPos; }
    var prof = new RagdollProfile(new RagdollSkeleton(parents, rest), def, Enumerable.Range(0, np).ToArray());
    var lv = new Level();
    for (int x = -40; x <= 40; x++) for (int z = -40; z <= 40; z++) if (((x + z) & 1) == 0) lv.Boxes.Add(new StaticShape { Kind = StaticKind.Box, Center = new Vector3(x * 1.25f, 0.5f, z * 1.25f), Half = new Vector3(0.08f, 0.5f, 0.08f), Rotation = Quaternion.Identity, Friction = 0.7f });
    var w = new DynamicsWorld { Statics = lv };
    var rc = new RagdollController(w, prof);
    var mq = new Quaternion[np]; var mp = new Vector3[np]; var local = new Quaternion[np]; for (int i = 0; i < np; i++) local[i] = Quaternion.Identity;
    prof.Skeleton.Fk(local, rest[0], mq, mp);
    rc.Begin(mq, mp, Matrix4x4.CreateTranslation(0.6f, 0.3f, 0.6f));
    int arm = def.IndexOf("forearm_r");
    var far = w.CreateBody(BodyDesc.Dynamic(ShapeDef.Box(new Vector3(0.2f)), new Vector3(1e6f, 5, 0)) with { LinearVelocity = new Vector3(1e4f, 0, 0) });
    // (the box a flung part would have swept without the bounds, and how many posts it holds)
    var huge = new StaticSink(); lv.Query(new Vector3(-15, -15, -15), new Vector3(15, 15, 15), huge);
    double maxMs = 0, sumMs = 0; int maxStatic = 0, wildAt = -1, nMs = 0; bool finite = true;
    var warm = Stopwatch.StartNew();
    for (int f = 0; f < 90; f++)
    {
        if (f < 30 && rc.Active) { ref var a = ref w.Body(rc.Bodies!.Bodies[arm]); a.LinearVelocity = new Vector3(900, 400, -700); a.AngularVelocity = new Vector3(3e4f, 1e4f, 2e4f); }
        long t0 = Stopwatch.GetTimestamp();
        if (rc.Active) { w.Step(1 / 60f); rc.Tick(1 / 60f); } else w.Step(1 / 60f);
        double ms = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        if (f > 2) { maxMs = Math.Max(maxMs, ms); sumMs += ms; nMs++; }
        maxStatic = Math.Max(maxStatic, w.Stats.StaticCandidates);
        if (rc.Active) { for (int i = 0; i < np; i++) { ref var b = ref w.Body(rc.Bodies!.Bodies[i]); finite &= float.IsFinite(b.Position.X + b.Position.Y + b.Position.Z); } if (rc.Settled && wildAt < 0) { wildAt = f; rc.End(); } }
    }
    ref var fb = ref w.Body(far);
    double load = double.TryParse(Load().Trim('{', '}', ' ').Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var ld) ? ld : 0;
    Gate.Info($"runaway      : a flung forearm among {lv.Boxes.Count} posts (a 30 m swept box would hold {huge.Count}): static pieces per step ≤ {maxStatic} (cap {w.MaxStaticPerBody}/body, {w.Stats.StaticOverflow} left out), steps {sumMs / Math.Max(1, nMs):F3} ms on average, worst {maxMs:F3} ms at load {load:F0}; put back {w.Stats.Recovered}, the ragdoll ended wild at step {wildAt} (unstable {RagdollController.Unstables}); the far box asleep {!fb.Awake}");
    // (the bound is the work — pieces per step — and the average step; one step's wall time on a shared machine can be a preemption)
    Gate.Check("a runaway body costs a bounded step", finite && maxStatic <= w.MaxStaticPerBody * (np + 1) && (sumMs / Math.Max(1, nMs) < 2 || load > 10) && w.Stats.Recovered > 0 && wildAt >= 0 && !fb.Awake, $"{maxStatic} pieces, {sumMs / Math.Max(1, nMs):F2} ms/step, wild at {wildAt}, far asleep {!fb.Awake}");
}
// ─────────────────────────────── navmesh from a grid (NavMeshBuilder.FromGrid + components) ───────────────────────────────
{
    // a 300 × 300 grid of 0.5 m cells: a wall across with one 2 m door, a sealed room, scattered posts
    int n = 300; var free = new bool[n * n]; for (int i = 0; i < free.Length; i++) free[i] = true;
    for (int z = 0; z < n; z++) if (z < 140 || z > 144) free[z * n + 150] = free[z * n + 151] = false;
    for (int x = 30; x <= 70; x++) { free[30 * n + x] = free[70 * n + x] = false; } for (int z = 30; z <= 70; z++) { free[z * n + 30] = free[z * n + 70] = false; }
    var rng = new Random(3); for (int k = 0; k < 120; k++) { int x = rng.Next(80, 290), z = rng.Next(5, 295); if (x is 150 or 151) continue; free[z * n + x] = false; }
    var sw = Stopwatch.StartNew(); var mesh = BdvEngine.NavMeshBuilder.FromGrid(free, n, n, Vector3.Zero, 0.5f); double buildMs = sw.Elapsed.TotalMilliseconds;
    var pts = new List<Vector3>();
    mesh.FindPath(new Vector3(100, 0, 20), new Vector3(40, 0, 120), pts);   // (JIT)
    sw.Restart(); bool ok = mesh.FindPath(new Vector3(100, 0, 20), new Vector3(40, 0, 120), pts); double pathMs = sw.Elapsed.TotalMilliseconds; int npts = pts.Count;
    bool through = true;
    for (int i = 0; i + 1 < pts.Count; i++)
        for (int k = 0; k <= 40; k++)
        {
            // (a point on a blocked cell's edge only touches it: count it inside past 1 cm)
            var q = Vector3.Lerp(pts[i], pts[i + 1], k / 40f); float fx = q.X / 0.5f, fz = q.Z / 0.5f; int ci = (int)fx, cj = (int)fz;
            float ex = MathF.Min(fx - ci, ci + 1 - fx) * 0.5f, ez = MathF.Min(fz - cj, cj + 1 - fz) * 0.5f;
            if (ex > 0.01f && ez > 0.01f && ci >= 0 && cj >= 0 && ci < n && cj < n && !free[cj * n + ci]) through = false;
        }
    bool door = false; for (int i = 0; i + 1 < pts.Count; i++) if ((pts[i].X - 75.5f) * (pts[i + 1].X - 75.5f) <= 0) { float t = (75.5f - pts[i].X) / (pts[i + 1].X - pts[i].X + 1e-6f); float zc = pts[i].Z + (pts[i + 1].Z - pts[i].Z) * t; door = zc > 70 && zc < 72.5f; }
    sw.Restart(); bool sealedPath = mesh.FindPath(new Vector3(100, 0, 20), new Vector3(25, 0, 25), pts); double refuseMs = sw.Elapsed.TotalMilliseconds;
    Gate.Info($"navgrid      : {n * n:N0} cells → {mesh.Polys.Count} rectangles, {mesh.Components} components, built in {buildMs:F1} ms; a path through the wall's door {pathMs:F3} ms ({npts} pts, by the door {door}); the sealed room refused in {refuseMs:F3} ms");
    Gate.Check("navmesh from a grid: routes, never through a blocked cell, refuses the unreachable at once", ok && through && door && !sealedPath && mesh.Polys.Count < n * n / 20 && refuseMs < 0.5, $"{mesh.Polys.Count} polys, through {through}, sealed {sealedPath}");
}
// ─────────────────────────────── perf + allocation ───────────────────────────────
(double Ms, double MsCollide, double MsSolve, long Bytes, int Islands, bool Par) Perf(bool parallel, bool force = false)
{
    var lv = new Level(); var w = new DynamicsWorld { Statics = lv, Parallel = parallel, ForceParallel = force };
    var def = Human.Def(); int n = def.Parts.Length;
    var rds = new List<Ragdoll>();
    var pos = new Vector3[n]; var rot = new Quaternion[n]; var vel = new Vector3[n]; var av = new Vector3[n];
    for (int r = 0; r < 24; r++)
    {
        var at = new Vector3((r % 6) * 1.6f, 1.2f + (r / 6) * 0.4f, (r / 6) * 1.6f); var face = Quaternion.CreateFromAxisAngle(Vector3.UnitY, r * 0.7f);
        for (int i = 0; i < n; i++) { pos[i] = at + Vector3.Transform(def.Parts[i].RestPos - new Vector3(0, 0.98f, 0), face); rot[i] = face; vel[i] = new Vector3(0.5f, 0, 0.8f); }
        rds.Add(new Ragdoll(w, def, 1, pos, rot, vel, av));
    }
    for (int s = 0; s < 120; s++) w.Step(1 / 60f);   // warm (JIT tiers, buffers)
    long t0 = GC.GetAllocatedBytesForCurrentThread();
    long b0 = GC.GetTotalAllocatedBytes(true);
    double sum = 0, sc = 0, ss = 0; int islands = 0;
    for (int s = 0; s < 60; s++) { w.Step(1 / 60f); sum += w.Stats.StepMs; sc += w.Stats.CollideMs; ss += w.Stats.SolveMs; islands = Math.Max(islands, w.Stats.Islands); }
    long b1 = GC.GetTotalAllocatedBytes(true); long t1 = GC.GetAllocatedBytesForCurrentThread();
    Gate.Info($"              ({(parallel ? "parallel" : "serial")}: this thread {(t1 - t0) / 60} B/step, all threads {(b1 - b0) / 60} B/step)");
    return (sum / 60, sc / 60, ss / 60, (t1 - t0) / 60, islands, w.Stats.ParallelSolve);
}
{

    Perf(false); Perf(true);   // warm both paths
    var ser = Perf(false); var par = Perf(true); var ser2 = Perf(false); var par2 = Perf(true);
    if (ser2.Ms < ser.Ms) ser = ser2; if (par2.Ms < par.Ms) par = par2;
    double sMs = ser.Ms, pMs = par.Ms;
    Gate.Info($"perf        : 24 ragdolls (336 bodies, 312 joints) falling onto a plane, {ser.Islands} islands, machine load {Load()}");
    Gate.Info($"              serial   {sMs:F3} ms/step (collide {ser.MsCollide:F3}, solve {ser.MsSolve:F3})");
    Gate.Info($"              parallel {pMs:F3} ms/step (collide {par.MsCollide:F3}, solve {par.MsSolve:F3}; islands on workers this run: {par.Par})");
    var fp = Perf(true, true); var fp2 = Perf(true, true); if (fp2.Ms < fp.Ms) fp = fp2;
    Gate.Info($"              forced workers {fp.Ms:F3} ms/step (collide {fp.MsCollide:F3}, solve {fp.MsSolve:F3}) — the auto sites keep what pays");
    Gate.Info($"              allocation: serial {ser.Bytes} B/step, parallel {par.Bytes} B/step, forced workers {fp.Bytes} B/step");
    Gate.Check("allocation-free steps", ser.Bytes == 0 && par.Bytes == 0 && fp.Bytes == 0, $"{ser.Bytes} / {par.Bytes} / {fp.Bytes} B per step");
    double load1 = double.TryParse(Load().Trim('{', '}', ' ').Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var l1) ? l1 : 0;
    // (a shared machine: the time limit is judged only when the machine is not swamped — load ≤ 10 on 10 cores)
    Gate.Check("24 ragdolls under 4 ms/step", Math.Min(sMs, pMs) < 4 || load1 > 10, $"{Math.Min(sMs, pMs):F3} ms at load {load1:F0}{(load1 > 10 ? " (too loaded to judge: not counted)" : "")}");
}
return Gate.Report("DYNAMICS PASS", "DYNAMICS FAIL");

static string Load()
{
    try { var p = Process.Start(new ProcessStartInfo("/usr/sbin/sysctl", "-n vm.loadavg") { RedirectStandardOutput = true }); var o = p!.StandardOutput.ReadToEnd().Trim(); p.WaitForExit(); return o; } catch { return "?"; }
}
static bool Ok(DynamicsWorld w, IEnumerable<BodyId> ids)
{
    foreach (var b in ids) { var p = w.Body(b).Position; if (!float.IsFinite(p.X) || !float.IsFinite(p.Y) || !float.IsFinite(p.Z)) return false; }
    return true;
}

/// <summary>A test level: a ground plane (optionally sloped along x), boxes, water.</summary>
sealed class Level : IStaticWorld
{
    public readonly List<StaticShape> Boxes = new();
    public float Slope; public float WaterY = float.NaN;
    public void Query(Vector3 min, Vector3 max, StaticSink sink)
    {
        foreach (var b in Boxes)
        {
            float r = b.Half.Length();
            if (b.Center.X + r < min.X || b.Center.X - r > max.X || b.Center.Y + r < min.Y || b.Center.Y - r > max.Y || b.Center.Z + r < min.Z || b.Center.Z - r > max.Z) continue;
            sink.Add(b);
        }
    }
    public bool Ground(float x, float z, out float h, out Vector3 n)
    {
        h = x * Slope; n = Vector3.Normalize(new Vector3(-Slope, 1, 0)); return true;
    }
    public float Water(float x, float z) => WaterY;
}

/// <summary>A human ragdoll like the game's (14 parts, adult proportions, model frame +Y up, +Z forward, +X left).</summary>
static class Human
{
    public static RagdollDef Def()
    {
        var parts = new List<RagdollPart>();
        int Add(string name, int parent, Vector3 pivot, ShapeDef sh, float mass, JointKind jk = JointKind.Ball, Quaternion? frame = null, float sy = 0.4f, float sz = 0.4f, float t0 = -0.3f, float t1 = 0.3f, float lo = 0, float hi = 0, Quaternion? cone = null)
        {
            parts.Add(new RagdollPart { Name = name, Parent = parent, RestPos = pivot, Shape = sh, Mass = mass, Joint = jk, JointFrame = frame ?? Quaternion.Identity, ConeOffset = cone ?? Quaternion.Identity, SwingY = sy, SwingZ = sz, TwistMin = t0, TwistMax = t1, Lower = lo, Upper = hi, Friction = 2 });
            return parts.Count - 1;
        }
        var up = ShapeDef.FromTo(Vector3.UnitX, Vector3.UnitY); var down = ShapeDef.FromTo(Vector3.UnitX, -Vector3.UnitY);
        var hingeX = Quaternion.Identity;
        int hips = Add("hips", -1, new Vector3(0, 0.98f, 0), Cap(new(-0.09f, 0, 0), new(0.09f, 0, 0), 0.12f), 11);
        int spine = Add("spine", hips, new Vector3(0, 1.08f, 0), Cap(new(-0.08f, 0.1f, 0), new(0.08f, 0.1f, 0), 0.115f), 9, frame: up, sy: 0.35f, sz: 0.3f, t0: -0.25f, t1: 0.25f);
        int chest = Add("chest", spine, new Vector3(0, 1.30f, 0), Cap(new(-0.1f, 0.12f, 0), new(0.1f, 0.12f, 0), 0.13f), 15, frame: up, sy: 0.3f, sz: 0.3f, t0: -0.25f, t1: 0.25f);
        int head = Add("head", chest, new Vector3(0, 1.54f, 0), ShapeDef.Sphere(0.11f) with { LocalPos = new Vector3(0, 0.16f, 0.01f) }, 6, frame: up, sy: 0.6f, sz: 0.5f, t0: -0.8f, t1: 0.8f);
        int[] side = new int[2];
        for (int s = 0; s < 2; s++)
        {
            float x = s == 0 ? 0.19f : -0.19f; string n = s == 0 ? "_l" : "_r";
            int ua = Add("upperarm" + n, chest, new Vector3(x, 1.48f, 0), Cap(Vector3.Zero, new(0, -0.27f, 0), 0.05f), 2.5f, frame: down, sy: 1.3f, sz: 1.3f, t0: -1f, t1: 1f, cone: Quaternion.CreateFromAxisAngle(Vector3.UnitZ, (s == 0 ? 1 : -1) * 0.5f));
            Add("forearm" + n, ua, new Vector3(x, 1.19f, 0), Cap(Vector3.Zero, new(0, -0.3f, 0.02f), 0.045f), 2.0f, JointKind.Hinge, hingeX, lo: -2.5f, hi: 0);
            int th = Add("thigh" + n, hips, new Vector3(x * 0.53f, 0.92f, 0), Cap(Vector3.Zero, new(0, -0.42f, 0), 0.075f), 9, frame: down, sy: 1.0f, sz: 0.6f, t0: -0.4f, t1: 0.4f, cone: Quaternion.CreateFromAxisAngle(Vector3.UnitX, -0.6f));
            int sh = Add("shin" + n, th, new Vector3(x * 0.53f, 0.48f, 0), Cap(Vector3.Zero, new(0, -0.41f, 0), 0.055f), 4, JointKind.Hinge, hingeX, lo: 0, hi: 2.5f);
            Add("foot" + n, sh, new Vector3(x * 0.53f, 0.05f, 0), ShapeDef.Box(new Vector3(0.045f, 0.035f, 0.12f)) with { LocalPos = new Vector3(0, -0.01f, 0.06f) }, 1.2f, frame: down, sy: 0.4f, sz: 0.3f, t0: -0.2f, t1: 0.2f);
            side[s] = th;
        }
        // the chest's arms and the hips' thighs overlap their neighbours' shapes: no collision between them
        var def = new RagdollDef { Parts = parts.ToArray() };
        void Ignore(string a, string b) { int ia = def.IndexOf(a), ib = def.IndexOf(b); def.Parts[ia].Ignore |= 1u << ib; def.Parts[ib].Ignore |= 1u << ia; }
        Ignore("spine", "upperarm_l"); Ignore("spine", "upperarm_r"); Ignore("thigh_l", "thigh_r"); Ignore("spine", "thigh_l"); Ignore("spine", "thigh_r"); Ignore("head", "upperarm_l"); Ignore("head", "upperarm_r");
        return def;
    }
    static ShapeDef Cap(Vector3 a, Vector3 b, float r) => ShapeDef.CapsuleBetween(a, b, r, 985);
}
