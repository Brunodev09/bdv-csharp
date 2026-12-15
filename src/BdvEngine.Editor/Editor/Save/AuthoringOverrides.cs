// [editor-save] Saved inspector edits of code-first games: docs/EDITOR.md "Saving inspector edits".
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace BdvEngine;

/// <summary>
/// <b>Overrides</b>: inspector edits of a code-first game (or a sketch) saved in the project, for values that don't trace to
/// one literal in the code (a terrain chunk's transform, one tree of many, a value computed at run time). They live in
/// <c>&lt;project&gt;/editor/overrides.json</c> (a sketch: <c>&lt;sketch dir&gt;/editor/&lt;sketch&gt;.overrides.json</c>), are
/// committed with the project, and are applied by the engine <b>every time the game builds the node</b> — in the editor and in
/// a plain <c>dotnet run</c> alike.
///
/// <para><b>Identity.</b> A node is found again by its path from the scene root (names), where a name shared by siblings carries
/// <c>#k</c>: the node is the k-th sibling of that name <i>made at the same line of code</i> (<see cref="SimObject.CreationFile"/>
/// / <see cref="SimObject.CreationLine"/>, recorded by the compiler). Adding unrelated nodes anywhere — other names, or the same
/// name made elsewhere — never shifts it. The leaf's creation file is checked too (<c>"site"</c>).</para>
///
/// <para><b>When.</b> A node that enters the scene tree is queued; at the end of the game tick that built it (and once more a
/// tick later, for code that finishes a node on its next frame) every saved value for it is set. A component added to a node
/// later (a terrain chunk swapping its LOD mesh) gets its values again. The value the game had set is kept
/// (<see cref="TryGetOriginal"/>): Revert in the editor puts it back.</para>
///
/// <para><b>Determinism.</b> Overrides touch only the nodes' members (transforms, materials, lights, components, scripts) after
/// the game generated them; they never feed back into generation data, so self-tests that compare generated data are
/// unaffected. They are visual and authoring edits.</para>
///
/// <para>Off (no file, or an empty one), nothing runs: <see cref="Active"/> is a static bool the tree hooks test.</para>
/// </summary>
public static class AuthoringOverrides
{
    /// <summary>One saved node: its identity and its values (member path → JSON value).</summary>
    public sealed class Entry
    {
        /// <summary>The node's path from the scene root (<c>static/terrain/terrain_16_17</c>, <c>views/chars/villager#3/body</c>;
        /// <c>@overlay/…</c> for the overlay layer).</summary>
        public string Node { get; set; } = "";
        /// <summary>Where the node is made: <c>Gfx/Terrain.cs:243</c> (project-relative). The file must match; the line is
        /// informative (editing code above it moves it).</summary>
        public string? Site
        {
            get; set;
        }
        /// <summary>Member path (as <c>/editor/set</c> takes it: <c>Transform.Position</c>, <c>MeshComponent.Material.Color</c>,
        /// <c>LightComponent.Intensity</c>, <c>MyScript.Speed</c>) → value.</summary>
        public Dictionary<string, JsonNode?> Values { get; } = new(StringComparer.Ordinal);
        /// <summary>How many times it was applied in this run (0: its node was never built — an orphan, or not yet).</summary>
        public int Applied
        {
            get; internal set;
        }
        /// <summary>Errors of the last application (member not found, a value that can't be set), by member.</summary>
        public Dictionary<string, string> Errors { get; } = new(StringComparer.Ordinal);
        internal Seg[] Segs = Array.Empty<Seg>();
        internal bool Overlay;
        internal string Leaf = "";
        internal string? SiteFile;

        public Entry Clone()
        {
            var e = new Entry { Node = Node, Site = Site };
            foreach (var (k, v) in Values)
                e.Values[k] = v?.DeepClone();
            e.Index();
            return e;
        }

        /// <summary>A static member of a type (<c>"node": "static:Malleus.Trees.TreeLod"</c>, values by member name).</summary>
        public bool IsStatic => Node.StartsWith(StaticPrefix, StringComparison.Ordinal);

