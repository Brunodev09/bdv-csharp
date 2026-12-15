using System.Collections.Concurrent;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using ImGuiNET;

namespace BdvEngine.Dev;

// The overlay console's C# prompt (docs/native/console.md "F12"): a line at the bottom of the drawer that evaluates C# in the
// running game through EvalService — the same REPL session as POST /eval and tools/bdv eval. Enter runs it, ↑ / ↓ walk the
// history, Tab completes (Roslyn's view of what is in scope: locals of earlier evals, dbg's names, the game's members). The
// "C#" tab shows the transcript; the prompt is there whatever tab is shown. Only when the process has a compiler (a host).
public static partial class DevConsole
{
    /// <summary>One prompt line and its reply.</summary>
    internal sealed class ReplEntry
    {
        public required string Code;
        public string? Reply;            // the reply JSON (null while running)
        public bool Ok;
        public List<(string Text, Vector4 Color)> Lines = new();
        public double Ms;
    }

    private static string _cs = "";
    private static readonly List<string> _history = new();
    private static int _histPos = -1;
    private static readonly List<ReplEntry> _transcript = new();
    private static readonly ConcurrentQueue<(ReplEntry Entry, string Json)> _replies = new();
    private static readonly ConcurrentQueue<string> _completions = new();
    private static bool _focusPrompt, _replScrollToEnd;
    private static string? _replace;          // text the prompt takes on its next callback (history, completion)
    private static string _completionHint = "";
    private static int _replPending;
    private static ImGuiInputTextCallback? _promptCallback;

    /// <summary>The prompt lines so far, with their replies (tests).</summary>
    internal static IReadOnlyList<ReplEntry> Transcript => _transcript;

    /// <summary>The prompt has the keyboard (injected keys then go to it, not to the game).</summary>
    internal static bool PromptFocused
    {
        get; private set;
    }

    private static bool ReplAvailable => EvalService.Available;

    /// <summary>Run a line as if typed at the prompt and Enter pressed.</summary>
    internal static void SubmitLine(string code)
    {
        if (string.IsNullOrWhiteSpace(code))
            return;
        if (_history.Count == 0 || _history[^1] != code)
            _history.Add(code);
        _histPos = -1;
        var e = new ReplEntry { Code = code };
        _transcript.Add(e);
        if (_transcript.Count > 500)
            _transcript.RemoveAt(0);
        Interlocked.Increment(ref _replPending);
        EvalService.Submit(code, new Dictionary<string, string> { ["depth"] = "3", ["items"] = "40" }, json => _replies.Enqueue((e, json)));
        _level = 4;
        _replScrollToEnd = true;
    }

    private static void DrainReplies()
    {
        while (_replies.TryDequeue(out var r))
        {
            Interlocked.Decrement(ref _replPending);
            r.Entry.Reply = r.Json;
            Render(r.Entry);
            _replScrollToEnd = true;
        }
        while (_completions.TryDequeue(out var c))
            ApplyCompletion(c);
    }

    /// <summary>A reply as display lines: the value (indented JSON, at most 40 lines), or the error with its diagnostics / stack.</summary>
    private static void Render(ReplEntry e)
    {
        e.Lines.Clear();
        JsonObject? j = null;
        try
        {
            j = JsonNode.Parse(e.Reply!) as JsonObject;
        }
        catch { }
        if (j == null)
        {
            e.Lines.Add((e.Reply ?? "", CErr));
            return;
        }
        e.Ok = j["ok"]?.GetValue<bool>() == true;
        e.Ms = j["ms"]?["total"]?.GetValue<double>() ?? 0;
        if (j["log"] is JsonArray log)
        foreach (var l in log)
            e.Lines.Add(("  " + l, CDim));
        if (e.Ok)
        {
            if (j.TryGetPropertyValue("value", out var v))
            {
                string text = v is JsonValue jv && jv.TryGetValue<string>(out var s) && j["type"]?.GetValue<string>() == "string"
                    ? s : v?.ToJsonString(Pretty) ?? "null";
                var lines = text.Split('\n');
                for (int i = 0; i < lines.Length && i < 40; i++)
                    e.Lines.Add((lines[i].TrimEnd('\r'), CText));
                if (lines.Length > 40)
                    e.Lines.Add(($"… {lines.Length - 40} more lines", CDim));
                if (j["type"]?.GetValue<string>() is { } ty)
                    e.Lines.Add(($"{ty} · {e.Ms:0.#} ms", CDim));
            }
            else
                e.Lines.Add(($"✓ {e.Ms:0.#} ms" + (j["frames"]?.GetValue<int>() is > 0 and var f ? $" · {f} frames" : ""), CDim));
            return;
        }
        e.Lines.Add((j["message"]?.GetValue<string>() ?? j["error"]?.GetValue<string>() ?? "error", CErr));
        if (j["hint"]?.GetValue<string>() is { } hint)
            e.Lines.Add(("hint: " + hint, CWarn));
        if (j["diagnostics"] is JsonArray diags && diags.Count > 1)
            foreach (var d in diags.Skip(1).Take(8))
                e.Lines.Add(("  " + d?["text"]?.GetValue<string>(), CErr));
        if (j["exception"]?["stack"] is JsonArray st)
        foreach (var f in st.Take(10))
            e.Lines.Add(("  " + f, CDim));
    }

