using System.Numerics;

namespace BdvEngine;

/// <summary>
/// A ready-made humanoid skeleton built in code (joints are plain SimObjects; rest rotations are
/// identity; arms hang straight down; faces +Z; feet at the root's origin; 1.8 m tall), optional
/// primitive "mannequin" body parts, and a starter set of code-authored clips that use the full
/// mixer feature set — a cycle-correct walk/run, an idle, a phase-marked attack, an additive flinch.
///
/// <code>
/// var anim = Humanoid.Spawn(w, new Vector3(0, 0, 0), Materials.Standard(new Color(200, 170, 140)));
/// anim.Play("Walk");
/// var upper = anim.AddLayer("upper", Humanoid.UpperBody);
/// upper.Play("Swing", fade: 0.1f, timing: (0.3f, 0.12f, 0.4f), fadeOut: 0.15f);
/// </code>
///
/// Joint names follow the <c>_l/_r</c> convention (left = +X, the character's own left), so every
/// clip mirrors with <see cref="AnimationClip.Mirror(string?)"/>.
/// </summary>
public static class Humanoid
{
    public const string Hips = "hips", Spine = "spine", Chest = "chest", Neck = "neck", Head = "head";
    public const string UpperArmL = "upperarm_l", ForearmL = "forearm_l", HandL = "hand_l";
    public const string UpperArmR = "upperarm_r", ForearmR = "forearm_r", HandR = "hand_r";
    public const string ThighL = "thigh_l", ShinL = "shin_l", FootL = "foot_l", ToeL = "toe_l";
    public const string ThighR = "thigh_r", ShinR = "shin_r", FootR = "foot_r", ToeR = "toe_r";

    /// <summary>Spine and everything above/below it in the hierarchy: torso, neck, head, both arms.</summary>
    public static JointMask UpperBody => JointMask.Subtree(Spine);

    /// <summary>Hips and legs only.</summary>
    public static JointMask LowerBody => JointMask.All().Except(Spine);

    // name, parent, local offset (metres at 1.8 m)
    private static readonly (string Name, string? Parent, Vector3 Offset)[] Layout =
    {
        (Hips, null, new(0f, 0.98f, 0f)),
        (Spine, Hips, new(0f, 0.10f, 0f)),
        (Chest, Spine, new(0f, 0.20f, 0f)),
        (Neck, Chest, new(0f, 0.22f, 0f)),
        (Head, Neck, new(0f, 0.08f, 0f)),
        (UpperArmL, Chest, new(0.20f, 0.17f, 0f)),
        (ForearmL, UpperArmL, new(0f, -0.29f, 0f)),
        (HandL, ForearmL, new(0f, -0.26f, 0f)),
        (UpperArmR, Chest, new(-0.20f, 0.17f, 0f)),
        (ForearmR, UpperArmR, new(0f, -0.29f, 0f)),
        (HandR, ForearmR, new(0f, -0.26f, 0f)),
        (ThighL, Hips, new(0.10f, -0.04f, 0f)),
        (ShinL, ThighL, new(0f, -0.44f, 0f)),
        (FootL, ShinL, new(0f, -0.42f, 0f)),
        (ToeL, FootL, new(0f, -0.05f, 0.14f)),
        (ThighR, Hips, new(-0.10f, -0.04f, 0f)),
        (ShinR, ThighR, new(0f, -0.44f, 0f)),
        (FootR, ShinR, new(0f, -0.42f, 0f)),
        (ToeR, FootR, new(0f, -0.05f, 0.14f)),
    };

    private static int _fallbackId = -1_000_000;

    /// <summary>Build the joint hierarchy under a new root (no visuals, no animator).</summary>
    /// <param name="height">Overall height; joint offsets scale with it (clips are rotation-based and scale for free).</param>
    public static SimObject Skeleton(string name = "humanoid", World? world = null, float height = 1.8f)
    {
        int Id() => world != null ? world.NextId() : Interlocked.Decrement(ref _fallbackId);
        float s = height / 1.8f;
        var root = new SimObject(Id(), name);
        var made = new Dictionary<string, SimObject>();
        foreach (var (jn, parent, offset) in Layout)
        {
            var j = new SimObject(Id(), jn);
            j.Transform.Position = offset * s;
            j.Transform.UseOrientation = true;
            (parent == null ? root : made[parent]).AddChild(j);
            made[jn] = j;
        }
        return root;
    }

