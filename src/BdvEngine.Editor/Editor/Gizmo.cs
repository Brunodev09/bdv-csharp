using System.Numerics;
using ImGuiNET;

namespace BdvEngine.Editor;

public enum GizmoMode
{
    None, Translate, Rotate, Scale
}

/// <summary>
/// Translate / rotate / scale handles drawn over the viewport (ImGui draw list, constant screen size) and dragged with
/// proper 3D maths: axis drags use the closest point between the mouse ray and the axis, plane drags a ray–plane hit,
/// rotation the signed angle on the ring's plane. World or local space (X), snapping (Ctrl inverts the default),
/// one undo step per drag.
/// </summary>
public sealed class Gizmo
{
    private readonly EditorShell _s;
    public GizmoMode Mode = GizmoMode.Translate;
    public bool Local;
    public bool Dragging => _drag != Handle.None;
    public bool Hovering => _hover != Handle.None;

    private enum Handle
    {
        None, X, Y, Z, XY, YZ, XZ, View, Uniform
    }
    private Handle _hover, _drag;
    private TransformState _before;
    private Vector3 _startWorldPos, _startHit, _axis, _planeN;
    private float _startT;
    private Quaternion _startWorldRot, _parentRot;
    private Vector2 _startMouse;
    private Vector3 _startScale;
    private float _lastAngle;
    private string _readout = "";

    public Gizmo(EditorShell s) => _s = s;

    /// <summary>A node whose drags are recorded by someone else (the three.js bridge's proxy: it pushes its own undo step for
    /// the three object it stands for).</summary>
    internal SimObject? UndoHandledElsewhere;

    private struct Frame
    {
        public Camera Cam; public Vector2 Origin; public int W, H;
        public Vector2 ToScreen(Vector3 p, out bool front) => Cam.WorldToScreen(p, W, H, out front) + Origin;
        public Ray RayAt(Vector2 mouse) => Cam.ScreenRay(mouse.X - Origin.X, mouse.Y - Origin.Y, W, H);
    }

    private static Vector3 AxisVec(Handle h, Quaternion rot) => h switch
    {
        Handle.X => Vector3.Normalize(Vector3.Transform(Vector3.UnitX, rot)),
        Handle.Y => Vector3.Normalize(Vector3.Transform(Vector3.UnitY, rot)),
        Handle.Z => Vector3.Normalize(Vector3.Transform(Vector3.UnitZ, rot)),
        _ => Vector3.Zero,
    };

    private Quaternion SpaceRotation(SimObject n) => Local || Mode == GizmoMode.Scale ? EulerMath.WorldRotation(n) : Quaternion.Identity;

    private static float Size(Camera cam, Vector3 p, int h)
    {
        if (cam.Mode == ProjectionMode.OrthographicView)
            return (cam.OrthoTop - cam.OrthoBottom) * 0.11f;
        float d = Vector3.Distance(cam.Position, p);
        return d * MathF.Tan(cam.FieldOfView * 0.5f) * 0.22f;
    }

    /// <summary>Mouse state the gizmo reacts to (ImGui's, or a synthetic drag from <c>/editor/gizmo</c>).</summary>
    public struct Input
    {
        public Vector2 Mouse;
        public bool Down, Pressed, Snap;
    }

    /// <summary>Hover + drag handling and drawing. Returns true when the gizmo owns the mouse this frame.</summary>
    public bool Update(SimObject? node, Camera cam, Vector2 origin, int w, int h, bool mouseInViewport, bool editorOwnsInput)
    {
        var io = ImGui.GetIO();
        var inp = new Input { Mouse = io.MousePos, Down = ImGui.IsMouseDown(ImGuiMouseButton.Left), Pressed = ImGui.IsMouseClicked(ImGuiMouseButton.Left), Snap = Snapping };
        bool busy = Step(node, cam, origin, w, h, mouseInViewport && editorOwnsInput, inp);
        if (node != null && Mode != GizmoMode.None && w >= 8 && h >= 8)
        {
            var f = new Frame { Cam = cam, Origin = origin, W = w, H = h };
            var o = node.WorldMatrix.Translation;
            f.ToScreen(o, out bool front);
            if (front)
                Draw(f, o, Size(cam, o, h), SpaceRotation(node));
        }
        return busy;
    }

