// [malleus-physics] 3D rigid-body dynamics: the world (broadphase, contacts against bodies / static pieces / terrain,
// water, islands, the soft-step solver, sleeping, continuous collision).
//
// SOLVER CHOICE — soft step (Box2D v3's "Solver2D" soft step, Erin Catto 2024), i.e. sequential impulses with sub-stepping
// and soft constraints, rather than plain sequential impulses (PGS) or XPBD:
//   • ragdolls are long joint chains with 3–8× mass ratios (a 15 kg chest on a 2 kg forearm): PGS needs many iterations
//     and still stretches; soft step converges in 4 substeps with one relax pass each, because the joints are solved
//     against the CURRENT poses each substep (TGS-like) and are springs of a known frequency (2 × contact Hz), not
//     Baumgarte terms;
//   • unlike XPBD it keeps impulses (warm starting, friction cones, restitution, impact strengths for sounds) and
//     speculative contacts (continuous collision for free: contacts are made ahead of fast bodies and closed exactly);
//   • contacts are found once per step and re-evaluated per substep from the bodies' motion (relative anchors), so the
//     narrowphase cost does not grow with the substep count.
// Islands (union-find over contacts and joints) are solved in parallel on the engine's job workers when there are several
// (each ragdoll is an island) and sleep as a whole. Everything per step is allocation-free once warm.
using System.Diagnostics;
using System.Numerics;

namespace BdvEngine.Dynamics;

/// <summary>A hard hit this step (for sounds and damage): where, how fast the surfaces met, what was hit.</summary>
public struct Impact
{
    public BodyId A, B;          // B = None: the static world (StaticUser says what) or the terrain (Terrain = true)
    public Vector3 Point, Normal;
    public float Speed;
    public int StaticUser; public bool Terrain;
}

public struct DynamicsStats
{
    public int Bodies, Awake, Joints, Contacts, Points, Islands, Pairs, StaticCandidates, Steps;
    /// <summary>[malleus-physics] Bodies whose state was no longer a number or that ran away, put back at rest (ever).</summary>
    public int Recovered;
    /// <summary>[malleus-physics] Static pieces left out by the per-body / per-step bounds (ever).</summary>
    public int StaticOverflow;
    public double CollideMs, SolveMs, StepMs;
    public bool ParallelSolve, ParallelCollide;
}

/// <summary>
/// A 3D rigid-body world. Create bodies and joints, call <see cref="Advance"/> every frame (fixed steps of
/// <see cref="FixedDt"/>, sub-stepped) or <see cref="Step"/> directly; read bodies back through <see cref="Body(BodyId)"/>.
/// <code>
/// var w = new DynamicsWorld { Statics = myLevel };
/// var b = w.CreateBody(BodyDesc.Dynamic(ShapeDef.Capsule(0.1f, 0.2f), new Vector3(0, 3, 0)));
/// w.CreateJoint(JointDesc.Ball(a, b, anchorA, anchorB));
/// w.Advance(frameDt); ref var body = ref w.Body(b); var p = body.Origin;
/// </code>
/// </summary>
public sealed class DynamicsWorld
{
    public Vector3 Gravity = new(0, -9.81f, 0);
    public int Substeps = 4;
    public float FixedDt = 1 / 60f;
    /// <summary>At most this many fixed steps per <see cref="Advance"/> (a hitch drops time rather than spiralling).</summary>
    public int MaxStepsPerFrame = 4;
    public float ContactHertz = 30, ContactDampingRatio = 10, JointDampingRatio = 2;
    /// <summary>Position projection passes over the joint anchors after each step (0 = soft joints only).</summary>
    public int JointProjection = 3;
    public float LinearSleepTolerance = 0.05f, AngularSleepTolerance = 0.08f, TimeToSleep = 0.5f;
    public float SpeculativeDistance = 0.02f;
    public float MaxLinearSpeed = 80;
    /// <summary>[malleus-physics] Bounded work per body: at most this many static pieces are collided with per body and step
    /// (the nearest), and this many in all per step; a body's swept box is bounded by the clamped speeds.</summary>
    public int MaxStaticPerBody = 48, MaxStaticPerStep = 6000;
    /// <summary>[malleus-physics] A body at the speed limits for this many steps, or outside ±<see cref="WorldLimit"/>, is
    /// put back where it was at rest (velocities zeroed; <see cref="Body.Recovered"/> set for its owner).</summary>
    public int RunawaySteps = 20;
    public float WorldLimit = 50000;
    public float WaterDensity = 1000, WaterLinearDrag = 2.5f, WaterAngularDrag = 2.5f;
    /// <summary>Report impacts faster than this (m/s).</summary>
    public float ImpactThreshold = 1.2f;
    /// <summary>The level: static pieces, terrain, water.</summary>
    public IStaticWorld? Statics;
    /// <summary>Use the job workers for the narrowphase and for the islands (each site measures whether it pays).</summary>
    public bool Parallel = true;
    /// <summary>Measurement: always hand the islands / narrowphase to the workers (skips the sites' pays-off test).</summary>
    public bool ForceParallel;
    public readonly List<Impact> Impacts = new(32);
    public DynamicsStats Stats;
    /// <summary>[malleus-physics] Diagnostics (not per frame): the last step's contacts on a body — the other side, the normal,
    /// each point's separation and normal / friction impulse.</summary>
    public string DescribeContacts(BodyId id)
    {
        if (!IsValid(id))
            return "";
        var sb = new System.Text.StringBuilder();
        int bi = id.Index;
        for (int c = 0; c < _prevN; c++)
        {
            ref var ct = ref _prev[c];
            if (ct.BodyA != bi && ct.BodyB != bi)
                continue;
            string other = ct.BodyA == bi ? $"body {ct.BodyB}" : ct.BodyA >= 0 ? $"body {ct.BodyA}" : ((-(ct.Key + 1)) & 0x7fffffffL) == 0x7fffffffL ? "terrain" : "static";
            sb.Append($" [{other} n({ct.N.X:F2},{ct.N.Y:F2},{ct.N.Z:F2})");
            for (int k = 0; k < ct.Count; k++)
            {
                ref var p = ref ct.P[k];
                sb.Append($" #{p.Id} pn {p.Pn:F3} pt {MathF.Sqrt(p.Pt1 * p.Pt1 + p.Pt2 * p.Pt2):F3}");
            }
            sb.Append(']');
        }
        return sb.ToString();
    }
    /// <summary>Fraction of a fixed step left over after <see cref="Advance"/> (for render interpolation).</summary>
    public float Alpha
    {
        get; private set;
    }

    // ── bodies & joints ──
    private Body[] _bodies = new Body[64];
    private int _bodyHigh, _freeBody = -1;
    private int[] _nextFree = new int[64];
    private int[] _sleepNext = new int[64];   // ring of the island a body fell asleep with (−1 = none)
    private Joint[] _joints = new Joint[32];
    private int _jointHigh, _freeJoint = -1; private int[] _nextFreeJoint = new int[32];
    private readonly HashSet<long> _jointPairs = new();

    public ref Body Body(BodyId id) => ref _bodies[id.Index];
    public bool IsValid(BodyId id) => id.Index >= 0 && id.Index < _bodyHigh && _bodies[id.Index].Alive && _bodies[id.Index].Gen == id.Gen;
    public ref Joint Joint(JointId id) => ref _joints[id.Index];
    public bool IsValid(JointId id) => id.Index >= 0 && id.Index < _jointHigh && _joints[id.Index].Alive && _joints[id.Index].Gen == id.Gen;
    public int BodyCount
    {
        get; private set;
    }
    public int JointCount
    {
        get; private set;
    }

