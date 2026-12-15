// [wyrdmark-editor] The open-world editor's shared state (one per editor shell): the game's world providers (found by reflection
// in the game's assemblies), the viewport debug overlays the world panels register, the debug-line buffer they fill, the
// scene's world components (instance pools, terrains, nav agents: rescanned at most once a second), the ground-height
// helper every overlay drapes over, and "stream from the editor camera" (the editor camera is a streaming focus and the
// terrains select their LODs from it while it is on). docs/native/editor_world.md.
using System.Numerics;
using System.Reflection;
using BdvEngine.Physics3D;
using BdvEngine.Streaming;
using ImGuiNET;

namespace BdvEngine.Editor;

/// <summary>A viewport debug overlay (Streaming chunks, Physics bodies, Nav polys, Instance chunks…) toggled in the viewport
/// toolbar's <b>Debug</b> menu and in its panel.</summary>
public sealed class WorldOverlay
{
    public required string Key
    {
        get; init;
    }
    public required string Label
    {
        get; init;
    }
    public string? Tip
    {
        get; init;
    }
    public bool On;
    internal Action<EditorDebugLines, Vector3, float> Collect = null!;
    /// <summary>Lines this overlay added last frame (the panels show it; the gate checks it).</summary>
    public int LastLines
    {
        get; internal set;
    }
    public double LastMs
    {
        get; internal set;
    }
}

internal sealed class WorldEditor
{
    private readonly EditorShell S;
    public readonly EditorDebugLines Lines = new();
    public readonly List<WorldOverlay> Overlays = new();
    /// <summary>Overlays draw what lies within this many metres of the eye.</summary>
    public float Radius = 220f;
    /// <summary>Draw occluded debug lines at full strength (no depth test).</summary>
    public bool XRay;
    /// <summary>The editor camera is a streaming focus (and every terrain's LOD camera) while it is the view.</summary>
    public bool StreamFromEditorCamera;
    public int LastLineCount
    {
        get; private set;
    }
    public int LastLabelCount
    {
        get; private set;
    }

    public readonly IReadOnlyList<Assembly> GameAssemblies;
    public readonly IReadOnlyList<IWorldMapProvider> Maps;
    public readonly IReadOnlyList<IAssetGallerySource> Galleries;
    public readonly IReadOnlyList<IDataTableSource> DataSources;
    public readonly IReadOnlyList<IWorldDebugSource> DebugSources;

    public WorldEditor(EditorShell s)
    {
        S = s;
        GameAssemblies = FindGameAssemblies(s);
        Maps = Discover<IWorldMapProvider>();
        Galleries = Discover<IAssetGallerySource>();
        DataSources = Discover<IDataTableSource>();
        DebugSources = Discover<IWorldDebugSource>();
    }

    // ═════════════════════════════════════════════════════════════════════
    //  the game's assemblies and its providers
    // ═════════════════════════════════════════════════════════════════════

    /// <summary>The assemblies holding the game's code: the game's own (a sketch's compiled file for a sketch), the entry assembly,
    /// a standard project's scripts, and every loaded library they reference that itself builds on the engine (a split game's
    /// <c>*.Sim</c> project compiled as its own assembly).</summary>
    internal static List<Assembly> FindGameAssemblies(EditorShell s)
    {
        var engine = typeof(Engine).Assembly;
        var core = typeof(SimObject).Assembly;
        var list = new List<Assembly>();
        void Add(Assembly? a)
        {
            if (a == null || a == engine || a == core || list.Contains(a))
                return;
            var n = a.GetName().Name ?? "";
            if (n.StartsWith("System", StringComparison.Ordinal) || n.StartsWith("Microsoft", StringComparison.Ordinal))
                return;
            list.Add(a);
        }
        Assembly? game = null;
        try
        {
            game = s.Game.GameAssembly;
        }
        catch { }
        if (game == engine)
            game = Sketch.UserAssemblyOf(s.Game);   // a sketch: the file's own compiled assembly
        Add(game);
        try
        {
            foreach (var t in ClassDB.ScriptTypes)
                Add(t.Assembly);
        }
        catch { }
        var entry = Assembly.GetEntryAssembly();
        if (entry != null && entry.GetName().Name is not ("Live" or "bdv-live"))
            Add(entry);
        // referenced libraries built on the engine (Wyrdmark.Sim as its own assembly)
        var loaded = AppDomain.CurrentDomain.GetAssemblies();
        foreach (var a in list.ToArray())
        {
            AssemblyName[] refs;
            try
            {
                refs = a.GetReferencedAssemblies();
            }
            catch { continue; }
            foreach (var r in refs)
            {
                if (r.Name is null || r.Name.StartsWith("BdvEngine", StringComparison.Ordinal) || r.Name.StartsWith("System", StringComparison.Ordinal))
                    continue;
                var la = loaded.LastOrDefault(x => x.GetName().Name == r.Name && (x.IsDynamic || x.Location.Length == 0 || !x.Location.Contains("/dotnet/shared/", StringComparison.Ordinal)));
                if (la == null)
                    continue;
                bool onEngine;
                try
                {
                    onEngine = la.GetReferencedAssemblies().Any(x => x.Name is "BdvEngine" or "BdvEngine.Core");
                }
                catch { onEngine = false; }
                if (onEngine)
                    Add(la);
            }
        }
        return list;
    }

