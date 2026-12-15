using System.Globalization;
using System.Numerics;
using System.Text.Json.Nodes;
using Silk.NET.OpenGL;

namespace BdvEngine.Editor;

/// <summary>
/// The editor's HTTP endpoints (served by the editor host: <c>http://localhost:PORT/editor/&lt;cmd&gt;?…</c>), so an agent
/// drives the editor exactly like a person. Runs on the main thread between frames. Every response is JSON with
/// <c>ok</c>; errors come back as <c>{"ok":false,"error":…}</c>.
/// <code>
/// tree?filter=&amp;path=&amp;depth=&amp;limit=      select?path= | ?x=&amp;y= | ?id=     inspect?path=
/// set?path=&amp;member=&amp;value=   get?path=&amp;member=    undo  redo   play  pause  step?n=   timescale?value=
/// camera?mode=game|editor&amp;target=x,y,z&amp;distance=&amp;yaw=&amp;pitch=&amp;top=0|1&amp;frame=1
/// screenshot?out=/abs.png&amp;what=viewport|editor     console?n=&amp;links=1&amp;gaps=1&amp;clear=1&amp;show=gaps,errors&amp;filter=     source?file=&amp;line=&amp;radius=[&amp;col=[&amp;def=1]] | ?path= | ?type=
/// context?path=    owners?path=    state    stats    reveal?path=   layout?reset=1
/// </code>
/// Scene authoring, standard projects, play mode and game extensions: see EditorApi.Authoring.cs.
/// </summary>
public sealed partial class EditorApi
{
    private readonly EditorShell _s;
    public EditorApi(EditorShell s) => _s = s;

    public string Handle(string cmd, IDictionary<string, string> q)
    {
        try
        {
            var j = Dispatch(cmd.Trim('/').ToLowerInvariant(), q);
            j["ok"] ??= true;
            return j.ToJsonString();
        }
        catch (Exception e)
        {
            var inner = e is System.Reflection.TargetInvocationException { InnerException: { } ie } ? ie : e;
            return new JsonObject { ["ok"] = false, ["error"] = inner.Message }.ToJsonString();
        }
    }

