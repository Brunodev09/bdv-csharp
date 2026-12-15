#:project GateKit/GateKit.csproj
#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// Animation gate: the mixer, layers, masks, additive, time warp, loop modes, code clips, IK,
// skeleton sharing — and the cost of running dozens of characters.
//
//   dotnet run tools/check_animation.cs
//   dotnet run tools/check_animation.cs -- --no-sketches     (in-process checks only, ~2 s)
//
// Most checks run IN-PROCESS on skeletons built in code (no window, no GL): the mixer is pure maths
// over SimObject transforms, so it can be asserted to the micro-degree. Two things need a GL
// context — loading a .glb and constructing skinned mesh components — so the gate also runs:
//   * sketches/skin_test.cs          the original skinning self-check (legacy Animator API)
//   * sketches/anim_layers_demo.cs   --selftest: armor .glb bound to a character's skeleton
//   * sketches/ik_demo.cs            --selftest: foot planting + reach on uneven blocks
using GateKit;
using BdvEngine;
using System.Diagnostics;
using System.Numerics;

const float Deg = 180f / MathF.PI;

// ─────────────────────────────────────────────────────────────── helpers

static float Ang(Quaternion a, Quaternion b) => 2f * MathF.Acos(Math.Clamp(MathF.Abs(Quaternion.Dot(Quaternion.Normalize(a), Quaternion.Normalize(b))), 0f, 1f)) * 180f / MathF.PI;
static Quaternion Rot(SimObject o) => Rig.LocalRotation(o.Transform);

(SimObject root, Animator anim) Character()
{
    var root = Humanoid.Skeleton("gate");
    var anim = new Animator();
    Humanoid.AddStarterClips(anim);
    anim.Add(new ClipBuilder("ChestX60").Rot("chest", 0f, x: 60).Rot("chest", 1f, x: 60).Build());
    anim.Add(new ClipBuilder("ChestY90").Rot("chest", 0f, y: 90).Rot("chest", 1f, y: 90).Build());
    anim.Add(new ClipBuilder("Ramp").Rot("chest", 0f, x: 0).Rot("chest", 1f, x: 90).Build());
    root.AddComponent(anim);
    return (root, anim);
}

static float MaxDiff(Rig a, Rig b, Func<int, bool> include)
{
    float worst = 0f;
    for (int i = 0; i < a.Count; i++)
    {
        if (!include(i)) continue;
        worst = MathF.Max(worst, Ang(Rig.LocalRotation(a[i].Transform), Rig.LocalRotation(b[i].Transform)));
        worst = MathF.Max(worst, Vector3.Distance(a[i].Transform.Position, b[i].Transform.Position) * 1000f);
    }
    return worst;
}

static void Run(Animator a, float seconds, float dt = 1f / 60f)
{
    for (float t = 0f; t < seconds - 1e-6f; t += dt) a.Tick(MathF.Min(dt, seconds - t));
}

var qA = Rig.Euler(60, 0, 0);
var qB = Rig.Euler(0, 90, 0);

// ─────────────────────────────────────────────────────────────── 1. layer weights blend

{
    var (_, anim) = Character();
    anim.Play("ChestX60");
    var over = anim.AddLayer("over");
    over.Play("ChestY90");
    over.Weight = 0.5f;
    anim.Tick(1f / 60f);
    float e1 = Ang(Rot(anim.Joint("chest")!), Quaternion.Slerp(qA, qB, 0.5f));

    // two actions on one layer with weights 0.25 / 0.75 -> normalised weighted average
    var (_, anim2) = Character();
    anim2.Action("ChestX60").SetWeight(0.25f).Play();
    anim2.Action("ChestY90").SetWeight(0.75f).Play();
    anim2.Tick(1f / 60f);
    float e2 = Ang(Rot(anim2.Joint("chest")!), Quaternion.Slerp(qA, qB, 0.75f));

    // crossfade half-way, then complete
    var (_, anim3) = Character();
    anim3.Base.Play("ChestX60");
    anim3.Tick(0.1f);
    anim3.Base.Play("ChestY90", fade: 1f);
    anim3.Tick(0.5f);
    float e3 = Ang(Rot(anim3.Joint("chest")!), Quaternion.Slerp(qA, qB, 0.5f));
    anim3.Tick(0.6f);
    float e4 = Ang(Rot(anim3.Joint("chest")!), qB);
    bool cleaned = anim3.Base.Actions.Count == 1;

    Gate.Check("layer weight 0.5 = slerp half-way", e1 < 0.01f, $"{e1:F4} deg off");
    Gate.Check("action weights .25/.75 normalise", e2 < 0.01f, $"{e2:F4} deg off");
    Gate.Check("crossfade mid-point", e3 < 0.01f, $"{e3:F4} deg off at 50%");
    Gate.Check("crossfade completes + cleans up", e4 < 0.01f && cleaned, $"{e4:F4} deg off, {anim3.Base.Actions.Count} action(s) left");
}

