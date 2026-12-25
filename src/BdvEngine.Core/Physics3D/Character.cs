// [wyrdmark-physics] Characters on Jolt's CharacterVirtual: players and creatures. Slopes, steps, ground snap, moving platforms
// (a heaving ship deck) with velocity inheritance, swimming, flying, crouch, being pushed (by moving bodies and other
// characters), pushing bodies (through the character's proxy body: momentum, not infinite strength), and never standing on
// another character. All characters update in parallel on the engine's job workers against one snapshot of the others (the
// proxies), so the result does not depend on thread count or order.
using System.Numerics;
using System.Runtime.InteropServices;
using JoltPhysicsSharp;

namespace BdvEngine.Physics3D;

/// <summary>How a character moves this step.</summary>
public enum CharacterMode : byte
{
    /// <summary>Gravity, ground, slopes, steps, jumping, platforms.</summary>
    Walk,
    /// <summary>Set by the world when deep enough in <see cref="PhysicsWorld3D.Water"/> (with <see cref="CharacterDesc.CanSwim"/>):
    /// held at swimming depth, no gravity.</summary>
    Swim,
    /// <summary>No gravity; vertical speed chases <see cref="PhysicsCharacter.FlyTargetY"/> (birds, bats, ghosts).</summary>
    Fly,
    /// <summary>Placed by code every step (grabbed, mounted, in a cutscene): no collision move; the proxy follows.</summary>
    Held,
}

/// <summary>A character's shape and movement tuning (plain fields: the inspector edits them).</summary>
public sealed class CharacterDesc
{
    public float Radius = 0.4f, Height = 1.8f;
    public float Mass = 80;
    /// <summary>Gravity (m/s², positive down; ≤ 0 = the world's).</summary>
    public float Gravity = -1;
    /// <summary>Horizontal acceleration towards the wished velocity (1/s), on the ground and in the air.</summary>
    public float Accel = 12, AirAccel = 12;
    /// <summary>A shove (<see cref="PhysicsCharacter.AddImpulse"/>) becomes part of the body's own motion on the ground and dies away with
    /// <see cref="Accel"/>. Off (the default): it moves the body for one step only, the walking model then goes on from its own speed.</summary>
    public bool KeepImpulse;
    public float MaxSlopeDegrees = 52;
    /// <summary>Steps up to this high are climbed (m); ground this far below is snapped to (m).</summary>
    public float StepHeight = 0.45f, StepMinForward = 0.02f, SnapDown = 0.4f;
    /// <summary>Collides with these groups (default: terrain, statics, dynamic bodies, other characters).</summary>
    public uint Mask = CollisionGroups.Terrain | CollisionGroups.Static | CollisionGroups.Dynamic | CollisionGroups.CharacterProxy;
    public bool CanSwim = true;
    /// <summary>Swimming starts when the water is deeper than Height × this over the feet (and the ground below is too).</summary>
    public float SwimDepth = 0.72f, SwimHysteresis = 0.85f;
    /// <summary>Vertical spring (1/s) and its response (1/s) holding a swimmer at depth; flyers use FlyGain.</summary>
    public float SwimSpring = 4, SwimResponse = 6, FlyGain = 6;
    /// <summary>[wyrdmark-ocean] Standing still on a moving body (a ship's deck, a lift), ride it exactly: the character keeps
    /// its spot in the body's frame (through brief hops of a pitching deck) instead of creeping across a rolling deck — 0.5–2.8 m
    /// a minute on a karve at sea before. Walking, jumping or a push leaves the spot; a new one is taken where it stops. Jostled
    /// (a lurch, a thwart, a crewmate) it steps back at a walking pace (≤ 2.5 m/s); thrown more than 3 m it takes a new spot
    /// where it lands; it keeps the spot through up to 2 s off a dropping deck.</summary>
    public bool StickToPlatforms = true;
    /// <summary>The most force (N) it pushes dynamic bodies with while walking into them (crates, carts, logs).</summary>
    public float PushStrength = 500;
    /// <summary>Other characters and moving bodies push this one.</summary>
    public bool CanBePushed = true;
    /// <summary>The character's weight presses on dynamic bodies it stands on (a crew heels its ship).</summary>
    public bool ApplyWeight = true;
    /// <summary>Speed (m/s) at which a character that landed on another one slides off it.</summary>
    public float SlideOffSpeed = 3;
    /// <summary>Gap kept to the world (m).</summary>
    public float Padding = 0.02f;
    /// <summary>The proxy body (what sensors, rays and debris meet) collides with these groups.</summary>
    public uint ProxyMask = CollisionGroups.Character | CollisionGroups.Dynamic | CollisionGroups.Trigger | CollisionGroups.Projectile;
    public ulong UserData;
}

/// <summary>A character in a <see cref="PhysicsWorld3D"/> (<see cref="PhysicsWorld3D.CreateCharacter"/>). Feet at <see cref="Position"/>.
/// Each frame: <see cref="Move"/> (wished horizontal velocity + jump); the world moves it every step; read the state back.</summary>
public sealed class PhysicsCharacter
{
    public readonly PhysicsWorld3D World;
    public readonly CharacterDesc Desc;
    internal CharacterVirtual Cv = null!;
    internal nint CvHandle;
    internal int Slot = -1;
    internal nint Listener;
    internal BodyHandle ProxyBody;
    internal PhysicsShape Shape = null!, ProxyShape = null!;
    public object? Owner;