    /// <summary>One frame of gizmo logic for an input state (no drawing).</summary>
    public bool Step(SimObject? node, Camera cam, Vector2 origin, int w, int h, bool canGrab, Input inp)
    {
        if (node == null || Mode == GizmoMode.None || w < 8 || h < 8)
        {
            _drag = _hover = Handle.None;
            return false;
        }
        var f = new Frame { Cam = cam, Origin = origin, W = w, H = h };
        var o = node.WorldMatrix.Translation;
        f.ToScreen(o, out bool front);
        if (!front)
        {
            _drag = Handle.None;
            return false;
        }
        float len = Size(cam, o, h);
        var rot = SpaceRotation(node);
        _snapNow = inp.Snap;
        if (_drag == Handle.None)
        {
            _hover = canGrab ? HitTest(f, o, len, rot, inp.Mouse) : Handle.None;
            if (_hover != Handle.None && inp.Pressed)
                Begin(node, f, o, len, rot, inp.Mouse);
        }
        else
        {
            if (!inp.Down)
                End(node);
            else
                Drag(node, f, inp.Mouse, len);
        }
        return _drag != Handle.None || _hover != Handle.None;
    }

    private bool _snapNow;

    /// <summary>The screen position (window coords) of a handle's grab point — for scripted drags.</summary>
    public Vector2? HandlePoint(SimObject node, Camera cam, Vector2 origin, int w, int h, string handle)
    {
        var f = new Frame { Cam = cam, Origin = origin, W = w, H = h };
        var o = node.WorldMatrix.Translation;
        float len = Size(cam, o, h);
        var rot = SpaceRotation(node);
        Vector3 p = handle.ToLowerInvariant() switch
        {
            "x" => Mode == GizmoMode.Rotate ? o + RingPoint(AxisVec(Handle.X, rot), len, f) : o + AxisVec(Handle.X, rot) * len * 0.8f,
            "y" => Mode == GizmoMode.Rotate ? o + RingPoint(AxisVec(Handle.Y, rot), len, f) : o + AxisVec(Handle.Y, rot) * len * 0.8f,
            "z" => Mode == GizmoMode.Rotate ? o + RingPoint(AxisVec(Handle.Z, rot), len, f) : o + AxisVec(Handle.Z, rot) * len * 0.8f,
            "xz" => o + (AxisVec(Handle.X, rot) + AxisVec(Handle.Z, rot)) * len * 0.32f,
            _ => o,
        };
        var s = f.ToScreen(p, out bool front);
        return front ? s : null;
    }

    /// <summary>A point on the front half of a rotation ring (for scripted drags).</summary>
    private static Vector3 RingPoint(Vector3 axis, float r, Frame f)
    {
        var u = Vector3.Normalize(MathF.Abs(axis.Y) < 0.9f ? Vector3.Cross(axis, Vector3.UnitY) : Vector3.Cross(axis, Vector3.UnitX));
        var v = Vector3.Cross(axis, u);
        var viewDir = Vector3.Normalize(f.Cam.Target - f.Cam.Position);
        // a front-facing point 45° off the ring's own axes, so it can't coincide with another ring's projection
        foreach (var deg in new[] { 45f, 135f, 225f, 315f })
        {
            float a = deg * EulerMath.Deg2Rad;
            var p = (u * MathF.Cos(a) + v * MathF.Sin(a)) * r;
            if (Vector3.Dot(p, viewDir) <= r * 0.05f)
                return p;
        }
        return (u + v) * (r * 0.7071f);
    }

