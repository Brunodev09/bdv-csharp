// [wyrdmark-physics] BdvEngine.Physics3D: the engine's 3D physics, Jolt inside. One PhysicsWorld3D = one Jolt PhysicsSystem with
// its job system, the data-driven collision groups, the engine's own contact / character listeners, interpolation for
// rendering, characters, buoyancy, heightfields and joints. Lives in BdvEngine.Core: a dedicated server and a Core-only game
// sim simulate exactly what the client does. Doc: docs/native/physics3d.md. Gate: tools/check_physics3d.cs.
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using JoltPhysicsSharp;

namespace BdvEngine.Physics3D;

/// <summary>How a body moves.</summary>
public enum BodyMotion : byte
{
    Static, Kinematic, Dynamic
}

/// <summary>[wyrdmark-nav] <see cref="PhysicsWorld3D.StaticChanged"/>: the static body that changed (still alive when it is being
/// removed: read its filter) and the world box whose collision changed.</summary>
public delegate void StaticChangedHandler(PhysicsWorld3D world, BodyHandle body, Vector3 min, Vector3 max);

/// <summary>A body in a <see cref="PhysicsWorld3D"/> (Jolt's body id: index + sequence; a removed body's handle stops being
/// valid, and a new body in the same slot gets a new sequence).</summary>
public readonly record struct BodyHandle(uint Raw)
{
    public static readonly BodyHandle None = new(0xFFFFFFFFu);
    /// <summary>A real body id (neither <see cref="None"/> nor <c>default</c>: Jolt's sequence numbers start at 1).</summary>
    public bool IsValid => Raw != 0xFFFFFFFFu && Raw != 0;
    public int Index => (int)(Raw & 0x7FFFFF);
    internal BodyID Id => new(Raw);
    public override string ToString() => IsValid ? $"Body#{Index}.{Raw >> 24}" : "Body#none";
}

/// <summary>Everything a body is made from. Start from <see cref="Static"/>, <see cref="Dynamic"/>, <see cref="Kinematic"/> or
/// <see cref="Sensor"/> and adjust with <c>with { … }</c>.</summary>
public struct RigidBodyDesc
{
    public PhysicsShape Shape;
    public Vector3 Position;
    public Quaternion Rotation;
    public BodyMotion Motion;
    public CollisionFilter Filter;
    public float Friction, Restitution, LinearDamping, AngularDamping, GravityScale;
    /// <summary>Mass in kg (0 = shape volume × density). The inertia is scaled with it.</summary>
    public float Mass;
    /// <summary>[wyrdmark-ocean] Principal moments of inertia (kg·m², about the centre of mass along the body's own axes;
    /// zero = the shape's, scaled with <see cref="Mass"/>): a tuned feel — WYRDMARK's ships give Rapier theirs
    /// (<c>setAdditionalMassProperties</c>: a hull's roll inertia 1.6× its box's, the mast and crew it carries). Needs Mass.</summary>
    public Vector3 Inertia;
    public Vector3 LinearVelocity, AngularVelocity;
    /// <summary>A sensor detects overlaps (contact events with <see cref="ContactEvent.Sensor"/>) and never pushes anything.</summary>
    public bool IsSensor;
    /// <summary>Continuous collision (a linear cast every step): arrows, thrown spears, fast debris never tunnel through thin walls.</summary>
    public bool Ccd;
    public bool AllowSleep;
    /// <summary>Start awake (dynamic / kinematic bodies).</summary>
    public bool Active;
    /// <summary>Report this body's contacts as <see cref="ContactEvent"/>s (impact sounds, damage). Sensors always report.</summary>
    public bool ReportContacts;
    /// <summary>Keep its previous and current pose for <see cref="PhysicsWorld3D.GetInterpolatedPose"/> (things you draw).</summary>
    public bool Interpolate;
    /// <summary>Lock rotation (a body that only translates: a sliding door, a character proxy).</summary>
    public bool LockRotation;
    /// <summary>A kinematic or sensor body also collides with statics (a sensor that must see terrain and buildings).</summary>
    public bool KinematicSeesStatic;
    /// <summary>Extra work to remove ghost contacts on internal mesh / heightfield edges (smooth rolling over terrain).</summary>
    public bool SmoothEdges;
    public float MaxLinearVelocity;
    /// <summary>The game's own id for this body (an entity id): comes back on every hit and contact.</summary>
    public ulong UserData;
    /// <summary>The managed object behind this body (a component, an entity) — <see cref="PhysicsWorld3D.OwnerOf"/>.</summary>
    public object? Owner;

    public static RigidBodyDesc Static(PhysicsShape shape, Vector3 position, Quaternion? rotation = null, uint group = CollisionGroups.Static)
        => Make(shape, position, rotation, BodyMotion.Static, new CollisionFilter(group));
    public static RigidBodyDesc Dynamic(PhysicsShape shape, Vector3 position, Quaternion? rotation = null, float mass = 0)
        => Make(shape, position, rotation, BodyMotion.Dynamic, CollisionFilter.DynamicBody) with
        {
            Mass = mass,
            Interpolate = true
        };
    public static RigidBodyDesc Kinematic(PhysicsShape shape, Vector3 position, Quaternion? rotation = null, uint group = CollisionGroups.Dynamic)
        => Make(shape, position, rotation, BodyMotion.Kinematic, new CollisionFilter(group)) with
        {
            Interpolate = true
        };
    public static RigidBodyDesc Sensor(PhysicsShape shape, Vector3 position, Quaternion? rotation = null, uint mask = CollisionGroups.All & ~CollisionGroups.Trigger)
        => Make(shape, position, rotation, BodyMotion.Static, new CollisionFilter(CollisionGroups.Trigger, mask)) with
        {
            IsSensor = true
        };

