using System.Text.RegularExpressions;

namespace BdvEngine.Editor;

/// <summary>
/// Code navigation in a TypeScript script shown in the Source panel (the Roslyn service only reads C#): Ctrl/Cmd+click
/// a name to go to its declaration — in the same file, in the module it is imported from (<c>./lib/ease</c>), or a class
/// anywhere in the project and the engine (<see cref="SourceIndex"/>: TS scripts, the project's C#, the engine's C#
/// for names imported from <c>'bdv'</c>). Hovering a name shows that declaration's line.
/// </summary>
internal static partial class TsNav
{
    [GeneratedRegex(@"import\s*(?:type\s*)?\{(?<names>[^}]*)\}\s*from\s*['""](?<mod>[^'""]+)['""]")]
    private static partial Regex ImportRx();
    [GeneratedRegex(@"import\s+(?<name>[A-Za-z_$][\w$]*)\s*(?:,\s*\{[^}]*\})?\s*from\s*['""](?<mod>[^'""]+)['""]")]
    private static partial Regex DefaultImportRx();

    private const string Modifiers = @"(?:(?:export|default|declare|public|private|protected|static|override|readonly|async|abstract|get|set|accessor)\s+)*";

    public static bool IsTs(string file) => file.EndsWith(".ts", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".js", StringComparison.OrdinalIgnoreCase);

    /// <summary>Where <paramref name="spot"/>'s name is declared, or null.</summary>
    public static (string File, int Line)? Definition(EditorShell s, SourceSpot spot)
    {
        var word = spot.Word.TrimStart('@', '#');
        if (word.Length == 0)
            return null;
        var lines = SourcePanel.ReadLines(spot.File);
        if (lines == null)
            return null;
        // the same file (not the spot's own line: that is the declaration itself)
        if (FindDecl(lines, word, skipLine: spot.Line) is int ln)
            return (spot.File, ln);
        // imported: import { smoothstep } from './lib/ease'  ·  import { Hud } from 'bdv:csharp'
        foreach (var l in lines)
        {
            string? mod = null;
            var m = ImportRx().Match(l);
            if (m.Success && m.Groups["names"].Value.Split(',').Select(n => n.Trim()).Any(n => n == word || n.EndsWith(" as " + word, StringComparison.Ordinal) || n == "type " + word))
            {
                mod = m.Groups["mod"].Value;
                var named = m.Groups["names"].Value.Split(',').Select(n => n.Trim()).First(n => n == word || n.EndsWith(" as " + word, StringComparison.Ordinal) || n == "type " + word);
                if (named.Contains(" as ", StringComparison.Ordinal))
                    word = named[..named.IndexOf(" as ", StringComparison.Ordinal)].Trim();
            }
            else if (DefaultImportRx().Match(l) is { Success: true } d && d.Groups["name"].Value == word)
                mod = d.Groups["mod"].Value;
            if (mod == null)
                continue;
            if (mod.StartsWith('.') && ResolveModule(spot.File, mod) is { } target && SourcePanel.ReadLines(target) is { } tl)
                return FindDecl(tl, word, skipLine: 0) is int tln ? (target, tln) : (target, 1);
            break;   // 'bdv', 'bdv:csharp': a C# type (below)
        }
        // a class of the project (TS or C#) or of the engine
        return SourceIndex.FindType(s, word) ?? SourceIndex.FindType(s, word + "Attribute");   // @Export → ExportAttribute
    }

    /// <summary>Hover text: the declaration's line and where it is.</summary>
    public static string? Hover(EditorShell s, SourceSpot spot)
    {
        var at = Definition(s, spot);
        if (at == null)
            return null;
        var (file, line) = at.Value;
        var text = SourcePanel.ReadLines(file) is { } l && line >= 1 && line <= l.Length ? l[line - 1].Trim() : spot.Word;
        if (text.Length > 160)
            text = text[..160] + "…";
        var where = FeatureUi.Where(s, file, line);
        return $"{text}\n\n{(EngineSourcePaths.Relative(where) is { } engineFile ? "engine: " + engineFile : where)}";
    }

    /// <summary>The 1-based line declaring <paramref name="name"/> in a TS file: a function / class / enum / interface /
    /// type / const / let / var, else a class member (method <c>Name(…) {</c>, field <c>Name = …</c> / <c>Name: T</c>).</summary>
    public static int? FindDecl(string[] lines, string name, int skipLine)
    {
        var n = Regex.Escape(name);
        var top = new Regex($@"\b(?:function\*?|class|enum|interface|type|const|let|var|namespace)\s+{n}\b");
        var member = new Regex($@"^\s*(?:@[\w.]+(?:\([^)]*\))?\s+)*{Modifiers}{n}\s*(?:<[^>]*>)?\s*(?:\(.*\)\s*(?::[^={{]+)?\{{.*$|[?!]?\s*[:=])");
        for (int i = 0; i < lines.Length; i++)
            if (i + 1 != skipLine && top.IsMatch(StripComment(lines[i])))
                return i + 1;
        for (int i = 0; i < lines.Length; i++)
            if (i + 1 != skipLine && member.IsMatch(StripComment(lines[i])))
                return i + 1;
        return null;
    }

    private static string StripComment(string l)
    {
        var t = l.TrimStart();
        if (t.StartsWith("//", StringComparison.Ordinal) || t.StartsWith('*') || t.StartsWith("/*", StringComparison.Ordinal))
            return "";
        return l;
    }

