using System.Numerics;
using ImGuiNET;
using T3 = BdvEngine.Three;

namespace BdvEngine.Editor;

/// <summary>
/// The Scene panel while a web page runs (the three bridge): every scene the page renders, with its cameras and where it draws
/// (the canvas, render targets), and its live <c>Object3D</c> tree — lazy expansion, virtualised rows (a 100 000-object scene is
/// fine), search by name, <c>t:Mesh</c> (type), <c>site:file.ts[:line]</c> (creation site), <c>#id</c>. Click selects (the
/// viewport outlines it), the eye toggles <c>visible</c> (undoable), right-click: find all built here, copy path / code.
/// </summary>
internal sealed class ThreeScenePanel
{
    private readonly EditorShell S;
    private readonly ThreeBridge B;
    private readonly HashSet<T3.Object3D> _expanded = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<string> _expandedPaths = new(StringComparer.Ordinal);
    private readonly List<(T3.Object3D? Obj, ThreeSceneEntry? Scene, int Depth)> _rows = new();
    private string _filter = "", _applied = "\0";
    private double _filterAt;
    private readonly HashSet<T3.Object3D> _matches = new(ReferenceEqualityComparer.Instance), _matchAncestors = new(ReferenceEqualityComparer.Instance);
    private int _matchCount, _total;
    private T3.Object3D? _scrollTo;
    private bool _focusSearch, _showPasses;

    public ThreeScenePanel(EditorShell s, ThreeBridge b)
    {
        S = s;
        B = b;
    }

    public string Filter
    {
        get => _filter; set => _filter = value;
    }
    public void FocusSearch() => _focusSearch = true;

    /// <summary>Expand the ancestors of <paramref name="o"/> and scroll to it.</summary>
    public void Reveal(T3.Object3D o)
    {
        for (var p = o.parent; p != null; p = p.parent)
            _expanded.Add(p);
        _scrollTo = o;
    }

    /// <summary>Show only the objects made at <paramref name="site"/>'s line (Inspector ▸ Find all built here).</summary>
    public void FilterBySite(SiteFrame site)
    {
        _filter = $"site:{CreationSites.Relative(site.File ?? "", S.ProjectRoot)}:{site.Line}";
        _focusSearch = false;
    }

    public List<string> SaveExpanded() => _expanded.Where(o => B.SceneOf(o) != null).Take(400).Select(B.PathOf).ToList();
    public void RestoreExpanded(IEnumerable<string> paths)
    {
        foreach (var p in paths)
            _expandedPaths.Add(p);
    }

    public void Draw()
    {
        var scenes = B.Scenes();
        // expanded paths from before a reload, once their objects exist
        if (_expandedPaths.Count > 0)
            foreach (var p in _expandedPaths.ToList())
                if (B.Find(p) is { } o)
                {
                    _expanded.Add(o);
                    _expandedPaths.Remove(p);
                }

        // ── search ──
        ImGui.SetNextItemWidth(-30);
        if (_focusSearch)
        {
            ImGui.SetKeyboardFocusHere();
            _focusSearch = false;
        }
        ImGui.InputTextWithHint("##threefilter", $"{Icons.Search} Search   t:Mesh  site:file.ts:12  #id", ref _filter, 300);
        EditorTheme.Tooltip("Filter the page's scenes (Ctrl+F): names; t:Mesh / t:Light (three type); site:player.ts or site:src/player.ts:42 (where it was created); #123 (id)");
        ImGui.SameLine();
        if (EditorTheme.IconButton(Icons.Menu, "Scene actions"))
            ImGui.OpenPopup("three_menu");
        if (ImGui.BeginPopup("three_menu"))
        {
            if (ImGui.MenuItem("Collapse all"))
                _expanded.Clear();
            if (ImGui.MenuItem("Expand the selection's subtree", null, false, B.Selected != null))
            foreach (var d in ThreeBridge.Descendants(B.Selected!, 2000))
                _expanded.Add(d);
            if (ImGui.MenuItem("Show post-processing passes", null, _showPasses))
                _showPasses = !_showPasses;
            ImGui.EndPopup();
        }
        double now = ImGui.GetTime();
        if (_filter != _applied || (_filter.Length > 0 && now - _filterAt > 0.5))
        {
            _applied = _filter;
            _filterAt = now;
            ApplyFilter(scenes);
        }

        if (scenes.Count == 0)
        {
            ImGui.Spacing();
            EditorTheme.Hint("The page hasn't rendered a three.js scene yet (a DOM-only page, or still loading).\nIts HTML/CSS is in the Elements view.");
            return;
        }

        // ── rows ──
        _rows.Clear();
        _total = 0;
        foreach (var e in scenes)
        {
            if (e.IsPass && !_showPasses)
                continue;
            _rows.Add((null, e, 0));
            bool open = _filter.Length > 0 || _expanded.Contains(e.Root);
            if (!open)
                continue;
            foreach (var c in e.Root.children)
                Collect(c, 1);
        }

        ImGui.BeginChild("##three_rows", new Vector2(-1, -ImGui.GetFrameHeightWithSpacing()));
        float rowH = ImGui.GetFrameHeightWithSpacing();   // (rows hold small buttons: the arrow, the eye)
        if (_scrollTo != null)
        {
            int i = _rows.FindIndex(r => ReferenceEquals(r.Obj, _scrollTo));
            if (i >= 0)
            {
                float y = i * rowH;
                if (y < ImGui.GetScrollY() || y > ImGui.GetScrollY() + ImGui.GetWindowHeight() - rowH * 2)
                    ImGui.SetScrollY(Math.Max(0, y - ImGui.GetWindowHeight() * 0.4f));
            }
            _scrollTo = null;
        }
        unsafe
        {
            var cp = new ImGuiListClipperPtr(ImGuiNative.ImGuiListClipper_ImGuiListClipper());
            cp.Begin(_rows.Count, rowH);
            while (cp.Step())
                for (int i = cp.DisplayStart; i < cp.DisplayEnd && i < _rows.Count; i++)
                {
                    var (o, e, depth) = _rows[i];
                    ImGui.PushID(i);
                    if (e != null)
                        SceneRow(e);
                    else if (o != null)
                        ObjectRow(o, depth);
                    ImGui.PopID();
                }
            cp.End();
            cp.Destroy();
        }
        ImGui.EndChild();
        int objs = scenes.Sum(e => e.Root.children.Count);
        EditorTheme.Dim(_filter.Length > 0 ? $"{_matchCount:N0} match{(_matchCount == 1 ? "" : "es")} · {scenes.Count} scene{(scenes.Count == 1 ? "" : "s")}"
                                           : $"{scenes.Count} scene{(scenes.Count == 1 ? "" : "s")} · {_rows.Count:N0} rows");
    }