    // ── state (read after a step) ──
    /// <summary>Feet position (end of the last step) and the previous step's (interpolate between them with the world's Alpha).</summary>
    public Vector3 Position
    {
        get; internal set;
    }
    public Vector3 PreviousPosition
    {
        get; internal set;
    }
    public Vector3 Velocity
    {
        get; internal set;
    }
    /// <summary>On walkable ground (not on a character, not on a too-steep slope).</summary>
    public bool Grounded
    {
        get; internal set;
    }
    public bool OnSteepGround
    {
        get; internal set;
    }
    /// <summary>Landed on another character this step: it is sliding off (never stands there).</summary>
    public bool OnCharacter
    {
        get; internal set;
    }
    public Vector3 GroundNormal { get; internal set; } = Vector3.UnitY;
    /// <summary>[wyrdmark-terrain] Where the character touches the ground (the contact point on the surface it stands on; NaN in
    /// the air) — on terrain, exactly on the collided triangles.</summary>
    public Vector3 GroundPoint { get; internal set; } = new(float.NaN);
    /// <summary>Velocity of the ground under the feet (a ship deck's, a lift's; 0 on terrain).</summary>
    public Vector3 GroundVelocity
    {
        get; internal set;
    }
    public BodyHandle Ground
    {
        get; internal set;
    }
    /// <summary>Turn of the platform under the feet in the last step (rad, about +Y): add it to the facing / camera yaw.</summary>
    public float PlatformYawDelta
    {
        get; internal set;
    }
    public CharacterMode Mode
    {
        get; internal set;
    }
    /// <summary>Water surface over the feet and how deep the feet are under it (≤ 0: dry).</summary>
    public float WaterY { get; internal set; } = float.NaN;
    public float WaterDepth
    {
        get; internal set;
    }
    public bool InWater => WaterDepth > 0.05f;
    public bool Swimming => Mode == CharacterMode.Swim;
    /// <summary>Height fallen before the last landing (m) and the landing's vertical speed (m/s): fall damage, sounds.</summary>
    public float LastFall
    {
        get; internal set;
    }
    public float LastLandingSpeed
    {
        get; internal set;
    }
    /// <summary>Steps since the character last landed (0 = it landed in the last step).</summary>
    public int StepsSinceLanding { get; internal set; } = 1 << 20;
    public float CurrentHeight
    {
        get; internal set;
    }
    public BodyHandle Proxy => ProxyBody;

    // ── input (set before a step) ──
    /// <summary>Wished horizontal velocity (world, m/s; relative to the ground it stands on).</summary>
    public Vector3 Wish;
    /// <summary>Jump speed to apply at the next step if grounded (consumed).</summary>
    public float JumpSpeed;
    /// <summary>The Fly mode's target height.</summary>
    public float FlyTargetY;
    /// <summary>True: the world never switches this character to Swim / back (the game decides Mode).</summary>
    public bool ManualMode;
    /// <summary>Optional: called on the worker after the standard velocity model, before the move — change the velocity
    /// (knockback, a dash, a custom swim). Thread-safe code only (it runs in parallel with other characters).</summary>
    public CharacterVelocityHook? VelocityHook;

    internal Vector3? PendingThrow;      // Throw: the horizontal velocity that replaces the body's own
    internal Vector3 PendingShove;       // the part of AddImpulse that joins RelH (CharacterDesc.KeepImpulse)
    internal Vector3 PendingImpulse;     // velocity change (m/s) from AddImpulse / pushes, applied at the next step
    internal Vector3 Held;               // Held mode target
    internal bool Teleported;
    internal float FallStartY;
    internal bool WasGrounded;
    internal int Mark;                   // worker scratch
    internal Vector3 ProxyTarget;
    internal uint GroundRaw = 0xFFFFFFFF;
    internal BodyHandle StandingOn;      // the character proxy it landed on, if any
    internal Vector3 RelH;               // horizontal velocity relative to the ground (Jolt's model: the ground's own motion never drags it)
    internal bool Anchored;              // [wyrdmark-ocean] StickToPlatforms: its spot on the body under it
    internal uint AnchorBody;
    internal Vector3 AnchorLocal;
    internal float AnchorAir;
    internal Vector3 Intended;           // the velocity it tried to move with this step (pushes)
    internal readonly uint[] PushBody = new uint[8];
    internal readonly Vector3[] PushAt = new Vector3[8], PushN = new Vector3[8];
    internal int PushCount;

    internal PhysicsCharacter(PhysicsWorld3D w, CharacterDesc d)
    {
        World = w;
        Desc = d;
    }

    /// <summary>Wish a horizontal velocity (and optionally jump) for the coming steps.</summary>
    public void Move(Vector3 wishHorizontal, float jumpSpeed = 0)
    {
        Wish = wishHorizontal with
        {
            Y = 0
        };
        if (jumpSpeed > 0)
            JumpSpeed = jumpSpeed;
    }
    /// <summary>A velocity change (m/s) applied at the next step (knockback, explosions, being thrown).</summary>
    public void AddImpulse(Vector3 velocityChange)
    {
        if (!Desc.KeepImpulse) { PendingImpulse += velocityChange; return; }
        PendingShove += velocityChange with { Y = 0 };
        PendingImpulse.Y += velocityChange.Y;
    }