// ─────────────────────────────────────────────────────────────── 2. masks isolate

{
    var (_, masked) = Character();
    var (_, plain) = Character();
    masked.Play("Walk"); plain.Play("Walk");
    var upper = masked.AddLayer("upper", Humanoid.UpperBody);
    upper.Play("Swing", loop: LoopMode.Repeat);
    for (int i = 0; i < 37; i++) { masked.Tick(1f / 60f); plain.Tick(1f / 60f); }
    var rm = masked.Rig; var rp = plain.Rig;
    int spine = rm.IndexOf("spine");
    float legs = MaxDiff(rm, rp, i => !rm.IsInSubtree(i, spine));
    float arms = MaxDiff(rm, rp, i => rm.IsInSubtree(i, spine));
    Gate.Check("mask: legs untouched by upper layer", legs == 0f, $"max diff {legs:G3} deg (must be exactly 0)");
    Gate.Check("mask: upper body overridden", arms > 5f, $"max diff {arms:F1} deg");
}

// ─────────────────────────────────────────────────────────────── 3. additive

{
    var (_, add) = Character();
    var (_, plain) = Character();
    add.Play("Walk"); plain.Play("Walk");
    var hits = add.AddLayer("hits", blend: LayerBlend.Additive);
    hits.Play("Flinch", loop: LoopMode.Once);
    hits.Weight = 0f;
    for (int i = 0; i < 5; i++) { add.Tick(1f / 60f); plain.Tick(1f / 60f); }   // t = 0.0833
    float zero = MaxDiff(add.Rig, plain.Rig, _ => true);

    hits.Weight = 1f;
    add.Evaluate(); plain.Evaluate();
    var flinch = add.Get("Flinch")!;
    float ft = hits.Current!.ClipTime;
    // expected chest = base chest * flinch delta at that time (flinch keys are rest-relative, ref frame 0 = rest)
    var chestKey = flinch.Channels.First(c => c.JointName == "chest" && c.Path == AnimationPath.Rotation).Sampler.SampleQuaternion(ft);
    var baseChest = Rot(plain.Joint("chest")!);
    float full = Ang(Rot(add.Joint("chest")!), baseChest * chestKey);
    float moved = Ang(Rot(add.Joint("chest")!), baseChest);

    hits.Weight = 0.5f;
    add.Evaluate();
    float half = Ang(Rot(add.Joint("chest")!), baseChest * Quaternion.Slerp(Quaternion.Identity, chestKey, 0.5f));

    hits.Weight = 1f;
    for (int i = 0; i < 40; i++) { add.Tick(1f / 60f); plain.Tick(1f / 60f); }   // flinch over (0.6 s)
    float after = MaxDiff(add.Rig, plain.Rig, _ => true);

    Gate.Check("additive: weight 0 == base exactly", zero == 0f, $"max diff {zero:G3}");
    Gate.Check("additive: weight 1 = base * delta", full < 0.01f && moved > 5f, $"{full:F4} deg off (delta {moved:F1} deg)");
    Gate.Check("additive: weight 0.5 = half delta", half < 0.01f, $"{half:F4} deg off");
    Gate.Check("additive: returns to base after clip", after < 1e-3f, $"max diff {after:G3}");
}

// ─────────────────────────────────────────────────────────────── 4. time warp

