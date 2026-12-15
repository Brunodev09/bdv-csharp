// [malleus-physics] The engine's ragdoll SYSTEM, for any skinned skeleton (not only MALLEUS):
//   RagdollSkeleton   the bones: parents (topological), rest pivots and rest rotations (model space)
//   RagdollProfile    which bones are bodies (a RagdollDef: shapes, masses, anatomical limits), chains a part spreads over,
//                     settle thresholds
//   PoseHistory       the last two animated poses (model transforms + the node's world matrix + times): the motion at a switch
//   RagdollController switch from animation to ragdoll keeping the pose and the velocities; powered drives that follow an
//                     animation pose (hit reactions, stumbles), a kinematic root (partial ragdoll); settle detection and the
//                     final pose; grabs (a hand pulled to a point) and ropes (a body hanging from a point); the pose read
//                     back for every bone (model transforms, or bone-local rotations), and written into a Skin pose buffer
//   PoseBlend         recovery blends: from a captured pose through stage poses (a get-up from the back or the front)
// The game keeps its profiles (which bodies, which limits) and its gameplay (who goes limp when, what a corpse is, sounds).
using System.Numerics;

namespace BdvEngine.Dynamics;

/// <summary>A skeleton as the ragdoll system sees it: parents (parents before children), rest pivots and rest rotations of
/// every bone in model space (identity rotations for rigs authored with bone-aligned rest frames).</summary>
public sealed class RagdollSkeleton
{
    public readonly int[] Parents;
    public readonly Vector3[] RestPivot;
    public readonly Quaternion[] RestRot;
    /// <summary>Rest offset of each bone's pivot from its parent's, in the parent's frame.</summary>
    public readonly Vector3[] RestOffset;
    public int Count => Parents.Length;
    public RagdollSkeleton(int[] parents, Vector3[] restPivot, Quaternion[]? restRot = null)
    {
        Parents = parents;
        RestPivot = restPivot;
        RestRot = restRot ?? Enumerable.Repeat(Quaternion.Identity, parents.Length).ToArray();
        RestOffset = new Vector3[parents.Length];
        for (int b = 0; b < parents.Length; b++)
        {
            int p = parents[b];
            if (p >= b)
                throw new ArgumentException("ragdoll skeleton: parents must come before their children");
            RestOffset[b] = p < 0 ? restPivot[b] : Vector3.Transform(restPivot[b] - restPivot[p], Quaternion.Conjugate(RestRot[p]));
        }
    }

    /// <summary>Forward kinematics: bone-local rotations (relative to the parent, rest = the rest local) and the root pivot →
    /// model rotations and pivots, using the rest offsets.</summary>
    public void Fk(ReadOnlySpan<Quaternion> local, Vector3 rootPivot, Span<Quaternion> mq, Span<Vector3> mp)
    {
        for (int b = 0; b < Parents.Length; b++)
        {
            int p = Parents[b];
            if (p < 0)
            {
                mq[b] = local[b];
                mp[b] = b == 0 ? rootPivot : RestPivot[b];
                continue;
            }
            mq[b] = mq[p] * local[b];
            mp[b] = mp[p] + Vector3.Transform(RestOffset[b], mq[p]);
        }
    }
    /// <summary>Model rotations → bone-local rotations.</summary>
    public void ToLocal(ReadOnlySpan<Quaternion> mq, Span<Quaternion> local)
    {
        for (int b = 0; b < Parents.Length; b++)
        {
            int p = Parents[b];
            local[b] = p < 0 ? mq[b] : Quaternion.Normalize(Quaternion.Conjugate(mq[p]) * mq[b]);
        }
    }
    /// <summary>A pose into a Skin pose buffer (palette = current model transform × inverse rest transform).</summary>
    public void WriteSkin(Skin skin, ReadOnlySpan<Quaternion> mq, ReadOnlySpan<Vector3> mp)
    {
        var pal = skin.JointMatrices;
        int n = Math.Min(pal.Length, Parents.Length);
        for (int b = 0; b < n; b++)
        {
            var q = mq[b] * Quaternion.Conjugate(RestRot[b]);
            var m = Matrix4x4.CreateFromQuaternion(q);
            m.Translation = mp[b] - Vector3.Transform(RestPivot[b], q);
            pal[b] = m;
        }
        skin.PoseVersion++;
    }
}

