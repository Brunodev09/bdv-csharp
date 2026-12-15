using System.Diagnostics;
using System.Numerics;
using System.Text.Json.Nodes;
using ImGuiNET;
using Silk.NET.OpenGL;

namespace BdvEngine.Editor;

/// <summary>
/// Every dev view of the game (<c>[DevView("name", "description")]</c>: model galleries, self-tests, stress scenes),
/// grouped by module, searchable, with thumbnails. Running one restarts the game in the editor host with
/// <c>--view &lt;name&gt;</c> (and a preset's flags); <b>Back to game</b> restores the arguments the editor started
/// with. <b>Capture thumbnails</b> walks every view in turn (the batch survives each restart through the host store)
/// and caches a frame of each. HTTP: <c>/editor/devviews</c>, <c>/editor/devviews/run?name=</c>, <c>…/status</c>.
/// </summary>
[EditorPanel("Dev Views", 20, openByDefault: true, Dock = DockArea.BottomLeft)]
internal sealed class DevViewsPanel : FeaturePanel
{
    protected override string Title => "Dev Views###bdv_devviews";
    protected override Vector2 Padding => new(6, 6);

    private List<DevViewInfo> _views = new();
    private readonly string[] _args;
    private readonly string? _current;
    private string _filter = "";
    private bool _thumbsView = true;
    private readonly HashSet<string> _collapsed = new();
    private readonly Dictionary<string, (Texture? Tex, bool Tried)> _thumbs = new();
    private readonly Dictionary<string, string> _thumbKeys = new();
    private readonly FeatureUi.ListNav _nav = new();
    private DevViewInfo? _sel;
    private string _customArgs = "";
    private bool _confirmBatch;
    private readonly string _thumbDir;

    // batch / pending capture state lives in the host store (it survives the restarts it causes)
    private const int SettleTicks = 45;
    private string StoreKey => "devviews:batch:" + S.ProjectRoot;
    private string ShotKey => "devviews:shot:" + S.ProjectRoot;
    private string GameArgsKey => "devviews:gameArgs:" + S.ProjectRoot;
    private JsonObject? _batch;
    private JsonObject? _pendingShot;
    private bool _forcedPlay;
    private readonly Stopwatch _runClock = Stopwatch.StartNew();

    public DevViewsPanel(EditorShell s) : base(s)
    {
        _thumbDir = Path.Combine(EditorSettings.Dir, "thumbs");
        _args = DevViewCatalog.RunArgs();
        _current = DevViewCatalog.CurrentView(_args);
        try
        {
            _views = DevViewCatalog.Discover(s);
        }
        catch (Exception e) { Console.Error.WriteLine($"[editor] dev views: {e.Message}"); }
        // modules (source folders) and "Show source" need the declaring files: scanned in the background
        var root = s.ProjectRoot;
        _decls = Task.Run(() => DevViewCatalog.ScanDeclarations(root));
        var st = s.Host?.Store;
        if (st != null)
        {
            // remember how the game was started, so "Back to game" can return to it
            bool gameRun = _current == null && s.Game.GameAssembly != typeof(Engine).Assembly;
            if (gameRun)
                st[GameArgsKey] = DevViewCatalog.Join(_args.Where(a => a != "--editor"));
            if (st.TryGetValue(StoreKey, out var b))
                try
                {
                    _batch = JsonNode.Parse(b) as JsonObject;
                }
                catch { }
            if (st.TryGetValue(ShotKey, out var p))
                try
                {
                    _pendingShot = JsonNode.Parse(p) as JsonObject;
                }
                catch { }
        }
        EditorApiRoutes.Register("devviews", HandleApi,
            "(list)?filter= | run?name=&preset=&args=&shot=/abs.png | status | back | capture?names=a,b|all=1 | cancel | thumb?name=");
        EditorContextHooks.Providers.Add(ContextFor);
    }

    private Task<Dictionary<string, (string File, int Line)>>? _decls;

    private void PollDeclarations()
    {
        if (_decls is not { IsCompleted: true } t)
            return;
        _decls = null;
        if (t.IsFaulted)
            return;
        try
        {
            var v = DevViewCatalog.Discover(S, t.Result);
            if (v.Count > 0)
            {
                _views = v;
                _thumbKeys.Clear();
            }
        }
        catch { }
    }

    private string GameArgs => S.Host?.Store is { } st && st.TryGetValue(GameArgsKey, out var a) ? a : "";

    // ═════════════════════════════════════════════════════════════════════
    //  running views
    // ═════════════════════════════════════════════════════════════════════

