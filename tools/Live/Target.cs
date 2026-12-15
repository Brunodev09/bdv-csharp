using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace BdvLive;

/// <summary>What the live host compiles: a single-file sketch (<c>sketches/foo.cs</c>) or an SDK project
/// folder (<c>src/Examples/Netherreign</c>, compiled from its .cs files with the csproj's settings).</summary>
sealed class Target
{
    public required string Kind { get; init; }          // "sketch" | "project" | "web" | "none"
    public required string Path { get; init; }          // the .cs file, or the project directory ("" for none)
    public string? ProjectFile { get; init; }           // the .csproj (project targets)
    public required string AssemblyName { get; init; }
    public required string WorkingDirectory { get; init; }
    public CompileSettings Settings { get; private set; } = new();
    public List<string> Notes { get; } = new();

    public bool IsSketch => Kind == "sketch";
    /// <summary>A web game imported as an engine project (project.json <c>"kind": "web"</c>, docs/PROJECTS.md "Web games"):
    /// the game's TypeScript compiles with tsnet into obj/tsnet-web/ (TsWeb), then with the project's own C#.</summary>
    public bool IsWeb => Kind == "web";
    /// <summary>Web projects: the game's folder (project.json <c>"game"</c>).</summary>
    public string? WebGameDir { get; private set; }
    /// <summary>Web projects: the app args the project starts with (project.json <c>"args"</c>, e.g. <c>--quick dive</c>).</summary>
    public string WebArgs { get; private set; } = "";
    /// <summary>No project: an editor host started without a target shows the Project Manager. Nothing to compile or watch.</summary>
    public bool IsNone => Kind == "none";

    public static Target None(string cwd) => new() { Kind = "none", Path = "", AssemblyName = "", WorkingDirectory = cwd };

    /// <summary>Resolve a command-line target: a .cs file → sketch; a directory or .csproj → project.</summary>
    public static Target Resolve(string spec, string cwd)
    {
        var full = System.IO.Path.GetFullPath(spec, cwd);
        if (File.Exists(full) && full.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
        {
            var t = new Target
            {
                Kind = "sketch", Path = full, AssemblyName = System.IO.Path.GetFileNameWithoutExtension(full),
                WorkingDirectory = cwd,   // like `dotnet run sketches/x.cs`: paths resolve from where you started
            };
            t.Reload();
            return t;
        }
        string? proj = null;
        if (File.Exists(full) && full.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)) proj = full;
        else if (Directory.Exists(full))
        {
            var found = Directory.GetFiles(full, "*.csproj");
            if (found.Length == 1) proj = found[0];
            else if (found.Length > 1) throw new ArgumentException($"{spec}: several .csproj files — pass one explicitly");
        }
        if (proj == null) throw new ArgumentException($"{spec}: not a .cs sketch, a project folder or a .csproj");
        var dir = System.IO.Path.GetDirectoryName(proj)!;
        var pt = new Target
        {
            Kind = WebProjectJson(dir) != null ? "web" : "project", Path = dir, ProjectFile = proj,
            AssemblyName = System.IO.Path.GetFileNameWithoutExtension(proj),
            WorkingDirectory = dir,   // like `cd <project> && dotnet run`
        };
        pt.Reload();
        return pt;
    }

    /// <summary>Re-read settings (csproj / Directory.Build.props / #: directives).</summary>
    public void Reload()
    {
        Notes.Clear();
        Settings = IsNone ? new CompileSettings() : IsSketch ? SketchSettings() : ProjectSettings();
        if (IsWeb) ReadWebProject();
    }

