// [editor-save] The code editor's text model: docs/EDITOR.md "The code editor".
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace BdvEngine.Editor;

/// <summary>A position in a buffer: 0-based line and character index in that line.</summary>
internal readonly record struct TextPos(int Line, int Col) : IComparable<TextPos>
{
    public int CompareTo(TextPos o) => Line != o.Line ? Line.CompareTo(o.Line) : Col.CompareTo(o.Col);
    public static bool operator <(TextPos a, TextPos b) => a.CompareTo(b) < 0;
    public static bool operator >(TextPos a, TextPos b) => a.CompareTo(b) > 0;
    public static bool operator <=(TextPos a, TextPos b) => a.CompareTo(b) <= 0;
    public static bool operator >=(TextPos a, TextPos b) => a.CompareTo(b) >= 0;
    public static TextPos Min(TextPos a, TextPos b) => a <= b ? a : b;
    public static TextPos Max(TextPos a, TextPos b) => a >= b ? a : b;
}

/// <summary>A diagnostic of a buffer (1-based, like the compiler prints it).</summary>
internal sealed record CodeDiag(int Line, int Col, int EndLine, int EndCol, string Severity, string Id, string Message);

/// <summary>
/// One open file of the code editor: its lines, caret and selection, undo/redo (typing merges into one step), auto-indent,
/// comment toggling, find/replace, the colouring tokens, the diagnostics the Roslyn service found, and how it was stored on
/// disk (encoding BOM, line endings, final newline — a save writes it back the same way). A buffer knows when its file changed
/// on disk (<see cref="CheckDisk"/>). It survives a hot reload through <see cref="Stash"/> / <see cref="FromStash"/>
/// (unsaved text, caret, undo history).
/// </summary>
internal sealed class CodeBuffer
{
    public string File
    {
        get;
    }
    public string Language
    {
        get;
    }
    public List<string> Lines { get; private set; } = new() { "" };
    public TextPos Caret, Anchor;
    /// <summary>The column up/down movement aims for (visual columns, tabs = 4).</summary>
    public int GoalX = -1;
    public float ScrollY, ScrollX;
    public bool WantScrollToCaret;

    /// <summary>Bumped on every change (diagnostics and tokens are tagged with the version they were made for).</summary>
    public int Version
    {
        get; private set;
    }
    private int _savedUndoDepth;   // _undo.Count when the text equals the file; -1: no state of the history does
    /// <summary>Unsaved edits: the history moved since the save and the text differs from the file (an edit and its reverse
    /// leave it clean; compared once per version).</summary>
    public bool Dirty
    {
        get
        {
            if (_undo.Count == _savedUndoDepth)
                return false;
            if (_dirtyVersion != Version)
            {
                _dirtyVersion = Version;
                _dirty = FileText() != DiskText;
            }
            return _dirty;
        }
    }
    private int _dirtyVersion = -1;
    private bool _dirty;
    public bool ReadOnly
    {
        get; set;
    }

    // how the file was stored
    private string _newline = "\n";
    private bool _bom, _finalNewline = true;
    private DateTime _diskStamp;
    private long _diskLength;
    /// <summary>The text last read from or written to disk (external changes are compared against it).</summary>
    public string DiskText { get; private set; } = "";
    /// <summary>The file changed on disk while this buffer had unsaved edits (the panel asks what to do).</summary>
    public bool Conflict
    {
        get; set;
    }

    public List<CodeDiag> Diags { get; set; } = new();
    public int DiagsVersion { get; set; } = -1;
    public string IndentUnit { get; private set; } = "    ";

    private readonly List<Op> _undo = new(), _redo = new();
    private List<Tok>[]? _toks;
    private int _toksVersion = -1;

    public CodeBuffer(string file)
    {
        File = Path.GetFullPath(file);
        Language = LanguageOf(File);
    }

    public static string LanguageOf(string f)
    {
        var ext = Path.GetExtension(f).ToLowerInvariant();
        return ext switch
        {
            ".cs" or ".csx" => "cs",
            ".ts" or ".tsx" or ".js" or ".mjs" => "ts",
            ".json" => "json",
            ".md" or ".txt" => "md",
            ".css" => "css",
            ".glsl" or ".vert" or ".frag" or ".wgsl" => "glsl",
            ".html" or ".xml" or ".csproj" or ".props" or ".targets" => "xml",
            _ => "txt",
        };
    }

    // ═════════════════════════════════════════════════════════════════════
    //  disk
    // ═════════════════════════════════════════════════════════════════════

    public static CodeBuffer Load(string file)
    {
        var b = new CodeBuffer(file);
        b.ReadDisk();
        return b;
    }

    private void ReadDisk()
    {
        var bytes = System.IO.File.ReadAllBytes(File);
        _bom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
        var text = Encoding.UTF8.GetString(bytes, _bom ? 3 : 0, bytes.Length - (_bom ? 3 : 0));
        DiskText = text;
        var fi = new FileInfo(File);
        _diskStamp = fi.LastWriteTimeUtc;
        _diskLength = fi.Length;
        SetTextRaw(text);
        _savedUndoDepth = _undo.Count;
    }

