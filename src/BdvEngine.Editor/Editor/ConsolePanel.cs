using System.Numerics;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using BdvEngine.Js;
using ImGuiNET;

namespace BdvEngine.Editor;

/// <summary>Everything the program and the host print, compile errors on top while the build is broken, editor
/// messages, and the graceful engine gaps of compiled TypeScript (category Gaps: each gap site once, when it first runs,
/// with its live hit count — from <see cref="JsDiag"/>). <c>file(line,col)</c>, stack-trace and gap locations are links:
/// click shows the code, double-click opens your code editor.</summary>
internal sealed partial class ConsolePanel : Panel
{
    protected override string Title => DockLayout.Console;
    private readonly List<Entry> _entries = new();
    private long _mark;
    private string _filter = "";
    private bool _showInfo = true, _showWarn = true, _showErr = true, _showGaps = true, _auto = true;
    private int _errCount, _warnCount, _gapCount;
    private bool _scrollToEnd;
    private const int Max = 6000;
    // gap sites already in the stream (JsDiag's entries, by reference: a Clear there makes new ones)
    private readonly HashSet<JsDiagEntry> _gapsSeen = new(ReferenceEqualityComparer.Instance);
    private int _diagVersion = int.MinValue;

    // 0 info, 1 warn, 2 err, 3 editor, 4 gap (Gap: the JsDiag entry; its text is built when drawn: the hit count is live)
    private sealed record Entry(string Text, int Level, string? File, int Line, int Col, Vector4? Color = null, JsDiagEntry? Gap = null);

    public ConsolePanel(EditorShell s) : base(s)
    {
        // start from the tail of what's already there (this run's output)
        if (s.Host != null)
            _mark = Math.Max(0, s.Host.ConsoleSince(long.MaxValue / 2, 0).Next - 400);
    }

    // compiler diagnostics: C# (file.cs(12,5): error CS…) and TypeScript scripts (scripts/Door.ts(12,5): error TS2322: …,
    // paths relative to the project); stack frames of TS scripts point at the .ts through tsnet's #line directives
    [GeneratedRegex(@"(?<file>[^\s:()""']+\.(?:cs|ts|json|glsl|css))\((?<line>\d+),(?<col>\d+)\)")]
    private static partial Regex DiagRx();
    [GeneratedRegex(@" in (?<file>[^\s].*?\.(?:cs|ts)):line (?<line>\d+)")]
    private static partial Regex StackRx();

    public int ErrorCount => _errCount;
    /// <summary>Gap sites in the Console (category Gaps).</summary>
    public int GapCount => _gapCount;

    public void AddEditorLine(string text, Vector4 color)
    {
        Add(new Entry($"[editor] {text}", 3, null, 0, 0, color));
    }

    private void Add(Entry e)
    {
        _entries.Add(e);
        if (e.Level == 2)
            _errCount++;
        else if (e.Level == 1)
            _warnCount++;
        else if (e.Level == 4)
            _gapCount++;
        if (_entries.Count > Max)
        {
            // drop the oldest quarter of the printed lines; gap sites stay (one entry per site, live counts)
            int drop = Max / 4;
            _entries.RemoveAll(x => x.Gap == null && drop-- > 0);
        }
        if (_auto)
            _scrollToEnd = true;
    }

    private void Poll()
    {
        (long next, string[] lines) = S.Host != null ? S.Host.ConsoleSince(_mark, 500) : ConsoleCapture.Since(_mark, 500);
        _mark = next;
        foreach (var l in lines)
        {
            // JsDiag prints one terminal line per gap site when it first runs: the live entry takes its place
            if (l.StartsWith("[gap] ", StringComparison.Ordinal) && l.Contains("(graceful engine gap", StringComparison.Ordinal))
            {
                GapAt(l);
                continue;
            }
            var e = Parse(l);
            if (e.Level == 0 && JsLevel(l) is var lv and > 0)
                e = e with
                {
                    Level = lv
                };
            Add(e);
        }
        PollGaps();
    }

