using System.Numerics;
using ImGuiNET;
using T3 = BdvEngine.Three;

namespace BdvEngine.Editor;

/// <summary>The bridge in the viewport: the selection outline (the editor's mask outline over the page's own projection), the
/// gizmo seen through the page's camera (proxy nodes carry the three object's transform), labels and boxes, and a redraw of the
/// page's last frame while the game is paused (an edit shows at once).</summary>
internal sealed partial class ThreeBridge
{
    /// <summary>Clip space of the page canvas <paramref name="rect"/> (CSS px) → clip space of the whole viewport picture
    /// (<paramref name="logical"/> px). Depth is flattened to the middle (the mask has no depth test; any backend's clip range holds it).</summary>
    public static Matrix4x4 PageClip(RectF rect, (int X, int Y) logical)
    {
        float W = Math.Max(1, logical.X), H = Math.Max(1, logical.Y);
        float sx = rect.W / W, ox = (2 * rect.X + rect.W) / W - 1;
        float sy = rect.H / H, oy = 1 - (2 * rect.Y + rect.H) / H;
        return new Matrix4x4(sx, 0, 0, 0, 0, sy, 0, 0, 0, 0, 0, 0, ox, oy, 0.5f, 1);
    }

    /// <summary>The page point (CSS px) a world point projects to through a three camera seen in <paramref name="rect"/>.</summary>
    public static Vector2? Project(Vector3 world, T3.Camera cam, RectF rect)
    {
        var vp = ToNumerics(cam.matrixWorldInverse) * ToNumerics(cam.projectionMatrix);
        var c = Vector4.Transform(new Vector4(world, 1), vp);
        if (c.W <= 1e-5f)
            return null;
        return new Vector2(rect.X + (c.X / c.W * 0.5f + 0.5f) * rect.W, rect.Y + (0.5f - c.Y / c.W * 0.5f) * rect.H);
    }

    // ═════════════════════════════════════════════════════════════════════
    //  outline (EditorViewport.DrawOverlays, the viewport framebuffer bound)
    // ═════════════════════════════════════════════════════════════════════

    internal void DrawOutline(EditorOverlays ov, uint fbo, int fbw, int fbh, (int X, int Y) logical)
    {
        if (!Active || !S.Settings.ShowOutline || Selected is not { } sel || !IsShown(sel))
            return;
        if (ViewOf(sel) is not { } view)
            return;
        var items = _outlineItems;
        items.Clear();
        CollectOutline(sel, items);
        if (items.Count == 0)
            return;
        var vp = ToNumerics(view.Cam.matrixWorldInverse) * ToNumerics(view.Cam.projectionMatrix) * PageClip(view.Rect, logical);
        try
        {
            ov.DrawOutlineItems(items, vp, fbw, fbh, fbo, EditorTheme.Selection, 2.2f * fbw / Math.Max(1f, logical.X));
        }
        catch (Exception e) { Console.Error.WriteLine($"[editor] three outline: {e.Message}"); }
    }

    private readonly List<(Mesh, Matrix4x4)> _outlineItems = new();

    private void CollectOutline(T3.Object3D root, List<(Mesh, Matrix4x4)> items)
    {
        int budget = 1500;
        foreach (var o in Descendants(root, 20_000))
        {
            if (budget <= 0)
                break;
            if (!o.visible)
                continue;
            if (!ReferenceEquals(o, root) && !IsShown(o))
                continue;
            switch (o)
            {
                case T3.InstancedMesh im:
                    {
                        var mesh = MaskMesh(im.geometry);
                        if (mesh == null)
                            break;
                        var world = ToNumerics(im.matrixWorld);
                        var m = new T3.Matrix4();
                        if (ReferenceEquals(o, root) && Instance >= 0 && Instance < im.count)
                        {
                            im.getMatrixAt(Instance, m);
                            items.Add((mesh, ToNumerics(m) * world));
                            budget--;
                        }
                        else
                        for (int i = 0; i < im.count && i < 1024 && budget > 0; i++)
                        {
                            im.getMatrixAt(i, m);
                            items.Add((mesh, ToNumerics(m) * world));
                            budget--;
                        }
                        break;
                    }
                case T3.SkinnedMesh sk:
                    {
                        var mesh = SkinnedMask(sk);
                        if (mesh != null)
                        {
                            items.Add((mesh, ToNumerics(sk.matrixWorld)));
                            budget--;
                        }
                        break;
                    }
                case T3.Mesh me:
                    {
                        var mesh = MaskMesh(me.geometry);
                        if (mesh != null)
                        {
                            items.Add((mesh, ToNumerics(me.matrixWorld)));
                            budget--;
                        }
                        break;
                    }
            }
        }
    }