    /// <summary>project.json of a web project (<c>"kind": "web"</c>), else null.</summary>
    public static System.Text.Json.Nodes.JsonObject? WebProjectJson(string dir)
    {
        var f = System.IO.Path.Combine(dir, "project.json");
        if (!File.Exists(f)) return null;
        try
        {
            var j = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(f), documentOptions: new System.Text.Json.JsonDocumentOptions
                { CommentHandling = System.Text.Json.JsonCommentHandling.Skip, AllowTrailingCommas = true }) as System.Text.Json.Nodes.JsonObject;
            return j?["kind"]?.GetValue<string>() == "web" ? j : null;
        }
        catch { return null; }
    }

    /// <summary>A web project: the game it points at, and the settings the generated C# compiles with (BdvWebGame.targets
    /// sets the same for dotnet build; the live host reads only the csproj's own properties).</summary>
    private void ReadWebProject()
    {
        var j = WebProjectJson(Path);
        var game = j?["game"]?.GetValue<string>() ?? ".";
        WebGameDir = System.IO.Path.GetFullPath(game, Path);
        WebArgs = j?["args"]?.GetValue<string>() ?? "";
        if (!Directory.Exists(WebGameDir)) Notes.Add($"project.json: the game folder {WebGameDir} does not exist");
        var s = Settings;
        s.LangVersion = "preview";
        s.Nullable = "disable";
        s.ImplicitUsings = false;
        s.AllowUnsafe = true;
        s.OutputExe = true;
        s.StartupObject ??= "BdvWebGame.__WebMain";
        foreach (var w in new[] { "CS0108", "CS0109", "CS0162", "CS0164", "CS0168", "CS0169", "CS0219", "CS0414", "CS0436", "CS0649", "CS0660", "CS0661", "CS0693", "CS1717", "CS1998", "CS4014", "CS8321", "CS8632", "CS9113" })
            if (!s.NoWarn.Contains(w)) s.NoWarn.Add(w);
    }

    /// <summary>Files whose change triggers a rebuild (sources + project files).</summary>
    public List<string> WatchFiles()
    {
        var files = SourceFiles();
        if (ProjectFile != null) files.Add(ProjectFile);
        foreach (var p in Settings.PropsFiles) files.Add(p);
        return files;
    }

    public List<string> SourceFiles()
    {
        if (IsNone) return new List<string>();
        if (IsSketch) return new List<string> { Path };
        var s = Settings;
        var result = new List<string>();
        if (s.EnableDefaultCompileItems)
        {
            foreach (var f in EnumerateCs(Path))
            {
                var rel = System.IO.Path.GetRelativePath(Path, f).Replace('\\', '/');
                if (s.Removes.Any(r => r.IsMatch(rel))) continue;
                result.Add(f);
            }
        }
        foreach (var inc in s.Includes)
        {
            foreach (var f in Glob(Path, inc))
                if (!result.Contains(f)) result.Add(f);
        }
        // [wyrdmark-kernel] the sibling libraries' sources (AddSourceProject): watched with the game's; LiveCompiler compiles each
        // library into its own assembly (files under Library.Dir), the rest into the game
        foreach (var lib in s.Libraries)
            foreach (var f in LibraryFiles(lib))
                if (!result.Contains(f)) result.Add(f);
        result.Sort(StringComparer.Ordinal);
        return result;
    }

    /// <summary>[wyrdmark-kernel] The .cs files of a referenced library project (its own Compile Remove / Include).</summary>
    public static List<string> LibraryFiles(Library lib)
    {
        var result = new List<string>();
        var ls = lib.Settings;
        if (ls.EnableDefaultCompileItems)
            foreach (var f in EnumerateCs(lib.Dir))
            {
                var rel = System.IO.Path.GetRelativePath(lib.Dir, f).Replace('\\', '/');
                if (ls.Removes.Any(r => r.IsMatch(rel))) continue;
                result.Add(f);
            }
        foreach (var inc in ls.Includes) foreach (var f in Glob(lib.Dir, inc)) if (!result.Contains(f)) result.Add(f);
        result.Sort(StringComparer.Ordinal);
        return result;
    }

    private static IEnumerable<string> EnumerateCs(string root)
    {
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var d = stack.Pop();
            IEnumerable<string> files, dirs;
            try { files = Directory.EnumerateFiles(d, "*.cs"); dirs = Directory.EnumerateDirectories(d); }
            catch { continue; }
            foreach (var f in files) yield return f;
            foreach (var sub in dirs)
            {
                var name = System.IO.Path.GetFileName(sub);
                if (name.StartsWith('.')) continue;
                if (d == root && (name is "bin" or "obj")) continue;
                // assets folders are often huge symlinked trees with no sources: skip symlinked dirs entirely
                try { if (new DirectoryInfo(sub).LinkTarget != null) continue; } catch { continue; }
                stack.Push(sub);
            }
        }
    }

    private static IEnumerable<string> Glob(string root, string pattern)
    {
        var rx = GlobRegex(pattern);
        foreach (var f in EnumerateCs(root))
        {
            var rel = System.IO.Path.GetRelativePath(root, f).Replace('\\', '/');
            if (rx.IsMatch(rel)) yield return f;
        }
    }

    internal static Regex GlobRegex(string pattern)
    {
        var p = pattern.Replace('\\', '/').Trim();
        if (p.StartsWith("./")) p = p[2..];
        var sb = new System.Text.StringBuilder("^");
        for (int i = 0; i < p.Length; i++)
        {
            char c = p[i];
            if (c == '*' && i + 1 < p.Length && p[i + 1] == '*')
            {
                i++;
                if (i + 1 < p.Length && p[i + 1] == '/') { i++; sb.Append("(?:.*/)?"); }
                else sb.Append(".*");
            }
            else if (c == '*') sb.Append("[^/]*");
            else if (c == '?') sb.Append("[^/]");
            else sb.Append(Regex.Escape(c.ToString()));
        }
        sb.Append('$');
        return new Regex(sb.ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    // ── settings ────────────────────────────────────────────────────────────

    private CompileSettings SketchSettings()
    {
        // File-based app defaults (dotnet run file.cs): Exe, ImplicitUsings + Nullable enabled.
        var s = new CompileSettings { OutputExe = true, ImplicitUsings = true, Nullable = "enable", AllowUnsafe = true };
        foreach (var line in File.ReadLines(Path))
        {
            var t = line.TrimStart();
            if (!t.StartsWith("#:")) { if (t.Length == 0 || t.StartsWith("//")) continue; else break; }
            var m = Regex.Match(t, @"^#:(\w+)\s+(.*)$");
            if (!m.Success) continue;
            string kind = m.Groups[1].Value, val = m.Groups[2].Value.Trim();
            switch (kind)
            {
                case "property":
                    var kv = val.Split('=', 2);
                    if (kv.Length == 2) ApplyProperty(s, kv[0].Trim(), kv[1].Trim());
                    break;
                case "project":
                    // the engine, or one of its layers / plugins built next to the host (BdvEngine.Editor,
                    // BdvEngine.WebCompat …)
                    var projectPath = val.Replace('\\', '/');
                    var projectName = System.IO.Path.GetFileNameWithoutExtension(projectPath);
                    var engineProjectPath = "BdvEngine/BdvEngine.csproj";
                    bool theEngine = projectPath.EndsWith(engineProjectPath, StringComparison.OrdinalIgnoreCase);
                    bool engineProject = theEngine || RunLoadContext.EngineLayer(projectName) != null;
                    if (!engineProject)
                        Notes.Add($"#:project {val} ignored — only the engine is referenced (prebuilt)");
                    break;
                case "package":
                    Notes.Add($"#:package {val} ignored — the live host has no package restore");
                    break;
            }
        }
        return s;
    }

    private CompileSettings ProjectSettings()
    {
        _sourceProjects.Clear(); _libraries.Clear();   // [wyrdmark-kernel] (a reload reads the referenced libraries again)
        var s = new CompileSettings();
        // Directory.Build.props files from the root down, then the project (later wins).
        var props = new List<string>();
        for (var d = new DirectoryInfo(Path); d != null; d = d.Parent)
        {
            var p = System.IO.Path.Combine(d.FullName, "Directory.Build.props");
            if (File.Exists(p)) props.Insert(0, p);
        }
        s.PropsFiles.AddRange(props);
        foreach (var p in props) ReadProject(s, p);
        ReadProject(s, ProjectFile!);
        return s;
    }

    private void ReadProject(CompileSettings s, string file)
    {
        XDocument doc;
        try { doc = XDocument.Load(file); }
        catch (Exception e) { Notes.Add($"{file}: {e.Message}"); return; }
        foreach (var pg in doc.Descendants().Where(e => e.Name.LocalName == "PropertyGroup"))
        {
            if (Cond(pg.Attribute("Condition")?.Value, file) != true) continue;   // [malleus-fauna] Exists() conditions
            foreach (var prop in pg.Elements())
            {
                if (prop.Attribute("Condition") != null) continue;
                ApplyProperty(s, prop.Name.LocalName, prop.Value.Trim());
            }
        }
        foreach (var ig in doc.Descendants().Where(e => e.Name.LocalName == "ItemGroup"))
        {
            if (Cond(ig.Attribute("Condition")?.Value, file) != true) continue;   // [malleus-fauna] Exists() conditions
            foreach (var item in ig.Elements())
            {
                string name = item.Name.LocalName;
                if (name == "Compile")
                {
                    foreach (var r in Split(item.Attribute("Remove")?.Value)) s.Removes.Add(GlobRegex(r));
                    foreach (var inc in Split(item.Attribute("Include")?.Value)) s.Includes.Add(inc);
                }
                else if (name == "Using")
                {
                    // <Using Include="X" [Static="true"] [Alias="A"] /> and <Using Remove="X" /> — MSBuild's GlobalUsings.g.cs
                    bool isStatic = (item.Attribute("Static")?.Value ?? "").Equals("true", StringComparison.OrdinalIgnoreCase);
                    var alias = item.Attribute("Alias")?.Value?.Trim();
                    foreach (var inc in Split(item.Attribute("Include")?.Value))
                        s.Usings.Add(new GlobalUsing(inc, isStatic, string.IsNullOrEmpty(alias) ? null : alias));
                    foreach (var rem in Split(item.Attribute("Remove")?.Value)) s.UsingRemoves.Add(rem);
                }
                else if (name == "InternalsVisibleTo")   // [wyrdmark-kernel]
                {
                    foreach (var inc in Split(item.Attribute("Include")?.Value)) if (!s.InternalsVisibleTo.Contains(inc)) s.InternalsVisibleTo.Add(inc);
                }
                else if (name == "PackageReference")
                    Notes.Add($"PackageReference {item.Attribute("Include")?.Value} not available in the live host");
                else if (name == "ProjectReference")
                {
                    var inc = item.Attribute("Include")?.Value ?? "";
                    // (2026-11-17) an engine layer built next to the host (BdvEngine.Steam) is referenced: RunLoadContext.EngineLayer
                    var layer = System.IO.Path.GetFileNameWithoutExtension(inc.Replace('\\', '/'));
                    if (!inc.Replace('\\', '/').EndsWith("BdvEngine/BdvEngine.csproj", StringComparison.OrdinalIgnoreCase)
                        && RunLoadContext.EngineLayer(layer) == null && !AddSourceProject(s, file, inc))
                        Notes.Add($"ProjectReference {inc} ignored — only the engine, its layers next to the host and sibling game libraries are referenced");
                }
            }
        }
    }

    // [wyrdmark-kernel] A game split into a simulation library and its views (WYRDMARK: Wyrdmark → Wyrdmark.Sim, compiler-
    // enforced sim/view split; MALLEUS: Malleus → Malleus.Sim) references a sibling LIBRARY project. The live host compiles it
    // like MSBuild does: into its OWN in-memory assembly (its AssemblyName, its Compile items, usings, NoWarn, unsafe, its
    // InternalsVisibleTo, its own sibling libraries first), and the game references the image (LiveCompiler); the run loads
    // it from memory (RunLoadContext). Executable references (a dedicated server) stay out — the game must not need their types.
    private readonly HashSet<string> _sourceProjects = new(StringComparer.Ordinal);
    private bool AddSourceProject(CompileSettings s, string fromFile, string include)
    {
        if (!fromFile.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)) return false;
        var path = System.IO.Path.GetFullPath(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(fromFile) ?? ".", include.Replace('\\', '/')));
        if (!File.Exists(path)) return false;
        var known = s.Libraries.FirstOrDefault(l => l.ProjectFile == path) ?? _libraries.FirstOrDefault(l => l.ProjectFile == path);
        if (known != null) { if (!s.Libraries.Contains(known)) s.Libraries.Add(known); return true; }
        if (!_sourceProjects.Add(path)) return true;   // (a reference cycle: MSBuild refuses it too)
        var dir = System.IO.Path.GetDirectoryName(path)!;
        var sub = new CompileSettings { OutputExe = false };   // (an SDK project without OutputType is a library)
        for (var d = new DirectoryInfo(dir); d != null; d = d.Parent)
        {
            var props = System.IO.Path.Combine(d.FullName, "Directory.Build.props");
            if (File.Exists(props)) sub.PropsFiles.Insert(0, props);
        }
        foreach (var props in sub.PropsFiles) ReadProject(sub, props);
        ReadProject(sub, path);
        if (sub.OutputExe) { Notes.Add($"ProjectReference {include}: an executable — not compiled into the game"); return true; }
        var lib = new Library(sub.AssemblyName ?? System.IO.Path.GetFileNameWithoutExtension(path), dir, path, sub);
        foreach (var dep in sub.Libraries) if (!s.Libraries.Contains(dep)) s.Libraries.Add(dep);   // dependencies first
        s.Libraries.Add(lib);
        _libraries.Add(lib);
        Notes.Add($"ProjectReference {include}: compiled as its own assembly '{lib.Name}'");
        return true;
    }
    private readonly List<Library> _libraries = new();

    // [malleus-fauna] MSBuild `Exists('path')` / `!Exists('path')` group conditions (path relative to the project file) are
    // evaluated, so a project can compile a file only where an optional folder is present (MALLEUS: Bees/BeeSnag.cs needs
    // Roads/). Any other condition still skips its group, as before. null = no condition (true); null result = unknown.
    private static readonly Regex ExistsCond = new(@"^\s*(!?)\s*Exists\(\s*'([^']*)'\s*\)\s*$", RegexOptions.Compiled);
    internal static bool? Cond(string? condition, string projectFile)
    {
        if (condition == null) return true;
        var m = ExistsCond.Match(condition);
        if (!m.Success) return null;
        var p = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(projectFile) ?? ".", m.Groups[2].Value.Replace('\\', '/'));
        bool e = File.Exists(p) || Directory.Exists(p);
        return m.Groups[1].Value == "!" ? !e : e;
    }

    private static IEnumerable<string> Split(string? v) =>
        string.IsNullOrWhiteSpace(v) ? Array.Empty<string>() : v.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static void ApplyProperty(CompileSettings s, string name, string value)
    {
        string StripSelf(string v, string self) => Regex.Replace(v, @"\$\(" + self + @"\)", "", RegexOptions.IgnoreCase);
        bool True(string v) => v.Equals("true", StringComparison.OrdinalIgnoreCase) || v.Equals("enable", StringComparison.OrdinalIgnoreCase);
        switch (name)
        {
            case "LangVersion": s.LangVersion = value; break;
            case "Nullable": s.Nullable = value; break;
            case "ImplicitUsings": s.ImplicitUsings = True(value); break;
            case "AllowUnsafeBlocks": s.AllowUnsafe = True(value); break;
            case "OutputType": s.OutputExe = !value.Equals("Library", StringComparison.OrdinalIgnoreCase); break;
            case "AssemblyName": s.AssemblyName = value; break;
            case "StartupObject": s.StartupObject = value.Length > 0 ? value : null; break;
            case "TreatWarningsAsErrors": s.WarningsAsErrors = True(value); break;
            case "EnableDefaultCompileItems": s.EnableDefaultCompileItems = True(value); break;
            case "NoWarn":
                foreach (var w in Split(StripSelf(value, "NoWarn").Replace(',', ';'))) s.NoWarn.Add(Normalize(w));
                break;
            case "DefineConstants":
                foreach (var d in Split(StripSelf(value, "DefineConstants"))) s.Defines.Add(d);
                break;
        }
        static string Normalize(string w) => int.TryParse(w, out var n) ? $"CS{n:0000}" : w.ToUpperInvariant();
    }
}

