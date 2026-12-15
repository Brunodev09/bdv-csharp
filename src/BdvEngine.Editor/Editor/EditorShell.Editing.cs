using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using ImGuiNET;

namespace BdvEngine.Editor;

// Selection (single + multi), node operations, scripts, signals, groups, instances, clipboard, dirty tracking and
// saving. Every edit goes through the UndoStack; edits to nodes of a scene file mark that scene dirty.
public sealed partial class EditorShell
{
    // ═════════════════════════════════════════════════════════════════════
    //  selection
    // ═════════════════════════════════════════════════════════════════════

    /// <summary>The primary selection (what the inspector shows and the gizmo moves).</summary>
    public SimObject? Selected
    {
        get; private set;
    }
    /// <summary>Instance index inside an <see cref="InstancedMeshComponent"/> of <see cref="Selected"/> (-1 = none).</summary>
    public int SelectedInstance { get; private set; } = -1;
    /// <summary>A plain object being inspected instead of a node (domain entity, settings, a component's member).</summary>
    public object? InspectedObject
    {
        get; private set;
    }
    private readonly List<object> _back = new(), _fwd = new();
    private readonly List<SimObject> _selection = new();
    public event Action<SimObject?>? SelectionChanged;

    /// <summary>Every selected node (primary first). Ctrl/Cmd+click and box select add to it.</summary>
    public IReadOnlyList<SimObject> Selection => _selection;
    public bool IsSelected(SimObject n) => _selection.Contains(n);

    /// <summary>Select one node (replacing the selection), or with <paramref name="additive"/> toggle it in a multi-selection.</summary>
    public void Select(SimObject? node, int instance = -1, bool record = true, bool additive = false)
    {
        if (additive && node != null)
        {
            if (_selection.Remove(node))
            {
                if (ReferenceEquals(Selected, node))
                    Selected = _selection.Count > 0 ? _selection[^1] : null;
            }
            else
            {
                _selection.Add(node);
                Selected = node;
            }
            SelectedInstance = -1;
            InspectedObject = null;
            if (Selected != null)
                Tree.Reveal(Selected);
            SelectionChanged?.Invoke(Selected);
            SaveStateSoon();
            return;
        }
        if (record && (InspectedObject != null || !ReferenceEquals(node, Selected)) && (Selected != null || InspectedObject != null))
            PushHistory();
        Selected = node;
        _selection.Clear();
        if (node != null)
            _selection.Add(node);
        SelectedInstance = node == null ? -1 : instance;
        InspectedObject = null;
        if (node != null)
            Tree.Reveal(node);
        SelectionChanged?.Invoke(node);
        SaveStateSoon();
    }

    /// <summary>Make an already selected node the primary one (inspector, gizmo pivot) without changing the selection.</summary>
    public void SetPrimary(SimObject n)
    {
        if (!_selection.Contains(n))
        {
            Select(n);
            return;
        }
        Selected = n;
        SelectionChanged?.Invoke(n);
    }

    /// <summary>Select several nodes at once (box select, "select all in group").</summary>
    public void SelectMany(IEnumerable<SimObject> nodes, bool additive = false)
    {
        if (!additive)
            _selection.Clear();
        foreach (var n in nodes)
        if (!_selection.Contains(n))
            _selection.Add(n);
        Selected = _selection.Count > 0 ? _selection[^1] : null;
        SelectedInstance = -1;
        InspectedObject = null;
        if (Selected != null)
            Tree.Reveal(Selected);
        SelectionChanged?.Invoke(Selected);
        SaveStateSoon();
    }

    /// <summary>The selection without nodes whose ancestor is also selected (what move/delete/duplicate act on).</summary>
    public List<SimObject> TopSelection()
    {
        var sel = _selection.Where(n => n.Parent != null && !n.IsFreed).ToList();
        return sel.Where(n => !sel.Any(o => !ReferenceEquals(o, n) && NodePaths.IsAncestorOf(o, n))).ToList();
    }

    /// <summary>Inspect a plain object (domain entity, component member) instead of a node; Back returns.</summary>
    public void InspectObject(object? o)
    {
        if (o is SimObject so)
        {
            Select(so);
            return;
        }
        PushHistory();
        InspectedObject = o;
    }

    private void PushHistory()
    {
        object? cur = InspectedObject ?? (object?)Selected;
        if (cur == null)
            return;
        _back.Add(cur);
        if (_back.Count > 64)
            _back.RemoveAt(0);
        _fwd.Clear();
    }

    /// <summary>A node is selected; anything else is inspected.</summary>
    public void InspectOrSelect(object o)
    {
        if (o is SimObject so)
            Select(so);
        else
            InspectObject(o);
    }

    /// <summary>Look at an object: the game's extension moves the game's own camera when it knows the object,
    /// otherwise the editor camera frames it.</summary>
    public void FocusObject(object o)
    {
        if (EditorExtensions.Focus(this, o))
        {
            Viewport.UseGameCamera();
            return;
        }
        if (o is SimObject so)
        {
            Select(so);
            Viewport.FrameSelected();
            return;
        }
        if (ObjectFocus.TryFocus(o, out var p))
        {
            Viewport.UseEditorCamera();
            Viewport.FrameOn(p, 3f);
        }
        else
            Notify($"Don't know where {EditorExtensions.ObjectTitle(o)} is", EditorTheme.Warn);
    }