    // ── position-only engine meshes of three geometries (the mask pass), cached by geometry and rebuilt when it changes ──
    private readonly Dictionary<T3.BufferGeometry, (long Stamp, Mesh Mesh, long Used)> _masks = new(ReferenceEqualityComparer.Instance);
    private long _maskUse;
    private Mesh? _skinMask;
    private T3.SkinnedMesh? _skinFor;

    private static long GeoStamp(T3.BufferGeometry g)
    {
        var p = g.getAttribute("position");
        if (p == null)
            return 0;
        return ((long)p.version * 1_000_003L + p.count) * 31 + (g.index?.version ?? -1) * 7 + (g.index?.count ?? 0) + g.drawRange.start * 13 + (long)Math.Min(1e9, g.drawRange.count);
    }

    private Mesh? MaskMesh(T3.BufferGeometry? g)
    {
        if (g == null)
            return null;
        long stamp = GeoStamp(g);
        if (stamp == 0)
            return null;
        if (_masks.TryGetValue(g, out var e) && e.Stamp == stamp)
        {
            _masks[g] = (e.Stamp, e.Mesh, ++_maskUse);
            return e.Mesh;
        }
        if (e.Mesh != null)
            e.Mesh.Dispose();
        var mesh = BuildMask(g, null);
        if (mesh == null)
        {
            _masks.Remove(g);
            return null;
        }
        _masks[g] = (stamp, mesh, ++_maskUse);
        if (_masks.Count > 96)
            foreach (var old in _masks.OrderBy(kv => kv.Value.Used).Take(_masks.Count - 64).ToList())
            {
                old.Value.Mesh.Dispose();
                _masks.Remove(old.Key);
            }
        return mesh;
    }

    /// <summary>A skinned mesh's mask in its current pose (CPU-skinned through three's <c>getVertexPosition</c>), rebuilt each frame.</summary>
    private Mesh? SkinnedMask(T3.SkinnedMesh sk)
    {
        _skinMask?.Dispose();
        _skinMask = null;
        _skinFor = sk;
        var pos = sk.geometry.getAttribute("position");
        if (pos == null || pos.count > 80_000)
            return MaskMesh(sk.geometry);
        _skinMask = BuildMask(sk.geometry, sk);
        return _skinMask;
    }

    private static Mesh? BuildMask(T3.BufferGeometry g, T3.Mesh? skinned)
    {
        var pos = g.getAttribute("position");
        if (pos == null || pos.count == 0 || pos.itemSize < 2)
            return null;
        int vcount = pos.count;
        var verts = new float[vcount * Mesh.FloatsPerVertex];
        var v = new T3.Vector3();
        for (int i = 0; i < vcount; i++)
        {
            if (skinned != null)
                skinned.getVertexPosition(i, v);
            else
                v.set(pos.getX(i), pos.getY(i), pos.itemSize > 2 ? pos.getZ(i) : 0);
            int k = i * Mesh.FloatsPerVertex;
            verts[k] = (float)v.x;
            verts[k + 1] = (float)v.y;
            verts[k + 2] = (float)v.z;
        }
        int start = Math.Max(0, g.drawRange.start);
        if (g.index is { } idx)
        {
            int end = (int)Math.Min(idx.count, double.IsFinite(g.drawRange.count) ? start + g.drawRange.count : idx.count);
            int n = Math.Max(0, (end - start) / 3 * 3);
            var ind = new uint[n];
            for (int i = 0; i < n; i++)
            {
                var x = (uint)idx.getX(start + i);
                ind[i] = x < vcount ? x : 0;
            }
            return n == 0 ? null : new Mesh(verts, ind);
        }
        else
        {
            int end = (int)Math.Min(vcount, double.IsFinite(g.drawRange.count) ? start + g.drawRange.count : vcount);
            int n = Math.Max(0, (end - start) / 3 * 3);
            if (n == 0)
                return null;
            var ind = new uint[n];
            for (int i = 0; i < n; i++)
                ind[i] = (uint)(start + i);
            return new Mesh(verts, ind);
        }
    }