    public BodyId CreateBody(in BodyDesc d)
    {
        int i;
        if (_freeBody >= 0)
        {
            i = _freeBody;
            _freeBody = _nextFree[i];
        }
        else
        {
            i = _bodyHigh++;
            if (i >= _bodies.Length)
            {
                Array.Resize(ref _bodies, _bodies.Length * 2);
                Array.Resize(ref _nextFree, _bodies.Length);
                Array.Resize(ref _sleepNext, _bodies.Length);
            }
        }
        ref var b = ref _bodies[i];
        int gen = b.Gen + 1;
        b = default;
        b.Gen = gen;
        b.Alive = true;
        b.Type = d.Type;
        b.Shape = d.Shape;
        if (b.Shape.LocalRot == default)
            b.Shape.LocalRot = Quaternion.Identity;
        var rot = d.Rotation == default ? Quaternion.Identity : Quaternion.Normalize(d.Rotation);
        b.Rotation = rot;
        b.Shape.MassProperties(out float mass, out var cen, out var inertia);
        if (d.MinInertiaRatio > 0)
        {   // [malleus-physics] the shape frame's diagonal raised (adding to the diagonal keeps it a valid inertia)
            float lo = MathF.Max(inertia.C0.X, MathF.Max(inertia.C1.Y, inertia.C2.Z)) * d.MinInertiaRatio;
            inertia.C0.X = MathF.Max(inertia.C0.X, lo);
            inertia.C1.Y = MathF.Max(inertia.C1.Y, lo);
            inertia.C2.Z = MathF.Max(inertia.C2.Z, lo);
        }
        var localCenter = d.Shape.LocalPos + Vector3.Transform(cen, b.Shape.LocalRot);
        var rl = Mat3.FromQuaternion(b.Shape.LocalRot);
        var Ib = Mat3.Rotate(rl, inertia);   // inertia in the body frame
        if (d.Mass > 0 && mass > 0)
        {
            Ib = Ib * (d.Mass / mass);
            mass = d.Mass;
        }
        b.LocalCenter = localCenter;
        b.Position = d.Position + Vector3.Transform(localCenter, rot);
        if (mass > 0)
        {
            b.Mass = mass;
            b.InvMass = 1 / mass;
            b.InvInertiaLocal = Ib.Inverse();
        }   // (kept for every type: SetBodyType switches)
        b.LinearVelocity = d.LinearVelocity;
        b.AngularVelocity = d.AngularVelocity;
        b.LinearDamping = d.LinearDamping;
        b.AngularDamping = d.AngularDamping;
        b.GravityScale = d.GravityScale;
        b.Category = d.Category == 0 ? 1 : d.Category;
        b.Mask = d.Mask == 0 ? uint.MaxValue : d.Mask;
        b.Group = d.Group;
        b.PartBit = d.PartBit;
        b.PartIgnore = d.PartIgnore;
        b.Buoyancy = d.Buoyancy;
        b.Volume = d.Shape.Volume;
        b.BoundRadius = d.Shape.BoundingRadius + d.Shape.LocalPos.Length();
        b.AllowSleep = d.AllowSleep;
        b.Bullet = d.Bullet;
        b.User = d.User;
        b.Awake = d.Type != BodyType.Static && !d.StartAsleep;
        b.PrevPosition = b.Position;
        b.PrevRotation = b.Rotation;
        _sleepNext[i] = -1;
        BodyCount++;
        return new BodyId(i, gen);
    }

    public void DestroyBody(BodyId id)
    {
        if (!IsValid(id))
            return;
        int i = id.Index;
        // joints on it go with it
        for (int k = 0; k < _jointHigh; k++)
        {
            ref var j = ref _joints[k];
            if (j.Alive && (j.BodyA == i || j.BodyB == i))
                DestroyJoint(new JointId(k, j.Gen));
        }
        WakeRing(i);
        _bodies[i].Alive = false;
        _bodies[i].Awake = false;
        _nextFree[i] = _freeBody;
        _freeBody = i;
        BodyCount--;
    }

    public JointId CreateJoint(in JointDesc d)
    {
        int i;
        if (_freeJoint >= 0)
        {
            i = _freeJoint;
            _freeJoint = _nextFreeJoint[i];
        }
        else
        {
            i = _jointHigh++;
            if (i >= _joints.Length)
            {
                Array.Resize(ref _joints, _joints.Length * 2);
                Array.Resize(ref _nextFreeJoint, _joints.Length);
            }
        }
        ref var j = ref _joints[i];
        int gen = j.Gen + 1;
        j = default;
        j.Gen = gen;
        j.Alive = true;
        j.Kind = d.Kind;
        j.BodyA = IsValid(d.A) ? d.A.Index : -1;
        j.BodyB = IsValid(d.B) ? d.B.Index : -1;
        j.FrameA = d.FrameA == default ? Quaternion.Identity : Quaternion.Normalize(d.FrameA);
        j.FrameB = d.FrameB == default ? Quaternion.Identity : Quaternion.Normalize(d.FrameB);
        // anchors: body frame → from the COM (the world side keeps its world point)
        j.LocalA = j.BodyA >= 0 ? d.AnchorA - _bodies[j.BodyA].LocalCenter : d.AnchorA;
        j.LocalB = j.BodyB >= 0 ? d.AnchorB - _bodies[j.BodyB].LocalCenter : d.AnchorB;
        j.CollideConnected = d.CollideConnected;
        j.SwingLimit = d.SwingLimit;
        j.TwistLimit = d.TwistLimit;
        j.SwingY = d.SwingY;
        j.SwingZ = d.SwingZ;
        j.TwistMin = d.TwistMin;
        j.TwistMax = d.TwistMax;
        j.Limit = d.Limit;
        j.Motor = d.Motor;
        j.Lower = d.Lower;
        j.Upper = d.Upper;
        j.MotorSpeed = d.MotorSpeed;
        j.MotorMaxTorque = d.MotorMaxTorque;
        j.Drive = d.Drive;
        j.DriveTarget = d.DriveTarget == default ? Quaternion.Identity : d.DriveTarget;
        j.DriveHertz = d.DriveHertz;
        j.DriveDamping = d.DriveDamping;
        j.DriveMaxTorque = d.DriveMaxTorque;
        j.FrictionTorque = d.FrictionTorque;
        j.MinLength = d.MinLength;
        j.MaxLength = d.MaxLength;
        j.Target = d.Target;
        j.GrabHertz = d.GrabHertz;
        j.GrabDamping = d.GrabDamping;
        j.GrabMaxForce = d.GrabMaxForce;
        if (j.Kind == JointKind.Grab)
        {
            j.BodyA = -1;
            j.LocalA = Vector3.Zero;
        }
        if (!j.CollideConnected && j.BodyA >= 0 && j.BodyB >= 0)
            _jointPairs.Add(PairKey(j.BodyA, j.BodyB));
        if (j.BodyA >= 0)
            WakeRing(j.BodyA);
        if (j.BodyB >= 0)
            WakeRing(j.BodyB);
        if (j.BodyA >= 0)
            _bodies[j.BodyA].Joints++;
        if (j.BodyB >= 0)
            _bodies[j.BodyB].Joints++;   // [malleus-physics]
        JointCount++;
        return new JointId(i, gen);
    }

    public void DestroyJoint(JointId id)
    {
        if (!IsValid(id))
            return;
        ref var j = ref _joints[id.Index];
        if (j.BodyA >= 0 && j.BodyB >= 0)
            _jointPairs.Remove(PairKey(j.BodyA, j.BodyB));
        if (j.BodyA >= 0)
            WakeRing(j.BodyA);
        if (j.BodyB >= 0)
            WakeRing(j.BodyB);
        if (j.BodyA >= 0)
            _bodies[j.BodyA].Joints--;
        if (j.BodyB >= 0)
            _bodies[j.BodyB].Joints--;   // [malleus-physics]
        j.Alive = false;
        _nextFreeJoint[id.Index] = _freeJoint;
        _freeJoint = id.Index;
        JointCount--;
    }

    private static long PairKey(int a, int b) => a < b ? ((long)a << 32) | (uint)b : ((long)b << 32) | (uint)a;

    /// <summary>Wake a body (and everything that fell asleep with it).</summary>
    public void Wake(BodyId id)
    {
        if (IsValid(id))
            WakeRing(id.Index);
    }
    /// <summary>Wake every body whose box overlaps [min, max] (a door opened, a floor removed).</summary>
    public void WakeInBox(Vector3 min, Vector3 max)
    {
        for (int i = 0; i < _bodyHigh; i++)
        {
            ref var b = ref _bodies[i];
            if (!b.Alive || b.Awake || b.Type == BodyType.Static)
                continue;
            float r = b.BoundRadius;
            var p = b.Position;
            if (p.X + r < min.X || p.X - r > max.X || p.Y + r < min.Y || p.Y - r > max.Y || p.Z + r < min.Z || p.Z - r > max.Z)
                continue;
            WakeRing(i);
        }
    }
    private void WakeRing(int i)
    {
        ref var b = ref _bodies[i];
        if (b.Type == BodyType.Static)
            return;
        b.Awake = true;
        b.SleepTime = 0;
        int k = _sleepNext[i];
        _sleepNext[i] = -1;
        while (k >= 0 && k != i)
        {
            ref var o = ref _bodies[k];
            o.Awake = true;
            o.SleepTime = 0;
            int n = _sleepNext[k];
            _sleepNext[k] = -1;
            k = n;
        }
    }
    /// <summary>Dynamic ↔ kinematic (a powered ragdoll's pelvis follows the animation, then falls).</summary>
    public void SetBodyType(BodyId id, BodyType t)
    {
        if (!IsValid(id))
            return;
        ref var b = ref _bodies[id.Index];
        if (b.Type == t)
            return;
        b.Type = t;
        WakeRing(id.Index);
        if (t == BodyType.Static)
        {
            b.LinearVelocity = Vector3.Zero;
            b.AngularVelocity = Vector3.Zero;
            b.Awake = false;
        }
    }
    /// <summary>Teleport a body (its frame origin) and wake it.</summary>
    public void SetTransform(BodyId id, Vector3 origin, Quaternion rot)
    {
        ref var b = ref _bodies[id.Index];
        b.Rotation = Quaternion.Normalize(rot);
        b.Position = origin + Vector3.Transform(b.LocalCenter, b.Rotation);
        b.PrevPosition = b.Position;
        b.PrevRotation = b.Rotation;
        WakeRing(id.Index);
    }
    /// <summary>Move a kinematic body to this pose over dt (sets its velocities: what it pushes is pushed properly).</summary>
    public void MoveKinematic(BodyId id, Vector3 origin, Quaternion rot, float dt)
    {
        ref var b = ref _bodies[id.Index];
        if (dt <= 0)
            return;
        rot = Quaternion.Normalize(rot);
        var target = origin + Vector3.Transform(b.LocalCenter, rot);
        b.LinearVelocity = (target - b.Position) / dt;
        var dq = rot * Quaternion.Conjugate(b.Rotation);
        b.AngularVelocity = QMath.ToRotationVector(dq) / dt;
        if (!b.Awake)
            WakeRing(id.Index);
    }
    public void ApplyImpulse(BodyId id, Vector3 impulse, Vector3 point)
    {
        ref var b = ref _bodies[id.Index];
        if (b.Type != BodyType.Dynamic)
            return;
        if (!b.Awake)
            WakeRing(id.Index);
        b.LinearVelocity += impulse * b.InvMass;
        var R = Mat3.FromQuaternion(b.Rotation);
        b.AngularVelocity += Mat3.Rotate(R, b.InvInertiaLocal) * Vector3.Cross(point - b.Position, impulse);
    }

