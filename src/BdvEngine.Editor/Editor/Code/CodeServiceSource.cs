namespace BdvEngine.Editor;

/// <summary>
/// The code-navigation service's source (go to definition, find references, symbol search, outline, hover). It is
/// compiled at runtime by <see cref="RoslynBridge"/> against the Roslyn the live host already loaded (or the SDK's),
/// so the engine itself never references Roslyn. Only JSON strings cross the boundary. Edit it like any C# file:
/// a compile error shows in the Code panel's status line and in <c>/editor/code/status</c>.
/// </summary>
internal static partial class CodeServiceSource
{
    /// <summary>[editor-save] Every part of the service, compiled together (Code/CodeServiceSource*.cs).</summary>
    public static string[] Sources => new[] { Text, EditText, TraceText, PlacementText, ScenesText };

    public const string Text = """"
#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

// BdvEditor code navigation (Editor/Code): compiled at runtime against the Roslyn the live host already loaded, so the
// engine needs no Roslyn reference. JSON in, JSON out (BCL types only cross the boundary).
//   init     {project, engine?, refs[]}       index the project (+ the engine's sources) in the background
//   status   → ready, files, ms
//   symbols  {q, limit}                       declared types/members by (sub)name, project first
//   def      {symbol} | {file, line, col}     declaration locations
//   refs     {symbol | file+line+col, engine} references (file:line:col + the line + containing member)
//   outline  {file}                           types/members of a file
//   hover    {file, line, col | word}         display string, XML doc summary, declaration
//   line     {file, line}                     every symbol used on a line (hover info for each)
// scenes   {}                               every GameScene class and what its code does
// (CodeServiceSource.Scenes.cs)
//   addline  {scene, method, code}            the edit that adds a line to a scene's method
public static class BdvCodeService
{
    private static CodeWorkspace? _ws;
    private static Task? _init;
    private static string? _initError;
    private static readonly object _lock = new();

    public static string Handle(string requestJson)
    {
        var sw = Stopwatch.StartNew();
        JsonObject res;
        try
        {
            var req = JsonNode.Parse(requestJson) as JsonObject ?? new JsonObject();
            res = Dispatch(req);
        }
        catch (Exception e)
        {
            var inner = e is AggregateException { InnerException: { } ie } ? ie : e;
            res = new JsonObject { ["ok"] = false, ["error"] = inner.GetType().Name + ": " + inner.Message };
        }
        if (!res.ContainsKey("ok")) res["ok"] = true;
        res["ms"] = Math.Round(sw.Elapsed.TotalMilliseconds, 1);
        return res.ToJsonString();
    }

    private static JsonObject Dispatch(JsonObject r)
    {
        string cmd = S(r, "cmd") ?? "status";
        if (cmd == "init")
        {
            lock (_lock)
            {
                var project = S(r, "project") ?? throw new ArgumentException("project is required");
                if (_ws != null && _ws.ProjectDir == Path.GetFullPath(project) && _initError == null)
                {
                    // [editor-save] a hot reload: the index survives (this service lives in the host's load context); take the new settings
                    if (r["info"] is JsonObject newInfo) _ws.UpdateInfo(newInfo);
                    return Status();
                }
                var engine = S(r, "engine");
                var refs = (r["refs"] as JsonArray)?.Select(x => x?.ToString() ?? "").Where(x => x.Length > 0).ToList() ?? new List<string>();
                var ws = new CodeWorkspace(project, engine, refs, r["info"] as JsonObject);
                _ws = ws; _initError = null;
                _init = Task.Run(() =>
                {
                    try { ws.Build(); }
                    catch (Exception e) { _initError = e.ToString(); }
                });
            }
            return Status();
        }
        if (cmd == "status") return Status();
        var w = Ready(r);
        switch (cmd)
        {
            case "symbols": return w.Symbols(S(r, "q") ?? "", I(r, "limit") ?? 60, S(r, "kind"));
            case "def": return w.Definition(r);
            case "refs": return w.References(r);
            case "outline": return w.Outline(S(r, "file") ?? throw new ArgumentException("file is required"));
            case "hover": return w.Hover(r);
            case "line": return w.Line(S(r, "file") ?? throw new ArgumentException("file is required"), I(r, "line") ?? 1);
            // [editor-save] the code editor (unsaved buffers, diagnostics, completion, signature help) and inspector write-back
            case "open" or "update": return w.SetOverlay(S(r, "file") ?? throw new ArgumentException("file is required"), S(r, "text"));
            case "close": return w.SetOverlay(S(r, "file") ?? throw new ArgumentException("file is required"), null);
            case "diagnostics": return w.Diagnostics(r);
            case "complete": return w.Complete(r);
            case "signature": return w.SignatureHelp(r);
            case "trace": return w.Trace(r);
            // Phaser-style games: what the scene classes do, and a new line in one of them
            case "scenes": return w.Scenes();
            case "addline": return w.AddLine(r);
            default: throw new ArgumentException($"unknown code command '{cmd}'");
        }
    }

    private static CodeWorkspace Ready(JsonObject r)
    {
        var init = _init;
        if (_ws == null || init == null) throw new InvalidOperationException("not initialised (init first)");
        int wait = I(r, "wait") ?? 120_000;
        if (!init.IsCompleted && !init.Wait(wait)) throw new TimeoutException("still indexing");
        if (_initError != null) throw new InvalidOperationException("indexing failed: " + _initError);
        _ws.RefreshIfStale();
        return _ws;
    }

    private static JsonObject Status()
    {
        var ws = _ws;
        return new JsonObject
        {
            ["ready"] = _init?.IsCompleted == true && _initError == null,
            ["indexing"] = _init != null && !_init.IsCompleted,
            ["error"] = _initError,
            ["project"] = ws?.ProjectDir,
            ["engine"] = ws?.EngineDir,
            ["projectFiles"] = ws?.ProjectFileCount ?? 0,
            ["engineFiles"] = ws?.EngineFileCount ?? 0,
            ["indexMs"] = ws?.IndexMs ?? 0,
            ["diagnostics"] = ws?.ErrorSample,
        };
    }

    internal static string? S(JsonObject o, string k) => o[k] is JsonValue v ? v.ToString() : null;
    internal static int? I(JsonObject o, string k) => o[k] is JsonValue v && int.TryParse(v.ToString(), out var i) ? i : null;
    internal static bool B(JsonObject o, string k) => o[k] is JsonValue v && (v.ToString() is "true" or "1" or "True");
}

internal sealed partial class CodeWorkspace
{
    public readonly string ProjectDir;
    public readonly string? EngineDir;
    private readonly List<string> _refDirs;
    private CSharpCompilation? _engine;
    private CSharpCompilation _project = null!;
    private readonly ConcurrentDictionary<string, (SyntaxTree Tree, long Stamp, bool IsEngine)> _trees = new(StringComparer.Ordinal);
    private CSharpParseOptions _parse = null!;
    private long _lastRefresh;
    private readonly object _swap = new();
    public int ProjectFileCount, EngineFileCount;
    public double IndexMs;
    public string? ErrorSample;

    private static readonly SymbolDisplayFormat Qualified = new(
        globalNamespaceStyle: SymbolDisplayGlobalNamespaceStyle.Omitted,
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
        memberOptions: SymbolDisplayMemberOptions.IncludeContainingType,
        miscellaneousOptions: SymbolDisplayMiscellaneousOptions.UseSpecialTypes);

    private static readonly SymbolDisplayFormat Signature = SymbolDisplayFormat.CSharpErrorMessageFormat
        .WithMemberOptions(SymbolDisplayMemberOptions.IncludeParameters | SymbolDisplayMemberOptions.IncludeType | SymbolDisplayMemberOptions.IncludeContainingType | SymbolDisplayMemberOptions.IncludeModifiers)
        .WithParameterOptions(SymbolDisplayParameterOptions.IncludeType | SymbolDisplayParameterOptions.IncludeName | SymbolDisplayParameterOptions.IncludeDefaultValue | SymbolDisplayParameterOptions.IncludeParamsRefOut)
        .WithKindOptions(SymbolDisplayKindOptions.IncludeTypeKeyword | SymbolDisplayKindOptions.IncludeMemberKeyword);

    public CodeWorkspace(string project, string? engine, List<string> refDirs, JsonObject? info = null)
    {
        ProjectDir = Path.GetFullPath(project);
        EngineDir = engine != null && Directory.Exists(engine) ? Path.GetFullPath(engine) : null;
        _refDirs = refDirs;
        _info = info;
    }

    private const string GlobalUsings =
        "global using global::System;\nglobal using global::System.Collections.Generic;\nglobal using global::System.IO;\nglobal using global::System.Linq;\n" +
        "global using global::System.Net.Http;\nglobal using global::System.Threading;\nglobal using global::System.Threading.Tasks;\n";

    public void Build()
    {
        var sw = Stopwatch.StartNew();
        _parse = ParseOptionsFromInfo();
        var projectFiles = ProjectFiles().ToList();
        bool indexEngine = EngineDir != null && !IsUnder(ProjectDir, EngineDir);
        var engineFiles = indexEngine ? EngineSourceDirs().SelectMany(EnumerateCs).ToList() : new List<string>();
        ProjectFileCount = projectFiles.Count; EngineFileCount = engineFiles.Count;
        Parallel.ForEach(projectFiles.Select(f => (f, false)).Concat(engineFiles.Select(f => (f, true))), new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) },
            x => { var t = ParseFile(x.f); if (t != null) _trees[x.f] = (t, Stamp(x.f), x.Item2); });

        // framework + the engine's package assemblies (never the prebuilt engine itself when its sources are indexed)
        var refs = new List<MetadataReference>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var tpa = (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        string? engineDll = null;
        foreach (var p in tpa.Concat(_refDirs.Where(Directory.Exists).SelectMany(d => Directory.GetFiles(d, "*.dll"))))
        {
            var name = Path.GetFileNameWithoutExtension(p);
            if (name == "BdvEngine") { engineDll ??= p; continue; }
            // indexed from their sources, with the engine
            if (engineFiles.Count > 0 && EnginePlugins.Contains(name)) continue;
            if (name is "Live" || name.StartsWith("Microsoft.CodeAnalysis", StringComparison.Ordinal) || name.StartsWith("BdvCodeService", StringComparison.Ordinal)) continue;
            if (!seen.Add(name)) continue;
            try { refs.Add(MetadataReference.CreateFromFile(p)); } catch { }
        }
        var lib = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true, nullableContextOptions: NullableContextOptions.Enable,
                                               concurrentBuild: true);
        MetadataReference engineRef;
        if (engineFiles.Count > 0)
        {
            var etrees = _trees.Values.Where(v => v.IsEngine).Select(v => v.Tree).Append(CSharpSyntaxTree.ParseText(GlobalUsings, _parse, Path.Combine(EngineDir!, "obj", "GlobalUsings.g.cs"))).ToList();
            _engine = CSharpCompilation.Create("BdvEngine", etrees, refs, lib);
            engineRef = _engine.ToMetadataReference();
        }
        else
        {
            engineDll ??= _refDirs.Select(d => Path.Combine(d, "BdvEngine.dll")).FirstOrDefault(File.Exists);
            if (engineDll == null) throw new FileNotFoundException("BdvEngine.dll not found for the project's references");
            engineRef = MetadataReference.CreateFromFile(engineDll);
        }
        var ptrees = _trees.Values.Where(v => !v.IsEngine).Select(v => v.Tree).ToList();
        var usingsText = GlobalUsingsText();
        if (usingsText.Length > 0) ptrees.Add(_usingsTree = CSharpSyntaxTree.ParseText(usingsText, _parse, Path.Combine(ProjectDir, "obj", "GlobalUsings.g.cs")));
        var projRefs = new List<MetadataReference>(refs) { engineRef };
        _project = CSharpCompilation.Create(Path.GetFileName(ProjectDir.TrimEnd('/')), ptrees, projRefs, ProjectOptions(lib));
        // warm the declaration tables (the first symbol search builds them)
        _project.GetSymbolsWithName(n => n == "__warm__", SymbolFilter.TypeAndMember).Count();
        _engine?.GetSymbolsWithName(n => n == "__warm__", SymbolFilter.TypeAndMember).Count();
        _lastRefresh = Stopwatch.GetTimestamp();
        IndexMs = Math.Round(sw.Elapsed.TotalMilliseconds);
    }

    private bool ProjectUsesImplicitUsings()
    {
        try
        {
            foreach (var f in Directory.GetFiles(ProjectDir, "*.csproj"))
                if (File.ReadAllText(f).Contains("<ImplicitUsings>enable", StringComparison.OrdinalIgnoreCase)) return true;
        }
        catch { }
        return false;
    }

    private static bool IsUnder(string dir, string root) => (dir.TrimEnd('/') + "/").StartsWith(root.TrimEnd('/') + "/", StringComparison.Ordinal);

    private SyntaxTree? ParseFile(string f)
    {
        try
        {
            var text = SourceText.From(File.ReadAllText(f), Encoding.UTF8);
            return CSharpSyntaxTree.ParseText(text, _parse, f);
        }
        catch { return null; }
    }

    private static long Stamp(string f)
    {
        try { var fi = new FileInfo(f); return fi.Exists ? fi.LastWriteTimeUtc.Ticks ^ (fi.Length << 1) : 0; } catch { return 0; }
    }

    // 2026-12-14: the engine's opt-in plugins, one assembly with the engine before the split. Their sources sit beside
    // the engine's (src/BdvEngine.WebCompat, src/BdvEngine.Editor) and are indexed with it: go to definition reaches
    // three.js, the DOM and the editor's sources as before.
    private static readonly string[] EnginePlugins = { "BdvEngine.WebCompat", "BdvEngine.Editor" };

    /// <summary>The engine's source folder, then its plugins' folders beside it that exist.</summary>
    private IEnumerable<string> EngineSourceDirs()
    {
        yield return EngineDir!;
        var srcDir = Path.GetDirectoryName(EngineDir!.TrimEnd('/'));
        if (srcDir == null) yield break;
        foreach (var plugin in EnginePlugins)
        {
            var dir = Path.Combine(srcDir, plugin);
            if (Directory.Exists(dir) && !IsUnder(ProjectDir, dir)) yield return dir;
        }
    }

    public static IEnumerable<string> EnumerateCs(string root)
    {
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var d = stack.Pop();
            string[] files, dirs;
            try { files = Directory.GetFiles(d, "*.cs"); dirs = Directory.GetDirectories(d); } catch { continue; }
            foreach (var f in files) yield return f;
            foreach (var sub in dirs)
            {
                var n = Path.GetFileName(sub);
                if (n.StartsWith('.') || n is "bin" or "obj" or "assets" or "shots" or "node_modules") continue;
                try { if (new DirectoryInfo(sub).LinkTarget != null) continue; } catch { continue; }
                stack.Push(sub);
            }
        }
    }

    /// <summary>Re-parse files that changed on disk (at most every 1.5 s; a stat of every file).</summary>
    public void RefreshIfStale()
    {
        if (Stopwatch.GetElapsedTime(_lastRefresh).TotalMilliseconds < 1500) return;
        lock (_swap)
        {
            _lastRefresh = Stopwatch.GetTimestamp();
            var proj = _project; var eng = _engine;
            bool engChanged = false;
            var current = ProjectFiles().ToHashSet(StringComparer.Ordinal);
            foreach (var f in _overlay.Keys) if (!_trees.TryGetValue(f, out var ov) || !ov.IsEngine) current.Add(f);
            foreach (var (f, v) in _trees.ToArray())
            {
                if (!v.IsEngine && !current.Contains(f))
                {
                    proj = proj.RemoveSyntaxTrees(v.Tree); _trees.TryRemove(f, out _); continue;
                }
                if (_overlay.ContainsKey(f)) continue;   // [editor-save] an unsaved buffer wins over the file on disk
                long st = Stamp(f);
                if (st == v.Stamp) continue;
                var nt = ParseFile(f);
                if (nt == null) continue;
                if (v.IsEngine && eng != null) { eng = eng.ReplaceSyntaxTree(v.Tree, nt); engChanged = true; }
                else proj = proj.ReplaceSyntaxTree(v.Tree, nt);
                _trees[f] = (nt, st, v.IsEngine);
            }
            foreach (var f in current)
            {
                if (_trees.ContainsKey(f)) continue;
                var nt = _overlay.TryGetValue(f, out var otext) ? CSharpSyntaxTree.ParseText(SourceText.From(otext, Encoding.UTF8), _parse, f) : ParseFile(f);
                if (nt == null) continue;
                proj = proj.AddSyntaxTrees(nt);
                _trees[f] = (nt, Stamp(f), false);
            }
            if (engChanged && eng != null)
            {
                var oldRef = proj.References.FirstOrDefault(r => r is CompilationReference);
                if (oldRef != null) proj = proj.ReplaceReference(oldRef, eng.ToMetadataReference());
            }
            _engine = eng; _project = proj;
        }
    }

    // ═════════════════════════════════════════════════════════════════════
    //  queries
    // ═════════════════════════════════════════════════════════════════════

    private IEnumerable<CSharpCompilation> Compilations()
    {
        yield return _project;
        if (_engine != null) yield return _engine;
    }

    private CSharpCompilation? CompilationOf(SyntaxTree t)
    {
        if (_project.ContainsSyntaxTree(t)) return _project;
        if (_engine != null && _engine.ContainsSyntaxTree(t)) return _engine;
        return null;
    }

    private (SyntaxTree Tree, CSharpCompilation Comp)? TreeOf(string file)
    {
        var full = Path.GetFullPath(file);
        if (_trees.TryGetValue(full, out var v))
        {
            var comp = CompilationOf(v.Tree);
            if (comp != null) return (v.Tree, comp);
        }
        return null;
    }

    public JsonObject Symbols(string q, int limit, string? kind)
    {
        q = q.Trim();
        var arr = new JsonArray();
        if (q.Length == 0) return new JsonObject { ["symbols"] = arr };
        string last = q.Contains('.') ? q[(q.LastIndexOf('.') + 1)..] : q;
        string? prefix = q.Contains('.') ? q[..q.LastIndexOf('.')] : null;
        bool exactCase = q.Any(char.IsUpper);
        var hits = new List<(ISymbol Sym, int Score, bool Engine)>();
        foreach (var comp in Compilations())
        {
            bool isEngine = !ReferenceEquals(comp, _project);
            foreach (var s in comp.GetSymbolsWithName(n => Match(n, last) > 0, kind == "type" ? SymbolFilter.Type : SymbolFilter.TypeAndMember))
            {
                if (s.IsImplicitlyDeclared || !s.Locations.Any(l => l.IsInSource)) continue;
                if (s is IMethodSymbol { MethodKind: not (MethodKind.Ordinary or MethodKind.Constructor) }) continue;
                if (prefix != null && !(s.ContainingType?.ToDisplayString(Qualified) ?? s.ContainingNamespace?.ToDisplayString() ?? "").EndsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                int score = Match(s.Name, last) * 10 + (s is INamedTypeSymbol ? 5 : 0) + (isEngine ? 0 : 3);
                hits.Add((s, score, isEngine));
            }
        }
        int Match(string name, string query)
        {
            if (name.Equals(query, StringComparison.Ordinal)) return 6;
            if (name.Equals(query, StringComparison.OrdinalIgnoreCase)) return 5;
            if (name.StartsWith(query, exactCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase)) return 4;
            if (name.Contains(query, exactCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase)) return 2;
            if (Camel(name, query)) return 1;
            return 0;
        }
        foreach (var (s, score, eng) in hits.OrderByDescending(h => h.Score).ThenBy(h => h.Sym.Name.Length).ThenBy(h => h.Sym.Name, StringComparer.Ordinal).Take(limit))
            arr.Add(SymbolJson(s, eng));
        return new JsonObject { ["symbols"] = arr, ["total"] = hits.Count };
    }

    /// <summary>"GDL" matches GameDataLoad: every query letter starts a word, in order.</summary>
    private static bool Camel(string name, string q)
    {
        if (q.Length < 2 || !q.All(char.IsUpper)) return false;
        int k = 0;
        for (int i = 0; i < name.Length && k < q.Length; i++)
            if (char.IsUpper(name[i]) && name[i] == q[k]) k++;
        return k == q.Length;
    }

    private JsonObject SymbolJson(ISymbol s, bool engine)
    {
        var loc = s.Locations.FirstOrDefault(l => l.IsInSource);
        var o = new JsonObject
        {
            ["name"] = s.Name,
            ["kind"] = KindOf(s),
            ["display"] = s.ToDisplayString(Signature),
            ["qualified"] = s.ToDisplayString(Qualified),
            ["container"] = s.ContainingType?.ToDisplayString(Qualified) ?? s.ContainingNamespace?.ToDisplayString(),
            ["engine"] = engine,
        };
        if (loc != null)
        {
            var span = loc.GetLineSpan();
            o["file"] = span.Path; o["line"] = span.StartLinePosition.Line + 1; o["col"] = span.StartLinePosition.Character + 1;
        }
        return o;
    }

    private static string KindOf(ISymbol s) => s switch
    {
        INamedTypeSymbol t => t.TypeKind switch { TypeKind.Interface => "interface", TypeKind.Struct => t.IsRecord ? "record struct" : "struct", TypeKind.Enum => "enum", TypeKind.Delegate => "delegate", _ => t.IsRecord ? "record" : "class" },
        IMethodSymbol m => m.MethodKind == MethodKind.Constructor ? "constructor" : "method",
        IPropertySymbol => "property",
        IFieldSymbol f => f.IsConst ? "const" : f.ContainingType?.TypeKind == TypeKind.Enum ? "enum member" : "field",
        IEventSymbol => "event",
        ILocalSymbol => "local",
        IParameterSymbol => "parameter",
        INamespaceSymbol => "namespace",
        _ => s.Kind.ToString().ToLowerInvariant(),
    };

    /// <summary>Resolve "Type", "Type.Member", "Ns.Type.Member" (or a file position) to symbols.</summary>
    private List<ISymbol> Resolve(JsonObject r)
    {
        var file = BdvCodeService.S(r, "file");
        if (file != null && BdvCodeService.I(r, "line") is int line)
        {
            var s = SymbolAt(file, line, BdvCodeService.I(r, "col"), BdvCodeService.S(r, "word"));
            return s != null ? new List<ISymbol> { s } : new List<ISymbol>();
        }
        var text = (BdvCodeService.S(r, "symbol") ?? throw new ArgumentException("symbol is required")).Trim();
        int paren = text.IndexOf('(');
        if (paren >= 0) text = text[..paren];
        int lt = text.IndexOf('<');
        if (lt >= 0) text = text[..lt];
        text = text.Replace("global::", "");
        var parts = text.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) throw new ArgumentException("empty symbol");
        string last = parts[^1];
        var list = new List<ISymbol>();
        foreach (var comp in Compilations())
            foreach (var s in comp.GetSymbolsWithName(n => n == last, SymbolFilter.TypeAndMember))
            {
                if (s.IsImplicitlyDeclared) continue;
                if (parts.Length > 1)
                {
                    var q = s.ToDisplayString(Qualified);
                    int p = q.IndexOf('(');
                    if (p >= 0) q = q[..p];
                    int g = q.IndexOf('<');
                    if (g >= 0 && g < q.LastIndexOf('.')) q = System.Text.RegularExpressions.Regex.Replace(q, "<[^>]*>", "");
                    if (!(q == text || q.EndsWith("." + text, StringComparison.Ordinal))) continue;
                }
                list.Add(s);
            }
        // types first, then by project before engine
        return list.OrderBy(s => s is INamedTypeSymbol ? 0 : 1).ThenBy(s => _engine != null && s.Locations.Any(l => l.SourceTree != null && _engine.ContainsSyntaxTree(l.SourceTree)) ? 1 : 0).ToList();
    }

    public JsonObject Definition(JsonObject r)
    {
        var syms = Resolve(r);
        var arr = new JsonArray();
        foreach (var s in syms)
        {
            var target = s is IMethodSymbol { MethodKind: MethodKind.Constructor } c && c.IsImplicitlyDeclared ? c.ContainingType : s;
            foreach (var loc in target.Locations.Where(l => l.IsInSource))
            {
                var span = loc.GetLineSpan();
                var o = SymbolJson(target, IsEngine(loc));
                o["file"] = span.Path; o["line"] = span.StartLinePosition.Line + 1; o["col"] = span.StartLinePosition.Character + 1;
                o["text"] = LineText(loc.SourceTree!, span.StartLinePosition.Line);
                arr.Add(o);
            }
            if (target.Locations.All(l => !l.IsInSource))
                arr.Add(new JsonObject { ["name"] = target.Name, ["display"] = target.ToDisplayString(Signature), ["kind"] = KindOf(target), ["metadata"] = target.ContainingAssembly?.Name });
        }
        return new JsonObject { ["definitions"] = arr, ["count"] = arr.Count };
    }

    private bool IsEngine(Location l) => _engine != null && l.SourceTree != null && _engine.ContainsSyntaxTree(l.SourceTree);

    private static string LineText(SyntaxTree t, int line0)
    {
        var text = t.GetText();
        return line0 >= 0 && line0 < text.Lines.Count ? text.Lines[line0].ToString().Trim() : "";
    }

    public JsonObject References(JsonObject r)
    {
        var syms = Resolve(r);
        if (syms.Count == 0) throw new ArgumentException($"no symbol '{BdvCodeService.S(r, "symbol")}'");
        bool includeEngine = BdvCodeService.B(r, "engine");
        int limit = BdvCodeService.I(r, "limit") ?? 2000;
        var targets = syms.Select(s => s.OriginalDefinition).ToList();
        // a type's references include its constructors' call sites
        var names = new HashSet<string>(targets.Select(t => t.Name), StringComparer.Ordinal);
        var arr = new JsonArray();
        int total = 0, filesScanned = 0, filesBound = 0;
        var seen = new HashSet<(string, int, int)>();
        var trees = _trees.Values.Where(v => includeEngine || !v.IsEngine || targets.Any(t => t.Locations.Any(l => l.SourceTree == v.Tree))).Select(v => v.Tree).ToList();
        // static members are almost always written Type.Member outside their own file: prefilter on the type name too
        var staticTypes = targets.Where(t => t is not INamedTypeSymbol && t.IsStatic && t.ContainingType != null).Select(t => t.ContainingType!.Name).ToHashSet();
        var results = new ConcurrentBag<(string File, int Line, int Col, string Text, string Container, bool Decl, bool Engine)>();
        Parallel.ForEach(trees, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) }, tree =>
        {
            Interlocked.Increment(ref filesScanned);
            var text = tree.GetText().ToString();
            if (!names.Any(n => text.Contains(n, StringComparison.Ordinal))) return;
            bool declaring = targets.Any(t => t.Locations.Any(l => l.SourceTree == tree) || t.ContainingType?.Locations.Any(l => l.SourceTree == tree) == true);
            if (staticTypes.Count > 0 && !declaring && !staticTypes.Any(n => text.Contains(n, StringComparison.Ordinal)) && !text.Contains("using static", StringComparison.Ordinal)) return;
            var comp = CompilationOf(tree);
            if (comp == null) return;
            Interlocked.Increment(ref filesBound);
            var model = comp.GetSemanticModel(tree);
            var root = tree.GetRoot();
            foreach (var tok in root.DescendantTokens())
            {
                if (!tok.IsKind(SyntaxKind.IdentifierToken) || !names.Contains(tok.ValueText)) continue;
                var node = tok.Parent;
                if (node == null) continue;
                ISymbol? sym = null;
                bool decl = false;
                try
                {
                    var info = model.GetSymbolInfo(node);
                    sym = info.Symbol ?? info.CandidateSymbols.FirstOrDefault();
                    if (sym == null) { sym = model.GetDeclaredSymbol(node); decl = sym != null; }
                }
                catch { continue; }
                if (sym == null) continue;
                var orig = sym.OriginalDefinition;
                if (orig is IMethodSymbol { MethodKind: MethodKind.Constructor } ctor && !decl) orig = ctor.ContainingType.OriginalDefinition;
                if (orig is IMethodSymbol { ReducedFrom: { } red }) orig = red.OriginalDefinition;
                if (!targets.Any(t => SymbolEqualityComparer.Default.Equals(t, orig) || Overrides(orig, t))) continue;
                var span = tok.GetLocation().GetLineSpan();
                string container = Container(model, node);
                results.Add((tree.FilePath, span.StartLinePosition.Line + 1, span.StartLinePosition.Character + 1, LineText(tree, span.StartLinePosition.Line), container, decl, IsEngine(tok.GetLocation())));
            }
        });
        foreach (var x in results.OrderBy(x => x.Engine).ThenBy(x => x.File, StringComparer.Ordinal).ThenBy(x => x.Line).ThenBy(x => x.Col))
        {
            if (!seen.Add((x.File, x.Line, x.Col))) continue;
            total++;
            if (arr.Count >= limit) continue;
            arr.Add(new JsonObject { ["file"] = x.File, ["line"] = x.Line, ["col"] = x.Col, ["text"] = x.Text, ["container"] = x.Container, ["declaration"] = x.Decl, ["engine"] = x.Engine });
        }
        return new JsonObject
        {
            ["symbol"] = targets[0].ToDisplayString(Signature),
            ["symbols"] = new JsonArray(targets.Select(t => (JsonNode)t.ToDisplayString(Qualified)).ToArray()),
            ["references"] = arr,
            ["count"] = total,
            ["usages"] = results.Count(x => !x.Decl),
            ["filesScanned"] = filesScanned,
            ["filesBound"] = filesBound,
        };
    }

    private static bool Overrides(ISymbol s, ISymbol target)
    {
        for (var m = s; m != null;)
        {
            var o = m switch { IMethodSymbol mm => (ISymbol?)mm.OverriddenMethod, IPropertySymbol pp => pp.OverriddenProperty, IEventSymbol ee => ee.OverriddenEvent, _ => null };
            if (o == null) return false;
            if (SymbolEqualityComparer.Default.Equals(o.OriginalDefinition, target)) return true;
            m = o;
        }
        return false;
    }

    private static string Container(SemanticModel model, SyntaxNode node)
    {
        for (var n = node; n != null; n = n.Parent)
        {
            if (n is MemberDeclarationSyntax or LocalFunctionStatementSyntax or AccessorDeclarationSyntax)
            {
                if (n is AccessorDeclarationSyntax) continue;
                var s = model.GetDeclaredSymbol(n);
                if (s != null) return s.ToDisplayString(SymbolDisplayFormat.CSharpShortErrorMessageFormat);
                if (n is GlobalStatementSyntax) return "<top-level>";
            }
            if (n is CompilationUnitSyntax) return "<top-level>";
        }
        return "";
    }

    public JsonObject Outline(string file)
    {
        var t = TreeOf(file) ?? throw new ArgumentException($"{file} is not indexed");
        var root = t.Tree.GetRoot();
        var arr = new JsonArray();
        void Walk(SyntaxNode n, int depth)
        {
            foreach (var c in n.ChildNodes())
            {
                switch (c)
                {
                    case BaseNamespaceDeclarationSyntax ns: Walk(ns, depth); break;
                    case BaseTypeDeclarationSyntax td:
                        Add(td.Identifier.ValueText + (td is TypeDeclarationSyntax { TypeParameterList: { } tp } ? tp.ToString() : ""), Kind(td), td, depth, td.Identifier, Mods(td.Modifiers));
                        if (td is TypeDeclarationSyntax tds) Walk(tds, depth + 1);
                        if (td is EnumDeclarationSyntax eds) foreach (var m in eds.Members) Add(m.Identifier.ValueText, "enum member", m, depth + 1, m.Identifier, "");
                        break;
                    case DelegateDeclarationSyntax dd: Add(dd.Identifier.ValueText + dd.ParameterList, "delegate", dd, depth, dd.Identifier, Mods(dd.Modifiers)); break;
                    case MethodDeclarationSyntax md: Add($"{md.Identifier.ValueText}{md.TypeParameterList}{Params(md.ParameterList)} : {md.ReturnType}", "method", md, depth, md.Identifier, Mods(md.Modifiers)); break;
                    case ConstructorDeclarationSyntax cd: Add($"{cd.Identifier.ValueText}{Params(cd.ParameterList)}", "constructor", cd, depth, cd.Identifier, Mods(cd.Modifiers)); break;
                    case PropertyDeclarationSyntax pd: Add($"{pd.Identifier.ValueText} : {pd.Type}", "property", pd, depth, pd.Identifier, Mods(pd.Modifiers)); break;
                    case IndexerDeclarationSyntax id: Add($"this{id.ParameterList} : {id.Type}", "indexer", id, depth, id.ThisKeyword, Mods(id.Modifiers)); break;
                    case EventDeclarationSyntax ed: Add($"{ed.Identifier.ValueText} : {ed.Type}", "event", ed, depth, ed.Identifier, Mods(ed.Modifiers)); break;
                    case EventFieldDeclarationSyntax ef:
                        foreach (var v in ef.Declaration.Variables) Add($"{v.Identifier.ValueText} : {ef.Declaration.Type}", "event", ef, depth, v.Identifier, Mods(ef.Modifiers));
                        break;
                    case FieldDeclarationSyntax fd:
                        foreach (var v in fd.Declaration.Variables) Add($"{v.Identifier.ValueText} : {fd.Declaration.Type}", fd.Modifiers.Any(SyntaxKind.ConstKeyword) ? "const" : "field", fd, depth, v.Identifier, Mods(fd.Modifiers));
                        break;
                    case OperatorDeclarationSyntax od: Add($"operator {od.OperatorToken}{Params(od.ParameterList)}", "operator", od, depth, od.OperatorToken, Mods(od.Modifiers)); break;
                    case GlobalStatementSyntax gs when depth == 0 && arr.Count == 0: Add("<top-level statements>", "statements", gs, 0, gs.GetFirstToken(), ""); break;
                }
            }
        }
        void Add(string name, string kind, SyntaxNode node, int depth, SyntaxToken id, string mods)
        {
            var span = id.GetLocation().GetLineSpan();
            var end = node.GetLocation().GetLineSpan().EndLinePosition.Line + 1;
            arr.Add(new JsonObject { ["name"] = name, ["kind"] = kind, ["line"] = span.StartLinePosition.Line + 1, ["col"] = span.StartLinePosition.Character + 1, ["endLine"] = end, ["depth"] = depth, ["modifiers"] = mods });
        }
        static string Params(ParameterListSyntax p) => "(" + string.Join(", ", p.Parameters.Select(x => x.Type?.ToString() ?? x.Identifier.ValueText)) + ")";
        static string Mods(SyntaxTokenList m) => string.Join(" ", m.Select(x => x.ValueText));
        static string Kind(BaseTypeDeclarationSyntax td) => td switch
        {
            InterfaceDeclarationSyntax => "interface", EnumDeclarationSyntax => "enum", StructDeclarationSyntax => "struct",
            RecordDeclarationSyntax rd => rd.ClassOrStructKeyword.IsKind(SyntaxKind.StructKeyword) ? "record struct" : "record", _ => "class",
        };
        Walk(root, 0);
        return new JsonObject { ["file"] = t.Tree.FilePath, ["members"] = arr, ["count"] = arr.Count };
    }

    private ISymbol? SymbolAt(string file, int line, int? col, string? word)
    {
        var t = TreeOf(file) ?? throw new ArgumentException($"{file} is not indexed");
        var text = t.Tree.GetText();
        if (line < 1 || line > text.Lines.Count) return null;
        var l = text.Lines[line - 1];
        int pos;
        if (col is int c) pos = l.Start + Math.Clamp(c - 1, 0, Math.Max(0, l.End - l.Start));
        else if (word != null)
        {
            var s = l.ToString();
            int i = IndexOfWord(s, word);
            if (i < 0) return null;
            pos = l.Start + i;
        }
        else return null;
        var root = t.Tree.GetRoot();
        var tok = root.FindToken(pos);
        if (!tok.IsKind(SyntaxKind.IdentifierToken) && pos > l.Start) { var prev = root.FindToken(pos - 1); if (prev.IsKind(SyntaxKind.IdentifierToken)) tok = prev; }
        var node = tok.Parent;
        if (node == null) return null;
        var model = t.Comp.GetSemanticModel(t.Tree);
        var info = model.GetSymbolInfo(node);
        var sym = info.Symbol ?? info.CandidateSymbols.FirstOrDefault() ?? model.GetDeclaredSymbol(node);
        if (sym == null && node.Parent != null) sym = model.GetSymbolInfo(node.Parent).Symbol ?? model.GetDeclaredSymbol(node.Parent);
        if (sym == null && node is TypeSyntax ts) sym = model.GetTypeInfo(ts).Type;
        if (sym is IMethodSymbol { MethodKind: MethodKind.Constructor } ctor && node is IdentifierNameSyntax && node.Parent is ObjectCreationExpressionSyntax) sym = ctor;
        return sym;
    }

    private static int IndexOfWord(string s, string word)
    {
        for (int i = s.IndexOf(word, StringComparison.Ordinal); i >= 0; i = s.IndexOf(word, i + 1, StringComparison.Ordinal))
        {
            bool startOk = i == 0 || !(char.IsLetterOrDigit(s[i - 1]) || s[i - 1] == '_');
            int e = i + word.Length;
            bool endOk = e >= s.Length || !(char.IsLetterOrDigit(s[e]) || s[e] == '_');
            if (startOk && endOk) return i;
        }
        return -1;
    }

    public JsonObject Hover(JsonObject r)
    {
        var file = BdvCodeService.S(r, "file") ?? throw new ArgumentException("file is required");
        var sym = SymbolAt(file, BdvCodeService.I(r, "line") ?? 1, BdvCodeService.I(r, "col"), BdvCodeService.S(r, "word"));
        if (sym == null) return new JsonObject { ["found"] = false };
        return Describe(sym);
    }

    private JsonObject Describe(ISymbol sym)
    {
        var o = new JsonObject
        {
            ["found"] = true, ["name"] = sym.Name, ["kind"] = KindOf(sym), ["display"] = sym.ToDisplayString(Signature),
            ["qualified"] = sym.ToDisplayString(Qualified),
        };
        var type = sym switch { ILocalSymbol l => l.Type, IParameterSymbol p => p.Type, IFieldSymbol f => f.Type, IPropertySymbol pr => pr.Type, IMethodSymbol m => m.ReturnType, _ => null };
        if (type != null) o["type"] = type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
        var doc = DocSummary(sym);
        if (doc != null) o["doc"] = doc;
        var loc = (sym is IMethodSymbol { MethodKind: MethodKind.Constructor, IsImplicitlyDeclared: true } c ? c.ContainingType : sym).Locations.FirstOrDefault(l => l.IsInSource);
        if (loc != null)
        {
            var span = loc.GetLineSpan();
            o["file"] = span.Path; o["line"] = span.StartLinePosition.Line + 1; o["engine"] = IsEngine(loc);
        }
        else if (sym.ContainingAssembly != null) o["assembly"] = sym.ContainingAssembly.Name;
        return o;
    }

    private static string? DocSummary(ISymbol sym)
    {
        string? xml;
        try { xml = sym.GetDocumentationCommentXml(); } catch { return null; }
        if (string.IsNullOrWhiteSpace(xml)) return null;
        try
        {
            var x = System.Xml.Linq.XElement.Parse(xml.Trim().StartsWith("<member", StringComparison.Ordinal) ? xml : "<member>" + xml + "</member>");
            var sum = x.Element("summary");
            if (sum == null) return null;
            var sb = new StringBuilder();
            foreach (var n in sum.Nodes())
            {
                if (n is System.Xml.Linq.XText t) sb.Append(t.Value);
                else if (n is System.Xml.Linq.XElement e)
                {
                    var cref = e.Attribute("cref")?.Value ?? e.Attribute("name")?.Value ?? e.Attribute("langword")?.Value;
                    if (cref != null) sb.Append(cref.Contains(':') ? cref[(cref.IndexOf(':') + 1)..].Split('.').Last() : cref);
                    else sb.Append(e.Value);
                }
            }
            var text = System.Text.RegularExpressions.Regex.Replace(sb.ToString(), @"\s+", " ").Trim();
            return text.Length > 600 ? text[..600] + "…" : text;
        }
        catch { return null; }
    }

    public JsonObject Line(string file, int line)
    {
        var t = TreeOf(file) ?? throw new ArgumentException($"{file} is not indexed");
        var text = t.Tree.GetText();
        var arr = new JsonArray();
        if (line < 1 || line > text.Lines.Count) return new JsonObject { ["symbols"] = arr };
        var span = text.Lines[line - 1].Span;
        var root = t.Tree.GetRoot();
        var model = t.Comp.GetSemanticModel(t.Tree);
        var seen = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        foreach (var tok in root.DescendantTokens(span))
        {
            if (!tok.IsKind(SyntaxKind.IdentifierToken) || !span.Contains(tok.Span.Start)) continue;
            var node = tok.Parent;
            if (node == null) continue;
            ISymbol? sym;
            try { var info = model.GetSymbolInfo(node); sym = info.Symbol ?? info.CandidateSymbols.FirstOrDefault() ?? model.GetDeclaredSymbol(node); }
            catch { continue; }
            if (sym == null || !seen.Add(sym)) continue;
            var o = Describe(sym);
            o["text"] = tok.ValueText;
            o["col"] = tok.GetLocation().GetLineSpan().StartLinePosition.Character + 1;
            arr.Add(o);
        }
        return new JsonObject { ["file"] = t.Tree.FilePath, ["line"] = line, ["symbols"] = arr };
    }
}
"""";
}
