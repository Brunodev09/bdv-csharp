// [wyrdmark-editor] Physics 3D: every PhysicsWorld3D (Jolt) — step timings (characters, solver, buoyancy, events), the body
// census by motion / collision group, characters (mode, ground, water), contacts of the last step, a ray probe in the viewport,
// and the overlay "Physics bodies" (bounds by motion, sleeping dimmed, sensors, heightfield chunks as draped grids, character
// capsules with their velocity, contact points). HTTP /editor/physics3d (docs/native/editor_world.md).
using System.Numerics;
using System.Text.Json.Nodes;
using BdvEngine.Physics3D;
using ImGuiNET;

namespace BdvEngine.Editor;

[EditorPanel("Physics 3D", 61, openByDefault: false, Dock = DockArea.Bottom, Key = "physics3d")]
internal sealed class PhysicsPanel : FeaturePanel
{
    protected override string Title => "Physics 3D###bdv_physics3d";
    protected override Vector2 Padding => new(6, 6);

    private readonly WorldOverlay _bodies;
    private readonly Dictionary<PhysicsWorld3D, SampleRing> _step = new();
    private readonly Dictionary<PhysicsWorld3D, Census> _census = new();
    private double _censusAt;
    private bool _showStatic = true, _showContacts = true, _showHeightfields = true;
    private BodyHandle[] _hits = new BodyHandle[8192];
    internal readonly List<(PhysicsWorld3D World, Vector3 From, PhysicsHit Hit, bool Any)> Probes = new();

    private sealed class Census
    {
        public int Static, Kinematic, Dynamic, Sleeping, Sensors, Heightfields, Proxies, Buoyant;
        public readonly int[] Groups = new int[16];
    }

    public static readonly Vector4 StaticCol = new(0.55f, 0.62f, 0.75f, 0.55f), KinematicCol = new(0.35f, 0.85f, 0.95f, 0.9f), DynamicCol = new(1f, 0.62f, 0.25f, 0.95f),
        SleepCol = new(0.6f, 0.45f, 0.3f, 0.6f), SensorCol = new(0.4f, 0.95f, 0.5f, 0.8f), HeightCol = new(0.45f, 0.7f, 0.45f, 0.5f),
        GroundedCol = new(0.45f, 0.95f, 0.45f, 1f), AirCol = new(1f, 0.9f, 0.3f, 1f), SwimCol = new(0.35f, 0.6f, 1f, 1f), ContactCol = new(1f, 0.3f, 0.3f, 1f);

    public PhysicsPanel(EditorShell s) : base(s)
    {
        _bodies = s.WorldTools.AddOverlay("physics", "Physics bodies", Collect,
            "PhysicsWorld3D bodies around the eye: static blue-grey, kinematic cyan, dynamic orange (sleeping: brown), sensors green; heightfields as draped grids; characters as capsules (green grounded, yellow airborne, blue swimming) with their velocity; red crosses: contacts of the last step");
        EditorApiRoutes.Register("physics3d", Api, "(state) | ray?x=&y= (viewport px) | rayworld?ox=&oy=&oz=&dx=&dy=&dz=&max= | census");
    }

    protected override void Tick()
    {
        foreach (var w in WorldEditor.PhysicsWorlds())
        {
            if (!_step.TryGetValue(w, out var r))
                _step[w] = r = new SampleRing();
            r.Add((float)w.Stats.StepMs);
        }
    }