    /// <summary>Release GPU meshes (the shell is going away).</summary>
    internal void Dispose()
    {
        foreach (var e in _masks.Values)
            e.Mesh.Dispose();
        _masks.Clear();
        _skinMask?.Dispose();
        _skinMask = null;
        if (ReferenceEquals(Current, this))
        {
            Current = null;
            T3.ThreeEditorHooks.Enabled = false;
            T3.ThreeEditorHooks.Clear();
        }
    }

    // ═════════════════════════════════════════════════════════════════════
    //  the viewport overlay: label, box for things without triangles, hover box from the Scene panel
    // ═════════════════════════════════════════════════════════════════════

    /// <summary>An object the Scene panel's mouse is over (its box is drawn this frame).</summary>
    internal T3.Object3D? Hovered;

    private void DrawScreenOverlay(ImDrawListPtr dl, RectF image)
    {
        if (!Active)
            return;
        if (Hovered is { } hv && !ReferenceEquals(hv, Selected))
            DrawBox(dl, image, hv, EditorTheme.WithAlpha(EditorTheme.Selection, 0.55f), label: true);
        Hovered = null;
        if (Selected is not { } sel || SceneOf(sel) == null)
            return;
        bool hasTriangles = false;
        foreach (var o in Descendants(sel, 2000))
        if (o is T3.Mesh)
        {
            hasTriangles = true;
            break;
        }
        DrawBox(dl, image, sel, EditorTheme.Selection, label: true, boxToo: !hasTriangles || !S.Settings.ShowOutline);
    }

    // a selection's world box: recomputed 4× a second at most (a whole scene's box walks every object and geometry)
    private readonly Dictionary<T3.Object3D, (T3.Box3 Box, double At)> _boxes = new(ReferenceEqualityComparer.Instance);

    private T3.Box3 BoxOf(T3.Object3D o)
    {
        if (_boxes.TryGetValue(o, out var e) && Now - e.At < 0.25)
            return e.Box;
        if (_boxes.Count > 8)
            _boxes.Clear();
        var box = e.Box ?? new T3.Box3();
        try
        {
            box.setFromObject(o, false);
        }
        catch { box.makeEmpty(); }
        _boxes[o] = (box, Now);
        return box;
    }

