using System.Numerics;
using ImGuiNET;

namespace BdvEngine.Editor;

/// <summary>Godot's "Node" dock: the selected node's signals (built-in and its scripts') with their connections —
/// connect (pick a node and a compatible method), disconnect, see which scene saves a connection — and its groups
/// (add / remove; persistent groups are saved with the scene, runtime ones are dimmed).</summary>
internal sealed class SignalsPanel : Panel
{
    protected override string Title => DockLayout.Signals;
    private string _group = "";
    // connect dialog
    private EditorSignal? _connecting;
    private SimObject? _connectFrom, _target;
    private string _method = "", _targetFilter = "";
    private bool _deferred, _oneShot, _openConnect;

    public SignalsPanel(EditorShell s) : base(s) { }

    protected override void DrawContent()
    {
        var n = S.Selected;
        if (n == null)
        {
            EditorTheme.Hint("Select a node to see its signals and groups.");
            return;
        }
        EditorTheme.Colored(EditorTheme.Accent, $"{Icons.Node} {n.Name}");
        ImGui.SameLine();
        EditorTheme.Dim(NodePaths.PathOf(n));
        SignalsSection(n);
        GroupsSection(n);
    }

    private void SignalsSection(SimObject n)
    {
        ImGui.SeparatorText($"{Icons.Signal} Signals");
        var sigs = S.Model.Signals(n);
        if (sigs.Count == 0)
        {
            EditorTheme.Hint(S.Model.IsStandard ? "No signals: declare one on a script with  public readonly Signal<int> Hit = new();"
                                                : "No signals on this node's scripts (public C# events count as signals).");
            return;
        }
        foreach (var grp in sigs.GroupBy(sg => sg.OwnerTitle))
        {
            EditorTheme.Dim(grp.Key == "Node" ? "Node (built-in)" : $"{Icons.Script} {grp.Key}");
            foreach (var sg in grp)
            {
                ImGui.PushID(sg.OwnerTitle + "." + sg.Name);
                bool open = ImGui.TreeNodeEx($"{Icons.Signal} {sg.Name}{sg.Signature}##s",
                    ImGuiTreeNodeFlags.SpanAvailWidth | ImGuiTreeNodeFlags.AllowOverlap | (sg.Connections.Count > 0 ? ImGuiTreeNodeFlags.DefaultOpen : ImGuiTreeNodeFlags.None));
                if (ImGui.BeginPopupContextItem("sigctx"))
                {
                    if (ImGui.MenuItem("Connect…", null, false, S.Model.IsStandard))
                        BeginConnect(n, sg);
                    if (ImGui.MenuItem("Copy name"))
                        ImGui.SetClipboardText(sg.Name);
                    ImGui.EndPopup();
                }
                ImGui.SameLine(MathF.Max(ImGui.GetCursorPosX() + 6, ImGui.GetWindowWidth() - 92));
                if (S.Model.IsStandard)
                {
                    if (ImGui.SmallButton("Connect…"))
                        BeginConnect(n, sg);
                    EditorTheme.Tooltip("Connect this signal to a method on a node (saved with the scene)");
                }
                else
                    EditorTheme.Dim($"{sg.Connections.Count}");
                if (open)
                {
                    if (sg.Connections.Count == 0)
                        EditorTheme.Dim("   not connected");
                    for (int i = 0; i < sg.Connections.Count; i++)
                    {
                        var c = sg.Connections[i];
                        ImGui.PushID(i);
                        var label = $"{Icons.Arrow} {c.Target} . {c.Method}" + (c.Flags.Length > 0 ? $"  [{c.Flags}]" : "");
                        var col = c.Persistent ? EditorTheme.Text : EditorTheme.TextDim;
                        if (c.TargetNode != null)
                        {
                            ImGui.PushStyleColor(ImGuiCol.Text, col);
                            if (ImGui.Selectable(label, false, ImGuiSelectableFlags.AllowOverlap, new Vector2(ImGui.GetContentRegionAvail().X - 26, 0)))
                                S.Select(c.TargetNode);
                            ImGui.PopStyleColor();
                        }
                        else if (c.TargetObject != null)
                        {
                            if (EditorTheme.LinkText(label, "Inspect the receiver"))
                                S.InspectObject(c.TargetObject);
                        }
                        else
                            EditorTheme.Colored(col, label);
                        EditorTheme.Tooltip(c.Persistent ? $"Saved in {c.SavedIn ?? "the scene"} (\"connections\")" : "Made in code at run time (not saved in a scene)");
                        if (c.TargetNode != null && S.Model.IsStandard)
                        {
                            ImGui.SameLine(ImGui.GetWindowWidth() - 30);
                            if (EditorTheme.IconButton($"{Icons.Error}##dc", "Disconnect (undoable)"))
                                S.DisconnectSignal(n, sg, c);
                        }
                        ImGui.PopID();
                    }
                    ImGui.TreePop();
                }
                ImGui.PopID();
            }
        }
    }

