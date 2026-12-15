// [wyrdmark-editor] World Map: the game's whole world as a raster (IWorldMapProvider: WYRDMARK's biome map of the 10.8 km disc)
// or, for a game without one, a top-down capture of the live scene; pins (locations; the Game panel's lists with positions);
// overlays of the engine systems (streaming chunks by phase and the foci, terrain tiles, physics heightfields and characters,
// instance chunks, chunk-store saves, the cameras and the player); hover = what is there; click = teleport the editor camera
// (or the player); pins list with search. HTTP /editor/worldmap and /editor/world (docs/native/editor_world.md).
using System.Numerics;
using System.Text.Json.Nodes;
using BdvEngine.Physics3D;
using BdvEngine.Streaming;
using ImGuiNET;
using StbImageSharp;

namespace BdvEngine.Editor;

[EditorPanel("World Map", 59, openByDefault: false, Dock = DockArea.Center, Key = "worldmap")]
internal sealed class WorldMapPanel : FeaturePanel, IDisposable
{
    protected override string Title => "World Map###bdv_worldmap";
    protected override Vector2 Padding => new(4, 4);

    private readonly List<IWorldMapProvider> _providers = new();
    private int _prov;
    private IWorldMapProvider P => _providers[Math.Clamp(_prov, 0, _providers.Count - 1)];
    private string _layer = "";
    private int _size = 1024;

    // raster
    private uint _tex;
    private string? _texKey;
    private Task<(byte[] Px, int Size, double Ms, bool Cached)>? _job;
    private string? _jobKey;
    private string _rasterNote = "";
    public double LastRasterMs
    {
        get; private set;
    }
    public bool LastRasterCached
    {
        get; private set;
    }
    private byte[]? _lastPixels;
    private bool _captureRequested;

    // view: world point at the canvas centre + pixels per metre
    private Vector2 _center;
    private float _ppm = -1;
    private bool _fitPending = true;
    private Vector2 _canvasMin, _canvasSize;

    // pins
    private List<WorldMapPin> _pins = new();
    private double _pinsAt = -10;
    private string _pinFilter = "";
    private readonly HashSet<string> _hiddenCats = new();
    private WorldMapPin? _selPin;
    private bool _showList = true;

    // overlays
    private bool _ovPins = true, _ovStream = true, _ovTerrain, _ovPhysics, _ovInst, _ovStores = true, _ovCams = true;
    private List<(int X, int Z)>? _storeChunks;
    private float _storeChunkSize;
    private double _storesAt = -10;
    private string _hover = "";
    public int LastTeleports
    {
        get; private set;
    }

    public WorldMapPanel(EditorShell s) : base(s)
    {
        _providers.AddRange(s.WorldTools.Maps);
        _providers.Add(new SceneMapProvider(s));   // always last: the live scene from above
        _layer = P.Layers.FirstOrDefault() ?? "";
        EditorApiRoutes.Register("worldmap", Api, "(state) | raster?layer=&size=&out=/abs.png (renders/caches; poll state) | pins?filter=&category=&limit= | teleport?x=&z=&player=0|1 or ?pin=<id> | describe?x=&z= | view?x=&z=&ppm= (or fit=1) | overlay?name=pins|stream|terrain|physics|instancing|stores|cameras&on=0|1 | provider?index=");
        EditorApiRoutes.Register("world", WorldApi, "(state: providers, overlays) | overlay?name=<key>&on=0|1 | radius?m= | xray?on= | teleport?x=&z=&player=0|1 | stream?on=0|1");
    }

    public void Dispose()
    {
        if (_tex != 0)
        {
            GlTex.Delete(_tex);
            _tex = 0;
        }
    }

    private string RasterKey(IWorldMapProvider p, string layer, int size)
    {
        string k;
        try
        {
            k = p.RasterKey;
        }
        catch { k = ""; }
        return $"{S.ProjectKey}|{p.GetType().FullName}|{layer}|{size}|{k}";
    }

    // ═════════════════════════════════════════════════════════════════════
    //  raster: a worker for game providers (cached on disk), the main thread for the scene capture
    // ═════════════════════════════════════════════════════════════════════

    protected override void Tick()
    {
        if (_job is { IsCompleted: true } j)
        {
            var key = _jobKey;
            _job = null;
            if (j.IsFaulted)
                _rasterNote = $"raster failed: {j.Exception?.InnerException?.Message ?? j.Exception?.Message}";
            else
            {
                var (px, size, ms, cached) = j.Result;
                Upload(px, size, key);
                LastRasterMs = ms;
                LastRasterCached = cached;
                _rasterNote = $"{size}² in {ms:0} ms{(cached ? " (cached)" : "")}";
            }
        }
        if (_captureRequested && S.Frame > 5)
        {
            _captureRequested = false;
            CaptureScene();
        }
    }

    private void Upload(byte[] px, int size, string? key)
    {
        if (_tex != 0)
            GlTex.Delete(_tex);
        _tex = GlTex.Create(px, size, size);
        _texKey = key;
        _lastPixels = px;
    }

