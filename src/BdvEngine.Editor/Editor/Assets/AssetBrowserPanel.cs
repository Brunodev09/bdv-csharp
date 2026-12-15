using System.Diagnostics;
using System.Numerics;
using System.Text;
using System.Text.Json.Nodes;
using ImGuiNET;

namespace BdvEngine.Editor;

/// <summary>
/// The asset browser: every model, texture, material, sound, scene, prefab, resource and data file of the project in a
/// virtualised grid or list, with folder tree, kind filters and search, thumbnails rendered in the background and cached
/// on disk, and a preview pane (orbit a model, texture channels, play a sound, read JSON). Drag a model or scene into
/// the viewport to instance it (undoable); right-click for res:// paths, C# snippets in the game's own style, and
/// "Find usages" in the sources. HTTP: <c>/editor/assets/*</c>.
/// </summary>
[EditorPanel("Assets", 10, openByDefault: true, Dock = DockArea.BottomLeft)]
internal sealed class AssetBrowserPanel : FeaturePanel
{
    protected override string Title => "Assets###bdv_assets";
    protected override Vector2 Padding => new(6, 6);

    internal readonly AssetCatalog Catalog;
    internal readonly ThumbCache Thumbs;
    internal readonly GameConventions Game;
    private readonly AssetPreview _preview;

    private string _filter = "";
    private readonly HashSet<string> _kinds = new();
    private string? _folder;
    private bool _gridView = true, _showFolders = true, _showPreview = true;
    private float _tile = 92, _previewW = 320, _folderW = 170;
    private enum SortBy
    {
        Name, Kind, Size, Modified
    }
    private SortBy _sort = SortBy.Kind;   // the things you place first: scenes, prefabs, models, then materials, textures…
    private static int KindRank(string k) => k switch
    {
        "scene" => 0,
        "prefab" => 1,
        "model" => 2,
        "material" => 3,
        "texture" => 4,
        "audio" => 5,
        "resource" => 6,
        "data" => 7,
        _ => 8,
    };
    private List<AssetEntry> _view = new();
    private int _viewVersion = -1;
    private string _viewKey = "";
    private AssetEntry? _sel;
    private int _selIndex = -1;
    private bool _scrollToSel, _focusSearch;
    private int _columns = 1;
    private AssetEntry? _dragging;
    private Task<List<AssetUsage>>? _usagesTask;
    private List<AssetUsage>? _usages;
    private AssetEntry? _usagesFor;
    private readonly Stopwatch _frameClock = new();
    public double DrawMs, MaxDrawMs;

    public AssetBrowserPanel(EditorShell s) : base(s)
    {
        Catalog = new AssetCatalog(s.ProjectRoot);
        Game = new GameConventions(s);
        Thumbs = new ThumbCache(s, Game);
        _preview = new AssetPreview(s, Game);
        Catalog.Rescan();
        EditorApiRoutes.Register("assets", HandleApi,
            "list?filter=&kind=&folder=&limit=&offset= | thumb?path=&out=&regen=1 | info?path= | usages?path= | snippet?path= | instance?path=&x=&y= | select?path= | context?path= | rescan");
        EditorContextHooks.Providers.Add(ContextFor);
    }

    // ═════════════════════════════════════════════════════════════════════
    //  frame
    // ═════════════════════════════════════════════════════════════════════

    protected override void Tick()
    {
        if (Catalog.Poll())
        {
            _viewVersion = -1;
            if (_sel != null)
                _sel = Catalog.Find(_sel.Path);
        }
        Thumbs.Tick(S.LastFrameMs);
        // a drag from the grid released over the viewport → instance there
        if (_dragging != null && !ImGui.IsMouseDown(ImGuiMouseButton.Left))
        {
            var e = _dragging;
            _dragging = null;
            var mouse = ImGui.GetIO().MousePos;
            var r = S.Viewport.ImageRect;
            if (r.Contains(mouse) && e.Kind is "model" or "scene" or "prefab")
                InstanceAt(e, mouse - r.Min);
        }
    }

    protected override void DrawPanel()
    {
        long t0 = Stopwatch.GetTimestamp();
        Toolbar();
        KindChips();
        RefreshView();

        float avail = ImGui.GetContentRegionAvail().X;
        float h = ImGui.GetContentRegionAvail().Y;
        float folderW = _showFolders ? MathF.Min(_folderW, avail * 0.22f) : 0;
        // the preview takes room only once there is something to preview, and never more than ~40%: the grid comes first
        bool preview = _showPreview && (_sel != null || avail > 900);
        float previewW = preview ? Math.Clamp(_previewW, 200, MathF.Max(200, avail * 0.36f)) : 0;
        if (_showFolders)
        {
            ImGui.BeginChild("##folders", new Vector2(folderW, h), ImGuiChildFlags.Borders);
            Folders();
            ImGui.EndChild();
            ImGui.SameLine(0, 4);
        }
        float gridW = avail - folderW - previewW - (_showFolders ? 4 : 0) - (preview ? 8 : 0);
        ImGui.BeginChild("##grid", new Vector2(MathF.Max(80, gridW), h), ImGuiChildFlags.Borders);
        if (_gridView)
            Grid();
        else
            List();
        ImGui.EndChild();
        if (preview)
        {
            ImGui.SameLine(0, 0);
            Splitter(h);
            ImGui.SameLine(0, 0);
            ImGui.BeginChild("##preview", new Vector2(previewW, h), ImGuiChildFlags.Borders);
            PreviewPane(previewW - 16);
            ImGui.EndChild();
        }
        DrawMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        MaxDrawMs = S.Frame % 300 == 0 ? DrawMs : Math.Max(MaxDrawMs, DrawMs);
    }

    private void Splitter(float h)
    {
        ImGui.InvisibleButton("##split", new Vector2(8, h));
        if (ImGui.IsItemHovered() || ImGui.IsItemActive())
            ImGui.SetMouseCursor(ImGuiMouseCursor.ResizeEW);
        if (ImGui.IsItemActive())
            _previewW = MathF.Max(200, _previewW - ImGui.GetIO().MouseDelta.X);
        var min = ImGui.GetItemRectMin();
        var max = ImGui.GetItemRectMax();
        ImGui.GetWindowDrawList().AddLine(new Vector2((min.X + max.X) / 2, min.Y + h * 0.45f), new Vector2((min.X + max.X) / 2, min.Y + h * 0.55f),
            EditorTheme.U32(ImGui.IsItemHovered() ? EditorTheme.Accent : EditorTheme.WithAlpha(EditorTheme.TextDim, 0.5f)), 2);
    }