    /// <summary>Restart the game in the editor host with these arguments.</summary>
    public bool RunArgs(string args, string label)
    {
        if (S.Host == null)
        {
            S.Notify("Running a dev view needs the editor host (tools/bdv-editor <project>)", EditorTheme.Warn);
            return false;
        }
        _restartRequested = true;   // this run is about to end: it must not act on batch state any more
        S.SaveState();
        var target = S.Host.TargetPath ?? S.ProjectRoot;
        if (!S.Host.OpenProject(target, args))
        {
            S.Notify("This editor host can't restart with new arguments", EditorTheme.Err);
            return false;
        }
        S.Notify($"Starting {label}…  ({args})");
        return true;
    }

    public bool Run(DevViewInfo v, DevViewPreset? preset = null, string? extra = null, string? shotPath = null)
    {
        var args = v.Args(preset) + (string.IsNullOrWhiteSpace(extra) ? "" : " " + extra.Trim());
        if (shotPath != null && S.Host?.Store is { } st)
            st[ShotKey] = new JsonObject { ["name"] = v.Name, ["args"] = args, ["path"] = shotPath, ["at"] = DateTime.UtcNow.ToString("o") }.ToJsonString();
        return RunArgs(args, $"view {v.Name}");
    }

    public void BackToGame() => RunArgs(GameArgs, "the game");

    // ═════════════════════════════════════════════════════════════════════
    //  per frame: pending shot + batch
    // ═════════════════════════════════════════════════════════════════════

    private bool _restartRequested;

