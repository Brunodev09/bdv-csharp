using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ImGuiNET;

namespace BdvEngine.Editor;

/// <summary>One undoable data edit: the file's text before and after, saved (auto-save) and applied to the running
/// game both ways. Edits of the same cell within a second merge (a drag is one step).</summary>
internal sealed class DataEditCommand : IEditorCommand
{
    private readonly DataTablesPanel _panel;
    public readonly DataFile File;
    public readonly string PathKey;
    private readonly List<JSeg> _path;
    private readonly bool _structural;
    public string Before
    {
        get;
    }
    public string After
    {
        get; private set;
    }
    public string Label
    {
        get;
    }
    public DataApply.Result? LastResult
    {
        get; private set;
    }
    private long _stamp = System.Diagnostics.Stopwatch.GetTimestamp();

    public DataEditCommand(DataTablesPanel panel, DataFile file, string label, string before, string after, List<JSeg> path, bool structural)
    {
        _panel = panel;
        File = file;
        Label = label;
        Before = before;
        After = after;
        _path = path;
        _structural = structural;
        PathKey = file.Path + "|" + JsonDoc.FormatPath(path);
    }

    public void Do() => LastResult = _panel.ApplyText(File, After, _path, _structural);
    public void Undo() => LastResult = _panel.ApplyText(File, Before, _path, _structural);

    public bool TryMerge(IEditorCommand next)
    {
        if (next is not DataEditCommand d || d.PathKey != PathKey || _structural || d._structural)
            return false;
        if (System.Diagnostics.Stopwatch.GetElapsedTime(_stamp).TotalSeconds > 1.0)
            return false;
        After = d.After;
        LastResult = d.LastResult;
        _stamp = System.Diagnostics.Stopwatch.GetTimestamp();
        return true;
    }
}

/// <summary>
/// Data tables: a grid / form editor for a project's JSON data (Netherreign's <c>assets/data/*.json</c>, NovaRoma's and
/// DarkerBelow's data folders, standard <c>.res.json</c> resources). Columns are typed from the C# classes the game
/// reads them into (<see cref="DataSchemas"/>): numbers with ranges, enums and known ids as dropdowns, nested objects
/// and lists one click deeper. Rows can be added (duplicated), removed and moved; every edit is undoable, validated,
/// written back preserving the file's formatting and key order (<see cref="JsonDoc"/>), and applied to the running
/// game at once (<see cref="DataApply"/>). HTTP: <c>/editor/data/*</c>.
/// </summary>
[EditorPanel("Data Tables", 30, openByDefault: false, Dock = DockArea.Bottom)]
internal sealed class DataTablesPanel : FeaturePanel
{
    protected override string Title => "Data Tables###bdv_datatables";
    protected override Vector2 Padding => new(6, 6);

    private readonly Dictionary<string, DataFile> _open = new(StringComparer.Ordinal);
    private DataFile? _file;
    private List<JSeg> _path = new();
    private int _selRow = -1;
    private bool _autoSave = true;
    private bool _showFiles = true;
    private string _fileFilter = "";
    private string _rowFilter = "";
    private List<string>? _fileList;
    private double _fileListAt = -100;
    private List<DataProblem> _problems = new();
    private int _problemsVersion = -1;
    private DataFile? _problemsFile;
    private string _status = "";
    private Vector4 _statusColor = EditorTheme.TextDim;
    private float _detailsH = 150;
    private bool _showDetails = true;
    // In-progress drag / text edit: the text before it started (one undo step on release).
    private (DataFile File, string Before, List<JSeg> Path, string Label)? _pending;
    private readonly FeatureUi.ListNav _rowNav = new();
    private string? _renaming;
    private string _renameText = "";
    // [wyrdmark-editor] C# round-trip result and diff against a reference copy.
    private DataRoundTrip.Result? _rt;
    private int _rtVersion = -1;
    private DataFile? _rtFile;
    private List<DataDiff.Change>? _diff;
    private int _diffVersion = -1;
    private DataFile? _diffFile;
    private string? _diffRef;
    private bool _diffOn;
    private string? _refDir;
    private Task<string?>? _refreshTask;
    private string _refreshNote = "";
    private bool _chipRow;

    public bool AutoSave => _autoSave;

    public DataTablesPanel(EditorShell shell) : base(shell)
    {
        EditorApiRoutes.Register(
            "data",
            HandleApi,
            "files | get?file=&path= | set?file=&path=&value=&save=1 | insert?file=&path=&index=&value= | " +
            "duplicate?file=&path=&key= | delete?file=&path= | move?file=&path=&to= | validate?file= | " +
            "schema?file=&path= | open?file=&path= | context?file=&path= | save?file= | revert?file= | " +
            "roundtrip?file= (C# records) | diff?file=&ref= | take?file=&path= | reference?dir=|clear=1|refresh=1");
        EditorContextHooks.Providers.Add(ContextFor);
        AssetBrowserPanel.DataOpener = (targetShell, filePath) =>
        {
            if (!ReferenceEquals(targetShell, S))
                return false;
            OpenFile(filePath, null);
            return true;
        };
    }

    // ═════════════════════════════════════════════════════════════════════
    //  files
    // ═════════════════════════════════════════════════════════════════════

    public DataFile OpenFile(string path, string? at)
    {
        var dataFile = Load(path);
        _file = dataFile;
        _path = at != null ? JsonDoc.ParsePath(at) : new List<JSeg>();

        // A path pointing to a row opens its parent table with that row selected.
        if (dataFile.Doc != null
            && _path.Count > 0
            && dataFile.Doc.Resolve(_path) is { } targetNode
            && targetNode.Parent is { } parentTable
            && IsTable(parentTable, dataFile.SchemaAt(_path.Take(_path.Count - 1).ToList())))
        {
            _selRow = parentTable.Kind == JKind.Array
                ? parentTable.Items!.IndexOf(targetNode)
                : parentTable.Props!.FindIndex(prop => ReferenceEquals(prop.Value, targetNode));
            _path = JsonDoc.PathOf(parentTable);
        }
        else
        {
            _selRow = -1;
        }

        Focus();
        return dataFile;
    }

    private DataFile Load(string path)
    {
        var full = Resolve(path) ?? throw new ArgumentException($"no data file '{path}'");
        if (_open.TryGetValue(full, out var f))
        {
            if (!f.Dirty && f.ChangedOnDisk())
                f.Load(S);
            return f;
        }
        f = new DataFile(full, S.ProjectRoot);
        f.Load(S);
        _open[full] = f;
        return f;
    }

    /// <summary>A file by absolute path, project-relative path, res:// path or (unique) file name.</summary>
    private string? Resolve(string p)
    {
        if (p.StartsWith("res://", StringComparison.Ordinal))
            p = Path.Combine(S.ProjectRoot, p[6..]);
        if (Path.IsPathRooted(p))
            return File.Exists(p) ? Path.GetFullPath(p) : null;
        var rel = Path.Combine(S.ProjectRoot, p);
        if (File.Exists(rel))
            return Path.GetFullPath(rel);
        var hits = Files().Where(f => f.EndsWith("/" + p, StringComparison.Ordinal) || Path.GetFileName(f) == p).ToList();
        return hits.Count >= 1 ? hits[0] : null;
    }

    private List<string> Files()
    {
        if (_fileList != null && ImGui.GetTime() - _fileListAt < 10)
            return _fileList;
        _fileListAt = ImGui.GetTime();
        var cat = Find<AssetBrowserPanel>(S)?.Catalog;
        IEnumerable<AssetEntry> entries;
        if (cat != null)
        {
            cat.EnsureScanned();
            entries = cat.All;
        }
        else
        {
            var c = new AssetCatalog(S.ProjectRoot);
            c.EnsureScanned();
            entries = c.All;
        }
        _fileList = entries.Where(e => e.Kind is "data" or "resource" or "ui" && !e.Rel.Contains("/meta/") || e.Kind is "data" && e.Rel.Contains("/data/"))
            .Where(e => e.Ext.EndsWith(".json", StringComparison.Ordinal))
            .OrderBy(e => DataRank(e)).ThenBy(e => e.Rel, StringComparer.Ordinal).Select(e => e.Path).Distinct().ToList();
        return _fileList;
    }

    /// <summary>Data folders first, then resources, then everything else.</summary>
    private static int DataRank(AssetEntry e) => e.Rel.Contains("/data/") || e.Rel.StartsWith("data/") ? 0 : e.Kind == "resource" ? 1 : 2;

    // ═════════════════════════════════════════════════════════════════════
    //  edits
    // ═════════════════════════════════════════════════════════════════════

    /// <summary>Set the file's text, save it (auto-save), apply it to the game. Used by commands (do / undo).</summary>
    internal DataApply.Result ApplyText(DataFile f, string text, List<JSeg> path, bool structural)
    {
        f.SetText(text);
        if (_autoSave || structural && f.ClrType != null)
            f.Save();
        var r = DataApply.Apply(f, path, structural);
        _status = r.Mode switch
        {
            "in-place" => $"{Icons.Check} applied to the running game ({JsonDoc.FormatPath(path)})",
            "resource" => $"{Icons.Check} {r.Note}",
            "reload" => $"{Icons.Reload} reloaded: {r.Note}",
            "failed" => $"{Icons.Error} not applied: {r.Note}",
            _ => r.Note ?? "",
        };
        _statusColor = r.Mode switch
        {
            "failed" => EditorTheme.Err,
            "none" => EditorTheme.Warn,
            _ => EditorTheme.Ok
        };
        return r;
    }

