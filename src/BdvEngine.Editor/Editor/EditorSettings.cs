using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace BdvEngine.Editor;

/// <summary>Editor preferences, persisted to <c>~/.bdv-editor/settings.json</c> (shared by all projects).
/// The docking layout lives in <c>~/.bdv-editor/layout.ini</c>; per-project view state (selection, camera,
/// panels) in <c>~/.bdv-editor/projects/&lt;name&gt;-&lt;hash&gt;.json</c>. Nothing is written into the project.</summary>
public sealed class EditorSettings
{
    /// <summary>Command that opens a file at a line. <c>{file}</c>, <c>{line}</c>, <c>{col}</c> are substituted.
    /// Defaults to VS Code; Cursor: <c>/Applications/Cursor.app/Contents/Resources/app/bin/cursor -g {file}:{line}:{col}</c>.
    /// Also settable with <c>BDV_EDITOR_OPEN</c>.</summary>
    public string OpenCommand = DefaultOpenCommand();
    public bool ShowGrid = true;
    public bool ShowOutline = true;
    public bool HudInGameCamera = true;
    public bool HudInEditorCamera = false;
    public float SnapMove = 0.5f, SnapRotateDeg = 15f, SnapScale = 0.1f;
    public bool SnapByDefault = false;
    /// <summary>Moving a node with the gizmo lands it on the surface under the mouse (Godot's "snap to surface"; Shift inverts).</summary>
    public bool SnapToSurface = false;
    /// <summary>Play switches the viewport to the game's camera (Stop leaves it there).</summary>
    public bool PlayInGameCamera = true;
    /// <summary>Don't draw the camera-space overlay (first-person arms and weapons) through the editor camera.</summary>
    public bool HideOverlayInEditorCamera = true;
    /// <summary>[editor-save] Ctrl+S in a code-first game saves inspector edits without the dialog (each to its default: code
    /// when one line sets it, else an override).</summary>
    public bool AlwaysApplySaves = false;
    public float StepSeconds = 1f / 60f;
    public float FlySpeed = 8f;
    public float UiScale = 1f;

    public const string VsCode = "/Applications/Visual Studio Code.app/Contents/Resources/app/bin/code";
    public const string Cursor = "/Applications/Cursor.app/Contents/Resources/app/bin/cursor";

    private static string DefaultOpenCommand()
    {
        var env = Environment.GetEnvironmentVariable("BDV_EDITOR_OPEN");
        if (!string.IsNullOrWhiteSpace(env))
            return env;
        if (File.Exists(VsCode))
            return $"\"{VsCode}\" -g {{file}}:{{line}}:{{col}}";
        if (File.Exists(Cursor))
            return $"\"{Cursor}\" -g {{file}}:{{line}}:{{col}}";
        return "code -g {file}:{line}:{col}";
    }

