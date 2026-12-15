// [wyrdmark-physics] Collision groups as data: 16 named membership bits, a body = (group bits, mask bits) — the same model as
// Rapier's interaction groups and Unity's layer matrix, mapped onto Jolt's mask object layers (32-bit ObjectLayer = group |
// mask << 16) and data-driven broadphase layers.
using System.Numerics;
using JoltPhysicsSharp;

namespace BdvEngine.Physics3D;

/// <summary>The engine's default collision groups (bits). They are only defaults: a game names its own bits in
/// <see cref="Physics3DSettings.GroupNames"/> and uses any of the 16. Two bodies touch when each one's group is in the other's
/// mask (<see cref="CollisionFilter"/>); queries test the hit body's group against the query's mask.</summary>
public static class CollisionGroups
{
    public const uint Terrain = 1u << 0;
    public const uint Static = 1u << 1;
    public const uint Character = 1u << 2;
    public const uint Dynamic = 1u << 3;
    public const uint Trigger = 1u << 4;
    public const uint Water = 1u << 5;
    public const uint Projectile = 1u << 6;
    /// <summary>Character proxies (the bodies that stand in for characters in the simulation and in queries) — bit 7.</summary>
    public const uint CharacterProxy = 1u << 7;
    public const uint All = 0xFFFF;
    /// <summary>Everything a moving thing collides with by default (no sensors).</summary>
    public const uint Solid = Terrain | Static | Character | Dynamic | CharacterProxy;

    /// <summary>Default names of the 16 bits (the inspector shows them; <see cref="Physics3DSettings.GroupNames"/> overrides).</summary>
    public static readonly string[] DefaultNames =
        ["Terrain", "Static", "Character", "Dynamic", "Trigger", "Water", "Projectile", "CharacterProxy",
         "Bit8", "Bit9", "Bit10", "Bit11", "Bit12", "Bit13", "Bit14", "Bit15"];
}

/// <summary>A body's collision filter: which groups it is in (<see cref="Group"/>) and which groups it collides with
/// (<see cref="Mask"/>). Two bodies collide when <c>(a.Group &amp; b.Mask) != 0 &amp;&amp; (b.Group &amp; a.Mask) != 0</c>.</summary>
public readonly record struct CollisionFilter(uint Group, uint Mask = CollisionGroups.All)
{
    public static CollisionFilter Terrain => new(CollisionGroups.Terrain, CollisionGroups.All);
    public static CollisionFilter StaticWorld => new(CollisionGroups.Static, CollisionGroups.All);
    public static CollisionFilter DynamicBody => new(CollisionGroups.Dynamic, CollisionGroups.All);
    public static CollisionFilter Sensor => new(CollisionGroups.Trigger, CollisionGroups.All & ~CollisionGroups.Trigger);

    /// <summary>The Jolt object layer this filter becomes (group in the low 16 bits, mask in the high 16).</summary>
    internal ObjectLayer Layer => new((Group & 0xFFFF) | ((Mask & 0xFFFF) << 16));
    internal static CollisionFilter FromLayer(uint layer) => new(layer & 0xFFFF, layer >> 16);
    public bool CollidesWith(CollisionFilter other) => (Group & other.Mask) != 0 && (other.Group & Mask) != 0;
}

/// <summary>One broadphase layer: the bodies whose group is in <see cref="Groups"/> (first layer that matches wins) share a
/// tree. Static and moving bodies in separate trees is the big one (the static tree is rebuilt only when it changes); a
/// third for sensors keeps triggers out of the bodies' pair search.</summary>
public readonly record struct BroadphaseLayerDesc(string Name, uint Groups);

/// <summary>World settings (plain fields: the inspector edits them; read once when the world is created unless noted).</summary>
public sealed class Physics3DSettings
{
    /// <summary>Gravity (m/s²). Live: <see cref="PhysicsWorld3D.Gravity"/>.</summary>
    public Vector3 Gravity = new(0, -9.81f, 0);
    /// <summary>Fixed simulation rate (steps per second) for <see cref="PhysicsWorld3D.Advance"/>.</summary>
    public int TickRate = 60;
    /// <summary>At most this many steps per <see cref="PhysicsWorld3D.Advance"/> (a hitch drops time instead of spiralling).</summary>
    public int MaxStepsPerFrame = 4;
    /// <summary>Collision sub-steps per step (Jolt's <c>collisionSteps</c>): 1 at 60 Hz is right for almost everything.</summary>
    public int CollisionSteps = 1;
    public int MaxBodies = 65536;
    public int MaxBodyPairs = 65536;
    public int MaxContactConstraints = 32768;
    /// <summary>Jolt's worker threads (−1 = the engine's worker count: processors − 1; 0 = the stepping thread only).</summary>
    public int Threads = -1;
    /// <summary>Same inputs → the same results bit for bit, whatever the thread count: one collision step, characters and
    /// buoyancy applied in a fixed order, contact events sorted. Jolt itself is deterministic on one binary + platform.</summary>
    public bool Deterministic;
    /// <summary>Bodies that come to rest fall asleep (and wake when touched).</summary>
    public bool AllowSleeping = true;
    /// <summary>How far bodies may sink into each other at rest (m; Jolt's default is 0.02 — a visible 2 cm). Smaller is
    /// tighter contact at a little more solver work.</summary>
    public float PenetrationSlop = 0.005f;
    /// <summary>Velocity / position solver iterations (Jolt defaults 10 / 2).</summary>
    public int VelocitySteps = 10, PositionSteps = 2;
    /// <summary>Names of the 16 collision bits (null → <see cref="CollisionGroups.DefaultNames"/>).</summary>
    public string[]? GroupNames;
    /// <summary>Broadphase trees (null → static (Terrain|Static), moving (everything else but triggers), sensors (Trigger)).</summary>
    public BroadphaseLayerDesc[]? Broadphase;
    /// <summary>Contact events buffered per step before the step grows the buffer (events past it are counted, not lost
    /// silently: <see cref="PhysicsStats.ContactEventsDropped"/>).</summary>
    public int ContactEventCapacity = 4096;

    internal BroadphaseLayerDesc[] BroadphaseOrDefault() => Broadphase ??
    [
        new("static", CollisionGroups.Terrain | CollisionGroups.Static),
        new("sensor", CollisionGroups.Trigger),
        new("moving", CollisionGroups.All & ~(CollisionGroups.Terrain | CollisionGroups.Static | CollisionGroups.Trigger)),
    ];
}
