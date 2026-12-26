using System.Text.Json.Nodes;

namespace BdvEngine.Editor;

/// <summary>
/// The code of the game's scenes: what each class does through its helpers (which scenes it starts, what it listens to,
/// loads, adds and times), read by the code service, and new lines written into it as one undoable step.
/// </summary>
internal sealed class SceneScripts
{
    private readonly EditorShell _shell;
    private Task<JsonObject>? _reading;
    private JsonObject? _read;

    public SceneScripts(EditorShell shell) => _shell = shell;

    /// <summary>Why the code could not be read (no source next to the game, no code service), or null.</summary>
    public string? Problem
    {
        get; private set;
    }

    public bool IsReading => _reading != null;

    /// <summary>What the code of the scene class <paramref name="name"/> does, or null while it is being
    /// read.</summary>
    public JsonObject? Of(string name)
    {
        Poll();
        return Scenes(_read).FirstOrDefault(scene => scene["name"]?.ToString() == name);
    }

    /// <summary>The scenes whose code goes to <paramref name="name"/>, with how: (scene, verb, call).</summary>
    public IEnumerable<(string Scene, string Verb, JsonObject Call)> LeadingTo(string name)
    {
        foreach (var scene in Scenes(_read))
        {
            foreach (var call in Calls(scene, "scene").Where(call => call["target"]?.ToString() == name))
                yield return (scene["name"]!.ToString(), call["call"]!.ToString(), call);
        }
    }

    /// <summary>The calls of one kind (<c>scene listen send load add timer key</c>) in a scene's code.</summary>
    public static IEnumerable<JsonObject> Calls(JsonObject? scene, string kind)
        => (scene?["calls"] as JsonArray ?? new JsonArray())
            .OfType<JsonObject>()
            .Where(call => call["kind"]?.ToString() == kind);

    /// <summary>The methods a scene's code declares, in file order.</summary>
    public static IEnumerable<JsonObject> Methods(JsonObject? scene)
        => (scene?["methods"] as JsonArray ?? new JsonArray()).OfType<JsonObject>();

    /// <summary>Read the code now and wait for it (HTTP).</summary>
    public JsonObject ReadNow()
    {
        Take(CodeNav.Call(_shell, new JsonObject { ["cmd"] = "scenes" }));
        return _read ?? throw new InvalidOperationException(Problem ?? "the scenes' code could not be read");
    }

    /// <summary>Forget what was read (the code changed): the next look reads it again.</summary>
    public void Forget() => _read = null;

    private void Poll()
    {
        if (_read != null || Problem != null)
            return;
        CodeNav.Warm(_shell);
        _reading ??= CodeNav.Async(_shell, new JsonObject { ["cmd"] = "scenes" });
        if (!_reading.IsCompleted)
            return;
        Take(_reading.Result);
        _reading = null;
    }

    private void Take(JsonObject answer)
    {
        bool ok = answer["ok"]?.GetValue<bool>() != false;
        _read = ok ? answer : null;
        Problem = ok ? null : answer["error"]?.ToString() ?? "the code service gave no answer";
    }

    private static IEnumerable<JsonObject> Scenes(JsonObject? read)
        => (read?["scenes"] as JsonArray ?? new JsonArray()).OfType<JsonObject>();

    /// <summary>Put each line at the end of its method of <paramref name="scene"/>'s class (the method is made when the
    /// class lacks it). Returns what changes, file by file; <paramref name="write"/> saves it, and the game reloads.
    /// </summary>
    public IReadOnlyList<CodeChange> AddLines(string scene, IEnumerable<(string Method, string Code)> lines, bool write)
    {
        var edits = lines.Select(line => FindPlace(scene, line.Method, line.Code)).ToList();
        var changes = new List<CodeChange>();
        foreach (var inFile in edits.GroupBy(edit => edit["file"]!.ToString()))
        {
            string before = File.ReadAllText(inFile.Key);
            string after = before;
            foreach (var edit in inFile.OrderByDescending(edit => edit["start"]!.GetValue<int>()))
                after = Apply(after, edit, inFile.Key);
            int line = inFile.Min(edit => edit["line"]!.GetValue<int>());
            var added = inFile.Select(edit => edit["newText"]!.ToString().Trim()).ToList();
            changes.Add(new CodeChange(inFile.Key, line, before, after, added));
        }
        if (write)
        {
            _shell.Ledger.WriteCode(changes, $"{scene}: {string.Join(" ", lines.Select(line => line.Code))}");
            Forget();
        }
        return changes;
    }

    private JsonObject FindPlace(string scene, string method, string code)
    {
        var request = new JsonObject { ["cmd"] = "addline", ["scene"] = scene, ["method"] = method, ["code"] = code };
        var edit = CodeNav.Call(_shell, request);
        if (edit["ok"]?.GetValue<bool>() == false)
            throw new InvalidOperationException(edit["error"]?.ToString() ?? "the code service gave no answer");
        return edit;
    }

    private static string Apply(string text, JsonObject edit, string file)
    {
        int start = edit["start"]!.GetValue<int>();
        string old = edit["oldText"]!.ToString();
        bool fits = start + old.Length <= text.Length && string.CompareOrdinal(text, start, old, 0, old.Length) == 0;
        if (!fits)
            throw new InvalidOperationException($"{Path.GetFileName(file)} changed since it was read: try again");
        return text[..start] + edit["newText"] + text[(start + old.Length)..];
    }
}

/// <summary>A source file before and after a change: the first line it touches and the code it adds.</summary>
internal sealed record CodeChange(string File, int Line, string Before, string After, IReadOnlyList<string> Added);