    public static string Dir
    {
        get
        {
            var d = Environment.GetEnvironmentVariable("BDV_EDITOR_HOME");
            if (string.IsNullOrWhiteSpace(d))
                d = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".bdv-editor");
            return d;
        }
    }

    public static EditorSettings Load()
    {
        var s = new EditorSettings();
        try
        {
            var f = Path.Combine(Dir, "settings.json");
            if (!File.Exists(f))
                return s;
            var j = JsonNode.Parse(File.ReadAllText(f))!.AsObject();
            foreach (var fi in typeof(EditorSettings).GetFields())
            {
                if (fi.IsStatic || fi.IsLiteral || j[fi.Name] is not JsonNode v)
                    continue;
                fi.SetValue(s, v.Deserialize(fi.FieldType));
            }
            var envCmd = Environment.GetEnvironmentVariable("BDV_EDITOR_OPEN");
            if (!string.IsNullOrWhiteSpace(envCmd))
                s.OpenCommand = envCmd;
        }
        catch { }
        return s;
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Dir);
            var j = new JsonObject();
            foreach (var fi in typeof(EditorSettings).GetFields())
                if (!fi.IsStatic && !fi.IsLiteral)
                    j[fi.Name] = JsonSerializer.SerializeToNode(fi.GetValue(this), fi.FieldType);
            WriteIfChanged(Path.Combine(Dir, "settings.json"), j.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    private static string ProjectFile(string root) => ProjectFileBase(root) + ".json";

    /// <summary><c>~/.bdv-editor/projects/&lt;name&gt;-&lt;hash&gt;</c>: this project's files in the editor's home
    /// (view state <c>.json</c>, Project Manager thumbnail <c>.png</c>).</summary>
    internal static string ProjectFileBase(string root)
    {
        var name = Path.GetFileName(root.TrimEnd('/', '\\'));
        uint h = 2166136261;
        foreach (var c in root)
            h = (h ^ c) * 16777619;
        return Path.Combine(Dir, "projects", $"{name}-{h:x8}");
    }

    public static string? ReadProjectState(string root)
    {
        try
        {
            var f = ProjectFile(root);
            return File.Exists(f) ? File.ReadAllText(f) : null;
        }
        catch { return null; }
    }

    public static void WriteProjectState(string root, string json)
    {
        try
        {
            var f = ProjectFile(root);
            Directory.CreateDirectory(Path.GetDirectoryName(f)!);
            WriteIfChanged(f, json);
        }
        catch { }
    }

    public static string? ReadLayout()
    {
        try
        {
            var f = Path.Combine(Dir, "layout.ini");
            return File.Exists(f) ? File.ReadAllText(f) : null;
        }
        catch { return null; }
    }

    public static void WriteLayout(string ini)
    {
        try
        {
            Directory.CreateDirectory(Dir);
            WriteIfChanged(Path.Combine(Dir, "layout.ini"), ini);
        }
        catch { }
    }

    private static void WriteIfChanged(string f, string text)
    {
        if (File.Exists(f) && File.ReadAllText(f) == text)
            return;
        File.WriteAllText(f, text, new UTF8Encoding(false));
    }

    /// <summary>Open <paramref name="file"/> at <paramref name="line"/> in the configured code editor (non-blocking).</summary>
    public string? OpenInCodeEditor(string file, int line, int col = 1)
    {
        try
        {
            var cmd = OpenCommand.Replace("{file}", file).Replace("{line}", Math.Max(1, line).ToString()).Replace("{col}", Math.Max(1, col).ToString());
            var parts = SplitCommand(cmd);
            if (parts.Count == 0)
                return "empty open command";
            var psi = new System.Diagnostics.ProcessStartInfo(parts[0]) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var p in parts.Skip(1))
                psi.ArgumentList.Add(p);
            System.Diagnostics.Process.Start(psi);
            return null;
        }
        catch (Exception e) { return e.Message; }
    }

    /// <summary>Open a folder in the configured code editor (the open command's program, given the folder).</summary>
    public string? OpenFolderInCodeEditor(string dir)
    {
        try
        {
            var parts = SplitCommand(OpenCommand);
            if (parts.Count == 0)
                return "empty open command";
            var psi = new System.Diagnostics.ProcessStartInfo(parts[0]) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            psi.ArgumentList.Add(dir);
            System.Diagnostics.Process.Start(psi);
            return null;
        }
        catch (Exception e) { return e.Message; }
    }

    private static List<string> SplitCommand(string s)
    {
        var list = new List<string>();
        var cur = new StringBuilder();
        bool q = false, any = false;
        foreach (var c in s)
        {
            if (c == '"')
            {
                q = !q;
                any = true;
                continue;
            }
            if (char.IsWhiteSpace(c) && !q)
            {
                if (any)
                {
                    list.Add(cur.ToString());
                    cur.Clear();
                    any = false;
                }
                continue;
            }
            cur.Append(c);
            any = true;
        }
        if (any)
            list.Add(cur.ToString());
        return list;
    }
}

/// <summary>Plain runs (no editor host): keep the program's console output for the Console panel.</summary>
internal static class ConsoleCapture
{
    private static readonly object _lock = new();
    private static readonly List<string> _lines = new();
    private static readonly StringBuilder _partial = new();
    private static long _first;
    private static bool _installed;

    public static void Install()
    {
        if (_installed || Dev.LiveHosting.IsHosted)
            return;
        _installed = true;
        Console.SetOut(TextWriter.Synchronized(new Tee(Console.Out)));
        Console.SetError(TextWriter.Synchronized(new Tee(Console.Error)));
    }

    public static (long Next, string[] Lines) Since(long mark, int max)
    {
        lock (_lock)
        {
            long end = _first + _lines.Count;
            long start = Math.Max(mark, _first);
            if (end - start > max)
                start = end - max;
            var r = new string[Math.Max(0, (int)(end - start))];
            for (long i = start; i < end; i++)
                r[i - start] = _lines[(int)(i - _first)];
            return (end, r);
        }
    }

    private static void Append(ReadOnlySpan<char> s)
    {
        lock (_lock)
        {
            foreach (var c in s)
            {
                if (c == '\n')
                {
                    if (_partial.Length > 0 && _partial[^1] == '\r')
                        _partial.Length--;
                    _lines.Add(_partial.ToString());
                    _partial.Clear();
                    if (_lines.Count > 8000)
                    {
                        _lines.RemoveRange(0, 2000);
                        _first += 2000;
                    }
                }
                else if (_partial.Length < 4000)
                    _partial.Append(c);
            }
        }
    }

    private sealed class Tee : TextWriter
    {
        private readonly TextWriter _inner;
        public Tee(TextWriter inner) => _inner = inner;
        public override Encoding Encoding => _inner.Encoding;
        public override void Write(char value)
        {
            _inner.Write(value);
            Span<char> one = stackalloc char[1];
            one[0] = value;
            Append(one);
        }
        public override void Write(string? value)
        {
            if (value == null)
                return;
            _inner.Write(value);
            Append(value);
        }
        public override void Write(char[] buffer, int index, int count)
        {
            _inner.Write(buffer, index, count);
            Append(buffer.AsSpan(index, count));
        }
        public override void WriteLine(string? value) => Write((value ?? "") + "\n");
        public override void WriteLine() => Write("\n");
        public override void Flush() => _inner.Flush();
    }
}