    // joint, centre (joint-local), size, accent?, cube?
    private static readonly (string Joint, Vector3 Center, Vector3 Size, bool Accent, bool Box)[] Parts =
    {
        (Hips, new(0f, -0.02f, 0f), new(0.31f, 0.20f, 0.20f), true, false),
        (Spine, new(0f, 0.10f, 0f), new(0.27f, 0.27f, 0.17f), false, false),
        (Chest, new(0f, 0.10f, 0f), new(0.37f, 0.29f, 0.21f), true, false),
        (Neck, new(0f, 0.05f, 0f), new(0.09f, 0.13f, 0.09f), false, false),
        (Head, new(0f, 0.11f, 0.01f), new(0.20f, 0.25f, 0.23f), false, false),
        (Head, new(0f, 0.11f, 0.115f), new(0.04f, 0.05f, 0.05f), false, false),     // nose: shows facing
        (UpperArmL, new(0f, -0.145f, 0f), new(0.10f, 0.33f, 0.10f), true, false),
        (ForearmL, new(0f, -0.13f, 0f), new(0.085f, 0.29f, 0.085f), false, false),
        (HandL, new(0f, -0.06f, 0f), new(0.06f, 0.12f, 0.09f), false, false),
        (UpperArmR, new(0f, -0.145f, 0f), new(0.10f, 0.33f, 0.10f), true, false),
        (ForearmR, new(0f, -0.13f, 0f), new(0.085f, 0.29f, 0.085f), false, false),
        (HandR, new(0f, -0.06f, 0f), new(0.06f, 0.12f, 0.09f), false, false),
        (ThighL, new(0f, -0.22f, 0f), new(0.15f, 0.48f, 0.15f), true, false),
        (ShinL, new(0f, -0.21f, 0f), new(0.11f, 0.46f, 0.11f), false, false),
        (FootL, new(0f, -0.045f, 0.05f), new(0.10f, 0.07f, 0.25f), true, true),
        (ThighR, new(0f, -0.22f, 0f), new(0.15f, 0.48f, 0.15f), true, false),
        (ShinR, new(0f, -0.21f, 0f), new(0.11f, 0.46f, 0.11f), false, false),
        (FootR, new(0f, -0.045f, 0.05f), new(0.10f, 0.07f, 0.25f), true, true),
    };

    /// <summary>Give the skeleton a primitive "mannequin" body: ellipsoids and boxes parented to the
    /// joints (rigid parts, the way procedural creatures are built). Meshes are shared, so a crowd
    /// of mannequins instances. Parts are named <c>"&lt;joint&gt;.part"</c>.</summary>
    public static void Dress(SimObject root, string bodyMaterial, string? accentMaterial = null, World? world = null)
    {
        int Id() => world != null ? world.NextId() : Interlocked.Decrement(ref _fallbackId);
        var rig = Rig.From(root);
        var sphere = Primitives.Sphere(16, 12).Mesh;
        var cube = Primitives.Cube().Mesh;
        // scale parts with the skeleton (hips height encodes it)
        float s = rig[Hips] is { } h ? h.Transform.Position.Y / 0.98f : 1f;
        foreach (var (jn, c, size, accent, box) in Parts)
        {
            var joint = rig[jn];
            if (joint == null)
                continue;
            var part = new SimObject(Id(), jn + ".part");
            part.Transform.Position = c * s;
            part.Transform.Scale = size * s;
            part.AddComponent(new MeshComponent(box ? cube : sphere, accent && accentMaterial != null ? accentMaterial : bodyMaterial));
            joint.AddChild(part);
            if (joint.IsLoaded)
                part.Load();
        }
    }

    /// <summary>Skeleton + mannequin body + an <see cref="Animator"/> holding the starter clips,
    /// added to the world at <paramref name="position"/>.</summary>
    public static Animator Spawn(World w, Vector3 position, string bodyMaterial, string? accentMaterial = null,
                                 string name = "humanoid", float height = 1.8f)
    {
        var root = Skeleton(name, w, height);
        Dress(root, bodyMaterial, accentMaterial, w);
        root.Transform.Position = position;
        var anim = new Animator();
        AddStarterClips(anim);
        root.AddComponent(anim);
        w.Add(root);
        if (w.Scene.IsLoaded)
            root.Load();   // spawned mid-game: nothing else would load it
        return anim;
    }