    /// <summary>Replace the whole text without history (load / reload from disk).</summary>
    private void SetTextRaw(string text)
    {
        _newline = text.Contains("\r\n") ? "\r\n" : "\n";
        _finalNewline = text.Length == 0 || text.EndsWith('\n');
        var norm = text.Replace("\r\n", "\n").Replace('\r', '\n');
        if (_finalNewline && norm.EndsWith('\n'))
            norm = norm[..^1];
        Lines = norm.Split('\n').ToList();
        if (Lines.Count == 0)
            Lines.Add("");
        DetectIndent();
        Version++;
        Caret = Clamp(Caret);
        Anchor = Clamp(Anchor);
    }

    /// <summary>The text as it would be written (the file's line endings and final newline).</summary>
    public string FileText()
    {
        var s = string.Join(_newline, Lines);
        return _finalNewline ? s + _newline : s;
    }

    /// <summary>The text with "\n" line ends (what the code service and the API see).</summary>
    public string Text => string.Join('\n', Lines);

    public void Save()
    {
        if (ReadOnly)
            throw new InvalidOperationException($"{Path.GetFileName(File)} is read-only");
        var text = FileText();
        var bytes = Encoding.UTF8.GetBytes(text);
        if (_bom)
            bytes = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(bytes).ToArray();
        var dir = Path.GetDirectoryName(File);
        if (dir != null)
            Directory.CreateDirectory(dir);
        // write to a temp file and move it over: a hot reload never reads half a file
        var tmp = File + ".bdvsave~";
        System.IO.File.WriteAllBytes(tmp, bytes);
        System.IO.File.Move(tmp, File, overwrite: true);
        DiskText = text;
        var fi = new FileInfo(File);
        _diskStamp = fi.LastWriteTimeUtc;
        _diskLength = fi.Length;
        _savedUndoDepth = _undo.Count;
        Conflict = false;
    }

    /// <summary>Has the file changed on disk since we read or wrote it? A clean buffer reloads itself (keeping the caret);
    /// a dirty one is marked <see cref="Conflict"/>. Returns true when something changed.</summary>
    public bool CheckDisk()
    {
        FileInfo fi;
        try
        {
            fi = new FileInfo(File);
        }
        catch { return false; }
        if (!fi.Exists)
            return false;
        if (fi.LastWriteTimeUtc == _diskStamp && fi.Length == _diskLength)
            return false;
        string text;
        try
        {
            var bytes = System.IO.File.ReadAllBytes(File);
            bool bom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
            text = Encoding.UTF8.GetString(bytes, bom ? 3 : 0, bytes.Length - (bom ? 3 : 0));
        }
        catch { return false; }
        _diskStamp = fi.LastWriteTimeUtc;
        _diskLength = fi.Length;
        if (text == DiskText)
            return false;
        if (!Dirty)
        {
            ReloadFromDisk(text);
            return true;
        }
        if (text == FileText())
        {
            DiskText = text;
            _savedUndoDepth = _undo.Count;
            return true;
        }   // saved elsewhere with the same text
        Conflict = true;
        return true;
    }

    /// <summary>Take the file's text (an external change): one undoable step, so Ctrl+Z gets the old text back.</summary>
    public void ReloadFromDisk(string? text = null)
    {
        text ??= System.IO.File.ReadAllText(File);
        var caret = Caret;
        var norm = text.Replace("\r\n", "\n").Replace('\r', '\n');
        bool fin = norm.EndsWith('\n');
        if (fin)
            norm = norm[..^1];
        if (norm != Text)
            Replace(new TextPos(0, 0), EndPos, norm, "reload");
        _finalNewline = fin || norm.Length == 0;
        DiskText = text;
        _savedUndoDepth = _undo.Count;
        Conflict = false;
        Caret = Anchor = Clamp(caret);
    }

    public bool ExistsOnDisk => System.IO.File.Exists(File);

    // ═════════════════════════════════════════════════════════════════════
    //  positions
    // ═════════════════════════════════════════════════════════════════════

    public TextPos EndPos => new(Lines.Count - 1, Lines[^1].Length);
    public bool HasSelection => Caret != Anchor;
    public (TextPos Start, TextPos End) Selection => (TextPos.Min(Caret, Anchor), TextPos.Max(Caret, Anchor));

    public TextPos Clamp(TextPos p)
    {
        int l = Math.Clamp(p.Line, 0, Lines.Count - 1);
        return new TextPos(l, Math.Clamp(p.Col, 0, Lines[l].Length));
    }

    /// <summary>Text offset ("\n" line ends) of a position, and back.</summary>
    public int Offset(TextPos p)
    {
        p = Clamp(p);
        int o = 0;
        for (int i = 0; i < p.Line; i++)
            o += Lines[i].Length + 1;
        return o + p.Col;
    }

    public TextPos FromOffset(int offset)
    {
        for (int i = 0; i < Lines.Count; i++)
        {
            if (offset <= Lines[i].Length)
                return new TextPos(i, Math.Max(0, offset));
            offset -= Lines[i].Length + 1;
        }
        return EndPos;
    }