    /// <summary>Commit an edit as one undo step (it is applied now).</summary>
    private DataEditCommand Commit(DataFile f, string newText, List<JSeg> path, string label, bool structural = false, string? before = null)
    {
        var cmd = new DataEditCommand(this, f, label, before ?? f.Text, newText, path, structural);
        S.Undo.Push(cmd);
        return cmd;
    }

    /// <summary>A live preview while dragging / typing: the game sees each value; one undo step when it ends.</summary>
    private void Preview(DataFile f, string newText, List<JSeg> path, string label)
    {
        if (_pending == null || _pending.Value.File != f || JsonDoc.FormatPath(_pending.Value.Path) != JsonDoc.FormatPath(path))
        {
            FinishPending();
            _pending = (f, f.Text, path, label);
        }
        f.SetText(newText);
        DataApply.Apply(f, path, structural: false);
    }

    private void FinishPending()
    {
        if (_pending is not { } p)
            return;
        _pending = null;
        if (p.File.Text == p.Before)
            return;
        Commit(p.File, p.File.Text, p.Path, p.Label, before: p.Before);
    }

    private static string ValueJson(JNode? like, FieldSchema? s, object value) => value switch
    {
        bool b => b ? "true" : "false",
        double d => JsonDoc.Number(d, s?.Kind == "integer" || like is { Kind: JKind.Number, Raw: { } r } && !r.Contains('.') && !r.Contains('e') && Math.Abs(d - Math.Round(d)) < 1e-9),
        string str => JsonDoc.Quote(str),
        _ => value.ToString() ?? "null",
    };

    // ═════════════════════════════════════════════════════════════════════
    //  UI
    // ═════════════════════════════════════════════════════════════════════

    protected override void Tick()
    {
        if (_pending != null && !ImGui.IsMouseDown(ImGuiMouseButton.Left) && !ImGui.GetIO().WantTextInput)
            FinishPending();
    }

    protected override void DrawPanel()
    {
        float h = ImGui.GetContentRegionAvail().Y;
        if (_showFiles)
        {
            ImGui.BeginChild("##dfiles", new Vector2(MathF.Min(230, ImGui.GetContentRegionAvail().X * 0.28f), h), ImGuiChildFlags.Borders);
            FileList();
            ImGui.EndChild();
            ImGui.SameLine(0, 4);
        }
        ImGui.BeginChild("##dmain", new Vector2(0, h), ImGuiChildFlags.None);
        Main();
        ImGui.EndChild();
    }

    private void FileList()
    {
        FeatureUi.SearchBox("##dff", "data file", ref _fileFilter);
        var files = Files();
        string? lastDir = null;
        foreach (var f in files)
        {
            var rel = CreationSites.Relative(f, S.ProjectRoot);
            if (_fileFilter.Length > 0 && !rel.Contains(_fileFilter, StringComparison.OrdinalIgnoreCase))
                continue;
            var dir = Path.GetDirectoryName(rel) ?? "";
            if (dir != lastDir)
            {
                lastDir = dir;
                EditorTheme.Dim(dir.Length > 0 ? dir + "/" : "./");
            }
            bool open = _file?.Path == f;
            bool dirty = _open.TryGetValue(f, out var df) && df.Dirty;
            if (ImGui.Selectable($"  {Path.GetFileName(f)}{(dirty ? "  ●" : "")}##{f}", open))
            {
                try
                {
                    OpenFile(f, null);
                }
                catch (Exception e) { S.Notify($"Can't open {rel}: {e.Message}", EditorTheme.Err); }
            }
            if (ImGui.IsItemHovered() && df != null)
                EditorTheme.TipNow(df.ClrType != null ? $"read into {DataSchemas.Pretty(df.ClrType)} ({df.ClrType.FullName})" : df.ResourceType != null ? $"resource {df.ResourceType.Name}" : "schema inferred from the JSON");
        }
        if (files.Count == 0)
            EditorTheme.Hint("No JSON data files in this project.");
    }

    private void Main()
    {
        var f = _file;
        if (f == null)
        {
            EditorTheme.Hint("Pick a data file on the left (or double-click a data / .res.json file in Assets).\nEdits are undoable, saved keeping the file's layout, and applied to the running game.");
            return;
        }
        Toolbar(f);
        if (f.Error != null)
        {
            EditorTheme.Colored(EditorTheme.Err, $"{Icons.Error} {f.Error}");
            EditorTheme.Hint("Fix the JSON in your code editor (it reloads here when saved).");
            if (ImGui.SmallButton("Open in code editor"))
                S.OpenInEditor(f.Path, 1);
            if (f.ChangedOnDisk())
                f.Load(S);
            return;
        }
        if (!f.Dirty && f.ChangedOnDisk())
        {
            f.Load(S);
            _status = "reloaded from disk (changed outside the editor)";
        }
        if (_diffOn)
            DiffView(f);
        Breadcrumb(f);
        var node = f.Doc!.Resolve(_path);
        if (node == null)
        {
            _path.Clear();
            return;
        }
        var schema = f.SchemaAt(_path);
        if (IsTable(node, schema))
        {
            float avail = ImGui.GetContentRegionAvail().Y;
            bool details = _showDetails && _selRow >= 0 && _selRow < node.Count;
            float detailsH = Math.Clamp(_detailsH, 60, MathF.Max(60, avail * 0.6f));
            float gridH = details ? MathF.Max(90, avail - detailsH - 8) : avail;
            ImGui.BeginChild("##grid", new Vector2(0, gridH), ImGuiChildFlags.None);
            Grid(f, node, schema);
            ImGui.EndChild();
            if (details)
            {
                ImGui.InvisibleButton("##dsplit", new Vector2(-1, 6));
                if (ImGui.IsItemHovered() || ImGui.IsItemActive())
                    ImGui.SetMouseCursor(ImGuiMouseCursor.ResizeNS);
                if (ImGui.IsItemActive())
                    _detailsH = Math.Clamp(detailsH - ImGui.GetIO().MouseDelta.Y, 60, avail - 90);
                ImGui.BeginChild("##details", new Vector2(0, 0), ImGuiChildFlags.Borders);
                var row = node.Kind == JKind.Array ? node.Items![_selRow] : node.Props![_selRow].Value;
                var rowPath = JsonDoc.PathOf(row);
                EditorTheme.Dim(JsonDoc.DisplayPath(row));
                Form(f, row, f.SchemaAt(rowPath), 0);
                ImGui.EndChild();
            }
        }
        else if (node.Kind == JKind.Object)
        {
            ImGui.BeginChild("##form", Vector2.Zero, ImGuiChildFlags.None);
            Form(f, node, schema, 0);
            ImGui.EndChild();
        }
        else if (node.Kind == JKind.Array)
        {
            ImGui.BeginChild("##list", Vector2.Zero, ImGuiChildFlags.None);
            ScalarList(f, node, schema);
            ImGui.EndChild();
        }
        else
            Cell(f, node, schema, null, "value");
    }

    private static bool IsTable(JNode n, FieldSchema? s)
        => n.Kind == JKind.Array && n.Items!.Count > 0 && n.Items.Count(i => i.Kind == JKind.Object) * 2 >= n.Items.Count
           || n.Kind == JKind.Object && s?.Kind == "map" && n.Props!.Count > 0 && n.Props.All(p => p.Value.Kind == JKind.Object);

