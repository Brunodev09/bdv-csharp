using System.Numerics;

namespace BdvEngine;

/// <summary>What happens to the end joint's rotation (hand, foot) when IK moves the limb.</summary>
public enum IKEndRotation
{
    /// <summary>Rides along with the lower bone — the foot tilts as the shin swings.</summary>
    Inherit,
    /// <summary>Keeps the world rotation the animation gave it — a planted foot stays flat.</summary>
    KeepWorld,
    /// <summary>Takes an explicit world rotation (aligning a foot to the ground normal, a hand to a handle).</summary>
    Target,
}

/// <summary>
/// Stateless IK on plain <see cref="SimObject"/> joints: works on a glTF skeleton, on a creature
/// built in code, inside an <see cref="Animator"/> modifier or straight from game code. Every
/// solver reads world transforms FRESH from the local transforms (not the last baked matrices), so
/// it is correct whenever it runs.
/// </summary>
public static class IK
{
    /// <summary>
    /// Two-bone IK (thigh-shin-foot, upperarm-forearm-hand). Rotates <paramref name="upper"/> and
    /// <paramref name="lower"/> so <paramref name="end"/> reaches <paramref name="target"/> (world),
    /// bending toward <paramref name="pole"/> (a world point the knee/elbow should point at; null keeps
    /// the current bend plane). Out-of-reach targets get a straight limb pointing at them.
    /// Returns the remaining distance from the end joint to the target.
    /// </summary>
    public static float TwoBone(SimObject upper, SimObject lower, SimObject end, Vector3 target,
                                Vector3? pole = null, float weight = 1f,
                                IKEndRotation endRotation = IKEndRotation.KeepWorld,
                                Quaternion endWorldRotation = default)
    {
        var parentW = Rig.WorldMatrixOf(upper.Parent);
        var upperW = upper.Transform.GetMatrix() * parentW;
        var lowerW = Rig.WorldMatrixOf(lower);
        var endW = Rig.WorldMatrixOf(end);
        if (weight <= 0f)
            return Vector3.Distance(endW.Translation, target);

        Vector3 a = upperW.Translation, b = lowerW.Translation, c = endW.Translation;
        var qParent = upper.Parent != null ? Rig.RotationOf(parentW) : Quaternion.Identity;
        var qa = Rig.RotationOf(upperW);
        var qb = Rig.RotationOf(lowerW);
        var qcOriginal = Rig.RotationOf(endW);
        // Rotation from the upper joint to the lower joint's parent: identity for a direct chain,
        // the twist bones' rotation when there are nodes in between.
        var upperToLowerParent = Quaternion.Inverse(qa) * (lower.Parent != null ? Rig.WorldRotationOf(lower.Parent) : Quaternion.Identity);

        Vector3 ab = b - a, bc = c - b, at = target - a;
        float lab = ab.Length(), lcb = bc.Length(), lat = at.Length();
        if (lab < 1e-6f || lcb < 1e-6f || lat < 1e-6f)
            return Vector3.Distance(c, target);
        float lac = (c - a).Length();

        // 1. Open or close the middle joint so the limb spans exactly the target distance.
        float reach = Math.Clamp(lat, MathF.Abs(lab - lcb) + 1e-4f, lab + lcb - 1e-4f);
        float oldAngle = TriangleAngle(lac, lab, lcb);
        float newAngle = TriangleAngle(reach, lab, lcb);
        var axis = Vector3.Cross(ab, bc);
        if (axis.LengthSquared() < 1e-10f)
        {
            // Straight limb: no bend plane in the pose. Take it from the pole, then the target.
            if (pole.HasValue)
                axis = Vector3.Cross(pole.Value - a, bc);
            if (axis.LengthSquared() < 1e-10f)
                axis = Vector3.Cross(at, bc);
            if (axis.LengthSquared() < 1e-10f)
                axis = Vector3.Cross(bc, Vector3.UnitZ);
            if (axis.LengthSquared() < 1e-10f)
                axis = Vector3.Cross(bc, Vector3.UnitX);
            // With a pole, bend so the joint ends up on the pole's side.
            if (pole.HasValue && Vector3.Dot(Vector3.Cross(axis, ab), pole.Value - a) < 0f)
                axis = -axis;
        }
        axis = Vector3.Normalize(axis);
        var dB = Quaternion.CreateFromAxisAngle(axis, oldAngle - newAngle);
        qb = dB * qb;
        c = b + Vector3.Transform(c - b, dB);

        // 2. Swing the whole limb about the upper joint so it points at the target.
        var dA = FromTo(c - a, at);
        qa = dA * qa;
        qb = dA * qb;
        b = a + Vector3.Transform(b - a, dA);
        c = a + Vector3.Transform(c - a, dA);

        // 3. Twist about the shoulder/hip→end axis until the elbow/knee points at the pole.
        if (pole.HasValue)
        {
            var acN = Vector3.Normalize(c - a);
            var abP = (b - a) - acN * Vector3.Dot(b - a, acN);
            var ahP = (pole.Value - a) - acN * Vector3.Dot(pole.Value - a, acN);
            float maxReach = lab + lcb;
            if (abP.LengthSquared() > maxReach * maxReach * 1e-6f && ahP.LengthSquared() > 1e-10f)
            {
                abP = Vector3.Normalize(abP);
                ahP = Vector3.Normalize(ahP);
                float ang = MathF.Atan2(Vector3.Dot(Vector3.Cross(abP, ahP), acN), Vector3.Dot(abP, ahP));
                var dP = Quaternion.CreateFromAxisAngle(acN, ang);
                qa = dP * qa;
                qb = dP * qb;
            }
        }

        // 4. Back to local rotations, blended by weight.
        var ut = upper.Transform;
        var lt = lower.Transform;
        var newUpper = Quaternion.Normalize(Quaternion.Inverse(qParent) * qa);
        var newLower = Quaternion.Normalize(Quaternion.Inverse(qa * upperToLowerParent) * qb);
        ut.Orientation = weight >= 1f ? newUpper : Quaternion.Slerp(Rig.LocalRotation(ut), newUpper, weight);
        lt.Orientation = weight >= 1f ? newLower : Quaternion.Slerp(Rig.LocalRotation(lt), newLower, weight);
        ut.UseOrientation = true;
        lt.UseOrientation = true;

        if (endRotation != IKEndRotation.Inherit)
        {
            var want = endRotation == IKEndRotation.Target ? endWorldRotation : qcOriginal;
            var et = end.Transform;
            var parentNow = end.Parent != null ? Rig.WorldRotationOf(end.Parent) : Quaternion.Identity;
            var newEnd = Quaternion.Normalize(Quaternion.Inverse(parentNow) * want);
            et.Orientation = weight >= 1f ? newEnd : Quaternion.Slerp(Rig.LocalRotation(et), newEnd, weight);
            et.UseOrientation = true;
        }
        return Vector3.Distance(Rig.WorldPositionOf(end), target);
    }

