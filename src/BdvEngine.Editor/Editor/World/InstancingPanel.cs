// [wyrdmark-editor] Instancing: every InstancePool (GPU-driven culling + LOD + indirect draws) — instances, chunks, pages, draw
// groups, views, draws per pass, preparation time; its prototypes with their LOD levels, live counts and visibility; the
// caster rules per cascade (editable); the GPU-vs-CPU visible-set check; and the overlay "Instance chunks" (chunk boxes by
// density, the selected prototype's LOD rings around the eye). HTTP /editor/instancing (docs/native/editor_world.md).
using System.Numerics;
using System.Text.Json.Nodes;
using ImGuiNET;

namespace BdvEngine.Editor;

[EditorPanel("Instancing", 62, openByDefault: false, Dock = DockArea.Bottom)]
internal sealed class InstancingPanel : FeaturePanel
{
    protected override string Title => "Instancing###bdv_instancing";
    protected override Vector2 Padding => new(6, 6);

    private readonly WorldOverlay _overlay;
    private readonly Dictionary<InstancePool, SampleRing> _prep = new();
    private readonly Dictionary<InstancePool, int[]> _protoCounts = new();
    private double _countsAt;
    private InstancePool? _selPool;
    private int _selProto = -1;
    private string _filter = "";
    private bool _checkPending;
    private string? _lastCheck;
    private readonly (int, int)[] _hist = new (int, int)[256];

    public InstancingPanel(EditorShell s) : base(s)
    {
        _overlay = s.WorldTools.AddOverlay("instancing", "Instance chunks", Collect,
            "Every InstancePool chunk around the eye as its world box (brighter = more instances); the selected prototype's LOD distances as rings around the eye");
        EditorApiRoutes.Register("instancing", Api, "(state) | check (GPU lists vs the CPU reference; poll state for lastCheck) | set?pool=&lodScale=&cpu=0|1&proto=&visible=0|1");
    }

    private static string PoolName(InstancePool p) => p.Name is { Length: > 0 } n ? n : "pool";

    protected override void Tick()
    {
        var pools = S.WorldTools.ComponentsOf<InstancePool>();
        foreach (var p in pools)
        {
            if (!_prep.TryGetValue(p, out var r))
                _prep[p] = r = new SampleRing();
            r.Add((float)p.Stats.PrepareMs);
        }
        if (_checkPending && InstancePoolDiagnostics.LastCheck is { } lc && lc != _lastCheck)
        {
            _lastCheck = lc;
            _checkPending = false;
        }
        if (Open && ImGui.GetTime() - _countsAt > 1.0)
        {
            _countsAt = ImGui.GetTime();
            foreach (var p in pools)
                _protoCounts[p] = CountPrototypes(p);
        }
    }

    private int[] CountPrototypes(InstancePool p)
    {
        var counts = new int[p.Prototypes.Count];
        for (int s = 0; s < p.ChunkSlotCount; s++)
        {
            if (!p.TryGetChunkInfo(s, out var info))
                continue;
            int n = p.ChunkPrototypes(info.Chunk, _hist);
            for (int i = 0; i < n; i++)
            if ((uint)_hist[i].Item1 < (uint)counts.Length)
                counts[_hist[i].Item1] += _hist[i].Item2;
        }
        return counts;
    }

    protected override void DrawPanel()
    {
        WorldUi.OverlayToggle(S, _overlay, "Chunks overlay");
        ImGui.SameLine(0, 10);
        bool cpu = InstancePoolDiagnostics.ForceCpu;
        if (ImGui.Checkbox("cull on the CPU", ref cpu))
            InstancePoolDiagnostics.ForceCpu = cpu;
        EditorTheme.Tooltip("The reference path (OpenGL 4.1 runs it always): the same selection on the job workers, only the compacted entries uploaded");
        ImGui.SameLine(0, 10);
        if (ImGui.Button("GPU vs CPU check"))
            RequestCheck();
        EditorTheme.Tooltip("The next render compares every pool's GPU visible lists with the CPU reference, instance for instance, in every view (a blocking readback)");
        ImGui.SameLine();
        if (_checkPending)
            EditorTheme.Dim("checking…");
        else if (_lastCheck != null)
            EditorTheme.Colored(_lastCheck.Contains("mismatches=0") && _lastCheck.Contains("overflow=0") ? EditorTheme.Ok : EditorTheme.Err, _lastCheck);
        ImGui.SameLine(0, 12);
        EditorTheme.Dim($"{InstancePoolDiagnostics.MultiDrawCalls:N0} multi-draws so far");
        var pools = S.WorldTools.ComponentsOf<InstancePool>();
        if (pools.Count == 0)
            EditorTheme.Hint("No InstancePool in this scene. GPU-driven instance sets (docs/native/gpuinst.md: vegetation, rocks, clutter) show up here with\ntheir prototypes, LODs, caster rules and draws. Instanced meshes of the CPU lanes are in the Scene tree (t:InstancedMesh).");
        foreach (var p in pools)
            DrawPool(p);
        foreach (var src in S.WorldTools.DebugSources.Where(d => d.Category == "instancing"))
            WorldPanels.Source(src);
    }