/// <summary>Which bones of a skeleton are bodies, and how the rest ride along.</summary>
public sealed class RagdollProfile
{
    public readonly RagdollSkeleton Skeleton;
    public readonly RagdollDef Def;
    /// <summary>Bone of each part (the body's frame is that bone's frame: its pivot and rotation).</summary>
    public readonly int[] PartBone;
    /// <summary>Part of each bone, −1 for bones that ride along.</summary>
    public readonly int[] BonePart;
    /// <summary>Parts whose rotation is shared out over a chain of bones (a neck part bending the neck and the head):
    /// the part's bone first, then the chain; weights sum to 1.</summary>
    public readonly List<(int Part, int[] Bones, float[] Weights)> Spread = new();
    /// <summary>Settling: every part slower than this (m/s, with the spin) for SettleTime seconds, or MaxAge.</summary>
    public float SettleSpeed = 0.15f, SettleTime = 0.6f, MaxAge = 12;
    /// <summary>[malleus-physics] Beyond these for WildTime seconds the bodies are taken to have gone wild (see
    /// <see cref="RagdollController.Unstable"/>): a part (or its rim: spin × its size) faster than WildSpeed m/s — far past a
    /// fall's ≈ 12 — or spinning past WildSpin rad/s (a thin limb rolling on the ground spins fast, legitimately).</summary>
    public float WildSpeed = 35, WildSpin = 600, WildTime = 0.25f;
    /// <summary>The trunk parts (their impacts count as the body's landing).</summary>
    public int TrunkParts = 1;
    public RagdollProfile(RagdollSkeleton skeleton, RagdollDef def, int[] partBone)
    {
        Skeleton = skeleton;
        Def = def;
        PartBone = partBone;
        BonePart = Enumerable.Repeat(-1, skeleton.Count).ToArray();
        for (int i = 0; i < partBone.Length; i++)
            BonePart[partBone[i]] = i;
        for (int i = 0; i < def.Parts.Length; i++)
        {
            def.Parts[i].RestPos = skeleton.RestPivot[partBone[i]];
            def.Parts[i].RestRot = skeleton.RestRot[partBone[i]];
        }
    }
    public RagdollProfile SpreadOver(int part, int[] bones, float[] weights)
    {
        Spread.Add((part, bones, weights));
        return this;
    }
}

/// <summary>The pose a skeleton was drawn in before the current one (model transforms, the node's world matrix, the time):
/// what a switch to the ragdoll takes the velocities from. Record each drawn pose before the next; allocation-free.</summary>
public sealed class PoseHistory
{
    public readonly Quaternion[] Q; public readonly Vector3[] P; public Matrix4x4 Node; public double T = -1;
    public PoseHistory(int bones)
    {
        Q = new Quaternion[bones];
        P = new Vector3[bones];
    }
    public void Record(ReadOnlySpan<Quaternion> mq, ReadOnlySpan<Vector3> mp, in Matrix4x4 node, double time)
    {
        mq.CopyTo(Q);
        mp.CopyTo(P);
        Node = node;
        T = time;
    }
}

