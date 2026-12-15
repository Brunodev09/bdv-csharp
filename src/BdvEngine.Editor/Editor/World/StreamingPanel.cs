// [wyrdmark-editor] Streaming: every WorldStreamer and its layers (phases, budgets, timings, live tweaks, a chunk map around the
// focus), the budgeted GPU uploads, the job graph, the open ChunkStores (sizes on disk), every TerrainComponent (CDLOD tiles,
// levels, debug views) and game streaming sources — plus the viewport overlays "Stream chunks" and "Terrain tiles".
// HTTP /editor/streaming (docs/native/editor_world.md).
using System.Numerics;
using System.Text.Json.Nodes;
using BdvEngine.Streaming;
using ImGuiNET;

namespace BdvEngine.Editor;

[EditorPanel("Streaming", 60, openByDefault: false, Dock = DockArea.Bottom)]
internal sealed class StreamingPanel : FeaturePanel
{
    protected override string Title => "Streaming###bdv_streaming";
    protected override Vector2 Padding => new(6, 6);

    private readonly Dictionary<WorldStreamer, SampleRing> _frame = new();
    private readonly SampleRing _uploads = new();
    private WorldStreamer? _selStreamer;
    private StreamLayer? _selLayer;
    private bool _overlayAll = true;
    private readonly WorldOverlay _chunks, _tiles;
    private readonly Dictionary<string, (long Bytes, int Files, double At)> _storeSizes = new();
    private Task? _sizing;

    public StreamingPanel(EditorShell s) : base(s)
    {
        _chunks = s.WorldTools.AddOverlay("streaming", "Stream chunks", CollectChunks,
            "Every WorldStreamer layer's chunks around the eye, coloured by phase (grey queued, yellow preparing, orange prepared, red building, violet uploading, green ready), and the load radius of each focus");
        _tiles = s.WorldTools.AddOverlay("terrain", "Terrain tiles", CollectTiles,
            "Every TerrainComponent's CDLOD tiles around the eye, by level (in flight: yellow)");
        EditorApiRoutes.Register("streaming", Api, "(state) | set?streamer=&layer=&radius=&enabled=0|1&budget= | rescan | focus?on=0|1 (stream from the editor camera) | chunks?layer=&limit= | stores | terrain?debug=N&freeze=0|1");
    }

    protected override void Tick()
    {
        foreach (var st in WorldStreamer.All)
        {
            if (!_frame.TryGetValue(st, out var r))
                _frame[st] = r = new SampleRing();
            r.Add((float)st.FrameMs);
        }
        _uploads.Add((float)GpuUploads.LastMs);
        if (_frame.Count > WorldStreamer.All.Count)
        foreach (var k in _frame.Keys.Where(k => !WorldStreamer.All.Contains(k)).ToList())
            _frame.Remove(k);
    }

    protected override void DrawPanel()
    {
        WorldUi.OverlayToggle(S, _chunks, "Chunks overlay");
        ImGui.SameLine(0, 10);
        WorldUi.OverlayToggle(S, _tiles, "Terrain overlay");
        ImGui.SameLine(0, 10);
        WorldUi.StreamToggle(S);
        ImGui.SameLine(0, 10);
        ImGui.Checkbox("all layers", ref _overlayAll);
        EditorTheme.Tooltip("Overlay: every layer of every streamer (off: only the layer selected below)");

        var streamers = WorldStreamer.All;
        if (streamers.Count == 0)
            EditorTheme.Hint("No WorldStreamer in this game. The engine's streamer (docs/native/streaming.md) shows up here with its layers,\nbudgets and timings as soon as the game creates one. Game streamers can add an IWorldDebugSource (Category \"streaming\").");
        foreach (var st in streamers)
            DrawStreamer(st);
        if (ImGui.CollapsingHeader("GPU uploads · job graph", ImGuiTreeNodeFlags.DefaultOpen))
            DrawUploads();
        var stores = ChunkStore.OpenStores;
        if (stores.Count > 0 && ImGui.CollapsingHeader($"Chunk stores ({stores.Count})", ImGuiTreeNodeFlags.DefaultOpen))
            DrawStores(stores);
        var terrains = S.WorldTools.ComponentsOf<TerrainComponent>();
        foreach (var t in terrains)
            DrawTerrain(t);
        foreach (var src in S.WorldTools.DebugSources.Where(d => d.Category == "streaming"))
            DrawSource(src);
    }

    // ═════════════════════════════════════════════════════════════════════
    //  streamers and layers
    // ═════════════════════════════════════════════════════════════════════