    private void RequestCheck()
    {
        InstancePoolDiagnostics.RequestCheck();
        _checkPending = true;
        _lastCheck = InstancePoolDiagnostics.LastCheck;
    }

    private void DrawPool(InstancePool p)
    {
        ImGui.PushID(p.GetHashCode());
        var s = p.Stats;
        if (ImGui.CollapsingHeader($"{Icons.Instance} '{PoolName(p)}' · {s.Instances:N0} instances · {s.Draws} + {s.ShadowDraws} draws · {(s.Gpu ? "GPU" : "CPU")}###pool", ImGuiTreeNodeFlags.DefaultOpen))
        {
            var ring = _prep.GetValueOrDefault(p) ?? new SampleRing();
            WorldUi.Graph("prep", ring, 0.5f, $"prepare {s.PrepareMs:0.000} ms (plan + uploads + recording{(s.Gpu ? "" : " + CPU cull")}) · p95 {ring.Percentile(0.95f):0.000}");
            if (ObjectInspector.BeginProps("ps"))
            {
                ObjectInspector.InfoRow("Storage", $"{s.Instances:N0} instances in {s.Chunks:N0} chunks · {s.Pages:N0} pages of {InstancePool.PageSize} · {p.Prototypes.Count} prototypes · {p.DataFloats} data floats{(p.HasColors ? " + colours" : "")}");
                ObjectInspector.InfoRow("Geometry", $"{s.Groups} draw groups · {s.Entries} draw entries · {s.Lists} lists per view");
                ObjectInspector.InfoRow("Last render", $"{s.Views} views · capacity {s.Capacity:N0} entries · {s.Draws} colour draws + {s.ShadowDraws} shadow draws{(s.Gpu ? "" : $" · camera {s.CameraEntries:N0} / shadow {s.ShadowEntries:N0} entries")}");
                ObjectInspector.EndProps();
            }
            float ls = p.LodScale;
            ImGui.SetNextItemWidth(140);
            if (ImGui.SliderFloat("LOD scale", ref ls, 0.1f, 4f, "%.2f"))
                p.LodScale = ls;
            ImGui.SameLine();
            bool vis = p.Visible;
            if (ImGui.Checkbox("visible", ref vis))
                p.Visible = vis;
            ImGui.SameLine();
            bool llsh = p.LocalLightShadows;
            if (ImGui.Checkbox("local light shadows", ref llsh))
                p.LocalLightShadows = llsh;
            if (ImGui.TreeNodeEx("Caster rules##cr", ImGuiTreeNodeFlags.SpanFullWidth))
            {
                for (int c = 0; c < p.CascadeRules.Length; c++)
                    RuleRow($"cascade {c}", ref p.CascadeRules[c]);
                RuleRow("sun box", ref p.SunRule);
                RuleRow("spot / point", ref p.LocalLightRule);
                ImGui.TreePop();
            }
            Prototypes(p);
        }
        ImGui.PopID();
    }

    private static void RuleRow(string label, ref InstanceShadowRule r)
    {
        ImGui.PushID(label);
        ImGui.AlignTextToFramePadding();
        EditorTheme.Dim(label);
        ImGui.SameLine(110);
        ImGui.SetNextItemWidth(60);
        ImGui.DragInt("min LOD", ref r.MinLod, 0.05f, 0, InstancePool.MaxLevels - 1);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(60);
        ImGui.DragFloat("min size", ref r.MinSize, 0.05f, 0, 50, "%.2f");
        ImGui.SameLine();
        ImGui.SetNextItemWidth(70);
        ImGui.DragFloat("min dist", ref r.MinDistance, 1f, 0, 5000, "%.0f");
        ImGui.SameLine();
        float mx = float.IsPositiveInfinity(r.MaxDistance) ? 0 : r.MaxDistance;
        ImGui.SetNextItemWidth(70);
        if (ImGui.DragFloat("max dist (0 = ∞)", ref mx, 1f, 0, 20000, "%.0f"))
            r.MaxDistance = mx <= 0 ? float.PositiveInfinity : mx;
        ImGui.PopID();
    }