sealed class CompileSettings
{
    public string? LangVersion;
    public string Nullable = "disable";
    public bool ImplicitUsings;
    public bool AllowUnsafe;
    public bool OutputExe = true;
    public string? AssemblyName;
    /// <summary><c>&lt;StartupObject&gt;</c>: the class whose Main is the entry point (web projects: <c>BdvWebGame.__WebMain</c>).</summary>
    public string? StartupObject;
    public bool WarningsAsErrors;
    public bool EnableDefaultCompileItems = true;
    public List<string> NoWarn = new();
    public List<string> Defines = new();
    public List<Regex> Removes = new();
    public List<string> Includes = new();
    public List<string> PropsFiles = new();
    /// <summary><c>&lt;Using&gt;</c> items (after the SDK's implicit ones when <see cref="ImplicitUsings"/> is on).</summary>
    public List<GlobalUsing> Usings = new();
    public List<string> UsingRemoves = new();
    /// <summary>[wyrdmark-kernel] Referenced sibling library projects, dependencies first (Target.AddSourceProject).</summary>
    public List<Library> Libraries = new();
    /// <summary>[wyrdmark-kernel] <c>&lt;InternalsVisibleTo Include="X" /&gt;</c> items (MSBuild writes the assembly attributes).</summary>
    public List<string> InternalsVisibleTo = new();

