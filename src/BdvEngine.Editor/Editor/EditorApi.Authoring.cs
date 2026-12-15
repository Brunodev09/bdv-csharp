using System.Numerics;
using System.Text.Json.Nodes;

namespace BdvEngine.Editor;

// HTTP endpoints for scene authoring, standard projects, play mode and game extensions. Same conventions as
// EditorApi.cs: GET /editor/<cmd>?…, JSON back with "ok". Every edit is undoable and marks the scene dirty.
public sealed partial class EditorApi
{
    private const string AuthoringHelp =
        "stop  mode  open?scene=  scene (current, dirty)  save?path=  addnode?parent=&name=&script=  " +
        "scripts?path=  script?path=&add=Type|remove=Type  signals?path=  connect?path=&signal=&to=&method=&deferred=&oneshot=  " +
        "disconnect?path=&signal=&to=&method=  group?path=&add=|remove=  instance?scene=&parent=&at=x,y,z  overrides?path=  " +
        "revert?path=&member=all|position|rotation|scale|script.<key>|visible  unpack?path=  copy?path=  paste?parent=  " +
        "multiselect?paths=a;b  box?x0=&y0=&x1=&y1=  drop?path=  snap?grid=0|1&surface=0|1&move=&rotate=  viewmode?shading=lit|unlit|wireframe  " +
        "project  project/input?action=&bindings=A,Space (empty removes)  project/set?key=&value=  project/capture-look?path=  " +
        "new?kind=script|script-ts|scene|resource-type|resource-type-ts&name=&folder=&attach=path  ext  ext/list?ext=&list=  ext/inspect?ext=&list=&index=  " +
        "ext/run?ext=&cmd=&<param>=…  ext/focus?ext=&list=&index=  dialog?name=attach|open|instance|new|connect|close  " + ScriptsHelp;

