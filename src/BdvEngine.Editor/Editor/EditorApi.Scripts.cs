using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace BdvEngine.Editor;

// HTTP endpoints about scripts (C# and TypeScript alike: a TS script compiles to a real C# class), same conventions as
// EditorApi.cs:
//   exports?path=&script=      a node's scripts with their [Export]/@Export rows as the Inspector shows them: type, kind,
//                              range, step, group, tooltip, enum names, widget, value (and its file form), overridden
//   exports?res=res://…        the same for a data resource file (a C# or TS Resource class); &inspect=1 shows it
//   build                      the host's current build and its errors/warnings parsed the way the Console links them
//                              (C# file.cs(l,c) and TypeScript scripts/X.ts(l,c): error TS…), resolved to files
//   scriptsource?type=Door     where a script/resource class is declared (the .ts for a TS class, never obj/tsnet)
public sealed partial class EditorApi
{
    private const string ScriptsHelp =
        "exports?path=&script= | ?res=res://…&inspect=1  build  scriptsource?type=&show=1  source?type=&show=1";

    private JsonObject? Scripting(string cmd, IDictionary<string, string> q)
    {
        switch (cmd)
        {
            case "exports":
                {
                    if (Q(q, "res") is { } res)
                    {
                        var r = global::BdvEngine.Resources.Load(ProjectPaths.Canonical(res));
                        if (Q(q, "inspect") is "1" or "true")
                        {
                            _s.InspectObject(r);
                            _s.Inspector.Focus();
                        }   // show it in the Inspector
                        return new JsonObject { ["res"] = ProjectPaths.Canonical(res), ["scripts"] = new JsonArray(ScriptJson(r, null, "resource")) };
                    }
                    var n = Node(q);
                    var want = Q(q, "script");
                    var arr = new JsonArray();
                    foreach (var sc in _s.Model.Scripts(n))
                    {
                        if (sc.Kind == ScriptKind.Component && want == null)
                            continue;
                        var t = sc.Instance.GetType();
                        if (want != null && t.Name != want && ClassDB.NameOf(t) != want)
                            continue;
                        arr.Add(ScriptJson(sc.Instance, n, sc.Kind.ToString().ToLowerInvariant()));
                    }
                    if (want != null && arr.Count == 0)
                        throw new ArgumentException($"{n.Name} has no script {want}");
                    return new JsonObject { ["path"] = NodePaths.PathOf(n), ["mode"] = _s.PlayState.ToString().ToLowerInvariant(), ["scripts"] = arr };
                }
            case "build":
                {
                    var b = _s.Host?.BuildInfo() as JsonObject;
                    return new JsonObject
                    {
                        ["hosted"] = _s.Host != null,
                        ["id"] = b?["id"]?.DeepClone(),
                        ["buildOk"] = b?["ok"]?.DeepClone(),
                        ["compiling"] = b?["compiling"]?.DeepClone(),
                        ["ms"] = b?["ms"]?.DeepClone(),
                        ["errors"] = Diagnostics(b?["errors"] as JsonArray, "error"),
                        ["warnings"] = Diagnostics(b?["warnings"] as JsonArray, "warning"),
                        ["consoleErrors"] = _s.Console.ErrorCount,
                        ["raw"] = b?.DeepClone(),
                    };
                }
            case "scriptsource":
                return TypeSource(Q(q, "type") ?? throw new ArgumentException("type= is required"), Q(q, "show") is "1" or "true");
            default:
                return null;
        }
    }

    /// <summary>A script (or resource) and its export rows.</summary>
    private JsonObject ScriptJson(object target, SimObject? node, string kind)
    {
        var t = target.GetType();
        var rows = new JsonArray();
        foreach (var m in _s.Model.Members(t))
        {
            if (m.Export is not { } e)
                continue;
            rows.Add(ExportJsonRow(e, m, target, node));
        }
        var j = new JsonObject
        {
            ["type"] = ClassDB.NameOf(t),
            ["fullName"] = t.FullName,
            ["kind"] = kind,
            ["tool"] = target is NodeScript ns ? ns.IsTool : null,
            ["exports"] = rows,
        };
        if (SourceIndex.FindType(_s, t.Name) is { } at)
        {
            j["source"] = new JsonObject { ["file"] = at.File, ["relative"] = CreationSites.Relative(at.File, _s.ProjectRoot), ["line"] = at.Line };
            j["language"] = at.File.EndsWith(".ts", StringComparison.OrdinalIgnoreCase) ? "typescript" : "csharp";
        }
        return j;
    }