    /// <summary>
    /// Turn <paramref name="joint"/> so its local <paramref name="localAxis"/> points at
    /// <paramref name="target"/>, never more than <paramref name="maxAngleDeg"/> away from its
    /// reference direction — the rest pose in its parent when <paramref name="restLocal"/> is given
    /// (a head limited relative to the chest), else the animated direction.
    /// </summary>
    public static void LookAt(SimObject joint, Vector3 target, Vector3 localAxis, float maxAngleDeg = 180f,
                              float weight = 1f, Quaternion? restLocal = null)
    {
        if (weight <= 0f)
            return;
        var w = Rig.WorldMatrixOf(joint);
        var pos = w.Translation;
        var q = Rig.RotationOf(w);
        var parentQ = joint.Parent != null ? Rig.WorldRotationOf(joint.Parent) : Quaternion.Identity;
        var want = target - pos;
        if (want.LengthSquared() < 1e-10f)
            return;
        want = Vector3.Normalize(want);
        var fwd = Vector3.Normalize(Vector3.Transform(localAxis, q));
        var reference = restLocal.HasValue
            ? Vector3.Normalize(Vector3.Transform(localAxis, parentQ * restLocal.Value))
            : fwd;
        want = ClampDirection(reference, want, maxAngleDeg * Rig.Deg2Rad);
        var dq = FromTo(fwd, want);
        if (weight < 1f)
            dq = Quaternion.Slerp(Quaternion.Identity, dq, weight);
        var t = joint.Transform;
        t.Orientation = Quaternion.Normalize(Quaternion.Inverse(parentQ) * (dq * q));
        t.UseOrientation = true;
    }

