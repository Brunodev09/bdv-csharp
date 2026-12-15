using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace BdvEngine.Editor;

/// <summary>A project the Project Manager lists.</summary>
public sealed class ProjectEntry
{
    /// <summary>The project folder (or a sketch .cs file): absolute, no trailing slash.</summary>
    public string Path = "";
    public string Name = "";
    /// <summary><c>standard</c> (project.json: scenes on disk, Play/Stop), <c>code</c> (a code-first game, inspected
    /// live), <c>web</c> (a web game imported with <c>tools/bdv import</c>: project.json <c>"kind": "web"</c> points at the
    /// game's folder) or <c>sketch</c> (one .cs file).</summary>
    public string Kind = "code";
    /// <summary>Web projects: the game's folder (project.json <c>"game"</c>).</summary>
    public string? GameDir;
    public string? Description;
    /// <summary>Game arguments the editor starts it with: the last ones used, else the csproj's
    /// <c>&lt;BdvEditorArgs&gt;</c>.</summary>
    public string Args = "";
    public DateTime? LastOpened;
    public bool Favorite;
    /// <summary>In the recent list (opened before); otherwise only found in a scan folder.</summary>
    public bool Known;
    /// <summary>A recent project whose folder is gone.</summary>
    public bool Missing;
    /// <summary>The Project Manager's picture of it, saved while it last ran in the editor (may not exist).</summary>
    public string ThumbFile => EditorSettings.ProjectFileBase(Path) + ".png";

    public string KindLabel => Kind switch { "standard" => "Standard", "sketch" => "Sketch", "web" => "Web game", _ => "Code-first" };

    public JsonObject ToJson() => new()
    {
        ["name"] = Name,
        ["path"] = Path,
        ["kind"] = Kind,
        ["args"] = Args,
        ["description"] = Description,
        ["gameDir"] = GameDir,
        ["lastOpened"] = LastOpened?.ToString("o"),
        ["favorite"] = Favorite,
        ["known"] = Known,
        ["missing"] = Missing,
        ["thumbnail"] = File.Exists(ThumbFile) ? ThumbFile : null,
    };
}

/// <summary>
/// The Project Manager's list: projects opened before (with their launch arguments, favourites) and the projects
/// found in scan folders (the engine's <c>src/Examples</c>, <c>~/BdvProjects</c>, any folder you add). Kept in
/// <c>~/.bdv-editor/projects.json</c>; nothing is written into a project.
/// A folder is a project when it has a .csproj that references BdvEngine and builds an executable; with a
/// <c>project.json</c> next to it, it is a standard project. A project can name its default editor arguments
/// (<c>&lt;BdvEditorArgs&gt;--quick --seed 7&lt;/BdvEditorArgs&gt;</c>) and a one-line <c>&lt;Description&gt;</c>
/// in its csproj (or <c>"description"</c> in project.json).
/// </summary>
public static class ProjectRegistry
{
    private sealed class Known
    {
        public string Path = "";
        public string? Args;
        public DateTime? LastOpened;
        public bool Favorite;
    }

    private static List<Known>? _known;
    private static readonly List<string> _scanFolders = new();
    private static readonly HashSet<string> _hidden = new(StringComparer.Ordinal);
    private static string? _newProjectDir;
    private static bool _loaded;

    public static string FilePath => System.IO.Path.Combine(EditorSettings.Dir, "projects.json");

    // ═════════════════════════════════════════════════════════════════════
    //  storage
    // ═════════════════════════════════════════════════════════════════════

    private static void EnsureLoaded()
    {
        if (_loaded)
            return;
        _loaded = true;
        _known = new List<Known>();
        try
        {
            if (!File.Exists(FilePath))
                return;
            var j = JsonNode.Parse(File.ReadAllText(FilePath))!.AsObject();
            if (j["projects"] is JsonArray ps)
                foreach (var p in ps.OfType<JsonObject>())
                {
                    var path = p["path"]?.GetValue<string>();
                    if (string.IsNullOrEmpty(path))
                        continue;
                    DateTime? at = DateTime.TryParse(p["lastOpened"]?.GetValue<string>(), null, System.Globalization.DateTimeStyles.RoundtripKind, out var d) ? d : null;
                    _known.Add(new Known { Path = Normalize(path), Args = p["args"]?.GetValue<string>(), LastOpened = at, Favorite = p["favorite"]?.GetValue<bool>() == true });
                }
            if (j["scanFolders"] is JsonArray sf)
            foreach (var f in sf)
            if (f?.GetValue<string>() is { Length: > 0 } fs)
                _scanFolders.Add(Normalize(fs));
            if (j["hidden"] is JsonArray hd)
            foreach (var h in hd)
            if (h?.GetValue<string>() is { Length: > 0 } hs)
                _hidden.Add(Normalize(hs));
            _newProjectDir = j["newProjectDir"]?.GetValue<string>();
        }
        catch (Exception e) { Console.Error.WriteLine($"[editor] {FilePath}: {e.Message}"); }
    }