    private void Toolbar()
    {
        bool ctrl = ImGui.GetIO().KeyCtrl || ImGui.GetIO().KeySuper;
        if (Focused && ctrl && ImGui.IsKeyPressed(ImGuiKey.F, false))
            _focusSearch = true;
        if (EditorTheme.Toggle(Icons.Folder, _showFolders, "Folder tree"))
            _showFolders = !_showFolders;
        ImGui.SameLine();
        float right = 250;
        if (FeatureUi.SearchBox("##asearch", "name or path — t:model, t:texture… (Ctrl+F)", ref _filter, ImGui.GetContentRegionAvail().X - right, _focusSearch))
        {
            _viewVersion = -1;
            _selIndex = -1;
        }
        _focusSearch = false;
        ImGui.SameLine();
        if (EditorTheme.Toggle(Icons.Grid, _gridView, "Grid view"))
            _gridView = true;
        ImGui.SameLine(0, 2);
        if (EditorTheme.Toggle(Icons.Menu, !_gridView, "List view"))
            _gridView = false;
        ImGui.SameLine();
        if (_gridView)
        {
            ImGui.SetNextItemWidth(70);
            ImGui.SliderFloat("##tile", ref _tile, 56, 200, "");
            EditorTheme.Tooltip("Thumbnail size");
            ImGui.SameLine();
        }
        ImGui.SetNextItemWidth(70);
        int sort = (int)_sort;
        if (ImGui.Combo("##sort", ref sort, "Name\0Kind\0Size\0Date\0"))
        {
            _sort = (SortBy)sort;
            _viewVersion = -1;
        }
        EditorTheme.Tooltip("Sort by");
        ImGui.SameLine();
        if (EditorTheme.IconButton(Icons.Reload, "Rescan the project's files"))
        {
            Catalog.Rescan();
            Thumbs.Clear();
        }
        ImGui.SameLine();
        if (EditorTheme.Toggle(Icons.Eye, _showPreview, "Preview pane"))
            _showPreview = !_showPreview;
    }

    private void KindChips()
    {
        int total = Catalog.All.Count;
        if (FeatureUi.Chip($"All {total:N0}", EditorTheme.Accent, _kinds.Count == 0, "Show every kind"))
        {
            _kinds.Clear();
            _viewVersion = -1;
        }
        foreach (var k in AssetCatalog.Kinds)
        {
            if (!Catalog.CountByKind.TryGetValue(k, out var n) || n == 0)
                continue;
            ImGui.SameLine(0, 4);
            if (FeatureUi.Chip($"{Plural(k)} {n:N0}", FeatureUi.KindColor(k), _kinds.Contains(k), $"Only {Plural(k).ToLowerInvariant()} (Ctrl+click to add to the filter)"))
            {
                bool add = ImGui.GetIO().KeyCtrl || ImGui.GetIO().KeySuper;
                if (!add)
                {
                    bool only = _kinds.Count == 1 && _kinds.Contains(k);
                    _kinds.Clear();
                    if (!only)
                        _kinds.Add(k);
                }
                else if (!_kinds.Remove(k))
                    _kinds.Add(k);
                _viewVersion = -1;
            }
        }
        ImGui.SameLine(0, 10);
        if (Catalog.Scanning)
            EditorTheme.Dim($"{FeatureUi.Spinner} scanning…");
        else
        {
            int pending = Thumbs.Pending;
            EditorTheme.Dim(pending > 0 ? $"{_view.Count:N0} shown · {FeatureUi.Spinner} {pending} thumbnails" : $"{_view.Count:N0} shown");
            EditorTheme.Tooltip($"Scanned {Catalog.All.Count:N0} files in {Catalog.ScanMs:0} ms.\nThumbnails: {Thumbs.Live} in memory, {Thumbs.CacheHits} from the disk cache, {Thumbs.Generated} made " +
                                $"({Thumbs.Rendered} rendered, last {Thumbs.LastRenderMs:0.0} ms, max {Thumbs.MaxRenderMs:0.0} ms), {Thumbs.Failed} failed.\nCache: {Thumbs.Dir}\nThis panel: {DrawMs:0.00} ms/frame.");
        }
    }

    private static string Plural(string k) => k switch
    {
        "model" => "Models",
        "texture" => "Textures",
        "material" => "Materials",
        "audio" => "Audio",
        "scene" => "Scenes",
        "prefab" => "Prefabs",
        "resource" => "Resources",
        "data" => "Data",
        "ui" => "UI",
        "font" => "Fonts",
        "style" => "Styles",
        _ => k,
    };