    private void DrawStreamer(WorldStreamer st)
    {
        ImGui.PushID(st.Name);
        if (ImGui.CollapsingHeader($"{Icons.World} Streamer '{st.Name}' · {st.Layers.Count} layers · {st.FrameMs:0.00} ms###st", ImGuiTreeNodeFlags.DefaultOpen))
        {
            var ring = _frame.GetValueOrDefault(st) ?? new SampleRing();
            float budget = (float)st.BudgetMs;
            WorldUi.Graph("fms", ring, budget, $"main thread {st.FrameMs:0.00} ms · p95 {ring.Percentile(0.95f):0.00} · max {st.FrameMsMax:0.00} · budget {budget:0.#}");
            ImGui.SetNextItemWidth(120);
            if (ImGui.SliderFloat("budget ms", ref budget, 0.1f, 16f, "%.1f"))
                st.BudgetMs = budget;
            ImGui.SameLine(0, 12);
            EditorTheme.Dim($"{st.InFlight} preparing · over budget {st.OverBudgetFrames:N0}/{st.Frames:N0} frames · scans {st.Scans:N0} ({st.ScanMs:0.000} ms, max {st.ScanMsMax:0.00}) · foci {ActiveFoci(st)}{(S.WorldTools.FocusOf(st, out _) ? " (incl. the editor camera)" : "")}");
            ImGui.SameLine();
            if (ImGui.SmallButton("Rescan"))
                st.Rescan();
            EditorTheme.Tooltip("Recompute the wanted set now (after a teleport)");
            LayerTable(st);
            if (_selStreamer == st && _selLayer != null && st.Layers.Contains(_selLayer))
                LayerDetail(st, _selLayer);
        }
        ImGui.PopID();
    }

    private static int ActiveFoci(WorldStreamer st)
    {
        int n = 0;
        for (int i = 0; i < st.FocusCount; i++)
        if (st.Focus(i).Active)
            n++;
        return n;
    }