{
    var (_, anim) = Character();
    anim.Play("Walk");
    var upper = anim.AddLayer("upper", Humanoid.UpperBody);
    var hit = new Dictionary<string, float>();
    float finishedAt = -1f, callbackAt = -1f, onTimeAt = -1f;
    float clock = 0f;
    anim.MarkerReached += (a, m) => { if (a.Clip.Name == "Swing") hit[m] = clock; };
    var swing = upper.Play("Swing", fade: 0.05f, timing: (0.3f, 0.12f, 0.4f), fadeOut: 0.1f);
    swing.Once("activeEnd", _ => callbackAt = clock).OnTime(0.25f, _ => onTimeAt = clock, once: true).Then(_ => finishedAt = clock);
    const float dt = 0.001f;
    for (int i = 0; i < 1000 && finishedAt < 0f; i++) { clock += dt; anim.Tick(dt); }

    float w = hit.GetValueOrDefault("windupEnd", -1f), ae = hit.GetValueOrDefault("activeEnd", -1f);
    Gate.Check("warp: windupEnd lands at 0.300 s", MathF.Abs(w - 0.3f) <= 0.0011f, $"{w * 1000:F2} ms");
    Gate.Check("warp: activeEnd lands at 0.420 s", MathF.Abs(ae - 0.42f) <= 0.0011f && MathF.Abs(callbackAt - 0.42f) <= 0.0011f,
               $"{ae * 1000:F2} ms (Once callback {callbackAt * 1000:F2} ms)");
    Gate.Check("warp: clip ends at 0.820 s", MathF.Abs(finishedAt - 0.82f) <= 0.0011f, $"{finishedAt * 1000:F2} ms");
    Gate.Check("timed event OnTime(0.25)", MathF.Abs(onTimeAt - 0.25f) <= 0.0011f, $"{onTimeAt * 1000:F2} ms");

    // exact mapping, independent of step size
    var s2 = anim.Action("Swing", upper);
    s2.SetTiming((0.3f, 0.12f, 0.4f));
    s2.Seek(0.3f); float c1 = s2.ClipTime;
    s2.Seek(0.42f); float c2 = s2.ClipTime;
    float tw = s2.TimeOfMarker("windupEnd");
    Gate.Check("warp: exact marker mapping", MathF.Abs(c1 - 0.40f) < 1e-5f && MathF.Abs(c2 - 0.55f) < 1e-5f && MathF.Abs(tw - 0.3f) < 1e-5f,
               $"clip {c1:F5}/{c2:F5}, TimeOfMarker {tw:F5}");

    // PlayFor: a 1 s walk cycle stretched to exactly 2 s
    var (_, a2) = Character();
    float done = -1f, t2 = 0f;
    a2.PlayFor("Walk", 2f, fade: 0f).Then(_ => done = t2);
    for (int i = 0; i < 2500 && done < 0f; i++) { t2 += dt; a2.Tick(dt); }
    Gate.Check("PlayFor(2 s) finishes at 2.000 s", MathF.Abs(done - 2f) <= 0.0011f, $"{done * 1000:F2} ms");
}

// ─────────────────────────────────────────────────────────────── 5. loop modes