    private Handle HitTest(Frame f, Vector3 o, float len, Quaternion rot, Vector2 m)
    {
        var s0 = f.ToScreen(o, out _);
        const float grab = 9f;
        if (Mode == GizmoMode.Translate || Mode == GizmoMode.Scale)
        {
            if (Vector2.Distance(m, s0) < (Mode == GizmoMode.Scale ? 9f : 7f))
                return Mode == GizmoMode.Scale ? Handle.Uniform : Handle.View;
            if (Mode == GizmoMode.Translate)
                foreach (var pl in new[] { Handle.XY, Handle.YZ, Handle.XZ })
                {
                    var (a, b) = PlaneAxes(pl, rot);
                    var c = f.ToScreen(o + (a + b) * len * 0.32f, out bool fr);
                    if (fr && MathF.Abs(m.X - c.X) < 7 && MathF.Abs(m.Y - c.Y) < 7)
                        return pl;
                }
            Handle best = Handle.None;
            float bd = grab;
            foreach (var ax in new[] { Handle.X, Handle.Y, Handle.Z })
            {
                var e = f.ToScreen(o + AxisVec(ax, rot) * len, out bool fr);
                if (!fr)
                    continue;
                float d = DistSeg(m, s0, e);
                if (d < bd)
                {
                    bd = d;
                    best = ax;
                }
            }
            return best;
        }
        if (Mode == GizmoMode.Rotate)
        {
            Handle best = Handle.None;
            float bd = grab;
            var vd = Vector3.Normalize(f.Cam.Target - f.Cam.Position);
            foreach (var ax in new[] { Handle.X, Handle.Y, Handle.Z })
            {
                // a ring seen edge-on is a line through the centre: not grabbable (it would steal the other rings' clicks)
                if (MathF.Abs(Vector3.Dot(AxisVec(ax, rot), vd)) < 0.12f)
                    continue;
                float d = DistRing(f, o, AxisVec(ax, rot), len, m);
                if (d < bd)
                {
                    bd = d;
                    best = ax;
                }
            }
            if (best != Handle.None)
                return best;
            float rr = ViewRingRadius(f, o, len);
            if (MathF.Abs(Vector2.Distance(m, s0) - rr) < grab)
                return Handle.View;
        }
        return Handle.None;
    }

    private static float ViewRingRadius(Frame f, Vector3 o, float len)
    {
        var right = Vector3.Normalize(Vector3.Cross(f.Cam.Target - f.Cam.Position, f.Cam.Up));
        if (!float.IsFinite(right.X))
            right = Vector3.UnitX;
        var a = f.ToScreen(o, out _);
        var b = f.ToScreen(o + right * len * 1.18f, out _);
        return Vector2.Distance(a, b);
    }

    private static (Vector3, Vector3) PlaneAxes(Handle pl, Quaternion rot) => pl switch
    {
        Handle.XY => (AxisVec(Handle.X, rot), AxisVec(Handle.Y, rot)),
        Handle.YZ => (AxisVec(Handle.Y, rot), AxisVec(Handle.Z, rot)),
        _ => (AxisVec(Handle.X, rot), AxisVec(Handle.Z, rot)),
    };

    // the rest of a multi-selection follows the primary node: same world move, same rotation about the primary's
    // pivot, same scale factor
    private readonly List<(SimObject N, TransformState Before, Vector3 WorldPos, Quaternion WorldRot, Quaternion ParentRot)> _group = new();
    private Vector3 _gDelta;
    private Quaternion _gRot = Quaternion.Identity;
    private Vector3 _gScale = Vector3.One;

