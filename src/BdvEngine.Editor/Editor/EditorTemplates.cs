using System.Text;

namespace BdvEngine.Editor;

/// <summary>"New Scene / New Script / New Resource" templates. Content is plain text the user (or Claude) edits
/// afterwards; a new script lands in the project folder, so the editor host compiles it on the spot.</summary>
public static class EditorTemplates
{
    public static string Identifier(string name)
    {
        var sb = new StringBuilder();
        bool upper = true;
        foreach (var c in name)
        {
            if (char.IsLetterOrDigit(c))
            {
                sb.Append(upper ? char.ToUpperInvariant(c) : c);
                upper = false;
            }
            else
                upper = true;
        }
        if (sb.Length == 0 || char.IsDigit(sb[0]))
            sb.Insert(0, '_');
        return sb.ToString();
    }

    public static readonly IReadOnlyList<TemplateInfo> Defaults = new List<TemplateInfo>
    {
        new("scene", "Scene", ".scene.json", "new_scene", "scenes", name => $$"""
            {
              "version": 1,
              "environment": { "sky": "#7089B5", "ambient": "#4C4C5B",
                               "sun": { "direction": {"x":-0.5,"y":-1,"z":-0.35}, "color": "#F2EDDB" } },
              "materials": [
                { "name": "{{name}}_ground", "shading": "Lit", "color": "#5A6B4A" },
                { "name": "{{name}}_box", "shading": "Pbr", "color": "#C8A060", "metallic": 0, "roughness": 0.6 }
              ],
              "nodes": [
                { "name": "ground", "mesh": { "primitive": "plane", "size": 20 }, "material": "{{name}}_ground" },
                { "name": "box", "position": {"x":0,"y":0.5,"z":0}, "mesh": { "primitive": "cube" }, "material": "{{name}}_box" },
                { "name": "lamp", "position": {"x":3,"y":4,"z":2},
                  "light": { "type": "Point", "color": "#FFE8C0", "intensity": 8, "range": 14 } }
              ]
            }

            """),
        new("script", "Script (behaviour)", ".cs", "NewBehaviour", "Scripts", name => $$"""
            using System.Numerics;
            using BdvEngine;

            /// <summary>{{Identifier(name)}} — attach with node.AddBehavior(new {{Identifier(name)}}()). Public fields show up in the
            /// editor's inspector (with [Range(min, max)] for a slider) and are saved with the scene.</summary>
            public sealed class {{Identifier(name)}} : BaseBehavior
            {
                [Range(0, 10)] public float Speed = 1f;
                public Vector3 Axis = Vector3.UnitY;

                public {{Identifier(name)}}() : base(new Data()) { }

                public override void Update(double dt)
                {
                    if (_owner == null) return;
                    _owner.Transform.Rotation += Axis * Speed * (float)dt;
                }

                private sealed class Data : IBehaviorData
                {
                    public string Name { get; set; } = "{{name}}";
                    public void SetFromJson(System.Text.Json.JsonElement json) { }
                }
            }

            """),
        new("material", "Material resource", ".material.json", "new_material", "materials", name => $$"""
            [
              { "name": "{{name}}", "shading": "Pbr", "color": "#B0B4BA", "metallic": 0.0, "roughness": 0.5 }
            ]

            """),
        new("resource", "Data resource", ".res.json", "new_resource", "data", name => $$"""
            {
              "type": "{{Identifier(name)}}",
              "values": {
                "speed": 1.0,
                "label": "{{name}}"
              }
            }

            """),
        new("prefab", "Prefab", ".prefab.json", "new_prefab", "prefabs", name => $$"""
            {
              "version": 1,
              "materials": [ { "name": "{{name}}_mat", "shading": "Lit", "color": "#8899AA" } ],
              "node": { "name": "{{name}}", "children": [
                { "name": "body", "position": {"x":0,"y":0.5,"z":0}, "mesh": { "primitive": "cube" }, "material": "{{name}}_mat" }
              ] }
            }

            """),
    };