    private JsonObject? Authoring(string cmd, IDictionary<string, string> q)
    {
        switch (cmd)
        {
            case "stop":
                if (_s.PlayState == EditorPlayState.Play)
                    _s.StopPlay();
                else
                    _s.Playing = false;
                return State();
            case "mode":
                return new JsonObject { ["mode"] = _s.PlayState.ToString().ToLowerInvariant(), ["scriptsActive"] = _s.World.Scene.Tree.ScriptsActive, ["playing"] = _s.Playing };
            case "scene":
                {
                    var root = _s.Model.EditedSceneRoot(_s.World);
                    var dirty = new JsonArray();
                    foreach (var d in SceneFiles.DirtyScenes(_s.World.Scene.Tree))
                        dirty.Add(d.SceneFilePath ?? d.Name);
                    var res = new JsonArray();
                    foreach (var r in _s.DirtyResources)
                        res.Add(r is Material m ? m.Name : (r as Resource)?.ResourcePath ?? r.ToString());
                    return new JsonObject
                    {
                        ["scene"] = _s.Model.ScenePath(_s.World),
                        ["root"] = root != null ? NodePaths.PathOf(root) : null,
                        ["dirty"] = _s.SceneDirty,
                        ["dirtyScenes"] = dirty,
                        ["dirtyResources"] = res,
                        ["mode"] = _s.PlayState.ToString().ToLowerInvariant(),
                        ["json"] = Q(q, "json") is "1" or "true" && root != null && _s.Model.IsStandard ? SceneFiles.ToJson(root) : null,
                    };
                }
            case "open":
                {
                    var path = Q(q, "scene") ?? Q(q, "path") ?? throw new ArgumentException("scene= is required");
                    bool ok = _s.OpenScene(path, force: Q(q, "force") is "1" or "true", ask: false);
                    if (!ok)
                        throw new InvalidOperationException("not opened (unsaved edits? pass force=1, or save first)");
                    return new JsonObject { ["scene"] = _s.Model.ScenePath(_s.World) };
                }
            case "addnode":
                {
                    var parent = Q(q, "parent") is { } pp ? NodePaths.Find(_s.World, pp) ?? throw new ArgumentException($"no node at '{pp}'") : _s.DefaultParent();
                    var n = _s.AddChild(parent, Q(q, "name") ?? "Node");
                    if (F3(q, "position") is { } pos)
                        n.Transform.Position = pos;
                    if (Q(q, "script") is { } st)
                        _s.AddScript(n, ScriptType(st));
                    return new JsonObject { ["path"] = NodePaths.PathOf(n), ["owner"] = n.Owner?.Name };
                }
            case "scripts":
                {
                    var n = Node(q);
                    var arr = new JsonArray();
                    foreach (var sc in _s.Model.Scripts(n))
                        arr.Add(new JsonObject { ["type"] = sc.Instance.GetType().Name, ["title"] = sc.Title, ["kind"] = sc.Kind.ToString().ToLowerInvariant(), ["members"] = MemberPath.Members(_s, sc.Instance, 60) });
                    var att = new JsonArray();
                    foreach (var t in _s.Model.AttachableScripts())
                        att.Add(ClassDB.NameOf(t));
                    return new JsonObject { ["path"] = NodePaths.PathOf(n), ["scripts"] = arr, ["attachable"] = att };
                }
            case "script":
                {
                    var n = Node(q);
                    if (Q(q, "add") is { } add)
                    {
                        var s = _s.AddScript(n, ScriptType(add)) ?? throw new InvalidOperationException($"could not create {add}");
                        return new JsonObject { ["path"] = NodePaths.PathOf(n), ["added"] = s.GetType().Name, ["undo"] = _s.Undo.History.Count };
                    }
                    if (Q(q, "remove") is { } rem)
                    {
                        var s = _s.Model.Scripts(n).Select(x => x.Instance).FirstOrDefault(x => x.GetType().Name == rem || ClassDB.NameOf(x.GetType()) == rem)
                                ?? throw new ArgumentException($"{n.Name} has no script {rem}");
                        _s.RemoveScript(n, s);
                        return new JsonObject { ["path"] = NodePaths.PathOf(n), ["removed"] = rem, ["undo"] = _s.Undo.History.Count };
                    }
                    throw new ArgumentException("add= or remove= is required");
                }
            case "signals":
                {
                    var n = Node(q);
                    var arr = new JsonArray();
                    foreach (var sg in _s.Model.Signals(n))
                    {
                        var conns = new JsonArray();
                        foreach (var c in sg.Connections)
                            conns.Add(new JsonObject
                            {
                                ["target"] = c.Target,
                                ["method"] = c.Method,
                                ["flags"] = c.Flags,
                                ["persistent"] = c.Persistent,
                                ["savedIn"] = c.SavedIn,
                                ["targetPath"] = c.TargetNode != null ? NodePaths.PathOf(c.TargetNode) : null
                            });
                        arr.Add(new JsonObject { ["name"] = sg.Name, ["owner"] = sg.OwnerTitle, ["signature"] = sg.Signature, ["builtIn"] = sg.BuiltIn, ["connections"] = conns });
                    }
                    return new JsonObject { ["path"] = NodePaths.PathOf(n), ["signals"] = arr };
                }
            case "connect":
            case "disconnect":
                {
                    var n = Node(q);
                    var name = Q(q, "signal") ?? throw new ArgumentException("signal= is required");
                    var sg = _s.Model.Signals(n).FirstOrDefault(x => x.Name == name) ?? throw new ArgumentException($"{n.Name} has no signal {name}");
                    var to = NodePaths.Find(_s.World, Q(q, "to") ?? throw new ArgumentException("to= is required")) ?? throw new ArgumentException($"no node at '{Q(q, "to")}'");
                    var method = Q(q, "method") ?? throw new ArgumentException("method= is required");
                    if (cmd == "connect")
                    {
                        if (!_s.ConnectSignal(n, sg, to, method, Q(q, "deferred") is "1" or "true", Q(q, "oneshot") is "1" or "true"))
                            throw new InvalidOperationException("connect failed (see /editor/console)");
                    }
                    else
                    {
                        var c = sg.Connections.FirstOrDefault(x => ReferenceEquals(x.TargetNode, to) && x.Method == method) ?? throw new ArgumentException("no such connection");
                        _s.DisconnectSignal(n, sg, c);
                    }
                    var after = _s.Model.Signals(n).First(x => x.Name == name);
                    return new JsonObject { ["signal"] = name, ["connections"] = after.Connections.Count, ["dirty"] = _s.SceneDirty, ["undo"] = _s.Undo.History.Count };
                }
            case "group":
                {
                    var n = Node(q);
                    if (Q(q, "add") is { } g)
                        _s.SetGroup(n, g, true);
                    else if (Q(q, "remove") is { } r)
                        _s.SetGroup(n, r, false);
                    return new JsonObject
                    {
                        ["path"] = NodePaths.PathOf(n),
                        ["groups"] = new JsonArray(_s.Model.Groups(n).Select(x => (JsonNode)x).ToArray()),
                        ["persistent"] = new JsonArray(n.PersistentGroups.Select(x => (JsonNode)x).ToArray())
                    };
                }
            case "instance":
                {
                    var scene = Q(q, "scene") ?? Q(q, "file") ?? throw new ArgumentException("scene= is required");
                    var parent = Q(q, "parent") is { } pp ? NodePaths.Find(_s.World, pp) ?? throw new ArgumentException($"no node at '{pp}'") : _s.Model.EditedSceneRoot(_s.World) ?? _s.World.Scene.Root;
                    var n = _s.InstanceAt(scene, parent, F3(q, "at")) ?? throw new InvalidOperationException("instance failed (see /editor/console)");
                    return new JsonObject { ["path"] = NodePaths.PathOf(n), ["name"] = n.Name, ["position"] = MemberPath.ToJson(n.WorldMatrix.Translation), ["dirty"] = _s.SceneDirty };
                }
            case "overrides":
                {
                    var n = Node(q);
                    if (!_s.Model.IsStandard)   // [editor-save] a code-first node: its saved overrides (editor/overrides.json)
                    {
                        var e = AuthoringOverrides.EntryFor(n);
                        return new JsonObject
                        {
                            ["node"] = NodePaths.PathOf(n),
                            ["identity"] = AuthoringOverrides.IdentityPath(n),
                            ["site"] = AuthoringOverrides.SiteOf(n),
                            ["saved"] = e?.Node,
                            ["keys"] = new JsonArray((e?.Values.Keys ?? Enumerable.Empty<string>()).Select(k => (JsonNode)k).ToArray()),
                            ["values"] = e != null ? new JsonObject(e.Values.Select(kv => KeyValuePair.Create(kv.Key, kv.Value?.DeepClone()))) : null,
                            ["file"] = AuthoringOverrides.FilePath,
                        };
                    }
                    var inst = StandardEditorModel.OuterInstance(n) ?? throw new ArgumentException($"{n.Name} is not inside a scene instance");
                    var keys = _s.Model is StandardEditorModel sm ? sm.OverriddenKeys(n) : new HashSet<string>();
                    return new JsonObject
                    {
                        ["instance"] = NodePaths.PathOf(inst),
                        ["scene"] = inst.SceneFilePath,
                        ["keys"] = new JsonArray(keys.Select(k => (JsonNode)k).ToArray()),
                        ["json"] = SceneFiles.GetInstanceJson(inst)
                    };
                }
            case "revert":
                {
                    var n = Node(q);
                    var member = Q(q, "member") ?? "all";
                    if (member == "all")
                    {
                        var inst = SceneFiles.IsInstanceRoot(n) ? n : StandardEditorModel.OuterInstance(n) ?? throw new ArgumentException("not an instance");
                        var fresh = _s.RevertInstance(inst) ?? throw new InvalidOperationException("revert failed");
                        return new JsonObject { ["path"] = NodePaths.PathOf(fresh), ["reverted"] = "all", ["undo"] = _s.Undo.History.Count };
                    }
                    if (member is "position" or "rotation" or "quaternion" or "scale")
                    {
                        if (_s.Model is not StandardEditorModel sm || sm.RevertTransform(n, member) is not { } r)
                            throw new ArgumentException("nothing to revert");
                        _s.Undo.Push(new TransformCommand(n, r.Before, r.After, $"Revert {member}"));
                        return new JsonObject { ["path"] = NodePaths.PathOf(n), ["reverted"] = member, ["value"] = MemberPath.ToJson(n.Transform.Position) };
                    }
                    // script.<key> / visible: through the inspector's member descriptors
                    foreach (var sc in _s.Model.Scripts(n).Append(new ScriptInfo(n, "Node", ScriptKind.Component)))
                    {
                        foreach (var m in _s.Model.Members(sc.Instance.GetType()))
                        {
                            bool match = (member.StartsWith("script.") && m.Key == member[7..] && sc.Instance is NodeScript) || (member == "visible" && sc.Instance is SimObject && m.Name == "Visible");
                            if (!match)
                                continue;
                            var before = m.Get(sc.Instance);
                            if (!_s.Model.RevertOverride(n, sc.Instance, m))
                                throw new InvalidOperationException($"can't revert {member}");
                            var after = m.Get(sc.Instance);
                            var target = sc.Instance;
                            var desc = m;
                            if (m.CanWrite)
                                _s.Undo.Push(new SetValueCommand($"Revert {m.Label}", v => desc.Set(target, v), before, after) { Node = n, Target = target }, execute: false);
                            return new JsonObject { ["path"] = NodePaths.PathOf(n), ["reverted"] = member, ["value"] = MemberPath.ToJson(after) };
                        }
                    }
                    throw new ArgumentException($"no member {member} (use all, position, rotation, scale, visible or script.<key>)");
                }
            case "unpack":
                {
                    var n = Node(q);
                    _s.UnpackInstance(n);
                    return new JsonObject { ["path"] = NodePaths.PathOf(n), ["instance"] = SceneFiles.IsInstanceRoot(n) };
                }
            case "copy":
                {
                    if (Q(q, "path") != null)
                        _s.Select(Node(q));
                    _s.CopySelection();
                    return new JsonObject { ["copied"] = _s.TopSelection().Count };
                }
            case "paste":
                {
                    var parent = Q(q, "parent") is { } pp ? NodePaths.Find(_s.World, pp) ?? throw new ArgumentException($"no node at '{pp}'") : null;
                    var nodes = _s.Paste(parent);
                    return new JsonObject { ["pasted"] = new JsonArray(nodes.Select(n => (JsonNode)NodePaths.PathOf(n)).ToArray()) };
                }
            case "multiselect":
                {
                    var paths = (Q(q, "paths") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    var nodes = paths.Select(p => NodePaths.Find(_s.World, p) ?? throw new ArgumentException($"no node at '{p}'")).ToList();
                    _s.SelectMany(nodes, additive: Q(q, "add") is "1" or "true");
                    return new JsonObject { ["selection"] = new JsonArray(_s.Selection.Select(n => (JsonNode)NodePaths.PathOf(n)).ToArray()) };
                }
            case "box":
                {
                    var r = _s.Viewport.ImageRect;
                    var a = new Vector2(F(q, "x0") ?? 0, F(q, "y0") ?? 0) + r.Min;
                    var b = new Vector2(F(q, "x1") ?? r.W, F(q, "y1") ?? r.H) + r.Min;
                    int n = _s.Viewport.BoxSelect(a, b, Q(q, "add") is "1" or "true");
                    return new JsonObject { ["found"] = n, ["selection"] = new JsonArray(_s.Selection.Take(200).Select(x => (JsonNode)NodePaths.PathOf(x)).ToArray()) };
                }
            case "drop":
                {
                    if (Q(q, "path") != null)
                        _s.Select(Node(q));
                    int n = _s.DropToGround();
                    return new JsonObject { ["dropped"] = n, ["position"] = _s.Selected != null ? MemberPath.ToJson(_s.Selected.WorldMatrix.Translation) : null };
                }
            case "snap":
                {
                    var st = _s.Settings;
                    if (Q(q, "grid") is { } g)
                        st.SnapByDefault = g is "1" or "true";
                    if (Q(q, "surface") is { } sf)
                        st.SnapToSurface = sf is "1" or "true";
                    if (F(q, "move") is float mv)
                        st.SnapMove = mv;
                    if (F(q, "rotate") is float rt)
                        st.SnapRotateDeg = rt;
                    return new JsonObject { ["grid"] = st.SnapByDefault, ["surface"] = st.SnapToSurface, ["move"] = st.SnapMove, ["rotate"] = st.SnapRotateDeg };
                }
            case "viewmode":
                {
                    if (Q(q, "shading") is { } sh)
                        _s.Viewport.Shading = Enum.Parse<ViewShading>(sh, ignoreCase: true);
                    return new JsonObject { ["shading"] = _s.Viewport.Shading.ToString().ToLowerInvariant() };
                }
            case "project":
                {
                    var info = _s.Model.Project(_s.ProjectRoot);
                    return new JsonObject { ["file"] = info?.File, ["json"] = info?.Raw?.DeepClone(), ["actions"] = new JsonArray(Input.Actions.Select(a => (JsonNode)a).ToArray()) };
                }
            case "project/input":
                {
                    var action = Q(q, "action") ?? throw new ArgumentException("action= is required");
                    var b = Q(q, "bindings");
                    string[]? bindings = b == null || Q(q, "remove") is "1" or "true" ? null : b.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    if (_s.Project.SetInputAction(action, bindings) is { } err)
                        throw new InvalidOperationException(err);
                    return new JsonObject { ["action"] = action, ["bindings"] = new JsonArray(Input.BindingsOf(action).Select(x => (JsonNode)x).ToArray()), ["live"] = Input.HasAction(action) };
                }
            case "project/capture-look":
                {
                    var path = Q(q, "path") ?? global::BdvEngine.Project.Settings.Environment ?? throw new ArgumentException("path= is required (no render.environment)");
                    return new JsonObject { ["message"] = ProjectPanel.CaptureLook(_s.World.Environment, path) };
                }
            case "project/set":
                {
                    var key = Q(q, "key") ?? throw new ArgumentException("key= is required");
                    if (_s.Project.SetKey(key, Q(q, "value")) is { } err)
                        throw new InvalidOperationException(err);
                    return new JsonObject { ["key"] = key, ["value"] = Q(q, "value") };
                }
            case "new":
                {
                    var kind = Q(q, "kind") ?? "script";
                    var t = _s.Model.Templates().FirstOrDefault(x => x.Kind == kind) ?? throw new ArgumentException($"no template '{kind}' (have: {string.Join(", ", _s.Model.Templates().Select(x => x.Kind))})");
                    var name = Q(q, "name") ?? t.DefaultName;
                    var attach = Q(q, "attach") is { } ap ? NodePaths.Find(_s.World, ap) ?? throw new ArgumentException($"no node at '{ap}'") : null;
                    var file = _s.CreateFromTemplate(t, name, Q(q, "folder") ?? t.Folder, attach) ?? throw new InvalidOperationException(_s.LastCreateError ?? "could not create the file");
                    if (t.Kind == "scene" && Q(q, "open") is "1" or "true")
                        _s.OpenScene(file);
                    return new JsonObject
                    {
                        ["file"] = file,
                        ["res"] = global::BdvEngine.Project.IsLoaded ? ProjectPaths.Canonical(file) : null,
                        ["language"] = t.Extension switch { ".cs" => "csharp", ".ts" => "typescript", _ => null },
                        ["projectSetup"] = new JsonArray(_s.LastProjectSetup.Select(x => (JsonNode)x).ToArray()),
                        ["note"] = EditorTemplates.IsCode(t) ? "the editor host compiles it and restarts; attach happens after the reload" : null
                    };
                }
            case "dialog":
                {
                    // open one of the editor's dialogs (to show the user something, or for a screenshot)
                    var name = (Q(q, "name") ?? "").ToLowerInvariant();
                    switch (name)
                    {
                        case "attach" or "attach_script":
                            if (Q(q, "path") != null)
                                _s.Select(Node(q));
                            Dialogs.Open(DialogKind.AttachScript, _s);
                            break;
                        case "open" or "open_scene":
                            Dialogs.Open(DialogKind.OpenScene, _s);
                            break;
                        case "instance":
                            Dialogs.Open(DialogKind.InstanceScene, _s);
                            break;
                        case "save_as":
                            Dialogs.Open(DialogKind.SaveSceneAs, _s);
                            break;
                        case "preferences":
                            Dialogs.Open(DialogKind.Preferences, _s);
                            break;
                        case "new":
                            var t = _s.Model.Templates().FirstOrDefault(x => x.Kind == (Q(q, "kind") ?? "script")) ?? throw new ArgumentException("no such template");
                            if (Q(q, "path") != null)
                                _s.Select(Node(q));
                            Dialogs.OpenNew(t, _s);
                            break;
                        case "connect":
                            if (!_s.Signals.OpenConnect(Node(q), Q(q, "signal") ?? throw new ArgumentException("signal= is required")))
                                throw new ArgumentException("no such signal");
                            break;
                        case "close":
                            Dialogs.CloseAll();
                            break;
                        default:
                            throw new ArgumentException("name= attach | open | instance | save_as | preferences | new (&kind=) | connect (&path=&signal=) | close");
                    }
                    return new JsonObject { ["dialog"] = name };
                }
            case "ext":
                return new JsonObject { ["extensions"] = EditorExtensions.Describe(_s) };
            case "ext/list":
            case "ext/inspect":
            case "ext/focus":
                {
                    var (x, l) = ExtList(q);
                    var items = l.Items().ToList();
                    if (cmd == "ext/list")
                    {
                        int limit = I(q, "limit") ?? 200;
                        var arr = new JsonArray();
                        for (int i = 0; i < items.Count && i < limit; i++)
                        {
                            var o = new JsonObject { ["index"] = i, ["title"] = EditorExtensions.Label(l, items[i]), ["type"] = items[i].GetType().Name };
                            if (Q(q, "values") is "1" or "true")
                                o["values"] = MemberPath.Members(_s, items[i], 30);
                            arr.Add(o);
                        }
                        return new JsonObject { ["ext"] = x.Name, ["list"] = l.Name, ["count"] = items.Count, ["items"] = arr };
                    }
                    int idx = I(q, "index") ?? 0;
                    if (idx < 0 || idx >= items.Count)
                        throw new ArgumentException($"index {idx} out of range (0..{items.Count - 1})");
                    var item = items[idx];
                    if (cmd == "ext/focus")
                    {
                        _s.FocusObject(item);
                        return new JsonObject { ["focused"] = EditorExtensions.Label(l, item), ["camera"] = _s.Viewport.UsingGameCamera ? "game" : "editor" };
                    }
                    _s.InspectOrSelect(item);
                    return new JsonObject { ["inspecting"] = EditorExtensions.Label(l, item), ["type"] = item.GetType().FullName, ["values"] = MemberPath.Members(_s, item, 80) };
                }
            case "ext/run":
                {
                    var x = Ext(q);
                    var name = Q(q, "cmd") ?? Q(q, "command") ?? throw new ArgumentException("cmd= is required");
                    var c = EditorExtensions.Safe(x.Commands).FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase))
                            ?? throw new ArgumentException($"{x.Name} has no command '{name}' (have: {string.Join(", ", EditorExtensions.Safe(x.Commands).Select(c => c.Name))})");
                    var msg = EditorExtensions.Run(_s, c, textArgs: q);
                    if (msg != null)
                        _s.Notify(msg, EditorTheme.Ok);
                    string? status = null;
                    try
                    {
                        status = x.Status();
                    }
                    catch { }
                    return new JsonObject { ["ran"] = c.Name, ["message"] = msg, ["status"] = status };
                }
            default:
                return Scripting(cmd, q);   // EditorApi.Scripts.cs
        }
    }

    private IEditorExtension Ext(IDictionary<string, string> q)
    {
        var name = Q(q, "ext");
        if (_s.Extensions.Count == 0)
            throw new InvalidOperationException("this game has no editor extension");
        if (name == null)
            return _s.Extensions[0];
        return _s.Extensions.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase) || x.GetType().Name == name)
               ?? throw new ArgumentException($"no extension '{name}' (have: {string.Join(", ", _s.Extensions.Select(x => x.Name))})");
    }

    private (IEditorExtension, EditorList) ExtList(IDictionary<string, string> q)
    {
        var x = Ext(q);
        var name = Q(q, "list") ?? throw new ArgumentException("list= is required");
        var lists = EditorExtensions.Safe(x.Lists);
        var l = lists.FirstOrDefault(l => string.Equals(l.Name, name, StringComparison.OrdinalIgnoreCase))
                ?? throw new ArgumentException($"{x.Name} has no list '{name}' (have: {string.Join(", ", lists.Select(l => l.Name))})");
        return (x, l);
    }

    private static Type ScriptType(string name)
        => ClassDB.FindType(name, typeof(NodeScript)) ?? ClassDB.FindType(name, typeof(IBehavior))
           ?? throw new ArgumentException($"no script type '{name}' (have: {string.Join(", ", ClassDB.ScriptTypes.Select(ClassDB.NameOf))})");

    private static Vector3? F3(IDictionary<string, string> q, string k)
        => Q(q, k) is { } s ? (Vector3)MemberPath.Parse(s, typeof(Vector3))! : null;
}