    private void EnsureRaster()
    {
        if (_providers.Count == 0)
            return;
        var p = P;
        var key = RasterKey(p, _layer, _size);
        if (_texKey == key || _jobKey == key && _job != null)
            return;
        if (p is SceneMapProvider)
        {
            if (_texKey != key)
            {
                _captureRequested = true;
                _texKey = key;
                _rasterNote = "capturing the scene from above…";
            }
            return;
        }
        _jobKey = key;
        _rasterNote = "rasterizing…";
        string layer = _layer;
        int size = _size;
        var cache = Path.Combine(EditorSettings.Dir, "maps", $"{Hash(key)}.png");
        _job = Task.Run(() =>
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            if (File.Exists(cache))
            {
                try
                {
                    var img = ImageResult.FromMemory(File.ReadAllBytes(cache), ColorComponents.RedGreenBlueAlpha);
                    if (img.Width == size && img.Height == size)
                        return (img.Data, size, sw.Elapsed.TotalMilliseconds, true);
                }
                catch { }
            }
            var px = p.Raster(layer, size);
            if (px.Length != size * size * 4)
                throw new InvalidOperationException($"{p.Name}: Raster returned {px.Length} bytes for {size}² (expected {size * size * 4})");
            double ms = sw.Elapsed.TotalMilliseconds;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(cache)!);
                PngWriter.SavePng(cache, size, size, px);
            }
            catch { }
            return (px, size, ms, false);
        });
    }

    private static string Hash(string s) => Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(s)))[..16].ToLowerInvariant();

    /// <summary>The fallback raster: the live scene rendered from straight above over the provider's bounds (main thread).</summary>
    private void CaptureScene()
    {
        if (P is not SceneMapProvider sp)
            return;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var px = sp.Capture(_size);
            Upload(px, _size, RasterKey(sp, _layer, _size));
            LastRasterMs = sw.Elapsed.TotalMilliseconds;
            LastRasterCached = false;
            _rasterNote = $"scene captured from above, {_size}² in {LastRasterMs:0} ms";
        }
        catch (Exception e) { _rasterNote = $"capture failed: {e.Message}"; }
    }

    // ═════════════════════════════════════════════════════════════════════
    //  UI
    // ═════════════════════════════════════════════════════════════════════

    protected override void DrawPanel()
    {
        if (_providers.Count == 0)
            return;
        EnsureRaster();
        RefreshPins();
        Toolbar();
        float listW = _showList ? MathF.Min(260, ImGui.GetContentRegionAvail().X * 0.32f) : 0;
        var avail = ImGui.GetContentRegionAvail();
        // (2026-11-27, main) EndChild in finally: an exception inside the canvas (an overlay touching a system whose assembly
        // failed to load — MALLEUS's stale deps.json without Jolt) left the child open, ImGui asserted "Must call EndChild() and
        // not End()" and the whole editor went down. A failing overlay now shows as a note; the editor keeps running.
        ImGui.BeginChild("mapcanvas", new Vector2(avail.X - listW - (listW > 0 ? 4 : 0), avail.Y), ImGuiChildFlags.None, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse);
        try
        {
            Canvas();
        }
        catch (Exception e) { _rasterNote = $"map canvas: {e.GetType().Name}: {e.Message}"; ImGui.TextColored(new Vector4(1, 0.5f, 0.4f, 1), _rasterNote); }
        finally { ImGui.EndChild(); }
        if (_showList)
        {
            ImGui.SameLine(0, 4);
            ImGui.BeginChild("pinlist", new Vector2(listW, avail.Y), ImGuiChildFlags.Borders);
            try
            {
                PinList();
            }
            catch (Exception e) { ImGui.TextColored(new Vector4(1, 0.5f, 0.4f, 1), $"pins: {e.Message}"); }
            finally { ImGui.EndChild(); }
        }
    }

    private void Toolbar()
    {
        if (_providers.Count > 1)
        {
            ImGui.SetNextItemWidth(150);
            if (ImGui.BeginCombo("##prov", P.Name))
            {
                for (int i = 0; i < _providers.Count; i++)
                    if (ImGui.Selectable(_providers[i].Name, i == _prov))
                    {
                        _prov = i;
                        _layer = P.Layers.FirstOrDefault() ?? "";
                        _fitPending = true;
                        _pinsAt = -10;
                    }
                ImGui.EndCombo();
            }
            ImGui.SameLine();
        }
        else
        {
            EditorTheme.Dim(P.Name);
            ImGui.SameLine();
        }
        var layers = P.Layers;
        if (layers.Count > 1)
        {
            ImGui.SetNextItemWidth(110);
            if (ImGui.BeginCombo("##layer", _layer))
            {
                foreach (var l in layers)
                if (ImGui.Selectable(l, l == _layer))
                    _layer = l;
                ImGui.EndCombo();
            }
            ImGui.SameLine();
        }
        ImGui.SetNextItemWidth(70);
        if (ImGui.BeginCombo("##size", $"{_size}²"))
        {
            foreach (var z in new[] { 512, 768, 1024, 1536, 2048 })
            if (ImGui.Selectable($"{z}²", z == _size))
                _size = z;
            ImGui.EndCombo();
        }
        EditorTheme.Tooltip("Raster resolution (cached per size in ~/.bdv-editor/maps)");
        ImGui.SameLine();
        if (EditorTheme.IconButton(Icons.Reload, P is SceneMapProvider ? "Capture the scene again" : "Rasterize again (ignores the cache)"))
        {
            try
            {
                File.Delete(Path.Combine(EditorSettings.Dir, "maps", $"{Hash(RasterKey(P, _layer, _size))}.png"));
            }
            catch { }
            _texKey = null;
            _jobKey = null;
            _pinsAt = -10;
        }
        ImGui.SameLine();
        if (ImGui.SmallButton("Fit"))
            _fitPending = true;
        ImGui.SameLine();
        if (ImGui.SmallButton("Me"))
        {
            var e = S.RenderCamera.Position;
            _center = new Vector2(e.X, e.Z);
            _ppm = MathF.Max(_ppm, 0.6f);
        }
        EditorTheme.Tooltip("Centre on the camera");
        ImGui.SameLine(0, 10);
        Tog("pins", ref _ovPins);
        Tog("streaming", ref _ovStream);
        Tog("terrain", ref _ovTerrain);
        Tog("physics", ref _ovPhysics);
        Tog("instances", ref _ovInst);
        Tog("saves", ref _ovStores);
        Tog("cameras", ref _ovCams);
        ImGui.SameLine(0, 8);
        ImGui.Checkbox("list", ref _showList);
        if (_rasterNote.Length > 0)
        {
            ImGui.SameLine(0, 10);
            EditorTheme.Dim(_rasterNote);
        }
        EditorTheme.Dim(_hover.Length > 0 ? _hover : "Click: teleport the editor camera · Shift+click: the player · double-click: and show the Viewport · wheel: zoom · drag: pan · right-click: more");
    }

    private static void Tog(string label, ref bool v)
    {
        if (EditorTheme.Toggle(label, v))
            v = !v;
        ImGui.SameLine();
    }

    private Vector2 W2P(double x, double z) => _canvasMin + _canvasSize * 0.5f + new Vector2((float)(x - _center.X), (float)(z - _center.Y)) * _ppm;
    private Vector2 P2W(Vector2 p) => _center + (p - _canvasMin - _canvasSize * 0.5f) / _ppm;

    private void Canvas()
    {
        var b = P.Bounds;
        _canvasMin = ImGui.GetCursorScreenPos();
        _canvasSize = Vector2.Max(ImGui.GetContentRegionAvail(), new Vector2(64, 64));
        if (_fitPending || _ppm <= 0)
        {
            _fitPending = false;
            _center = b.Center;
            _ppm = (float)Math.Min(_canvasSize.X / Math.Max(1, b.Width), _canvasSize.Y / Math.Max(1, b.Depth)) * 0.96f;
        }
        ImGui.InvisibleButton("map", _canvasSize, ImGuiButtonFlags.MouseButtonLeft | ImGuiButtonFlags.MouseButtonRight | ImGuiButtonFlags.MouseButtonMiddle);
        bool hovered = ImGui.IsItemHovered();
        var io = ImGui.GetIO();
        var dl = ImGui.GetWindowDrawList();
        dl.PushClipRect(_canvasMin, _canvasMin + _canvasSize, true);
        dl.AddRectFilled(_canvasMin, _canvasMin + _canvasSize, EditorTheme.U32(new Vector4(0.035f, 0.04f, 0.05f, 1)));
        if (_tex != 0)
            dl.AddImage((IntPtr)_tex, W2P(b.MinX, b.MinZ), W2P(b.MaxX, b.MaxZ));
        else
            dl.AddText(_canvasMin + new Vector2(12, 12), EditorTheme.U32(EditorTheme.TextDim), _rasterNote.Length > 0 ? _rasterNote : "…");
        dl.AddRect(W2P(b.MinX, b.MinZ), W2P(b.MaxX, b.MaxZ), EditorTheme.U32(new Vector4(1, 1, 1, 0.15f)));
        DrawOverlays(dl);
        DrawScale(dl);
        dl.PopClipRect();

        // input: zoom at the cursor, pan, teleport, pins
        var mouse = io.MousePos;
        var wpt = P2W(mouse);
        if (hovered && io.MouseWheel != 0)
        {
            float k = MathF.Pow(1.18f, io.MouseWheel);
            float maxPpm = 8f, minPpm = (float)Math.Min(_canvasSize.X / Math.Max(1, b.Width), _canvasSize.Y / Math.Max(1, b.Depth)) * 0.25f;
            float np = Math.Clamp(_ppm * k, minPpm, maxPpm);
            _center = wpt - (mouse - _canvasMin - _canvasSize * 0.5f) / np;
            _ppm = np;
        }
        if (ImGui.IsItemActive() && (ImGui.IsMouseDragging(ImGuiMouseButton.Left, 4) || ImGui.IsMouseDragging(ImGuiMouseButton.Middle, 2)))
            _center -= io.MouseDelta / _ppm;
        if (hovered && (ImGui.IsMouseClicked(ImGuiMouseButton.Left) || ImGui.IsMouseClicked(ImGuiMouseButton.Right)))
            _pressAt = mouse;
        bool still = Vector2.Distance(mouse, _pressAt) < 4f;
        WorldMapPin? pinHover = hovered ? PinAt(mouse) : null;
        if (hovered)
        {
            string? d = null;
            try
            {
                d = P.Describe(wpt.X, wpt.Y);
            }
            catch { }
            _hover = $"({wpt.X:0}, {wpt.Y:0}){(d != null ? " · " + d : "")}{(pinHover != null ? $" · {Icons.Flag} {pinHover.Label}" : "")}";
            if (pinHover != null)
                EditorTheme.TipNow($"{pinHover.Label}  [{pinHover.Category}]\n({pinHover.X:0.0}, {pinHover.Z:0.0}){(pinHover.Detail != null ? "\n" + pinHover.Detail : "")}\nclick: select · double-click: teleport there");
        }
        else
            _hover = "";
        if (hovered && ImGui.IsMouseReleased(ImGuiMouseButton.Left) && still)
        {
            if (pinHover != null && !io.KeyShift)
                SelectPin(pinHover);
            else
                Teleport(wpt.X, wpt.Y, player: io.KeyShift);
        }
        if (hovered && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left))
        {
            // double-click: teleport there (a pin: onto it) and bring the Viewport to the front
            if (pinHover != null)
                Teleport(pinHover.X, pinHover.Z, player: io.KeyShift);
            S.Viewport.FocusRequested = true;
        }
        if (hovered && ImGui.IsMouseReleased(ImGuiMouseButton.Right) && still)
        {
            _ctxAt = wpt;
            ImGui.OpenPopup("mapctx");
        }
        if (ImGui.BeginPopup("mapctx"))
        {
            ImGui.TextDisabled($"({_ctxAt.X:0.0}, {_ctxAt.Y:0.0})");
            if (ImGui.MenuItem("Teleport the editor camera here"))
                Teleport(_ctxAt.X, _ctxAt.Y, player: false);
            if (ImGui.MenuItem("Teleport the player here"))
                Teleport(_ctxAt.X, _ctxAt.Y, player: true);
            if (ImGui.MenuItem("Point the game's camera here"))
            {
                if (!EditorExtensions.Focus(S, new Vector3(_ctxAt.X, S.WorldTools.GroundY(_ctxAt.X, _ctxAt.Y), _ctxAt.Y)))
                    S.Notify("No game extension moves its camera to a point");
            }
            if (ImGui.MenuItem("Copy x, z"))
                ImGui.SetClipboardText($"{_ctxAt.X:0.##}, {_ctxAt.Y:0.##}");
            ImGui.EndPopup();
        }
    }
    private Vector2 _ctxAt, _pressAt;

    private void DrawScale(ImDrawListPtr dl)
    {
        float target = 120 / _ppm;
        float step = MathF.Pow(10, MathF.Floor(MathF.Log10(target)));
        float m = target / step >= 5 ? 5 * step : target / step >= 2 ? 2 * step : step;
        var a = _canvasMin + new Vector2(12, _canvasSize.Y - 16);
        var bb = a + new Vector2(m * _ppm, 0);
        uint c = EditorTheme.U32(new Vector4(1, 1, 1, 0.85f));
        dl.AddLine(a, bb, c, 2);
        dl.AddLine(a - new Vector2(0, 4), a + new Vector2(0, 4), c, 2);
        dl.AddLine(bb - new Vector2(0, 4), bb + new Vector2(0, 4), c, 2);
        dl.AddText(a + new Vector2(0, -18), c, m >= 1000 ? $"{m / 1000:0.#} km" : $"{m:0} m");
    }

    // ═════════════════════════════════════════════════════════════════════
    //  overlays on the map
    // ═════════════════════════════════════════════════════════════════════

    private void DrawOverlays(ImDrawListPtr dl)
    {
        if (_ovTerrain)
            foreach (var t in S.WorldTools.ComponentsOf<TerrainComponent>())
            {
                var tc = t;
                t.VisitTiles((level, ix, iz, resident, state, _, _) =>
                {
                    if (!resident && state == 0)
                        return;
                    int s = tc.NodeSize(level);
                    var c = state is 1 or 2 or 3 ? WorldUi.Preparing : WorldUi.Cat(level);
                    dl.AddRect(W2P(ix * s, iz * s), W2P(ix * s + s, iz * s + s), EditorTheme.U32(EditorTheme.WithAlpha(c, 0.55f)));
                });
            }
        if (_ovInst)
            foreach (var p in S.WorldTools.ComponentsOf<InstancePool>())
                for (int s = 0; s < p.ChunkSlotCount; s++)
                    if (p.TryGetChunkInfo(s, out var info) && info.Count > 0)
                        dl.AddRect(W2P(info.WorldMin.X, info.WorldMin.Z), W2P(info.WorldMax.X, info.WorldMax.Z), EditorTheme.U32(new Vector4(0.4f, 0.95f, 0.6f, 0.45f)));
        if (_ovStores)
        {
            if (ImGui.GetTime() - _storesAt > 2)
            {
                _storesAt = ImGui.GetTime();
                var st = ChunkStore.OpenStores.FirstOrDefault();
                _storeChunks = st?.Chunks();
                _storeChunkSize = st?.ChunkSize ?? 0;
            }
            if (_storeChunks != null)
                foreach (var (x, z) in _storeChunks)
                    dl.AddRectFilled(W2P(x * _storeChunkSize, z * _storeChunkSize), W2P((x + 1) * _storeChunkSize, (z + 1) * _storeChunkSize), EditorTheme.U32(new Vector4(0.8f, 0.4f, 1f, 0.55f)));
        }
        if (_ovStream)
            foreach (var st in WorldStreamer.All)
            {
                for (int li = st.Layers.Count - 1; li >= 0; li--)
                {
                    var L = st.Layers[li];
                    foreach (var s in L.All)
                    {
                        var c = s.Chunk;
                        var a = W2P(c.MinX, c.MinZ);
                        var bb = W2P(c.MaxX, c.MaxZ);
                        if (bb.X < _canvasMin.X || bb.Y < _canvasMin.Y || a.X > _canvasMin.X + _canvasSize.X || a.Y > _canvasMin.Y + _canvasSize.Y)
                            continue;
                        var col = s.Phase == ChunkPhase.Ready ? WorldUi.LodTint(WorldUi.Ready, c.Lod) : WorldUi.PhaseColor(s.Phase, s.Faulted);
                        if (bb.X - a.X >= 3)
                            dl.AddRect(a, bb, EditorTheme.U32(EditorTheme.WithAlpha(col, s.Phase == ChunkPhase.Ready ? 0.35f : 0.8f)));
                        else
                            dl.AddRectFilled(a, bb + new Vector2(1), EditorTheme.U32(EditorTheme.WithAlpha(col, 0.5f)));
                    }
                }
                for (int i = 0; i < st.FocusCount; i++)
                {
                    var f = st.Focus(i);
                    if (!f.Active)
                        continue;
                    var fp = W2P(f.Position.X, f.Position.Z);
                    float maxR = 0;
                    foreach (var L in st.Layers)
                        maxR = MathF.Max(maxR, L.Radius);
                    foreach (var L in st.Layers)
                        dl.AddCircle(fp, L.Radius * _ppm, EditorTheme.U32(EditorTheme.WithAlpha(EditorTheme.Accent, L.Radius == maxR ? 0.7f : 0.3f)), 64, 1f);
                }
            }
        if (_ovPhysics)
            foreach (var w in WorldEditor.PhysicsWorlds())
            {
                var rec = w.Rec;
                for (int i = 0; i < rec.Length; i++)
                {
                    if ((rec[i].Flags & (BodyFlags.Live | BodyFlags.Heightfield)) != (BodyFlags.Live | BodyFlags.Heightfield))
                        continue;
                    if (w.GetHeightfield(new HeightfieldHandle(new BodyHandle(rec[i].Id))) is not { } hf)
                        continue;
                    dl.AddRect(W2P(hf.Origin.X, hf.Origin.Y), W2P(hf.Origin.X + hf.Size, hf.Origin.Y + hf.Size), EditorTheme.U32(EditorTheme.WithAlpha(PhysicsPanel.HeightCol, 0.9f)));
                }
                foreach (var ch in w.Characters)
                    dl.AddCircleFilled(W2P(ch.Position.X, ch.Position.Z), 2.5f, EditorTheme.U32(ch.Grounded ? PhysicsPanel.GroundedCol : PhysicsPanel.AirCol));
            }
        if (_ovPins)
        {
            bool labels = _ppm > 0.35f;
            foreach (var pin in _pins)
            {
                if (_hiddenCats.Contains(pin.Category) || !PinMatches(pin))
                    continue;
                var p = W2P(pin.X, pin.Z);
                if (p.X < _canvasMin.X - 4 || p.Y < _canvasMin.Y - 4 || p.X > _canvasMin.X + _canvasSize.X + 4 || p.Y > _canvasMin.Y + _canvasSize.Y + 4)
                    continue;
                var col = PinColor(pin);
                bool sel = ReferenceEquals(pin, _selPin);
                dl.AddCircleFilled(p, sel ? 5.5f : 3.2f, EditorTheme.U32(col));
                dl.AddCircle(p, sel ? 6.5f : 3.6f, EditorTheme.U32(new Vector4(0, 0, 0, 0.7f)));
                if (labels || sel)
                    dl.AddText(p + new Vector2(6, -7), EditorTheme.U32(EditorTheme.WithAlpha(col, 0.95f)), pin.Label);
            }
        }
        if (_ovCams)
        {
            var g = S.World.Camera;
            Cam(dl, g.Position, g.Target, EditorTheme.Selection, "game");
            if (!S.Viewport.UsingGameCamera)
                Cam(dl, S.Viewport.EditorCamera.Position, S.Viewport.EditorCamera.Target, EditorTheme.Accent, "editor");
            Vector3? pl = null;
            try
            {
                pl = P.Player;
            }
            catch { }
            if (pl is { } pp)
            {
                var q = W2P(pp.X, pp.Z);
                dl.AddCircleFilled(q, 5, EditorTheme.U32(EditorTheme.Ok));
                dl.AddText(q + new Vector2(7, -7), EditorTheme.U32(EditorTheme.Ok), "player");
            }
        }
    }

    private void Cam(ImDrawListPtr dl, Vector3 pos, Vector3 target, Vector4 col, string label)
    {
        var p = W2P(pos.X, pos.Z);
        var d = new Vector2(target.X - pos.X, target.Z - pos.Z);
        uint c = EditorTheme.U32(col);
        if (d.LengthSquared() > 1e-6f)
        {
            d = Vector2.Normalize(d);
            var side = new Vector2(-d.Y, d.X);
            dl.AddTriangleFilled(p + d * 16 + side * 7, p + d * 16 - side * 7, p, EditorTheme.U32(EditorTheme.WithAlpha(col, 0.45f)));
        }
        dl.AddCircleFilled(p, 4, c);
        dl.AddText(p + new Vector2(6, 2), c, label);
    }

    private static readonly Dictionary<string, Vector4> CatColors = new();
    private static Vector4 PinColor(WorldMapPin p)
    {
        if (p.Color != 0)
            return new Vector4(((p.Color >> 16) & 255) / 255f, ((p.Color >> 8) & 255) / 255f, (p.Color & 255) / 255f, 1f);
        if (!CatColors.TryGetValue(p.Category, out var c))
            CatColors[p.Category] = c = WorldUi.Cat(CatColors.Count + 1);
        return c;
    }

    // ═════════════════════════════════════════════════════════════════════
    //  pins
    // ═════════════════════════════════════════════════════════════════════

    private void RefreshPins()
    {
        if (ImGui.GetTime() - _pinsAt < 2 && _pinsAt >= 0)
            return;
        _pinsAt = ImGui.GetTime();
        try
        {
            _pins = P.Pins().ToList();
        }
        catch (Exception e) { _rasterNote = $"pins: {e.Message}"; _pins = new(); }
    }

    private bool PinMatches(WorldMapPin p) => _pinFilter.Length == 0 || p.Label.Contains(_pinFilter, StringComparison.OrdinalIgnoreCase) || p.Id.Contains(_pinFilter, StringComparison.OrdinalIgnoreCase) || p.Category.Contains(_pinFilter, StringComparison.OrdinalIgnoreCase);

    private WorldMapPin? PinAt(Vector2 mouse)
    {
        if (!_ovPins)
            return null;
        WorldMapPin? best = null;
        float bd = 64;
        foreach (var p in _pins)
        {
            if (_hiddenCats.Contains(p.Category) || !PinMatches(p))
                continue;
            float d = Vector2.DistanceSquared(W2P(p.X, p.Z), mouse);
            if (d < bd)
            {
                bd = d;
                best = p;
            }
        }
        return best;
    }

    private void SelectPin(WorldMapPin p)
    {
        _selPin = p;
        if (p.Target != null)
            S.InspectOrSelect(p.Target);
    }

    private void PinList()
    {
        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("##pf", $"{Icons.Search} {_pins.Count} pins", ref _pinFilter, 64);
        foreach (var g in _pins.GroupBy(p => p.Category).OrderBy(g => g.Key))
        {
            bool hidden = _hiddenCats.Contains(g.Key);
            var matches = g.Where(PinMatches).ToList();
            if (_pinFilter.Length > 0 && matches.Count == 0)
                continue;
            bool vis = !hidden;
            ImGui.PushID(g.Key);
            if (ImGui.Checkbox("##vis", ref vis))
            {
                if (vis)
                    _hiddenCats.Remove(g.Key);
                else
                    _hiddenCats.Add(g.Key);
            }
            ImGui.SameLine();
            ImGui.PushStyleColor(ImGuiCol.Text, PinColor(g.First()));
            bool open = ImGui.TreeNodeEx($"{(g.Key.Length > 0 ? g.Key : "pins")} ({matches.Count})##cat", _pinFilter.Length > 0 ? ImGuiTreeNodeFlags.DefaultOpen : ImGuiTreeNodeFlags.None);
            ImGui.PopStyleColor();
            if (open)
            {
                int n = 0;
                foreach (var p in matches)
                {
                    if (n++ > 500)
                    {
                        EditorTheme.Dim("…");
                        break;
                    }
                    if (ImGui.Selectable($"{p.Label}##{p.Id}{n}", ReferenceEquals(p, _selPin), ImGuiSelectableFlags.AllowDoubleClick))
                    {
                        SelectPin(p);
                        _center = new Vector2((float)p.X, (float)p.Z);
                        _ppm = MathF.Max(_ppm, 0.4f);
                        if (ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left))
                            Teleport(p.X, p.Z, player: ImGui.GetIO().KeyShift);
                    }
                    if (ImGui.IsItemHovered())
                        EditorTheme.TipNow($"({p.X:0.0}, {p.Z:0.0}){(p.Detail != null ? "\n" + p.Detail : "")}\ndouble-click: teleport (Shift: the player)");
                }
                ImGui.TreePop();
            }
            ImGui.PopID();
        }
    }

    // ═════════════════════════════════════════════════════════════════════
    //  teleport
    // ═════════════════════════════════════════════════════════════════════

    public JsonObject Teleport(double x, double z, bool player)
    {
        var (who, at) = S.WorldTools.Teleport(x, z, player);
        LastTeleports++;
        S.Notify(who == "player" ? $"Player → ({at.X:0}, {at.Y:0.#}, {at.Z:0})" : $"Editor camera → ({at.X:0}, {at.Y:0.#}, {at.Z:0}){(player ? " (no player to move)" : "")}");
        _center = new Vector2(at.X, at.Z);
        return new JsonObject { ["moved"] = who, ["at"] = MemberPath.ToJson(at), ["camera"] = MemberPath.ToJson(S.Viewport.ActiveCamera.Position), ["target"] = MemberPath.ToJson(S.Viewport.Target) };
    }

    // ═════════════════════════════════════════════════════════════════════
    //  HTTP
    // ═════════════════════════════════════════════════════════════════════

    private JsonObject State()
    {
        var b = P.Bounds;
        var cats = new JsonObject();
        foreach (var g in _pins.GroupBy(p => p.Category))
            cats[g.Key.Length > 0 ? g.Key : "(none)"] = g.Count();
        long sum = 0;
        double sum2 = 0;
        int n = 0;
        if (_lastPixels is { } px)
            for (int i = 0; i < px.Length; i += 4 * 97)
            {
                double l = 0.2126 * px[i] + 0.7152 * px[i + 1] + 0.0722 * px[i + 2];
                sum += (long)l;
                sum2 += l * l;
                n++;
            }
        double mean = n > 0 ? sum / (double)n : 0, std = n > 0 ? Math.Sqrt(Math.Max(0, sum2 / n - mean * mean)) : 0;
        return new JsonObject
        {
            ["providers"] = new JsonArray(_providers.Select(p => (JsonNode)p.Name).ToArray()),
            ["provider"] = P.Name,
            ["fallback"] = P is SceneMapProvider,
            ["bounds"] = new JsonArray(b.MinX, b.MinZ, b.MaxX, b.MaxZ),
            ["layers"] = new JsonArray(P.Layers.Select(l => (JsonNode)l).ToArray()),
            ["layer"] = _layer,
            ["size"] = _size,
            ["raster"] = _tex != 0,
            ["rasterKey"] = _texKey,
            ["rasterBusy"] = _job != null || _captureRequested,
            ["rasterMs"] = Math.Round(LastRasterMs, 1),
            ["rasterCached"] = LastRasterCached,
            ["rasterMean"] = Math.Round(mean, 2),
            ["rasterStddev"] = Math.Round(std, 2),
            ["note"] = _rasterNote,
            ["pins"] = _pins.Count,
            ["categories"] = cats,
            ["view"] = new JsonObject { ["x"] = _center.X, ["z"] = _center.Y, ["ppm"] = _ppm },
            ["teleports"] = LastTeleports,
            ["open"] = Open,
        };
    }

    private JsonObject Api(EditorShell s, string cmd, IDictionary<string, string> q)
    {
        double D(string k, double d) => double.TryParse(EditorApiRoutes.Q(q, k), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : d;
        switch (cmd)
        {
            case "" or "state":
                RefreshPins();
                EnsureRaster();
                return State();
            case "provider":
                if (EditorApiRoutes.I(q, "index") is int i)
                {
                    _prov = Math.Clamp(i, 0, _providers.Count - 1);
                    _layer = P.Layers.FirstOrDefault() ?? "";
                    _fitPending = true;
                    _pinsAt = -10;
                }
                RefreshPins();
                EnsureRaster();
                return State();
            case "raster":
                {
                    if (EditorApiRoutes.Q(q, "layer") is { } l)
                        _layer = l;
                    if (EditorApiRoutes.I(q, "size") is int z)
                        _size = Math.Clamp(z, 64, 4096);
                    if (EditorApiRoutes.B(q, "regen"))
                    {
                        try
                        {
                            File.Delete(Path.Combine(EditorSettings.Dir, "maps", $"{Hash(RasterKey(P, _layer, _size))}.png"));
                        }
                        catch { }
                        _texKey = null;
                        _jobKey = null;
                    }
                    EnsureRaster();
                    var st = State();
                    if (EditorApiRoutes.Q(q, "out") is { } outp && _lastPixels != null && _texKey == RasterKey(P, _layer, _size))
                    {
                        PngWriter.SavePng(Path.GetFullPath(outp), _size, _size, _lastPixels);
                        st["out"] = Path.GetFullPath(outp);
                    }
                    return st;
                }
            case "pins":
                {
                    RefreshPins();
                    var f = EditorApiRoutes.Q(q, "filter") ?? "";
                    var cat = EditorApiRoutes.Q(q, "category");
                    int limit = EditorApiRoutes.I(q, "limit") ?? 100;
                    var list = _pins.Where(p => (f.Length == 0 || p.Label.Contains(f, StringComparison.OrdinalIgnoreCase) || p.Id.Contains(f, StringComparison.OrdinalIgnoreCase)) && (cat == null || p.Category == cat)).ToList();
                    return new JsonObject
                    {
                        ["count"] = list.Count,
                        ["pins"] = new JsonArray(list.Take(limit).Select(p => (JsonNode)new JsonObject { ["id"] = p.Id, ["label"] = p.Label, ["category"] = p.Category, ["x"] = p.X, ["z"] = p.Z, ["detail"] = p.Detail }).ToArray()),
                    };
                }
            case "teleport":
                {
                    bool player = EditorApiRoutes.B(q, "player");
                    if (EditorApiRoutes.Q(q, "pin") is { } pid)
                    {
                        RefreshPins();
                        var pin = _pins.FirstOrDefault(p => p.Id == pid) ?? _pins.FirstOrDefault(p => p.Label == pid) ?? throw new ArgumentException($"no pin '{pid}'");
                        var r = Teleport(pin.X, pin.Z, player);
                        r["pin"] = pin.Id;
                        return r;
                    }
                    if (EditorApiRoutes.Q(q, "x") == null || EditorApiRoutes.Q(q, "z") == null)
                        throw new ArgumentException("teleport?x=&z= (or ?pin=)");
                    return Teleport(D("x", 0), D("z", 0), player);
                }
            case "describe":
                {
                    double x = D("x", 0), z = D("z", 0);
                    string? d = null;
                    double? h = null;
                    try
                    {
                        d = P.Describe(x, z);
                        h = P.HeightAt(x, z);
                    }
                    catch (Exception e) { d = e.Message; }
                    return new JsonObject { ["x"] = x, ["z"] = z, ["describe"] = d, ["height"] = h };
                }
            case "view":
                if (EditorApiRoutes.B(q, "fit"))
                    _fitPending = true;
                if (EditorApiRoutes.Q(q, "x") != null)
                    _center = new Vector2((float)D("x", _center.X), (float)D("z", _center.Y));
                if (EditorApiRoutes.Q(q, "ppm") != null)
                    _ppm = (float)D("ppm", _ppm);
                return State();
            case "overlay":
                {
                    var name = EditorApiRoutes.Q(q, "name") ?? throw new ArgumentException("overlay?name=&on=");
                    bool on = EditorApiRoutes.Q(q, "on") is not ("0" or "false");
                    switch (name)
                    {
                        case "pins":
                            _ovPins = on;
                            break;
                        case "stream" or "streaming":
                            _ovStream = on;
                            break;
                        case "terrain":
                            _ovTerrain = on;
                            break;
                        case "physics":
                            _ovPhysics = on;
                            break;
                        case "instancing" or "instances":
                            _ovInst = on;
                            break;
                        case "stores" or "saves":
                            _ovStores = on;
                            break;
                        case "cameras":
                            _ovCams = on;
                            break;
                        default:
                            throw new ArgumentException($"unknown map overlay '{name}'");
                    }
                    return State();
                }
            default:
                throw new ArgumentException($"unknown worldmap command '{cmd}'");
        }
    }

    private JsonObject WorldApi(EditorShell s, string cmd, IDictionary<string, string> q)
    {
        var w = S.WorldTools;
        switch (cmd)
        {
            case "" or "state":
                return new JsonObject
                {
                    ["assemblies"] = new JsonArray(w.GameAssemblies.Select(a => (JsonNode)(a.GetName().Name ?? "?")).ToArray()),
                    ["maps"] = new JsonArray(w.Maps.Select(m => (JsonNode)m.Name).ToArray()),
                    ["galleries"] = new JsonArray(w.Galleries.Select(m => (JsonNode)m.Name).ToArray()),
                    ["dataSources"] = new JsonArray(w.DataSources.Select(m => (JsonNode)m.Name).ToArray()),
                    ["debugSources"] = new JsonArray(w.DebugSources.Select(m => (JsonNode)$"{m.Category}:{m.Name}").ToArray()),
                    ["overlays"] = new JsonArray(w.Overlays.Select(o => (JsonNode)new JsonObject { ["key"] = o.Key, ["label"] = o.Label, ["on"] = o.On, ["lines"] = o.LastLines, ["ms"] = Math.Round(o.LastMs, 3) }).ToArray()),
                    ["lines"] = w.LastLineCount,
                    ["labels"] = w.LastLabelCount,
                    ["radius"] = w.Radius,
                    ["xray"] = w.XRay,
                    ["streamFromEditorCamera"] = w.StreamFromEditorCamera,
                    ["camera"] = MemberPath.ToJson(S.Viewport.ActiveCamera.Position),
                    ["editorCamera"] = !S.Viewport.UsingGameCamera,
                };
            case "overlay":
                {
                    var key = EditorApiRoutes.Q(q, "name") ?? throw new ArgumentException("overlay?name=<key>&on=0|1 (or name=all)");
                    bool on = EditorApiRoutes.Q(q, "on") is not ("0" or "false");
                    foreach (var o in w.Overlays)
                    if (key == "all" || o.Key == key)
                        o.On = on;
                    if (key != "all" && w.Overlay(key) == null)
                        throw new ArgumentException($"no overlay '{key}' ({string.Join(", ", w.Overlays.Select(o => o.Key))})");
                    return WorldApi(s, "state", q);
                }
            case "radius":
                if (EditorApiRoutes.Q(q, "m") is { } m)
                    w.Radius = float.Parse(m, System.Globalization.CultureInfo.InvariantCulture);
                return WorldApi(s, "state", q);
            case "xray":
                w.XRay = EditorApiRoutes.B(q, "on");
                return WorldApi(s, "state", q);
            case "stream":
                w.StreamFromEditorCamera = EditorApiRoutes.Q(q, "on") is not ("0" or "false");
                return WorldApi(s, "state", q);
            case "teleport":
                return Api(s, "teleport", q);
            case "panels":
                {
                    var arr = new JsonArray();
                    foreach (var (name, p, info) in S.PluginPanels)
                        arr.Add(new JsonObject { ["name"] = name, ["key"] = EditorPanelPlugins.KeyOf(name, info), ["open"] = p.Open, ["visible"] = p.Visible, ["draws"] = p.Draws, ["error"] = p.LastError });
                    return new JsonObject { ["panels"] = arr };
                }
            default:
                throw new ArgumentException($"unknown world command '{cmd}'");
        }
    }
}