    private void DrawBox(ImDrawListPtr dl, RectF image, T3.Object3D o, Vector4 color, bool label, bool boxToo = true)
    {
        if (ViewOf(o) is not { } view)
            return;
        var (cam, rect) = view;
        var box = BoxOf(o);
        var origin = image.Min;
        uint col = EditorTheme.U32(color);
        Vector2? top = null;
        if (box.isEmpty())
        {
            // a light, a camera, an empty group: a marker at its position
            var p = o.getWorldPosition(new T3.Vector3());
            if (Project(new Vector3((float)p.x, (float)p.y, (float)p.z), cam, rect) is not { } s)
                return;
            var c = origin + s;
            if (boxToo)
            {
                dl.AddQuad(c + new Vector2(0, -7), c + new Vector2(7, 0), c + new Vector2(0, 7), c + new Vector2(-7, 0), col, 2f);
            }
            top = c - new Vector2(0, 10);
        }
        else
        {
            var mn = box.min;
            var mx = box.max;
            var corners = new Vector3[8];
            for (int i = 0; i < 8; i++)
                corners[i] = new Vector3((float)((i & 1) == 0 ? mn.x : mx.x), (float)((i & 2) == 0 ? mn.y : mx.y), (float)((i & 4) == 0 ? mn.z : mx.z));
            var pts = new Vector2?[8];
            for (int i = 0; i < 8; i++)
                pts[i] = Project(corners[i], cam, rect) is { } s ? origin + s : null;
            if (boxToo)
            {
                int[] edges = { 0, 1, 1, 3, 3, 2, 2, 0, 4, 5, 5, 7, 7, 6, 6, 4, 0, 4, 1, 5, 2, 6, 3, 7 };
                for (int i = 0; i < edges.Length; i += 2)
                    if (pts[edges[i]] is { } a && pts[edges[i + 1]] is { } b)
                        dl.AddLine(a, b, col, 1.5f);
            }
            foreach (var p in pts)
            if (p is { } q && (top == null || q.Y < top.Value.Y))
                top = q;
        }
        if (!label || top is not { } t)
            return;
        var text = (string.IsNullOrWhiteSpace(o.name) ? o.type : o.name) + (ReferenceEquals(o, Selected) && Instance >= 0 ? $" [{Instance}]" : "");
        var sz = ImGui.CalcTextSize(text);
        var at = new Vector2(t.X - sz.X * 0.5f, t.Y - sz.Y - 8);
        at = Vector2.Clamp(at, image.Min + new Vector2(4, 4), image.Max - sz - new Vector2(4, 4));
        dl.AddRectFilled(at - new Vector2(5, 2), at + sz + new Vector2(5, 2), EditorTheme.U32(new Vector4(0.06f, 0.07f, 0.09f, 0.8f)), 3);
        dl.AddText(at, col, text);
    }

    // ═════════════════════════════════════════════════════════════════════
    //  gizmo: the editor's gizmo on proxy nodes that carry the three object's transform, seen through the page's camera
    // ═════════════════════════════════════════════════════════════════════

    private readonly SimObject _proxyParent = new(-1, "three-gizmo-parent"), _proxy = new(-2, "three-gizmo");
    private readonly Camera _gizmoCam = new();
    private ThreeXform _dragBefore;
    private bool _wasDragging, _proxyLinked;

    /// <summary>One frame of the gizmo for the selection (replaces <c>Gizmo.Update</c> while a web page runs). True when the
    /// gizmo owns the mouse.</summary>
    internal bool UpdateGizmo(Gizmo g, RectF image, bool hovered, bool editorInput)
    {
        var sel = Selected;
        if (sel == null || g.Mode == GizmoMode.None || ViewOf(sel) is not { } view)
        {
            _wasDragging = false;
            return false;
        }
        var (cam, rect) = view;
        EngineCamera(cam, _gizmoCam);
        if (!_proxyLinked)
        {
            _proxyParent.AddChild(_proxy);
            _proxy.Transform.UseOrientation = true;
            _proxyParent.Transform.UseOrientation = true;
            _proxyLinked = true;
        }
        if (!g.Dragging)
            SyncProxy(sel);
        if (!_wasDragging)
            _dragBefore = ThreeXform.Of(sel, Instance);
        g.UndoHandledElsewhere = _proxy;
        bool busy = g.Update(_proxy, _gizmoCam, image.Min + rect.Min, (int)rect.W, (int)rect.H, hovered && rect.Contains(ImGui.GetIO().MousePos - image.Min), editorInput);
        _proxyParent.RebakeMatrices();
        if (g.Dragging)
        {
            WriteBack(sel);
            RedrawIfPaused();
        }
        if (_wasDragging && !g.Dragging)
        {
            WriteBack(sel);
            var after = ThreeXform.Of(sel, Instance);
            if (!after.Same(_dragBefore))
            {
                var label = g.Mode switch
                {
                    GizmoMode.Rotate => "Rotate",
                    GizmoMode.Scale => "Scale",
                    _ => "Move"
                };
                S.Undo.Push(new ThreeXformCommand(this, sel, Instance, _dragBefore, after, $"{label} {Segment(sel)}"), execute: false);
                _inspector.Edits.NoteOriginal(sel, Instance >= 0 ? $"instance[{Instance}]" : "transform", _dragBefore);
            }
            RedrawIfPaused();
        }
        _wasDragging = g.Dragging;
        return busy;
    }