    private void LayerTable(WorldStreamer st)
    {
        var flags = ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerV | ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.Resizable | ImGuiTableFlags.NoSavedSettings;
        if (!ImGui.BeginTable("layers", 9, flags))
            return;
        ImGui.TableSetupColumn("on");
        ImGui.TableSetupColumn("layer");
        ImGui.TableSetupColumn("chunk · radius");
        ImGui.TableSetupColumn("shown / wanted");
        ImGui.TableSetupColumn("pipeline", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("prepare (worker)");
        ImGui.TableSetupColumn("build (main)");
        ImGui.TableSetupColumn("slots · payloads");
        ImGui.TableSetupColumn("totals");
        ImGui.TableHeadersRow();
        foreach (var L in st.Layers)
        {
            var ls = L.Stats;
            ImGui.TableNextRow();
            ImGui.TableSetColumnIndex(0);
            bool en = L.Enabled;
            if (ImGui.Checkbox($"##en{L.Id}", ref en))
                L.Enabled = en;
            EditorTheme.Tooltip("Enabled: a disabled layer keeps its chunks but starts nothing new");
            ImGui.TableSetColumnIndex(1);
            if (ImGui.Selectable($"{L.Id}##sel{L.Id}", _selLayer == L, ImGuiSelectableFlags.SpanAllColumns | ImGuiSelectableFlags.AllowOverlap))
            {
                _selStreamer = st;
                _selLayer = _selLayer == L ? null : L;
            }
            ImGui.TableSetColumnIndex(2);
            ImGui.TextUnformatted($"{L.ChunkSize:0} m · {L.Radius:0} m{(L.Lods is { Length: > 0 } lods ? $" · LOD {string.Join("/", lods.Select(x => x.ToString("0")))}" : "")}");
            ImGui.TableSetColumnIndex(3);
            ImGui.TextUnformatted($"{ls.Resident:N0} / {ls.Wanted:N0}");
            ImGui.TableSetColumnIndex(4);
            WorldUi.Stacked($"pipe{L.Id}", new (int, Vector4, string)[]
            {
                (ls.Resident, WorldUi.Ready, "ready"), (ls.Uploading, WorldUi.Uploading, "uploading"), (ls.Building, WorldUi.Building, "building"),
                (ls.Prepared, WorldUi.Prepared, "prepared"), (ls.Preparing, WorldUi.Preparing, "preparing"), (ls.Queued, WorldUi.Queued, "queued"),
                (ls.Releasing, WorldUi.Releasing, "releasing"),
            }, -1, 11);
            ImGui.TableSetColumnIndex(5);
            ImGui.TextUnformatted($"{ls.PrepareMsAvg:0.00} / {ls.PrepareMsMax:0.0} ms");
            ImGui.TableSetColumnIndex(6);
            ImGui.TextUnformatted($"{ls.BuildMsAvg:0.000} / {ls.BuildMsMax:0.00} ms");
            ImGui.TableSetColumnIndex(7);
            ImGui.TextUnformatted($"{L.LiveChunks:N0} (peak {L.PeakLiveChunks:N0}){PayloadsOf(L)}");
            ImGui.TableSetColumnIndex(8);
            ImGui.TextUnformatted($"{ls.Builds:N0} built · {ls.Releases:N0} rel · {ls.Cancelled:N0} cancel");
            if (ls.Faults > 0)
            {
                ImGui.SameLine();
                EditorTheme.Colored(EditorTheme.Err, $"{ls.Faults} faults");
            }
            if (ImGui.IsItemHovered())
                EditorTheme.TipNow(ls.ToString());
        }
        ImGui.EndTable();
    }

    private static string PayloadsOf(StreamLayer L)
    {
        var p = L.GetType().GetProperty("PayloadsCreated");
        return p?.GetValue(L) is int n ? $" · {n:N0} payloads" : "";
    }

    private void LayerDetail(WorldStreamer st, StreamLayer L)
    {
        ImGui.Indent(8);
        ImGui.SeparatorText($"{L.Id}");
        ImGui.BeginGroup();
        ImGui.SetNextItemWidth(140);
        float r = L.Radius;
        if (ImGui.DragFloat("radius m", ref r, 2f, L.ChunkSize, 20000f, "%.0f"))
        {
            L.Radius = r;
            st.Rescan();
        }
        ImGui.SetNextItemWidth(140);
        float h = L.Hysteresis;
        if (ImGui.SliderFloat("hysteresis", ref h, 0f, 1f, "%.2f"))
            L.Hysteresis = h;
        ImGui.SetNextItemWidth(140);
        float pf = L.Prefetch;
        if (ImGui.SliderFloat("prefetch s", ref pf, 0f, 5f, "%.1f"))
            L.Prefetch = pf;
        ImGui.SetNextItemWidth(140);
        float vw = L.ViewWeight;
        if (ImGui.SliderFloat("view weight", ref vw, 0f, 4f, "%.1f"))
            L.ViewWeight = vw;
        ImGui.SetNextItemWidth(140);
        int mif = L.MaxInFlight;
        if (ImGui.DragInt("max in flight", ref mif, 0.2f, 0, 256))
            L.MaxInFlight = mif;
        if (ImGui.Button("Invalidate around the eye"))
        {
            var e = S.RenderCamera.Position;
            st.Invalidate(L.Id, e.X - L.Radius, e.Z - L.Radius, e.X + L.Radius, e.Z + L.Radius);
        }
        EditorTheme.Tooltip("Re-prepare every chunk within the radius (as a terrain edit would): replacements swap in without holes");
        WorldUi.Legend(WorldUi.Queued, "queued");
        WorldUi.Legend(WorldUi.Preparing, "preparing");
        WorldUi.Legend(WorldUi.Prepared, "prepared");
        WorldUi.Legend(WorldUi.Building, "building");
        WorldUi.Legend(WorldUi.Uploading, "uploading");
        WorldUi.Legend(WorldUi.Ready, "ready (darker/bluer = coarser LOD)");
        ImGui.EndGroup();
        ImGui.SameLine(0, 16);
        ChunkMap(st, L);
        ImGui.Unindent(8);
    }

    /// <summary>A top-down map of the layer's chunks around focus 0 (or the eye): colour = phase, the radius ring, the foci.</summary>
    private void ChunkMap(WorldStreamer st, StreamLayer L)
    {
        float size = Math.Clamp(ImGui.GetContentRegionAvail().X, 160, 300);
        var p0 = ImGui.GetCursorScreenPos();
        ImGui.InvisibleButton("chunkmap", new Vector2(size, size));
        var dl = ImGui.GetWindowDrawList();
        dl.AddRectFilled(p0, p0 + new Vector2(size), EditorTheme.U32(new Vector4(0.08f, 0.09f, 0.11f, 1)), 3);
        Vector3 c = st.FocusCount > 0 && st.Focus(0).Active ? st.Focus(0).Position : S.RenderCamera.Position;
        float span = (L.Radius * (1 + L.Hysteresis) + L.ChunkSize) * 2.1f, k = size / span;
        Vector2 ToPx(float x, float z) => p0 + new Vector2((x - c.X) * k + size / 2, (z - c.Z) * k + size / 2);
        dl.PushClipRect(p0, p0 + new Vector2(size), true);
        ChunkSlot? hover = null;
        var mouse = ImGui.GetIO().MousePos;
        foreach (var s in L.All)
        {
            var ch = s.Chunk;
            var a = ToPx(ch.MinX, ch.MinZ);
            var b = ToPx(ch.MaxX, ch.MaxZ);
            var col = s.Phase == ChunkPhase.Ready ? WorldUi.LodTint(WorldUi.Ready, ch.Lod) : WorldUi.PhaseColor(s.Phase, s.Faulted);
            dl.AddRectFilled(a + new Vector2(0.5f), b - new Vector2(0.5f), EditorTheme.U32(EditorTheme.WithAlpha(col, 0.75f)));
            if (ImGui.IsItemHovered() && mouse.X >= a.X && mouse.Y >= a.Y && mouse.X < b.X && mouse.Y < b.Y)
                hover = s;
        }
        for (int i = 0; i < st.FocusCount; i++)
        {
            var f = st.Focus(i);
            if (!f.Active)
                continue;
            var fp = ToPx(f.Position.X, f.Position.Z);
            dl.AddCircle(fp, L.Radius * k, EditorTheme.U32(EditorTheme.WithAlpha(EditorTheme.Accent, 0.8f)), 64, 1.2f);
            dl.AddCircleFilled(fp, 3.5f, EditorTheme.U32(i == 0 ? EditorTheme.Selection : EditorTheme.Accent));
            if (f.Forward.LengthSquared() > 1e-4f)
                dl.AddLine(fp, fp + Vector2.Normalize(new Vector2(f.Forward.X, f.Forward.Z)) * 14, EditorTheme.U32(EditorTheme.Selection), 1.5f);
        }
        dl.PopClipRect();
        if (hover != null)
            EditorTheme.TipNow($"{L.Id} chunk ({hover.Chunk.X}, {hover.Chunk.Z}) · {hover.Chunk.Size:0} m · LOD {hover.Chunk.Lod} · v{hover.Chunk.Version}\n{WorldUi.PhaseName(hover.Phase)}{(hover.Faulted ? " · FAULTED" : "")}\nprepare {hover.PrepareMs:0.00} ms{(hover.BuildSlices > 0 ? $" · {hover.BuildSlices} build slices" : "")}");
        else if (ImGui.IsItemHovered())
            EditorTheme.TipNow("Chunks of this layer around focus 0 (the orange dot; blue: other foci). Click: teleport the editor camera there");
        if (ImGui.IsItemClicked())
        {
            var m = (mouse - p0 - new Vector2(size / 2)) / k;
            S.WorldTools.Teleport(c.X + m.X, c.Z + m.Y, player: false);
        }
    }

    // ═════════════════════════════════════════════════════════════════════
    //  uploads, jobs, stores, terrain
    // ═════════════════════════════════════════════════════════════════════

    private void DrawUploads()
    {
        WorldUi.Graph("up", _uploads, (float)GpuUploads.BudgetMs, $"uploads {GpuUploads.LastMs:0.00} ms · {GpuUploads.LastItems} items · budget {GpuUploads.BudgetMs:0.#} ms", 36);
        if (!ObjectInspector.BeginProps("upl"))
            return;
        ObjectInspector.InfoRow("Queued", $"{GpuUploads.Queued:N0} ({WorldUi.Bytes(GpuUploads.QueuedBytes)})");
        ObjectInspector.InfoRow("Uploaded", $"{WorldUi.Bytes(GpuUploads.TotalBytes)} in {GpuUploads.TotalItems:N0} items · max {GpuUploads.MaxMs:0.00} ms · over budget {GpuUploads.OverBudgetFrames:N0} frames");
        ObjectInspector.InfoRow("Budget", $"{GpuUploads.BudgetMs:0.#} ms · {WorldUi.Bytes(GpuUploads.BudgetBytes)} per frame");
        ObjectInspector.InfoRow("Job graph", $"{Jobs.Pending:N0} pending · {Jobs.Scheduled:N0} scheduled · {Jobs.GraphWorkers} workers · {Jobs.Faults} faults");
        ObjectInspector.EndProps();
    }

    private void DrawStores(IReadOnlyList<ChunkStore> stores)
    {
        if (_sizing is not { IsCompleted: false } && stores.Any(st => !_storeSizes.TryGetValue(st.DirectoryPath, out var z) || ImGui.GetTime() - z.At > 5))
        {
            var dirs = stores.Select(st => st.DirectoryPath).ToList();
            double now = ImGui.GetTime();
            _sizing = Task.Run(() =>
            {
                foreach (var d in dirs)
                {
                    long b = 0;
                    int n = 0;
                    try
                    {
                        foreach (var f in Directory.EnumerateFiles(d))
                        {
                            b += new FileInfo(f).Length;
                            n++;
                        }
                    }
                    catch { }
                    lock (_storeSizes)
                        _storeSizes[d] = (b, n, now);
                }
            });
        }
        foreach (var st in stores)
        {
            ImGui.PushID(st.DirectoryPath);
            (long Bytes, int Files, double At) size;
            lock (_storeSizes)
                size = _storeSizes.GetValueOrDefault(st.DirectoryPath);
            if (ObjectInspector.BeginProps("store"))
            {
                ObjectInspector.InfoRow("Folder", st.DirectoryPath, tip: "Click to copy");
                if (ImGui.IsItemClicked())
                    ImGui.SetClipboardText(st.DirectoryPath);
                var chunks = st.Chunks();
                ObjectInspector.InfoRow("Layout", $"schema {st.Schema} (stored {st.StoredSchema}) · seed {st.Seed} · {st.ChunkSize:0} m chunks · {st.RegionChunks}² per region");
                ObjectInspector.InfoRow("Stored", $"{chunks.Count:N0} chunks · {st.Sections.Count()} sections ({string.Join(", ", st.Sections.Select(x => $"{x.Name} v{x.Version}"))})");
                ObjectInspector.InfoRow("On disk", size.Files > 0 ? $"{WorldUi.Bytes(size.Bytes)} in {size.Files} files" : "…");
                ObjectInspector.InfoRow("Dirty", $"{st.DirtyRegions} regions · {st.Saves} saves{(st.LastSave is { } ls ? $" · last: {(ls.IsDone ? ls.Ok ? $"{ls.ChunksWritten} chunks, {WorldUi.Bytes(ls.BytesWritten)}, snapshot {ls.SnapshotMs:0.00} ms + write {ls.WriteMs:0} ms" : "failed: " + ls.Error?.Message : "writing…")}" : "")}");
                if (st.Corrupt.Count > 0 || st.Migrated > 0)
                    ObjectInspector.InfoRow("Health", $"{st.Corrupt.Count} corrupt · {st.Migrated} migrated", st.Corrupt.Count > 0 ? EditorTheme.Err : null, string.Join("\n", st.Corrupt.Take(20)));
                ObjectInspector.EndProps();
            }
            if (ImGui.SmallButton("Save now"))
                st.SaveAsync();
            ImGui.PopID();
        }
    }

    private void DrawTerrain(TerrainComponent t)
    {
        ImGui.PushID(t.GetHashCode());
        var s = t.Stats;
        if (ImGui.CollapsingHeader($"Terrain '{t.Owner?.Name ?? "terrain"}' · {s.Resident:N0} tiles · {s.MainInstances} instances###terrain", ImGuiTreeNodeFlags.DefaultOpen))
        {
            if (ObjectInspector.BeginProps("ts"))
            {
                ObjectInspector.InfoRow("Draw", $"{s.MainInstances} quadrants ({s.MainTriangles / 1000.0:0}k tris) + shadow {s.ShadowInstances} ({s.ShadowTriangles / 1000.0:0}k)");
                ObjectInspector.InfoRow("Tiles", $"{s.Resident:N0} resident / {t.Capacity:N0} · {s.Pending} in flight · {s.Generated:N0} generated · {s.Evicted:N0} evicted · {s.TileMs:0.00} ms each (worker) · {s.PaintPages} paint pages");
                ObjectInspector.InfoRow("Main thread", $"select {s.SelectMs:0.000} ms · upload {s.UploadMs:0.000} ms ({s.Uploaded}) · edits {s.EditMs:0.000} ms");
                ObjectInspector.InfoRow("Levels", string.Join("  ", Enumerable.Range(0, t.Levels).Select(l => $"L{l} {s.PerLevel[l]}")), tip: $"Quadrants drawn per level; level 0 = {t.LeafSize} m nodes, 1 m vertices");
                ObjectInspector.InfoRow("Camera", t.Camera == null ? "the game's" : ReferenceEquals(t.Camera, S.Viewport.EditorCamera) ? "the editor camera (stream from editor camera)" : "its own");
                ObjectInspector.EndProps();
            }
            int dv = t.DebugView;
            ImGui.SetNextItemWidth(170);
            if (ImGui.Combo("debug view", ref dv, "off\0level\0morph\0normals\0masks\0paint\0slope\0"))
                t.DebugView = dv;
            ImGui.SameLine();
            bool fr = t.FreezeLod;
            if (ImGui.Checkbox("freeze LOD", ref fr))
                t.FreezeLod = fr;
            ImGui.SameLine();
            bool cull = t.Cull;
            if (ImGui.Checkbox("cull", ref cull))
                t.Cull = cull;
            ImGui.SameLine();
            ImGui.SetNextItemWidth(110);
            float lr = t.LodRatio;
            if (ImGui.SliderFloat("LOD ratio", ref lr, 1.5f, 8f, "%.1f"))
                t.LodRatio = lr;
        }
        ImGui.PopID();
    }

    private void DrawSource(IWorldDebugSource src)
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

    // ═════════════════════════════════════════════════════════════════════
    //  overlays
    // ═════════════════════════════════════════════════════════════════════

    private void CollectChunks(EditorDebugLines lines, Vector3 eye, float radius)
    {
        var ground = S.WorldTools.Ground;
        foreach (var st in WorldStreamer.All)
        {
            for (int li = 0; li < st.Layers.Count; li++)
            {
                var L = st.Layers[li];
                if (!_overlayAll && _selLayer != null && _selLayer != L)
                    continue;
                float inset = MathF.Min(L.ChunkSize * 0.04f, 0.4f + li * 0.5f), lift = 0.35f + li * 0.3f;
                int seg = L.ChunkSize <= 32 ? 2 : L.ChunkSize <= 128 ? 4 : 8;
                foreach (var s in L.All)
                {
                    var c = s.Chunk;
                    float dx = MathF.Max(0, MathF.Max(c.MinX - eye.X, eye.X - c.MaxX)), dz = MathF.Max(0, MathF.Max(c.MinZ - eye.Z, eye.Z - c.MaxZ));
                    if (dx * dx + dz * dz > radius * radius)
                        continue;
                    var col = s.Phase == ChunkPhase.Ready ? WorldUi.LodTint(WorldUi.Ready, c.Lod) : WorldUi.PhaseColor(s.Phase, s.Faulted);
                    lines.RectXZ(c.MinX + inset, c.MinZ + inset, c.MaxX - inset, c.MaxZ - inset, ground, col, seg, lift);
                    if (dx * dx + dz * dz < 1 && (_selLayer == L || _overlayAll && li == 0))
                    {
                        var ctr = c.Center;
                        lines.Label(new Vector3(ctr.X, ground(ctr.X, ctr.Y) + 2f + li, ctr.Y), $"{L.Id} ({c.X},{c.Z}) lod {c.Lod}", col);
                    }
                }
                if (!_overlayAll && _selLayer != L)
                    continue;
                for (int i = 0; i < st.FocusCount; i++)
                {
                    var f = st.Focus(i);
                    if (!f.Active)
                        continue;
                    if (L.Radius < radius * 1.5f)
                        lines.Ring(f.Position.X, f.Position.Z, L.Radius, ground, EditorTheme.WithAlpha(EditorTheme.Accent, 0.8f), 96, lift + 0.2f);
                }
            }
        }
    }

    private void CollectTiles(EditorDebugLines lines, Vector3 eye, float radius)
    {
        var ground = S.WorldTools.Ground;
        float r = radius * 4;
        foreach (var t in S.WorldTools.ComponentsOf<TerrainComponent>())
        {
            var tc = t;
            t.VisitTiles((level, ix, iz, resident, state, minY, maxY) =>
            {
                int size = tc.NodeSize(level);
                float x0 = ix * size, z0 = iz * size, x1 = x0 + size, z1 = z0 + size;
                float dx = MathF.Max(0, MathF.Max(x0 - eye.X, eye.X - x1)), dz = MathF.Max(0, MathF.Max(z0 - eye.Z, eye.Z - z1));
                if (dx * dx + dz * dz > r * r)
                    return;
                if (!resident && state == 0)
                    return;
                var col = EditorTheme.WithAlpha(state is 1 or 2 or 3 ? WorldUi.Preparing : WorldUi.Cat(level), 0.85f);
                float lift = 0.6f + level * 0.6f;
                // small tiles drape over the ground; big (far) ones are drawn flat at their highest sample
                if (size <= 64)
                    lines.RectXZ(x0, z0, x1, z1, ground, col, Math.Max(2, size / 16), lift);
                else if (maxY > minY - 1)
                    lines.RectXZ(x0, z0, x1, z1, maxY + lift, col);
            });
        }
    }

    // ═════════════════════════════════════════════════════════════════════
    //  HTTP
    // ═════════════════════════════════════════════════════════════════════

    private JsonObject Api(EditorShell s, string cmd, IDictionary<string, string> q)
    {
        switch (cmd)
        {
            case "" or "state":
                return State();
            case "set":
                {
                    var st = FindStreamer(EditorApiRoutes.Q(q, "streamer"));
                    if (EditorApiRoutes.Q(q, "budget") is { } b)
                        st.BudgetMs = double.Parse(b, System.Globalization.CultureInfo.InvariantCulture);
                    if (EditorApiRoutes.Q(q, "layer") is { } lid)
                    {
                        var L = st.Layer(lid) ?? throw new ArgumentException($"no layer '{lid}' in '{st.Name}'");
                        if (EditorApiRoutes.Q(q, "radius") is { } r)
                        {
                            L.Radius = float.Parse(r, System.Globalization.CultureInfo.InvariantCulture);
                            st.Rescan();
                        }
                        if (EditorApiRoutes.Q(q, "enabled") is { } e)
                            L.Enabled = e is "1" or "true";
                    }
                    return State();
                }
            case "rescan":
                foreach (var st in WorldStreamer.All)
                    st.Rescan();
                return State();
            case "focus":
                if (EditorApiRoutes.Q(q, "on") is { } on)
                    S.WorldTools.StreamFromEditorCamera = on is "1" or "true";
                return new JsonObject { ["streamFromEditorCamera"] = S.WorldTools.StreamFromEditorCamera, ["editorCamera"] = !S.Viewport.UsingGameCamera };
            case "chunks":
                {
                    var lid = EditorApiRoutes.Q(q, "layer");
                    int limit = EditorApiRoutes.I(q, "limit") ?? 2000;
                    var arr = new JsonArray();
                    foreach (var st in WorldStreamer.All)
                        foreach (var L in st.Layers)
                        {
                            if (lid != null && L.Id != lid)
                                continue;
                            foreach (var sl in L.All)
                            {
                                if (arr.Count >= limit)
                                    break;
                                arr.Add(new JsonObject { ["streamer"] = st.Name, ["layer"] = L.Id, ["x"] = sl.Chunk.X, ["z"] = sl.Chunk.Z, ["size"] = sl.Chunk.Size, ["lod"] = sl.Chunk.Lod, ["phase"] = sl.Phase.ToString().ToLowerInvariant(), ["faulted"] = sl.Faulted });
                            }
                        }
                    return new JsonObject { ["count"] = arr.Count, ["chunks"] = arr };
                }
            case "stores":
                {
                    var arr = new JsonArray();
                    foreach (var st in ChunkStore.OpenStores)
                    {
                        long bytes = 0;
                        int files = 0;
                        try
                        {
                            foreach (var f in Directory.EnumerateFiles(st.DirectoryPath))
                            {
                                bytes += new FileInfo(f).Length;
                                files++;
                            }
                        }
                        catch { }
                        arr.Add(new JsonObject
                        {
                            ["dir"] = st.DirectoryPath,
                            ["schema"] = st.Schema,
                            ["seed"] = st.Seed,
                            ["chunkSize"] = st.ChunkSize,
                            ["chunks"] = st.Chunks().Count,
                            ["sections"] = new JsonArray(st.Sections.Select(x => (JsonNode)$"{x.Name} v{x.Version}").ToArray()),
                            ["dirtyRegions"] = st.DirtyRegions,
                            ["saves"] = st.Saves,
                            ["bytesOnDisk"] = bytes,
                            ["files"] = files,
                            ["corrupt"] = st.Corrupt.Count,
                        });
                    }
                    return new JsonObject { ["stores"] = arr };
                }
            case "terrain":
                {
                    var arr = new JsonArray();
                    foreach (var t in S.WorldTools.ComponentsOf<TerrainComponent>())
                    {
                        if (EditorApiRoutes.I(q, "debug") is int dv)
                            t.DebugView = dv;
                        if (EditorApiRoutes.Q(q, "freeze") is { } fz)
                            t.FreezeLod = fz is "1" or "true";
                        var s2 = t.Stats;
                        arr.Add(new JsonObject
                        {
                            ["node"] = t.Owner?.Name,
                            ["resident"] = s2.Resident,
                            ["pending"] = s2.Pending,
                            ["mainInstances"] = s2.MainInstances,
                            ["shadowInstances"] = s2.ShadowInstances,
                            ["mainTriangles"] = s2.MainTriangles,
                            ["selectMs"] = Math.Round(s2.SelectMs, 4),
                            ["uploadMs"] = Math.Round(s2.UploadMs, 4),
                            ["levels"] = t.Levels,
                            ["perLevel"] = new JsonArray(Enumerable.Range(0, t.Levels).Select(l => (JsonNode)s2.PerLevel[l]).ToArray()),
                            ["debugView"] = t.DebugView,
                            ["freezeLod"] = t.FreezeLod,
                            ["editorCamera"] = ReferenceEquals(t.Camera, S.Viewport.EditorCamera),
                        });
                    }
                    return new JsonObject { ["terrains"] = arr };
                }
            default:
                throw new ArgumentException($"unknown streaming command '{cmd}'");
        }
    }

    private static WorldStreamer FindStreamer(string? name)
        => (name == null ? WorldStreamer.All.FirstOrDefault() : WorldStreamer.All.FirstOrDefault(s => s.Name == name)) ?? throw new ArgumentException(name == null ? "no WorldStreamer" : $"no streamer '{name}'");

    private JsonObject State()
    {
        var arr = new JsonArray();
        foreach (var st in WorldStreamer.All)
        {
            var layers = new JsonArray();
            foreach (var L in st.Layers)
            {
                var ls = L.Stats;
                layers.Add(new JsonObject
                {
                    ["id"] = L.Id,
                    ["enabled"] = L.Enabled,
                    ["chunkSize"] = L.ChunkSize,
                    ["radius"] = L.Radius,
                    ["wanted"] = ls.Wanted,
                    ["resident"] = ls.Resident,
                    ["queued"] = ls.Queued,
                    ["preparing"] = ls.Preparing,
                    ["prepared"] = ls.Prepared,
                    ["building"] = ls.Building,
                    ["uploading"] = ls.Uploading,
                    ["builds"] = ls.Builds,
                    ["releases"] = ls.Releases,
                    ["cancelled"] = ls.Cancelled,
                    ["faults"] = ls.Faults,
                    ["prepareMsAvg"] = Math.Round(ls.PrepareMsAvg, 3),
                    ["buildMsAvg"] = Math.Round(ls.BuildMsAvg, 4),
                    ["liveChunks"] = L.LiveChunks,
                    ["peakLiveChunks"] = L.PeakLiveChunks,
                });
            }
            var ring = _frame.GetValueOrDefault(st);
            arr.Add(new JsonObject
            {
                ["name"] = st.Name,
                ["budgetMs"] = st.BudgetMs,
                ["frameMs"] = Math.Round(st.FrameMs, 3),
                ["frameMsMax"] = Math.Round(st.FrameMsMax, 3),
                ["frameMsP95"] = ring != null ? Math.Round(ring.Percentile(0.95f), 3) : null,
                ["inFlight"] = st.InFlight,
                ["overBudgetFrames"] = st.OverBudgetFrames,
                ["frames"] = st.Frames,
                ["foci"] = ActiveFoci(st),
                ["editorFocus"] = S.WorldTools.FocusOf(st, out _),
                ["layers"] = layers,
            });
        }
        return new JsonObject
        {
            ["streamers"] = arr,
            ["uploads"] = new JsonObject { ["queued"] = GpuUploads.Queued, ["queuedBytes"] = GpuUploads.QueuedBytes, ["lastMs"] = Math.Round(GpuUploads.LastMs, 3), ["totalBytes"] = GpuUploads.TotalBytes, ["budgetMs"] = GpuUploads.BudgetMs },
            ["jobs"] = new JsonObject { ["pending"] = Jobs.Pending, ["scheduled"] = Jobs.Scheduled, ["workers"] = Jobs.GraphWorkers, ["faults"] = Jobs.Faults },
            ["stores"] = ChunkStore.OpenStores.Count,
            ["terrains"] = S.WorldTools.ComponentsOf<TerrainComponent>().Count,
            ["streamFromEditorCamera"] = S.WorldTools.StreamFromEditorCamera,
            ["overlay"] = new JsonObject { ["chunks"] = _chunks.On, ["chunkLines"] = _chunks.LastLines, ["tiles"] = _tiles.On, ["tileLines"] = _tiles.LastLines },
        };
    }
}