    private List<T> Discover<T>() where T : class
    {
        var res = new List<T>();
        foreach (var a in GameAssemblies)
        {
            Type[] types;
            try
            {
                types = a.GetTypes();
            }
            catch (ReflectionTypeLoadException e) { types = e.Types.Where(t => t != null).ToArray()!; }
            catch { continue; }
            foreach (var t in types.Where(t => t is { IsAbstract: false, IsInterface: false } && typeof(T).IsAssignableFrom(t) && !t.ContainsGenericParameters).OrderBy(t => t.FullName))
            {
                if (t.GetConstructor(Type.EmptyTypes) == null)
                    continue;
                try
                {
                    if (Activator.CreateInstance(t) is T x)
                        res.Add(x);
                }
                catch (Exception e) { Console.Error.WriteLine($"[editor] {typeof(T).Name} {t.Name}: {e.InnerException?.Message ?? e.Message}"); }
            }
        }
        return res;
    }

    // ═════════════════════════════════════════════════════════════════════
    //  world components in the scene (cached, rescanned at most once a second)
    // ═════════════════════════════════════════════════════════════════════

    private readonly Dictionary<Type, (List<object> Items, double At)> _comps = new();

    /// <summary>Every component of type <typeparamref name="T"/> in the scene (a walk at most once a second per type).</summary>
    public List<T> ComponentsOf<T>() where T : class
    {
        double now = ImGui.GetTime();
        if (_comps.TryGetValue(typeof(T), out var c) && now - c.At < 1.0 && now >= c.At)
            return c.Items.Cast<T>().ToList();
        var items = new List<object>();
        try
        {
            var root = S.World.Scene.Root;
            var stack = new Stack<SimObject>();
            stack.Push(root);
            int visited = 0;
            while (stack.Count > 0 && visited < 400_000)
            {
                var n = stack.Pop();
                visited++;
                foreach (var comp in n.Components)
                if (comp is T)
                    items.Add(comp);
                foreach (var ch in n.Children)
                    stack.Push(ch);
            }
        }
        catch { }
        _comps[typeof(T)] = (items, now);
        return items.Cast<T>().ToList();
    }

    /// <summary>Every live 3D physics world (the engine's registry).</summary>
    public static List<PhysicsWorld3D> PhysicsWorlds()
    {
        var res = new List<PhysicsWorld3D>();
        foreach (var w in PhysicsWorld3D.s_worlds)
        if (w != null)
            res.Add(w);   // (Dispose clears its slot)
        return res;
    }

    /// <summary>Every nav mesh the scene's agents walk on (each once).</summary>
    public List<NavMesh> NavMeshes()
    {
        var res = new List<NavMesh>();
        foreach (var a in AvoidanceWorld.Agents)
        if (a is NavAgent na && na.Mesh is { } m && !res.Contains(m))
            res.Add(m);
        foreach (var na in ComponentsOf<NavAgent>())
        if (na.Mesh is { } m && !res.Contains(m))
            res.Add(m);
        return res;
    }