    /// <summary>Register Idle, Walk, Run, Swing (markers windupEnd/activeEnd), Flinch (for an
    /// additive layer), Wave and WaveLeft (Wave mirrored).</summary>
    public static void AddStarterClips(Animator a)
    {
        a.Add(Idle());
        a.Add(Walk());
        a.Add(Run());
        a.Add(Swing());
        a.Add(Flinch());
        var wave = Wave();
        a.Add(wave);
        a.Add(wave.Mirror("WaveLeft"));
    }

    // ───────────────────────────────────────────────────────────── clips

    /// <summary>Relaxed standing with breathing, 3 s loop.</summary>
    public static AnimationClip Idle()
    {
        var b = new ClipBuilder("Idle", 3f).Interp(Interpolation.Cubic);
        b.Track(Chest).Euler(0f, x: 0f).Euler(1.5f, x: -2.5f).Euler(3f, x: 0f);
        b.Track(Spine).Euler(0f, x: 1f).Euler(1.5f, x: 0f).Euler(3f, x: 1f);
        b.Track(Head).Euler(0f, x: 2f, y: -4f).Euler(1.5f, x: 0f, y: 4f).Euler(3f, x: 2f, y: -4f);
        b.Track(UpperArmL).Euler(0f, z: 6f).Euler(1.5f, z: 7.5f).Euler(3f, z: 6f);
        b.Track(UpperArmR).Euler(0f, z: -6f).Euler(1.5f, z: -7.5f).Euler(3f, z: -6f);
        b.Track(ForearmL).Euler(0f, x: -10f).Euler(3f, x: -10f);
        b.Track(ForearmR).Euler(0f, x: -10f).Euler(3f, x: -10f);
        b.Track(ShinL).Euler(0f, x: 3f).Euler(3f, x: 3f);
        b.Track(ShinR).Euler(0f, x: 3f).Euler(3f, x: 3f);
        b.Track(ThighL).Euler(0f, x: -2f).Euler(3f, x: -2f);
        b.Track(ThighR).Euler(0f, x: -2f).Euler(3f, x: -2f);
        b.Track(Hips, AnimationPath.Translation).Key(0f, 0f, -0.004f, 0f).Key(1.5f, 0f, 0.002f, 0f).Key(3f, 0f, -0.004f, 0f);
        return b.Build();
    }

    /// <summary>Walk cycle (1 s; left heel strike at 0, right at 0.5). Markers <c>footL</c>/<c>footR</c> at the contacts.</summary>
    public static AnimationClip Walk() => Locomotion("Walk", 1.0f, thigh: 22f, knee: 58f, arm: 18f, elbow: 14f, lean: 3f, bob: 0.025f, twist: 6f);

    /// <summary>Run cycle (0.66 s).</summary>
    public static AnimationClip Run() => Locomotion("Run", 0.66f, thigh: 38f, knee: 95f, arm: 34f, elbow: 70f, lean: 11f, bob: 0.05f, twist: 9f);