    public string GetRange(TextPos a, TextPos b)
    {
        a = Clamp(a);
        b = Clamp(b);
        if (a > b)
            (a, b) = (b, a);
        if (a.Line == b.Line)
            return Lines[a.Line][a.Col..b.Col];
        var sb = new StringBuilder(Lines[a.Line][a.Col..]);
        for (int i = a.Line + 1; i < b.Line; i++)
            sb.Append('\n').Append(Lines[i]);
        sb.Append('\n').Append(Lines[b.Line][..b.Col]);
        return sb.ToString();
    }

    public string SelectedText => HasSelection ? GetRange(Selection.Start, Selection.End) : "";

    /// <summary>Visual column of a character index (a tab is 4 columns, like the highlighter draws it).</summary>
    public static int VisualCol(string line, int col)
    {
        int v = 0;
        for (int i = 0; i < col && i < line.Length; i++)
            v += line[i] == '\t' ? 4 : 1;
        return v;
    }

    /// <summary>The character index at a visual column (inside a tab: the nearer side).</summary>
    public static int ColFromVisual(string line, int vcol)
    {
        int v = 0;
        for (int i = 0; i < line.Length; i++)
        {
            int w = line[i] == '\t' ? 4 : 1;
            if (vcol < v + w)
                return w > 1 && (vcol - v) * 2 >= w ? i + 1 : i;
            v += w;
        }
        return line.Length;
    }

    /// <summary>The character boundary nearest to a fractional visual column (mouse hit-testing).</summary>
    public static int ColFromX(string line, float vx)
    {
        float v = 0;
        for (int i = 0; i < line.Length; i++)
        {
            int w = line[i] == '\t' ? 4 : 1;
            if (vx < v + w * 0.5f)
                return i;
            v += w;
        }
        return line.Length;
    }

    public static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c == '_';

    /// <summary>The identifier around a position (start, end columns), or an empty range.</summary>
    public (int Start, int End) WordAt(TextPos p)
    {
        p = Clamp(p);
        var l = Lines[p.Line];
        int s = p.Col, e = p.Col;
        while (s > 0 && IsWordChar(l[s - 1]))
            s--;
        while (e < l.Length && IsWordChar(l[e]))
            e++;
        return (s, e);
    }

    // ═════════════════════════════════════════════════════════════════════
    //  editing (every change goes through Replace)
    // ═════════════════════════════════════════════════════════════════════

    private sealed class Op
    {
        public TextPos Start;
        public string Removed = "", Inserted = "";
        public TextPos CaretBefore, AnchorBefore, CaretAfter, AnchorAfter;
        public string Kind = "";
        public long Stamp;
    }

    /// <summary>Replace [<paramref name="a"/>, <paramref name="b"/>) with <paramref name="text"/> ("\n" line ends). Consecutive
    /// edits of the same kind ("type", "delete") within a second merge into one undo step. Returns the end of the inserted text.</summary>
    public TextPos Replace(TextPos a, TextPos b, string text, string kind = "edit")
    {
        if (ReadOnly)
            return Caret;
        a = Clamp(a);
        b = Clamp(b);
        if (a > b)
            (a, b) = (b, a);
        text = text.Replace("\r\n", "\n").Replace('\r', '\n');
        var removed = GetRange(a, b);
        if (removed.Length == 0 && text.Length == 0)
            return a;
        var op = new Op { Start = a, Removed = removed, Inserted = text, CaretBefore = Caret, AnchorBefore = Anchor, Kind = kind, Stamp = Environment.TickCount64 };
        var end = Apply(a, removed, text);
        op.CaretAfter = op.AnchorAfter = end;
        Caret = Anchor = end;
        if (_undo.Count > 0 && Merge(_undo[^1], op))
        {
        }
        else
        {
            if (_savedUndoDepth > _undo.Count)
                _savedUndoDepth = -1;   // the saved state was undone and is now overwritten
            _undo.Add(op);
            if (_undo.Count > 2000)
            {
                _undo.RemoveAt(0);
                if (_savedUndoDepth >= 0)
                    _savedUndoDepth--;
            }
        }
        _redo.Clear();
        GoalX = -1;
        WantScrollToCaret = true;
        return end;
    }

    private bool Merge(Op prev, Op op)
    {
        if (prev.Kind != op.Kind || op.Kind is not ("type" or "delete" or "backspace") || op.Stamp - prev.Stamp > 1000)
            return false;
        if (_undo.Count == _savedUndoDepth)
            return false;   // never merge across a save
        // typing on (also after the first character replaced a selection: typing over a selection is one step)
        if (op.Kind == "type" && op.Removed.Length == 0 && op.Start == Advance(prev.Start, prev.Inserted)
            && !(op.Inserted.Contains('\n')) && !(op.Inserted is " " && !prev.Inserted.EndsWith(' ')))
        {
            prev.Inserted += op.Inserted;
            prev.CaretAfter = op.CaretAfter;
            prev.AnchorAfter = op.AnchorAfter;
            prev.Stamp = op.Stamp;
            return true;
        }
        if (op.Kind == "backspace" && op.Inserted.Length == 0 && prev.Inserted.Length == 0 && Advance(op.Start, op.Removed) == prev.Start)
        {
            prev.Start = op.Start;
            prev.Removed = op.Removed + prev.Removed;
            prev.CaretAfter = op.CaretAfter;
            prev.AnchorAfter = op.AnchorAfter;
            prev.Stamp = op.Stamp;
            return true;
        }
        if (op.Kind == "delete" && op.Inserted.Length == 0 && prev.Inserted.Length == 0 && op.Start == prev.Start)
        {
            prev.Removed += op.Removed;
            prev.CaretAfter = op.CaretAfter;
            prev.AnchorAfter = op.AnchorAfter;
            prev.Stamp = op.Stamp;
            return true;
        }
        return false;
    }