/// <summary>The World Map of a game without an <see cref="IWorldMapProvider"/>: the live scene rendered from straight above over
/// what exists (a terrain's bounds, the streamers' chunks, else the drawn nodes), pins from the Game panel's lists (items with a
/// position), heights from the terrain or a physics ray.</summary>
internal sealed class SceneMapProvider(EditorShell s) : IWorldMapProvider
{
    public string Name => "Scene (top-down capture)";
    private WorldMapBounds? _bounds;
    private double _boundsAt = -10;

    public WorldMapBounds Bounds
    {
        get
        {
            if (_bounds is { } b && ImGui.GetTime() - _boundsAt < 5)
                return b;
            _boundsAt = ImGui.GetTime();
            return (_bounds = Compute()).Value;
        }
    }

    private WorldMapBounds Compute()
    {
        // a terrain: its provider's world rectangle
        foreach (var t in s.WorldTools.ComponentsOf<TerrainComponent>())
        {
            var tb = t.Data.Provider.Bounds;
            return new WorldMapBounds(tb.MinX, tb.MinZ, tb.MaxX, tb.MaxZ);
        }
        // the streamers' chunks
        double x0 = double.MaxValue, z0 = double.MaxValue, x1 = double.MinValue, z1 = double.MinValue;
        foreach (var st in WorldStreamer.All)
        foreach (var L in st.Layers)
        foreach (var sl in L.All)
        {
            x0 = Math.Min(x0, sl.Chunk.MinX);
            z0 = Math.Min(z0, sl.Chunk.MinZ);
            x1 = Math.Max(x1, sl.Chunk.MaxX);
            z1 = Math.Max(z1, sl.Chunk.MaxZ);
        }
        if (x1 > x0)
            return Square(x0, z0, x1, z1);
        // the drawn nodes (5–95 % of their positions: one huge ground plane does not decide it)
        var xs = new List<float>();
        var zs = new List<float>();
        var stack = new Stack<SimObject>();
        stack.Push(s.World.Scene.Root);
        while (stack.Count > 0 && xs.Count < 20000)
        {
            var n = stack.Pop();
            if (n.Components.Count > 0)
            {
                var p = n.WorldMatrix.Translation;
                if (float.IsFinite(p.X) && float.IsFinite(p.Z))
                {
                    xs.Add(p.X);
                    zs.Add(p.Z);
                }
            }
            foreach (var ch in n.Children)
                stack.Push(ch);
        }
        if (xs.Count > 2)
        {
            xs.Sort();
            zs.Sort();
            int lo = (int)(xs.Count * 0.02), hi = Math.Max(lo, (int)(xs.Count * 0.98) - 1);
            return Square(xs[lo] - 10, zs[lo] - 10, xs[hi] + 10, zs[hi] + 10);
        }
        var e = s.RenderCamera.Position;
        return WorldMapBounds.Around(e.X, e.Z, 256);
    }