    /// <summary>Advance by a frame: as many fixed steps as the accumulated time holds (≤ MaxStepsPerFrame).</summary>
    public void Advance(float frameDt)
    {
        _accum += MathF.Min(frameDt, FixedDt * MaxStepsPerFrame);
        int n = 0;
        Impacts.Clear();
        while (_accum >= FixedDt && n < MaxStepsPerFrame)
        {
            StepCore(FixedDt);
            _accum -= FixedDt;
            n++;
        }
        if (n == MaxStepsPerFrame && _accum > FixedDt)
            _accum = 0;
        Alpha = _accum / FixedDt;
    }
    private float _accum;

    /// <summary>One step of dt (sub-stepped). Impacts of this step only.</summary>
    public void Step(float dt)
    {
        Impacts.Clear();
        StepCore(dt);
    }

    // ───────────────────────── step internals ─────────────────────────
    private int[] _awake = new int[64];
    private int _awakeN;
    private SolverBody[] _solverBodies = new SolverBody[65];
    private int[] _sweepIndices = new int[64];
    private int _sweepCount;
    private (int A, int B)[] _pairs = new (int, int)[128];
    private int _pairN;
    private readonly StaticSink _sink = new();
    private float[] _sinkKey = new float[64];   // [malleus-physics]
    private StaticShape[] _statics = new StaticShape[256];
    private int _staticN;
    private struct Cand
    {
        public int A;
        public int B;
        public int Static;
        public bool Terrain;
    }   // A/B body slots (−1 none); Static index into _statics
    private Cand[] _cands = new Cand[256];
    private int _candN;
    private RawManifold[] _raw = new RawManifold[256];
    private ContactC[] _contacts = new ContactC[256];
    private ContactC[] _prev = new ContactC[256];
    private int _contactN;
    private int _prevN;
    private readonly Dictionary<long, int> _prevMap = new(512);
    private int[] _unionFind = new int[65];
    private int[] _islandOf = new int[65];
    private int[] _islandBodies = new int[64];
    private int[] _islandContacts = new int[256];
    private int[] _islandJoints = new int[64];
    private int[] _islandBodyStart = new int[16];
    private int[] _islandBodyEnd = new int[16];
    private int[] _islandContactStart = new int[16];
    private int[] _islandContactEnd = new int[16];
    private int[] _islandJointStart = new int[16];
    private int[] _islandJointEnd = new int[16];
    private int[] _islandOrder = new int[16];
    private int _islandN;
    private int[] _activeJoints = new int[64];
    private int _activeJointN;
    private int _stepId;
    private float _stepDt;
    private float _invStepDt;
    private Softness _softContact;
    private Softness _softStatic;
    private Softness _softJoint;
    private readonly JobSite _siteCollide = new("dynamics.collide") { MinItems = 96 };
    private readonly JobSite _siteSolve = new("dynamics.islands") { MinItems = 3 };
    private Action<int, int>? _collideBody;
    private Action<int, int>? _solveBody;
    private static readonly double TickMs = 1000.0 / Stopwatch.Frequency;

    private static void Grow<T>(ref T[] a, int n)
    {
        if (a.Length < n)
            Array.Resize(ref a, Math.Max(n, a.Length * 2));
    }

    private void StepCore(float dt)
    {
        long t0 = Stopwatch.GetTimestamp();
        Stats.Steps++;
        // joints keep their islands awake together
        for (int pass = 0; pass < 4; pass++)
        {
            bool woke = false;
            for (int k = 0; k < _jointHigh; k++)
            {
                ref var j = ref _joints[k];
                if (!j.Alive || j.BodyA < 0 || j.BodyB < 0)
                    continue;
                ref var a = ref _bodies[j.BodyA];
                ref var b = ref _bodies[j.BodyB];
                if (a.Awake != b.Awake)
                {
                    if (!a.Awake && a.Type == BodyType.Dynamic)
                    {
                        WakeRing(j.BodyA);
                        woke = true;
                    }
                    if (!b.Awake && b.Type == BodyType.Dynamic)
                    {
                        WakeRing(j.BodyB);
                        woke = true;
                    }
                }
            }
            if (!woke)
                break;
        }
        // collision (again when it woke sleepers: they need their own static contacts)
        for (int pass = 0; pass < 2; pass++)
        {
            if (!CollidePhase(dt))
                break;
        }
        long t1 = Stopwatch.GetTimestamp();
        Solve(dt);
        long t2 = Stopwatch.GetTimestamp();
        Stats.CollideMs = (t1 - t0) * TickMs;
        Stats.SolveMs = (t2 - t1) * TickMs;
        Stats.StepMs = (t2 - t0) * TickMs;
        Stats.Bodies = BodyCount;
        Stats.Joints = JointCount;
        Stats.Awake = _awakeN;
        Stats.Contacts = _contactN;
        Stats.Islands = _islandN;
    }