    private void Toolbar(DataFile f)
    {
        if (EditorTheme.Toggle(Icons.Folder, _showFiles, "File list"))
            _showFiles = !_showFiles;
        ImGui.SameLine();
        ImGui.TextUnformatted(Path.GetFileName(f.Path));
        if (f.Dirty)
        {
            ImGui.SameLine();
            EditorTheme.Colored(EditorTheme.Warn, "● modified");
        }
        ImGui.SameLine();
        if (f.ClrType != null)
        {
            FeatureUi.Tag(DataSchemas.Pretty(f.ClrType), EditorTheme.SynType);
            EditorTheme.Tooltip($"Schema from the game's class {f.ClrType.FullName} (it covers {f.MatchScore:P0} of the file's keys). Edits go straight into the running game.");
        }
        else if (f.ResourceType != null)
        {
            FeatureUi.Tag($"Resource {f.ResourceType.Name}", EditorTheme.SynType);
            EditorTheme.Tooltip("A standard resource: typed by its [Export]s; edits update the loaded instance in place.");
        }
        else
        {
            FeatureUi.Tag("inferred", EditorTheme.TextDim);
            EditorTheme.Tooltip("No class of the game reads this file: columns are typed from the JSON itself.");
        }
        ImGui.SameLine();
        if (_problemsVersion != f.Version || !ReferenceEquals(_problemsFile, f))
        {
            _problems = DataValidation.Check(f);
            _problemsVersion = f.Version;
            _problemsFile = f;
        }
        int errs = _problems.Count(p => p.Error), warns = _problems.Count - errs;
        if (_problems.Count > 0)
        {
            if (FeatureUi.Chip($"{Icons.Warning} {errs} error(s), {warns} warning(s)", errs > 0 ? EditorTheme.Err : EditorTheme.Warn, true, "Click for the list"))
                ImGui.OpenPopup("##problems");
        }
        else
            EditorTheme.Colored(EditorTheme.Ok, $"{Icons.Check} valid");
        if (ImGui.BeginPopup("##problems"))
        {
            foreach (var p in _problems.Take(200))
            {
                ImGui.PushStyleColor(ImGuiCol.Text, p.Error ? EditorTheme.Err : EditorTheme.Warn);
                if (ImGui.Selectable($"{p.Path}: {p.Message}##{p.Path}{p.Message}"))
                {
                    OpenFile(f.Path, p.Path);
                    ImGui.CloseCurrentPopup();
                }
                ImGui.PopStyleColor();
            }
            ImGui.EndPopup();
        }
        // right side: auto-save, save, revert, undo
        float right = 300;
        ImGui.SameLine(MathF.Max(ImGui.GetCursorPosX() + 8, ImGui.GetWindowWidth() - right));
        ImGui.Checkbox("auto-save", ref _autoSave);
        EditorTheme.Tooltip("Write every edit to the file at once (formatting and key order kept). Off: edits apply to the game live; Save writes them.");
        ImGui.SameLine();
        ImGui.BeginDisabled(!f.Dirty);
        if (ImGui.SmallButton("Save"))
        {
            f.Save();
            _status = $"saved {f.Rel}";
            _statusColor = EditorTheme.Ok;
        }
        ImGui.SameLine();
        if (ImGui.SmallButton("Revert"))
        {
            var before = f.Text;
            f.SetText(f.SavedText);
            Commit(f, f.SavedText, new List<JSeg>(), "Revert " + Path.GetFileName(f.Path), structural: true, before: before);
        }
        ImGui.EndDisabled();
        ImGui.SameLine();
        if (EditorTheme.IconButton($"{Icons.Copy}##dctx", "Copy context for Claude (this table / row)"))
        {
            var md = ContextMarkdown(f, CurrentRowPath(f) ?? _path);
            ImGui.SetClipboardText(md);
            S.Notify($"Copied context for Claude ({md.Length:N0} chars)");
        }
        ImGui.SameLine();
        if (EditorTheme.IconButton($"{Icons.Code}##dsrc", "Show the file in Source"))
            S.Source.Show(f.Path, LineOf(f, f.Doc?.Resolve(_path)));
        // [wyrdmark-editor] a second row: the C# round trip and the diff against the reference copy
        _chipRow = false;
        RoundTripChip(f);
        DiffChip(f);
        if (_status.Length > 0)
            EditorTheme.Colored(_statusColor, _status);
    }

    private static int LineOf(DataFile f, JNode? n)
    {
        if (n == null)
            return 1;
        int line = 1;
        var t = f.Text;
        for (int i = 0; i < n.Start && i < t.Length; i++)
        if (t[i] == '\n')
            line++;
        return line;
    }

    private void Breadcrumb(DataFile f)
    {
        if (EditorTheme.LinkText(Path.GetFileName(f.Path), "Top of the file"))
        {
            _path.Clear();
            _selRow = -1;
        }
        var n = f.Doc!.Root;
        for (int i = 0; i < _path.Count; i++)
        {
            n = JsonDoc.Step(n, _path[i])!;
            if (n == null)
                break;
            ImGui.SameLine(0, 4);
            EditorTheme.Dim("›");
            ImGui.SameLine(0, 4);
            var label = _path[i].Key ?? (n.Id is { } id ? $"{id}" : $"[{_path[i].Index}]");
            if (i == _path.Count - 1)
                ImGui.TextUnformatted(label);
            else
            {
                ImGui.PushID(i);
                bool go = EditorTheme.LinkText(label);
                ImGui.PopID();
                if (go)
                {
                    _path = _path.Take(i + 1).ToList();
                    _selRow = -1;
                }
            }
        }
        var schema = f.SchemaAt(_path);
        if (schema?.Clr != null)
        {
            ImGui.SameLine();
            EditorTheme.Dim($"  {schema.TypeLabel}");
        }
        if (_path.Count > 0)
        {
            ImGui.SameLine();
            if (EditorTheme.IconButton($"{Icons.Back}##up", "Up one level (Backspace)"))
                Up(f);
        }
        if (Focused && !ImGui.GetIO().WantTextInput && _path.Count > 0 && (ImGui.IsKeyPressed(ImGuiKey.Backspace) || ImGui.GetIO().KeyAlt && ImGui.IsKeyPressed(ImGuiKey.LeftArrow)))
            Up(f);
    }

    private void Up(DataFile f)
    {
        var leaving = f.Doc!.Resolve(_path);
        _path.RemoveAt(_path.Count - 1);
        var parent = f.Doc.Resolve(_path);
        _selRow = parent != null && leaving != null && IsTable(parent, f.SchemaAt(_path))
            ? parent.Kind == JKind.Array ? parent.Items!.IndexOf(leaving) : parent.Props!.FindIndex(p => ReferenceEquals(p.Value, leaving)) : -1;
        _rowNav.Index = _selRow;
    }

    private List<JSeg>? CurrentRowPath(DataFile f)
    {
        var node = f.Doc?.Resolve(_path);
        if (node == null || _selRow < 0 || _selRow >= node.Count)
            return null;
        var row = node.Kind == JKind.Array ? node.Items![_selRow] : node.Props![_selRow].Value;
        return JsonDoc.PathOf(row);
    }

    // ── grid ──