    protected override void Tick()
    {
        PollDeclarations();
        if (_restartRequested || _pendingShot == null && _batch == null)
            return;
        var argsNow = DevViewCatalog.Join(_args);
        // the run that should be captured is this one?
        string? want = _batch != null ? BatchArgs() : _pendingShot?["args"]?.ToString();
        if (want == null)
            return;
        bool match = Normalize(argsNow) == Normalize(want);
        if (!match)
        {
            // this run is something else (a view that crashed or exited lands on the idle screen): skip it
            if (_runClock.Elapsed.TotalSeconds < 2 && S.Frame < 30)
                return;
            if (_batch != null)
            {
                MarkBatch(false, "did not start (crashed or exited)");
                AdvanceBatch();
            }
            else
            {
                _pendingShot!["error"] = "the view did not start (crashed or exited) — see the Console";
                _pendingShot["done"] = true;
                SaveShotState();
                _pendingShot = null;
            }
            return;
        }
        if (!_forcedPlay)
        {
            _forcedPlay = true;
            S.Playing = true;
            S.Viewport.UseGameCamera();
        }
        if (S.GameTicks < SettleTicks || S.Frame < SettleTicks + 5)
            return;
        var name = _batch != null ? CurrentBatchItem()?["name"]?.ToString() : _pendingShot?["name"]?.ToString();
        var v = _views.FirstOrDefault(x => x.Name == name);
        string? err = null;
        string? file = null;
        try
        {
            var (px, w, h) = ReadViewport();
            var key = v != null ? DevViewCatalog.ThumbKey(S, v, want) : "view_" + Normalize(want).GetHashCode().ToString("x8");
            file = Path.Combine(_thumbDir, key + ".png");
            var (tpx, tw, th) = ThumbCache.Downscale(px, w, h, 320);
            Directory.CreateDirectory(_thumbDir);
            PngWriter.SavePng(file, tw, th, tpx);
            if (_pendingShot?["path"]?.ToString() is { Length: > 0 } outPath && _batch == null)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
                PngWriter.SavePng(outPath, w, h, px);
                _pendingShot["width"] = w;
                _pendingShot["height"] = h;
                var (mean, std) = Luma(px);
                _pendingShot["mean"] = Math.Round(mean, 2);
                _pendingShot["stddev"] = Math.Round(std, 2);
            }
            if (name != null)
                _thumbs.Remove(name);
        }
        catch (Exception e) { err = e.Message; }
        if (_batch != null)
        {
            MarkBatch(err == null, err);
            AdvanceBatch();
        }
        else if (_pendingShot != null)
        {
            _pendingShot["done"] = true;
            _pendingShot["thumb"] = file;
            _pendingShot["frame"] = S.Frame;
            _pendingShot["ticks"] = S.GameTicks;
            if (err != null)
                _pendingShot["error"] = err;
            SaveShotState();
            S.Notify(err == null ? $"Captured view {name}" : $"Capture failed: {err}", err == null ? EditorTheme.Ok : EditorTheme.Err);
            _pendingShot = null;
        }
    }

    private static string Normalize(string args) => string.Join(" ", args.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(a => a != "--editor"));

    private void SaveShotState()
    {
        if (S.Host?.Store is not { } st || _pendingShot == null)
            return;
        st[ShotKey + ":last"] = _pendingShot.ToJsonString();
        st.Remove(ShotKey);
    }

    private unsafe (byte[] Px, int W, int H) ReadViewport()
    {
        var gl = Gfx.Ctx;   // [wave 3 editor] GL or WebGPU
        int w = S.Viewport.FbW, h = S.Viewport.FbH;
        if (w <= 0 || h <= 0 || S.Viewport.Fbo == 0)
            throw new InvalidOperationException("the viewport has not rendered yet");
        var px = new byte[w * h * 4];
        gl.GetInteger((GetPName)0x8CAA, out int prevRead);   // GL_READ_FRAMEBUFFER_BINDING
        gl.BindFramebuffer(FramebufferTarget.ReadFramebuffer, S.Viewport.Fbo);
        gl.PixelStore(PixelStoreParameter.PackAlignment, 4);
        fixed (byte* p = px)
            gl.ReadPixels(0, 0, (uint)w, (uint)h, PixelFormat.Rgba, PixelType.UnsignedByte, p);
        gl.BindFramebuffer(FramebufferTarget.ReadFramebuffer, (uint)prevRead);
        var flipped = new byte[px.Length];
        int stride = w * 4;
        for (int row = 0; row < h; row++)
            Array.Copy(px, (h - 1 - row) * stride, flipped, row * stride, stride);
        for (int i = 3; i < flipped.Length; i += 4)
            flipped[i] = 255;
        return (flipped, w, h);
    }

    private static (double Mean, double Std) Luma(byte[] px)
    {
        double sum = 0, sum2 = 0;
        int n = 0;
        for (int i = 0; i < px.Length; i += 4 * 7)
        {
            double l = 0.2126 * px[i] + 0.7152 * px[i + 1] + 0.0722 * px[i + 2];
            sum += l;
            sum2 += l * l;
            n++;
        }
        double m = sum / Math.Max(1, n);
        return (m, Math.Sqrt(Math.Max(0, sum2 / Math.Max(1, n) - m * m)));
    }

    // ── batch ──

    public void StartBatch(IEnumerable<DevViewInfo> views)
    {
        var q = new JsonArray(views.Where(v => !v.Exits).Select(v => (JsonNode)new JsonObject { ["name"] = v.Name, ["args"] = v.Args() }).ToArray());
        if (q.Count == 0)
        {
            S.Notify("No views to capture");
            return;
        }
        _batch = new JsonObject { ["queue"] = q, ["index"] = 0, ["ok"] = 0, ["failed"] = new JsonArray(), ["started"] = DateTime.UtcNow.ToString("o"), ["returnArgs"] = _current == null ? DevViewCatalog.Join(_args) : GameArgs };
        SaveBatch();
        RunArgs(BatchArgs()!, $"view 1/{q.Count}");
    }

    public void CancelBatch()
    {
        var ret = _batch?["returnArgs"]?.ToString() ?? GameArgs;
        _batch = null;
        S.Host?.Store?.Remove(StoreKey);
        RunArgs(ret, "the game");
    }

    private JsonObject? CurrentBatchItem()
    {
        if (_batch?["queue"] is not JsonArray q)
            return null;
        int i = _batch["index"]!.GetValue<int>();
        return i < q.Count ? q[i]!.AsObject() : null;
    }

    private string? BatchArgs() => CurrentBatchItem()?["args"]?.ToString();

    private void MarkBatch(bool ok, string? err)
    {
        if (_batch == null)
            return;
        if (ok)
            _batch["ok"] = _batch["ok"]!.GetValue<int>() + 1;
        else
            (_batch["failed"] as JsonArray)!.Add(new JsonObject { ["name"] = CurrentBatchItem()?["name"]?.ToString(), ["error"] = err });
    }

    private void AdvanceBatch()
    {
        if (_batch == null)
            return;
        _batch["index"] = _batch["index"]!.GetValue<int>() + 1;
        var next = BatchArgs();
        if (next == null)
        {
            var ret = _batch["returnArgs"]?.ToString() ?? GameArgs;
            var summary = $"Captured {_batch["ok"]} view thumbnails{((_batch["failed"] as JsonArray)!.Count > 0 ? $", {(_batch["failed"] as JsonArray)!.Count} failed" : "")}";
            if (S.Host?.Store is { } st)
            {
                st.Remove(StoreKey);
                st[StoreKey + ":last"] = _batch.ToJsonString();
            }
            _batch = null;
            S.Notify(summary, EditorTheme.Ok);
            RunArgs(ret, "the game");
            return;
        }
        SaveBatch();
        RunArgs(next, $"view {_batch["index"]!.GetValue<int>() + 1}/{(_batch["queue"] as JsonArray)!.Count}");
    }

    private void SaveBatch()
    {
        if (S.Host?.Store is { } st && _batch != null)
            st[StoreKey] = _batch.ToJsonString();
    }

    // ═════════════════════════════════════════════════════════════════════
    //  UI
    // ═════════════════════════════════════════════════════════════════════

    protected override void DrawPanel()
    {
        Header();
        if (_batch != null)
        {
            BatchProgress();
        }
        if (_views.Count == 0)
        {
            EditorTheme.Hint("This project has no dev views. A dev view is a class with [DevView(\"name\", \"what it shows\")] run with --view <name>\n(see Netherreign/Core/DevView.cs). Galleries of every model of a module are the usual first one.");
            return;
        }
        if (FeatureUi.SearchBox("##dvsearch", "view, module or description", ref _filter, -110))
            _nav.Index = -1;
        ImGui.SameLine();
        if (EditorTheme.Toggle(Icons.Grid, _thumbsView, "Show thumbnails"))
            _thumbsView = !_thumbsView;
        ImGui.SameLine();
        ImGui.BeginDisabled(S.Host == null || _batch != null);
        if (ImGui.Button("Capture…"))
            _confirmBatch = true;
        ImGui.EndDisabled();
        EditorTheme.Tooltip("Capture a thumbnail of every view (except self-tests): the game restarts once per view, ~2 s each. Cached on disk.");
        if (_confirmBatch)
            ConfirmBatch();
        var shown = FilteredViews();
        ImGui.BeginChild("##dvlist", Vector2.Zero);
        bool enter = _nav.Handle(shown.Count, ImGui.IsWindowFocused());
        int idx = 0;
        foreach (var g in shown.GroupBy(v => v.Module))
        {
            bool open = !_collapsed.Contains(g.Key) || _filter.Length > 0;
            ImGui.SetNextItemOpen(open);
            if (!ImGui.CollapsingHeader($"{g.Key}  ({g.Count()})###mod{g.Key}"))
            {
                if (open && _filter.Length == 0)
                    _collapsed.Add(g.Key);
                idx += g.Count();
                continue;
            }
            _collapsed.Remove(g.Key);
            foreach (var v in g)
                ViewRow(v, idx++);
        }
        if (enter && _nav.Index >= 0 && _nav.Index < shown.Count)
            Run(shown[_nav.Index]);
        ImGui.EndChild();
    }

    private List<DevViewInfo> FilteredViews()
    {
        if (_filter.Length == 0)
            return _views;
        var f = _filter.ToLowerInvariant();
        return _views.Where(v => v.Name.Contains(f, StringComparison.OrdinalIgnoreCase) || v.Module.Contains(f, StringComparison.OrdinalIgnoreCase)
                                 || v.Description.Contains(f, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    private void Header()
    {
        if (_current != null)
        {
            EditorTheme.Colored(EditorTheme.Accent, $"{Icons.Play} view: {_current}");
            var extra = string.Join(" ", _args.SkipWhile(a => a != "--view").Skip(2));
            if (extra.Length > 0)
            {
                ImGui.SameLine();
                EditorTheme.Dim(extra);
            }
            ImGui.SameLine();
            if (ImGui.SmallButton($"{Icons.Back} Back to game"))
                BackToGame();
            EditorTheme.Tooltip($"Restart the game with the arguments the editor started with: {(GameArgs.Length > 0 ? GameArgs : "(none)")}");
            ImGui.SameLine();
            if (ImGui.SmallButton($"{Icons.Reload} Restart"))
                RunArgs(DevViewCatalog.Join(_args.Where(a => a != "--editor")), $"view {_current}");
        }
        else
        {
            bool idle = _views.Count > 0 && (S.Game.GameAssembly == typeof(Engine).Assembly);
            EditorTheme.Colored(idle ? EditorTheme.Warn : EditorTheme.Ok, idle ? $"{Icons.Warning} the last run ended" : $"{Icons.Play} the game");
            ImGui.SameLine();
            EditorTheme.Dim(DevViewCatalog.Join(_args) is { Length: > 0 } a ? a : "(no arguments)");
            if (idle)
            {
                ImGui.SameLine();
                if (ImGui.SmallButton($"{Icons.Back} Back to game"))
                    BackToGame();
            }
        }
        if (_views.Count > 0)
        {
            ImGui.SameLine();
            FeatureUi.RightDim($"{_views.Count} views · {_views.Sum(v => v.Presets.Count)} presets");
        }
    }

    private void BatchProgress()
    {
        var q = _batch!["queue"] as JsonArray;
        int i = _batch["index"]!.GetValue<int>(), n = q?.Count ?? 0;
        ImGui.ProgressBar(n > 0 ? i / (float)n : 0, new Vector2(-90, 0), $"capturing {i + 1}/{n}: {CurrentBatchItem()?["name"]}");
        ImGui.SameLine();
        if (ImGui.Button("Cancel##batch"))
            CancelBatch();
    }

    private void ConfirmBatch()
    {
        ImGui.OpenPopup("Capture view thumbnails");
        bool open = true;
        if (ImGui.BeginPopupModal("Capture view thumbnails", ref open, ImGuiWindowFlags.AlwaysAutoResize))
        {
            var list = FilteredViews().Where(v => !v.Exits).ToList();
            ImGui.TextUnformatted($"Run {list.Count} view(s) one after the other and keep a frame of each?");
            EditorTheme.Dim("The game restarts once per view (about 2 s each), then returns here. Self-tests are skipped.");
            if (ImGui.Button("Capture", new Vector2(120, 0)))
            {
                _confirmBatch = false;
                ImGui.CloseCurrentPopup();
                StartBatch(list);
            }
            ImGui.SameLine();
            if (ImGui.Button("Cancel", new Vector2(120, 0)))
            {
                _confirmBatch = false;
                ImGui.CloseCurrentPopup();
            }
            ImGui.EndPopup();
        }
        if (!open)
            _confirmBatch = false;
    }

    private Texture? Thumb(DevViewInfo v)
    {
        if (_thumbs.TryGetValue(v.Name, out var t) && t.Tried)
            return t.Tex;
        if (!_thumbKeys.TryGetValue(v.Name, out var key))
            _thumbKeys[v.Name] = key = DevViewCatalog.ThumbKey(S, v, v.Args());
        Texture? tex = null;
        var file = Path.Combine(_thumbDir, key + ".png");
        if (File.Exists(file))
        {
            try
            {
                var img = StbImageSharp.ImageResult.FromMemory(File.ReadAllBytes(file), StbImageSharp.ColorComponents.RedGreenBlueAlpha);
                tex = Texture.Create($"__view_{v.Name}", img.Width, img.Height, img.Data, new TextureOptions { Srgb = false, Wrap = TextureWrap.Clamp, Mipmaps = true, Smooth = true }, register: false);
            }
            catch { }
        }
        _thumbs[v.Name] = (tex, true);
        return tex;
    }

    private void ViewRow(DevViewInfo v, int idx)
    {
        ImGui.PushID(v.Name);
        bool sel = _nav.Index == idx || ReferenceEquals(_sel, v);
        bool running = v.Name == _current;
        float thumbH = _thumbsView ? 54 : 0, thumbW = thumbH * 16 / 9f;
        float rowH = MathF.Max(thumbH, ImGui.GetTextLineHeightWithSpacing() * 2) + 6;
        var p = ImGui.GetCursorScreenPos();
        if (ImGui.Selectable("##v", sel || running, ImGuiSelectableFlags.AllowDoubleClick | ImGuiSelectableFlags.AllowOverlap, new Vector2(0, rowH)))
        {
            _sel = v;
            _nav.Index = idx;
            if (ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left))
                Run(v);
        }
        if (sel && _nav.ScrollTo)
        {
            ImGui.SetScrollHereY(0.4f);
            _nav.ScrollTo = false;
        }
        bool hov = ImGui.IsItemHovered();
        if (ImGui.BeginPopupContextItem("##dvctx"))
        {
            ContextMenu(v);
            ImGui.EndPopup();
        }
        var dl = ImGui.GetWindowDrawList();
        float x = p.X + 4;
        if (_thumbsView)
        {
            var tex = Thumb(v);
            var a = new Vector2(x, p.Y + 3);
            dl.AddRectFilled(a, a + new Vector2(thumbW, thumbH), EditorTheme.U32(new Vector4(0.10f, 0.11f, 0.13f, 1)), 3);
            if (tex != null)
            {
                // letterbox the captured frame (any viewport aspect) into the 16:9 slot
                float ta = tex.Width / (float)Math.Max(1, tex.Height), sa = thumbW / thumbH;
                var sz = ta >= sa ? new Vector2(thumbW, thumbW / ta) : new Vector2(thumbH * ta, thumbH);
                var o = a + (new Vector2(thumbW, thumbH) - sz) * 0.5f;
                dl.AddImage((IntPtr)tex.GlHandle, o, o + sz);
            }
            else
                dl.AddText(a + new Vector2(thumbW / 2 - 6, thumbH / 2 - 8), EditorTheme.U32(EditorTheme.WithAlpha(EditorTheme.TextDim, 0.5f)), v.Exits ? Icons.Check : Icons.Play);
            x += thumbW + 10;
        }
        // name + description
        ImGui.SetCursorScreenPos(new Vector2(x, p.Y + 3));
        EditorTheme.Colored(running ? EditorTheme.Ok : EditorTheme.Text, v.Name);
        if (v.Exits)
        {
            ImGui.SameLine();
            FeatureUi.Tag("self-test", EditorTheme.Warn);
        }
        if (running)
        {
            ImGui.SameLine();
            FeatureUi.Tag("running", EditorTheme.Ok);
        }
        // run button at the right
        float bw = 46;
        ImGui.SetCursorScreenPos(new Vector2(p.X + ImGui.GetContentRegionAvail().X - bw, p.Y + 3));
        if (ImGui.SmallButton($"{Icons.Play} Run"))
            Run(v);
        EditorTheme.Tooltip($"Restart the game with --view {v.Name}{(v.Exits ? " (a self-test: it prints PASS/FAIL to the Console and exits; Back to game returns)" : "")}");
        ImGui.SetCursorScreenPos(new Vector2(x, p.Y + 3 + ImGui.GetTextLineHeightWithSpacing()));
        ImGui.PushStyleColor(ImGuiCol.Text, EditorTheme.TextDim);
        float maxW = p.X + ImGui.GetContentRegionAvail().X - x - 8;
        ImGui.TextUnformatted(Clip(v.Description, maxW));
        ImGui.PopStyleColor();
        if (hov && ImGui.IsItemHovered(ImGuiHoveredFlags.DelayNormal | ImGuiHoveredFlags.AllowWhenOverlappedByItem) || hov && ImGui.IsMouseHoveringRect(p, p + new Vector2(thumbW + 4, rowH)) && _thumbsView && Thumb(v) != null)
            RowTooltip(v);
        ImGui.SetCursorScreenPos(p + new Vector2(0, rowH + 2));
        ImGui.Dummy(Vector2.Zero);   // ImGui wants an item after moving the cursor past the content
        // presets
        if (v.Presets.Count > 0 && (sel || _filter.Length > 0 && v.Presets.Any(pr => pr.Label.Contains(_filter, StringComparison.OrdinalIgnoreCase))))
        {
            ImGui.SetCursorPosX(ImGui.GetCursorPosX() + (_thumbsView ? thumbW + 14 : 8));
            ImGui.BeginGroup();
            float lineW = 0, avail = ImGui.GetContentRegionAvail().X;
            foreach (var pr in v.Presets)
            {
                float w = ImGui.CalcTextSize(pr.Label).X + 16;
                if (lineW > 0 && lineW + w < avail)
                    ImGui.SameLine(0, 4);
                else
                    lineW = 0;
                lineW += w + 4;
                if (FeatureUi.Chip(pr.Label, EditorTheme.Accent, true, $"Run --view {v.Name} {pr.Args}"))
                    Run(v, pr);
            }
            ImGui.EndGroup();
            ImGui.Dummy(new Vector2(0, 2));
        }
        ImGui.PopID();
    }

    private static string Clip(string s, float w)
    {
        if (w <= 10)
            return "";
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

    private void RowTooltip(DevViewInfo v)
    {
        ImGui.BeginTooltip();
        if (_thumbsView && Thumb(v) is { } tex)
            ImGui.Image((IntPtr)tex.GlHandle, new Vector2(320, 320f * tex.Height / Math.Max(1, tex.Width)));
        ImGui.TextUnformatted($"--view {v.Name}");
        ImGui.PushTextWrapPos(ImGui.GetFontSize() * 30);
        EditorTheme.Dim(v.Description);
        ImGui.PopTextWrapPos();
        if (v.File != null)
            EditorTheme.Dim($"{v.TypeName} · {FeatureUi.Where(S, v.File, v.Line)}");
        EditorTheme.Dim("Double-click / Enter: run · right-click: more");
        ImGui.EndTooltip();
    }

    private void ContextMenu(DevViewInfo v)
    {
        EditorTheme.Dim($"--view {v.Name}");
        ImGui.Separator();
        if (ImGui.MenuItem($"{Icons.Play} Run"))
            Run(v);
        if (v.Presets.Count > 0 && ImGui.BeginMenu("Run preset"))
        {
            foreach (var pr in v.Presets)
            if (ImGui.MenuItem(pr.Label))
                Run(v, pr);
            ImGui.EndMenu();
        }
        ImGui.SetNextItemWidth(220);
        ImGui.InputTextWithHint("##dvargs", "extra args, e.g. --night 0.9 --zoom 110", ref _customArgs, 256);
        if (ImGui.MenuItem("Run with these args", null, false, _customArgs.Length > 0))
            Run(v, null, _customArgs);
        ImGui.Separator();
        if (v.File != null && ImGui.MenuItem("Show source"))
            S.Source.Show(v.File, v.Line);
        if (v.File != null && ImGui.MenuItem("Open in code editor"))
            S.OpenInEditor(v.File, v.Line);
        if (ImGui.MenuItem("Copy shot command"))
        {
            ImGui.SetClipboardText($"tools/bdv-shot {S.ProjectRoot} out.png -- {v.Args()}");
            S.Notify("Copied the bdv-shot command");
        }
        if (ImGui.MenuItem("Copy context for Claude"))
        {
            ImGui.SetClipboardText(ContextMarkdown(v));
            S.Notify("Copied context for Claude");
        }
        if (!v.Exits && S.Host != null && ImGui.MenuItem("Capture thumbnail"))
            StartBatch(new[] { v });
    }

    private string? ContextFor(EditorShell s, SimObject? n, object? obj)
    {
        if (!Focused || _sel == null || !ReferenceEquals(n, s.Selected) || !ReferenceEquals(obj, s.InspectedObject))
            return null;
        return ContextMarkdown(_sel);
    }

    private string ContextMarkdown(DevViewInfo v)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"## Dev view `{v.Name}` ({S.ProjectName})");
        sb.AppendLine();
        sb.AppendLine(v.Description);
        sb.AppendLine();
        sb.AppendLine($"- Class `{v.TypeName}`{(v.File != null ? $" in `{FeatureUi.Where(S, v.File, v.Line)}`" : "")}, module {v.Module}");
        sb.AppendLine($"- Run: `dotnet run --project {S.ProjectRoot} -- {v.Args()}`; screenshot: `tools/bdv-shot {S.ProjectRoot} out.png -- {v.Args()}`");
        if (v.Presets.Count > 0)
            sb.AppendLine($"- Presets: {string.Join(", ", v.Presets.Select(p => $"`{p.Args}`"))}");
        if (v.Exits)
            sb.AppendLine("- Self-test: prints PASS/FAIL and exits.");
        return sb.ToString();
    }

    // ═════════════════════════════════════════════════════════════════════
    //  HTTP: /editor/devviews/*
    // ═════════════════════════════════════════════════════════════════════

    private DevViewInfo View(IDictionary<string, string> q)
    {
        var name = EditorApiRoutes.Q(q, "name") ?? EditorApiRoutes.Q(q, "view") ?? throw new ArgumentException("name= is required");
        return _views.FirstOrDefault(v => v.Name == name) ?? throw new ArgumentException($"no dev view '{name}' ({_views.Count} views: /editor/devviews)");
    }

    private JsonObject HandleApi(EditorShell s, string cmd, IDictionary<string, string> q)
    {
        switch (cmd)
        {
            case "" or "list":
                {
                    if (_decls != null)
                    {
                        try
                        {
                            _decls.Wait(5000);
                        }
                        catch { }
                        PollDeclarations();
                    }
                    var f = EditorApiRoutes.Q(q, "filter") ?? "";
                    var list = _views.Where(v => f.Length == 0 || v.Name.Contains(f, StringComparison.OrdinalIgnoreCase) || v.Description.Contains(f, StringComparison.OrdinalIgnoreCase) || v.Module.Contains(f, StringComparison.OrdinalIgnoreCase)).ToList();
                    var arr = DevViewCatalog.ToJson(list);
                    foreach (var o in arr.Select(x => x!.AsObject()))
                    {
                        var v = list.First(x => x.Name == o["name"]!.ToString());
                        var file = Path.Combine(_thumbDir, DevViewCatalog.ThumbKey(s, v, v.Args()) + ".png");
                        if (File.Exists(file))
                            o["thumb"] = file;
                    }
                    var mods = new JsonObject();
                    foreach (var g in list.GroupBy(v => v.Module))
                        mods[g.Key] = g.Count();
                    return new JsonObject
                    {
                        ["count"] = list.Count,
                        ["presets"] = list.Sum(v => v.Presets.Count),
                        ["selftests"] = list.Count(v => v.Exits),
                        ["current"] = _current,
                        ["args"] = DevViewCatalog.Join(_args),
                        ["gameArgs"] = GameArgs,
                        ["modules"] = mods,
                        ["views"] = arr,
                    };
                }
            case "run":
                {
                    var v = View(q);
                    DevViewPreset? preset = null;
                    if (EditorApiRoutes.Q(q, "preset") is { } pn)
                        preset = v.Presets.FirstOrDefault(p => p.Label == pn || p.Args == pn) ?? throw new ArgumentException($"no preset '{pn}' for {v.Name}");
                    var shot = EditorApiRoutes.Q(q, "shot") ?? EditorApiRoutes.Q(q, "out");
                    if (shot != null)
                        shot = Path.GetFullPath(shot);
                    bool ok = Run(v, preset, EditorApiRoutes.Q(q, "args"), shot ?? (EditorApiRoutes.B(q, "capture") ? "" : null));
                    return new JsonObject
                    {
                        ["ok"] = ok,
                        ["view"] = v.Name,
                        ["args"] = v.Args(preset) + (EditorApiRoutes.Q(q, "args") is { } ex ? " " + ex : ""),
                        ["restarting"] = ok,
                        ["shot"] = shot,
                        ["note"] = "the game restarts; poll /editor/devviews/status until shot.done (or /status for the new run)",
                    };
                }
            case "status":
                {
                    var j = new JsonObject { ["current"] = _current, ["args"] = DevViewCatalog.Join(_args), ["frame"] = S.Frame, ["ticks"] = S.GameTicks, ["gameArgs"] = GameArgs };
                    if (_batch != null)
                        j["batch"] = _batch.DeepClone();
                    if (_pendingShot != null)
                        j["pending"] = _pendingShot.DeepClone();
                    if (S.Host?.Store is { } st)
                    {
                        if (st.TryGetValue(ShotKey + ":last", out var last))
                            j["shot"] = JsonNode.Parse(last);
                        if (st.TryGetValue(StoreKey + ":last", out var lb))
                            j["lastBatch"] = JsonNode.Parse(lb);
                    }
                    return j;
                }
            case "back":
                BackToGame();
                return new JsonObject { ["args"] = GameArgs, ["restarting"] = S.Host != null };
            case "capture":
                {
                    IEnumerable<DevViewInfo> list = _views;
                    if (EditorApiRoutes.Q(q, "names") is { } names)
                    {
                        var set = names.Split(',').ToHashSet();
                        list = _views.Where(v => set.Contains(v.Name));
                    }
                    else if (!EditorApiRoutes.B(q, "all"))
                        throw new ArgumentException("names=a,b or all=1");
                    StartBatch(list.ToList());
                    return new JsonObject { ["batch"] = _batch?.DeepClone() };
                }
            case "cancel":
                CancelBatch();
                return new JsonObject { ["cancelled"] = true };
            case "focus" or "select":
                {
                    Focus();
                    if (EditorApiRoutes.Q(q, "name") is { } nm)
                    {
                        _sel = _views.FirstOrDefault(v => v.Name == nm);
                        _filter = "";
                        _nav.Index = _sel != null ? _views.IndexOf(_sel) : -1;
                        _nav.ScrollTo = true;
                    }
                    if (EditorApiRoutes.Q(q, "filter") is { } fl)
                        _filter = fl;
                    return new JsonObject { ["focused"] = "devviews", ["selected"] = _sel?.Name };
                }
            case "thumb":
                {
                    var v = View(q);
                    var file = Path.Combine(_thumbDir, DevViewCatalog.ThumbKey(s, v, v.Args()) + ".png");
                    return new JsonObject { ["view"] = v.Name, ["thumb"] = File.Exists(file) ? file : null, ["exists"] = File.Exists(file) };
                }
            default:
                throw new ArgumentException($"unknown devviews endpoint '{cmd}' (list run status back capture cancel thumb)");
        }
    }
}