    private static AnimationClip Locomotion(string name, float cycle, float thigh, float knee, float arm, float elbow,
                                            float lean, float bob, float twist)
    {
        var b = new ClipBuilder(name, cycle).Interp(Interpolation.Cubic);
        // One leg's curve over a normalised cycle; the other leg is the same curve half a cycle later.
        (float t, float v)[] thighCurve = { (0f, -thigh), (0.25f, -thigh * 0.2f), (0.5f, thigh * 0.85f), (0.75f, -thigh * 0.55f), (1f, -thigh) };
        (float t, float v)[] kneeCurve = { (0f, 4f), (0.12f, knee * 0.22f), (0.4f, knee * 0.12f), (0.55f, knee * 0.55f), (0.7f, knee), (0.86f, knee * 0.35f), (1f, 4f) };
        (float t, float v)[] footCurve = { (0f, -10f), (0.12f, 2f), (0.42f, 6f), (0.55f, 22f), (0.72f, 2f), (0.9f, -8f), (1f, -10f) };
        (float t, float v)[] armCurve = { (0f, arm), (0.5f, -arm), (1f, arm) };
        (float t, float v)[] elbowCurve = { (0f, -elbow * 0.7f), (0.5f, -elbow * 1.3f - 6f), (1f, -elbow * 0.7f) };

        Cyclic(b, ThighL, cycle, thighCurve, 0f, x: true);
        Cyclic(b, ThighR, cycle, thighCurve, 0.5f, x: true);
        Cyclic(b, ShinL, cycle, kneeCurve, 0f, x: true);
        Cyclic(b, ShinR, cycle, kneeCurve, 0.5f, x: true);
        Cyclic(b, FootL, cycle, footCurve, 0f, x: true);
        Cyclic(b, FootR, cycle, footCurve, 0.5f, x: true);
        // Arms swing against the legs: left arm back while the left leg is forward.
        CyclicArm(b, UpperArmL, cycle, armCurve, 0f, abduct: 6f);
        CyclicArm(b, UpperArmR, cycle, armCurve, 0.5f, abduct: -6f);
        Cyclic(b, ForearmL, cycle, elbowCurve, 0f, x: true);
        Cyclic(b, ForearmR, cycle, elbowCurve, 0.5f, x: true);

        // Pelvis: lowest at each contact, highest mid-stance; turns toward the forward leg.
        b.Track(Hips, AnimationPath.Translation)
         .Key(0f, 0f, -bob, 0f).Key(cycle * 0.25f, 0f, bob * 0.4f, 0f).Key(cycle * 0.5f, 0f, -bob, 0f)
         .Key(cycle * 0.75f, 0f, bob * 0.4f, 0f).Key(cycle, 0f, -bob, 0f);
        b.Track(Hips).Euler(0f, y: -twist, z: 2f).Euler(cycle * 0.5f, y: twist, z: -2f).Euler(cycle, y: -twist, z: 2f);
        b.Track(Spine).Euler(0f, x: lean * 0.6f, y: twist * 0.4f).Euler(cycle * 0.5f, x: lean * 0.6f, y: -twist * 0.4f).Euler(cycle, x: lean * 0.6f, y: twist * 0.4f);
        b.Track(Chest).Euler(0f, x: lean * 0.4f, y: twist * 0.8f).Euler(cycle * 0.5f, x: lean * 0.4f, y: -twist * 0.8f).Euler(cycle, x: lean * 0.4f, y: twist * 0.8f);
        b.Track(Head).Euler(0f, x: -lean * 0.5f).Euler(cycle * 0.5f, x: -lean * 0.5f).Euler(cycle, x: -lean * 0.5f);
        b.Mark("footL", 0f).Mark("footR", cycle * 0.5f);
        return b.Build();
    }

    private static void Cyclic(ClipBuilder b, string joint, float cycle, (float t, float v)[] curve, float phase, bool x)
    {
        var tr = b.Track(joint);
        foreach (var (t, v) in Shift(curve, phase))
            tr.Euler(t * cycle, x: v);
    }

    private static void CyclicArm(ClipBuilder b, string joint, float cycle, (float t, float v)[] curve, float phase, float abduct)
    {
        var tr = b.Track(joint);
        foreach (var (t, v) in Shift(curve, phase))
            tr.Euler(t * cycle, x: v, z: abduct);
    }

    // Re-key a cyclic curve (first == last) shifted by `phase` of a cycle, keys at 0 and 1 included.
    private static IEnumerable<(float t, float v)> Shift((float t, float v)[] curve, float phase)
    {
        if (phase == 0f)
            return curve;
        float Sample(float u)
        {
            u -= MathF.Floor(u);
            for (int i = 1; i < curve.Length; i++)
                if (u <= curve[i].t)
                {
                    float f = (u - curve[i - 1].t) / MathF.Max(curve[i].t - curve[i - 1].t, 1e-6f);
                    return curve[i - 1].v + (curve[i].v - curve[i - 1].v) * f;
                }
            return curve[^1].v;
        }
        var keys = new SortedDictionary<float, float>();
        foreach (var (t, v) in curve)
        {
            float u = t + phase;
            u -= MathF.Floor(u);
            keys[u] = v;
        }
        keys[0f] = Sample(phase);
        keys[1f] = keys[0f];
        return keys.Select(k => (k.Key, k.Value));
    }