    /// <summary>The position after <paramref name="text"/> inserted at <paramref name="p"/>.</summary>
    public static TextPos Advance(TextPos p, string text)
    {
        int nl = text.LastIndexOf('\n');
        if (nl < 0)
            return new TextPos(p.Line, p.Col + text.Length);
        return new TextPos(p.Line + text.Count(c => c == '\n'), text.Length - nl - 1);
    }

    private TextPos Apply(TextPos a, string removed, string inserted)
    {
        var b = Advance(a, removed);
        var head = Lines[a.Line][..a.Col];
        var tail = Lines[b.Line][b.Col..];
        var parts = (head + inserted + tail).Split('\n');
        Lines.RemoveRange(a.Line, b.Line - a.Line + 1);
        Lines.InsertRange(a.Line, parts);
        Version++;
        return Advance(a, inserted);
    }

    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;

    public bool Undo()
    {
        if (_undo.Count == 0)
            return false;
        var op = _undo[^1];
        _undo.RemoveAt(_undo.Count - 1);
        Apply(op.Start, op.Inserted, op.Removed);
        Caret = Clamp(op.CaretBefore);
        Anchor = Clamp(op.AnchorBefore);
        _redo.Add(op);
        WantScrollToCaret = true;
        GoalX = -1;
        return true;
    }

    public bool Redo()
    {
        if (_redo.Count == 0)
            return false;
        var op = _redo[^1];
        _redo.RemoveAt(_redo.Count - 1);
        Apply(op.Start, op.Removed, op.Inserted);
        Caret = Clamp(op.CaretAfter);
        Anchor = Clamp(op.AnchorAfter);
        _undo.Add(op);
        WantScrollToCaret = true;
        GoalX = -1;
        return true;
    }

    /// <summary>Type text at the caret (over the selection).</summary>
    public void Type(string text)
    {
        if (text.Length == 0)
            return;
        if (text == "\n")
        {
            NewLine();
            return;
        }
        var (s, e) = Selection;
        // closing brace on a blank line: back to the opening line's indentation
        if (text == "}" && !HasSelection && Lines[s.Line][..s.Col].Trim().Length == 0 && s.Col > 0)
        {
            var indent = Lines[s.Line][..s.Col];
            var less = Outdent(indent);
            Replace(new TextPos(s.Line, 0), s, less, "type");
            s = e = new TextPos(s.Line, less.Length);
        }
        Replace(s, e, text, text.Length == 1 ? "type" : "paste");
    }

    /// <summary>Enter: the line's indentation, one more after an opening bracket; between braces the closing one goes below.</summary>
    public void NewLine()
    {
        var (s, e) = Selection;
        var line = Lines[s.Line];
        var indent = new string(line.TakeWhile(c => c is ' ' or '\t').ToArray());
        if (indent.Length > s.Col)
            indent = indent[..s.Col];
        var before = line[..s.Col].TrimEnd();
        var after = Lines[e.Line][e.Col..].TrimStart();
        bool open = before.EndsWith('{') || before.EndsWith('[') || before.EndsWith('(');
        if (open && after.Length > 0 && after[0] is '}' or ']' or ')')
        {
            var inner = indent + IndentUnit;
            Replace(s, new TextPos(e.Line, Lines[e.Line].Length - after.Length), "\n" + inner + "\n" + indent, "edit");
            Caret = Anchor = new TextPos(s.Line + 1, inner.Length);
            return;
        }
        // (the whitespace after the caret is dropped: the new line starts at the indentation)
        int trailing = Lines[e.Line].Length - e.Col - Lines[e.Line][e.Col..].TrimStart(' ', '\t').Length;
        Replace(s, new TextPos(e.Line, e.Col + trailing), "\n" + indent + (open ? IndentUnit : ""), "edit");
    }

    public void Backspace()
    {
        if (HasSelection)
        {
            var (s, e) = Selection;
            Replace(s, e, "", "backspace");
            return;
        }
        var c = Caret;
        if (c.Col == 0)
        {
            if (c.Line > 0)
                Replace(new TextPos(c.Line - 1, Lines[c.Line - 1].Length), c, "", "backspace");
            return;
        }
        var head = Lines[c.Line][..c.Col];
        // in leading spaces: back to the previous indentation stop
        if (head.Length > 0 && head.Trim().Length == 0 && IndentUnit != "\t" && head.EndsWith(' '))
        {
            int n = head.Length % IndentUnit.Length == 0 ? IndentUnit.Length : head.Length % IndentUnit.Length;
            Replace(new TextPos(c.Line, c.Col - n), c, "", "backspace");
            return;
        }
        Replace(new TextPos(c.Line, c.Col - 1), c, "", "backspace");
    }

