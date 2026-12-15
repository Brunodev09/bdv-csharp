using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace BdvEngine.Editor;

/// <summary>A runnable preset of a dev view, parsed from its description (<c>--screen menu|newgame</c> → two presets).</summary>
internal sealed record DevViewPreset(string Label, string Args);

/// <summary>One <c>[DevView("name", "description")]</c> class of the game.</summary>
internal sealed record DevViewInfo(string Name, string Description, string Module, string TypeName, string? File, int Line,
                                   IReadOnlyList<DevViewPreset> Presets, bool Exits)
{
    public string Args(DevViewPreset? p = null) => p == null ? $"--view {Name}" : $"--view {Name} {p.Args}";
}

/// <summary>
/// The game's dev views: every class carrying an attribute named <c>DevViewAttribute</c> (matched by name, so each game
/// keeps its own) with <c>Name</c>/<c>Description</c>, grouped by the source folder they live in. Presets are read from
/// the description's flag lists. The list is kept in the host store too, so it survives a view that exits.
/// </summary>
internal static partial class DevViewCatalog
{
    [GeneratedRegex(@"--([a-zA-Z][\w-]*)\s+([A-Za-z0-9_.\-]+(?:\|[A-Za-z0-9_.\-…]+)+)")]
    private static partial Regex ChoiceRx();
    [GeneratedRegex(@"--([a-zA-Z][\w-]*)\s+1\b")]
    private static partial Regex ToggleRx();

    /// <summary>Where each dev-view class is declared: a scan of the project's sources for files that use the
    /// attribute (cheap, off the main thread: the panel shows the list grouped by namespace until it lands).</summary>
    public static Dictionary<string, (string File, int Line)> ScanDeclarations(string projectRoot)
    {
        var map = new Dictionary<string, (string, int)>(StringComparer.Ordinal);
        foreach (var f in SourceIndex.EnumerateCs(projectRoot))
        {
            string[] lines;
            try
            {
                var text = System.IO.File.ReadAllText(f);
                if (!text.Contains("[DevView(", StringComparison.Ordinal))
                    continue;
                lines = text.Split('\n');
            }
            catch { continue; }
            for (int i = 0; i < lines.Length; i++)
            {
                if (!lines[i].Contains("[DevView(", StringComparison.Ordinal))
                    continue;
                for (int k = i; k < Math.Min(lines.Length, i + 6); k++)
                {
                    var m = ClassRx().Match(lines[k]);
                    if (m.Success)
                    {
                        map.TryAdd(m.Groups[1].Value, (f, k + 1));
                        break;
                    }
                }
            }
        }
        return map;
    }

    [GeneratedRegex(@"\bclass\s+([A-Za-z_][A-Za-z0-9_]*)")]
    private static partial Regex ClassRx();

    public static List<DevViewInfo> Discover(EditorShell s, Dictionary<string, (string File, int Line)>? files = null)
    {
        var list = new List<DevViewInfo>();
        Assembly? asm = null;
        try
        {
            asm = s.Game.GameAssembly;
        }
        catch { }
        if (asm == null || asm == typeof(Engine).Assembly)
            return Cached(s);
        Type[] types;
        try
        {
            types = asm.GetTypes();
        }
        catch (ReflectionTypeLoadException e) { types = e.Types.Where(t => t != null).ToArray()!; }
        foreach (var t in types)
        {
            if (t.IsAbstract)
                continue;
            object? attr = null;
            try
            {
                attr = t.GetCustomAttributes(false).FirstOrDefault(a => a.GetType().Name == "DevViewAttribute");
            }
            catch { }
            if (attr == null)
                continue;
            var at = attr.GetType();
            var name = at.GetProperty("Name")?.GetValue(attr) as string;
            if (string.IsNullOrEmpty(name))
                continue;
            var desc = at.GetProperty("Description")?.GetValue(attr) as string ?? "";
            var decl = files != null && files.TryGetValue(t.Name, out var hit) ? hit : ((string, int)?)null;
            string module = "(other)";
            if (decl is { } d)
            {
                var rel = CreationSites.Relative(d.Item1, s.ProjectRoot);
                int slash = rel.IndexOf('/');
                module = slash > 0 ? rel[..slash] : "(root)";
            }
            else if (t.Namespace is { } ns && ns.Contains('.'))
                module = ns[(ns.LastIndexOf('.') + 1)..];
            list.Add(new DevViewInfo(name, desc, module, t.FullName ?? t.Name, decl?.Item1, decl?.Item2 ?? 0, Presets(desc), Exits(name, desc)));
        }
        list.Sort((a, b) => { int c = string.CompareOrdinal(a.Module, b.Module); return c != 0 ? c : string.CompareOrdinal(a.Name, b.Name); });
        if (list.Count > 0 && s.Host?.Store is { } st)
            st[StoreKey(s)] = ToJson(list).ToJsonString();
        return list.Count > 0 ? list : Cached(s);
    }