    /// <summary>Right-handed overhead strike, 1 s. Markers: <c>windupEnd</c> 0.40 (weapon at the top),
    /// <c>activeEnd</c> 0.55 (strike complete) — so <c>timing: (windup, active, recovery)</c> pins them.</summary>
    public static AnimationClip Swing()
    {
        var b = new ClipBuilder("Swing", 1f).Interp(Interpolation.Cubic);
        b.Track(UpperArmR).Euler(0f, x: -12f, z: -8f).Euler(0.40f, x: -165f, z: -22f).Euler(0.55f, x: -55f, z: -6f)
                          .Euler(0.75f, x: -38f, z: -6f).Euler(1f, x: -12f, z: -8f);
        b.Track(ForearmR).Euler(0f, x: -25f).Euler(0.40f, x: -100f).Euler(0.55f, x: -8f).Euler(0.75f, x: -15f).Euler(1f, x: -25f);
        b.Track(HandR).Euler(0f, x: 0f).Euler(0.40f, x: 35f).Euler(0.55f, x: -25f).Euler(1f, x: 0f);
        b.Track(UpperArmL).Euler(0f, x: -10f, z: 8f).Euler(0.40f, x: -35f, z: 28f).Euler(0.55f, x: 20f, z: 14f).Euler(1f, x: -10f, z: 8f);
        b.Track(ForearmL).Euler(0f, x: -30f).Euler(0.40f, x: -60f).Euler(0.55f, x: -20f).Euler(1f, x: -30f);
        b.Track(Chest).Euler(0f).Euler(0.40f, x: -8f, y: -28f).Euler(0.55f, x: 16f, y: 30f).Euler(0.8f, x: 6f, y: 10f).Euler(1f);
        b.Track(Spine).Euler(0f).Euler(0.40f, x: -4f, y: -10f).Euler(0.55f, x: 9f, y: 12f).Euler(1f);
        b.Track(Head).Euler(0f).Euler(0.40f, y: 18f).Euler(0.55f, x: -6f, y: -22f).Euler(1f);
        b.Mark(PhaseTiming.WindupEndMarker, 0.40f).Mark(PhaseTiming.ActiveEndMarker, 0.55f);
        return b.Build();
    }

    /// <summary>Hit reaction for an ADDITIVE layer (starts and ends at zero offset), 0.6 s.</summary>
    public static AnimationClip Flinch()
    {
        var b = new ClipBuilder("Flinch", 0.6f).Interp(Interpolation.Cubic);
        b.Track(Spine).Euler(0f).Euler(0.08f, x: -10f).Euler(0.25f, x: -4f).Euler(0.6f);
        b.Track(Chest).Euler(0f).Euler(0.08f, x: -16f, y: 9f).Euler(0.3f, x: -5f, y: 3f).Euler(0.6f);
        b.Track(Neck).Euler(0f).Euler(0.06f, x: -12f).Euler(0.3f, x: -3f).Euler(0.6f);
        b.Track(Head).Euler(0f).Euler(0.08f, x: -20f, z: 6f).Euler(0.3f, x: -5f).Euler(0.6f);
        b.Track(UpperArmL).Euler(0f).Euler(0.1f, x: -28f, z: 22f).Euler(0.6f);
        b.Track(UpperArmR).Euler(0f).Euler(0.1f, x: -28f, z: -22f).Euler(0.6f);
        b.Track(ForearmL).Euler(0f).Euler(0.1f, x: -40f).Euler(0.6f);
        b.Track(ForearmR).Euler(0f).Euler(0.1f, x: -40f).Euler(0.6f);
        b.Track(Hips, AnimationPath.Translation).Key(0f, Vector3.Zero).Key(0.1f, 0f, -0.02f, -0.05f).Key(0.6f, Vector3.Zero);
        return b.Build();
    }

    /// <summary>Right-hand wave, 1.2 s loop (mirror it for the left hand).</summary>
    public static AnimationClip Wave()
    {
        var b = new ClipBuilder("Wave", 1.2f).Interp(Interpolation.Cubic);
        b.Track(UpperArmR).Euler(0f, z: -150f, x: -10f).Euler(1.2f, z: -150f, x: -10f);
        b.Track(ForearmR).Euler(0f, z: -25f).Euler(0.3f, z: 20f).Euler(0.6f, z: -25f).Euler(0.9f, z: 20f).Euler(1.2f, z: -25f);
        b.Track(Head).Euler(0f, z: -4f).Euler(1.2f, z: -4f);
        return b.Build();
    }
}
