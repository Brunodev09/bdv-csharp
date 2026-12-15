#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// IK on top of animation, and IK on a creature with no animation at all.
//
//   dotnet run sketches/ik_demo.cs
//   dotnet run sketches/ik_demo.cs -- --shot shots/ik.png --frames 60 --size 1600x900
//   dotnet run sketches/ik_demo.cs -- --selftest --shot /tmp/ik.png --frames 60     (gate mode)
//
//   left    a humanoid idling with one foot on a 28 cm block: FootPlanting drops the hips so the
//           other foot reaches the floor, and tilts nothing (the blocks are flat)
//   middle  a humanoid WALKING up and down a staircase of blocks: the walk clip is untouched, the
//           planter adds the step height under each foot and lowers the hips on the way down
//   right   a humanoid reaching for two moving targets (TwoBoneIK with elbow poles) while its
//           neck and head track the right one (LookAtIK, 70 degree limit)
//   back    a four-legged creature built from plain SimObjects — no Animator, no clips — whose
//           legs are solved every frame with IK.TwoBone and step when they fall behind
using BdvEngine;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

bool selftest = Environment.GetCommandLineArgs().Contains("--selftest");

Animator stander = null!, walker = null!, reacher = null!;
FootPlanting standFeet = null!, walkFeet = null!;
TwoBoneIK reachR = null!, reachL = null!;
SimObject targetR = null!, targetL = null!;
Crab crab = null!;
double clock = 0;
int frame = 0;
float walkerY = 0f;

// staircase heights along X for the walking lane (z = 0), 0.5 m per step
float[] stairs = { 0f, 0.08f, 0.16f, 0.24f, 0.32f, 0.24f, 0.16f, 0.08f, 0f };
const float StairX0 = -2.25f, StairW = 0.5f;

Sketch.Run(
    setup: w =>
    {
        w.Camera.Perspective(fovDegrees: 45);
        w.Camera.AddControls(new OrbitControls(target: new Vector3(0.2f, 0.75f, -0.7f), distance: 8.6f, yaw: 0.28f, pitch: 0.32f));
        w.Environment.Sky = new Vector3(0.52f, 0.60f, 0.72f);
        w.Environment.Ambient = new Vector3(0.36f, 0.36f, 0.42f);
        w.Environment.Shadows.Distance = 12f;
        w.Add(new DirectionalLight(new Vector3(-0.5f, -1f, -0.3f)));
        w.Add(GridHelper.Create(20, 20));

        string floorMat = Materials.Standard("ik_floor", new Color(104, 112, 100));
        string blockMat = Materials.Standard("ik_block", new Color(150, 140, 126));
        string stairMat = Materials.Standard("ik_stair", new Color(126, 132, 150));
        string skin = Materials.Standard("ik_skin", new Color(222, 196, 168));
        string cloth = Materials.Standard("ik_cloth", new Color(70, 96, 150));
        string targetMat = Materials.Unlit(new Color(255, 190, 60));
        string targetMat2 = Materials.Unlit(new Color(90, 220, 255));

        // floor with a collider (the planters probe colliders, not meshes)
        Block(w, floorMat, new Vector3(0, -0.05f, 0), new Vector3(30, 0.1f, 30));

        // ── left: one foot up on a block ──
        Block(w, blockMat, new Vector3(-3.86f, 0.14f, 0f), new Vector3(0.2f, 0.28f, 0.6f));
        stander = Humanoid.Spawn(w, new Vector3(-4.0f, 0.28f, 0f), skin, cloth, "stander");
        stander.Play("Idle");
        standFeet = Planter(stander);

        // ── middle: walking over stairs ──
        for (int i = 0; i < stairs.Length; i++)
            if (stairs[i] > 0f)
                Block(w, stairMat, new Vector3(StairX0 + (i + 0.5f) * StairW, stairs[i] * 0.5f, 0f), new Vector3(StairW, stairs[i], 1.2f));
        walker = Humanoid.Spawn(w, new Vector3(StairX0, 0, 0), skin, cloth, "walker");
        walker.Owner.Transform.LookRotation(Vector3.UnitX);
        walker.Play("Walk");
        walkFeet = Planter(walker);

        // ── right: reaching ──
        reacher = Humanoid.Spawn(w, new Vector3(4.0f, 0, 0.2f), skin, cloth, "reacher");
        reacher.Play("Idle");
        reachR = reacher.AddTwoBoneIK(Humanoid.UpperArmR, Humanoid.ForearmR, Humanoid.HandR);
        reachR.PoleLocal = new Vector3(-0.9f, 0.9f, -0.5f);      // right elbow out, down, back
        reachL = reacher.AddTwoBoneIK(Humanoid.UpperArmL, Humanoid.ForearmL, Humanoid.HandL);
        reachL.PoleLocal = new Vector3(0.9f, 0.9f, -0.5f);
        var look = reacher.AddLookAt((Humanoid.Neck, 0.35f), (Humanoid.Head, 1f));
        look.MaxAngle = 70f;
        look.Smoothing = 10f;
        targetR = Marker(w, targetMat, 0.07f);
        targetL = Marker(w, targetMat2, 0.06f);
        look.TargetObject = targetR;
        reachR.TargetObject = targetR;
        reachL.TargetObject = targetL;

        // ── back: a procedural creature, IK only ──
        for (int i = 0; i < 6; i++)
            Block(w, blockMat, new Vector3(-3f + i * 1.3f, 0.06f + 0.05f * (i % 3), -3.2f + 0.25f * (i % 2)),
                  new Vector3(0.7f, 0.12f + 0.1f * (i % 3), 0.7f));
        crab = new Crab(w, new Vector3(-3.5f, 0, -3.2f), Materials.Standard("crab", new Color(170, 80, 60)),
                        Materials.Standard("crab_leg", new Color(120, 60, 50)));
    },
    update: (w, dt) =>
    {
        float fdt = MathF.Min((float)dt, 1f / 20f);
        clock += fdt;
        frame++;
        if (selftest && frame == 45) Report();

        // walker: along +X over the stairs, root height = ground under the root (eased)
        var wr = walker.Owner;
        float x = StairX0 + ((float)clock * 1.15f) % (stairs.Length * StairW + 0.5f);
        float g = Ground(x);
        walkerY += (g - walkerY) * (1f - MathF.Exp(-10f * fdt));
        wr.Transform.Position = new Vector3(x, walkerY, 0f);

        // reacher targets: figure-eights in front of the chest
        float t = (float)clock;
        var basePos = reacher.Owner.Transform.Position;
        // (kept inside the 0.55 m arm reach around each shoulder, so the hands can always arrive)
        targetR.Transform.Position = basePos + new Vector3(-0.30f + 0.08f * MathF.Sin(t * 1.3f), 1.35f + 0.08f * MathF.Sin(t * 2.6f), 0.38f + 0.04f * MathF.Cos(t * 1.3f));
        targetL.Transform.Position = basePos + new Vector3(0.30f + 0.08f * MathF.Cos(t * 0.9f), 1.20f + 0.08f * MathF.Cos(t * 1.8f), 0.30f + 0.06f * MathF.Sin(t * 1.1f));

        crab.Update(fdt);
    },
    title: "ik demo");

