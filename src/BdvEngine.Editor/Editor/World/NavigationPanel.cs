// [wyrdmark-editor] Navigation: the nav meshes the scene's agents walk on (polys, portals, off-mesh links, connectivity), the
// agents (destination, path, arrived / failed), the ORCA avoidance settings (live), a path probe (two clicks in the viewport →
// the path and its length), game / tiled-nav sources (IWorldDebugSource "nav"), and the overlay "Nav mesh" (poly outlines,
// portals, links as arcs, agents' paths and radii). HTTP /editor/nav (docs/native/editor_world.md).
using System.Numerics;
using System.Text.Json.Nodes;
using ImGuiNET;

namespace BdvEngine.Editor;

[EditorPanel("Navigation", 63, openByDefault: false, Dock = DockArea.Bottom, Key = "nav")]
internal sealed class NavigationPanel : FeaturePanel
{
    protected override string Title => "Navigation###bdv_nav";
    protected override Vector2 Padding => new(6, 6);

    private readonly WorldOverlay _overlay;
    private bool _portals = true, _paths = true, _fill;
    private Vector3? _probeA;
    private readonly List<Vector3> _probePath = new();
    private string _probeNote = "";

    public static readonly Vector4 PolyCol = new(0.3f, 0.75f, 0.95f, 0.55f), PortalCol = new(0.4f, 1f, 0.6f, 0.9f), LinkCol = new(1f, 0.6f, 0.95f, 1f),
        PathCol = new(1f, 0.85f, 0.3f, 1f), AgentCol = new(1f, 0.55f, 0.3f, 1f), ProbeCol = new(1f, 0.3f, 0.9f, 1f);

    public NavigationPanel(EditorShell s) : base(s)
    {
        _overlay = s.WorldTools.AddOverlay("nav", "Nav mesh", Collect,
            "Nav mesh polys around the eye (blue), portals between them (green), off-mesh links as arcs (pink), agents' paths (yellow) and radii; game nav sources draw here too");
        EditorApiRoutes.Register("nav", Api, "(state) | path?ax=&ay=&az=&bx=&by=&bz= (the first mesh) | avoidance?distance=&neighbours=&horizon=");
    }

