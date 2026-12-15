// [malleus-physics] 3D rigid-body dynamics: ragdolls (a skeleton's bones as jointed bodies) — generic: any rig.
using System.Numerics;

namespace BdvEngine.Dynamics;

/// <summary>One simulated part of a ragdoll: a bone (by the owner's index) with a shape, a mass and the joint to its parent.</summary>
public sealed class RagdollPart
{
    public string Name = "";
    /// <summary>Parent part (−1: the root, usually the pelvis).</summary>
    public int Parent = -1;
    /// <summary>Rest pose of the bone in the model frame (unscaled): pivot and rotation.</summary>
    public Vector3 RestPos; public Quaternion RestRot = Quaternion.Identity;
    /// <summary>The shape in the BONE frame (pivot at the origin, unscaled).</summary>
    public ShapeDef Shape;
    public float Mass;
    /// <summary>Joint to the parent at this bone's pivot: Ball (swing cone + twist) or Hinge (one axis).</summary>
    public JointKind Joint = JointKind.Ball;
    /// <summary>Joint axes in the model frame at rest (X = twist / hinge axis).</summary>
    public Quaternion JointFrame = Quaternion.Identity;
    /// <summary>Rotation (model frame) taking the twist axis to the centre of the swing cone (cones that are not centred on the rest pose: shoulders, hips).</summary>
    public Quaternion ConeOffset = Quaternion.Identity;
    public float SwingY, SwingZ, TwistMin, TwistMax;
    /// <summary>Hinge range (radians, about the joint frame's X).</summary>
    public float Lower, Upper;
    /// <summary>Resisting torque at the joint (N·m at scale 1; scaled by scale⁴).</summary>
    public float Friction;
    /// <summary>Other parts (bit = part index) this one never collides with (neighbours whose shapes overlap).</summary>
    public uint Ignore;
}

public sealed class RagdollDef
{
    public RagdollPart[] Parts = Array.Empty<RagdollPart>();
    /// <summary>[malleus-physics] Each part's smallest principal moment at least this fraction of its largest (thin limbs: see
    /// <see cref="BodyDesc.MinInertiaRatio"/>).</summary>
    public float MinInertiaRatio = 0.3f;
    /// <summary>[malleus-physics] Parts overlapping where the ragdoll starts never collide with each other (on by default).</summary>
    public bool IgnoreStartOverlaps = true;
    public int IndexOf(string name)
    {
        for (int i = 0; i < Parts.Length; i++)
        if (Parts[i].Name == name)
            return i;
        return -1;
    }
}

/// <summary>
/// A ragdoll in a <see cref="DynamicsWorld"/>: one body per part, created at the bones' CURRENT world pose and velocity (so the
/// switch from animation keeps the motion), joints with anatomical limits, optional drives towards a pose (powered /
/// partial ragdoll: hit reactions, stumbles), a kinematic root (the animation still carries the pelvis) and settle detection.
/// Allocation happens at creation only.
/// </summary>
public sealed class Ragdoll
{
    public readonly DynamicsWorld World;
    public readonly RagdollDef Def;
    public readonly float Scale;
    public readonly BodyId[] Bodies;
    public readonly JointId[] Joints;
    public readonly int Group;
    private static int _groups;
    private readonly Quaternion[] _frameA, _frameB;
    public float Age;
    /// <summary>Time the whole ragdoll has been nearly still (or asleep).</summary>
    public float StillTime;