    /// <summary>Broadphase + narrowphase into _contacts. Returns true when it woke sleeping bodies (rerun).</summary>
    private bool CollidePhase(float dt)
    {
        // awake list + fat boxes
        _awakeN = 0;
        Grow(ref _awake, _bodyHigh);
        Grow(ref _sweepIndices, _bodyHigh);
        for (int i = 0; i < _bodyHigh; i++)
        {
            ref var b = ref _bodies[i];
            if (!b.Alive || b.Type == BodyType.Static)
                continue;
            // [malleus-physics] a last guard: a body whose state is no longer a number (a degenerate shape, a game's bad
            // input) goes back to its last good pose at rest, never into a box covering the whole level
            if (!float.IsFinite(b.Position.X + b.Position.Y + b.Position.Z + b.LinearVelocity.X + b.LinearVelocity.Y + b.LinearVelocity.Z + b.AngularVelocity.X + b.AngularVelocity.Y + b.AngularVelocity.Z + b.Rotation.X + b.Rotation.Y + b.Rotation.Z + b.Rotation.W))
            {
                bool prevOk = float.IsFinite(b.PrevPosition.X + b.PrevPosition.Y + b.PrevPosition.Z + b.PrevRotation.X + b.PrevRotation.Y + b.PrevRotation.Z + b.PrevRotation.W);
                b.Position = prevOk ? b.PrevPosition : b.StepStartPos;
                b.Rotation = prevOk ? Quaternion.Normalize(b.PrevRotation) : Quaternion.Identity;
                if (!float.IsFinite(b.Position.X + b.Position.Y + b.Position.Z))
                    b.Position = Vector3.Zero;
                b.LinearVelocity = Vector3.Zero;
                b.AngularVelocity = Vector3.Zero;
                Stats.Recovered++;
                b.Recovered = true;
            }
            else if (b.Type == BodyType.Dynamic && b.Awake)
            {   // [malleus-physics] a runaway (held at the speed limits step after step) or a body gone out of the level: at rest
                float lim = 0.95f * MaxLinearSpeed, wlim = 0.95f * 0.25f * MathF.PI * Math.Max(1, Substeps) / Math.Max(1e-4f, dt);
                bool atLimit = b.LinearVelocity.LengthSquared() > lim * lim || b.AngularVelocity.LengthSquared() > wlim * wlim;
                b.AtLimit = atLimit ? b.AtLimit + 1 : 0;
                bool outside = MathF.Abs(b.Position.X) > WorldLimit || MathF.Abs(b.Position.Z) > WorldLimit || MathF.Abs(b.Position.Y) > WorldLimit;
                if (b.AtLimit >= RunawaySteps || outside)
                {
                    if (outside)
                    {
                        b.Awake = false;
                        b.Position = new Vector3(Math.Clamp(b.Position.X, -WorldLimit, WorldLimit), Math.Clamp(b.Position.Y, -WorldLimit, WorldLimit), Math.Clamp(b.Position.Z, -WorldLimit, WorldLimit));
                    }
                    b.LinearVelocity = Vector3.Zero;
                    b.AngularVelocity = Vector3.Zero;
                    b.AtLimit = 0;
                    b.Recovered = true;
                    Stats.Recovered++;
                }
            }
            ComputeAabb(ref b, b.Awake ? dt : 0);
            if (b.Awake)
                _awake[_awakeN++] = i;
        }
        // sweep and prune on x (insertion sort keeps last step's order: nearly linear)
        _sweepCount = 0;
        for (int i = 0; i < _bodyHigh; i++)
        {
            ref var b = ref _bodies[i];
            if (b.Alive && b.Type != BodyType.Static)
                _sweepIndices[_sweepCount++] = i;
        }
        for (int i = 1; i < _sweepCount; i++)
        {
            int v = _sweepIndices[i];
            float x = _bodies[v].Aabb0.X;
            int k = i - 1;
            while (k >= 0 && _bodies[_sweepIndices[k]].Aabb0.X > x)
            {
                _sweepIndices[k + 1] = _sweepIndices[k];
                k--;
            }
            _sweepIndices[k + 1] = v;
        }
        _pairN = 0;
        for (int i = 0; i < _sweepCount; i++)
        {
            int ia = _sweepIndices[i];
            ref var a = ref _bodies[ia];
            for (int k = i + 1; k < _sweepCount; k++)
            {
                int ib = _sweepIndices[k];
                ref var b = ref _bodies[ib];
                if (b.Aabb0.X > a.Aabb1.X)
                    break;
                if (!a.Awake && !b.Awake)
                    continue;
                if (a.Type != BodyType.Dynamic && b.Type != BodyType.Dynamic)
                    continue;
                if (b.Aabb0.Y > a.Aabb1.Y || b.Aabb1.Y < a.Aabb0.Y || b.Aabb0.Z > a.Aabb1.Z || b.Aabb1.Z < a.Aabb0.Z)
                    continue;
                if ((a.Category & b.Mask) == 0 || (b.Category & a.Mask) == 0)
                    continue;
                if (a.Group != 0 && a.Group == b.Group && ((a.PartIgnore & b.PartBit) != 0 || (b.PartIgnore & a.PartBit) != 0))
                    continue;
                if (_jointPairs.Count > 0 && _jointPairs.Contains(PairKey(ia, ib)))
                    continue;
                if (_pairN == _pairs.Length)
                    Array.Resize(ref _pairs, _pairs.Length * 2);
                _pairs[_pairN++] = ia < ib ? (ia, ib) : (ib, ia);
            }
        }
        // candidates: body pairs, then each awake dynamic body against the static pieces near it and the terrain
        _candN = 0;
        _staticN = 0;
        for (int p = 0; p < _pairN; p++)
            AddCand(_pairs[p].A, _pairs[p].B, -1, false);
        var st = Statics;
        for (int q = 0; q < _awakeN; q++)
        {
            int i = _awake[q];
            ref var b = ref _bodies[i];
            if (b.Type != BodyType.Dynamic)
                continue;
            if (st == null)
                continue;
            _sink.Clear();
            if (_staticN < MaxStaticPerStep)
                st.Query(b.Aabb0, b.Aabb1, _sink);
            int ns = _sink.Count;
            if (ns > MaxStaticPerBody)
            {   // [malleus-physics] bounded: the nearest pieces only (a body that has been flung far, a huge cluttered box)
                Grow(ref _sinkKey, ns);
                var c = (b.Aabb0 + b.Aabb1) * 0.5f;
                for (int s = 0; s < ns; s++)
                    _sinkKey[s] = Vector3.DistanceSquared(_sink.Items[s].Center, c);
                Array.Sort(_sinkKey, _sink.Items, 0, ns);
                Stats.StaticOverflow += ns - MaxStaticPerBody;
                ns = MaxStaticPerBody;
            }
            if (_staticN + ns > MaxStaticPerStep)
            {
                Stats.StaticOverflow += _staticN + ns - MaxStaticPerStep;
                ns = Math.Max(0, MaxStaticPerStep - _staticN);
            }
            for (int s = 0; s < ns; s++)
            {
                Grow(ref _statics, _staticN + 1);
                _statics[_staticN] = _sink.Items[s];
                AddCand(-1, i, _staticN, false);
                _staticN++;
            }
            AddCand(-1, i, -1, true);
        }
        Stats.Pairs = _pairN;
        Stats.StaticCandidates = _staticN;
        // narrowphase (terrain on this thread: the level's ground sampling need not be thread-safe)
        Grow(ref _raw, _candN);
        for (int c = 0; c < _candN; c++)
        if (_cands[c].Terrain)
        {
            _raw[c].Count = 0;
            TerrainManifold(_cands[c].B, dt, ref _raw[c]);
        }
        _collideBody ??= CollideRange;
        if (ForceParallel)
            Jobs.For(_candN, 32, _collideBody);
        else if (Parallel)
            _siteCollide.For(_candN, 32, _collideBody);
        else
            CollideRange(0, _candN);
        Stats.ParallelCollide = _siteCollide.LastParallel;
        // contacts; wake sleepers touched by awake bodies
        bool woke = false;
        _contactN = 0;
        for (int c = 0; c < _candN; c++)
        {
            ref var m = ref _raw[c];
            if (m.Count == 0)
                continue;
            ref var cd = ref _cands[c];
            if (cd.A >= 0)
            {
                ref var a = ref _bodies[cd.A];
                ref var b = ref _bodies[cd.B];
                if (!a.Awake && a.Type == BodyType.Dynamic)
                {
                    WakeRing(cd.A);
                    woke = true;
                }
                if (!b.Awake && b.Type == BodyType.Dynamic)
                {
                    WakeRing(cd.B);
                    woke = true;
                }
            }
            AddContact(c, ref m);
        }
        return woke;
    }

    private void AddCand(int a, int b, int stat, bool terrain)
    {
        if (_candN == _cands.Length)
            Array.Resize(ref _cands, _cands.Length * 2);
        _cands[_candN++] = new Cand { A = a, B = b, Static = stat, Terrain = terrain };
    }

    private void ComputeAabb(ref Body b, float dt)
    {
        var s = b.Shape;
        var org = b.Origin;
        var q = b.Rotation;
        var c = org + Vector3.Transform(s.LocalPos, q);
        var sq = q * s.LocalRot;
        Vector3 ext;
        switch (s.Kind)
        {
            case ShapeKind.Sphere:
                ext = new Vector3(s.Radius);
                break;
            case ShapeKind.Capsule:
                {
                    var ax = Vector3.Transform(new Vector3(0, s.HalfHeight, 0), sq);
                    ext = Vector3.Abs(ax) + new Vector3(s.Radius);
                    break;
                }
            case ShapeKind.Box:
                {
                    var m = Mat3.FromQuaternion(sq);
                    var e = s.HalfExtents;
                    ext = Vector3.Abs(m.C0) * e.X + Vector3.Abs(m.C1) * e.Y + Vector3.Abs(m.C2) * e.Z;
                    break;
                }
            default:
                ext = new Vector3(s.Hull!.BoundingRadius);
                break;
        }
        var lo = c - ext;
        var hi = c + ext;
        float margin = SpeculativeDistance;
        if (dt > 0)
        {   // [malleus-physics] swept by the clamped speeds: never more than a step at the speed limit and half a turn
            var v = b.LinearVelocity;
            float vl = v.Length();
            if (vl > MaxLinearSpeed)
                v *= MaxLinearSpeed / vl;
            var d = v * dt;
            float ang = MathF.Min(b.AngularVelocity.Length() * dt, MathF.PI) * b.BoundRadius;
            lo = Vector3.Min(lo, lo + d) - new Vector3(ang);
            hi = Vector3.Max(hi, hi + d) + new Vector3(ang);
        }
        b.Aabb0 = lo - new Vector3(margin);
        b.Aabb1 = hi + new Vector3(margin);
    }

