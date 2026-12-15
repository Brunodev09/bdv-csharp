// [wyrdmark-editor] Gallery: the game's content as cards — pieces, creatures, trees, items… from the game's IAssetGallerySource
// (WYRDMARK: the exported port-assets manifests, later its asset packs) or, without one, the project's model files by folder.
// Thumbnails come from the Assets panel's pipeline (cached by content), facts from the source; a card drags into the viewport,
// "Spawn" puts it into the running game (the source's own spawn) or instances the model there. HTTP /editor/gallery.
using System.Numerics;
using System.Text.Json.Nodes;
using ImGuiNET;

namespace BdvEngine.Editor;

[EditorPanel("Gallery", 64, openByDefault: false, Dock = DockArea.Center)]
internal sealed class GalleryPanel : FeaturePanel
{
    protected override string Title => "Gallery###bdv_gallery";
    protected override Vector2 Padding => new(6, 6);

    private readonly List<IAssetGallerySource> _sources = new();
    private int _src;
    private IAssetGallerySource Src => _sources[Math.Clamp(_src, 0, _sources.Count - 1)];
    private string? _cat;
    private readonly Dictionary<(IAssetGallerySource, string), Task<List<GalleryItem>>> _items = new();
    private string _filter = "";
    private float _tile = 112;
    private GalleryItem? _sel;
    private readonly Dictionary<string, AssetEntry> _entries = new(StringComparer.Ordinal);
    public int Spawned
    {
        get; private set;
    }

    public GalleryPanel(EditorShell s) : base(s)
    {
        _sources.AddRange(s.WorldTools.Galleries);
        _sources.Add(new ProjectModelsGallery(s));
        EditorApiRoutes.Register("gallery", Api, "(state: sources, categories + counts) | items?source=&category=&filter=&limit= | thumb?category=&id= (renders now) | spawn?category=&id=&x=&z= | select?category=&id=");
    }

    private ThumbCache? Thumbs => Find<AssetBrowserPanel>(S)?.Thumbs;

    private Task<List<GalleryItem>> ItemsOf(IAssetGallerySource src, string cat)
    {
        if (_items.TryGetValue((src, cat), out var t))
            return t;
        t = Task.Run(() => src.Items(cat).ToList());
        _items[(src, cat)] = t;
        return t;
    }

    /// <summary>Every category's items, waiting for them (HTTP).</summary>
    private List<GalleryItem> ItemsNow(IAssetGallerySource src, string cat)
    {
        var t = ItemsOf(src, cat);
        if (!t.Wait(TimeSpan.FromSeconds(60)))
            throw new TimeoutException($"{src.Name}: items of '{cat}' still loading");
        return t.Result;
    }

    internal string? ResolvePath(IAssetGallerySource src, string? path)
    {
        if (string.IsNullOrEmpty(path))
            return null;
        if (Path.IsPathRooted(path))
            return path;
        return Path.Combine(src.Root ?? S.ProjectRoot, path);
    }

    private AssetEntry? EntryFor(IAssetGallerySource src, GalleryItem it, bool icon = false)
    {
        var path = ResolvePath(src, icon ? it.IconPath : it.ModelPath);
        if (path == null)
            return null;
        if (_entries.TryGetValue(path, out var e))
            return e;
        var ext = Path.GetExtension(path).ToLowerInvariant();
        string kind = ext is ".glb" or ".gltf" or ".obj" or ".fbx" ? "model" : ext is ".png" or ".jpg" or ".jpeg" ? "texture" : "data";
        long size = 0;
        DateTime mt = default;
        try
        {
            var fi = new FileInfo(path);
            size = fi.Length;
            mt = fi.LastWriteTimeUtc;
        }
        catch { }
        e = new AssetEntry
        {
            Path = path,
            Rel = CreationSites.Relative(path, S.ProjectRoot),
            Name = Path.GetFileNameWithoutExtension(path),
            FileName = Path.GetFileName(path),
            Ext = ext,
            Kind = kind,
            Dir = Path.GetFileName(Path.GetDirectoryName(path) ?? ""),
            Size = size,
            Mtime = mt,
        };
        _entries[path] = e;
        return e;
    }

    // ═════════════════════════════════════════════════════════════════════
    //  UI
    // ═════════════════════════════════════════════════════════════════════