    private void Begin(SimObject n, Frame f, Vector3 o, float len, Quaternion rot, Vector2 mouse)
    {
        _drag = _hover;
        _before = TransformState.Of(n.Transform);
        _group.Clear();
        foreach (var x in _s.TopSelection())
            if (!ReferenceEquals(x, n))
                _group.Add((x, TransformState.Of(x.Transform), x.WorldMatrix.Translation, EulerMath.WorldRotation(x),
                            x.Parent != null ? EulerMath.WorldRotation(x.Parent) : Quaternion.Identity));
        _gDelta = Vector3.Zero;
        _gRot = Quaternion.Identity;
        _gScale = Vector3.One;
        _startWorldPos = o;
        _startMouse = mouse;
        _startScale = n.Transform.Scale;
        _startWorldRot = EulerMath.WorldRotation(n);
        _parentRot = n.Parent != null ? EulerMath.WorldRotation(n.Parent) : Quaternion.Identity;
        var ray = f.RayAt(mouse);
        var viewDir = Vector3.Normalize(f.Cam.Target - f.Cam.Position);
        _lastAngle = 0;
        switch (Mode)
        {
            case GizmoMode.Translate:
                if (_drag is Handle.X or Handle.Y or Handle.Z)
                {
                    _axis = AxisVec(_drag, rot);
                    _startT = ClosestOnAxis(ray, o, _axis);
                }
                else
                {
                    _planeN = _drag == Handle.View ? -viewDir : _drag switch
                    {
                        Handle.XY => AxisVec(Handle.Z, rot),
                        Handle.YZ => AxisVec(Handle.X, rot),
                        _ => AxisVec(Handle.Y, rot),
                    };
                    _startHit = RayPlane(ray, o, _planeN) ?? o;
                }
                break;
            case GizmoMode.Rotate:
                _axis = _drag == Handle.View ? -viewDir : AxisVec(_drag, rot);
                _startHit = RayPlane(ray, o, _axis) ?? o + Vector3.UnitX;
                break;
            case GizmoMode.Scale:
                _axis = _drag == Handle.Uniform ? Vector3.Zero : AxisVec(_drag, Quaternion.Identity);
                break;
        }
    }

    private bool Snapping => _s.Settings.SnapByDefault ^ (ImGui.GetIO().KeyCtrl || ImGui.GetIO().KeySuper);
    private bool SnapActive => _snapNow;

