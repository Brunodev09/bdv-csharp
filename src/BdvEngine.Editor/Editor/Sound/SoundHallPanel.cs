using System.Diagnostics;
using System.Numerics;
using System.Text.Json.Nodes;
using ImGuiNET;

namespace BdvEngine.Editor;

/// <summary>
/// The Sound Hall (View ▸ Sound Hall): every sound of the project on one board — a card per sound with its waveform,
/// length and loudness (click = play), music / ambience / loop toggles, the mix, a detail pane (each take's waveform,
/// a spectrogram, levels), a listener pad to hear a sound at a distance, the live output, and an offline audit
/// (NaN, clipping, silence). Sources: the game's <see cref="ISoundHallSource"/>, the clips loaded into
/// <see cref="AudioManager"/>, the project's .wav files. HTTP: <c>/editor/sound/…</c>.
/// </summary>
[EditorPanel("Sound Hall", 45, openByDefault: false, Dock = DockArea.Center, Key = "soundhall")]
internal sealed class SoundHallPanel : FeaturePanel, IDisposable
{
    protected override string Title => "Sound Hall###bdv_soundhall";
    protected override Vector2 Padding => new(8, 6);

    private List<ISoundHallSource>? _sources;
    private int _src;
    private readonly HashSet<ISoundHallSource> _prepared = new();
    private IReadOnlyList<SoundHallEntry> _entries = Array.Empty<SoundHallEntry>();
    private double _entriesAt = -1;
    private string _filter = "";
    private string? _selId;
    private int _selVariant;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Dictionary<string, double> _hitAt = new();

    // analysis (card thumbnails: take 0 of one-shots; detail: every take of the selection)
    private const int CardCols = 96, DetailCols = 520;
    private readonly Dictionary<string, SoundTake> _thumbs = new();
    private readonly Dictionary<string, SoundTake> _detail = new();
    private readonly Queue<SoundHallEntry> _thumbQueue = new();
    private bool _thumbQueued;
    private Texture? _spec;
    private string _specKey = "";
    private (string Title, SoundTake Take, float Fmax)? _long;   // a music / ambience / loop render shown in the detail pane

    // listener pad
    private Vector2 _pad = new(8, 0);
    private bool _padPlays;
    private Texture? _heat;
    private string _heatKey = "";

    // audit
    private List<(SoundHallEntry E, int V)>? _auditTodo;
    private int _auditDone, _auditTotal;
    private readonly List<(string Id, int V, string Problem)> _auditProblems = new();
    private string _auditSummary = "";
    private readonly Stopwatch _auditClock = new();

    // live
    private readonly float[] _tap = new float[2048];
    private string? _scrollTo;   // a side section to bring into view (HTTP sound/view?section=)
    private readonly float[] _re = new float[2048], _im = new float[2048];

    public SoundHallPanel(EditorShell s) : base(s)
    {
        EditorApiRoutes.Register("sound", (_, cmd, q) => Api(cmd, q),
            "list?filter=&group=&analyse=1 | sources | source?name= | play?id=&variant=&x=&y= | stop | detail?id=&variant= | " +
            "audit | render?id=&variant=&out=/abs.wav&seconds= | bus?name=&value= | pad?x=&y=&play=1 | view?section=detail|live|pad|audit&id=");
    }

    /// <summary>The run is ending (the shell shuts down): dispose the sources that hold live audio resources.</summary>
    public void Dispose()
    {
        foreach (var s in _sources ?? new())
            if (s is IDisposable d)
            {
                try
                {
                    d.Dispose();
                }
                catch (Exception e) { Console.Error.WriteLine($"[sound hall] dispose {s.Title}: {e.Message}"); }
            }
        _spec?.Dispose();
        _heat?.Dispose();
    }

    private static Vector4 GroupColor(string g)
    {
        uint h = 2166136261;
        foreach (var c in g)
            h = (h ^ c) * 16777619;
        float hue = (h % 360) / 360f;
        float r = Math.Clamp(MathF.Abs(hue * 6 - 3) - 1, 0, 1), gg = Math.Clamp(2 - MathF.Abs(hue * 6 - 2), 0, 1), b = Math.Clamp(2 - MathF.Abs(hue * 6 - 4), 0, 1);
        return new Vector4(0.55f + 0.4f * r, 0.55f + 0.4f * gg, 0.55f + 0.4f * b, 1);
    }

    // ═════════════════════════════════════════════════════════════════════
    //  sources & entries
    // ═════════════════════════════════════════════════════════════════════

    private ISoundHallSource? Source
    {
        get
        {
            if (_sources == null)
            {
                _sources = SoundHall.Discover(S);
                if (S.Host?.Store is { } st && st.TryGetValue("soundhall:source:" + S.ProjectRoot, out var t))
                    _src = Math.Max(0, _sources.FindIndex(x => x.Title == t));
                // a game source first when there is one; else the first built-in source that has sounds
                else if (_sources.Count > 0 && _sources[0] is LoadedClipsSource)
                    _src = AudioManager.ListClips().Count > 0 ? 0 : 1;
                if (S.Host?.Store is { } st2 && st2.TryGetValue("soundhall:sel:" + S.ProjectRoot, out var sel))
                    _selId = sel;
            }
            return _src >= 0 && _src < _sources.Count ? _sources[_src] : null;
        }
    }

    private void SetSource(int i)
    {
        if (_sources == null || i < 0 || i >= _sources.Count)
            return;
        _src = i;
        _entriesAt = -1;
        _thumbs.Clear();
        _detail.Clear();
        _thumbQueue.Clear();
        _thumbQueued = false;
        _long = null;
        _specKey = "";
        _heatKey = "";
        _auditTodo = null;
        _auditProblems.Clear();
        _auditSummary = "";
        if (S.Host?.Store is { } st)
            st["soundhall:source:" + S.ProjectRoot] = _sources[i].Title;
    }

