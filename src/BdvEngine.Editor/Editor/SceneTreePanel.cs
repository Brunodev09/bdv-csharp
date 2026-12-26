using System.Numerics;
using ImGuiNET;

namespace BdvEngine.Editor;

/// <summary>
/// The runtime node tree, virtualised (only visible rows are built — fine with 50k+ nodes). Search by name, or
/// <c>t:Mesh</c> (component/behaviour type), <c>site:VillagerView</c> (creation site), <c>#123</c> (id); matches show with
/// their ancestors. Eye toggles visibility, drag a row onto another to reparent, right-click for actions.
/// </summary>
internal sealed class SceneTreePanel : Panel
{
    protected override string Title => DockLayout.Scene;
    public string Filter = "";
    private string _appliedFilter = "\0";
    private readonly HashSet<SimObject> _expanded = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<SimObject> _matches = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<SimObject> _matchAncestors = new(ReferenceEqualityComparer.Instance);
    private readonly List<(SimObject Node, int Depth)> _rows = new();
    private double _filterAge;
    private int _matchCount, _total;
    private bool _focusSearch;
    private SimObject? _scrollTo;
    private SimObject? _renaming;
    private string _renameText = "";
    private bool _firstFrame = true;

    public SceneTreePanel(EditorShell s) : base(s) { }

    public void FocusSearch()
    {
        Focus();
        if (S.Three is { Active: true } tb)
            tb._panel.FocusSearch();
        else
            _focusSearch = true;
    }

    /// <summary>Expand the ancestors of <paramref name="n"/> and scroll it into view.</summary>
    public void Reveal(SimObject n)
    {
        for (var p = n.Parent; p != null; p = p.Parent)
            _expanded.Add(p);
        _scrollTo = n;
    }

    protected override void DrawContent()
    {
        // a web page: its three.js scenes (the engine's own tree is one WindowCopy node)
        if (S.Three is { Active: true } tb)
        {
            tb._panel.Draw();
            return;
        }
        var w = S.World;
        if (_firstFrame)
        {
            _firstFrame = false;
            if (w.Scene.Root.Children.Count <= 12)
                foreach (var c in w.Scene.Root.Children)
                    _expanded.Add(c);
        }
        // ── search ──
        ImGui.SetNextItemWidth(-30);
        if (_focusSearch)
        {
            ImGui.SetKeyboardFocusHere();
            _focusSearch = false;
        }
        ImGui.InputTextWithHint("##treefilter", $"{Icons.Search} Search   t:Type  site:File  #id", ref Filter, 200);
        EditorTheme.Tooltip("Filter the tree (Ctrl+F). Plain text matches names; t:Mesh matches component/behaviour types; site:VillagerView matches the creation site (file or method); #123 an id.");
        ImGui.SameLine();
        if (EditorTheme.IconButton(Icons.Menu, "Tree actions"))
            ImGui.OpenPopup("tree_menu");
        if (ImGui.BeginPopup("tree_menu"))
        {
            if (ImGui.MenuItem("Collapse all"))
                _expanded.Clear();
            if (ImGui.MenuItem("Expand selection's subtree", null, false, S.Selected != null))
                ExpandAll(S.Selected!, 3);
            if (ImGui.MenuItem("Add top-level node"))
                S.AddChild(null);
            ImGui.EndPopup();
        }

        double now = ImGui.GetTime();
        if (Filter != _appliedFilter || (Filter.Length > 0 && now - _filterAge > 0.5))
        {
            _appliedFilter = Filter;
            _filterAge = now;
            ApplyFilter(w);
        }

        _rows.Clear();
        _total = 0;
        if (Filter.Length > 0)
        {
            foreach (var c in w.Scene.Root.Children)
                CollectFiltered(c, 0);
        }
        else
            foreach (var c in w.Scene.Root.Children)
                Collect(c, 0);
        bool overlay = w.Scene.Overlay.Children.Count > 0;
        if (overlay)
        {
            _rows.Add((w.Scene.Overlay, 0));
            if (_expanded.Contains(w.Scene.Overlay))
                foreach (var c in w.Scene.Overlay.Children)
                    Collect(c, 1);
        }

        // ── world row ──
        ImGui.PushStyleColor(ImGuiCol.Text, EditorTheme.TextDim);
        bool worldSel = S.InspectedObject is World;
        if (ImGui.Selectable($"{Icons.Gear}  World  (environment, camera, post-fx)", worldSel))
            S.InspectObject(w);
        ImGui.PopStyleColor();

        // ── rows (virtualised) ──
        ImGui.BeginChild("tree_rows", new Vector2(0, -ImGui.GetTextLineHeightWithSpacing() - 4), ImGuiChildFlags.None);
        float rowH = ImGui.GetTextLineHeightWithSpacing();
        if (_scrollTo != null)
        {
            int idx = _rows.FindIndex(r => ReferenceEquals(r.Node, _scrollTo));
            if (idx >= 0)
            {
                float y = idx * rowH;
                float sy = ImGui.GetScrollY(), wh = ImGui.GetWindowHeight();
                if (y < sy || y > sy + wh - rowH * 2)
                    ImGui.SetScrollY(MathF.Max(0, y - wh * 0.4f));
            }
            _scrollTo = null;
        }
        unsafe
        {
            var clipper = new ImGuiListClipperPtr(ImGuiNative.ImGuiListClipper_ImGuiListClipper());
            clipper.Begin(_rows.Count, rowH);
            while (clipper.Step())
                for (int i = clipper.DisplayStart; i < clipper.DisplayEnd && i < _rows.Count; i++)
                    DrawRow(_rows[i].Node, _rows[i].Depth, i);
            clipper.End();
            clipper.Destroy();
        }
        ImGui.EndChild();

        // ── footer ──
        int nodes = Filter.Length > 0 ? _matchCount : _total;
        EditorTheme.Dim(Filter.Length > 0 ? $"{_matchCount:N0} match(es)" : $"{NodeCount(w):N0} nodes · {_rows.Count:N0} rows");
        if (CreationSites.Enabled)
        {
            ImGui.SameLine();
            EditorTheme.Dim($"· sites {CreationSites.Unique:N0}");
        }
    }