    /// <summary><c>tools/templates</c> of the engine repository (what <c>tools/bdv new-*</c> uses), found by walking up
    /// from the project root, else from the editor host's and the engine's binaries (a project outside the repository);
    /// null when none is found.</summary>
    public static string? ToolsTemplateDir()
    {
        var starts = new List<string> { global::BdvEngine.Project.Root ?? EditorShell.Current?.ProjectRoot ?? Directory.GetCurrentDirectory(), AppContext.BaseDirectory };
        try
        {
            if (Path.GetDirectoryName(typeof(Engine).Assembly.Location) is { Length: > 0 } el)
                starts.Add(el);
        }
        catch { }
        foreach (var start in starts)
            for (var d = new DirectoryInfo(start); d != null; d = d.Parent)
            {
                var t = Path.Combine(d.FullName, "tools", "templates");
                if (Directory.Exists(Path.Combine(t, "files")))
                    return t;
            }
        return null;
    }

    /// <summary>The engine repository root (the folder holding <c>tools/templates</c>), or null.</summary>
    public static string? EngineRoot() => ToolsTemplateDir() is { } t ? Path.GetDirectoryName(Path.GetDirectoryName(t)) : null;

    /// <summary>A template that makes a NodeScript class, in C# or TypeScript.</summary>
    public static bool IsScript(TemplateInfo t) => t.Kind is "script" or "script-ts";
    /// <summary>A template that writes code the editor host compiles (a C# or TypeScript class).</summary>
    public static bool IsCode(TemplateInfo t) => t.Extension is ".cs" or ".ts";

    /// <summary>The same template in the other language (C# ⇄ TypeScript), when the model has one.</summary>
    public static TemplateInfo? OtherLanguage(TemplateInfo t, IEnumerable<TemplateInfo> all)
    {
        var kind = t.Kind.EndsWith("-ts", StringComparison.Ordinal) ? t.Kind[..^3] : t.Kind + "-ts";
        return all.FirstOrDefault(x => x.Kind == kind && x.Extension != t.Extension);
    }

    /// <summary>Is <paramref name="file"/> where tsnet compiles TypeScript scripts from (<c>scripts/**/*.ts</c>)?</summary>
    public static bool InTsScripts(string projectRoot, string file)
    {
        var rel = Path.GetRelativePath(projectRoot, Path.GetFullPath(file)).Replace('\\', '/');
        return rel.StartsWith("scripts/", StringComparison.Ordinal);
    }

    /// <summary>Does the project already have TypeScript scripts (a tsconfig.json or a <c>scripts/**/*.ts</c>)?</summary>
    public static bool UsesTypeScript(string projectRoot)
    {
        try
        {
            if (File.Exists(Path.Combine(projectRoot, "tsconfig.json")))
                return true;
            var scripts = Path.Combine(projectRoot, "scripts");
            return Directory.Exists(scripts) && Directory.EnumerateFiles(scripts, "*.ts", SearchOption.AllDirectories).Any(f => !f.EndsWith(".d.ts", StringComparison.Ordinal));
        }
        catch { return false; }
    }