{
    var (_, anim) = Character();
    var a = anim.Action("Ramp").SetLoop(LoopMode.PingPong).Play();
    Run(anim, 1.25f, 0.05f);
    float pp1 = a.ClipTime, ang1 = Ang(Rot(anim.Joint("chest")!), Rig.Euler(0.75f * 90f, 0, 0));
    Run(anim, 1.0f, 0.05f);
    float pp2 = a.ClipTime;
    Gate.Check("PingPong: 1.25 s -> clip 0.75, 2.25 s -> 0.25",
               MathF.Abs(pp1 - 0.75f) < 1e-4f && MathF.Abs(pp2 - 0.25f) < 1e-4f && ang1 < 0.01f,
               $"{pp1:F4} / {pp2:F4}, pose {ang1:F4} deg off");

    var (_, b) = Character();
    int fin = 0;
    var once = b.Action("Ramp").SetLoop(LoopMode.Once).Clamp(true).Play();
    once.Finished += _ => fin++;
    Run(b, 1.5f, 0.05f);
    bool clamped = once.IsFinished && MathF.Abs(once.ClipTime - 1f) < 1e-5f && once.EffectiveWeight > 0f && fin == 1
                   && Ang(Rot(b.Joint("chest")!), Rig.Euler(90, 0, 0)) < 0.01f;
    Gate.Check("Once + clamp holds last frame", clamped, $"finished={once.IsFinished} t={once.ClipTime:F3} w={once.EffectiveWeight} events={fin}");

    var (_, c) = Character();
    var unclamped = c.Action("Ramp").SetLoop(LoopMode.Once).Clamp(false).Play();
    Run(c, 1.5f, 0.05f);
    Gate.Check("Once without clamp deactivates", unclamped.IsFinished && !unclamped.IsActive && unclamped.EffectiveWeight == 0f,
               $"active={unclamped.IsActive}");

    var (_, d) = Character();
    int loops = 0; float dEnd = -1f, dClock = 0f;
    var rep = d.Action("Ramp").SetLoop(LoopMode.Repeat, 2).Play();
    rep.Looped += _ => loops++;
    rep.Finished += _ => dEnd = dClock;
    for (int i = 0; i < 3000 && dEnd < 0f; i++) { dClock += 0.001f; d.Tick(0.001f); }
    Gate.Check("Repeat x2 loops once, ends at 2 s", loops == 1 && MathF.Abs(dEnd - 2f) <= 0.0011f, $"{loops} loop event(s), end {dEnd:F4} s");

    // legacy single-clip API on the mixer
    var (_, e) = Character();
    e.Play("Ramp", loop: false);
    Run(e, 1.3f, 0.05f);
    bool legacyEnd = e.Finished && MathF.Abs(e.Time - 1f) < 1e-5f && e.Current?.Name == "Ramp";
    e.Seek(0.5f);
    float seekErr = Ang(Rot(e.Joint("chest")!), Rig.Euler(45, 0, 0));
    e.CrossFade("Ramp", 0.3f);                      // same clip: must be a no-op
    bool noop = e.Base.Actions.Count == 1;
    e.Loop = true; e.Speed = -1f;
    e.Tick(0.2f);
    bool reverse = MathF.Abs(e.Time - 0.3f) < 1e-4f;
    Gate.Check("legacy Play/Finished/Seek/CrossFade/Speed", legacyEnd && seekErr < 0.01f && noop && reverse,
               $"finished={e.Finished} seek {seekErr:F4} deg, noop={noop}, reverse t={e.Time:F3}");
}

// ─────────────────────────────────────────────────────────────── 6. code-authored clips