    private int _nodeCount;
    private double _nodeCountAge = -10;
    private int NodeCount(World w)
    {
        if (ImGui.GetTime() - _nodeCountAge > 1)
        {
            _nodeCountAge = ImGui.GetTime();
            _nodeCount = NodePaths.Count(w.Scene.Root) - 1 + NodePaths.Count(w.Scene.Overlay) - 1;
        }
        return _nodeCount;
    }

    public int TotalNodes => NodeCount(S.World);

    private void Collect(SimObject n, int depth)
    {
        _rows.Add((n, depth));
        _total++;
        if (n.Children.Count > 0 && _expanded.Contains(n))
            foreach (var c in n.Children)
                Collect(c, depth + 1);
    }

    private void CollectFiltered(SimObject n, int depth)
    {
        bool match = _matches.Contains(n), anc = _matchAncestors.Contains(n);
        if (!match && !anc)
            return;
        _rows.Add((n, depth));
        if (anc || (match && _expanded.Contains(n)))
            foreach (var c in n.Children)
                CollectFiltered(c, depth + 1);
    }

    private void ApplyFilter(World w)
    {
        _matches.Clear();
        _matchAncestors.Clear();
        _matchCount = 0;
        if (Filter.Length == 0)
            return;
        var f = Filter.Trim();
        Func<SimObject, bool> pred;
        if (f.StartsWith("t:", StringComparison.OrdinalIgnoreCase) || f.StartsWith("type:", StringComparison.OrdinalIgnoreCase))
        {
            var q = f[(f.IndexOf(':') + 1)..].Trim();
            pred = n => n.Components.Any(c => c.GetType().Name.Contains(q, StringComparison.OrdinalIgnoreCase))
                     || n.Behaviors.Any(b => b.GetType().Name.Contains(q, StringComparison.OrdinalIgnoreCase));
        }
        else if (f.StartsWith("site:", StringComparison.OrdinalIgnoreCase))
        {
            var q = f[5..].Trim();
            pred = n => CreationSites.Of(n) is { } s && s.Frames.Any(fr => fr.Method.Contains(q, StringComparison.OrdinalIgnoreCase)
                                                                     || (fr.File?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false));
        }
        else if (f.StartsWith('#') && int.TryParse(f[1..], out var id))
            pred = n => n.Id == id;
        else
            pred = n => n.Name.Contains(f, StringComparison.OrdinalIgnoreCase);
        void Walk(SimObject n)
        {
            foreach (var c in n.Children)
            {
                bool m = false;
                try
                {
                    m = pred(c);
                }
                catch { }
                if (m)
                {
                    _matches.Add(c);
                    _matchCount++;
                    for (var p = c.Parent; p != null && p.Parent != null; p = p.Parent)
                        if (!_matchAncestors.Add(p))
                            break;
                }
                Walk(c);
            }
        }
        Walk(w.Scene.Root);
        Walk(w.Scene.Overlay);
    }

