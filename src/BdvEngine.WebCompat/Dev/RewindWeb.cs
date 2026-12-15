using System.Numerics;
using System.Text.Json.Nodes;
using T3 = BdvEngine.Three;

namespace BdvEngine.Dev;

/// <summary>
/// [rewind] The web plugin's half of the generic Rewind picker (core: Dev/Rewind/Rewind.Generic.cs): the page's UI
/// element under the cursor (a web game's DOM) and the three.js scenes the frame rendered (<see
/// cref="T3.ThreeEditorHooks"/>, the HUD scene drawn last first).
/// </summary>
internal sealed class RewindWeb : IRewindWeb
{
    /// <summary>Capture the frame's three.js renders from now on: what a generic pick casts into.</summary>
    public void Start() => T3.ThreeEditorHooks.Enabled = true;

    public bool ThreeViewProj(out Matrix4x4 vp, out Vector3 camPos, out Vector3 camFwd)
    {
        vp = default;
        camPos = default;
        camFwd = default;
        if (MainThree() is not { } m)
            return false;
        var cam = m.Camera;
        vp = M(cam.matrixWorldInverse) * M(cam.projectionMatrix);
        var e = cam.matrixWorld.elements;
        camPos = new Vector3((float)e[12], (float)e[13], (float)e[14]);
        var f = new Vector3(-(float)e[8], -(float)e[9], -(float)e[10]);
        camFwd = f.LengthSquared() > 0 ? Vector3.Normalize(f) : Vector3.UnitZ;
        return true;
    }

    public RewindPick? PickPage(float x, float y, out bool backdrop)
    {
        backdrop = false;
        var ui = PageElement(x, y);
        if (ui == null || ui.tagName is "HTML" or "BODY")
            return null;
        backdrop = IsBackdrop(ui);
        return PagePick(ui);
    }

    public JsonArray ThreeViews()
    {
        var views = new JsonArray();
        var seen = new HashSet<T3.Object3D>();
        foreach (var c in T3.ThreeEditorHooks.Calls)
        {
            if (IsPass(c.Scene, c.Camera) || !seen.Add(c.Scene) || views.Count >= 8)
                continue;
            var e = c.Camera.matrixWorld.elements;
            views.Add(new JsonObject
            {
                ["scene"] = Segment(c.Scene),
                ["objects"] = Count(c.Scene, 200000),
                ["camera"] = c.Camera.type,
                ["cameraPos"] = Rewind.V(new Vector3((float)e[12], (float)e[13], (float)e[14])),
                ["to"] = c.Target == null ? "screen" : $"RT {c.Target.width}x{c.Target.height}",
            });
        }
        return views;
    }

    public JsonObject? Page()
    {
        try
        {
            var doc = BdvEngine.Dom.DOM.document;
            if (doc.body.firstChild != null)
                return new JsonObject { ["title"] = doc.title, ["focus"] = doc.activeElement is { } a ? Describe(a) : null };
        }
        catch { }
        return null;
    }


    /// <summary>The frame's main three.js render: the first one through a perspective camera that is not a post pass,
    /// else the first non-pass one.</summary>
    private static T3.ThreeEditorHooks.RenderCall? MainThree()
    {
        var calls = T3.ThreeEditorHooks.Calls;
        if (calls.Count == 0 || Engine.FramesRendered - T3.ThreeEditorHooks.Frame > 120 && !Rewind.Paused)
            return null;
        T3.ThreeEditorHooks.RenderCall? any = null;
        foreach (var c in calls)
        {
            if (IsPass(c.Scene, c.Camera))
                continue;
            if (c.Camera is T3.PerspectiveCamera)
                return c;
            any ??= c;
        }
        return any;
    }
    /// <summary>A three.js matrix (column-major, column vectors) as System.Numerics' (row vectors): the same 16 numbers
    /// in order.</summary>
    private static Matrix4x4 M(T3.Matrix4 m)
    {
        var e = m.elements;
        return new Matrix4x4((float)e[0], (float)e[1], (float)e[2], (float)e[3], (float)e[4], (float)e[5], (float)e[6], (float)e[7],
                             (float)e[8], (float)e[9], (float)e[10], (float)e[11], (float)e[12], (float)e[13], (float)e[14], (float)e[15]);
    }

    private readonly T3.Raycaster _ray = new();