    private IReadOnlyList<SoundHallEntry> Entries()
    {
        var src = Source;
        if (src == null)
            return Array.Empty<SoundHallEntry>();
        if (!_prepared.Contains(src))
        {
            _prepared.Add(src);
            try
            {
                src.Prepare();
            }
            catch (Exception e) { Console.Error.WriteLine($"[sound hall] prepare: {e.Message}"); }
        }
        double now = _clock.Elapsed.TotalSeconds;
        // the loaded-clips source changes as the game loads sounds: look again now and then
        if (_entriesAt < 0 || (src is LoadedClipsSource && now - _entriesAt > 2))
        {
            _entriesAt = now;
            try
            {
                _entries = src.Entries();
            }
            catch (Exception e) { Console.Error.WriteLine($"[sound hall] entries: {e.Message}"); _entries = Array.Empty<SoundHallEntry>(); }
            if (!_thumbQueued || src is LoadedClipsSource)
            {
                _thumbQueued = true;
                _thumbQueue.Clear();
                foreach (var e in _entries)
                if (e.Kind is SoundKind.Sfx && !_thumbs.ContainsKey(e.Id))
                    _thumbQueue.Enqueue(e);
            }
            if (_selId == null || _entries.All(e => e.Id != _selId))
                _selId = _entries.FirstOrDefault(e => e.Kind == SoundKind.Sfx)?.Id ?? _entries.FirstOrDefault()?.Id;
        }
        return _entries;
    }

    private SoundHallEntry? Find(string id) => Entries().FirstOrDefault(e => e.Id == id);