    protected override void DrawPanel()
    {
        WorldUi.OverlayToggle(S, _bodies, "Bodies overlay");
        ImGui.SameLine(0, 10);
        ImGui.Checkbox("static", ref _showStatic);
        ImGui.SameLine();
        ImGui.Checkbox("heightfields", ref _showHeightfields);
        ImGui.SameLine();
        ImGui.Checkbox("contacts", ref _showContacts);
        ImGui.SameLine(0, 10);
        bool probing = S.Viewport.Tool is RayProbeTool;
        if (EditorTheme.Toggle($"{Icons.Target} Ray probe", probing, "Click in the viewport: a ray from the camera through the point, against every 3D physics world (body, point, normal, distance, group)"))
            S.Viewport.Tool = probing ? null : new RayProbeTool(this);
        var worlds = WorldEditor.PhysicsWorlds();
        if (worlds.Count == 0)
        {
            EditorTheme.Hint("No PhysicsWorld3D in this game. The engine's Jolt physics (BdvEngine.Physics3D, docs/native/physics3d.md) shows up\nhere as soon as one is created. (MALLEUS's ragdolls run on BdvEngine.Dynamics, its static colliders on PhysicsWorld.)");
            DrawLegacy();
        }
        if (ImGui.GetTime() - _censusAt > 0.5)
        {
            _censusAt = ImGui.GetTime();
            foreach (var w in worlds)
                _census[w] = Count(w);
        }
        foreach (var w in worlds)
            DrawWorld(w);
        if (Probes.Count > 0 && ImGui.CollapsingHeader("Ray probes", ImGuiTreeNodeFlags.DefaultOpen))
        {
            for (int i = Probes.Count - 1; i >= 0 && i >= Probes.Count - 6; i--)
            {
                var (w, from, h, any) = Probes[i];
                if (!any)
                {
                    EditorTheme.Dim($"{i + 1}. no hit in '{w.Name}'");
                    continue;
                }
                ImGui.TextUnformatted($"{i + 1}. '{w.Name}' {DescribeBody(w, h.Body)} at ({h.Point.X:0.00}, {h.Point.Y:0.00}, {h.Point.Z:0.00}) · {h.Distance:0.00} m · normal ({h.Normal.X:0.00}, {h.Normal.Y:0.00}, {h.Normal.Z:0.00}){(h.UserData != 0 ? $" · user {h.UserData}" : "")}");
                if (w.OwnerOf(h.Body) is { } owner && ImGui.IsItemClicked())
                    S.InspectOrSelect(owner);
            }
            if (ImGui.SmallButton("Clear probes"))
                Probes.Clear();
        }
        foreach (var src in S.WorldTools.DebugSources.Where(d => d.Category == "physics"))
            WorldPanels.Source(src);
    }

    private void DrawLegacy()
    {
        // the engine's older static-query world and the ragdoll solver, so the panel says something useful on any game
        int cols = 0;
        try
        {
            cols = PhysicsWorld.Colliders.Count;
        }
        catch { }
        if (cols > 0)
            EditorTheme.Dim($"PhysicsWorld (static queries): {cols:N0} colliders");
    }

