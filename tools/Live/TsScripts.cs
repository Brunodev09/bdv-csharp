using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace BdvLive;

/// <summary>
/// TypeScript scripts of a project target (docs/TSNET.md "Script projects"): every build first runs tsnet on the project's
/// <c>scripts/**/*.ts</c> (a long-lived <c>tsnet serve</c> process keeps the TypeScript program and the engine API loaded,
/// so a save costs a few hundred milliseconds), then compiles the generated C# (<c>obj/tsnet/*.cs</c>, only changed files
/// rewritten → re-parsed) with the project's own C# in one Roslyn compilation. TypeScript errors fail the build at their
/// <c>.ts</c> file:line (the last good build keeps running); C# errors in generated code map back through <c>#line</c>.
/// The project's C# API (module <c>'bdv:csharp'</c>) is dumped from the compilation the host already holds.
/// </summary>
sealed class TsScripts
{
    private readonly Target _t;
    private readonly string _ns;
    private string _apiKey = "";

    public TsScripts(Target t)
    {
        _t = t;
        _ns = RootNamespace(t);
    }

    public string OutDir => Path.Combine(_t.Path, "obj", "tsnet");
    private string ApiFile => Path.Combine(OutDir, "project-api.json");

    /// <summary>A project target with TypeScript scripts (<c>scripts/**/*.ts</c>).</summary>
    public static bool Has(Target t) => t.Kind == "project" && Directory.Exists(Path.Combine(t.Path, "scripts")) && TsFiles(Path.Combine(t.Path, "scripts")).Any(f => !f.EndsWith(".d.ts"));

    /// <summary>The .ts files a change of which rebuilds (the project's, bin / obj / node_modules / hidden folders skipped) and
    /// tsconfig.json.</summary>
    public static IEnumerable<string> WatchFiles(Target t)
    {
        var cfg = Path.Combine(t.Path, "tsconfig.json");
        if (File.Exists(cfg)) yield return cfg;
        foreach (var f in TsFiles(t.Path)) yield return f;
    }