    private void Drag(SimObject n, Frame f, Vector2 mouse, float len)
    {
        var ray = f.RayAt(mouse);
        var t = n.Transform;
        _before.ApplyTo(t);
        switch (Mode)
        {
            case GizmoMode.Translate:
                {
                    Vector3 delta;
                    if (_drag is Handle.X or Handle.Y or Handle.Z)
                    {
                        float d = ClosestOnAxis(ray, _startWorldPos, _axis) - _startT;
                        if (SnapActive)
                            d = Snap(d, _s.Settings.SnapMove);
                        delta = _axis * d;
                        _readout = $"{d:+0.###;-0.###;0} m";
                    }
                    else
                    {
                        var hit = RayPlane(ray, _startWorldPos, _planeN);
                        if (hit == null)
                            return;
                        delta = hit.Value - _startHit;
                        if (SnapActive)
                            delta = new Vector3(Snap(delta.X, _s.Settings.SnapMove), Snap(delta.Y, _s.Settings.SnapMove), Snap(delta.Z, _s.Settings.SnapMove));
                        _readout = $"{delta.X:0.##}, {delta.Y:0.##}, {delta.Z:0.##}";
                    }
                    var worldTarget = _startWorldPos + delta;
                    if (_s.Settings.SnapToSurface ^ ImGui.GetIO().KeyShift && _drag is not (Handle.X or Handle.Y or Handle.Z))
                    {
                        // snap to surface: the point under the mouse on whatever is below, ignoring what is being moved
                        var ex = new HashSet<SimObject>(ReferenceEqualityComparer.Instance);
                        foreach (var d in n.Descendants())
                            ex.Add(d);
                        foreach (var g in _group)
                        foreach (var d in g.N.Descendants())
                            ex.Add(d);
                        if (Picking.Pick(_s.World, ray, exclude: ex) is { } sh)
                        {
                            worldTarget = sh.Point;
                            if (SnapActive)
                                worldTarget = new Vector3(Snap(worldTarget.X, _s.Settings.SnapMove), worldTarget.Y, Snap(worldTarget.Z, _s.Settings.SnapMove));
                            delta = worldTarget - _startWorldPos;
                            _readout = $"on {sh.Node.Name}";
                        }
                    }
                    if (n.Parent != null && Matrix4x4.Invert(n.Parent.WorldMatrix, out var inv))
                        t.Position = Vector3.Transform(worldTarget, inv);
                    else
                        t.Position = worldTarget;
                    _gDelta = delta;
                    break;
                }
            case GizmoMode.Rotate:
                {
                    var hit = RayPlane(ray, _startWorldPos, _axis);
                    if (hit == null)
                        return;
                    var a = _startHit - _startWorldPos;
                    var b = hit.Value - _startWorldPos;
                    if (a.LengthSquared() < 1e-12f || b.LengthSquared() < 1e-12f)
                        return;
                    a = Vector3.Normalize(a);
                    b = Vector3.Normalize(b);
                    float ang = MathF.Atan2(Vector3.Dot(Vector3.Cross(a, b), _axis), Vector3.Dot(a, b));
                    // unwrap across ±π so a full turn keeps counting
                    while (ang - _lastAngle > MathF.PI)
                        ang -= 2 * MathF.PI;
                    while (ang - _lastAngle < -MathF.PI)
                        ang += 2 * MathF.PI;
                    _lastAngle = ang;
                    if (SnapActive)
                        ang = Snap(ang, _s.Settings.SnapRotateDeg * EulerMath.Deg2Rad);
                    var delta = Quaternion.CreateFromAxisAngle(_axis, ang);
                    var worldRot = Quaternion.Concatenate(_startWorldRot, delta);
                    var local = Quaternion.Concatenate(worldRot, Quaternion.Inverse(_parentRot));
                    EulerMath.SetLocalRotation(t, local);
                    _gRot = delta;
                    _readout = $"{ang * EulerMath.Rad2Deg:+0.#;-0.#;0}°";
                    break;
                }
            case GizmoMode.Scale:
                {
                    var md = mouse - _startMouse;
                    float k;
                    if (_drag == Handle.Uniform)
                        k = 1f + (md.X - md.Y) / 120f;
                    else
                    {
                        var rot = EulerMath.WorldRotation(n);
                        var ax = AxisVec(_drag, rot);
                        var s0 = f.ToScreen(_startWorldPos, out _);
                        var s1 = f.ToScreen(_startWorldPos + ax * len, out _);
                        var dir = s1 - s0;
                        float l2 = dir.LengthSquared();
                        k = l2 < 1e-3f ? 1f : 1f + Vector2.Dot(md, dir) / l2;
                    }
                    k = MathF.Max(k, 0.001f);
                    var s = _startScale;
                    Vector3 ns = _drag switch
                    {
                        Handle.X => s with { X = s.X * k },
                        Handle.Y => s with { Y = s.Y * k },
                        Handle.Z => s with { Z = s.Z * k },
                        _ => s * k,
                    };
                    if (SnapActive)
                    {
                        float st = _s.Settings.SnapScale;
                        ns = new Vector3(MathF.Max(st, Snap(ns.X, st)), MathF.Max(st, Snap(ns.Y, st)), MathF.Max(st, Snap(ns.Z, st)));
                    }
                    t.Scale = ns;
                    _gScale = new Vector3(s.X != 0 ? ns.X / s.X : 1, s.Y != 0 ? ns.Y / s.Y : 1, s.Z != 0 ? ns.Z / s.Z : 1);
                    _readout = $"×{k:0.###}";
                    break;
                }
        }
        if (_group.Count > 0)
            ApplyGroup();
    }

