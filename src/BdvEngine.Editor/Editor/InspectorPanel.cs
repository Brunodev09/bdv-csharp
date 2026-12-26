using System.Numerics;
using System.Text;
using ImGuiNET;

namespace BdvEngine.Editor;

/// <summary>
/// The Inspector: the selected node (header, "where did this come from?", scene-instance badge, groups, Transform,
/// one section per script/component — Mesh, Material, Light, Skinned, Animator, LOD, Instanced get dedicated drawers —
/// and the objects linked to the node), or any plain object you navigated to (Back/Forward with Alt+←/→).
/// </summary>
internal sealed class InspectorPanel : Panel
{
    protected override string Title => DockLayout.Inspector;
    private readonly ObjectInspector _oi;
    private bool _showQuat;

    public InspectorPanel(EditorShell s) : base(s) => _oi = new ObjectInspector(s);

    public ObjectInspector Objects => _oi;

    protected override void DrawContent()
    {
        NavBar();
        if (S.PlayState == EditorPlayState.Play)
        {
            EditorTheme.Colored(EditorTheme.Accent, $"{Icons.Play} Playing a copy of the scene — changes here are discarded on Stop");
            EditorTheme.Tooltip("Tweak freely while playing. To keep a value, note it (⎘ copies a section), Stop, and set it in edit mode.\nShared resources (.res.json, materials) are the same objects in both, so their edits stay.");
        }
        if (S.InspectedObject != null)
        {
            if (S.Three is { Active: true } tb && ThreeInspector.Handles(S.InspectedObject))
                tb._inspector.Draw(S.InspectedObject);
            else
                DrawObject(S.InspectedObject);
            return;
        }
        var n = S.Selected;
        if (n == null && S.Three is { Active: true })
        {
            ImGui.Spacing();
            EditorTheme.Hint("Click something in the viewport (Alt+click while the game has the mouse, or turn on Select),\nor pick a row of the page's scenes in the Scene panel. The page's HTML is in Elements.");
            return;
        }
        if (n == null)
        {
            ImGui.Spacing();
            EditorTheme.Hint("Click something in the viewport, pick a row in the Scene tree,\nor choose World above the tree for the environment.");
            ImGui.Spacing();
            if (ImGui.Button($"{Icons.Gear} Inspect World / Environment"))
                S.InspectObject(S.World);
            return;
        }
        if (S.Selection.Count > 1)
            MultiBanner();
        DrawNode(n);
    }

    private void MultiBanner()
    {
        var sel = S.Selection;
        ImGui.PushStyleColor(ImGuiCol.ChildBg, new Vector4(0.16f, 0.2f, 0.28f, 1));
        ImGui.BeginChild("multi", new Vector2(-1, ImGui.GetFrameHeightWithSpacing() * 2 + 8), ImGuiChildFlags.Borders);
        EditorTheme.Colored(EditorTheme.Selection, $"{sel.Count} nodes selected");
        ImGui.SameLine();
        EditorTheme.Dim("— the gizmo moves them together; below: the last one clicked");
        if (ImGui.SmallButton("Duplicate all"))
            S.DuplicateSelected();
        ImGui.SameLine();
        if (ImGui.SmallButton("Delete all"))
            S.DeleteSelected();
        ImGui.SameLine();
        if (ImGui.SmallButton("Drop to ground"))
            S.DropToGround();
        ImGui.SameLine();
        if (ImGui.SmallButton("Copy"))
            S.CopySelection();
        ImGui.SameLine();
        if (ImGui.SmallButton("Clear"))
            S.Select(S.Selected);
        ImGui.EndChild();
        ImGui.PopStyleColor();
    }

    private void NavBar()
    {
        ImGui.BeginDisabled(!S.CanGoBack);
        if (ImGui.ArrowButton("##back", ImGuiDir.Left))
            S.GoBack();
        ImGui.EndDisabled();
        EditorTheme.Tooltip("Back (Alt+←)");
        ImGui.SameLine(0, 2);
        ImGui.BeginDisabled(!S.CanGoForward);
        if (ImGui.ArrowButton("##fwd", ImGuiDir.Right))
            S.GoForward();
        ImGui.EndDisabled();
        EditorTheme.Tooltip("Forward (Alt+→)");
        ImGui.SameLine();
        if (ImGui.Button($"{Icons.Copy} Context"))
            S.CopyContext();
        EditorTheme.Tooltip("Copy context for Claude (Ctrl+Shift+C): node path, components and values, where it was created with the code around it, linked objects — as markdown");
        foreach (var a in InspectorActions.All)
        {
            bool shown;
            try
            {
                shown = a.Shown(S, S.Selected, S.InspectedObject);
            }
            catch { shown = false; }
            if (!shown)
                continue;
            ImGui.SameLine();
            if (ImGui.Button(a.Label))
            {
                try
                {
                    a.Run(S, S.Selected, S.InspectedObject);
                }
                catch (Exception e) { S.Notify($"{a.Label}: {e.Message}", EditorTheme.Err); }
            }
            EditorTheme.Tooltip(a.Tooltip);
        }
        ImGui.Separator();
    }

    // ═════════════════════════════════════════════════════════════════════
    //  node
    // ═════════════════════════════════════════════════════════════════════

    private void DrawNode(SimObject n)
    {
        _oi.ContextNode = n;
        _overrides = S.Model is StandardEditorModel sm && S.Model.IsStandard ? sm.OverriddenKeys(n) : CodeTransformKeys(n);
        // ── header ──
        var icon = n.SourceKind != AssetKind.None ? Icons.Instance : Icons.Node;
        ImGui.PushFont(EditorTheme.Or(EditorTheme.HeadFont));
        EditorTheme.Colored(EditorTheme.Accent, icon);
        ImGui.PopFont();
        ImGui.SameLine();
        string name = n.Name;
        ImGui.SetNextItemWidth(-60);
        if (ImGui.InputText("##name", ref name, 256, ImGuiInputTextFlags.EnterReturnsTrue))
            S.Rename(n, name);
        EditorTheme.Tooltip("Name (Enter to apply; undoable)");
        ImGui.SameLine();
        bool vis = n.Visible;
        if (ImGui.Checkbox("##vis", ref vis))
            S.SetVisible(n, vis);
        EditorTheme.Tooltip("Visible");
        ImGui.SameLine();
        if (EditorTheme.IconButton(Icons.Target, "Frame in the viewport (F)"))
            S.Viewport.FrameSelected();

        var path = NodePaths.PathOf(n);
        ImGui.PushStyleColor(ImGuiCol.Text, EditorTheme.TextDim);
        ImGui.PushTextWrapPos(0);
        ImGui.TextUnformatted(path);
        ImGui.PopTextWrapPos();
        ImGui.PopStyleColor();
        if (ImGui.IsItemClicked())
        {
            ImGui.SetClipboardText(path);
            S.Notify("Path copied");
        }
        EditorTheme.Tooltip("Node path (click to copy). Use it with /editor/select?path=…");
        var meta = new StringBuilder($"#{n.Id}");
        if (n.Children.Count > 0)
            meta.Append($" · {n.Children.Count} children");
        if (S.SelectedInstance >= 0)
            meta.Append($" · instance {S.SelectedInstance}");
        if (S.Model.UniqueName(n) is { } un)
            meta.Append($" · %{un}");
        EditorTheme.Dim(meta.ToString());
        if (n.Parent is { Parent: not null } parent)
        {
            ImGui.SameLine();
            if (EditorTheme.LinkText($"{Icons.Back} {parent.Name}", "Select the parent (Esc)"))
                S.Select(parent);
        }
        if (!NodePaths.IsShown(n))
        {
            var hider = n;
            for (var a = n; a != null; a = a.Parent)
                if (!a.Visible)
                {
                    hider = a;
                    break;
                }
            EditorTheme.Colored(EditorTheme.Warn, ReferenceEquals(hider, n) ? $"{Icons.EyeOff} hidden (Visible = false)" : $"{Icons.EyeOff} hidden by {hider.Name}");
            EditorTheme.Tooltip("Not drawn. The game may set Visible itself (e.g. culling what its own camera can't see).");
        }

        CreationBlock(n);
        InstanceBadge(n);
        CodeOverridesBadge(n);
        GroupsRow(n);
        ImGui.Spacing();

        // ── transform ──
        if (ImGui.CollapsingHeader("Transform", ImGuiTreeNodeFlags.DefaultOpen))
            DrawTransform(n);

        // ── scripts & components ──
        int i = 0;
        foreach (var sc in S.Model.Scripts(n).ToList())
        {
            ImGui.PushID(i++);
            DrawScript(n, sc);
            ImGui.PopID();
        }

        // ── linked / owning objects ──
        DrawLinks(n);

        // ── add ──
        ImGui.Spacing();
        if (S.Model.AttachableScripts().Count > 0 || S.Model.IsStandard)
        {
            if (ImGui.Button($"{Icons.Script} Attach Script…"))
                Dialogs.Open(DialogKind.AttachScript, S);
            EditorTheme.Tooltip("Attach one of the project's scripts (or create a new one) to this node — undoable");
            ImGui.SameLine();
        }
        if (ImGui.Button("Add child node"))
            S.AddChild(n);
        ImGui.SameLine();
        if (ImGui.Button("Duplicate"))
            S.DuplicateSelected();
        ImGui.SameLine();
        if (ImGui.Button("Delete"))
            S.DeleteSelected();
    }

