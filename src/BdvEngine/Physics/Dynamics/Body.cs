// [malleus-physics] 3D rigid-body dynamics: bodies.
using System.Numerics;

namespace BdvEngine.Dynamics;

public enum BodyType : byte
{
    Static, Kinematic, Dynamic
}

/// <summary>A body's handle: slot index + generation (a destroyed body's handle stops resolving).</summary>
public readonly record struct BodyId(int Index, int Gen)
{
    public static readonly BodyId None = new(-1, 0);
    public bool IsNone => Index < 0;
}

/// <summary>What a new body starts as.</summary>
public struct BodyDesc
{
    public BodyType Type;
    /// <summary>The body frame (the shape's <see cref="ShapeDef.LocalPos"/> is relative to it).</summary>
    public Vector3 Position;
    public Quaternion Rotation;
    public Vector3 LinearVelocity, AngularVelocity;
    public ShapeDef Shape;
    /// <summary>Overrides the shape's density × volume (the inertia is scaled to match). 0 = from the density.</summary>
    public float Mass;
    public float LinearDamping, AngularDamping, GravityScale;
    /// <summary>Collision filter: this body's category bits and the categories it collides with.</summary>
    public uint Category, Mask;
    /// <summary>Bodies of one group (a ragdoll) skip each other where (a.Ignore &amp; b.PartBit) != 0.</summary>
    public int Group; public uint PartBit, PartIgnore;
    /// <summary>Upward force of the water on the submerged volume × this (1 = Archimedes); 0 = no water forces.</summary>
    public float Buoyancy;
    /// <summary>Sweep the centre against the static world each step (thrown small things).</summary>
    public bool Bullet;
    /// <summary>Starts asleep (stacked props); never sleeps when false is set in <see cref="AllowSleep"/>.</summary>
    public bool StartAsleep, AllowSleep;
    /// <summary>Free for the owner (the game's body id, the ragdoll part).</summary>
    public int User;
    /// <summary>[malleus-physics] Thin parts: each principal moment of inertia at least this fraction of the largest (0 = the
    /// shape's own). A thin limb's spin about its own axis (a bird's shin: 30× less than end over end) is otherwise too
    /// light for 4 substeps against the ground and its joints, and the solver feeds it until it flies apart.</summary>
    public float MinInertiaRatio;
    public static BodyDesc Dynamic(ShapeDef shape, Vector3 pos, Quaternion? rot = null) => new()
    {
        Type = BodyType.Dynamic,
        Shape = shape,
        Position = pos,
        Rotation = rot ?? Quaternion.Identity,
        GravityScale = 1,
        Category = 1,
        Mask = uint.MaxValue,
        AllowSleep = true,
        AngularDamping = 0.05f,
        LinearDamping = 0.0f,
    };
}

/// <summary>
/// A rigid body (struct in the world's slot array; reach it with <c>ref var b = ref world.Body(id)</c>). The state is the
/// CENTRE OF MASS: <see cref="Position"/> is the COM in world space, <see cref="Rotation"/> the body frame's rotation;
/// <see cref="Origin"/> gives the body frame's origin.
/// </summary>
public struct Body
{
    public BodyType Type;
    public bool Alive, Awake, AllowSleep, Bullet;
    public int Gen;
    public Vector3 Position;
    public Quaternion Rotation;
    public Vector3 LinearVelocity, AngularVelocity;
    /// <summary>Centre of mass in the body frame.</summary>
    public Vector3 LocalCenter;
    public float Mass, InvMass;
    public Mat3 InvInertiaLocal;
    public float LinearDamping, AngularDamping, GravityScale;
    public ShapeDef Shape;
    public uint Category, Mask; public int Group; public uint PartBit, PartIgnore;
    public float Buoyancy, Volume, BoundRadius;
    /// <summary>Forces and torques applied by the owner for the next step (cleared after it).</summary>
    public Vector3 Force, Torque;
    public float SleepTime;
    public int User;
    // per step (world internals)
    internal int Solver, Island, SolverStep;
    internal Vector3 Aabb0, Aabb1;
    internal float WaterLin, WaterAng;
    internal Vector3 StepStartPos;
    /// <summary>[malleus-physics] Joints on this body (jointed parts are not swept back by the continuous pass).</summary>
    internal int Joints;
    /// <summary>[malleus-physics] Steps in a row at the speed limits (a runaway).</summary>
    internal int AtLimit;
    /// <summary>[malleus-physics] Set when the world put this body back at rest (no longer a number, ran away, left the level):
    /// its owner should treat it as broken (a ragdoll ends in its last sane pose). Cleared by the owner.</summary>
    public bool Recovered;
    /// <summary>The state before the last step (render interpolation with <see cref="DynamicsWorld.Alpha"/>).</summary>
    public Vector3 PrevPosition; public Quaternion PrevRotation;
    /// <summary>Submerged fraction (0..1) at the last step.</summary>
    public float Submerged;
    /// <summary>The body frame's origin in world space.</summary>
    public readonly Vector3 Origin => Position - Vector3.Transform(LocalCenter, Rotation);
    /// <summary>Velocity of a world point carried by the body.</summary>
    public readonly Vector3 PointVelocity(Vector3 p) => LinearVelocity + Vector3.Cross(AngularVelocity, p - Position);
    public readonly bool IsDynamic => Type == BodyType.Dynamic;
}
