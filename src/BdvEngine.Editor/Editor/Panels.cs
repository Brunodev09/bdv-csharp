using System.Numerics;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using ImGuiNET;

namespace BdvEngine.Editor;

/// <summary>Project files as a tree: .cs opens in the Source panel, scenes/prefabs/models can be instanced.</summary>
internal sealed class FilesPanel : Panel
{
    protected override string Title => DockLayout.Files;
    private readonly Dictionary<string, (string[] Dirs, string[] Files, double Age)> _cache = new();
    private string _filter = "";
    private List<string>? _matches;
    private string _appliedFilter = "";

    public FilesPanel(EditorShell s) : base(s) { }

    protected override void DrawContent()
    {
        ImGui.SetNextItemWidth(-30);
        ImGui.InputTextWithHint("##ffilter", $"{Icons.Search} find file", ref _filter, 200);
        ImGui.SameLine();
        if (EditorTheme.IconButton(Icons.Reload, "Refresh"))
        {
            _cache.Clear();
            _matches = null;
            _appliedFilter = "";
        }
        ImGui.BeginChild("files", Vector2.Zero);
        if (_filter.Length > 0)
        {
            if (_matches == null || _appliedFilter != _filter)
            {
                _appliedFilter = _filter;
                _matches = SourceIndex.EnumerateCode(S.ProjectRoot).Concat(S.Model.Resources(S.ProjectRoot).Select(r => r.Path)).Distinct()
                    .Where(f => Path.GetFileName(f).Contains(_filter, StringComparison.OrdinalIgnoreCase)).Take(400).ToList();
            }
            foreach (var f in _matches)
                FileRow(f, CreationSites.Relative(f, S.ProjectRoot));
        }
        else
            Dir(S.ProjectRoot, 0);
        ImGui.EndChild();
    }

    private (string[] Dirs, string[] Files) List(string dir)
    {
        if (_cache.TryGetValue(dir, out var c) && ImGui.GetTime() - c.Age < 5)
            return (c.Dirs, c.Files);
        string[] dirs = Array.Empty<string>(), files = Array.Empty<string>();
        try
        {
            dirs = Directory.GetDirectories(dir).Where(d => { var n = Path.GetFileName(d); return !n.StartsWith('.') && n is not ("bin" or "obj"); }).OrderBy(d => d).ToArray();
            files = Directory.GetFiles(dir).Where(f => !Path.GetFileName(f).StartsWith('.')).OrderBy(f => f).ToArray();
        }
        catch { }
        _cache[dir] = (dirs, files, ImGui.GetTime());
        return (dirs, files);
    }

    private void Dir(string dir, int depth)
    {
        var (dirs, files) = List(dir);
        foreach (var d in dirs)
        {
            var name = Path.GetFileName(d);
            bool open = ImGui.TreeNodeEx($"{name}##{d}", ImGuiTreeNodeFlags.SpanFullWidth | (depth == 0 && name is "Game" or "Kernel" ? ImGuiTreeNodeFlags.None : ImGuiTreeNodeFlags.None));
            if (open)
            {
                Dir(d, depth + 1);
                ImGui.TreePop();
            }
        }
        foreach (var f in files.Take(2000))
            FileRow(f, Path.GetFileName(f));
    }