/// <summary>
/// A ragdoll on a skeleton, in a <see cref="DynamicsWorld"/>. One per animated character that can go limp; reusable.
/// <code>
/// var rc = new RagdollController(world, profile);
/// rc.Begin(modelRot, modelPos, nodeWorld, now, history, extraVelocity);   // the pose and the motion it has now
/// rc.Tick(dt, world.Alpha);                                           // each frame
/// rc.ModelPose(nodeWorld, mq, mp);  /  rc.LocalPose(nodeWorld, local, out root);   skeleton.WriteSkin(skin, mq, mp);
/// rc.Drive(animModelRot, 6, 0.7f, 140);  rc.SetRootKinematic(true); rc.MoveRoot(pivot, rot, dt);   // powered / partial
/// if (rc.Settled) { rc.ModelPose(…); rc.End(); }                      // the final pose, for a corpse
/// rc.Grab(part, anchor, target);  rc.Rope(part, anchor, top, length);  rc.Cut();
/// </code>
/// </summary>
public sealed class RagdollController
{
    public readonly DynamicsWorld World;
    public readonly RagdollProfile Profile;
    public Ragdoll? Bodies
    {
        get; private set;
    }
    public bool Active => Bodies != null;
    public float Scale { get; private set; } = 1;
    public float Age => Bodies?.Age ?? 0;
    public float StillTime => Bodies?.StillTime ?? 0;
    /// <summary>The hardest hit of a trunk part since <see cref="Begin"/> (m/s): a fall's landing.</summary>
    public float MaxHit
    {
        get; private set;
    }
    public readonly Vector3[] PartPos;
    public readonly Quaternion[] PartRot;
    /// <summary>[malleus-physics] The bodies went wild (a part faster than <see cref="RagdollProfile.WildSpeed"/> / spinning past
    /// <see cref="RagdollProfile.WildSpin"/> for <see cref="RagdollProfile.WildTime"/>, or put back by the world): the pose is
    /// held at the last sane one and the ragdoll counts as settled, so its owner ends it there. Never a cost that grows.</summary>
    public bool Unstable
    {
        get; private set;
    }
    /// <summary>Ragdolls that went wild (ever; diagnostics).</summary>
    public static int Unstables;
    private readonly Vector3[] _sanePos; private readonly Quaternion[] _saneRot; private float _wildT; private bool _sane;
    private readonly Quaternion[] _lq, _scratchQ; private readonly Vector3[] _lp;
    private readonly bool[] _spreadBone;
    private readonly JointId[] _grab; private JointId _rope = JointId.None; private int _ropePart = -1;
    private readonly Quaternion[] _driveLocal;

    public RagdollController(DynamicsWorld world, RagdollProfile profile)
    {
        World = world;
        Profile = profile;
        int nb = profile.Skeleton.Count, np = profile.Def.Parts.Length;
        PartPos = new Vector3[np];
        PartRot = new Quaternion[np];
        _grab = Enumerable.Repeat(JointId.None, np).ToArray();
        _driveLocal = new Quaternion[np];
        _sanePos = new Vector3[np];
        _saneRot = new Quaternion[np];
        _lq = new Quaternion[nb];
        _lp = new Vector3[nb];
        _scratchQ = new Quaternion[nb];
        _spreadBone = new bool[nb];
        _sevRel = new Quaternion[np]; _vRot = new Quaternion[np];   // [mal1211-gore]
        foreach (var (_, bones, _) in profile.Spread)
        for (int k = 1; k < bones.Length; k++)
            _spreadBone[bones[k]] = true;
    }