    // ═════════════════════════════════════════════════════════════════════
    //  ground height (overlays drape over it; teleports land on it)
    // ═════════════════════════════════════════════════════════════════════

    /// <summary>The ground height at (x, z): the map provider's, else the first terrain's data, else a physics ray down, else
    /// <paramref name="fallback"/>.</summary>
    public float GroundY(float x, float z, float fallback = 0f)
    {
        foreach (var m in Maps)
        {
            try
            {
                if (m.HeightAt(x, z) is double h && double.IsFinite(h))
                    return (float)h;
            }
            catch { }
        }
        if (_terrainData is { } td)
            return td.HeightAt(x, z);
        return fallback;
    }
    private TerrainData? _terrainData;

    /// <summary>The ground height as a delegate overlays call per vertex: memoised on a 0.5 m lattice (draped chunk edges share
    /// their corners; a generator query costs microseconds), the memo dropped every second (edits) or past 200 000 points.</summary>
    public Func<float, float, float> Ground => _ground ??= (x, z) =>
    {
        long k = ((long)(int)MathF.Round(x * 2f) << 32) ^ (uint)(int)MathF.Round(z * 2f);
        if (_heights.TryGetValue(k, out var h))
            return h;
        h = GroundY(x, z, _groundFallback);
        if (_heights.Count < 200_000)
            _heights[k] = h;
        return h;
    };
    private Func<float, float, float>? _ground;
    private float _groundFallback;
    private readonly Dictionary<long, float> _heights = new();
    private double _heightsAt;

    // ═════════════════════════════════════════════════════════════════════
    //  overlays
    // ═════════════════════════════════════════════════════════════════════

    public WorldOverlay AddOverlay(string key, string label, Action<EditorDebugLines, Vector3, float> collect, string? tip = null)
    {
        var o = Overlays.FirstOrDefault(x => x.Key == key);
        if (o == null)
        {
            o = new WorldOverlay { Key = key, Label = label, Tip = tip };
            Overlays.Add(o);
        }
        o.Collect = collect;
        return o;
    }

    public WorldOverlay? Overlay(string key) => Overlays.FirstOrDefault(o => o.Key == key);

    /// <summary>The per-project view state (which overlays are on, the radius, x-ray, stream from the editor camera).</summary>
    internal System.Text.Json.Nodes.JsonObject Save()
    {
        var on = new System.Text.Json.Nodes.JsonArray();
        foreach (var o in Overlays)
        if (o.On)
            on.Add(o.Key);
        return new System.Text.Json.Nodes.JsonObject { ["overlays"] = on, ["radius"] = Radius, ["xray"] = XRay, ["stream"] = StreamFromEditorCamera };
    }

    internal void Restore(System.Text.Json.Nodes.JsonObject j)
    {
        try
        {
            if (j["overlays"] is System.Text.Json.Nodes.JsonArray a)
            foreach (var k in a)
            if (k?.ToString() is { } key && Overlay(key) is { } o)
                o.On = true;
            if (j["radius"] is { } r)
                Radius = Math.Clamp(r.GetValue<float>(), 20f, 2000f);
            if (j["xray"] is { } x)
                XRay = x.GetValue<bool>();
            if (j["stream"] is { } st)
                StreamFromEditorCamera = st.GetValue<bool>();
        }
        catch { }
    }

    public bool AnyOverlayOn => Overlays.Any(o => o.On);