    /// <summary>The SDK's implicit usings for Microsoft.NET.Sdk console apps.</summary>
    public static readonly string[] SdkImplicitUsings =
        { "System", "System.Collections.Generic", "System.IO", "System.Linq", "System.Net.Http", "System.Threading", "System.Threading.Tasks" };

    /// <summary>What MSBuild writes to obj/…/GlobalUsings.g.cs: the implicit usings (when enabled) plus the project's
    /// <c>&lt;Using&gt;</c> items, minus <c>&lt;Using Remove&gt;</c>, without duplicates. Empty: no file.</summary>
    public string GlobalUsingsText()
    {
        var all = new List<GlobalUsing>();
        if (ImplicitUsings) all.AddRange(SdkImplicitUsings.Select(n => new GlobalUsing(n, false, null)));
        all.AddRange(Usings);
        var sb = new System.Text.StringBuilder();
        var seen = new HashSet<GlobalUsing>();
        foreach (var u in all)
        {
            if (UsingRemoves.Contains(u.Name) || !seen.Add(u)) continue;
            var name = u.Name.StartsWith("global::", StringComparison.Ordinal) ? u.Name : "global::" + u.Name;
            sb.Append(u.Alias != null ? $"global using {u.Alias} = {name};\n" : u.Static ? $"global using static {name};\n" : $"global using {name};\n");
        }
        return sb.ToString();
    }
}

/// <summary>A <c>&lt;Using Include="…" Static="…" Alias="…"/&gt;</c> item.</summary>
sealed record GlobalUsing(string Name, bool Static, string? Alias);

/// <summary>[wyrdmark-kernel] A referenced library project compiled from its sources into its own assembly.</summary>
sealed class Library(string name, string dir, string projectFile, CompileSettings settings)
{
    public string Name { get; } = name;
    public string Dir { get; } = dir;
    public string ProjectFile { get; } = projectFile;
    public CompileSettings Settings { get; } = settings;
}