    /// <summary>Go limp from this pose (model transforms of every bone, the node's world matrix — uniform scale), moving as
    /// the history says (or still), plus <paramref name="extraVelocity"/>.</summary>
    public void Begin(ReadOnlySpan<Quaternion> mq, ReadOnlySpan<Vector3> mp, in Matrix4x4 node, double now = 0, PoseHistory? history = null, Vector3 extraVelocity = default, uint category = 1, uint mask = uint.MaxValue, float buoyancy = 1, Vector3 extraSpin = default)
    {
        End();
        _severed = _frozen = 0;   // [mal1211-gore] (End keeps them: the last pose stays readable until the next Begin)
        Unstable = false;
        _wildT = 0;
        _sane = false;
        var sk = Profile.Skeleton;
        int nb = sk.Count, np = Profile.PartBone.Length;
        Matrix4x4.Decompose(node, out var sc, out var nq, out _);
        Scale = sc.X;
        MaxHit = 0;
        // the bones' poses relative to their parents, as they are now (the bones that ride along keep them)
        for (int b = 0; b < nb; b++)
        {
            int p = sk.Parents[b];
            if (p < 0)
            {
                _lq[b] = mq[b];
                _lp[b] = mp[b];
                continue;
            }
            var ip = Quaternion.Conjugate(mq[p]);
            _lq[b] = Quaternion.Normalize(ip * mq[b]);
            _lp[b] = Vector3.Transform(mp[b] - mp[p], ip);
        }
        Span<Vector3> pos = stackalloc Vector3[np];
        Span<Quaternion> rot = stackalloc Quaternion[np];
        Span<Vector3> vel = stackalloc Vector3[np];
        Span<Vector3> av = stackalloc Vector3[np];
        bool moving = history != null && history.T >= 0 && now > history.T && now - history.T < 0.5;
        float pdt = moving ? (float)(now - history!.T) : 1;
        var nq0 = Quaternion.Identity;
        if (moving)
            Matrix4x4.Decompose(history!.Node, out _, out nq0, out _);
        for (int i = 0; i < np; i++)
        {
            int b = Profile.PartBone[i];
            pos[i] = Vector3.Transform(mp[b], node);
            rot[i] = Quaternion.Normalize(nq * mq[b]);
            vel[i] = extraVelocity;
            av[i] = Vector3.Zero;
            if (moving)
            {
                var pp = Vector3.Transform(history!.P[b], history.Node);
                var qp = Quaternion.Normalize(nq0 * history.Q[b]);
                var v = (pos[i] - pp) / pdt;
                if (v.LengthSquared() > 144)
                    v = Vector3.Normalize(v) * 12;
                var w = QMath.ToRotationVector(rot[i] * Quaternion.Conjugate(qp)) / pdt;
                if (w.LengthSquared() > 400)
                    w = Vector3.Normalize(w) * 20;
                vel[i] += v;
                av[i] = w;
            }
        }
        if (extraSpin != Vector3.Zero)
        for (int i = 0; i < np; i++)
        {
            vel[i] += Vector3.Cross(extraSpin, pos[i] - pos[0]);
            av[i] += extraSpin;
        }
        Bodies = new Ragdoll(World, Profile.Def, Scale, pos, rot, vel, av, category, mask, buoyancy);
        pos.CopyTo(PartPos);
        rot.CopyTo(PartRot);
    }

    /// <summary>Each frame: the parts' poses (between the last two steps by alpha), the stillness, the trunk's hardest hit.</summary>
    public float Tick(float dt, float alpha = 1)
    {
        var r = Bodies;
        if (r == null)
            return 0;
        if (Unstable)
            return 0;
        r.Read(PartPos, PartRot, alpha);
        float speed = r.Tick(dt, Profile.SettleSpeed);
        if (CollideApart && r.StartOverlaps > 0)
            r.CollideApart();   // [malleus-rites]
        // [malleus-physics] sane or wild: the last sane pose is kept; wild for long enough (or a part put back by the world)
        // and the ragdoll stops there
        bool wild = false, recovered = false;
        for (int i = 0; i < r.Bodies.Length; i++)
        {
            ref var b = ref World.Body(r.Bodies[i]);
            if (b.Recovered)
            {
                recovered = true;
                b.Recovered = false;
            }
            float wl = b.AngularVelocity.Length();   // (a thin limb may roll fast: its rim's speed is what tells a blow-up)
            if (b.LinearVelocity.LengthSquared() > Profile.WildSpeed * Profile.WildSpeed || wl * b.BoundRadius > Profile.WildSpeed || wl > Profile.WildSpin)
                wild = true;
        }
        if (!wild && !recovered)
        {
            _wildT = 0;
            _sane = true;
            PartPos.CopyTo(_sanePos, 0);
            PartRot.CopyTo(_saneRot, 0);
        }
        else
        {
            _wildT += dt;
            if (recovered || _wildT > Profile.WildTime)
            {
                Unstable = true;
                Unstables++;
                if (_sane)
                {
                    _sanePos.CopyTo(PartPos, 0);
                    _saneRot.CopyTo(PartRot, 0);
                }
                return 0;
            }
        }
        var imps = World.Impacts;
        for (int k = 0; k < imps.Count; k++)
        {
            var im = imps[k];
            if (!World.IsValid(im.A))
                continue;
            ref var b = ref World.Body(im.A);
            if (b.Group != r.Group || b.User >= Profile.TrunkParts)
                continue;
            if (im.Speed > MaxHit)
                MaxHit = im.Speed;
        }
        return speed;
    }
    /// <summary>[malleus-rites] Parts that overlapped where it started collide again once they have come apart (see
    /// <see cref="Ragdoll.CollideApart"/>); off by default (a fall keeps the overlaps it began with ignored).</summary>
    public bool CollideApart;
    /// <summary>At rest (and nothing holds it).</summary>
    public bool Settled => Bodies != null && (Unstable || Held < 0 && (Bodies.StillTime > Profile.SettleTime || Bodies.Age > Profile.MaxAge));
    /// <summary>The first part held by a grab, −1 none.</summary>
    public int Held
    {
        get
        {
            for (int i = 0; i < _grab.Length; i++)
            if (!_grab[i].IsNone)
                return i;
            return -1;
        }
    }
    public bool OnRope => !_rope.IsNone;

