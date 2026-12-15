using System.Numerics;
using System.Text.Json.Nodes;
using ImGuiNET;
using T3 = BdvEngine.Three;

namespace BdvEngine.Editor;

/// <summary>A three.js scene the page renders (Scene panel row): its root, the cameras it is rendered through and where.</summary>
internal sealed class ThreeSceneEntry
{
    public T3.Object3D Root = null!;
    public readonly List<T3.Camera> Cameras = new();
    /// <summary>Where it was drawn this frame: "screen" (the window canvas / the renderer's canvas) or render targets ("RT 1024×1024").</summary>
    public readonly List<string> Targets = new();
    public T3.WebGLRenderer Renderer = null!;
    /// <summary>Rendered to the renderer's drawing buffer (its canvas), not only into targets.</summary>
    public bool ToScreen;
    /// <summary>A post-processing quad (an ortho −1..1 camera over a one-mesh scene): not pickable, listed last.</summary>
    public bool IsPass;
    public string Label = "";
    public int Order;
    public double LastSeen;
}

/// <summary>
/// The three.js bridge (docs/EDITOR.md "Web games"): a web page compiled by tsnet draws with three.js objects the engine's node
/// tree never sees (the page is one <c>WindowCopy</c> node). While the editor shows a web page, the bridge lists the scenes the
/// page renders (<see cref="T3.ThreeEditorHooks"/>), picks through the page's own render camera (three's Raycaster: meshes,
/// instanced and skinned meshes, sprites, points, lines; visibility and camera layers respected), outlines the selection,
/// moves it with the editor's gizmo seen through that camera, and inspects / edits three objects in the Inspector
/// (ThreeInspector.cs: live, undoable, Reset, Copy as code). "Created at <c>src/…ts:line</c>" comes from
/// <see cref="CreationSites.TrackObject"/>. The selection is <see cref="EditorShell.InspectedObject"/> (an <c>Object3D</c>),
/// so Back / Forward work as for any object. Costs nothing when the editor is closed (the render hook is a static bool).
/// </summary>
internal sealed partial class ThreeBridge
{
    public static ThreeBridge? Current
    {
        get; private set;
    }
    private readonly EditorShell S;

    /// <summary>A web page runs in this editor (the bridge's panels replace the engine node views).</summary>
    public bool Active
    {
        get; private set;
    }

    public ThreeBridge(EditorShell s)
    {
        S = s;
        Current = this;
        Active = BdvEngine.Web.WebApp.IsRunning && !s.NoProject;
        if (!Active)
            return;
        T3.ThreeEditorHooks.Enabled = true;
        _inspector = new ThreeInspector(s, this);
        _panel = new ThreeScenePanel(s, this);
        s.Viewport.Overlays.Add(DrawScreenOverlay);
        RegisterApi();
        RestoreState();
    }

    internal readonly ThreeInspector _inspector = null!;
    internal readonly ThreeScenePanel _panel = null!;

    /// <summary>The selected three object (the inspected object when it is one).</summary>
    public T3.Object3D? Selected => S.InspectedObject as T3.Object3D;
    /// <summary>The picked instance of a selected <c>InstancedMesh</c> (−1: the whole mesh).</summary>
    public int Instance = -1;

    // ═════════════════════════════════════════════════════════════════════
    //  scenes the page renders
    // ═════════════════════════════════════════════════════════════════════

    private readonly List<ThreeSceneEntry> _scenes = new();
    private int _scenesFrame = int.MinValue, _order;
    private static readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
    private static double Now => _clock.Elapsed.TotalSeconds;