    /// <summary>For scripted drags (<c>/editor/three/gizmo</c>): the proxy, its camera and the canvas rectangle, synced to the selection.</summary>
    internal (SimObject Proxy, Camera Cam, RectF Rect)? GizmoFrame()
    {
        if (Selected is not { } sel || ViewOf(sel) is not { } view)
            return null;
        EngineCamera(view.Cam, _gizmoCam);
        if (!_proxyLinked)
        {
            _proxyParent.AddChild(_proxy);
            _proxy.Transform.UseOrientation = true;
            _proxyParent.Transform.UseOrientation = true;
            _proxyLinked = true;
        }
        SyncProxy(sel);
        return (_proxy, _gizmoCam, view.Rect);
    }

    internal void ProxyMoved(T3.Object3D sel)
    {
        _proxyParent.RebakeMatrices();
        WriteBack(sel);
    }

    private void SyncProxy(T3.Object3D sel)
    {
        Matrix4x4 parentWorld, local;
        if (sel is T3.InstancedMesh im && Instance >= 0 && Instance < im.count)
        {
            parentWorld = ToNumerics(im.matrixWorld);
            var m = new T3.Matrix4();
            im.getMatrixAt(Instance, m);
            local = ToNumerics(m);
        }
        else
        {
            if (sel.parent != null)
                sel.parent.updateWorldMatrix(true, false);
            parentWorld = sel.parent != null ? ToNumerics(sel.parent.matrixWorld) : Matrix4x4.Identity;
            local = Matrix4x4.CreateScale((float)sel.scale.x, (float)sel.scale.y, (float)sel.scale.z)
                  * Matrix4x4.CreateFromQuaternion(new Quaternion((float)sel.quaternion.x, (float)sel.quaternion.y, (float)sel.quaternion.z, (float)sel.quaternion.w))
                  * Matrix4x4.CreateTranslation((float)sel.position.x, (float)sel.position.y, (float)sel.position.z);
        }
        SetTrs(_proxyParent.Transform, parentWorld);
        SetTrs(_proxy.Transform, local);
        _proxyParent.RebakeMatrices();
    }

    private static void SetTrs(Transform t, Matrix4x4 m)
    {
        if (!Matrix4x4.Decompose(m, out var s, out var q, out var p))
        {
            s = Vector3.One;
            q = Quaternion.Identity;
            p = m.Translation;
        }
        t.Position = p;
        t.Scale = s;
        t.UseOrientation = true;
        t.Orientation = q;
    }

    /// <summary>The proxy's local transform → the three object (or the picked instance's matrix).</summary>
    private void WriteBack(T3.Object3D sel)
    {
        var t = _proxy.Transform;
        var q = EulerMath.LocalRotation(t);
        if (sel is T3.InstancedMesh im && Instance >= 0 && Instance < im.count)
        {
            var m = new T3.Matrix4().compose(new T3.Vector3(t.Position.X, t.Position.Y, t.Position.Z), new T3.Quaternion(q.X, q.Y, q.Z, q.W), new T3.Vector3(t.Scale.X, t.Scale.Y, t.Scale.Z));
            im.setMatrixAt(Instance, m);
            im.instanceMatrix.needsUpdate = true;
            im.boundingBox = null;
            im.boundingSphere = null;
            return;
        }
        sel.position.set(t.Position.X, t.Position.Y, t.Position.Z);
        sel.quaternion.set(q.X, q.Y, q.Z, q.W);
        sel.scale.set(t.Scale.X, t.Scale.Y, t.Scale.Z);
        Touched(sel);
    }