    /// <summary>This group's impacts this step (filters <see cref="DynamicsWorld.Impacts"/>): for the game's sounds.</summary>
    public int Impacts(List<Impact> into)
    {
        into.Clear();
        var r = Bodies;
        if (r == null)
            return 0;
        foreach (var im in World.Impacts)
        {
            if (World.IsValid(im.A) && World.Body(im.A).Group == r.Group)
                into.Add(im);
        }
        return into.Count;
    }
    /// <summary>The part an impact hit (its index in the profile).</summary>
    public int PartOf(BodyId id) => World.IsValid(id) ? World.Body(id).User : -1;

    /// <summary>The pose now in a node's model space, every bone: the parts from the bodies (their pivots from their
    /// parents, so the limbs never part), spread chains shared out, the rest riding along as they were.</summary>
    public void ModelPose(in Matrix4x4 node, Span<Quaternion> mq, Span<Vector3> mp)
    {
        var sk = Profile.Skeleton;
        int nb = sk.Count;
        Matrix4x4.Decompose(node, out _, out var nq, out _);
        Matrix4x4.Invert(node, out var inv);
        var nqc = Quaternion.Conjugate(nq);
        // [mal1211-gore] parts cut off whose bones stay with the stump: the rotation they had on their parent when cut
        var prot = PartRot.AsSpan();
        if (_frozen != 0)
        {
            var parts = Profile.Def.Parts;
            for (int i = 0; i < parts.Length; i++)
                _vRot[i] = (_frozen >> i & 1) != 0 && parts[i].Parent >= 0 ? Quaternion.Normalize(_vRot[parts[i].Parent] * _sevRel[i]) : PartRot[i];
            prot = _vRot;
        }
        for (int b = 0; b < nb; b++)
        {
            int p = sk.Parents[b], part = Profile.BonePart[b];
            if (_spreadBone[b])
                continue;   // set with its chain
            if (part >= 0)
            {
                var rot = Quaternion.Normalize(nqc * prot[part]);
                if (p < 0)
                {
                    mq[b] = rot;
                    mp[b] = Vector3.Transform(PartPos[part], inv);
                    continue;
                }
                // [mal1211-gore] the first bone of a part cut off to fly with its bones: where the part is, not where its parent would put it
                if (_severed != 0 && (_severed >> part & 1) != 0 && (_frozen >> part & 1) == 0 && Profile.BonePart[p] != part)
                    mp[b] = Vector3.Transform(PartPos[part], inv);
                else
                    mp[b] = mp[p] + Vector3.Transform(_lp[b], mq[p]);
                int si = SpreadOf(part);
                if (si < 0)
                {
                    mq[b] = rot;
                    continue;
                }
                var (_, bones, w) = Profile.Spread[si];
                var rel = Quaternion.Normalize(Quaternion.Conjugate(mq[p]) * rot);
                var cur = mq[p];
                for (int k = 0; k < bones.Length; k++)
                {
                    int cb = bones[k];
                    if (k > 0)
                        mp[cb] = mp[bones[k - 1]] + Vector3.Transform(_lp[cb], cur);
                    cur = cur * Quaternion.Slerp(Quaternion.Identity, rel, w[k]);
                    mq[cb] = cur;
                }
                continue;
            }
            if (p < 0)
            {
                mq[b] = _lq[b];
                mp[b] = _lp[b];
                continue;
            }
            mq[b] = mq[p] * _lq[b];
            mp[b] = mp[p] + Vector3.Transform(_lp[b], mq[p]);
        }
    }
    private int SpreadOf(int part)
    {
        for (int i = 0; i < Profile.Spread.Count; i++)
        if (Profile.Spread[i].Part == part)
            return i;
        return -1;
    }
    /// <summary>The pose now as bone-local rotations and the root pivot (model space of the node).</summary>
    public void LocalPose(in Matrix4x4 node, Span<Quaternion> local, Span<Vector3> mpScratch, out Vector3 root)
    {
        var mq = _scratchQ.AsSpan();
        ModelPose(node, mq, mpScratch);
        Profile.Skeleton.ToLocal(mq, local);
        root = mpScratch[0];
    }

