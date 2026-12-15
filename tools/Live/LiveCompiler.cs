using System.Collections.Immutable;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Text;

namespace BdvLive;

/// <summary>Result of one in-memory build.</summary>
sealed class BuildResult
{
    public int Id;
    public bool Success;
    public byte[]? Pe, Pdb;
    public List<string> Errors = new();
    public int Warnings;
    public double Ms, ParseMs, EmitMs, GenMs;
    /// <summary>TypeScript scripts: tsnet (+ the project's C# API dump) before Roslyn, in ms (0 without TS).</summary>
    public double TsMs;
    public int Files, Reparsed;
    public string AssemblyName = "";
    public long EngineStamp;
    public DateTime FinishedUtc;
    /// <summary>[wyrdmark-kernel] The referenced sibling libraries' images this build was compiled against (Target.Libraries,
    /// dependencies first): the run loads them from memory by name (RunLoadContext).</summary>
    public List<LibraryImage> Libraries = new();
}

/// <summary>[wyrdmark-kernel] One referenced library's in-memory assembly (name, PE, PDB, its build id).</summary>
sealed record LibraryImage(string Name, byte[] Pe, byte[]? Pdb, int Version);

/// <summary>
/// Incremental Roslyn build of a <see cref="Target"/>: keeps the previous <see cref="CSharpCompilation"/>,
/// re-parses only files whose timestamp/size changed and swaps those syntax trees in; source generators
/// (Regex / JSON / LibraryImport, from the SDK's targeting pack) run incrementally through a kept driver.
/// Emits PE + portable PDB to memory (line numbers in stack traces).
/// </summary>
sealed class LiveCompiler
{
    private readonly Target _target;
    private readonly bool _optimize;
    private readonly Dictionary<string, (SyntaxTree Tree, long Stamp)> _trees = new(StringComparer.Ordinal);
    private CSharpCompilation? _compilation;
    private CSharpParseOptions _parse = null!;
    private GeneratorDriver? _driver;
    private string _generatorKey = "";
    private SyntaxTree? _usings;
    private long _engineStamp = -1;
    private static int s_buildSeq;
    /// <summary>The next build id (a build that fails before Roslyn — TypeScript errors — still gets one).</summary>
    public static int NextBuildId() => Interlocked.Increment(ref s_buildSeq);

    /// <summary>Portable PDB for file:line in stack traces (costs a little emit time).</summary>
    public bool EmitPdb = true;

    public LiveCompiler(Target target, bool optimize)
    {
        _target = target;
        _optimize = optimize;
    }

    public static (long Stamp, byte[] Pe, byte[]? Pdb) EngineImage()
    {
        lock (EngineLock)
        {
            var path = Path.Combine(AppContext.BaseDirectory, "BdvEngine.dll");
            long stamp = FileStamp(path);
            foreach (var plugin in EnginePlugins)
                stamp = unchecked(stamp * 31 + FileStamp(PluginPath(plugin)));
            if (_engine.Pe == null || _engine.Stamp != stamp)
            {
                var pdbPath = Path.ChangeExtension(path, ".pdb");
                _engine = (stamp, File.ReadAllBytes(path), File.Exists(pdbPath) ? File.ReadAllBytes(pdbPath) : null);
                _pluginRefs = EnginePlugins.Select(PluginPath).Where(File.Exists)
                    .Select(pluginPath => File.ReadAllBytes(pluginPath))
                    .Select(image => (MetadataReference)MetadataReference.CreateFromImage(image))
                    .ToList();
            }
            return (_engine.Stamp, _engine.Pe!, _engine.Pdb);
        }
    }
    private static readonly object EngineLock = new();
    private static (long Stamp, byte[]? Pe, byte[]? Pdb) _engine;

    /// <summary>2026-12-14 (engine refactor): the engine's opt-in plugins, built next to the host (tools/Live
    /// references BdvEngine.Editor, which brings BdvEngine.WebCompat). Their code was inside BdvEngine.dll before the
    /// split, so the host treats them as part of the engine: a rebuilt plugin changes the engine stamp (the target
    /// reloads, as for an engine rebuild) and game code compiles against the plugin's current image. A run loads its
    /// own copy of each (<see cref="BdvLive.RunLoadContext.EngineLayer"/>); the engine finds them itself (core
    /// Core/EnginePlugins.cs).</summary>
    public static readonly string[] EnginePlugins = { "BdvEngine.WebCompat", "BdvEngine.Editor" };
    private static List<MetadataReference> _pluginRefs = new();