    private void ExpandAll(SimObject n, int levels)
    {
        if (levels < 0)
            return;
        _expanded.Add(n);
        foreach (var c in n.Children)
            ExpandAll(c, levels - 1);
    }

    private static string IconOf(SimObject o, out Vector4 color)
    {
        color = EditorTheme.TextDim;
        if (o.Name == "__overlay__")
        {
            color = EditorTheme.Accent;
            return Icons.Camera;
        }
        if (SceneBoard.SceneOf(o) is { } scene && ReferenceEquals(scene.Root, o))
        {
            color = EditorTheme.Accent;
            return Icons.Scene;
        }
        if (o.SourceKind == AssetKind.Prefab)
        {
            color = EditorTheme.Link;
            return Icons.Instance;
        }
        if (o.SourceKind == AssetKind.Model)
        {
            color = EditorTheme.Link;
            return Icons.Box;
        }
        foreach (var c in o.Components)
        {
            switch (c)
            {
                case LightComponent:
                    color = EditorTheme.Warn;
                    return Icons.Light;
                case SkinnedMeshComponent:
                    color = new Vector4(0.80f, 0.60f, 0.95f, 1);
                    return Icons.Bone;
                case InstancedMeshComponent:
                    color = new Vector4(0.45f, 0.85f, 0.75f, 1);
                    return Icons.Grid;
                case MeshComponent or LodComponent:
                    color = new Vector4(0.55f, 0.75f, 0.95f, 1);
                    return Icons.Mesh;
                case Animator:
                    color = new Vector4(0.80f, 0.60f, 0.95f, 1);
                    return Icons.Play;
            }
        }
        if (o.Behaviors.Count > 0)
        {
            color = EditorTheme.Ok;
            return Icons.Script;
        }
        return o.Children.Count > 0 ? Icons.Node : Icons.Dot;
    }

    private void DrawRow(SimObject n, int depth, int index)
    {
        ImGui.PushID(n.GetHashCode());
        float indent = depth * 14f + 2;
        var start = ImGui.GetCursorPos();
        bool sel = (ReferenceEquals(n, S.Selected) || S.IsSelected(n)) && S.InspectedObject == null;
        bool match = Filter.Length > 0 && _matches.Contains(n);

        // full-row selectable (behind the widgets)
        ImGui.SetCursorPos(start);
        bool clicked = ImGui.Selectable("##row", sel, ImGuiSelectableFlags.SpanAllColumns | ImGuiSelectableFlags.AllowOverlap | ImGuiSelectableFlags.AllowDoubleClick,
            new Vector2(0, ImGui.GetTextLineHeight()));
        bool rowHovered = ImGui.IsItemHovered();
        if (clicked)
        {
            var io = ImGui.GetIO();
            if (ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left))
            {
                S.Select(n);
                S.Viewport.FrameSelected();
            }
            else if (io.KeyCtrl || io.KeySuper)
                S.Select(n, additive: true);
            else if (io.KeyShift && S.Selected != null)
                SelectRange(S.Selected, n);
            else if (!ReferenceEquals(n, S.Selected) || S.InspectedObject != null || S.Selection.Count > 1)
                S.Select(n);
        }
        // drag source / target: reparent
        if (n.Parent != null && ImGui.BeginDragDropSource())
        {
            _drag = n;
            ImGui.SetDragDropPayload("BDV_NODE", IntPtr.Zero, 0);
            ImGui.TextUnformatted($"Move {n.Name}");
            ImGui.EndDragDropSource();
        }
        if (ImGui.BeginDragDropTarget())
        {
            var payload = ImGui.AcceptDragDropPayload("BDV_NODE");
            var file = ImGui.AcceptDragDropPayload(EditorDragDrop.File);
            unsafe
            {
                if (payload.NativePtr != null && _drag != null)
                {
                    S.Reparent(_drag, n);
                    _drag = null;
                }
                if (file.NativePtr != null && EditorDragDrop.FilePath is { } fp)
                    S.InstanceAt(fp, n);
            }
            ImGui.EndDragDropTarget();
        }
        if (ImGui.BeginPopupContextItem("row_ctx"))
        {
            ContextMenu(n);
            ImGui.EndPopup();
        }