    private void Collect(T3.Object3D o, int depth)
    {
        if (_rows.Count > 200_000)
            return;
        if (_filter.Length > 0 && !_matches.Contains(o) && !_matchAncestors.Contains(o))
            return;
        _rows.Add((o, null, depth));
        bool open = _filter.Length > 0 ? _matchAncestors.Contains(o) : _expanded.Contains(o);
        if (!open)
            return;
        foreach (var c in o.children)
            Collect(c, depth + 1);
    }

    private void SceneRow(ThreeSceneEntry e)
    {
        bool open = _filter.Length > 0 || _expanded.Contains(e.Root);
        if (ImGui.ArrowButton("##arrow", open ? ImGuiDir.Down : ImGuiDir.Right))
        {
            if (_expanded.Contains(e.Root))
                _expanded.Remove(e.Root);
            else
                _expanded.Add(e.Root);
        }
        ImGui.SameLine();
        bool sel = ReferenceEquals(B.Selected, e.Root);
        ImGui.PushStyleColor(ImGuiCol.Text, e.IsPass ? EditorTheme.TextDim : EditorTheme.Accent);
        if (ImGui.Selectable($"{Icons.World} {e.Label}", sel, ImGuiSelectableFlags.None))
            B.Select(e.Root);
        ImGui.PopStyleColor();
        if (ImGui.IsItemHovered())
        {
            var cams = string.Join(", ", e.Cameras.Select(c => $"{c.type}{(string.IsNullOrWhiteSpace(c.name) ? "" : $" '{c.name}'")}"));
            EditorTheme.TipNow($"{e.Root.type} · {e.Root.children.Count} children\nrendered to {string.Join(", ", e.Targets)} through {cams}" + (e.IsPass ? "\n(a post-processing pass: a full-screen quad)" : ""));
        }
        ImGui.SameLine();
        EditorTheme.Dim($"{e.Root.children.Count} · {string.Join(", ", e.Targets)}");
        if (ImGui.BeginPopupContextItem("scene_ctx"))
        {
            for (int k = 0; k < e.Cameras.Count; k++)
                if (ImGui.MenuItem($"Select camera {ThreeEdits.Describe(e.Cameras[k])}"))
                    B.Select(e.Cameras[k]);
            if (ImGui.MenuItem("Copy path"))
            {
                ImGui.SetClipboardText(e.Label);
                S.Notify("Path copied");
            }
            ImGui.EndPopup();
        }
    }

