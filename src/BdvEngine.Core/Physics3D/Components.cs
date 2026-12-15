// [wyrdmark-physics] Scene components over BdvEngine.Physics3D (Godot's RigidBody3D / CollisionShape3D / CharacterBody3D):
// put colliders and a RigidBody on a node and it simulates; the node follows its body (interpolated between fixed steps).
// Plain public fields: the editor's inspector edits them. Code-first games can skip these and use PhysicsWorld3D directly.
using System.ComponentModel;
using System.Numerics;

namespace BdvEngine.Physics3D;

// (the editor matches inspector attributes by NAME, so these Core-side twins of BdvEngine's [Range] / [Header] work in it too)
[AttributeUsage(AttributeTargets.Field | AttributeTargets.Property)]
internal sealed class RangeAttribute(float min, float max) : Attribute
{
    public readonly float Min = min, Max = max;
}
[AttributeUsage(AttributeTargets.Field | AttributeTargets.Property)]
internal sealed class HeaderAttribute(string title) : Attribute
{
    public readonly string Title = title;
}
[AttributeUsage(AttributeTargets.Field | AttributeTargets.Property)]
internal sealed class HideInInspectorAttribute : Attribute
{
}

/// <summary>Base of the physics components: <see cref="World"/> (null = <see cref="PhysicsWorld3D.Default"/>, which steps
/// itself on the node's scene tree).</summary>
public abstract class Physics3DComponent : IComponent
{
    public string Name
    {
        get; set;
    }
    [HideInInspector] public SimObject Owner { get; private set; } = null!;
    /// <summary>The world (null: the default one).</summary>
    [HideInInspector] public PhysicsWorld3D? World;
    protected PhysicsWorld3D W => World ??= PhysicsWorld3D.Default;
    protected Physics3DComponent(string name) => Name = name;
    public virtual void SetOwner(SimObject owner) => Owner = owner;
    public virtual void Load()
    {
    }
    public virtual void Unload()
    {
    }
    public virtual void Update(double deltaTime)
    {
    }

    /// <summary>The node's world transform from its Transform chain (not the baked WorldMatrix: at Load a scene hasn't baked
    /// its matrices yet).</summary>
    internal static Matrix4x4 WorldOf(SimObject node)
    {
        var m = node.Transform.GetMatrix();
        for (var p = node.Parent; p != null; p = p.Parent)
            m *= p.Transform.GetMatrix();
        return m;
    }
    internal static void WorldPose(SimObject node, out Vector3 position, out Quaternion rotation, out Vector3 scale)
    {
        var m = WorldOf(node);
        if (!Matrix4x4.Decompose(m, out scale, out rotation, out position))
        {
            scale = Vector3.One;
            rotation = Quaternion.Identity;
            position = m.Translation;
        }
    }
    internal static void SetWorldPose(SimObject node, Vector3 position, Quaternion rotation)
    {
        var t = node.Transform;
        if (node.Parent == null)
        {
            t.Position = position;
            t.Orientation = rotation;
            t.UseOrientation = true;
            return;
        }
        if (!Matrix4x4.Invert(WorldOf(node.Parent), out var inv))
            return;
        var local = Matrix4x4.CreateFromQuaternion(rotation) * Matrix4x4.CreateTranslation(position) * inv;
        if (Matrix4x4.Decompose(local, out _, out var q, out var p))
        {
            t.Position = p;
            t.Orientation = q;
            t.UseOrientation = true;
        }
    }
    internal float Alpha(PhysicsWorld3D w) => w.AttachedTree != null ? w.AttachedTree.PhysicsInterpolation : w.Alpha;
}

/// <summary>A collision shape on a node (local to it: the node's scale applies). A <see cref="RigidBody"/> on the same node (or
/// on its parent) turns its colliders into one body; several colliders make a compound.</summary>
public abstract class Collider3D : Physics3DComponent
{
    public Vector3 Center;
    /// <summary>Local rotation of the shape (degrees, XYZ).</summary>
    public Vector3 RotationDegrees;
    [Range(1, 20000)] public float Density = 1000;
    protected Collider3D(string name) : base(name) { }
    internal abstract PhysicsShape Build(Vector3 scale);
    internal Quaternion LocalRotation => Quaternion.CreateFromYawPitchRoll(RotationDegrees.Y * MathF.PI / 180, RotationDegrees.X * MathF.PI / 180, RotationDegrees.Z * MathF.PI / 180);
}