    // the run-time console's entries, snapshotted once per JsDiag.Version
    private List<JsDiagEntry> _diag = new();
    private int _diagSnapVersion = int.MinValue;
    private List<JsDiagEntry> Diag()
    {
        int v = JsDiag.Version;
        if (v != _diagSnapVersion)
        {
            _diagSnapVersion = v;
            _diag = JsDiag.Snapshot();
        }
        return _diag;
    }

    /// <summary>Gap sites that ran for the first time since the last poll: one entry each, in the stream where they appear.
    /// (Uncaught errors and console.error / warn are printed too: they arrive as printed lines, see <see cref="JsLevel"/>.)</summary>
    private void PollGaps()
    {
        int v = JsDiag.Version;
        if (v == _diagVersion)
            return;
        _diagVersion = v;
        foreach (var g in Diag())
            if (g.Level == JsDiagLevel.Gap && _gapsSeen.Add(g))
                Add(new Entry("", 4, g.File, g.Line, g.Col, null, g));
    }

    [GeneratedRegex(@"^\[gap\] (?<file>.+?):(?<line>\d+):(?<col>\d+): ")]
    private static partial Regex GapLineRx();

    /// <summary>JsDiag's terminal line for a gap site (<c>[gap] src/x.ts:12:5: … (graceful engine gap: …)</c>): that site's
    /// live entry goes here, at the point it first ran.</summary>
    private void GapAt(string line)
    {
        var m = GapLineRx().Match(line);
        if (m.Success)
        {
            var file = m.Groups["file"].Value.Replace('\\', '/');
            int ln = int.Parse(m.Groups["line"].Value), col = int.Parse(m.Groups["col"].Value);
            foreach (var g in Diag())
                if (g.Level == JsDiagLevel.Gap && g.Line == ln && g.Col == col && g.File != null
                    && (g.File.Replace('\\', '/').EndsWith("/" + file.TrimStart('.', '/'), StringComparison.Ordinal) || g.File == file))
                {
                    if (_gapsSeen.Add(g))
                        Add(new Entry("", 4, g.File, g.Line, g.Col, null, g));
                    return;
                }
        }
        PollGaps();
    }

    private readonly Dictionary<string, int> _jsLevels = new();
    private int _jsLevelsCount = -1;
    /// <summary>A printed line that is an uncaught error / unhandled rejection / console.error (2) or console.warn (1) of the
    /// run-time console (stdout and stderr arrive mixed): its level, so the Err / Warn filters and counts see it.</summary>
    private int JsLevel(string line)
    {
        var d = Diag();
        if (d.Count != _jsLevelsCount)
        {
            _jsLevelsCount = d.Count;
            _jsLevels.Clear();
            foreach (var x in d)
                if (x.Level != JsDiagLevel.Gap)
                {
                    int nl = x.Message.IndexOf('\n');
                    _jsLevels[(nl < 0 ? x.Message : x.Message[..nl]).TrimEnd('\r')] = x.Level == JsDiagLevel.Error ? 2 : 1;
                }
        }
        if (_jsLevels.Count == 0)
            return 0;
        if (_jsLevels.TryGetValue(line, out var lv))
            return lv;
        int k = line.LastIndexOf("   [", StringComparison.Ordinal);   // "Uncaught TypeError: …   ['click' listener]"
        return k > 0 && line.EndsWith(']') && _jsLevels.TryGetValue(line[..k], out lv) ? lv : 0;
    }