    private void GroupsSection(SimObject n)
    {
        ImGui.SeparatorText($"{Icons.Group} Groups");
        var groups = S.Model.Groups(n);
        if (groups.Count == 0)
            EditorTheme.Hint("Not in any group.");
        foreach (var g in groups)
        {
            ImGui.PushID(g);
            bool persistent = S.Model.IsPersistentGroup(n, g);
            EditorTheme.Colored(persistent ? EditorTheme.Text : EditorTheme.TextDim, $"{Icons.Group} {g}");
            EditorTheme.Tooltip(persistent ? "Saved with the scene (\"groups\")" : "Added in code at run time (not saved)");
            ImGui.SameLine();
            int count = S.World.Scene.Tree.CountInGroup(g);
            if (EditorTheme.LinkText($"{count} node(s)", "Select every node in this group"))
                S.SelectMany(S.World.Scene.Tree.GetNodesInGroup(g));
            ImGui.SameLine(ImGui.GetWindowWidth() - 30);
            if (EditorTheme.IconButton($"{Icons.Error}##rg", "Remove from group (undoable)"))
                S.SetGroup(n, g, false);
            ImGui.PopID();
        }
        ImGui.SetNextItemWidth(MathF.Max(80, ImGui.GetContentRegionAvail().X - 110));
        bool enter = ImGui.InputTextWithHint("##grp", "group name", ref _group, 64, ImGuiInputTextFlags.EnterReturnsTrue);
        ImGui.SameLine();
        if ((ImGui.Button("Add to group") || enter) && _group.Trim().Length > 0)
        {
            foreach (var x in S.Selection.Count > 1 ? S.Selection : new[] { n })
                S.SetGroup(x, _group.Trim(), true);
            _group = "";
        }
        EditorTheme.Tooltip(S.Selection.Count > 1 ? $"Adds all {S.Selection.Count} selected nodes" : "Persistent group: saved with the scene");
        var known = S.World.Scene.Tree.GroupNames.Where(g => !groups.Contains(g)).Take(16).ToList();
        if (known.Count > 0)
        {
            EditorTheme.Dim("in this scene:");
            foreach (var g in known)
            {
                ImGui.SameLine();
                if (ImGui.SmallButton(g))
                    S.SetGroup(n, g, true);
            }
        }
    }

    // ── connect dialog ──

    /// <summary>Open the connect dialog for a signal of <paramref name="from"/> (HTTP <c>/editor/dialog?name=connect</c>).</summary>
    public bool OpenConnect(SimObject from, string signal)
    {
        var sg = S.Model.Signals(from).FirstOrDefault(x => x.Name == signal);
        if (sg == null)
            return false;
        Focus();
        BeginConnect(from, sg);
        return true;
    }

    private void BeginConnect(SimObject from, EditorSignal sg)
    {
        _connectFrom = from;
        _connecting = sg;
        _target = S.Model.EditedSceneRoot(S.World) ?? from;
        _method = DefaultMethod(from, sg);
        _deferred = _oneShot = false;
        _targetFilter = "";
        _openConnect = true;
    }

    private static string DefaultMethod(SimObject from, EditorSignal sg) => $"On{from.Name}{sg.Name}";