        // arrow
        ImGui.SetCursorPos(new Vector2(start.X + indent, start.Y));
        if (n.Children.Count > 0)
        {
            bool open = _expanded.Contains(n) || (Filter.Length > 0 && _matchAncestors.Contains(n));
            ImGui.PushStyleColor(ImGuiCol.Text, EditorTheme.TextDim);
            if (EditorTheme.IconButton(open ? Icons.Down : Icons.Right))
            {
                if (open)
                    _expanded.Remove(n);
                else
                    _expanded.Add(n);
                if (ImGui.GetIO().KeyAlt)
                    ExpandAll(n, open ? -1 : 2);
            }
            ImGui.PopStyleColor();
        }
        else
            ImGui.Dummy(new Vector2(ImGui.GetFontSize() * 0.9f, 1));
        ImGui.SameLine(0, 2);

        // visibility
        ImGui.PushStyleColor(ImGuiCol.Text, n.Visible ? EditorTheme.TextDim : EditorTheme.WithAlpha(EditorTheme.TextDim, 0.45f));
        if (EditorTheme.IconButton(n.Visible ? Icons.Eye : Icons.EyeOff))
            S.SetVisible(n, !n.Visible);
        ImGui.PopStyleColor();
        if (ImGui.IsItemHovered())
            EditorTheme.TipNow(n.Visible ? "Visible — click to hide (undoable)" : "Hidden — click to show");
        ImGui.SameLine(0, 4);

