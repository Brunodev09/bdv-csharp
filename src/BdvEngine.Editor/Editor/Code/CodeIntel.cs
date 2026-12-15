// [editor-save] The code editor's link to the Roslyn service: live diagnostics, completion, signature help.
using System.Text.Json.Nodes;

namespace BdvEngine.Editor;

/// <summary>
/// Async C# intelligence for the open buffers. The service holds each dirty buffer as an overlay (its compilation sees the
/// unsaved text); diagnostics are re-checked 350 ms after the last change, on a worker thread, and land on the buffer tagged
/// with the version they were made for. Only the open file is bound, so it stays fast on large projects (MALLEUS: 678 files).
/// </summary>
internal sealed class CodeIntel
{
    private readonly EditorShell _s;
    private readonly Dictionary<CodeBuffer, (int Version, double At)> _changed = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<CodeBuffer, (int Version, Task<JsonObject> Task)> _diag = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string, int> _overlayVersion = new(StringComparer.Ordinal);
    private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
    public const double Debounce = 0.35;

    public CodeIntel(EditorShell s) => _s = s;

    public static bool Supports(CodeBuffer b) => b.Language == "cs";

    /// <summary>Every frame: start the diagnostics of buffers that changed (debounced) and collect finished ones.</summary>
    public void Tick(IReadOnlyList<CodeBuffer> open)
    {
        double now = _clock.Elapsed.TotalSeconds;
        foreach (var b in open)
        {
            if (!Supports(b))
                continue;
            if (b.DiagsVersion == b.Version || _diag.TryGetValue(b, out var running) && running.Version == b.Version)
                continue;
            if (!_changed.TryGetValue(b, out var c) || c.Version != b.Version)
            {
                _changed[b] = (b.Version, now);
                continue;
            }
            if (now - c.At < (b.DiagsVersion < 0 ? 0 : Debounce))
                continue;
            if (_diag.TryGetValue(b, out var r) && !r.Task.IsCompleted)
                continue;   // one at a time per buffer
            CodeNav.Warm(_s);
            _diag[b] = (b.Version, CodeNav.Async(_s, Request("diagnostics", b)));
        }
        foreach (var (b, (v, t)) in _diag.ToList())
        {
            if (!t.IsCompleted)
                continue;
            _diag.Remove(b);
            var res = t.Result;
            if (res["ok"]?.GetValue<bool>() != true)
            {
                if (b.DiagsVersion < 0)
                    b.DiagsVersion = v;
                continue;
            }
            b.Diags = (res["diagnostics"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().Select(d => new CodeDiag(
                d["line"]!.GetValue<int>(), d["col"]!.GetValue<int>(), d["endLine"]!.GetValue<int>(), d["endCol"]!.GetValue<int>(),
                d["severity"]!.ToString(), d["id"]!.ToString(), d["message"]!.ToString())).ToList();
            b.DiagsVersion = v;
        }
        foreach (var b in _changed.Keys.Where(k => !open.Contains(k)).ToList())
            _changed.Remove(b);
    }

    /// <summary>A request about <paramref name="b"/>, carrying its text when it differs from the file (the service's overlay).</summary>
    public JsonObject Request(string cmd, CodeBuffer b, TextPos? at = null)
    {
        var o = new JsonObject { ["cmd"] = cmd, ["file"] = b.File };
        if (b.Dirty || _overlayVersion.ContainsKey(b.File))
        {
            if (b.Dirty)
            {
                o["text"] = b.Text;
                _overlayVersion[b.File] = b.Version;
            }
            else
            {
                o["text"] = b.Text;
                _overlayVersion.Remove(b.File);
            }
        }
        if (at is { } p)
        {
            o["line"] = p.Line + 1;
            o["col"] = p.Col + 1;
        }
        return o;
    }

    /// <summary>The buffer was saved, reverted or closed: the service goes back to the file on disk.</summary>
    public void DropOverlay(CodeBuffer b)
    {
        if (!Supports(b))
            return;
        _overlayVersion.Remove(b.File);
        if (RoslynBridge.Ready)
            _ = CodeNav.Async(_s, new JsonObject { ["cmd"] = "close", ["file"] = b.File });
        b.DiagsVersion = -1;   // re-check against the saved file
    }

    /// <summary>Wait for fresh diagnostics now (HTTP API).</summary>
    public JsonObject DiagnosticsNow(CodeBuffer b)
    {
        var res = CodeNav.Call(_s, Request("diagnostics", b));
        if (res["ok"]?.GetValue<bool>() == true)
        {
            b.Diags = (res["diagnostics"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().Select(d => new CodeDiag(
                d["line"]!.GetValue<int>(), d["col"]!.GetValue<int>(), d["endLine"]!.GetValue<int>(), d["endCol"]!.GetValue<int>(),
                d["severity"]!.ToString(), d["id"]!.ToString(), d["message"]!.ToString())).ToList();
            b.DiagsVersion = b.Version;
        }
        return res;
    }

    public Task<JsonObject> Complete(CodeBuffer b, TextPos at)
    {
        CodeNav.Warm(_s);
        return CodeNav.Async(_s, Request("complete", b, at));
    }
    public Task<JsonObject> Signature(CodeBuffer b, TextPos at)
    {
        CodeNav.Warm(_s);
        return CodeNav.Async(_s, Request("signature", b, at));
    }
}