    /// <summary>Limit unit direction <paramref name="dir"/> to a cone of <paramref name="maxAngle"/>
    /// radians around unit <paramref name="axis"/>.</summary>
    public static Vector3 ClampDirection(Vector3 axis, Vector3 dir, float maxAngle)
    {
        float cos = Math.Clamp(Vector3.Dot(axis, dir), -1f, 1f);
        float ang = MathF.Acos(cos);
        if (ang <= maxAngle)
            return dir;
        var rotAxis = Vector3.Cross(axis, dir);
        if (rotAxis.LengthSquared() < 1e-10f)
        {
            rotAxis = Vector3.Cross(axis, Vector3.UnitY);
            if (rotAxis.LengthSquared() < 1e-10f)
                rotAxis = Vector3.Cross(axis, Vector3.UnitX);
        }
        return Vector3.Transform(axis, Quaternion.CreateFromAxisAngle(Vector3.Normalize(rotAxis), maxAngle));
    }

    /// <summary>Shortest rotation taking direction <paramref name="from"/> to <paramref name="to"/>.</summary>
    public static Quaternion FromTo(Vector3 from, Vector3 to)
    {
        float lf = from.Length(), lt = to.Length();
        if (lf < 1e-9f || lt < 1e-9f)
            return Quaternion.Identity;
        from /= lf;
        to /= lt;
        float d = Vector3.Dot(from, to);
        if (d >= 1f - 1e-7f)
            return Quaternion.Identity;
        if (d <= -1f + 1e-7f)
        {
            var axis = Vector3.Cross(Vector3.UnitX, from);
            if (axis.LengthSquared() < 1e-8f)
                axis = Vector3.Cross(Vector3.UnitY, from);
            return Quaternion.CreateFromAxisAngle(Vector3.Normalize(axis), MathF.PI);
        }
        var c = Vector3.Cross(from, to);
        return Quaternion.Normalize(new Quaternion(c.X, c.Y, c.Z, 1f + d));
    }

    /// <summary>Angle (radians) opposite side <paramref name="a"/> in a triangle with sides a, b, c.</summary>
    private static float TriangleAngle(float a, float b, float c)
        => MathF.Acos(Math.Clamp((b * b + c * c - a * a) / (2f * b * c), -1f, 1f));
}

/// <summary>
/// Two-bone IK as a pose modifier — set <see cref="Target"/> (and optionally a pole) and the limb
/// reaches for it every frame after the animation is mixed.
///
/// <code>
/// var reach = anim.AddTwoBoneIK("upperarm_r", "forearm_r", "hand_r");
/// reach.PoleLocal = new Vector3(-0.3f, 1.2f, -0.6f);    // elbow back and out, character space
/// // per frame:
/// reach.Target = cup.Position;  reach.Weight = 1;
/// </code>
/// Usable without an Animator: construct with SimObjects and call <see cref="Solve"/>.
/// </summary>
public sealed class TwoBoneIK : IPoseModifier
{
    public bool Enabled { get; set; } = true;

    /// <summary>World-space point the end joint should reach.</summary>
    public Vector3 Target;
    /// <summary>Follow this object instead of <see cref="Target"/>.</summary>
    public SimObject? TargetObject;

    /// <summary>World-space point the knee/elbow bends toward.</summary>
    public Vector3? Pole;
    /// <summary>Pole in the CHARACTER's space (the Animator owner, or <see cref="Root"/>) — turns
    /// with the character. Takes precedence over <see cref="Pole"/>.</summary>
    public Vector3? PoleLocal;
    /// <summary>Bend toward this object. Takes precedence over both.</summary>
    public SimObject? PoleObject;

    /// <summary>0..1 blend between the animated and the solved limb.</summary>
    public float Weight = 1f;

    public IKEndRotation EndRotation = IKEndRotation.KeepWorld;
    /// <summary>World rotation for the end joint when <see cref="EndRotation"/> is Target.</summary>
    public Quaternion TargetRotation = Quaternion.Identity;

    /// <summary>Character root for <see cref="PoleLocal"/> when solving outside an Animator.</summary>
    public SimObject? Root;

    /// <summary>Distance from the end joint to the target after the last solve.</summary>
    public float LastError
    {
        get; private set;
    }

    private readonly string? _u, _l, _e;
    public SimObject? Upper
    {
        get; private set;
    }
    public SimObject? Lower
    {
        get; private set;
    }
    public SimObject? End
    {
        get; private set;
    }

    public TwoBoneIK(string upper, string lower, string end)
    {
        _u = upper;
        _l = lower;
        _e = end;
    }
    public TwoBoneIK(SimObject upper, SimObject lower, SimObject end)
    {
        Upper = upper;
        Lower = lower;
        End = end;
    }