    /// <summary>How far ahead contacts are kept for a pair (speculative margin: what they can close this step).</summary>
    private float Spec(int a, int b, float dt)
    {
        float v = 0;
        if (a >= 0)
        {
            ref var A = ref _bodies[a];
            v += A.LinearVelocity.Length() + A.AngularVelocity.Length() * A.BoundRadius;
        }
        if (b >= 0)
        {
            ref var B = ref _bodies[b];
            v += B.LinearVelocity.Length() + B.AngularVelocity.Length() * B.BoundRadius;
        }
        return SpeculativeDistance + MathF.Min(v * dt, 1.5f);
    }

    private void CollideRange(int c0, int c1)
    {
        float dt = FixedDt;
        for (int c = c0; c < c1; c++)
        {
            ref var cd = ref _cands[c];
            if (cd.Terrain)
                continue;
            ref var m = ref _raw[c];
            m.Count = 0;
            var pb = Dynamics.Collide.ScratchB;
            var pa = Dynamics.Collide.ScratchA;
            ref var B = ref _bodies[cd.B];
            var prB = Dynamics.Collide.Make(B.Shape, B.Origin, B.Rotation, pb);
            Proxy prA;
            if (cd.A >= 0)
            {
                ref var A = ref _bodies[cd.A];
                prA = Dynamics.Collide.Make(A.Shape, A.Origin, A.Rotation, pa);
            }
            else
                prA = Dynamics.Collide.Make(_statics[cd.Static], pa);
            Dynamics.Collide.Pair(prA, prB, Spec(cd.A, cd.B, dt), ref m);
        }
    }

    /// <summary>Contacts of a body with the terrain: its lowest features against the local tangent planes.</summary>
    private void TerrainManifold(int bi, float dt, ref RawManifold m)
    {
        var st = Statics!;
        ref var b = ref _bodies[bi];
        float spec = Spec(-1, bi, dt);
        var s = b.Shape;
        var org = b.Origin;
        var q = b.Rotation;
        var c = org + Vector3.Transform(s.LocalPos, q);
        var sq = q * s.LocalRot;
        if (!st.Ground(c.X, c.Z, out float gh, out _))
            return;
        if (b.Aabb0.Y > gh + 1.5f)
            return;   // well above the ground everywhere near (the slope bound below is generous)
        Span<Vector3> pts = stackalloc Vector3[64];
        Span<float> rad = stackalloc float[64];
        int n = 0;
        switch (s.Kind)
        {
            case ShapeKind.Sphere:
                pts[n] = c;
                rad[n++] = s.Radius;
                break;
            case ShapeKind.Capsule:
                {
                    var ax = Vector3.Transform(new Vector3(0, s.HalfHeight, 0), sq);
                    pts[n] = c - ax;
                    rad[n++] = s.Radius;
                    pts[n] = c + ax;
                    rad[n++] = s.Radius;
                    if (s.HalfHeight > s.Radius * 1.5f)
                    {
                        pts[n] = c;
                        rad[n++] = s.Radius;
                    }
                    break;
                }
            case ShapeKind.Box:
                for (int k = 0; k < 8; k++)
                {
                    var e = s.HalfExtents;
                    var v = new Vector3((k & 1) != 0 ? e.X : -e.X, (k & 2) != 0 ? e.Y : -e.Y, (k & 4) != 0 ? e.Z : -e.Z);
                    pts[n] = c + Vector3.Transform(v, sq);
                    rad[n++] = 0;
                }
                break;
            default:
                {
                    var t = s.Hull!.Topo;
                    for (int k = 0; k < t.NV && n < 64; k++)
                    {
                        pts[n] = c + Vector3.Transform(t.Verts[k], sq);
                        rad[n++] = 0;
                    }
                    break;
                }
        }
        // per point: its own tangent plane; the manifold normal is the deepest point's (terrain normals vary slowly)
        Span<float> sep = stackalloc float[64];
        Span<Vector3> at = stackalloc Vector3[64];
        Span<Vector3> nn = stackalloc Vector3[64];
        Span<int> fid = stackalloc int[64];
        int deepest = -1;
        float best = float.PositiveInfinity;
        int kept = 0;
        for (int k = 0; k < n; k++)
        {
            var p = pts[k];
            if (!st.Ground(p.X, p.Z, out float h, out var nrm))
                continue;
            float sp = Vector3.Dot(p - new Vector3(p.X, h, p.Z), nrm) - rad[k];
            if (sp > spec)
                continue;
            sep[kept] = sp;
            at[kept] = p - nrm * (rad[k] + sp * 0.5f);
            nn[kept] = nrm;
            pts[kept] = pts[k];
            fid[kept] = k;   // ([malleus-physics] the feature's own id)
            if (sp < best)
            {
                best = sp;
                deepest = kept;
            }
            kept++;
        }
        if (kept == 0)
            return;
        var N = nn[deepest];
        m.Normal = N;
        if (kept <= 4)
        {
            for (int k = 0; k < kept; k++)
                m.Add(at[k], sep[k], fid[k]);
            return;
        }
        // four: deepest, farthest, and the two widest
        int i1 = -1;
        float bd = -1;
        for (int k = 0; k < kept; k++)
        {
            float d = Vector3.DistanceSquared(at[k], at[deepest]);
            if (d > bd)
            {
                bd = d;
                i1 = k;
            }
        }
        var e1 = at[i1] - at[deepest];
        int i2 = -1, i3 = -1;
        float a2 = 0, a3 = 0;
        for (int k = 0; k < kept; k++)
        {
            if (k == deepest || k == i1)
                continue;
            float ar = Vector3.Dot(Vector3.Cross(e1, at[k] - at[deepest]), N);
            if (ar > a2)
            {
                a2 = ar;
                i2 = k;
            }
            else if (-ar > a3)
            {
                a3 = -ar;
                i3 = k;
            }
        }
        m.Add(at[deepest], sep[deepest], fid[deepest]);
        m.Add(at[i1], sep[i1], fid[i1]);
        if (i2 >= 0)
            m.Add(at[i2], sep[i2], fid[i2]);
        if (i3 >= 0)
            m.Add(at[i3], sep[i3], fid[i3]);
    }

    private void AddContact(int ci, ref RawManifold m)
    {
        ref var cd = ref _cands[ci];
        if (_contactN == _contacts.Length)
        {
            Array.Resize(ref _contacts, _contacts.Length * 2);
        }
        ref var c = ref _contacts[_contactN++];
        c = default;
        c.BodyA = cd.A;
        c.BodyB = cd.B;
        c.N = m.Normal;
        QMath.Basis(c.N, out c.T1, out c.T2);
        ref var B = ref _bodies[cd.B];
        float fB = B.Shape.Friction, rB = B.Shape.Restitution;
        float fA, rA;
        int user = 0;
        if (cd.A >= 0)
        {
            ref var A = ref _bodies[cd.A];
            fA = A.Shape.Friction;
            rA = A.Shape.Restitution;
            c.Key = PairKey(cd.A, cd.B);
        }
        else if (cd.Terrain)
        {
            var mp = m.P[0].Point;
            fA = Statics!.GroundFriction(mp.X, mp.Z, out user);
            rA = 0.05f;
            c.Key = -(((long)cd.B << 32) | 0x7fffffffL) - 1;
        }
        else
        {
            ref var S = ref _statics[cd.Static];
            fA = S.Friction;
            rA = S.Restitution;
            user = S.User;
            c.Key = -(((long)cd.B << 32) | (uint)(S.Key & 0x7fffffff)) - 1;
        }
        c.Friction = MathF.Sqrt(MathF.Max(0, fA * fB));
        c.Restitution = MathF.Max(rA, rB);
        c.StaticUser = user;
        c.Stiff = cd.A < 0 || _bodies[cd.A].Type != BodyType.Dynamic || B.Type != BodyType.Dynamic;
        var xA = cd.A >= 0 ? _bodies[cd.A].Position : Vector3.Zero;
        var qA = cd.A >= 0 ? _bodies[cd.A].Rotation : Quaternion.Identity;
        var xB = B.Position;
        var qBc = Quaternion.Conjugate(B.Rotation);
        var qAc = Quaternion.Conjugate(qA);
        c.Count = m.Count;
        for (int k = 0; k < m.Count; k++)
        {
            ref var mp = ref m.P[k];
            ref var p = ref c.P[k];
            p.RA = mp.Point - xA;
            p.RB = mp.Point - xB;
            p.LocalA = Vector3.Transform(p.RA, qAc);
            p.LocalB = Vector3.Transform(p.RB, qBc);
            p.BaseSep = mp.Separation - Vector3.Dot(p.RB - p.RA, c.N);
            p.Id = mp.Id;
            // warm start from last step's matching point (same pair: the same feature, else the nearest anchor on body B — within
            // 5 cm and within a third of the body's size: a short limb's ends and middle are only centimetres apart).
            // [malleus-physics] The friction impulse carries over as a vector (the tangent frame is rebuilt each step): kept as
            // two numbers it was applied along turned axes — a kick to a resting thin limb.
            if (_prevMap.TryGetValue(c.Key, out int pi))
            {
                ref var pc = ref _prev[pi];
                float lim = MathF.Min(0.05f, B.BoundRadius * 0.33f), bd = lim * lim;
                int bk = -1;
                for (int q = 0; q < pc.Count; q++)
                if (pc.P[q].Id == mp.Id && Vector3.DistanceSquared(pc.P[q].LocalB, p.LocalB) < 0.05f * 0.05f)
                {
                    bk = q;
                    bd = 0;
                    break;
                }
                if (bk < 0)
                for (int q = 0; q < pc.Count; q++)
                {
                    float d = Vector3.DistanceSquared(pc.P[q].LocalB, p.LocalB);
                    if (d < bd)
                    {
                        bd = d;
                        bk = q;
                    }
                }
                if (bk >= 0 && Vector3.Dot(pc.N, c.N) > 0.95f)
                {
                    p.Pn = pc.P[bk].Pn;
                    var tw = pc.T1 * pc.P[bk].Pt1 + pc.T2 * pc.P[bk].Pt2;
                    p.Pt1 = Vector3.Dot(tw, c.T1);
                    p.Pt2 = Vector3.Dot(tw, c.T2);
                }
            }
        }
    }