    /// <summary>Throw the body: from the next step it moves with this velocity whatever it was doing (walking into a wall or another
    /// body included), then goes back to its wished one with <see cref="CharacterDesc.Accel"/>. Needs <see cref="CharacterDesc.KeepImpulse"/>.</summary>
    public void Throw(Vector3 velocity)
    {
        PendingThrow = velocity with { Y = 0 };
        PendingShove = Vector3.Zero;
        PendingImpulse.Y += velocity.Y;
    }
    /// <summary>Teleport the feet (no sweep); velocity kept unless <paramref name="resetVelocity"/>.</summary>
    public void Teleport(Vector3 feet, bool resetVelocity = true)
    {
        Cv.Position = feet;
        Position = PreviousPosition = feet;
        if (resetVelocity)
        {
            Cv.LinearVelocity = Vector3.Zero;
            Velocity = Vector3.Zero;
            RelH = Vector3.Zero;
            PendingShove = Vector3.Zero;
            PendingThrow = null;
        }
        FallStartY = feet.Y;
        Teleported = true;
        World.SetPosition(ProxyBody, feet);
    }
    /// <summary>Set the mode (Fly, Held, Walk; Swim is normally the world's call — see <see cref="ManualMode"/>).</summary>
    public void SetMode(CharacterMode mode)
    {
        Mode = mode;
        if (mode == CharacterMode.Held)
            Held = Position;
    }
    /// <summary>Held mode: where the feet are placed at the next step.</summary>
    public void Place(Vector3 feet)
    {
        Held = feet;
        if (Mode != CharacterMode.Held)
            Mode = CharacterMode.Held;
    }
    /// <summary>Change the standing height (crouch / stand up). False when there is no room (the height stays).</summary>
    public bool SetHeight(float height) => World.ResizeCharacter(this, height);
    public Vector3 InterpolatedPosition(float alpha) => Vector3.Lerp(PreviousPosition, Position, alpha);
    public Vector3 Head => Position + new Vector3(0, CurrentHeight * 0.92f, 0);
}

public delegate void CharacterVelocityHook(PhysicsCharacter c, float dt, ref Vector3 velocity);

public sealed unsafe partial class PhysicsWorld3D
{
    private PhysicsCharacter?[] _chars = new PhysicsCharacter?[64];
    private int _charCount;
    private readonly Stack<int> _freeChars = new();
    private readonly List<PhysicsCharacter> _live = new();
    private Action<int, int>? _charBody;
    private float _charDt;
    private readonly Dictionary<long, PhysicsShape> _charShapes = new();
    /// <summary>Characters that land (stepping thread, after the step).</summary>
    public event Action<PhysicsCharacter>? CharacterLanded;
    public int CharacterCount => _live.Count;
    public IReadOnlyList<PhysicsCharacter> Characters => _live;
    /// <summary>Run the character pass on the job workers from this many characters on (fewer: inline) — only with
    /// <see cref="ParallelCharacterUpdates"/>.</summary>
    public int ParallelCharacters = 8;
    /// <summary>The character pass on the job workers. OFF: joltc 1.3 shares one temp allocator between all character calls, so
    /// parallel updates corrupt it (see StepCharacters). The pass is written to be parallel and deterministic; turn this on
    /// with a joltc built with a thread-local temp allocator.</summary>
    public static bool ParallelCharacterUpdates = false;

    private static int s_charProcs;
    private static JoltNative.CharacterListenerProcs* s_charTable;
    private static unsafe void SetCharacterProcs()
    {
        // (joltc keeps the pointer: the table lives in native memory for the process's lifetime)
        var p = s_charTable != null ? s_charTable : s_charTable = (JoltNative.CharacterListenerProcs*)NativeMemory.AllocZeroed((nuint)sizeof(JoltNative.CharacterListenerProcs));
        p->OnContactValidate = &OnCharValidate;
        p->OnCharacterContactValidate = &OnCharValidate;
        p->OnContactAdded = &OnCharAdded;
        p->OnContactPersisted = &OnCharAdded;
        p->OnCharacterContactAdded = &OnCharAdded;
        p->OnCharacterContactPersisted = &OnCharAdded;
        JoltNative.JPH_CharacterContactListener_SetProcs(p);
        Interlocked.Exchange(ref s_charProcs, 1);
    }

    [UnmanagedCallersOnly] private static unsafe byte OnCharValidate(nint ctx, nint character, JoltNative.CharacterContact* c) => 1;

    [UnmanagedCallersOnly]
    private static unsafe void OnCharAdded(nint ctx, nint character, JoltNative.CharacterContact* c, JoltNative.CharacterContactSettingsN* s)
    {
        // the proxy body does the pushing (momentum through the solver), so the virtual character never pushes bodies itself;
        // whether another character's proxy (or a moving body) pushes this one is the character's CanBePushed
        s->CanReceiveImpulses = 0;
        int wslot = (int)((ulong)ctx >> 32) - 1, cslot = (int)((ulong)ctx & 0xFFFFFFFF);
        var ws = s_worlds;
        if ((uint)wslot >= (uint)ws.Length)
            return;
        var w = ws[wslot];
        if (w == null)
            return;
        var ch = (uint)cslot < (uint)w._chars.Length ? w._chars[cslot] : null;
        if (ch == null)
            return;
        if (!ch.Desc.CanBePushed)
            s->CanPushCharacter = 0;
        // a dynamic body (or another character's proxy) it touches: remember it, the serial pass pushes it (deterministic)
        if (c->MotionTypeB == 2 && c->IsSensorB == 0)
        {
            for (int i = 0; i < ch.PushCount; i++)
            if (ch.PushBody[i] == c->BodyB)
                return;
            if (ch.PushCount < ch.PushBody.Length)
            {
                int k = ch.PushCount++;
                ch.PushBody[k] = c->BodyB;
                ch.PushAt[k] = c->Position;
                ch.PushN[k] = c->ContactNormal;
            }
        }
    }