    private JsonObject ExportJsonRow(ExportInfo e, MemberDesc m, object target, SimObject? node)
    {
        object? value = null;
        string? error = null;
        try
        {
            value = e.GetValue(target);
        }
        catch (Exception ex) { error = (ex.InnerException ?? ex).Message; }
        JsonNode? file = null;
        try
        {
            file = e.GetJson(target, node);
        }
        catch { }
        bool overridden = false;
        try
        {
            overridden = node != null && _s.Model.IsOverridden(node, target, m);
        }
        catch { }
        var j = new JsonObject
        {
            ["name"] = e.Name,
            ["key"] = e.Key,
            ["label"] = m.Label,
            ["type"] = ReflectionEditorModel.ShortType(e.Type),
            ["clrType"] = e.Type.FullName,
            ["kind"] = e.Kind.ToString(),
            ["elementType"] = e.ElementType != null ? ReflectionEditorModel.ShortType(e.ElementType) : null,
            ["min"] = e.Min,
            ["max"] = e.Max,
            ["step"] = e.Step > 0 ? e.Step : null,
            ["group"] = e.Group,
            ["tooltip"] = e.Tooltip,
            ["hint"] = e.Attribute.Hint,
            ["enumNames"] = e.EnumNames != null ? new JsonArray(e.EnumNames.Select(x => (JsonNode)x).ToArray()) : null,
            ["flags"] = e.IsFlags ? true : null,
            ["resourceKind"] = m.ResourceKind,
            ["widget"] = WidgetOf(e),
            ["readOnly"] = e.ReadOnly || !m.CanWrite,
            ["value"] = MemberPath.ToJson(value),
            ["file"] = file,
            ["isDefault"] = error == null && e.IsDefault(target),
            ["overridden"] = overridden ? true : null,
            ["error"] = error,
        };
        return j;
    }

    /// <summary>The Inspector widget an export gets (ObjectInspector.ExportWidget / Widget).</summary>
    private static string WidgetOf(ExportInfo e) => e.Kind switch
    {
        ExportKind.Node => "node-picker",
        ExportKind.Resource => "resource-picker",
        ExportKind.Array => "list",
        ExportKind.Enum => e.IsFlags ? "flags" : "combo",
        ExportKind.Bool => "checkbox",
        ExportKind.Int or ExportKind.Float or ExportKind.Double => e.Min != null && e.Max != null ? "slider" : "drag",
        ExportKind.String => e.Attribute.Hint == "multiline" ? "multiline" : e.Attribute.Hint?.StartsWith("file:", StringComparison.Ordinal) == true ? "path-picker" : "text",
        ExportKind.Color => "color",
        ExportKind.Vector3 or ExportKind.Vector4 when e.Attribute.Hint == "color" => "color",
        ExportKind.Vector2 or ExportKind.Vector3 or ExportKind.Vector4 or ExportKind.Quaternion => "vector",
        _ => "none",
    };

    [GeneratedRegex(@"\b(?<sev>error|warning)\s+(?<code>[A-Z]+\d+)\s*:\s*(?<msg>.*)$")]
    private static partial Regex DiagCodeRx();

    /// <summary>Build messages as the Console sees them: the location it links to, resolved to a file.</summary>
    private JsonArray Diagnostics(JsonArray? lines, string severity)
    {
        var arr = new JsonArray();
        if (lines == null)
            return arr;
        foreach (var l in lines)
        {
            var text = l?.ToString() ?? "";
            var (file, line, col, _) = ConsolePanel.Diagnose(text);
            var resolved = file != null ? _s.ResolveSource(file) : null;
            var m = DiagCodeRx().Match(text);
            arr.Add(new JsonObject
            {
                ["text"] = text,
                ["severity"] = m.Success ? m.Groups["sev"].Value : severity,
                ["code"] = m.Success ? m.Groups["code"].Value : null,
                ["message"] = m.Success ? m.Groups["msg"].Value : null,
                ["file"] = file,
                ["resolved"] = resolved,
                ["relative"] = resolved != null ? CreationSites.Relative(resolved, _s.ProjectRoot) : null,
                ["line"] = file != null ? line : null,
                ["col"] = file != null ? col : null,
                ["link"] = resolved != null,
            });
        }
        return arr;
    }

    /// <summary>Where a class is declared (what the Inspector's "Find source" opens); <paramref name="show"/> opens it in Source.</summary>
    private JsonObject TypeSource(string name, bool show)
    {
        Type? t = null;
        try
        {
            t = ClassDB.FindType(name);
        }
        catch { }
        var at = SourceIndex.FindType(_s, t?.Name ?? name) ?? throw new ArgumentException($"no source found for {name}");
        if (show)
        {
            if (t != null)
                _s.Source.ShowType(t);
            else
                _s.Source.Show(at.File, at.Line);
            _s.Source.Focus();
        }
        var lines = SourcePanel.ReadLines(at.File);
        return new JsonObject
        {
            ["type"] = name,
            ["fullName"] = t?.FullName,
            ["file"] = at.File,
            ["relative"] = CreationSites.Relative(at.File, _s.ProjectRoot),
            ["line"] = at.Line,
            ["text"] = lines != null && at.Line <= lines.Length ? lines[at.Line - 1] : null,
            ["language"] = at.File.EndsWith(".ts", StringComparison.OrdinalIgnoreCase) ? "typescript" : "csharp",
            ["panel"] = show ? new JsonObject { ["file"] = _s.Source.File, ["line"] = _s.Source.Line } : null,
        };
    }
}