        internal void Index()
        {
            if (IsStatic)
            {
                Segs = Array.Empty<Seg>();
                Leaf = "";
                Overlay = false;
                SiteFile = null;
                return;
            }
            var p = Node.Trim('/');
            Overlay = p.StartsWith(OverlayPrefix + "/", StringComparison.Ordinal) || p == OverlayPrefix;
            if (Overlay)
                p = p.Length > OverlayPrefix.Length ? p[(OverlayPrefix.Length + 1)..] : "";
            Segs = p.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(ParseSeg).ToArray();
            Leaf = Segs.Length > 0 ? Segs[^1].Name : "";
            SiteFile = Site is { Length: > 0 } s && s.LastIndexOf(':') is var c and > 0 && int.TryParse(s[(c + 1)..], out _) ? s[..c] : Site;
        }
    }

    internal readonly record struct Seg(string Name, int K);

    public const string OverlayPrefix = "@overlay";
    /// <summary>An entry for a type's static members (tunables): <c>static:Namespace.Type</c>.</summary>
    public const string StaticPrefix = "static:";
    public const string FolderName = "editor";

    private static List<Entry> _entries = new();
    private static string? _lastSummary;
    private static Dictionary<string, List<Entry>> _byLeaf = new(StringComparer.Ordinal);
    private static readonly List<SimObject> _pending = new(), _second = new();
    private static readonly ConditionalWeakTable<SimObject, NodeState> _state = new();
    private static bool _rescan;
    private static readonly object _lock = new();

    /// <summary>Applied state of one node: the entry and the values the game had set before it.</summary>
    public sealed class NodeState
    {
        public Entry Entry = null!;
        public readonly Dictionary<string, object?> Originals = new(StringComparer.Ordinal);
    }

    /// <summary>Some override exists: the scene tree hooks queue the nodes that enter it.</summary>
    public static bool Active
    {
        get; private set;
    }

    /// <summary>The project folder (where <c>editor/</c> is), or null when it couldn't be found.</summary>
    public static string? ProjectDir
    {
        get; private set;
    }

    /// <summary>The overrides file of this project (it need not exist).</summary>
    public static string? FilePath
    {
        get; private set;
    }

    /// <summary>The saved entries (in file order). Replace them with <see cref="Replace"/>.</summary>
    public static IReadOnlyList<Entry> Entries => _entries;

    /// <summary>Times a value was set this run, and the last load's problem (a malformed file), if any.</summary>
    public static int AppliedValues
    {
        get; private set;
    }
    public static string? LoadError
    {
        get; private set;
    }

    // ═════════════════════════════════════════════════════════════════════
    //  project + file
    // ═════════════════════════════════════════════════════════════════════

    /// <summary>Find the project and load its overrides (the engine calls it once per run, before the game builds anything).
    /// <c>BDV_OVERRIDES=0</c> turns them off for a run; <c>BDV_OVERRIDES=/path/file.json</c> uses that file.</summary>
    public static void Init(string? sketchFile = null)
    {
        try
        {
            var env = Environment.GetEnvironmentVariable("BDV_OVERRIDES");
            if (env is "0" or "off" or "false")
            {
                Clear();
                FilePath = null;
                return;
            }
            if (env is "verbose")
                env = null;
            ResolveProject(sketchFile);
            if (env is { Length: > 0 } f && f is not ("1" or "on" or "true"))
                FilePath = Path.GetFullPath(f);
            Load();
        }
        catch (Exception e) { LoadError = e.Message; Console.Error.WriteLine($"[overrides] {e.Message}"); }
    }