    private void Prototypes(InstancePool p)
    {
        var counts = _protoCounts.GetValueOrDefault(p);
        bool open = ImGui.TreeNodeEx($"Prototypes ({p.Prototypes.Count})##protos", ImGuiTreeNodeFlags.SpanFullWidth | ImGuiTreeNodeFlags.DefaultOpen);
        if (!open)
            return;
        if (p.Prototypes.Count > 12)
        {
            ImGui.SetNextItemWidth(220);
            ImGui.InputTextWithHint("##pf", $"{Icons.Search} filter", ref _filter, 64);
        }
        var flags = ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerV | ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.ScrollY | ImGuiTableFlags.NoSavedSettings;
        float h = MathF.Min(320, 26 + p.Prototypes.Count * ImGui.GetTextLineHeightWithSpacing());
        if (ImGui.BeginTable("pt", 5, flags, new Vector2(0, h)))
        {
            ImGui.TableSetupScrollFreeze(0, 1);
            ImGui.TableSetupColumn("show");
            ImGui.TableSetupColumn("prototype");
            ImGui.TableSetupColumn("instances");
            ImGui.TableSetupColumn("levels (≤ m · casts · parts)", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupColumn("band");
            ImGui.TableHeadersRow();
            for (int i = 0; i < p.Prototypes.Count; i++)
            {
                var pr = p.Prototypes[i];
                if (_filter.Length > 0 && !pr.Name.Contains(_filter, StringComparison.OrdinalIgnoreCase))
                    continue;
                ImGui.TableNextRow();
                ImGui.TableSetColumnIndex(0);
                bool v = p.IsPrototypeVisible(i);
                if (ImGui.Checkbox($"##v{i}", ref v))
                    p.SetPrototypeVisible(i, v);
                ImGui.TableSetColumnIndex(1);
                bool sel = _selPool == p && _selProto == i;
                if (ImGui.Selectable($"{pr.Name}##p{i}", sel, ImGuiSelectableFlags.SpanAllColumns | ImGuiSelectableFlags.AllowOverlap))
                {
                    _selPool = p;
                    _selProto = sel ? -1 : i;
                    if (!sel)
                        _overlay.On = true;
                }
                ImGui.TableSetColumnIndex(2);
                ImGui.TextUnformatted(counts != null && i < counts.Length ? counts[i].ToString("N0") : "…");
                ImGui.TableSetColumnIndex(3);
                ImGui.TextUnformatted(string.Join("  ", pr.Levels.Select((l, k) => $"L{k} ≤{l.Within:0}{(l.CastShadows ? "" : " ¬sh")} ×{l.Parts.Count}")));
                ImGui.TableSetColumnIndex(4);
                ImGui.TextUnformatted(pr.Band > 0 ? $"±{pr.Band:0.#}" : "pop");
            }
            ImGui.EndTable();
        }
        ImGui.TreePop();
    }

    // ═════════════════════════════════════════════════════════════════════
    //  overlay
    // ═════════════════════════════════════════════════════════════════════

    private void Collect(EditorDebugLines lines, Vector3 eye, float radius)
    {
        foreach (var p in S.WorldTools.ComponentsOf<InstancePool>())
        {
            if (!p.Visible)
                continue;
            for (int s = 0; s < p.ChunkSlotCount; s++)
            {
                if (!p.TryGetChunkInfo(s, out var info) || info.Count == 0)
                    continue;
                var mn = info.WorldMin;
                var mx = info.WorldMax;
                float dx = MathF.Max(0, MathF.Max(mn.X - eye.X, eye.X - mx.X)), dz = MathF.Max(0, MathF.Max(mn.Z - eye.Z, eye.Z - mx.Z));
                if (dx * dx + dz * dz > radius * radius)
                    continue;
                float area = MathF.Max(1, (mx.X - mn.X) * (mx.Z - mn.Z));
                float density = Math.Clamp(info.Count / area * 400f, 0.15f, 1f);   // instances per 400 m²
                var col = new Vector4(0.35f + 0.6f * density, 0.85f - 0.3f * density, 0.95f - 0.6f * density, 0.35f + 0.6f * density);
                lines.Box(mn, mx, col);
                if (dx * dx + dz * dz < 1)
                    lines.Label((mn + mx) * 0.5f + new Vector3(0, (mx.Y - mn.Y) * 0.5f + 1, 0), $"{PoolName(p)}: {info.Count} in chunk {(info.Key is { } k ? k.ToString() : s.ToString())}", col);
            }
            if (_selPool == p && (uint)_selProto < (uint)p.Prototypes.Count)
            {
                var pr = p.Prototypes[_selProto];
                var ground = S.WorldTools.Ground;
                for (int k = 0; k < pr.Levels.Count; k++)
                {
                    float d = pr.Levels[k].Within * p.LodScale;
                    if (d > radius * 4)
                        continue;
                    var col = WorldUi.Cat(k);
                    lines.Ring(eye.X, eye.Z, d, ground, col, 128, 0.8f);
                    if (pr.Band > 0)
                    {
                        lines.Ring(eye.X, eye.Z, d - pr.Band, ground, EditorTheme.WithAlpha(col, 0.35f), 96, 0.8f);
                        lines.Ring(eye.X, eye.Z, d + pr.Band, ground, EditorTheme.WithAlpha(col, 0.35f), 96, 0.8f);
                    }
                    lines.Label(new Vector3(eye.X + d, ground(eye.X + d, eye.Z) + 2, eye.Z), $"{pr.Name} L{k} ≤ {d:0} m", col);
                }
            }
        }
    }

    // ═════════════════════════════════════════════════════════════════════
    //  HTTP
    // ═════════════════════════════════════════════════════════════════════

    private JsonObject Api(EditorShell s, string cmd, IDictionary<string, string> q)
    {
        var pools = S.WorldTools.ComponentsOf<InstancePool>();
        switch (cmd)
        {
            case "" or "state":
                {
                    var arr = new JsonArray();
                    foreach (var p in pools)
                    {
                        var st = p.Stats;
                        var counts = CountPrototypes(p);
                        var protos = new JsonArray();
                        for (int i = 0; i < p.Prototypes.Count && i < 400; i++)
                            protos.Add(new JsonObject
                            {
                                ["name"] = p.Prototypes[i].Name,
                                ["instances"] = counts[i],
                                ["visible"] = p.IsPrototypeVisible(i),
                                ["levels"] = new JsonArray(p.Prototypes[i].Levels.Select(l => (JsonNode)new JsonObject { ["within"] = l.Within, ["casts"] = l.CastShadows, ["parts"] = l.Parts.Count }).ToArray()),
                            });
                        arr.Add(new JsonObject
                        {
                            ["name"] = PoolName(p),
                            ["instances"] = st.Instances,
                            ["chunks"] = st.Chunks,
                            ["pages"] = st.Pages,
                            ["groups"] = st.Groups,
                            ["entries"] = st.Entries,
                            ["views"] = st.Views,
                            ["capacity"] = st.Capacity,
                            ["draws"] = st.Draws,
                            ["shadowDraws"] = st.ShadowDraws,
                            ["gpu"] = st.Gpu,
                            ["prepareMs"] = Math.Round(st.PrepareMs, 4),
                            ["lodScale"] = p.LodScale,
                            ["prototypes"] = protos,
                        });
                    }
                    return new JsonObject
                    {
                        ["pools"] = arr,
                        ["forceCpu"] = InstancePoolDiagnostics.ForceCpu,
                        ["lastCheck"] = InstancePoolDiagnostics.LastCheck,
                        ["checkPending"] = _checkPending,
                        ["multiDraws"] = InstancePoolDiagnostics.MultiDrawCalls,
                        ["overlay"] = _overlay.On,
                        ["overlayLines"] = _overlay.LastLines
                    };
                }
            case "check":
                RequestCheck();
                return new JsonObject { ["requested"] = true, ["previous"] = _lastCheck };
            case "set":
                {
                    if (EditorApiRoutes.Q(q, "cpu") is { } cpu)
                        InstancePoolDiagnostics.ForceCpu = cpu is "1" or "true";
                    var name = EditorApiRoutes.Q(q, "pool");
                    foreach (var p in pools.Where(p => name == null || PoolName(p) == name))
                    {
                        if (EditorApiRoutes.Q(q, "lodScale") is { } l)
                            p.LodScale = float.Parse(l, System.Globalization.CultureInfo.InvariantCulture);
                        if (EditorApiRoutes.Q(q, "proto") is { } pn && EditorApiRoutes.Q(q, "visible") is { } v)
                            for (int i = 0; i < p.Prototypes.Count; i++)
                            if (p.Prototypes[i].Name == pn)
                                p.SetPrototypeVisible(i, v is "1" or "true");
                    }
                    return Api(s, "state", q);
                }
            default:
                throw new ArgumentException($"unknown instancing command '{cmd}'");
        }
    }
}