public sealed class BoxCollider3D(Vector3? size = null) : Collider3D("BoxCollider3D")
{
    /// <summary>Full size (local units).</summary>
    public Vector3 Size = size ?? Vector3.One;
    internal override PhysicsShape Build(Vector3 s) => PhysicsShape.Box(Vector3.Abs(Size * s) * 0.5f, Density);
}
public sealed class SphereCollider3D(float radius = 0.5f) : Collider3D("SphereCollider3D")
{
    [Range(0.01f, 50)] public float Radius = radius;
    internal override PhysicsShape Build(Vector3 s) => PhysicsShape.Sphere(Radius * MathF.Max(MathF.Abs(s.X), MathF.Max(MathF.Abs(s.Y), MathF.Abs(s.Z))), Density);
}
/// <summary>A capsule along local Y; <see cref="Height"/> is the total height.</summary>
public sealed class CapsuleCollider3D(float radius = 0.35f, float height = 1.8f) : Collider3D("CapsuleCollider3D")
{
    [Range(0.01f, 20)] public float Radius = radius;
    [Range(0.02f, 50)] public float Height = height;
    internal override PhysicsShape Build(Vector3 s)
    {
        float r = Radius * MathF.Max(MathF.Abs(s.X), MathF.Abs(s.Z)), h = Height * MathF.Abs(s.Y);
        return PhysicsShape.Capsule(MathF.Max(0.001f, h * 0.5f - r), r, Density);
    }
}
public sealed class CylinderCollider3D(float radius = 0.5f, float height = 1f) : Collider3D("CylinderCollider3D")
{
    [Range(0.01f, 50)] public float Radius = radius;
    [Range(0.01f, 100)] public float Height = height;
    internal override PhysicsShape Build(Vector3 s) => PhysicsShape.Cylinder(Height * MathF.Abs(s.Y) * 0.5f, Radius * MathF.Max(MathF.Abs(s.X), MathF.Abs(s.Z)), Density);
}
public sealed class ConvexCollider3D(Vector3[]? points = null) : Collider3D("ConvexCollider3D")
{
    public Vector3[] Points = points ?? [];
    internal override PhysicsShape Build(Vector3 s)
    {
        var p = new Vector3[Points.Length];
        for (int i = 0; i < p.Length; i++)
            p[i] = Points[i] * s;
        return PhysicsShape.ConvexHull(p, Density);
    }
}
/// <summary>A triangle mesh (static / kinematic bodies only).</summary>
public sealed class MeshCollider3D(Vector3[]? vertices = null, int[]? indices = null) : Collider3D("MeshCollider3D")
{
    [HideInInspector] public Vector3[] Vertices = vertices ?? [];
    [HideInInspector] public int[] Indices = indices ?? [];
    internal override PhysicsShape Build(Vector3 s)
    {
        var v = new Vector3[Vertices.Length];
        for (int i = 0; i < v.Length; i++)
            v[i] = Vertices[i] * s;
        return PhysicsShape.Mesh(v, Indices);
    }
}

/// <summary>
/// Makes its node a physics body from the <see cref="Collider3D"/>s on the node and on its children (Godot's CollisionShape3D
/// children). Dynamic: the node follows the body (interpolated). Kinematic: the body follows the node (moved with velocity, so
/// it pushes and carries). Static: placed once.
/// </summary>
public sealed class RigidBody() : Physics3DComponent("RigidBody")
{
    [Header("Body")] public BodyMotion Motion = BodyMotion.Dynamic;
    [Range(0, 100000)][Description("kg (0 = from the colliders' volume × density)")] public float Mass;
    [Range(0, 2)] public float Friction = 0.6f;
    [Range(0, 1)] public float Restitution = 0.05f;
    [Range(0, 5)] public float LinearDamping = 0.05f, AngularDamping = 0.2f;
    [Range(-2, 4)] public float GravityScale = 1;
    public bool Ccd, IsSensor, ReportContacts, LockRotation;
    public bool Interpolate = true;
    [Header("Collision")][Description("collision group bits (0 = by motion: Static or Dynamic)")] public uint Group;
    public uint Mask = CollisionGroups.All;
    public ulong UserData;
    [HideInInspector] public BodyHandle Handle;
    /// <summary>Contacts of this body (needs <see cref="ReportContacts"/>, or a sensor).</summary>
    public event ContactHandler? Contact;
    public event Action<RigidBody, BodyHandle>? Entered, Exited;
    private Vector3 _lastPos; private Quaternion _lastRot;