    public void Apply(Animator animator, float dt)
    {
        if (Upper == null)
        {
            var rig = animator.Rig;
            Upper = rig[_u!];
            Lower = rig[_l!];
            End = rig[_e!];
            if (Upper == null || Lower == null || End == null)
            {
                Console.Error.WriteLine($"[anim] TwoBoneIK: missing joint(s) among {_u}/{_l}/{_e} on '{animator.Owner?.Name}' — disabled.");
                Enabled = false;
                return;
            }
        }
        Root ??= animator.Owner;
        Solve();
    }

    /// <summary>Solve now (standalone use).</summary>
    public void Solve()
    {
        if (Upper == null || Lower == null || End == null)
            return;
        var target = TargetObject != null ? Rig.WorldPositionOf(TargetObject) : Target;
        Vector3? pole = Pole;
        if (PoleObject != null)
            pole = Rig.WorldPositionOf(PoleObject);
        else if (PoleLocal.HasValue && Root != null)
            pole = Vector3.Transform(PoleLocal.Value, Rig.WorldMatrixOf(Root));
        LastError = IK.TwoBone(Upper, Lower, End, target, pole, Weight, EndRotation, TargetRotation);
    }
}

/// <summary>
/// Aim a joint — or a chain sharing the turn (spine, neck, head) — at a target, each joint limited
/// to <see cref="MaxAngle"/> from its rest direction inside its parent.
///
/// <code>
/// var look = anim.AddLookAt(("chest", 0.25f), ("neck", 0.35f), ("head", 1f));
/// look.TargetObject = player;  look.MaxAngle = 60;  look.Smoothing = 8;
/// </code>
/// Each joint turns its <c>share</c> of what is left, so the last joint (share 1) finishes the aim.
/// </summary>
public sealed class LookAtIK : IPoseModifier
{
    public bool Enabled { get; set; } = true;
    public Vector3 Target;
    public SimObject? TargetObject;
    /// <summary>The joint-local axis that should point at the target (+Z = forward for the
    /// engine's humanoid and for most code-built rigs; many glTF heads use +Z too).</summary>
    public Vector3 Forward = Vector3.UnitZ;
    /// <summary>Per-joint limit in degrees from the joint's rest direction.</summary>
    public float MaxAngle = 70f;
    public float Weight = 1f;
    /// <summary>Exponential smoothing of the aim point, per second (0 = snap).</summary>
    public float Smoothing;

    private readonly (string? Name, SimObject? Obj, float Share)[] _chain;
    private SimObject[]? _joints;
    private Quaternion[]? _rest;
    private Vector3 _aim;
    private bool _hasAim;

    public LookAtIK(params (string joint, float share)[] chain)
        => _chain = chain.Select(c => ((string?)c.joint, (SimObject?)null, c.share)).ToArray();

    public LookAtIK(params (SimObject joint, float share)[] chain)
    {
        _chain = chain.Select(c => ((string?)null, (SimObject?)c.joint, c.share)).ToArray();
        _joints = chain.Select(c => c.joint).ToArray();
        _rest = _joints.Select(j => Rig.LocalRotation(j.Transform)).ToArray();
    }

    public void Apply(Animator animator, float dt)
    {
        if (_joints == null)
        {
            var rig = animator.Rig;
            var js = new SimObject[_chain.Length];
            var rest = new Quaternion[_chain.Length];
            for (int i = 0; i < _chain.Length; i++)
            {
                int idx = rig.IndexOf(_chain[i].Name!);
                if (idx < 0)
                {
                    Console.Error.WriteLine($"[anim] LookAt: no joint '{_chain[i].Name}' on '{animator.Owner?.Name}' — disabled.");
                    Enabled = false;
                    return;
                }
                js[i] = rig[idx];
                rest[i] = rig.RestRotation(idx);
            }
            _joints = js;
            _rest = rest;
        }
        Solve(dt);
    }

    /// <summary>Solve now (standalone use); <paramref name="dt"/> drives <see cref="Smoothing"/>.</summary>
    public void Solve(float dt = 0f)
    {
        if (_joints == null || _rest == null)
            return;
        var target = TargetObject != null ? Rig.WorldPositionOf(TargetObject) : Target;
        if (!_hasAim || Smoothing <= 0f)
            _aim = target;                       // first frame, or no smoothing: snap
        else if (dt > 0f)
            _aim = Vector3.Lerp(_aim, target, 1f - MathF.Exp(-Smoothing * dt));
        _hasAim = true;

        for (int i = 0; i < _joints.Length; i++)
        {
            float share = Math.Clamp(_chain[i].Share, 0f, 1f) * Weight;
            IK.LookAt(_joints[i], _aim, Forward, MaxAngle, share, _rest[i]);
        }
    }
}