    /// <summary>The scenes of the latest rendered frame (plus those seen in the last 3 s), in the order first seen.</summary>
    public List<ThreeSceneEntry> Scenes()
    {
        var calls = T3.ThreeEditorHooks.Calls;
        int f = T3.ThreeEditorHooks.Frame;
        if (f == _scenesFrame)
            return _scenes;
        _scenesFrame = f;
        double now = Now;
        foreach (var e in _scenes)
        {
            e.Cameras.Clear();
            e.Targets.Clear();
            e.ToScreen = false;
        }
        foreach (var c in calls)
        {
            var e = _scenes.FirstOrDefault(x => ReferenceEquals(x.Root, c.Scene));
            if (e == null)
            {
                e = new ThreeSceneEntry { Root = c.Scene, Order = _order++ };
                _scenes.Add(e);
            }
            e.LastSeen = now;
            e.Renderer = c.Renderer;
            if (!e.Cameras.Contains(c.Camera))
                e.Cameras.Add(c.Camera);
            var t = c.Target == null ? "screen" : $"RT {c.Target.width}×{c.Target.height}";
            if (!e.Targets.Contains(t))
                e.Targets.Add(t);
            if (c.Target == null)
                e.ToScreen = true;
            e.IsPass = IsPass(c.Scene, c.Camera);
        }
        _scenes.RemoveAll(e => now - e.LastSeen > 3);
        _scenes.Sort((a, b) => a.IsPass != b.IsPass ? a.IsPass.CompareTo(b.IsPass) : a.Order.CompareTo(b.Order));
        // labels: the scene's name when it has a unique one, else "Scene", "Scene#1", …
        var used = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var e in _scenes)
        {
            var b = string.IsNullOrWhiteSpace(e.Root.name) ? (e.Root is T3.Scene ? "Scene" : e.Root.type) : e.Root.name.Replace('/', '_');
            int k = used.TryGetValue(b, out var n) ? n : 0;
            used[b] = k + 1;
            e.Label = k == 0 ? b : $"{b}#{k}";
        }
        return _scenes;
    }

    /// <summary>A post-processing pass: an ortho camera over (−1, 1, 1, −1) and a scene of at most one mesh (three's FullScreenQuad).</summary>
    private static bool IsPass(T3.Object3D scene, T3.Camera cam)
    {
        if (cam is not T3.OrthographicCamera oc || oc.left != -1 || oc.right != 1 || oc.top != 1 || oc.bottom != -1)
            return false;
        int n = 0;
        foreach (var _ in Descendants(scene, 4))
        if (++n > 3)
            return false;
        return true;
    }

    /// <summary>The scene entry an object belongs to (walking up to its root), or null.</summary>
    public ThreeSceneEntry? SceneOf(T3.Object3D o)
    {
        var root = RootOf(o);
        return Scenes().FirstOrDefault(e => ReferenceEquals(e.Root, root));
    }

    public static T3.Object3D RootOf(T3.Object3D o)
    {
        while (o.parent != null)
            o = o.parent;
        return o;
    }

    /// <summary>Every descendant (depth first, the root included), at most <paramref name="max"/>.</summary>
    public static IEnumerable<T3.Object3D> Descendants(T3.Object3D root, int max = 200_000)
    {
        var stack = new Stack<T3.Object3D>();
        stack.Push(root);
        int n = 0;
        while (stack.Count > 0 && n++ < max)
        {
            var o = stack.Pop();
            yield return o;
            for (int i = o.children.Count - 1; i >= 0; i--)
                stack.Push(o.children[i]);
        }
    }

    /// <summary>Visible on screen as far as the scene graph says: the object and every ancestor have <c>visible</c>.</summary>
    public static bool IsShown(T3.Object3D o)
    {
        for (var p = o; p != null; p = p.parent)
        if (!p.visible)
            return false;
        return true;
    }

    // ═════════════════════════════════════════════════════════════════════
    //  paths: "Scene/World/diver/Mesh#2" (names, else types; #k among same-named siblings)
    // ═════════════════════════════════════════════════════════════════════

    public static string Segment(T3.Object3D o) => string.IsNullOrWhiteSpace(o.name) ? o.type : o.name.Replace('/', '_');

    public string PathOf(T3.Object3D o)
    {
        var segs = new List<string>();
        for (var n = o; n.parent != null; n = n.parent)
        {
            var seg = Segment(n);
            int k = 0;
            foreach (var sib in n.parent.children)
            {
                if (ReferenceEquals(sib, n))
                    break;
                if (Segment(sib) == seg)
                    k++;
            }
            segs.Add(k == 0 ? seg : $"{seg}#{k}");
        }
        var root = RootOf(o);
        var e = Scenes().FirstOrDefault(x => ReferenceEquals(x.Root, root));
        segs.Add(e?.Label ?? (string.IsNullOrWhiteSpace(root.name) ? "(not rendered)" : root.name));
        segs.Reverse();
        return string.Join('/', segs);
    }

    public T3.Object3D? Find(string path)
    {
        var parts = path.Trim('/').Split('/');
        var e = Scenes().FirstOrDefault(x => x.Label == parts[0]);
        if (e == null)
            return null;
        T3.Object3D cur = e.Root;
        for (int i = 1; i < parts.Length; i++)
        {
            var p = parts[i];
            int k = 0;
            int hash = p.LastIndexOf('#');
            if (hash > 0 && int.TryParse(p[(hash + 1)..], out var kk))
            {
                k = kk;
                p = p[..hash];
            }
            T3.Object3D? next = null;
            foreach (var c in cur.children)
            if (Segment(c) == p && k-- == 0)
            {
                next = c;
                break;
            }
            if (next == null)
                return null;
            cur = next;
        }
        return cur;
    }

    /// <summary>A path's object by its last named segment (and the named segments above it), preferring the same scene: what a
    /// reload finds when unnamed siblings ("Group#4") or the page's scenes came back in another order.</summary>
    public T3.Object3D? FindLoose(string path)
    {
        var parts = path.Trim('/').Split('/');
        if (parts.Length < 2)
            return null;
        // the labelled scene first; then every scene (the labels follow the page's render order, which a reload can change)
        var scenes = Scenes().OrderBy(x => x.Label == parts[0] ? 0 : 1).ToList();
        static string Bare(string seg)
        {
            int h = seg.LastIndexOf('#');
            return h > 0 && int.TryParse(seg[(h + 1)..], out _) ? seg[..h] : seg;
        }
        var named = parts.Skip(1).Select(Bare).Where(p => !Types.Contains(p)).ToList();
        if (named.Count == 0)
            return null;
        var last = Bare(parts[^1]);
        T3.Object3D? best = null;
        int bestScore = -1;
        foreach (var e in scenes)
            foreach (var o in Descendants(e.Root))
            {
                if (Segment(o) != last)
                    continue;
                int score = 2 * (e.Label == parts[0] ? 1 : 0);
                for (var p = o.parent; p != null; p = p.parent)
                if (named.Contains(Segment(p)))
                    score += 2;
                if (score > bestScore)
                {
                    best = o;
                    bestScore = score;
                }
            }
        return best;
    }

    private static readonly HashSet<string> Types = new(StringComparer.Ordinal)
        { "Object3D", "Group", "Mesh", "InstancedMesh", "SkinnedMesh", "BatchedMesh", "Points", "Line", "LineSegments", "LineLoop", "Sprite", "Scene", "Bone", "LOD",
          "PerspectiveCamera", "OrthographicCamera", "AmbientLight", "DirectionalLight", "PointLight", "SpotLight", "HemisphereLight", "RectAreaLight" };

    // ═════════════════════════════════════════════════════════════════════
    //  selection
    // ═════════════════════════════════════════════════════════════════════

    public void Select(T3.Object3D? o, int instance = -1)
    {
        if (o == null)
        {
            if (S.InspectedObject is T3.Object3D)
                S.InspectObject(null);
            Instance = -1;
            SaveState();
            return;
        }
        if (!ReferenceEquals(S.InspectedObject, o))
            S.InspectObject(o);
        Instance = o is T3.InstancedMesh im && instance >= 0 && instance < im.count ? instance : -1;
        _panel.Reveal(o);
        SaveState();
    }

    // ── the page's cameras and canvases ──

    /// <summary>The camera an object's scene is seen through: the one that rendered it to its renderer's canvas (or into the
    /// composer's targets), plus that canvas's rectangle in page CSS px.</summary>
    public (T3.Camera Cam, RectF Rect)? ViewOf(T3.Object3D o)
    {
        var e = SceneOf(o);
        if (e == null || e.Cameras.Count == 0)
            return null;
        return (e.Cameras[0], CanvasRect(e.Renderer));
    }

    /// <summary>Where a renderer's pictures show on the page (CSS px): its canvas element's box, or the whole window when its
    /// canvas is not in the document (three draws it full-window then).</summary>
    public RectF CanvasRect(T3.WebGLRenderer r)
    {
        using var page = new PageScope(S);   // (the editor UI runs at the window's size: the page is laid out at the Viewport's)
        var el = r.DomElementOrNull;
        if (el != null && el.isConnected)
        {
            var b = el.getBoundingClientRect();
            if (b.width > 0 && b.height > 0)
                return new RectF((float)b.x, (float)b.y, (float)b.width, (float)b.height);
        }
        return new RectF(0, 0, (float)BdvEngine.Dom.DOM.ViewportWidth, (float)BdvEngine.Dom.DOM.ViewportHeight);
    }

    /// <summary>A three matrix (column-major elements) as System.Numerics (row-vector convention: the same 16 numbers).</summary>
    public static Matrix4x4 ToNumerics(T3.Matrix4 m)
    {
        var e = m.elements;
        return new Matrix4x4((float)e[0], (float)e[1], (float)e[2], (float)e[3], (float)e[4], (float)e[5], (float)e[6], (float)e[7],
                             (float)e[8], (float)e[9], (float)e[10], (float)e[11], (float)e[12], (float)e[13], (float)e[14], (float)e[15]);
    }

    /// <summary>An engine camera that projects exactly like <paramref name="c"/> (its matrices), for the gizmo and picking.</summary>
    public static Camera EngineCamera(T3.Camera c, Camera? into = null)
    {
        var cam = into ?? new Camera();
        var w = ToNumerics(c.matrixWorld);
        cam.ViewOverride = ToNumerics(c.matrixWorldInverse);
        cam.ProjectionOverride = ToNumerics(c.projectionMatrix);
        cam.Position = w.Translation;
        var fwd = -Vector3.Normalize(new Vector3(w.M31, w.M32, w.M33));
        cam.Target = cam.Position + (float.IsFinite(fwd.X) ? fwd : -Vector3.UnitZ);
        var up = Vector3.Normalize(new Vector3(w.M21, w.M22, w.M23));
        cam.Up = float.IsFinite(up.X) ? up : Vector3.UnitY;
        cam.Near = (float)Math.Max(1e-4, c.near);
        cam.Far = (float)Math.Max(cam.Near * 2, c.far);
        if (c is T3.PerspectiveCamera pc)
        {
            cam.Mode = ProjectionMode.Perspective;
            cam.FieldOfView = (float)(2 * Math.Atan(Math.Tan(pc.fov * Math.PI / 360) / Math.Max(1e-6, pc.zoom)));
        }
        else if (c is T3.OrthographicCamera oc)
        {
            cam.Mode = ProjectionMode.OrthographicView;
            double z = Math.Max(1e-6, oc.zoom);
            cam.OrthoLeft = (float)(oc.left / z);
            cam.OrthoRight = (float)(oc.right / z);
            cam.OrthoTop = (float)(oc.top / z);
            cam.OrthoBottom = (float)(oc.bottom / z);
        }
        return cam;
    }

    // ═════════════════════════════════════════════════════════════════════
    //  picking (through the page's render cameras)
    // ═════════════════════════════════════════════════════════════════════

    public readonly record struct Hit(T3.Object3D Object, int Instance, Vector3 Point, double Distance, ThreeSceneEntry Scene);

    private readonly T3.Raycaster _ray = new();

    /// <summary>What is under page point <paramref name="page"/> (CSS px): the nearest visible hit of the scenes the page renders
    /// to its canvases, front scene first (a HUD scene drawn after the world wins). Meshes and sprites before points and lines.</summary>
    public Hit? PickAt(Vector2 page)
    {
        var scenes = Scenes();
        for (int si = scenes.Count - 1; si >= 0; si--)
        {
            var e = scenes[si];
            if (e.IsPass || e.Cameras.Count == 0)
                continue;
            var rect = CanvasRect(e.Renderer);
            if (!rect.Contains(page))
                continue;
            foreach (var cam in e.Cameras)
            {
                var ndc = new T3.Vector2((page.X - rect.X) / rect.W * 2 - 1, -((page.Y - rect.Y) / rect.H * 2 - 1));
                try
                {
                    _ray.setFromCamera(ndc, cam);
                }
                catch { continue; }
                _ray.layers.mask = cam.layers.mask;
                _ray.near = 0;
                _ray.far = double.PositiveInfinity;
                // lines and points: a few pixels around the ray, in world units at the scene's scale
                double px = PixelWorldSize(cam, rect, e.Root);
                _ray.@params.Line.threshold = px * 4;
                _ray.@params.Points.threshold = px * 4;
                List<T3.Intersection> hits;
                try
                {
                    hits = _ray.intersectObject(e.Root, true);
                }
                catch (Exception ex) { Console.Error.WriteLine($"[editor] three pick: {ex.Message}"); continue; }
                T3.Intersection? best = null, weak = null;
                foreach (var h in hits)
                {
                    if (!IsShown(h.@object) || !MaterialShown(h.@object))
                        continue;
                    if (h.@object is T3.Mesh or T3.Sprite)
                    {
                        best = h;
                        break;
                    }
                    weak ??= h;
                }
                best ??= weak;
                if (best != null)
                    return new Hit(best.@object, best.instanceId ?? -1, new Vector3((float)best.point.x, (float)best.point.y, (float)best.point.z), best.distance, e);
            }
        }
        return null;
    }

    private static bool MaterialShown(T3.Object3D o)
    {
        var m = MaterialsOf(o);
        return m.Count == 0 || m.Any(x => x.visible);
    }

    /// <summary>World size of one CSS pixel at the scene's distance (rough: through the camera's projection at the scene's bounds).</summary>
    private static double PixelWorldSize(T3.Camera cam, RectF rect, T3.Object3D root)
    {
        if (cam is T3.OrthographicCamera oc)
            return (oc.top - oc.bottom) / Math.Max(1e-6, oc.zoom) / Math.Max(1, rect.H);
        if (cam is T3.PerspectiveCamera pc)
        {
            double d = 10;
            try
            {
                var box = new T3.Box3().setFromObject(root);
                if (!box.isEmpty())
                    d = Math.Max(0.1, box.getCenter(new T3.Vector3()).distanceTo(cam.getWorldPosition(new T3.Vector3())));
            }
            catch { }
            return 2 * d * Math.Tan(pc.fov * Math.PI / 360) / Math.Max(1e-6, pc.zoom) / Math.Max(1, rect.H);
        }
        return 0.05;
    }

    /// <summary>The object a click selects: the hit's nearest named ancestor below the scene (the "entity": a character's group, a
    /// building) unless that is a big container; clicking the same thing again goes one level deeper; <paramref name="exact"/>: the hit.</summary>
    public T3.Object3D PickTarget(T3.Object3D hit, bool exact)
    {
        if (exact)
            return hit;
        var sel = Selected;
        if (sel != null && ReferenceEquals(_lastHit, hit) && (ReferenceEquals(sel, hit) || IsAncestor(sel, hit)))
        {
            if (ReferenceEquals(sel, hit))
                return EntityOf(hit);
            var n = hit;
            while (n.parent != null && !ReferenceEquals(n.parent, sel))
                n = n.parent;
            return n;
        }
        return EntityOf(hit);
    }

    private T3.Object3D? _lastHit;

    private static T3.Object3D EntityOf(T3.Object3D hit)
    {
        T3.Object3D? best = null;
        for (var n = hit; n.parent != null; n = n.parent)
        {
            if (n.parent.parent == null)
            {
                best ??= n;
                break;
            }   // a direct child of the scene
            if (!string.IsNullOrWhiteSpace(n.name) && n.children.Count <= 64)
                best = n;
        }
        return best ?? hit;
    }

    public static bool IsAncestor(T3.Object3D a, T3.Object3D of)
    {
        for (var p = of.parent; p != null; p = p.parent)
        if (ReferenceEquals(p, a))
            return true;
        return false;
    }

    /// <summary>A viewport click (logical px from the picture's corner = page CSS px) picks and selects.</summary>
    public T3.Object3D? ClickAt(Vector2 page, bool exact, bool additive)
    {
        var h = PickAt(page);
        if (h == null)
        {
            if (!additive)
                Select(null);
            _lastHit = null;
            return null;
        }
        var target = PickTarget(h.Value.Object, exact);
        _lastHit = h.Value.Object;
        Select(target, ReferenceEquals(target, h.Value.Object) ? h.Value.Instance : -1);
        return target;
    }

    // ═════════════════════════════════════════════════════════════════════
    //  materials, geometry helpers
    // ═════════════════════════════════════════════════════════════════════

    /// <summary>The object's materials (a mesh's material or material array, a sprite's / points' / line's).</summary>
    public static List<T3.Material> MaterialsOf(T3.Object3D o)
    {
        var l = new List<T3.Material>();
        switch (o)
        {
            case T3.Mesh mm when mm.materials is { Length: > 0 } arr:
                foreach (var x in arr)
                if (x != null && !l.Contains(x))
                    l.Add(x);
                break;
            case T3.Mesh mm:
                if (mm.material != null)
                    l.Add(mm.material);
                break;
            case T3.Sprite sp:
                if (sp.material != null)
                    l.Add(sp.material);
                break;
            case T3.Points pt:
                if (pt.material != null)
                    l.Add(pt.material);
                break;
            case T3.Line ln:
                if (ln.material != null)
                    l.Add(ln.material);
                break;
            default:
                if (MemberValue(o, "material") is T3.Material one)
                    l.Add(one);
                break;
        }
        return l;
    }

    internal static object? MemberValue(object o, string name)
    {
        var t = o.GetType();
        var f = t.GetField(name);
        if (f != null)
            return f.GetValue(o);
        var p = t.GetProperty(name);
        return p != null && p.GetIndexParameters().Length == 0 ? p.GetValue(o) : null;
    }

    // ═════════════════════════════════════════════════════════════════════
    //  state across hot reloads (the page reloads: a fresh shell, the same paths)
    // ═════════════════════════════════════════════════════════════════════

    private string StoreKey => "three:" + S.ProjectRoot;
    private string? _pendingPath;
    private int _pendingInstance = -1;
    private double _pendingUntil, _pendingSince;

    internal void SaveState()
    {
        if (S.Host?.Store is not { } st)
            return;
        var j = new JsonObject { ["selection"] = Selected != null ? PathOf(Selected) : null, ["instance"] = Instance, ["expanded"] = new JsonArray(_panel.SaveExpanded().Select(x => (JsonNode)JsonValue.Create(x)!).ToArray()) };
        st[StoreKey] = j.ToJsonString();
    }

    private void RestoreState()
    {
        if (S.Host?.Store is not { } st || !st.TryGetValue(StoreKey, out var s))
            return;
        try
        {
            var j = JsonNode.Parse(s)!;
            _pendingPath = j["selection"]?.GetValue<string>();
            _pendingInstance = j["instance"]?.GetValue<int>() ?? -1;
            _pendingUntil = Now + 30;   // the page builds its scenes over its first frames (seconds on a busy machine)
            _pendingSince = Now;
            if (j["expanded"] is JsonArray ex)
                _panel.RestoreExpanded(ex.Select(x => x?.GetValue<string>()).OfType<string>());
            if (_pendingPath != null)
                Console.WriteLine($"[editor] three: selecting {_pendingPath} again once the page has built it");
        }
        catch { }
    }

    /// <summary>Every editor frame (from the Scene panel's tick): restore the selection after a reload, keep state fresh.</summary>
    public void Tick()
    {
        if (!Active)
            return;
        if (_pendingPath != null)
        {
            // the same path; after a few seconds also the same named object (unnamed siblings may come in another order)
            if ((Find(_pendingPath) ?? (Now - _pendingSince > 3 ? FindLoose(_pendingPath) : null)) is { } o)
            {
                Select(o, _pendingInstance);
                _pendingPath = null;
            }
            else if (Now > _pendingUntil)
            {
                Console.WriteLine($"[editor] three: {_pendingPath} is not in the page after the reload (selection dropped)");
                _pendingPath = null;
            }
        }
        if (Selected is { } sel && SceneOf(sel) == null && RootOf(sel) is not T3.Scene && sel.parent == null && T3.ThreeEditorHooks.Calls.Count > 0)
        {
            // removed from its scene: keep inspecting it (the game may add it back), the outline just disappears
        }
    }
}