    private static RigidBodyDesc Make(PhysicsShape shape, Vector3 p, Quaternion? q, BodyMotion m, CollisionFilter f) => new()
    {
        Shape = shape,
        Position = p,
        Rotation = q ?? Quaternion.Identity,
        Motion = m,
        Filter = f,
        Friction = 0.6f,
        Restitution = 0.05f,
        LinearDamping = 0.05f,
        AngularDamping = 0.2f,
        GravityScale = 1,
        AllowSleep = true,
        Active = true,
        MaxLinearVelocity = 500,
    };
}

[Flags]
internal enum BodyFlags : byte
{
    None = 0, Live = 1, ReportContacts = 2, Sensor = 4, CharacterProxy = 8, Interpolated = 16, Buoyant = 32, Heightfield = 64
}

internal struct BodyRec
{
    public uint Id;
    public BodyFlags Flags;
    public BodyMotion Motion;
    public uint Layer;          // group | mask << 16
    public int Track;           // interpolation slot or -1
    public int Character;       // character slot (proxies) or -1
    public ulong UserData;
    public object? Owner;
    public PhysicsShape? Shape;
    public Vector3 Inertia;     // [wyrdmark-ocean] RigidBodyDesc.Inertia (zero = the shape's)
}

/// <summary>Per-world counters (plain fields: the editor's Stats panel and the gate read them).</summary>
public sealed class PhysicsStats
{
    public int Bodies, ActiveBodies, StaticBodies, Characters, Joints, Heightfields, Buoyant;
    public long Steps;
    /// <summary>Last step: total, Jolt's Update, the character pass, buoyancy, contact dispatch (ms).</summary>
    public double StepMs, SolverMs, CharactersMs, BuoyancyMs, EventsMs;
    /// <summary>Moving averages (ms) — what the HUD shows.</summary>
    public double StepMsAvg, CharactersMsAvg, SolverMsAvg;
    public int ContactEvents, ContactEventsDropped;
    public long Queries;
    public int ThreadCount;
    /// <summary>With <see cref="PhysicsWorld3D.MeasureAllocations"/>: bytes allocated (all threads) by each phase of the last step:
    /// pre-step, characters, buoyancy, Jolt, the rest (snapshot, events, joints, post-step).</summary>
    public long AllocPre, AllocCharacters, AllocBuoyancy, AllocSolver, AllocAfter;
    internal void Blend()
    {
        const double k = 0.05;
        StepMsAvg = StepMsAvg == 0 ? StepMs : StepMsAvg + (StepMs - StepMsAvg) * k;
        CharactersMsAvg = CharactersMsAvg == 0 ? CharactersMs : CharactersMsAvg + (CharactersMs - CharactersMsAvg) * k;
        SolverMsAvg = SolverMsAvg == 0 ? SolverMs : SolverMsAvg + (SolverMs - SolverMsAvg) * k;
    }
}

/// <summary>
/// The 3D physics world (Jolt): bodies, shapes, joints, characters, heightfields, buoyancy, queries, contact events.
/// <code>
/// var world = new PhysicsWorld3D();
/// var ground = world.CreateBody(RigidBodyDesc.Static(PhysicsShape.Box(new(50, 1, 50)), new(0, -1, 0)));
/// var crate  = world.CreateBody(RigidBodyDesc.Dynamic(PhysicsShape.Box(new(0.5f)), new(0, 5, 0), mass: 40));
/// world.Advance(frameDt);                       // fixed 60 Hz steps; world.Alpha for interpolation
/// world.GetInterpolatedPose(crate, out var p, out var q);
/// </code>
/// <para>Threads: create, change and remove bodies on the thread that steps the world (outside <see cref="Step"/>); queries
/// (<see cref="Raycast"/>, <see cref="CastShape"/>, <see cref="Overlap"/>, the batches) are safe from any thread at any time —
/// a query that arrives while Jolt is solving waits for it. Jolt's own jobs run on its worker pool, sized like the engine's
/// (<see cref="Physics3DSettings.Threads"/>).</para>
/// </summary>
public sealed partial class PhysicsWorld3D : IDisposable
{
    public readonly Physics3DSettings Settings;
    public readonly PhysicsStats Stats = new();
    public string Name;

    internal readonly PhysicsSystem System;
    internal readonly nint Sys;
    internal readonly BodyInterface BI;
    internal readonly nint Bi, BiNoLock;
    internal readonly BodyLockInterface Locks;
    internal readonly NarrowPhaseQuery Narrow, NarrowNoLock;
    internal readonly BodyLockInterface LocksNoLock;
    /// <summary>The thread that steps the world (the creator until the first Step): batches it calls run lock-free.</summary>
    internal int OwnerThread = Environment.CurrentManagedThreadId;
    internal readonly BroadPhaseQuery Broad;
    private readonly JobSystem _jobs;
    private readonly BroadPhaseLayerInterfaceMask _bpi;
    private readonly ObjectLayerPairFilterMask _olpf;
    private readonly ObjectVsBroadPhaseLayerFilterMask _ovbp;
    internal readonly BroadphaseLayerDesc[] BpLayers;
    internal readonly int Slot;
    private bool _disposed;

    internal BodyRec[] Rec;
    private int _liveBodies;