    /// <summary>The connect dialog — drawn by the shell at the top level (a modal opened inside a docked panel's
    /// window is closed again when the dock focus changes).</summary>
    internal void DrawConnectDialog()
    {
        if (_openConnect)
        {
            ImGui.OpenPopup("Connect a Signal");
            _openConnect = false;
        }
        ImGui.SetNextWindowSize(new Vector2(760, 0), ImGuiCond.Appearing);
        ImGui.SetNextWindowPos(ImGui.GetMainViewport().GetCenter(), ImGuiCond.Appearing, new Vector2(0.5f, 0.5f));
        bool open = true;
        if (!ImGui.BeginPopupModal("Connect a Signal", ref open, ImGuiWindowFlags.AlwaysAutoResize))
            return;
        if (_connecting == null || _connectFrom == null)
        {
            ImGui.CloseCurrentPopup();
            ImGui.EndPopup();
            return;
        }
        ImGui.TextUnformatted($"{_connectFrom.Name} . {_connecting.Name}{_connecting.Signature}");
        EditorTheme.Dim("Pick the node that receives it, then a method with matching parameters (or fewer).");
        ImGui.Columns(2, "cc", false);
        ImGui.SetColumnWidth(0, 330);
        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("##tf", $"{Icons.Search} node", ref _targetFilter, 64);
        ImGui.BeginChild("targets", new Vector2(318, 280), ImGuiChildFlags.Borders);
        var root = S.Model.EditedSceneRoot(S.World) ?? S.World.Scene.Root;
        foreach (var (node, depth) in Walk(root, 0))
        {
            if (_targetFilter.Length > 0 && !node.Name.Contains(_targetFilter, StringComparison.OrdinalIgnoreCase))
                continue;
            bool hasScripts = node.Scripts.Count > 0;
            ImGui.PushStyleColor(ImGuiCol.Text, hasScripts ? EditorTheme.Text : EditorTheme.TextDim);
            if (ImGui.Selectable($"{new string(' ', _targetFilter.Length > 0 ? 0 : depth * 2)}{(hasScripts ? Icons.Script : Icons.Dot)} {node.Name}##{node.GetHashCode()}", ReferenceEquals(node, _target)))
            {
                _target = node;
                var ms = S.Model.CompatibleMethods(node, _connecting).Select(m => m.Method).ToList();
                if (!ms.Contains(_method))
                    _method = ms.FirstOrDefault() ?? DefaultMethod(_connectFrom, _connecting);
            }
            ImGui.PopStyleColor();
        }
        foreach (var (name, node) in S.World.Scene.Tree.Autoloads)
            if (ImGui.Selectable($"{Icons.Star} /root/{name}##al{name}", ReferenceEquals(node, _target)))
                _target = node;
        ImGui.EndChild();
        ImGui.NextColumn();
        ImGui.BeginChild("rc", new Vector2(320, 306));
        EditorTheme.Dim("Receiver");
        ImGui.TextUnformatted(_target?.Name ?? "(pick a node)");
        EditorTheme.Dim("Method");
        var methods = _target != null ? S.Model.CompatibleMethods(_target, _connecting).Select(m => m.Method).Distinct().ToList() : new List<string>();
        ImGui.SetNextItemWidth(-1);
        if (ImGui.BeginCombo("##m", _method))
        {
            foreach (var m in methods)
            if (ImGui.Selectable(m, m == _method))
                _method = m;
            if (methods.Count == 0)
                EditorTheme.Dim("no compatible method on this node's scripts");
            ImGui.EndCombo();
        }
        ImGui.SetNextItemWidth(-1);
        ImGui.InputText("##mtext", ref _method, 128);
        EditorTheme.Tooltip("Type a name to connect to a method you will write next (the connection is saved by name)");
        ImGui.Checkbox("Deferred", ref _deferred);
        EditorTheme.Tooltip("Call at the end of the frame (Godot CONNECT_DEFERRED)");
        ImGui.Checkbox("One shot", ref _oneShot);
        EditorTheme.Tooltip("Disconnect after the first emission");
        if (_target != null && !methods.Contains(_method))
        {
            ImGui.PushTextWrapPos(0);
            EditorTheme.Colored(EditorTheme.Warn, methods.Count == 0 ? "The receiver has no method that fits this signal yet. Pick another node, or connect by name and write the method next."
                                                                       : "Not on the receiver's scripts yet (connects by name; write it next).");
            ImGui.PopTextWrapPos();
        }
        ImGui.EndChild();
        ImGui.Columns(1);
        ImGui.Separator();
        ImGui.BeginDisabled(_target == null || _method.Trim().Length == 0);
        if (ImGui.Button("Connect", new Vector2(120, 0)))
        {
            if (S.ConnectSignal(_connectFrom, _connecting, _target!, _method.Trim(), _deferred, _oneShot))
            {
                _connecting = null;
                ImGui.CloseCurrentPopup();
            }
        }
        ImGui.EndDisabled();
        ImGui.SameLine();
        if (ImGui.Button("Cancel", new Vector2(120, 0)) || !open)
        {
            _connecting = null;
            ImGui.CloseCurrentPopup();
        }
        ImGui.EndPopup();
    }

    private static IEnumerable<(SimObject Node, int Depth)> Walk(SimObject n, int depth)
    {
        yield return (n, depth);
        if (depth > 12)
            yield break;
        foreach (var c in n.Children)
            foreach (var x in Walk(c, depth + 1))
                yield return x;
    }
}