    /// <param name="pos">World pivot of every part's bone; <paramref name="rot"/> its world rotation; velocities of the pivots.</param>
    public Ragdoll(DynamicsWorld world, RagdollDef def, float scale, ReadOnlySpan<Vector3> pos, ReadOnlySpan<Quaternion> rot,
        ReadOnlySpan<Vector3> vel, ReadOnlySpan<Vector3> angVel, uint category = 1, uint mask = uint.MaxValue, float buoyancy = 1)
    {
        World = world;
        Def = def;
        Scale = scale;
        int n = def.Parts.Length;
        Bodies = new BodyId[n];
        Joints = new JointId[n];
        _frameA = new Quaternion[n];
        _frameB = new Quaternion[n];
        _startIgnore = new uint[n];
        Group = Interlocked.Increment(ref _groups);
        // [malleus-physics] parts that already overlap where the ragdoll starts (a folded wing over a leg, a hand in the lap)
        // never collide: pushed apart while their joints hold them together, light parts are thrown about
        Span<uint> startIgnore = stackalloc uint[Math.Min(n, 32)];
        if (def.IgnoreStartOverlaps && n <= 32)
            for (int i = 0; i < n; i++)
                for (int k = i + 1; k < n; k++)
                {
                    if (def.Parts[k].Parent == i || def.Parts[i].Parent == k)
                        continue;
                    PartSegment(def.Parts[i].Shape, scale, pos[i], rot[i], out var a0, out var a1, out float ra);
                    PartSegment(def.Parts[k].Shape, scale, pos[k], rot[k], out var b0, out var b1, out float rb);
                    if (SegDist(a0, a1, b0, b1) < ra + rb + 0.002f * scale)
                    {
                        startIgnore[i] |= 1u << k;
                        startIgnore[k] |= 1u << i;
                    }
                }
        for (int i = 0; i < n; i++)
        {
            var p = def.Parts[i];
            var sh = p.Shape;
            sh.LocalPos *= scale;
            sh.Radius *= scale;
            sh.HalfHeight *= scale;
            sh.HalfExtents *= scale;
            if (sh.LocalRot == default)
                sh.LocalRot = Quaternion.Identity;
            var d = BodyDesc.Dynamic(sh, pos[i], rot[i]);
            d.Mass = p.Mass * scale * scale * scale;
            d.LinearVelocity = vel[i];
            d.AngularVelocity = angVel[i];
            d.Group = Group;
            d.PartBit = 1u << i;
            d.PartIgnore = p.Ignore | (p.Parent >= 0 ? 1u << p.Parent : 0) | (i < startIgnore.Length ? startIgnore[i] : 0);
            if (i < startIgnore.Length)
                _startIgnore[i] = startIgnore[i];   // [malleus-rites] (kept: see CollideApart)
            for (int k = 0; k < n; k++)
            if (def.Parts[k].Parent == i)
                d.PartIgnore |= 1u << k;
            d.Category = category;
            d.Mask = mask;
            d.Buoyancy = buoyancy;
            d.AngularDamping = 0.1f;
            d.LinearDamping = 0.01f;
            d.User = i;
            d.MinInertiaRatio = def.MinInertiaRatio;
            Bodies[i] = world.CreateBody(d);
        }
        for (int i = 0; i < n; i++)
        {
            var p = def.Parts[i];
            if (p.Parent < 0)
            {
                Joints[i] = JointId.None;
                continue;
            }
            var pp = def.Parts[p.Parent];
            var fa = Quaternion.Conjugate(pp.RestRot) * (p.ConeOffset * p.JointFrame);
            var fb = Quaternion.Conjugate(p.RestRot) * p.JointFrame;
            _frameA[i] = fa;
            _frameB[i] = fb;
            // the anchor from the pose it starts in (exact for any rig, even where a bone between the two parts is not
            // simulated — a clavicle — and was not at rest); the limits stay anatomical (rest frames)
            var anchorA = Vector3.Transform(pos[i] - pos[p.Parent], Quaternion.Conjugate(rot[p.Parent]));
            var jd = new JointDesc
            {
                Kind = p.Joint,
                A = Bodies[p.Parent],
                B = Bodies[i],
                AnchorA = anchorA,
                AnchorB = Vector3.Zero,
                FrameA = fa,
                FrameB = fb,
                DriveTarget = Quaternion.Identity,
                FrictionTorque = p.Friction * scale * scale * scale * scale,
            };
            if (p.Joint == JointKind.Hinge)
            {
                jd.Limit = true;
                jd.Lower = p.Lower;
                jd.Upper = p.Upper;
            }
            else
            {
                jd.SwingLimit = p.SwingY > 0 || p.SwingZ > 0;
                jd.SwingY = p.SwingY;
                jd.SwingZ = p.SwingZ;
                jd.TwistLimit = p.TwistMax > p.TwistMin;
                jd.TwistMin = p.TwistMin;
                jd.TwistMax = p.TwistMax;
            }
            Joints[i] = world.CreateJoint(jd);
        }
    }