    private void FileRow(string f, string label)
    {
        // code: C# and TypeScript scripts (a .d.ts is typings: shown like code too)
        var kind = f.EndsWith(".cs", StringComparison.Ordinal) || f.EndsWith(".ts", StringComparison.Ordinal) ? "cs" : ReflectionEditorModel.KindOf(f);
        var col = kind switch
        {
            "cs" => EditorTheme.SynType,
            "scene" or "prefab" => EditorTheme.Link,
            "model" => EditorTheme.Warn,
            "texture" => EditorTheme.SynNumber,
            null => EditorTheme.TextDim,
            _ => EditorTheme.Text
        };
        ImGui.PushStyleColor(ImGuiCol.Text, col);
        bool sel = S.Source.File == f;
        bool editing = kind == "scene" && S.Model.ScenePath(S.World) is { } sp && ProjectPaths.ToFilePath(sp) == f;
        if (ImGui.Selectable($"{(kind == "cs" ? Icons.Script : kind is "scene" or "prefab" ? Icons.Scene : kind == "model" ? Icons.Mesh : Icons.File)} {label}{(editing ? "  (editing)" : "")}##{f}", sel || editing, ImGuiSelectableFlags.AllowDoubleClick))
        {
            if (ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left))
            {
                if (kind == "scene" && S.Model.IsStandard)
                    S.OpenScene(f);
                else
                    S.OpenInEditor(f, 1, 1);
            }
            else if (kind is "cs" or "scene" or "prefab" or "material" or "resource" or "data" or "style" or "ui")
                S.Source.Show(f, 1);
        }
        ImGui.PopStyleColor();
        if (kind is "scene" or "prefab" or "model" or "material" or "resource" or "texture" or "audio" or "environment")
            EditorDragDrop.FileSource(f, label);
        if (kind is "scene" or "prefab" or "model")
            EditorTheme.Tooltip(kind == "scene" && S.Model.IsStandard
            ? "Drag into the viewport to instance it at the ground point, or onto a node in the Scene tree. Double-click to edit it."
            : "Drag into the viewport to instance it at the ground point");
        if (ImGui.BeginPopupContextItem($"fctx{f}"))
        {
            if (kind == "scene" && S.Model.IsStandard && ImGui.MenuItem("Open scene (edit)"))
                S.OpenScene(f);
            if (kind is "resource" or "material" or "environment" && global::BdvEngine.Project.IsLoaded && ImGui.MenuItem("Inspect (edit values)"))
            {
                try
                {
                    S.InspectObject(global::BdvEngine.Resources.Load(ProjectPaths.Canonical(f)));
                    S.Inspector.Focus();
                }
                catch (Exception e) { S.Notify($"Can't load {Path.GetFileName(f)}: {e.Message}", EditorTheme.Err); }
            }
            if (kind is "scene" or "prefab" or "model" && ImGui.MenuItem("Instance into the scene"))
                S.InstanceAt(f, S.Selected ?? S.Model.EditedSceneRoot(S.World) ?? S.World.Scene.Root);
            if (ImGui.MenuItem("Show"))
                S.Source.Show(f, 1);
            if (ImGui.MenuItem("Open in code editor"))
                S.OpenInEditor(f, 1, 1);
            if (ImGui.MenuItem("Copy path"))
                ImGui.SetClipboardText(f);
            if (global::BdvEngine.Project.IsLoaded && ImGui.MenuItem("Copy res:// path"))
                ImGui.SetClipboardText(ProjectPaths.Canonical(f));
            ImGui.EndPopup();
        }
    }

    /// <summary>The file being dragged (from this panel or any other that uses <see cref="EditorDragDrop"/>).</summary>
    public string? DraggedPath => EditorDragDrop.FilePath;
    public const string DragPayload = EditorDragDrop.File;
}

/// <summary>Shared drag-and-drop payloads: a file (Files / asset browser → viewport, inspector resource fields, scene
/// tree) and a node (Scene tree → inspector node fields). The payload carries nothing; the path/node is here.</summary>
public static class EditorDragDrop
{
    public const string File = "BDV_FILE", Node = "BDV_NODE";
    /// <summary>The file being dragged (absolute path), set by <see cref="FileSource"/>.</summary>
    public static string? FilePath
    {
        get; private set;
    }

    /// <summary>Call right after the item that can be dragged.</summary>
    public static void FileSource(string path, string label)
    {
        if (!ImGui.BeginDragDropSource())
            return;
        FilePath = path;
        ImGui.SetDragDropPayload(File, IntPtr.Zero, 0);
        ImGui.TextUnformatted($"{Icons.File} {label}");
        EditorTheme.Dim("drop in the viewport / on a node / on a field");
        ImGui.EndDragDropSource();
    }
}

/// <summary>Frame timings, the editor's own cost, the game's draw calls, node counts and creation-site overhead.</summary>
internal sealed class StatsPanel : Panel
{
    protected override string Title => DockLayout.Stats;
    private readonly float[] _frame = new float[240], _game = new float[240];
    private int _head;
    private double _fpsAcc; private int _fpsFrames;
    public int Fps
    {
        get; private set;
    }

    public StatsPanel(EditorShell s) : base(s) { }