    /// <summary>Where a scene node is written: its scene file and the line of its entry.</summary>
    internal static (string File, int Line)? SceneSource(SimObject n)
    {
        if (!global::BdvEngine.Project.IsLoaded)
            return null;
        var root = SceneFiles.SceneRootOf(n);
        if (root?.SceneFilePath == null)
            return null;
        var file = ProjectPaths.ToFilePath(root.SceneFilePath);
        if (!File.Exists(file))
            return null;
        if (ReferenceEquals(root, n))
            return (file, 1);
        try
        {
            var rx = new System.Text.RegularExpressions.Regex("\"name\"\\s*:\\s*\"" + System.Text.RegularExpressions.Regex.Escape(n.Name) + "\"");
            var lines = File.ReadAllLines(file);
            for (int i = 0; i < lines.Length; i++)
                if (rx.IsMatch(lines[i]))
                    return (file, i + 1);
        }
        catch { }
        return (file, 1);
    }

    private void CreationBlock(SimObject n)
    {
        SceneLine(n);
        if (SceneSource(n) is { } src && (n.Owner != null || n.SceneFilePath != null))
        {
            EditorTheme.Dim("Defined in");
            ImGui.SameLine();
            if (EditorTheme.LinkText($"{CreationSites.Relative(src.File, S.ProjectRoot)}:{src.Line}", "Show the node's entry in the Source panel"))
                S.Source.Show(src.File, src.Line);
            ImGui.SameLine();
            if (ImGui.SmallButton($"open {Icons.Link}##sopen"))
                S.OpenInEditor(src.File, src.Line);
            return;
        }
        var site = CreationSites.Of(n);
        if (site == null)
        {
            if (!CreationSites.Enabled)
                EditorTheme.Hint("Creation site not recorded (launch with tools/bdv-editor or --editor).");
            else
            {
                // a child built by the engine (glTF import): show the nearest ancestor that has one
                for (var p = n.Parent; p != null; p = p.Parent)
                    if (CreationSites.Of(p) is { } ps)
                    {
                        EditorTheme.Hint($"Built by the engine inside {p.Name}, created at:");
                        SiteLines(ps, n.GetHashCode());
                        return;
                    }
                EditorTheme.Hint(CreationSites.Skipped > 0 ? "Not recorded (created during a spawn burst: sampled)." : "Created by engine code only.");
            }
            return;
        }
        ImGui.PushStyleColor(ImGuiCol.Text, EditorTheme.TextDim);
        ImGui.TextUnformatted("Created at");
        ImGui.PopStyleColor();
        SiteLines(site, n.GetHashCode());
    }

    /// <summary>The <see cref="GameScene"/> that made the node (a game of scenes): its details are one click
    /// away.</summary>
    private void SceneLine(SimObject n)
    {
        if (SceneBoard.SceneOf(n) is not { } scene)
            return;
        EditorTheme.Dim("In scene");
        ImGui.SameLine();
        string name = scene.GetType().Name;
        if (EditorTheme.LinkText(name, "Show the scene: its fields, timers, events and code"))
            S.Plugin<GameScenesPanel>()?.Choose(name);
    }