    public bool CanGoBack => _back.Count > 0;
    public bool CanGoForward => _fwd.Count > 0;

    public void GoBack()
    {
        if (_back.Count == 0)
            return;
        var cur = InspectedObject ?? (object?)Selected;
        if (cur != null)
            _fwd.Add(cur);
        var o = _back[^1];
        _back.RemoveAt(_back.Count - 1);
        if (o is SimObject s)
        {
            Select(s, record: false);
        }
        else
            InspectedObject = o;
    }

    public void GoForward()
    {
        if (_fwd.Count == 0)
            return;
        var cur = InspectedObject ?? (object?)Selected;
        if (cur != null)
            _back.Add(cur);
        var o = _fwd[^1];
        _fwd.RemoveAt(_fwd.Count - 1);
        if (o is SimObject s)
        {
            Select(s, record: false);
        }
        else
            InspectedObject = o;
    }

    // ═════════════════════════════════════════════════════════════════════
    //  dirty tracking
    // ═════════════════════════════════════════════════════════════════════

    private readonly HashSet<object> _dirtyResources = new(ReferenceEqualityComparer.Instance);

    /// <summary>File-backed resources edited since the last save (materials, data resources).</summary>
    public IReadOnlyCollection<object> DirtyResources => _dirtyResources;

    /// <summary>Every edit (and its undo/redo): mark the scene the node belongs to dirty, remember edited resources.</summary>
    private void OnEdited(IEditorCommand cmd, string kind)
    {
        Ledger.OnChanged(cmd, kind);   // [editor-save]
        if (cmd.Node is { } n && PlayState != EditorPlayState.Play)
            Model.MarkDirty(n);
        // undo/redo back to exactly what was saved: clean again
        if (kind != "do" && PlayState == EditorPlayState.Edit && Undo.History.Count == _savedCount
            && (_savedCount == 0 ? _savedTop == null : ReferenceEquals(Undo.History[^1], _savedTop))
            && World.Scene.Tree.CurrentScene is { SceneInfo: { Dirty: true } info } && _dirtyResources.Count == 0)
            info.Dirty = false;
        if (Model is StandardEditorModel sm)
            sm.EditVersion++;
        switch (cmd.Target)
        {
            case Material m when m.Name.StartsWith("res://", StringComparison.Ordinal):
                _dirtyResources.Add(m);
                break;
            case Resource r when r.ResourcePath != null && r is not PackedScene:
                _dirtyResources.Add(r);
                break;
        }
    }

    /// <summary>Unsaved edits anywhere: the edited scene, or a resource.</summary>
    public bool SceneDirty => Model.IsDirty(World) || _dirtyResources.Count > 0 || (!Model.IsStandard && Ledger.Dirty);
    private int _savedVersion, _savedCount;
    private IEditorCommand? _savedTop;

    /// <summary>Save the edited scene and every edited resource (Ctrl+S).</summary>
    public bool SaveScene(string? path = null)
    {
        // [editor-save] a code-first game (or a sketch): inspector edits go into the code or the overrides; Play: into the edited scene
        if (path == null && (!Model.IsStandard || PlayState == EditorPlayState.Play) && Three is not { Active: true })
        {
            if (Ledger.Dirty)
            {
                SavedEditsPanel.BeginSave(this);
                return true;
            }
            if (PlayState == EditorPlayState.Play)
            {
                Notify("No play edits to keep (Stop, then Ctrl+S saves the scene)", EditorTheme.Warn);
                return false;
            }
            if (_dirtyResources.Count > 0)
            {
                int r = SaveResources();
                Notify($"Saved {r} resource(s)", EditorTheme.Ok);
                return r > 0;
            }
            Notify("Nothing to save: no inspector edits (code is saved from the Source panel)");
            return false;
        }
        if (PlayState == EditorPlayState.Play)
        {
            Notify("Stop the game first: what you save is the scene you edit, not the running copy", EditorTheme.Warn);
            return false;
        }
        bool ok = Model.SaveScene(World, path, out var msg);
        int res = SaveResources();
        Notify(msg + (res > 0 ? $" (+{res} resource{(res > 1 ? "s" : "")})" : ""), ok ? EditorTheme.Ok : EditorTheme.Err);
        if (ok)
        {
            _savedVersion = Undo.Version;
            _savedCount = Undo.History.Count;
            _savedTop = Undo.History.Count > 0 ? Undo.History[^1] : null;
        }
        return ok;
    }

    /// <summary>Write the edited materials and data resources back to their files.</summary>
    public int SaveResources()
    {
        int n = 0;
        foreach (var o in _dirtyResources.ToList())
        {
            try
            {
                switch (o)
                {
                    case Material m:
                        global::BdvEngine.Resources.SaveMaterial(m, m.Name);
                        n++;
                        break;
                    case Resource r when r.ResourcePath != null:
                        SaveResourceMinimal(r);
                        n++;
                        break;
                }
                _dirtyResources.Remove(o);
            }
            catch (Exception e) { Notify($"Could not save {o}: {e.Message}", EditorTheme.Err); }
        }
        return n;
    }

