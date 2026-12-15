// [editor-save] /editor/buffer/*: the code editor over HTTP (docs/EDITOR.md "The code editor").
using System.Text.Json.Nodes;

namespace BdvEngine.Editor;

/// <summary>
/// The code editor driven over HTTP the way a user drives it: open a file in a tab, move the caret, type (auto-indent included),
/// press keys, select, complete, signature help, diagnostics, undo/redo, find/replace, comment, save (the game reloads), close
/// (a dirty tab refuses without <c>force=1</c>). Positions are 1-based like the compiler prints them.
/// </summary>
internal static class CodeEditorApi
{
    public static void Register() => EditorApiRoutes.Register("buffer", Handle,
        "tabs | open?file=&line=&col= | text?file= | caret?file=&line=&col=[&endLine=&endCol= (select)] | type?file=&text= (at the caret; \\n = Enter) | " +
        "key?file=&key=enter|backspace|delete|tab|shift+tab|left|right|up|down|home|end|escape|ctrl+z|ctrl+y|ctrl+d|ctrl+/|ctrl+space|... | " +
        "edit?file=&line=&col=&endLine=&endCol=&text= | replace?file=&find=&with=&all=1&case=1&word=1&regex=1 | find?file=&q= | " +
        "complete?file=[&line=&col=]&accept=label | signature?file=[&line=&col=] | diagnostics?file= | problems | hover?file=&line=&col= | def?file=&line=&col= | " +
        "undo?file= | redo?file= | comment?file=&line=&endLine= | save?file= | saveall | reload?file= | close?file=&force=1 | dock?with=viewport|inspector|console");

    private static string? Q(IDictionary<string, string> q, string k) => EditorApiRoutes.Q(q, k);
    private static int? I(IDictionary<string, string> q, string k) => EditorApiRoutes.I(q, k);

    private static CodeBuffer Buf(EditorShell s, IDictionary<string, string> q, bool open = true)
    {
        var p = s.Source;
        var f = Q(q, "file");
        if (f == null)
            return p.Active ?? throw new ArgumentException("file= is required (no tab is open)");
        var full = s.ResolveSource(f) ?? (Path.IsPathRooted(f) ? f : Path.Combine(s.ProjectRoot, f));
        var b = p.Find(full);
        if (b == null && open)
        {
            p.Show(full, 0);
            b = p.Find(full);
        }
        return b ?? throw new ArgumentException($"can't open {f}");
    }

    private static JsonObject State(EditorShell s, CodeBuffer b) => new()
    {
        ["file"] = b.File,
        ["relative"] = CreationSites.Relative(b.File, s.ProjectRoot),
        ["dirty"] = b.Dirty,
        ["version"] = b.Version,
        ["lines"] = b.Lines.Count,
        ["caret"] = new JsonArray(b.Caret.Line + 1, b.Caret.Col + 1),
        ["anchor"] = new JsonArray(b.Anchor.Line + 1, b.Anchor.Col + 1),
        ["selection"] = b.HasSelection ? b.SelectedText : null,
        ["line"] = b.Lines[b.Caret.Line],
        ["active"] = ReferenceEquals(s.Source.Active, b),
        ["conflict"] = b.Conflict,
        ["readOnly"] = b.ReadOnly,
        ["canUndo"] = b.CanUndo,
        ["canRedo"] = b.CanRedo,
        ["errors"] = b.Diags.Count(d => d.Severity == "error"),
        ["warnings"] = b.Diags.Count(d => d.Severity == "warning"),
        ["diagsFresh"] = b.DiagsVersion == b.Version,
        ["completion"] = s.Source.View.CompletionOpen && ReferenceEquals(s.Source.Active, b) ? new JsonArray(s.Source.View.CompletionLabels.Take(40).Select(x => (JsonNode)x).ToArray()) : null,
        ["signature"] = ReferenceEquals(s.Source.Active, b) ? s.Source.View.SignatureShown?.DeepClone() : null,
    };