    protected override void DrawPanel()
    {
        if (_sources.Count > 1)
        {
            ImGui.SetNextItemWidth(200);
            if (ImGui.BeginCombo("##gsrc", Src.Name))
            {
                for (int i = 0; i < _sources.Count; i++)
                if (ImGui.Selectable(_sources[i].Name, i == _src))
                {
                    _src = i;
                    _cat = null;
                    _sel = null;
                }
                ImGui.EndCombo();
            }
            ImGui.SameLine();
        }
        else
        {
            EditorTheme.Dim(Src.Name);
            ImGui.SameLine();
        }
        ImGui.SetNextItemWidth(200);
        ImGui.InputTextWithHint("##gf", $"{Icons.Search} filter", ref _filter, 64);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(110);
        ImGui.SliderFloat("##tile", ref _tile, 64, 220, "tiles %.0f px");
        string? note = null;
        try
        {
            note = Src.Note;
        }
        catch { }
        if (note != null)
        {
            ImGui.SameLine();
            EditorTheme.Colored(EditorTheme.Warn, note);
        }

        IReadOnlyList<string> cats;
        try
        {
            cats = Src.Categories;
        }
        catch (Exception e) { EditorTheme.Colored(EditorTheme.Err, e.Message); return; }
        if (cats.Count == 0)
        {
            EditorTheme.Hint("Nothing to show.");
            return;
        }
        _cat ??= cats[0];
        var avail = ImGui.GetContentRegionAvail();
        float left = MathF.Min(170, avail.X * 0.2f), right = _sel != null ? MathF.Min(300, avail.X * 0.3f) : 0;
        ImGui.BeginChild("gcats", new Vector2(left, avail.Y), ImGuiChildFlags.Borders);
        foreach (var c in cats)
        {
            var t = ItemsOf(Src, c);
            string count = t.IsCompletedSuccessfully ? t.Result.Count.ToString("N0") : t.IsFaulted ? "!" : "…";
            if (ImGui.Selectable($"{c}  ({count})##c{c}", c == _cat))
            {
                _cat = c;
            }
            if (t.IsFaulted && ImGui.IsItemHovered())
                EditorTheme.TipNow(t.Exception?.InnerException?.Message ?? "failed");
        }
        ImGui.EndChild();
        ImGui.SameLine(0, 4);
        ImGui.BeginChild("ggrid", new Vector2(avail.X - left - right - (right > 0 ? 8 : 4), avail.Y));
        try
        {
            Grid();
        }   // (2026-11-27, main) EndChild in finally: an exception must not leave ImGui's window stack open (editor abort)
        catch (Exception e) { ImGui.TextColored(new Vector4(1, 0.5f, 0.4f, 1), $"gallery: {e.GetType().Name}: {e.Message}"); }
        finally { ImGui.EndChild(); }
        if (_sel != null)
        {
            ImGui.SameLine(0, 4);
            ImGui.BeginChild("gsel", new Vector2(right, avail.Y), ImGuiChildFlags.Borders);
            try
            {
                Detail(_sel);
            }
            catch (Exception e) { ImGui.TextColored(new Vector4(1, 0.5f, 0.4f, 1), $"detail: {e.Message}"); }
            finally { ImGui.EndChild(); }
        }
    }

    private void Grid()
    {
        var t = ItemsOf(Src, _cat!);
        if (!t.IsCompleted)
        {
            EditorTheme.Dim("loading…");
            return;
        }
        if (t.IsFaulted)
        {
            EditorTheme.Colored(EditorTheme.Err, t.Exception?.InnerException?.Message ?? "failed");
            return;
        }
        var items = _filter.Length == 0 ? t.Result : t.Result.Where(i => (i.Label ?? i.Id).Contains(_filter, StringComparison.OrdinalIgnoreCase) || i.Id.Contains(_filter, StringComparison.OrdinalIgnoreCase)).ToList();
        float w = ImGui.GetContentRegionAvail().X;
        int cols = Math.Max(1, (int)(w / (_tile + 8)));
        int rows = (items.Count + cols - 1) / cols;
        float rowH = _tile + ImGui.GetTextLineHeightWithSpacing() + 10;
        unsafe
        {
            var cp = new ImGuiListClipperPtr(ImGuiNative.ImGuiListClipper_ImGuiListClipper());
            cp.Begin(rows, rowH);
            var thumbs = Thumbs;
            while (cp.Step())
                for (int r = cp.DisplayStart; r < cp.DisplayEnd; r++)
                {
                    for (int c = 0; c < cols; c++)
                    {
                        int i = r * cols + c;
                        if (i >= items.Count)
                            break;
                        if (c > 0)
                            ImGui.SameLine(0, 8);
                        Card(items[i], thumbs, i);
                    }
                }
            cp.End();
            cp.Destroy();
        }
    }