    private SoundTake Take(SoundHallEntry e, int v, int cols, float maxSeconds = 30)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var snd = Source!.Render(e, v, maxSeconds);
            return SoundTake.Of(snd, cols, sw.Elapsed.TotalMilliseconds);
        }
        catch (Exception ex) { return SoundTake.Of(null, cols, sw.Elapsed.TotalMilliseconds, ex.GetBaseException().Message); }
    }

    private SoundTake DetailTake(SoundHallEntry e, int v)
    {
        var key = e.Id + "#" + v;
        if (!_detail.TryGetValue(key, out var t))
            _detail[key] = t = Take(e, v, DetailCols);
        return t;
    }

    // ═════════════════════════════════════════════════════════════════════
    //  actions
    // ═════════════════════════════════════════════════════════════════════

    private bool PlayEntry(SoundHallEntry e, int variant, Vector2? at)
    {
        _hitAt[e.Id] = _clock.Elapsed.TotalSeconds;
        try
        {
            if (e.Kind == SoundKind.Loop)
                return Source!.Toggle(e, at);
            if (e.Kind != SoundKind.Sfx)
                return Source!.Toggle(e);
            return Source!.Play(e, variant, at);
        }
        catch (Exception ex) { S.Notify($"{e.Id}: {ex.GetBaseException().Message}", EditorTheme.Err); return false; }
    }

    private void Select(SoundHallEntry e, int variant = 0)
    {
        _selId = e.Id;
        _selVariant = Math.Clamp(variant, 0, Math.Max(0, e.Variants - 1));
        _long = null;
        if (S.Host?.Store is { } st)
            st["soundhall:sel:" + S.ProjectRoot] = e.Id;
    }

    private void Analyse(SoundHallEntry e, float seconds)
    {
        var t = Take(e, 0, DetailCols, seconds);
        _long = ($"{e.Kind.ToString().ToLowerInvariant()} · {e.Id} — {t.Seconds:0.0} s rendered offline in {t.RenderMs:0} ms", t, 0);
        _specKey = "";
    }

    // ═════════════════════════════════════════════════════════════════════
    //  background work: thumbnails, the audit
    // ═════════════════════════════════════════════════════════════════════

    protected override void Tick()
    {
        if (!Open || _sources == null)
            return;
        var sw = Stopwatch.StartNew();
        while (_thumbQueue.Count > 0 && sw.Elapsed.TotalMilliseconds < 6)
        {
            var e = _thumbQueue.Dequeue();
            if (!_thumbs.ContainsKey(e.Id))
                _thumbs[e.Id] = Take(e, 0, CardCols);
        }
        if (_auditTodo != null)
        {
            while (_auditTodo.Count > 0 && sw.Elapsed.TotalMilliseconds < 12)
                AuditStep();
            if (_auditTodo.Count == 0)
                FinishAudit();
        }
    }

    private void StartAudit()
    {
        _auditTodo = new();
        foreach (var e in Entries())
            for (int v = 0; v < Math.Max(1, e.Variants); v++)
                _auditTodo.Add((e, v));
        _auditTotal = _auditTodo.Count;
        _auditDone = 0;
        _auditProblems.Clear();
        _auditSummary = "";
        _auditClock.Restart();
    }

    private void AuditStep()
    {
        var (e, v) = _auditTodo![0];
        _auditTodo.RemoveAt(0);
        _auditDone++;
        var t = Take(e, v, 8, e.Kind == SoundKind.Sfx ? 30 : 12);
        if (t.Error != null)
        {
            if (t.Error != "no samples" || e.Kind == SoundKind.Sfx)
                _auditProblems.Add((e.Id, v, t.Error));
            return;
        }
        if (t.NonFinite > 0)
            _auditProblems.Add((e.Id, v, $"{t.NonFinite} NaN / ∞ samples"));
        if (t.Clips)
            _auditProblems.Add((e.Id, v, $"clips (peak {t.PeakDb:0.0} dB, {t.Clipped} samples at full scale)"));
        if (t.Silent)
            _auditProblems.Add((e.Id, v, $"silent (peak {t.PeakDb:0.0} dB)"));
        if (e.Kind == SoundKind.Sfx && t.Seconds > 20)
            _auditProblems.Add((e.Id, v, $"long for a one-shot ({t.Seconds:0.0} s)"));
        if (t.Seconds <= 0)
            _auditProblems.Add((e.Id, v, "empty"));
    }

    private void FinishAudit()
    {
        _auditTodo = null;
        _auditSummary = $"{_auditTotal} takes in {_auditClock.Elapsed.TotalSeconds:0.0} s · {(_auditProblems.Count == 0 ? "no problems" : $"{_auditProblems.Count} problem{(_auditProblems.Count == 1 ? "" : "s")}")}";
    }

    // ═════════════════════════════════════════════════════════════════════
    //  drawing
    // ═════════════════════════════════════════════════════════════════════

    protected override void DrawPanel()
    {
        var src = Source;
        var entries = Entries();
        DrawHeader(src, entries);
        if (src == null)
            return;
        var avail = ImGui.GetContentRegionAvail();
        float rightW = Math.Clamp(avail.X * 0.38f, 330, 560);
        if (avail.X < 760)
            rightW = avail.X;   // narrow: one column, the detail below the board
        bool split = rightW < avail.X;
        ImGui.BeginChild("##sh_board", new Vector2(split ? avail.X - rightW - 8 : avail.X, split ? avail.Y : avail.Y * 0.55f), ImGuiChildFlags.None);
        DrawBoard(src, entries);
        ImGui.EndChild();
        if (split)
            ImGui.SameLine();
        ImGui.BeginChild("##sh_side", new Vector2(rightW, 0), ImGuiChildFlags.None);
        DrawSide(src, entries);
        ImGui.EndChild();
    }

    private void DrawHeader(ISoundHallSource? src, IReadOnlyList<SoundHallEntry> entries)
    {
        if (_sources is { Count: > 1 })
        {
            ImGui.SetNextItemWidth(MathF.Min(260, ImGui.GetContentRegionAvail().X * 0.3f));
            if (ImGui.BeginCombo("##sh_src", src?.Title ?? "(none)"))
            {
                for (int i = 0; i < _sources.Count; i++)
                    if (ImGui.Selectable(_sources[i].Title, i == _src))
                        SetSource(i);
                ImGui.EndCombo();
            }
            EditorTheme.Tooltip("Where the sounds come from: the game's own list, the clips loaded into the engine right now, or the .wav files in the project");
            ImGui.SameLine();
        }
        ImGui.PushFont(EditorTheme.Or(EditorTheme.HeadFont));
        ImGui.TextUnformatted("Sound Hall");
        ImGui.PopFont();
        ImGui.SameLine();
        int sfx = entries.Count(e => e.Kind == SoundKind.Sfx), takes = entries.Where(e => e.Kind == SoundKind.Sfx).Sum(e => Math.Max(1, e.Variants));
        EditorTheme.Dim($"{sfx} sounds ({takes} takes) · {entries.Count(e => e.Kind == SoundKind.Music)} music · {entries.Count(e => e.Kind == SoundKind.Ambience)} ambience · {entries.Count(e => e.Kind == SoundKind.Loop)} loops");
        ImGui.SameLine();
        float right = ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X;
        ImGui.SameLine(MathF.Max(ImGui.GetCursorPosX() + 10, right - 190));
        if (ImGui.Button($"{Icons.Stop}  Stop all"))
        {
            try
            {
                src?.StopAll();
            }
            catch { }
        }
        ImGui.SameLine();
        if (ImGui.Button($"{Icons.Reload}##sh_refresh"))
        {
            _entriesAt = -1;
            _thumbQueued = false;
            _thumbs.Clear();
            _detail.Clear();
            _specKey = "";
        }
        EditorTheme.Tooltip("Read the list again and redraw every waveform");
        string? status = null;
        try
        {
            status = src?.Status;
        }
        catch { }
        var dev = AudioManager.Disabled ? "audio off (headless / muted run: renders and analysis still work)" : AudioManager.Backend == "none" ? "no audio device yet" : null;
        if (status != null || dev != null)
            EditorTheme.Dim(string.Join("   ·   ", new[] { status, dev }.Where(x => x != null)));
        // mix
        var buses = (src?.Buses ?? SoundHall.EngineBuses);
        foreach (var b in buses)
        {
            float v;
            try
            {
                v = b.Get();
            }
            catch { continue; }
            ImGui.SetNextItemWidth(84);
            if (ImGui.SliderFloat($"{b.Name}##bus_{b.Name}", ref v, 0, b.Max, "%.2f"))
            {
                try
                {
                    b.Set(v);
                }
                catch { }
            }
            ImGui.SameLine();
        }
        ImGui.NewLine();
        ImGui.Separator();
    }

    private void DrawBoard(ISoundHallSource src, IReadOnlyList<SoundHallEntry> entries)
    {
        if (entries.Count == 0)
        {
            ImGui.Spacing();
            EditorTheme.Wrapped(src is LoadedClipsSource
                ? "No clips are loaded yet. Games load their sounds when they first need them: play the game a little, or pick another source above. " +
                  "A game can list all of its sounds here (with groups, descriptions and offline renders) by implementing ISoundHallSource — see docs/EDITOR.md \"Sound Hall\"."
                : src is AudioFilesSource ? "No .wav files in this project." : "This source has no sounds.");
            return;
        }
        ImGui.SetNextItemWidth(MathF.Min(280, ImGui.GetContentRegionAvail().X * 0.5f));
        ImGui.InputTextWithHint("##sh_filter", $"{Icons.Search}  Filter sounds (name, group, description)", ref _filter, 128);
        if (_thumbQueue.Count > 0)
        {
            ImGui.SameLine();
            EditorTheme.Dim($"analysing… {_thumbs.Count}/{_thumbs.Count + _thumbQueue.Count}");
        }
        bool Match(SoundHallEntry e) => _filter.Length == 0 || e.Id.Contains(_filter, StringComparison.OrdinalIgnoreCase) || e.Group.Contains(_filter, StringComparison.OrdinalIgnoreCase)
                                        || (e.Description?.Contains(_filter, StringComparison.OrdinalIgnoreCase) ?? false);

        // toggles: music, ambience, loops
        foreach (var kind in new[] { SoundKind.Music, SoundKind.Ambience, SoundKind.Loop })
        {
            var list = entries.Where(e => e.Kind == kind && Match(e)).ToList();
            if (list.Count == 0)
                continue;
            ImGui.Spacing();
            EditorTheme.Colored(EditorTheme.Accent, kind switch
            {
                SoundKind.Music => $"Music · {list.Count}",
                SoundKind.Ambience => $"Ambience · {list.Count}",
                _ => $"Loops · {list.Count}"
            });
            foreach (var e in list)
            {
                bool on = false;
                try
                {
                    on = src.IsPlaying(e);
                }
                catch { }
                if (EditorTheme.Toggle($"{(on ? Icons.Stop : Icons.Play)} {e.Id}##tg_{e.Id}", on, e.Description))
                {
                    PlayEntry(e, 0, e.Kind == SoundKind.Loop && _padPlays && e.Positional ? _pad : null);
                    Select(e);
                }
                if (ImGui.BeginPopupContextItem($"##tgctx_{e.Id}"))
                {
                    EntryMenu(e);
                    ImGui.EndPopup();
                }
                float next = ImGui.GetItemRectMax().X + ImGui.CalcTextSize(e.Id).X + 50;
                if (next < ImGui.GetWindowPos().X + ImGui.GetWindowWidth() - 16)
                    ImGui.SameLine();
            }
            ImGui.NewLine();
        }

        // the board: one-shots, as cards by group
        float cardW = 214, cardH = MathF.Round(ImGui.GetFontSize() * 4.6f), gap = 6;
        foreach (var grp in entries.Where(e => e.Kind == SoundKind.Sfx && Match(e)).GroupBy(e => e.Group))
        {
            var items = grp.ToList();
            ImGui.Spacing();
            if (!ImGui.CollapsingHeader($"{grp.Key} · {items.Count}###grp_{grp.Key}", ImGuiTreeNodeFlags.DefaultOpen))
                continue;
            float availW = ImGui.GetContentRegionAvail().X;
            int cols = Math.Max(1, (int)((availW + gap) / (cardW + gap)));
            float cw = (availW - gap * (cols - 1)) / cols;
            for (int i = 0; i < items.Count; i++)
            {
                if (i % cols != 0)
                    ImGui.SameLine(0, gap);
                DrawCard(src, items[i], new Vector2(cw, cardH));
            }
        }
    }

    private void DrawCard(ISoundHallSource src, SoundHallEntry e, Vector2 size)
    {
        var p = ImGui.GetCursorScreenPos();
        ImGui.PushID(e.Id);
        bool clicked = ImGui.InvisibleButton("##card", size);
        bool hov = ImGui.IsItemHovered();
        if (clicked)
        {
            Select(e);
            PlayEntry(e, -1, _padPlays && e.Positional ? _pad : null);   // −1: a take picked the way the game does
        }
        if (ImGui.BeginPopupContextItem("##cardctx"))
        {
            EntryMenu(e);
            ImGui.EndPopup();
        }
        if (hov && e.Description is { Length: > 0 } d)
            EditorTheme.Tooltip(d + (e.Details != null ? "\n" + e.Details : ""));
        var dl = ImGui.GetWindowDrawList();
        bool sel = e.Id == _selId;
        double since = _clock.Elapsed.TotalSeconds - _hitAt.GetValueOrDefault(e.Id, -9);
        var bg = since < 0.18 ? new Vector4(0.26f, 0.19f, 0.14f, 1) : hov ? new Vector4(0.15f, 0.15f, 0.18f, 1) : new Vector4(0.11f, 0.11f, 0.13f, 1);
        dl.AddRectFilled(p, p + size, EditorTheme.U32(bg), 3);
        dl.AddRect(p, p + size, EditorTheme.U32(sel ? EditorTheme.Selection : hov ? EditorTheme.WithAlpha(EditorTheme.Accent, 0.6f) : new Vector4(1, 1, 1, 0.07f)), 3, ImDrawFlags.None, sel ? 1.6f : 1f);
        float fs = ImGui.GetFontSize();
        dl.PushClipRect(p, p + size, true);
        var col = GroupColor(e.Group);
        dl.AddText(p + new Vector2(6, 3), EditorTheme.U32(EditorTheme.Text), e.Id);
        var tag = e.Bus ?? (e.Variants > 1 ? $"×{e.Variants}" : "");
        if (tag.Length > 0)
        {
            var ts = ImGui.CalcTextSize(tag);
            dl.AddText(p + new Vector2(size.X - ts.X - 6, 3), EditorTheme.U32(EditorTheme.WithAlpha(EditorTheme.TextDim, 0.8f)), tag);
        }
        if (e.Description is { Length: > 0 } desc)
            dl.AddText(p + new Vector2(6, 3 + fs), EditorTheme.U32(EditorTheme.WithAlpha(EditorTheme.TextDim, 0.9f)), desc);
        var wa = p + new Vector2(6, 5 + fs * 2);
        var ws = new Vector2(size.X - 12, size.Y - fs * 3 - 9);
        if (_thumbs.TryGetValue(e.Id, out var t))
        {
            SoundViz.DrawWave(dl, wa, ws, t.Min, t.Max, col);
            var meta = t.Error != null ? t.Error : $"{t.Seconds:0.00} s · L {t.LoudDb:0.0} · pk {t.PeakDb:0.0}{(e.Variants > 1 ? $" · v{e.Variants}" : "")}";
            dl.AddText(p + new Vector2(6, size.Y - fs - 2), EditorTheme.U32(t.Error != null ? EditorTheme.Err : EditorTheme.WithAlpha(EditorTheme.TextDim, 0.85f)), meta);
            if (t.Clips)
            {
                var cs = ImGui.CalcTextSize("CLIP");
                dl.AddText(p + new Vector2(size.X - cs.X - 6, size.Y - fs - 2), EditorTheme.U32(EditorTheme.Err), "CLIP");
            }
        }
        else
        {
            dl.AddRectFilled(wa, wa + ws, EditorTheme.U32(new Vector4(0.085f, 0.08f, 0.1f, 1)), 2);
            dl.AddText(p + new Vector2(6, size.Y - fs - 2), EditorTheme.U32(EditorTheme.WithAlpha(EditorTheme.TextDim, 0.6f)), "…");
        }
        dl.PopClipRect();
        ImGui.PopID();
    }

    private void EntryMenu(SoundHallEntry e)
    {
        EditorTheme.Dim(e.Id);
        if (e.Kind == SoundKind.Sfx)
            for (int v = 0; v < Math.Max(1, e.Variants); v++)
                if (ImGui.MenuItem(e.Variants > 1 ? $"Play take {v}" : "Play"))
                {
                    Select(e, v);
                    PlayEntry(e, v, null);
                }
        if (e.Kind == SoundKind.Sfx && e.Positional && ImGui.MenuItem("Play at the pad spot"))
        {
            Select(e);
            PlayEntry(e, 0, _pad);
        }
        if (e.Kind != SoundKind.Sfx && ImGui.MenuItem("Analyse 20 s offline"))
        {
            Select(e);
            Analyse(e, 20);
        }
        ImGui.Separator();
        if (ImGui.MenuItem("Copy id"))
            ImGui.SetClipboardText(e.Id);
        if (e.Snippet != null && ImGui.MenuItem("Copy C# that plays it"))
        {
            ImGui.SetClipboardText(e.Snippet);
            S.Notify("Copied: " + e.Snippet);
        }
    }

    private void DrawSide(ISoundHallSource src, IReadOnlyList<SoundHallEntry> entries)
    {
        var sel = _selId != null ? entries.FirstOrDefault(e => e.Id == _selId) : null;
        bool Section(string label, string key, bool open)
        {
            if (_scrollTo == key)
            {
                ImGui.SetNextItemOpen(true);
                ImGui.SetScrollHereY(0);
                _scrollTo = null;
            }
            return ImGui.CollapsingHeader($"{label}###sh_{key}", open ? ImGuiTreeNodeFlags.DefaultOpen : ImGuiTreeNodeFlags.None);
        }
        if (Section("Detail", "detail", true))
            DrawDetail(src, sel);
        if (Section("Live output", "live", true))
            DrawLive();
        if (Section("Listener pad", "pad", true))
            DrawPad(src, sel);
        if (Section("Audit", "audit", false))
            DrawAudit(entries);
    }

    private void DrawDetail(ISoundHallSource src, SoundHallEntry? e)
    {
        float w = ImGui.GetContentRegionAvail().X;
        var dl = ImGui.GetWindowDrawList();
        if (_long is { } lg)
        {
            EditorTheme.Wrapped(lg.Title);
            EditorTheme.Dim(lg.Take.Line);
            var a = ImGui.GetCursorScreenPos();
            SoundViz.DrawWave(dl, a, new Vector2(w, 46), lg.Take.Min, lg.Take.Max, EditorTheme.Accent);
            ImGui.Dummy(new Vector2(w, 48));
            DrawSpectrogram(lg.Take, "long:" + lg.Title, w, 150, 30, 2048);
            if (ImGui.SmallButton("Back to the selection"))
            {
                _long = null;
                _specKey = "";
            }
            return;
        }
        if (e == null)
        {
            EditorTheme.Dim("Click a card to hear it and see it here.");
            return;
        }
        ImGui.PushFont(EditorTheme.Or(EditorTheme.HeadFont));
        ImGui.TextUnformatted(e.Id);
        ImGui.PopFont();
        if (e.Description is { Length: > 0 } d)
            EditorTheme.Wrapped(d);
        EditorTheme.Dim($"{e.Group} · {e.Kind.ToString().ToLowerInvariant()}{(e.Bus != null ? " · bus " + e.Bus : "")}{(e.Variants > 1 ? $" · {e.Variants} takes" : "")}");
        if (e.Details != null)
        {
            ImGui.PushStyleColor(ImGuiCol.Text, EditorTheme.TextDim);
            EditorTheme.Wrapped(e.Details);
            ImGui.PopStyleColor();
        }
        if (e.Kind is SoundKind.Music or SoundKind.Ambience)
        {
            bool on = false;
            try
            {
                on = src.IsPlaying(e);
            }
            catch { }
            if (ImGui.Button(on ? $"{Icons.Stop}  Stop" : $"{Icons.Play}  Play"))
                PlayEntry(e, 0, null);
            ImGui.SameLine();
            if (ImGui.Button("Analyse 20 s offline"))
                Analyse(e, 20);
            EditorTheme.Tooltip("Render 20 s of it without the audio device: waveform, levels and a spectrogram");
            return;
        }
        int n = Math.Clamp(e.Variants, 1, 8);
        for (int v = 0; v < n; v++)
        {
            ImGui.PushID(v);
            var t = DetailTake(e, v);
            if (ImGui.SmallButton($"{Icons.Play} {v}"))
            {
                _selVariant = v;
                PlayEntry(e, v, _padPlays && e.Positional ? _pad : null);
            }
            ImGui.SameLine();
            var a = ImGui.GetCursorScreenPos();
            float ww = w - (a.X - ImGui.GetWindowPos().X) + ImGui.GetScrollX();
            bool selTake = v == _selVariant;
            SoundViz.DrawWave(dl, a, new Vector2(ww, 34), t.Min, t.Max, selTake ? GroupColor(e.Group) : EditorTheme.WithAlpha(GroupColor(e.Group), 0.6f));
            if (selTake)
                dl.AddRect(a, a + new Vector2(ww, 34), EditorTheme.U32(EditorTheme.WithAlpha(EditorTheme.Selection, 0.5f)), 2);
            ImGui.InvisibleButton("##take", new Vector2(MathF.Max(1, ww), 34));
            if (ImGui.IsItemClicked())
                _selVariant = v;
            EditorTheme.Tooltip(t.Line + (t.RenderMs > 1 ? $"\nrendered in {t.RenderMs:0} ms" : ""));
            ImGui.PopID();
        }
        var cur = DetailTake(e, Math.Min(_selVariant, n - 1));
        EditorTheme.Colored(cur.Clips || cur.NonFinite > 0 ? EditorTheme.Err : EditorTheme.TextDim, $"take {_selVariant}: {cur.Line}");
        DrawSpectrogram(cur, $"{e.Id}#{_selVariant}", w, 130, 40, 1024);
    }

    private void DrawSpectrogram(SoundTake t, string key, float w, float h, float fmin, int n)
    {
        if (t.Sound == null)
            return;
        int tw = Math.Clamp((int)w, 64, 900), th = (int)h;
        if (_specKey != key || _spec == null || _spec.Width != tw)
        {
            _specKey = key;
            _spec?.Dispose();
            var rgba = SoundViz.Spectrogram(SoundViz.Mono(t.Sound), t.SampleRate, tw, th, fmin, n);
            _spec = Texture.Create("__soundhall_spec", tw, th, rgba, new TextureOptions { Srgb = false, Wrap = TextureWrap.Clamp, Mipmaps = false, Smooth = true }, register: false);
        }
        var a = ImGui.GetCursorScreenPos();
        ImGui.Image((IntPtr)_spec.GlHandle, new Vector2(w, h));
        var dl = ImGui.GetWindowDrawList();
        foreach (var f in new[] { 100f, 300f, 1000f, 3000f, 10000f })
        {
            if (f >= t.SampleRate / 2f)
                continue;
            float y = a.Y + SoundViz.FreqY(f, t.SampleRate, fmin) * h;
            dl.AddLine(new Vector2(a.X, y), new Vector2(a.X + 4, y), EditorTheme.U32(new Vector4(0.94f, 0.88f, 0.75f, 0.7f)));
            dl.AddText(EditorTheme.Or(EditorTheme.SmallFont), ImGui.GetFontSize() * 0.8f, new Vector2(a.X + 6, y - 6), EditorTheme.U32(new Vector4(0.94f, 0.88f, 0.75f, 0.7f)), f >= 1000 ? $"{f / 1000}k" : $"{f}");
        }
        EditorTheme.Tooltip("Spectrogram: time → right, frequency ↑ (log), brightness = level");
    }

    private void DrawLive()
    {
        float w = ImGui.GetContentRegionAvail().X, h = 72;
        var a = ImGui.GetCursorScreenPos();
        var dl = ImGui.GetWindowDrawList();
        int sr = 0;
        try
        {
            sr = Source?.ReadOutput(_tap) ?? 0;
        }
        catch { }
        if (sr <= 0 && AudioManager.OutputTapAvailable)
            sr = AudioManager.ReadOutput(_tap);
        dl.AddRectFilled(a, a + new Vector2(w, h), EditorTheme.U32(new Vector4(0.085f, 0.08f, 0.1f, 1)), 2);
        if (sr > 0)
        {
            for (int i = 0; i < _tap.Length; i++)
            {
                _re[i] = _tap[i] * (0.5f - 0.5f * MathF.Cos(2 * MathF.PI * i / (_tap.Length - 1)));
                _im[i] = 0;
            }
            SoundViz.Fft(_re, _im);
            int bins = _tap.Length / 2;
            float lmin = MathF.Log(30), lmax = MathF.Log(sr / 2f);
            for (int x = 0; x < (int)w; x += 3)
            {
                float f0 = MathF.Exp(lmin + (lmax - lmin) * x / w), f1 = MathF.Exp(lmin + (lmax - lmin) * (x + 3) / w);
                float m = 0;
                for (int k = Math.Max(1, (int)(f0 / (sr / 2f) * bins)); k <= Math.Min(bins - 1, (int)MathF.Ceiling(f1 / (sr / 2f) * bins)); k++)
                    m = MathF.Max(m, MathF.Sqrt(_re[k] * _re[k] + _im[k] * _im[k]) / (bins / 2f));
                float v = Math.Clamp((SoundViz.Db(m) + 90) / 90, 0, 1);
                var (r, g, b) = SoundViz.Heat(v);
                dl.AddRectFilled(new Vector2(a.X + x, a.Y + h - v * h), new Vector2(a.X + x + 2, a.Y + h), EditorTheme.U32(new Vector4(r / 255f, g / 255f, b / 255f, 1)));
            }
            var prev = Vector2.Zero;
            for (int x = 0; x < (int)w; x++)
            {
                var pt = new Vector2(a.X + x, a.Y + h * 0.25f - _tap[(int)(x / w * _tap.Length)] * h * 0.22f);
                if (x > 0)
                    dl.AddLine(prev, pt, EditorTheme.U32(new Vector4(0.94f, 0.78f, 0.55f, 0.8f)));
                prev = pt;
            }
        }
        else
            dl.AddText(a + new Vector2(8, h / 2 - 8), EditorTheme.U32(EditorTheme.TextDim),
            AudioManager.Disabled ? "audio is off in this run" : "live spectrum: the game mixes through OpenAL (set AudioManager.MasterBus = true to see it)");
        ImGui.Dummy(new Vector2(w, h + 2));
        var voices = AudioManager.Voices;
        EditorTheme.Dim($"{voices.Count} voice{(voices.Count == 1 ? "" : "s")} playing");
        foreach (var v in voices.Take(10))
        {
            EditorTheme.Dim($"  {v.Clip}  ·  {v.Channel.ToString().ToLowerInvariant()}  ·  vol {v.Volume:0.00}{(v.Loop ? "  · loop" : "")}{(v.IsVirtual ? "  · virtual" : "")}{(v.Spatialised ? "  · 3D" : "")}");
        }
        if (voices.Count > 10)
            EditorTheme.Dim($"  … {voices.Count - 10} more");
    }

    private void DrawPad(ISoundHallSource src, SoundHallEntry? e)
    {
        float range = 40;
        try
        {
            range = MathF.Max(1, src.PadRange);
        }
        catch { }
        float size = MathF.Min(200, ImGui.GetContentRegionAvail().X * 0.5f);
        var a = ImGui.GetCursorScreenPos();
        var dl = ImGui.GetWindowDrawList();
        float sc = size / 2 / range;
        // heat map of the selected sound's gain over the pad (sources that know their spatial model)
        if (e != null && e.Kind is SoundKind.Sfx or SoundKind.Loop)
        {
            var key = $"{e.Id}|{range}|{(int)size}";
            if (_heatKey != key)
            {
                _heatKey = key;
                _heat?.Dispose();
                _heat = null;
                int n = 64;
                var img = new byte[n * n * 4];
                bool any = false;
                try
                {
                    for (int y = 0; y < n; y++)
                        for (int x = 0; x < n; x++)
                        {
                            var sp = src.Spatial(e, (x + 0.5f - n / 2f) / n * 2 * range, (y + 0.5f - n / 2f) / n * 2 * range);
                            if (sp == null)
                            {
                                any = false;
                                goto done;
                            }
                            any = true;
                            // gain on a dB scale (−48…0 dB): inverse-distance falloffs stay readable to the edge of their reach
                            float gdb = Math.Clamp((SoundViz.Db(sp.Value.Gain) + 48f) / 48f, 0, 1);
                            var (r, g, b) = sp.Value.Gain < 0.004f ? ((byte)26, (byte)24, (byte)30) : SoundViz.Heat(0.15f + 0.8f * gdb);
                            int o = (y * n + x) * 4;
                            img[o] = r;
                            img[o + 1] = g;
                            img[o + 2] = b;
                            img[o + 3] = 255;
                        }
                }
                catch { any = false; }
            done:
                if (any)
                    _heat = Texture.Create("__soundhall_pad", n, n, img, new TextureOptions { Srgb = false, Wrap = TextureWrap.Clamp, Mipmaps = false, Smooth = true }, register: false);
            }
        }
        if (_heat != null && e?.Kind is SoundKind.Sfx or SoundKind.Loop)
            dl.AddImage((IntPtr)_heat.GlHandle, a, a + new Vector2(size));
        else
        {
            dl.AddRectFilled(a, a + new Vector2(size), EditorTheme.U32(new Vector4(0.085f, 0.08f, 0.1f, 1)));
            for (int r = 1; r <= 4; r++)
                dl.AddCircle(a + new Vector2(size / 2), size / 2 * r / 4, EditorTheme.U32(new Vector4(1, 1, 1, 0.06f)), 48);
        }
        dl.AddRect(a, a + new Vector2(size), EditorTheme.U32(EditorTheme.WithAlpha(EditorTheme.Accent, 0.4f)));
        dl.AddCircleFilled(a + new Vector2(size / 2), 4, EditorTheme.U32(new Vector4(0.94f, 0.75f, 0.44f, 1)));
        dl.AddCircleFilled(a + new Vector2(size / 2) + _pad * sc, 4, EditorTheme.U32(new Vector4(1, 0.42f, 0.25f, 1)));
        ImGui.InvisibleButton("##pad", new Vector2(size));
        if (ImGui.IsItemClicked() && e != null)
        {
            var m = ImGui.GetMousePos() - a - new Vector2(size / 2);
            _pad = m / sc;
            if (e.Kind is SoundKind.Sfx or SoundKind.Loop)
                PlayEntry(e, e.Kind == SoundKind.Sfx ? _selVariant : 0, e.Positional ? _pad : null);
        }
        EditorTheme.Tooltip("Click: play the selected sound there (you are the dot in the middle; up = ahead / top of the screen)");
        ImGui.SameLine();
        ImGui.BeginGroup();
        ImGui.Checkbox("cards play at the spot", ref _padPlays);
        EditorTheme.Dim($"spot ({_pad.X:0.0}, {_pad.Y:0.0}) m · {_pad.Length():0.0} m away");
        if (e != null && e.Kind is SoundKind.Sfx or SoundKind.Loop)
        {
            SoundHallSpatial? sp = null;
            try
            {
                sp = src.Spatial(e, _pad.X, _pad.Y);
            }
            catch { }
            if (sp is { } s)
            {
                EditorTheme.Dim($"gain {s.Gain:0.000} ({SoundViz.Db(s.Gain):0.0} dB)");
                EditorTheme.Dim($"pan {s.Pan:0.00}" + (s.LowPassHz > 0 ? $" · air LPF {s.LowPassHz / 1000:0.0} kHz" : ""));
                if (s.Reverb > 0)
                    EditorTheme.Dim($"reverb ×{s.Reverb:0.00}");
            }
            else
            {
                ImGui.PushTextWrapPos(0);
                EditorTheme.Dim("No spatial model in this source: it plays through the engine's listener.");
                ImGui.PopTextWrapPos();
            }
            if (!e.Positional)
                EditorTheme.Colored(EditorTheme.Warn, "not positional (UI / stinger)");
        }
        EditorTheme.Dim($"pad: ±{range:0} m");
        ImGui.EndGroup();
    }

    private void DrawAudit(IReadOnlyList<SoundHallEntry> entries)
    {
        if (_auditTodo != null)
        {
            ImGui.ProgressBar(_auditDone / (float)Math.Max(1, _auditTotal), new Vector2(-1, 0), $"{_auditDone}/{_auditTotal}");
            if (ImGui.SmallButton("Cancel##audit"))
                FinishAudit();
        }
        else if (ImGui.Button("Run the offline audit"))
            StartAudit();
        EditorTheme.Tooltip("Renders every take of every sound (music and ambience: 12 s) and checks for NaN, clipping, silence and odd lengths");
        if (_auditSummary.Length > 0)
            EditorTheme.Colored(_auditProblems.Count == 0 ? EditorTheme.Ok : EditorTheme.Warn, _auditSummary);
        foreach (var (id, v, problem) in _auditProblems.Take(200))
        {
            if (ImGui.Selectable($"{id}#{v}: {problem}##au_{id}_{v}_{problem.GetHashCode()}") && entries.FirstOrDefault(x => x.Id == id) is { } e)
                Select(e, v);
        }
    }

    // ═════════════════════════════════════════════════════════════════════
    //  HTTP: /editor/sound/…
    // ═════════════════════════════════════════════════════════════════════

    private JsonObject Api(string cmd, IDictionary<string, string> q)
    {
        string? Q(string k) => EditorApiRoutes.Q(q, k);
        float? F(string k) => float.TryParse(Q(k), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var f) ? f : null;
        var src = Source ?? throw new InvalidOperationException("no sound source");
        SoundHallEntry Entry() => Find(Q("id") ?? throw new ArgumentException("id= is required")) ?? throw new ArgumentException($"no sound '{Q("id")}' in {src.Title}");
        JsonObject TakeJson(SoundTake t) => new()
        {
            ["seconds"] = Math.Round(t.Seconds, 3),
            ["sampleRate"] = t.SampleRate,
            ["channels"] = t.Channels,
            ["peakDb"] = Math.Round(t.PeakDb, 1),
            ["rmsDb"] = Math.Round(t.RmsDb, 1),
            ["loudDb"] = Math.Round(t.LoudDb, 1),
            ["clips"] = t.Clips,
            ["nonFinite"] = t.NonFinite,
            ["error"] = t.Error,
            ["renderMs"] = Math.Round(t.RenderMs, 1),
        };
        switch (cmd)
        {
            case "" or "list":
                {
                    var entries = Entries();
                    var f = Q("filter") ?? "";
                    var g = Q("group");
                    bool analyse = EditorApiRoutes.B(q, "analyse");
                    var arr = new JsonArray();
                    foreach (var e in entries.Where(e => (f.Length == 0 || e.Id.Contains(f, StringComparison.OrdinalIgnoreCase)) && (g == null || e.Group == g)))
                    {
                        var j = new JsonObject
                        {
                            ["id"] = e.Id,
                            ["group"] = e.Group,
                            ["kind"] = e.Kind.ToString().ToLowerInvariant(),
                            ["variants"] = e.Variants,
                            ["description"] = e.Description,
                            ["bus"] = e.Bus,
                            ["positional"] = e.Positional,
                        };
                        if (analyse && e.Kind == SoundKind.Sfx && !_thumbs.ContainsKey(e.Id))
                            _thumbs[e.Id] = Take(e, 0, CardCols);
                        if (_thumbs.TryGetValue(e.Id, out var t))
                            j["take0"] = TakeJson(t);
                        if (e.Kind != SoundKind.Sfx)
                        {
                            try
                            {
                                j["playing"] = src.IsPlaying(e);
                            }
                            catch { }
                        }
                        arr.Add(j);
                    }
                    return new JsonObject
                    {
                        ["source"] = src.Title,
                        ["sources"] = new JsonArray(_sources!.Select(x => (JsonNode)JsonValue.Create(x.Title)!).ToArray()),
                        ["count"] = arr.Count,
                        ["groups"] = new JsonArray(entries.Select(e => e.Group).Distinct().Select(x => (JsonNode)JsonValue.Create(x)!).ToArray()),
                        ["sounds"] = arr,
                        ["status"] = src.Status,
                    };
                }
            case "sources":
                return new JsonObject { ["sources"] = new JsonArray(_sources!.Select((x, i) => (JsonNode)new JsonObject { ["index"] = i, ["title"] = x.Title, ["current"] = i == _src }).ToArray()) };
            case "source":
                {
                    var name = Q("name") ?? Q("index") ?? throw new ArgumentException("name= (a title, part of one, or an index)");
                    int i = int.TryParse(name, out var ix) ? ix : _sources!.FindIndex(x => x.Title.Contains(name, StringComparison.OrdinalIgnoreCase));
                    if (i < 0 || i >= _sources!.Count)
                        throw new ArgumentException($"no source '{name}'");
                    SetSource(i);
                    return new JsonObject { ["source"] = _sources[i].Title, ["count"] = Entries().Count };
                }
            case "play":
                {
                    var e = Entry();
                    Vector2? at = F("x") is { } x && F("y") is { } y ? new Vector2(x, y) : null;
                    Select(e, (int)(F("variant") ?? 0));
                    bool wasOn = e.Kind != SoundKind.Sfx && src.IsPlaying(e);
                    bool ok = PlayEntry(e, (int)(F("variant") ?? 0), at);
                    bool? on = e.Kind != SoundKind.Sfx ? src.IsPlaying(e) : null;
                    string? note = e.Kind == SoundKind.Sfx ? (ok ? null : "nothing played (audio off in this run?)")
                                 : wasOn && on == false ? "stopped" : on == true ? null : "nothing started (audio off in this run?)";
                    return new JsonObject { ["id"] = e.Id, ["played"] = ok, ["playing"] = on, ["note"] = note };
                }
            case "stop":
                src.StopAll();
                return new JsonObject { ["stopped"] = true };
            case "view":
                {
                    // bring a side section into view (and open it): for screenshots of the pad / audit over HTTP
                    var sec = (Q("section") ?? "detail").ToLowerInvariant();
                    if (sec is not ("detail" or "live" or "pad" or "audit"))
                        throw new ArgumentException("section= detail | live | pad | audit");
                    _scrollTo = sec;
                    if (Q("id") is { } vid && Find(vid) is { } ve)
                        Select(ve);
                    return new JsonObject { ["section"] = sec };
                }
            case "detail":
                {
                    var e = Entry();
                    Select(e, (int)(F("variant") ?? 0));
                    var takes = new JsonArray();
                    if (e.Kind == SoundKind.Sfx)
                    for (int v = 0; v < Math.Clamp(e.Variants, 1, 8); v++)
                        takes.Add(TakeJson(DetailTake(e, v)));
                    else
                    {
                        Analyse(e, F("seconds") ?? 20);
                        takes.Add(TakeJson(_long!.Value.Take));
                    }
                    return new JsonObject { ["id"] = e.Id, ["group"] = e.Group, ["kind"] = e.Kind.ToString().ToLowerInvariant(), ["description"] = e.Description, ["details"] = e.Details, ["snippet"] = e.Snippet, ["takes"] = takes };
                }
            case "audit":
                {
                    StartAudit();
                    while (_auditTodo!.Count > 0)
                        AuditStep();
                    FinishAudit();
                    return new JsonObject
                    {
                        ["takes"] = _auditTotal,
                        ["seconds"] = Math.Round(_auditClock.Elapsed.TotalSeconds, 1),
                        ["summary"] = _auditSummary,
                        ["problems"] = new JsonArray(_auditProblems.Select(p => (JsonNode)$"{p.Id}#{p.V}: {p.Problem}").ToArray()),
                    };
                }
            case "render":
                {
                    var e = Entry();
                    var t = Take(e, (int)(F("variant") ?? 0), 8, F("seconds") ?? 20);
                    if (t.Sound == null)
                        throw new InvalidOperationException(t.Error ?? "no samples");
                    var o = Q("out");
                    if (o != null)
                    {
                        var full = Path.GetFullPath(o);
                        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                        t.Sound.SaveWav(full);
                    }
                    var j = TakeJson(t);
                    j["out"] = o != null ? Path.GetFullPath(o) : null;
                    return j;
                }
            case "bus":
                {
                    var buses = src.Buses ?? SoundHall.EngineBuses;
                    if (Q("name") is { } bn && F("value") is { } bv)
                        (buses.FirstOrDefault(b => b.Name.Equals(bn, StringComparison.OrdinalIgnoreCase)) ?? throw new ArgumentException($"no bus '{bn}'")).Set(bv);
                    var o = new JsonObject();
                    foreach (var b in buses)
                        o[b.Name] = Math.Round(b.Get(), 3);
                    return new JsonObject { ["buses"] = o };
                }
            case "pad":
                {
                    var e = Q("id") != null ? Entry() : Find(_selId ?? "") ?? throw new ArgumentException("id= is required");
                    _pad = new Vector2(F("x") ?? _pad.X, F("y") ?? _pad.Y);
                    var sp = src.Spatial(e, _pad.X, _pad.Y);
                    bool played = EditorApiRoutes.B(q, "play") && PlayEntry(e, 0, _pad);
                    return new JsonObject
                    {
                        ["id"] = e.Id,
                        ["x"] = _pad.X,
                        ["y"] = _pad.Y,
                        ["played"] = played,
                        ["spatial"] = sp is { } s ? new JsonObject { ["gain"] = Math.Round(s.Gain, 4), ["pan"] = Math.Round(s.Pan, 3), ["lowPassHz"] = Math.Round(s.LowPassHz), ["reverb"] = Math.Round(s.Reverb, 3) } : null,
                    };
                }
        }
        throw new ArgumentException($"unknown sound command '{cmd}' (list sources source play stop view detail audit render bus pad)");
    }
}