/// <summary>
/// Foot planting on uneven ground: probes the ground under each animated foot, raises or lowers
/// the foot by the terrain height there (keeping the animation's own lift during a step), lowers the
/// hips when a foot must reach below the character's origin, solves each leg with two-bone IK, and
/// tilts the feet to the ground normal.
///
/// <code>
/// var feet = anim.AddFootPlanting(hips: "hips");
/// feet.AddLeg("thigh_l", "shin_l", "foot_l");
/// feet.AddLeg("thigh_r", "shin_r", "foot_r");
/// // ground comes from PhysicsWorld colliders by default; or supply your own:
/// feet.Ground = (from, depth) => terrain.Height(from.X, from.Z) is var y ? (true, y, Vector3.UnitY) : default;
/// </code>
/// The character's origin is taken as its feet (as for <see cref="CharacterController"/>): keep the
/// root on the HIGHER ground and let planting lower the hips for the other foot.
/// </summary>
public sealed class FootPlanting : IPoseModifier
{
    public sealed class Leg
    {
        internal readonly string? UpperName, LowerName, FootName;
        public SimObject? Upper, Lower, Foot;
        /// <summary>Smoothed vertical offset applied to this foot (ground height under it, relative to the root).</summary>
        public float Offset
        {
            get; internal set;
        }
        /// <summary>Smoothed ground normal under the foot.</summary>
        public Vector3 Normal { get; internal set; } = Vector3.UnitY;
        public bool Grounded
        {
            get; internal set;
        }
        /// <summary>Where the foot ended up after the last solve, and the target it aimed for.</summary>
        public Vector3 SolvedPosition
        {
            get; internal set;
        }
        public Vector3 TargetPosition
        {
            get; internal set;
        }
        public float LastError
        {
            get; internal set;
        }
        internal Vector3 AnimPos;
        internal Quaternion AnimRot;
        internal Leg(string u, string l, string f)
        {
            UpperName = u;
            LowerName = l;
            FootName = f;
        }
        internal Leg(SimObject u, SimObject l, SimObject f)
        {
            Upper = u;
            Lower = l;
            Foot = f;
        }
    }

    public bool Enabled { get; set; } = true;
    public float Weight = 1f;

    /// <summary>Ground probe: (start point, search distance down) → hit, height, normal. Defaults to
    /// <see cref="PhysicsWorld.GroundHeight"/> (colliders only — a purely visual mesh is invisible to it).</summary>
    public Func<Vector3, float, (bool hit, float y, Vector3 normal)>? Ground;
    /// <summary>Collider to ignore with the default probe (the character's own capsule).</summary>
    public Collider? IgnoreCollider;

    /// <summary>Start probing this far above the root plane (plus any foot lift).</summary>
    public float ProbeHeight = 0.7f;
    /// <summary>Search this far below the root plane.</summary>
    public float ProbeDepth = 0.8f;
    public float MaxStepUp = 0.6f, MaxStepDown = 0.6f;
    /// <summary>Exponential smoothing of offsets and normals, per second.</summary>
    public float Smoothing = 14f;
    public bool AlignToGround = true;
    public float MaxFootTilt = 35f;
    /// <summary>Direction the knees point, in character space.</summary>
    public Vector3 KneeForward = Vector3.UnitZ;
    /// <summary>Character root (feet plane) when used without an Animator.</summary>
    public SimObject? Root;

    public readonly List<Leg> Legs = new();
    private readonly string? _hipsName;
    public SimObject? Hips
    {
        get; set;
    }

    /// <summary>Current (smoothed) hip drop, metres (≤ 0).</summary>
    public float HipOffset
    {
        get; private set;
    }
    private bool _primed;

    public FootPlanting(string? hips = null) => _hipsName = hips;
    public FootPlanting(SimObject? hips) => Hips = hips;

    public Leg AddLeg(string upper, string lower, string foot)
    {
        var l = new Leg(upper, lower, foot);
        Legs.Add(l);
        return l;
    }
    public Leg AddLeg(SimObject upper, SimObject lower, SimObject foot)
    {
        var l = new Leg(upper, lower, foot);
        Legs.Add(l);
        return l;
    }