    /// <summary>After the game rendered (viewport FBO bound): every enabled overlay adds its lines; one GPU pass draws them.</summary>
    internal void DrawGpu(EditorOverlays gpu, Camera cam, int vw, int vh, int fbw, int fbh, bool depthAware)
    {
        Lines.Clear();
        if (!Overlays.Any(o => o.On))
        {
            LastLineCount = 0;
            LastLabelCount = 0;
            return;
        }
        var eye = cam.Position;
        _terrainData = ComponentsOf<TerrainComponent>().FirstOrDefault()?.Data;
        _groundFallback = S.Viewport.UsingGameCamera ? eye.Y - 1.7f : S.Viewport.Target.Y;
        if (ImGui.GetTime() - _heightsAt > 1.0 || _heights.Count >= 200_000)
        {
            _heights.Clear();
            _heightsAt = ImGui.GetTime();
        }
        foreach (var o in Overlays)
        {
            if (!o.On)
            {
                o.LastLines = 0;
                continue;
            }
            int before = Lines.LineCount;
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                o.Collect(Lines, eye, Radius);
            }
            catch (Exception e) { Lines.Label(eye + new Vector3(0, 2, 0), $"{o.Label}: {e.GetType().Name}: {e.Message}", EditorTheme.Err); }
            o.LastLines = Lines.LineCount - before;
            o.LastMs = System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        }
        LastLineCount = Lines.LineCount;
        LastLabelCount = Lines.Labels.Count;
        try
        {
            gpu.DrawLines(Lines, cam, vw, vh, fbw, fbh, depthAware && !XRay);
        }
        catch (Exception e) { Console.Error.WriteLine($"[editor] world lines: {e.Message}"); }
    }

    /// <summary>The labels of this frame's overlays (the viewport's ImGui pass).</summary>
    internal void DrawLabels(ImDrawListPtr dl, RectF rect, Camera cam, (int X, int Y) size)
    {
        if (Lines.Labels.Count == 0)
            return;
        var bg = EditorTheme.U32(new Vector4(0.05f, 0.06f, 0.08f, 0.72f));
        foreach (var (pos, text, color) in Lines.Labels)
        {
            var s = cam.WorldToScreen(pos, size.X, size.Y, out bool front);
            if (!front)
                continue;
            var p = rect.Min + s;
            if (!rect.Contains(p))
                continue;
            var sz = ImGui.CalcTextSize(text);
            var at = p - new Vector2(sz.X * 0.5f, sz.Y * 0.5f);
            dl.AddRectFilled(at - new Vector2(3, 1), at + sz + new Vector2(3, 1), bg, 2);
            dl.AddText(at, EditorTheme.U32(color), text);
        }
    }

    /// <summary>The viewport toolbar's <b>Debug</b> menu: every overlay, the radius, x-ray.</summary>
    internal void ToolbarMenu()
    {
        if (Overlays.Count == 0)
            return;
        int on = Overlays.Count(o => o.On);
        ImGui.SetNextItemWidth(on > 0 ? 96 : 74);
        if (ImGui.BeginCombo("##worlddebug", on > 0 ? $"Debug {on}" : "Debug", ImGuiComboFlags.HeightLarge))
        {
            foreach (var o in Overlays)
            {
                bool v = o.On;
                if (ImGui.Checkbox($"{o.Label}##ov_{o.Key}", ref v))
                {
                    o.On = v;
                    S.SaveStateSoon();
                }
                if (o.Tip != null)
                    EditorTheme.Tooltip(o.Tip);
                if (o.On)
                {
                    ImGui.SameLine();
                    EditorTheme.Dim($"{o.LastLines:N0} lines · {o.LastMs:0.00} ms");
                }
            }
            ImGui.Separator();
            ImGui.SetNextItemWidth(160);
            ImGui.SliderFloat("radius (m)", ref Radius, 20f, 2000f, "%.0f", ImGuiSliderFlags.Logarithmic);
            ImGui.Checkbox("x-ray (draw hidden lines)", ref XRay);
            bool sfc = StreamFromEditorCamera;
            if (ImGui.Checkbox("stream from the editor camera", ref sfc))
                StreamFromEditorCamera = sfc;
            EditorTheme.Tooltip("While the editor camera is the view: it is a focus of every WorldStreamer and the LOD camera of every terrain, so flying it loads the world around it");
            if (Lines.Dropped > 0)
                EditorTheme.Colored(EditorTheme.Warn, $"{Lines.Dropped:N0} lines dropped (cap {Lines.MaxVertices / 2:N0})");
            ImGui.EndCombo();
        }
        EditorTheme.Tooltip("World debug overlays drawn over the picture (Streaming, Physics 3D, Navigation, Instancing panels)");
    }

    // ═════════════════════════════════════════════════════════════════════
    //  stream from the editor camera
    // ═════════════════════════════════════════════════════════════════════

    private readonly Dictionary<WorldStreamer, int> _foci = new();
    private readonly Dictionary<TerrainComponent, Camera?> _terrainCams = new();
    private Vector3 _lastEye;
    private double _lastTime;

    /// <summary>Every editor frame.</summary>
    internal void Tick()
    {
        bool want = StreamFromEditorCamera && !S.Viewport.UsingGameCamera;
        if (want)
        {
            var cam = S.Viewport.EditorCamera;
            var eye = cam.Position;
            double now = ImGui.GetTime();
            float dt = (float)Math.Clamp(now - _lastTime, 1e-3, 0.5);
            var vel = _lastTime > 0 ? (eye - _lastEye) / dt : Vector3.Zero;
            if (vel.Length() > 2000)
                vel = Vector3.Zero;   // a teleport, not a flight
            _lastEye = eye;
            _lastTime = now;
            var fwd = cam.Target - cam.Position;
            fwd = fwd.LengthSquared() > 1e-6f ? Vector3.Normalize(fwd) : Vector3.UnitZ;
            foreach (var st in WorldStreamer.All)
            {
                if (_foci.TryGetValue(st, out var i))
                {
                    if (i < st.FocusCount)
                        st.UpdateFocus(i, eye, fwd, vel);
                }
                else if (st.FocusCount > 0)
                    _foci[st] = st.AddFocus(new StreamFocus(eye, fwd, vel));   // (after the game's focus 0)
            }
            foreach (var t in ComponentsOf<TerrainComponent>())
                if (!ReferenceEquals(t.Camera, cam))
                {
                    if (!_terrainCams.ContainsKey(t))
                        _terrainCams[t] = t.Camera;
                    t.Camera = cam;
                }
        }
        else
            Release();
    }

    /// <summary>Give the streamers and terrains back to the game's camera.</summary>
    internal void Release()
    {
        if (_foci.Count > 0)
        {
            foreach (var (st, i) in _foci)
            if (WorldStreamer.All.Contains(st))
                st.RemoveFocus(i);
            _foci.Clear();
        }
        if (_terrainCams.Count > 0)
        {
            foreach (var (t, cam) in _terrainCams)
            if (ReferenceEquals(t.Camera, S.Viewport.EditorCamera))
                t.Camera = cam;
            _terrainCams.Clear();
        }
        _lastTime = 0;
    }

    /// <summary>Is the editor camera streaming now (a focus of <paramref name="st"/>)?</summary>
    public bool FocusOf(WorldStreamer st, out int index) => _foci.TryGetValue(st, out index);

    // ═════════════════════════════════════════════════════════════════════
    //  teleport (the World Map, HTTP)
    // ═════════════════════════════════════════════════════════════════════

    /// <summary>Teleport: the player when <paramref name="player"/> and a map provider moves one, else the editor camera — it
    /// looks down at the spot from <paramref name="height"/> m (and streams from there when "stream from the editor camera" is on).</summary>
    public (string Who, Vector3 At) Teleport(double x, double z, bool player, float height = 60f)
    {
        float gy = GroundY((float)x, (float)z, float.NaN);
        if (float.IsNaN(gy))
        {
            gy = 0;
            if (S.Viewport.GroundAt(new Vector2(S.Viewport.LogicalSize.X * 0.5f, S.Viewport.LogicalSize.Y * 0.5f), null) is { } g)
                gy = g.Y;
        }
        var at = new Vector3((float)x, gy, (float)z);
        if (player)
            foreach (var m in Maps)
            {
                try
                {
                    if (m.TeleportPlayer(at))
                        return ("player", at);
                }
                catch (Exception e) { S.Notify($"{m.Name}: teleport failed: {e.Message}", EditorTheme.Err); }
            }
        var vp = S.Viewport;
        vp.UseEditorCamera();
        vp.Target = at;
        vp.Distance = MathF.Max(8f, height);
        vp.Pitch = -0.72f;
        vp.ApplyEditorCamera();
        S.SaveStateSoon();
        foreach (var st in WorldStreamer.All)
            st.Rescan();
        return ("camera", at);
    }
}