    private static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    // ── the prompt ──
    private static float PromptHeight => ReplAvailable ? MathF.Round(ImGui.GetFrameHeight() + 10 + (_completionHint.Length > 0 ? ImGui.GetTextLineHeight() + 4 : 0)) : 0;

    private static unsafe void Prompt(Vector2 pos, float width, ref bool textFocus)
    {
        DrainReplies();
        var dl = ImGui.GetWindowDrawList();
        float h = PromptHeight;
        dl.AddRectFilled(pos, pos + new Vector2(width, h), U(CBar));
        dl.AddLine(pos, pos + new Vector2(width, 0), U(new Vector4(0, 0, 0, 0.6f)));
        float fh = ImGui.GetFrameHeight();
        if (_completionHint.Length > 0)
        {
            ImGui.SetCursorScreenPos(pos + new Vector2(30, 3));
            PushFont(mono: true);
            ImGui.PushStyleColor(ImGuiCol.Text, CDim);
            ImGui.TextUnformatted(_completionHint);
            ImGui.PopStyleColor();
            ImGui.PopFont();
        }
        float y = pos.Y + h - fh - 5;
        ImGui.SetCursorScreenPos(new Vector2(pos.X + 10, y));
        PushFont(mono: true);
        ImGui.AlignTextToFramePadding();
        ImGui.PushStyleColor(ImGuiCol.Text, _replPending > 0 ? CWarn : CAccent);
        ImGui.TextUnformatted(_replPending > 0 ? (NiceGlyphs ? "…" : "~") : NiceGlyphs ? "›" : ">");
        ImGui.PopStyleColor();
        ImGui.PopFont();
        ImGui.SetCursorScreenPos(new Vector2(pos.X + 26, y));
        ImGui.SetNextItemWidth(width - 36);
        if (_focusPrompt)
        {
            ImGui.SetKeyboardFocusHere();
            _focusPrompt = false;
        }
        _promptCallback ??= PromptCallback;
        var flags = ImGuiInputTextFlags.EnterReturnsTrue | ImGuiInputTextFlags.CallbackHistory | ImGuiInputTextFlags.CallbackCompletion | ImGuiInputTextFlags.CallbackAlways;
        PushFont(mono: true);
        bool enter;
        try
        {
            enter = ImGui.InputTextWithHint("##cs", "C# — Enter runs it in the game · ↑↓ history · Tab completes · dbg.help()", ref _cs, 8192, flags, _promptCallback);
        }
        finally { ImGui.PopFont(); }
        bool active = ImGui.IsItemActive();
        PromptFocused = active;
        textFocus |= active;
        if (enter)
        {
            var code = _cs;
            _cs = "";
            _completionHint = "";
            SubmitLine(code);
            _focusPrompt = true;   // keep typing
        }
    }

    private static unsafe int PromptCallback(ImGuiInputTextCallbackData* raw)
    {
        var d = new ImGuiInputTextCallbackDataPtr(raw);
        switch (d.EventFlag)
        {
            case ImGuiInputTextFlags.CallbackHistory:
                if (_history.Count == 0)
                    break;
                if (d.EventKey == ImGuiKey.UpArrow)
                    _histPos = _histPos < 0 ? _history.Count - 1 : Math.Max(0, _histPos - 1);
                else if (d.EventKey == ImGuiKey.DownArrow)
                    _histPos = _histPos < 0 ? -1 : _histPos + 1 >= _history.Count ? -1 : _histPos + 1;
                Replace(d, _histPos < 0 ? "" : _history[_histPos]);
                break;
            case ImGuiInputTextFlags.CallbackCompletion:
                {
                    var text = BufText(d);
                    int cursor = System.Text.Encoding.UTF8.GetCharCount(new ReadOnlySpan<byte>((void*)d.Buf, d.CursorPos));
                    _completionHint = "…";
                    string before = text;
                    EvalService.Submit(text, new Dictionary<string, string> { ["kind"] = "complete", ["pos"] = cursor.ToString() }, json => _completions.Enqueue(before + "\u0001" + cursor + "\u0001" + json));
                    break;
                }
            case ImGuiInputTextFlags.CallbackAlways:
                if (_replace != null)
                {
                    Replace(d, _replace);
                    _replace = null;
                }
                break;
        }
        return 0;
    }

