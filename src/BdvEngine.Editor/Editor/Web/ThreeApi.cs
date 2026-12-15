using System.Globalization;
using System.Numerics;
using System.Text.Json.Nodes;
using T3 = BdvEngine.Three;

namespace BdvEngine.Editor;

/// <summary>The bridge over HTTP: <c>/editor/three/*</c> (AGENTS.md "Editor" ▸ web pages).</summary>
internal sealed partial class ThreeBridge
{
    private void RegisterApi()
    {
        EditorContextHooks.Providers.Add(ContextFor);
        EditorApiRoutes.Register("three", (_, cmd, q) => Api(cmd, q),
            "scenes | tree?path=&depth=2&filter=&limit=300 | select?path= | select?x=&y=&exact=1 | select?clear=1 | pick?x=&y= | " +
            "inspect?path= | get?member=&path= | set?member=&value=&path= | reset?path= | code?path= | built?path= | " +
            "gizmo?mode=translate|rotate|scale&handle=x|y|z|xz|center&dx=&dy=&path=   (x, y: viewport px = page CSS px)");
    }

    /// <summary>"Copy context for Claude" (Ctrl+Shift+C) on a three object: where it is, where it was created (with the code around
    /// that line), its values, and the edits made here as TypeScript.</summary>
    private string? ContextFor(EditorShell s, SimObject? node, object? obj)
    {
        if (!Active || obj is not T3.Object3D o)
            return null;
        var sb = new System.Text.StringBuilder();
        sb.Append($"## three.js object `{PathOf(o)}` ({o.type}{(string.IsNullOrWhiteSpace(o.name) ? "" : $" \"{o.name}\"")}) in the web game {S.ProjectName}\n\n");
        sb.Append($"Game folder: `{S.ProjectRoot}` (TypeScript + three.js, compiled by tsnet; the .ts files are the source of truth).\n\n");
        var site = CreationSites.OfObject(o);
        if (site?.Top is { } top && top.File != null)
        {
            sb.Append($"Created at `{top.Where(S.ProjectRoot)}` — call chain: {string.Join(" ← ", site.Frames.Select(f => $"{f.Method} ({f.Where(S.ProjectRoot)})"))}\n\n");
            try
            {
                var lines = File.ReadAllLines(top.File);
                int a = Math.Max(0, top.Line - 16), b = Math.Min(lines.Length, top.Line + 15);
                sb.Append($"```ts\n// {top.Where(S.ProjectRoot)}\n");
                for (int i = a; i < b; i++)
                    sb.Append(i + 1 == top.Line ? "▶ " : "  ").Append(lines[i]).Append('\n');
                sb.Append("```\n\n");
            }
            catch { }
        }
        var j = Inspect(o);
        j.Remove("site");
        sb.Append("Values (live):\n```json\n").Append(j.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true })).Append("\n```\n");
        var code = _inspector.CodeFor(o);
        if (!code.Contains("(no edits yet)"))
            sb.Append("\nEdits made in the editor (live only), as TypeScript:\n```ts\n").Append(code).Append("```\n");
        return sb.ToString();
    }

    private static string? Q(IDictionary<string, string> q, string k) => q.TryGetValue(k, out var v) && v.Length > 0 ? v : null;
    private static float? F(IDictionary<string, string> q, string k) => float.TryParse(Q(q, k), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;

    /// <summary>The object a request is about: <c>path=</c>, else the selection.</summary>
    private T3.Object3D Target(IDictionary<string, string> q)
    {
        if (Q(q, "path") is { } p)
            return Find(p) ?? throw new ArgumentException($"no three object at '{p}' (see /editor/three/tree)");
        return Selected ?? throw new ArgumentException("nothing selected: pass path= (or select?path= / select?x=&y= first)");
    }

    private JsonObject Api(string cmd, IDictionary<string, string> q)
    {
        if (!Active)
            throw new ArgumentException("no web page runs in this editor (the three bridge works on web projects: tools/bdv import)");
        switch (cmd)
        {
            case "scenes":
                {
                    var a = new JsonArray();
                    foreach (var e in Scenes())
                    {
                        var r = CanvasRect(e.Renderer);
                        a.Add(new JsonObject
                        {
                            ["label"] = e.Label,
                            ["type"] = e.Root.type,
                            ["name"] = e.Root.name,
                            ["children"] = e.Root.children.Count,
                            ["objects"] = Descendants(e.Root, 500_000).Count() - 1,
                            ["pass"] = e.IsPass,
                            ["toScreen"] = e.ToScreen,
                            ["targets"] = new JsonArray(e.Targets.Select(t => (JsonNode)JsonValue.Create(t)!).ToArray()),
                            ["cameras"] = new JsonArray(e.Cameras.Select(c => (JsonNode)new JsonObject { ["type"] = c.type, ["name"] = c.name, ["path"] = PathOf(c) }).ToArray()),
                            ["canvas"] = new JsonArray(r.X, r.Y, r.W, r.H),
                        });
                    }
                    return new JsonObject { ["scenes"] = a, ["frame"] = T3.ThreeEditorHooks.Frame, ["renderCalls"] = T3.ThreeEditorHooks.Calls.Count };
                }
            case "tree":
                {
                    int depth = int.TryParse(Q(q, "depth"), out var d) ? d : 2;
                    int limit = int.TryParse(Q(q, "limit"), out var l) ? l : 300;
                    var filter = Q(q, "filter");
                    var nodes = new JsonArray();
                    int walked = 0;
                    IEnumerable<(T3.Object3D O, int D)> Walk(T3.Object3D o, int dd)
                    {
                        yield return (o, dd);
                        if (dd >= depth && filter == null)
                            yield break;
                        foreach (var c in o.children)
                        foreach (var x in Walk(c, dd + 1))
                            yield return x;
                    }
                    var roots = Q(q, "path") is { } p ? new[] { Find(p) ?? throw new ArgumentException($"no three object at '{p}'") } : Scenes().Select(e => e.Root).ToArray();
                    foreach (var r in roots)
                        foreach (var (o, dd) in Walk(r, 0))
                        {
                            walked++;
                            if (filter != null && !(o.name?.Contains(filter, StringComparison.OrdinalIgnoreCase) ?? false) && !o.type.Equals(filter, StringComparison.OrdinalIgnoreCase))
                                continue;
                            if (nodes.Count >= limit)
                                break;
                            nodes.Add(NodeJson(o, dd));
                        }
                    return new JsonObject { ["nodes"] = nodes, ["walked"] = walked, ["count"] = nodes.Count };
                }
            case "select":
                {
                    if (Q(q, "clear") is "1" or "true")
                    {
                        Select(null);
                        return new JsonObject { ["selected"] = null };
                    }
                    T3.Object3D? o;
                    if (F(q, "x") is float x && F(q, "y") is float y)
                    {
                        o = ClickAt(new Vector2(x, y), Q(q, "exact") is "1" or "true", additive: false);
                        if (o == null)
                            return new JsonObject { ["selected"] = null, ["note"] = "nothing under that point" };
                    }
                    else
                    {
                        o = Target(q);
                        Select(o, int.TryParse(Q(q, "instance"), out var ii) ? ii : -1);
                    }
                    return new JsonObject { ["selected"] = NodeJson(o, 0), ["instance"] = Instance };
                }
            case "pick":
                {
                    var h = PickAt(new Vector2(F(q, "x") ?? throw new ArgumentException("x="), F(q, "y") ?? throw new ArgumentException("y=")));
                    if (h == null)
                        return new JsonObject { ["hit"] = null };
                    var hv = h.Value;
                    return new JsonObject
                    {
                        ["hit"] = NodeJson(hv.Object, 0),
                        ["instance"] = hv.Instance,
                        ["point"] = new JsonArray(hv.Point.X, hv.Point.Y, hv.Point.Z),
                        ["distance"] = Math.Round(hv.Distance, 4),
                        ["scene"] = hv.Scene.Label,
                        ["wouldSelect"] = PathOf(PickTarget(hv.Object, false)),
                    };
                }
            case "inspect":
                return Inspect(Target(q));
            case "get":
                {
                    var o = Target(q);
                    var m = Q(q, "member") ?? throw new ArgumentException("member= is required (position, rotation, material.color, …)");
                    return new JsonObject { ["path"] = PathOf(o), ["member"] = m, ["value"] = ThreeEdits.ToJson(ThreeEdits.Get(o, m)) };
                }
            case "set":
                {
                    var o = Target(q);
                    var m = Q(q, "member") ?? throw new ArgumentException("member= is required");
                    var text = q.TryGetValue("value", out var vv) ? vv : throw new ArgumentException("value= is required");
                    var value = ThreeEdits.Parse(o, m, text);
                    var before = _inspector.Edits.Set(S, o, m, value);
                    RedrawIfPaused();
                    return new JsonObject
                    {
                        ["path"] = PathOf(o),
                        ["member"] = m,
                        ["before"] = ThreeEdits.ToJson(before),
                        ["after"] = ThreeEdits.ToJson(ThreeEdits.Get(o, m)),
                        ["undo"] = S.Undo.History.Count,
                        ["code"] = ThreeEdits.CodeLine(o, m, ThreeEdits.Get(o, m), "obj"),
                    };
                }
            case "reset":
                {
                    var o = Target(q);
                    int n = _inspector.Edits.Reset(S, o);
                    foreach (var m in MaterialsOf(o))
                        n += _inspector.Edits.Reset(S, m);
                    RedrawIfPaused();
                    return new JsonObject { ["path"] = PathOf(o), ["reset"] = n };
                }
            case "code":
                {
                    var o = Target(q);
                    return new JsonObject { ["path"] = PathOf(o), ["code"] = _inspector.CodeFor(o) };
                }
            case "built":
                {
                    var o = Target(q);
                    var site = CreationSites.OfObject(o)?.Top ?? throw new ArgumentException($"{PathOf(o)}: no creation site recorded");
                    var list = new JsonArray();
                    int n = 0;
                    foreach (var e in Scenes())
                        foreach (var x in Descendants(e.Root))
                            if (CreationSites.OfObject(x)?.Top is { } t && t.File == site.File && t.Line == site.Line)
                            {
                                n++;
                                if (list.Count < 200)
                                    list.Add(PathOf(x));
                            }
                    _panel.FilterBySite(site);
                    return new JsonObject { ["site"] = site.Where(S.ProjectRoot), ["count"] = n, ["paths"] = list };
                }
            case "gizmo":
                return GizmoDrag(q);
            default:
                throw new ArgumentException($"unknown /editor/three/{cmd} (try /editor/routes)");
        }
    }

    private JsonObject NodeJson(T3.Object3D o, int depth)
    {
        var j = new JsonObject
        {
            ["path"] = PathOf(o),
            ["name"] = o.name,
            ["type"] = o.type,
            ["id"] = o.id,
            ["depth"] = depth,
            ["children"] = o.children.Count,
            ["visible"] = o.visible,
            ["shown"] = IsShown(o),
        };
        if (CreationSites.OfObject(o)?.Top is { } s)
            j["site"] = s.Where(S.ProjectRoot);
        return j;
    }

    private JsonObject SiteJson(object o)
    {
        var site = CreationSites.OfObject(o);
        if (site?.Top is not { } top)
            return new JsonObject { ["recorded"] = false, ["tracking"] = CreationSites.Enabled };
        return new JsonObject
        {
            ["where"] = top.Where(S.ProjectRoot),
            ["file"] = top.File,
            ["line"] = top.Line,
            ["column"] = top.Column,
            ["count"] = site.Count,
            ["chain"] = new JsonArray(site.Frames.Select(f => (JsonNode)JsonValue.Create($"{f.Method} ({f.Where(S.ProjectRoot)})")!).ToArray()),
        };
    }

    private JsonObject Inspect(T3.Object3D o)
    {
        JsonNode? V(object root, string m)
        {
            try
            {
                return ThreeEdits.ToJson(ThreeEdits.Get(root, m));
            }
            catch { return null; }
        }
        var j = NodeJson(o, 0);
        j["parent"] = o.parent != null ? PathOf(o.parent) : null;
        j["scene"] = SceneOf(o)?.Label;
        j["position"] = V(o, "position");
        j["rotation"] = V(o, "rotation");
        j["scale"] = V(o, "scale");
        j["quaternion"] = V(o, "quaternion");
        j["castShadow"] = o.castShadow;
        j["receiveShadow"] = o.receiveShadow;
        j["frustumCulled"] = o.frustumCulled;
        j["renderOrder"] = o.renderOrder;
        j["layers"] = o.layers.mask;
        j["matrixAutoUpdate"] = o.matrixAutoUpdate;
        try
        {
            j["userData"] = JsonNode.Parse(ThreeInspector.UserDataJson(o.userData));
        }
        catch { }
        j["site"] = SiteJson(o);
        var edited = new JsonObject();
        foreach (var (k, v) in _inspector.Edits.Originals(o))
            edited[k] = ThreeEdits.ToJson(v);
        j["edited"] = edited;
        if (o.GeometryOrNull is { } g)
        {
            var pos = g.getAttribute("position");
            j["geometry"] = new JsonObject
            {
                ["type"] = g.type,
                ["vertices"] = pos?.count ?? 0,
                ["indices"] = g.index?.count,
                ["groups"] = g.groups.Count,
                ["attributes"] = new JsonArray(g.attributes.Select(kv => (JsonNode)JsonValue.Create($"{kv.Key}({kv.Value.itemSize})")!).ToArray()),
                ["site"] = SiteJson(g),
            };
        }
        var mats = new JsonArray();
        var ml = MaterialsOf(o);
        for (int k = 0; k < ml.Count; k++)
        {
            var m = ml[k];
            var mj = new JsonObject { ["type"] = m.type, ["name"] = m.name, ["id"] = m.id, ["path"] = ml.Count > 1 || o is T3.Mesh { materials.Length: > 1 } ? $"material[{k}]" : "material" };
            foreach (var f in new[] { "color", "emissive", "emissiveIntensity", "roughness", "metalness", "opacity", "transparent", "side", "wireframe", "visible", "depthTest", "depthWrite", "alphaTest", "toneMapped", "blending" })
                if (V(m, f) is { } n)
                    mj[f] = n;
            var maps = new JsonObject();
            foreach (var slot in new[] { "map", "normalMap", "roughnessMap", "metalnessMap", "emissiveMap", "aoMap", "alphaMap", "bumpMap", "displacementMap", "envMap", "lightMap", "specularMap", "gradientMap", "matcap" })
                if (MemberValue(m, slot) is T3.Texture t)
                    maps[slot] = $"{(string.IsNullOrWhiteSpace(t.name) ? t.GetType().Name : t.name)} {t.width}×{t.height} #{t.id}";
            if (maps.Count > 0)
                mj["maps"] = maps;
            if (m is T3.ShaderMaterial sm && sm.UniformsObject is { } us)
            {
                var uj = new JsonObject();
                foreach (var name in us.Keys.OrderBy(x => x, StringComparer.Ordinal))
                    uj[name] = V(m, "uniforms." + name);
                mj["uniforms"] = uj;
            }
            var med = new JsonObject();
            foreach (var (kk, vv) in _inspector.Edits.Originals(m))
                med[kk] = ThreeEdits.ToJson(vv);
            if (med.Count > 0)
                mj["edited"] = med;
            mj["site"] = SiteJson(m);
            mats.Add(mj);
        }
        if (mats.Count > 0)
            j["materials"] = mats;
        if (o is T3.Light l)
        {
            var lj = new JsonObject { ["color"] = V(l, "color"), ["intensity"] = V(l, "intensity") };
            foreach (var f in new[] { "distance", "decay", "angle", "penumbra", "groundColor" })
            if (V(l, f) is { } n)
                lj[f] = n;
            if (MemberValue(l, "shadow") is T3.LightShadow)
            {
                lj["shadow.bias"] = V(l, "shadow.bias");
                lj["shadow.radius"] = V(l, "shadow.radius");
            }
            j["light"] = lj;
        }
        if (o is T3.Camera c)
        {
            var cj = new JsonObject { ["near"] = c.near, ["far"] = c.far, ["zoom"] = c.zoom, ["usedForRender"] = Scenes().Any(e => e.Cameras.Contains(c)) };
            if (c is T3.PerspectiveCamera pc)
            {
                cj["fov"] = pc.fov;
                cj["aspect"] = pc.aspect;
            }
            if (c is T3.OrthographicCamera oc)
            {
                cj["left"] = oc.left;
                cj["right"] = oc.right;
                cj["top"] = oc.top;
                cj["bottom"] = oc.bottom;
            }
            j["camera"] = cj;
        }
        if (o is T3.InstancedMesh im)
        {
            var ij = new JsonObject { ["count"] = im.count, ["capacity"] = im.instanceMatrix.count, ["instance"] = Instance };
            if (Instance >= 0 && Instance < im.count)
            {
                ij["position"] = V(im, $"instance[{Instance}].position");
                ij["rotation"] = V(im, $"instance[{Instance}].rotation");
                ij["scale"] = V(im, $"instance[{Instance}].scale");
            }
            j["instanced"] = ij;
        }
        if (o is T3.SkinnedMesh sk)
            j["skin"] = new JsonObject { ["bones"] = sk.skeleton?.bones.Count ?? 0 };
        if (ViewOf(o) is { } view)
        {
            var b = new T3.Box3();
            try
            {
                b.setFromObject(o);
            }
            catch { }
            if (!b.isEmpty())
            {
                var ctr = b.getCenter(new T3.Vector3());
                if (Project(new Vector3((float)ctr.x, (float)ctr.y, (float)ctr.z), view.Cam, view.Rect) is { } sp)
                    j["screen"] = new JsonArray(Math.Round(sp.X, 1), Math.Round(sp.Y, 1));
            }
            j["viewCamera"] = PathOf(view.Cam);
        }
        return j;
    }

    /// <summary>Scripted gizmo drag through the page's camera (like <c>/editor/gizmo</c>): press on a handle, move (dx, dy) px in
    /// 8 steps, release — one undo step.</summary>
    private JsonObject GizmoDrag(IDictionary<string, string> q)
    {
        var o = Target(q);
        if (!ReferenceEquals(Selected, o))
            Select(o, int.TryParse(Q(q, "instance"), out var ii) ? ii : -1);
        var g = S.Viewport.Gizmo;
        if (Q(q, "mode") is { } mode)
            g.Mode = Enum.Parse<GizmoMode>(mode, ignoreCase: true);
        if (Q(q, "local") is { } loc)
            g.Local = loc is "1" or "true";
        if (GizmoFrame() is not { } fr)
            throw new ArgumentException($"{PathOf(o)} is not in a scene the page renders: no camera to drag it through");
        var (proxy, cam, rect) = fr;
        var origin = rect.Min;   // page px (= viewport logical px)
        int w = (int)rect.W, h = (int)rect.H;
        var start = g.HandlePoint(proxy, cam, origin, w, h, Q(q, "handle") ?? "x") ?? throw new ArgumentException("the handle is off screen");
        var d = new Vector2(F(q, "dx") ?? 0, F(q, "dy") ?? 0);
        bool snap = Q(q, "snap") is "1" or "true";
        var before = ThreeXform.Of(o, Instance);
        g.UndoHandledElsewhere = proxy;
        g.Step(proxy, cam, origin, w, h, true, new Gizmo.Input { Mouse = start, Down = true, Pressed = true, Snap = snap });
        if (!g.Dragging)
            throw new ArgumentException($"no handle under {start} (is the gizmo mode right?)");
        for (int i = 1; i <= 8; i++)
        {
            g.Step(proxy, cam, origin, w, h, true, new Gizmo.Input { Mouse = start + d * (i / 8f), Down = true, Snap = snap });
            ProxyMoved(o);
        }
        g.Step(proxy, cam, origin, w, h, true, new Gizmo.Input { Mouse = start + d, Down = false, Snap = snap });
        ProxyMoved(o);
        var after = ThreeXform.Of(o, Instance);
        if (!after.Same(before))
        {
            var label = g.Mode switch
            {
                GizmoMode.Rotate => "Rotate",
                GizmoMode.Scale => "Scale",
                _ => "Move"
            };
            S.Undo.Push(new ThreeXformCommand(this, o, Instance, before, after, $"{label} {Segment(o)}"), execute: false);
            _inspector.Edits.NoteOriginal(o, Instance >= 0 ? $"instance[{Instance}]" : "transform", before);
        }
        RedrawIfPaused();
        return new JsonObject
        {
            ["path"] = PathOf(o),
            ["mode"] = g.Mode.ToString(),
            ["instance"] = Instance,
            ["before"] = ThreeEdits.ToJson(before),
            ["after"] = ThreeEdits.ToJson(after),
            ["moved"] = !after.Same(before),
            ["undo"] = S.Undo.History.Count,
        };
    }
}