    public override void Load()
    {
        var w = W;
        var colliders = new List<Collider3D>();
        foreach (var c in Owner.Components)
        if (c is Collider3D col)
            colliders.Add(col);
        foreach (var ch in Owner.Children)
            if (ch.GetComponent<RigidBody>() == null)
            foreach (var c in ch.Components)
            if (c is Collider3D col)
                colliders.Add(col);
        if (colliders.Count == 0)
            return;
        WorldPose(Owner, out var pos, out var rot, out var scale);
        PhysicsShape shape;
        if (colliders.Count == 1 && colliders[0].Owner == Owner && colliders[0].Center == Vector3.Zero && colliders[0].RotationDegrees == Vector3.Zero)
            shape = colliders[0].Build(scale);
        else
        {
            var cb = PhysicsShape.Compound();
            var inv = Matrix4x4.Invert(WorldOf(Owner), out var iw) ? iw : Matrix4x4.Identity;
            foreach (var c in colliders)
            {
                WorldPose(c.Owner, out var cp, out var cq, out var cs);
                var localM = Matrix4x4.CreateFromQuaternion(cq) * Matrix4x4.CreateTranslation(cp) * inv;
                Matrix4x4.Decompose(localM, out _, out var lq, out var lp);
                var part = c.Build(cs);
                cb.Add(part, lp * Vector3.One + Vector3.Transform(c.Center * cs, lq), lq * c.LocalRotation);
            }
            shape = cb.Build();
        }
        uint group = Group != 0 ? Group : Motion == BodyMotion.Static ? (IsSensor ? CollisionGroups.Trigger : CollisionGroups.Static) : CollisionGroups.Dynamic;
        Handle = w.CreateBody(new RigidBodyDesc
        {
            Shape = shape,
            Position = pos,
            Rotation = rot,
            Motion = Motion,
            Filter = new CollisionFilter(group, Mask),
            Friction = Friction,
            Restitution = Restitution,
            LinearDamping = LinearDamping,
            AngularDamping = AngularDamping,
            GravityScale = GravityScale,
            Mass = Mass,
            IsSensor = IsSensor,
            Ccd = Ccd,
            AllowSleep = true,
            Active = true,
            ReportContacts = ReportContacts || Contact != null,
            Interpolate = Interpolate && Motion != BodyMotion.Static,
            LockRotation = LockRotation,
            MaxLinearVelocity = 500,
            UserData = UserData,
            Owner = this,
        });
        _lastPos = pos;
        _lastRot = rot;
        w.EnsureComponentRouter();
        if (Owner.Tree is { } tree)
            w.AutoAttach(tree);
    }

    public override void Unload()
    {
        if (Handle.IsValid && W.IsAlive(Handle))
            W.RemoveBody(Handle);
        Handle = default;
    }

    public override void Update(double deltaTime)
    {
        if (!Handle.IsValid)
            return;
        var w = W;
        if (Motion == BodyMotion.Dynamic)
        {
            w.GetInterpolatedPose(Handle, out var p, out var q, Interpolate ? Alpha(w) : 1);
            SetWorldPose(Owner, p, q);
        }
        else if (Motion == BodyMotion.Kinematic)
        {
            WorldPose(Owner, out var p, out var q, out _);
            if (p != _lastPos || q != _lastRot)
            {
                w.MoveKinematic(Handle, p, q, w.FixedDelta);
                _lastPos = p;
                _lastRot = q;
            }
        }
    }

    public Vector3 LinearVelocity
    {
        get => Handle.IsValid ? W.GetLinearVelocity(Handle) : default; set
        {
            if (Handle.IsValid)
                W.SetLinearVelocity(Handle, value);
        }
    }
    public Vector3 AngularVelocity
    {
        get => Handle.IsValid ? W.GetAngularVelocity(Handle) : default; set
        {
            if (Handle.IsValid)
                W.SetAngularVelocity(Handle, value);
        }
    }
    public void AddImpulse(Vector3 impulse)
    {
        if (Handle.IsValid)
            W.AddImpulse(Handle, impulse);
    }
    public void AddForce(Vector3 force)
    {
        if (Handle.IsValid)
            W.AddForce(Handle, force);
    }

    internal void RaiseContact(PhysicsWorld3D w, in ContactEvent e) => Contact?.Invoke(w, in e);
    internal void RaiseEntered(BodyHandle other) => Entered?.Invoke(this, other);
    internal void RaiseExited(BodyHandle other) => Exited?.Invoke(this, other);
}

/// <summary>A character on its node: feet at the node's position (interpolated between steps). <see cref="Move"/> each frame.</summary>
public sealed class CharacterBody() : Physics3DComponent("CharacterBody")
{
    public CharacterDesc Desc = new();
    [HideInInspector] public PhysicsCharacter? Character;
    public bool Grounded => Character?.Grounded ?? false;
    public bool Swimming => Character?.Swimming ?? false;
    public Vector3 Velocity => Character?.Velocity ?? default;