    private static Entry Parse(string line)
    {
        int level = 0;
        if (line.Contains(": error ", StringComparison.Ordinal) || line.Contains("Exception", StringComparison.Ordinal) || line.Contains("FAILED", StringComparison.Ordinal)
            || line.Contains("CRASHED", StringComparison.Ordinal) || line.StartsWith("[fail]", StringComparison.Ordinal))
            level = 2;
        else if (line.Contains(": warning ", StringComparison.Ordinal) || line.Contains("warning:", StringComparison.OrdinalIgnoreCase))
            level = 1;
        string? file = null;
        int ln = 0, col = 0;
        var m = DiagRx().Match(line);
        if (m.Success)
        {
            file = m.Groups["file"].Value;
            ln = int.Parse(m.Groups["line"].Value);
            col = int.Parse(m.Groups["col"].Value);
        }
        else
        {
            var s = StackRx().Match(line);
            if (s.Success)
            {
                file = s.Groups["file"].Value;
                ln = int.Parse(s.Groups["line"].Value);
            }
        }
        return new Entry(line, level, file, ln, col);
    }

    /// <summary>A gap site's location as the Console shows it: relative to the web page's folder (<c>tsnet run --editor</c>)
    /// or the project.</summary>
    private string GapWhere(JsDiagEntry g)
    {
        var f = GapFile(g);
        return g.Col > 0 ? $"{f}:{g.Line}:{g.Col}" : $"{f}:{g.Line}";
    }

    private string GapFile(JsDiagEntry g)
    {
        var root = JsDiag.RelativeTo is { Length: > 0 } rt ? rt : BdvEngine.Web.WebApp.ProjectDir is { Length: > 0 } pd ? pd : S.ProjectRoot;
        return g.File == null ? "" : CreationSites.Relative(g.File, root);
    }

    /// <summary>A gap's line: <c>[gap] scripts/Probe.ts:12:5: member: … ×3 → TypeError: … is not a function</c>.</summary>
    private string GapText(JsDiagEntry g)
        => $"[gap] {GapWhere(g)}: {g.Kind ?? "gap"}: {g.Message}  ×{g.Count}{(g.Note != null ? "  → " + g.Note : "")}";

    private string TextOf(Entry e) => e.Gap != null ? GapText(e.Gap) : e.Text;

    /// <summary>The last <paramref name="n"/> lines, after taking in what was printed since the panel last drew (it
    /// only reads new output while it is visible; <c>/editor/console</c> must not depend on that).</summary>
    public IEnumerable<string> Tail(int n)
    {
        Poll();
        return _entries.Skip(Math.Max(0, _entries.Count - n)).Select(TextOf).ToList();
    }

    /// <summary>The Console's Gaps category (<c>/editor/console?gaps=1</c>): each gap site with its location (as shown,
    /// absolute, and resolved like a click would), live hit count, message and outcome.</summary>
    public JsonArray GapsJson()
    {
        Poll();
        var arr = new JsonArray();
        foreach (var e in _entries)
        {
            if (e.Gap is not { } g)
                continue;
            arr.Add(new JsonObject
            {
                ["site"] = GapWhere(g),
                ["file"] = g.File,
                ["relative"] = GapFile(g),
                ["resolved"] = g.File != null ? S.ResolveSource(g.File) : null,
                ["line"] = g.Line,
                ["col"] = g.Col,
                ["kind"] = g.Kind,
                ["member"] = g.Member,
                ["count"] = g.Count,
                ["message"] = g.Message,
                ["note"] = g.Note,
                ["firstFrame"] = g.FirstFrame,
                ["firstMs"] = g.FirstMs,
                ["text"] = GapText(g),
            });
        }
        return arr;
    }

    /// <summary>What the Console makes of a line (a build error, a printed line): the location it links to (as printed:
    /// absolute, or relative to the project for TypeScript errors) and its level (0 info, 1 warning, 2 error) — for
    /// <c>/editor/build</c> and <c>/editor/console?links=1</c>.</summary>
    internal static (string? File, int Line, int Col, int Level) Diagnose(string line)
    {
        var e = Parse(line);
        return (e.File, e.Line, e.Col, e.Level);
    }