    private void Card(GalleryItem it, ThumbCache? thumbs, int index)
    {
        ImGui.PushID(index);
        ImGui.BeginGroup();
        var p0 = ImGui.GetCursorScreenPos();
        bool sel = ReferenceEquals(_sel, it) || _sel != null && _sel.Id == it.Id && _sel.Category == it.Category;
        if (ImGui.Selectable("##card", sel, ImGuiSelectableFlags.AllowDoubleClick, new Vector2(_tile, _tile + ImGui.GetTextLineHeight() + 4)))
        {
            _sel = it;
            if (ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left))
                Spawn(Src, it, null);
        }
        var model = ResolvePath(Src, it.ModelPath);
        if (model != null)
            EditorDragDrop.FileSource(model, it.Label ?? it.Id);
        if (ImGui.IsItemHovered())
            EditorTheme.TipNow($"{it.Label ?? it.Id}  [{it.Category}]{(it.Detail != null ? "\n" + it.Detail : "")}\nclick: details · double-click: spawn at the view centre · drag into the viewport");
        var dl = ImGui.GetWindowDrawList();
        var e = EntryFor(Src, it) ?? EntryFor(Src, it, icon: true);
        var th = e != null && thumbs != null && ThumbCache.HasThumbKind(e.Kind) ? thumbs.Request(e) : null;
        if (th is { Gl: not 0 } && ImGui.IsRectVisible(p0, p0 + new Vector2(_tile)))
            dl.AddImage((IntPtr)th.Gl, p0 + new Vector2(4), p0 + new Vector2(_tile - 4), th.Uv0, th.Uv1);
        else
            dl.AddRectFilled(p0 + new Vector2(4), p0 + new Vector2(_tile - 4), EditorTheme.U32(new Vector4(0.16f, 0.18f, 0.21f, 1)), 4);
        if (th is { State: ThumbState.Failed or ThumbState.NoThumb })
            dl.AddText(p0 + new Vector2(8, 8), EditorTheme.U32(EditorTheme.TextDim), model == null ? "no model" : "no thumb");
        var label = it.Label ?? it.Id;
        while (label.Length > 3 && ImGui.CalcTextSize(label).X > _tile - 4)
            label = label[..^2];
        dl.AddText(p0 + new Vector2(4, _tile), EditorTheme.U32(sel ? EditorTheme.Selection : EditorTheme.Text), label);
        ImGui.EndGroup();
        ImGui.PopID();
    }

    private void Detail(GalleryItem it)
    {
        ImGui.TextUnformatted(it.Label ?? it.Id);
        EditorTheme.Dim($"{it.Category} · {it.Id}");
        float w = ImGui.GetContentRegionAvail().X;
        var e = EntryFor(Src, it) ?? EntryFor(Src, it, icon: true);
        var th = e != null && Thumbs != null && ThumbCache.HasThumbKind(e.Kind) ? Thumbs.Request(e) : null;
        if (th is { Gl: not 0 })
            ImGui.Image((IntPtr)th.Gl, new Vector2(w, w), th.Uv0, th.Uv1);
        if (it.Detail != null)
            EditorTheme.Wrapped(it.Detail);
        if (it.Facts is { Count: > 0 } facts && ObjectInspector.BeginProps("facts"))
        {
            foreach (var (k, v) in facts)
                ObjectInspector.InfoRow(k, v);
            ObjectInspector.EndProps();
        }
        if (ImGui.Button($"{Icons.Play} Spawn at the view centre"))
            Spawn(Src, it, null);
        if (ImGui.Button($"{Icons.Copy} Copy id"))
            ImGui.SetClipboardText(it.Id);
        if (it.Snippet != null)
        {
            ImGui.SameLine();
            if (ImGui.Button("Copy C#"))
                ImGui.SetClipboardText(it.Snippet);
            EditorTheme.Tooltip(it.Snippet);
        }
        var model = ResolvePath(Src, it.ModelPath);
        if (model != null)
        {
            if (ImGui.Button("Show the file"))
                S.OpenInEditor(model, 1, 1);
            ImGui.SameLine();
            if (ImGui.Button("Copy path"))
                ImGui.SetClipboardText(model);
        }
        if (it.Target != null && ImGui.Button("Inspect the def"))
            S.InspectOrSelect(it.Target);
    }

    // ═════════════════════════════════════════════════════════════════════
    //  spawn
    // ═════════════════════════════════════════════════════════════════════

    private JsonObject Spawn(IAssetGallerySource src, GalleryItem it, Vector3? at)
    {
        var hit = at ?? S.Viewport.CenterGroundPoint();
        var p = hit ?? (S.Viewport.UsingGameCamera ? S.World.Camera.Target : S.Viewport.Target);
        if (hit == null)
            p.Y = S.WorldTools.GroundY(p.X, p.Z, p.Y);   // nothing under the view centre: on the world's ground
        try
        {
            if (src.Spawn(it, p))
            {
                Spawned++;
                S.Notify($"{it.Label ?? it.Id} spawned by {src.Name}");
                return new JsonObject { ["by"] = src.Name, ["at"] = MemberPath.ToJson(p) };
            }
        }
        catch (Exception e) { S.Notify($"{src.Name}: spawn failed: {e.Message}", EditorTheme.Err); return new JsonObject { ["ok"] = false, ["error"] = e.Message }; }
        var model = ResolvePath(src, it.ModelPath);
        if (model == null)
        {
            S.Notify($"{it.Id}: nothing to spawn (no model)", EditorTheme.Warn);
            return new JsonObject { ["ok"] = false, ["error"] = "no model" };
        }
        var n = S.InstanceAt(model, null, p);
        if (n == null)
            return new JsonObject { ["ok"] = false, ["error"] = "instancing failed (see the Console)" };
        Spawned++;
        return new JsonObject { ["by"] = "editor", ["node"] = NodePaths.PathOf(n), ["at"] = MemberPath.ToJson(p), ["undo"] = S.Undo.History.Count };
    }

    // ═════════════════════════════════════════════════════════════════════
    //  HTTP
    // ═════════════════════════════════════════════════════════════════════

    private (IAssetGallerySource Src, GalleryItem Item) FindItem(IDictionary<string, string> q)
    {
        var src = SourceOf(q);
        var cat = EditorApiRoutes.Q(q, "category") ?? src.Categories.FirstOrDefault() ?? throw new ArgumentException("category=");
        var id = EditorApiRoutes.Q(q, "id") ?? throw new ArgumentException("id=");
        var it = ItemsNow(src, cat).FirstOrDefault(i => i.Id == id) ?? throw new ArgumentException($"no '{id}' in {src.Name} › {cat}");
        return (src, it);
    }

    private IAssetGallerySource SourceOf(IDictionary<string, string> q)
        => EditorApiRoutes.Q(q, "source") is { } n ? _sources.FirstOrDefault(s => s.Name == n || s.GetType().Name == n) ?? throw new ArgumentException($"no gallery source '{n}'")
         : EditorApiRoutes.I(q, "sourceIndex") is int i ? _sources[Math.Clamp(i, 0, _sources.Count - 1)] : Src;

    private JsonObject Api(EditorShell s, string cmd, IDictionary<string, string> q)
    {
        switch (cmd)
        {
            case "" or "state":
                {
                    var arr = new JsonArray();
                    foreach (var src in _sources)
                    {
                        var cats = new JsonObject();
                        foreach (var c in src.Categories)
                        {
                            var t = ItemsOf(src, c);
                            if (EditorApiRoutes.B(q, "wait"))
                                t.Wait(TimeSpan.FromSeconds(60));
                            cats[c] = t.IsCompletedSuccessfully ? t.Result.Count : t.IsFaulted ? -1 : null;
                        }
                        string? note = null;
                        try
                        {
                            note = src.Note;
                        }
                        catch { }
                        arr.Add(new JsonObject { ["name"] = src.Name, ["type"] = src.GetType().FullName, ["note"] = note, ["categories"] = cats });
                    }
                    return new JsonObject { ["sources"] = arr, ["current"] = Src.Name, ["category"] = _cat, ["selected"] = _sel?.Id, ["spawned"] = Spawned };
                }
            case "items":
                {
                    var src = SourceOf(q);
                    var cat = EditorApiRoutes.Q(q, "category") ?? src.Categories.First();
                    var f = EditorApiRoutes.Q(q, "filter") ?? "";
                    int limit = EditorApiRoutes.I(q, "limit") ?? 50;
                    var items = ItemsNow(src, cat).Where(i => f.Length == 0 || i.Id.Contains(f, StringComparison.OrdinalIgnoreCase) || (i.Label ?? "").Contains(f, StringComparison.OrdinalIgnoreCase)).ToList();
                    return new JsonObject
                    {
                        ["count"] = items.Count,
                        ["items"] = new JsonArray(items.Take(limit).Select(i => (JsonNode)new JsonObject
                        {
                            ["id"] = i.Id,
                            ["label"] = i.Label,
                            ["model"] = ResolvePath(src, i.ModelPath),
                            ["detail"] = i.Detail,
                            ["facts"] = i.Facts is { } fa ? new JsonObject(fa.Select(kv => new KeyValuePair<string, JsonNode?>(kv.Key, kv.Value))) : null,
                            ["snippet"] = i.Snippet,
                        }).ToArray()),
                    };
                }
            case "thumb":
                {
                    var (src, it) = FindItem(q);
                    var e = EntryFor(src, it) ?? EntryFor(src, it, icon: true) ?? throw new ArgumentException($"{it.Id} has no model or icon");
                    var thumbs = Thumbs ?? throw new InvalidOperationException("the Assets panel (thumbnail pipeline) is not available");
                    var t = thumbs.GenerateNow(e);
                    for (int i = 0; i < 200 && (t.File == null || !File.Exists(t.File)) && t.State is not (ThumbState.Failed or ThumbState.NoThumb); i++)
                    {
                        thumbs.Tick(0);
                        Thread.Sleep(10);
                    }
                    double std = 0, cover = 0;
                    if (t.File != null && File.Exists(t.File))
                    {
                        var img = StbImageSharp.ImageResult.FromMemory(File.ReadAllBytes(t.File), StbImageSharp.ColorComponents.RedGreenBlueAlpha);
                        double sum = 0, sum2 = 0;
                        int n = 0, cov = 0;
                        for (int k = 0; k < img.Data.Length; k += 4 * 3)
                        {
                            double l = 0.2126 * img.Data[k] + 0.7152 * img.Data[k + 1] + 0.0722 * img.Data[k + 2];
                            sum += l;
                            sum2 += l * l;
                            n++;
                            if (img.Data[k + 3] > 16)
                                cov++;
                        }
                        double mean = sum / Math.Max(1, n);
                        std = Math.Sqrt(Math.Max(0, sum2 / Math.Max(1, n) - mean * mean));
                        cover = cov / (double)Math.Max(1, n);
                    }
                    return new JsonObject { ["id"] = it.Id, ["file"] = t.File, ["state"] = t.State.ToString(), ["error"] = t.Error, ["cached"] = t.FromCache, ["ms"] = Math.Round(t.Ms, 1), ["stddev"] = Math.Round(std, 2), ["coverage"] = Math.Round(cover, 3), ["model"] = e.Path };
                }
            case "select":
                {
                    var (src, it) = FindItem(q);
                    _src = _sources.IndexOf(src);
                    _cat = it.Category;
                    _sel = it;
                    Focus();
                    return new JsonObject { ["selected"] = it.Id, ["category"] = it.Category };
                }
            case "spawn":
                {
                    var (src, it) = FindItem(q);
                    Vector3? at = null;
                    if (EditorApiRoutes.Q(q, "x") is { } xs && EditorApiRoutes.Q(q, "z") is { } zs)
                    {
                        float x = float.Parse(xs, System.Globalization.CultureInfo.InvariantCulture), z = float.Parse(zs, System.Globalization.CultureInfo.InvariantCulture);
                        at = new Vector3(x, S.WorldTools.GroundY(x, z), z);
                    }
                    return Spawn(src, it, at);
                }
            default:
                throw new ArgumentException($"unknown gallery command '{cmd}'");
        }
    }
}

