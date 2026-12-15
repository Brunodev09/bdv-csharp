using System.Numerics;
using System.Text;
using System.Text.Json.Nodes;
using ImGuiNET;

namespace BdvEngine.Editor;

/// <summary>
/// Code navigation: symbol search (types and members, project and engine), go to definition, find references, the
/// outline of the file shown in Source, the symbols used on its current line (type + doc), and "What uses this?" for
/// the selected node (its component/script types and the method that built it). Backed by Roslyn
/// (<see cref="CodeNav"/>); every result opens in the Source panel.
/// </summary>
[EditorPanel("Code", 40, openByDefault: false, Dock = DockArea.Bottom)]
internal sealed class CodePanel : FeaturePanel
{
    protected override string Title => "Code###bdv_code";
    protected override Vector2 Padding => new(6, 6);

    private enum Tab
    {
        Search, References, Outline, Line, Uses
    }
    private Tab _tab = Tab.Search, _wantTab = (Tab)(-1);

    // search
    private string _query = "", _sentQuery = "";
    private Task<JsonObject>? _searchTask;
    private JsonArray _symbols = new();
    private double _typedAt;
    private readonly FeatureUi.ListNav _searchNav = new();
    private bool _focusSearch;

    // references
    private Task<JsonObject>? _refsTask;
    private string _refsLabel = "";
    private JsonObject? _refs;
    private string _refsFilter = "";
    private bool _refsEngine;
    private readonly FeatureUi.ListNav _refsNav = new();

    // outline
    private string? _outlineFile;
    private DateTime _outlineStamp;
    private Task<JsonObject>? _outlineTask;
    private JsonArray _outline = new();
    private string _outlineFilter = "";
    private readonly FeatureUi.ListNav _outlineNav = new();
    private (string? File, int Line) _outlineFollow;

    // line (hover)
    private (string? File, int Line) _lineKey;
    private Task<JsonObject>? _lineTask;
    private JsonArray _lineSymbols = new();

    // uses (selection)
    private object? _usesFor;
    private List<(string Label, string Symbol, string Kind)> _usesCandidates = new();
    private readonly Dictionary<string, Task<JsonObject>> _usesCounts = new();

    private JsonObject? _status;
    private double _statusAt = -10;

    public CodePanel(EditorShell s) : base(s)
    {
        EditorApiRoutes.Register("code", HandleApi,
            "status | symbols?q=&limit= | def?symbol= (or file=&line=&col=) &show=1 | refs?symbol=&engine=1&limit= | outline?file= | hover?file=&line=&col=|word= | line?file=&line= | uses?path=");
        EditorContextHooks.Providers.Add(ContextFor);
        // the Source panel: hover a name for its signature and docs, Ctrl/Cmd+click it to go to its definition
        S.Source.HoverInfo = HoverText;
        S.Source.CtrlClick = spot => { GoToDefinitionAt(spot); return true; };
        S.Source.References = FindReferencesAt;   // [editor-save] Shift+F12 in the code editor
        // the Inspector: "What uses this?" for the selection
        InspectorActions.Register(new InspectorAction($"{Icons.Search} Uses",
            "What uses this? The selection's script/component types, linked objects and the method that built it, with their references (Code panel)",
            (_, n, o) => n != null || o != null, (_, _, _) => ShowUses()));
    }

    /// <summary>Open the "What uses this?" tab for the current selection.</summary>
    public void ShowUses()
    {
        Focus();
        _wantTab = Tab.Uses;
        _usesFor = null;
    }

    // ── Source panel hooks ──
    private readonly Dictionary<(string File, int Line, int Col), Task<JsonObject>> _hover = new();

    private readonly Dictionary<(string File, int Line, int Col), string?> _tsHover = new();