    public void Delete()
    {
        if (HasSelection)
        {
            var (s, e) = Selection;
            Replace(s, e, "", "delete");
            return;
        }
        var c = Caret;
        if (c.Col >= Lines[c.Line].Length)
        {
            if (c.Line < Lines.Count - 1)
                Replace(c, new TextPos(c.Line + 1, 0), "", "delete");
            return;
        }
        Replace(c, new TextPos(c.Line, c.Col + 1), "", "delete");
    }

    public void DeleteWord(bool forward)
    {
        if (HasSelection)
        {
            Delete();
            return;
        }
        var target = forward ? WordRight(Caret) : WordLeft(Caret);
        Replace(Caret, target, "", forward ? "delete" : "backspace");
    }

    /// <summary>Tab: indent the selected lines, or insert an indent at the caret. Shift+Tab: outdent.</summary>
    public void Indent(bool outdent)
    {
        if (!outdent && !(HasSelection && Selection.Start.Line != Selection.End.Line))
        {
            var (s, e) = Selection;
            if (IndentUnit == "\t")
            {
                Replace(s, e, "\t", "type");
                return;
            }
            int v = VisualCol(Lines[s.Line], s.Col);
            Replace(s, e, new string(' ', IndentUnit.Length - v % IndentUnit.Length), "type");
            return;
        }
        var (a, b) = Selection;
        int last = b.Col == 0 && b.Line > a.Line ? b.Line - 1 : b.Line;
        var caret = Caret;
        var anchor = Anchor;
        var sb = new StringBuilder();
        var deltas = new int[last - a.Line + 1];
        for (int i = a.Line; i <= last; i++)
        {
            var l = Lines[i];
            string nl;
            if (outdent)
                nl = l.StartsWith('\t') ? l[1..] : l[Math.Min(l.TakeWhile(ch => ch == ' ').Count(), IndentUnit.Length)..];
            else
                nl = l.Length == 0 ? l : IndentUnit + l;
            deltas[i - a.Line] = nl.Length - l.Length;
            if (i > a.Line)
                sb.Append('\n');
            sb.Append(nl);
        }
        Replace(new TextPos(a.Line, 0), new TextPos(last, Lines[last].Length), sb.ToString(), "indent");
        TextPos Shift(TextPos p) => p.Line >= a.Line && p.Line <= last ? Clamp(new TextPos(p.Line, Math.Max(0, p.Col + deltas[p.Line - a.Line]))) : p;
        Caret = Shift(caret);
        Anchor = Shift(anchor);
    }

    private string Outdent(string indent)
    {
        if (indent.EndsWith('\t'))
            return indent[..^1];
        int n = Math.Min(IndentUnit.Length, indent.Length - indent.TrimEnd(' ').Length);
        return indent[..^Math.Max(0, n)];
    }

    /// <summary>Ctrl+/: comment or uncomment the selected lines (<c>//</c>; Markdown and JSON have none).</summary>
    public void ToggleComment()
    {
        string? mark = Language switch
        {
            "cs" or "ts" or "glsl" or "css" => "//",
            _ => null
        };
        if (Language == "css")
            mark = null;
        var (a, b) = Selection;
        int last = b.Col == 0 && b.Line > a.Line ? b.Line - 1 : b.Line;
        if (mark == null)
        {
            if (Language == "css")
            {
                WrapBlockComment(a, b);
            }
            return;
        }
        var lines = Enumerable.Range(a.Line, last - a.Line + 1).ToList();
        bool all = lines.Where(i => Lines[i].Trim().Length > 0).All(i => Lines[i].TrimStart().StartsWith(mark, StringComparison.Ordinal));
        int minIndent = lines.Where(i => Lines[i].Trim().Length > 0).Select(i => Lines[i].Length - Lines[i].TrimStart().Length).DefaultIfEmpty(0).Min();
        var caret = Caret;
        var anchor = Anchor;
        var sb = new StringBuilder();
        var deltas = new Dictionary<int, (int At, int D)>();
        foreach (var i in lines)
        {
            var l = Lines[i];
            string nl = l;
            if (l.Trim().Length > 0)
            {
                if (all)
                {
                    int at = l.IndexOf(mark, StringComparison.Ordinal);
                    int len = mark.Length + (at + mark.Length < l.Length && l[at + mark.Length] == ' ' ? 1 : 0);
                    nl = l.Remove(at, len);
                    deltas[i] = (at, -len);
                }
                else
                {
                    nl = l.Insert(minIndent, mark + " ");
                    deltas[i] = (minIndent, mark.Length + 1);
                }
            }
            if (i > a.Line)
                sb.Append('\n');
            sb.Append(nl);
        }
        Replace(new TextPos(a.Line, 0), new TextPos(last, Lines[last].Length), sb.ToString(), "comment");
        TextPos Shift(TextPos p) => deltas.TryGetValue(p.Line, out var d) && p.Col >= d.At ? Clamp(new TextPos(p.Line, Math.Max(d.At, p.Col + d.D))) : p;
        Caret = Shift(caret);
        Anchor = Shift(anchor);
    }