    /// <summary>The project folder of this run: the live host's target, else the folder of the running assembly's
    /// <c>.csproj</c> (a <c>dotnet run</c> build lives under <c>&lt;project&gt;/bin/</c>), else the working directory's.</summary>
    private static void ResolveProject(string? sketchFile)
    {
        string? dir = null, sketch = sketchFile is { Length: > 0 } && File.Exists(sketchFile) ? Path.GetFullPath(sketchFile) : null;
        var argv0 = Dev.LiveHosting.CommandLineArgs().FirstOrDefault();
        if (Dev.LiveHosting.IsHosted && argv0 is { Length: > 0 })
        {
            if (argv0.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                sketch ??= Path.GetFullPath(argv0);
            else
                dir = Path.GetDirectoryName(Path.GetFullPath(argv0));
        }
        // a project whose Program.cs calls Sketch.Run is a project, not a sketch: its csproj decides
        if (sketch != null && Directory.EnumerateFiles(Path.GetDirectoryName(sketch)!, "*.csproj").Any())
        {
            dir ??= Path.GetDirectoryName(sketch);
            sketch = null;
        }
        if (sketch != null)
        {
            dir = Path.GetDirectoryName(sketch)!;
            ProjectDir = dir;
            FilePath = Path.Combine(dir, FolderName, Path.GetFileNameWithoutExtension(sketch) + ".overrides.json");
            return;
        }
        if (dir == null || !Directory.Exists(dir) || !Directory.EnumerateFiles(dir, "*.csproj").Any())
            dir = Project.Root ?? UpToProject(AppContext.BaseDirectory) ?? UpToProject(Environment.CurrentDirectory) ?? dir;
        ProjectDir = dir;
        FilePath = dir != null ? Path.Combine(dir, FolderName, "overrides.json") : null;
    }

    private static string? UpToProject(string? start)
    {
        try
        {
            for (var d = start != null ? new DirectoryInfo(start) : null; d != null; d = d.Parent)
                if (d.EnumerateFiles("*.csproj").Any())
                    return d.FullName;
        }
        catch { }
        return null;
    }

    /// <summary>Point at a project explicitly (the editor, tools): its folder, or a sketch's <c>.cs</c>.</summary>
    public static void UseProject(string projectOrSketch)
    {
        if (projectOrSketch.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            ResolveProject(projectOrSketch);
        else
        {
            ProjectDir = Path.GetFullPath(projectOrSketch);
            FilePath = Path.Combine(ProjectDir, FolderName, "overrides.json");
        }
    }

    /// <summary>(Re)load the file. Missing or empty: no overrides.</summary>
    public static void Load()
    {
        LoadError = null;
        var list = new List<Entry>();
        if (FilePath != null && File.Exists(FilePath))
        {
            try
            {
                list = Parse(File.ReadAllText(FilePath));
            }
            catch (Exception e) { LoadError = $"{FilePath}: {e.Message}"; Console.Error.WriteLine($"[overrides] can't read {LoadError}"); }
        }
        Replace(list, rescan: true);
        var summary = list.Count > 0 ? $"[overrides] {list.Count} saved node(s), {list.Sum(e => e.Values.Count)} value(s) from {Rel(FilePath!)}" : null;
        if (summary != null && summary != _lastSummary)
            Console.WriteLine(summary);
        _lastSummary = summary;
    }

    public static List<Entry> Parse(string json)
    {
        var root = JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip }) as JsonObject
                   ?? throw new FormatException("not a JSON object");
        var list = new List<Entry>();
        foreach (var o in (root["overrides"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
        {
            var e = new Entry { Node = o["node"]?.GetValue<string>() ?? "", Site = o["site"]?.GetValue<string>() };
            if (o["values"] is JsonObject vals)
            foreach (var (k, v) in vals)
                e.Values[k] = v?.DeepClone();
            if (e.Node.Length == 0 || e.Values.Count == 0)
                continue;
            e.Index();
            list.Add(e);
        }
        return list;
    }

    /// <summary>The file text for <paramref name="entries"/>: sorted by node path, one value per line, so a diff shows
    /// exactly what changed.</summary>
    public static string Format(IEnumerable<Entry> entries)
    {
        var sb = new StringBuilder();
        sb.Append("{\n  \"//\": \"BdvEditor: inspector edits saved as overrides (docs/EDITOR.md, Saving inspector edits). The engine sets them on each node after the game builds it, in the editor and in a plain run.\",\n");
        sb.Append("  \"version\": 1,\n  \"overrides\": [");
        bool first = true;
        foreach (var e in entries.Where(e => e.Values.Count > 0).OrderBy(e => e.Node, StringComparer.Ordinal))
        {
            sb.Append(first ? "\n" : ",\n");
            first = false;
            sb.Append("    {\n      \"node\": ").Append(JsonSerializer.Serialize(e.Node));
            if (e.Site != null)
                sb.Append(",\n      \"site\": ").Append(JsonSerializer.Serialize(e.Site));
            sb.Append(",\n      \"values\": {");
            bool fv = true;
            foreach (var (k, v) in e.Values.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                sb.Append(fv ? "\n" : ",\n");
                fv = false;
                sb.Append("        ").Append(JsonSerializer.Serialize(k)).Append(": ").Append(v?.ToJsonString() ?? "null");
            }
            sb.Append("\n      }\n    }");
        }
        sb.Append(first ? "]\n}\n" : "\n  ]\n}\n");
        return sb.ToString();
    }

    /// <summary>Write the entries to <see cref="FilePath"/> (removing the file when there are none). Returns the text written.</summary>
    public static string? Save()
    {
        if (FilePath == null)
            throw new InvalidOperationException("no project folder: overrides can't be saved");
        if (_entries.All(e => e.Values.Count == 0))
        {
            if (File.Exists(FilePath))
                File.Delete(FilePath);
            try
            {
                var d = Path.GetDirectoryName(FilePath)!;
                if (Directory.Exists(d) && !Directory.EnumerateFileSystemEntries(d).Any())
                    Directory.Delete(d);
            }
            catch { }
            return null;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var text = Format(_entries);
        File.WriteAllText(FilePath, text);
        return text;
    }

    /// <summary>Use <paramref name="entries"/> from now on. With <paramref name="rescan"/> every node already in the scene is
    /// checked at the next pump (the editor after a save or a revert).</summary>
    public static void Replace(IEnumerable<Entry> entries, bool rescan = true)
    {
        lock (_lock)
        {
            _entries = entries.Where(e => e.Values.Count > 0).ToList();
            foreach (var e in _entries)
                e.Index();
            _byLeaf = new Dictionary<string, List<Entry>>(StringComparer.Ordinal);
            foreach (var e in _entries)
            {
                if (e.IsStatic)
                {
                    _staticsPending = true;
                    continue;
                }
                if (!_byLeaf.TryGetValue(e.Leaf, out var l))
                    _byLeaf[e.Leaf] = l = new List<Entry>();
                l.Add(e);
            }
            Active = _entries.Count > 0;
            _rescan |= rescan;
        }
    }

    public static void Clear() => Replace(Array.Empty<Entry>(), rescan: false);

    // ═════════════════════════════════════════════════════════════════════
    //  tree hooks + pump
    // ═════════════════════════════════════════════════════════════════════

    internal static void OnSubtreeEntered(SimObject child)
    {
        lock (_lock)
            _pending.Add(child);
    }

    internal static void OnComponentAdded(SimObject node)
    {
        if (_state.TryGetValue(node, out _))
        lock (_lock)
            _pending.Add(node);
    }

    /// <summary>Apply what entered the tree since the last call (the engine calls it before and after each game tick; cheap
    /// when nothing is queued).</summary>
    public static void Pump(World? world)
    {
        if (!Active && !_rescan)
            return;
        SimObject[] batch, second;
        bool rescan;
        lock (_lock)
        {
            if (_pending.Count == 0 && _second.Count == 0 && !_rescan)
                return;
            batch = _pending.ToArray();
            _pending.Clear();
            second = _second.ToArray();
            _second.Clear();
            rescan = _rescan;
            _rescan = false;
        }
        if (!Active)
            return;
        if (_staticsPending)
        {
            _staticsPending = false;
            ApplyStatics();
        }
        if (rescan && world != null)
        {
            Walk(world.Scene.Root, null);
            Walk(world.Scene.Overlay, null);
        }
        else
        {
            foreach (var n in second)
            if (!n.IsFreed && n.IsInsideTree && _state.TryGetValue(n, out var st))
                Apply(n, st.Entry);
            foreach (var n in batch)
                Walk(n, _second);
        }
    }

    /// <summary>Check every node in the scene again now (after the editor changed the entries).</summary>
    public static void Rescan(World world)
    {
        _rescan = true;
        Pump(world);
    }

    private static void Walk(SimObject n, List<SimObject>? again)
    {
        if (n.IsFreed)
            return;
        if (_byLeaf.TryGetValue(n.Name, out var list))
            foreach (var e in list)
                if (Matches(n, e))
                {
                    Apply(n, e);
                    again?.Add(n);
                    break;
                }
        var ch = n.Children;
        for (int i = 0; i < ch.Count; i++)
            Walk(ch[i], again);
    }

    // ═════════════════════════════════════════════════════════════════════
    //  static members (a game's tunables)
    // ═════════════════════════════════════════════════════════════════════

    private static bool _staticsPending;
    private static readonly Dictionary<string, object?> _staticOriginals = new(StringComparer.Ordinal);

    /// <summary>The type of a static entry, from this run's assemblies first (under the live host every run loads its own copy).</summary>
    public static Type? FindStaticType(string fullName)
    {
        var alc = System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(typeof(AuthoringOverrides).Assembly);
        IEnumerable<System.Reflection.Assembly> asms = alc != null ? alc.Assemblies : Array.Empty<System.Reflection.Assembly>();
        foreach (var a in asms.Concat(AppDomain.CurrentDomain.GetAssemblies()))
        {
            if (a.IsDynamic)
                continue;
            var t = a.GetType(fullName, throwOnError: false);
            if (t != null)
                return t;
        }
        return null;
    }

    private static System.Reflection.MemberInfo? StaticMember(Type t, string name)
        => (System.Reflection.MemberInfo?)t.GetField(name, System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)
           ?? t.GetProperty(name, System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);

    private static void ApplyStatics()
    {
        foreach (var e in _entries.Where(x => x.IsStatic))
        {
            e.Errors.Clear();
            var t = FindStaticType(e.Node[StaticPrefix.Length..]);
            if (t == null)
            {
                foreach (var m in e.Values.Keys)
                    e.Errors[m] = "type not found";
                continue;
            }
            foreach (var (name, json) in e.Values)
            {
                try
                {
                    var mi = StaticMember(t, name) ?? throw new MissingMemberException(t.Name, name);
                    var type = mi is System.Reflection.FieldInfo f ? f.FieldType : ((System.Reflection.PropertyInfo)mi).PropertyType;
                    if (mi is System.Reflection.FieldInfo { IsLiteral: true } or System.Reflection.FieldInfo { IsInitOnly: true })
                        throw new InvalidOperationException("read-only (const / readonly)");
                    var value = FromJson(json, type);
                    var key = e.Node + "." + name;
                    if (!_staticOriginals.ContainsKey(key))
                        _staticOriginals[key] = mi is System.Reflection.FieldInfo f2 ? f2.GetValue(null) : ((System.Reflection.PropertyInfo)mi).GetValue(null);
                    if (mi is System.Reflection.FieldInfo f3)
                        f3.SetValue(null, value);
                    else
                        ((System.Reflection.PropertyInfo)mi).SetValue(null, value);
                    AppliedValues++;
                }
                catch (Exception ex) { e.Errors[name] = (ex.InnerException ?? ex).Message; }
            }
            if (e.Applied++ == 0 || Verbose)
                Console.WriteLine($"[overrides] {e.Node}: {string.Join(", ", e.Values.Select(kv => $"{kv.Key} = {kv.Value?.ToJsonString()}"))}{(e.Errors.Count > 0 ? $"  ({e.Errors.Count} failed: {string.Join("; ", e.Errors.Select(x => $"{x.Key}: {x.Value}"))})" : "")}");
        }
    }

    /// <summary>A static member's value before its override (null key: unknown).</summary>
    public static bool TryGetStaticOriginal(Type t, string member, out object? value) => _staticOriginals.TryGetValue(StaticPrefix + t.FullName + "." + member, out value);
    public static void RememberStaticOriginal(Type t, string member, object? value) => _staticOriginals.TryAdd(StaticPrefix + t.FullName + "." + member, value);
    public static void ForgetStaticOriginal(Type t, string member) => _staticOriginals.Remove(StaticPrefix + t.FullName + "." + member);

    // ═════════════════════════════════════════════════════════════════════
    //  identity
    // ═════════════════════════════════════════════════════════════════════

    private static bool IsSceneRoot(SimObject n) => n.Parent == null && (n.Id == 0 || n.Name == "__root__");
    private static bool IsOverlayRoot(SimObject n) => n.Parent == null && (n.Id == -1 || n.Name == "__overlay__");

    private static bool SameSite(SimObject a, SimObject b) => a.CreationLine == b.CreationLine && string.Equals(a.CreationFile, b.CreationFile, StringComparison.Ordinal);

    /// <summary>The k of a node: how many earlier siblings share its name and its creation site; and whether any other sibling
    /// shares both.</summary>
    private static (int K, bool Shared) Ordinal(SimObject n)
    {
        var p = n.Parent;
        if (p == null)
            return (0, false);
        int k = 0;
        bool shared = false, before = true;
        var ch = p.Children;
        for (int i = 0; i < ch.Count; i++)
        {
            var c = ch[i];
            if (ReferenceEquals(c, n))
            {
                before = false;
                continue;
            }
            if (!string.Equals(c.Name, n.Name, StringComparison.Ordinal) || !SameSite(c, n))
                continue;
            shared = true;
            if (before)
                k++;
        }
        return (k, shared);
    }

    /// <summary>The path an entry stores for <paramref name="n"/> (null when it isn't in a scene).</summary>
    public static string? IdentityPath(SimObject n)
    {
        var segs = new List<string>();
        for (var c = n; c != null; c = c.Parent)
        {
            if (c.Parent == null)
            {
                if (IsOverlayRoot(c))
                {
                    segs.Add(OverlayPrefix);
                    break;
                }
                if (IsSceneRoot(c))
                    break;
                return null;   // a detached subtree
            }
            var (k, shared) = Ordinal(c);
            segs.Add(Escape(c.Name) + (shared || k > 0 ? "#" + k.ToString(CultureInfo.InvariantCulture) : ""));
        }
        segs.Reverse();
        return segs.Count == 0 ? null : string.Join('/', segs);
    }

    /// <summary><c>Gfx/Terrain.cs:243</c>: the node's creation site, relative to the project (null when unknown).</summary>
    public static string? SiteOf(SimObject n) => n.CreationFile is { } f ? $"{Rel(f)}:{n.CreationLine}" : null;

    /// <summary>A path relative to the project folder (engine sources as <c>BdvEngine/…</c>; else the bare file name).</summary>
    public static string Rel(string file)
    {
        file = file.Replace('\\', '/');
        if (ProjectDir is { } pd)
        {
            var root = pd.Replace('\\', '/').TrimEnd('/') + "/";
            if (file.StartsWith(root, StringComparison.Ordinal))
                return file[root.Length..];
        }
        // (an engine file keeps the key it had before the 2026-12-14 plugin split: EngineSourcePaths)
        return EngineSourcePaths.Relative(file) ?? Path.GetFileName(file);
    }

    /// <summary>Is <paramref name="n"/> the node <paramref name="e"/> was saved for?</summary>
    public static bool Matches(SimObject n, Entry e)
    {
        if (e.Segs.Length == 0 || e.IsStatic)
            return false;
        var c = n;
        for (int i = e.Segs.Length - 1; i >= 0; i--)
        {
            if (c == null || c.Parent == null)
                return false;
            var s = e.Segs[i];
            if (!string.Equals(c.Name, s.Name, StringComparison.Ordinal))
                return false;
            if (Ordinal(c).K != s.K)
                return false;
            c = c.Parent;
        }
        if (c == null || (e.Overlay ? !IsOverlayRoot(c) : !IsSceneRoot(c)))
            return false;
        if (e.SiteFile != null && n.CreationFile != null && !string.Equals(Rel(n.CreationFile), e.SiteFile, StringComparison.Ordinal))
            return false;
        return true;
    }

    /// <summary>The live node an entry is for (a walk from the scene root, segment by segment), or null.</summary>
    public static SimObject? Find(World w, Entry e)
    {
        if (e.IsStatic)
            return null;
        if (e.Segs.Length == 0 && e.Node.Length > 0)
            e.Index();
        SimObject cur = e.Overlay ? w.Scene.Overlay : w.Scene.Root;
        foreach (var s in e.Segs)
        {
            SimObject? next = null;
            var ch = cur.Children;
            for (int i = 0; i < ch.Count; i++)
                if (string.Equals(ch[i].Name, s.Name, StringComparison.Ordinal) && Ordinal(ch[i]).K == s.K)
                {
                    next = ch[i];
                    break;
                }
            if (next == null)
                return null;
            cur = next;
        }
        if (e.SiteFile != null && cur.CreationFile != null && !string.Equals(Rel(cur.CreationFile), e.SiteFile, StringComparison.Ordinal))
            return null;
        return cur;
    }

    /// <summary>The entry applied to <paramref name="n"/> (and the game's values), or null.</summary>
    public static NodeState? StateOf(SimObject n) => _state.TryGetValue(n, out var s) ? s : null;

    /// <summary>The entry saved for <paramref name="n"/>, whether or not it was applied yet.</summary>
    public static Entry? EntryFor(SimObject n)
    {
        if (_state.TryGetValue(n, out var s) && _entries.Contains(s.Entry))
            return s.Entry;
        if (!_byLeaf.TryGetValue(n.Name, out var list))
            return null;
        foreach (var e in list)
        if (Matches(n, e))
            return e;
        return null;
    }

    /// <summary>The value the game had set before an override replaced it.</summary>
    public static bool TryGetOriginal(SimObject n, string member, out object? value)
    {
        value = null;
        return _state.TryGetValue(n, out var s) && s.Originals.TryGetValue(member, out value);
    }

    /// <summary>Forget the game's value of a member (the editor reverted it: the game's value is back).</summary>
    public static void ForgetOriginal(SimObject n, string member)
    {
        if (_state.TryGetValue(n, out var s))
            s.Originals.Remove(member);
    }

    /// <summary>Remember the game's value of a member before the editor saves an override for it (the node is live and was
    /// edited in the inspector: the value before the first edit is the game's).</summary>
    public static void RememberOriginal(SimObject n, Entry e, string member, object? gameValue)
    {
        var s = _state.GetValue(n, _ => new NodeState { Entry = e });
        s.Entry = e;
        s.Originals.TryAdd(member, gameValue);
    }

    // ═════════════════════════════════════════════════════════════════════
    //  apply
    // ═════════════════════════════════════════════════════════════════════

    private static void Apply(SimObject n, Entry e)
    {
        var st = _state.GetValue(n, _ => new NodeState { Entry = e });
        st.Entry = e;
        e.Errors.Clear();
        foreach (var (member, json) in e.Values)
        {
            try
            {
                var acc = Editor.MemberPath.Resolve(null, n, member);
                if (acc.Set == null)
                {
                    e.Errors[member] = "read-only";
                    continue;
                }
                var value = FromJson(json, acc.Type);
                if (!st.Originals.ContainsKey(member))
                {
                    try
                    {
                        st.Originals[member] = acc.Get();
                    }
                    catch { }
                }
                acc.Set(value);
                AppliedValues++;
            }
            catch (Exception ex) { e.Errors[member] = (ex.InnerException ?? ex).Message; }
        }
        if (e.Applied++ == 0 || Verbose)   // the first time each saved node is set (BDV_OVERRIDES=verbose: every time)
            Console.WriteLine($"[overrides] {e.Node}: {string.Join(", ", e.Values.Select(kv => $"{kv.Key} = {kv.Value?.ToJsonString()}"))}{(e.Errors.Count > 0 ? $"  ({e.Errors.Count} failed: {string.Join("; ", e.Errors.Select(x => $"{x.Key}: {x.Value}"))})" : "")}");
    }

    private static readonly bool Verbose = Environment.GetEnvironmentVariable("BDV_OVERRIDES") is "verbose";

    // ═════════════════════════════════════════════════════════════════════
    //  values ↔ JSON
    // ═════════════════════════════════════════════════════════════════════

    /// <summary>Can a value of this type be saved as an override?</summary>
    public static bool Supports(Type t)
    {
        t = Nullable.GetUnderlyingType(t) ?? t;
        return t.IsPrimitive || t.IsEnum || t == typeof(string) || t == typeof(Vector2) || t == typeof(Vector3) || t == typeof(Vector4)
               || t == typeof(Quaternion) || t == typeof(Color) || t == typeof(decimal);
    }

    public static JsonNode? ToJson(object? v) => v switch
    {
        null => null,
        bool b => b,
        float f => R(f),
        double d => Math.Round(d, 9),
        decimal m => m,
        int i => i,
        long l => l,
        string s => s,
        Enum en => en.ToString(),
        Vector2 a => new JsonArray(R(a.X), R(a.Y)),
        Vector3 a => new JsonArray(R(a.X), R(a.Y), R(a.Z)),
        Vector4 a => new JsonArray(R(a.X), R(a.Y), R(a.Z), R(a.W)),
        Quaternion q => new JsonArray(R(q.X), R(q.Y), R(q.Z), R(q.W)),
        Color c => $"#{c.R:X2}{c.G:X2}{c.B:X2}{c.A:X2}",
        _ when v.GetType().IsPrimitive => JsonValue.Create(Convert.ToDouble(v, CultureInfo.InvariantCulture)),
        _ => throw new NotSupportedException($"a {v.GetType().Name} can't be saved as an override"),
    };

    /// <summary><see cref="ToJson"/>, or null for a value that can't be saved.</summary>
    public static JsonNode? ToJsonSafe(object? v)
    {
        try
        {
            return ToJson(v);
        }
        catch { return null; }
    }

    private static JsonNode R(float f) => float.IsFinite(f) ? JsonValue.Create(Math.Round((double)f, 6))! : JsonValue.Create(f.ToString(CultureInfo.InvariantCulture))!;

    public static object? FromJson(JsonNode? j, Type t)
    {
        var u = Nullable.GetUnderlyingType(t);
        if (j == null)
            return u != null || !t.IsValueType ? null : throw new FormatException($"null for a {t.Name}");
        if (u != null)
            t = u;
        float F(JsonNode? x) => x is JsonValue v && v.TryGetValue<double>(out var d) ? (float)d : float.Parse(x!.ToString(), CultureInfo.InvariantCulture);
        float[] A(int n)
        {
            var arr = j as JsonArray ?? throw new FormatException($"expected an array of {n} for a {t.Name}");
            if (arr.Count < n)
                throw new FormatException($"expected {n} numbers for a {t.Name}, got {arr.Count}");
            return arr.Take(n).Select(F).ToArray();
        }
        if (t == typeof(float))
            return F(j);
        if (t == typeof(double))
            return j is JsonValue dv && dv.TryGetValue<double>(out var d) ? d : double.Parse(j.ToString(), CultureInfo.InvariantCulture);
        if (t == typeof(bool))
            return j.GetValue<bool>();
        if (t == typeof(string))
            return j.GetValue<string>();
        if (t.IsEnum)
            return Enum.Parse(t, j.GetValue<string>(), ignoreCase: true);
        if (t == typeof(Vector2))
        {
            var a = A(2);
            return new Vector2(a[0], a[1]);
        }
        if (t == typeof(Vector3))
        {
            var a = A(3);
            return new Vector3(a[0], a[1], a[2]);
        }
        if (t == typeof(Vector4))
        {
            var a = A(4);
            return new Vector4(a[0], a[1], a[2], a[3]);
        }
        if (t == typeof(Quaternion))
        {
            var a = A(4);
            var q = new Quaternion(a[0], a[1], a[2], a[3]);
            return q.LengthSquared() > 1e-12f ? Quaternion.Normalize(q) : Quaternion.Identity;
        }
        if (t == typeof(Color))
            return Editor.MemberPath.ParseColor(j.GetValue<string>());
        if (t == typeof(decimal))
            return (decimal)j.GetValue<double>();
        if (t.IsPrimitive)
            return Convert.ChangeType(j.GetValue<double>(), t, CultureInfo.InvariantCulture);
        throw new NotSupportedException($"a {t.Name} can't be read from an override");
    }

    /// <summary>Two values are the same as far as saving goes (floats to 1e-5 relative).</summary>
    public static bool SameValue(object? a, object? b)
    {
        if (a == null || b == null)
            return a == b;
        try
        {
            return JsonNode.DeepEquals(ToJson(a), ToJson(b));
        }
        catch { return Equals(a, b); }
    }

    // ═════════════════════════════════════════════════════════════════════
    //  path segments
    // ═════════════════════════════════════════════════════════════════════

    private static Seg ParseSeg(string raw)
    {
        int k = 0;
        int hash = raw.LastIndexOf('#');
        string name = raw;
        if (hash > 0 && int.TryParse(raw.AsSpan(hash + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var kk))
        {
            k = kk;
            name = raw[..hash];
        }
        return new Seg(Unescape(name), k);
    }

    private static string Escape(string s)
    {
        if (s.IndexOfAny(['/', '#', '%']) < 0)
            return s;
        var sb = new StringBuilder(s.Length + 8);
        foreach (var c in s)
            sb.Append(c switch
            {
                '/' => "%2F",
                '#' => "%23",
                '%' => "%25",
                _ => c.ToString()
            });
        return sb.ToString();
    }

    private static string Unescape(string s) => s.Contains('%') ? s.Replace("%2F", "/").Replace("%23", "#").Replace("%25", "%") : s;
}