    /// <summary>The plugins' current images as compile references (refreshed with the engine image).</summary>
    public static IReadOnlyList<MetadataReference> EnginePluginRefs()
    {
        lock (EngineLock)
        {
            EngineImage();
            return _pluginRefs;
        }
    }

    private static string PluginPath(string plugin) => Path.Combine(AppContext.BaseDirectory, plugin + ".dll");

    private static long FileStamp(string path)
    {
        var info = new FileInfo(path);
        return info.Exists ? info.LastWriteTimeUtc.Ticks ^ info.Length : 0;
    }

    /// <summary>Settings changed (csproj edited): drop everything and rebuild from scratch.</summary>
    public void Reset()
    {
        _trees.Clear();
        _triggers.Clear();
        _compilation = null;
        _driver = null;
        _generatorKey = "";
        _usings = null;
        _libs.Clear(); _gameLibRefs.Clear();   // [wyrdmark-kernel]
    }

    public BuildResult Build(IReadOnlyDictionary<string, long> files)
    {
        var sw = Stopwatch.StartNew();
        var r = new BuildResult { Id = Interlocked.Increment(ref s_buildSeq), AssemblyName = _target.Settings.AssemblyName ?? _target.AssemblyName };
        var (engineStamp, _, _) = EngineImage();
        r.EngineStamp = engineStamp;
        var tParse = Stopwatch.StartNew();
        // [wyrdmark-kernel] the referenced sibling libraries first, each into its own assembly (dependencies first)
        int libReparsed = 0;
        if (_target.Settings.Libraries.Count > 0)
        {
            libReparsed = BuildLibraries(files, r);
            if (r.Errors.Count > 0)
            {
                r.ParseMs = tParse.Elapsed.TotalMilliseconds; r.Files = files.Count; r.Reparsed = libReparsed;
                r.Success = false; r.Ms = sw.Elapsed.TotalMilliseconds; r.FinishedUtc = DateTime.UtcNow;
                return r;
            }
        }
        var (comp, reparsed) = UpdateTrees(files);
        r.ParseMs = tParse.Elapsed.TotalMilliseconds;
        r.Files = files.Count;
        r.Reparsed = reparsed + libReparsed;
        return Finish(r, comp, sw);
    }

    // ── [wyrdmark-kernel] referenced library projects (Target.Libraries): one incremental compilation each ──

    private sealed class LibUnit
    {
        public required Library Lib;
        public readonly Dictionary<string, (SyntaxTree Tree, long Stamp)> Trees = new(StringComparer.Ordinal);
        public readonly System.Collections.Concurrent.ConcurrentDictionary<string, HashSet<string>> Triggers = new();
        public CSharpCompilation? Comp;
        public CSharpParseOptions Parse = null!;
        public GeneratorDriver? Driver;
        public string GeneratorKey = "";
        public long EngineStamp = -1;
        public string RefKey = "";
        public LibraryImage? Image;
        public MetadataReference? Ref;
        public bool Dirty = true;
        public string Prefix => Lib.Dir.EndsWith(Path.DirectorySeparatorChar) ? Lib.Dir : Lib.Dir + Path.DirectorySeparatorChar;
    }
    private readonly List<LibUnit> _libs = new();
    private static int s_libSeq;

    private LibUnit UnitOf(Library lib)
    {
        var u = _libs.FirstOrDefault(x => x.Lib.ProjectFile == lib.ProjectFile);
        if (u == null || !ReferenceEquals(u.Lib, lib)) { if (u != null) _libs.Remove(u); u = new LibUnit { Lib = lib }; _libs.Add(u); }
        return u;
    }