/// <summary>The Gallery of a game without an <see cref="IAssetGallerySource"/>: every model file of the project, one category per folder.</summary>
internal sealed class ProjectModelsGallery(EditorShell s) : IAssetGallerySource
{
    public string Name => "Project models";
    private List<string>? _files;
    private List<string> Files()
    {
        if (_files != null)
            return _files;
        var res = new List<string>();
        try
        {
            foreach (var f in Directory.EnumerateFiles(s.ProjectRoot, "*.*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = 0, MaxRecursionDepth = 12 }))
            {
                var ext = Path.GetExtension(f).ToLowerInvariant();
                if (ext is not (".glb" or ".gltf"))
                    continue;
                if (f.Contains("/bin/") || f.Contains("/obj/") || f.Contains("/."))
                    continue;
                res.Add(f);
                if (res.Count > 20000)
                    break;
            }
        }
        catch { }
        return _files = res;
    }
    private string Folder(string f)
    {
        var rel = CreationSites.Relative(Path.GetDirectoryName(f)!, s.ProjectRoot);
        return rel.Length == 0 ? "(root)" : rel;
    }
    public IReadOnlyList<string> Categories
    {
        get
        {
            var c = Files().Select(Folder).Distinct().OrderBy(x => x).ToList();
            return c.Count == 0 ? new[] { "(no models)" } : c;
        }
    }
    public IEnumerable<GalleryItem> Items(string category) =>
        Files().Where(f => Folder(f) == category).OrderBy(f => f).Select(f => new GalleryItem(Path.GetFileNameWithoutExtension(f), category, f,
            Facts: new Dictionary<string, string> { ["size"] = WorldUi.Bytes(new FileInfo(f).Length) }));
}