float Ground(float x)
{
    int i = (int)MathF.Floor((x - StairX0) / StairW);
    return i >= 0 && i < stairs.Length ? stairs[i] : 0f;
}

static FootPlanting Planter(Animator a)
{
    var feet = a.AddFootPlanting(Humanoid.Hips);
    feet.AddLeg(Humanoid.ThighL, Humanoid.ShinL, Humanoid.FootL);
    feet.AddLeg(Humanoid.ThighR, Humanoid.ShinR, Humanoid.FootR);
    return feet;
}

static SimObject Block(World w, string mat, Vector3 center, Vector3 size)
{
    var h = w.Add(Primitives.Cube()).At(center).Scale(size.X, size.Y, size.Z).Material(mat);
    h.Object.AddComponent(new BoxCollider(Vector3.One));
    return h.Object;
}

static SimObject Marker(World w, string mat, float r)
{
    var h = w.Add(Primitives.Sphere(14, 10)).Scale(r * 2f).Material(mat);
    return h.Object;
}

void Report()
{
    // stander: both feet solved and resting on what is under them
    float err = 0f, gap = 0f;
    foreach (var leg in standFeet.Legs.Concat(walkFeet.Legs))
        err = MathF.Max(err, leg.LastError * 1000f);
    foreach (var leg in standFeet.Legs)
    {
        var p = Rig.WorldPositionOf(leg.Foot!);
        PhysicsWorld.GroundHeight(p + new Vector3(0, 1f, 0), 3f, out float gy, out _);
        gap = MathF.Max(gap, MathF.Abs(p.Y - gy - 0.08f) * 1000f);   // 8 cm = the rig's ankle height
    }
    Console.WriteLine($"[selftest] hips dropped {standFeet.HipOffset * 100f:F1} cm for the low foot");
    Console.WriteLine($"FOOT_ERR_MM={err:F3}");
    Console.WriteLine($"FOOT_GROUND_GAP_MM={gap:F2}");
    Console.WriteLine($"REACH_ERR_MM={MathF.Max(reachR.LastError, reachL.LastError) * 1000f:F3}");
    Console.WriteLine($"CRAB_FOOT_ERR_MM={crab.WorstError * 1000f:F3}");
}

// A four-legged walker assembled from SimObjects: body → hip → knee → foot per leg, rigid
// ellipsoids parented to each segment. No Animator: feet are world-space points that step when
// the body leaves them behind, and IK.TwoBone poses each leg toward its foot every frame.
sealed class Crab
{
    private sealed class Leg
    {
        public SimObject Hip = null!, Knee = null!, Foot = null!;
        public Vector3 RestLocal, Planted, From, To, Outward;
        public float Step = 1f;
    }

    private readonly SimObject _body;
    private readonly Leg[] _legs = new Leg[4];
    private float _bodyY = 0.55f;
    public float WorstError;