{
    var lin = new ClipBuilder("L").Rot("j", 0, x: 0).Rot("j", 1, x: 90).Build();
    var stp = new ClipBuilder("S").Interp(Interpolation.Step).Rot("j", 0, x: 0).Rot("j", 1, x: 90).Build();
    var cub = new ClipBuilder("C").Interp(Interpolation.Cubic).Rot("j", 0, x: 0).Rot("j", 0.5f, x: 30).Rot("j", 1, x: 90).Build();
    var pos = new ClipBuilder("P").Interp(Interpolation.Cubic).Pos("j", 0, 0, 0, 0).Pos("j", 1, 0, 2, 0).Build();
    float l = Ang(lin.Channels[0].Sampler.SampleQuaternion(0.5f), Quaternion.Identity);
    float s = Ang(stp.Channels[0].Sampler.SampleQuaternion(0.99f), Quaternion.Identity);
    float c0 = Ang(cub.Channels[0].Sampler.SampleQuaternion(0.5f), Rig.Euler(30, 0, 0));
    float c1 = Ang(cub.Channels[0].Sampler.SampleQuaternion(1f), Rig.Euler(90, 0, 0));
    float cMid = Ang(cub.Channels[0].Sampler.SampleQuaternion(0.25f), Quaternion.Identity);
    float pm = pos.Channels[0].Sampler.SampleVec3(0.5f).Y;
    float ps = pos.Channels[0].Sampler.SampleVec3(0.1f).Y;   // zero-slope ends: eases in below the linear 0.2
    Gate.Check("builder: linear / step interpolation", MathF.Abs(l - 45f) < 0.01f && s < 0.01f, $"linear mid {l:F3} deg, step {s:F3} deg");
    Gate.Check("builder: cubic passes through keys", c0 < 0.01f && c1 < 0.01f && cMid > 1f && cMid < 30f && MathF.Abs(pm - 1f) < 1e-4f && ps < 0.2f,
               $"key err {c0:F4}/{c1:F4} deg, between {cMid:F1} deg, pos mid {pm:F3} ease {ps:F3}");

    var wave = Humanoid.Wave();
    var mir = wave.Mirror();
    var src = wave.Channels.First(ch => ch.JointName == "upperarm_r").Sampler.SampleQuaternion(0.3f);
    var dst = mir.Channels.First(ch => ch.JointName == "upperarm_l").Sampler.SampleQuaternion(0.3f);
    bool namesOk = AnimationClip.MirrorName("hand_l") == "hand_r" && AnimationClip.MirrorName("mixamorig:LeftArm") == "mixamorig:RightArm"
                   && AnimationClip.MirrorName("Thigh.R") == "Thigh.L" && AnimationClip.MirrorName("l_foot") == "r_foot"
                   && AnimationClip.MirrorName("spine") == "spine";
    float mErr = Ang(dst, new Quaternion(src.X, -src.Y, -src.Z, src.W));

    // model-space mirror must agree with the local mirror on a symmetric, identity-rest rig
    var (_, ma) = Character();
    var mirRig = Humanoid.Swing().Mirror(ma.Rig, "SwingL");
    var (_, mb) = Character();
    mb.Add(mirRig); mb.Add(Humanoid.Swing().Mirror("SwingL2"));
    float RigVsLocal(float t)
    {
        mb.Play("SwingL"); mb.Seek(t);
        var viaRig = Rot(mb.Joint("upperarm_l")!);
        mb.Play("SwingL2"); mb.Seek(t);
        return Ang(viaRig, Rot(mb.Joint("upperarm_l")!));
    }
    float rigMirKey = RigVsLocal(0.40f), rigMirErr = RigVsLocal(0.47f);
    Gate.Check("mirror: names + rotations", namesOk && mErr < 0.01f, $"{mErr:F4} deg");
    Gate.Check("mirror(rig) == local mirror on humanoid", rigMirKey < 0.01f && rigMirErr < 0.25f,
               $"{rigMirKey:F4} deg at a key, {rigMirErr:F4} deg between keys");

    var proc = AnimationClip.Procedural("Wag", 1f, (t, p) => p.Rotate("head", y: 30f * MathF.Sin(MathF.Tau * t)), fps: 60f);
    var pq = proc.Channels[0].Sampler.SampleQuaternion(0.25f);
    float procErr = Ang(pq, Rig.Euler(0, 30, 0));
    var (_, fa) = Character();
    var pose = new Pose(fa.Rig);
    var ff = AnimationClip.FromFunction("Lean", fa.Rig, 1f, t => pose.SetToRest().Rotate("spine", x: 20f * t));
    fa.Add(ff); fa.Play("Lean"); fa.Seek(0.5f);
    float ffErr = Ang(Rot(fa.Joint("spine")!), Rig.Euler(10, 0, 0));
    Gate.Check("procedural clips (Func<t,pose>)", procErr < 0.01f && ffErr < 0.01f && ff.Channels.Count == 1,
               $"{procErr:F4} / {ffErr:F4} deg, {ff.Channels.Count} channel(s)");

    // retargeting: a clip whose channels target character A's NODES (as glTF clips do) plays on
    // character B by joint name, and leaves A alone
    var (ra, _) = Character();
    var (_, rb) = Character();
    var chestA = Rig.From(ra)["chest"]!;
    var restA = Rot(chestA);
    var nodeClip = new AnimationClip("NodeBound", new List<AnimationChannel> {
        new(chestA, AnimationPath.Rotation, new AnimationSampler(new[] { 0f, 1f },
            new[] { qA.X, qA.Y, qA.Z, qA.W, qA.X, qA.Y, qA.Z, qA.W }, 4, Interpolation.Linear)) });
    rb.Add(nodeClip); rb.Play("NodeBound"); rb.Tick(0.1f);
    float onB = Ang(Rot(rb.Joint("chest")!), qA), onA = Ang(Rot(chestA), restA);
    Gate.Check("node-bound clip retargets by name", onB < 0.01f && onA == 0f, $"B {onB:F4} deg off, A moved {onA:F4} deg");

    // pose capture / blend / apply
    var (_, pa) = Character();
    pa.Play("Walk"); Run(pa, 0.3f);
    var p1 = pa.CapturePose();
    pa.Play("Swing"); pa.Seek(0.4f);
    var p2 = pa.CapturePose();
    var mixd = new Pose(pa.Rig);
    Pose.Blend(p1, p2, 0.5f, mixd);
    mixd.Apply();
    int ua = pa.Rig.IndexOf("upperarm_r");
    float pErr = Ang(Rot(pa.Joint("upperarm_r")!), Quaternion.Slerp(p1.Rotations[ua], p2.Rotations[ua], 0.5f));
    Gate.Check("pose capture / blend / apply", pErr < 0.01f, $"{pErr:F4} deg");
}