    private void ObjectRow(T3.Object3D o, int depth)
    {
        float indent = depth * ImGui.GetFontSize() * 0.9f;
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + indent);
        if (o.children.Count > 0)
        {
            bool open = _filter.Length > 0 ? _matchAncestors.Contains(o) : _expanded.Contains(o);
            if (ImGui.ArrowButton("##arrow", open ? ImGuiDir.Down : ImGuiDir.Right) && _filter.Length == 0)
            {
                if (!_expanded.Remove(o))
                    _expanded.Add(o);
            }
        }
        else
            ImGui.Dummy(new Vector2(ImGui.GetFrameHeight(), 1));
        ImGui.SameLine();
        // the eye: visible (undoable)
        bool vis = o.visible;
        ImGui.PushStyleColor(ImGuiCol.Text, vis ? EditorTheme.TextDim : EditorTheme.Warn);
        if (ImGui.SmallButton(vis ? Icons.Eye : Icons.EyeOff))
            B._inspector.Edits.Set(S, o, "visible", !vis);
        ImGui.PopStyleColor();
        ImGui.SameLine();
        bool sel = ReferenceEquals(B.Selected, o);
        bool shown = ThreeBridge.IsShown(o);
        bool match = _filter.Length > 0 && _matches.Contains(o);
        ImGui.PushStyleColor(ImGuiCol.Text, !shown ? EditorTheme.TextDim : match ? EditorTheme.Accent : EditorTheme.Text);
        var label = $"{ThreeInspector.IconOf(o)} {(string.IsNullOrWhiteSpace(o.name) ? $"({o.type})" : o.name)}";
        if (ImGui.Selectable(label, sel, ImGuiSelectableFlags.AllowDoubleClick))
            B.Select(o);
        ImGui.PopStyleColor();
        if (ImGui.IsItemHovered())
        {
            B.Hovered = o;
            var site = CreationSites.OfObject(o)?.Top;
            EditorTheme.TipNow($"{o.type} #{o.id}{(o.children.Count > 0 ? $" · {o.children.Count} children" : "")}{(site is { } s ? $"\ncreated at {s.Where(S.ProjectRoot)}" : "")}");
        }
        if (ImGui.BeginPopupContextItem("obj_ctx"))
        {
            if (ImGui.MenuItem("Select"))
                B.Select(o);
            var site = CreationSites.OfObject(o)?.Top;
            if (ImGui.MenuItem("Find all built here", null, false, site != null))
                FilterBySite(site!.Value);
            if (ImGui.MenuItem("Show the code that built it", null, false, site?.File != null))
            {
                S.Source.Show(site!.Value.File!, site.Value.Line);
                S.Source.Focus();
            }
            if (ImGui.MenuItem("Copy path"))
            {
                ImGui.SetClipboardText(B.PathOf(o));
                S.Notify("Path copied");
            }
            if (ImGui.MenuItem("Copy as code (edits)"))
            {
                ImGui.SetClipboardText(B._inspector.CodeFor(o));
                S.Notify("TypeScript copied");
            }
            if (ImGui.MenuItem(o.visible ? "Hide" : "Show"))
                B._inspector.Edits.Set(S, o, "visible", !o.visible);
            ImGui.EndPopup();
        }
        if (o.type != "Object3D" && !string.IsNullOrWhiteSpace(o.name))
        {
            ImGui.SameLine();
            EditorTheme.Dim(o.type);
        }
        if (o is T3.InstancedMesh im)
        {
            ImGui.SameLine();
            EditorTheme.Dim($"×{im.count}");
        }
        if (o.children.Count > 0)
        {
            ImGui.SameLine();
            EditorTheme.Dim($"{o.children.Count}");
        }
    }

    // ── filter ──

    private void ApplyFilter(List<ThreeSceneEntry> scenes)
    {
        _matches.Clear();
        _matchAncestors.Clear();
        _matchCount = 0;
        if (_filter.Length == 0)
            return;
        var f = _filter.Trim();
        Func<T3.Object3D, bool> test;
        if (f.StartsWith("t:", StringComparison.OrdinalIgnoreCase))
        {
            var t = f[2..].Trim();
            test = o => o.type.Contains(t, StringComparison.OrdinalIgnoreCase) || o.GetType().Name.Contains(t, StringComparison.OrdinalIgnoreCase);
        }
        else if (f.StartsWith("site:", StringComparison.OrdinalIgnoreCase))
        {
            var spec = f[5..].Trim();
            int line = 0;
            int colon = spec.LastIndexOf(':');
            if (colon > 0 && int.TryParse(spec[(colon + 1)..], out var ln))
            {
                line = ln;
                spec = spec[..colon];
            }
            test = o =>
            {
                var s = CreationSites.OfObject(o);
                if (s == null)
                    return false;
                foreach (var fr in line > 0 ? s.Frames.Take(1) : s.Frames)
                    if (fr.File != null && (fr.File.EndsWith(spec, StringComparison.OrdinalIgnoreCase) || CreationSites.Relative(fr.File, S.ProjectRoot).Contains(spec, StringComparison.OrdinalIgnoreCase) || fr.Method.Contains(spec, StringComparison.OrdinalIgnoreCase))
                        && (line == 0 || fr.Line == line))
                        return true;
                return false;
            };
        }
        else if (f.StartsWith('#') && int.TryParse(f[1..], out var id))
            test = o => o.id == id;
        else
            test = o => (o.name?.Contains(f, StringComparison.OrdinalIgnoreCase) ?? false) || o.type.Equals(f, StringComparison.OrdinalIgnoreCase);
        foreach (var e in scenes)
            foreach (var o in ThreeBridge.Descendants(e.Root, 300_000))
            {
                if (ReferenceEquals(o, e.Root) || !test(o))
                    continue;
                _matches.Add(o);
                _matchCount++;
                for (var p = o.parent; p != null; p = p.parent)
                if (!_matchAncestors.Add(p))
                    break;
            }
    }
}