    private static void Save()
    {
        try
        {
            var j = new JsonObject
            {
                ["projects"] = new JsonArray(_known!.Select(k => (JsonNode)new JsonObject
                {
                    ["path"] = k.Path,
                    ["args"] = k.Args,
                    ["lastOpened"] = k.LastOpened?.ToString("o"),
                    ["favorite"] = k.Favorite,
                }).ToArray()),
                ["scanFolders"] = new JsonArray(_scanFolders.Select(f => (JsonNode)JsonValue.Create(f)!).ToArray()),
                ["hidden"] = new JsonArray(_hidden.Order(StringComparer.Ordinal).Select(f => (JsonNode)JsonValue.Create(f)!).ToArray()),
                ["newProjectDir"] = _newProjectDir,
            };
            Directory.CreateDirectory(EditorSettings.Dir);
            File.WriteAllText(FilePath, j.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
        }
        catch (Exception e) { Console.Error.WriteLine($"[editor] could not save {FilePath}: {e.Message}"); }
    }

    public static string Normalize(string path)
    {
        try
        {
            path = System.IO.Path.GetFullPath(path.StartsWith("~/") ? System.IO.Path.Combine(Home, path[2..]) : path);
        }
        catch { }
        return path.Length > 1 ? path.TrimEnd('/', '\\') : path;
    }

    private static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>Show a path with <c>~</c> for the home folder.</summary>
    public static string Pretty(string path)
        => path.StartsWith(Home + "/", StringComparison.Ordinal) ? "~" + path[Home.Length..] : path;

    private static Known? Find(string path)
    {
        EnsureLoaded();
        path = Normalize(path);
        return _known!.FirstOrDefault(k => k.Path == path);
    }

    private static Known GetOrAdd(string path)
    {
        var k = Find(path);
        if (k != null)
            return k;
        k = new Known { Path = Normalize(path) };
        _known!.Add(k);
        return k;
    }

    // ═════════════════════════════════════════════════════════════════════
    //  edits
    // ═════════════════════════════════════════════════════════════════════

    /// <summary>The project at <paramref name="path"/> is opening now. <paramref name="args"/> becomes its launch
    /// arguments (null keeps the saved ones; a project without any takes them anyway).</summary>
    public static void Touch(string path, string? args)
    {
        var k = GetOrAdd(path);
        k.LastOpened = DateTime.UtcNow;
        if (args != null)
            k.Args = args.Trim();
        _hidden.Remove(k.Path);
        Save();
    }

    /// <summary>A project run started under the editor: remember it (its arguments only if none are saved yet: a dev
    /// view or a self-test restart passes others).</summary>
    public static void Seen(string path, string args)
    {
        var k = Find(path);
        bool isNew = k == null;
        k ??= GetOrAdd(path);
        if (isNew || k.Args == null)
            k.Args = args.Trim();
        if (isNew || k.LastOpened == null || DateTime.UtcNow - k.LastOpened > TimeSpan.FromMinutes(1))
            k.LastOpened = DateTime.UtcNow;
        else
            return;   // a hot reload a moment later: nothing new to write
        Save();
    }

    public static void SetArgs(string path, string args)
    {
        GetOrAdd(path).Args = args.Trim();
        Save();
    }

    public static void SetFavorite(string path, bool on)
    {
        GetOrAdd(path).Favorite = on;
        Save();
    }

    /// <summary>Take a project off the list (its files stay). A scan folder will not list it again.</summary>
    public static void Forget(string path)
    {
        EnsureLoaded();
        path = Normalize(path);
        _known!.RemoveAll(k => k.Path == path);
        _hidden.Add(path);
        Save();
        _scan = _scan?.Where(e => e.Path != path).ToList();
    }

    public static IReadOnlyList<string> ScanFolders
    {
        get
        {
            EnsureLoaded();
            return _scanFolders;
        }
    }

    public static void AddScanFolder(string dir)
    {
        EnsureLoaded();
        dir = Normalize(dir);
        if (!_scanFolders.Contains(dir) && !DefaultScanFolders.Contains(dir))
        {
            _scanFolders.Add(dir);
            Save();
        }
        Rescan();
    }

    public static void RemoveScanFolder(string dir)
    {
        EnsureLoaded();
        if (_scanFolders.Remove(Normalize(dir)))
        {
            Save();
            Rescan();
        }
    }

    /// <summary>Where New Project puts projects (<c>~/BdvProjects</c> until you pick another folder).</summary>
    public static string NewProjectDir
    {
        get
        {
            EnsureLoaded();
            return string.IsNullOrWhiteSpace(_newProjectDir) ? System.IO.Path.Combine(Home, "BdvProjects") : _newProjectDir!;
        }
        set
        {
            EnsureLoaded();
            _newProjectDir = Normalize(value);
            Save();
        }
    }

    // ═════════════════════════════════════════════════════════════════════
    //  the engine and its tools
    // ═════════════════════════════════════════════════════════════════════

    private static string? _engineRoot;
    private static bool _engineRootSearched;

    /// <summary>The engine repository (the folder with <c>tools/bdv</c> and <c>src/BdvEngine</c>), found walking up
    /// from the editor host's folder, then from the working directory.</summary>
    public static string? EngineRoot
    {
        get
        {
            if (_engineRootSearched)
                return _engineRoot;
            _engineRootSearched = true;
            foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
                for (var d = new DirectoryInfo(start); d != null; d = d.Parent)
                    if (File.Exists(System.IO.Path.Combine(d.FullName, "tools", "bdv")) && Directory.Exists(System.IO.Path.Combine(d.FullName, "src", "BdvEngine")))
                        return _engineRoot = d.FullName;
            return null;
        }
    }

    /// <summary>Always scanned: the engine's examples and the New Project folder.</summary>
    public static List<string> DefaultScanFolders
    {
        get
        {
            var l = new List<string>();
            if (EngineRoot is { } r)
                l.Add(System.IO.Path.Combine(r, "src", "Examples"));
            l.Add(Normalize(NewProjectDir));
            return l;
        }
    }

    /// <summary>The templates <c>tools/bdv new</c> knows (folder names under <c>tools/templates</c>).</summary>
    public static List<string> Templates()
    {
        var l = new List<string>();
        if (EngineRoot is { } r && Directory.Exists(System.IO.Path.Combine(r, "tools", "templates")))
            foreach (var d in Directory.GetDirectories(System.IO.Path.Combine(r, "tools", "templates")).Order(StringComparer.Ordinal))
                if (File.Exists(System.IO.Path.Combine(d, "project.json")))
                    l.Add(System.IO.Path.GetFileName(d));
        // the usual order: the friendliest first
        int Rank(string t) => t switch
        {
            "topdown" => 0,
            "3d" => 1,
            "2d" => 2,
            _ => 3
        };
        return l.OrderBy(Rank).ThenBy(t => t, StringComparer.Ordinal).ToList();
    }

    /// <summary>Create a standard project with <c>tools/bdv new</c>. Returns its folder, or throws with the tool's message.</summary>
    public static string CreateProject(string name, string template, string parentDir)
    {
        name = name.Trim();
        if (name.Length == 0)
            throw new ArgumentException("give the project a name");
        if (name.IndexOfAny(new[] { '/', '\\', ':' }) >= 0 || name.StartsWith('.'))
            throw new ArgumentException("the name is a folder name: no / \\ : and no leading dot");
        var root = EngineRoot ?? throw new InvalidOperationException("can't find the engine's tools/bdv (start the editor from the engine repository)");
        parentDir = Normalize(parentDir);
        var dest = System.IO.Path.Combine(parentDir, name);
        if (Directory.Exists(dest) || File.Exists(dest))
            throw new ArgumentException($"{Pretty(dest)} already exists");
        var psi = new System.Diagnostics.ProcessStartInfo(System.IO.Path.Combine(root, "tools", "bdv"))
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = root,
        };
        foreach (var a in new[] { "new", name, "--template", template, "--dir", parentDir })
            psi.ArgumentList.Add(a);
        using var p = System.Diagnostics.Process.Start(psi) ?? throw new InvalidOperationException("could not start tools/bdv");
        var so = p.StandardOutput.ReadToEndAsync();
        var se = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(60_000))
        {
            try
            {
                p.Kill();
            }
            catch { }
            throw new TimeoutException("tools/bdv new did not finish in 60 s");
        }
        if (p.ExitCode != 0 || !Directory.Exists(dest))
            throw new InvalidOperationException((se.Result + so.Result).Trim().Replace("bdv: ", ""));
        return dest;
    }

    /// <summary>Is <paramref name="dir"/> a web game a project can be made from (index.html + a TypeScript module script)?
    /// Null when it is; otherwise why not.</summary>
    public static string? WebGameProblem(string dir)
    {
        dir = Normalize(dir);
        if (!Directory.Exists(dir))
            return "no such folder";
        var html = System.IO.Path.Combine(dir, "index.html");
        if (!File.Exists(html))
            return "no index.html in this folder (a web game is a Vite project: index.html + TypeScript sources)";
        try
        {
            var m = Regex.Match(File.ReadAllText(html), @"<script\b[^>]*type\s*=\s*[""']?module[^>]*src\s*=\s*[""']([^""']+\.(?:m?ts|tsx))[""']|<script\b[^>]*src\s*=\s*[""']([^""']+\.(?:m?ts|tsx))[""'][^>]*type\s*=\s*[""']?module", RegexOptions.IgnoreCase);
            if (!m.Success)
                return "index.html has no <script type=\"module\" src=\"….ts\"> (the game's TypeScript entry)";
        }
        catch (Exception e) { return e.Message; }
        return null;
    }

    /// <summary>Make an engine project for the web game in <paramref name="gameDir"/> with <c>tools/bdv import</c> (it points at
    /// the game's folder; <paramref name="mode"/> <c>copy</c> copies it into the project, <c>in-place</c> writes the project's
    /// two files into the game's folder). Returns the project folder, or throws with the tool's message.</summary>
    public static string ImportWebGame(string gameDir, string? name, string intoDir, string mode = "link", string? args = null)
    {
        var root = EngineRoot ?? throw new InvalidOperationException("can't find the engine's tools/bdv (start the editor from the engine repository)");
        if (WebGameProblem(gameDir) is { } why)
            throw new ArgumentException(why);
        var psi = new System.Diagnostics.ProcessStartInfo(System.IO.Path.Combine(root, "tools", "bdv"))
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = root,
        };
        foreach (var a in new[] { "import", Normalize(gameDir), "--json" })
            psi.ArgumentList.Add(a);
        if (!string.IsNullOrWhiteSpace(name))
        {
            psi.ArgumentList.Add("--name");
            psi.ArgumentList.Add(name.Trim());
        }
        if (mode == "in-place")
            psi.ArgumentList.Add("--in-place");
        else
        {
            psi.ArgumentList.Add("--into");
            psi.ArgumentList.Add(Normalize(intoDir));
            if (mode == "copy")
                psi.ArgumentList.Add("--copy");
        }
        if (!string.IsNullOrWhiteSpace(args))
        {
            psi.ArgumentList.Add("--args");
            psi.ArgumentList.Add(args.Trim());
        }
        using var p = System.Diagnostics.Process.Start(psi) ?? throw new InvalidOperationException("could not start tools/bdv");
        var so = p.StandardOutput.ReadToEndAsync();
        var se = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(120_000))
        {
            try
            {
                p.Kill();
            }
            catch { }
            throw new TimeoutException("tools/bdv import did not finish in 2 minutes");
        }
        JsonNode? j = null;
        try
        {
            j = JsonNode.Parse(so.Result.Trim().Split('\n').LastOrDefault() ?? "");
        }
        catch { }
        if (j?["ok"]?.GetValue<bool>() != true)
            throw new InvalidOperationException(j?["error"]?.GetValue<string>() ?? (se.Result + so.Result).Trim());
        var dir = j["projectDir"]!.GetValue<string>();
        Rescan();
        return dir;
    }

    // ═════════════════════════════════════════════════════════════════════
    //  what a folder is
    // ═════════════════════════════════════════════════════════════════════

    private static readonly Regex RxExe = new(@"<OutputType>\s*(Exe|WinExe)\s*</OutputType>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex RxArgs = new(@"<BdvEditorArgs>(.*?)</BdvEditorArgs>", RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex RxDesc = new(@"<Description>(.*?)</Description>", RegexOptions.Singleline | RegexOptions.Compiled);

    /// <summary>The project at <paramref name="path"/> (a folder with a .csproj, the .csproj, project.json, or a sketch
    /// .cs file), or null with the reason in <paramref name="why"/>.</summary>
    public static ProjectEntry? Inspect(string path, out string why)
        => InspectRaw(path, out why) is { } e ? Merge(e) : null;

    /// <summary><see cref="Inspect"/> without the recent list (any thread).</summary>
    private static ProjectEntry? InspectRaw(string path, out string why)
    {
        why = "";
        path = Normalize(path);
        try
        {
            if (File.Exists(path))
            {
                if (path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                    return new ProjectEntry { Path = path, Name = System.IO.Path.GetFileNameWithoutExtension(path), Kind = "sketch" };
                if (path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) || System.IO.Path.GetFileName(path) == "project.json")
                    path = System.IO.Path.GetDirectoryName(path)!;
                else
                {
                    why = "not a project folder, .csproj or sketch .cs file";
                    return null;
                }
            }
            if (!Directory.Exists(path))
            {
                why = "no such folder";
                return null;
            }
            var projs = Directory.GetFiles(path, "*.csproj");
            if (projs.Length == 0)
            {
                why = "no .csproj in this folder";
                return null;
            }
            var csproj = projs.Length == 1 ? projs[0] : projs.FirstOrDefault(p => System.IO.Path.GetFileNameWithoutExtension(p) == System.IO.Path.GetFileName(path));
            if (csproj == null)
            {
                why = "several .csproj files in this folder";
                return null;
            }
            var text = File.ReadAllText(csproj);
            bool standard = File.Exists(System.IO.Path.Combine(path, "project.json"));
            if (!text.Contains("BdvEngine", StringComparison.Ordinal))
            {
                why = "its .csproj doesn't reference BdvEngine";
                return null;
            }
            if (!standard && !RxExe.IsMatch(text))
            {
                why = "it builds a library, not a game (no <OutputType>Exe)";
                return null;
            }
            JsonNode? pjson = null;
            if (standard)
                try
                {
                    pjson = JsonNode.Parse(File.ReadAllText(System.IO.Path.Combine(path, "project.json")), documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
                }
                catch { }
            bool web = pjson?["kind"]?.GetValue<string>() == "web";
            var e = new ProjectEntry
            {
                Path = path,
                Kind = web ? "web" : standard ? "standard" : "code",
                Name = System.IO.Path.GetFileNameWithoutExtension(csproj),
                Args = RxArgs.Match(text) is { Success: true } m ? m.Groups[1].Value.Trim() : "",
                Description = RxDesc.Match(text) is { Success: true } dm ? System.Net.WebUtility.HtmlDecode(dm.Groups[1].Value.Trim()) : null,
            };
            if (pjson != null)
            {
                try
                {
                    if (pjson["name"]?.GetValue<string>() is { Length: > 0 } n && !n.Contains("__"))
                        e.Name = n;
                    if (pjson["description"]?.GetValue<string>() is { Length: > 0 } d)
                        e.Description = d;
                    if (web)
                    {
                        e.GameDir = System.IO.Path.GetFullPath(pjson["game"]?.GetValue<string>() ?? ".", path);
                        if (e.Args.Length == 0 && pjson["args"]?.GetValue<string>() is { Length: > 0 } a)
                            e.Args = a;
                    }
                }
                catch { }
            }
            return e;
        }
        catch (Exception ex) { why = ex.Message; return null; }
    }

    /// <summary>Add what the recent list knows (arguments, last opened, favourite).</summary>
    private static ProjectEntry Merge(ProjectEntry e)
    {
        var k = Find(e.Path);
        if (k == null)
            return e;
        e.Known = true;
        e.LastOpened = k.LastOpened;
        e.Favorite = k.Favorite;
        if (k.Args != null)
            e.Args = k.Args;
        return e;
    }

    // ═════════════════════════════════════════════════════════════════════
    //  the list
    // ═════════════════════════════════════════════════════════════════════

    private static volatile List<ProjectEntry>? _scan;
    private static Task? _scanning;

    public static bool Scanning => _scanning is { IsCompleted: false };

    /// <summary>Wait (up to <paramref name="ms"/>) for a scan in progress (HTTP: a complete list).</summary>
    public static void WaitForScan(int ms)
    {
        try
        {
            _scanning?.Wait(ms);
        }
        catch { }
    }

    /// <summary>Bumped when a scan finishes (the Project Manager refreshes its list).</summary>
    public static int ScanGeneration
    {
        get; private set;
    }

    /// <summary>Look through the scan folders again (in the background).</summary>
    public static void Rescan()
    {
        EnsureLoaded();
        if (Scanning)
            return;
        var folders = DefaultScanFolders.Concat(_scanFolders).Distinct().ToList();
        var hidden = _hidden.ToHashSet();
        _scanning = Task.Run(() =>
        {
            var found = new List<ProjectEntry>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var f in folders)
                ScanFolder(f, found, seen, hidden);
            _scan = found;
            ScanGeneration++;
        });
    }

    private static void ScanFolder(string root, List<ProjectEntry> found, HashSet<string> seen, HashSet<string> hidden)
    {
        if (!Directory.Exists(root))
            return;
        var queue = new Queue<(string Dir, int Depth)>();
        queue.Enqueue((root, 0));
        int visited = 0;
        while (queue.Count > 0 && visited++ < 4000)
        {
            var (dir, depth) = queue.Dequeue();
            bool hasProj;
            try
            {
                hasProj = Directory.EnumerateFiles(dir, "*.csproj").Any();
            }
            catch { continue; }
            if (hasProj)
            {
                if (!seen.Add(dir) || hidden.Contains(dir))
                    continue;
                if (InspectRaw(dir, out _) is { } e)
                    found.Add(e);
                continue;   // a project's sub-folders are its own
            }
            if (depth >= 3)
                continue;
            string[] subs;
            try
            {
                subs = Directory.GetDirectories(dir);
            }
            catch { continue; }
            foreach (var s in subs.Order(StringComparer.Ordinal))
            {
                var n = System.IO.Path.GetFileName(s);
                if (n.StartsWith('.') || n is "bin" or "obj" or "node_modules" or "assets" or "tools" or "Library")
                    continue;
                try
                {
                    if (new DirectoryInfo(s).LinkTarget != null)
                        continue;
                }
                catch { continue; }
                queue.Enqueue((s, depth + 1));
            }
        }
    }

    /// <summary>Every project: the recent ones (even missing) and those found in the scan folders.</summary>
    public static List<ProjectEntry> List()
    {
        EnsureLoaded();
        if (_scan == null && !Scanning)
            Rescan();
        var list = new List<ProjectEntry>();
        var byPath = new Dictionary<string, ProjectEntry>(StringComparer.Ordinal);
        foreach (var k in _known!)
        {
            var e = Inspect(k.Path, out _) ?? new ProjectEntry
            {
                Path = k.Path,
                Name = System.IO.Path.GetFileName(k.Path),
                Missing = true,
                Known = true,
                LastOpened = k.LastOpened,
                Favorite = k.Favorite,
                Args = k.Args ?? "",
            };
            byPath[e.Path] = e;
            list.Add(e);
        }
        foreach (var s in _scan ?? new List<ProjectEntry>())
        {
            if (byPath.ContainsKey(s.Path))
                continue;
            byPath[s.Path] = s;
            list.Add(s);
        }
        return list;
    }

    /// <summary>"just now", "5 min ago", "yesterday", "12 Mar"…</summary>
    public static string Ago(DateTime? utc)
    {
        if (utc is not { } t)
            return "never opened";
        var d = DateTime.UtcNow - t.ToUniversalTime();
        if (d.TotalMinutes < 1)
            return "opened just now";
        if (d.TotalHours < 1)
            return $"opened {(int)d.TotalMinutes} min ago";
        if (d.TotalDays < 1)
            return $"opened {(int)d.TotalHours} h ago";
        if (d.TotalDays < 2)
            return "opened yesterday";
        if (d.TotalDays < 30)
            return $"opened {(int)d.TotalDays} days ago";
        return "opened " + t.ToLocalTime().ToString("d MMM yyyy", System.Globalization.CultureInfo.InvariantCulture);
    }
}