// ─────────────────────────────────────────────────────────────── 7. IK

{
    // a bare chain on plain SimObjects
    var root = new SimObject(1, "root");
    var up = new SimObject(2, "upper"); up.Transform.Position = new Vector3(0, 1, 0);
    var lo = new SimObject(3, "lower"); lo.Transform.Position = new Vector3(0, -0.45f, 0);
    var en = new SimObject(4, "end"); en.Transform.Position = new Vector3(0, -0.42f, 0);
    root.AddChild(up); up.AddChild(lo); lo.AddChild(en);
    var rng = new Random(7);
    float worstErr = 0f, worstPole = 0f;
    for (int i = 0; i < 200; i++)
    {
        // random but reachable: 0.15 .. 0.85 m from the shoulder
        var dir = Vector3.Normalize(new Vector3(rng.NextSingle() * 2 - 1, rng.NextSingle() * 2 - 1, rng.NextSingle() * 2 - 1));
        var a = Rig.WorldPositionOf(up);
        var target = a + dir * (0.15f + rng.NextSingle() * 0.7f);
        var pole = a + new Vector3(rng.NextSingle() * 2 - 1, rng.NextSingle() * 2 - 1, rng.NextSingle() * 2 - 1);
        float err = IK.TwoBone(up, lo, en, target, pole);
        worstErr = MathF.Max(worstErr, err);
        var b = Rig.WorldPositionOf(lo);
        var axis = Vector3.Normalize(target - a);
        var kb = (b - a) - axis * Vector3.Dot(b - a, axis);
        var kp = (pole - a) - axis * Vector3.Dot(pole - a, axis);
        if (kb.Length() > 0.02f && kp.Length() > 0.02f)
            worstPole = MathF.Max(worstPole, MathF.Acos(Math.Clamp(Vector3.Dot(Vector3.Normalize(kb), Vector3.Normalize(kp)), -1f, 1f)) * Deg);
    }
    Gate.Check("IK: end within 1 cm (200 targets)", worstErr < 0.01f, $"worst {worstErr * 1000:F3} mm");
    Gate.Check("IK: knee/elbow on the pole side", worstPole < 1f, $"worst {worstPole:F3} deg off the pole plane");

    var far = Rig.WorldPositionOf(up) + new Vector3(2f, 0.3f, -1f);
    IK.TwoBone(up, lo, en, far, null);
    var aP = Rig.WorldPositionOf(up);
    float straight = MathF.Acos(Math.Clamp(Vector3.Dot(Vector3.Normalize(Rig.WorldPositionOf(en) - aP), Vector3.Normalize(far - aP)), -1f, 1f)) * Deg;
    Gate.Check("IK: unreachable target -> straight at it", straight < 0.5f, $"{straight:F3} deg off the target line");

    // on a humanoid, as an Animator modifier on top of a walk
    var (hr, anim) = Character();
    hr.Transform.Position = new Vector3(3, 0, -2);
    hr.Transform.Rotation = new Vector3(0, 0.7f, 0);
    anim.Play("Walk");
    var reach = anim.AddTwoBoneIK("upperarm_r", "forearm_r", "hand_r");
    reach.PoleLocal = new Vector3(-0.6f, 1.0f, -0.6f);
    float worst = 0f;
    for (int i = 0; i < 60; i++)
    {
        float t = i / 60f;
        reach.Target = Vector3.Transform(new Vector3(-0.35f + 0.15f * MathF.Sin(t * 6f), 1.3f, 0.35f + 0.1f * MathF.Cos(t * 5f)),
                                         Rig.WorldMatrixOf(hr));
        anim.Tick(1f / 60f);
        worst = MathF.Max(worst, Vector3.Distance(Rig.WorldPositionOf(anim.Joint("hand_r")!), reach.Target));
    }
    Gate.Check("IK modifier on animated humanoid", worst < 0.01f, $"worst {worst * 1000:F3} mm over 60 frames");

    // look-at with an angle limit
    var (_, la) = Character();
    var look = la.AddLookAt(("head", 1f));
    look.MaxAngle = 60f;
    var headPos = Rig.WorldPositionOf(la.Joint("head")!);
    look.Target = headPos + new Vector3(MathF.Sin(120 * MathF.PI / 180), 0, MathF.Cos(120 * MathF.PI / 180));   // 120 deg to the side
    la.Evaluate();
    var fwd = Vector3.Transform(Vector3.UnitZ, Rig.WorldRotationOf(la.Joint("head")!));
    float turned = MathF.Acos(Math.Clamp(Vector3.Dot(fwd, Vector3.UnitZ), -1f, 1f)) * Deg;
    look.Target = headPos + new Vector3(0.5f, 0.2f, 1f);   // within the cone: aims exactly
    la.Evaluate();
    var fwd2 = Vector3.Transform(Vector3.UnitZ, Rig.WorldRotationOf(la.Joint("head")!));
    float aimErr = MathF.Acos(Math.Clamp(Vector3.Dot(fwd2, Vector3.Normalize(new Vector3(0.5f, 0.2f, 1f))), -1f, 1f)) * Deg;
    Gate.Check("look-at clamps to MaxAngle", MathF.Abs(turned - 60f) < 0.1f && aimErr < 0.1f, $"turned {turned:F2} deg (limit 60), in-cone error {aimErr:F3} deg");
}