    private void ApplyGroup()
    {
        foreach (var (x, before, wp, wr, pr) in _group)
        {
            var t = x.Transform;
            before.ApplyTo(t);
            Matrix4x4 inv = Matrix4x4.Identity;
            bool hasInv = x.Parent != null && Matrix4x4.Invert(x.Parent.WorldMatrix, out inv);
            switch (Mode)
            {
                case GizmoMode.Translate:
                    t.Position = hasInv ? Vector3.Transform(wp + _gDelta, inv) : wp + _gDelta;
                    break;
                case GizmoMode.Rotate:
                    {
                        var p = _startWorldPos + Vector3.Transform(wp - _startWorldPos, _gRot);
                        t.Position = hasInv ? Vector3.Transform(p, inv) : p;
                        EulerMath.SetLocalRotation(t, Quaternion.Concatenate(Quaternion.Concatenate(wr, _gRot), Quaternion.Inverse(pr)));
                        break;
                    }
                case GizmoMode.Scale:
                    t.Scale = before.Scale * _gScale;
                    break;
            }
        }
    }

    private void End(SimObject n)
    {
        var after = TransformState.Of(n.Transform);
        var label = Mode switch
        {
            GizmoMode.Rotate => "Rotate",
            GizmoMode.Scale => "Scale",
            _ => "Move"
        };
        if (ReferenceEquals(n, UndoHandledElsewhere))
        {
            _group.Clear();
            _drag = Handle.None;
            _readout = "";
            return;
        }
        if (after != _before && _group.Count == 0)
            _s.Undo.Push(new TransformCommand(n, _before, after, label), execute: false);
        else if (after != _before)
        {
            var cmds = new List<IEditorCommand> { new TransformCommand(n, _before, after, label) };
            foreach (var (x, before, _, _, _) in _group)
                cmds.Add(new TransformCommand(x, before, TransformState.Of(x.Transform), label));
            _s.Undo.Push(new CompositeCommand($"{label} {cmds.Count} nodes", cmds), execute: false);
        }
        _group.Clear();
        _drag = Handle.None;
        _readout = "";
        _s.SaveStateSoon();
    }

    /// <summary>Abort a drag (Escape): restore the transform.</summary>
    public void Cancel(SimObject? n)
    {
        if (_drag == Handle.None || n == null)
            return;
        _before.ApplyTo(n.Transform);
        foreach (var g in _group)
            g.Before.ApplyTo(g.N.Transform);
        _group.Clear();
        _drag = Handle.None;
    }

    // ── drawing ──────────────────────────────────────────────────────────────