    public void Sample()
    {
        _frame[_head] = (float)S.LastFrameMs;
        _game[_head] = (float)(S.UpdateMs + S.Viewport.GameRenderMs);
        _head = (_head + 1) % _frame.Length;
        _fpsAcc += ImGui.GetIO().DeltaTime;
        _fpsFrames++;
        if (_fpsAcc >= 1)
        {
            Fps = _fpsFrames;
            _fpsFrames = 0;
            _fpsAcc -= 1;
        }
    }

    protected override void DrawContent()
    {
        ImGui.PlotLines("##ft", ref _frame[0], _frame.Length, _head, $"frame {S.LastFrameMs:0.0} ms  ({Fps} fps)", 0, 50, new Vector2(-1, 60));
        if (ObjectInspector.BeginProps("stats"))
        {
            ObjectInspector.InfoRow("Game update", $"{S.UpdateMs:0.00} ms ({(S.Playing ? "playing" : "paused")}, ×{S.TimeScale:0.##})");
            ObjectInspector.InfoRow("Game render", $"{S.Viewport.GameRenderMs:0.00} ms, {S.Engine.EditorGameDrawCalls:N0} draw calls");
            ObjectInspector.InfoRow("Editor UI", $"{S.UiBuildMs:0.00} ms", tip: "Building the editor's panels this frame (ImGui), excluding its GPU draw");
            if (S.Host != null)
                ObjectInspector.InfoRow("Present", $"{S.Host.PresentMs:0.00} ms", tip: "The editor host copying the frame to its window");
            ObjectInspector.InfoRow("Viewport", $"{S.Viewport.LogicalSize.X}×{S.Viewport.LogicalSize.Y} ({S.Viewport.FbW}×{S.Viewport.FbH} px)");
            ObjectInspector.InfoRow("Nodes", $"{S.Tree.TotalNodes:N0}");
            ObjectInspector.InfoRow("Game time", $"{S.GameTime:0.0}s · {S.GameTicks:N0} ticks");
            ObjectInspector.InfoRow("Creation sites", CreationSites.Enabled
                ? $"{CreationSites.Captured:N0} nodes · {CreationSites.Unique:N0} sites · {CreationSites.TotalMs:0} ms total · {CreationSites.AvgMicros:0.0} µs/node" + (CreationSites.Skipped > 0 ? $" · {CreationSites.Skipped:N0} sampled out" : "")
                : "off (launch with tools/bdv-editor or --editor)");
            ObjectInspector.InfoRow("Undo", $"{S.Undo.History.Count} step(s)");
            ObjectInspector.InfoRow("Managed memory", $"{GC.GetTotalMemory(false) >> 20} MB (process {Environment.WorkingSet >> 20} MB)");
            ObjectInspector.InfoRow("Model", S.Model.Name);
            // [wyrdmark-streaming] world streaming per layer, budgeted uploads, the job graph
            foreach (var st in BdvEngine.Streaming.WorldStreamer.All)
            {
                ObjectInspector.InfoRow($"Stream '{st.Name}'", $"{st.FrameMs:0.00} ms (max {st.FrameMsMax:0.00}, budget {st.BudgetMs:0.#}) · {st.InFlight} preparing · over budget {st.OverBudgetFrames}/{st.Frames}",
                    tip: "WorldStreamer: main-thread ms of its Update (scan, builds, releases), prepares in flight on the graph workers (docs/native/streaming.md)");
                foreach (var L in st.Layers)
                {
                    var ls = L.Stats;
                    ObjectInspector.InfoRow($"  {L.Id}", $"{ls.Resident} shown · {ls.Queued + ls.Preparing + ls.Prepared + ls.Building + ls.Uploading} pending · prep {ls.PrepareMsAvg:0.00} ms · build {ls.BuildMsAvg:0.000} ms · {L.ChunkSize:0} m to {L.Radius:0} m", tip: ls.ToString());
                }
            }
            if (GpuUploads.TotalItems > 0 || GpuUploads.Queued > 0)
                ObjectInspector.InfoRow("GPU uploads", $"{GpuUploads.Queued} queued ({GpuUploads.QueuedBytes >> 10} KB) · last {GpuUploads.LastMs:0.00} ms / {GpuUploads.LastItems} · total {GpuUploads.TotalBytes >> 20} MB · budget {GpuUploads.BudgetMs:0.#} ms");
            if (Jobs.Scheduled > 0)
                ObjectInspector.InfoRow("Job graph", $"{Jobs.Pending} pending · {Jobs.Scheduled:N0} scheduled · {Jobs.GraphWorkers} workers · {Jobs.Faults} faults");
            ObjectInspector.EndProps();
        }
    }
}