    /// <summary>Powered: every joint chases the animation's pose (model rotations of every bone); hertz 0 = limp.</summary>
    public void Drive(ReadOnlySpan<Quaternion> animModelRot, float hertz, float damping, float maxTorque)
    {
        var r = Bodies;
        if (r == null)
            return;
        if (hertz <= 0)
        {
            r.SetDrives(default, 0, 0, 0);
            return;
        }
        var parts = Profile.Def.Parts;
        for (int i = 0; i < parts.Length; i++)
        {
            int pp = parts[i].Parent;
            if (pp < 0)
            {
                _driveLocal[i] = Quaternion.Identity;
                continue;
            }
            _driveLocal[i] = Quaternion.Normalize(Quaternion.Conjugate(animModelRot[Profile.PartBone[pp]]) * animModelRot[Profile.PartBone[i]]);
        }
        r.SetDrives(_driveLocal, hertz, damping, maxTorque);
    }
    public void Limp() => Bodies?.SetDrives(default, 0, 0, 0);
    /// <summary>[malleus-physics] The joints' resisting torque scaled (1 = the profile's; a corpse settling: small).</summary>
    public void Slack(float frictionScale) => Bodies?.SetFrictionScale(frictionScale);
    /// <summary>[malleus-physics] Starts the stillness count again (after a nudge: the body is to come to rest anew).</summary>
    public void Restill()
    {
        if (Bodies != null)
            Bodies.StillTime = 0;
    }
    /// <summary>Partial ragdoll: the root part carried by the animation (kinematic) or free.</summary>
    public void SetRootKinematic(bool on) => Bodies?.SetRootKinematic(on);
    /// <summary>[malleus-rites] Partial ragdoll by part (Unreal's "simulate the bodies below", Unity's partial ragdolls): every
    /// part in <paramref name="mask"/> is pinned where it is (kinematic, still), the others are free. 0 frees them all. The
    /// free parts hang from the pinned ones on their joints, collide with them and with the world, can be grabbed; the
    /// pinned parts never move, so <see cref="ModelPose"/> gives them back exactly as they began.</summary>
    public void Pin(uint mask)
    {
        var r = Bodies;
        if (r == null)
            return;
        for (int i = 0; i < r.Bodies.Length; i++)
            r.SetPinned(i, (mask & (1u << i)) != 0);
        Pinned = mask;
        World.Wake(r.Bodies[0]);
    }
    /// <summary>[malleus-rites] The parts pinned now (<see cref="Pin"/>).</summary>
    public uint Pinned
    {
        get; private set;
    }
    /// <summary>[malleus-rites] Carry a pinned part to this pose (its bone's pivot and rotation, world) over <paramref name="dt"/>:
    /// what hangs from it on its joints follows by the physics (a trunk turned over by the hands, the head and the limbs
    /// lolling after it). A part not pinned is left alone.</summary>
    public void MovePart(int part, Vector3 pivot, Quaternion rot, float dt)
    {
        var r = Bodies;
        if (r == null || part < 0 || part >= r.Bodies.Length || (Pinned & (1u << part)) == 0)
            return;
        World.MoveKinematic(r.Bodies[part], pivot, rot, dt);
    }
    private readonly List<JointId> _ties = new(4);
    /// <summary>[malleus-rites] Two parts of the body tied together (a cord: the anchors — in each part's frame — kept within
    /// <paramref name="length"/>; slack inside it): bound wrists, bound ankles, an arm bound to the side. They go with the
    /// ragdoll (<see cref="End"/> takes them off); <see cref="Untie"/> before.</summary>
    public void Tie(int partA, Vector3 anchorA, int partB, Vector3 anchorB, float length)
    {
        var r = Bodies;
        if (r == null || partA < 0 || partB < 0 || partA >= r.Bodies.Length || partB >= r.Bodies.Length || partA == partB)
            return;
        _ties.Add(World.CreateJoint(JointDesc.Rope(r.Bodies[partA], r.Bodies[partB], anchorA, anchorB, MathF.Max(0.001f, length))));
    }
    /// <summary>[malleus-rites] Every tie off.</summary>
    public void Untie()
    {
        foreach (var j in _ties)
            World.DestroyJoint(j);
        _ties.Clear();
    }
    /// <summary>[malleus-rites] Ties on now.</summary>
    public int Ties => _ties.Count;
    public void MoveRoot(Vector3 pivotWorld, Quaternion rotWorld, float dt) => Bodies?.MoveRoot(pivotWorld, rotWorld, dt);
    public void Push(int part, Vector3 impulse, Vector3? at = null) => Bodies?.Push(part, impulse, at);