    /// <summary>Which categories show (<c>/editor/console?show=gaps|errors|warnings|info|all</c>, comma-separated) and the
    /// text filter (<c>filter=</c>).</summary>
    public void ShowOnly(string? show, string? filter)
    {
        if (filter != null)
            _filter = filter;
        if (string.IsNullOrEmpty(show))
            return;
        var set = show.ToLowerInvariant().Split(',', '+', ' ').ToHashSet();
        bool all = set.Contains("all");
        _showInfo = all || set.Contains("info");
        _showWarn = all || set.Contains("warnings") || set.Contains("warn");
        _showErr = all || set.Contains("errors") || set.Contains("err");
        _showGaps = all || set.Contains("gaps");
        _scrollToEnd = true;
    }

    /// <summary>Empty the Console, and the run-time console behind its Gaps (<see cref="JsDiag.Clear"/>: the overlay's and
    /// the host's <c>/status</c> too); gap sites are listed again the next time they run.</summary>
    public void Clear()
    {
        _entries.Clear();
        _errCount = _warnCount = _gapCount = 0;
        JsDiag.Clear();
        _gapsSeen.Clear();
        _jsLevels.Clear();
        _jsLevelsCount = -1;
        _diagVersion = JsDiag.Version;
    }

    protected override void DrawContent()
    {
        Poll();
        // toolbar
        if (ImGui.SmallButton("Clear"))
            Clear();
        ImGui.SameLine();
        ImGui.Checkbox("Auto-scroll", ref _auto);
        ImGui.SameLine();
        ImGui.Checkbox($"Info", ref _showInfo);
        ImGui.SameLine();
        ImGui.PushStyleColor(ImGuiCol.Text, EditorTheme.Warn);
        ImGui.Checkbox($"Warn {_warnCount}", ref _showWarn);
        ImGui.PopStyleColor();
        ImGui.SameLine();
        ImGui.PushStyleColor(ImGuiCol.Text, EditorTheme.Err);
        ImGui.Checkbox($"Err {_errCount}", ref _showErr);
        ImGui.PopStyleColor();
        ImGui.SameLine();
        ImGui.PushStyleColor(ImGuiCol.Text, EditorTheme.Gap);
        ImGui.Checkbox($"Gaps {_gapCount}", ref _showGaps);
        ImGui.PopStyleColor();
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.DelayShort))
            EditorTheme.TipNow("Graceful engine gaps: places in the TypeScript that use something the engine lacks. They compile\n"
                               + "to a dynamic path with JavaScript semantics; each site is listed once, when it first runs,\n"
                               + "with its hit count and what happened (docs/TSNET.md §12).");
        ImGui.SameLine();
        ImGui.SetNextItemWidth(MathF.Max(80, ImGui.GetContentRegionAvail().X - 60));
        ImGui.InputTextWithHint("##cfilter", $"{Icons.Search} filter", ref _filter, 200);
        ImGui.SameLine();
        if (ImGui.SmallButton("Copy"))
        {
            ImGui.SetClipboardText(string.Join("\n", VisibleEntries().Select(TextOf)));
            S.Notify("Console copied");
        }

        // the current build's errors, pinned on top while it is broken
        var b = S.Host?.BuildInfo();
        if (b != null && b["ok"]?.GetValue<bool>() == false && b["errors"] is JsonArray errs && errs.Count > 0)
        {
            ImGui.PushStyleColor(ImGuiCol.ChildBg, new Vector4(0.30f, 0.08f, 0.08f, 0.45f));
            float h = MathF.Min(errs.Count, 6) * ImGui.GetTextLineHeightWithSpacing() + 30;
            ImGui.BeginChild("builderrs", new Vector2(0, h), ImGuiChildFlags.Borders);
            EditorTheme.Colored(EditorTheme.Err, $"{Icons.Error} build {b["id"]} failed — the last good build keeps running. Fix and save to reload.");
            int i = 0;
            foreach (var e in errs)
            {
                var en = Parse(e?.ToString() ?? "");
                DrawEntry(en with
                {
                    Level = 2
                }, 10_000 + i++);
            }
            ImGui.EndChild();
            ImGui.PopStyleColor();
        }

        ImGui.BeginChild("lines", new Vector2(0, -PromptHeight), ImGuiChildFlags.None, ImGuiWindowFlags.HorizontalScrollbar);   // [console] room for the C# prompt
        ImGui.PushFont(EditorTheme.Or(EditorTheme.MonoFont));
        var vis = VisibleEntries().ToList();
        unsafe
        {
            var clipper = new ImGuiListClipperPtr(ImGuiNative.ImGuiListClipper_ImGuiListClipper());
            clipper.Begin(vis.Count);
            while (clipper.Step())
                for (int i = clipper.DisplayStart; i < clipper.DisplayEnd; i++)
                    DrawEntry(vis[i], i);
            clipper.End();
            clipper.Destroy();
        }
        ImGui.PopFont();
        if (_scrollToEnd)
        {
            ImGui.SetScrollHereY(1f);
            _scrollToEnd = false;
        }
        if (ImGui.GetScrollY() < ImGui.GetScrollMaxY() - 4 && ImGui.IsWindowHovered() && ImGui.GetIO().MouseWheel > 0)
            _auto = false;
        ImGui.EndChild();
        DrawPrompt();   // [console] C# in the running game (ConsolePanel.Repl.cs)
    }

    private IEnumerable<Entry> VisibleEntries()
    {
        foreach (var e in _entries)
        {
            if (e.Level == 0 && !_showInfo || e.Level == 1 && !_showWarn || e.Level == 2 && !_showErr || e.Level == 4 && !_showGaps)
                continue;
            if (_filter.Length > 0 && !TextOf(e).Contains(_filter, StringComparison.OrdinalIgnoreCase))
                continue;
            yield return e;
        }
    }

    private void DrawEntry(Entry e, int i)
    {
        var col = e.Color ?? (e.Level switch
        {
            2 => EditorTheme.Err,
            1 => EditorTheme.Warn,
            3 => EditorTheme.Accent,
            4 => EditorTheme.Gap,
            _ => EditorTheme.Text
        });
        if (e.Text.StartsWith("[live]", StringComparison.Ordinal) && e.Level == 0)
            col = EditorTheme.TextDim;
        var text = TextOf(e);
        // compiler paths are absolute: show them relative to the project (the link still opens the real file)
        if (e.Gap == null && e.File != null && Path.IsPathRooted(e.File))
            text = text.Replace(e.File, CreationSites.Relative(e.File, S.ProjectRoot));
        ImGui.PushStyleColor(ImGuiCol.Text, col);
        ImGui.TextUnformatted(text.Length > 600 ? text[..600] + "…" : text);
        ImGui.PopStyleColor();
        if (e.File == null)
            return;
        if (ImGui.IsItemHovered())
        {
            ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
            var min = ImGui.GetItemRectMin();
            var max = ImGui.GetItemRectMax();
            ImGui.GetWindowDrawList().AddLine(new Vector2(min.X, max.Y), max, EditorTheme.U32(EditorTheme.WithAlpha(col, 0.6f)));
            var tip = $"{e.File}:{e.Line}{(e.Gap != null && e.Col > 0 ? ":" + e.Col : "")} — click: show code · double-click: open in your code editor";
            if (e.Gap is { } g)
                tip += $"\n{g.Kind ?? "gap"} gap · {g.Member} · hit {g.Count} time{(g.Count == 1 ? "" : "s")} (first at frame {g.FirstFrame})"
                       + (g.Note != null ? $"\n→ {g.Note}" : "\nran with JavaScript semantics (docs/TSNET.md §12)");
            EditorTheme.TipNow(tip);
            if (ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left))
            {
                if (S.ResolveSource(e.File) is { } f)
                    S.OpenInEditor(f, e.Line, Math.Max(1, e.Col));
            }
            else if (ImGui.IsMouseClicked(ImGuiMouseButton.Left))
            {
                if (S.ResolveSource(e.File) is { } f)
                    S.Source.Show(f, e.Line);
                else
                    S.Notify($"Can't find {e.File}", EditorTheme.Warn);
            }
        }
    }
}