    /// <summary>After an edit of an object's transform: its matrices now (a paused page renders nothing).</summary>
    internal static void Touched(T3.Object3D o)
    {
        if (!o.matrixAutoUpdate)
            o.updateMatrix();
        o.updateMatrixWorld(true);
    }

    // ═════════════════════════════════════════════════════════════════════
    //  edits while paused
    // ═════════════════════════════════════════════════════════════════════

    private bool _pausedHintShown;

    /// <summary>After an edit: a paused page renders nothing, so its picture shows the change on the next frame (▶ or F10 step).
    /// The outline and the gizmo follow at once. (Re-rendering a paused page is not safe in general: a zero-length frame makes
    /// games divide by a zero time step, and replaying its render calls skips what it does between them — post-processing
    /// ping-pong — and can sample and draw one texture at once.)</summary>
    internal void RedrawIfPaused()
    {
        if (S.Playing || _pausedHintShown)
            return;
        _pausedHintShown = true;
        S.Notify("Paused: the game's picture shows edits on its next frame (F10 steps one); the outline already follows");
    }
}

/// <summary>A three object's local transform (or an instance's matrix), for undo.</summary>
internal readonly record struct ThreeXform(double[] P, double[] Q, double[] S, double[]? Matrix)
{
    public static ThreeXform Of(T3.Object3D o, int instance)
    {
        if (o is T3.InstancedMesh im && instance >= 0 && instance < im.count)
        {
            var m = new T3.Matrix4();
            im.getMatrixAt(instance, m);
            return new ThreeXform(Array.Empty<double>(), Array.Empty<double>(), Array.Empty<double>(), (double[])m.elements.Clone());
        }
        return new ThreeXform(new[] { o.position.x, o.position.y, o.position.z }, new[] { o.quaternion.x, o.quaternion.y, o.quaternion.z, o.quaternion.w },
                              new[] { o.scale.x, o.scale.y, o.scale.z }, null);
    }

    public void ApplyTo(T3.Object3D o, int instance)
    {
        if (Matrix != null && o is T3.InstancedMesh im && instance >= 0 && instance < im.count)
        {
            var m = new T3.Matrix4();
            Array.Copy(Matrix, m.elements, 16);
            im.setMatrixAt(instance, m);
            im.instanceMatrix.needsUpdate = true;
            im.boundingBox = null;
            im.boundingSphere = null;
            return;
        }
        if (P.Length < 3)
            return;
        o.position.set(P[0], P[1], P[2]);
        o.quaternion.set(Q[0], Q[1], Q[2], Q[3]);
        o.scale.set(S[0], S[1], S[2]);
        ThreeBridge.Touched(o);
    }

    public bool Same(ThreeXform b)
    {
        static bool Eq(double[]? x, double[]? y) => x == null || y == null ? x == y : x.Length == y.Length && x.Zip(y).All(t => Math.Abs(t.First - t.Second) < 1e-9);
        return Eq(P, b.P) && Eq(Q, b.Q) && Eq(S, b.S) && Eq(Matrix, b.Matrix);
    }
}

/// <summary>Undo of a gizmo drag on a three object.</summary>
internal sealed class ThreeXformCommand : IEditorCommand
{
    private readonly ThreeBridge _b;
    private readonly T3.Object3D _o;
    private readonly int _instance;
    private readonly ThreeXform _before, _after;
    public string Label
    {
        get;
    }
    public ThreeXformCommand(ThreeBridge b, T3.Object3D o, int instance, ThreeXform before, ThreeXform after, string label)
    {
        _b = b;
        _o = o;
        _instance = instance;
        _before = before;
        _after = after;
        Label = label;
    }
    public void Do()
    {
        _after.ApplyTo(_o, _instance);
        _b.RedrawIfPaused();
    }
    public void Undo()
    {
        _before.ApplyTo(_o, _instance);
        _b.RedrawIfPaused();
    }
}