    private static WorldMapBounds Square(double x0, double z0, double x1, double z1)
    {
        double cx = (x0 + x1) / 2, cz = (z0 + z1) / 2, h = Math.Max(16, Math.Max(x1 - x0, z1 - z0) / 2);
        return WorldMapBounds.Around(cx, cz, h);
    }

    public byte[] Raster(string layer, int size) => throw new InvalidOperationException("the scene map is captured on the main thread (Capture)");

    /// <summary>Render the scene through an orthographic camera looking straight down at <see cref="Bounds"/> (north = −Z at the top).</summary>
    public byte[] Capture(int size)
    {
        var b = Bounds;
        var cam = new Camera();
        double half = Math.Max(b.Width, b.Depth) / 2;
        var c = b.Center;
        float top = 3000f;
        foreach (var t in s.WorldTools.ComponentsOf<TerrainComponent>())
        {
            top = MathF.Max(top, t.Data.Provider.Bounds.MaxHeight + 500);
            break;
        }
        cam.Mode = ProjectionMode.OrthographicView;
        cam.OrthoLeft = (float)-half;
        cam.OrthoRight = (float)half;
        cam.OrthoBottom = (float)-half;
        cam.OrthoTop = (float)half;
        cam.Position = new Vector3(c.X, top, c.Y);
        cam.Target = new Vector3(c.X, 0, c.Y);
        cam.Up = new Vector3(0, 0, -1);
        cam.Near = 1f;
        cam.Far = top + 4000f;
        var env = s.World.Environment;
        bool fog = env.Fog.Enabled;
        env.Fog.Enabled = false;   // a map, not the weather: from 3 km up the game's fog would grey everything out
        try
        {
            return Snapshot.Render(s.World.Scene, cam, env, size, size, new SnapshotOptions { TransparentBackground = false, Supersample = 1, Output = SnapshotOutput.Display });
        }
        finally { env.Fog.Enabled = fog; }
    }