    // [malleus-rites] the pairs ignored because they overlapped where the ragdoll started (bit k of [i]: parts i and k)
    private readonly uint[] _startIgnore;
    /// <summary>[malleus-rites] Pairs of parts still ignored because they overlapped where the ragdoll started.</summary>
    public uint StartOverlapsOf(int part) => part >= 0 && part < _startIgnore.Length ? _startIgnore[part] : 0;
    public int StartOverlaps
    {
        get
        {
            int c = 0;
            for (int i = 0; i < _startIgnore.Length; i++)
                c += System.Numerics.BitOperations.PopCount(_startIgnore[i]);
            return c / 2;
        }
    }
    /// <summary>[malleus-rites] Parts that overlapped where the ragdoll started (never colliding, see
    /// <see cref="RagdollDef.IgnoreStartOverlaps"/>) collide again from the moment they have come apart by <paramref name="margin"/>
    /// (metres at scale 1): a dead hand lifted off the hip it lay against and laid on the belly rests on it, it does not sink
    /// through and slide off. Pairs listed in a part's own <see cref="RagdollPart.Ignore"/> stay ignored. Returns the pairs
    /// still ignored. No allocation.</summary>
    public int CollideApart(float margin = 0.01f)
    {
        int left = 0, n = _startIgnore.Length;
        for (int i = 0; i < n; i++)
        {
            uint m = _startIgnore[i];
            if (m == 0)
                continue;
            for (int k = i + 1; k < n; k++)
            {
                if ((m & (1u << k)) == 0)
                    continue;
                ref var bi = ref World.Body(Bodies[i]);
                ref var bk = ref World.Body(Bodies[k]);
                PartSegment(Def.Parts[i].Shape, Scale, bi.Origin, bi.Rotation, out var a0, out var a1, out float ra);
                PartSegment(Def.Parts[k].Shape, Scale, bk.Origin, bk.Rotation, out var b0, out var b1, out float rb);
                if (SegDist(a0, a1, b0, b1) < ra + rb + margin * Scale)
                {
                    left++;
                    continue;
                }
                _startIgnore[i] &= ~(1u << k);
                _startIgnore[k] &= ~(1u << i);
                if ((Def.Parts[i].Ignore & (1u << k)) == 0 && (Def.Parts[k].Ignore & (1u << i)) == 0)
                {
                    bi.PartIgnore &= ~(1u << k);
                    bk.PartIgnore &= ~(1u << i);
                }
            }
        }
        return left;
    }

    /// <summary>The bones' world pivots and rotations now (alpha: between the last two steps, for smooth rendering).</summary>
    public void Read(Span<Vector3> pos, Span<Quaternion> rot, float alpha = 1)
    {
        for (int i = 0; i < Bodies.Length; i++)
        {
            ref var b = ref World.Body(Bodies[i]);
            if (alpha >= 1)
            {
                pos[i] = b.Origin;
                rot[i] = b.Rotation;
                continue;
            }
            var q = Quaternion.Slerp(b.PrevRotation, b.Rotation, alpha);
            var c = Vector3.Lerp(b.PrevPosition, b.Position, alpha);
            pos[i] = c - Vector3.Transform(b.LocalCenter, q);
            rot[i] = q;
        }
    }

    /// <summary>Drive every joint towards bone-local targets (child bone rotation relative to its parent's, in the bones'
    /// frames; index = part). hertz 0 turns the drives off. Torque cap in N·m at scale 1 (scaled by scale⁴).</summary>
    /// <summary>[malleus-physics] Every joint's resisting torque as a fraction of its part's <see cref="RagdollPart.Friction"/>
    /// (a dead body has no tone: a limb balanced on a held joint falls).</summary>
    public void SetFrictionScale(float k)
    {
        for (int i = 0; i < Joints.Length; i++)
        {
            if (Joints[i].IsNone)
                continue;
            ref var j = ref World.Joint(Joints[i]);
            j.FrictionTorque = Def.Parts[i].Friction * Scale * Scale * Scale * Scale * MathF.Max(0, k);
        }
    }

    public void SetDrives(ReadOnlySpan<Quaternion> local, float hertz, float damping, float maxTorque)
    {
        float tq = maxTorque * Scale * Scale * Scale * Scale;
        for (int i = 0; i < Joints.Length; i++)
        {
            if (Joints[i].IsNone)
                continue;
            ref var j = ref World.Joint(Joints[i]);
            j.Drive = hertz > 0;
            j.DriveHertz = hertz;
            j.DriveDamping = damping;
            j.DriveMaxTorque = tq;
            if (hertz <= 0)
                j.DriveImp = Vector3.Zero;
            if (hertz > 0)
                j.DriveTarget = Quaternion.Normalize(Quaternion.Conjugate(_frameA[i]) * local[i] * _frameB[i]);
        }
        if (hertz > 0)
            World.Wake(Bodies[0]);
    }
    /// <summary>One joint's drive strength (0 = limp), keeping its target.</summary>
    public void SetDriveStrength(int part, float hertz, float maxTorque)
    {
        if (Joints[part].IsNone)
            return;
        ref var j = ref World.Joint(Joints[part]);
        j.Drive = hertz > 0;
        j.DriveHertz = hertz;
        j.DriveMaxTorque = maxTorque * Scale * Scale * Scale * Scale;
    }