    /// <summary>A part pulled towards a world point (a hand dragging an arm); call again to move the point; null lets go.</summary>
    public void Grab(int part, Vector3 anchorInPart, Vector3? target, float hertz = 3.5f, float damping = 1, float maxForce = 900)
    {
        var r = Bodies;
        if (r == null || part < 0 || part >= _grab.Length)
            return;
        // ([malleus-rites] let go of, it comes to rest anew: the stillness counted while the hand held it still is not rest)
        if (target == null)
        {
            if (!_grab[part].IsNone)
            {
                World.DestroyJoint(_grab[part]);
                _grab[part] = JointId.None;
                r.StillTime = 0;
                World.Wake(r.Bodies[part]);
            }
            return;
        }
        if (_grab[part].IsNone)
            _grab[part] = World.CreateJoint(JointDesc.Grab(r.Bodies[part], anchorInPart, target.Value, hertz, damping, maxForce));
        else
        {
            ref var j = ref World.Joint(_grab[part]);
            j.Target = target.Value;
            j.GrabMaxForce = maxForce;
            World.Wake(r.Bodies[part]);
        }
    }
    /// <summary>A part hung from a world point by a rope of this length.</summary>
    public void Rope(int part, Vector3 anchorInPart, Vector3 top, float length)
    {
        var r = Bodies;
        if (r == null)
            return;
        Cut();
        _rope = World.CreateJoint(JointDesc.Rope(BodyId.None, r.Bodies[part], top, anchorInPart, length));
        _ropePart = part;
    }
    /// <summary>The rope's pull (N), 0 without one.</summary>
    public float RopeForce => _rope.IsNone ? 0 : World.Joint(_rope).Force;
    // [mal1211-gore] SEVERED parts: the joint to the parent part destroyed, the part (with what hangs from it) flies on its own
    // body. Its bones either go with it (follow: a body drawn in pieces) or stay on the stump as they were when it was cut (the
    // skin round the cut never stretches after a limb that flies; whoever draws the torn limb rides PartPos / PartRot).
    // Bit i of the masks: part i. Kept after End (the last pose stays readable) until the next Begin.
    private ulong _severed, _frozen;
    private readonly Quaternion[] _sevRel, _vRot;
    /// <summary>[mal1211-gore] The parts cut free (bit i: part i).</summary>
    public ulong Severed => _severed;
    /// <summary>[mal1211-gore] The parts whose bones stay on the stump (cut with follow false, and the parts under them).</summary>
    public ulong Frozen => _frozen;
    /// <summary>[mal1211-gore] Cut part <paramref name="part"/> from its parent part (a limb torn off): its joint is destroyed, it
    /// and the parts under it move on their own bodies (<see cref="PartPos"/> / <see cref="PartRot"/>). <paramref name="follow"/>:
    /// their bones go with them in <see cref="ModelPose"/>; otherwise the bones keep the pose they had on the stump.
    /// False: the root, an unknown part, already cut, not limp.</summary>
    public bool Sever(int part, bool follow = false)
    {
        var r = Bodies;
        if (r == null || part <= 0 || part >= r.Joints.Length || part >= 64 || (_severed >> part & 1) != 0)
            return false;
        if (!r.Joints[part].IsNone)
        {
            World.DestroyJoint(r.Joints[part]);
            r.Joints[part] = JointId.None;
        }
        _severed |= 1ul << part;
        if (!follow)
        {
            var parts = Profile.Def.Parts;
            ulong sub = 1ul << part;
            for (int i = part + 1; i < parts.Length && i < 64; i++)
                if (parts[i].Parent >= 0 && (sub >> parts[i].Parent & 1) != 0) sub |= 1ul << i;
            for (int i = 0; i < parts.Length && i < 64; i++)
                if ((sub >> i & 1) != 0 && (_frozen >> i & 1) == 0 && parts[i].Parent >= 0)
                    _sevRel[i] = Quaternion.Normalize(Quaternion.Conjugate(PartRot[parts[i].Parent]) * PartRot[i]);
            _frozen |= sub;
        }
        World.Wake(r.Bodies[part]);
        return true;
    }