// ─────────────────────────────────────────────────────────────── 8. cost: dozens of characters

{
    const int N = 50;
    var anims = new List<Animator>();
    for (int i = 0; i < N; i++)
    {
        var (r, a) = Character();
        r.Transform.Position = new Vector3(i % 10, 0, i / 10);
        a.Play("Walk");
        var upper = a.AddLayer("upper", Humanoid.UpperBody);
        var hits = a.AddLayer("hits", blend: LayerBlend.Additive);
        upper.Play("Swing", loop: LoopMode.Repeat);
        hits.Play("Flinch", loop: LoopMode.Repeat);
        var feet = a.AddFootPlanting("hips");
        feet.AddLeg("thigh_l", "shin_l", "foot_l");
        feet.AddLeg("thigh_r", "shin_r", "foot_r");
        feet.Ground = (p, d) => (true, 0.05f * MathF.Sin(p.X * 3f) * MathF.Cos(p.Z * 2f), Vector3.UnitY);
        var look = a.AddLookAt(("neck", 0.4f), ("head", 1f));
        look.Target = new Vector3(5, 1.6f, 10);
        a.ActionLooped += _ => { };
        anims.Add(a);
    }
    for (int f = 0; f < 120; f++) foreach (var a in anims) a.Tick(1f / 60f);   // warm up: bindings, buffers, JIT

    // best of 6 batches: other processes (parallel gates, agents) preempt this thread, and the threshold is about the code
    const int Frames = 300, Batches = 6;
    double msFrame = double.MaxValue;
    long bytes0 = GC.GetAllocatedBytesForCurrentThread();
    for (int b = 0; b < Batches; b++)
    {
        long t0 = Stopwatch.GetTimestamp();   // not a Stopwatch instance: it would count as an allocation below
        for (int f = 0; f < Frames / Batches; f++) foreach (var a in anims) a.Tick(1f / 60f);
        msFrame = Math.Min(msFrame, Stopwatch.GetElapsedTime(t0).TotalMilliseconds / (Frames / Batches));
    }
    long bytes = GC.GetAllocatedBytesForCurrentThread() - bytes0;

    // mixer only (no modifiers) for reference
    foreach (var a in anims) foreach (var m in a.Modifiers.ToArray()) a.RemoveModifier(m);
    var sw2 = Stopwatch.StartNew();
    for (int f = 0; f < Frames; f++) foreach (var a in anims) a.Tick(1f / 60f);
    sw2.Stop();
    double msMix = sw2.Elapsed.TotalMilliseconds / Frames;

    Gate.Info($"{N} humanoids x (walk + masked swing + additive flinch + 2-leg planting + look-at): " +
              $"{msFrame:F3} ms/frame ({msFrame * 1000 / N:F1} us each); mixer only {msMix:F3} ms/frame");
    Gate.Check("no per-frame allocations", bytes == 0, $"{bytes} bytes over {Frames} frames x {N} characters");
    Gate.Check("50 characters under 4 ms/frame", msFrame < 4.0, $"{msFrame:F3} ms");
}