    // ───────────────────────── islands + solve ─────────────────────────
    private int Find(int x)
    {
        while (_unionFind[x] != x)
        {
            _unionFind[x] = _unionFind[_unionFind[x]];
            x = _unionFind[x];
        }
        return x;
    }
    private void Union(int a, int b)
    {
        a = Find(a);
        b = Find(b);
        if (a != b)
        {
            if (a < b)
                _unionFind[b] = a;
            else
                _unionFind[a] = b;
        }
    }

    private void Solve(float dt)
    {
        int n = _awakeN;
        Grow(ref _solverBodies, n + 1);
        Grow(ref _unionFind, n + 1);
        Grow(ref _islandOf, n + 1);
        // solver bodies (0 = the static world)
        _solverBodies[0] = new SolverBody { Q = Quaternion.Identity, Q0 = Quaternion.Identity, Body = -1 };
        for (int k = 0; k < n; k++)
        {
            int i = _awake[k];
            ref var b = ref _bodies[i];
            b.Solver = k + 1;
            var R = Mat3.FromQuaternion(b.Rotation);
            ref var s = ref _solverBodies[k + 1];
            s.V = b.LinearVelocity;
            s.W = b.AngularVelocity;
            s.X0 = s.X = b.Position;
            s.Q0 = s.Q = b.Rotation;
            s.InvMass = b.Type == BodyType.Dynamic ? b.InvMass : 0;
            s.InvI = b.Type == BodyType.Dynamic ? Mat3.Rotate(R, b.InvInertiaLocal) : default;
            s.LinDamp = b.LinearDamping;
            s.AngDamp = b.AngularDamping;
            s.GravityScale = b.Type == BodyType.Dynamic ? b.GravityScale : 0;
            s.Force = b.Force;
            s.Torque = b.Torque;
            s.Body = i;
            b.StepStartPos = b.Position;
            b.PrevPosition = b.Position;
            b.PrevRotation = b.Rotation;
            Water(ref b, ref s);
            _unionFind[k + 1] = k + 1;
        }
        _unionFind[0] = 0;
        _stepId++;
        for (int k = 0; k < n; k++)
            _bodies[_awake[k]].SolverStep = _stepId;
        // bodies that do not move this step but hold joints (static anchors, resting kinematic bodies): fixed slots, in no island
        int nFixed = n;
        for (int k = 0; k < _jointHigh; k++)
        {
            ref var j = ref _joints[k];
            if (!j.Alive)
                continue;
            for (int side = 0; side < 2; side++)
            {
                int bi = side == 0 ? j.BodyA : j.BodyB;
                if (bi < 0)
                    continue;
                ref var b = ref _bodies[bi];
                if (b.Awake || b.Type == BodyType.Dynamic || b.SolverStep == _stepId)
                    continue;
                nFixed++;
                Grow(ref _solverBodies, nFixed + 1);
                Grow(ref _unionFind, nFixed + 1);
                Grow(ref _islandOf, nFixed + 1);
                b.Solver = nFixed;
                b.SolverStep = _stepId;
                _solverBodies[nFixed] = new SolverBody { X0 = b.Position, X = b.Position, Q0 = b.Rotation, Q = b.Rotation, Body = bi };
                _unionFind[nFixed] = nFixed;
            }
        }
        // active joints
        Grow(ref _activeJoints, _jointHigh);
        _activeJointN = 0;
        for (int k = 0; k < _jointHigh; k++)
        {
            ref var j = ref _joints[k];
            if (!j.Alive)
                continue;
            bool aIn = j.BodyA < 0 || _bodies[j.BodyA].SolverStep == _stepId;
            bool bIn = j.BodyB < 0 || _bodies[j.BodyB].SolverStep == _stepId;
            bool anyAwake = (j.BodyA >= 0 && _bodies[j.BodyA].Awake) || (j.BodyB >= 0 && _bodies[j.BodyB].Awake);
            if (!aIn || !bIn || !anyAwake)
                continue;
            j.SA = j.BodyA >= 0 ? _bodies[j.BodyA].Solver : 0;
            j.SB = j.BodyB >= 0 ? _bodies[j.BodyB].Solver : 0;
            _activeJoints[_activeJointN++] = k;
            if (j.SA > 0 && j.SB > 0 && j.SA <= n && j.SB <= n)
                Union(j.SA, j.SB);
        }
        for (int c = 0; c < _contactN; c++)
        {
            ref var ct = ref _contacts[c];
            ct.A = ct.BodyA >= 0 ? _bodies[ct.BodyA].Solver : 0;
            ct.B = _bodies[ct.BodyB].Solver;
            if (ct.BodyA >= 0 && !_bodies[ct.BodyA].Awake)
                ct.A = 0;
            if (!_bodies[ct.BodyB].Awake)
                ct.B = 0;
            if (ct.A > 0 && ct.B > 0)
                Union(ct.A, ct.B);
        }
        // islands: roots → dense ids; bodies / contacts / joints grouped by island (counting sort)
        _islandN = 0;
        for (int k = 1; k <= n; k++)
            _islandOf[k] = -1;
        for (int k = 1; k <= n; k++)
        {
            int r = Find(k);
            if (_islandOf[r] < 0)
                _islandOf[r] = _islandN++;
        }
        int ni = _islandN;
        Grow(ref _islandBodyStart, ni + 1);
        Grow(ref _islandBodyEnd, ni + 1);
        Grow(ref _islandContactStart, ni + 1);
        Grow(ref _islandContactEnd, ni + 1);
        Grow(ref _islandJointStart, ni + 1);
        Grow(ref _islandJointEnd, ni + 1);
        Grow(ref _islandOrder, ni);
        for (int i = 0; i <= ni; i++)
        {
            _islandBodyStart[i] = 0;
            _islandContactStart[i] = 0;
            _islandJointStart[i] = 0;
        }
        for (int k = 1; k <= n; k++)
            _islandBodyStart[_islandOf[Find(k)] + 1]++;
        for (int c = 0; c < _contactN; c++)
        {
            ref var ct = ref _contacts[c];
            int s = ct.B > 0 ? ct.B : ct.A;
            ct.Island = s > 0 ? _islandOf[Find(s)] : -1;
            if (ct.Island >= 0)
                _islandContactStart[ct.Island + 1]++;
        }
        for (int q = 0; q < _activeJointN; q++)
        {
            ref var j = ref _joints[_activeJoints[q]];
            int s = j.SB > 0 && j.SB <= n ? j.SB : j.SA <= n ? j.SA : 0;
            j.Island = s > 0 ? _islandOf[Find(s)] : -1;
            if (j.Island >= 0)
                _islandJointStart[j.Island + 1]++;
        }
        for (int i = 0; i < ni; i++)
        {
            _islandBodyStart[i + 1] += _islandBodyStart[i];
            _islandContactStart[i + 1] += _islandContactStart[i];
            _islandJointStart[i + 1] += _islandJointStart[i];
        }
        for (int i = 0; i < ni; i++)
        {
            _islandBodyEnd[i] = _islandBodyStart[i];
            _islandContactEnd[i] = _islandContactStart[i];
            _islandJointEnd[i] = _islandJointStart[i];
        }
        Grow(ref _islandBodies, n);
        Grow(ref _islandContacts, _contactN);
        Grow(ref _islandJoints, _activeJointN);
        for (int k = 1; k <= n; k++)
        {
            int il = _islandOf[Find(k)];
            _islandBodies[_islandBodyEnd[il]++] = k;
        }
        for (int c = 0; c < _contactN; c++)
        {
            int il = _contacts[c].Island;
            if (il >= 0)
                _islandContacts[_islandContactEnd[il]++] = c;
        }
        for (int q = 0; q < _activeJointN; q++)
        {
            int jk = _activeJoints[q];
            int il = _joints[jk].Island;
            if (il >= 0)
                _islandJoints[_islandJointEnd[il]++] = jk;
        }
        // biggest islands first (balance on the workers)
        for (int i = 0; i < ni; i++)
            _islandOrder[i] = i;
        for (int i = 1; i < ni; i++)
        {
            int v = _islandOrder[i], w = _islandBodyEnd[v] - _islandBodyStart[v] + _islandContactEnd[v] - _islandContactStart[v], k = i - 1;
            while (k >= 0 && _islandBodyEnd[_islandOrder[k]] - _islandBodyStart[_islandOrder[k]] + _islandContactEnd[_islandOrder[k]] - _islandContactStart[_islandOrder[k]] < w)
            {
                _islandOrder[k + 1] = _islandOrder[k];
                k--;
            }
            _islandOrder[k + 1] = v;
        }
        // softness for this substep length
        int subs = Math.Max(1, Substeps);
        _stepDt = dt / subs;
        _invStepDt = 1 / _stepDt;
        float hz = MathF.Min(ContactHertz, 0.25f * _invStepDt);
        _softContact = Softness.Make(hz, ContactDampingRatio, _stepDt);
        _softStatic = Softness.Make(2 * hz, ContactDampingRatio, _stepDt);
        _softJoint = Softness.Make(2 * hz, JointDampingRatio, _stepDt);
        _solveBody ??= SolveIslands;
        if (ForceParallel && ni > 1)
            Jobs.For(ni, 1, _solveBody);
        else if (Parallel && ni > 1)
            _siteSolve.For(ni, 1, _solveBody);
        else
            SolveIslands(0, ni);
        Stats.ParallelSolve = ForceParallel || _siteSolve.LastParallel;
        // write back, joint forces, sleep
        for (int k = 1; k <= n; k++)
        {
            ref var s = ref _solverBodies[k];
            ref var b = ref _bodies[s.Body];
            b.Position = s.X;
            b.Rotation = s.Q;
            b.LinearVelocity = s.V;
            b.AngularVelocity = s.W;
            b.Force = Vector3.Zero;
            b.Torque = Vector3.Zero;
        }
        for (int q = 0; q < _activeJointN; q++)
        {
            ref var j = ref _joints[_activeJoints[q]];
            j.Force = (j.LinImp.Length() + MathF.Abs(j.MaxImp) + MathF.Abs(j.MinImp)) * _invStepDt;
        }
        Continuous(dt);
        Sleep(dt);
        Report();
        // keep this step's contacts for warm starting the next
        (_prev, _contacts) = (_contacts, _prev);
        _prevN = _contactN;
        _prevMap.Clear();
        for (int c = 0; c < _prevN; c++)
            _prevMap[_prev[c].Key] = c;
    }