    private void WrapBlockComment(TextPos a, TextPos b)
    {
        var t = GetRange(a, b);
        if (t.StartsWith("/*") && t.EndsWith("*/"))
            Replace(a, b, t[2..^2].Trim(), "comment");
        else
            Replace(a, b, "/* " + t + " */", "comment");
    }

    public void DuplicateLines()
    {
        var (a, b) = Selection;
        var block = GetRange(new TextPos(a.Line, 0), new TextPos(b.Line, Lines[b.Line].Length));
        var caret = Caret;
        var anchor = Anchor;
        Replace(new TextPos(b.Line, Lines[b.Line].Length), new TextPos(b.Line, Lines[b.Line].Length), "\n" + block, "edit");
        int n = b.Line - a.Line + 1;
        Caret = new TextPos(caret.Line + n, caret.Col);
        Anchor = new TextPos(anchor.Line + n, anchor.Col);
    }

    public void DeleteLines()
    {
        var (a, b) = Selection;
        if (b.Line < Lines.Count - 1)
            Replace(new TextPos(a.Line, 0), new TextPos(b.Line + 1, 0), "", "edit");
        else if (a.Line > 0)
            Replace(new TextPos(a.Line - 1, Lines[a.Line - 1].Length), new TextPos(b.Line, Lines[b.Line].Length), "", "edit");
        else
            Replace(new TextPos(0, 0), EndPos, "", "edit");
    }

    /// <summary>Alt+↑/↓: move the selected lines.</summary>
    public void MoveLines(int dir)
    {
        var (a, b) = Selection;
        int last = b.Col == 0 && b.Line > a.Line ? b.Line - 1 : b.Line;
        if (dir < 0 && a.Line == 0 || dir > 0 && last >= Lines.Count - 1)
            return;
        var caret = Caret;
        var anchor = Anchor;
        var block = Lines.GetRange(a.Line, last - a.Line + 1);
        if (dir < 0)
        {
            var above = Lines[a.Line - 1];
            Replace(new TextPos(a.Line - 1, 0), new TextPos(last, Lines[last].Length), string.Join('\n', block.Append(above)), "move");
        }
        else
        {
            var below = Lines[last + 1];
            Replace(new TextPos(a.Line, 0), new TextPos(last + 1, Lines[last + 1].Length), string.Join('\n', new[] { below }.Concat(block)), "move");
        }
        Caret = Clamp(new TextPos(caret.Line + dir, caret.Col));
        Anchor = Clamp(new TextPos(anchor.Line + dir, anchor.Col));
    }

    // ═════════════════════════════════════════════════════════════════════
    //  caret movement
    // ═════════════════════════════════════════════════════════════════════

    public void MoveTo(TextPos p, bool extend)
    {
        Caret = Clamp(p);
        if (!extend)
            Anchor = Caret;
        WantScrollToCaret = true;
    }

    public TextPos Left(TextPos p) => p.Col > 0 ? new TextPos(p.Line, p.Col - 1) : p.Line > 0 ? new TextPos(p.Line - 1, Lines[p.Line - 1].Length) : p;
    public TextPos Right(TextPos p) => p.Col < Lines[p.Line].Length ? new TextPos(p.Line, p.Col + 1) : p.Line < Lines.Count - 1 ? new TextPos(p.Line + 1, 0) : p;

    public TextPos WordLeft(TextPos p)
    {
        if (p.Col == 0)
            return Left(p);
        var l = Lines[p.Line];
        int i = p.Col;
        while (i > 0 && char.IsWhiteSpace(l[i - 1]))
            i--;
        if (i > 0 && IsWordChar(l[i - 1]))
        while (i > 0 && IsWordChar(l[i - 1]))
            i--;
        else if (i > 0)
            i--;
        return new TextPos(p.Line, i);
    }

    public TextPos WordRight(TextPos p)
    {
        var l = Lines[p.Line];
        if (p.Col >= l.Length)
            return Right(p);
        int i = p.Col;
        if (IsWordChar(l[i]))
        while (i < l.Length && IsWordChar(l[i]))
            i++;
        else if (!char.IsWhiteSpace(l[i]))
            i++;
        while (i < l.Length && char.IsWhiteSpace(l[i]))
            i++;
        return new TextPos(p.Line, i);
    }

    /// <summary>Home: the first non-blank character, then the line start.</summary>
    public TextPos Home(TextPos p)
    {
        var l = Lines[p.Line];
        int first = l.Length - l.TrimStart().Length;
        return new TextPos(p.Line, p.Col == first ? 0 : first);
    }

    public TextPos End(TextPos p) => new(p.Line, Lines[p.Line].Length);

    public TextPos Vertical(TextPos p, int lines)
    {
        if (GoalX < 0)
            GoalX = VisualCol(Lines[p.Line], p.Col);
        int l = Math.Clamp(p.Line + lines, 0, Lines.Count - 1);
        if (l == p.Line)
            return lines < 0 ? new TextPos(l, 0) : End(p);
        return new TextPos(l, ColFromVisual(Lines[l], GoalX));
    }

    public void SelectAll()
    {
        Anchor = new TextPos(0, 0);
        Caret = EndPos;
    }