    public void Cut()
    {
        if (!_rope.IsNone)
        {
            World.DestroyJoint(_rope);
            _rope = JointId.None;
            if (Bodies != null)
                World.Wake(Bodies.Bodies[_ropePart]);
        }
    }

    /// <summary>Lies face up: the part's local <paramref name="frontAxis"/> points up.</summary>
    public bool FaceUp(int part, Vector3 frontAxis) => Vector3.Transform(frontAxis, PartRot[part]).Y >= 0;

    /// <summary>The bodies go (the pose read last stays readable through <see cref="ModelPose"/> until the next Begin).</summary>
    public void End()
    {
        if (!_rope.IsNone)
        {
            World.DestroyJoint(_rope);
            _rope = JointId.None;
        }
        for (int i = 0; i < _grab.Length; i++)
        if (!_grab[i].IsNone)
        {
            World.DestroyJoint(_grab[i]);
            _grab[i] = JointId.None;
        }
        Untie();
        Bodies?.Destroy();
        Bodies = null;
        Pinned = 0;   // [malleus-rites]
    }
}

/// <summary>
/// A recovery blend in bone-local space: from a held pose through stage poses, each eased in (smoothstep) over its own
/// seconds — a get-up from the back (sit, squat, stand) or the front (all fours, kneel, stand). Stage poses are bone-local
/// rotations and a root pivot (model space), as the game samples them from its own clips.
/// </summary>
public sealed class PoseBlend
{
    public readonly RagdollSkeleton Skeleton;
    private readonly Quaternion[] _from, _cur; private Vector3 _fromRoot, _curRoot;
    private readonly List<(Quaternion[] Local, Vector3 Root, float Secs)> _stages = new();
    private int _stage; private float _t;
    public bool Done => _stage >= _stages.Count;
    public int Stage => _stage;
    public PoseBlend(RagdollSkeleton sk)
    {
        Skeleton = sk;
        _from = new Quaternion[sk.Count];
        _cur = new Quaternion[sk.Count];
    }
    /// <summary>Start from a pose (bone-local rotations, root pivot).</summary>
    public void Start(ReadOnlySpan<Quaternion> local, Vector3 root)
    {
        local.CopyTo(_from);
        local.CopyTo(_cur);
        _fromRoot = _curRoot = root;
        _stages.Clear();
        _stage = 0;
        _t = 0;
    }
    public PoseBlend Then(Quaternion[] local, Vector3 root, float secs)
    {
        _stages.Add((local, root, MathF.Max(0.05f, secs)));
        return this;
    }
    /// <summary>Advance; writes the blended local pose and root. True while blending.</summary>
    public bool Update(float dt, Span<Quaternion> local, out Vector3 root)
    {
        if (Done)
        {
            _cur.CopyTo(local);
            root = _curRoot;
            return false;
        }
        var (to, toRoot, secs) = _stages[_stage];
        _t += dt;
        float k = Math.Clamp(_t / secs, 0, 1);
        k = k * k * (3 - 2 * k);
        for (int b = 0; b < _cur.Length; b++)
            _cur[b] = Quaternion.Normalize(Quaternion.Slerp(_from[b], to[b], k));
        _curRoot = Vector3.Lerp(_fromRoot, toRoot, k);
        if (_t >= secs)
        {
            Array.Copy(to, _from, _from.Length);
            _fromRoot = toRoot;
            _stage++;
            _t = 0;
        }
        _cur.CopyTo(local);
        root = _curRoot;
        return true;
    }
}
