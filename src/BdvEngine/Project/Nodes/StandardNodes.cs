using System.Numerics;

namespace BdvEngine;

/// <summary>
/// A camera as a node — Godot's <c>Camera3D</c>. The current camera drives <c>World.Camera</c> every frame, after
/// all transforms are final (no one-frame lag): from its own node (looking down its local -Z), or following
/// <see cref="Follow"/> at <see cref="Offset"/> with optional smoothing.
/// <code>{ "name": "Camera", "script": { "type": "Camera3D", "follow": "../Player", "offset": {"x":0,"y":14,"z":9}, "smoothing": 6 } }</code>
/// </summary>
public sealed class Camera3D : NodeScript
{
    /// <summary>Make this the active camera when it enters the tree.</summary>
    [Export] public bool Current = true;
    [Export(Min = 10, Max = 120, Tooltip = "Vertical field of view, degrees")] public float Fov = 60f;
    [Export] public bool Orthographic;
    [Export(Min = 1, Max = 200, Tooltip = "Visible height in world units (orthographic)")] public float OrthoSize = 20f;
    [Export] public float Near = 0.3f;
    [Export] public float Far = 500f;
    [Export(Group = "Follow", Tooltip = "Node to follow; empty = use this node's own transform")] public SimObject? Follow;
    [Export(Group = "Follow", Tooltip = "World-space offset from the followed node")] public Vector3 Offset = new(0, 10, 8);
    [Export(Group = "Follow", Tooltip = "Look at the followed node plus this")] public Vector3 LookOffset = Vector3.Zero;
    [Export(Group = "Follow", Min = 0, Max = 30, Tooltip = "Damping (1/s); 0 = rigid")] public float Smoothing;

    /// <summary>The camera that currently drives the world camera (Godot <c>get_viewport().get_camera_3d()</c>).
    /// Not named <c>Active</c>: that is <see cref="NodeScript.Active"/> (is this script running).</summary>
    public static Camera3D? CurrentCamera
    {
        get; private set;
    }

    private Vector3 _pos;
    private bool _placed;

    public override void EnterTree()
    {
        if (Current)
            MakeCurrent();
    }
    public override void ExitTree()
    {
        if (ReferenceEquals(CurrentCamera, this))
            CurrentCamera = null;
    }

    /// <summary>Become the active camera.</summary>
    public void MakeCurrent()
    {
        CurrentCamera = this;
        _placed = false;
    }

    /// <summary>Write this camera into <paramref name="cam"/> (the scene does this right before rendering).</summary>
    public void ApplyTo(Camera cam)
    {
        var world = Node.WorldMatrix;
        Vector3 pos, target;
        if (Follow is { IsFreed: false } f && f.IsInsideTree)
        {
            var fp = f.WorldMatrix.Translation;
            var desired = fp + Offset;
            float dt = (float)Time.Delta;
            _pos = !_placed || Smoothing <= 0 ? desired : MathX.Damp(_pos, desired, Smoothing, dt);
            _placed = true;
            pos = _pos;
            target = fp + LookOffset;
            GlobalPosition = pos;    // the node shows where the camera is (editor, other scripts)
        }
        else
        {
            pos = world.Translation;
            var fwd = Vector3.TransformNormal(-Vector3.UnitZ, world);
            target = pos + (fwd.LengthSquared() > 1e-8f ? Vector3.Normalize(fwd) : -Vector3.UnitZ);
        }
        cam.Position = pos;
        cam.Target = target;
        if (Orthographic)
        {
            float aspect = Gfx.WindowHeight > 0 ? Gfx.WindowWidth / (float)Gfx.WindowHeight : 16f / 9f;
            cam.OrthoView(OrthoSize * 0.5f * aspect, OrthoSize * 0.5f, Near, Far);
        }
        else
        {
            cam.Mode = ProjectionMode.Perspective;
            cam.FieldOfView = Fov * MathF.PI / 180f;
            cam.Near = Near;
            cam.Far = Far;
        }
    }
}