    private static IEnumerable<string> TsFiles(string root)
    {
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var d = stack.Pop();
            string[] files, dirs;
            try { files = Directory.GetFiles(d, "*.ts"); dirs = Directory.GetDirectories(d); } catch { continue; }
            foreach (var f in files) yield return f;
            foreach (var sub in dirs)
            {
                var name = Path.GetFileName(sub);
                if (name.StartsWith('.') || name is "bin" or "obj" or "node_modules" or "assets" or "shots") continue;
                try { if (new DirectoryInfo(sub).LinkTarget != null) continue; } catch { continue; }
                stack.Push(sub);
            }
        }
    }

    /// <summary>The project's RootNamespace (csproj), else its assembly name.</summary>
    public static string RootNamespace(Target t)
    {
        if (t.ProjectFile != null)
        {
            try
            {
                var m = Regex.Match(File.ReadAllText(t.ProjectFile), @"<RootNamespace>\s*([^<]+?)\s*</RootNamespace>");
                if (m.Success) return m.Groups[1].Value;
            }
            catch { }
        }
        var n = Regex.Replace(t.AssemblyName, @"[^A-Za-z0-9_]", "_");
        return n.Length > 0 && char.IsDigit(n[0]) ? "_" + n : n;
    }

    private string _lastGapWarnings = "";

    /// <summary>One build: C# API → tsnet → Roslyn over <paramref name="csSources"/> + the generated C#.</summary>
    public BuildResult Build(LiveCompiler compiler, IReadOnlyDictionary<string, long> csSources)
    {
        var sw = Stopwatch.StartNew();
        Directory.CreateDirectory(OutDir);
        var generated = () => Directory.GetFiles(OutDir, "*.cs").ToDictionary(f => f, Stamp);

        // 1. the project's own C# classes for the scripts ('bdv:csharp'), when the C# sources changed since the last dump
        var tApi = Stopwatch.StartNew();
        var key = string.Join("|", csSources.OrderBy(k => k.Key, StringComparer.Ordinal).Select(k => k.Key + ":" + k.Value));
        if (key != _apiKey && csSources.Count > 0)
        {
            var all = new Dictionary<string, long>(csSources);
            foreach (var (f, st) in generated()) all[f] = st;
            var (comp, _) = compiler.UpdateTrees(all);
            var outDir = OutDir + Path.DirectorySeparatorChar;
            var json = ProjectApi.Dump(comp, tree => !tree.FilePath.StartsWith(outDir, StringComparison.Ordinal) && !tree.FilePath.EndsWith("GlobalUsings.g.cs"), _ns);
            if (!File.Exists(ApiFile) || File.ReadAllText(ApiFile) != json) File.WriteAllText(ApiFile, json, new UTF8Encoding(false));
            _apiKey = key;
        }
        double apiMs = tApi.Elapsed.TotalMilliseconds;

        // 2. tsnet
        var tTs = Stopwatch.StartNew();
        JsonObject reply;
        try { reply = Tsnet.Build(_t.Path, OutDir, _ns, csSources.Count > 0 ? ApiFile : null); }
        catch (Exception e) { return Fail(sw, new List<string> { "tsnet: " + e.Message }); }
        double tsMs = tTs.Elapsed.TotalMilliseconds;
        if (reply["ok"]?.GetValue<bool>() != true)
        {
            var errs = new List<string>();
            foreach (var e in reply["errors"]?.AsArray() ?? new JsonArray())
            {
                if (e == null) continue;
                var file = e["file"]?.GetValue<string>() ?? "";
                errs.Add($"{ProjectRelative(file)}({e["line"]},{e["col"]}): error {e["code"]}: {e["msg"]?.GetValue<string>()?.Replace("\n", " ")}");
            }
            if (errs.Count == 0) errs.Add("tsnet: build failed");
            return Fail(sw, errs);
        }
        // graceful engine gaps (docs/TSNET.md §12): warnings — the build goes on, each site is a dynamic path that the run
        // logs when it runs (the editor's Console: category Gaps; /status "console")
        var gapWarnings = new List<string>();
        foreach (var w in reply["warnings"]?.AsArray() ?? new JsonArray())
            if (w != null) gapWarnings.Add($"{ProjectRelative(w["file"]?.GetValue<string>() ?? "")}({w["line"]},{w["col"]}): warning {w["code"]}: {w["msg"]?.GetValue<string>()?.Replace("\n", " ")}");
        var gapKey = string.Join("\n", gapWarnings);
        if (gapKey != _lastGapWarnings) { foreach (var l in gapWarnings) Console.WriteLine(l); _lastGapWarnings = gapKey; }

        // 3. Roslyn: the project's C# and the generated C# in one compilation
        var files = new Dictionary<string, long>(csSources);
        foreach (var (f, st) in generated()) files[f] = st;
        var r = compiler.Build(files);
        r.TsMs = tsMs + apiMs;
        r.Ms = sw.Elapsed.TotalMilliseconds;
        return r;
    }

    /// <summary>A file of the project as <c>scripts/Door.ts</c> (macOS's /var ↔ /private/var and /tmp ↔ /private/tmp
    /// aliases tolerated); files elsewhere stay absolute.</summary>
    private string ProjectRelative(string file)
    {
        if (!Path.IsPathRooted(file)) return file;
        static IEnumerable<string> Aliases(string p)
        {
            yield return p;
            if (p.StartsWith("/private/", StringComparison.Ordinal)) yield return p["/private".Length..];
            else if (p.StartsWith("/var/", StringComparison.Ordinal) || p.StartsWith("/tmp/", StringComparison.Ordinal)) yield return "/private" + p;
        }
        foreach (var root in Aliases(_t.Path))
            foreach (var f in Aliases(file))
            {
                var r = Path.GetRelativePath(root, f);
                if (!r.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(r)) return r.Replace('\\', '/');
            }
        return file;
    }

    private BuildResult Fail(Stopwatch sw, List<string> errors) => new()
    {
        Id = LiveCompiler.NextBuildId(), Success = false, Errors = errors, Ms = sw.Elapsed.TotalMilliseconds, FinishedUtc = DateTime.UtcNow,
        AssemblyName = _t.Settings.AssemblyName ?? _t.AssemblyName,
    };

    private static long Stamp(string f)
    {
        try { var fi = new FileInfo(f); return fi.Exists ? fi.LastWriteTimeUtc.Ticks ^ (fi.Length << 1) : 0; }
        catch { return 0; }
    }

    /// <summary>The <c>tsnet serve</c> process (one per host, started on first use, restarted when it dies).</summary>
    internal static class Tsnet
    {
        private static Process? _p;
        private static int _id;
        private static readonly object Lock = new();

        public static JsonObject Build(string projectDir, string outDir, string ns, string? csharpApi)
            => Request(new JsonObject { ["projectDir"] = projectDir, ["out"] = outDir, ["namespace"] = ns, ["csharpApi"] = csharpApi });

        /// <summary>One build request (<c>id</c> is added): a script build, or <c>"kind": "web"</c> (TsWeb).</summary>
        public static JsonObject Request(JsonObject body)
        {
            lock (Lock)
            {
                for (int attempt = 0; ; attempt++)
                {
                    var p = Ensure();
                    var req = new JsonObject { ["id"] = ++_id };
                    foreach (var (k, v) in body) req[k] = v?.DeepClone();
                    try
                    {
                        p.StandardInput.WriteLine(req.ToJsonString());
                        p.StandardInput.Flush();
                        while (true)
                        {
                            var line = p.StandardOutput.ReadLine() ?? throw new IOException("tsnet serve exited");
                            if (!line.StartsWith('{')) { Console.WriteLine("[tsnet] " + line); continue; }
                            var j = JsonNode.Parse(line)!.AsObject();
                            if (j["id"]?.GetValue<int>() == _id) return j;
                        }
                    }
                    catch (IOException) when (attempt == 0)
                    {
                        try { p.Kill(); } catch { }
                        _p = null;
                    }
                }
            }
        }

        private static Process Ensure()
        {
            if (_p is { HasExited: false }) return _p;
            var cli = Path.Combine(EngineRoot(), "tools", "tsnet", "src", "cli.ts");
            var psi = new ProcessStartInfo(Environment.GetEnvironmentVariable("BDV_NODE") ?? "node")
            {
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
                StandardOutputEncoding = Encoding.UTF8, StandardInputEncoding = new UTF8Encoding(false),
            };
            psi.ArgumentList.Add(cli);
            psi.ArgumentList.Add("serve");
            // bind the scripts to the engine the runs load (this host's BdvEngine.dll): no runner rebuild when the engine changes
            psi.Environment["TSNET_ENGINE_DLL"] = Path.Combine(AppContext.BaseDirectory, "BdvEngine.dll");
            var p = Process.Start(psi) ?? throw new InvalidOperationException("could not start node (tsnet serve) — install Node ≥ 22.18 or set BDV_NODE");
            p.ErrorDataReceived += (_, e) => { if (e.Data != null) Console.Error.WriteLine("[tsnet] " + e.Data); };
            p.BeginErrorReadLine();
            AppDomain.CurrentDomain.ProcessExit += (_, _) => { try { if (!p.HasExited) p.Kill(); } catch { } };
            _p = p;
            return p;
        }

        /// <summary>The engine repository (…/tools/Live/bin/Release/net10.0 → …).</summary>
        private static string EngineRoot()
        {
            for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
                if (File.Exists(Path.Combine(d.FullName, "tools", "tsnet", "src", "cli.ts"))) return d.FullName;
            throw new DirectoryNotFoundException("tools/tsnet not found above " + AppContext.BaseDirectory);
        }
    }
}