    private static string StoreKey(EditorShell s) => "devviews:list:" + s.ProjectRoot;

    /// <summary>The list remembered from an earlier run (a view that exited leaves the host on its idle screen).</summary>
    private static List<DevViewInfo> Cached(EditorShell s)
    {
        if (s.Host?.Store is not { } st || !st.TryGetValue(StoreKey(s), out var json))
            return new List<DevViewInfo>();
        try
        {
            return (JsonNode.Parse(json) as JsonArray ?? new JsonArray()).Select(n => n!.AsObject()).Select(o => new DevViewInfo(
                o["name"]!.ToString(), o["description"]?.ToString() ?? "", o["module"]?.ToString() ?? "", o["type"]?.ToString() ?? "",
                o["file"]?.ToString(), o["line"]?.GetValue<int>() ?? 0,
                (o["presets"] as JsonArray ?? new JsonArray()).Select(p => new DevViewPreset(p!["label"]!.ToString(), p["args"]!.ToString())).ToList(),
                o["exits"]?.GetValue<bool>() == true)).ToList();
        }
        catch { return new List<DevViewInfo>(); }
    }

    public static JsonArray ToJson(IEnumerable<DevViewInfo> list) => new(list.Select(v => (JsonNode)new JsonObject
    {
        ["name"] = v.Name,
        ["description"] = v.Description,
        ["module"] = v.Module,
        ["type"] = v.TypeName,
        ["file"] = v.File,
        ["line"] = v.Line,
        ["exits"] = v.Exits,
        ["presets"] = new JsonArray(v.Presets.Select(p => (JsonNode)new JsonObject { ["label"] = p.Label, ["args"] = p.Args }).ToArray()),
    }).ToArray());

    /// <summary>Self-tests print PASS/FAIL and exit: they are run on demand, never in a thumbnail batch.</summary>
    private static bool Exits(string name, string desc)
        => name.Contains("selftest", StringComparison.OrdinalIgnoreCase)
           || (desc.Contains("PASS/FAIL", StringComparison.Ordinal) || desc.Contains("SELFTEST PASS", StringComparison.Ordinal))
              && !desc.Contains("--selftest", StringComparison.Ordinal);   // "… --selftest → PASS/FAIL": only with the flag

    public static List<DevViewPreset> Presets(string desc)
    {
        var list = new List<DevViewPreset>();
        var seen = new HashSet<string>();
        foreach (Match m in ChoiceRx().Matches(desc))
        {
            var flag = m.Groups[1].Value;
            if (flag is "size" or "shot" or "frames")
                continue;
            foreach (var v in m.Groups[2].Value.Split('|'))
            {
                if (v.Length == 0 || v.Contains('…') || v == "...")
                    continue;
                var args = $"--{flag} {v}";
                if (seen.Add(args))
                    list.Add(new DevViewPreset($"{flag}={v}", args));
            }
        }
        foreach (Match m in ToggleRx().Matches(desc))
        {
            var flag = m.Groups[1].Value;
            if (flag is "selftest" or "bloom" or "outline" or "ao" or "shadows")
                continue;   // "0" switches, not galleries
            var args = $"--{flag} 1";
            if (seen.Add(args))
                list.Add(new DevViewPreset(flag, args));
        }
        return list;
    }

    /// <summary>The run's own arguments (the live host sets them per run).</summary>
    public static string[] RunArgs() => Environment.GetCommandLineArgs().Skip(1).ToArray();

    /// <summary>The view this run shows (from <c>--view</c>), or null for the game.</summary>
    public static string? CurrentView(string[] args)
    {
        int i = Array.IndexOf(args, "--view");
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }

    public static string Join(IEnumerable<string> args) => string.Join(" ", args.Select(a => a.Length == 0 || a.Any(char.IsWhiteSpace) || a.Contains('"') ? "\"" + a.Replace("\"", "\\\"") + "\"" : a));

    /// <summary>Thumbnail cache key: project + view + preset args + the content of the view's source file.</summary>
    public static string ThumbKey(EditorShell s, DevViewInfo v, string args)
    {
        string src = "";
        try
        {
            if (v.File != null)
                src = Convert.ToHexString(SHA256.HashData(System.IO.File.ReadAllBytes(v.File)));
        }
        catch { }
        var h = SHA256.HashData(Encoding.UTF8.GetBytes($"view|{s.ProjectRoot}|{args}|{src}|v1"));
        return "view_" + Convert.ToHexString(h).ToLowerInvariant()[..28];
    }
}