    private static unsafe string BufText(ImGuiInputTextCallbackDataPtr d) => System.Text.Encoding.UTF8.GetString(new ReadOnlySpan<byte>((void*)d.Buf, d.BufTextLen));

    private static void Replace(ImGuiInputTextCallbackDataPtr d, string text)
    {
        d.DeleteChars(0, d.BufTextLen);
        d.InsertChars(0, text);
    }

    /// <summary>A completion reply: one candidate (or a longer common prefix) is typed in; the candidates show above the prompt.</summary>
    private static void ApplyCompletion(string packed)
    {
        var parts = packed.Split('\u0001', 3);
        if (parts.Length < 3)
            return;
        string text = parts[0];
        int cursor = int.Parse(parts[1]);
        JsonObject? j = null;
        try
        {
            j = JsonNode.Parse(parts[2]) as JsonObject;
        }
        catch { }
        if (j?["ok"]?.GetValue<bool>() != true || j["items"] is not JsonArray items)
        {
            _completionHint = "";
            return;
        }
        if (_cs != text)
        {
            _completionHint = "";
            return;
        }   // typed on meanwhile
        var labels = items.Select(i => i?["label"]?.GetValue<string>() ?? "").Where(l => l.Length > 0).ToList();
        int start = j["replaceStart"]?.GetValue<int>() ?? cursor;
        string prefix = text[Math.Clamp(start, 0, text.Length)..Math.Clamp(cursor, 0, text.Length)];
        string? insert = labels.Count == 1 ? labels[0] : CommonPrefix(labels.Where(l => l.StartsWith(prefix, StringComparison.Ordinal)).ToList());
        if (insert != null && insert.Length > prefix.Length)
        {
            _replace = text[..start] + insert + text[cursor..];
            _cs = _replace;
        }
        _completionHint = labels.Count == 0 ? "no completions"
            : labels.Count == 1 ? (items[0]?["detail"]?.GetValue<string>() ?? labels[0])
            : string.Join("  ", labels.Take(14)) + (labels.Count > 14 ? $"  … +{labels.Count - 14}" : "");
    }

    private static string? CommonPrefix(List<string> xs)
    {
        if (xs.Count == 0)
            return null;
        var p = xs[0];
        foreach (var x in xs.Skip(1))
        {
            int n = 0;
            while (n < p.Length && n < x.Length && p[n] == x[n])
                n++;
            p = p[..n];
        }
        return p;
    }

    // ── the transcript (the "C#" tab) ──
    private static void ReplRows(float w)
    {
        float lh = ImGui.GetTextLineHeight();
        if (_transcript.Count == 0)
        {
            var msg = "C# in the running game: type below, Enter runs it. dbg.help() lists what the game exposed.";
            var avail = ImGui.GetContentRegionAvail();
            var ts = ImGui.CalcTextSize(msg);
            ImGui.SetCursorPos(new Vector2(MathF.Max(8, (avail.X - ts.X) / 2), MathF.Max(8, avail.Y * 0.35f)));
            ImGui.PushStyleColor(ImGuiCol.Text, CDim);
            ImGui.TextUnformatted(msg);
            ImGui.PopStyleColor();
            return;
        }
        var dl = ImGui.GetWindowDrawList();
        foreach (var e in _transcript)
        {
            var p = ImGui.GetCursorScreenPos();
            int lines = e.Code.Split('\n').Length + (e.Reply == null ? 1 : e.Lines.Count);
            float hgt = lines * (lh + 2) + 8;
            if (e.Reply != null && !e.Ok)
                dl.AddRectFilled(p, p + new Vector2(w, hgt), U(new Vector4(0.45f, 0.10f, 0.10f, 0.20f)));
            dl.AddLine(p + new Vector2(0, hgt - 0.5f), p + new Vector2(w, hgt - 0.5f), U(new Vector4(1, 1, 1, 0.06f)));
            float y = p.Y + 4;
            foreach (var cl in e.Code.Split('\n'))
            {
                dl.AddText(new Vector2(p.X + 10, y), U(CAccent), "›");
                dl.AddText(new Vector2(p.X + 26, y), U(CText), cl);
                y += lh + 2;
            }
            if (e.Reply == null)
            {
                dl.AddText(new Vector2(p.X + 26, y), U(CDim), "running…");
            }
            else
            foreach (var (t, c) in e.Lines)
            {
                dl.AddText(new Vector2(p.X + 26, y), U(c), t);
                y += lh + 2;
            }
            ImGui.Dummy(new Vector2(w, hgt));
        }
        if (_replScrollToEnd)
        {
            ImGui.SetScrollHereY(1f);
            _replScrollToEnd = false;
        }
    }
}
