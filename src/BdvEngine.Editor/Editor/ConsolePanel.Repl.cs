using System.Collections.Concurrent;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using BdvEngine.Dev;
using ImGuiNET;

namespace BdvEngine.Editor;

// [console] The editor Console's C# prompt (docs/native/console.md): C# in the running game, the same REPL session as
// POST /eval and tools/bdv eval (the F12 overlay console's prompt is not drawn under the editor). Enter runs it, ↑ / ↓ walk
// the history; the code and its reply land in the Console's stream (value as indented JSON, errors with their diagnostics).
internal sealed partial class ConsolePanel
{
    private string _cs = "";
    private readonly List<string> _csHistory = new();
    private int _csHistPos = -1;
    private string? _csReplace;
    private bool _csFocus;
    private int _csPending;
    private readonly ConcurrentQueue<string> _csReplies = new();
    private ImGuiInputTextCallback? _csCallback;

    private static bool ReplAvailable => EvalService.Available;
    private static float PromptHeight => ReplAvailable ? MathF.Round(ImGui.GetFrameHeightWithSpacing() + 2) : 0;

    private static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>Run a line as if typed at the prompt (tests, the HTTP API).</summary>
    internal void SubmitCSharp(string code)
    {
        if (string.IsNullOrWhiteSpace(code))
            return;
        if (_csHistory.Count == 0 || _csHistory[^1] != code)
            _csHistory.Add(code);
        _csHistPos = -1;
        foreach (var line in code.Split('\n'))
            Add(new Entry("› " + line, 3, null, 0, 0, EditorTheme.Accent));
        Interlocked.Increment(ref _csPending);
        EvalService.Submit(code, new Dictionary<string, string> { ["depth"] = "3", ["items"] = "40" }, json => _csReplies.Enqueue(json));
        _scrollToEnd = true;
    }

    private void DrainCSharp()
    {
        while (_csReplies.TryDequeue(out var json))
        {
            Interlocked.Decrement(ref _csPending);
            JsonObject? j = null;
            try
            {
                j = JsonNode.Parse(json) as JsonObject;
            }
            catch { }
            if (j == null)
            {
                Add(new Entry("  " + json, 2, null, 0, 0));
                continue;
            }
            if (j["log"] is JsonArray log)
            foreach (var l in log)
                Add(new Entry("  " + l, 0, null, 0, 0));
            if (j["ok"]?.GetValue<bool>() == true)
            {
                double ms = j["ms"]?["total"]?.GetValue<double>() ?? 0;
                if (j.TryGetPropertyValue("value", out var v))
                {
                    string text = v is JsonValue jv && jv.TryGetValue<string>(out var s) && j["type"]?.GetValue<string>() == "string" ? s : v?.ToJsonString(Pretty) ?? "null";
                    var lines = text.Split('\n');
                    for (int i = 0; i < lines.Length && i < 60; i++)
                        Add(new Entry("  " + lines[i].TrimEnd('\r'), 0, null, 0, 0, EditorTheme.Text));
                    if (lines.Length > 60)
                        Add(new Entry($"  … {lines.Length - 60} more lines", 0, null, 0, 0, EditorTheme.TextDim));
                    Add(new Entry($"  {j["type"]} · {ms:0.#} ms", 0, null, 0, 0, EditorTheme.TextDim));
                }
                else
                    Add(new Entry($"  ✓ {ms:0.#} ms", 0, null, 0, 0, EditorTheme.TextDim));
                continue;
            }
            Add(new Entry("  " + (j["message"]?.GetValue<string>() ?? j["error"]?.GetValue<string>() ?? "error"), 2, null, 0, 0));
            if (j["hint"]?.GetValue<string>() is { } hint)
                Add(new Entry("  hint: " + hint, 1, null, 0, 0));
            if (j["diagnostics"] is JsonArray diags && diags.Count > 1)
                foreach (var d in diags.Skip(1).Take(8))
                    Add(new Entry("  " + d?["text"]?.GetValue<string>(), 2, null, 0, 0));
            if (j["exception"]?["stack"] is JsonArray st)
            foreach (var f in st.Take(10))
                Add(Parse("    " + f) with
                {
                    Level = 2
                });
        }
    }

    private unsafe void DrawPrompt()
    {
        DrainCSharp();
        if (!ReplAvailable)
            return;
        ImGui.PushFont(EditorTheme.Or(EditorTheme.MonoFont));
        EditorTheme.Colored(_csPending > 0 ? EditorTheme.Warn : EditorTheme.Accent, _csPending > 0 ? "…" : "›");
        ImGui.SameLine();
        ImGui.SetNextItemWidth(MathF.Max(80, ImGui.GetContentRegionAvail().X));
        if (_csFocus)
        {
            ImGui.SetKeyboardFocusHere();
            _csFocus = false;
        }
        _csCallback ??= PromptCallback;
        bool enter = ImGui.InputTextWithHint("##console_cs", "C# in the running game — Enter runs it · ↑↓ history · dbg.help()", ref _cs, 8192,
            ImGuiInputTextFlags.EnterReturnsTrue | ImGuiInputTextFlags.CallbackHistory | ImGuiInputTextFlags.CallbackAlways, _csCallback);
        ImGui.PopFont();
        if (enter)
        {
            var code = _cs;
            _cs = "";
            SubmitCSharp(code);
            _csFocus = true;
        }
    }

    private unsafe int PromptCallback(ImGuiInputTextCallbackData* raw)
    {
        var d = new ImGuiInputTextCallbackDataPtr(raw);
        if (d.EventFlag == ImGuiInputTextFlags.CallbackHistory && _csHistory.Count > 0)
        {
            if (d.EventKey == ImGuiKey.UpArrow)
                _csHistPos = _csHistPos < 0 ? _csHistory.Count - 1 : Math.Max(0, _csHistPos - 1);
            else if (d.EventKey == ImGuiKey.DownArrow)
                _csHistPos = _csHistPos < 0 ? -1 : _csHistPos + 1 >= _csHistory.Count ? -1 : _csHistPos + 1;
            _csReplace = _csHistPos < 0 ? "" : _csHistory[_csHistPos];
        }
        if (_csReplace != null)
        {
            d.DeleteChars(0, d.BufTextLen);
            d.InsertChars(0, _csReplace);
            _csReplace = null;
        }
        return 0;
    }
}