    /// <summary>Create a character with its feet at <paramref name="feet"/>.</summary>
    public PhysicsCharacter CreateCharacter(CharacterDesc desc, Vector3 feet, object? owner = null)
    {
        var c = new PhysicsCharacter(this, desc) { Owner = owner, CurrentHeight = desc.Height, FallStartY = feet.Y };
        c.Shape = CharShape(desc.Radius, desc.Height, 0);
        c.ProxyShape = CharShape(MathF.Max(0.05f, desc.Radius - desc.Padding), MathF.Max(desc.Radius * 2, desc.Height - desc.Padding * 2), desc.Padding);
        var st = new CharacterVirtualSettings
        {
            Shape = c.Shape.Native,
            Up = Vector3.UnitY,
            MaxSlopeAngle = desc.MaxSlopeDegrees * MathF.PI / 180,
            SupportingVolume = new Plane(Vector3.UnitY, -desc.Radius),
            Mass = desc.Mass,
            MaxStrength = 0,
            CharacterPadding = desc.Padding,
            PenetrationRecoverySpeed = 1,
            PredictiveContactDistance = 0.1f,
            EnhancedInternalEdgeRemoval = true,
        };
        var q = Quaternion.Identity;
        c.Cv = new CharacterVirtual(st, in feet, in q, desc.UserData, System);
        c.CvHandle = c.Cv.Handle;
        // the binding installs its own (global) character-listener procs when its CharacterVirtual type first runs: ours go in
        // after it, every time (cheap), so this world's listeners always reach the engine's callbacks
        SetCharacterProcs();
        int slot = _freeChars.Count > 0 ? _freeChars.Pop() : _charCount++;
        if (slot >= _chars.Length)
            Array.Resize(ref _chars, _chars.Length * 2);
        _chars[slot] = c;
        c.Slot = slot;
        c.Listener = JoltNative.JPH_CharacterContactListener_Create((nint)(((ulong)(Slot + 1) << 32) | (uint)slot));
        JoltNative.JPH_CharacterVirtual_SetListener(c.CvHandle, c.Listener);
        // the proxy: a dynamic, rotation-locked, gravity-free body that follows the character every step (what sensors, rays,
        // debris and other characters meet)
        var center = feet + new Vector3(0, desc.Height * 0.5f, 0);
        c.ProxyBody = CreateBody(new RigidBodyDesc
        {
            Shape = c.ProxyShape,
            Position = feet,
            Rotation = Quaternion.Identity,
            Motion = BodyMotion.Dynamic,
            Filter = new CollisionFilter(CollisionGroups.Character | CollisionGroups.CharacterProxy, desc.ProxyMask),
            Friction = 0.2f,
            Restitution = 0,
            LinearDamping = 0,
            AngularDamping = 0,
            GravityScale = 0,
            Mass = desc.Mass,
            AllowSleep = false,
            Active = true,
            LockRotation = true,
            MaxLinearVelocity = 200,
            UserData = desc.UserData,
            Owner = owner ?? c,
        });
        Rec[c.ProxyBody.Index].Flags |= BodyFlags.CharacterProxy;
        Rec[c.ProxyBody.Index].Character = slot;
        c.Position = c.PreviousPosition = feet;
        c.ProxyTarget = feet;
        _live.Add(c);
        Stats.Characters = _live.Count;
        _ = center;
        return c;
    }

    public void RemoveCharacter(PhysicsCharacter c)
    {
        if (c.Slot < 0 || !ReferenceEquals(_chars[c.Slot], c))
            return;
        RemoveBody(c.ProxyBody);
        JoltNative.JPH_CharacterVirtual_SetListener(c.CvHandle, 0);
        JoltNative.JPH_CharacterContactListener_Destroy(c.Listener);
        c.Cv.Dispose();
        _chars[c.Slot] = null;
        _freeChars.Push(c.Slot);
        c.Slot = -1;
        _live.Remove(c);
        Stats.Characters = _live.Count;
    }

    private void ClearCharacters()
    {
        for (int i = _live.Count - 1; i >= 0; i--)
            RemoveCharacter(_live[i]);
    }

    /// <summary>The character a body belongs to (its proxy), or null.</summary>
    public PhysicsCharacter? CharacterOf(BodyHandle body)
    {
        if (!IsAlive(body))
            return null;
        int s = Rec[body.Index].Character;
        return s >= 0 && s < _chars.Length ? _chars[s] : null;
    }

    /// <summary>A capsule with its bottom at the origin (feet), cached per size.</summary>
    private PhysicsShape CharShape(float radius, float height, float lift)
    {
        long key = ((long)MathF.Round(radius * 1000) << 40) | ((long)MathF.Round(height * 1000) << 16) | (uint)MathF.Round(lift * 1000);
        if (_charShapes.TryGetValue(key, out var s))
            return s;
        float half = MathF.Max(0.01f, height * 0.5f - radius);
        s = PhysicsShape.Transformed(PhysicsShape.Capsule(half, radius), new Vector3(0, height * 0.5f + lift, 0), Quaternion.Identity, disposeInner: true);
        _charShapes[key] = s;
        return s;
    }

    internal unsafe bool ResizeCharacter(PhysicsCharacter c, float height)
    {
        height = MathF.Max(c.Desc.Radius * 2 + 0.02f, height);
        if (MathF.Abs(height - c.CurrentHeight) < 1e-4f)
            return true;
        var shape = CharShape(c.Desc.Radius, height, 0);
        var layer = new CollisionFilter(CollisionGroups.Character, c.Desc.Mask).Layer;
        if (height > c.CurrentHeight)
        {
            // room to grow? the taller capsule, lifted off the floor and a little slimmer, must touch nothing solid
            var probe = CharShape(MathF.Max(0.05f, c.Desc.Radius - 0.03f), MathF.Max(0.1f, height - 0.08f), 0.05f);
            Span<BodyHandle> hits = stackalloc BodyHandle[4];
            if (Overlap(probe, c.Position, Quaternion.Identity, hits, new QueryFilter(c.Desc.Mask & ~CollisionGroups.Trigger, c.ProxyBody)) > 0)
                return false;
        }
        var nf = NativeFilters.Current;
        nf.Set(0xFFFF, 0, 0xFFFFFFFF, c.ProxyBody.Raw);
        bool ok = JoltNative.JPH_CharacterVirtual_SetShape(c.CvHandle, shape.Native.Handle, float.MaxValue, layer.Value, Sys, nf.Bodies, 0);
        if (!ok)
            return false;
        c.Shape = shape;
        c.CurrentHeight = height;
        c.ProxyShape = CharShape(MathF.Max(0.05f, c.Desc.Radius - c.Desc.Padding), MathF.Max(c.Desc.Radius * 2, height - c.Desc.Padding * 2), c.Desc.Padding);
        SetShape(c.ProxyBody, c.ProxyShape, updateMass: false);
        return true;
    }