    /// <summary>Make a project ready for TypeScript scripts, as <c>tools/bdv new-script --ts</c> does: a
    /// <c>tsconfig.json</c> from <c>tools/templates/files/tsconfig.json</c> (what VS Code and tsnet check: the engine's
    /// bdv.d.ts + the project's C# classes) and the csproj's <c>&lt;Import&gt;</c> of
    /// <c>tools/tsnet/BdvTsScripts.targets</c> (so <c>dotnet build</c> compiles the .ts files too; the editor host compiles
    /// them either way). Only what is missing is written. Returns one line per change; a problem starts with "!".</summary>
    public static List<string> EnsureTypeScript(string projectRoot)
    {
        var done = new List<string>();
        var tpl = ToolsTemplateDir();
        var engine = EngineRoot();
        if (tpl == null || engine == null)
        {
            done.Add("!engine repository not found (tools/templates): add tsconfig.json by hand (docs/PROJECTS.md)");
            return done;
        }
        var root = Path.GetFullPath(projectRoot).TrimEnd('/');
        // relative inside the engine repository (moves with it), absolute outside it, like tools/bdv
        var engineDir = (root + "/").StartsWith(engine.TrimEnd('/') + "/", StringComparison.Ordinal) ? Path.GetRelativePath(root, engine) : engine;
        try
        {
            var cfg = Path.Combine(root, "tsconfig.json");
            var src = Path.Combine(tpl, "files", "tsconfig.json");
            if (!File.Exists(cfg) && File.Exists(src))
            {
                File.WriteAllText(cfg, File.ReadAllText(src).Replace("__ENGINE_DIR__", engineDir));
                done.Add("created tsconfig.json");
            }
        }
        catch (Exception e) { done.Add($"!tsconfig.json: {e.Message}"); }
        try
        {
            var csproj = Directory.GetFiles(root, "*.csproj").OrderBy(f => f, StringComparer.Ordinal).FirstOrDefault();
            if (csproj != null)
            {
                var text = File.ReadAllText(csproj);
                int end = text.LastIndexOf("</Project>", StringComparison.Ordinal);
                if (!text.Contains("BdvTsScripts.targets", StringComparison.Ordinal) && end >= 0 && text[(end + "</Project>".Length)..].Trim().Length == 0)
                {
                    var import = Path.Combine(engineDir, "tools", "tsnet", "BdvTsScripts.targets");
                    text = text[..end] + "  <!-- TypeScript scripts (scripts/**/*.ts) compile to C# engine scripts before C# compiles (docs/PROJECTS.md \"Scripts in TypeScript\") -->\n"
                         + $"  <Import Project=\"{import}\" />\n\n</Project>\n";
                    File.WriteAllText(csproj, text);
                    done.Add($"added the TypeScript build step to {Path.GetFileName(csproj)}");
                }
            }
        }
        catch (Exception e) { done.Add($"!csproj: {e.Message}"); }
        return done;
    }

    /// <summary>The project's root namespace (csproj <c>RootNamespace</c>, else the folder name as an identifier).</summary>
    public static string ProjectNamespace()
    {
        var root = global::BdvEngine.Project.Root ?? EditorShell.Current?.ProjectRoot ?? Directory.GetCurrentDirectory();
        try
        {
            foreach (var csproj in Directory.GetFiles(root, "*.csproj"))
            {
                var m = System.Text.RegularExpressions.Regex.Match(File.ReadAllText(csproj), "<RootNamespace>(.*?)</RootNamespace>");
                if (m.Success)
                    return m.Groups[1].Value.Trim();
            }
        }
        catch { }
        return Identifier(Path.GetFileName(root.TrimEnd('/')));
    }

    /// <summary>A <c>.res.json</c> for an existing Resource type (only the type: every value starts at the class default).</summary>
    public static TemplateInfo DataResource(Type resourceType) =>
        new("resource", $"{ClassDB.NameOf(resourceType)} resource", ".res.json", "new_" + ClassDB.NameOf(resourceType).ToLowerInvariant(), "resources",
            _ => $"{{ \"type\": \"{ClassDB.NameOf(resourceType)}\" }}\n");

    /// <summary>Write a template to <paramref name="path"/> (never overwrites). Returns an error or null.</summary>
    public static string? Create(TemplateInfo t, string path)
    {
        try
        {
            if (File.Exists(path))
                return $"{path} already exists";
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            var name = Path.GetFileName(path);
            if (name.EndsWith(t.Extension, StringComparison.OrdinalIgnoreCase))
                name = name[..^t.Extension.Length];
            File.WriteAllText(path, t.Create(name).Replace("\r\n", "\n"));
            return null;
        }
        catch (Exception e) { return e.Message; }
    }
}