    protected override void DrawPanel()
    {
        WorldUi.OverlayToggle(S, _overlay, "Nav overlay");
        ImGui.SameLine(0, 10);
        ImGui.Checkbox("portals", ref _portals);
        ImGui.SameLine();
        ImGui.Checkbox("paths", ref _paths);
        ImGui.SameLine();
        ImGui.Checkbox("cell grid", ref _fill);
        ImGui.SameLine(0, 10);
        bool probing = S.Viewport.Tool is PathProbeTool;
        if (EditorTheme.Toggle($"{Icons.Target} Path probe", probing, "Click a start and an end in the viewport: the path on the first nav mesh (corners, length, links)"))
            S.Viewport.Tool = probing ? null : new PathProbeTool(this);
        if (_probeNote.Length > 0)
        {
            ImGui.SameLine();
            EditorTheme.Dim(_probeNote);
        }

        var meshes = S.WorldTools.NavMeshes();
        var agents = S.WorldTools.ComponentsOf<NavAgent>();
        var sources = S.WorldTools.DebugSources.Where(d => d.Category is "nav" or "navigation" or "other" || d.Category is not ("streaming" or "physics" or "instancing")).ToList();
        if (meshes.Count == 0 && agents.Count == 0 && sources.Count == 0)
            EditorTheme.Hint("No nav mesh or agent in this scene. NavMesh / NavAgent (src/BdvEngine/Navigation) show up here; tiled nav meshes and crowds\nof a game or package add an IWorldDebugSource with Category \"nav\" (its stats here, its lines in the overlay).");
        for (int i = 0; i < meshes.Count; i++)
            DrawMesh(meshes[i], i, agents);
        if (agents.Count > 0 && ImGui.CollapsingHeader($"Agents ({agents.Count})", ImGuiTreeNodeFlags.DefaultOpen))
        {
            int shown = 0;
            foreach (var a in agents)
            {
                if (shown++ >= 200)
                {
                    EditorTheme.Dim("…");
                    break;
                }
                var p = a.Owner?.WorldMatrix.Translation ?? Vector3.Zero;
                string st = a.PathFailed ? "no path" : a.Arrived ? "arrived" : a.TraversingLink != null ? $"on a {a.TraversingLink.Kind} link" : $"walking ({a.WaypointIndex}/{a.Path.Count})";
                if (ImGui.Selectable($"{a.Owner?.Name ?? "agent"} · ({p.X:0.0}, {p.Z:0.0}) · {st} · r {a.Radius:0.00} · {a.Speed:0.#} m/s##a{shown}", S.Selected == a.Owner, ImGuiSelectableFlags.AllowDoubleClick))
                {
                    if (a.Owner != null)
                        S.Select(a.Owner);
                    if (ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left))
                        S.Viewport.FrameSelected();
                }
            }
        }
        if (ImGui.CollapsingHeader("Avoidance (ORCA)"))
        {
            ImGui.SetNextItemWidth(140);
            ImGui.DragFloat("neighbour distance", ref AvoidanceWorld.NeighbourDistance, 0.1f, 0.5f, 50f, "%.1f m");
            ImGui.SetNextItemWidth(140);
            ImGui.DragInt("max neighbours", ref AvoidanceWorld.MaxNeighbours, 0.1f, 1, 64);
            ImGui.SetNextItemWidth(140);
            ImGui.DragFloat("time horizon", ref AvoidanceWorld.TimeHorizon, 0.05f, 0.1f, 10f, "%.2f s");
            EditorTheme.Dim($"{AvoidanceWorld.Agents.Count} registered agents");
        }
        foreach (var src in sources)
            WorldPanels.Source(src);
    }

    private void DrawMesh(NavMesh m, int index, List<NavAgent> agents)
    {
        ImGui.PushID(index);
        int users = agents.Count(a => a.Mesh == m);
        if (ImGui.CollapsingHeader($"Nav mesh {index + 1} · {m.Polys.Count:N0} polys · {m.Links.Count} links · {users} agents###nm", ImGuiTreeNodeFlags.DefaultOpen))
        {
            if (ObjectInspector.BeginProps("nm"))
            {
                float area = 0;
                int portals = 0;
                float minY = float.MaxValue, maxY = float.MinValue;
                foreach (var p in m.Polys)
                {
                    area += p.Area;
                    portals += p.Portals.Count;
                    minY = MathF.Min(minY, p.Y);
                    maxY = MathF.Max(maxY, p.Y);
                }
                ObjectInspector.InfoRow("Polys", $"{m.Polys.Count:N0} rectangles · {area:N0} m² walkable · {portals / 2:N0} portals · {m.WalkableCells:N0} cells of {m.CellSize:0.##} m");
                ObjectInspector.InfoRow("Height", m.Polys.Count > 0 ? $"{minY:0.0} … {maxY:0.0} m · step {m.StepHeight:0.##} m" : "—");
                ObjectInspector.InfoRow("Islands", $"{m.Components} connected components", tip: "Agents can only path within one component (unless a link joins them)");
                ObjectInspector.InfoRow("Links", m.Links.Count == 0 ? "none" : string.Join(" · ", m.Links.GroupBy(l => l.Kind).Select(g => $"{g.Count()} {g.Key.ToString().ToLowerInvariant()}{(g.Any(l => !l.Enabled) ? $" ({g.Count(l => !l.Enabled)} off)" : "")}")));
                ObjectInspector.EndProps();
            }
        }
        ImGui.PopID();
    }

    // ═════════════════════════════════════════════════════════════════════
    //  path probe
    // ═════════════════════════════════════════════════════════════════════

    internal JsonObject PathBetween(Vector3 a, Vector3 b)
    {
        var m = S.WorldTools.NavMeshes().FirstOrDefault();
        _probePath.Clear();
        if (m == null)
        {
            _probeNote = "no nav mesh";
            return new JsonObject { ["ok"] = false, ["error"] = "no nav mesh" };
        }
        var path = new NavPath();
        var t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        bool ok = m.FindPath(a, b, path);
        double ms = System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        path.CopyPositionsTo(_probePath);
        _probeNote = ok ? $"path: {path.Count} corners, {path.Length():0.0} m{(path.UsesLinks ? ", uses links" : "")}, {ms:0.00} ms" : "no path";
        return new JsonObject
        {
            ["found"] = ok,
            ["corners"] = path.Count,
            ["length"] = Math.Round(path.Length(), 3),
            ["usesLinks"] = path.UsesLinks,
            ["ms"] = Math.Round(ms, 3),
            ["points"] = new JsonArray(_probePath.Select(p => (JsonNode)MemberPath.ToJson(p)!).ToArray()),
        };
    }

    private sealed class PathProbeTool(NavigationPanel p) : IViewportTool
    {
        public string Hint => p._probeA == null ? "Path probe: click the start" : "Path probe: click the end";
        public void Hover(Vector2? point)
        {
        }
        public bool Click(Vector2 point, bool shift, bool ctrl)
        {
            var g = p.S.Viewport.GroundAt(point, null);
            if (g == null)
            {
                p.S.Notify("Path probe: no ground there");
                return true;
            }
            if (p._probeA == null)
            {
                p._probeA = g;
                p._probePath.Clear();
                p._probeNote = "start set";
                return true;
            }
            p.PathBetween(p._probeA.Value, g.Value);
            p._probeA = null;
            if (!p._overlay.On)
                p._overlay.On = true;
            return true;
        }
    }

    // ═════════════════════════════════════════════════════════════════════
    //  overlay
    // ═════════════════════════════════════════════════════════════════════

    private void Collect(EditorDebugLines lines, Vector3 eye, float radius)
    {
        float r2 = radius * radius;
        foreach (var m in S.WorldTools.NavMeshes())
        {
            foreach (var p in m.Polys)
            {
                float dx = MathF.Max(0, MathF.Max(p.MinX - eye.X, eye.X - p.MaxX)), dz = MathF.Max(0, MathF.Max(p.MinZ - eye.Z, eye.Z - p.MaxZ));
                if (dx * dx + dz * dz > r2)
                    continue;
                float y = p.Y + 0.06f;
                lines.RectXZ(p.MinX, p.MinZ, p.MaxX, p.MaxZ, y, PolyCol);
                if (_fill && p.Width * p.Depth < 400)
                    for (float x = p.MinX + m.CellSize; x < p.MaxX - 1e-3f; x += m.CellSize * 2)
                        lines.Line(new(x, y, p.MinZ), new(x, y, p.MaxZ), EditorTheme.WithAlpha(PolyCol, 0.2f));
                if (_portals)
                foreach (var pt in p.Portals)
                    lines.Line(pt.A + new Vector3(0, 0.1f, 0), pt.B + new Vector3(0, 0.1f, 0), PortalCol);
            }
            foreach (var l in m.Links)
            {
                if (Vector3.DistanceSquared(l.Start, eye) > r2 && Vector3.DistanceSquared(l.End, eye) > r2)
                    continue;
                var col = l.Enabled ? LinkCol : EditorTheme.WithAlpha(LinkCol, 0.3f);
                var prev = l.Start;
                float lift = MathF.Max(0.6f, l.Length * 0.25f);
                for (int i = 1; i <= 12; i++)
                {
                    float t = i / 12f;
                    var pnt = Vector3.Lerp(l.Start, l.End, t) + new Vector3(0, MathF.Sin(t * MathF.PI) * lift, 0);
                    lines.Line(prev, pnt, col);
                    prev = pnt;
                }
                if (!l.Bidirectional)
                    lines.Arrow(Vector3.Lerp(l.Start, l.End, 0.8f) + new Vector3(0, lift * 0.6f, 0), l.End + new Vector3(0, 0.1f, 0), col);
            }
        }
        if (_paths)
            foreach (var a in S.WorldTools.ComponentsOf<NavAgent>())
            {
                if (a.Owner == null)
                    continue;
                var p = a.Owner.WorldMatrix.Translation;
                if (Vector3.DistanceSquared(p, eye) > r2)
                    continue;
                lines.Circle(p + new Vector3(0, 0.05f, 0), a.Radius, a.PathFailed ? EditorTheme.Err : AgentCol, 16);
                if (a.Arrived || a.Path.Count == 0)
                    continue;
                var prev = p + new Vector3(0, 0.15f, 0);
                for (int i = Math.Max(0, a.WaypointIndex); i < a.Path.Count; i++)
                {
                    var w = a.Path[i].Position + new Vector3(0, 0.15f, 0);
                    lines.Line(prev, w, a.Path[i].IsLinkStart ? LinkCol : PathCol);
                    prev = w;
                }
                lines.Cross(prev, 0.4f, PathCol);
            }
        if (_probePath.Count > 1)
        {
            for (int i = 1; i < _probePath.Count; i++)
                lines.Line(_probePath[i - 1] + new Vector3(0, 0.25f, 0), _probePath[i] + new Vector3(0, 0.25f, 0), ProbeCol);
            lines.Cross(_probePath[0] + new Vector3(0, 0.25f, 0), 0.6f, ProbeCol);
            lines.Cross(_probePath[^1] + new Vector3(0, 0.25f, 0), 0.6f, ProbeCol);
        }
        if (_probeA is { } pa)
            lines.Cross(pa + new Vector3(0, 0.25f, 0), 0.8f, ProbeCol);
        foreach (var src in S.WorldTools.DebugSources.Where(d => d.Category is not ("streaming" or "physics" or "instancing")))
            src.Draw(lines, eye, radius);
    }

    // ═════════════════════════════════════════════════════════════════════
    //  HTTP
    // ═════════════════════════════════════════════════════════════════════

    private JsonObject Api(EditorShell s, string cmd, IDictionary<string, string> q)
    {
        float F(string k, float d) => float.TryParse(EditorApiRoutes.Q(q, k), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : d;
        switch (cmd)
        {
            case "" or "state":
                {
                    var meshes = new JsonArray();
                    foreach (var m in S.WorldTools.NavMeshes())
                        meshes.Add(new JsonObject { ["polys"] = m.Polys.Count, ["links"] = m.Links.Count, ["cellSize"] = m.CellSize, ["walkableCells"] = m.WalkableCells, ["components"] = m.Components });
                    var agents = S.WorldTools.ComponentsOf<NavAgent>();
                    var sources = new JsonArray();
                    foreach (var src in S.WorldTools.DebugSources)
                    {
                        var o = new JsonObject { ["name"] = src.Name, ["category"] = src.Category };
                        try
                        {
                            foreach (var (l, v) in src.Stats())
                                o[l] = v;
                        }
                        catch (Exception e) { o["error"] = e.Message; }
                        sources.Add(o);
                    }
                    return new JsonObject
                    {
                        ["meshes"] = meshes,
                        ["agents"] = agents.Count,
                        ["arrived"] = agents.Count(a => a.Arrived),
                        ["failed"] = agents.Count(a => a.PathFailed),
                        ["sources"] = sources,
                        ["overlay"] = _overlay.On,
                        ["overlayLines"] = _overlay.LastLines,
                    };
                }
            case "path":
                return PathBetween(new Vector3(F("ax", 0), F("ay", 0), F("az", 0)), new Vector3(F("bx", 0), F("by", 0), F("bz", 0)));
            case "avoidance":
                if (EditorApiRoutes.Q(q, "distance") != null)
                    AvoidanceWorld.NeighbourDistance = F("distance", AvoidanceWorld.NeighbourDistance);
                if (EditorApiRoutes.I(q, "neighbours") is int n)
                    AvoidanceWorld.MaxNeighbours = n;
                if (EditorApiRoutes.Q(q, "horizon") != null)
                    AvoidanceWorld.TimeHorizon = F("horizon", AvoidanceWorld.TimeHorizon);
                return new JsonObject { ["neighbourDistance"] = AvoidanceWorld.NeighbourDistance, ["maxNeighbours"] = AvoidanceWorld.MaxNeighbours, ["timeHorizon"] = AvoidanceWorld.TimeHorizon };
            default:
                throw new ArgumentException($"unknown nav command '{cmd}'");
        }
    }
}