    private void SiteLines(CreationSite site, int id)
    {
        if (site.Top is not { } top)
            return;
        ImGui.SameLine();
        if (EditorTheme.LinkText(top.Where(), "Show this line in the Source panel"))
        {
            if (top.File != null)
                S.Source.Show(top.File, top.Line);
        }
        ImGui.SameLine();
        if (ImGui.SmallButton($"open {Icons.Link}##open{id}") && top.File != null)
            S.OpenInEditor(top.File, top.Line, top.Column);
        EditorTheme.Tooltip($"Open in your code editor: {S.Settings.OpenCommand}\n(Edit > Preferences to use Cursor or another editor)");
        // the call chain, innermost first
        ImGui.Indent(10);
        for (int k = 0; k < site.Frames.Length; k++)
        {
            var f = site.Frames[k];
            ImGui.PushStyleColor(ImGuiCol.Text, k == 0 ? EditorTheme.Text : EditorTheme.TextDim);
            string label = (k == 0 ? "in " : "← ") + f.Method;
            ImGui.TextUnformatted(label);
            ImGui.PopStyleColor();
            if (f.File != null)
            {
                if (ImGui.IsItemHovered())
                {
                    EditorTheme.TipNow($"{f.Where()}  — click to show, double-click to open in your code editor");
                    ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
                }
                if (ImGui.IsItemClicked())
                    S.Source.Show(f.File, f.Line);
                if (ImGui.IsItemHovered() && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left))
                    S.OpenInEditor(f.File, f.Line, f.Column);
            }
            if (k >= 4 && site.Frames.Length > 6)
            {
                EditorTheme.Dim($"  … {site.Frames.Length - k - 1} more");
                break;
            }
        }
        ImGui.Unindent(10);
        if (site.Count > 1)
            EditorTheme.Dim($"{site.Count:N0} nodes were built at this call stack");
    }

    private void InstanceBadge(SimObject n)
    {
        var inst = S.Model.InstanceOf(n);
        if (inst == null)
            return;
        bool standard = SceneFiles.IsInstanceRoot(inst.Root);
        ImGui.PushStyleColor(ImGuiCol.Text, EditorTheme.Link);
        var label = inst.IsRoot ? $"{Icons.Instance} instance of {inst.Path}" : $"{Icons.Instance} inside instance {inst.Root.Name} ({inst.Path})";
        ImGui.PushTextWrapPos(0);
        ImGui.TextUnformatted(label);
        ImGui.PopTextWrapPos();
        ImGui.PopStyleColor();
        EditorTheme.Tooltip($"A {inst.Kind}: its nodes come from the file. Values you change here are overrides (orange); right-click one to revert it.");
        if (!inst.IsRoot)
        {
            if (ImGui.SmallButton($"{Icons.Back} instance root"))
                S.Select(inst.Root);
            ImGui.SameLine();
        }
        if (standard)
        {
            int overrides = _overrides?.Count ?? 0;
            if (inst.IsRoot)
            {
                bool any = SceneFiles.HasOverrides(inst.Root);
                ImGui.BeginDisabled(!any);
                if (ImGui.SmallButton("Revert all"))
                    S.RevertInstance(inst.Root);
                ImGui.EndDisabled();
                EditorTheme.Tooltip(any ? "Drop every override of this instance (keeps where you placed it) — undoable" : "No overrides");
                ImGui.SameLine();
            }
            if (ImGui.SmallButton("Open scene"))
                S.OpenScene(inst.Path);
            EditorTheme.Tooltip("Edit the source scene (every instance of it updates on save)");
            ImGui.SameLine();
            if (inst.IsRoot && ImGui.SmallButton("Make local"))
                S.UnpackInstance(inst.Root);
            if (inst.IsRoot)
                EditorTheme.Tooltip("Unpack: the nodes become ordinary nodes of this scene and stop following the file (undoable)");
            if (overrides > 0)
            {
                ImGui.SameLine();
                EditorTheme.Colored(EditorTheme.Override, $"{overrides} override(s) here");
                EditorTheme.Tooltip(string.Join("\n", _overrides!));
            }
            return;
        }
        if (inst.IsRoot && n.SourceKind == AssetKind.Prefab)
        {
            if (ImGui.SmallButton("Unpack"))
                S.UnpackInstance(n);
            EditorTheme.Tooltip("Sever the link: the node then saves in full (undoable)");
            ImGui.SameLine();
        }
        var file = Path.IsPathRooted(inst.Path) ? inst.Path : Path.Combine(S.ProjectRoot, inst.Path);
        if (File.Exists(file) && ImGui.SmallButton("Open file"))
            S.Source.Show(file, 1);
    }

    private string _newGroup = "";
    private IReadOnlySet<string>? _overrides;

    private void GroupsRow(SimObject n)
    {
        var groups = S.Model.Groups(n);
        EditorTheme.Dim($"{Icons.Group} Groups:");
        foreach (var g in groups)
        {
            ImGui.SameLine();
            bool persistent = S.Model.IsPersistentGroup(n, g);
            ImGui.PushStyleColor(ImGuiCol.Button, persistent ? new Vector4(0.2f, 0.3f, 0.45f, 1) : new Vector4(0.2f, 0.22f, 0.25f, 1));
            ImGui.SmallButton($"{g}##grp");
            ImGui.PopStyleColor();
            EditorTheme.Tooltip(persistent ? $"{g} — saved with the scene. Right-click to remove." : $"{g} — added by code at run time (not saved)");
            if (ImGui.BeginPopupContextItem($"grp_{g}"))
            {
                if (ImGui.MenuItem("Remove from group"))
                    S.SetGroup(n, g, false);
                if (ImGui.MenuItem("Select all in group"))
                    S.SelectMany(S.World.Scene.Tree.GetNodesInGroup(g));
                ImGui.EndPopup();
            }
        }
        ImGui.SameLine();
        if (ImGui.SmallButton("+##addgrp"))
        {
            _newGroup = "";
            ImGui.OpenPopup("addgrp");
        }
        EditorTheme.Tooltip("Add to a group (saved with the scene; undoable)");
        if (ImGui.BeginPopup("addgrp"))
        {
            if (ImGui.IsWindowAppearing())
                ImGui.SetKeyboardFocusHere();
            ImGui.SetNextItemWidth(160);
            if (ImGui.InputTextWithHint("##g", "group", ref _newGroup, 64, ImGuiInputTextFlags.EnterReturnsTrue) && _newGroup.Trim().Length > 0)
            {
                S.SetGroup(n, _newGroup.Trim(), true);
                ImGui.CloseCurrentPopup();
            }
            foreach (var g in S.World.Scene.Tree.GroupNames.Where(g => !groups.Contains(g)).Take(20))
                if (ImGui.Selectable(g))
                {
                    S.SetGroup(n, g, true);
                    ImGui.CloseCurrentPopup();
                }
            ImGui.EndPopup();
        }
    }

    // ═════════════════════════════════════════════════════════════════════
    //  transform
    // ═════════════════════════════════════════════════════════════════════

    private void DrawTransform(SimObject n)
    {
        var t = n.Transform;
        if (!ObjectInspector.BeginProps("transform"))
            return;
        // position
        TransformRow(n, "Position", () => t.Position, v => t.Position = (Vector3)v!, "Local position (metres)", key: "position");
        // rotation
        if (t.UseOrientation)
        {
            if (_showQuat)
                _oi.Row(new Slot
                {
                    Label = "Orientation (quat)",
                    Type = typeof(Vector4),
                    Get = () => { var q = t.Orientation; return new Vector4(q.X, q.Y, q.Z, q.W); },
                    Set = v => { var q4 = (Vector4)v!; var q = new Quaternion(q4.X, q4.Y, q4.Z, q4.W); t.Orientation = q.LengthSquared() > 1e-8f ? Quaternion.Normalize(q) : Quaternion.Identity; },
                    Key = (t, "Orientation")
                }, "tq");
            else
                TransformRow(n, "Rotation XYZ°", () => EulerMath.ToDeg(EulerMath.ThreeXyzNice(t.Orientation)),
                    v => t.Orientation = EulerMath.QuaternionFromThreeXyz(EulerMath.ToRad((Vector3)v!)),
                    "Quaternion orientation shown as three.js Euler order XYZ, in degrees (what Three.Euler / SetEuler take, in radians)", deg: true, key: "quaternion");
        }
        else
            TransformRow(n, "Rotation °", () => EulerMath.ToDeg(t.Rotation), v => t.Rotation = EulerMath.ToRad((Vector3)v!),
                "Transform.Rotation in degrees (engine order: X, then Y, then Z about fixed axes = three.js 'ZYX'). Code stores radians.", deg: true, key: "rotation");
        TransformRow(n, "Scale", () => t.Scale, v => t.Scale = (Vector3)v!, "Local scale", key: "scale");
        // world readouts
        var wm = n.WorldMatrix;
        if (Matrix4x4.Decompose(wm, out var ws, out var wq, out var wp))
        {
            _oi.Row(new Slot
            {
                Label = "World position",
                Type = typeof(Vector3),
                Get = () => n.WorldMatrix.Translation,
                Set = v => { var target = (Vector3)v!; t.Position = n.Parent != null && Matrix4x4.Invert(n.Parent.WorldMatrix, out var inv) ? Vector3.Transform(target, inv) : target; },
                Key = (t, "WorldPosition"),
                Tooltip = "World-space position — editing it moves the node (through its parent)",
            }, "twp");
            var we = EulerMath.ToDeg(EulerMath.ThreeXyzNice(wq));
            ObjectInspector.InfoRow("World rotation", $"{we.X:0.#}°, {we.Y:0.#}°, {we.Z:0.#}°", tip: "three.js XYZ Euler, degrees (read-only)");
            ObjectInspector.InfoRow("World scale", $"{ws.X:0.###}, {ws.Y:0.###}, {ws.Z:0.###}");
        }
        ObjectInspector.EndProps();
        if (ImGui.SmallButton("Reset"))
            S.Undo.Push(new TransformCommand(n, TransformState.Of(t), new TransformState(Vector3.Zero, Vector3.Zero, Vector3.One, Quaternion.Identity, t.UseOrientation), "Reset"));
        EditorTheme.Tooltip("Position 0, no rotation, scale 1 (undoable)");
        ImGui.SameLine();
        if (ImGui.SmallButton("Copy as code"))
        {
            ImGui.SetClipboardText(TransformCode(n));
            S.Notify("Transform copied as C#");
        }
        ImGui.SameLine();
        bool uo = t.UseOrientation;
        if (ImGui.Checkbox("quat", ref uo))
        {
            var before = TransformState.Of(t);
            var q = EulerMath.LocalRotation(t);
            var after = before with
            {
                UseOrientation = uo,
                Orientation = uo ? q : before.Orientation,
                Rotation = uo ? before.Rotation : EulerMath.EngineEulerFromQuaternion(q)
            };
            S.Undo.Push(new TransformCommand(n, before, after, "Rotation mode"));
        }
        EditorTheme.Tooltip("Transform.UseOrientation: the quaternion path (games ported from three.js use it via SetEuler). Toggling converts the rotation.");
        if (t.UseOrientation)
        {
            ImGui.SameLine();
            ImGui.Checkbox("raw", ref _showQuat);
            EditorTheme.Tooltip("Show the raw quaternion (x, y, z, w) instead of XYZ degrees");
        }
    }

    private void TransformRow(SimObject n, string label, Func<object> get, Action<object?> set, string tip, bool deg = false, string? key = null)
    {
        var t = n.Transform;
        ImGui.TableNextRow();
        ImGui.TableSetColumnIndex(0);
        ImGui.AlignTextToFramePadding();
        bool overridden = key != null && _overrides != null && (_overrides.Contains(key) || (key is "rotation" or "quaternion" && (_overrides.Contains("rotation") || _overrides.Contains("quaternion"))));
        if (overridden)
            EditorTheme.Colored(EditorTheme.Override, label);
        else
            ImGui.TextUnformatted(label);
        EditorTheme.Tooltip(overridden ? tip + "\nOverridden on this instance — right-click to revert to the scene's value" : tip);
        if (overridden && ImGui.BeginPopupContextItem($"rv{label}"))
        {
            if (ImGui.MenuItem("Revert to scene value"))
                RevertTransform(n, key!);
            ImGui.EndPopup();
        }
        ImGui.TableSetColumnIndex(1);
        ImGui.SetNextItemWidth(-float.Epsilon);
        var v = (Vector3)get();
        var before = TransformState.Of(t);
        if (ImGui.DragFloat3($"##{label}", ref v, deg ? 0.5f : MathF.Max(0.005f, v.Length() * 0.004f), 0, 0, deg ? "%.1f" : "%.3f"))
        {
            set(v);
            var after = TransformState.Of(t);
            S.Undo.Push(new TransformMergeCommand(n, before, after, label), execute: false);
        }
    }

    /// <summary>[editor-save] A code-first node's saved transform overrides, as the transform rows name them.</summary>
    private static HashSet<string>? CodeTransformKeys(SimObject n)
    {
        if (AuthoringOverrides.EntryFor(n) is not { } e)
            return null;
        var keys = new HashSet<string>();
        foreach (var k in e.Values.Keys)
            switch (k)
            {
                case "Transform.Position":
                    keys.Add("position");
                    break;
                case "Transform.Rotation":
                    keys.Add("rotation");
                    break;
                case "Transform.Orientation":
                    keys.Add("quaternion");
                    break;
                case "Transform.Scale":
                    keys.Add("scale");
                    break;
            }
        return keys;
    }

    private void RevertTransform(SimObject n, string key)
    {
        if (!S.Model.IsStandard)   // [editor-save] a code-first override: back to the game's value
        {
            var member = key switch
            {
                "position" => "Transform.Position",
                "scale" => "Transform.Scale",
                _ => null
            };
            bool ok = member != null ? S.Ledger.RevertOverride(n, member)
                : S.Ledger.RevertOverride(n, "Transform.Rotation") | S.Ledger.RevertOverride(n, "Transform.Orientation");
            S.Notify(ok ? $"{n.Name}.{key}: back to the game's value (Ctrl+S writes editor/overrides.json)" : "Nothing to revert", ok ? EditorTheme.Text : EditorTheme.Warn);
            return;
        }
        if (S.Model is not StandardEditorModel sm || sm.RevertTransform(n, key) is not { } r)
        {
            S.Notify("Nothing to revert", EditorTheme.Warn);
            return;
        }
        S.Undo.Push(new TransformCommand(n, r.Before, r.After, $"Revert {key}"));
        S.Notify($"{n.Name}.{key} back to the scene's value");
    }

    /// <summary>[editor-save] A code-first node with saved overrides: how many, Revert all, the Saved Edits panel.</summary>
    private void CodeOverridesBadge(SimObject n)
    {
        if (S.Model.IsStandard || AuthoringOverrides.EntryFor(n) is not { } e || e.Values.Count == 0)
            return;
        EditorTheme.Colored(EditorTheme.Override, $"{Icons.Dot} {e.Values.Count} saved override(s)");
        EditorTheme.Tooltip(string.Join("\n", e.Values.Select(kv => $"{kv.Key} = {kv.Value?.ToJsonString()}")) + $"\n\nfrom {CreationSites.Relative(AuthoringOverrides.FilePath ?? "editor/overrides.json", S.ProjectRoot)}: the engine sets them each time the game builds this node");
        ImGui.SameLine();
        if (ImGui.SmallButton("Revert all##cov"))
            S.Ledger.RevertOverride(n, null);
        EditorTheme.Tooltip("Back to the game's values (Ctrl+S writes the file; undoable)");
        ImGui.SameLine();
        if (ImGui.SmallButton("Saved Edits##cov"))
            S.FocusPanel("savededits");
    }

    private static string TransformCode(SimObject n)
    {
        var t = n.Transform;
        var sb = new StringBuilder();
        string V(Vector3 v) => $"new Vector3({F(v.X)}, {F(v.Y)}, {F(v.Z)})";
        sb.AppendLine($"// {NodePaths.PathOf(n)}");
        sb.AppendLine($"node.Transform.Position = {V(t.Position)};");
        if (t.UseOrientation)
        {
            var e = EulerMath.ThreeXyzNice(t.Orientation);
            sb.AppendLine($"node.Transform.SetEuler({F(e.X)}f, {F(e.Y)}f, {F(e.Z)}f);   // three.js XYZ radians");
        }
        else
            sb.AppendLine($"node.Transform.Rotation = {V(t.Rotation)};");
        sb.AppendLine($"node.Transform.Scale = {V(t.Scale)};");
        return sb.ToString();
    }

    internal static string F(float f) => f.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture) + (f % 1 == 0 ? "" : "f");

    // ═════════════════════════════════════════════════════════════════════
    //  scripts / components
    // ═════════════════════════════════════════════════════════════════════

    private void DrawScript(SimObject n, ScriptInfo sc)
    {
        var o = sc.Instance;
        string kind = sc.Kind switch
        {
            ScriptKind.Behavior => "behaviour",
            ScriptKind.Script => "script",
            _ => "component"
        };
        var icon = o switch
        {
            MeshComponent or LodComponent => Icons.Mesh,
            SkinnedMeshComponent => Icons.Bone,
            LightComponent => Icons.Light,
            Animator => Icons.Play,
            InstancedMeshComponent => Icons.Grid,
            _ => sc.Kind == ScriptKind.Component ? Icons.Box : Icons.Script,
        };
        bool open = ImGui.CollapsingHeader($"{icon}  {sc.Title}###sec", ImGuiTreeNodeFlags.DefaultOpen | ImGuiTreeNodeFlags.AllowOverlap);
        if (ImGui.BeginPopupContextItem("scctx"))
        {
            if (sc.Kind != ScriptKind.Component && ImGui.MenuItem("Remove script"))
                S.RemoveScript(n, o);
            if (ImGui.MenuItem("Find source"))
                S.Source.ShowType(o.GetType());
            if (ImGui.MenuItem("Copy values as C#"))
                ImGui.SetClipboardText(ValuesAsCode(o, sc.Title));
            if (ImGui.MenuItem("Pin in Data"))
                S.Data.Pin(o);
            ImGui.EndPopup();
        }
        // header buttons: copy as code, source
        ImGui.SameLine(MathF.Max(ImGui.GetCursorPosX() + 8, ImGui.GetWindowWidth() - (sc.Kind == ScriptKind.Component ? 60 : 84)));
        if (sc.Kind != ScriptKind.Component)
        {
            if (EditorTheme.IconButton(Icons.Error + "##rm", "Remove this script from the node (undoable)"))
            {
                S.RemoveScript(n, o);
                return;
            }
            ImGui.SameLine();
        }
        if (EditorTheme.IconButton(Icons.Copy + "##cc", "Copy this section's values as C# assignments"))
        {
            ImGui.SetClipboardText(ValuesAsCode(o, sc.Title));
            S.Notify($"{sc.Title} values copied as C#");
        }
        ImGui.SameLine();
        if (EditorTheme.IconButton(Icons.Code + "##src", $"Find the source of {o.GetType().Name}"))
            S.Source.ShowType(o.GetType());
        if (!open)
            return;
        var srcAt = sc.Kind != ScriptKind.Component && SourceIndex.FindType(S, o.GetType().Name) is { } sa && sa.File.StartsWith(S.ProjectRoot, StringComparison.Ordinal) ? sa : ((string File, int Line)?)null;
        bool tsScript = srcAt?.File.EndsWith(".ts", StringComparison.OrdinalIgnoreCase) == true;
        EditorTheme.Dim(kind + (tsScript ? " (TypeScript)" : "") + " · " + o.GetType().FullName);
        if (srcAt is { } at)
        {
            // the script's own file: a TypeScript script's .ts (its generated C# under obj/tsnet is never shown)
            ImGui.SameLine();
            if (EditorTheme.LinkText($"{CreationSites.Relative(at.File, S.ProjectRoot)}:{at.Line}", "Show the script in Source (double-click: open it in your code editor)"))
                S.Source.Show(at.File, at.Line);
            if (ImGui.IsItemHovered() && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left))
                S.OpenInEditor(at.File, at.Line);
        }
        switch (o)
        {
            case MeshComponent mc:
                MeshSection(mc.Mesh, n);
                MaterialSection(mc.Material, "mat");
                OverridesRow(mc);
                break;
            case SkinnedMeshComponent smc:
                MeshSection(smc.Mesh, n);
                SkinSection(smc);
                MaterialSection(smc.Material, "smat");
                break;
            case InstancedMeshComponent imc:
                InstancedSection(imc);
                MeshSection(imc.Mesh, n);
                MaterialSection(imc.Material, "imat");
                break;
            case LodComponent lod:
                LodSection(lod);
                break;
            case Animator an:
                AnimatorSection(an);
                break;
            case BillboardComponent bc:
                GenericSection(bc, n, "bb");
                MaterialSection(bc.Material, "bmat");
                break;
            default:
                GenericSection(o, n, "g");
                break;
        }
        ImGui.Spacing();
    }

    private void GenericSection(object o, SimObject n, string id)
    {
        if (!ObjectInspector.BeginProps(id))
            return;
        _oi.Members(o, id, n);
        // construction-parameter bag fields not mirrored on the live object
        object? data = o switch
        {
            BaseComponent bc => bc.Data,
            BaseBehavior bb => bb.Data,
            _ => null
        };
        if (data != null && !ReferenceEquals(data, o))
        {
            var live = new HashSet<string>(S.Model.Members(o.GetType()).Select(m => m.Name));
            var extra = S.Model.Members(data.GetType()).Where(m => m.IsPlain && !live.Contains(m.Name) && m.Name != "Name").ToList();
            if (extra.Count > 0)
            {
                ObjectInspector.InfoRow("data bag", data.GetType().Name, EditorTheme.TextDim, "Construction parameters this component was built from");
                foreach (var m in extra)
                    _oi.Member(data, m, id + ".data", n);
            }
        }
        ObjectInspector.EndProps();
    }

    private void OverridesRow(MeshComponent mc)
    {
        if (!ObjectInspector.BeginProps("mcflags"))
            return;
        _oi.Member(mc, MemberCache.For(typeof(MeshComponent)).First(m => m.Name == "CastShadows"), "mcf", null);
        _oi.Member(mc, MemberCache.For(typeof(MeshComponent)).First(m => m.Name == "ReceiveShadows"), "mcf", null);
        ObjectInspector.EndProps();
    }

    private void MeshSection(Mesh m, SimObject n)
    {
        if (!ImGui.TreeNodeEx($"Mesh  {m.VertexCount:N0} verts · {(m.IndexCount > 0 ? m.IndexCount / 3 : m.VertexCount / 3):N0} tris##mesh", ImGuiTreeNodeFlags.SpanFullWidth))
            return;
        if (ObjectInspector.BeginProps("meshinfo"))
        {
            ObjectInspector.InfoRow("Source", m.Source ?? "(built in code)");
            ObjectInspector.InfoRow("Vertices", $"{m.VertexCount:N0}  (stride {m.Stride} floats{(m.IsSkinned ? ", skinned" : "")}{(m.HasColors ? ", colours" : "")})");
            ObjectInspector.InfoRow("Indices", m.IndexCount > 0 ? $"{m.IndexCount:N0} ({(m.Indices32.Length > 0 ? "32" : "16")}-bit)" : "none (arrays)");
            ObjectInspector.InfoRow("Primitive", m.Primitive.ToString());
            if (m.DrawCount >= 0 || m.DrawStart > 0)
                ObjectInspector.InfoRow("Draw range", $"{m.DrawStart} + {m.DrawCount}");
            var attrs = "position, normal, uv" + (m.IsSkinned ? ", joints, weights" : "") + (m.HasColors ? ", color" : "");
            foreach (var a in m.CustomAttributes)
                attrs += $", {a.Name}";
            ObjectInspector.InfoRow("Attributes", attrs);
            var size = m.BoundsMax - m.BoundsMin;
            ObjectInspector.InfoRow("Bounds (local)", $"{size.X:0.###} × {size.Y:0.###} × {size.Z:0.###}", tip: $"min {m.BoundsMin}\nmax {m.BoundsMax}");
            _oi.Row(new Slot { Label = "Frustum culled", Type = typeof(bool), Get = () => m.FrustumCulled, Set = v => m.FrustumCulled = (bool)v!, Key = (m, "FrustumCulled") }, "mfc");
            ObjectInspector.EndProps();
        }
        ImGui.TreePop();
    }

    private void MaterialSection(Material mat, string id)
    {
        ImGui.PushID(id);
        bool open = ImGui.TreeNodeEx($"Material  {mat.Name}##m", ImGuiTreeNodeFlags.SpanFullWidth | ImGuiTreeNodeFlags.DefaultOpen);
        ImGui.SameLine();
        var c = mat.ColorLinear;
        ImGui.ColorButton("##sw", new Vector4(MathF.Pow(Math.Clamp(c.X, 0, 1), 1 / 2.2f), MathF.Pow(Math.Clamp(c.Y, 0, 1), 1 / 2.2f), MathF.Pow(Math.Clamp(c.Z, 0, 1), 1 / 2.2f), 1),
            ImGuiColorEditFlags.NoTooltip, new Vector2(14, 14));
        if (!open)
        {
            ImGui.PopID();
            return;
        }
        if (ObjectInspector.BeginProps("matprops"))
        {
            var members = MemberCache.For(typeof(Material));
            void M(string name)
            {
                var d = members.FirstOrDefault(x => x.Name == name);
                if (d != null)
                    _oi.Member(mat, d, "m", null);
            }
            M("Shading");
            M("Color");
            _oi.Row(new Slot
            {
                Label = "Color (linear)",
                Type = typeof(Vector4),
                Get = () => mat.ColorLinear,
                Set = v => mat.ColorLinear = (Vector4)v!,
                Key = ((object)mat, "ColorLinear"),
                Tooltip = "Exact linear RGBA (three.js float colours); setting Color resets it"
            }, "mcl");
            if (mat.Shading == MaterialShading.Pbr)
            {
                M("Metallic");
                M("Roughness");
                M("EnvIntensity");
            }
            M("Side");
            M("DoubleSided");
            M("Blend");
            M("AlphaCutoff");
            M("Emissive");
            M("EmissiveIntensity");
            M("NormalScale");
            M("AoStrength");
            M("UvScale");
            M("UvOffset");
            M("FlatShading");
            M("CastShadows");
            M("ReceiveShadows");
            M("ShadowSide");
            M("ShadowDoubleSided");
            M("DepthWrite");
            M("DepthTest");
            M("RenderOrder");
            M("ForceSinglePass");
            M("Persistent");
            MapRow("Diffuse map", mat.DiffuseTexture);
            MapRow("Normal map", mat.NormalTexture);
            MapRow("ORM map", mat.OrmTexture);
            MapRow("Emissive map", mat.EmissiveTexture);
            MapRow("Alpha map", mat.AlphaMap);
            if (mat.CustomShader != null)
                ObjectInspector.InfoRow("Custom shader", mat.CustomShader.Name);
            if (mat.SurfaceHook != null)
                ObjectInspector.InfoRow("Surface hook", mat.SurfaceHook.GetType().Name);
            ObjectInspector.EndProps();
        }
        if (ImGui.SmallButton("Copy as code"))
        {
            ImGui.SetClipboardText(MaterialCode(mat));
            S.Notify($"Material {mat.Name} copied as C#");
        }
        EditorTheme.Tooltip("C# that recreates these values (Materials.New() fluent style)");
        ImGui.TreePop();
        ImGui.PopID();
    }

    private static void MapRow(string label, Texture? tex)
    {
        ImGui.TableNextRow();
        ImGui.TableSetColumnIndex(0);
        ImGui.AlignTextToFramePadding();
        EditorTheme.Dim(label);
        ImGui.TableSetColumnIndex(1);
        if (tex == null)
        {
            EditorTheme.Dim("none");
            return;
        }
        ObjectInspector.Thumbnail(tex, 34);
        ImGui.SameLine();
        ImGui.TextUnformatted($"{tex.Name}\n{tex.Width}×{tex.Height}");
    }

    private static string MaterialCode(Material m)
    {
        var sb = new StringBuilder();
        var c = m.ColorLinear;
        sb.AppendLine($"// material \"{m.Name}\"");
        sb.Append($"mat.Shading = MaterialShading.{m.Shading};\n");
        if (m.HasColorLinear)
            sb.Append($"mat.ColorLinear = new Vector4({F(c.X)}, {F(c.Y)}, {F(c.Z)}, {F(c.W)});\n");
        else
            sb.Append($"mat.Color = Color.FromFloats({F(m.Color.RFloat)}, {F(m.Color.GFloat)}, {F(m.Color.BFloat)}, {F(m.Color.AFloat)});\n");
        if (m.Shading == MaterialShading.Pbr)
            sb.Append($"mat.Metallic = {F(m.Metallic)}; mat.Roughness = {F(m.Roughness)};\n");
        if (m.Emissive != Vector3.Zero)
            sb.Append($"mat.Emissive = new Vector3({F(m.Emissive.X)}, {F(m.Emissive.Y)}, {F(m.Emissive.Z)}); mat.EmissiveIntensity = {F(m.EmissiveIntensity)};\n");
        if (m.Side != MaterialSide.Front)
            sb.Append($"mat.Side = MaterialSide.{m.Side};\n");
        if (m.Blend != BlendMode.Opaque)
            sb.Append($"mat.Blend = BlendMode.{m.Blend};\n");
        return sb.ToString();
    }

    /// <summary>"obj.Member = value;" for every plain writable member — paste-able back into code.</summary>
    internal string ValuesAsCode(object o, string title)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"// {title}");
        var var = char.ToLowerInvariant(o.GetType().Name[0]) + o.GetType().Name[1..];
        foreach (var m in S.Model.Members(o.GetType()))
        {
            if (!m.IsPlain || !m.CanWrite)
                continue;
            object? v;
            try
            {
                v = m.Get(o);
            }
            catch { continue; }
            var lit = CodeLiteral(v);
            if (lit != null)
                sb.AppendLine($"{var}.{m.Name} = {lit};");
        }
        return sb.ToString();
    }

    internal static string? CodeLiteral(object? v) => v switch
    {
        null => null,
        bool b => b ? "true" : "false",
        float f => F(f) + (f % 1 == 0 ? "f" : ""),
        double d => d.ToString("0.######", System.Globalization.CultureInfo.InvariantCulture),
        int i => i.ToString(),
        string s => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"",
        Enum e => $"{e.GetType().Name}.{e}",
        Vector2 v2 => $"new Vector2({F(v2.X)}, {F(v2.Y)})",
        Vector3 v3 => $"new Vector3({F(v3.X)}, {F(v3.Y)}, {F(v3.Z)})",
        Vector4 v4 => $"new Vector4({F(v4.X)}, {F(v4.Y)}, {F(v4.Z)}, {F(v4.W)})",
        Color c => $"new Color({c.R}, {c.G}, {c.B}, {c.A})",
        _ => null,
    };

    private void SkinSection(SkinnedMeshComponent smc)
    {
        var skin = smc.Skin;
        if (!ImGui.TreeNodeEx($"Skin  {skin.JointCount} bones##skin", ImGuiTreeNodeFlags.SpanFullWidth))
            return;
        if (ObjectInspector.BeginProps("bones"))
        {
            for (int j = 0; j < skin.Joints.Length; j++)   // [malleus-people] a pose-buffer skin has no joint nodes
            {
                var joint = skin.Joints[j];
                ImGui.TableNextRow();
                ImGui.TableSetColumnIndex(0);
                if (EditorTheme.LinkText($"{j,2}  {joint.Name}", "Select this bone (its transform is the pose)"))
                    S.Select(joint);
                ImGui.TableSetColumnIndex(1);
                var e = EulerMath.ToDeg(EulerMath.ThreeXyzNice(EulerMath.LocalRotation(joint.Transform)));
                EditorTheme.Dim($"{e.X:0}° {e.Y:0}° {e.Z:0}°");
            }
            ObjectInspector.EndProps();
        }
        ImGui.TreePop();
    }

    private void InstancedSection(InstancedMeshComponent imc)
    {
        if (!ObjectInspector.BeginProps("inst"))
            return;
        ObjectInspector.InfoRow("Instances", $"{imc.Count:N0} / capacity {imc.Capacity:N0}");
        _oi.Row(new Slot { Label = "Count", Type = typeof(int), Get = () => imc.Count, Set = v => imc.Count = (int)v!, Key = (imc, "Count") }, "ic");
        _oi.Row(new Slot { Label = "Frustum culled", Type = typeof(bool), Get = () => imc.FrustumCulled, Set = v => imc.FrustumCulled = (bool)v!, Key = (imc, "FC") }, "ifc");
        int sel = S.SelectedInstance;
        if (sel >= 0 && sel < imc.Count)
        {
            var m = imc.GetMatrixAt(sel);
            if (Matrix4x4.Decompose(m, out var sc, out var q, out var p))
            {
                _oi.Row(new Slot
                {
                    Label = $"Instance {sel} position",
                    Type = typeof(Vector3),
                    Get = () => imc.GetMatrixAt(sel).Translation,
                    Set = v => { var mm = imc.GetMatrixAt(sel); mm.Translation = (Vector3)v!; imc.SetMatrixAt(sel, mm); },
                    Key = (imc, "inst", sel),
                }, "ip");
                ObjectInspector.InfoRow($"Instance {sel} scale", $"{sc.X:0.###}, {sc.Y:0.###}, {sc.Z:0.###}");
            }
        }
        else
            ObjectInspector.InfoRow("Selected instance", "click one in the viewport", EditorTheme.TextDim);
        ObjectInspector.EndProps();
    }

    private void LodSection(LodComponent lod)
    {
        if (!ObjectInspector.BeginProps("lod"))
            return;
        ObjectInspector.InfoRow("Showing", lod.CurrentLevel < 0 ? "culled" : $"level {lod.CurrentLevel} of {lod.Levels.Count}");
        foreach (var m in MemberCache.For(typeof(LodComponent)).Where(m => m.IsPlain && m.Name is "CullDistance" or "Hysteresis"))
            _oi.Member(lod, m, "lod", null);
        for (int i = 0; i < lod.Levels.Count; i++)
        {
            var lv = lod.Levels[i];
            ObjectInspector.InfoRow($"Level {i}", $"{lv.Mesh.VertexCount:N0} verts · {lv.Material.Name} · within {lv.Within:0}");
        }
        ObjectInspector.EndProps();
        if (lod.Levels.Count > 0)
            MaterialSection(lod.Levels[0].Material, "lodmat");
    }

    private void AnimatorSection(Animator an)
    {
        if (ObjectInspector.BeginProps("anim"))
        {
            ObjectInspector.InfoRow("Current", an.Current != null ? $"{an.Current.Name}  {an.Time:0.00}s / {an.Current.Duration:0.00}s" : "(none)");
            foreach (var m in MemberCache.For(typeof(Animator)).Where(m => m.IsPlain && m.Name is "Speed" or "Loop"))
                _oi.Member(an, m, "an", null);
            ObjectInspector.EndProps();
        }
        foreach (var layer in an.Layers)
        {
            ImGui.PushID(layer.Name);
            if (ImGui.TreeNodeEx($"Layer {layer.Index}: {layer.Name}  ({layer.Blend}, w {layer.Weight:0.##})##l", ImGuiTreeNodeFlags.SpanFullWidth | (layer.Index == 0 ? ImGuiTreeNodeFlags.DefaultOpen : ImGuiTreeNodeFlags.None)))
            {
                if (ObjectInspector.BeginProps("layer"))
                {
                    _oi.Row(new Slot
                    {
                        Label = "Weight",
                        Type = typeof(float),
                        Get = () => layer.Weight,
                        Set = v => layer.Weight = (float)v!,
                        Key = (layer, "Weight"),
                        Desc = new MemberDesc { Name = "Weight", Type = typeof(float), Member = typeof(AnimationLayer).GetField("Weight")!, Min = 0, Max = 1 }
                    }, "lw");
                    _oi.Row(new Slot { Label = "Blend", Type = typeof(LayerBlend), Get = () => layer.Blend, Set = v => layer.Blend = (LayerBlend)v!, Key = (layer, "Blend") }, "lb");
                    _oi.Row(new Slot { Label = "Exclusive", Type = typeof(bool), Get = () => layer.Exclusive, Set = v => layer.Exclusive = (bool)v!, Key = (layer, "Excl") }, "le");
                    if (layer.Mask != null)
                        ObjectInspector.InfoRow("Mask", layer.Mask.ToString() ?? "mask");
                    foreach (var act in layer.Actions)
                    {
                        var a = act;
                        ObjectInspector.InfoRow($"{(ReferenceEquals(a, layer.Current) ? Icons.Play : " ")} {a.Name}",
                            $"w {a.Weight:0.##} · ×{a.TimeScale:0.##} · {a.Loop}{(a.Paused ? " · paused" : "")}{(a.IsFinished ? " · done" : "")}");
                    }
                    ObjectInspector.EndProps();
                }
                ImGui.TreePop();
            }
            ImGui.PopID();
        }
        if (an.ClipNames.Count > 0 && ImGui.TreeNodeEx($"Clips ({an.ClipNames.Count})##clips", ImGuiTreeNodeFlags.SpanFullWidth))
        {
            foreach (var name in an.ClipNames.OrderBy(x => x))
            {
                var clip = an.Get(name);
                if (ImGui.SmallButton($"{Icons.Play}##{name}"))
                {
                    try
                    {
                        an.CrossFade(name, 0.2f);
                    }
                    catch (Exception e) { S.Notify(e.Message, EditorTheme.Err); }
                }
                EditorTheme.Tooltip($"Cross-fade to {name} (runtime only, not undoable)");
                ImGui.SameLine();
                ImGui.TextUnformatted($"{name}");
                ImGui.SameLine();
                EditorTheme.Dim($"{clip?.Duration:0.00}s");
            }
            ImGui.TreePop();
        }
        if (an.Modifiers.Count > 0)
            EditorTheme.Dim($"pose modifiers: {string.Join(", ", an.Modifiers.Select(m => m.GetType().Name))}");
    }

    // ═════════════════════════════════════════════════════════════════════
    //  links / owners
    // ═════════════════════════════════════════════════════════════════════

    private void DrawLinks(SimObject n)
    {
        var links = S.Model.Links(n).ToList();
        var owners = S.Refs.OwnersOf(n);
        if (links.Count + owners.Count > 0)
            ImGui.SetNextItemOpen(true, ImGuiCond.Appearing);
        bool open = ImGui.CollapsingHeader($"{Icons.Link}  Linked objects ({links.Count + owners.Count})###links");
        EditorTheme.Tooltip("Plain C# objects behind this node: registered links (EditorLinks / IInspectable) and, after 'Find owners', the game objects that hold a reference to this node or one of its parents.");
        if (!open)
            return;
        foreach (var kv in links)
        {
            ImGui.PushID(kv.Value.GetHashCode());
            if (EditorTheme.LinkText($"{Icons.Link} {kv.Key}", "Inspect"))
                S.InspectObject(kv.Value);
            ImGui.SameLine();
            EditorTheme.Dim(ObjectInspector.Trunc(ObjectInspector.SafeToString(kv.Value) ?? "", 50));
            ImGui.PopID();
        }
        if (ImGui.Button(S.Refs.Built ? $"{Icons.Search} Refresh owners" : $"{Icons.Search} Find owners"))
        {
            var r = S.Refs.Build(S);
            S.Notify($"Indexed {r.Objects:N0} objects in {r.Ms:0} ms: {r.NodeRefs:N0} references to nodes");
        }
        EditorTheme.Tooltip("Walk the game's objects (from the Game instance and every static field of the project) to find which ones reference this node — the generic way to get from a mesh to the entity behind it in a code-first game.");
        if (S.Refs.Built)
        {
            ImGui.SameLine();
            EditorTheme.Dim($"{S.Refs.Age:0}s ago");
        }
        foreach (var o in owners.Take(12))
        {
            ImGui.PushID(o.Holder.GetHashCode() ^ o.Via.GetHashCode());
            if (EditorTheme.LinkText($"{Icons.Link} {o.Holder.GetType().Name}", $"Inspect the {o.Holder.GetType().Name}\nreachable as {o.Path}"))
                S.InspectObject(o.Holder);
            ImGui.SameLine();
            EditorTheme.Dim(o.Via + (ReferenceEquals(o.Target, n) ? "" : $" → {o.Target.Name}"));
            if (o.Path.Length > 0)
            {
                ImGui.Indent(16);
                ImGui.PushStyleColor(ImGuiCol.Text, EditorTheme.TextDim);
                ImGui.PushTextWrapPos(0);
                ImGui.TextUnformatted(o.Path);
                ImGui.PopTextWrapPos();
                ImGui.PopStyleColor();
                ImGui.Unindent(16);
            }
            ImGui.PopID();
        }
        if (S.Refs.Built && owners.Count == 0)
            EditorTheme.Hint("No game object references this node or its parents.");
        // the same key in other maps: view entry _chars[2356] → World.Chars[2356] (the entity itself)
        var seenRel = new HashSet<object>(ReferenceEqualityComparer.Instance);
        foreach (var o in owners.Take(4))
            foreach (var (path, value) in S.Refs.RelatedByKey(o.Path, o.Holder))
            {
                if (!seenRel.Add(value))
                    continue;
                ImGui.PushID(value.GetHashCode());
                if (EditorTheme.LinkText($"{Icons.Star} {value.GetType().Name}", $"Same key, another map:\n{path}"))
                    S.InspectObject(value);
                ImGui.SameLine();
                EditorTheme.Dim(ObjectInspector.Trunc(path, 70));
                ImGui.PopID();
            }
    }

    // ═════════════════════════════════════════════════════════════════════
    //  plain objects
    // ═════════════════════════════════════════════════════════════════════

    private void DrawObject(object o)
    {
        _oi.ContextNode = o is IInspectable { InspectorNode: { } inode } ? inode : null;
        var t = o.GetType();
        string title = EditorExtensions.ObjectTitle(o);
        ImGui.PushFont(EditorTheme.Or(EditorTheme.HeadFont));
        EditorTheme.Colored(EditorTheme.Accent, $"{Icons.Box} {title}");
        ImGui.PopFont();
        EditorTheme.Dim(t.FullName ?? t.Name);
        var str = ObjectInspector.SafeToString(o);
        if (str != null && str != t.FullName && str != t.Name)
            EditorTheme.Wrapped(ObjectInspector.Trunc(str, 300));
        if (!ReferenceEquals(_lookupFor, o) || ImGui.GetTime() - _lookupAt > 0.5)
        {
            _lookupFor = o;
            _lookupAt = ImGui.GetTime();
            _lookupNode = ObjectFocus.NodeOf(o);
            _lookupFocus = ObjectFocus.TryFocus(o, out var fp) ? fp : null;
        }
        var node = _lookupNode;
        if (node != null)
        {
            if (ImGui.SmallButton($"{Icons.Target} Select node {node.Name}"))
                S.Select(node);
            ImGui.SameLine();
        }
        if ((_lookupFocus != null || S.Extensions.Count > 0) && ImGui.SmallButton($"{Icons.Camera} Focus"))
            S.FocusObject(o);
        EditorTheme.Tooltip("Look at it: the game's own camera when its editor extension knows the object, else the editor camera");
        ImGui.SameLine();
        if (ImGui.SmallButton($"{Icons.Star} Pin"))
            S.Data.Pin(o);
        EditorTheme.Tooltip("Pin to the Data panel");
        if (S.Refs.Built && S.Refs.PathOf(o) is { } path)
        {
            EditorTheme.Dim("reachable as");
            ImGui.SameLine();
            EditorTheme.Wrapped(path);
        }
        ImGui.Separator();
        if (o is World w)
        {
            WorldSection(w);
            return;
        }
        if (ObjectInspector.BeginProps("obj"))
        {
            _oi.Members(o, "obj");
            ObjectInspector.EndProps();
        }
    }

    private object? _lookupFor;
    private double _lookupAt;
    private SimObject? _lookupNode;
    private Vector3? _lookupFocus;

    private void WorldSection(World w)
    {
        if (ImGui.CollapsingHeader("Environment", ImGuiTreeNodeFlags.DefaultOpen) && ObjectInspector.BeginProps("env"))
        {
            _oi.Members(w.Environment, "env");
            ObjectInspector.EndProps();
        }
        if (ImGui.CollapsingHeader("Post-processing", ImGuiTreeNodeFlags.DefaultOpen) && ObjectInspector.BeginProps("pfx"))
        {
            _oi.Members(w.Environment.PostFx, "pfx");
            ObjectInspector.EndProps();
        }
        if (ImGui.CollapsingHeader("Game camera") && ObjectInspector.BeginProps("cam"))
        {
            _oi.Members(w.Camera, "cam");
            ObjectInspector.EndProps();
        }
        if (ImGui.CollapsingHeader("Editor camera") && ObjectInspector.BeginProps("ecam"))
        {
            _oi.Members(S.Viewport.EditorCamera, "ecam");
            ObjectInspector.EndProps();
        }
        if (ImGui.CollapsingHeader("Scene file") && ObjectInspector.BeginProps("scn"))
        {
            ObjectInspector.InfoRow("Loaded scene", w.LoadedScenePath ?? "(none — built in code)");
            ObjectInspector.EndProps();
        }
        if (Tunables.All.Count > 0 && ImGui.CollapsingHeader($"Tunables ({Tunables.All.Count})"))
        {
            foreach (var group in Tunables.All.GroupBy(t => t.Group).OrderBy(g => g.Key))
            {
                ImGui.SeparatorText(group.Key);
                foreach (var t in group.OrderBy(t => t.Field.Name))
                {
                    var range = t.Attribute.HasRange ? new RangeAttribute(t.Attribute.Min, t.Attribute.Max) : null;
                    BdvEngine.Inspector.DrawValue(null, t.Field, "tunable", BdvEngine.Inspector.Pretty(t.Field.Name), range);
                }
            }
        }
    }
}