/// <summary>Browse the game's plain objects: the Game instance, every static member of the project's types, and
/// objects you pinned from the Inspector. Code-first games keep their whole domain model reachable from here.</summary>
internal sealed class DataPanel : Panel
{
    protected override string Title => DockLayout.Data;
    private readonly ObjectInspector _oi;
    private readonly List<object> _pins = new();
    private string _filter = "";
    private List<Type>? _types;

    public DataPanel(EditorShell s) : base(s) => _oi = new ObjectInspector(s);

    public void Pin(object o)
    {
        if (!_pins.Contains(o))
            _pins.Add(o);
        Focus();
    }

    private List<Type> StaticTypes()
    {
        if (_types != null)
            return _types;
        var asm = S.Game.GameAssembly;
        Type[] types;
        try
        {
            types = asm.GetTypes();
        }
        catch (ReflectionTypeLoadException e) { types = e.Types.Where(t => t != null).ToArray()!; }
        _types = types.Where(t => !t.IsGenericTypeDefinition && !t.Name.StartsWith('<') && !t.IsEnum
                                  && MemberCache.Statics(t).Any(m => m.IsPlain && !m.Type.IsPrimitive || m.IsPlain && m.CanWrite))
                      .OrderBy(t => t.FullName).ToList();
        return _types;
    }

    protected override void DrawContent()
    {
        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("##dfilter", $"{Icons.Search} filter types", ref _filter, 200);
        if (!ObjectInspector.BeginProps("data"))
            return;
        if (_pins.Count > 0)
        {
            for (int i = 0; i < _pins.Count; i++)
            {
                var o = _pins[i];
                _oi.Row(new Slot { Label = $"{Icons.Star} {o.GetType().Name}", Type = o.GetType(), Get = () => o }, $"pin{i}");
            }
        }
        if (_filter.Length == 0)
            _oi.Row(new Slot { Label = $"{Icons.Play} Game", Type = S.Game.GetType(), Get = () => S.Game }, "game");
        foreach (var t in StaticTypes())
        {
            if (_filter.Length > 0 && !(t.FullName ?? t.Name).Contains(_filter, StringComparison.OrdinalIgnoreCase))
                continue;
            ImGui.TableNextRow();
            ImGui.TableSetColumnIndex(0);
            bool open = ImGui.TreeNodeEx($"{t.Name}##{t.FullName}", ImGuiTreeNodeFlags.SpanFullWidth);
            ImGui.TableSetColumnIndex(1);
            EditorTheme.Dim($"static · {t.Namespace}");
            if (!open)
                continue;
            foreach (var m in MemberCache.Statics(t))
            {
                if (!m.IsPlain)
                    continue;
                var mm = m;
                _oi.Row(new Slot { Label = m.Label, Type = m.Type, Desc = m, Get = () => mm.Get(null), Set = m.CanWrite ? v => mm.Set(null, v) : null, Key = (t, m.Name) }, $"{t.FullName}.{m.Name}");
            }
            ImGui.TreePop();
        }
        ObjectInspector.EndProps();
    }
}

/// <summary>The undo history: click an entry to go back to just after it.</summary>
internal sealed class HistoryPanel : Panel
{
    protected override string Title => DockLayout.History;
    public HistoryPanel(EditorShell s) : base(s) { Open = false; }

    protected override void DrawContent()
    {
        var h = S.Undo.History;
        if (ImGui.Selectable("(start)", h.Count == 0))
        while (S.Undo.CanUndo)
            S.Undo.Undo();
        for (int i = 0; i < h.Count; i++)
            if (ImGui.Selectable($"{i + 1}. {h[i].Label}##h{i}", i == h.Count - 1))
                while (S.Undo.History.Count > i + 1)
                    S.Undo.Undo();
        var r = S.Undo.RedoList;
        for (int i = r.Count - 1; i >= 0; i--)
        {
            ImGui.PushStyleColor(ImGuiCol.Text, EditorTheme.TextDim);
            if (ImGui.Selectable($"   {r[i].Label}##r{i}"))
            {
                int steps = r.Count - i;
                for (int k = 0; k < steps; k++)
                    S.Undo.Redo();
            }
            ImGui.PopStyleColor();
        }
    }
}