    /// <summary>Is this source file a referenced library's (compiled there, not into the game)?</summary>
    private bool LibraryOwns(string path)
    {
        foreach (var l in _target.Settings.Libraries)
        {
            var dir = l.Dir.EndsWith(Path.DirectorySeparatorChar) ? l.Dir : l.Dir + Path.DirectorySeparatorChar;
            if (path.StartsWith(dir, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    /// <summary>Build every referenced library whose sources (or whose dependencies' images, or the engine) changed, into its own
    /// in-memory assembly; their diagnostics go into <paramref name="r"/>. Returns the files re-parsed.</summary>
    private int BuildLibraries(IReadOnlyDictionary<string, long> files, BuildResult r)
    {
        var (engineStamp, enginePe, _) = EngineImage();
        int reparsed = 0;
        var built = new Dictionary<string, LibUnit>(StringComparer.Ordinal);
        foreach (var lib in _target.Settings.Libraries)
        {
            var u = UnitOf(lib);
            var s = lib.Settings;
            var mine = files.Where(f => f.Key.StartsWith(u.Prefix, StringComparison.Ordinal)).ToDictionary(f => f.Key, f => f.Value, StringComparer.Ordinal);
            // its references: the framework, the engine core + layers (as the game), the images of the libraries it references
            var deps = s.Libraries.Select(d => built.TryGetValue(d.ProjectFile, out var du) ? du : null).Where(d => d?.Ref != null).Select(d => d!).ToList();
            var refKey = string.Join(";", deps.Select(d => d.Lib.Name + ":" + d.Image!.Version));
            if (u.Comp == null || u.EngineStamp != engineStamp || u.RefKey != refKey)
            {
                u.Parse = new CSharpParseOptions(ParseLangVersion(s.LangVersion), DocumentationMode.None, SourceCodeKind.Regular, Defines(s));
                var refs = new List<MetadataReference>(FrameworkRefs.Value) { MetadataReference.CreateFromImage(enginePe) };
                refs.AddRange(EnginePluginRefs());
                refs.AddRange(EngineDependencyRefs.Value);
                refs.AddRange(deps.Select(d => d.Ref!));
                var opts = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,
                        optimizationLevel: _optimize ? OptimizationLevel.Release : OptimizationLevel.Debug,
                        allowUnsafe: s.AllowUnsafe, nullableContextOptions: ParseNullable(s.Nullable), concurrentBuild: true,
                        generalDiagnosticOption: s.WarningsAsErrors ? ReportDiagnostic.Error : ReportDiagnostic.Default)
                    .WithSpecificDiagnosticOptions(s.NoWarn.Concat(new[] { "CS1701", "CS1702", "CS8019" })
                        .Distinct().Select(id => new KeyValuePair<string, ReportDiagnostic>(id, ReportDiagnostic.Suppress)));
                var extra = new List<SyntaxTree>();
                var gu = s.GlobalUsingsText();
                if (gu.Length > 0) extra.Add(CSharpSyntaxTree.ParseText(SourceText.From(gu, Encoding.UTF8), u.Parse, path: $"obj/live/{lib.Name}.GlobalUsings.g.cs"));
                if (s.InternalsVisibleTo.Count > 0)
                    extra.Add(CSharpSyntaxTree.ParseText(SourceText.From(string.Concat(s.InternalsVisibleTo.Select(n => $"[assembly: global::System.Runtime.CompilerServices.InternalsVisibleTo(\"{n}\")]\n")), Encoding.UTF8), u.Parse, path: $"obj/live/{lib.Name}.AssemblyInfo.g.cs"));
                // (the kept trees were parsed with the same options unless the settings changed: Reset() clears units then)
                u.Comp = CSharpCompilation.Create(lib.Name, u.Trees.Values.Select(t => t.Tree).Concat(extra), refs, opts);
                u.EngineStamp = engineStamp; u.RefKey = refKey; u.Driver = null; u.GeneratorKey = ""; u.Dirty = true;
            }
            var comp = u.Comp;
            foreach (var k in u.Trees.Keys.Where(k => !mine.ContainsKey(k)).ToList()) { comp = comp.RemoveSyntaxTrees(u.Trees[k].Tree); u.Trees.Remove(k); u.Triggers.TryRemove(k, out _); u.Dirty = true; }
            var changed = mine.Where(f => !u.Trees.TryGetValue(f.Key, out var t) || t.Stamp != f.Value).Select(f => f.Key).ToList();
            var parsed = new (string Path, SyntaxTree Tree)[changed.Count];
            Parallel.For(0, changed.Count, i => parsed[i] = (changed[i], ParseFile(changed[i], u.Parse, u.Triggers)));
            foreach (var (path, tree) in parsed)
            {
                if (u.Trees.TryGetValue(path, out var old)) comp = comp.ReplaceSyntaxTree(old.Tree, tree);
                else comp = comp.AddSyntaxTrees(tree);
                u.Trees[path] = (tree, mine[path]);
            }
            u.Comp = comp;
            reparsed += changed.Count;
            if (changed.Count > 0) u.Dirty = true;
            if (u.Dirty || u.Image == null)
            {
                // generators the library's sources ask for
                var final = comp;
                var gens = WantedGenerators(u.Triggers);
                if (gens.Key.Length > 0)
                {
                    if (u.Driver == null || gens.Key != u.GeneratorKey) { u.Driver = CSharpGeneratorDriver.Create(gens.Generators, parseOptions: u.Parse); u.GeneratorKey = gens.Key; }
                    u.Driver = u.Driver.RunGeneratorsAndUpdateCompilation(comp, out var withGen, out var genDiags);
                    final = (CSharpCompilation)withGen;
                    foreach (var d in genDiags.Where(d => d.Severity == DiagnosticSeverity.Error)) r.Errors.Add(Format(d));
                }
                using var pe = new MemoryStream();
                using var pdb = new MemoryStream();
                var emit = EmitPdb
                    ? final.Emit(pe, pdb, options: new EmitOptions(debugInformationFormat: DebugInformationFormat.PortablePdb, pdbFilePath: lib.Name + ".pdb"))
                    : final.Emit(pe);
                foreach (var d in emit.Diagnostics)
                {
                    if (d.Severity == DiagnosticSeverity.Error) r.Errors.Add(Format(d));
                    else if (d.Severity == DiagnosticSeverity.Warning) r.Warnings++;
                }
                if (!emit.Success || r.Errors.Count > 0) return reparsed;   // (the game is not built against a broken library)
                var image = pe.ToArray();
                u.Image = new LibraryImage(lib.Name, image, EmitPdb ? pdb.ToArray() : null, Interlocked.Increment(ref s_libSeq));
                u.Ref = MetadataReference.CreateFromImage(image);
                u.Dirty = false;
            }
            built[lib.ProjectFile] = u;
            r.Libraries.Add(u.Image!);
        }
        return reparsed;
    }

    /// <summary>The game's compilation references the current library images (replaced when a library was rebuilt).</summary>
    private CSharpCompilation SyncLibraryRefs(CSharpCompilation comp)
    {
        foreach (var lib in _target.Settings.Libraries)
        {
            var u = _libs.FirstOrDefault(x => ReferenceEquals(x.Lib, lib));
            if (u?.Ref == null) continue;
            if (_gameLibRefs.TryGetValue(lib.ProjectFile, out var old))
            {
                if (ReferenceEquals(old, u.Ref)) continue;
                comp = comp.ReplaceReference(old, u.Ref);
            }
            else comp = comp.AddReferences(u.Ref);
            _gameLibRefs[lib.ProjectFile] = u.Ref;
        }
        return comp;
    }
    private readonly Dictionary<string, MetadataReference> _gameLibRefs = new(StringComparer.Ordinal);

    /// <summary>Bring the kept compilation up to date with <paramref name="files"/> (path → stamp): re-parse the changed
    /// ones, drop the removed ones. Returns the compilation and how many files were parsed. (TypeScript projects read the
    /// project's C# API from it before tsnet runs: TsScripts.)</summary>
    public (CSharpCompilation Comp, int Reparsed) UpdateTrees(IReadOnlyDictionary<string, long> files)
    {
        var s = _target.Settings;
        var (engineStamp, enginePe, _) = EngineImage();
        if (_compilation == null || engineStamp != _engineStamp)
        {
            _parse = new CSharpParseOptions(ParseLangVersion(s.LangVersion), DocumentationMode.None, SourceCodeKind.Regular, Defines(s));
            var refs = new List<MetadataReference>(FrameworkRefs.Value) { MetadataReference.CreateFromImage(enginePe) };
            refs.AddRange(EnginePluginRefs());
            refs.AddRange(EngineDependencyRefs.Value);
            var opts = new CSharpCompilationOptions(
                    s.OutputExe ? OutputKind.ConsoleApplication : OutputKind.DynamicallyLinkedLibrary,
                    optimizationLevel: _optimize ? OptimizationLevel.Release : OptimizationLevel.Debug,
                    allowUnsafe: s.AllowUnsafe,
                    nullableContextOptions: ParseNullable(s.Nullable),
                    concurrentBuild: true,
                    generalDiagnosticOption: s.WarningsAsErrors ? ReportDiagnostic.Error : ReportDiagnostic.Default)
                .WithSpecificDiagnosticOptions(s.NoWarn.Concat(new[] { "CS1701", "CS1702", "CS8019" })
                    .Distinct().Select(id => new KeyValuePair<string, ReportDiagnostic>(id, ReportDiagnostic.Suppress)));
            if (s.OutputExe && !string.IsNullOrEmpty(s.StartupObject)) opts = opts.WithMainTypeName(s.StartupObject);
            // web projects: the generated C# has hundreds of thousands of lines whose warnings nobody reads (dotnet build hides
            // them the same way through BdvWebGame.targets); errors still come through
            if (_target.IsWeb) opts = opts.WithWarningLevel(0);
            // (trees kept across an engine swap were parsed with the same options: Reset() clears them when settings change)
            var globalUsings = s.GlobalUsingsText();   // implicit usings + <Using> items, like MSBuild's GlobalUsings.g.cs
            _usings = globalUsings.Length > 0 ? CSharpSyntaxTree.ParseText(SourceText.From(globalUsings, Encoding.UTF8), _parse, path: "obj/live/GlobalUsings.g.cs") : null;
            var ivt = s.InternalsVisibleTo.Count == 0 ? Array.Empty<SyntaxTree>() : new[] { CSharpSyntaxTree.ParseText(SourceText.From(string.Concat(s.InternalsVisibleTo.Select(n => $"[assembly: global::System.Runtime.CompilerServices.InternalsVisibleTo(\"{n}\")]\n")), Encoding.UTF8), _parse, path: "obj/live/AssemblyInfo.g.cs") };   // [wyrdmark-kernel]
            _compilation = CSharpCompilation.Create(_target.Settings.AssemblyName ?? _target.AssemblyName, _trees.Values.Select(t => t.Tree).Concat(_usings != null ? new[] { _usings } : Array.Empty<SyntaxTree>()).Concat(ivt), refs, opts);
            _gameLibRefs.Clear();   // [wyrdmark-kernel]
            _engineStamp = engineStamp;
            _driver = null; _generatorKey = "";
        }

        // ── incremental tree update ──
        var comp = SyncLibraryRefs(_compilation);   // [wyrdmark-kernel] the referenced libraries' current images
        // [wyrdmark-kernel] a referenced library's files compile into its own assembly (BuildLibraries), not into the game
        if (_target.Settings.Libraries.Count > 0) files = files.Where(f => !LibraryOwns(f.Key)).ToDictionary(f => f.Key, f => f.Value, StringComparer.Ordinal);
        var removed = _trees.Keys.Where(k => !files.ContainsKey(k)).ToList();
        foreach (var k in removed) { comp = comp.RemoveSyntaxTrees(_trees[k].Tree); _trees.Remove(k); _triggers.TryRemove(k, out _); }
        var changed = files.Where(f => !_trees.TryGetValue(f.Key, out var t) || t.Stamp != f.Value).Select(f => f.Key).ToList();
        var parsed = new (string Path, SyntaxTree Tree)[changed.Count];
        Parallel.For(0, changed.Count, i => parsed[i] = (changed[i], ParseFile(changed[i])));
        foreach (var (path, tree) in parsed)
        {
            if (_trees.TryGetValue(path, out var old)) comp = comp.ReplaceSyntaxTree(old.Tree, tree);
            else comp = comp.AddSyntaxTrees(tree);
            _trees[path] = (tree, files[path]);
        }
        _compilation = comp;
        return (comp, changed.Count);
    }

    private BuildResult Finish(BuildResult r, CSharpCompilation comp, Stopwatch sw)
    {
        // ── source generators (only those the sources ask for) ──
        var tGen = Stopwatch.StartNew();
        var final = comp;
        var gens = WantedGenerators();
        if (gens.Key.Length > 0)
        {
            if (_driver == null || gens.Key != _generatorKey)
            {
                _driver = CSharpGeneratorDriver.Create(gens.Generators, parseOptions: _parse);
                _generatorKey = gens.Key;
            }
            _driver = _driver.RunGeneratorsAndUpdateCompilation(comp, out var withGen, out var genDiags);
            final = (CSharpCompilation)withGen;
            foreach (var d in genDiags.Where(d => d.Severity == DiagnosticSeverity.Error)) r.Errors.Add(Format(d));
        }
        r.GenMs = tGen.Elapsed.TotalMilliseconds;

        // ── emit ──
        var tEmit = Stopwatch.StartNew();
        using var pe = new MemoryStream();
        using var pdb = new MemoryStream();
        var emit = EmitPdb
            ? final.Emit(pe, pdb, options: new EmitOptions(debugInformationFormat: DebugInformationFormat.PortablePdb, pdbFilePath: r.AssemblyName + ".pdb"))
            : final.Emit(pe);
        r.EmitMs = tEmit.Elapsed.TotalMilliseconds;
        foreach (var d in emit.Diagnostics)
        {
            if (d.Severity == DiagnosticSeverity.Error) r.Errors.Add(Format(d));
            else if (d.Severity == DiagnosticSeverity.Warning) r.Warnings++;
        }
        r.Success = emit.Success && r.Errors.Count == 0;
        if (r.Success) { r.Pe = pe.ToArray(); r.Pdb = EmitPdb ? pdb.ToArray() : null; }
        r.Ms = sw.Elapsed.TotalMilliseconds;
        r.FinishedUtc = DateTime.UtcNow;
        return r;
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, HashSet<string>> _triggers = new();

    private SyntaxTree ParseFile(string path) => ParseFile(path, _parse, _triggers);

    private SyntaxTree ParseFile(string path, CSharpParseOptions parse, System.Collections.Concurrent.ConcurrentDictionary<string, HashSet<string>> triggers)
    {
        var text = File.ReadAllText(path);
        triggers[path] = GeneratorMap.Where(g => text.Contains(g.Trigger, StringComparison.Ordinal)).Select(g => g.Trigger).ToHashSet();
        if (_target.IsSketch) text = StripDirectives(text);
        var tree = CSharpSyntaxTree.ParseText(SourceText.From(text, Encoding.UTF8), parse, path: path);
        return LiveRewriter.Apply(tree);
    }

    /// <summary><c>#:project</c> / <c>#:property</c> lines become comments (same line count, so positions hold).</summary>
    private static string StripDirectives(string text)
    {
        if (!text.Contains("#:")) return text;
        var lines = text.Split('\n');
        for (int i = 0; i < lines.Length; i++)
            if (lines[i].TrimStart().StartsWith("#:")) lines[i] = "//" + lines[i];
        return string.Join('\n', lines);
    }

    public static string Format(Diagnostic d)
    {
        var span = d.Location.GetMappedLineSpan();
        var file = span.Path;
        if (!string.IsNullOrEmpty(file) && Path.IsPathRooted(file))
        {
            var rel = Path.GetRelativePath(Directory.GetCurrentDirectory(), file);
            if (!rel.StartsWith("../../..")) file = rel;
        }
        var sev = d.Severity == DiagnosticSeverity.Error ? "error" : "warning";
        return string.IsNullOrEmpty(file)
            ? $"{sev} {d.Id}: {d.GetMessage()}"
            : $"{file}({span.StartLinePosition.Line + 1},{span.StartLinePosition.Character + 1}): {sev} {d.Id}: {d.GetMessage()}";
    }

    // ── options ────────────────────────────────────────────────────────────

    private IEnumerable<string> Defines(CompileSettings s)
    {
        var d = new List<string> { "TRACE", _optimize ? "RELEASE" : "DEBUG", "NET", "NET10_0", "NETCOREAPP" };
        for (int v = 5; v <= 10; v++) d.Add($"NET{v}_0_OR_GREATER");
        d.AddRange(new[] { "NETCOREAPP1_0_OR_GREATER", "NETCOREAPP1_1_OR_GREATER", "NETCOREAPP2_0_OR_GREATER", "NETCOREAPP2_1_OR_GREATER",
                           "NETCOREAPP2_2_OR_GREATER", "NETCOREAPP3_0_OR_GREATER", "NETCOREAPP3_1_OR_GREATER" });
        d.AddRange(s.Defines);
        return d.Distinct();
    }

    private static LanguageVersion ParseLangVersion(string? v)
    {
        if (string.IsNullOrWhiteSpace(v)) v = "14.0";   // the SDK's default for net10.0
        return LanguageVersionFacts.TryParse(v, out var lv) ? lv : LanguageVersion.Default;
    }

    private static NullableContextOptions ParseNullable(string v) => v.ToLowerInvariant() switch
    {
        "enable" => NullableContextOptions.Enable,
        "warnings" => NullableContextOptions.Warnings,
        "annotations" => NullableContextOptions.Annotations,
        _ => NullableContextOptions.Disable,
    };

    // ── references ─────────────────────────────────────────────────────────

    public static string DotnetRoot =>
        Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", ".."));

    private static string? RefPackDir()
    {
        var packs = Path.Combine(DotnetRoot, "packs", "Microsoft.NETCore.App.Ref");
        if (!Directory.Exists(packs)) return null;
        var major = Environment.Version.Major;
        var best = Directory.GetDirectories(packs)
            .Select(d => (d, v: Version.TryParse(Path.GetFileName(d).Split('-')[0], out var ver) ? ver : null))
            .Where(x => x.v != null && x.v.Major == major)
            .OrderByDescending(x => x.v).FirstOrDefault();
        return best.d;
    }

    private static readonly Lazy<List<MetadataReference>> FrameworkRefs = new(() =>
    {
        var pack = RefPackDir();
        var dir = pack != null ? Path.Combine(pack, "ref", $"net{Environment.Version.Major}.0") : null;
        if (dir == null || !Directory.Exists(dir)) dir = RuntimeEnvironment.GetRuntimeDirectory();
        return Directory.GetFiles(dir, "*.dll")
            .Select(f => (MetadataReference)MetadataReference.CreateFromFile(f)).ToList();
    });

    /// <summary>The engine's own dependencies (Silk.NET, ImGui.NET, Stb*) from the host's output folder.</summary>
    private static readonly Lazy<List<MetadataReference>> EngineDependencyRefs = new(() =>
        Directory.GetFiles(AppContext.BaseDirectory, "*.dll")
            .Where(f =>
            {
                var n = Path.GetFileName(f);
                // (the plugins come from EnginePluginRefs: fresh images)
                bool enginePlugin = EnginePlugins.Contains(Path.GetFileNameWithoutExtension(n));
                bool roslyn = n.StartsWith("Microsoft.CodeAnalysis", StringComparison.Ordinal);
                return n != "BdvEngine.dll" && n != "Live.dll" && !enginePlugin && !roslyn;
            })
            .Select(f => (MetadataReference)MetadataReference.CreateFromFile(f)).ToList());

    // ── generators ─────────────────────────────────────────────────────────

    private static readonly (string Trigger, string Dll)[] GeneratorMap =
    {
        ("GeneratedRegex", "System.Text.RegularExpressions.Generator.dll"),
        ("JsonSerializable", "System.Text.Json.SourceGeneration.dll"),
        ("LibraryImport", "Microsoft.Interop.LibraryImportGenerator.dll"),
    };

    private (string Key, List<ISourceGenerator> Generators) WantedGenerators() => WantedGenerators(_triggers);

    private (string Key, List<ISourceGenerator> Generators) WantedGenerators(System.Collections.Concurrent.ConcurrentDictionary<string, HashSet<string>> triggers)
    {
        var want = new List<string>();
        foreach (var (trigger, dll) in GeneratorMap)
            if (triggers.Values.Any(set => set.Contains(trigger)))
                want.Add(dll);
        var key = string.Join(";", want);
        if (key.Length == 0) return ("", new List<ISourceGenerator>());
        var list = new List<ISourceGenerator>();
        foreach (var dll in want)
        {
            if (!GeneratorCache.TryGetValue(dll, out var gens))
            {
                gens = new List<ISourceGenerator>();
                var dir = AnalyzerDir();
                var path = dir != null ? Path.Combine(dir, dll) : null;
                if (path != null && File.Exists(path))
                {
                    var reference = new AnalyzerFileReference(path, Loader.Instance);
                    foreach (var g in reference.GetGenerators(LanguageNames.CSharp)) gens.Add(g);
                }
                else Console.WriteLine($"[live] source generator {dll} not found in the SDK targeting pack");
                GeneratorCache[dll] = gens;
            }
            list.AddRange(gens);
        }
        return (key, list);
    }

    private static readonly Dictionary<string, List<ISourceGenerator>> GeneratorCache = new();

    private static string? AnalyzerDir()
    {
        var pack = RefPackDir();
        var dir = pack != null ? Path.Combine(pack, "analyzers", "dotnet", "cs") : null;
        return dir != null && Directory.Exists(dir) ? dir : null;
    }

    private sealed class Loader : IAnalyzerAssemblyLoader
    {
        public static readonly Loader Instance = new();
        private Loader()
        {
            AssemblyLoadContext.Default.Resolving += (ctx, name) =>
            {
                var dir = AnalyzerDir();
                var p = dir != null ? Path.Combine(dir, name.Name + ".dll") : null;
                return p != null && File.Exists(p) ? ctx.LoadFromAssemblyPath(p) : null;
            };
        }
        public void AddDependencyLocation(string fullPath) { }
        public Assembly LoadFromPath(string fullPath) => AssemblyLoadContext.Default.LoadFromAssemblyPath(fullPath);
    }
}

/// <summary>Source rewrites that keep a hosted program from taking the host down with it:
/// <c>Environment.Exit(n)</c> → <c>LiveHosting.Exit(n)</c> (ends the run, host stays up) and
/// <c>Environment.GetCommandLineArgs()</c> → <c>LiveHosting.CommandLineArgs()</c> (the run's args).
/// Positions are preserved (same line), so diagnostics and stack traces point at the original source.</summary>
static class LiveRewriter
{
    public static SyntaxTree Apply(SyntaxTree tree)
    {
        if (!tree.TryGetText(out var text)) text = tree.GetText();
        var s = text.ToString();
        if (!s.Contains("Environment.Exit", StringComparison.Ordinal) && !s.Contains("GetCommandLineArgs", StringComparison.Ordinal)) return tree;
        var root = new Rewriter().Visit(tree.GetRoot());
        return tree.WithRootAndOptions(root, tree.Options);
    }

    private sealed class Rewriter : CSharpSyntaxRewriter
    {
        public override SyntaxNode? VisitInvocationExpression(InvocationExpressionSyntax node)
        {
            var visited = (InvocationExpressionSyntax)base.VisitInvocationExpression(node)!;
            if (visited.Expression is MemberAccessExpressionSyntax ma && IsEnvironment(ma.Expression))
            {
                string? replacement = ma.Name.Identifier.Text switch
                {
                    "Exit" => "global::BdvEngine.Dev.LiveHosting.Exit",
                    "GetCommandLineArgs" => "global::BdvEngine.Dev.LiveHosting.CommandLineArgs",
                    _ => null,
                };
                if (replacement != null)
                    return visited.WithExpression(SyntaxFactory.ParseExpression(replacement).WithTriviaFrom(ma));
            }
            return visited;
        }

        private static bool IsEnvironment(ExpressionSyntax e)
        {
            var t = e.ToString().Replace(" ", "");
            return t is "Environment" or "System.Environment" or "global::System.Environment";
        }
    }
}