    /// <summary>The root (part 0) carried by the animation (kinematic) or free (dynamic).</summary>
    public void SetRootKinematic(bool on) => World.SetBodyType(Bodies[0], on ? BodyType.Kinematic : BodyType.Dynamic);
    /// <summary>[malleus-rites] A part pinned where it is (kinematic and still: nothing it touches or hangs from it moves it) or
    /// set free (dynamic). A partial ragdoll: a limb lifted from a body that otherwise lies as it lay.</summary>
    public void SetPinned(int part, bool on)
    {
        var id = Bodies[part];
        World.SetBodyType(id, on ? BodyType.Kinematic : BodyType.Dynamic);
        if (on)
        {
            ref var b = ref World.Body(id);
            b.LinearVelocity = Vector3.Zero;
            b.AngularVelocity = Vector3.Zero;
        }
    }
    public void MoveRoot(Vector3 pivot, Quaternion rot, float dt) => World.MoveKinematic(Bodies[0], pivot, rot, dt);

    /// <summary>Fastest part speed (m/s) and whether every part sleeps; call once per frame to keep <see cref="StillTime"/>.</summary>
    public float Tick(float dt, float stillSpeed = 0.12f)
    {
        Age += dt;
        float max = 0;
        bool asleep = true;
        for (int i = 0; i < Bodies.Length; i++)
        {
            ref var b = ref World.Body(Bodies[i]);
            if (b.Awake)
                asleep = false;
            max = MathF.Max(max, b.LinearVelocity.Length() + b.AngularVelocity.Length() * 0.15f);
        }
        if (asleep || max < stillSpeed)
            StillTime += dt;
        else
            StillTime = 0;
        return max;
    }
    public bool Asleep
    {
        get
        {
            for (int i = 0; i < Bodies.Length; i++)
            if (World.Body(Bodies[i]).Awake)
                return false;
            return true;
        }
    }

    /// <summary>Total mass (kg).</summary>
    public float Mass
    {
        get
        {
            float m = 0;
            foreach (var b in Bodies)
                m += World.Body(b).Mass;
            return m;
        }
    }

    public void Push(int part, Vector3 impulse, Vector3? at = null)
    {
        ref var b = ref World.Body(Bodies[part]);
        World.ApplyImpulse(Bodies[part], impulse, at ?? b.Position);
    }

    /// <summary>A part's shape as a segment and radius in the world (spheres: a point; boxes and hulls: their bounding sphere).</summary>
    private static void PartSegment(in ShapeDef sh, float scale, Vector3 pos, Quaternion rot, out Vector3 a, out Vector3 b, out float r)
    {
        var lr = sh.LocalRot == default ? Quaternion.Identity : sh.LocalRot;
        var c = pos + Vector3.Transform(sh.LocalPos * scale, rot);
        switch (sh.Kind)
        {
            case ShapeKind.Capsule:
                {
                    var ax = Vector3.Transform(new Vector3(0, sh.HalfHeight * scale, 0), rot * lr);
                    a = c - ax;
                    b = c + ax;
                    r = sh.Radius * scale;
                    return;
                }
            case ShapeKind.Sphere:
                a = b = c;
                r = sh.Radius * scale;
                return;
            default:
                a = b = c;
                r = sh.BoundingRadius * scale * 0.8f;
                return;
        }
    }
    /// <summary>Closest distance between segments [p0, p1] and [q0, q1].</summary>
    private static float SegDist(Vector3 p0, Vector3 p1, Vector3 q0, Vector3 q1)
    {
        var d1 = p1 - p0;
        var d2 = q1 - q0;
        var r = p0 - q0;
        float a = Vector3.Dot(d1, d1), e = Vector3.Dot(d2, d2), f = Vector3.Dot(d2, r), s, t;
        if (a <= 1e-12f && e <= 1e-12f)
            return r.Length();
        if (a <= 1e-12f)
        {
            s = 0;
            t = Math.Clamp(f / e, 0, 1);
        }
        else
        {
            float c = Vector3.Dot(d1, r);
            if (e <= 1e-12f)
            {
                t = 0;
                s = Math.Clamp(-c / a, 0, 1);
            }
            else
            {
                float b = Vector3.Dot(d1, d2), den = a * e - b * b;
                s = den > 1e-12f ? Math.Clamp((b * f - c * e) / den, 0, 1) : 0;
                t = (b * s + f) / e;
                if (t < 0)
                {
                    t = 0;
                    s = Math.Clamp(-c / a, 0, 1);
                }
                else if (t > 1)
                {
                    t = 1;
                    s = Math.Clamp((b - c) / a, 0, 1);
                }
            }
        }
        return Vector3.Distance(p0 + d1 * s, q0 + d2 * t);
    }

    public void Destroy()
    {
        foreach (var j in Joints)
        if (!j.IsNone)
            World.DestroyJoint(j);
        foreach (var b in Bodies)
            World.DestroyBody(b);
    }
}