    /// <summary>Does a contact between bodies i1/i2 (one of them a character's proxy) get no response? A proxy never pushes the
    /// body its own character stands on (the deck under a crew) — the character's weight goes there explicitly.</summary>
    internal bool ProxyIgnores(int i1, int i2, BodyFlags f1, BodyFlags f2, uint id1, uint id2)
    {
        var rec = Rec;
        var chars = _chars;
        if ((f1 & BodyFlags.CharacterProxy) != 0)
        {
            int s = rec[i1].Character;
            if ((uint)s < (uint)chars.Length && chars[s] is { } c && c.GroundRaw == id2)
                return true;
        }
        if ((f2 & BodyFlags.CharacterProxy) != 0)
        {
            int s = rec[i2].Character;
            if ((uint)s < (uint)chars.Length && chars[s] is { } c && c.GroundRaw == id1)
                return true;
        }
        return false;
    }

    internal void WakeCharactersIn(Vector3 min, Vector3 max)
    {
        foreach (var c in _live)
        {
            var p = c.Position;
            if (p.X >= min.X && p.X <= max.X && p.Z >= min.Z && p.Z <= max.Z)
            {
                c.WasGrounded = false;
                c.Grounded = false;
            }
        }
    }

    // ───────────────────────────── the character pass ─────────────────────────────

    private void StepCharacters(float dt)
    {
        int n = _live.Count;
        if (n == 0)
        {
            Stats.CharactersMs = 0;
            return;
        }
        _charDt = dt;
        _charBody ??= (i0, i1) => { for (int i = i0; i < i1; i++) UpdateCharacter(_live[i], _charDt); };
        // every character reads the same snapshot (the world, the others' proxies as they were before this pass) and writes only
        // itself: parallel or serial, any thread count, the same result. BUT joltc 1.3 runs every character call (Update,
        // StickToFloor, WalkStairs, SetShape) on ONE process-wide TempAllocator ("Freeing in the wrong order" and an abort when
        // two threads use it): the pass stays serial until a joltc with a per-call allocator (ParallelCharacterUpdates).
        if (ParallelCharacterUpdates && n >= ParallelCharacters)
            Jobs.For(n, 4, _charBody);
        else
            _charBody(0, n);
        // serial, fixed order: proxies follow, weights press on decks, landings are reported
        for (int i = 0; i < n; i++)
            AfterCharacter(_live[i], dt);
    }