// ─────────────────────────────────────────────────────────────── 9. GL-backed: glb + skinned attachment

if (args.Contains("--no-sketches"))
    return Gate.Report("ANIMATION PASS (in-process checks only)", "ANIMATION FAIL");

Gate.Blank();
string skin = Gate.RunSketch("sketches/skin_test.cs", "--shot", Gate.TempFile("animgate_skin.png"), "--frames", "90");
Gate.Check("skin_test (legacy glb path)", Gate.Has(skin, "SKINNING PASS"), Gate.Text(skin, @"(SKINNING \w+)") ?? "no verdict");

string demo = Gate.RunSketch("sketches/anim_layers_demo.cs", "--selftest", "--shot", Gate.TempFile("animgate_layers.png"), "--frames", "40");
float armorErr = Gate.Float(demo, @"ARMOR_SHARED_ERR=([\d.eE+-]+)");
float armorMoved = Gate.Float(demo, @"ARMOR_MOVED=([\d.eE+-]+)");
float remapErr = Gate.Float(demo, @"ARMOR_REMAP_ERR=([\d.eE+-]+)");
bool sharedPalette = Gate.Has(demo, "ARMOR_SHARES_PALETTE=True");
Gate.Check("armor .glb follows shared skeleton", armorErr < 1e-4f && armorMoved > 0.3f && sharedPalette,
           $"max vertex err {armorErr:G3} m, moved {armorMoved:F3} m, shared palette={sharedPalette}");
Gate.Check("remapped (reordered) skin follows", remapErr < 1e-4f, $"max vertex err {remapErr:G3} m");
Gate.Check("tabard skinned to code skeleton", Gate.Has(demo, "TABARD_OK=True"), Gate.Text(demo, @"TABARD_OK=(\w+)") ?? "?");

string ik = Gate.RunSketch("sketches/ik_demo.cs", "--selftest", "--shot", Gate.TempFile("animgate_ik.png"), "--frames", "60");
float footErr = Gate.Float(ik, @"FOOT_ERR_MM=([\d.]+)");
float footGap = Gate.Float(ik, @"FOOT_GROUND_GAP_MM=([\d.]+)");
float reachErr = Gate.Float(ik, @"REACH_ERR_MM=([\d.]+)");
Gate.Check("feet planted on uneven blocks", footErr < 10f && footGap < 15f, $"IK err {footErr:F2} mm, sole-to-ground {footGap:F1} mm");
Gate.Check("arm reaches moving target", reachErr < 10f, $"{reachErr:F2} mm");

return Gate.Report("ANIMATION PASS — layers, masks, additive, warp, loops, clips, IK, sharing", "ANIMATION FAIL");