    private void SolveIslands(int i0, int i1)
    {
        var sb = _solverBodies;
        float h = _stepDt, invH = _invStepDt;
        int subs = Math.Max(1, Substeps);
        var g = Gravity;
        for (int oi = i0; oi < i1; oi++)
        {
            int isl = _islandOrder[oi];
            int b0 = _islandBodyStart[isl], b1 = _islandBodyEnd[isl], c0 = _islandContactStart[isl], c1 = _islandContactEnd[isl], j0 = _islandJointStart[isl], j1 = _islandJointEnd[isl];
            for (int k = c0; k < c1; k++)
                ContactSolver.Prepare(ref _contacts[_islandContacts[k]], sb);
            for (int step = 0; step < subs; step++)
            {
                // velocities
                for (int k = b0; k < b1; k++)
                {
                    ref var s = ref sb[_islandBodies[k]];
                    if (s.InvMass == 0)
                        continue;
                    s.V = s.V * (1 / (1 + h * s.LinDamp)) + (s.Force * s.InvMass + g * s.GravityScale) * h;
                    s.W = s.W * (1 / (1 + h * s.AngDamp)) + (s.InvI * s.Torque) * h;
                    float vl = s.V.LengthSquared();
                    if (vl > MaxLinearSpeed * MaxLinearSpeed)
                        s.V *= MaxLinearSpeed / MathF.Sqrt(vl);
                    float maxW = 0.25f * MathF.PI * invH;
                    float wl = s.W.LengthSquared();
                    if (wl > maxW * maxW)
                        s.W *= maxW / MathF.Sqrt(wl);
                }
                for (int k = j0; k < j1; k++)
                    JointSolver.WarmStart(ref _joints[_islandJoints[k]], sb);
                for (int k = c0; k < c1; k++)
                    ContactSolver.WarmStart(ref _contacts[_islandContacts[k]], sb);
                for (int k = j0; k < j1; k++)
                    JointSolver.Solve(ref _joints[_islandJoints[k]], sb, h, invH, _softJoint, true);
                for (int k = c0; k < c1; k++)
                {
                    ref var ct = ref _contacts[_islandContacts[k]];
                    ContactSolver.Solve(ref ct, sb, invH, ct.Stiff ? _softStatic : _softContact, true);
                }
                // positions ([malleus-physics] the solved velocities bounded as well: a light part a stiff row has flung moves
                // at most a step at the speed limit and an eighth of a turn per substep)
                for (int k = b0; k < b1; k++)
                {
                    ref var s = ref sb[_islandBodies[k]];
                    float vl = s.V.LengthSquared();
                    if (vl > MaxLinearSpeed * MaxLinearSpeed)
                        s.V *= MaxLinearSpeed / MathF.Sqrt(vl);
                    float maxW = 0.25f * MathF.PI * invH, wl = s.W.LengthSquared();
                    if (wl > maxW * maxW)
                        s.W *= maxW / MathF.Sqrt(wl);
                    s.X += s.V * h;
                    s.Q = QMath.Integrate(s.Q, s.W, h);
                }
                // relax
                for (int k = j0; k < j1; k++)
                    JointSolver.Solve(ref _joints[_islandJoints[k]], sb, h, invH, _softJoint, false);
                for (int k = c0; k < c1; k++)
                {
                    ref var ct = ref _contacts[_islandContacts[k]];
                    ContactSolver.Solve(ref ct, sb, invH, ct.Stiff ? _softStatic : _softContact, false);
                }
            }
            for (int k = c0; k < c1; k++)
                ContactSolver.Restitution(ref _contacts[_islandContacts[k]], sb);
            for (int it = 0; it < JointProjection; it++)
                for (int k = j0; k < j1; k++)
                    JointSolver.Project(ref _joints[_islandJoints[k]], sb);
        }
    }

    /// <summary>Buoyancy (Archimedes on the submerged part of the shape, applied where it is submerged) and water drag.</summary>
    private void Water(ref Body b, ref SolverBody s)
    {
        b.Submerged = 0;
        s.LinDamp = b.LinearDamping;
        s.AngDamp = b.AngularDamping;
        var st = Statics;
        if (st == null || b.Buoyancy <= 0 || b.Type != BodyType.Dynamic)
            return;
        var sh = b.Shape;
        var org = b.Origin;
        var q = b.Rotation;
        var c = org + Vector3.Transform(sh.LocalPos, q);
        var sq = q * sh.LocalRot;
        float wl0 = st.Water(c.X, c.Z);
        if (float.IsNaN(wl0))
            return;
        float r = sh.BoundingRadius;
        if (c.Y - r > wl0)
            return;
        // sample points along the shape (each with its share of the volume and a vertical half-size)
        Span<Vector3> p = stackalloc Vector3[8];
        int np;
        float half;
        switch (sh.Kind)
        {
            case ShapeKind.Capsule:
                {
                    var ax = Vector3.Transform(new Vector3(0, sh.HalfHeight, 0), sq);
                    p[0] = c - ax;
                    p[1] = c;
                    p[2] = c + ax;
                    np = 3;
                    half = sh.Radius;
                    break;
                }
            case ShapeKind.Box:
                {
                    np = 8;
                    var e = sh.HalfExtents * 0.5f;
                    for (int k = 0; k < 8; k++)
                        p[k] = c + Vector3.Transform(new Vector3((k & 1) != 0 ? e.X : -e.X, (k & 2) != 0 ? e.Y : -e.Y, (k & 4) != 0 ? e.Z : -e.Z), sq);
                    var m = Mat3.FromQuaternion(sq);
                    half = MathF.Abs(m.C0.Y) * e.X + MathF.Abs(m.C1.Y) * e.Y + MathF.Abs(m.C2.Y) * e.Z;
                    break;
                }
            default:
                p[0] = c;
                np = 1;
                half = sh.Kind == ShapeKind.Sphere ? sh.Radius : r * 0.7f;
                break;
        }
        float vEach = b.Volume / np, total = 0;
        var F = Vector3.Zero;
        var T = Vector3.Zero;
        for (int k = 0; k < np; k++)
        {
            float wl = st.Water(p[k].X, p[k].Z);
            if (float.IsNaN(wl))
                continue;
            float f = Math.Clamp((wl - (p[k].Y - half)) / (2 * half), 0, 1);
            if (f <= 0)
                continue;
            total += f;
            var fk = new Vector3(0, WaterDensity * -Gravity.Y * vEach * f * b.Buoyancy, 0);
            F += fk;
            T += Vector3.Cross(p[k] - b.Position, fk);
        }
        float sub = total / np;
        b.Submerged = sub;
        s.Force += F;
        s.Torque += T;
        s.LinDamp += WaterLinearDrag * sub;
        s.AngDamp += WaterAngularDrag * sub;
    }