/// <summary>
/// A trigger volume — Godot's <c>Area3D</c>. Uses the collider on its node (sphere, capsule or box, usually
/// <c>"isTrigger": true</c>) and emits <see cref="BodyEntered"/> / <see cref="BodyExited"/> with the node of each
/// collider that starts/stops overlapping (checked every physics tick). With <see cref="Group"/> set, only bodies
/// in that group count, and the reported node is the group member (a collider on a child counts as its parent).
/// <code>{ "name": "Coin", "collider": { "shape": "sphere", "radius": 0.6, "isTrigger": true },
///   "script": { "type": "Area3D", "group": "player" } }</code>
/// </summary>
public sealed class Area3D : NodeScript
{
    [Export(Tooltip = "Collider layers that count (bit mask; -1 = all)")] public int Mask = -1;
    [Export(Tooltip = "Only bodies in this group (or with an ancestor in it) count")] public string Group = "";
    [Export] public bool Monitoring = true;

    public readonly Signal<SimObject> BodyEntered = new();
    public readonly Signal<SimObject> BodyExited = new();

    private readonly HashSet<SimObject> _inside = new();
    private readonly HashSet<SimObject> _now = new();
    private readonly List<Collider> _hits = new();

    /// <summary>The bodies inside right now.</summary>
    public IReadOnlyCollection<SimObject> OverlappingBodies => _inside;

    public override void PhysicsProcess(float dt)
    {
        if (!Monitoring)
            return;
        var own = Node.GetComponent<Collider>();
        if (own == null || !own.Enabled)
            return;
        _hits.Clear();
        switch (own)
        {
            case SphereCollider sp:
                PhysicsWorld.OverlapSphere(sp.WorldCenter, sp.WorldRadius, _hits, Mask, own);
                break;
            case CapsuleCollider cap:
                {
                    var c = cap.WorldCenter;
                    float half = MathF.Max(0, cap.Height * 0.5f - cap.Radius) * Node.Transform.Scale.Y;
                    PhysicsWorld.OverlapCapsule(c - Vector3.UnitY * half, c + Vector3.UnitY * half, cap.WorldRadius, _hits, Mask, own);
                    break;
                }
            default:
                {
                    var b = own.WorldBounds;
                    PhysicsWorld.OverlapSphere(b.Center, b.Extents.Length(), _hits, Mask, own);
                    _hits.RemoveAll(h => !b.Overlaps(h.WorldBounds));
                    break;
                }
        }
        _now.Clear();
        foreach (var h in _hits)
        {
            var body = h.Owner;
            if (body == null || ReferenceEquals(body, Node) || body.IsQueuedForDeletion)
                continue;
            if (Group.Length > 0)
            {
                var n = body;
                while (n != null && !n.IsInGroup(Group))
                    n = n.Parent;
                if (n == null)
                    continue;
                body = n;
            }
            _now.Add(body);
        }
        foreach (var b in _now)
            if (_inside.Add(b))
                BodyEntered.Emit(b);
        if (_inside.Count > _now.Count || _inside.Any(b => !_now.Contains(b)))
            foreach (var b in _inside.Where(b => !_now.Contains(b)).ToList())
            {
                _inside.Remove(b);
                BodyExited.Emit(b);
            }
    }
}

/// <summary>A countdown node — Godot's <c>Timer</c> (named TimerNode: <c>Timer</c> would clash with
/// <c>System.Threading.Timer</c> under implicit usings): emits <see cref="Timeout"/> every <see cref="WaitTime"/> seconds
/// (or once with <see cref="OneShot"/>), following pause like any node.</summary>
public sealed class TimerNode : NodeScript
{
    [Export(Min = 0.01f, Max = 60)] public float WaitTime = 1f;
    [Export] public bool OneShot;
    [Export] public bool Autostart;

    public readonly Signal Timeout = new();

    public float TimeLeft
    {
        get; private set;
    }
    public bool IsStopped { get; private set; } = true;

    public override void Ready()
    {
        if (Autostart)
            Start();
    }

    public void Start(float seconds = -1)
    {
        if (seconds > 0)
            WaitTime = seconds;
        TimeLeft = WaitTime;
        IsStopped = false;
    }

    public void Stop() => IsStopped = true;

    public override void Process(float dt)
    {
        if (IsStopped)
            return;
        TimeLeft -= dt;
        if (TimeLeft > 0)
            return;
        if (OneShot)
            IsStopped = true;
        else
            TimeLeft += WaitTime;
        Timeout.Emit();
    }
}