    [GeneratedRegex(@"^\s*(?:@[\w.]+(?:\([^)]*\))?\s*)*(?<mods>(?:(?:export|default|declare|abstract|const)\s+)*)(?<kind>class|interface|enum|type|function\*?|const|let|var|namespace)\s+(?<name>[A-Za-z_$][\w$]*)")]
    private static partial Regex TopRx();
    [GeneratedRegex(@"^\s*(?<decos>(?:@[\w.]+(?:\([^)]*\))?\s*)*)(?<mods>(?:(?:public|private|protected|static|override|readonly|async|abstract|declare|accessor|get|set)\s+)*)(?<name>#?[A-Za-z_$][\w$]*)\s*(?<rest>[(<]|[?!]?\s*[:=;])")]
    private static partial Regex MemberRx();

    /// <summary>The Code panel's Outline for a TypeScript file: top-level declarations and class members, with the
    /// same row shape as the C# outline (name, kind, line, endLine, depth, modifiers).</summary>
    public static System.Text.Json.Nodes.JsonArray Outline(string[] lines)
    {
        var rows = new System.Text.Json.Nodes.JsonArray();
        int depth = 0;
        bool inBlock = false, inTemplate = false;
        System.Text.Json.Nodes.JsonObject? cls = null;
        int clsDepth = -1;
        for (int i = 0; i < lines.Length; i++)
        {
            var code = CodeOnly(lines[i], ref inBlock, ref inTemplate);
            if (code.Trim().Length > 0)
            {
                if (depth == 0 && TopRx().Match(code) is { Success: true } t)
                {
                    var kind = t.Groups["kind"].Value.TrimEnd('*') switch
                    {
                        "function" => "method",
                        "let" or "var" => "field",
                        var k => k
                    };
                    var row = new System.Text.Json.Nodes.JsonObject { ["name"] = t.Groups["name"].Value + (kind == "method" ? "()" : ""), ["kind"] = kind, ["line"] = i + 1, ["depth"] = 0, ["modifiers"] = t.Groups["mods"].Value.Trim() };
                    rows.Add(row);
                    if (kind == "class")
                    {
                        cls = row;
                        clsDepth = depth;
                    }
                }
                else if (cls != null && depth == clsDepth + 1 && MemberRx().Match(code) is { Success: true } m && m.Groups["name"].Value is not ("if" or "for" or "while" or "switch" or "return"))
                {
                    var name = m.Groups["name"].Value;
                    var decos = string.Join(" ", Regex.Matches(m.Groups["decos"].Value, @"@[\w.]+").Select(x => x.Value));   // @Export (its arguments left out)
                    var mods = (decos + " " + m.Groups["mods"].Value.Trim()).Trim();
                    bool call = m.Groups["rest"].Value is "(" or "<";
                    var kind = name == "constructor" ? "constructor" : mods.Contains("get") || mods.Contains("set") ? "property" : call ? "method" : "field";
                    if (name.StartsWith('#'))
                        mods = ("private " + mods).Trim();
                    rows.Add(new System.Text.Json.Nodes.JsonObject { ["name"] = name + (call ? "()" : ""), ["kind"] = kind, ["line"] = i + 1, ["depth"] = 1, ["modifiers"] = mods });
                }
            }
            foreach (var c in code)
            {
                if (c == '{')
                    depth++;
                else if (c == '}')
                {
                    depth = Math.Max(0, depth - 1);
                    if (cls != null && depth == clsDepth)
                    {
                        cls["endLine"] = i + 1;
                        cls = null;
                        clsDepth = -1;
                    }
                }
            }
        }
        return rows;
    }

    /// <summary>A line with its strings, template literals and comments blanked (for brace counting and matching).</summary>
    private static string CodeOnly(string line, ref bool inBlock, ref bool inTemplate)
    {
        var sb = new System.Text.StringBuilder(line.Length);
        for (int p = 0; p < line.Length; p++)
        {
            char c = line[p];
            if (inBlock)
            {
                if (c == '*' && p + 1 < line.Length && line[p + 1] == '/')
                {
                    inBlock = false;
                    p++;
                }
                sb.Append(' ');
                continue;
            }
            if (inTemplate)
            {
                if (c == '\\')
                {
                    p++;
                    sb.Append(' ');
                    continue;
                }
                if (c == '`')
                    inTemplate = false;
                sb.Append(' ');
                continue;
            }
            if (c == '/' && p + 1 < line.Length && line[p + 1] == '/')
                break;
            if (c == '/' && p + 1 < line.Length && line[p + 1] == '*')
            {
                inBlock = true;
                p++;
                sb.Append(' ');
                continue;
            }
            if (c == '`')
            {
                inTemplate = true;
                sb.Append(' ');
                continue;
            }
            if (c is '"' or '\'')
            {
                sb.Append(c);
                for (p++; p < line.Length && line[p] != c; p++)
                {
                    if (line[p] == '\\')
                        p++;
                    sb.Append(' ');
                }
                sb.Append(c);
                continue;
            }
            sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>A relative module specifier (<c>./lib/ease</c>, <c>../x.ts</c>) → the .ts file, or null.</summary>
    public static string? ResolveModule(string fromFile, string spec)
    {
        var dir = Path.GetDirectoryName(fromFile) ?? "";
        var basePath = Path.GetFullPath(Path.Combine(dir, spec));
        foreach (var cand in new[] { basePath, basePath + ".ts", Path.Combine(basePath, "index.ts"), basePath.EndsWith(".js", StringComparison.Ordinal) ? basePath[..^3] + ".ts" : "" })
            if (cand.Length > 0 && File.Exists(cand) && !Directory.Exists(cand))
                return cand;
        return null;
    }
}