    private static string? Q(IDictionary<string, string> q, string k) => q.TryGetValue(k, out var v) ? v : null;
    private static int? I(IDictionary<string, string> q, string k) => int.TryParse(Q(q, k), out var v) ? v : null;
    private static float? F(IDictionary<string, string> q, string k) => float.TryParse(Q(q, k), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;

    private SimObject Node(IDictionary<string, string> q, bool fallbackToSelection = true)
    {
        var p = Q(q, "path") ?? Q(q, "node");
        if (p != null)
            return NodePaths.Find(_s.World, p) ?? throw new ArgumentException($"no node at '{p}'");
        if (I(q, "id") is int id)
            return NodePaths.FindById(_s.World.Scene.Root, id) ?? throw new ArgumentException($"no node with id {id}");
        if (fallbackToSelection && _s.Selected != null)
            return _s.Selected;
        throw new ArgumentException("path= is required (or select a node first)");
    }

    private JsonObject Dispatch(string cmd, IDictionary<string, string> q)
    {
        switch (cmd)
        {
            case "" or "help":
                return new JsonObject
                {
                    ["endpoints"] = "tree select inspect set get undo redo play pause step timescale camera screenshot console source context owners state stats reveal layout reload (Ctrl+R) · buffer/* (code editor) · edits/* overrides/* (saving inspector edits)",
                    ["authoring"] = AuthoringHelp,
                };
            case "state":
                return State();
            case "stats":
                return Stats();
            case "tree":
                return Tree(q);
            case "select":
            case "pick":
                {
                    SimObject? n;
                    if (F(q, "x") is float x && F(q, "y") is float y)
                        n = _s.Viewport.PickAt(new Vector2(x, y), exact: Q(q, "exact") is "1" or "true");
                    else
                    {
                        n = Node(q, fallbackToSelection: false);
                        _s.Select(n, I(q, "instance") ?? -1);
                    }
                    if (Q(q, "frame") is "1" or "true")
                        _s.Viewport.FrameSelected();
                    return new JsonObject { ["selected"] = n != null ? NodePaths.PathOf(n) : null, ["name"] = n?.Name, ["instance"] = _s.SelectedInstance };
                }
            case "inspect":
                return Inspect(Node(q));
            case "get":
                {
                    var n = Node(q);
                    var acc = MemberPath.Resolve(_s, n, Q(q, "member") ?? throw new ArgumentException("member= is required"));
                    return new JsonObject { ["path"] = NodePaths.PathOf(n), ["member"] = acc.Label, ["type"] = acc.Type.Name, ["value"] = MemberPath.ToJson(acc.Get()), ["writable"] = acc.Set != null };
                }
            case "set":
                {
                    var n = Node(q);
                    var member = Q(q, "member") ?? throw new ArgumentException("member= is required");
                    var acc = MemberPath.Resolve(_s, n, member);
                    if (acc.Set == null)
                        throw new ArgumentException($"{acc.Label} is read-only");
                    var text = Q(q, "value") ?? throw new ArgumentException("value= is required");
                    var old = acc.Get();
                    var val = MemberPath.Parse(text, acc.Type, _s);
                    if (acc.Key is ValueTuple<object?, string> { Item1: Material mat, Item2: "Color" or "ColorLinear" })
                    {
                        var before = MaterialColorCommand.Capture(mat);
                        acc.Set(val);
                        _s.Undo.Push(new MaterialColorCommand(mat, before, MaterialColorCommand.Capture(mat)) { Node = n }, execute: false);
                    }
                    else
                        _s.Undo.Push(new SetValueCommand($"Set {acc.Label}", acc.Set, old, val) { Node = n, Target = acc.Key is ValueTuple<object?, string> kt ? kt.Item1 : null, Path = member });
                    return new JsonObject { ["path"] = NodePaths.PathOf(n), ["member"] = acc.Label, ["old"] = MemberPath.ToJson(old), ["new"] = MemberPath.ToJson(acc.Get()), ["undo"] = _s.Undo.History.Count };
                }
            case "undo":
                {
                    var c = _s.Undo.Undo();
                    return new JsonObject { ["undone"] = c?.Label, ["remaining"] = _s.Undo.History.Count };
                }
            case "redo":
                {
                    var c = _s.Undo.Redo();
                    return new JsonObject { ["redone"] = c?.Label };
                }
            case "play":
                if (_s.PlayState == EditorPlayState.Edit)
                {
                    if (!_s.StartPlay())
                        throw new InvalidOperationException("play failed (see /editor/console)");
                }
                else
                    _s.Playing = true;
                return State();
            case "pause":
                _s.Playing = false;
                return State();
            case "step":
                {
                    int n = Math.Clamp(I(q, "n") ?? 1, 1, 10_000);
                    _s.Playing = false;
                    long before = _s.GameTicks;
                    _s.StepNow(n);
                    var st = State();
                    st["stepped"] = _s.GameTicks - before;
                    return st;
                }
            case "timescale":
                _s.TimeScale = MathF.Max(0, F(q, "value") ?? F(q, "v") ?? 1f);
                return State();
            case "camera":
                return Camera(q);
            case "reveal":
                {
                    var n = Node(q);
                    _s.Select(n);
                    _s.Viewport.FrameSelected();
                    return State();
                }
            case "screenshot":
                return Screenshot(q);
            case "console":
                {
                    if (Q(q, "clear") is "1" or "true")
                        _s.Console.Clear();   // the Console and the run-time console (JsDiag)
                    if (Q(q, "show") != null || Q(q, "filter") != null)
                        _s.Console.ShowOnly(Q(q, "show"), Q(q, "filter"));   // the panel's categories / filter
                    int n = I(q, "n") ?? 200;
                    var arr = new JsonArray();
                    var links = Q(q, "links") is "1" or "true" ? new JsonArray() : null;
                    foreach (var l in _s.Console.Tail(n))
                    {
                        arr.Add(l);
                        // the lines the Console turns into links (compiler errors, stack frames: .cs, and .ts for TypeScript scripts)
                        if (links != null && ConsolePanel.Diagnose(l) is { File: { } f } d)
                            links.Add(new JsonObject { ["text"] = l, ["file"] = f, ["resolved"] = _s.ResolveSource(f), ["line"] = d.Line, ["col"] = d.Col, ["level"] = d.Level });
                    }
                    // gaps=1: the Gaps category (graceful engine gaps of compiled TypeScript, docs/TSNET.md §12) as the panel shows it
                    var gaps = Q(q, "gaps") is "1" or "true" ? _s.Console.GapsJson() : null;
                    return new JsonObject { ["lines"] = arr, ["errors"] = _s.Console.ErrorCount, ["gapCount"] = _s.Console.GapCount, ["links"] = links, ["gaps"] = gaps };
                }
            case "source":
                return Source(q);
            case "context":
                return new JsonObject { ["markdown"] = ContextExport.Build(_s, Q(q, "path") != null ? Node(q) : _s.Selected, Q(q, "path") != null ? null : _s.InspectedObject) };
            case "owners":
                {
                    var n = Node(q);
                    if (!_s.Refs.Built || Q(q, "refresh") is "1" or "true")
                        _s.Refs.Build(_s);
                    var arr = new JsonArray();
                    var related = new JsonArray();
                    foreach (var o in _s.Refs.OwnersOf(n))
                    {
                        arr.Add(new JsonObject { ["type"] = o.Holder.GetType().FullName, ["via"] = o.Via, ["target"] = NodePaths.PathOf(o.Target), ["path"] = o.Path, ["values"] = MemberPath.Members(_s, o.Holder, 40) });
                        foreach (var (rp, rv) in _s.Refs.RelatedByKey(o.Path, o.Holder).Take(4))
                            related.Add(new JsonObject { ["type"] = rv.GetType().FullName, ["path"] = rp, ["values"] = MemberPath.Members(_s, rv, 40) });
                    }
                    return new JsonObject { ["path"] = NodePaths.PathOf(n), ["owners"] = arr, ["sameKey"] = related };
                }
            case "focus":
            case "panel":
                {
                    var name = (Q(q, "panel") ?? Q(q, "name") ?? "").ToLowerInvariant();
                    _s.FocusPanel(name);
                    return new JsonObject { ["focused"] = name };
                }
            case "gizmo":
                return GizmoDrag(q);
            case "follow":
                {
                    // inspect the object behind a node: kind=owner (holder of the node) | related (same key in another map) | link
                    var n = Node(q);
                    if (!_s.Refs.Built)
                        _s.Refs.Build(_s);
                    int idx = I(q, "index") ?? 0;
                    var kind = Q(q, "kind") ?? "related";
                    object? target = kind switch
                    {
                        "owner" => _s.Refs.OwnersOf(n).Select(o => o.Holder).ElementAtOrDefault(idx),
                        "link" => _s.Model.Links(n).Select(l => l.Value).ElementAtOrDefault(idx),
                        _ => _s.Refs.OwnersOf(n).SelectMany(o => _s.Refs.RelatedByKey(o.Path, o.Holder)).Select(r => r.Value).ElementAtOrDefault(idx),
                    };
                    if (target == null)
                        throw new ArgumentException($"no {kind} #{idx} for {n.Name}");
                    _s.Select(n);
                    _s.InspectObject(target);
                    return new JsonObject { ["inspecting"] = target.GetType().FullName, ["path"] = _s.Refs.PathOf(target), ["values"] = MemberPath.Members(_s, target, 60) };
                }
            case "layout":
                if (Q(q, "reset") is "1" or "true")
                {
                    EditorSettings.WriteLayout("");
                    _s.Host?.Store?.Remove("layout");
                }
                return new JsonObject { ["note"] = "layout reset takes effect on the next reload (View > Reset Layout applies it now)" };
            case "save":
                {
                    bool ok = _s.SaveScene(Q(q, "path"));
                    return new JsonObject { ["ok"] = ok };
                }
            case "reload":
                {
                    _s.RequestReload();
                    return new JsonObject { ["reloading"] = _s.Host != null };
                }   // [editor-save] Ctrl+R
            case "setstatic":   // [editor-save] a static member, as the Objects panel edits it (undoable; Ctrl+S saves it)
                {
                    var tn = Q(q, "type") ?? throw new ArgumentException("type= is required");
                    // the game's own assemblies (a Sketch.Run program's Game is the engine's): this run's load context first
                    var alc = System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(typeof(EditorApi).Assembly);
                    var t = AuthoringOverrides.FindStaticType(tn)
                            ?? (alc?.Assemblies ?? AppDomain.CurrentDomain.GetAssemblies()).Where(a => !a.IsDynamic && a != typeof(EditorApi).Assembly)
                               .SelectMany(a => { try { return a.GetTypes(); } catch { return Array.Empty<Type>(); } }).FirstOrDefault(x => x.FullName == tn || x.Name == tn)
                            ?? throw new ArgumentException($"no type {tn} in the game");
                    var mn = Q(q, "member") ?? throw new ArgumentException("member= is required");
                    var m = MemberCache.Statics(t).FirstOrDefault(x => string.Equals(x.Name, mn, StringComparison.OrdinalIgnoreCase)) ?? throw new ArgumentException($"{t.Name} has no static {mn}");
                    if (!m.CanWrite)
                        throw new ArgumentException($"{t.Name}.{m.Name} is read-only");
                    var old = m.Get(null);
                    var val = MemberPath.Parse(Q(q, "value") ?? throw new ArgumentException("value= is required"), m.Type, _s);
                    _s.Undo.Push(new SetValueCommand($"Set {t.Name}.{m.Name}", v => m.Set(null, v), old, val) { Key = (t, m.Name) });
                    return new JsonObject { ["type"] = t.FullName, ["member"] = m.Name, ["old"] = MemberPath.ToJson(old), ["new"] = MemberPath.ToJson(m.Get(null)) };
                }
            case "delete":
                {
                    var n = Node(q);
                    _s.Select(n);
                    _s.DeleteSelected();
                    return new JsonObject { ["deleted"] = n.Name };
                }
            case "duplicate":
                {
                    var n = Node(q);
                    _s.Select(n);
                    var c = _s.DuplicateSelected();
                    return new JsonObject { ["copy"] = c != null ? NodePaths.PathOf(c) : null };
                }
            default:
                return Authoring(cmd, q) ?? EditorApiRoutes.Dispatch(_s, cmd, q)   // editor authoring routes, then [hook] feature-panel routes
                ?? throw new ArgumentException($"unknown editor endpoint '{cmd}' (try /editor/help)");
        }
    }

    /// <summary>Scripted gizmo drag: <c>gizmo?path=&amp;mode=translate|rotate|scale&amp;handle=x|y|z|xz|center&amp;dx=&amp;dy=&amp;snap=0|1</c> —
    /// press on the handle, move the mouse by (dx, dy) viewport pixels in 8 steps, release. One undo step, like a hand drag.</summary>
    private JsonObject GizmoDrag(IDictionary<string, string> q)
    {
        var n = Node(q);
        if (_s.IsSelected(n) && _s.Selection.Count > 1)
            _s.SetPrimary(n);   // a multi-selection moves together
        else
            _s.Select(n);
        var g = _s.Viewport.Gizmo;
        if (Q(q, "mode") is { } mode)
            g.Mode = Enum.Parse<GizmoMode>(mode, ignoreCase: true);
        if (Q(q, "local") is { } loc)
            g.Local = loc is "1" or "true";
        var cam = _s.Viewport.ActiveCamera;
        var (w, h) = _s.Viewport.LogicalSize;
        var origin = Vector2.Zero;
        var start = g.HandlePoint(n, cam, origin, w, h, Q(q, "handle") ?? "x") ?? throw new ArgumentException("the handle is off screen");
        var d = new Vector2(F(q, "dx") ?? 0, F(q, "dy") ?? 0);
        bool snap = Q(q, "snap") is "1" or "true";
        var before = TransformState.Of(n.Transform);
        g.Step(n, cam, origin, w, h, true, new Gizmo.Input { Mouse = start, Down = true, Pressed = true, Snap = snap });
        if (!g.Dragging)
            throw new ArgumentException($"no handle under {start} (is the gizmo mode right?)");
        for (int i = 1; i <= 8; i++)
            g.Step(n, cam, origin, w, h, true, new Gizmo.Input { Mouse = start + d * (i / 8f), Down = true, Snap = snap });
        g.Step(n, cam, origin, w, h, true, new Gizmo.Input { Mouse = start + d, Down = false, Snap = snap });
        var t = n.Transform;
        return new JsonObject
        {
            ["path"] = NodePaths.PathOf(n),
            ["mode"] = g.Mode.ToString(),
            ["before"] = new JsonObject { ["position"] = MemberPath.ToJson(before.Position), ["rotation"] = MemberPath.ToJson(EulerMath.LocalRotation(new Transform { Rotation = before.Rotation, Orientation = before.Orientation, UseOrientation = before.UseOrientation })), ["scale"] = MemberPath.ToJson(before.Scale) },
            ["after"] = new JsonObject { ["position"] = MemberPath.ToJson(t.Position), ["rotation"] = MemberPath.ToJson(EulerMath.LocalRotation(t)), ["scale"] = MemberPath.ToJson(t.Scale) },
            ["undo"] = _s.Undo.History.Count,
        };
    }

    private JsonObject State()
    {
        var vp = _s.Viewport;
        return new JsonObject
        {
            ["playing"] = _s.Playing,
            ["timeScale"] = _s.TimeScale,
            ["ticks"] = _s.GameTicks,
            ["gameTime"] = Math.Round(_s.GameTime, 3),
            ["frame"] = _s.Frame,
            ["selection"] = _s.Selected != null ? NodePaths.PathOf(_s.Selected) : null,
            ["instance"] = _s.SelectedInstance,
            ["inspecting"] = _s.InspectedObject?.GetType().FullName,
            ["camera"] = vp.UsingGameCamera ? "game" : vp.TopDown ? "editor-top" : "editor",
            ["viewport"] = $"{vp.LogicalSize.X}x{vp.LogicalSize.Y}",
            ["nodes"] = _s.Tree.TotalNodes,
            ["fps"] = _s.Stats.Fps,
            ["undo"] = _s.Undo.History.Count,
            ["active"] = _s.Active,
            ["project"] = _s.ProjectRoot,
            ["model"] = _s.Model.Name,
            ["mode"] = _s.PlayState.ToString().ToLowerInvariant(),
            ["scene"] = _s.PlayState == EditorPlayState.Play ? _s._play?.EditScene.SceneFilePath : _s.Model.ScenePath(_s.World),
            ["dirty"] = _s.SceneDirty,
            ["selectionCount"] = _s.Selection.Count,
            ["shading"] = vp.Shading.ToString().ToLowerInvariant(),
            ["input"] = new JsonObject
            {
                ["mode"] = vp.GameInputMode ? "game" : "editor",
                ["gameMouse"] = vp.GameHasMouse,
                ["gameKeyboard"] = vp.GameHasKeyboard,
                ["hovered"] = vp.Hovered,
                ["cursorLocked"] = InputManager.CursorLocked,
            },
        };
    }

    private JsonObject Stats()
    {
        var j = State();
        j["lastFrameMs"] = Math.Round(_s.LastFrameMs, 2);
        j["updateMs"] = Math.Round(_s.UpdateMs, 2);
        j["gameRenderMs"] = Math.Round(_s.Viewport.GameRenderMs, 2);
        j["uiMs"] = Math.Round(_s.UiBuildMs, 2);
        j["presentMs"] = Math.Round(_s.Host?.PresentMs ?? 0, 2);
        j["drawCalls"] = _s.Engine.EditorGameDrawCalls;
        j["creationSites"] = new JsonObject
        {
            ["enabled"] = CreationSites.Enabled,
            ["captured"] = CreationSites.Captured,
            ["unique"] = CreationSites.Unique,
            ["totalMs"] = Math.Round(CreationSites.TotalMs, 1),
            ["avgMicros"] = Math.Round(CreationSites.AvgMicros, 2),
            ["sampledOut"] = CreationSites.Skipped,
        };
        return j;
    }

    private JsonObject Tree(IDictionary<string, string> q)
    {
        var filter = Q(q, "filter") ?? "";
        int limit = Math.Clamp(I(q, "limit") ?? 500, 1, 100_000);
        int maxDepth = I(q, "depth") ?? (filter.Length > 0 ? 64 : 3);
        var start = Q(q, "path") is { } p ? NodePaths.Find(_s.World, p) ?? throw new ArgumentException($"no node at '{p}'") : null;
        var arr = new JsonArray();
        int total = 0, matched = 0;
        Func<SimObject, bool> pred = n => true;
        if (filter.Length > 0)
        {
            if (filter.StartsWith("t:") || filter.StartsWith("type:"))
            {
                var t = filter[(filter.IndexOf(':') + 1)..];
                pred = n => n.Components.Any(c => c.GetType().Name.Contains(t, StringComparison.OrdinalIgnoreCase)) || n.Behaviors.Any(b => b.GetType().Name.Contains(t, StringComparison.OrdinalIgnoreCase));
            }
            else if (filter.StartsWith("site:"))
            {
                var t = filter[5..];
                pred = n => CreationSites.Of(n) is { } s && s.Frames.Any(f => f.Method.Contains(t, StringComparison.OrdinalIgnoreCase) || (f.File?.Contains(t, StringComparison.OrdinalIgnoreCase) ?? false));
            }
            else
                pred = n => n.Name.Contains(filter, StringComparison.OrdinalIgnoreCase);
        }
        void Walk(SimObject n, int depth)
        {
            foreach (var c in n.Children)
            {
                total++;
                bool m = pred(c);
                if (m && matched < limit)
                {
                    matched++;
                    var o = new JsonObject
                    {
                        ["path"] = NodePaths.PathOf(c),
                        ["name"] = c.Name,
                        ["id"] = c.Id,
                        ["depth"] = depth,
                        ["children"] = c.Children.Count,
                        ["visible"] = c.Visible,
                    };
                    if (c.Components.Count > 0)
                        o["components"] = new JsonArray(c.Components.Select(x => (JsonNode)x.GetType().Name).ToArray());
                    if (c.Behaviors.Count > 0)
                        o["behaviors"] = new JsonArray(c.Behaviors.Select(x => (JsonNode)x.GetType().Name).ToArray());
                    if (CreationSites.Of(c)?.Top is { } top)
                        o["site"] = top.Where(_s.ProjectRoot);
                    if (_s.IsToolBuilt(c))
                        o["toolBuilt"] = true;
                    arr.Add(o);
                }
                else if (m)
                    matched++;
                if (depth + 1 < maxDepth || filter.Length > 0)
                    Walk(c, depth + 1);
            }
        }
        if (start != null)
            Walk(start, 0);
        else
        {
            Walk(_s.World.Scene.Root, 0);
            Walk(_s.World.Scene.Overlay, 0);
        }
        return new JsonObject { ["total"] = NodePaths.Count(start ?? _s.World.Scene.Root) - 1, ["walked"] = total, ["matched"] = matched, ["nodes"] = arr };
    }

    private JsonObject Inspect(SimObject n)
    {
        var t = n.Transform;
        var j = new JsonObject
        {
            ["path"] = NodePaths.PathOf(n),
            ["name"] = n.Name,
            ["id"] = n.Id,
            ["visible"] = n.Visible,
            ["parent"] = n.Parent is { Parent: not null } p ? NodePaths.PathOf(p) : null,
            ["children"] = new JsonArray(n.Children.Take(50).Select(c => (JsonNode)c.Name).ToArray()),
            ["childCount"] = n.Children.Count,
            ["transform"] = new JsonObject
            {
                ["position"] = MemberPath.ToJson(t.Position),
                ["rotation"] = MemberPath.ToJson(t.Rotation),
                ["scale"] = MemberPath.ToJson(t.Scale),
                ["useOrientation"] = t.UseOrientation,
                ["orientation"] = MemberPath.ToJson(t.Orientation),
                ["worldPosition"] = MemberPath.ToJson(n.WorldMatrix.Translation),
            },
        };
        if (CreationSites.Of(n) is { } site)
        {
            j["creation"] = new JsonObject
            {
                ["file"] = site.Top?.File,
                ["line"] = site.Top?.Line,
                ["where"] = site.Top?.Where(_s.ProjectRoot),
                ["describe"] = site.Describe(_s.ProjectRoot),
                ["chain"] = new JsonArray(site.Frames.Select(f => (JsonNode)new JsonObject { ["method"] = f.Method, ["file"] = f.File, ["line"] = f.Line }).ToArray()),
                ["count"] = site.Count,
            };
        }
        if (_s.Model.InstanceOf(n) is { } inst)
            j["instance"] = new JsonObject { ["path"] = inst.Path, ["kind"] = inst.Kind, ["root"] = NodePaths.PathOf(inst.Root) };
        if (_s.IsToolBuilt(n))
            j["toolBuilt"] = true;   // edit mode: built by a [Tool] / @Tool script, not in the scene file (orange in the tree)
        var groups = _s.Model.Groups(n);
        if (groups.Count > 0)
            j["groups"] = new JsonArray(groups.Select(g => (JsonNode)g).ToArray());
        var comps = new JsonArray();
        foreach (var sc in _s.Model.Scripts(n))
        {
            var c = new JsonObject { ["type"] = sc.Instance.GetType().Name, ["title"] = sc.Title, ["kind"] = sc.Kind.ToString().ToLowerInvariant() };
            if (sc.Kind != ScriptKind.Component && SourceIndex.FindType(_s, sc.Instance.GetType().Name) is { } src && src.File.StartsWith(_s.ProjectRoot, StringComparison.Ordinal))
                c["source"] = $"{CreationSites.Relative(src.File, _s.ProjectRoot)}:{src.Line}";   // a TS script: its .ts
            switch (sc.Instance)
            {
                case MeshComponent mc:
                    c["mesh"] = MemberPath.ToJson(mc.Mesh);
                    c["material"] = MaterialJson(mc.Material);
                    break;
                case SkinnedMeshComponent smc:
                    c["mesh"] = MemberPath.ToJson(smc.Mesh);
                    c["material"] = MaterialJson(smc.Material);
                    c["joints"] = smc.Skin.JointCount;
                    break;
                case InstancedMeshComponent imc:
                    c["mesh"] = MemberPath.ToJson(imc.Mesh);
                    c["material"] = MaterialJson(imc.Material);
                    c["count"] = imc.Count;
                    break;
                default:
                    c["members"] = MemberPath.Members(_s, sc.Instance);
                    break;
            }
            comps.Add(c);
        }
        j["components"] = comps;
        var links = new JsonArray();
        foreach (var kv in _s.Model.Links(n))
            links.Add(new JsonObject { ["label"] = kv.Key, ["type"] = kv.Value.GetType().FullName, ["values"] = MemberPath.Members(_s, kv.Value, 40) });
        if (links.Count > 0)
            j["links"] = links;
        return j;
    }

    private JsonObject MaterialJson(Material m)
    {
        var j = MemberPath.Members(_s, m, 60);
        j["name"] = m.Name;
        j["color"] = MemberPath.ToJson(m.Color);
        j["colorLinear"] = MemberPath.ToJson(m.ColorLinear);
        j["metallic"] = Math.Round(m.Metallic, 4);
        j["roughness"] = Math.Round(m.Roughness, 4);
        j["emissive"] = MemberPath.ToJson(m.Emissive);
        j["side"] = m.Side.ToString();
        j["diffuseMap"] = m.DiffuseTexture?.Name;
        return j;
    }

    private JsonObject Camera(IDictionary<string, string> q)
    {
        var vp = _s.Viewport;
        if (Q(q, "mode") is { } mode)
        {
            if (mode == "game")
                vp.UseGameCamera();
            else
                vp.UseEditorCamera();
        }
        if (Q(q, "target") is { } t)
        {
            vp.UseEditorCamera();
            var f = (Vector3)MemberPath.Parse(t, typeof(Vector3))!;
            vp.Target = f;
        }
        if (F(q, "distance") is float d)
        {
            vp.UseEditorCamera();
            vp.Distance = MathF.Max(0.05f, d);
        }
        if (F(q, "yaw") is float yaw)
        {
            vp.UseEditorCamera();
            vp.Yaw = yaw * EulerMath.Deg2Rad;
        }
        if (F(q, "pitch") is float pitch)
        {
            vp.UseEditorCamera();
            vp.Pitch = Math.Clamp(pitch * EulerMath.Deg2Rad, -1.5707f, 1.5707f);
        }
        if (Q(q, "top") is { } top && (top is "1" or "true") != vp.TopDown)
            vp.ToggleTopDown();
        if (Q(q, "frame") is "1" or "true")
            vp.FrameSelected();
        else if (Q(q, "frame") is "scene" && _s.Model.EditedSceneRoot(_s.World) is { } sceneRoot)
            vp.FrameAll(sceneRoot);
        vp.ApplyEditorCamera();
        var cam = vp.ActiveCamera;
        return new JsonObject
        {
            ["mode"] = vp.UsingGameCamera ? "game" : "editor",
            ["topDown"] = vp.TopDown,
            ["position"] = MemberPath.ToJson(cam.Position),
            ["target"] = MemberPath.ToJson(cam.Target),
            ["orbitTarget"] = MemberPath.ToJson(vp.Target),
            ["distance"] = Math.Round(vp.Distance, 3),
            ["yawDeg"] = Math.Round(vp.Yaw * EulerMath.Rad2Deg, 2),
            ["pitchDeg"] = Math.Round(vp.Pitch * EulerMath.Rad2Deg, 2),
        };
    }

    private JsonObject Source(IDictionary<string, string> q)
    {
        string? file = Q(q, "file");
        int line = I(q, "line") ?? 1;
        if (file == null && Q(q, "type") is { } typeName)
        {
            // where a script/resource class is declared: a TypeScript class resolves to its .ts (never obj/tsnet/*.cs)
            var src = TypeSource(typeName, Q(q, "show") is "1" or "true");
            file = src["file"]!.ToString();
            line = src["line"]!.GetValue<int>();
        }
        if (file == null)
        {
            var n = Node(q);
            var site = CreationSites.Of(n);
            for (var a = n.Parent; site == null && a != null; a = a.Parent)
                site = CreationSites.Of(a);
            if (site?.Top is not { File: not null } top)
                throw new ArgumentException($"no creation site for {n.Name}");
            file = top.File;
            line = top.Line;
        }
        file = _s.ResolveSource(file) ?? file;
        int radius = I(q, "radius") ?? 20;
        var lines = SourcePanel.ReadLines(file) ?? throw new ArgumentException($"can't read {file}");
        int a0 = Math.Max(1, line - radius), b0 = Math.Min(lines.Length, line + radius);
        var arr = new JsonArray();
        for (int i = a0; i <= b0; i++)
            arr.Add($"{i,5}{(i == line ? ">" : " ")} {lines[i - 1]}");
        if (Q(q, "show") is "1" or "true")
            _s.Source.Show(file, line);
        var res = new JsonObject { ["file"] = file, ["relative"] = CreationSites.Relative(file, _s.ProjectRoot), ["line"] = line, ["from"] = a0, ["to"] = b0, ["lines"] = arr };

        // what the Source panel shows when the mouse rests on a name (&col=, 1-based) / does on Ctrl+click (&def=1)
        if (I(q, "col") is int col && line >= 1 && line <= lines.Length)
        {
            var text = lines[line - 1];
            int i = Math.Clamp(col - 1, 0, Math.Max(0, text.Length - 1)), a = i, b = i;
            while (a > 0 && (char.IsLetterOrDigit(text[a - 1]) || text[a - 1] == '_'))
                a--;
            while (b < text.Length && (char.IsLetterOrDigit(text[b]) || text[b] == '_'))
                b++;
            var spot = new SourceSpot(file, line, a + 1, text[a..b]);
            res["word"] = spot.Word;
            if (Q(q, "def") is "1" or "true")
                res["definition"] = _s.Source.CtrlClick?.Invoke(spot) ?? false;
            else if (_s.Source.HoverInfo is { } hover)
            {
                string? tip = null;
                static bool Pending(string? t) => t is { Length: > 0 } && "◐◓◑◒".Contains(t[^1]);
                for (int k = 0; k < 300; k++)   // the hook answers "word ◐" until the code index has the answer
                {
                    tip = hover(spot);
                    if (!Pending(tip))
                        break;
                    Thread.Sleep(50);
                }
                res["hover"] = tip;
            }
        }
        res["panel"] = new JsonObject { ["file"] = _s.Source.File, ["line"] = _s.Source.Line };   // what the Source panel shows now
        return res;
    }

    /// <summary>The last rendered viewport (the game's picture) or the whole editor window, as a PNG.</summary>
    private unsafe JsonObject Screenshot(IDictionary<string, string> q)
    {
        var outPath = Q(q, "out") ?? Path.Combine(Path.GetTempPath(), $"bdv-editor-{DateTime.Now:HHmmss}.png");
        outPath = Path.GetFullPath(outPath);
        bool editor = (Q(q, "what") ?? "viewport") is "editor" or "window" or "all";
        var gl = Gfx.Ctx;   // [wave 3 editor] GL or WebGPU
        uint fbo;
        int w, h;
        if (editor)
        {
            fbo = Gfx.DefaultFramebuffer;
            w = Gfx.FramebufferWidth;
            h = Gfx.FramebufferHeight;
        }
        else
        {
            fbo = _s.Viewport.Fbo;
            w = _s.Viewport.FbW;
            h = _s.Viewport.FbH;
        }
        if (w <= 0 || h <= 0)
            throw new InvalidOperationException("nothing rendered yet");
        var px = new byte[w * h * 4];
        gl.BindFramebuffer(FramebufferTarget.ReadFramebuffer, fbo);
        gl.PixelStore(PixelStoreParameter.PackAlignment, 4);
        fixed (byte* p = px)
            gl.ReadPixels(0, 0, (uint)w, (uint)h, PixelFormat.Rgba, PixelType.UnsignedByte, p);
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, Gfx.DefaultFramebuffer);
        var flipped = new byte[px.Length];
        int stride = w * 4;
        for (int row = 0; row < h; row++)
            Array.Copy(px, (h - 1 - row) * stride, flipped, row * stride, stride);
        for (int i = 3; i < flipped.Length; i += 4)
            flipped[i] = 255;
        Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
        PngWriter.SavePng(outPath, w, h, flipped);
        // a cheap "is anything there" measure: luminance std-dev on a sparse grid
        double sum = 0, sum2 = 0;
        int n = 0;
        for (int y = 0; y < h; y += 7)
        for (int x = 0; x < w; x += 7)
        {
            int o = (y * w + x) * 4;
            double l = 0.2126 * flipped[o] + 0.7152 * flipped[o + 1] + 0.0722 * flipped[o + 2];
            sum += l;
            sum2 += l * l;
            n++;
        }
        double mean = sum / Math.Max(1, n), std = Math.Sqrt(Math.Max(0, sum2 / Math.Max(1, n) - mean * mean));
        return new JsonObject { ["path"] = outPath, ["width"] = w, ["height"] = h, ["what"] = editor ? "editor" : "viewport", ["mean"] = Math.Round(mean, 2), ["stddev"] = Math.Round(std, 2) };
    }
}