    private void Draw(Frame f, Vector3 o, float len, Quaternion rot)
    {
        var dl = ImGui.GetWindowDrawList();
        var s0 = f.ToScreen(o, out _);
        uint Col(Handle h, Vector4 c) => EditorTheme.U32(h == _drag || (_drag == Handle.None && h == _hover) ? new Vector4(1f, 0.92f, 0.35f, 1f) : c);
        var cols = new[] { (Handle.X, EditorTheme.AxisX), (Handle.Y, EditorTheme.AxisY), (Handle.Z, EditorTheme.AxisZ) };
        switch (Mode)
        {
            case GizmoMode.Translate:
                {
                    foreach (var (h, c) in cols)
                    {
                        var ax = AxisVec(h, rot);
                        var e = f.ToScreen(o + ax * len, out bool fr);
                        if (!fr)
                            continue;
                        if (_drag != Handle.None && _drag != h && !IsPlaneOf(_drag, h))
                            continue;
                        dl.AddLine(s0, e, Col(h, c), 3f);
                        Arrowhead(dl, s0, e, Col(h, c));
                    }
                    if (_drag == Handle.None)
                        foreach (var (pl, c) in new[] { (Handle.XY, EditorTheme.AxisZ), (Handle.YZ, EditorTheme.AxisX), (Handle.XZ, EditorTheme.AxisY) })
                        {
                            var (a, b) = PlaneAxes(pl, rot);
                            var p0 = f.ToScreen(o + (a * 0.22f + b * 0.22f) * len, out _);
                            var p1 = f.ToScreen(o + (a * 0.42f + b * 0.22f) * len, out _);
                            var p2 = f.ToScreen(o + (a * 0.42f + b * 0.42f) * len, out _);
                            var p3 = f.ToScreen(o + (a * 0.22f + b * 0.42f) * len, out _);
                            var cc = pl == _hover ? new Vector4(1f, 0.92f, 0.35f, 0.8f) : EditorTheme.WithAlpha(c, 0.45f);
                            dl.AddQuadFilled(p0, p1, p2, p3, EditorTheme.U32(cc));
                        }
                    dl.AddCircleFilled(s0, 5f, Col(Handle.View, new Vector4(0.95f, 0.95f, 0.95f, 0.9f)));
                    break;
                }
            case GizmoMode.Rotate:
                {
                    var vdir = Vector3.Normalize(f.Cam.Target - f.Cam.Position);
                    foreach (var (h, c) in cols)
                    {
                        if (_drag != Handle.None && _drag != h)
                            continue;
                        var ax = AxisVec(h, rot);
                        bool edgeOn = MathF.Abs(Vector3.Dot(ax, vdir)) < 0.12f;
                        Ring(dl, f, o, ax, len, edgeOn ? EditorTheme.U32(EditorTheme.WithAlpha(c, 0.25f)) : Col(h, c), h == _drag || h == _hover ? 3.5f : edgeOn ? 1.2f : 2.2f);
                    }
                    if (_drag is Handle.None or Handle.View)
                        dl.AddCircle(s0, ViewRingRadius(f, o, len), Col(Handle.View, new Vector4(0.85f, 0.85f, 0.9f, 0.7f)), 64, 1.8f);
                    break;
                }
            case GizmoMode.Scale:
                {
                    var lrot = EulerMath.WorldRotation(_s.Selected!);
                    foreach (var (h, c) in cols)
                    {
                        var ax = AxisVec(h, lrot);
                        var e = f.ToScreen(o + ax * len, out bool fr);
                        if (!fr)
                            continue;
                        dl.AddLine(s0, e, Col(h, c), 3f);
                        dl.AddRectFilled(e - new Vector2(5, 5), e + new Vector2(5, 5), Col(h, c));
                    }
                    dl.AddRectFilled(s0 - new Vector2(6, 6), s0 + new Vector2(6, 6), Col(Handle.Uniform, new Vector4(0.95f, 0.95f, 0.95f, 0.9f)));
                    break;
                }
        }
        if (_drag != Handle.None && _readout.Length > 0)
        {
            var tp = ImGui.GetIO().MousePos + new Vector2(16, 14);
            var sz = ImGui.CalcTextSize(_readout);
            dl.AddRectFilled(tp - new Vector2(4, 2), tp + sz + new Vector2(4, 2), EditorTheme.U32(new Vector4(0.05f, 0.06f, 0.07f, 0.85f)), 3);
            dl.AddText(tp, EditorTheme.U32(EditorTheme.Text), _readout);
        }
    }

    private static bool IsPlaneOf(Handle plane, Handle axis) => plane switch
    {
        Handle.XY => axis is Handle.X or Handle.Y,
        Handle.YZ => axis is Handle.Y or Handle.Z,
        Handle.XZ => axis is Handle.X or Handle.Z,
        Handle.View => false,
        _ => false,
    };

    private static void Arrowhead(ImDrawListPtr dl, Vector2 a, Vector2 b, uint col)
    {
        var d = b - a;
        float l = d.Length();
        if (l < 1e-3f)
            return;
        d /= l;
        var n = new Vector2(-d.Y, d.X);
        var tip = b + d * 10f;
        dl.AddTriangleFilled(tip, b + n * 5f, b - n * 5f, col);
    }