    public void SelectWordAt(TextPos p)
    {
        var (s, e) = WordAt(p);
        if (s == e)
        {
            Anchor = Caret = Clamp(p);
            return;
        }
        Anchor = new TextPos(p.Line, s);
        Caret = new TextPos(p.Line, e);
    }

    public void SelectLine(int line)
    {
        line = Math.Clamp(line, 0, Lines.Count - 1);
        Anchor = new TextPos(line, 0);
        Caret = line < Lines.Count - 1 ? new TextPos(line + 1, 0) : End(new TextPos(line, 0));
    }

    // ═════════════════════════════════════════════════════════════════════
    //  find / replace
    // ═════════════════════════════════════════════════════════════════════

    public sealed record FindOptions(string Query, bool MatchCase, bool WholeWord, bool Regex);

    private static Regex? MakeRegex(FindOptions o)
    {
        if (o.Query.Length == 0)
            return null;
        try
        {
            var pat = o.Regex ? o.Query : System.Text.RegularExpressions.Regex.Escape(o.Query);
            if (o.WholeWord)
                pat = @"\b" + pat + @"\b";
            return new Regex(pat, (o.MatchCase ? RegexOptions.None : RegexOptions.IgnoreCase) | RegexOptions.CultureInvariant);
        }
        catch { return null; }
    }

    /// <summary>Every match on one line (start, length).</summary>
    public static IEnumerable<(int Start, int Length)> MatchesOnLine(string line, FindOptions o)
    {
        var rx = MakeRegex(o);
        if (rx == null)
            yield break;
        foreach (Match m in rx.Matches(line))
        if (m.Length > 0)
            yield return (m.Index, m.Length);
    }

    public int CountMatches(FindOptions o) => MakeRegex(o) is { } rx ? Lines.Sum(l => rx.Matches(l).Count(m => m.Length > 0)) : 0;

    /// <summary>Select the next (or previous) match from the caret, wrapping around. False when there is none.</summary>
    public bool FindNext(FindOptions o, bool backward = false)
    {
        var rx = MakeRegex(o);
        if (rx == null)
            return false;
        var from = backward ? Selection.Start : Selection.End;
        int n = Lines.Count;
        for (int k = 0; k <= n; k++)
        {
            int li = backward ? ((from.Line - k) % n + n) % n : (from.Line + k) % n;
            var ms = rx.Matches(Lines[li]).Where(m => m.Length > 0).ToList();
            if (!backward)
            {
                foreach (var m in ms)
                    if (k > 0 || m.Index >= from.Col)
                    {
                        Anchor = new TextPos(li, m.Index);
                        Caret = new TextPos(li, m.Index + m.Length);
                        WantScrollToCaret = true;
                        return true;
                    }
            }
            else
            {
                for (int j = ms.Count - 1; j >= 0; j--)
                    if (k > 0 || ms[j].Index + ms[j].Length <= from.Col && ms[j].Index < from.Col)
                    {
                        Anchor = new TextPos(li, ms[j].Index);
                        Caret = new TextPos(li, ms[j].Index + ms[j].Length);
                        WantScrollToCaret = true;
                        return true;
                    }
            }
            if (k == n && ms.Count > 0)
            {
                Anchor = new TextPos(li, ms[0].Index);
                Caret = new TextPos(li, ms[0].Index + ms[0].Length);
                WantScrollToCaret = true;
                return true;
            }
        }
        return false;
    }

    /// <summary>Replace the selection if it is a match, then find the next one.</summary>
    public bool ReplaceNext(FindOptions o, string with)
    {
        var rx = MakeRegex(o);
        if (rx == null)
            return false;
        if (HasSelection && Selection.Start.Line == Selection.End.Line)
        {
            var sel = SelectedText;
            var m = rx.Match(sel);
            if (m.Success && m.Index == 0 && m.Length == sel.Length)
                Replace(Selection.Start, Selection.End, o.Regex ? m.Result(with) : with, "replace");
        }
        return FindNext(o);
    }

    public int ReplaceAll(FindOptions o, string with)
    {
        var rx = MakeRegex(o);
        if (rx == null)
            return 0;
        int count = 0;
        var next = Lines.Select(l => rx.Replace(l, m => { count++; return o.Regex ? m.Result(with) : with; })).ToList();
        if (count == 0)
            return 0;
        var caret = Caret;
        Replace(new TextPos(0, 0), EndPos, string.Join('\n', next), "replace");
        Caret = Anchor = Clamp(caret);
        return count;
    }

    // ═════════════════════════════════════════════════════════════════════
    //  colours, indentation
    // ═════════════════════════════════════════════════════════════════════

    /// <summary>Highlighting tokens for every line (recomputed when the text changed).</summary>
    public List<Tok>[] Tokens()
    {
        if (_toks != null && _toksVersion == Version)
            return _toks;
        var arr = Lines.ToArray();
        _toks = Language switch
        {
            "md" or "txt" => SourcePanel.MarkdownTokens(arr),
            "ts" => CSharpHighlighter.TokenizeTs(arr),
            "json" => CSharpHighlighter.Tokenize(arr, json: true),
            _ => CSharpHighlighter.Tokenize(arr, json: false),
        };
        _toksVersion = Version;
        return _toks;
    }