    public override void Load()
    {
        var w = W;
        WorldPose(Owner, out var p, out _, out _);
        Character = w.CreateCharacter(Desc, p, this);
        if (Owner.Tree is { } tree)
            w.AutoAttach(tree);
    }
    public override void Unload()
    {
        if (Character != null)
            W.RemoveCharacter(Character);
        Character = null;
    }
    public void Move(Vector3 wishHorizontal, float jumpSpeed = 0) => Character?.Move(wishHorizontal, jumpSpeed);
    public override void Update(double deltaTime)
    {
        if (Character == null)
            return;
        var w = W;
        var p = Character.InterpolatedPosition(Alpha(w));
        var t = Owner.Transform;
        if (Owner.Parent == null)
            t.Position = p;
        else if (Matrix4x4.Invert(WorldOf(Owner.Parent), out var inv))
            t.Position = Vector3.Transform(p, inv);
    }
}

/// <summary>A terrain heightfield on its node (world-space samples: <see cref="Origin"/> is the min corner).</summary>
public sealed class HeightfieldCollider() : Physics3DComponent("HeightfieldCollider")
{
    public Vector2 Origin;
    [Range(0.05f, 16)] public float CellSize = 1;
    public int Samples;
    [HideInInspector] public float[] Heights = [];
    [Range(0, 2)] public float Friction = 0.9f;
    /// <summary>[wyrdmark-terrain] The cell triangulation (the terrain's <c>TerrainData.Split</c>).</summary>
    public CellSplit Split;
    [HideInInspector] public HeightfieldHandle Handle;
    public override void Load()
    {
        if (Samples < 2 || Heights.Length < Samples * Samples)
            return;
        Handle = W.AddHeightfield(HeightfieldData.Prepare(Origin, CellSize, Samples, Heights, split: Split), CollisionGroups.Terrain, Friction, 0, this);
    }
    public override void Unload()
    {
        if (Handle.IsValid)
            W.RemoveHeightfield(Handle);
        Handle = default;
    }
    /// <summary>Change a rectangle of samples (in place).</summary>
    public void Edit(int x0, int z0, int w, int d, ReadOnlySpan<float> heights)
    {
        for (int z = 0; z < d; z++)
        for (int x = 0; x < w; x++)
        {
            int xx = x0 + x, zz = z0 + z;
            if ((uint)xx < (uint)Samples && (uint)zz < (uint)Samples)
                Heights[zz * Samples + xx] = heights[z * w + x];
        }
        if (Handle.IsValid)
            W.EditHeightfield(Handle, x0, z0, w, d, heights);
    }
}

public sealed partial class PhysicsWorld3D
{
    /// <summary>Components step their world on their scene tree's fixed ticks by themselves (off: you step it).</summary>
    public bool AutoStep = true;
    /// <summary>The scene tree this world steps on (<see cref="AttachTo"/>), if any.</summary>
    public SceneTree? AttachedTree
    {
        get; private set;
    }
    private Action<float>? _treeStep;

    /// <summary>Step this world on a scene tree's fixed physics ticks (after the scripts' PhysicsProcess). Interpolation then
    /// uses the tree's <see cref="SceneTree.PhysicsInterpolation"/>.</summary>
    public void AttachTo(SceneTree tree)
    {
        if (AttachedTree == tree)
            return;
        Detach();
        _treeStep ??= dt => Step(dt);
        tree.AddPhysicsStepper(_treeStep);
        AttachedTree = tree;
    }
    public void Detach()
    {
        if (AttachedTree != null && _treeStep != null)
            AttachedTree.RemovePhysicsStepper(_treeStep);
        AttachedTree = null;
    }
    internal void AutoAttach(SceneTree tree)
    {
        if (AutoStep && AttachedTree == null)
            AttachTo(tree);
    }

    private bool _router;
    internal void EnsureComponentRouter()
    {
        if (_router)
            return;
        _router = true;
        ContactBegan += Route;
        ContactEnded += Route;
        SensorEntered += (w, s, o) => { if (w.OwnerOf(s) is RigidBody rb) rb.RaiseEntered(o); };
        SensorExited += (w, s, o) => { if (w.OwnerOf(s) is RigidBody rb) rb.RaiseExited(o); };
        static void Route(PhysicsWorld3D w, in ContactEvent e)
        {
            if (w.OwnerOf(e.A) is RigidBody a)
                a.RaiseContact(w, in e);
            if (w.OwnerOf(e.B) is RigidBody b)
                b.RaiseContact(w, in e);
        }
    }
}