    private string? HoverText(SourceSpot spot)
    {
        if (TsNav.IsTs(spot.File))
        {
            // a TypeScript script: its declarations by text (the Roslyn service reads C# only)
            var k = (spot.File, spot.Line, spot.Column);
            if (!_tsHover.TryGetValue(k, out var tip))
            {
                if (_tsHover.Count > 256)
                    _tsHover.Clear();
                _tsHover[k] = tip = TsNav.Hover(S, spot);
            }
            return tip;
        }
        if (!spot.File.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            return null;
        CodeNav.Warm(S);
        var key = (spot.File, spot.Line, spot.Column);
        if (!_hover.TryGetValue(key, out var t))
        {
            if (_hover.Count > 256)
                _hover.Clear();
            _hover[key] = t = CodeNav.Async(S, new JsonObject { ["cmd"] = "hover", ["file"] = spot.File, ["line"] = spot.Line, ["col"] = spot.Column, ["word"] = spot.Word });
        }
        if (!t.IsCompleted)
            return $"{spot.Word}  {FeatureUi.Spinner}";
        var r = t.Result;
        if (r["found"]?.GetValue<bool>() != true)
        {
            // a TypeScript class used from C#: the C# index doesn't have it (its C# twin is generated under obj/)
            var k = (spot.File, spot.Line, spot.Column);
            if (!_tsHover.TryGetValue(k, out var tsTip))
            {
                if (_tsHover.Count > 256)
                    _tsHover.Clear();
                _tsHover[k] = tsTip = SourceIndex.FindType(S, spot.Word) is { } ts && TsNav.IsTs(ts.File) ? TsNav.Hover(S, spot with
                {
                    File = ts.File,
                    Line = 0
                }) : null;
            }
            if (tsTip != null)
                return tsTip;
            return r["ok"]?.GetValue<bool>() == false ? $"{spot.Word}: {r["error"]}" : null;
        }
        var sb = new StringBuilder();
        var display = r["display"]?.ToString() ?? spot.Word;
        var kind = r["kind"]?.ToString() ?? "";
        if (kind.Length > 0 && !display.StartsWith(kind + " ", StringComparison.Ordinal))
            sb.Append(kind).Append("  ");
        sb.Append(display);
        if (r["type"] is { } ty && r["kind"]?.ToString() is "local" or "parameter" or "field" or "property")
            sb.Append("  : ").Append(ty);
        if (r["doc"] is { } doc)
            sb.Append("\n\n").Append(doc);
        if (r["file"] is { } f)
        {
            var where = FeatureUi.Where(S, f.ToString(), r["line"]?.GetValue<int>() ?? 0);
            var shown = EngineSourcePaths.Relative(where) is { } engineFile ? "engine: " + engineFile : where;
            sb.Append("\n\n").Append(shown);
        }
        // a TypeScript class (its C# twin is compiled from obj/tsnet, outside the index): where it is declared in its .ts
        else if (kind is "class" or "enum" or "interface" or "struct" && SourceIndex.FindType(S, spot.Word) is { } ts && TsNav.IsTs(ts.File))
            sb.Append("\n\n").Append(FeatureUi.Where(S, ts.File, ts.Line)).Append("  (TypeScript)");
        else if (r["assembly"] is { } asm)
            sb.Append("\n\nfrom ").Append(asm);
        return sb.ToString();
    }

    private void GoToDefinitionAt(SourceSpot spot)
    {
        if (TsNav.IsTs(spot.File))
        {
            if (TsNav.Definition(S, spot) is { } at)
                S.Source.Show(at.File, at.Line);
            else
                S.Notify($"No declaration of {spot.Word} found", EditorTheme.Warn);
            return;
        }
        if (!spot.File.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            return;
        _pendingDef = CodeNav.Async(S, new JsonObject { ["cmd"] = "def", ["file"] = spot.File, ["line"] = spot.Line, ["col"] = spot.Column, ["word"] = spot.Word });
        _pendingWord = spot.Word;
        S.Notify($"Going to the definition of {spot.Word}…");
    }

    /// <summary>Show references of a symbol ("Type.Member") — callable from other panels.</summary>
    public void FindReferences(string symbol, string? label = null)
    {
        Focus();
        _wantTab = Tab.References;
        _refsLabel = label ?? symbol;
        _refs = null;
        _refsNav.Index = -1;
        _refsTask = CodeNav.Async(S, new JsonObject { ["cmd"] = "refs", ["symbol"] = symbol, ["engine"] = _refsEngine });
    }

    /// <summary>[editor-save] References of the name at a spot in the code editor (Shift+F12).</summary>
    public void FindReferencesAt(SourceSpot spot)
    {
        Focus();
        _wantTab = Tab.References;
        _refsLabel = spot.Word;
        _refs = null;
        _refsNav.Index = -1;
        _refsTask = CodeNav.Async(S, new JsonObject { ["cmd"] = "refs", ["file"] = spot.File, ["line"] = spot.Line, ["col"] = spot.Column, ["word"] = spot.Word, ["engine"] = _refsEngine });
    }

    public void GoToDefinition(string symbol)
    {
        var t = CodeNav.Async(S, new JsonObject { ["cmd"] = "def", ["symbol"] = symbol });
        _pendingDef = t;
        _pendingWord = null;
    }
    private Task<JsonObject>? _pendingDef;
    private string? _pendingWord;   // the name Ctrl+clicked (a class the C# index doesn't have: a TypeScript script's)

    protected override void Tick()
    {
        if (Open)
            CodeNav.Warm(S);
        if (_pendingDef is { IsCompleted: true } pd)
        {
            _pendingDef = null;
            var r = pd.Result;
            var word = _pendingWord;
            _pendingWord = null;
            if (r["definitions"] is JsonArray { Count: > 0 } defs && defs[0]?["file"] is { } f)
                S.Source.Show(f.ToString(), defs[0]!["line"]!.GetValue<int>());
            // a TypeScript class used from C# (its C# twin is generated under obj/, outside the index): its .ts
            else if (word != null && SourceIndex.FindType(S, word) is { } ts && TsNav.IsTs(ts.File))
                S.Source.Show(ts.File, ts.Line);
            else
                S.Notify($"No definition found ({r["error"] ?? "not in source"})", EditorTheme.Warn);
        }
    }

    protected override void DrawPanel()
    {
        StatusLine();
        if (ImGui.BeginTabBar("##codetabs", ImGuiTabBarFlags.FittingPolicyScroll))
        {
            TabItem("Search", Tab.Search, "Find a type or member by name (project first, then the engine). Enter opens it; Ctrl+Enter finds its references.");
            TabItem(_refs != null ? $"References ({_refs["count"]})" : "References", Tab.References, "Where the symbol is used. Click a line to show it in Source.");
            TabItem("Outline", Tab.Outline, "Types and members of the file in the Source panel.");
            TabItem("Line", Tab.Line, "What each name on the Source panel's current line is: type, documentation, declaration.");
            TabItem("What uses this?", Tab.Uses, "For the selected node: its components' and scripts' types, linked objects and the method that built it — with their references.");
            ImGui.EndTabBar();
        }
        _wantTab = (Tab)(-1);
        switch (_tab)
        {
            case Tab.Search:
                SearchTab();
                break;
            case Tab.References:
                RefsTab();
                break;
            case Tab.Outline:
                OutlineTab();
                break;
            case Tab.Line:
                LineTab();
                break;
            case Tab.Uses:
                UsesTab();
                break;
        }
    }

    private void TabItem(string label, Tab t, string tip)
    {
        var flags = _wantTab == t ? ImGuiTabItemFlags.SetSelected : ImGuiTabItemFlags.None;
        if (FeatureUi.BeginTabItem($"{label}###tab{t}", flags))
        {
            _tab = t;
            ImGui.EndTabItem();
        }
        EditorTheme.Tooltip(tip);
    }

    private void StatusLine()
    {
        if (ImGui.GetTime() - _statusAt > 1.0)
        {
            _statusAt = ImGui.GetTime();
            try
            {
                _status = CodeNav.Status(S);
            }
            catch (Exception e) { _status = new JsonObject { ["error"] = e.Message }; }
        }
        var st = _status;
        if (st == null)
            return;
        if (st["error"] is { } err && err.ToString().Length > 0)
        {
            EditorTheme.Colored(EditorTheme.Err, $"{Icons.Error} {err}");
            return;
        }
        if (st["ready"]?.GetValue<bool>() == true)
        {
            EditorTheme.Dim($"{Icons.Check} {st["projectFiles"]} project + {st["engineFiles"]} engine files indexed in {st["indexMs"]} ms");
            EditorTheme.Tooltip($"Roslyn {st["roslyn"]} · the index follows file saves (re-parsed on the next query)");
        }
        else
            EditorTheme.Colored(EditorTheme.Warn, $"{FeatureUi.Spinner} {st["state"] ?? (st["indexing"]?.GetValue<bool>() == true ? "indexing…" : "starting…")}");
    }

    // ═════════════════════════════════════════════════════════════════════
    //  search
    // ═════════════════════════════════════════════════════════════════════

    private void SearchTab()
    {
        if (FeatureUi.SearchBox("##csearch", "type or member (CamelCase initials work: CM → CharacterModels)", ref _query, -1, _focusSearch))
            _typedAt = ImGui.GetTime();
        _focusSearch = false;
        bool inputFocused = ImGui.IsItemActive() || ImGui.IsItemFocused();
        if (_query != _sentQuery && ImGui.GetTime() - _typedAt > 0.12 && _searchTask == null)
        {
            _sentQuery = _query;
            _searchTask = _query.Trim().Length == 0 ? null : CodeNav.Async(S, new JsonObject { ["cmd"] = "symbols", ["q"] = _query, ["limit"] = 200 });
            if (_query.Trim().Length == 0)
                _symbols = new JsonArray();
        }
        if (_searchTask is { IsCompleted: true } t)
        {
            _searchTask = null;
            _symbols = t.Result["symbols"] as JsonArray ?? new JsonArray();
            if (t.Result["ok"]?.GetValue<bool>() == false)
                S.Notify($"Symbol search: {t.Result["error"]}", EditorTheme.Err);
            _searchNav.Index = _symbols.Count > 0 ? 0 : -1;
        }
        if (_searchTask != null)
        {
            ImGui.SameLine();
            EditorTheme.Dim(FeatureUi.Spinner);
        }

        ImGui.BeginChild("##syms", Vector2.Zero, ImGuiChildFlags.None);
        bool focused = ImGui.IsWindowFocused() || inputFocused;
        bool enter = _searchNav.Handle(_symbols.Count, focused);
        if (_symbols.Count == 0)
        {
            if (_query.Length > 0 && _searchTask == null)
                EditorTheme.Hint("No symbols match.");
            else if (_query.Length == 0)
                EditorTheme.Hint("Type a name. Results open in Source; right-click for references.");
        }
        float rowH = ImGui.GetTextLineHeightWithSpacing();
        FeatureUi.Clipped(_symbols.Count, rowH, i =>
        {
            var o = _symbols[i]!.AsObject();
            SymbolRow(o, i, _searchNav);
        }, _searchNav);
        if (enter && _searchNav.Index >= 0 && _searchNav.Index < _symbols.Count)
        {
            var o = _symbols[_searchNav.Index]!.AsObject();
            if (ImGui.GetIO().KeyCtrl || ImGui.GetIO().KeySuper)
                FindReferences(o["qualified"]!.ToString());
            else
                OpenSymbol(o);
        }
        ImGui.EndChild();
    }

    private void SymbolRow(JsonObject o, int i, FeatureUi.ListNav nav)
    {
        var kind = o["kind"]?.ToString() ?? "";
        bool sel = nav.Index == i;
        ImGui.PushID(i);
        if (ImGui.Selectable("##row", sel, ImGuiSelectableFlags.AllowDoubleClick | ImGuiSelectableFlags.SpanAllColumns, new Vector2(0, 0)))
        {
            nav.Index = i;
            OpenSymbol(o);
        }
        bool hovered = ImGui.IsItemHovered();
        if (ImGui.BeginPopupContextItem("##sctx"))
        {
            if (ImGui.MenuItem("Go to definition"))
                OpenSymbol(o);
            if (ImGui.MenuItem("Find references"))
                FindReferences(o["qualified"]!.ToString());
            if (ImGui.MenuItem("Open in code editor") && o["file"] != null)
                S.OpenInEditor(o["file"]!.ToString(), o["line"]!.GetValue<int>());
            if (ImGui.MenuItem("Copy name"))
                ImGui.SetClipboardText(o["qualified"]!.ToString());
            ImGui.EndPopup();
        }
        ImGui.SameLine(4);
        FeatureUi.Tag(KindShort(kind), FeatureUi.KindColor(kind));
        ImGui.SameLine();
        ImGui.TextUnformatted(o["name"]?.ToString() ?? "");
        ImGui.SameLine();
        EditorTheme.Dim(o["container"]?.ToString() ?? "");
        if (o["engine"]?.GetValue<bool>() == true)
        {
            ImGui.SameLine();
            FeatureUi.Tag("engine", EditorTheme.TextDim);
        }
        if (o["file"] is { } f)
            FeatureUi.RightDim(FeatureUi.Where(S, f.ToString(), o["line"]!.GetValue<int>()));
        if (hovered)
            EditorTheme.TipNow(o["display"]?.ToString() ?? "");
        ImGui.PopID();
    }

    private static string KindShort(string k) => k switch
    {
        "class" => "C",
        "interface" => "I",
        "struct" or "record struct" => "S",
        "record" => "R",
        "enum" => "E",
        "delegate" => "D",
        "method" => "M",
        "constructor" => "ctor",
        "property" => "P",
        "field" => "F",
        "const" => "K",
        "event" => "ev",
        "enum member" => "e",
        _ => k.Length > 0 ? k[..1] : "?",
    };

    private void OpenSymbol(JsonObject o)
    {
        if (o["file"] is { } f)
            S.Source.Show(f.ToString(), o["line"]?.GetValue<int>() ?? 1);
        else
            S.Notify($"{o["display"]} has no source (from {o["metadata"] ?? "a framework assembly"})", EditorTheme.Warn);
    }

    // ═════════════════════════════════════════════════════════════════════
    //  references
    // ═════════════════════════════════════════════════════════════════════

    private List<(string File, List<JsonObject> Rows)>? _grouped;
    private JsonObject? _groupedFor;
    private string _groupedFilter = "";

    private void RefsTab()
    {
        if (_refsTask is { IsCompleted: true } t)
        {
            _refsTask = null;
            _refs = t.Result;
            if (_refs["ok"]?.GetValue<bool>() == false)
            {
                S.Notify($"Find references: {_refs["error"]}", EditorTheme.Err);
            }
        }
        if (_refsTask != null)
        {
            EditorTheme.Colored(EditorTheme.Warn, $"{FeatureUi.Spinner} finding references of {_refsLabel}…");
            return;
        }
        if (_refs == null)
        {
            EditorTheme.Hint("Right-click a symbol (Search, Outline, Line) → Find references, or use \"What uses this?\".");
            return;
        }
        if (_refs["ok"]?.GetValue<bool>() == false)
        {
            EditorTheme.Colored(EditorTheme.Err, _refs["error"]?.ToString() ?? "");
            return;
        }
        ImGui.PushFont(EditorTheme.Or(EditorTheme.MonoFont));
        EditorTheme.Colored(EditorTheme.Accent, _refs["symbol"]?.ToString() ?? _refsLabel);
        ImGui.PopFont();
        EditorTheme.Dim($"{_refs["usages"]} usages · {_refs["count"]} incl. declarations · {_refs["filesBound"]}/{_refs["filesScanned"]} files bound · {_refs["ms"]} ms");
        ImGui.SameLine();
        if (ImGui.Checkbox("engine too", ref _refsEngine) && _refs["symbols"] is JsonArray syms && syms.Count > 0)
            FindReferences(syms[0]!.ToString(), _refsLabel);
        EditorTheme.Tooltip("Also search the engine's sources (slower)");
        ImGui.SameLine();
        if (EditorTheme.IconButton($"{Icons.Copy}##copyrefs", "Copy the list as markdown (for Claude)"))
        {
            ImGui.SetClipboardText(RefsMarkdown(_refs));
            S.Notify("References copied");
        }
        FeatureUi.SearchBox("##rfilter", "filter by file or text", ref _refsFilter);

        if (!ReferenceEquals(_groupedFor, _refs) || _groupedFilter != _refsFilter)
        {
            _groupedFor = _refs;
            _groupedFilter = _refsFilter;
            _grouped = (_refs["references"] as JsonArray ?? new JsonArray()).Select(x => x!.AsObject())
                .Where(x => _refsFilter.Length == 0 || x["file"]!.ToString().Contains(_refsFilter, StringComparison.OrdinalIgnoreCase) || x["text"]!.ToString().Contains(_refsFilter, StringComparison.OrdinalIgnoreCase))
                .GroupBy(x => x["file"]!.ToString()).Select(g => (g.Key, g.ToList())).ToList();
        }
        var flat = _grouped!.SelectMany(g => g.Rows).ToList();
        ImGui.BeginChild("##refs", Vector2.Zero);
        bool enter = _refsNav.Handle(flat.Count, ImGui.IsWindowFocused());
        int k = 0;
        foreach (var (file, rows) in _grouped!)
        {
            bool open = ImGui.TreeNodeEx($"{FeatureUi.Where(S, file, 0)}  ({rows.Count})##{file}", ImGuiTreeNodeFlags.DefaultOpen | ImGuiTreeNodeFlags.SpanFullWidth);
            if (!open)
            {
                k += rows.Count;
                continue;
            }
            foreach (var r in rows)
            {
                int line = r["line"]!.GetValue<int>();
                bool sel = _refsNav.Index == k;
                ImGui.PushID(k);
                if (ImGui.Selectable("##r", sel, ImGuiSelectableFlags.AllowDoubleClick))
                {
                    _refsNav.Index = k;
                    if (ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left))
                        S.OpenInEditor(file, line, r["col"]?.GetValue<int>() ?? 1);
                    else
                        S.Source.Show(file, line);
                }
                if (sel && _refsNav.ScrollTo)
                {
                    ImGui.SetScrollHereY(0.4f);
                    _refsNav.ScrollTo = false;
                }
                bool hov = ImGui.IsItemHovered();
                ImGui.SameLine(18);
                EditorTheme.Dim($"{line,5}");
                ImGui.SameLine();
                ImGui.PushFont(EditorTheme.Or(EditorTheme.MonoFont));
                EditorTheme.Colored(r["declaration"]?.GetValue<bool>() == true ? EditorTheme.SynType : EditorTheme.Text, ObjectInspector.Trunc(r["text"]?.ToString() ?? "", 140));
                ImGui.PopFont();
                if (hov)
                    EditorTheme.TipNow($"in {r["container"]}\n{FeatureUi.Where(S, file, line)}  (double-click opens your code editor)");
                ImGui.PopID();
                k++;
            }
            ImGui.TreePop();
        }
        if (enter && _refsNav.Index >= 0 && _refsNav.Index < flat.Count)
            S.Source.Show(flat[_refsNav.Index]["file"]!.ToString(), flat[_refsNav.Index]["line"]!.GetValue<int>());
        ImGui.EndChild();
    }

    private string RefsMarkdown(JsonObject r)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"## References of `{r["symbol"]}`");
        sb.AppendLine();
        sb.AppendLine($"{r["usages"]} usages in project `{S.ProjectRoot}`:");
        sb.AppendLine();
        foreach (var x in (r["references"] as JsonArray ?? new JsonArray()).Select(x => x!.AsObject()))
            sb.AppendLine($"- `{FeatureUi.Where(S, x["file"]!.ToString(), x["line"]!.GetValue<int>())}` in `{x["container"]}`{(x["declaration"]?.GetValue<bool>() == true ? " (declaration)" : "")}: `{x["text"]}`");
        return sb.ToString();
    }

    // ═════════════════════════════════════════════════════════════════════
    //  outline
    // ═════════════════════════════════════════════════════════════════════

    private void OutlineTab()
    {
        var file = S.Source.File;
        bool ts = file != null && TsNav.IsTs(file);
        if (file == null || !ts && !file.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
        {
            EditorTheme.Hint("Show a .cs or .ts file in the Source panel.");
            return;
        }
        DateTime stamp;
        try
        {
            stamp = File.GetLastWriteTimeUtc(file);
        }
        catch { stamp = default; }
        if ((file != _outlineFile || stamp != _outlineStamp) && _outlineTask == null)
        {
            _outlineFile = file;
            _outlineStamp = stamp;
            // a TypeScript script: its declarations by text (the Roslyn service reads C# only)
            _outlineTask = ts ? Task.FromResult(new JsonObject { ["members"] = TsNav.Outline(SourcePanel.ReadLines(file) ?? Array.Empty<string>()) })
                              : CodeNav.Async(S, new JsonObject { ["cmd"] = "outline", ["file"] = file });
        }
        if (_outlineTask is { IsCompleted: true } t)
        {
            _outlineTask = null;
            _outline = t.Result["members"] as JsonArray ?? new JsonArray();
            if (t.Result["ok"]?.GetValue<bool>() == false)
                _outline = new JsonArray { new JsonObject { ["name"] = t.Result["error"]?.ToString(), ["kind"] = "error", ["line"] = 1, ["depth"] = 0 } };
        }
        EditorTheme.Dim(FeatureUi.Where(S, file, 0));
        if (_outlineTask != null)
        {
            ImGui.SameLine();
            EditorTheme.Dim(FeatureUi.Spinner);
        }
        FeatureUi.SearchBox("##ofilter", "filter members", ref _outlineFilter);
        var rows = _outline.Select(x => x!.AsObject()).Where(x => _outlineFilter.Length == 0 || x["name"]!.ToString().Contains(_outlineFilter, StringComparison.OrdinalIgnoreCase)).ToList();
        int cur = S.Source.CursorLine;
        // the innermost member containing the current line
        int curIdx = -1;
        for (int i = 0; i < rows.Count; i++)
        {
            int a = rows[i]["line"]!.GetValue<int>(), b = rows[i]["endLine"]?.GetValue<int>() ?? a;
            if (cur >= a && cur <= b)
                curIdx = i;
        }
        ImGui.BeginChild("##outline", Vector2.Zero);
        bool enter = _outlineNav.Handle(rows.Count, ImGui.IsWindowFocused());
        float rowH = ImGui.GetTextLineHeightWithSpacing();
        // follow the Source panel: bring the member around its current line into view when that line changes
        if ((file, cur) != _outlineFollow && _outlineTask == null && rows.Count > 0)
        {
            _outlineFollow = (file, cur);
            _outlineNav.Index = -1;
            if (curIdx >= 0)
                ImGui.SetScrollY(MathF.Max(0, curIdx * rowH - ImGui.GetWindowHeight() * 0.3f));
        }
        FeatureUi.Clipped(rows.Count, rowH, i =>
        {
            var o = rows[i];
            var kind = o["kind"]?.ToString() ?? "";
            int depth = o["depth"]?.GetValue<int>() ?? 0;
            ImGui.PushID(i);
            if (ImGui.Selectable("##o", _outlineNav.Index == i || (_outlineNav.Index < 0 && i == curIdx), ImGuiSelectableFlags.AllowDoubleClick))
            {
                _outlineNav.Index = i;
                if (ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left))
                    S.OpenInEditor(file, o["line"]!.GetValue<int>(), o["col"]?.GetValue<int>() ?? 1);
                else
                    S.Source.Show(file, o["line"]!.GetValue<int>());
            }
            if (ImGui.BeginPopupContextItem("##octx"))
            {
                var name = o["name"]!.ToString();
                int cut = name.IndexOfAny(new[] { '(', ' ', '<' });
                var simple = cut > 0 ? name[..cut] : name;
                var container = rows.Take(i).LastOrDefault(r => (r["depth"]?.GetValue<int>() ?? 0) < depth)?["name"]?.ToString();
                if (container != null)
                {
                    int c2 = container.IndexOfAny(new[] { '(', ' ', '<' });
                    if (c2 > 0)
                        container = container[..c2];
                }
                var sym = container != null && depth > 0 ? $"{container}.{simple}" : simple;
                if (ImGui.MenuItem($"Find references of {sym}"))
                    FindReferences(sym);
                ImGui.EndPopup();
            }
            ImGui.SameLine(6 + depth * 14);
            FeatureUi.Tag(KindShort(kind), FeatureUi.KindColor(kind));
            ImGui.SameLine();
            var mods = o["modifiers"]?.ToString() ?? "";
            ImGui.PushStyleColor(ImGuiCol.Text, mods.Contains("private") ? EditorTheme.TextDim : EditorTheme.Text);
            ImGui.TextUnformatted(o["name"]?.ToString() ?? "");
            ImGui.PopStyleColor();
            FeatureUi.RightDim($":{o["line"]}");
            ImGui.PopID();
        }, _outlineNav);
        if (enter && _outlineNav.Index >= 0 && _outlineNav.Index < rows.Count)
            S.Source.Show(file, rows[_outlineNav.Index]["line"]!.GetValue<int>());
        ImGui.EndChild();
    }

    // ═════════════════════════════════════════════════════════════════════
    //  line (hover info for the Source panel's line)
    // ═════════════════════════════════════════════════════════════════════

    private void LineTab()
    {
        var file = S.Source.File;
        int line = S.Source.CursorLine;
        if (file == null || !file.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
        {
            EditorTheme.Hint("Show a .cs file in the Source panel; its current line is explained here.");
            return;
        }
        if ((file, line) != _lineKey && _lineTask == null)
        {
            _lineKey = (file, line);
            _lineTask = CodeNav.Async(S, new JsonObject { ["cmd"] = "line", ["file"] = file, ["line"] = line });
        }
        if (_lineTask is { IsCompleted: true } t)
        {
            _lineTask = null;
            _lineSymbols = t.Result["symbols"] as JsonArray ?? new JsonArray();
        }
        var text = SourcePanel.ReadLines(file) is { } ls && line >= 1 && line <= ls.Length ? ls[line - 1].Trim() : "";
        EditorTheme.Dim($"{FeatureUi.Where(S, file, line)}");
        ImGui.PushFont(EditorTheme.Or(EditorTheme.MonoFont));
        EditorTheme.Wrapped(text);
        ImGui.PopFont();
        ImGui.Separator();
        if (_lineTask != null)
            EditorTheme.Dim($"{FeatureUi.Spinner} resolving…");
        ImGui.BeginChild("##line", Vector2.Zero);
        int i = 0;
        foreach (var n in _lineSymbols)
        {
            var o = n!.AsObject();
            ImGui.PushID(i++);
            var kind = o["kind"]?.ToString() ?? "";
            FeatureUi.Tag(KindShort(kind), FeatureUi.KindColor(kind));
            ImGui.SameLine();
            ImGui.PushFont(EditorTheme.Or(EditorTheme.MonoFont));
            EditorTheme.Colored(EditorTheme.Accent, o["text"]?.ToString() ?? "");
            ImGui.PopFont();
            ImGui.SameLine();
            EditorTheme.Dim(kind);
            EditorTheme.Wrapped(o["display"]?.ToString() ?? "");
            if (o["doc"] is { } doc)
            {
                ImGui.PushStyleColor(ImGuiCol.Text, EditorTheme.SynComment);
                EditorTheme.Wrapped(doc.ToString());
                ImGui.PopStyleColor();
            }
            if (o["file"] is { } f)
            {
                if (EditorTheme.LinkText($"{Icons.Arrow} {FeatureUi.Where(S, f.ToString(), o["line"]!.GetValue<int>())}", "Go to definition"))
                    S.Source.Show(f.ToString(), o["line"]!.GetValue<int>());
                ImGui.SameLine();
                if (ImGui.SmallButton("References"))
                    FindReferences(o["qualified"]!.ToString());
            }
            else if (o["assembly"] is { } asm)
                EditorTheme.Dim($"from {asm}");
            ImGui.Separator();
            ImGui.PopID();
        }
        if (_lineSymbols.Count == 0 && _lineTask == null)
            EditorTheme.Hint("No names on this line. Click a line number in Source to move it.");
        ImGui.EndChild();
    }

    // ═════════════════════════════════════════════════════════════════════
    //  what uses this? (selection)
    // ═════════════════════════════════════════════════════════════════════

    private void UsesTab()
    {
        object? key = (object?)S.InspectedObject ?? S.Selected;
        if (!ReferenceEquals(key, _usesFor))
        {
            _usesFor = key;
            _usesCandidates = CodeNav.UsesCandidates(S, S.Selected, S.InspectedObject);
            _usesCounts.Clear();
            foreach (var c in _usesCandidates)
                _usesCounts[c.Symbol] = CodeNav.Async(S, new JsonObject { ["cmd"] = "refs", ["symbol"] = c.Symbol, ["limit"] = 0 });
        }
        if (key == null)
        {
            EditorTheme.Hint("Select a node (or inspect an object): its types and creation site are listed here with their references.");
            return;
        }
        ImGui.TextUnformatted(S.InspectedObject != null ? S.InspectedObject.GetType().Name : S.Selected!.Name);
        EditorTheme.Dim("Click to list the references in the References tab.");
        ImGui.Separator();
        foreach (var (label, sym, kind) in _usesCandidates)
        {
            ImGui.PushID(sym);
            string count = "…";
            if (_usesCounts.TryGetValue(sym, out var t) && t.IsCompleted)
                count = t.Result["ok"]?.GetValue<bool>() == false ? "—" : $"{t.Result["usages"]}";
            bool none = count is "—" or "0";
            ImGui.PushStyleColor(ImGuiCol.Text, none ? EditorTheme.TextDim : EditorTheme.Text);
            if (ImGui.Selectable($"{label}##u", false))
                FindReferences(sym, label);
            ImGui.PopStyleColor();
            if (ImGui.IsItemHovered())
                EditorTheme.TipNow(count == "—" ? $"{sym}: not in the project's or the engine's sources ({(t?.Result["error"])})" : $"{sym} — {count} usage(s). Click: list them. Right-click: go to definition.");
            if (ImGui.IsItemClicked(ImGuiMouseButton.Right))
                GoToDefinition(sym);
            FeatureUi.RightDim(count == "…" ? FeatureUi.Spinner : count == "1" ? "1 use" : $"{count} uses");
            ImGui.PopID();
        }
    }

    // ═════════════════════════════════════════════════════════════════════
    //  context for Claude + HTTP
    // ═════════════════════════════════════════════════════════════════════

    private string? ContextFor(EditorShell s, SimObject? n, object? obj)
    {
        if (!Focused || !ReferenceEquals(n, s.Selected) || !ReferenceEquals(obj, s.InspectedObject))
            return null;
        if (_tab == Tab.References && _refs != null && _refs["ok"]?.GetValue<bool>() != false)
            return RefsMarkdown(_refs);
        return null;
    }

    private JsonObject HandleApi(EditorShell s, string cmd, IDictionary<string, string> q)
    {
        string? Q(string k) => EditorApiRoutes.Q(q, k);
        int? I(string k) => EditorApiRoutes.I(q, k);
        JsonObject Req(string c)
        {
            var r = new JsonObject { ["cmd"] = c };
            foreach (var (k, v) in q)
                r[k] = v;   // the service reads numbers and flags from strings too
            r["cmd"] = c;
            if (r["file"] is JsonValue fv)
                r["file"] = s.ResolveSource(fv.ToString()) ?? fv.ToString();
            return r;
        }
        switch (cmd)
        {
            case "" or "status":
                CodeNav.Warm(s);
                return CodeNav.Status(s);
            case "symbols" or "search":
                return CodeNav.Call(s, Req("symbols"));
            case "def" or "definition":
                {
                    var r = CodeNav.Call(s, Req("def"));
                    if (EditorApiRoutes.B(q, "show") && r["definitions"] is JsonArray { Count: > 0 } d && d[0]?["file"] is { } f)
                        s.Source.Show(f.ToString(), d[0]!["line"]!.GetValue<int>());
                    return r;
                }
            case "refs" or "references":
                {
                    var r = CodeNav.Call(s, Req("refs"));
                    if (EditorApiRoutes.B(q, "show") && r["ok"]?.GetValue<bool>() != false)
                    {
                        _refs = r;
                        _refsLabel = Q("symbol") ?? "";
                        _wantTab = Tab.References;
                        Focus();
                    }
                    return r;
                }
            case "outline":
                {
                    var file = Q("file") is { } of ? s.ResolveSource(of) ?? of : null;
                    if (file != null && TsNav.IsTs(file))   // a TypeScript script: outline by text
                        return new JsonObject { ["file"] = file, ["members"] = TsNav.Outline(SourcePanel.ReadLines(file) ?? throw new ArgumentException($"can't read {file}")) };
                    return CodeNav.Call(s, Req("outline"));
                }
            case "focus":
                {
                    Focus();
                    if (Q("q") is { } qq)
                    {
                        _query = qq;
                        _typedAt = -10;
                        _wantTab = Tab.Search;
                    }
                    if (Q("tab") is { } tab && Enum.TryParse<Tab>(tab, true, out var t))
                        _wantTab = t;
                    return new JsonObject { ["focused"] = "code" };
                }
            case "hover":
                return CodeNav.Call(s, Req("hover"));
            case "line":
                return CodeNav.Call(s, Req("line"));
            case "uses":
                {
                    SimObject? n = null;
                    if (Q("path") is { } p)
                        n = NodePaths.Find(s.World, p) ?? throw new ArgumentException($"no node at '{p}'");
                    n ??= s.Selected;
                    var arr = new JsonArray();
                    foreach (var c in CodeNav.UsesCandidates(s, n, n == null ? s.InspectedObject : null))
                    {
                        var r = CodeNav.Call(s, new JsonObject { ["cmd"] = "refs", ["symbol"] = c.Symbol, ["limit"] = I("limit") ?? 20 });
                        arr.Add(new JsonObject { ["label"] = c.Label, ["symbol"] = c.Symbol, ["kind"] = c.Kind, ["usages"] = r["usages"]?.DeepClone(), ["error"] = r["error"]?.DeepClone(), ["references"] = r["references"]?.DeepClone() });
                    }
                    return new JsonObject { ["node"] = n != null ? NodePaths.PathOf(n) : null, ["candidates"] = arr };
                }
            default:
                throw new ArgumentException($"unknown code endpoint '{cmd}' (status symbols def refs outline hover line uses)");
        }
    }
}