    public Crab(World w, Vector3 at, string shellMat, string legMat)
    {
        _body = new SimObject(w.NextId(), "crab");
        _body.Transform.Position = at + new Vector3(0, 0.55f, 0);
        var shell = new SimObject(w.NextId(), "shell");
        shell.Transform.Scale = new Vector3(0.8f, 0.26f, 0.55f);
        shell.AddComponent(new MeshComponent(Primitives.Sphere(18, 12).Mesh, shellMat));
        _body.AddChild(shell);

        int k = 0;
        foreach (var (sx, sz) in new[] { (1f, 1f), (-1f, 1f), (1f, -1f), (-1f, -1f) })
        {
            var leg = new Leg { Outward = Vector3.Normalize(new Vector3(sx * 0.6f, 0, sz)) };
            leg.Hip = new SimObject(w.NextId(), $"hip{k}");
            leg.Hip.Transform.Position = new Vector3(sx * 0.28f, 0f, sz * 0.18f);
            leg.Knee = new SimObject(w.NextId(), $"knee{k}");
            leg.Knee.Transform.Position = leg.Outward * 0.36f + new Vector3(0, 0.18f, 0);
            leg.Foot = new SimObject(w.NextId(), $"foot{k}");
            leg.Foot.Transform.Position = leg.Outward * 0.30f + new Vector3(0, -0.70f, 0);
            _body.AddChild(leg.Hip); leg.Hip.AddChild(leg.Knee); leg.Knee.AddChild(leg.Foot);
            Segment(w, leg.Hip, leg.Knee.Transform.Position, legMat, 0.075f);
            Segment(w, leg.Knee, leg.Foot.Transform.Position, legMat, 0.06f);
            leg.RestLocal = leg.Hip.Transform.Position + leg.Knee.Transform.Position + leg.Foot.Transform.Position;
            _legs[k++] = leg;
        }
        w.Add(_body);
        foreach (var leg in _legs) leg.Planted = leg.To = leg.From = Probe(Vector3.Transform(leg.RestLocal, Rig.WorldMatrixOf(_body)));
    }

    // an ellipsoid from a joint to its child, rigidly parented to the joint
    private static void Segment(World w, SimObject joint, Vector3 toChild, string mat, float thickness)
    {
        var part = new SimObject(w.NextId(), joint.Name + ".part");
        part.Transform.Position = toChild * 0.5f;
        part.Transform.Orientation = IK.FromTo(Vector3.UnitY, toChild);
        part.Transform.UseOrientation = true;
        part.Transform.Scale = new Vector3(thickness, toChild.Length() * 1.05f, thickness);
        part.AddComponent(new MeshComponent(Primitives.Sphere(12, 8).Mesh, mat));
        joint.AddChild(part);
    }

    private static Vector3 Probe(Vector3 p)
        => PhysicsWorld.GroundHeight(new Vector3(p.X, 2f, p.Z), 4f, out float y, out _) ? new Vector3(p.X, y, p.Z) : new Vector3(p.X, 0f, p.Z);

    public void Update(float dt)
    {
        // walk the body along +X and wrap; ride at a fixed height over the feet
        var bp = _body.Transform.Position;
        bp.X += 0.7f * dt;
        if (bp.X > 4f) { bp.X = -3.5f; foreach (var l in _legs) l.Planted = l.From = l.To = Probe(new Vector3(bp.X, 0, bp.Z) + l.RestLocal); }
        float avg = _legs.Average(l => l.Planted.Y);
        _bodyY += (avg + 0.55f - _bodyY) * (1f - MathF.Exp(-6f * dt));
        bp.Y = _bodyY;
        _body.Transform.Position = bp;

        var bodyW = Rig.WorldMatrixOf(_body);
        for (int i = 0; i < 4; i++)
        {
            var leg = _legs[i];
            var home = Probe(Vector3.Transform(leg.RestLocal, bodyW) + new Vector3(0.12f, 0, 0));
            bool partnerStepping = _legs[3 - i].Step < 1f;            // diagonal pairs alternate
            if (leg.Step >= 1f && !partnerStepping && Vector3.Distance(home, leg.Planted) > 0.28f)
            {
                leg.From = leg.Planted;
                leg.To = Probe(home + new Vector3(0.18f, 0, 0));
                leg.Step = 0f;
            }
            if (leg.Step < 1f)
            {
                leg.Step = MathF.Min(1f, leg.Step + dt / 0.22f);
                var p = Vector3.Lerp(leg.From, leg.To, leg.Step);
                p.Y += MathF.Sin(leg.Step * MathF.PI) * 0.14f;
                leg.Planted = leg.Step >= 1f ? leg.To : p;
            }
            var hip = Rig.WorldPositionOf(leg.Hip);
            var pole = hip + Vector3.TransformNormal(leg.Outward, bodyW) * 0.4f + new Vector3(0, 0.8f, 0);
            float err = IK.TwoBone(leg.Hip, leg.Knee, leg.Foot, leg.Planted, pole, endRotation: IKEndRotation.Inherit);
            WorstError = MathF.Max(WorstError, err);
        }
    }
}