    private void DetectIndent()
    {
        int tabs = 0, spaces2 = 0, spaces4 = 0;
        foreach (var l in Lines.Take(2000))
        {
            if (l.StartsWith('\t'))
                tabs++;
            else if (l.StartsWith("    "))
                spaces4++;
            else if (l.StartsWith("  ") && !l.StartsWith("   "))
                spaces2++;
        }
        IndentUnit = tabs > spaces4 + spaces2 ? "\t" : spaces2 > spaces4 * 2 && Language is "ts" or "json" or "css" ? "  " : "    ";
    }

    // ═════════════════════════════════════════════════════════════════════
    //  across hot reloads
    // ═════════════════════════════════════════════════════════════════════

    /// <summary>Everything needed to bring this buffer back after the program restarts: the unsaved text, caret, scroll and
    /// the undo history (so Ctrl+Z after a save that reloaded the game still works).</summary>
    public JsonObject Stash()
    {
        JsonArray Ops(List<Op> ops) => new(ops.TakeLast(400).Select(o => (JsonNode)new JsonObject
        {
            ["l"] = o.Start.Line,
            ["c"] = o.Start.Col,
            ["rm"] = o.Removed,
            ["in"] = o.Inserted,
            ["k"] = o.Kind,
            ["cb"] = new JsonArray(o.CaretBefore.Line, o.CaretBefore.Col, o.AnchorBefore.Line, o.AnchorBefore.Col),
            ["ca"] = new JsonArray(o.CaretAfter.Line, o.CaretAfter.Col, o.AnchorAfter.Line, o.AnchorAfter.Col),
        }).ToArray());
        int trimmed = Math.Max(0, _undo.Count - 400);
        return new JsonObject
        {
            ["file"] = File,
            ["caret"] = new JsonArray(Caret.Line, Caret.Col, Anchor.Line, Anchor.Col),
            ["scroll"] = new JsonArray(ScrollX, ScrollY),
            ["text"] = Dirty ? Text : null,
            ["final"] = _finalNewline,
            ["disk"] = DiskText,
            ["undo"] = Ops(_undo),
            ["redo"] = Ops(_redo),
            ["saved"] = _savedUndoDepth < 0 ? -1 : _savedUndoDepth - trimmed,
            ["conflict"] = Conflict,
        };
    }

    public static CodeBuffer? FromStash(JsonObject j)
    {
        var file = j["file"]?.GetValue<string>();
        if (file == null || !System.IO.File.Exists(file))
            return null;
        var b = Load(file);
        bool diskSame = j["disk"]?.GetValue<string>() is { } disk && disk == b.DiskText;
        if (diskSame)
        {
            static Op ReadOp(JsonNode? n)
            {
                var o = n!.AsObject();
                var cb = o["cb"]!.AsArray();
                var ca = o["ca"]!.AsArray();
                return new Op
                {
                    Start = new TextPos(o["l"]!.GetValue<int>(), o["c"]!.GetValue<int>()),
                    Removed = o["rm"]!.GetValue<string>(),
                    Inserted = o["in"]!.GetValue<string>(),
                    Kind = o["k"]?.GetValue<string>() ?? "",
                    CaretBefore = new TextPos(cb[0]!.GetValue<int>(), cb[1]!.GetValue<int>()),
                    AnchorBefore = new TextPos(cb[2]!.GetValue<int>(), cb[3]!.GetValue<int>()),
                    CaretAfter = new TextPos(ca[0]!.GetValue<int>(), ca[1]!.GetValue<int>()),
                    AnchorAfter = new TextPos(ca[2]!.GetValue<int>(), ca[3]!.GetValue<int>()),
                };
            }
            b._undo.AddRange((j["undo"] as JsonArray ?? new JsonArray()).Select(ReadOp));
            b._redo.AddRange((j["redo"] as JsonArray ?? new JsonArray()).Select(ReadOp));
            b._savedUndoDepth = j["saved"]?.GetValue<int>() ?? b._undo.Count;
            if (j["text"]?.GetValue<string>() is { } text)
            {
                b.Lines = text.Split('\n').ToList();
                b.Version++;
            }
            else
                b._savedUndoDepth = b._undo.Count;   // clean: the file is the text
        }
        else if (j["text"]?.GetValue<string>() is { } text)
        {
            // the file changed while the program restarted and we had unsaved edits: keep ours, flag the conflict
            b.Replace(new TextPos(0, 0), b.EndPos, text, "reload");
            b.Conflict = true;
        }
        b.Conflict |= j["conflict"]?.GetValue<bool>() == true;
        if (j["caret"] is JsonArray c && c.Count == 4)
        {
            b.Caret = b.Clamp(new TextPos(c[0]!.GetValue<int>(), c[1]!.GetValue<int>()));
            b.Anchor = b.Clamp(new TextPos(c[2]!.GetValue<int>(), c[3]!.GetValue<int>()));
        }
        if (j["scroll"] is JsonArray s && s.Count == 2)
        {
            b.ScrollX = s[0]!.GetValue<float>();
            b.ScrollY = s[1]!.GetValue<float>();
        }
        return b;
    }
}