    // ── the step gate: queries from any thread wait while Jolt's Update runs. Striped reader counts (one cache line per
    // slot, a thread uses its own): a query costs one uncontended interlocked op, not a shared lock's cache line ping-pong ──
    private readonly long[] _readers = new long[64 * 8];
    private volatile int _stepping;
    [ThreadStatic] private static int t_inStep;
    [ThreadStatic] private static int t_slot;

    private static readonly object s_worldsLock = new();
    internal static PhysicsWorld3D?[] s_worlds = new PhysicsWorld3D?[8];

    /// <summary>The world components use when they are given none (created on first use).</summary>
    public static PhysicsWorld3D Default
    {
        get
        {
            lock (s_worldsLock)
                return _default ??= new PhysicsWorld3D(new Physics3DSettings(), "default");
        }
        set
        {
            lock (s_worldsLock)
                _default = value;
        }
    }
    private static PhysicsWorld3D? _default;
    internal static bool HasDefault => _default != null;

    public PhysicsWorld3D() : this(new Physics3DSettings()) { }

    public PhysicsWorld3D(Physics3DSettings settings, string name = "physics")
    {
        JoltRuntime.EnsureInit();
        Settings = settings;
        Name = name;
        BpLayers = settings.BroadphaseOrDefault();
        _bpi = new BroadPhaseLayerInterfaceMask((uint)BpLayers.Length);
        for (int i = 0; i < BpLayers.Length; i++)
            _bpi.ConfigureLayer(new BroadPhaseLayer((byte)i), BpLayers[i].Groups, 0);
        _olpf = new ObjectLayerPairFilterMask();
        _ovbp = new ObjectVsBroadPhaseLayerFilterMask(_bpi);
        var ss = new PhysicsSystemSettings
        {
            MaxBodies = settings.MaxBodies,
            MaxBodyPairs = settings.MaxBodyPairs,
            MaxContactConstraints = settings.MaxContactConstraints,
            NumBodyMutexes = 0,
            ObjectLayerPairFilter = _olpf,
            BroadPhaseLayerInterface = _bpi,
            ObjectVsBroadPhaseLayerFilter = _ovbp,
        };
        System = new PhysicsSystem(ss);
        Sys = System.Handle;
        var ps = System.Settings;
        ps.AllowSleeping = settings.AllowSleeping;
        ps.NumVelocitySteps = (uint)Math.Max(2, settings.VelocitySteps);
        ps.NumPositionSteps = (uint)Math.Max(1, settings.PositionSteps);
        ps.PenetrationSlop = Math.Max(0.0005f, settings.PenetrationSlop);
        System.Settings = ps;
        System.Gravity = settings.Gravity;
        BI = System.BodyInterface;
        Bi = BI.Handle;
        BiNoLock = System.BodyInterfaceNoLock.Handle;
        Locks = System.BodyLockInterface;
        Narrow = System.NarrowPhaseQuery;
        Broad = System.BroadPhaseQuery;
        NarrowNoLock = System.NarrowPhaseQueryNoLock;
        LocksNoLock = System.BodyLockInterfaceNoLock;

        int threads = settings.Threads >= 0 ? settings.Threads : JoltRuntime.DefaultThreads();
        Stats.ThreadCount = threads;
        var cfg = new JobSystemThreadPoolConfig { maxJobs = 2048, maxBarriers = 16, numThreads = threads };
        _jobs = new JobSystemThreadPool(in cfg);

        Rec = new BodyRec[Math.Max(1024, settings.MaxBodies)];
        lock (s_worldsLock)
        {
            int slot = Array.IndexOf(s_worlds, null);
            if (slot < 0)
            {
                slot = s_worlds.Length;
                Array.Resize(ref s_worlds, s_worlds.Length * 2);
            }
            s_worlds[slot] = this;
            Slot = slot;
        }
        InitContacts(settings.ContactEventCapacity);
    }
    private static readonly bool s_trace = Environment.GetEnvironmentVariable("BDV_PHYSICS_TRACE") == "1";
    internal static void Tr(string s)
    {
        if (s_trace)
        {
            Console.Error.WriteLine("[physics3d] " + s);
            Console.Error.Flush();
        }
    }

    /// <summary>Gravity (m/s²), live.</summary>
    public Vector3 Gravity
    {
        get => System.Gravity; set => System.Gravity = value;
    }
    /// <summary>Simulated time (s) and steps so far.</summary>
    public double Time
    {
        get; private set;
    }
    public long StepCount
    {
        get; private set;
    }
    /// <summary>Fraction of a step accumulated by <see cref="Advance"/> but not simulated yet (0..1): draw bodies at
    /// lerp(previous, current, Alpha).</summary>
    public float Alpha
    {
        get; private set;
    }
    public float FixedDelta => 1f / Math.Max(1, Settings.TickRate);
    private double _acc;

    /// <summary>Called on the stepping thread before every step (fixed dt): apply forces, drive kinematics, steer characters.</summary>
    public event Action<PhysicsWorld3D, float>? PreStep;
    /// <summary>Called after every step, after the contact events were dispatched.</summary>
    public event Action<PhysicsWorld3D, float>? PostStep;