    public RewindPick? PickThree(float nx, float ny)
    {
        var calls = T3.ThreeEditorHooks.Calls;
        var seen = new HashSet<T3.Object3D>();
        for (int i = calls.Count - 1; i >= 0; i--)   // (front first: a HUD scene drawn after the world wins)
        {
            var c = calls[i];
            if (IsPass(c.Scene, c.Camera) || !seen.Add(c.Scene))
                continue;
            List<T3.Intersection> hits;
            try
            {
                _ray.setFromCamera(new T3.Vector2(nx, ny), c.Camera);
                _ray.layers.mask = c.Camera.layers.mask;
                _ray.near = 0;
                _ray.far = double.PositiveInfinity;
                hits = _ray.intersectObject(c.Scene, true);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[rewind] three pick: {ex.Message}");
                continue;
            }
            T3.Intersection? best = null, weak = null;
            foreach (var h in hits)
            {
                if (!Shown(h.@object))
                    continue;
                if (h.@object is T3.Mesh or T3.Sprite)
                {
                    best = h;
                    break;
                }
                weak ??= h;
            }
            best ??= weak;
            if (best == null)
                continue;
            var o = best.@object;
            var r = new RewindPick
            {
                Point = new Vector3((float)best.point.x, (float)best.point.y, (float)best.point.z),
                Distance = best.distance,
                What = Label(o),
                Id = PathOf(o),
            };
            if (best.face != null)
            {
                var n = new T3.Vector3().copy(best.face.normal).transformDirection(o.matrixWorld);
                r.Normal = new Vector3((float)n.x, (float)n.y, (float)n.z);
            }
            r.Extra["view"] = "three";
            r.Extra["type"] = o.type;
            if (best.instanceId is int inst)
                r.Extra["instance"] = inst;
            if (MaterialName(o) is { } mat)
                r.Extra["material"] = mat;
            r.Extra["camera"] = c.Camera.type;
            return r;
        }
        return null;
    }

    // ── the page (web games): UI elements over the canvas ──

    private static BdvEngine.Dom.Element? PageElement(float x, float y)
    {
        try
        {
            var doc = BdvEngine.Dom.DOM.document;
            if (doc.body.firstChild == null)
                return null;
            return doc.elementFromPoint(x, y);
        }
        catch { return null; }
    }

    /// <summary>The page itself or the game's canvas: not a UI element of its own.</summary>
    private static bool IsBackdrop(BdvEngine.Dom.Element e) => e.tagName is "HTML" or "BODY" or "CANVAS";

    private static RewindPick PagePick(BdvEngine.Dom.Element e)
    {
        var r = new RewindPick { What = Describe(e), Id = PagePath(e) };
        r.Extra["view"] = "page";
        var text = (e.textContent ?? "").Trim();
        if (text.Length > 0)
            r.Extra["text"] = text.Length > 120 ? text[..120] + "…" : text;
        return r;
    }

    private static string Describe(BdvEngine.Dom.Element e)
    {
        var s = e.tagName.ToLowerInvariant();
        if (!string.IsNullOrEmpty(e.id))
            s += "#" + e.id;
        foreach (var c in (e.className ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(3))
            s += "." + c;
        return s;
    }

    private static string PagePath(BdvEngine.Dom.Element e)
    {
        var parts = new List<string>();
        for (var p = e; p != null && p.tagName is not ("HTML" or "BODY") && parts.Count < 6; p = p.parentElement)
            parts.Insert(0, Describe(p));
        return string.Join(" > ", parts);
    }

    // ── three.js helpers (as the editor's bridge reads a page: Editor/Web/ThreeBridge.cs) ──

    /// <summary>A post-processing pass: an ortho camera over (−1, 1, 1, −1) and a scene of at most a few nodes (three's
    /// FullScreenQuad).</summary>
    private static bool IsPass(T3.Object3D scene, T3.Camera cam)
    {
        if (cam is not T3.OrthographicCamera oc || oc.left != -1 || oc.right != 1 || oc.top != 1 || oc.bottom != -1)
            return false;
        return Count(scene, 4) <= 3;
    }

    private static int Count(T3.Object3D o, int cap)
    {
        int n = 0;
        foreach (var c in o.children)
        {
            n += 1 + Count(c, cap);
            if (n > cap)
                break;
        }
        return n;
    }

    private static bool Shown(T3.Object3D o)
    {
        for (var p = o; p != null; p = p.parent)
            if (!p.visible)
                return false;
        return true;
    }

    private static string Segment(T3.Object3D o) => string.IsNullOrWhiteSpace(o.name) ? o.type : o.name.Replace('/', '_');

    /// <summary>The hit's nearest named node (the "entity": a character's group, a building), with the hit's own name
    /// when it differs.</summary>
    private static string Label(T3.Object3D o)
    {
        for (var p = o; p != null && p.parent != null; p = p.parent)
            if (!string.IsNullOrWhiteSpace(p.name))
                return p == o ? p.name : $"{p.name} ({Segment(o)})";
        return o.type;
    }

    private static string PathOf(T3.Object3D o)
    {
        var parts = new List<string>();
        for (var p = o; p != null && parts.Count < 10; p = p.parent)
            parts.Insert(0, Segment(p));
        return string.Join("/", parts);
    }

    private static string? MaterialName(T3.Object3D o)
    {
        try
        {
            if (o is T3.Mesh m && m.material is T3.Material mat)
                return string.IsNullOrEmpty(mat.name) ? mat.type : $"{mat.name} ({mat.type})";
        }
        catch { }
        return null;
    }
}