    /// <summary>Continuous collision for what moved farther than its own size: the centre's path is cast against the
    /// terrain and the static pieces gathered for it, and the body is put back at the first hit.</summary>
    private void Continuous(float dt)
    {
        var st = Statics;
        if (st == null)
            return;
        for (int q = 0; q < _awakeN; q++)
        {
            int i = _awake[q];
            ref var b = ref _bodies[i];
            if (b.Type != BodyType.Dynamic)
                continue;
            // [malleus-physics] jointed parts (ragdolls) are never moved back here: their joints would be torn and a light part
            // flung; speculative contacts keep them out of the level (Bullet still sweeps)
            if (b.Joints > 0 && !b.Bullet)
                continue;
            var d = b.Position - b.StepStartPos;
            float len = d.Length();
            float core = MinExtent(b.Shape);
            if (!b.Bullet && len < core)
                continue;
            // the terrain: the centre must stay above it by its core
            if (st.Ground(b.Position.X, b.Position.Z, out float h, out var n) && b.Position.Y < h + core * 0.5f && st.Ground(b.StepStartPos.X, b.StepStartPos.Z, out float h0, out _) && b.StepStartPos.Y >= h0)
            {
                b.Position = new Vector3(b.Position.X, h + core * 0.5f, b.Position.Z);
                float vn = Vector3.Dot(b.LinearVelocity, n);
                if (vn < 0)
                    b.LinearVelocity -= n * vn;
            }
            // static pieces: ray vs convex (planes)
            if (len < 1e-4f)
                continue;
            float tHit = 1;
            Vector3 nHit = default;
            var poly = Dynamics.Collide.ScratchA;
            for (int c = 0; c < _candN; c++)
            {
                ref var cd = ref _cands[c];
                if (cd.B != i || cd.A >= 0 || cd.Terrain)
                    continue;
                var pr = Dynamics.Collide.Make(_statics[cd.Static], poly);
                if (pr.Kind != 2)
                    continue;
                if (RayPoly(poly, b.StepStartPos, d, out float t, out var nn) && t < tHit)
                {
                    tHit = t;
                    nHit = nn;
                }
            }
            if (tHit < 1)
            {
                float back = MathF.Min(core * 0.5f, tHit * len) / len;
                b.Position = b.StepStartPos + d * MathF.Max(0, tHit - back);
                float vn = Vector3.Dot(b.LinearVelocity, nHit);
                if (vn < 0)
                    b.LinearVelocity -= nHit * vn;
            }
        }
    }
    private static float MinExtent(in ShapeDef s) => s.Kind switch
    {
        ShapeKind.Sphere or ShapeKind.Capsule => s.Radius,
        ShapeKind.Box => MathF.Min(s.HalfExtents.X, MathF.Min(s.HalfExtents.Y, s.HalfExtents.Z)),
        _ => s.Hull!.BoundingRadius * 0.4f,
    };
    private static bool RayPoly(Poly p, Vector3 o, Vector3 d, out float t, out Vector3 n)
    {
        float tin = 0, tout = 1;
        n = default;
        t = 0;
        bool entered = false;
        for (int f = 0; f < p.NF; f++)
        {
            float num = p.D[f] - Vector3.Dot(p.N[f], o), den = Vector3.Dot(p.N[f], d);
            if (MathF.Abs(den) < 1e-9f)
            {
                if (num < 0)
                    return false;
                continue;
            }
            float tt = num / den;
            if (den < 0)
            {
                if (tt > tin)
                {
                    tin = tt;
                    n = p.N[f];
                    entered = true;
                }
            }
            else if (tt < tout)
                tout = tt;
            if (tin > tout)
                return false;
        }
        if (!entered)
            return false;   // started inside: the contacts handle it
        t = tin;
        return true;
    }

    private void Sleep(float dt)
    {
        float lt = LinearSleepTolerance * LinearSleepTolerance, at = AngularSleepTolerance * AngularSleepTolerance;
        for (int isl = 0; isl < _islandN; isl++)
        {
            float minT = float.PositiveInfinity;
            bool can = true;
            for (int k = _islandBodyStart[isl]; k < _islandBodyEnd[isl]; k++)
            {
                ref var b = ref _bodies[_solverBodies[_islandBodies[k]].Body];
                if (!b.AllowSleep)
                    can = false;
                if (b.Type == BodyType.Kinematic && (b.LinearVelocity != Vector3.Zero || b.AngularVelocity != Vector3.Zero))
                    can = false;
                if (b.LinearVelocity.LengthSquared() > lt || b.AngularVelocity.LengthSquared() > at)
                    b.SleepTime = 0;
                else
                    b.SleepTime += dt;
                minT = MathF.Min(minT, b.SleepTime);
            }
            if (!can || minT < TimeToSleep)
                continue;
            // the island sleeps as a ring (waking any of it wakes all of it)
            int first = -1, prev = -1;
            for (int k = _islandBodyStart[isl]; k < _islandBodyEnd[isl]; k++)
            {
                int i = _solverBodies[_islandBodies[k]].Body;
                ref var b = ref _bodies[i];
                b.Awake = false;
                b.LinearVelocity = Vector3.Zero;
                b.AngularVelocity = Vector3.Zero;
                b.PrevPosition = b.Position;
                b.PrevRotation = b.Rotation;
                if (first < 0)
                    first = i;
                else
                    _sleepNext[prev] = i;
                prev = i;
            }
            if (prev >= 0)
                _sleepNext[prev] = first == prev ? -1 : first;
        }
    }

    private void Report()
    {
        int pts = 0;
        for (int c = 0; c < _contactN; c++)
        {
            ref var ct = ref _contacts[c];
            pts += ct.Count;
            float best = 0;
            int bk = -1;
            for (int k = 0; k < ct.Count; k++)
            {
                ref var p = ref ct.P[k];
                if (p.MaxPn > 0 && -p.RelVel > best)
                {
                    best = -p.RelVel;
                    bk = k;
                }
            }
            if (bk < 0 || best < ImpactThreshold)
                continue;
            ref var pp = ref ct.P[bk];
            var pos = (ct.BodyA >= 0 ? _bodies[ct.BodyB].Position : _bodies[ct.BodyB].Position) + pp.RB;
            Impacts.Add(new Impact
            {
                A = new BodyId(ct.BodyB, _bodies[ct.BodyB].Gen),
                B = ct.BodyA >= 0 ? new BodyId(ct.BodyA, _bodies[ct.BodyA].Gen) : BodyId.None,
                Point = pos,
                Normal = ct.N,
                Speed = best,
                StaticUser = ct.StaticUser,
                Terrain = ct.Key == -(((long)ct.BodyB << 32) | 0x7fffffffL) - 1,
            });
        }
        Stats.Points = pts;
    }

    /// <summary>Allocation-free ray cast against the bodies (sphere-swept bounds, then the exact shape). Nearest hit.</summary>
    public bool RaycastBodies(Vector3 origin, Vector3 dir, float maxDist, out BodyId hit, out float dist, int ignoreGroup = 0)
    {
        hit = BodyId.None;
        dist = maxDist;
        for (int i = 0; i < _bodyHigh; i++)
        {
            ref var b = ref _bodies[i];
            if (!b.Alive || (ignoreGroup != 0 && b.Group == ignoreGroup))
                continue;
            var oc = origin - b.Position;
            float bb = Vector3.Dot(oc, dir), cc = oc.LengthSquared() - b.BoundRadius * b.BoundRadius;
            float disc = bb * bb - cc;
            if (disc < 0)
                continue;
            float t = -bb - MathF.Sqrt(disc);
            if (t < 0)
                t = 0;
            if (t > dist)
                continue;
            hit = new BodyId(i, b.Gen);
            dist = t;
        }
        return !hit.IsNone;
    }
}