    private void DrawWorld(PhysicsWorld3D w)
    {
        ImGui.PushID(w.Name + w.GetHashCode());
        var st = w.Stats;
        if (ImGui.CollapsingHeader($"{Icons.Box} '{w.Name}' · {w.BodyCount:N0} bodies · {w.CharacterCount} characters · step {st.StepMs:0.00} ms###w", ImGuiTreeNodeFlags.DefaultOpen))
        {
            var ring = _step.GetValueOrDefault(w) ?? new SampleRing();
            WorldUi.Graph("step", ring, 1000f / Math.Max(1, w.Settings.TickRate) * 0.25f, $"step {st.StepMs:0.00} ms (avg {st.StepMsAvg:0.00}) · characters {st.CharactersMs:0.00} · solver {st.SolverMs:0.00} · buoyancy {st.BuoyancyMs:0.00} · events {st.EventsMs:0.00}");
            if (ObjectInspector.BeginProps("pw"))
            {
                var c = _census.GetValueOrDefault(w);
                ObjectInspector.InfoRow("Settings", $"{w.Settings.TickRate} Hz · {st.ThreadCount} threads{(w.Settings.Deterministic ? " · deterministic" : "")} · gravity {w.Gravity.Y:0.##} · steps {w.StepCount:N0} · t {w.Time:0.0} s");
                if (c != null)
                {
                    ObjectInspector.InfoRow("Bodies", $"{c.Static:N0} static ({c.Heightfields} heightfields) · {c.Kinematic:N0} kinematic · {c.Dynamic:N0} dynamic ({c.Sleeping:N0} asleep) · {c.Sensors} sensors · {c.Proxies} character proxies · {c.Buoyant} buoyant");
                    var names = w.Settings.GroupNames ?? CollisionGroups.DefaultNames;
                    ObjectInspector.InfoRow("Groups", string.Join(" · ", Enumerable.Range(0, 16).Where(i => c.Groups[i] > 0).Select(i => $"{names[i]} {c.Groups[i]:N0}")), tip: "Bodies per collision group bit (CollisionGroups; Settings.GroupNames)");
                }
                ObjectInspector.InfoRow("Active", $"{w.ActiveBodyCount:N0} awake · {st.Joints} joints · {st.ContactEvents} contact events last step{(st.ContactEventsDropped > 0 ? $" ({st.ContactEventsDropped} dropped)" : "")} · {st.Queries:N0} queries");
                ObjectInspector.EndProps();
            }
            if (w.CharacterCount > 0 && ImGui.TreeNodeEx($"Characters ({w.CharacterCount})##ch", ImGuiTreeNodeFlags.SpanFullWidth))
            {
                int shown = 0;
                foreach (var ch in w.Characters)
                {
                    if (shown++ >= 200)
                    {
                        EditorTheme.Dim("…");
                        break;
                    }
                    var p = ch.Position;
                    string state = ch.Swimming ? "swimming" : ch.Grounded ? ch.OnSteepGround ? "steep" : "grounded" : "airborne";
                    if (ImGui.Selectable($"{shown}. ({p.X:0.0}, {p.Y:0.0}, {p.Z:0.0}) {state} · {ch.Mode} · {new Vector2(ch.Velocity.X, ch.Velocity.Z).Length():0.0} m/s{(ch.InWater ? $" · water {ch.WaterDepth:0.00} m" : "")}##c{shown}", false, ImGuiSelectableFlags.AllowDoubleClick))
                    {
                        if (ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left))
                            S.Viewport.FrameOn(p + new Vector3(0, 1, 0), 4f);
                        else
                            S.InspectOrSelect(ch);
                    }
                }
                ImGui.TreePop();
            }
        }
        ImGui.PopID();
    }

    private static Census Count(PhysicsWorld3D w)
    {
        var c = new Census();
        var rec = w.Rec;
        for (int i = 0; i < rec.Length; i++)
        {
            ref readonly var r = ref rec[i];
            if ((r.Flags & BodyFlags.Live) == 0)
                continue;
            if ((r.Flags & BodyFlags.CharacterProxy) != 0)
            {
                c.Proxies++;
                continue;
            }
            if ((r.Flags & BodyFlags.Sensor) != 0)
                c.Sensors++;
            if ((r.Flags & BodyFlags.Heightfield) != 0)
                c.Heightfields++;
            if ((r.Flags & BodyFlags.Buoyant) != 0)
                c.Buoyant++;
            switch (r.Motion)
            {
                case BodyMotion.Static:
                    c.Static++;
                    break;
                case BodyMotion.Kinematic:
                    c.Kinematic++;
                    break;
                default:
                    c.Dynamic++;
                    if (!w.IsAwake(new BodyHandle(r.Id)))
                        c.Sleeping++;
                    break;
            }
            uint g = r.Layer & 0xFFFF;
            for (int b = 0; b < 16; b++)
            if ((g & (1u << b)) != 0)
                c.Groups[b]++;
        }
        return c;
    }

    internal static string DescribeBody(PhysicsWorld3D w, BodyHandle h)
    {
        if (!w.IsAlive(h))
            return h.ToString();
        var f = w.FilterOf(h);
        var names = w.Settings.GroupNames ?? CollisionGroups.DefaultNames;
        var groups = string.Join("|", Enumerable.Range(0, 16).Where(i => (f.Group & (1u << i)) != 0).Select(i => names[i]));
        var shape = w.ShapeOf(h)?.Kind.ToString() ?? "?";
        string what = w.IsCharacter(h) ? "character" : w.MotionOf(h).ToString().ToLowerInvariant();
        return $"{h} {what} {shape} [{groups}]";
    }

    // ═════════════════════════════════════════════════════════════════════
    //  overlay
    // ═════════════════════════════════════════════════════════════════════

    private void Collect(EditorDebugLines lines, Vector3 eye, float radius)
    {
        foreach (var w in WorldEditor.PhysicsWorlds())
        {
            var r3 = new Vector3(radius, MathF.Max(radius * 0.5f, 60), radius);
            int n;
            while ((n = w.OverlapBounds(eye - r3, eye + r3, _hits, new QueryFilter(CollisionGroups.All))) >= _hits.Length && _hits.Length < 1 << 18)
                _hits = new BodyHandle[_hits.Length * 2];
            n = Math.Min(n, _hits.Length);
            for (int i = 0; i < n; i++)
            {
                var h = _hits[i];
                if (!w.IsAlive(h))
                    continue;
                ref readonly var rec = ref w.Rec[h.Index];
                if ((rec.Flags & BodyFlags.CharacterProxy) != 0)
                    continue;   // drawn as capsules below
                if ((rec.Flags & BodyFlags.Heightfield) != 0)
                {
                    if (_showHeightfields && w.GetHeightfield(new HeightfieldHandle(h)) is { } hf)
                        Heightfield(lines, hf, eye, radius);
                    continue;
                }
                bool sensor = (rec.Flags & BodyFlags.Sensor) != 0;
                Vector4 col = sensor ? SensorCol : rec.Motion switch
                {
                    BodyMotion.Static => StaticCol,
                    BodyMotion.Kinematic => KinematicCol,
                    _ => w.IsAwake(h) ? DynamicCol : SleepCol,
                };
                if (rec.Motion == BodyMotion.Static && !sensor && !_showStatic)
                    continue;
                var shape = rec.Shape;
                if (shape != null && rec.Motion != BodyMotion.Static && shape.Kind is not (ShapeKind3D.Mesh or ShapeKind3D.Heightfield))
                {
                    // moving bodies: the oriented local box at the body's pose
                    var (lmin, lmax) = shape.LocalBounds;
                    var m = w.GetTransform(h);
                    var center = (lmin + lmax) * 0.5f;
                    lines.Box(Matrix4x4.CreateTranslation(center) * m, (lmax - lmin) * 0.5f, col);
                }
                else
                {
                    var (mn, mx) = w.GetBounds(h);
                    if (!float.IsFinite(mn.X) || (mx - mn).LengthSquared() > 1e8f)
                        continue;
                    lines.Box(mn, mx, col);
                }
            }
            foreach (var ch in w.Characters)
            {
                var p = ch.Position;
                if (Vector2.DistanceSquared(new Vector2(p.X, p.Z), new Vector2(eye.X, eye.Z)) > radius * radius)
                    continue;
                var col = ch.Swimming ? SwimCol : ch.Grounded ? GroundedCol : AirCol;
                float rad = 0.4f, height = MathF.Max(ch.CurrentHeight, 0.5f);
                try
                {
                    rad = ch.Desc.Radius;
                }
                catch { }
                lines.Capsule(p, rad, height, col, 12);
                var v = ch.Velocity;
                if (v.LengthSquared() > 0.01f)
                    lines.Arrow(p + new Vector3(0, height * 0.5f, 0), p + new Vector3(0, height * 0.5f, 0) + v * 0.35f, col);
                if (ch.Grounded)
                    lines.Line(p, p + ch.GroundNormal * 0.6f, EditorTheme.WithAlpha(col, 0.6f));
            }
            if (_showContacts)
                foreach (ref readonly var c in w.Contacts)
                    if (Vector3.DistanceSquared(c.Point, eye) < radius * radius)
                    {
                        lines.Cross(c.Point, 0.25f, ContactCol);
                        lines.Line(c.Point, c.Point + c.Normal * MathF.Min(1.5f, 0.2f + c.ImpactSpeed * 0.1f), ContactCol);
                    }
        }
        foreach (var (w, from, h, any) in Probes)
        {
            if (!any)
                continue;
            lines.Line(from, h.Point, EditorTheme.WithAlpha(EditorTheme.Accent, 0.7f));
            lines.Cross(h.Point, 0.4f, EditorTheme.Selection);
            lines.Arrow(h.Point, h.Point + h.Normal, EditorTheme.Selection);
            lines.Label(h.Point + new Vector3(0, 0.6f, 0), $"{h.Distance:0.0} m", EditorTheme.Selection);
        }
        foreach (var src in S.WorldTools.DebugSources.Where(d => d.Category == "physics"))
            src.Draw(lines, eye, radius);
    }

    /// <summary>A heightfield chunk: its outline plus grid lines every few cells near the eye (sampled from the collision data).</summary>
    private static void Heightfield(EditorDebugLines lines, HeightfieldData hf, Vector3 eye, float radius)
    {
        float size = hf.Size, x0 = hf.Origin.X, z0 = hf.Origin.Y;
        float dx = MathF.Max(0, MathF.Max(x0 - eye.X, eye.X - (x0 + size))), dz = MathF.Max(0, MathF.Max(z0 - eye.Z, eye.Z - (z0 + size)));
        float d = MathF.Sqrt(dx * dx + dz * dz);
        if (d > radius)
            return;
        // near: a line every (samples − 1) / 8 samples, each following every other sample; far: the outline and a cross
        bool near = d < radius * 0.35f;
        int step = Math.Max(1, (hf.Samples - 1) / (near ? 8 : 2)), seg = near ? Math.Max(1, (hf.Samples - 1) / 16) : Math.Max(1, (hf.Samples - 1) / 4);
        var col = HeightCol;
        for (int k = 0; k < hf.Samples; k += step)
        {
            float a = x0 + k * hf.CellSize, b = z0 + k * hf.CellSize;
            Vector3 pa = default, pb = default;
            for (int j = 0; j < hf.Samples; j = j + seg >= hf.Samples && j != hf.Samples - 1 ? hf.Samples - 1 : j + seg)
            {
                float t = z0 + j * hf.CellSize, u = x0 + j * hf.CellSize;
                float ha = hf.Heights[j * hf.Samples + k], hb = hf.Heights[k * hf.Samples + j];
                var qa = new Vector3(a, ha == HeightfieldData.Hole ? float.NaN : ha + 0.05f, t);
                var qb = new Vector3(u, hb == HeightfieldData.Hole ? float.NaN : hb + 0.05f, b);
                if (j > 0)
                {
                    if (float.IsFinite(pa.Y) && float.IsFinite(qa.Y))
                        lines.Line(pa, qa, col);
                    if (float.IsFinite(pb.Y) && float.IsFinite(qb.Y))
                        lines.Line(pb, qb, col);
                }
                pa = qa;
                pb = qb;
            }
        }
    }

    // ═════════════════════════════════════════════════════════════════════
    //  ray probe
    // ═════════════════════════════════════════════════════════════════════

    internal JsonObject Probe(Vector2 px)
    {
        var cam = S.RenderCamera;
        var (w, h) = S.Viewport.LogicalSize;
        var ray = cam.ScreenRay(px.X, px.Y, w, h);
        return ProbeRay(ray.Origin, ray.Direction, 5000f);
    }

    internal JsonObject ProbeRay(Vector3 origin, Vector3 dir, float max, uint mask = CollisionGroups.All)
    {
        var res = new JsonArray();
        foreach (var world in WorldEditor.PhysicsWorlds())
        {
            bool any = world.Raycast(origin, dir, max, out var hit, new QueryFilter(mask));
            Probes.Add((world, origin, hit, any));
            if (Probes.Count > 32)
                Probes.RemoveAt(0);
            res.Add(any ? new JsonObject
            {
                ["world"] = world.Name,
                ["hit"] = true,
                ["body"] = hit.Body.ToString(),
                ["what"] = DescribeBody(world, hit.Body),
                ["point"] = MemberPath.ToJson(hit.Point),
                ["normal"] = MemberPath.ToJson(hit.Normal),
                ["distance"] = Math.Round(hit.Distance, 4),
                ["userData"] = hit.UserData,
            } : new JsonObject { ["world"] = world.Name, ["hit"] = false });
        }
        return new JsonObject { ["origin"] = MemberPath.ToJson(origin), ["direction"] = MemberPath.ToJson(dir), ["results"] = res };
    }

    private sealed class RayProbeTool(PhysicsPanel p) : IViewportTool
    {
        public string Hint => "Ray probe: click in the viewport (a ray from the camera into every 3D physics world)";
        public void Hover(Vector2? point)
        {
        }
        public bool Click(Vector2 point, bool shift, bool ctrl)
        {
            var r = p.Probe(point);
            p.S.Notify(r["results"] is JsonArray { Count: > 0 } a && a[0]?["hit"]?.GetValue<bool>() == true ? $"Ray: {a[0]!["what"]} at {a[0]!["distance"]} m" : "Ray: no hit");
            if (!p._bodies.On)
                p._bodies.On = true;
            return true;
        }
    }

    // ═════════════════════════════════════════════════════════════════════
    //  HTTP
    // ═════════════════════════════════════════════════════════════════════

    private JsonObject Api(EditorShell s, string cmd, IDictionary<string, string> q)
    {
        float F(string k, float d) => float.TryParse(EditorApiRoutes.Q(q, k), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : d;
        switch (cmd)
        {
            case "" or "state" or "census":
                {
                    var arr = new JsonArray();
                    foreach (var w in WorldEditor.PhysicsWorlds())
                    {
                        var c = Count(w);
                        var st = w.Stats;
                        arr.Add(new JsonObject
                        {
                            ["name"] = w.Name,
                            ["bodies"] = w.BodyCount,
                            ["static"] = c.Static,
                            ["kinematic"] = c.Kinematic,
                            ["dynamic"] = c.Dynamic,
                            ["sleeping"] = c.Sleeping,
                            ["sensors"] = c.Sensors,
                            ["heightfields"] = c.Heightfields,
                            ["characters"] = w.CharacterCount,
                            ["buoyant"] = c.Buoyant,
                            ["stepMs"] = Math.Round(st.StepMs, 3),
                            ["stepMsAvg"] = Math.Round(st.StepMsAvg, 3),
                            ["charactersMs"] = Math.Round(st.CharactersMs, 3),
                            ["solverMs"] = Math.Round(st.SolverMs, 3),
                            ["steps"] = w.StepCount,
                            ["contactEvents"] = st.ContactEvents,
                            ["threads"] = st.ThreadCount,
                        });
                    }
                    return new JsonObject { ["worlds"] = arr, ["overlay"] = _bodies.On, ["overlayLines"] = _bodies.LastLines, ["probes"] = Probes.Count };
                }
            case "ray":
                if (EditorApiRoutes.Q(q, "x") == null)
                    throw new ArgumentException("ray?x=&y= (viewport pixels; default: the centre)");
                return Probe(new Vector2(F("x", S.Viewport.LogicalSize.X * 0.5f), F("y", S.Viewport.LogicalSize.Y * 0.5f)));
            case "rayworld":
                {
                    var o = new Vector3(F("ox", 0), F("oy", 100), F("oz", 0));
                    var d = new Vector3(F("dx", 0), F("dy", -1), F("dz", 0));
                    uint mask = EditorApiRoutes.Q(q, "mask") switch
                    {
                        null => CollisionGroups.All,
                        "terrain" => CollisionGroups.Terrain,
                        "static" => CollisionGroups.Terrain | CollisionGroups.Static,
                        "solid" => CollisionGroups.Solid,
                        var m when uint.TryParse(m, out var u) => u,
                        _ => CollisionGroups.All,
                    };
                    return ProbeRay(o, Vector3.Normalize(d), F("max", 5000), mask);
                }
            default:
                throw new ArgumentException($"unknown physics3d command '{cmd}'");
        }
    }
}

/// <summary>Shared bits of the world panels.</summary>
internal static class WorldPanels
{
    /// <summary>An <see cref="IWorldDebugSource"/>'s stats as a table.</summary>
    public static void Source(IWorldDebugSource src)
    {
        if (!ImGui.CollapsingHeader($"{src.Name}###src{src.Name}", ImGuiTreeNodeFlags.DefaultOpen))
            return;
        if (!ObjectInspector.BeginProps("src" + src.Name))
            return;
        try
        {
            foreach (var (l, v) in src.Stats())
                ObjectInspector.InfoRow(l, v);
        }
        catch (Exception e) { ObjectInspector.InfoRow("error", e.Message, EditorTheme.Err); }
        ObjectInspector.EndProps();
    }
}