    public IEnumerable<WorldMapPin> Pins()
    {
        // the Game panel's lists: every item with a position is a pin of its list's category
        foreach (var x in s.Extensions)
        {
            IReadOnlyList<EditorList> lists;
            try
            {
                lists = EditorExtensions.Safe(x.Lists);
            }
            catch { continue; }
            foreach (var l in lists)
            {
                List<object> items;
                try
                {
                    items = l.Items().Take(2000).ToList();
                }
                catch { continue; }
                int i = 0;
                foreach (var o in items)
                {
                    if (!ObjectFocus.TryFocus(o, out var p))
                        continue;
                    yield return new WorldMapPin($"{l.Name}#{i++}", EditorExtensions.Label(l, o), p.X, p.Z, l.Name, Target: o);
                }
            }
        }
    }

    public string? Describe(double x, double z)
    {
        var h = HeightAt(x, z);
        return h is double y ? $"ground {y:0.0} m" : null;
    }

    public double? HeightAt(double x, double z)
    {
        foreach (var t in s.WorldTools.ComponentsOf<TerrainComponent>())
            return t.Data.HeightAt((float)x, (float)z);
        foreach (var w in WorldEditor.PhysicsWorlds())
            if (w.Raycast(new Vector3((float)x, 5000, (float)z), -Vector3.UnitY, 10000, out var hit, QueryFilter.Only(CollisionGroups.Terrain | CollisionGroups.Static)))
                return hit.Point.Y;
        return null;
    }
}