    private static JsonObject Handle(EditorShell s, string cmd, IDictionary<string, string> q)
    {
        var p = s.Source;
        switch (cmd)
        {
            case "" or "tabs":
                return new JsonObject
                {
                    ["tabs"] = new JsonArray(p.Buffers.Select(b => (JsonNode)State(s, b)).ToArray()),
                    ["active"] = p.Active?.File,
                    ["focused"] = p.EditorFocused,
                    ["closing"] = p.Closing?.File,
                    ["code"] = CodeNav.Status(s),
                };
            case "open":
                {
                    var f = Q(q, "file") ?? throw new ArgumentException("file= is required");
                    p.Show(s.ResolveSource(f) ?? (Path.IsPathRooted(f) ? f : Path.Combine(s.ProjectRoot, f)), I(q, "line") ?? 1, I(q, "col") ?? 1);
                    return State(s, Buf(s, q));
                }
            case "text":
                {
                    var b = Buf(s, q);
                    var j = State(s, b);
                    j["text"] = b.Text;
                    return j;
                }
            case "caret":
                {
                    var b = Buf(s, q);
                    if (I(q, "line") is int l)
                        b.MoveTo(new TextPos(l - 1, (I(q, "col") ?? 1) - 1), false);
                    if (I(q, "endLine") is int el)
                        b.MoveTo(new TextPos(el - 1, (I(q, "endCol") ?? 1) - 1), true);
                    return State(s, b);
                }
            case "type":
                {
                    var b = Buf(s, q);
                    if (I(q, "line") is int l)
                        b.MoveTo(new TextPos(l - 1, (I(q, "col") ?? 1) - 1), false);
                    var text = (Q(q, "text") ?? "").Replace("\r\n", "\n");
                    foreach (var ch in text)
                    {
                        if (ch == '\n')
                            b.NewLine();
                        else
                        {
                            b.Type(ch.ToString());
                            p.View.AfterEdit(b, ch);
                        }
                    }
                    if (Q(q, "settle") is not ("0" or "false"))
                        p.View.SettleCompletion(b);
                    return State(s, b);
                }
            case "key":
                {
                    var b = Buf(s, q);
                    var key = (Q(q, "key") ?? "").ToLowerInvariant();
                    switch (key)
                    {
                        case "enter":
                            b.NewLine();
                            break;
                        case "backspace":
                            b.Backspace();
                            break;
                        case "delete":
                            b.Delete();
                            break;
                        case "tab":
                            b.Indent(false);
                            break;
                        case "shift+tab":
                            b.Indent(true);
                            break;
                        case "left":
                            b.MoveTo(b.Left(b.Caret), false);
                            break;
                        case "right":
                            b.MoveTo(b.Right(b.Caret), false);
                            break;
                        case "up":
                            b.MoveTo(b.Vertical(b.Caret, -1), false);
                            break;
                        case "down":
                            b.MoveTo(b.Vertical(b.Caret, 1), false);
                            break;
                        case "home":
                            b.MoveTo(b.Home(b.Caret), false);
                            break;
                        case "end":
                            b.MoveTo(b.End(b.Caret), false);
                            break;
                        case "escape":
                            p.View.ClosePopups();
                            break;
                        case "ctrl+z":
                            b.Undo();
                            break;
                        case "ctrl+y" or "ctrl+shift+z":
                            b.Redo();
                            break;
                        case "ctrl+d":
                            b.DuplicateLines();
                            break;
                        case "ctrl+/":
                            b.ToggleComment();
                            break;
                        case "ctrl+a":
                            b.SelectAll();
                            break;
                        case "alt+up":
                            b.MoveLines(-1);
                            break;
                        case "alt+down":
                            b.MoveLines(1);
                            break;
                        case "ctrl+space":
                            p.View.RequestCompletion(b, true);
                            p.View.SettleCompletion(b);
                            break;
                        case "ctrl+shift+space":
                            p.View.RequestSignature(b);
                            p.View.SettleCompletion(b);
                            break;
                        case "ctrl+s":
                            p.SaveBuffer(b);
                            break;
                        case "ctrl+w":
                            p.CloseTab(b);
                            break;
                        default:
                            throw new ArgumentException($"unknown key '{key}'");
                    }
                    return State(s, b);
                }
            case "edit":
                {
                    var b = Buf(s, q);
                    var a = new TextPos((I(q, "line") ?? 1) - 1, (I(q, "col") ?? 1) - 1);
                    var e = new TextPos((I(q, "endLine") ?? (a.Line + 1)) - 1, (I(q, "endCol") ?? (a.Col + 1)) - 1);
                    b.Replace(a, e, (Q(q, "text") ?? "").Replace("\r\n", "\n"), "edit");
                    return State(s, b);
                }
            case "replace":
                {
                    var b = Buf(s, q);
                    var o = new CodeBuffer.FindOptions(Q(q, "find") ?? throw new ArgumentException("find= is required"), Q(q, "case") is "1" or "true", Q(q, "word") is "1" or "true", Q(q, "regex") is "1" or "true");
                    int n;
                    if (Q(q, "all") is "1" or "true")
                        n = b.ReplaceAll(o, Q(q, "with") ?? "");
                    else
                    {
                        b.MoveTo(new TextPos(0, 0), false);
                        n = b.FindNext(o) ? 1 : 0;
                        if (n > 0)
                            b.Replace(b.Selection.Start, b.Selection.End, Q(q, "with") ?? "", "replace");
                    }
                    var j = State(s, b);
                    j["replaced"] = n;
                    return j;
                }
            case "find":
                {
                    var b = Buf(s, q);
                    var o = new CodeBuffer.FindOptions(Q(q, "q") ?? "", Q(q, "case") is "1" or "true", Q(q, "word") is "1" or "true", Q(q, "regex") is "1" or "true");
                    bool found = b.FindNext(o, Q(q, "back") is "1" or "true");
                    var j = State(s, b);
                    j["found"] = found;
                    j["count"] = b.CountMatches(o);
                    return j;
                }
            case "complete":
                {
                    var b = Buf(s, q);
                    if (I(q, "line") is int l)
                        b.MoveTo(new TextPos(l - 1, (I(q, "col") ?? 1) - 1), false);
                    if (Q(q, "accept") is { } label)
                    {
                        if (!p.View.CompletionOpen)
                        {
                            p.View.RequestCompletion(b, true);
                            p.View.SettleCompletion(b);
                        }
                        if (!p.View.AcceptLabel(b, label))
                            throw new ArgumentException($"'{label}' is not offered here");
                        return State(s, b);
                    }
                    var r = p.Intel.Complete(b, b.Caret).GetAwaiter().GetResult();
                    r["caret"] = new JsonArray(b.Caret.Line + 1, b.Caret.Col + 1);
                    return r;
                }
            case "signature":
                {
                    var b = Buf(s, q);
                    if (I(q, "line") is int l)
                        b.MoveTo(new TextPos(l - 1, (I(q, "col") ?? 1) - 1), false);
                    return p.Intel.Signature(b, b.Caret).GetAwaiter().GetResult();
                }
            case "diagnostics":
                {
                    var b = Buf(s, q);
                    if (!CodeIntel.Supports(b))
                        return new JsonObject { ["diagnostics"] = new JsonArray(), ["supported"] = false };
                    var r = p.Intel.DiagnosticsNow(b);
                    r["version"] = b.Version;
                    return r;
                }
            case "problems":
                return new JsonObject
                {
                    ["files"] = new JsonArray(p.Buffers.Select(b => (JsonNode)new JsonObject
                    {
                        ["file"] = b.File,
                        ["fresh"] = b.DiagsVersion == b.Version,
                        ["diagnostics"] = new JsonArray(b.Diags.Select(d => (JsonNode)new JsonObject { ["line"] = d.Line, ["col"] = d.Col, ["severity"] = d.Severity, ["id"] = d.Id, ["message"] = d.Message }).ToArray()),
                    }).ToArray()),
                    ["build"] = s.Host?.BuildInfo()?["errors"]?.DeepClone(),
                };
            case "hover":
                {
                    var b = Buf(s, q);
                    var pos = new TextPos((I(q, "line") ?? 1) - 1, (I(q, "col") ?? 1) - 1);
                    var (ws, we) = b.WordAt(pos);
                    if (ws == we)
                        return new JsonObject { ["found"] = false };
                    return CodeNav.Call(s, p.Intel.Request("hover", b, new TextPos(pos.Line, ws)));
                }
            case "def":
                {
                    var b = Buf(s, q);
                    var pos = new TextPos((I(q, "line") ?? 1) - 1, (I(q, "col") ?? 1) - 1);
                    var (ws, we) = b.WordAt(pos);
                    if (ws == we)
                        throw new ArgumentException("no name there");
                    var r = CodeNav.Call(s, p.Intel.Request("def", b, new TextPos(pos.Line, ws)));
                    if (r["definitions"] is JsonArray { Count: > 0 } defs && defs[0]?["file"] is { } f && Q(q, "show") is not ("0" or "false"))
                        p.Show(f.ToString(), defs[0]!["line"]!.GetValue<int>(), defs[0]!["col"]?.GetValue<int>() ?? 1);
                    return r;
                }
            case "undo":
                {
                    var b = Buf(s, q);
                    b.Undo();
                    return State(s, b);
                }
            case "redo":
                {
                    var b = Buf(s, q);
                    b.Redo();
                    return State(s, b);
                }
            case "comment":
                {
                    var b = Buf(s, q);
                    if (I(q, "line") is int l)
                    {
                        b.MoveTo(new TextPos(l - 1, 0), false);
                        if (I(q, "endLine") is int el)
                            b.MoveTo(new TextPos(el - 1, b.Lines[Math.Min(b.Lines.Count, el) - 1].Length), true);
                    }
                    b.ToggleComment();
                    return State(s, b);
                }
            case "save":
                {
                    var b = Buf(s, q, open: false);
                    bool ok = p.SaveBuffer(b);
                    var j = State(s, b);
                    j["saved"] = ok;
                    return j;
                }
            case "saveall":
                return new JsonObject { ["saved"] = p.SaveAll() };
            case "dock":
                p.DockWith(Q(q, "with") switch
                {
                    "inspector" => DockLayout.Inspector,
                    "console" => DockLayout.Console,
                    _ => DockLayout.Viewport
                });
                return new JsonObject { ["docking"] = true };
            case "reload":
                {
                    var b = Buf(s, q, open: false);
                    b.ReloadFromDisk();
                    p.Intel.DropOverlay(b);
                    return State(s, b);
                }
            case "close":
                {
                    var b = Buf(s, q, open: false);
                    bool force = Q(q, "force") is "1" or "true";
                    if (b.Dirty && !force)
                    {
                        p.CloseTab(b);
                        return new JsonObject { ["closed"] = false, ["asking"] = true, ["error"] = $"{Path.GetFileName(b.File)} has unsaved edits: the editor asks (Save / Don't save / Cancel); force=1 discards them", ["ok"] = false };
                    }
                    return new JsonObject { ["closed"] = p.CloseTab(b, force: true) };
                }
        }
        throw new ArgumentException($"unknown buffer command '{cmd}'");
    }
}