    /// <summary>Write a data resource back over its file changing only the values that changed (Resources.Save would
    /// rewrite it with every default dropped): keys the file had keep their place and spelling.</summary>
    private static void SaveResourceMinimal(Resource r)
    {
        var key = ProjectPaths.Canonical(r.ResourcePath!);
        var file = ProjectPaths.ToFilePath(key);
        if (r is EnvironmentPreset || !File.Exists(file))
        {
            global::BdvEngine.Resources.Save(r);
            return;
        }
        var text = File.ReadAllText(file);
        JsonObject? orig = null;
        try
        {
            orig = JsonNode.Parse(text, documentOptions: new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip }) as JsonObject;
        }
        catch { }
        if (orig == null)
        {
            global::BdvEngine.Resources.Save(r);
            return;
        }
        var fresh = ResourceJson.Write(r);
        var merged = (JsonObject)orig.DeepClone();
        foreach (var (k, v) in fresh)
        if (!JsonNode.DeepEquals(merged[k], v))
            merged[k] = v?.DeepClone();
        foreach (var k in orig.Select(kv => kv.Key).ToList())
        {
            if (k is "type" or "version" || fresh[k] != null)
                continue;
            // the value is the class default now: keep the line only if the file already said exactly that
            if (ClassDB.FindExport(r.GetType(), k) is not { } e)
                continue;
            var cur = ExportJson.ToJson(e.GetValue(r), e.Type, null);
            if (!JsonNode.DeepEquals(cur, orig[k]))
                merged.Remove(k);
        }
        global::BdvEngine.Resources.WriteText(key, JsonTextPatch.Patch(text, merged));
        global::BdvEngine.Resources.Stamp(key);
    }

    // ═════════════════════════════════════════════════════════════════════
    //  node operations (all undoable)
    // ═════════════════════════════════════════════════════════════════════

    /// <summary>The node new things go under: the selection, else the edited scene's root, else the tree root.</summary>
    public SimObject DefaultParent() => Selected ?? Model.EditedSceneRoot(World) ?? World.Scene.Root;

    public void DeleteSelected()
    {
        var nodes = TopSelection();
        if (nodes.Count == 0)
            return;
        var parent = nodes[0].Parent;
        Undo.Push(nodes.Count == 1 ? new DeleteNodeCommand(nodes[0]) : new CompositeCommand($"Delete {nodes.Count} nodes", nodes.Select(n => new DeleteNodeCommand(n))));
        Select(parent is { Parent: not null } ? parent : null);
        Notify(nodes.Count == 1 ? $"Deleted {nodes[0].Name} (Ctrl+Z restores it)" : $"Deleted {nodes.Count} nodes (Ctrl+Z restores them)");
    }

    /// <summary>Duplicate the selection next to the originals. Scene nodes duplicate through their saved form (instances stay
    /// instances, the copies belong to the scene); code-built nodes structurally.</summary>
    public SimObject? DuplicateSelected()
    {
        var nodes = TopSelection();
        if (nodes.Count == 0)
            return null;
        var cmds = new List<IEditorCommand>();
        var copies = new List<SimObject>();
        foreach (var n in nodes)
        {
            var copy = CloneNode(n, out var note);
            if (copy == null)
            {
                Notify($"Duplicate failed: {note}", EditorTheme.Err);
                continue;
            }
            copy.Name = n.Parent!.UniqueChildName(n.Name);
            cmds.Add(new AddNodeCommand(copy, n.Parent, $"Duplicate {n.Name}", n.GetIndex() + 1) { Attach = Model.AddOwnedNode });
            copies.Add(copy);
            if (note != null)
                Notify(note, EditorTheme.Warn);
        }
        if (cmds.Count == 0)
            return null;
        Undo.Push(cmds.Count == 1 ? cmds[0] : new CompositeCommand($"Duplicate {cmds.Count} nodes", cmds));
        SelectMany(copies);
        return copies[0];
    }

    /// <summary>A detached copy of a node (scene form for scene nodes, structural for code-built ones).</summary>
    public SimObject? CloneNode(SimObject n, out string? note)
    {
        note = null;
        if (n.Owner != null || n.SceneInfo?.IsInstance == true)
        {
            try
            {
                return SceneSerializer.NodeFromJson(SceneSerializer.NodeToJson(n), World.NextId);
            }
            catch (Exception e) { note = e.Message; }
        }
        return NodeCloner.Clone(n, World, out note);
    }

    /// <summary>Move the selection straight down until its bounds rest on the surface below (or y = 0). Undoable.</summary>
    public int DropToGround()
    {
        var nodes = TopSelection();
        if (nodes.Count == 0)
            return 0;
        var exclude = new HashSet<SimObject>(ReferenceEqualityComparer.Instance);
        foreach (var n in nodes)
        foreach (var d in n.Descendants())
            exclude.Add(d);
        var cmds = new List<IEditorCommand>();
        foreach (var n in nodes)
        {
            var wp = n.WorldMatrix.Translation;
            float bottom = wp.Y;
            var center = wp;
            if (Picking.SubtreeBounds(n, out var mn, out var mx))
            {
                bottom = mn.Y;
                center = new Vector3((mn.X + mx.X) * 0.5f, mn.Y, (mn.Z + mx.Z) * 0.5f);
            }
            var ray = new Ray(center + new Vector3(0, 0.05f, 0), -Vector3.UnitY);
            var hit = Picking.Pick(World, ray, overlay: false, exclude: exclude);
            float groundY = hit?.Point.Y ?? 0f;
            if (hit == null && center.Y < 0)
                continue;
            float dy = groundY - bottom;
            if (MathF.Abs(dy) < 1e-4f)
                continue;
            var before = TransformState.Of(n.Transform);
            var target = wp + new Vector3(0, dy, 0);
            n.Transform.Position = n.Parent != null && Matrix4x4.Invert(n.Parent.WorldMatrix, out var inv) ? Vector3.Transform(target, inv) : target;
            cmds.Add(new TransformCommand(n, before, TransformState.Of(n.Transform), "Drop"));
        }
        if (cmds.Count > 0)
            Undo.Push(cmds.Count == 1 ? cmds[0] : new CompositeCommand($"Drop {cmds.Count} nodes to the ground", cmds), execute: false);
        Notify(cmds.Count > 0 ? $"Dropped {cmds.Count} node(s) to the ground" : "Already on the ground");
        return cmds.Count;
    }

    public SimObject AddChild(SimObject? parent, string name = "Node")
    {
        parent ??= DefaultParent();
        var child = new SimObject(World.NextId(), parent.UniqueChildName(name));
        Undo.Push(new AddNodeCommand(child, parent, $"Add {child.Name}") { Attach = Model.AddOwnedNode });
        Select(child);
        return child;
    }

    public void SetVisible(SimObject n, bool visible)
    {
        bool old = n.Visible;
        if (old == visible)
            return;
        Undo.Push(new SetValueCommand($"{(visible ? "Show" : "Hide")} {n.Name}", v => n.Visible = (bool)v!, old, visible) { Node = n, Key = ((object)n, "Visible") });
    }

    public void Rename(SimObject n, string name)
    {
        var old = n.Name;
        if (old == name || string.IsNullOrWhiteSpace(name))
            return;
        if (n.Parent != null)
            name = n.Parent.UniqueChildName(name, except: n);
        Undo.Push(new SetValueCommand($"Rename {old}", v => n.Name = (string)v!, old, name) { Key = (n, "Name"), Node = n });
    }

    public void Reparent(SimObject n, SimObject to)
    {
        var nodes = IsSelected(n) ? TopSelection() : new List<SimObject> { n };
        var cmds = nodes.Where(x => x.Parent != null && !ReferenceEquals(x, to) && !NodePaths.IsAncestorOf(x, to) && !ReferenceEquals(x.Parent, to))
                        .Select(x => (IEditorCommand)new ReparentCommand(x, to)).ToList();
        if (cmds.Count == 0)
            return;
        Undo.Push(cmds.Count == 1 ? cmds[0] : new CompositeCommand($"Move {cmds.Count} nodes under {to.Name}", cmds));
        // a node moved into another scene's part of the tree becomes part of that scene
        foreach (var x in nodes)
        if (Model.IsStandard && SceneFiles.SceneRootOf(to) is { } root && x.Owner != null)
            SceneFiles.Adopt(x, root);
    }

    public void DoUndo()
    {
        var c = Undo.Undo();
        if (c != null)
            Notify($"Undo: {c.Label}");
    }

    public void DoRedo()
    {
        var c = Undo.Redo();
        if (c != null)
            Notify($"Redo: {c.Label}");
    }

    public void RequestReload()
    {
        StashUnsavedForReload();
        if (Host?.Rebuild() == true)
            Notify("Recompiling…");
        else
            Notify("Hot reload needs the editor host: tools/bdv-editor <project>", EditorTheme.Warn);
    }

    // ═════════════════════════════════════════════════════════════════════
    //  scripts, groups, signals
    // ═════════════════════════════════════════════════════════════════════

    /// <summary>Attach a new script of <paramref name="type"/> to <paramref name="node"/> (undoable).</summary>
    public object? AddScript(SimObject node, Type type)
    {
        object script;
        try
        {
            script = Model.CreateScript(type);
        }
        catch (Exception e) { Notify($"Can't create {type.Name}: {e.InnerException?.Message ?? e.Message}", EditorTheme.Err); return null; }
        Undo.Push(new ScriptCommand(node, script, add: true));
        Notify($"Attached {ClassDB.NameOf(type)} to {node.Name}");
        return script;
    }

    public void RemoveScript(SimObject node, object script)
    {
        Undo.Push(new ScriptCommand(node, script, add: false));
        Notify($"Removed {script.GetType().Name} from {node.Name}");
    }

    public void SetGroup(SimObject node, string group, bool member)
    {
        if (string.IsNullOrWhiteSpace(group))
            return;
        Undo.Push(new SetValueCommand($"{(member ? "Add" : "Remove")} {node.Name} {(member ? "to" : "from")} {group}",
            v => Model.SetGroup(node, group, (bool)v!), !member, member)
        {
            Node = node
        });
    }

    public bool ConnectSignal(SimObject from, EditorSignal sig, SimObject to, string method, bool deferred = false, bool oneShot = false)
    {
        var cmd = new ConnectCommand(this, from, sig, to, method, deferred, oneShot);
        cmd.Do();
        if (!cmd.Ok)
        {
            Notify(cmd.Message, EditorTheme.Err);
            return false;
        }
        Undo.Push(cmd, execute: false);
        Notify(cmd.Message, EditorTheme.Ok);
        return true;
    }

    public void DisconnectSignal(SimObject from, EditorSignal sig, EditorConnection c)
    {
        if (c.TargetNode == null)
        {
            Notify("Only connections made by name (scene connections) can be removed here", EditorTheme.Warn);
            return;
        }
        var cmd = new ConnectCommand(this, from, sig, c.TargetNode, c.Method, c.Flags.Contains("deferred"), c.Flags.Contains("one-shot"), disconnect: true);
        cmd.Do();
        Undo.Push(cmd, execute: false);
        Notify($"Disconnected {from.Name}.{sig.Name} → {c.TargetNode.Name}.{c.Method}");
    }

    // ═════════════════════════════════════════════════════════════════════
    //  instances
    // ═════════════════════════════════════════════════════════════════════

    /// <summary>Instance a scene/prefab/model under <paramref name="parent"/> (undoable), optionally at a world point.</summary>
    public SimObject? InstanceAt(string path, SimObject? parent = null, Vector3? worldPos = null)
    {
        parent ??= DefaultParent();
        var node = Model.InstanceScene(World, path, parent, out var msg);
        if (node == null)
        {
            Notify(msg, EditorTheme.Err);
            return null;
        }
        if (worldPos is { } wp)
            node.Transform.Position = Matrix4x4.Invert(parent.WorldMatrix, out var inv) ? Vector3.Transform(wp, inv) : wp;
        // the model already added it (ownership, dirty): record it for undo
        int index = node.GetIndex();
        var owner = node.Owner;
        Undo.Push(new AddNodeCommand(node, parent, $"Instance {Path.GetFileName(path)}", index)
        {
            Attach = (p, n) => { n.Owner = owner; p.AddChild(n); Model.MarkDirty(p); }
        }, execute: false);
        Select(node);
        Notify(msg, EditorTheme.Ok);
        return node;
    }

    /// <summary>Drop every override of an instance (undoable: the old instance JSON is kept).</summary>
    public SimObject? RevertInstance(SimObject inst)
    {
        if (!SceneFiles.IsInstanceRoot(inst))
            return null;
        var cmd = new ReplaceInstanceCommand(this, inst, revert: true);
        cmd.Do();
        Undo.Push(cmd, execute: false);
        Select(cmd.Current);
        Notify($"{cmd.Current?.Name} reverted to {cmd.Current?.SceneFilePath}");
        return cmd.Current;
    }

    /// <summary>Make an instance local (Godot "make local"): its nodes become part of the containing scene (undoable).</summary>
    public void UnpackInstance(SimObject inst)
    {
        if (SceneFiles.IsInstanceRoot(inst))
        {
            Undo.Push(new UnpackCommand(inst));
            Notify($"{inst.Name} is now ordinary nodes of the scene");
        }
        else if (inst.SourceKind != AssetKind.None)
        {
            var (src, kind) = (inst.Source, inst.SourceKind);
            Undo.Push(new SetValueCommand($"Unpack {inst.Name}", v => { var t = ((string?, AssetKind))v!; inst.Source = t.Item1; inst.SourceKind = t.Item2; },
                (src, kind), ((string?)null, AssetKind.None))
            {
                Node = inst
            });
        }
    }

    // ═════════════════════════════════════════════════════════════════════
    //  clipboard: copy / paste across scenes (and reloads: it is plain text)
    // ═════════════════════════════════════════════════════════════════════

    private const string ClipMarker = "bdv-editor-nodes";

    public void CopySelection()
    {
        var nodes = TopSelection();
        if (nodes.Count == 0)
            return;
        var arr = new JsonArray();
        foreach (var n in nodes)
        {
            try
            {
                arr.Add(JsonNode.Parse(SceneSerializer.NodeToJson(n)));
            }
            catch (Exception e) { Notify($"Can't copy {n.Name}: {e.Message}", EditorTheme.Err); }
        }
        var root = new JsonObject { ["kind"] = ClipMarker, ["nodes"] = arr };
        ImGui.SetClipboardText(root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        _clipboard = root.ToJsonString();
        Notify($"Copied {arr.Count} node(s)");
    }

    private string? _clipboard;

    /// <summary>Paste copied nodes under the selection (or the edited scene's root). Works across scenes and reloads.</summary>
    public List<SimObject> Paste(SimObject? parent = null)
    {
        var result = new List<SimObject>();
        string? text = null;
        try
        {
            text = ImGui.GetClipboardText();
        }
        catch { }
        if (text == null || !text.Contains(ClipMarker))
            text = _clipboard;
        if (text == null)
        {
            Notify("Nothing to paste", EditorTheme.Warn);
            return result;
        }
        JsonObject root;
        try
        {
            root = JsonNode.Parse(text)!.AsObject();
        }
        catch { Notify("The clipboard holds no nodes", EditorTheme.Warn); return result; }
        parent ??= DefaultParent();
        var cmds = new List<IEditorCommand>();
        foreach (var j in (root["nodes"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
        {
            try
            {
                var node = SceneSerializer.NodeFromJson(j.ToJsonString(), World.NextId);
                node.Name = parent.UniqueChildName(node.Name);
                cmds.Add(new AddNodeCommand(node, parent, $"Paste {node.Name}") { Attach = Model.AddOwnedNode });
                result.Add(node);
            }
            catch (Exception e) { Notify($"Paste failed: {e.Message}", EditorTheme.Err); }
        }
        if (cmds.Count == 0)
            return result;
        Undo.Push(cmds.Count == 1 ? cmds[0] : new CompositeCommand($"Paste {cmds.Count} nodes", cmds));
        SelectMany(result);
        Notify($"Pasted {result.Count} node(s) under {parent.Name}");
        return result;
    }

    // ═════════════════════════════════════════════════════════════════════
    //  unsaved scene edits survive a hot reload
    // ═════════════════════════════════════════════════════════════════════

    /// <summary>Before the program restarts (a code change, Ctrl+R, the host reloading): keep which scene you were
    /// editing and its unsaved state in the host, so the reloaded editor comes back to it.</summary>
    internal void StashUnsavedForReload()
    {
        if (Host?.Store is not { } store || !Model.IsStandard || PlayState == EditorPlayState.Runtime)
            return;
        var root = PlayState == EditorPlayState.Play ? _play?.EditScene : World.Scene.Tree.CurrentScene;
        store.Remove("unsaved:" + ProjectRoot);
        if (root?.SceneFilePath == null)
            return;
        try
        {
            var j = new JsonObject { ["path"] = root.SceneFilePath };
            if (SceneFiles.IsDirty(root))
                j["json"] = PlayState == EditorPlayState.Play && _play != null ? _play.EditJson : SceneFiles.ToJson(root);
            store["unsaved:" + ProjectRoot] = j.ToJsonString();
        }
        catch (Exception e) { System.Console.Error.WriteLine($"[editor] could not keep unsaved edits: {e.Message}"); }
    }

    /// <summary>After a reload: back to the scene you were editing, with its unsaved edits (still dirty).</summary>
    private void RestoreUnsaved()
    {
        if (Host?.Store is not { } store || !store.TryGetValue("unsaved:" + ProjectRoot, out var s))
            return;
        store.Remove("unsaved:" + ProjectRoot);
        if (PlayState != EditorPlayState.Edit)
            return;
        try
        {
            var j = JsonNode.Parse(s)!.AsObject();
            var path = j["path"]!.ToString();
            var tree = World.Scene.Tree;
            var cur = tree.CurrentScene;
            if (j["json"] is not { } json)
            {
                if (cur?.SceneFilePath != path)
                    OpenScene(path, force: true);
                return;
            }
            var fresh = BuildScene(json.ToString(), path);
            int index = cur?.GetIndex() ?? tree.Root.ChildCount;
            if (cur != null && !cur.IsFreed)
                cur.Free();
            tree.CurrentScene = fresh;
            tree.Root.AddChildAt(fresh, Math.Min(Math.Max(0, index), tree.Root.ChildCount));
            SceneFiles.MarkDirty(fresh);
            _savedCount = -1;   // the unsaved edits predate this history: undo never makes it clean
            AddRecentScene(path);
            Notify($"Kept your unsaved edits to {path} across the reload", EditorTheme.Accent);
        }
        catch (Exception e) { Notify($"Could not restore unsaved edits: {e.Message}", EditorTheme.Err); }
    }

    /// <summary>A scene root built from scene-file text (not from disk), with the file's path.</summary>
    internal SimObject BuildScene(string json, string path)
    {
        using var doc = JsonDocument.Parse(json);
        var stem = Path.GetFileName(path).Replace(".scene.json", "").Replace(".prefab.json", "");
        return SceneSerializer.BuildSceneRoot(doc.RootElement, stem, path, NodeIds.For(World), isInstance: false);
    }

    /// <summary>Open another scene for editing (edit mode): it replaces the current one.</summary>
    public bool OpenScene(string path, bool force = false, bool ask = true)
    {
        var tree = World.Scene.Tree;
        if (PlayState == EditorPlayState.Play)
        {
            Notify("Stop the game first", EditorTheme.Warn);
            return false;
        }
        if (!force && tree.CurrentScene is { } cs && SceneFiles.IsDirty(cs))
        {
            if (ask)
                Dialogs.ConfirmDiscard(this, path);
            return false;
        }
        try
        {
            var root = tree.ChangeSceneNow(PackedScene.Load(ProjectPaths.Canonical(path)));
            Undo.Clear();
            _savedCount = 0;
            _savedTop = null;
            Select(null);
            Notify($"Editing {root.SceneFilePath}");
            AddRecentScene(root.SceneFilePath!);
            return true;
        }
        catch (Exception e) { Notify($"Can't open {path}: {e.Message}", EditorTheme.Err); return false; }
    }

    private readonly List<string> _recentScenes = new();
    public IReadOnlyList<string> RecentScenes => _recentScenes;
    private void AddRecentScene(string path)
    {
        _recentScenes.Remove(path);
        _recentScenes.Insert(0, path);
        if (_recentScenes.Count > 10)
            _recentScenes.RemoveAt(_recentScenes.Count - 1);
    }

    // ═════════════════════════════════════════════════════════════════════
    //  New Script / Scene / Resource
    // ═════════════════════════════════════════════════════════════════════

    /// <summary>Create a file from a template. A new script (C# or TypeScript) is compiled by the editor host right away
    /// (hot reload); with <paramref name="attachTo"/> it is attached to that node once the reload is up. The first
    /// TypeScript script also sets the project up for TypeScript (tsconfig.json, the csproj's build step).</summary>
    public string? CreateFromTemplate(TemplateInfo t, string name, string folder, SimObject? attachTo = null)
    {
        var file = Path.Combine(ProjectRoot, folder, name + t.Extension);
        bool code = EditorTemplates.IsCode(t);
        LastCreateError = null;
        if (code && CodeNameTaken(t, name, file) is { } taken)
        {
            Notify(LastCreateError = taken, EditorTheme.Err);
            return null;
        }
        LastProjectSetup = t.Extension == ".ts" && !File.Exists(file) ? EditorTemplates.EnsureTypeScript(ProjectRoot) : new List<string>();
        foreach (var line in LastProjectSetup)
            Notify(line.StartsWith('!') ? line[1..] : line, line.StartsWith('!') ? EditorTheme.Warn : EditorTheme.Ok);
        var err = EditorTemplates.Create(t, file);
        if (err != null)
        {
            Notify(LastCreateError = err, EditorTheme.Err);
            return null;
        }
        SourceIndex.Invalidate();
        Notify($"Created {CreationSites.Relative(file, ProjectRoot)}" + (code && Host != null ? " — compiling…" : ""), EditorTheme.Ok);
        if (t.Extension == ".ts" && !EditorTemplates.InTsScripts(ProjectRoot, file))
            Notify("TypeScript compiles from scripts/ (scripts/**/*.ts): move the file there", EditorTheme.Warn);
        if (code && EditorTemplates.IsScript(t) && attachTo != null && Host?.Store is { } store)
        {
            store["attach:" + ProjectRoot] = new JsonObject { ["node"] = NodePaths.PathOf(attachTo), ["type"] = EditorTemplates.Identifier(name) }.ToJsonString();
            StashUnsavedForReload();
        }
        return file;
    }

    /// <summary>In edit mode: a node under the edited scene that is not part of its file (built by a <c>[Tool]</c> /
    /// <c>@Tool</c> script while editing): shown orange in the tree, never saved.</summary>
    public bool IsToolBuilt(SimObject n)
    {
        if (PlayState != EditorPlayState.Edit || n.Tree?.CurrentScene is not { } cs || ReferenceEquals(n, cs) || !NodePaths.IsAncestorOf(cs, n))
            return false;
        // the node, or a node it hangs under, was added by code: no owner (a scene a tool script instantiates, such as the
        // TypeScript sample's fence posts, is an unowned scene root; only its own nodes are owned, by it)
        for (var a = n; a != null && !ReferenceEquals(a, cs); a = a.Parent)
            if (a.Owner == null)
                return true;
        return false;
    }

    /// <summary>Why the last <see cref="CreateFromTemplate"/> made nothing (null: it did).</summary>
    public string? LastCreateError
    {
        get; private set;
    }

    /// <summary>What the last <see cref="CreateFromTemplate"/> did to set the project up for TypeScript (empty: nothing).</summary>
    public IReadOnlyList<string> LastProjectSetup { get; private set; } = Array.Empty<string>();

    /// <summary>Scripts and resource types share the project's root namespace: one class per name (C# or TypeScript).
    /// Null when <paramref name="name"/> is free.</summary>
    private string? CodeNameTaken(TemplateInfo t, string name, string file)
    {
        var id = EditorTemplates.Identifier(name);
        var dir = Path.GetDirectoryName(file)!;
        foreach (var ext in new[] { ".cs", ".ts" })
        {
            var other = Path.Combine(dir, name + ext);
            if (ext != t.Extension && File.Exists(other))
                return $"{CreationSites.Relative(other, ProjectRoot)} exists (one class per name: scripts and resources share the project's namespace)";
        }
        Type? existing = null;
        try
        {
            existing = ClassDB.FindType(id);
        }
        catch (Exception e) { return e.Message; }
        if (existing != null && !File.Exists(file))
            return $"a class named {id} already exists ({existing.FullName}{(SourceIndex.FindType(this, id) is { } at ? ", " + CreationSites.Relative(at.File, ProjectRoot) : "")}): pick another name";
        return null;
    }

    /// <summary>After a reload: attach the script a "New Script" asked for.</summary>
    private void AttachPendingScript()
    {
        if (Host?.Store is not { } store || !store.TryGetValue("attach:" + ProjectRoot, out var s))
            return;
        var j = JsonNode.Parse(s)!.AsObject();
        var node = NodePaths.Find(World, j["node"]!.ToString());
        var type = ClassDB.FindType(j["type"]!.ToString(), typeof(NodeScript));
        if (node == null || type == null)
            return;   // not compiled yet (build error): try again next frame
        store.Remove("attach:" + ProjectRoot);
        AddScript(node, type);
        Select(node);
    }

    // ═════════════════════════════════════════════════════════════════════
    //  game extensions
    // ═════════════════════════════════════════════════════════════════════

    /// <summary>The game's <see cref="IEditorExtension"/>s (domain lists, commands, focus).</summary>
    public IReadOnlyList<IEditorExtension> Extensions
    {
        get;
    }
}

/// <summary>Attach or detach a script / behaviour (undo does the opposite with the same instance).</summary>
internal sealed class ScriptCommand : IEditorCommand
{
    private readonly SimObject _node;
    private readonly object _script;
    private readonly bool _add;
    public string Label
    {
        get;
    }
    public SimObject? Node => _node;
    public ScriptCommand(SimObject node, object script, bool add)
    {
        _node = node;
        _script = script;
        _add = add;
        Label = $"{(add ? "Attach" : "Remove")} {script.GetType().Name} {(add ? "to" : "from")} {node.Name}";
    }
    private void Attach()
    {
        switch (_script)
        {
            case NodeScript ns:
                _node.AddScript(ns);
                break;
            case IBehavior b:
                _node.AddBehavior(b);
                break;
            case IComponent c:
                _node.AddComponent(c);
                break;
        }
    }
    private void Detach()
    {
        switch (_script)
        {
            case NodeScript ns:
                _node.RemoveScript(ns);
                break;
            case IBehavior b:
                _node.RemoveBehavior(b);
                break;
            case IComponent c:
                _node.RemoveComponent(c);
                break;
        }
    }
    public void Do()
    {
        if (_add)
            Attach();
        else
            Detach();
    }
    public void Undo()
    {
        if (_add)
            Detach();
        else
            Attach();
    }
}

internal sealed class ConnectCommand : IEditorCommand
{
    private readonly EditorShell _s;
    private readonly SimObject _from, _to;
    private readonly EditorSignal _sig;
    private readonly string _method;
    private readonly bool _deferred, _oneShot, _disconnect;
    public bool Ok
    {
        get; private set;
    }
    public string Message { get; private set; } = "";
    public string Label
    {
        get;
    }
    public SimObject? Node => _from;
    public ConnectCommand(EditorShell s, SimObject from, EditorSignal sig, SimObject to, string method, bool deferred, bool oneShot, bool disconnect = false)
    {
        _s = s;
        _from = from;
        _sig = sig;
        _to = to;
        _method = method;
        _deferred = deferred;
        _oneShot = oneShot;
        _disconnect = disconnect;
        Label = $"{(disconnect ? "Disconnect" : "Connect")} {from.Name}.{sig.Name} → {to.Name}.{method}";
    }
    private void Connect()
    {
        Ok = _s.Model.Connect(_from, _sig, _to, _method, _deferred, _oneShot, out var m);
        Message = m;
    }
    private void Disconnect() => _s.Model.Disconnect(_from, _sig, new EditorConnection(_to.Name, _method, null, _to));
    public void Do()
    {
        if (_disconnect)
            Disconnect();
        else
            Connect();
    }
    public void Undo()
    {
        if (_disconnect)
            Connect();
        else
            Disconnect();
    }
}

/// <summary>Swap an instance for a rebuilt one (revert overrides); undo rebuilds the old one from its saved form.</summary>
internal sealed class ReplaceInstanceCommand : IEditorCommand
{
    private readonly EditorShell _s;
    private readonly JsonObject _before;
    private readonly SimObject? _owner, _parent;
    private readonly int _index;
    public SimObject? Current
    {
        get; private set;
    }
    public string Label
    {
        get;
    }
    public SimObject? Node => _parent;
    public ReplaceInstanceCommand(EditorShell s, SimObject inst, bool revert)
    {
        _s = s;
        Current = inst;
        _owner = inst.Owner;
        _parent = inst.Parent;
        _index = inst.GetIndex();
        _before = SceneFiles.GetInstanceJson(inst);
        Label = $"Revert {inst.Name} to its scene";
    }
    public void Do()
    {
        if (Current == null)
            return;
        Current = SceneFiles.RevertOverrides(Current);
        _s.Select(Current, record: false);
    }
    public void Undo()
    {
        if (Current == null || _parent == null)
            return;
        using var doc = JsonDocument.Parse(_before.ToJsonString());
        var old = SceneSerializer.ReadInstanceFromJson(doc.RootElement, NodeIds.For(_s.World), _owner);
        Current.Free();
        _parent.AddChildAt(old, Math.Min(_index, _parent.ChildCount));
        old.Name = _before["name"]?.ToString() ?? old.Name;
        Current = old;
        _s.Select(old, record: false);
    }
}

/// <summary>Make an instance local; undo restores the instance link and the internal ownership.</summary>
internal sealed class UnpackCommand : IEditorCommand
{
    private readonly SimObject _inst;
    private readonly string? _path;
    private readonly SceneFileInfo? _info;
    private readonly List<(SimObject Node, SimObject? Owner)> _owners;
    public string Label
    {
        get;
    }
    public SimObject? Node => _inst;
    public UnpackCommand(SimObject inst)
    {
        _inst = inst;
        _path = inst.SceneFilePath;
        _info = inst.SceneInfo;
        _owners = inst.Descendants(includeSelf: false).Select(n => (n, n.Owner)).ToList();
        Label = $"Make {inst.Name} local";
    }
    public void Do() => SceneFiles.Unpack(_inst);
    public void Undo()
    {
        _inst.SceneFilePath = _path;
        _inst.SceneInfo = _info;
        foreach (var (n, o) in _owners)
            n.Owner = o;
    }
}