    private void Grid(DataFile f, JNode table, FieldSchema? schema)
    {
        var rows = table.Kind == JKind.Array
            ? table.Items!.Select((n, i) => (Label: n.Id ?? (n.Get("name") is { Kind: JKind.String } nm ? nm.Str! : ""), Key: (string?)null, Index: i, Node: n)).ToList()
            : table.Props!.Select((p, i) => (Label: p.Key, Key: (string?)p.Key, Index: i, Node: p.Value)).ToList();
        var el = schema?.Element;
        // columns: the C# member order, then keys only the JSON has
        var cols = new List<string>();
        if (el?.Order != null)
            cols.AddRange(el.Order.Where(k => rows.Any(r => r.Node.Get(k) != null) || el.Clr != null));
        foreach (var r in rows)
        if (r.Node.Kind == JKind.Object)
        foreach (var p in r.Node.Props!)
        if (!cols.Contains(p.Key, StringComparer.Ordinal))
            cols.Add(p.Key);
        if (cols.Count > 48)
            cols = cols.Take(48).ToList();

        ImGui.SetNextItemWidth(220);
        FeatureUi.SearchBox("##rowf", "filter rows", ref _rowFilter, 220);
        ImGui.SameLine();
        EditorTheme.Dim($"{rows.Count} rows · {cols.Count} columns");
        ImGui.SameLine();
        if (ImGui.SmallButton("+ Row"))
            AddRow(f, table, _selRow);
        EditorTheme.Tooltip("Add a row: a copy of the selected (or last) row, with a new id");
        ImGui.SameLine();
        ImGui.BeginDisabled(_selRow < 0);
        if (ImGui.SmallButton("Duplicate"))
            AddRow(f, table, _selRow);
        ImGui.SameLine();
        if (ImGui.SmallButton("Delete"))
            DeleteRow(f, table, _selRow);
        ImGui.EndDisabled();
        EditorTheme.Tooltip("Remove the selected row (Ctrl+Z restores it)");
        ImGui.SameLine();
        if (EditorTheme.Toggle("Details", _showDetails, "The selected row as a form below the table"))
            _showDetails = !_showDetails;

        var shown = _rowFilter.Length == 0 ? rows : rows.Where(r => r.Label.Contains(_rowFilter, StringComparison.OrdinalIgnoreCase)
            || r.Node.Kind == JKind.Object && r.Node.Props!.Any(p => p.Value.IsScalar && p.Value.Summary(200).Contains(_rowFilter, StringComparison.OrdinalIgnoreCase))).ToList();

        var flags = ImGuiTableFlags.Resizable | ImGuiTableFlags.ScrollX | ImGuiTableFlags.ScrollY | ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerV | ImGuiTableFlags.BordersOuter | ImGuiTableFlags.SizingFixedFit;
        if (!ImGui.BeginTable("##dgrid", cols.Count + 1, flags))
            return;
        ImGui.TableSetupScrollFreeze(1, 1);
        ImGui.TableSetupColumn(table.Kind == JKind.Array ? "#  id" : "key", ImGuiTableColumnFlags.WidthFixed, 150);
        foreach (var c in cols)
        {
            var cs = el?.Props != null && el.Props.TryGetValue(c, out var x) ? x : null;
            float w = cs?.Kind switch
            {
                "bool" => 50,
                "integer" => 70,
                "number" => 80,
                "string" => 130,
                "enum" => 110,
                _ => 110
            };
            ImGui.TableSetupColumn(c, ImGuiTableColumnFlags.WidthFixed, w);
        }
        // header with type tooltips
        ImGui.TableNextRow(ImGuiTableRowFlags.Headers);
        for (int ci = 0; ci <= cols.Count; ci++)
        {
            ImGui.TableSetColumnIndex(ci);
            var name = ImGui.TableGetColumnName(ci);
            ImGui.TableHeader(name);
            if (ci > 0 && ImGui.IsItemHovered())
            {
                var cs = el?.Props != null && el.Props.TryGetValue(cols[ci - 1], out var x) ? x : null;
                EditorTheme.TipNow(ColumnTip(f, cols[ci - 1], cs));
            }
        }
        bool enter = _rowNav.Handle(shown.Count, ImGui.IsWindowFocused(ImGuiFocusedFlags.RootAndChildWindows) && Focused);
        if (_rowNav.Index >= 0 && _rowNav.Index < shown.Count && shown[_rowNav.Index].Index != _selRow)
            _selRow = shown[_rowNav.Index].Index;
        float rowH = ImGui.GetFrameHeight() + 2;
        FeatureUi.Clipped(shown.Count, rowH, i =>
        {
            var r = shown[i];
            ImGui.TableNextRow(ImGuiTableRowFlags.None, rowH);
            ImGui.TableSetColumnIndex(0);
            ImGui.PushID(r.Index);
            bool sel = r.Index == _selRow;
            if (ImGui.Selectable($"{(table.Kind == JKind.Array ? $"{r.Index,-3} " : "")}{r.Label}##row", sel, ImGuiSelectableFlags.AllowDoubleClick, new Vector2(0, rowH - 2)))
            {
                _selRow = r.Index;
                _rowNav.Index = i;
                if (ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left))
                {
                    _path = JsonDoc.PathOf(r.Node);
                    _selRow = -1;
                }
            }
            if (sel && _rowNav.ScrollTo)
            {
                ImGui.SetScrollHereY(0.4f);
                _rowNav.ScrollTo = false;
            }
            if (ImGui.BeginPopupContextItem("##rowctx"))
            {
                _selRow = r.Index;
                RowMenu(f, table, r.Index, r.Key);
                ImGui.EndPopup();
            }
            if (_renaming == r.Key && r.Key != null)
                RenameBox(f, table, r.Key);
            for (int c = 0; c < cols.Count; c++)
            {
                ImGui.TableSetColumnIndex(c + 1);
                var v = r.Node.Kind == JKind.Object ? r.Node.Get(cols[c]) : null;
                var cs = el?.Props != null && el.Props.TryGetValue(cols[c], out var x) ? x : null;
                ImGui.PushID(c);
                if (v == null)
                {
                    EditorTheme.Dim("—");
                    if (ImGui.IsItemHovered())
                        EditorTheme.TipNow($"{cols[c]} is not set{(cs != null ? $" ({cs.TypeLabel})" : "")} — right-click to add it");
                    if (ImGui.BeginPopupContextItem("##addf"))
                    {
                        if (ImGui.MenuItem($"Add {cols[c]}"))
                            AddField(f, r.Node, cols[c], cs);
                        ImGui.EndPopup();
                    }
                }
                else
                    Cell(f, v, cs, cols[c], cols[c]);
                ImGui.PopID();
            }
            ImGui.PopID();
        }, null);
        ImGui.EndTable();
        if (enter && _selRow >= 0)
        {
            var row = table.Kind == JKind.Array ? table.Items![_selRow] : table.Props![_selRow].Value;
            _path = JsonDoc.PathOf(row);
            _selRow = -1;
        }
        if (Focused && !ImGui.GetIO().WantTextInput && _selRow >= 0)
        {
            bool ctrl = ImGui.GetIO().KeyCtrl || ImGui.GetIO().KeySuper;
            if (ctrl && ImGui.IsKeyPressed(ImGuiKey.D, false))
                AddRow(f, table, _selRow);
            if (ImGui.IsKeyPressed(ImGuiKey.Delete, false))
                DeleteRow(f, table, _selRow);
        }
    }

    private string ColumnTip(DataFile f, string col, FieldSchema? s)
    {
        var sb = new StringBuilder();
        sb.Append(col);
        if (s != null)
        {
            sb.Append($"  ·  {s.TypeLabel}");
            if (s.Member != null)
                sb.Append($"\nC#: {s.Member.DeclaringType?.Name}.{s.Member.Name}");
            if (s.Min != null || s.Max != null)
                sb.Append($"\nrange {s.Min?.ToString(CultureInfo.InvariantCulture) ?? "…"} .. {s.Max?.ToString(CultureInfo.InvariantCulture) ?? "…"}");
            if (s.SeenMin != null)
                sb.Append($"\nin the data: {s.SeenMin.Value.ToString("0.###", CultureInfo.InvariantCulture)} .. {s.SeenMax!.Value.ToString("0.###", CultureInfo.InvariantCulture)}");
            if (s.Choices != null)
                sb.Append($"\nchoices ({s.ChoicesFrom}): {string.Join(", ", s.Choices.Take(16))}{(s.Choices.Length > 16 ? ", …" : "")}");
            if (s.Tooltip != null)
                sb.Append($"\n{s.Tooltip}");
        }
        if (f.IdsFor(col) is { } ids)
            sb.Append($"\nids of {ids.Table} ({ids.Ids.Count})");
        return sb.ToString();
    }

    private void RowMenu(DataFile f, JNode table, int index, string? key)
    {
        var row = table.Kind == JKind.Array ? table.Items![index] : table.Props![index].Value;
        EditorTheme.Dim(JsonDoc.DisplayPath(row));
        ImGui.Separator();
        if (ImGui.MenuItem("Open", "Enter"))
        {
            _path = JsonDoc.PathOf(row);
            _selRow = -1;
        }
        if (ImGui.MenuItem("Duplicate", "Ctrl+D"))
            AddRow(f, table, index);
        if (ImGui.MenuItem("Delete", "Del"))
            DeleteRow(f, table, index);
        if (table.Kind == JKind.Array)
        {
            if (ImGui.MenuItem("Move up", null, false, index > 0))
                MoveRow(f, table, index, index - 1);
            if (ImGui.MenuItem("Move down", null, false, index < table.Items!.Count - 1))
                MoveRow(f, table, index, index + 1);
        }
        else if (key != null && ImGui.MenuItem("Rename key…"))
        {
            _renaming = key;
            _renameText = key;
        }
        ImGui.Separator();
        if (ImGui.MenuItem("Copy row JSON"))
        {
            ImGui.SetClipboardText(f.Doc!.ItemText(row));
            S.Notify("Row copied");
        }
        if (ImGui.MenuItem("Copy path"))
        {
            ImGui.SetClipboardText(JsonDoc.DisplayPath(row));
            S.Notify("Path copied");
        }
        if (ImGui.MenuItem("Copy context for Claude"))
        {
            var md = ContextMarkdown(f, JsonDoc.PathOf(row));
            ImGui.SetClipboardText(md);
            S.Notify($"Copied context ({md.Length:N0} chars)");
        }
        if (ImGui.MenuItem("Show in Source"))
            S.Source.Show(f.Path, LineOf(f, row));
        if (f.ClrType != null && row.Id is { } id && ImGui.MenuItem($"Find \"{id}\" in the code"))
            Find<CodePanel>(S)?.FindReferences(id);
    }

    private void RenameBox(DataFile f, JNode table, string key)
    {
        ImGui.SetNextItemWidth(140);
        ImGui.SetKeyboardFocusHere();
        if (ImGui.InputText("##rename", ref _renameText, 128, ImGuiInputTextFlags.EnterReturnsTrue | ImGuiInputTextFlags.AutoSelectAll))
        {
            _renaming = null;
            if (_renameText != key && _renameText.Length > 0)
                try
                {
                    Commit(f, f.Doc!.RenameProp(table, key, _renameText), _path, $"Rename {key} → {_renameText}", structural: true);
                }
                catch (Exception e) { S.Notify(e.Message, EditorTheme.Err); }
        }
        if (ImGui.IsKeyPressed(ImGuiKey.Escape))
            _renaming = null;
    }

    private void AddRow(DataFile f, JNode table, int from)
    {
        try
        {
            if (table.Kind == JKind.Array)
            {
                int src = from >= 0 && from < table.Items!.Count ? from : table.Items!.Count - 1;
                var text = src >= 0 ? f.Doc!.ItemText(table.Items![src]) : "{}";
                if (src >= 0 && table.Items![src].Id is { } id)
                {
                    var tmp = JsonDoc.Parse(text);
                    var newId = UniqueId(id, table.Items.Select(i => i.Id).Where(x => x != null)!);
                    text = tmp.Replace(tmp.Root.Get("id")!, JsonDoc.Quote(newId));
                }
                Commit(f, f.Doc!.InsertItem(table, src + 1, text), _path, $"Add row to {LastLabel()}", structural: true);
                _selRow = src + 1;
            }
            else
            {
                int src = from >= 0 && from < table.Props!.Count ? from : table.Props!.Count - 1;
                var key = table.Props![src].Key;
                var nk = UniqueId(key, table.Props.Select(p => p.Key));
                Commit(f, f.Doc!.DuplicateProp(table, key, nk), _path, $"Duplicate {key} → {nk}", structural: true);
                _selRow = src + 1;
            }
        }
        catch (Exception e) { S.Notify($"Add row: {e.Message}", EditorTheme.Err); }
    }

    private static string UniqueId(string id, IEnumerable<string> existing)
    {
        var set = existing.ToHashSet();
        var stem = id.TrimEnd('0', '1', '2', '3', '4', '5', '6', '7', '8', '9').TrimEnd('_');
        for (int i = 2; ; i++)
        {
            var c = $"{stem}_{i}";
            if (!set.Contains(c))
                return c;
        }
    }

    private void DeleteRow(DataFile f, JNode table, int index)
    {
        if (index < 0)
            return;
        try
        {
            var label = table.Kind == JKind.Array ? (table.Items![index].Id ?? $"[{index}]") : table.Props![index].Key;
            var text = table.Kind == JKind.Array ? f.Doc!.RemoveItem(table, index) : f.Doc!.RemoveProp(table, table.Props![index].Key);
            Commit(f, text, _path, $"Delete {label}", structural: true);
            _selRow = Math.Min(index, table.Count - 2);
        }
        catch (Exception e) { S.Notify($"Delete: {e.Message}", EditorTheme.Err); }
    }

    private void MoveRow(DataFile f, JNode table, int from, int to)
    {
        Commit(f, f.Doc!.MoveItem(table, from, to), _path, $"Move row {from} → {to}", structural: true);
        _selRow = to;
    }

    private void AddField(DataFile f, JNode obj, string key, FieldSchema? s)
    {
        var json = s?.Kind switch
        {
            "number" or "integer" => "0",
            "bool" => "false",
            "string" or "enum" => "\"\"",
            "array" => "[]",
            "object" or "map" => "{}",
            _ => "null"
        };
        int idx = obj.Props!.Count;
        Commit(f, f.Doc!.InsertProp(obj, idx, key, json), JsonDoc.PathOf(obj), $"Add {key}", structural: true);
    }

    private string LastLabel() => _path.Count > 0 ? _path[^1].ToString() : "table";

    // ── form ──

    private void Form(DataFile f, JNode obj, FieldSchema? schema, int depth)
    {
        if (!ImGui.BeginTable($"##form{depth}", 2, ImGuiTableFlags.Resizable | ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerV))
            return;
        ImGui.TableSetupColumn("key", ImGuiTableColumnFlags.WidthFixed, 160);
        ImGui.TableSetupColumn("value", ImGuiTableColumnFlags.WidthStretch);
        var keys = new List<string>();
        if (schema?.Order != null)
            keys.AddRange(schema.Order);
        foreach (var p in obj.Props!)
        if (!keys.Contains(p.Key))
            keys.Add(p.Key);
        foreach (var k in keys)
        {
            var v = obj.Get(k);
            var cs = schema?.Props != null && schema.Props.TryGetValue(k, out var x) ? x : null;
            if (v == null && cs == null)
                continue;
            ImGui.TableNextRow();
            ImGui.TableSetColumnIndex(0);
            ImGui.PushID(k);
            if (v == null)
                EditorTheme.Dim(k);
            else
                ImGui.TextUnformatted(k);
            if (ImGui.IsItemHovered())
                EditorTheme.TipNow(ColumnTip(f, k, cs));
            ImGui.TableSetColumnIndex(1);
            if (v == null)
            {
                EditorTheme.Dim($"— ({cs!.TypeLabel})");
                ImGui.SameLine();
                if (ImGui.SmallButton("+"))
                    AddField(f, obj, k, cs);
                EditorTheme.Tooltip($"Add {k}");
            }
            else if (v.IsScalar)
                Cell(f, v, cs, k, k);
            else if (depth < 3 && v.Count <= 24 && v.Kind == JKind.Object)
            {
                if (ImGui.TreeNodeEx($"{v.Summary(50)}##t", ImGuiTreeNodeFlags.SpanAvailWidth))
                {
                    Form(f, v, cs, depth + 1);
                    ImGui.TreePop();
                }
            }
            else if (depth < 3 && v.Kind == JKind.Array && v.Count <= 16 && v.Items!.All(i => i.IsScalar))
            {
                if (ImGui.TreeNodeEx($"{v.Summary(50)}##t", ImGuiTreeNodeFlags.SpanAvailWidth))
                {
                    ScalarList(f, v, cs);
                    ImGui.TreePop();
                }
            }
            else
            {
                if (ImGui.Selectable($"{v.Summary(60)}  ›##open"))
                {
                    _path = JsonDoc.PathOf(v);
                    _selRow = -1;
                }
                EditorTheme.Tooltip("Open");
            }
            ImGui.PopID();
        }
        ImGui.EndTable();
    }

    private void ScalarList(DataFile f, JNode arr, FieldSchema? schema)
    {
        var el = schema?.Element;
        for (int i = 0; i < arr.Items!.Count; i++)
        {
            ImGui.PushID(i);
            EditorTheme.Dim($"{i,3}");
            ImGui.SameLine();
            ImGui.SetNextItemWidth(MathF.Min(260, ImGui.GetContentRegionAvail().X - 30));
            var it = arr.Items[i];
            if (it.IsScalar)
                Cell(f, it, el, null, $"[{i}]");
            else if (ImGui.Selectable($"{it.Summary(60)}  ›##o"))
            {
                _path = JsonDoc.PathOf(it);
                _selRow = -1;
            }
            ImGui.SameLine();
            if (EditorTheme.IconButton($"{Icons.Error}##rm", "Remove"))
            {
                Commit(f, f.Doc!.RemoveItem(arr, i), JsonDoc.PathOf(arr), $"Remove item {i}", structural: true);
                ImGui.PopID();
                return;
            }
            ImGui.PopID();
        }
        if (ImGui.SmallButton("+ item"))
        {
            var json = arr.Items.Count > 0 ? f.Doc!.ItemText(arr.Items[^1]) : el?.Kind switch
            {
                "number" or "integer" => "0",
                "bool" => "false",
                "string" or "enum" => "\"\"",
                _ => "null"
            };
            Commit(f, f.Doc!.InsertItem(arr, arr.Items.Count, json), JsonDoc.PathOf(arr), "Add item", structural: true);
        }
    }

    // ── cell editors ──

    private void Cell(DataFile f, JNode v, FieldSchema? s, string? column, string label)
    {
        var path = JsonDoc.PathOf(v);
        var problem = DataValidation.CheckValue(f, v, s, column);
        // (cells also draw outside tables: a scalar list, a scalar root — TableSetBgColor would assert there)
        if (problem is { } pr && ImGui.TableGetColumnCount() > 0)
            ImGui.TableSetBgColor(ImGuiTableBgTarget.CellBg, EditorTheme.U32(pr.Error ? new Vector4(0.6f, 0.15f, 0.15f, 0.55f) : new Vector4(0.55f, 0.42f, 0.1f, 0.45f)));
        ImGui.SetNextItemWidth(-1);
        string editLabel = $"Set {label}";
        switch (v.Kind)
        {
            case JKind.True or JKind.False:
                {
                    bool b = v.Kind == JKind.True;
                    if (ImGui.Checkbox("##b", ref b))
                        Commit(f, f.Doc!.Replace(v, b ? "true" : "false"), path, editLabel);
                    break;
                }
            case JKind.Number:
                {
                    bool integer = s?.Kind == "integer" || v.Raw != null && !v.Raw.Contains('.') && !v.Raw.Contains('e') && s?.Kind != "number";
                    double d = v.Num;
                    double min = s?.Min ?? double.MinValue, max = s?.Max ?? double.MaxValue;
                    float speed = (float)Math.Max(integer ? 0.2 : 0.005, Math.Abs(d) * 0.005);
                    bool changed = DragDouble("##n", ref d, speed, min, max, integer ? "%.0f" : "%g");
                    if (changed)
                        Preview(f, f.Doc!.Replace(v, JsonDoc.Number(d, integer)), path, editLabel);
                    if (ImGui.IsItemDeactivatedAfterEdit())
                        FinishPending();
                    break;
                }
            case JKind.String:
                {
                    var choices = s?.Choices ?? (column != null && f.IdsFor(column) is { } ids ? ids.Ids.OrderBy(x => x, StringComparer.Ordinal).ToArray() : null);
                    if (choices != null && choices.Length <= 400)
                    {
                        if (ImGui.BeginCombo("##c", v.Str, ImGuiComboFlags.HeightLarge))
                        {
                            if (!choices.Contains(v.Str))
                                ImGui.Selectable(v.Str!, true);
                            foreach (var c in choices)
                                if (ImGui.Selectable(c, c == v.Str) && c != v.Str)
                                    Commit(f, f.Doc!.Replace(v, JsonDoc.Quote(c)), path, editLabel);
                            ImGui.Separator();
                            EditorTheme.Dim(s?.ChoicesFrom ?? "known ids");
                            ImGui.EndCombo();
                        }
                        if (ImGui.BeginPopupContextItem("##free"))
                        {
                            string t = v.Str!;
                            ImGui.SetNextItemWidth(200);
                            if (ImGui.InputText("##freetext", ref t, 512, ImGuiInputTextFlags.EnterReturnsTrue))
                            {
                                Commit(f, f.Doc!.Replace(v, JsonDoc.Quote(t)), path, editLabel);
                                ImGui.CloseCurrentPopup();
                            }
                            EditorTheme.Dim("type any value, Enter");
                            ImGui.EndPopup();
                        }
                    }
                    else
                    {
                        string t = v.Str!;
                        bool multiline = t.Length > 80 || t.Contains('\n');
                        if (ImGui.InputText("##s", ref t, 4096))
                            Preview(f, f.Doc!.Replace(v, JsonDoc.Quote(t)), path, editLabel);
                        if (ImGui.IsItemDeactivated())
                            FinishPending();
                        if (multiline && ImGui.IsItemHovered())
                            EditorTheme.TipNow(t);
                    }
                    break;
                }
            case JKind.Null:
                EditorTheme.Dim("null");
                break;
            default:
                if (ImGui.Selectable($"{v.Summary(40)}##nested"))
                {
                    _path = path;
                    _selRow = -1;
                }
                EditorTheme.Tooltip("Open");
                break;
        }
        if (problem is { } p2 && ImGui.IsItemHovered())
            EditorTheme.TipNow(p2.Message);
    }

    private static unsafe bool DragDouble(string id, ref double v, float speed, double min, double max, string format)
    {
        // no declared range: lo == hi == 0 means "unclamped" to ImGui (±double.MaxValue would overflow its range maths)
        bool ranged = min > double.MinValue && max < double.MaxValue && min < max;
        double x = v, lo = ranged ? min : 0, hi = ranged ? max : 0;
        bool changed = ImGui.DragScalar(id, ImGuiDataType.Double, (IntPtr)(&x), speed, (IntPtr)(&lo), (IntPtr)(&hi), format, ranged ? ImGuiSliderFlags.AlwaysClamp : ImGuiSliderFlags.None);
        if (changed)
            v = x;
        return changed;
    }

    // ═════════════════════════════════════════════════════════════════════
    //  context for Claude
    // ═════════════════════════════════════════════════════════════════════

    private string? ContextFor(EditorShell s, SimObject? n, object? obj)
    {
        if (!Focused || _file?.Doc == null || !ReferenceEquals(n, s.Selected) || !ReferenceEquals(obj, s.InspectedObject))
            return null;
        return ContextMarkdown(_file, CurrentRowPath(_file) ?? _path);
    }

    internal string ContextMarkdown(DataFile f, List<JSeg> path)
    {
        var sb = new StringBuilder();
        var node = f.Doc?.Resolve(path);
        var disp = node != null ? JsonDoc.DisplayPath(node) : JsonDoc.FormatPath(path);
        sb.AppendLine($"## Data: `{f.Rel}` › `{(disp.Length > 0 ? disp : "(whole file)")}`");
        sb.AppendLine();
        sb.AppendLine($"- Project: `{S.ProjectRoot}`");
        if (f.ClrType != null)
        {
            var owner = DataApply.Owner(f.ClrType);
            sb.AppendLine($"- Read by the game into `{f.ClrType.FullName}`{(owner != null ? $" (loader `{owner.Name}.Load()`)" : "")}");
            if (path.Count > 0 && path[0].Key != null && DataApply.LiveRoot(f, path[0].Key!, out var where) != null)
                sb.AppendLine($"- Live in the running game as `{where}`");
            if (SourceIndex.FindType(S, f.ClrType.Name) is { } decl)
                sb.AppendLine($"- Declared in `{FeatureUi.Where(S, decl.File, decl.Line)}`");
        }
        else if (f.ResourceType != null)
            sb.AppendLine($"- Resource class `{f.ResourceType.FullName}` (`Resources.Load<{f.ResourceType.Name}>(\"{ProjectPaths.Canonical(f.Path)}\")`)");
        var schema = f.SchemaAt(path);
        if (schema != null)
        {
            sb.AppendLine($"- Type here: `{schema.TypeLabel}`");
            var fields = schema.Props ?? schema.Element?.Props;
            if (fields != null)
            {
                sb.AppendLine("- Fields:");
                foreach (var (k, fs) in fields.Take(40))
                    sb.AppendLine($"  - `{k}`: {fs.TypeLabel}{(fs.Min != null || fs.Max != null ? $" [{fs.Min}..{fs.Max}]" : "")}{(fs.Choices != null && fs.Choices.Length <= 12 ? $" ∈ {{{string.Join(", ", fs.Choices)}}}" : "")}{(fs.Tooltip != null ? $" — {fs.Tooltip.Split('\n')[0]}" : "")}");
            }
        }
        if (node != null)
        {
            var text = f.Doc!.ItemText(node);
            if (text.Length > 8000)
                text = text[..8000] + "\n… (truncated)";
            sb.AppendLine();
            sb.AppendLine("```json");
            sb.AppendLine(text);
            sb.AppendLine("```");
        }
        sb.AppendLine();
        sb.AppendLine($"_Editor HTTP: `curl \"localhost:PORT/editor/data/get?file={Uri.EscapeDataString(f.Rel)}&path={Uri.EscapeDataString(disp)}\"`; set with `/editor/data/set?…&value=` (undo: `/editor/undo`)._");
        return sb.ToString();
    }

    // ═════════════════════════════════════════════════════════════════════
    //  HTTP: /editor/data/*
    // ═════════════════════════════════════════════════════════════════════

    private DataFile FileArg(IDictionary<string, string> q)
    {
        var p = EditorApiRoutes.Q(q, "file") ?? throw new ArgumentException("file= is required (project-relative, res://, absolute or a unique file name)");
        return Load(p);
    }

    private static List<JSeg> PathArg(IDictionary<string, string> q) => JsonDoc.ParsePath(EditorApiRoutes.Q(q, "path") ?? "");

    private static JsonObject SchemaJson(FieldSchema? s)
    {
        if (s == null)
            return new JsonObject { ["kind"] = "unknown" };
        var j = new JsonObject { ["kind"] = s.Kind, ["type"] = s.TypeLabel };
        if (s.Member != null)
            j["member"] = $"{s.Member.DeclaringType?.FullName}.{s.Member.Name}";
        if (s.Min != null)
            j["min"] = s.Min;
        if (s.Max != null)
            j["max"] = s.Max;
        if (s.SeenMin != null)
        {
            j["seenMin"] = s.SeenMin;
            j["seenMax"] = s.SeenMax;
        }
        if (s.Choices != null)
        {
            j["choices"] = new JsonArray(s.Choices.Select(c => (JsonNode)c).ToArray());
            j["choicesFrom"] = s.ChoicesFrom;
            j["exclusive"] = s.ChoicesExclusive;
        }
        if (s.Tooltip != null)
            j["tooltip"] = s.Tooltip;
        var fields = s.Props ?? s.Element?.Props;
        if (fields != null)
        {
            var o = new JsonObject();
            foreach (var (k, fs) in fields)
                o[k] = fs.TypeLabel;
            j["fields"] = o;
        }
        return j;
    }

    /// <summary><c>value=</c>: JSON (<c>151</c>, <c>"x"</c>, <c>true</c>, <c>{…}</c>) or, when it doesn't parse, plain text.</summary>
    private static string ValueArg(IDictionary<string, string> q)
    {
        var v = EditorApiRoutes.Q(q, "value") ?? EditorApiRoutes.Q(q, "json") ?? throw new ArgumentException("value= is required");
        try
        {
            JsonDoc.Parse(v);
            return v.Trim();
        }
        catch { return JsonDoc.Quote(v); }
    }

    // ═════════════════════════════════════════════════════════════════════
    //  [wyrdmark-editor] C# round trip, diff against the reference copy
    // ═════════════════════════════════════════════════════════════════════

    private DataRoundTrip.Result? RoundTrip(DataFile f)
    {
        if (_rtVersion != f.Version || !ReferenceEquals(_rtFile, f))
        {
            _rt = DataRoundTrip.Check(f);
            _rtVersion = f.Version;
            _rtFile = f;
        }
        return _rt;
    }

    private void RoundTripChip(DataFile f)
    {
        var r = RoundTrip(f);
        if (r == null)
            return;
        _chipRow = true;
        if (r.Error != null)
        {
            if (FeatureUi.Chip($"{Icons.Error} C# read fails", EditorTheme.Err, true, r.Error))
                ImGui.OpenPopup("##rt");
        }
        else if (r.Equal)
        {
            EditorTheme.Colored(EditorTheme.Ok, $"{Icons.Check} round trip");
            EditorTheme.Tooltip($"Read into {r.Type} with the game's JSON options and written back: JSON-equal ({r.Ms:0.0} ms) — every key has a C# member, every value fits its type");
        }
        else if (FeatureUi.Chip($"{Icons.Warning} round trip: {r.Diffs.Count}", EditorTheme.Warn, true, $"Read into {r.Type} and written back, {r.Diffs.Count} value(s) differ (keys no member keeps, values the types change). Click for the list"))
            ImGui.OpenPopup("##rt");
        if (ImGui.BeginPopup("##rt"))
        {
            if (r.Error != null)
                EditorTheme.Colored(EditorTheme.Err, r.Error);
            foreach (var (path, file, back) in r.Diffs.Take(100))
                if (ImGui.Selectable($"{path}: {file}  →  {back}##rt{path}"))
                {
                    try
                    {
                        OpenFile(f.Path, path);
                    }
                    catch { }
                    ImGui.CloseCurrentPopup();
                }
            ImGui.EndPopup();
        }
    }

    /// <summary>The reference copy of a file: a folder chosen here (data/reference?dir=), else the game source's.</summary>
    private string? RefFile(DataFile f)
    {
        if (_refDir != null)
        {
            var p = Path.Combine(_refDir, Path.GetFileName(f.Path));
            return File.Exists(p) ? p : null;
        }
        try
        {
            return f.Source?.ReferenceFile(f.Path) is { } r && File.Exists(r) ? r : null;
        }
        catch { return null; }
    }

    private List<DataDiff.Change> DiffOf(DataFile f, string refFile, bool force = false)
    {
        if (!force && _diff != null && _diffVersion == f.Version && ReferenceEquals(_diffFile, f) && _diffRef == refFile)
            return _diff;
        var opts = new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
        var ours = JsonNode.Parse(f.Text, documentOptions: opts);
        var theirs = JsonNode.Parse(File.ReadAllText(refFile), documentOptions: opts);
        _diff = DataDiff.Compare(ours, theirs);
        _diffVersion = f.Version;
        _diffFile = f;
        _diffRef = refFile;
        return _diff;
    }

    private void DiffChip(DataFile f)
    {
        var rf = RefFile(f);
        var src = f.Source;
        if (rf == null && src?.CanRefreshReference != true && _refDir == null)
            return;
        if (_chipRow)
            ImGui.SameLine();
        _chipRow = true;
        if (rf == null)
        {
            if (FeatureUi.Chip("no reference", EditorTheme.TextDim, true, src?.CanRefreshReference == true ? $"No reference copy of this file yet: export it from {src.Name}" : "The reference folder has no file of this name"))
                _diffOn = !_diffOn;
        }
        else
        {
            var changes = DiffOf(f, rf);
            string tip = $"Diff against {rf} (rows matched by id). Click to show the list";
            if (changes.Count == 0)
            {
                if (FeatureUi.Chip($"{Icons.Check} = reference", EditorTheme.Ok, _diffOn, tip))
                    _diffOn = !_diffOn;
            }
            else if (FeatureUi.Chip($"≠ reference: {changes.Count}", EditorTheme.Link, _diffOn, tip))
                _diffOn = !_diffOn;
        }
        if (src?.CanRefreshReference == true)
        {
            ImGui.SameLine();
            bool busy = _refreshTask is { IsCompleted: false };
            ImGui.BeginDisabled(busy);
            if (ImGui.SmallButton(busy ? "exporting…" : "Refresh reference"))
                StartRefresh(src);
            ImGui.EndDisabled();
            EditorTheme.Tooltip($"{src.Name}: export the reference copies again (from the original game). {_refreshNote}");
        }
    }

    private void StartRefresh(IDataTableSource? src)
    {
        if (src == null || !src.CanRefreshReference || _refreshTask is { IsCompleted: false })
            return;
        _refreshNote = "exporting…";
        _refreshTask = Task.Run(() =>
        {
            try
            {
                var r = src.RefreshReference(m => _refreshNote = m);
                _refreshNote = r ?? "done";
                return r;
            }
            catch (Exception e) { _refreshNote = $"failed: {e.Message}"; return null; }
            finally { _diffVersion = -1; }
        });
    }

    /// <summary>Put the reference's value at a changed path into our file (one undo step; applied to the running game).</summary>
    private DataEditCommand? TakeTheirs(DataFile f, DataDiff.Change c)
    {
        if (c.Kind != "changed" || c.TheirValue == null || f.Doc == null)
            return null;
        var path = JsonDoc.ParsePath(c.Path);
        var n = f.Doc.Resolve(path);
        if (n == null)
            return null;
        var idx = JsonDoc.PathOf(n);
        return Commit(f, f.Doc.Replace(n, c.TheirValue.ToJsonString()), idx, $"Take reference {c.Path}");
    }

    private void DiffView(DataFile f)
    {
        var rf = RefFile(f);
        float h = MathF.Min(ImGui.GetContentRegionAvail().Y * 0.4f, 260);
        ImGui.BeginChild("##diff", new Vector2(0, h), ImGuiChildFlags.Borders);
        if (rf == null)
        {
            EditorTheme.Hint(_refreshNote.Length > 0 ? _refreshNote : "No reference copy of this file.");
            ImGui.EndChild();
            return;
        }
        var changes = DiffOf(f, rf);
        EditorTheme.Dim($"{changes.Count} difference(s) vs {rf}");
        if (changes.Count > 0 && ImGui.BeginTable("##dt", 4, ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.BordersInnerV | ImGuiTableFlags.ScrollY))
        {
            ImGui.TableSetupColumn("path");
            ImGui.TableSetupColumn("ours");
            ImGui.TableSetupColumn("reference");
            ImGui.TableSetupColumn("", ImGuiTableColumnFlags.WidthFixed, 70);
            ImGui.TableHeadersRow();
            int i = 0;
            foreach (var c in changes.Take(1000))
            {
                ImGui.TableNextRow();
                ImGui.TableSetColumnIndex(0);
                if (ImGui.Selectable($"{c.Path}##d{i}", false, ImGuiSelectableFlags.SpanAllColumns | ImGuiSelectableFlags.AllowOverlap))
                {
                    try
                    {
                        OpenFile(f.Path, c.Path);
                        _diffOn = true;
                    }
                    catch { }
                }
                ImGui.TableSetColumnIndex(1);
                EditorTheme.Colored(c.Kind.Contains("theirs") ? EditorTheme.TextDim : EditorTheme.Warn, c.Ours);
                ImGui.TableSetColumnIndex(2);
                EditorTheme.Colored(c.Kind.Contains("ours") ? EditorTheme.TextDim : EditorTheme.Link, c.Theirs);
                ImGui.TableSetColumnIndex(3);
                if (c.Kind == "changed" && ImGui.SmallButton($"take##t{i}"))
                    TakeTheirs(f, c);
                else if (c.Kind != "changed")
                    EditorTheme.Dim(c.Kind);
                i++;
            }
            ImGui.EndTable();
        }
        ImGui.EndChild();
    }

    private JsonObject HandleApi(EditorShell s, string cmd, IDictionary<string, string> q)
    {
        switch (cmd)
        {
            case "" or "files":
                {
                    var arr = new JsonArray();
                    foreach (var p in Files())
                    {
                        var o = new JsonObject { ["path"] = p, ["rel"] = CreationSites.Relative(p, S.ProjectRoot) };
                        if (_open.TryGetValue(p, out var df))
                        {
                            o["type"] = df.ClrType?.FullName ?? df.ResourceType?.FullName;
                            o["dirty"] = df.Dirty;
                        }
                        arr.Add(o);
                    }
                    return new JsonObject { ["files"] = arr, ["count"] = arr.Count };
                }
            case "open" or "show":
                {
                    var f = FileArg(q);
                    if (EditorApiRoutes.Q(q, "path") is { Length: > 0 } want && f.Doc?.Resolve(JsonDoc.ParsePath(want)) == null)
                        throw new ArgumentException($"nothing at '{want}' in {f.Rel}");
                    OpenFile(f.Path, EditorApiRoutes.Q(q, "path"));
                    return new JsonObject { ["file"] = f.Rel, ["path"] = JsonDoc.FormatPath(_path), ["selectedRow"] = _selRow };
                }
            case "get":
                {
                    var f = FileArg(q);
                    if (f.Doc == null)
                        throw new InvalidOperationException(f.Error ?? "unreadable");
                    var path = PathArg(q);
                    var n = f.Doc.Resolve(path) ?? throw new ArgumentException($"nothing at '{JsonDoc.FormatPath(path)}' in {f.Rel}");
                    var j = new JsonObject
                    {
                        ["file"] = f.Rel,
                        ["path"] = JsonDoc.DisplayPath(n),
                        ["indexPath"] = JsonDoc.FormatPath(JsonDoc.PathOf(n)),
                        ["kind"] = n.Kind.ToString().ToLowerInvariant(),
                        ["value"] = n.ToNode(),
                        ["schema"] = SchemaJson(f.SchemaAt(JsonDoc.PathOf(n))),
                        ["dirty"] = f.Dirty,
                        ["clrType"] = f.ClrType?.FullName ?? f.ResourceType?.FullName,
                    };
                    if (n.Kind is JKind.Object or JKind.Array && EditorApiRoutes.B(q, "keys"))
                        j["keys"] = n.Kind == JKind.Object ? new JsonArray(n.Props!.Select(p => (JsonNode)p.Key).ToArray()) : n.Items!.Count;
                    var live = DataApply.ReadLive(f, JsonDoc.PathOf(n), out bool found);
                    j["live"] = live?.DeepClone();
                    j["liveFound"] = found;
                    var onDisk = JsonDoc.Parse(File.ReadAllText(f.Path)).Resolve(JsonDoc.PathOf(n));
                    j["onDisk"] = onDisk?.ToNode();
                    return j;
                }
            case "set":
                {
                    var f = FileArg(q);
                    if (f.Doc == null)
                        throw new InvalidOperationException(f.Error ?? "unreadable");
                    var path = PathArg(q);
                    var n = f.Doc.Resolve(path) ?? throw new ArgumentException($"nothing at '{JsonDoc.FormatPath(path)}'");
                    var idxPath = JsonDoc.PathOf(n);
                    var old = n.ToNode()?.DeepClone();
                    var json = ValueArg(q);
                    bool save = !(EditorApiRoutes.Q(q, "save") is "0" or "false");
                    bool auto = _autoSave;
                    _autoSave = save;
                    DataEditCommand ec;
                    try
                    {
                        ec = Commit(f, f.Doc.Replace(n, json), idxPath, $"Set {JsonDoc.DisplayPath(n)}");
                    }
                    finally { _autoSave = auto; }
                    var after = f.Doc!.Resolve(idxPath);
                    var res = ec.LastResult;
                    return new JsonObject
                    {
                        ["file"] = f.Rel,
                        ["path"] = after != null ? JsonDoc.DisplayPath(after) : JsonDoc.FormatPath(idxPath),
                        ["old"] = old,
                        ["new"] = after?.ToNode(),
                        ["saved"] = !f.Dirty,
                        ["applied"] = res?.Mode,
                        ["note"] = res?.Note,
                        ["live"] = res?.Live?.DeepClone(),
                        ["undo"] = s.Undo.History.Count,
                        ["problems"] = new JsonArray(DataValidation.Check(f, 20).Select(p => (JsonNode)$"{p.Path}: {p.Message}").ToArray()),
                    };
                }
            case "insert":
                {
                    var f = FileArg(q);
                    var path = PathArg(q);
                    var n = f.Doc?.Resolve(path) ?? throw new ArgumentException("nothing at that path");
                    var json = ValueArg(q);
                    string text = n.Kind == JKind.Array ? f.Doc!.InsertItem(n, EditorApiRoutes.I(q, "index") ?? n.Count, json)
                        : n.Kind == JKind.Object ? f.Doc!.InsertProp(n, EditorApiRoutes.I(q, "index") ?? n.Count, EditorApiRoutes.Q(q, "key") ?? throw new ArgumentException("key= is required for an object"), json)
                        : throw new ArgumentException("insert into an array or an object");
                    var ec = Commit(f, text, JsonDoc.PathOf(n), $"Insert into {JsonDoc.DisplayPath(n)}", structural: true);
                    return new JsonObject { ["file"] = f.Rel, ["count"] = f.Doc!.Resolve(JsonDoc.PathOf(n))?.Count, ["applied"] = ec.LastResult?.Mode, ["note"] = ec.LastResult?.Note, ["undo"] = s.Undo.History.Count };
                }
            case "duplicate":
                {
                    var f = FileArg(q);
                    var n = f.Doc?.Resolve(PathArg(q)) ?? throw new ArgumentException("nothing at that path");
                    var parent = n.Parent ?? throw new ArgumentException("the root can't be duplicated");
                    var tablePath = JsonDoc.PathOf(parent);
                    string text;
                    if (parent.Kind == JKind.Array)
                    {
                        var itemText = f.Doc!.ItemText(n);
                        if (n.Id is { } id)
                        {
                            var tmp = JsonDoc.Parse(itemText);
                            itemText = tmp.Replace(tmp.Root.Get("id")!, JsonDoc.Quote(EditorApiRoutes.Q(q, "id") ?? UniqueId(id, parent.Items!.Select(i => i.Id).Where(x => x != null)!)));
                        }
                        text = f.Doc.InsertItem(parent, parent.Items!.IndexOf(n) + 1, itemText);
                    }
                    else
                    {
                        var key = parent.Props!.First(p => ReferenceEquals(p.Value, n)).Key;
                        text = f.Doc!.DuplicateProp(parent, key, EditorApiRoutes.Q(q, "key") ?? UniqueId(key, parent.Props!.Select(p => p.Key)));
                    }
                    var ec = Commit(f, text, tablePath, $"Duplicate {JsonDoc.DisplayPath(n)}", structural: true);
                    return new JsonObject { ["file"] = f.Rel, ["count"] = f.Doc!.Resolve(tablePath)?.Count, ["applied"] = ec.LastResult?.Mode, ["undo"] = s.Undo.History.Count };
                }
            case "delete":
                {
                    var f = FileArg(q);
                    var n = f.Doc?.Resolve(PathArg(q)) ?? throw new ArgumentException("nothing at that path");
                    var parent = n.Parent ?? throw new ArgumentException("the root can't be deleted");
                    var text = parent.Kind == JKind.Array ? f.Doc!.RemoveItem(parent, parent.Items!.IndexOf(n)) : f.Doc!.RemoveProp(parent, parent.Props!.First(p => ReferenceEquals(p.Value, n)).Key);
                    var tablePath = JsonDoc.PathOf(parent);
                    var ec = Commit(f, text, tablePath, $"Delete {JsonDoc.DisplayPath(n)}", structural: true);
                    return new JsonObject { ["file"] = f.Rel, ["count"] = f.Doc!.Resolve(tablePath)?.Count, ["applied"] = ec.LastResult?.Mode, ["undo"] = s.Undo.History.Count };
                }
            case "move":
                {
                    var f = FileArg(q);
                    var n = f.Doc?.Resolve(PathArg(q)) ?? throw new ArgumentException("nothing at that path");
                    if (n.Parent is not { Kind: JKind.Array } arr)
                        throw new ArgumentException("only array items move");
                    int to = EditorApiRoutes.I(q, "to") ?? throw new ArgumentException("to= is required");
                    Commit(f, f.Doc!.MoveItem(arr, arr.Items!.IndexOf(n), to), JsonDoc.PathOf(arr), "Move row", structural: true);
                    return new JsonObject { ["file"] = f.Rel, ["undo"] = s.Undo.History.Count };
                }
            case "validate":
                {
                    var f = FileArg(q);
                    var probs = DataValidation.Check(f);
                    return new JsonObject
                    {
                        ["file"] = f.Rel,
                        ["errors"] = probs.Count(p => p.Error),
                        ["warnings"] = probs.Count(p => !p.Error),
                        ["problems"] = new JsonArray(probs.Take(200).Select(p => (JsonNode)new JsonObject { ["path"] = p.Path, ["error"] = p.Error, ["message"] = p.Message }).ToArray()),
                    };
                }
            case "schema":
                {
                    var f = FileArg(q);
                    var j = SchemaJson(f.SchemaAt(PathArg(q)));
                    j["file"] = f.Rel;
                    j["clrType"] = f.ClrType?.FullName;
                    j["resourceType"] = f.ResourceType?.FullName;
                    j["match"] = Math.Round(f.MatchScore, 3);
                    if (f.ClrType != null && DataApply.Owner(f.ClrType) is { } owner)
                        j["loader"] = owner.FullName;
                    return j;
                }
            case "context":
                {
                    var f = FileArg(q);
                    return new JsonObject { ["markdown"] = ContextMarkdown(f, f.Doc?.Resolve(PathArg(q)) is { } n ? JsonDoc.PathOf(n) : PathArg(q)) };
                }
            case "save":
                {
                    var f = FileArg(q);
                    f.Save();
                    return new JsonObject { ["file"] = f.Rel, ["saved"] = true };
                }
            case "revert":
                {
                    var f = FileArg(q);
                    var before = f.Text;
                    var disk = File.ReadAllText(f.Path);
                    Commit(f, disk, new List<JSeg>(), "Revert " + Path.GetFileName(f.Path), structural: true, before: before);
                    return new JsonObject { ["file"] = f.Rel };
                }
            case "focus":
                Focus();
                return new JsonObject { ["focused"] = "data" };
            case "roundtrip":
                {
                    var f = FileArg(q);
                    var r = DataRoundTrip.Check(f) ?? throw new InvalidOperationException($"{f.Rel}: no C# type reads this file");
                    return new JsonObject
                    {
                        ["file"] = f.Rel,
                        ["type"] = r.Type,
                        ["equal"] = r.Equal,
                        ["error"] = r.Error,
                        ["ms"] = Math.Round(r.Ms, 2),
                        ["source"] = f.Source?.Name,
                        ["diffs"] = new JsonArray(r.Diffs.Take(200).Select(d => (JsonNode)new JsonObject { ["path"] = d.Path, ["file"] = d.File, ["roundTrip"] = d.RoundTrip }).ToArray()),
                        ["count"] = r.Diffs.Count,
                    };
                }
            case "diff":
                {
                    var f = FileArg(q);
                    var refFile = EditorApiRoutes.Q(q, "ref") ?? RefFile(f) ?? throw new InvalidOperationException($"{f.Rel}: no reference copy (data/reference?dir=, or the game's IDataTableSource.ReferenceFile)");
                    var changes = DiffOf(f, refFile, force: true);
                    return new JsonObject
                    {
                        ["file"] = f.Rel,
                        ["reference"] = refFile,
                        ["count"] = changes.Count,
                        ["kinds"] = new JsonObject(changes.GroupBy(c => c.Kind).Select(g => new KeyValuePair<string, JsonNode?>(g.Key, g.Count()))),
                        ["changes"] = new JsonArray(changes.Take(EditorApiRoutes.I(q, "limit") ?? 200).Select(c => (JsonNode)new JsonObject { ["path"] = c.Path, ["kind"] = c.Kind, ["ours"] = c.Ours, ["theirs"] = c.Theirs }).ToArray()),
                    };
                }
            case "take":
                {
                    var f = FileArg(q);
                    var refFile = EditorApiRoutes.Q(q, "ref") ?? RefFile(f) ?? throw new InvalidOperationException("no reference copy");
                    var path = EditorApiRoutes.Q(q, "path") ?? throw new ArgumentException("take?file=&path= (a changed value)");
                    var c = DiffOf(f, refFile, force: true).FirstOrDefault(x => x.Path == path) ?? throw new ArgumentException($"no difference at '{path}'");
                    var ec = TakeTheirs(f, c) ?? throw new InvalidOperationException($"'{path}' ({c.Kind}) can't be taken over in place");
                    return new JsonObject { ["file"] = f.Rel, ["path"] = path, ["applied"] = ec.LastResult?.Mode, ["note"] = ec.LastResult?.Note, ["undo"] = s.Undo.History.Count };
                }
            case "reference":
                {
                    if (EditorApiRoutes.Q(q, "dir") is { } d)
                    {
                        _refDir = Path.GetFullPath(d);
                        _diffVersion = -1;
                    }
                    if (EditorApiRoutes.B(q, "clear"))
                    {
                        _refDir = null;
                        _diffVersion = -1;
                    }
                    if (EditorApiRoutes.B(q, "refresh"))
                        StartRefresh(_file?.Source ?? S.WorldTools.DataSources.FirstOrDefault(x => x.CanRefreshReference));
                    return new JsonObject
                    {
                        ["dir"] = _refDir,
                        ["refreshing"] = _refreshTask is { IsCompleted: false },
                        ["note"] = _refreshNote,
                        ["sources"] = new JsonArray(S.WorldTools.DataSources.Select(x => (JsonNode)new JsonObject { ["name"] = x.Name, ["canRefresh"] = x.CanRefreshReference, ["folders"] = new JsonArray(x.Folders.Select(fo => (JsonNode)fo).ToArray()) }).ToArray()),
                    };
                }
            default:
                throw new ArgumentException($"unknown data endpoint '{cmd}' (files get set insert duplicate delete move validate schema open context save revert roundtrip diff take reference)");
        }
    }
}