    private void RefreshView()
    {
        var key = $"{_filter}|{string.Join(",", _kinds.OrderBy(k => k))}|{_folder}|{_sort}";
        if (_viewVersion == Catalog.Version && key == _viewKey)
            return;
        _viewVersion = Catalog.Version;
        _viewKey = key;
        _view = Catalog.Filter(_filter, _kinds, _folder);
        switch (_sort)
        {
            case SortBy.Kind:
                _view = _view.OrderBy(e => KindRank(e.Kind)).ThenBy(e => e.Kind, StringComparer.Ordinal).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ToList();
                break;
            case SortBy.Size:
                _view = _view.OrderByDescending(e => e.Size).ToList();
                break;
            case SortBy.Modified:
                _view = _view.OrderByDescending(e => e.Mtime).ToList();
                break;
            default:
                _view.Sort((a, b) => { int c = string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase); return c != 0 ? c : string.CompareOrdinal(a.Rel, b.Rel); });
                break;
        }
        _selIndex = _sel != null ? _view.IndexOf(_sel) : -1;
    }

    // ═════════════════════════════════════════════════════════════════════
    //  folders
    // ═════════════════════════════════════════════════════════════════════

    private void Folders()
    {
        var root = Catalog.Tree;
        if (ImGui.Selectable($"{Icons.Home} All files  ({root.Count:N0})", _folder == null))
        {
            _folder = null;
            _viewVersion = -1;
        }
        foreach (var c in root.Children)
            Folder(c, 0);
    }

    private void Folder(AssetFolder f, int depth)
    {
        var flags = ImGuiTreeNodeFlags.OpenOnArrow | ImGuiTreeNodeFlags.SpanFullWidth | (f.Children.Count == 0 ? ImGuiTreeNodeFlags.Leaf : 0)
                    | (_folder == f.Rel ? ImGuiTreeNodeFlags.Selected : 0) | (depth == 0 && f.Name == "assets" ? ImGuiTreeNodeFlags.DefaultOpen : 0);
        bool open = ImGui.TreeNodeEx($"{f.Name}##{f.Rel}", flags);
        if (ImGui.IsItemClicked() && !ImGui.IsItemToggledOpen())
        {
            _folder = _folder == f.Rel ? null : f.Rel;
            _viewVersion = -1;
        }
        FeatureUi.RightDim($"{f.Count:N0}");
        if (open)
        {
            foreach (var c in f.Children)
                Folder(c, depth + 1);
            ImGui.TreePop();
        }
    }

    // ═════════════════════════════════════════════════════════════════════
    //  grid / list
    // ═════════════════════════════════════════════════════════════════════

    private void Grid()
    {
        if (_view.Count == 0)
        {
            EmptyHint();
            return;
        }
        float pad = 6, labelH = ImGui.GetTextLineHeight() + 4;
        float cellW = _tile + pad * 2, cellH = _tile + pad * 2 + labelH;
        float avail = ImGui.GetContentRegionAvail().X;
        _columns = Math.Max(1, (int)((avail + 4) / (cellW + 4)));
        int rows = (_view.Count + _columns - 1) / _columns;
        KeyboardNav();
        if (_scrollToSel && _selIndex >= 0)
        {
            float y = (_selIndex / _columns) * (cellH + 4);
            float top = ImGui.GetScrollY(), wh = ImGui.GetWindowHeight();
            if (y < top)
                ImGui.SetScrollY(y);
            else if (y + cellH > top + wh)
                ImGui.SetScrollY(y + cellH - wh + 8);
            _scrollToSel = false;
        }
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(4, 4));
        FeatureUi.Clipped(rows, cellH + 4, r =>
        {
            for (int c = 0; c < _columns; c++)
            {
                int i = r * _columns + c;
                if (i >= _view.Count)
                    break;
                if (c > 0)
                    ImGui.SameLine();
                Tile(_view[i], i, new Vector2(cellW, cellH), pad, labelH);
            }
        });
        ImGui.PopStyleVar();
    }

    private void EmptyHint()
    {
        if (Catalog.Scanning && Catalog.Version == 0)
            EditorTheme.Dim($"{FeatureUi.Spinner} scanning the project…");
        else if (Catalog.All.Count == 0)
            EditorTheme.Hint("No assets in this project (models, textures, materials, sounds, scenes, data).");
        else
            EditorTheme.Hint("Nothing matches the filter.");
    }

    private void Tile(AssetEntry e, int i, Vector2 size, float pad, float labelH)
    {
        var dl = ImGui.GetWindowDrawList();
        var p = ImGui.GetCursorScreenPos();
        ImGui.PushID(i);
        ImGui.InvisibleButton("##tile", size);
        bool hov = ImGui.IsItemHovered(), sel = ReferenceEquals(_sel, e);
        Interact(e, i);
        // background
        var bg = sel ? EditorTheme.WithAlpha(EditorTheme.Accent, 0.30f) : hov ? new Vector4(0.24f, 0.26f, 0.30f, 1) : new Vector4(0.17f, 0.185f, 0.21f, 1);
        dl.AddRectFilled(p, p + size, EditorTheme.U32(bg), 5);
        if (sel)
            dl.AddRect(p, p + size, EditorTheme.U32(EditorTheme.Accent), 5, ImDrawFlags.None, 1.5f);
        var box = new Vector2(_tile, _tile);
        var bp = p + new Vector2(pad, pad);
        // thumbnail or a kind glyph
        var th = ThumbCache.HasThumbKind(e.Kind) ? Thumbs.Request(e) : null;
        if (th is { Gl: not 0 } && th.State == ThumbState.Ready)
        {
            var glTex = th.Gl;
            float aspect = th.W / (float)Math.Max(1, th.H);
            var sz = aspect >= 1 ? new Vector2(box.X, box.Y / aspect) : new Vector2(box.X * aspect, box.Y);
            var o = bp + (box - sz) * 0.5f;
            if (e.Kind == "texture")
                AssetPreview.Checker(dl, o, sz, MathF.Max(4, _tile / 16));
            dl.AddImage((IntPtr)glTex, o, o + sz, th.Uv0, th.Uv1);
        }
        else
        {
            // the UI font carries the merged symbol glyphs (the heading font does not)
            var glyph = KindGlyph(e.Kind);
            var font = EditorTheme.Or(EditorTheme.UiFont);
            float scale = MathF.Min(2.6f, _tile / 34f);
            var gs = ImGui.CalcTextSize(glyph) * scale;
            dl.AddText(font, ImGui.GetFontSize() * scale, bp + (box - gs) * 0.5f, EditorTheme.U32(EditorTheme.WithAlpha(FeatureUi.KindColor(e.Kind), 0.75f)), glyph);
            if (th != null && th.State is ThumbState.Queued or ThumbState.Working or ThumbState.NeedsRender or ThumbState.Upload)
                dl.AddText(bp + new Vector2(2, 0), EditorTheme.U32(EditorTheme.TextDim), FeatureUi.Spinner);
            if (th?.State == ThumbState.Failed)
                dl.AddText(bp + new Vector2(2, 0), EditorTheme.U32(EditorTheme.Err), Icons.Warning);
            if (e.Kind is "data" or "resource" or "scene" or "prefab" or "ui")
            {
                var ext = e.Ext.TrimStart('.').Replace(".json", "");
                if (ext.Length == 0)
                    ext = "json";
                ImGui.PushFont(EditorTheme.Or(EditorTheme.SmallFont));
                var es = ImGui.CalcTextSize(ext);
                dl.AddText(bp + new Vector2((box.X - es.X) * 0.5f, box.Y * 0.78f), EditorTheme.U32(EditorTheme.TextDim), ext);
                ImGui.PopFont();
            }
        }
        // kind dot + label
        dl.AddCircleFilled(p + new Vector2(size.X - 9, 9), 3.5f, EditorTheme.U32(FeatureUi.KindColor(e.Kind)));
        var label = Ellipsize(e.Name, size.X - 8);
        var ls = ImGui.CalcTextSize(label);
        dl.AddText(p + new Vector2((size.X - ls.X) * 0.5f, size.Y - labelH + 1), EditorTheme.U32(sel ? EditorTheme.Text : new Vector4(0.80f, 0.82f, 0.86f, 1)), label);
        if (hov && !ImGui.IsMouseDragging(ImGuiMouseButton.Left))
            Tooltip(e, th);
        ImGui.PopID();
    }

    private static string KindGlyph(string kind) => kind switch
    {
        "model" => Icons.Mesh,
        "texture" => Icons.Grid,
        "material" => "●",
        "audio" => "♪",
        "scene" => "\u25A6",
        "prefab" => Icons.Group,
        "resource" => Icons.Box,
        "data" => "{ }",
        "ui" => Icons.Menu,
        "font" => "Aa",
        "style" => "#",
        _ => Icons.File,
    };

    private static string Ellipsize(string s, float w)
    {
        if (ImGui.CalcTextSize(s).X <= w)
            return s;
        int lo = 0, hi = s.Length;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) / 2;
            if (ImGui.CalcTextSize(s[..mid] + "…").X <= w)
                lo = mid;
            else
                hi = mid - 1;
        }
        return s[..lo] + "…";
    }

    private void Tooltip(AssetEntry e, Thumb? th)
    {
        if (!ImGui.IsItemHovered(ImGuiHoveredFlags.DelayNormal))
            return;
        ImGui.BeginTooltip();
        ImGui.TextUnformatted(e.FileName);
        EditorTheme.Dim(e.ResPath);
        EditorTheme.Dim($"{e.Kind} · {FeatureUi.Bytes(e.Size)}{(th?.Info != null ? " · " + th.Info : "")}");
        if (th?.Error != null)
            EditorTheme.Colored(EditorTheme.Err, th.Error);
        EditorTheme.Dim(e.Kind switch
        {
            "model" or "scene" or "prefab" => "Double-click: instance · drag into the viewport",
            "data" or "resource" or "ui" => "Double-click: edit in Data Tables",
            "audio" => "Double-click / Space: play",
            _ => "Right-click: copy path / snippet, find usages",
        });
        ImGui.EndTooltip();
    }

    private void Interact(AssetEntry e, int i)
    {
        if (ImGui.IsItemClicked(ImGuiMouseButton.Left) || ImGui.IsItemClicked(ImGuiMouseButton.Right))
            Select(e, i);
        if (ImGui.IsItemHovered() && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left))
            Activate(e);
        if (ImGui.BeginDragDropSource())
        {
            _dragging = e;
            ImGui.SetDragDropPayload("BDV_ASSET", IntPtr.Zero, 0);
            if (Thumbs.Get(e) is { Gl: not 0 } dt)
                ImGui.Image((IntPtr)dt.Gl, new Vector2(64, 64), dt.Uv0, dt.Uv1);
            ImGui.TextUnformatted(e.FileName);
            EditorTheme.Dim(e.Kind is "model" or "scene" or "prefab" ? "drop in the viewport to instance it" : "(only models and scenes can be dropped)");
            ImGui.EndDragDropSource();
        }
        if (ImGui.BeginPopupContextItem("##actx"))
        {
            ContextMenu(e);
            ImGui.EndPopup();
        }
    }

    private void List()
    {
        if (_view.Count == 0)
        {
            EmptyHint();
            return;
        }
        KeyboardNav();
        var flags = ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerV | ImGuiTableFlags.Resizable | ImGuiTableFlags.ScrollY | ImGuiTableFlags.SizingStretchProp;
        if (!ImGui.BeginTable("##alist", 5, flags))
            return;
        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("Name", ImGuiTableColumnFlags.WidthStretch, 3);
        ImGui.TableSetupColumn("Kind", ImGuiTableColumnFlags.WidthFixed, 70);
        ImGui.TableSetupColumn("Size", ImGuiTableColumnFlags.WidthFixed, 70);
        ImGui.TableSetupColumn("Folder", ImGuiTableColumnFlags.WidthStretch, 2);
        ImGui.TableSetupColumn("Modified", ImGuiTableColumnFlags.WidthFixed, 110);
        ImGui.TableHeadersRow();
        float rowH = MathF.Max(24, ImGui.GetTextLineHeightWithSpacing());
        if (_scrollToSel && _selIndex >= 0)
        {
            float y = _selIndex * rowH, top = ImGui.GetScrollY(), wh = ImGui.GetWindowHeight() - rowH * 2;
            if (y < top)
                ImGui.SetScrollY(y);
            else if (y > top + wh)
                ImGui.SetScrollY(y - wh);
            _scrollToSel = false;
        }
        FeatureUi.Clipped(_view.Count, rowH, i =>
        {
            var e = _view[i];
            ImGui.TableNextRow(ImGuiTableRowFlags.None, rowH);
            ImGui.TableSetColumnIndex(0);
            ImGui.PushID(i);
            bool sel = ReferenceEquals(_sel, e);
            ImGui.Selectable("##row", sel, ImGuiSelectableFlags.SpanAllColumns | ImGuiSelectableFlags.AllowDoubleClick, new Vector2(0, rowH - 4));
            Interact(e, i);
            var th = ThumbCache.HasThumbKind(e.Kind) ? Thumbs.Request(e) : null;
            ImGui.SameLine(2);
            if (th is { Gl: not 0 })
                ImGui.Image((IntPtr)th.Gl, new Vector2(rowH - 4, rowH - 4), th.Uv0, th.Uv1);
            else
            {
                ImGui.Dummy(new Vector2(rowH - 4, rowH - 4));
                var mn = ImGui.GetItemRectMin();
                ImGui.GetWindowDrawList().AddCircleFilled(mn + new Vector2((rowH - 4) / 2, (rowH - 4) / 2), 4, EditorTheme.U32(FeatureUi.KindColor(e.Kind)));
            }
            ImGui.SameLine();
            ImGui.TextUnformatted(e.FileName);
            if (ImGui.IsItemHovered())
                Tooltip(e, th);
            ImGui.TableSetColumnIndex(1);
            EditorTheme.Colored(FeatureUi.KindColor(e.Kind), e.Kind);
            ImGui.TableSetColumnIndex(2);
            EditorTheme.Dim(FeatureUi.Bytes(e.Size));
            ImGui.TableSetColumnIndex(3);
            EditorTheme.Dim(e.Dir);
            ImGui.TableSetColumnIndex(4);
            EditorTheme.Dim(e.Mtime == default ? "" : e.Mtime.ToLocalTime().ToString("yyyy-MM-dd HH:mm"));
            ImGui.PopID();
        });
        ImGui.EndTable();
    }

    private void KeyboardNav()
    {
        if (!ImGui.IsWindowFocused(ImGuiFocusedFlags.RootAndChildWindows) || ImGui.GetIO().WantTextInput || _view.Count == 0)
            return;
        int step = _gridView ? _columns : 1;
        int i = _selIndex;
        if (ImGui.IsKeyPressed(ImGuiKey.RightArrow) && _gridView)
            i++;
        if (ImGui.IsKeyPressed(ImGuiKey.LeftArrow) && _gridView)
            i--;
        if (ImGui.IsKeyPressed(ImGuiKey.DownArrow))
            i += step;
        if (ImGui.IsKeyPressed(ImGuiKey.UpArrow))
            i -= step;
        if (ImGui.IsKeyPressed(ImGuiKey.PageDown))
            i += step * 6;
        if (ImGui.IsKeyPressed(ImGuiKey.PageUp))
            i -= step * 6;
        if (ImGui.IsKeyPressed(ImGuiKey.Home))
            i = 0;
        if (ImGui.IsKeyPressed(ImGuiKey.End))
            i = _view.Count - 1;
        if (i != _selIndex)
        {
            i = Math.Clamp(i, 0, _view.Count - 1);
            Select(_view[i], i);
            _scrollToSel = true;
        }
        if (_sel != null && (ImGui.IsKeyPressed(ImGuiKey.Enter) || ImGui.IsKeyPressed(ImGuiKey.KeypadEnter)))
            Activate(_sel);
        if (_sel != null && ImGui.IsKeyPressed(ImGuiKey.Space))
        {
            if (_sel.Kind == "audio")
                _preview.ToggleAudio();
        }
        bool ctrl = ImGui.GetIO().KeyCtrl || ImGui.GetIO().KeySuper;
        if (_sel != null && ctrl && !ImGui.GetIO().KeyShift && ImGui.IsKeyPressed(ImGuiKey.C, false))
            CopyRes(_sel);
    }

    private void Select(AssetEntry e, int i)
    {
        _sel = e;
        _selIndex = i;
        if (_showPreview)
            _preview.Show(e);
        if (!ReferenceEquals(_usagesFor, e))
        {
            _usages = null;
            _usagesTask = null;
            _usagesFor = null;
        }
    }

    // ═════════════════════════════════════════════════════════════════════
    //  actions
    // ═════════════════════════════════════════════════════════════════════

    private void Activate(AssetEntry e)
    {
        switch (e.Kind)
        {
            case "model" or "scene" or "prefab":
                {
                    var r = S.Viewport.ImageRect;
                    InstanceAt(e, new Vector2(r.W / 2, r.H / 2));
                    break;
                }
            case "data" or "resource" or "ui":
                if (DataOpener?.Invoke(S, e.Path) != true)
                    S.Source.Show(e.Path, 1);
                break;
            case "audio":
                _preview.Show(e);
                _preview.ToggleAudio();
                break;
            case "style":
                S.Source.Show(e.Path, 1);
                break;
            default:
                _showPreview = true;
                _preview.Show(e);
                break;
        }
    }

    /// <summary>Set by the Data Tables panel: open a JSON file there (returns false when it can't).</summary>
    internal static Func<EditorShell, string, bool>? DataOpener;

    private void ContextMenu(AssetEntry e)
    {
        EditorTheme.Dim(e.FileName);
        ImGui.Separator();
        if (e.Kind is "model" or "scene" or "prefab")
        {
            if (ImGui.MenuItem("Instance into the scene", "Enter"))
                Activate(e);
            ImGui.Separator();
        }
        if (ImGui.MenuItem("Copy res:// path", "Ctrl+C"))
            CopyRes(e);
        if (ImGui.MenuItem("Copy C# snippet"))
        {
            var sn = Snippet(e);
            ImGui.SetClipboardText(sn);
            S.Notify($"Copied: {sn.Split('\n')[0]}");
        }
        if (ImGui.MenuItem("Copy absolute path"))
        {
            ImGui.SetClipboardText(e.Path);
            S.Notify("Path copied");
        }
        if (ImGui.MenuItem("Copy context for Claude"))
        {
            var md = ContextMarkdown(e, includeUsages: _usagesFor == e);
            ImGui.SetClipboardText(md);
            S.Notify($"Copied context for Claude ({md.Length:N0} chars)");
        }
        ImGui.Separator();
        if (ImGui.MenuItem("Find usages"))
            FindUsages(e);
        if (e.Ext.EndsWith(".json", StringComparison.Ordinal) || e.Kind is "style")
        {
            if (e.Kind is "data" or "resource" or "ui" && DataOpener != null && ImGui.MenuItem("Edit in Data Tables"))
                DataOpener(S, e.Path);
            if (ImGui.MenuItem("Show in Source"))
                S.Source.Show(e.Path, 1);
        }
        if (ImGui.MenuItem("Open in code editor"))
            S.OpenInEditor(e.Path, 1);
        if (ImGui.MenuItem("Inspect"))
            S.InspectObject(new AssetRef(this, e));
        if (ThumbCache.HasThumbKind(e.Kind) && ImGui.MenuItem("Regenerate thumbnail"))
            Thumbs.Forget(e);
    }

    private void CopyRes(AssetEntry e)
    {
        ImGui.SetClipboardText(e.ResPath);
        S.Notify($"Copied {e.ResPath}");
    }

    internal string Snippet(AssetEntry e)
    {
        string? type = null;
        if (e.Kind == "resource" && e.Ext != ".env.json")
            try
            {
                type = (JsonNode.Parse(File.ReadAllText(e.Path), documentOptions: new System.Text.Json.JsonDocumentOptions { CommentHandling = System.Text.Json.JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject)?["type"]?.ToString();
            }
            catch { }
        return Game.Snippet(e, type);
    }

    internal void FindUsages(AssetEntry e)
    {
        _showPreview = true;
        Select(e, _view.IndexOf(e));
        _usagesFor = e;
        _usages = null;
        var all = Catalog.All;
        _usagesTask = Task.Run(() => AssetUsages.Find(S, e, all));
    }

    /// <summary>Instance a model / scene / prefab where the viewport pixel <paramref name="px"/> hits the world (or the
    /// ground plane), under the current scene root; one undo step; selects it.</summary>
    internal SimObject? InstanceAt(AssetEntry e, Vector2 px)
    {
        var w = S.World;
        var parent = w.Scene.Tree?.CurrentScene ?? w.LoadedSceneRoot ?? w.Scene.Root;
        var node = Game.Instantiate(S, e, parent, out var msg);
        if (node == null)
        {
            S.Notify(msg, EditorTheme.Err);
            return null;
        }
        var (vw, vh) = S.Viewport.LogicalSize;
        var ray = S.Viewport.ActiveCamera.ScreenRay(px.X, px.Y, vw, vh);
        Vector3 at;
        if (Picking.Pick(w, ray) is { } hit)
            at = hit.Point;
        else if (MathF.Abs(ray.Direction.Y) > 1e-4f && -ray.Origin.Y / ray.Direction.Y is var t && t > 0 && t < 5000)
            at = ray.Origin + ray.Direction * t;
        else
            at = S.Viewport.ActiveCamera.Target;
        if (parent.Parent != null && Matrix4x4.Invert(parent.WorldMatrix, out var inv))
            at = Vector3.Transform(at, inv);
        node.Transform.Position = at;
        S.Undo.Push(new AddNodeCommand(node, parent, $"Instance {e.FileName}"));
        S.Select(node);
        S.Notify($"{msg} at ({at.X:0.##}, {at.Y:0.##}, {at.Z:0.##}) — Ctrl+Z removes it", EditorTheme.Ok);
        return node;
    }

    // ═════════════════════════════════════════════════════════════════════
    //  preview pane
    // ═════════════════════════════════════════════════════════════════════

    private void PreviewPane(float width)
    {
        var e = _sel;
        if (e == null)
        {
            EditorTheme.Hint("Select an asset.");
            return;
        }
        if (!ReferenceEquals(_preview.Entry, e))
            _preview.Show(e);
        ImGui.PushFont(EditorTheme.Or(EditorTheme.HeadFont));
        ImGui.TextUnformatted(e.FileName);
        ImGui.PopFont();
        FeatureUi.Tag(e.Kind, FeatureUi.KindColor(e.Kind));
        ImGui.SameLine();
        EditorTheme.Dim($"{FeatureUi.Bytes(e.Size)} · {e.Mtime.ToLocalTime():yyyy-MM-dd HH:mm}");
        if (EditorTheme.LinkText(e.ResPath, "Click to copy the res:// path"))
            CopyRes(e);
        if (ImGui.SmallButton($"{Icons.Copy} C#"))
        {
            var sn = Snippet(e);
            ImGui.SetClipboardText(sn);
            S.Notify($"Copied: {sn.Split('\n')[0]}");
        }
        EditorTheme.Tooltip(Snippet(e));
        ImGui.SameLine();
        if (ImGui.SmallButton($"{Icons.Search} Usages"))
            FindUsages(e);
        EditorTheme.Tooltip("Search the project's C# and JSON for this asset");
        ImGui.SameLine();
        if (ImGui.SmallButton("Context"))
        {
            var md = ContextMarkdown(e, includeUsages: _usagesFor == e);
            ImGui.SetClipboardText(md);
            S.Notify($"Copied context for Claude ({md.Length:N0} chars)");
        }
        EditorTheme.Tooltip("Copy context for Claude (Ctrl+Shift+C while this panel is focused)");
        if (e.Kind is "model" or "scene" or "prefab")
        {
            ImGui.SameLine();
            if (ImGui.SmallButton("+ Instance"))
                Activate(e);
            EditorTheme.Tooltip("Add it to the scene at the viewport's centre (or drag the tile into the viewport)");
        }
        if (e.Kind is "data" or "resource" or "ui" && DataOpener != null)
        {
            ImGui.SameLine();
            if (ImGui.SmallButton("Edit"))
                DataOpener(S, e.Path);
            EditorTheme.Tooltip("Open in the Data Tables editor");
        }
        ImGui.Separator();
        Usages(e);
        _preview.Draw(width);
    }

    private void Usages(AssetEntry e)
    {
        if (!ReferenceEquals(_usagesFor, e))
            return;
        if (_usagesTask is { IsCompleted: true } t)
        {
            _usagesTask = null;
            _usages = t.IsFaulted ? new List<AssetUsage>() : t.Result;
        }
        if (_usagesTask != null)
        {
            EditorTheme.Dim($"{FeatureUi.Spinner} searching sources…");
            return;
        }
        if (_usages == null)
            return;
        int strong = _usages.Count(u => u.Strong);
        bool open = ImGui.TreeNodeEx($"Usages: {strong} exact{(_usages.Count > strong ? $", {_usages.Count - strong} by stem" : "")}##usages", ImGuiTreeNodeFlags.DefaultOpen);
        if (open)
        {
            if (_usages.Count == 0)
                EditorTheme.Hint("Not mentioned by name or path — it may be built at runtime (e.g. $\"nat_{kind}_v{n}\").");
            ImGui.BeginChild("##usagelist", new Vector2(0, MathF.Min(180, _usages.Count * ImGui.GetTextLineHeightWithSpacing() + 6)), ImGuiChildFlags.None);
            int k = 0;
            foreach (var u in _usages)
            {
                ImGui.PushID(k++);
                if (ImGui.Selectable("##u", false, ImGuiSelectableFlags.AllowDoubleClick))
                {
                    if (ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left))
                        S.OpenInEditor(u.File, u.Line);
                    else
                        S.Source.Show(u.File, u.Line);
                }
                bool hov = ImGui.IsItemHovered();
                ImGui.SameLine(4);
                EditorTheme.Colored(u.Strong ? EditorTheme.Link : EditorTheme.TextDim, FeatureUi.Where(S, u.File, u.Line));
                ImGui.SameLine();
                ImGui.PushFont(EditorTheme.Or(EditorTheme.MonoFont));
                EditorTheme.Dim(ObjectInspector.Trunc(u.Text, 90));
                ImGui.PopFont();
                if (hov)
                    EditorTheme.TipNow($"{u.Text}\n\nmatched \"{u.Match}\"{(u.Strong ? "" : " (stem — weaker)")}");
                ImGui.PopID();
            }
            ImGui.EndChild();
            ImGui.TreePop();
        }
        ImGui.Separator();
    }

    // ═════════════════════════════════════════════════════════════════════
    //  context for Claude
    // ═════════════════════════════════════════════════════════════════════

    private string? ContextFor(EditorShell s, SimObject? n, object? obj)
    {
        if (obj is AssetRef ar)
            return ContextMarkdown(ar.Entry, includeUsages: true);
        if (!Focused || _sel == null || !ReferenceEquals(n, s.Selected) || !ReferenceEquals(obj, s.InspectedObject))
            return null;
        return ContextMarkdown(_sel, includeUsages: _usagesFor == _sel);
    }

    internal string ContextMarkdown(AssetEntry e, bool includeUsages)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"## Asset: `{e.ResPath}`");
        sb.AppendLine();
        sb.AppendLine($"- Project: `{S.ProjectRoot}`");
        sb.AppendLine($"- File: `{e.Path}` ({e.Kind}, {FeatureUi.Bytes(e.Size)}, modified {e.Mtime.ToLocalTime():yyyy-MM-dd HH:mm})");
        sb.AppendLine($"- Use it: `{Snippet(e).Replace("\n", " ")}`");
        var th = Thumbs.Get(e);
        if (th.Info != null)
            sb.AppendLine($"- {th.Info}");
        if (th.File != null && File.Exists(th.File))
            sb.AppendLine($"- Thumbnail: `{th.File}`");
        if (e.Kind == "model")
        {
            var f = ReferenceEquals(_preview.Entry, e) ? _preview.Facts : null;
            try
            {
                f ??= LoadFacts(e);
            }
            catch { }
            if (f != null)
            {
                var sz = f.Max - f.Min;
                sb.AppendLine($"- Model: {f.Nodes} nodes, {f.Meshes} meshes{(f.Skinned > 0 ? $" ({f.Skinned} skinned, {f.Joints} joints)" : "")}, {f.Triangles:N0} triangles, {f.Vertices:N0} vertices, size {sz.X:0.###}×{sz.Y:0.###}×{sz.Z:0.###} m");
                sb.AppendLine($"- Materials: {string.Join(", ", f.Materials.Select(m => $"`{m.Name}`"))}");
            }
        }
        if (e.Ext.EndsWith(".json", StringComparison.Ordinal) && e.Size < 6000)
        {
            sb.AppendLine();
            sb.AppendLine("```json");
            sb.AppendLine(File.ReadAllText(e.Path).TrimEnd());
            sb.AppendLine("```");
        }
        if (includeUsages)
        {
            var us = ReferenceEquals(_usagesFor, e) && _usages != null ? _usages : AssetUsages.Find(S, e, Catalog.All, 40);
            sb.AppendLine();
            sb.AppendLine($"### Usages ({us.Count(u => u.Strong)} exact, {us.Count(u => !u.Strong)} by stem `{AssetUsages.Stem(e.Name)}`)");
            sb.AppendLine();
            foreach (var u in us.Take(40))
                sb.AppendLine($"- `{FeatureUi.Where(S, u.File, u.Line)}`{(u.Strong ? "" : " (stem)")}: `{u.Text}`");
        }
        sb.AppendLine();
        sb.AppendLine($"_Editor HTTP: `curl \"localhost:PORT/editor/assets/info?path={Uri.EscapeDataString(e.Rel)}\"`_");
        return sb.ToString();
    }

    private ModelFacts LoadFacts(AssetEntry e)
    {
        int ids = -1_400_000_000;
        var node = GlbLoader.Parse(File.ReadAllBytes(e.Path), e.Name, () => ids--, Game.GltfMaterialResolver);
        var f = ModelFacts.Of(node);
        void Dispose(SimObject n)
        {
            foreach (var c in n.Components)
            {
                if (c is MeshComponent mc)
                    mc.Mesh.Dispose();
                else if (c is SkinnedMeshComponent sk)
                    sk.Mesh.Dispose();
            }
            foreach (var ch in n.Children)
                Dispose(ch);
        }
        Dispose(node);
        return f;
    }

    // ═════════════════════════════════════════════════════════════════════
    //  HTTP: /editor/assets/*
    // ═════════════════════════════════════════════════════════════════════

    private AssetEntry Entry(IDictionary<string, string> q)
    {
        var p = EditorApiRoutes.Q(q, "path") ?? EditorApiRoutes.Q(q, "file") ?? throw new ArgumentException("path= is required (res://…, project-relative or absolute)");
        Catalog.EnsureScanned();
        return Catalog.Find(p) ?? throw new ArgumentException($"no asset '{p}' (rescan? kinds: {string.Join(" ", AssetCatalog.Kinds)})");
    }

    private static JsonObject EntryJson(AssetEntry e) => new()
    {
        ["path"] = e.Path,
        ["rel"] = e.Rel,
        ["res"] = e.ResPath,
        ["name"] = e.Name,
        ["kind"] = e.Kind,
        ["size"] = e.Size,
    };

    private JsonObject HandleApi(EditorShell s, string cmd, IDictionary<string, string> q)
    {
        switch (cmd)
        {
            case "" or "list":
                {
                    Catalog.EnsureScanned();
                    var kinds = (EditorApiRoutes.Q(q, "kind") ?? EditorApiRoutes.Q(q, "kinds") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).ToHashSet();
                    var list = Catalog.Filter(EditorApiRoutes.Q(q, "filter") ?? EditorApiRoutes.Q(q, "q") ?? "", kinds, EditorApiRoutes.Q(q, "folder"));
                    int offset = Math.Max(0, EditorApiRoutes.I(q, "offset") ?? 0), limit = Math.Clamp(EditorApiRoutes.I(q, "limit") ?? 200, 0, 100_000);
                    var counts = new JsonObject();
                    foreach (var g in list.GroupBy(e => e.Kind).OrderBy(g => g.Key))
                        counts[g.Key] = g.Count();
                    var all = new JsonObject();
                    foreach (var (k, n) in Catalog.CountByKind.OrderBy(kv => kv.Key))
                        all[k] = n;
                    return new JsonObject
                    {
                        ["root"] = Catalog.Root,
                        ["total"] = Catalog.All.Count,
                        ["matched"] = list.Count,
                        ["counts"] = counts,
                        ["allCounts"] = all,
                        ["scanMs"] = Math.Round(Catalog.ScanMs, 1),
                        ["items"] = new JsonArray(list.Skip(offset).Take(limit).Select(e => (JsonNode)EntryJson(e)).ToArray()),
                    };
                }
            case "rescan":
                {
                    var sw = Stopwatch.StartNew();
                    Catalog.Rescan();
                    while (Catalog.Scanning && sw.Elapsed.TotalSeconds < 30)
                        Thread.Sleep(5);
                    Catalog.Poll();
                    Thumbs.Clear();
                    return new JsonObject { ["total"] = Catalog.All.Count, ["ms"] = Math.Round(sw.Elapsed.TotalMilliseconds, 1) };
                }
            case "thumb":
                {
                    var e = Entry(q);
                    var sw = Stopwatch.StartNew();
                    if (EditorApiRoutes.Q(q, "regen") is "1" or "true")
                        Thumbs.Forget(e);   // render it again, even if made already
                    var t = Thumbs.GenerateNow(e);
                    var j = EntryJson(e);
                    j["state"] = t.State.ToString();
                    if (t.State is ThumbState.NoThumb)
                    {
                        j["note"] = t.Error ?? $"{e.Kind} files have no thumbnail";
                        return j;
                    }
                    if (t.State is ThumbState.Failed)
                        throw new InvalidOperationException($"thumbnail failed: {t.Error}");
                    j["thumb"] = t.File;
                    j["hash"] = t.Hash;
                    j["cached"] = t.FromCache;
                    j["width"] = t.W;
                    j["height"] = t.H;
                    j["ms"] = Math.Round(sw.Elapsed.TotalMilliseconds, 1);
                    j["renderMs"] = Math.Round(t.Ms, 1);
                    if (e.Kind == "model" && !t.FromCache)
                        j["parseMs"] = Math.Round(Thumbs.LastParseMs, 1);
                    if (t.Info != null)
                        j["info"] = t.Info;
                    if (t.File != null && File.Exists(t.File))
                    {
                        var img = StbImageSharp.ImageResult.FromMemory(File.ReadAllBytes(t.File), StbImageSharp.ColorComponents.RedGreenBlueAlpha);
                        var (mean, std, cover) = ImageStats(img.Data);
                        j["mean"] = Math.Round(mean, 2);
                        j["stddev"] = Math.Round(std, 2);
                        j["coverage"] = Math.Round(cover, 3);
                        j["bytes"] = new FileInfo(t.File).Length;
                        if (EditorApiRoutes.Q(q, "out") is { } outp)
                        {
                            File.Copy(t.File, Path.GetFullPath(outp), true);
                            j["out"] = Path.GetFullPath(outp);
                        }
                    }
                    return j;
                }
            case "info":
                {
                    var e = Entry(q);
                    var j = EntryJson(e);
                    j["snippet"] = Snippet(e);
                    j["mtime"] = e.Mtime.ToString("o");
                    switch (e.Kind)
                    {
                        case "model":
                            j["model"] = LoadFacts(e).ToJson();
                            break;
                        case "texture":
                            {
                                using var fs = File.OpenRead(e.Path);
                                var info = StbImageSharp.ImageInfo.FromStream(fs);
                                if (info is { } ii)
                                {
                                    j["width"] = ii.Width;
                                    j["height"] = ii.Height;
                                    j["components"] = ii.ColorComponents.ToString();
                                }
                                break;
                            }
                        case "audio":
                            if (Wav.Read(e.Path) is { } w)
                            {
                                j["seconds"] = Math.Round(w.Seconds, 3);
                                j["channels"] = w.Channels;
                                j["rate"] = w.Rate;
                                j["bits"] = w.Bits;
                            }
                            break;
                        default:
                            if (e.Ext.EndsWith(".json", StringComparison.Ordinal))
                            {
                                var node = JsonNode.Parse(File.ReadAllText(e.Path), documentOptions: new System.Text.Json.JsonDocumentOptions { CommentHandling = System.Text.Json.JsonCommentHandling.Skip, AllowTrailingCommas = true });
                                if (node is JsonObject o)
                                    j["keys"] = new JsonArray(o.Select(kv => (JsonNode)kv.Key).ToArray());
                                else if (node is JsonArray a)
                                    j["items"] = a.Count;
                            }
                            break;
                    }
                    return j;
                }
            case "usages":
                {
                    var e = Entry(q);
                    var us = AssetUsages.Find(s, e, Catalog.All, EditorApiRoutes.I(q, "limit") ?? 200);
                    if (EditorApiRoutes.B(q, "show"))
                    {
                        FindUsages(e);
                        Focus();
                    }
                    return new JsonObject
                    {
                        ["asset"] = e.ResPath,
                        ["exact"] = us.Count(u => u.Strong),
                        ["byStem"] = us.Count(u => !u.Strong),
                        ["stem"] = AssetUsages.Stem(e.Name),
                        ["usages"] = new JsonArray(us.Select(u => (JsonNode)new JsonObject { ["file"] = u.File, ["line"] = u.Line, ["text"] = u.Text, ["match"] = u.Match, ["exact"] = u.Strong }).ToArray()),
                    };
                }
            case "snippet":
                {
                    var e = Entry(q);
                    return new JsonObject { ["res"] = e.ResPath, ["csharp"] = Snippet(e), ["style"] = Game.CodeFirstStyle ? "game Assets.*" : "engine" };
                }
            case "instance":
                {
                    var e = Entry(q);
                    var r = S.Viewport.ImageRect;
                    var px = new Vector2(EditorApiRoutes.Q(q, "x") is { } xs && float.TryParse(xs, System.Globalization.CultureInfo.InvariantCulture, out var x) ? x : r.W / 2,
                                         EditorApiRoutes.Q(q, "y") is { } ys && float.TryParse(ys, System.Globalization.CultureInfo.InvariantCulture, out var y) ? y : r.H / 2);
                    var n = InstanceAt(e, px) ?? throw new InvalidOperationException("instancing failed (see /editor/console)");
                    return new JsonObject { ["node"] = NodePaths.PathOf(n), ["position"] = MemberPath.ToJson(n.Transform.Position), ["undo"] = s.Undo.History.Count };
                }
            case "select" or "show":
                {
                    var e = Entry(q);
                    RefreshView();
                    Focus();
                    _showPreview = true;
                    Select(e, _view.IndexOf(e));
                    _scrollToSel = true;
                    return EntryJson(e);
                }
            case "context":
                return new JsonObject { ["markdown"] = ContextMarkdown(Entry(q), includeUsages: !EditorApiRoutes.B(q, "nousages")) };
            case "prefetch" or "generate":
                {
                    // queue thumbnails like the grid does for visible tiles (background + one render per frame)
                    Catalog.EnsureScanned();
                    var kinds = (EditorApiRoutes.Q(q, "kind") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).ToHashSet();
                    var list = Catalog.Filter(EditorApiRoutes.Q(q, "filter") ?? "", kinds, EditorApiRoutes.Q(q, "folder")).Where(e => ThumbCache.HasThumbKind(e.Kind))
                        .Skip(EditorApiRoutes.I(q, "offset") ?? 0).Take(EditorApiRoutes.I(q, "limit") ?? 100).ToList();
                    foreach (var e in list)
                        Thumbs.Request(e);
                    return new JsonObject { ["queued"] = list.Count, ["pending"] = Thumbs.Pending };
                }
            case "focus":
                Focus();
                return new JsonObject { ["focused"] = "assets" };
            case "stats":
                if (EditorApiRoutes.B(q, "reset"))
                {
                    Thumbs.ResetStats();
                    MaxDrawMs = 0;
                }
                return new JsonObject
                {
                    ["files"] = Catalog.All.Count,
                    ["scanMs"] = Math.Round(Catalog.ScanMs, 1),
                    ["thumbsLive"] = Thumbs.Live,
                    ["pending"] = Thumbs.Pending,
                    ["cacheHits"] = Thumbs.CacheHits,
                    ["generated"] = Thumbs.Generated,
                    ["rendered"] = Thumbs.Rendered,
                    ["failed"] = Thumbs.Failed,
                    ["lastRenderMs"] = Math.Round(Thumbs.LastRenderMs, 2),
                    ["maxRenderMs"] = Math.Round(Thumbs.MaxRenderMs, 2),
                    ["avgRenderMs"] = Thumbs.Rendered > 0 ? Math.Round(Thumbs.TotalRenderMs / Thumbs.Rendered, 2) : 0,
                    ["panelMs"] = Math.Round(DrawMs, 3),
                    ["panelMaxMs"] = Math.Round(MaxDrawMs, 3),
                    ["cacheDir"] = Thumbs.Dir,
                    ["phases"] = Thumbs.PhaseSummary,
                    ["thumbTickMs"] = Math.Round(Thumbs.TickMs, 3),
                    ["thumbTickMaxMs"] = Math.Round(Thumbs.MaxTickMs, 3),
                    ["thumbTickRecentMaxMs"] = Math.Round(Thumbs.RecentMaxTickMs, 3),
                };
            default:
                throw new ArgumentException($"unknown assets endpoint '{cmd}' (list thumb info usages snippet instance select context rescan stats)");
        }
    }

    /// <summary>Luminance mean / std-dev over the opaque pixels, and the opaque fraction.</summary>
    private static (double Mean, double Std, double Coverage) ImageStats(byte[] px)
    {
        double sum = 0, sum2 = 0;
        int n = 0, total = px.Length / 4;
        for (int i = 0; i < px.Length; i += 4)
        {
            if (px[i + 3] < 16)
                continue;
            double l = 0.2126 * px[i] + 0.7152 * px[i + 1] + 0.0722 * px[i + 2];
            sum += l;
            sum2 += l * l;
            n++;
        }
        double mean = n > 0 ? sum / n : 0;
        return (mean, n > 0 ? Math.Sqrt(Math.Max(0, sum2 / n - mean * mean)) : 0, total > 0 ? n / (double)total : 0);
    }
}

/// <summary>An asset shown in the Inspector ("Inspect" in the asset browser): its facts as rows, and context export.</summary>
internal sealed class AssetRef : IInspectable, IEditorContextSource
{
    private readonly AssetBrowserPanel _panel;
    public AssetEntry Entry
    {
        get;
    }
    public AssetRef(AssetBrowserPanel panel, AssetEntry e)
    {
        _panel = panel;
        Entry = e;
    }
    public string Path => Entry.ResPath;
    public string Kind => Entry.Kind;
    public string Size => FeatureUi.Bytes(Entry.Size);
    public string Snippet => _panel.Snippet(Entry);
    public string InspectorTitle => $"{Entry.FileName} ({Entry.Kind})";
    public string ContextMarkdown(EditorShell shell) => _panel.ContextMarkdown(Entry, includeUsages: true);
    public override string ToString() => Entry.ResPath;
}