/// <summary>A button in the Inspector's header bar (next to Context), contributed by a feature panel.</summary>
/// <param name="Shown">whether it applies to the current selection node / inspected object</param>
internal sealed record InspectorAction(string Label, string Tooltip, Func<EditorShell, SimObject?, object?, bool> Shown,
                                       Action<EditorShell, SimObject?, object?> Run);

/// <summary>The Inspector header's extension point: feature panels register their actions here ("Uses" → Code).</summary>
internal static class InspectorActions
{
    public static readonly List<InspectorAction> All = new();
    /// <summary>Add an action (one with the same label is replaced: a new shell after a reload registers again).</summary>
    public static void Register(InspectorAction a)
    {
        All.RemoveAll(x => x.Label == a.Label);
        All.Add(a);
    }
}

/// <summary>Transform field drags merge into one undo step per drag (same node + same field within a second).</summary>
internal sealed class TransformMergeCommand : IEditorCommand, IValueEdit
{
    private readonly SimObject _node;
    private readonly TransformState _before;
    private TransformState _after;
    public IEnumerable<ValueChange> Changes => TransformState.Diff(_node, _before, _after);   // [editor-save]
    private readonly string _field;
    private long _stamp = System.Diagnostics.Stopwatch.GetTimestamp();
    public string Label
    {
        get;
    }
    public SimObject? Node => _node;
    public TransformMergeCommand(SimObject node, TransformState before, TransformState after, string field)
    {
        _node = node;
        _before = before;
        _after = after;
        _field = field;
        Label = $"{field} {node.Name}";
    }
    public void Do() => _after.ApplyTo(_node.Transform);
    public void Undo() => _before.ApplyTo(_node.Transform);
    public bool TryMerge(IEditorCommand next)
    {
        if (next is not TransformMergeCommand t || !ReferenceEquals(t._node, _node) || t._field != _field)
            return false;
        if (System.Diagnostics.Stopwatch.GetElapsedTime(_stamp).TotalSeconds > 1.0)
            return false;
        _after = t._after;
        _stamp = System.Diagnostics.Stopwatch.GetTimestamp();
        return true;
    }
}