        // icon + name
        var icon = IconOf(n, out var ic);
        EditorTheme.Colored(n.Visible ? ic : EditorTheme.WithAlpha(ic, 0.4f), icon);
        ImGui.SameLine(0, 5);
        if (ReferenceEquals(_renaming, n))
        {
            ImGui.SetNextItemWidth(-1);
            ImGui.SetKeyboardFocusHere();
            if (ImGui.InputText("##rename", ref _renameText, 200, ImGuiInputTextFlags.EnterReturnsTrue | ImGuiInputTextFlags.AutoSelectAll))
            {
                S.Rename(n, _renameText);
                _renaming = null;
            }
            if (ImGui.IsItemDeactivated())
                _renaming = null;
        }
        else
        {
            var col = !n.Visible ? EditorTheme.TextDim : match ? EditorTheme.Warn : sel ? new Vector4(1, 1, 1, 1) : EditorTheme.Text;
            var badge = n.Children.Count > 0 && !SceneFiles.IsInstanceRoot(n) ? $"{n.Children.Count}" : "";
            if (n.SourceKind != AssetKind.None || SceneFiles.IsInstanceRoot(n))
                badge = (badge.Length > 0 ? badge + "  " : "") + Icons.Instance;
            if (n.Scripts.Count > 0)
                badge = Icons.Script + (badge.Length > 0 ? "  " + badge : "");
            if (SceneBoard.SceneOf(n) is { State: not SceneState.Active } scene && ReferenceEquals(scene.Root, n))
                badge = scene.State.ToString().ToLowerInvariant() + (badge.Length > 0 ? "  " + badge : "");
            float badgeX = ImGui.GetWindowWidth() - ImGui.CalcTextSize(badge).X - 14;
            var label = n.Name == "__overlay__" ? "camera overlay layer" : n.Name;
            float room = (badge.Length > 0 ? badgeX - 8 : ImGui.GetWindowWidth() - 10) - ImGui.GetCursorPosX();
            if (ImGui.CalcTextSize(label).X > room && room > 20)
            {
                // clip long names with an ellipsis instead of running under the child count
                int lo = 1, hi = label.Length;
                while (lo < hi)
                {
                    int mid = (lo + hi + 1) / 2;
                    if (ImGui.CalcTextSize(label[..mid] + "\u2026").X <= room)
                        lo = mid;
                    else
                        hi = mid - 1;
                }
                label = label[..lo] + "\u2026";
            }
            if (S.Model.IsStandard && n.Owner != null && SceneFiles.InstanceRootOf(n) is { } ir && !ReferenceEquals(ir, n)
                && !ReferenceEquals(n.Owner, S.Model.EditedSceneRoot(S.World)))
                col = EditorTheme.WithAlpha(col, 0.62f);   // inside an instance
            else if (S.IsToolBuilt(n))
                col = EditorTheme.Warn;   // not part of the file (built by a [Tool] script): won't be saved
            EditorTheme.Colored(col, label);
            if (badge.Length > 0)
            {
                ImGui.SameLine(MathF.Max(badgeX, ImGui.GetCursorPosX() + 8));
                EditorTheme.Dim(badge);
            }
        }
        if (rowHovered && !ImGui.IsAnyItemActive())
        {
            ImGui.BeginTooltip();
            ImGui.TextUnformatted(NodePaths.PathOf(n));
            if (SceneFiles.IsInstanceRoot(n))
                EditorTheme.Colored(EditorTheme.Link, $"{Icons.Instance} instance of {n.SceneFilePath}");
            if (n.Scripts.Count > 0)
                EditorTheme.Colored(EditorTheme.Ok, $"{Icons.Script} " + string.Join(", ", n.Scripts.Select(sc => ClassDB.NameOf(sc.GetType()))));
            EditorTheme.Dim($"#{n.Id}  {n.Components.Count} component(s), {n.Behaviors.Count} behaviour(s), {n.Children.Count} child(ren)");
            if (CreationSites.Of(n) is { } site)
                EditorTheme.Colored(EditorTheme.Link, site.Describe());
            ImGui.EndTooltip();
        }
        if (sel && ImGui.IsKeyPressed(ImGuiKey.F2) && Focused)
        {
            _renaming = n;
            _renameText = n.Name;
        }
        ImGui.PopID();
    }

    /// <summary>Shift+click: every visible row between the selection and <paramref name="to"/>.</summary>
    private void SelectRange(SimObject from, SimObject to)
    {
        int a = _rows.FindIndex(r => ReferenceEquals(r.Node, from)), b = _rows.FindIndex(r => ReferenceEquals(r.Node, to));
        if (a < 0 || b < 0)
        {
            S.Select(to);
            return;
        }
        if (a > b)
            (a, b) = (b, a);
        S.SelectMany(_rows.Skip(a).Take(b - a + 1).Select(r => r.Node).Where(x => x.Parent != null), additive: true);
    }

    private SimObject? _drag;
    /// <summary>The node being dragged from the tree (drop targets: other rows, node-reference fields, the viewport).</summary>
    public SimObject? Dragged => _drag;

    private void ContextMenu(SimObject n)
    {
        EditorTheme.Dim(n.Name);
        ImGui.Separator();
        if (ImGui.MenuItem("Select"))
            S.Select(n);
        if (ImGui.MenuItem("Frame", "F"))
        {
            S.Select(n);
            S.Viewport.FrameSelected();
        }
        if (ImGui.MenuItem("Rename", "F2"))
        {
            S.Select(n);
            _renaming = n;
            _renameText = n.Name;
        }
        if (ImGui.MenuItem("Duplicate", "Ctrl+D", false, n.Parent != null))
        {
            S.Select(n);
            S.DuplicateSelected();
        }
        if (ImGui.MenuItem("Delete", "Del", false, n.Parent != null))
        {
            S.Select(n);
            S.DeleteSelected();
        }
        if (ImGui.MenuItem("Add child node"))
            S.AddChild(n);
        if (ImGui.MenuItem("Instance scene/prefab here…"))
        {
            S.Select(n);
            Dialogs.Open(DialogKind.InstanceScene, S);
        }
        if (ImGui.MenuItem("Attach script…"))
        {
            S.Select(n);
            Dialogs.Open(DialogKind.AttachScript, S);
        }
        if (ImGui.MenuItem("Copy", "Ctrl+C"))
        {
            if (!S.IsSelected(n))
                S.Select(n);
            S.CopySelection();
        }
        if (ImGui.MenuItem("Paste as child", "Ctrl+V"))
            S.Paste(n);
        if (SceneFiles.IsInstanceRoot(n))
        {
            ImGui.Separator();
            if (n.SceneFilePath is { } isp && ImGui.MenuItem("Open its scene"))
                S.OpenScene(isp);
            if (ImGui.MenuItem("Revert to scene (drop overrides)"))
                S.RevertInstance(n);
            if (ImGui.MenuItem("Make local (unpack)"))
                S.UnpackInstance(n);
        }
        ImGui.Separator();
        if (ImGui.MenuItem(n.Visible ? "Hide" : "Show"))
            S.SetVisible(n, !n.Visible);
        if (ImGui.MenuItem("Expand subtree"))
            ExpandAll(n, 4);
        if (CreationSites.Of(n) is { Top: { File: not null } top } site)
        {
            ImGui.Separator();
            if (ImGui.MenuItem($"Show code: {top.Where()}"))
                S.Source.Show(top.File!, top.Line);
            if (ImGui.MenuItem("Open in code editor"))
                S.OpenInEditor(top.File!, top.Line, top.Column);
            if (ImGui.MenuItem("Find all built here"))
            {
                Filter = $"site:{top.Method}";
            }
        }
        ImGui.Separator();
        if (ImGui.MenuItem("Copy path"))
        {
            ImGui.SetClipboardText(NodePaths.PathOf(n));
            S.Notify("Path copied");
        }
        if (ImGui.MenuItem("Copy context for Claude"))
        {
            S.Select(n);
            S.CopyContext();
        }
    }
}