    private unsafe void UpdateCharacter(PhysicsCharacter c, float dt)
    {
        var d = c.Desc;
        nint cv = c.CvHandle;
        var nf = NativeFilters.Current;
        nf.Set(0xFFFF, 0, 0xFFFFFFFF, c.ProxyBody.Raw);       // (the body filter: never its own proxy)
        uint fullLayer = new CollisionFilter(CollisionGroups.Character, d.Mask).Layer.Value;
        uint groundLayer = new CollisionFilter(CollisionGroups.Character, d.Mask & ~(CollisionGroups.CharacterProxy | CollisionGroups.Character)).Layer.Value;
        c.PreviousPosition = c.Position;
        c.PlatformYawDelta = 0;
        c.PushCount = 0;

        if (c.Mode == CharacterMode.Held)
        {
            var hp = c.Held;
            var zero = Vector3.Zero;
            JoltNative.JPH_CharacterVirtual_SetPosition(cv, &hp);
            JoltNative.JPH_CharacterVirtual_SetLinearVelocity(cv, &zero);
            c.Position = c.Held;
            c.Velocity = Vector3.Zero;
            c.Grounded = false;
            c.ProxyTarget = c.Held;
            c.GroundRaw = 0xFFFFFFFF;
            c.Ground = default;
            return;
        }

        // the ground's motion since the last step (a deck moved under us)
        JoltNative.JPH_CharacterVirtual_UpdateGroundVelocity(cv);
        var gs = (GroundState)JoltNative.JPH_CharacterBase_GetGroundState(cv);
        Vector3 groundVel = default, pos, v;
        if (gs == GroundState.OnGround || gs == GroundState.OnSteepGround)
            JoltNative.JPH_CharacterBase_GetGroundVelocity(cv, &groundVel);
        uint groundId = gs == GroundState.InAir ? 0xFFFFFFFF : JoltNative.JPH_CharacterBase_GetGroundBodyId(cv);
        bool groundIsChar = groundId != 0xFFFFFFFF && IsProxyRaw(groundId);
        bool onGround = gs == GroundState.OnGround && !groundIsChar;
        JoltNative.JPH_CharacterVirtual_GetPosition(cv, &pos);
        JoltNative.JPH_CharacterVirtual_GetLinearVelocity(cv, &v);

        // water
        var water = Water;
        if (water != null && water.Sample(pos, Time, out var ws) && ws.Wet)
        {
            c.WaterY = ws.Height;
            c.WaterDepth = ws.Height - pos.Y;
            // [wyrdmark-ocean] inside a floating hull (standing on a buoyant body, or holding its spot there through a hop) the sea
            // around the boat is not over the feet: a wave higher than the deck outside the planks never makes the crew swim
            bool onBoat = (onGround && groundId != 0xFFFFFFFF && (uint)(groundId & 0x7FFFFF) < (uint)Rec.Length && (Rec[groundId & 0x7FFFFF].Flags & BodyFlags.Buoyant) != 0)
                          || (c.Anchored && (uint)(c.AnchorBody & 0x7FFFFF) < (uint)Rec.Length && (Rec[c.AnchorBody & 0x7FFFFF].Flags & BodyFlags.Buoyant) != 0);
            if (onBoat && !c.ManualMode && c.Mode == CharacterMode.Swim)
                c.Mode = CharacterMode.Walk;
            if (!onBoat && !c.ManualMode && d.CanSwim && c.Mode != CharacterMode.Fly)
            {
                float swimDepth = d.Height * d.SwimDepth, k = c.Mode == CharacterMode.Swim ? d.SwimHysteresis : 1;
                c.Mode = c.WaterDepth > swimDepth * k ? CharacterMode.Swim : CharacterMode.Walk;
            }
        }
        else
        {
            c.WaterY = float.NaN;
            c.WaterDepth = 0;
            if (!c.ManualMode && c.Mode == CharacterMode.Swim)
                c.Mode = CharacterMode.Walk;
        }

        // velocity model (relative to the ground under the feet: a deck's motion is inherited; never another character's)
        float gravity = d.Gravity > 0 ? d.Gravity : -Gravity.Y;
        var baseVel = groundIsChar ? Vector3.Zero : groundVel;
        var rel = v - baseVel;
        // on the ground the horizontal velocity RELATIVE to it is the state (a deck that lurches doesn't drag the crew)
        bool touching = (gs == GroundState.OnGround || gs == GroundState.OnSteepGround) && !groundIsChar && c.Mode == CharacterMode.Walk;
        if (touching)
        {
            rel.X = c.RelH.X;
            rel.Z = c.RelH.Z;
        }
        bool shoved = c.PendingShove.LengthSquared() > 1e-6f || c.PendingThrow != null;
        if (c.PendingThrow is { } thrown)
        {
            rel.X = thrown.X;
            rel.Z = thrown.Z;
            c.PendingThrow = null;
        }
        if (shoved)
        {
            rel += c.PendingShove;
            c.PendingShove = Vector3.Zero;
        }
        float t = MathF.Min(1, (onGround ? d.Accel : d.AirAccel) * dt);
        rel.X += (c.Wish.X - rel.X) * t;
        rel.Z += (c.Wish.Z - rel.Z) * t;
        c.RelH = new Vector3(rel.X, 0, rel.Z);
        bool jumped = false;
        switch (c.Mode)
        {
            case CharacterMode.Fly:
                {
                    float vy = (c.FlyTargetY - pos.Y) * d.FlyGain;
                    rel.Y += (vy - rel.Y) * MathF.Min(1, d.FlyGain * 1.4f * dt);
                    break;
                }
            case CharacterMode.Swim:
                {
                    float target = c.WaterY - d.Height * d.SwimDepth;
                    rel.Y += ((target - pos.Y) * d.SwimSpring - rel.Y) * MathF.Min(1, d.SwimResponse * dt);
                    break;
                }
            default:
                // Jolt's model: on the ground take the ground's velocity (rel.Y = 0), then gravity; a jump leaves it. On walkable
                // ground the press goes along the ground's normal: straight down, the contact solve would leak a down-slope
                // part every step (a crew creeping across a pitching deck, a stander sliding down a gentle hill)
                if (onGround && c.JumpSpeed > 0)
                {
                    rel.Y = c.JumpSpeed;
                    jumped = true;
                }
                else if (onGround)
                {
                    Vector3 gn;
                    JoltNative.JPH_CharacterBase_GetGroundNormal(cv, &gn);
                    if (gn.Y < 0.2f)
                        gn = Vector3.UnitY;
                    rel.Y = 0;
                    rel -= Vector3.Normalize(gn) * (gravity * dt);
                }
                else
                    rel.Y -= gravity * dt;
                break;
        }
        c.JumpSpeed = 0;
        // never stand on a character: no climbing, slide off away from it
        if (groundIsChar)
        {
            var other = CharacterOfRaw(groundId);
            var away = other != null ? pos - other.Position : Vector3.UnitX;
            away.Y = 0;
            if (away.LengthSquared() < 1e-4f)
                away = new Vector3(MathF.Cos(c.Slot * 2.39996f), 0, MathF.Sin(c.Slot * 2.39996f));
            away = Vector3.Normalize(away);
            if (rel.Y > 0)
                rel.Y = 0;
            float along = rel.X * away.X + rel.Z * away.Z;
            if (along < d.SlideOffSpeed)
                rel += away * (d.SlideOffSpeed - along);
        }
        bool pushed = shoved || c.PendingImpulse.LengthSquared() > 1e-6f || (d.KeepImpulse && c.RelH.LengthSquared() > 0.04f);
        var nv = rel + baseVel + c.PendingImpulse;
        c.PendingImpulse = Vector3.Zero;
        // [wyrdmark-ocean] StickToPlatforms: standing still on a moving body, steer onto its spot in the body's frame
        if (d.StickToPlatforms && c.Mode == CharacterMode.Walk && !jumped && !pushed && c.Wish.LengthSquared() < 1e-4f)
        {
            bool onBody = onGround && groundId != 0xFFFFFFFF && (uint)(groundId & 0x7FFFFF) < (uint)Rec.Length && Rec[groundId & 0x7FFFFF].Motion != BodyMotion.Static;
            if (onBody)
            {
                var gb = new BodyHandle(groundId);
                var bp = GetPosition(gb);
                var bq = GetRotation(gb);
                if (!c.Anchored || c.AnchorBody != groundId)
                {
                    c.AnchorLocal = Vector3.Transform(pos - bp, Quaternion.Conjugate(bq));
                    c.AnchorBody = groundId;
                    c.Anchored = true;
                }
                c.AnchorAir = 0;
            }
            else if (c.Anchored && gs == GroundState.InAir && (c.AnchorAir += dt) < 2.0f)
            {
            }   // hops off a dropping deck: keep the spot
            else
                c.Anchored = false;
            if (c.Anchored)
            {
                var gb = new BodyHandle(c.AnchorBody);
                if (IsAlive(gb))
                {
                    var bp = GetPosition(gb);
                    var bq = GetRotation(gb);
                    var aw = bp + Vector3.Transform(c.AnchorLocal, bq);
                    float ex = aw.X - pos.X, ez = aw.Z - pos.Z;
                    // thrown far (a blast, a wave over the side): a new spot where it lands; jostled (a lurch, a thwart, a crewmate):
                    // back to its spot at a walking pace — a sailor holding on, never a creep across the deck
                    if (ex * ex + ez * ez > 3f * 3f)
                        c.AnchorLocal = Vector3.Transform(pos - bp, Quaternion.Conjugate(bq));
                    else
                    {
                        Vector3 pv = onBody ? groundVel : GetPointVelocity(gb, aw);
                        float cx = ex / dt, cz = ez / dt, cl = MathF.Sqrt(cx * cx + cz * cz), cap = 2.5f;
                        if (cl > cap)
                        {
                            cx *= cap / cl;
                            cz *= cap / cl;
                        }
                        nv.X = pv.X + cx;
                        nv.Z = pv.Z + cz;
                    }
                }
                else
                    c.Anchored = false;
            }
        }
        else
            c.Anchored = false;
        c.VelocityHook?.Invoke(c, dt, ref nv);
        // steep slopes: no walking up them
        if (c.Mode == CharacterMode.Walk)
        {
            var cn = nv;
            JoltNative.JPH_CharacterVirtual_CancelVelocityTowardsSteepSlopes(cv, &cn, &nv);
        }
        JoltNative.JPH_CharacterVirtual_SetLinearVelocity(cv, &nv);
        c.Intended = nv;

        // the move (Jolt's ExtendedUpdate, with ground snapping and stairs that ignore characters)
        var oldPos = pos;
        bool wasSupported = JoltNative.JPH_CharacterBase_IsSupported(cv) && !groundIsChar;
        JoltNative.JPH_CharacterVirtual_Update(cv, dt, fullLayer, Sys, nf.Bodies, 0);
        if (c.Mode == CharacterMode.Walk && !jumped)
        {
            Vector3 np0;
            JoltNative.JPH_CharacterVirtual_GetPosition(cv, &np0);
            if (wasSupported && !JoltNative.JPH_CharacterBase_IsSupported(cv))
            {
                float vup = (np0.Y - oldPos.Y) / dt;
                if (vup <= 1e-6f && d.SnapDown > 0)
                {
                    var down = new Vector3(0, -d.SnapDown, 0);
                    JoltNative.JPH_CharacterVirtual_StickToFloor(cv, &down, groundLayer, Sys, nf.Bodies, 0);
                }
            }
            if (d.StepHeight > 0 && !c.Anchored)   // [wyrdmark-ocean] (standing on its spot: no stairs to climb — a deck's own motion is not a step)
            {
                var want = nv * dt;
                want.Y = 0;
                float wantLen = want.Length();
                if (wantLen > 0)
                {
                    JoltNative.JPH_CharacterVirtual_GetPosition(cv, &np0);
                    var got = np0 - oldPos;
                    got.Y = 0;
                    var fwd = want / wantLen;
                    float gotLen = MathF.Max(0, Vector3.Dot(got, fwd));
                    if (gotLen + 1e-4f < wantLen && JoltNative.JPH_CharacterVirtual_CanWalkStairs(cv, &nv))
                    {
                        var stepFwd = fwd * MathF.Max(d.StepMinForward, wantLen - gotLen);
                        Vector3 gn;
                        JoltNative.JPH_CharacterBase_GetGroundNormal(cv, &gn);
                        var test = -gn;
                        test.Y = 0;
                        test = test.LengthSquared() > 1e-8f ? Vector3.Normalize(test) : fwd;
                        if (Vector3.Dot(test, fwd) < MathF.Cos(75f * MathF.PI / 180))
                            test = fwd;
                        test *= 0.15f;
                        var up = new Vector3(0, d.StepHeight, 0);
                        var downExtra = Vector3.Zero;
                        JoltNative.JPH_CharacterVirtual_WalkStairs(cv, dt, &up, &stepFwd, &test, &downExtra, groundLayer, Sys, nf.Bodies, 0);
                    }
                }
            }
        }

        // read back
        Vector3 np, nvel, gn2 = Vector3.UnitY, gv2 = default;
        JoltNative.JPH_CharacterVirtual_GetPosition(cv, &np);
        JoltNative.JPH_CharacterVirtual_GetLinearVelocity(cv, &nvel);
        var g2 = (GroundState)JoltNative.JPH_CharacterBase_GetGroundState(cv);
        uint gid = g2 == GroundState.InAir ? 0xFFFFFFFF : JoltNative.JPH_CharacterBase_GetGroundBodyId(cv);
        Vector3 gp2 = new(float.NaN);
        if (g2 != GroundState.InAir)
        {
            JoltNative.JPH_CharacterBase_GetGroundNormal(cv, &gn2);
            JoltNative.JPH_CharacterBase_GetGroundVelocity(cv, &gv2);
            JoltNative.JPH_CharacterBase_GetGroundPosition(cv, &gp2);
        }
        c.GroundPoint = gp2;   // [wyrdmark-terrain]
        bool gChar = gid != 0xFFFFFFFF && IsProxyRaw(gid);
        c.Position = np;
        c.Velocity = nvel;
        c.OnCharacter = gChar;
        c.Grounded = (g2 == GroundState.OnGround && !gChar) || c.Mode == CharacterMode.Swim;
        c.OnSteepGround = g2 == GroundState.OnSteepGround;
        c.GroundNormal = gn2;
        c.GroundRaw = gChar ? 0xFFFFFFFF : gid;
        c.Ground = new BodyHandle(gid == 0xFFFFFFFF ? 0 : gid);
        c.GroundVelocity = gv2;
        if (gid != 0xFFFFFFFF && !gChar && (uint)(gid & 0x7FFFFF) < (uint)Rec.Length && Rec[gid & 0x7FFFFF].Motion != BodyMotion.Static)
        {
            Vector3 lv, av;
            JoltNative.JPH_BodyInterface_GetLinearAndAngularVelocity(Bi, gid, &lv, &av);
            c.PlatformYawDelta = av.Y * dt;
        }
        // a velocity reset when grounded (no creeping into the ground)
        if (c.Grounded && c.Mode == CharacterMode.Walk && nvel.Y - gv2.Y < 0)
        {
            nvel.Y = gv2.Y;
            JoltNative.JPH_CharacterVirtual_SetLinearVelocity(cv, &nvel);
            c.Velocity = nvel;
        }
        c.ProxyTarget = np;
    }