    /// <summary>Run as many fixed steps as <paramref name="frameDt"/> covers (≤ <see cref="Physics3DSettings.MaxStepsPerFrame"/>),
    /// keep the remainder, set <see cref="Alpha"/>. Returns the steps run.</summary>
    public int Advance(double frameDt)
    {
        double step = 1.0 / Math.Max(1, Settings.TickRate);
        _acc += Math.Max(0, frameDt);
        double cap = step * Math.Max(1, Settings.MaxStepsPerFrame);
        if (_acc > cap)
            _acc = cap;
        int n = 0;
        while (_acc >= step)
        {
            Step((float)step);
            _acc -= step;
            n++;
        }
        Alpha = (float)(_acc / step);
        return n;
    }

    /// <summary>One simulation step of <paramref name="dt"/> seconds: <see cref="PreStep"/> → characters → buoyancy → Jolt →
    /// contact events → joint breaks → interpolation snapshot → <see cref="PostStep"/>.</summary>
    public void Step(float dt)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (dt <= 0)
            return;
        OwnerThread = Environment.CurrentManagedThreadId;
        bool ma = MeasureAllocations;
        long a0 = ma ? GC.GetTotalAllocatedBytes(true) : 0, a1 = 0, a2 = 0, a3 = 0, a4 = 0;
        long t0 = Stopwatch.GetTimestamp();
        PreStep?.Invoke(this, dt);
        if (ma)
            a1 = GC.GetTotalAllocatedBytes(true);
        long t1 = Stopwatch.GetTimestamp();
        StepCharacters(dt);
        if (ma)
            a2 = GC.GetTotalAllocatedBytes(true);
        long t2 = Stopwatch.GetTimestamp();
        StepBuoyancy(dt);
        if (ma)
            a3 = GC.GetTotalAllocatedBytes(true);
        long t3 = Stopwatch.GetTimestamp();
        BeginContactCapture();
        CloseGate();
        t_inStep++;
        PhysicsUpdateError err;
        try
        {
            err = System.Update(dt, Math.Max(1, Settings.Deterministic ? 1 : Settings.CollisionSteps), _jobs);
        }
        finally { t_inStep--; _stepping = 0; }
        if (err != PhysicsUpdateError.None && (_errorsLogged++ < 8))
            Console.Error.WriteLine($"[physics3d] {Name}: Jolt update reported {err} (raise MaxBodyPairs / MaxContactConstraints in Physics3DSettings)");
        long t4 = Stopwatch.GetTimestamp();
        if (ma)
            a4 = GC.GetTotalAllocatedBytes(true);
        Time += dt;
        StepCount++;
        SnapshotTracked();
        DispatchContacts();
        CheckJointBreaks(dt);
        long t5 = Stopwatch.GetTimestamp();
        PostStep?.Invoke(this, dt);
        long t6 = Stopwatch.GetTimestamp();
        if (ma)
        {
            long a5 = GC.GetTotalAllocatedBytes(true);
            Stats.AllocPre = a1 - a0;
            Stats.AllocCharacters = a2 - a1;
            Stats.AllocBuoyancy = a3 - a2;
            Stats.AllocSolver = a4 - a3;
            Stats.AllocAfter = a5 - a4;
        }
        double f = 1000.0 / Stopwatch.Frequency;
        Stats.StepMs = (t6 - t0) * f;
        Stats.CharactersMs = (t2 - t1) * f;
        Stats.BuoyancyMs = (t3 - t2) * f;
        Stats.SolverMs = (t4 - t3) * f;
        Stats.EventsMs = (t5 - t4) * f;
        Stats.Steps = StepCount;
        Stats.Bodies = _liveBodies;
        Stats.Blend();
    }
    private int _errorsLogged;

    /// <summary>Count the bytes each phase of a step allocates (<see cref="PhysicsStats.AllocPre"/> …; a diagnostic, off by default).</summary>
    public bool MeasureAllocations;

    /// <summary>Active (awake, moving) bodies right now.</summary>
    public int ActiveBodyCount => (int)System.GetNumActiveBodies(BodyType.Rigid);

    /// <summary>After adding thousands of static bodies at once (a level load, a big streaming burst): rebuild the broadphase
    /// trees for best query speed. Costly (ms): never per frame. Streaming in small batches needs none.</summary>
    public void OptimizeBroadphase() => System.OptimizeBroadPhase();

    // ───────────────────────────── bodies ─────────────────────────────

    /// <summary>Create and add a body. Main/stepping thread, outside <see cref="Step"/>.</summary>
    public BodyHandle CreateBody(in RigidBodyDesc d)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (d.Shape == null)
            throw new ArgumentException("[physics3d] a body needs a shape");
        var p = d.Position;
        var q = d.Rotation == default ? Quaternion.Identity : Quaternion.Normalize(d.Rotation);
        var mt = d.Motion switch
        {
            BodyMotion.Static => MotionType.Static,
            BodyMotion.Kinematic => MotionType.Kinematic,
            _ => MotionType.Dynamic
        };
        using var bcs = new BodyCreationSettings(d.Shape.Native, in p, in q, mt, d.Filter.Layer);
        bcs.Friction = d.Friction;
        bcs.Restitution = d.Restitution;
        if (d.Motion != BodyMotion.Static)
        {
            bcs.LinearDamping = d.LinearDamping;
            bcs.AngularDamping = d.AngularDamping;
            bcs.GravityFactor = d.GravityScale;
            bcs.AllowSleeping = d.AllowSleep;
            bcs.MotionQuality = d.Ccd ? MotionQuality.LinearCast : MotionQuality.Discrete;
            if (d.MaxLinearVelocity > 0)
                bcs.MaxLinearVelocity = d.MaxLinearVelocity;
            bcs.LinearVelocity = d.LinearVelocity;
            bcs.AngularVelocity = d.AngularVelocity;
            if (d.LockRotation)
                bcs.AllowedDOFs = AllowedDOFs.TranslationX | AllowedDOFs.TranslationY | AllowedDOFs.TranslationZ;
            if (d.Mass > 0)
            {
                var mp = d.Shape.Native.MassProperties;
                mp.ScaleToMass(d.Mass);
                if (d.Inertia.X > 0 && d.Inertia.Y > 0 && d.Inertia.Z > 0)   // [wyrdmark-ocean]
                    mp.Inertia = new Matrix4x4(d.Inertia.X, 0, 0, 0, 0, d.Inertia.Y, 0, 0, 0, 0, d.Inertia.Z, 0, 0, 0, 0, 1);
                bcs.OverrideMassProperties = OverrideMassProperties.MassAndInertiaProvided;
                bcs.MassPropertiesOverride = mp;
            }
        }
        bcs.IsSensor = d.IsSensor;
        if (d.KinematicSeesStatic || d.IsSensor)
            bcs.CollideKinematicVsNonDynamic = true;
        if (d.SmoothEdges)
            bcs.EnhancedInternalEdgeRemoval = true;
        var id = BI.CreateAndAddBody(bcs, d.Active && d.Motion != BodyMotion.Static ? Activation.Activate : Activation.DontActivate);
        if (id.IsInvalid)
            throw new InvalidOperationException($"[physics3d] {Name}: out of bodies (MaxBodies {Settings.MaxBodies})");
        var h = new BodyHandle(id.ID);
        EnsureRec(h.Index);
        ref var r = ref Rec[h.Index];
        r = new BodyRec
        {
            Id = h.Raw,
            Flags = BodyFlags.Live | (d.ReportContacts ? BodyFlags.ReportContacts : 0) | (d.IsSensor ? BodyFlags.Sensor : 0),
            Motion = d.Motion,
            Layer = d.Filter.Layer.Value,
            Track = -1,
            Character = -1,
            UserData = d.UserData,
            Owner = d.Owner,
            Shape = d.Shape,
            Inertia = d.Mass > 0 && d.Inertia.X > 0 && d.Inertia.Y > 0 && d.Inertia.Z > 0 ? d.Inertia : default,
        };
        _liveBodies++;
        if (d.Motion == BodyMotion.Static)
            Stats.StaticBodies++;
        if (d.Interpolate && d.Motion != BodyMotion.Static)
            Track(h);
        if (d.Motion == BodyMotion.Static)
            RaiseStaticChanged(h);   // [wyrdmark-nav]
        return h;
    }

    // ── [wyrdmark-nav] static geometry changes: navigation (or anything derived from the static world) rebuilds what they touch ──
    /// <summary>A world-space box whose static collision changed: a static body was created, removed, moved, reshaped, re-filtered
    /// or made (non-)static, or a heightfield was edited. Raised on the main/stepping thread, right after the change (before a
    /// removal). Allocation-free; navigation marks the tiles overlapping the box for an incremental rebuild.</summary>
    public event StaticChangedHandler? StaticChanged;
    private void RaiseStaticChanged(BodyHandle h)
    {
        if (StaticChanged == null || !IsAlive(h))
            return;
        var (min, max) = GetBounds(h);
        StaticChanged(this, h, min, max);
    }

    private void EnsureRec(int index)
    {
        if (index < Rec.Length)
            return;
        Array.Resize(ref Rec, Math.Max(index + 1, Rec.Length * 2));
    }

    /// <summary>Remove and destroy a body (its joints must go first; its sensor overlaps end).</summary>
    public void RemoveBody(BodyHandle h)
    {
        if (!IsAlive(h))
            return;
        if (Rec[h.Index].Motion == BodyMotion.Static)
            RaiseStaticChanged(h);   // [wyrdmark-nav] (bounds read before it goes)
        ref var r = ref Rec[h.Index];
        if (r.Track >= 0)
            Untrack(h);
        if ((r.Flags & BodyFlags.Buoyant) != 0)
            RemoveBuoyancy(h);
        EndContactsOf(h);
        var id = h.Id;
        BI.RemoveAndDestroyBody(in id);
        if (r.Motion == BodyMotion.Static)
            Stats.StaticBodies--;
        r = default;
        r.Id = 0xFFFFFFFFu;
        r.Track = -1;
        r.Character = -1;
        _liveBodies--;
    }

    public bool IsAlive(BodyHandle h) => h.IsValid && h.Index < Rec.Length && Rec[h.Index].Id == h.Raw && (Rec[h.Index].Flags & BodyFlags.Live) != 0;
    public int BodyCount => _liveBodies;
    public ulong UserDataOf(BodyHandle h) => IsAlive(h) ? Rec[h.Index].UserData : 0;
    public void SetUserData(BodyHandle h, ulong data)
    {
        if (IsAlive(h))
            Rec[h.Index].UserData = data;
    }
    public object? OwnerOf(BodyHandle h) => IsAlive(h) ? Rec[h.Index].Owner : null;
    public void SetOwner(BodyHandle h, object? owner)
    {
        if (IsAlive(h))
            Rec[h.Index].Owner = owner;
    }
    public BodyMotion MotionOf(BodyHandle h) => Rec[h.Index].Motion;
    public PhysicsShape? ShapeOf(BodyHandle h) => IsAlive(h) ? Rec[h.Index].Shape : null;
    public CollisionFilter FilterOf(BodyHandle h) => CollisionFilter.FromLayer(Rec[h.Index].Layer);
    /// <summary>True when the body is a character's proxy (<see cref="CharacterOf"/> finds the character).</summary>
    public bool IsCharacter(BodyHandle h) => IsAlive(h) && (Rec[h.Index].Flags & BodyFlags.CharacterProxy) != 0;

    public unsafe Vector3 GetPosition(BodyHandle h)
    {
        Vector3 p;
        JoltNative.JPH_BodyInterface_GetPosition(Bi, h.Raw, &p);
        return p;
    }
    public unsafe Quaternion GetRotation(BodyHandle h)
    {
        Quaternion q;
        JoltNative.JPH_BodyInterface_GetRotation(Bi, h.Raw, &q);
        return q;
    }
    public void GetPose(BodyHandle h, out Vector3 position, out Quaternion rotation)
    {
        position = GetPosition(h);
        rotation = GetRotation(h);
    }
    public Matrix4x4 GetTransform(BodyHandle h)
    {
        var id = h.Id;
        return BI.GetWorldTransform(in id);
    }
    public unsafe Vector3 GetCenterOfMass(BodyHandle h)
    {
        Vector3 p;
        JoltNative.JPH_BodyInterface_GetCenterOfMassPosition(Bi, h.Raw, &p);
        return p;
    }
    public unsafe Vector3 GetLinearVelocity(BodyHandle h)
    {
        Vector3 v, w;
        JoltNative.JPH_BodyInterface_GetLinearAndAngularVelocity(Bi, h.Raw, &v, &w);
        return v;
    }
    public unsafe Vector3 GetAngularVelocity(BodyHandle h)
    {
        Vector3 v, w;
        JoltNative.JPH_BodyInterface_GetLinearAndAngularVelocity(Bi, h.Raw, &v, &w);
        return w;
    }
    /// <summary>Velocity of a world point fixed to the body (a deck point under a character's feet).</summary>
    public unsafe Vector3 GetPointVelocity(BodyHandle h, Vector3 point)
    {
        Vector3 v;
        JoltNative.JPH_BodyInterface_GetPointVelocity(Bi, h.Raw, &point, &v);
        return v;
    }

    /// <summary>Teleport (no sweep). Wakes the body unless <paramref name="wake"/> is false.</summary>
    public void SetPose(BodyHandle h, Vector3 position, Quaternion rotation, bool wake = true)
    {
        var id = h.Id;
        var q = Quaternion.Normalize(rotation);
        bool st = Rec[h.Index].Motion == BodyMotion.Static;
        if (st)
            RaiseStaticChanged(h);   // [wyrdmark-nav] where it was …
        BI.SetPositionAndRotation(in id, in position, in q, wake ? Activation.Activate : Activation.DontActivate);
        if (Rec[h.Index].Track >= 0)
            ResetTrack(h);
        if (st)
            RaiseStaticChanged(h);   // [wyrdmark-nav] … and where it is
    }
    public void SetPosition(BodyHandle h, Vector3 position, bool wake = true)
    {
        bool st = Rec[h.Index].Motion == BodyMotion.Static;
        if (st)
            RaiseStaticChanged(h);   // [wyrdmark-nav]
        var id = h.Id;
        BI.SetPosition(in id, in position, wake ? Activation.Activate : Activation.DontActivate);
        if (Rec[h.Index].Track >= 0)
            ResetTrack(h);
        if (st)
            RaiseStaticChanged(h);   // [wyrdmark-nav]
    }
    public void SetLinearVelocity(BodyHandle h, Vector3 v)
    {
        var id = h.Id;
        BI.SetLinearVelocity(in id, in v);
    }
    public void SetAngularVelocity(BodyHandle h, Vector3 w)
    {
        var id = h.Id;
        BI.SetAngularVelocity(in id, in w);
    }
    public void SetVelocity(BodyHandle h, Vector3 v, Vector3 w)
    {
        var id = h.Id;
        BI.SetLinearAndAngularVelocity(in id, in v, in w);
    }
    public void AddForce(BodyHandle h, Vector3 force)
    {
        var id = h.Id;
        BI.AddForce(in id, in force);
    }
    public void AddForce(BodyHandle h, Vector3 force, Vector3 point)
    {
        var id = h.Id;
        BI.AddForce(in id, in force, in point);
    }
    public void AddTorque(BodyHandle h, Vector3 torque)
    {
        var id = h.Id;
        BI.AddTorque(in id, in torque);
    }
    public unsafe void AddImpulse(BodyHandle h, Vector3 impulse) => JoltNative.JPH_BodyInterface_AddImpulse(Bi, h.Raw, &impulse);
    public unsafe void AddImpulse(BodyHandle h, Vector3 impulse, Vector3 point) => JoltNative.JPH_BodyInterface_AddImpulse2(Bi, h.Raw, &impulse, &point);
    public unsafe void AddAngularImpulse(BodyHandle h, Vector3 impulse) => JoltNative.JPH_BodyInterface_AddAngularImpulse(Bi, h.Raw, &impulse);
    /// <summary>Drive a kinematic body so it reaches the pose at the end of the next step of <paramref name="dt"/> (it gets
    /// the velocity that does it: what it pushes, and characters standing on it, move with it).</summary>
    public unsafe void MoveKinematic(BodyHandle h, Vector3 position, Quaternion rotation, float dt)
    {
        var q = Quaternion.Normalize(rotation);
        JoltNative.JPH_BodyInterface_MoveKinematic(Bi, h.Raw, &position, &q, dt);
    }
    public bool IsAwake(BodyHandle h) => JoltNative.JPH_BodyInterface_IsActive(Bi, h.Raw);
    public void Wake(BodyHandle h)
    {
        var id = h.Id;
        BI.ActivateBody(in id);
    }
    public void Sleep(BodyHandle h)
    {
        var id = h.Id;
        BI.DeactivateBody(in id);
    }
    /// <summary>Wake every body whose bounds overlap the box (after the ground under them changed).</summary>
    public void WakeInBox(Vector3 min, Vector3 max)
    {
        var b = new BoundingBox(min, max);
        System.ActivateBodiesInAABox(in b, new ObjectLayer(0xFFFF | (0xFFFFu << 16)));
    }
    public void SetFriction(BodyHandle h, float friction)
    {
        var id = h.Id;
        BI.SetFriction(in id, friction);
    }
    public void SetRestitution(BodyHandle h, float restitution)
    {
        var id = h.Id;
        BI.SetRestitution(in id, restitution);
    }
    public void SetGravityScale(BodyHandle h, float scale)
    {
        var id = h.Id;
        BI.SetGravityFactor(in id, scale);
    }
    public float GetMass(BodyHandle h)
    {
        var id = h.Id;
        Locks.LockRead(in id, out var lk);
        try
        {
            if (!lk.Succeeded)
                return 0;
            nint mp = JoltNative.JPH_Body_GetMotionProperties(lk.BodyHandle);
            if (mp == 0)
                return 0;
            float inv = JoltNative.JPH_MotionProperties_GetInverseMassUnchecked(mp);
            return inv > 0 ? 1f / inv : float.PositiveInfinity;
        }
        finally { Locks.UnlockRead(in lk); }
    }
    public void SetFilter(BodyHandle h, CollisionFilter f)
    {
        bool st = Rec[h.Index].Motion == BodyMotion.Static;
        if (st)
            RaiseStaticChanged(h);   // [wyrdmark-nav] its groups decide whether it blocks: before …
        var id = h.Id;
        var l = f.Layer;
        BI.SetObjectLayer(in id, in l);
        Rec[h.Index].Layer = l.Value;
        if (st)
            RaiseStaticChanged(h);   // [wyrdmark-nav] … and after
    }
    public void SetMotion(BodyHandle h, BodyMotion m, bool wake = true)
    {
        var id = h.Id;
        bool was = Rec[h.Index].Motion == BodyMotion.Static;   // [wyrdmark-nav]
        BI.SetMotionType(in id, m switch
        {
            BodyMotion.Static => MotionType.Static,
            BodyMotion.Kinematic => MotionType.Kinematic,
            _ => MotionType.Dynamic
        }, wake ? Activation.Activate : Activation.DontActivate);
        Rec[h.Index].Motion = m;
        if (was || m == BodyMotion.Static)
            RaiseStaticChanged(h);   // [wyrdmark-nav]
    }
    public void SetSensor(BodyHandle h, bool sensor)
    {
        var id = h.Id;
        BI.SetIsSensor(in id, sensor);
        if (sensor)
            Rec[h.Index].Flags |= BodyFlags.Sensor;
        else
            Rec[h.Index].Flags &= ~BodyFlags.Sensor;
        if (Rec[h.Index].Motion == BodyMotion.Static)
            RaiseStaticChanged(h);   // [wyrdmark-nav]
    }
    public void SetReportContacts(BodyHandle h, bool on)
    {
        if (on)
            Rec[h.Index].Flags |= BodyFlags.ReportContacts;
        else
            Rec[h.Index].Flags &= ~BodyFlags.ReportContacts;
    }
    /// <summary>Give a body a new shape (in place: same handle, joints and contacts kept; mass recomputed for dynamic bodies).</summary>
    public void SetShape(BodyHandle h, PhysicsShape shape, bool updateMass = true, bool wake = true)
    {
        var id = h.Id;
        var s = shape.Native;
        bool st = Rec[h.Index].Motion == BodyMotion.Static;
        if (st)
            RaiseStaticChanged(h);   // [wyrdmark-nav]
        BI.SetShape(in id, in s, updateMass && Rec[h.Index].Motion == BodyMotion.Dynamic, wake ? Activation.Activate : Activation.DontActivate);
        Rec[h.Index].Shape = shape;
        if (st)
            RaiseStaticChanged(h);   // [wyrdmark-nav]
    }
    /// <summary>A body's <see cref="MutableCompound"/> changed: refresh its bounds (and mass).</summary>
    public void NotifyShapeChanged(BodyHandle h, Vector3 previousCenterOfMass, bool updateMass = true)
    {
        bool st = Rec[h.Index].Motion == BodyMotion.Static;
        if (st)
            RaiseStaticChanged(h);   // [wyrdmark-nav] (old bounds)
        var id = h.Id;
        BI.NotifyShapeChanged(in id, in previousCenterOfMass, updateMass, Activation.Activate);
        if (st)
            RaiseStaticChanged(h);   // [wyrdmark-nav]
    }
    public unsafe (Vector3 Min, Vector3 Max) GetBounds(BodyHandle h)
    {
        var id = h.Id;
        Locks.LockRead(in id, out var lk);
        try
        {
            if (!lk.Succeeded)
                return default;
            BoundingBox b;
            JoltNative.JPH_Body_GetWorldSpaceBounds(lk.BodyHandle, &b);
            return (b.Min, b.Max);
        }
        finally { Locks.UnlockRead(in lk); }
    }

    // ───────────────────────────── interpolation ─────────────────────────────

    private BodyHandle[] _tracked = new BodyHandle[256];
    private Vector3[] _prevP = new Vector3[256], _curP = new Vector3[256];
    private Quaternion[] _prevQ = new Quaternion[256], _curQ = new Quaternion[256];
    private int _trackedCount;

    /// <summary>Keep previous + current poses of this body for <see cref="GetInterpolatedPose"/>.</summary>
    public void Track(BodyHandle h)
    {
        if (!IsAlive(h) || Rec[h.Index].Track >= 0)
            return;
        if (_trackedCount == _tracked.Length)
        {
            int n = _tracked.Length * 2;
            Array.Resize(ref _tracked, n);
            Array.Resize(ref _prevP, n);
            Array.Resize(ref _curP, n);
            Array.Resize(ref _prevQ, n);
            Array.Resize(ref _curQ, n);
        }
        int s = _trackedCount++;
        _tracked[s] = h;
        Rec[h.Index].Track = s;
        Rec[h.Index].Flags |= BodyFlags.Interpolated;
        ResetTrack(h);
    }
    public void Untrack(BodyHandle h)
    {
        int s = Rec[h.Index].Track;
        if (s < 0)
            return;
        int last = --_trackedCount;
        if (s != last)
        {
            _tracked[s] = _tracked[last];
            _prevP[s] = _prevP[last];
            _curP[s] = _curP[last];
            _prevQ[s] = _prevQ[last];
            _curQ[s] = _curQ[last];
            Rec[_tracked[s].Index].Track = s;
        }
        Rec[h.Index].Track = -1;
        Rec[h.Index].Flags &= ~BodyFlags.Interpolated;
    }
    private void ResetTrack(BodyHandle h)
    {
        int s = Rec[h.Index].Track;
        if (s < 0)
            return;
        _prevP[s] = _curP[s] = GetPosition(h);
        _prevQ[s] = _curQ[s] = GetRotation(h);
    }
    private unsafe void SnapshotTracked()
    {
        nint bi = BiNoLock;
        for (int i = 0; i < _trackedCount; i++)
        {
            _prevP[i] = _curP[i];
            _prevQ[i] = _curQ[i];
            uint id = _tracked[i].Raw;
            fixed (Vector3* p = &_curP[i])
                JoltNative.JPH_BodyInterface_GetPosition(bi, id, p);
            fixed (Quaternion* q = &_curQ[i])
                JoltNative.JPH_BodyInterface_GetRotation(bi, id, q);
        }
    }

    /// <summary>The pose to draw a body at: between the last two steps by <paramref name="alpha"/> (default <see cref="Alpha"/>).
    /// Bodies not tracked (<see cref="RigidBodyDesc.Interpolate"/> off) return their current pose.</summary>
    public void GetInterpolatedPose(BodyHandle h, out Vector3 position, out Quaternion rotation, float alpha = -1)
    {
        int s = IsAlive(h) ? Rec[h.Index].Track : -1;
        if (s < 0)
        {
            position = IsAlive(h) ? GetPosition(h) : default;
            rotation = IsAlive(h) ? GetRotation(h) : Quaternion.Identity;
            return;
        }
        float a = alpha < 0 ? Alpha : alpha;
        position = Vector3.Lerp(_prevP[s], _curP[s], a);
        rotation = Quaternion.Slerp(_prevQ[s], _curQ[s], a);
    }

    // ───────────────────────────── lifetime ─────────────────────────────

    /// <summary>Remove every body, joint, character and heightfield (a level swap); the world stays usable.</summary>
    public void Clear()
    {
        ClearCharacters();
        ClearJoints();
        ClearHeightfields();
        for (int i = 0; i < Rec.Length; i++)
            if ((Rec[i].Flags & BodyFlags.Live) != 0)
                RemoveBody(new BodyHandle(Rec[i].Id));
        _buoyCount = 0;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        Clear();
        _disposed = true;
        DisposeContacts();
        _jobs.Dispose();
        System.Dispose();
        lock (s_worldsLock)
        {
            s_worlds[Slot] = null;
            if (ReferenceEquals(_default, this))
                _default = null;
        }
    }

    private static int s_nextSlot;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ReaderSlot()
    {
        int s = t_slot;
        if (s == 0)
            t_slot = s = (Interlocked.Increment(ref s_nextSlot) & 63) * 8 + 8;
        return s - 8;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void EnterQuery()
    {
        if (t_inStep != 0)
            return;
        int s = ReaderSlot();
        while (true)
        {
            Interlocked.Increment(ref _readers[s]);
            if (_stepping == 0)
                return;
            Interlocked.Decrement(ref _readers[s]);
            var sw = new SpinWait();
            while (_stepping != 0)
                sw.SpinOnce();
        }
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void ExitQuery()
    {
        if (t_inStep == 0)
            Interlocked.Decrement(ref _readers[ReaderSlot()]);
    }

    private void CloseGate()
    {
        _stepping = 1;
        Interlocked.MemoryBarrier();
        for (int s = 0; s < _readers.Length; s += 8)
        {
            if (Volatile.Read(ref _readers[s]) == 0)
                continue;
            var sw = new SpinWait();
            while (Volatile.Read(ref _readers[s]) != 0)
                sw.SpinOnce();
        }
    }

    public override string ToString() => $"PhysicsWorld3D '{Name}' ({_liveBodies} bodies, {CharacterCount} characters)";
}