    public void Apply(Animator animator, float dt)
    {
        var rig = animator.Rig;
        if (Hips == null && _hipsName != null)
            Hips = rig[_hipsName];
        foreach (var leg in Legs)
        {
            if (leg.Upper != null)
                continue;
            leg.Upper = rig[leg.UpperName!];
            leg.Lower = rig[leg.LowerName!];
            leg.Foot = rig[leg.FootName!];
            if (leg.Upper == null || leg.Lower == null || leg.Foot == null)
            {
                Console.Error.WriteLine($"[anim] FootPlanting: missing joint(s) {leg.UpperName}/{leg.LowerName}/{leg.FootName} — disabled.");
                Enabled = false;
                return;
            }
        }
        Root ??= animator.Owner;
        Solve(dt);
    }

    /// <summary>Solve now (standalone use).</summary>
    public void Solve(float dt)
    {
        if (Root == null || Legs.Count == 0)
            return;
        var rootW = Rig.WorldMatrixOf(Root);
        float rootY = rootW.Translation.Y;
        var rootRot = Rig.RotationOf(rootW);
        // First frame snaps; afterwards offsets ease, so a foot stepping onto a ledge rises rather than
        // teleports. dt = 0 (a Seek/Evaluate) holds the smoothed state.
        float k;
        if (!_primed || Smoothing <= 0f)
            k = 1f;
        else
            k = dt > 0f ? 1f - MathF.Exp(-Smoothing * dt) : 0f;
        _primed = true;

        float lowest = 0f;
        foreach (var leg in Legs)
        {
            if (leg.Foot == null)
                continue;
            var fw = Rig.WorldMatrixOf(leg.Foot);
            leg.AnimPos = fw.Translation;
            leg.AnimRot = Rig.RotationOf(fw);

            float lift = MathF.Max(0f, leg.AnimPos.Y - rootY);
            var from = new Vector3(leg.AnimPos.X, rootY + ProbeHeight + lift, leg.AnimPos.Z);
            float depth = ProbeHeight + lift + ProbeDepth;
            var (hit, gy, n) = Probe(from, depth);
            float want = hit ? Math.Clamp(gy - rootY, -MaxStepDown, MaxStepUp) : 0f;
            var wantN = hit && n.LengthSquared() > 1e-6f ? Vector3.Normalize(n) : Vector3.UnitY;
            leg.Grounded = hit;
            leg.Offset += (want - leg.Offset) * k;
            var nn = Vector3.Lerp(leg.Normal, wantN, k);
            leg.Normal = nn.LengthSquared() > 1e-8f ? Vector3.Normalize(nn) : Vector3.UnitY;
            lowest = MathF.Min(lowest, leg.Offset);
        }

        // The hips drop for the lowest foot — a leg can't stretch, so a foot below the root plane is
        // only reachable by bringing the pelvis down to it.
        HipOffset = lowest;
        if (Hips != null && HipOffset < 0f && Weight > 0f)
            Rig.SetWorldPosition(Hips, Rig.WorldPositionOf(Hips) + new Vector3(0f, HipOffset * Weight, 0f));

        var kneeDir = Vector3.Transform(KneeForward, rootRot);
        foreach (var leg in Legs)
        {
            if (leg.Upper == null || leg.Lower == null || leg.Foot == null)
                continue;
            var target = leg.AnimPos + new Vector3(0f, leg.Offset, 0f);
            leg.TargetPosition = target;
            var knee = Rig.WorldPositionOf(leg.Lower);
            var pole = knee + kneeDir;
            var rot = leg.AnimRot;
            if (AlignToGround)
            {
                var n = IK.ClampDirection(Vector3.UnitY, leg.Normal, MaxFootTilt * Rig.Deg2Rad);
                rot = IK.FromTo(Vector3.UnitY, n) * leg.AnimRot;
            }
            leg.LastError = IK.TwoBone(leg.Upper, leg.Lower, leg.Foot, target, pole, Weight, IKEndRotation.Target, rot);
            leg.SolvedPosition = Rig.WorldPositionOf(leg.Foot);
        }
    }

    private (bool, float, Vector3) Probe(Vector3 from, float depth)
    {
        if (Ground != null)
            return Ground(from, depth);
        if (PhysicsWorld.GroundHeight(from, depth, out float y, out var n, ignore: IgnoreCollider))
            return (true, y, n);
        return (false, 0f, Vector3.UnitY);
    }
}