    private static void Ring(ImDrawListPtr dl, Frame f, Vector3 o, Vector3 axis, float r, uint col, float thick)
    {
        var u = Vector3.Normalize(MathF.Abs(axis.Y) < 0.9f ? Vector3.Cross(axis, Vector3.UnitY) : Vector3.Cross(axis, Vector3.UnitX));
        var v = Vector3.Cross(axis, u);
        var viewDir = Vector3.Normalize(f.Cam.Target - f.Cam.Position);
        const int N = 64;
        Vector2? prev = null;
        for (int i = 0; i <= N; i++)
        {
            float a = i * 2 * MathF.PI / N;
            var p = o + (u * MathF.Cos(a) + v * MathF.Sin(a)) * r;
            var s = f.ToScreen(p, out bool fr);
            // the far half of a ring is drawn faint (behind the object)
            bool back = Vector3.Dot(p - o, viewDir) > r * 0.05f;
            if (fr && prev != null)
                dl.AddLine(prev.Value, s, back ? (col & 0x00FFFFFF) | 0x50000000 : col, back ? 1.2f : thick);
            prev = fr ? s : null;
        }
    }

    private static float DistRing(Frame f, Vector3 o, Vector3 axis, float r, Vector2 m)
    {
        var u = Vector3.Normalize(MathF.Abs(axis.Y) < 0.9f ? Vector3.Cross(axis, Vector3.UnitY) : Vector3.Cross(axis, Vector3.UnitX));
        var v = Vector3.Cross(axis, u);
        var viewDir = Vector3.Normalize(f.Cam.Target - f.Cam.Position);
        float best = float.MaxValue;
        Vector2? prev = null;
        for (int i = 0; i <= 48; i++)
        {
            float a = i * 2 * MathF.PI / 48;
            var p = o + (u * MathF.Cos(a) + v * MathF.Sin(a)) * r;
            var s = f.ToScreen(p, out bool fr);
            bool back = Vector3.Dot(p - o, viewDir) > r * 0.05f;
            if (fr && prev != null && !back)
                best = MathF.Min(best, DistSeg(m, prev.Value, s));
            prev = fr ? s : null;
        }
        return best;
    }

    // ── maths ────────────────────────────────────────────────────────────────

    private static float DistSeg(Vector2 p, Vector2 a, Vector2 b)
    {
        var ab = b - a;
        float l2 = Vector2.Dot(ab, ab);
        if (l2 < 1e-6f)
            return Vector2.Distance(p, a);
        float t = Math.Clamp(Vector2.Dot(p - a, ab) / l2, 0f, 1f);
        return Vector2.Distance(p, a + ab * t);
    }

    /// <summary>Parameter along the axis line (o + axis·t) of the point closest to the ray.</summary>
    private static float ClosestOnAxis(Ray ray, Vector3 o, Vector3 axis)
    {
        var w0 = o - ray.Origin;
        float a = Vector3.Dot(axis, axis), b = Vector3.Dot(axis, ray.Direction), c = Vector3.Dot(ray.Direction, ray.Direction);
        float d = Vector3.Dot(axis, w0), e = Vector3.Dot(ray.Direction, w0);
        float den = a * c - b * b;
        if (MathF.Abs(den) < 1e-8f)
            return 0;
        return (b * e - c * d) / den;
    }

    private static Vector3? RayPlane(Ray ray, Vector3 p, Vector3 n)
    {
        float den = Vector3.Dot(n, ray.Direction);
        if (MathF.Abs(den) < 1e-6f)
            return null;
        float t = Vector3.Dot(p - ray.Origin, n) / den;
        if (t < 0)
            return null;
        return ray.At(t);
    }

    private static float Snap(float v, float step) => step <= 0 ? v : MathF.Round(v / step) * step;
}