    internal bool IsProxyRaw(uint raw)
    {
        int i = (int)(raw & 0x7FFFFF);
        return (uint)i < (uint)Rec.Length && Rec[i].Id == raw && (Rec[i].Flags & BodyFlags.CharacterProxy) != 0;
    }
    private PhysicsCharacter? CharacterOfRaw(uint raw)
    {
        int i = (int)(raw & 0x7FFFFF);
        if ((uint)i >= (uint)Rec.Length || Rec[i].Id != raw)
            return null;
        int s = Rec[i].Character;
        return (uint)s < (uint)_chars.Length ? _chars[s] : null;
    }

    private unsafe void AfterCharacter(PhysicsCharacter c, float dt)
    {
        var d = c.Desc;
        // landing bookkeeping
        if (c.Grounded && !c.WasGrounded && c.Mode == CharacterMode.Walk)
        {
            c.LastFall = MathF.Max(0, c.FallStartY - c.Position.Y);
            c.LastLandingSpeed = MathF.Max(0, -(c.Velocity.Y - c.GroundVelocity.Y));
            c.StepsSinceLanding = 0;
            CharacterLanded?.Invoke(c);
        }
        else if (c.StepsSinceLanding < (1 << 20))
            c.StepsSinceLanding++;
        if (c.WasGrounded && !c.Grounded)
            c.FallStartY = c.Position.Y;
        if (!c.Grounded && c.Position.Y > c.FallStartY)
            c.FallStartY = c.Position.Y;
        c.WasGrounded = c.Grounded;
        // the proxy follows: its velocity takes it to the character's new pose within this step (it pushes what is in the way)
        var cur = GetPosition(c.ProxyBody);
        var target = c.ProxyTarget;
        var delta = target - cur;
        if (c.Teleported || delta.LengthSquared() > 4f)
        {
            SetPose(c.ProxyBody, target, Quaternion.Identity);
            SetLinearVelocity(c.ProxyBody, Vector3.Zero);
            c.Teleported = false;
        }
        else
            SetVelocity(c.ProxyBody, delta / dt, Vector3.Zero);
        // push the dynamic bodies it walked into (Jolt's model: the character's mass × its approach speed, capped by its strength),
        // and the characters: they share the push by mass (an 80 kg walker moves an 80 kg stander at half its approach speed)
        for (int k = 0; k < c.PushCount; k++)
        {
            uint b = c.PushBody[k];
            int bi = (int)(b & 0x7FFFFF);
            if ((uint)bi >= (uint)Rec.Length || Rec[bi].Id != b || Rec[bi].Motion != BodyMotion.Dynamic)
                continue;
            var n = c.PushN[k];
            var at = c.PushAt[k];
            if ((Rec[bi].Flags & BodyFlags.CharacterProxy) != 0)
            {
                var other = CharacterOfRaw(b);
                if (other == null || ReferenceEquals(other, c) || !other.Desc.CanBePushed)
                    continue;
                var nh = new Vector3(-n.X, 0, -n.Z);
                float l = nh.Length();
                if (l < 1e-4f)
                    continue;
                nh /= l;
                float app = Vector3.Dot(c.Intended - other.Velocity, nh);
                if (app <= 0)
                    continue;
                other.PendingImpulse += nh * (app * d.Mass / (d.Mass + other.Desc.Mass));
                continue;
            }
            Vector3 vb;
            JoltNative.JPH_BodyInterface_GetPointVelocity(Bi, b, &at, &vb);
            float vn = Vector3.Dot(c.Intended - vb, -n);
            if (vn <= 0)
                continue;
            float j = MathF.Min(d.Mass * vn, d.PushStrength * dt);
            var imp = -n * j;
            JoltNative.JPH_BodyInterface_AddImpulse2(Bi, b, &imp, &at);
            JoltNative.JPH_BodyInterface_ActivateBody(Bi, b);
        }
        // weight on a dynamic deck
        if (d.ApplyWeight && c.Grounded && c.GroundRaw != 0xFFFFFFFF)
        {
            int gi = (int)(c.GroundRaw & 0x7FFFFF);
            if ((uint)gi < (uint)Rec.Length && Rec[gi].Id == c.GroundRaw && Rec[gi].Motion == BodyMotion.Dynamic)
            {
                float gm = d.Gravity > 0 ? d.Gravity : -Gravity.Y;
                var imp = new Vector3(0, -d.Mass * gm * dt, 0);
                var at = c.Position;
                JoltNative.JPH_BodyInterface_AddImpulse2(Bi, c.GroundRaw, &imp, &at);
            }
        }
    }
}
