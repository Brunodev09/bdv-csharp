using System.Diagnostics;
using System.Text.Json.Nodes;

namespace BdvLive;

/// <summary>
/// A web game imported as an engine project (project.json <c>"kind": "web"</c>, docs/PROJECTS.md "Web games"): every
/// build asks the long-lived <c>tsnet serve</c> to compile the game the project points at (its TypeScript program is kept
/// between builds, so unchanged files are not parsed again) into <c>&lt;project&gt;/obj/tsnet-web/</c> — only changed files
/// are rewritten — then compiles that C# (re-parsing only what changed) with the project's own C# in one Roslyn build. The
/// run is the page in the engine's web host (<c>BdvWebGame.__WebMain</c>); a save reloads it, like Vite without HMR.
/// TypeScript errors are compiled through (Vite never type-checks): printed once per change, as are graceful gaps.
/// </summary>
sealed class TsWeb
{
    private readonly Target _t;
    private string _lastNotes = "";

    public TsWeb(Target t) => _t = t;

    public string OutDir => Path.Combine(_t.Path, "obj", "tsnet-web");

    /// <summary>Timings of the last build, for the host's log and /status: tsnet (and its phases), Roslyn.</summary>
    public JsonObject? LastTimes;

    private static readonly HashSet<string> Exts = new(StringComparer.OrdinalIgnoreCase)
        { ".ts", ".tsx", ".mts", ".js", ".mjs", ".css", ".json", ".html", ".glsl", ".txt", ".svg", ".vert", ".frag", ".wgsl" };

    /// <summary>The game files a change of which recompiles and reloads the page (the extensions tsnet reads; node_modules,
    /// dist, shots, public, bin, obj, hidden folders skipped), plus project.json.</summary>
    public static IEnumerable<string> WatchFiles(Target t)
    {
        var pj = Path.Combine(t.Path, "project.json");
        if (File.Exists(pj)) yield return pj;
        if (t.WebGameDir == null || !Directory.Exists(t.WebGameDir)) yield break;
        var stack = new Stack<(string Dir, int Depth)>();
        stack.Push((t.WebGameDir, 0));
        int n = 0;
        while (stack.Count > 0 && n < 20000)
        {
            var (d, depth) = stack.Pop();
            string[] files, dirs;
            try { files = Directory.GetFiles(d); dirs = Directory.GetDirectories(d); } catch { continue; }
            foreach (var f in files)
                if (Exts.Contains(Path.GetExtension(f))) { n++; yield return f; }
            if (depth >= 12) continue;
            foreach (var sub in dirs)
            {
                var name = Path.GetFileName(sub);
                if (name.StartsWith('.') || name is "node_modules" or "dist" or "shots" or "public" or "bin" or "obj" or "ref") continue;
                // the project folder itself when the game was imported in place / copied into it: its obj/ is skipped above
                try { if (new DirectoryInfo(sub).LinkTarget != null) continue; } catch { continue; }
                stack.Push((sub, depth + 1));
            }
        }
    }

    /// <summary>One build: tsnet (web) → Roslyn over the generated C# + <paramref name="csSources"/> (the project's own C#).</summary>
    public BuildResult Build(LiveCompiler compiler, IReadOnlyDictionary<string, long> csSources)
    {
        var sw = Stopwatch.StartNew();
        Directory.CreateDirectory(OutDir);
        var tTs = Stopwatch.StartNew();
        JsonObject reply;
        try { reply = TsScripts.Tsnet.Request(new JsonObject { ["kind"] = "web", ["projectDir"] = _t.Path, ["out"] = OutDir }); }
        catch (Exception e) { return Fail(sw, new List<string> { "tsnet: " + e.Message }); }
        double tsMs = tTs.Elapsed.TotalMilliseconds;
        // notes once per change of their set: graceful gaps (warnings) and TypeScript errors compiled through (Vite semantics)
        var notes = new List<string>();
        foreach (var w in reply["warnings"]?.AsArray() ?? new JsonArray())
            if (w != null) notes.Add($"{GameRelative(w["file"]?.GetValue<string>() ?? "")}({w["line"]},{w["col"]}): warning {w["code"]}: {Flat(w["msg"])}");
        var tsErrs = reply["tsErrors"]?.AsArray() ?? new JsonArray();
        foreach (var t in tsErrs.Take(20))
            if (t != null) notes.Add($"{GameRelative(t["file"]?.GetValue<string>() ?? "")}({t["line"]},{t["col"]}): warning {t["code"]}: {Flat(t["msg"])} (compiled anyway: Vite runs it without type-checking)");
        if (tsErrs.Count > 20) notes.Add($"… {tsErrs.Count - 20} more TypeScript errors (compiled anyway)");
        var key = string.Join("\n", notes);
        if (key != _lastNotes) { foreach (var l in notes) Console.WriteLine(l); _lastNotes = key; }
        if (reply["ok"]?.GetValue<bool>() != true)
        {
            var errs = new List<string>();
            foreach (var e in reply["errors"]?.AsArray() ?? new JsonArray())
                if (e != null) errs.Add($"{GameRelative(e["file"]?.GetValue<string>() ?? "")}({e["line"]},{e["col"]}): error {e["code"]}: {Flat(e["msg"])}");
            if (errs.Count == 0) errs.Add("tsnet: build failed");
            return Fail(sw, errs);
        }
        // Roslyn: the generated C# (only rewritten files re-parse) and the project's own C#
        var files = new Dictionary<string, long>(csSources);
        foreach (var f in reply["files"]?.AsArray() ?? new JsonArray())
            if (f?.GetValue<string>() is { } path && File.Exists(path)) files[path] = Stamp(path);
        var r = compiler.Build(files);
        r.TsMs = tsMs;
        r.Ms = sw.Elapsed.TotalMilliseconds;
        LastTimes = new JsonObject
        {
            ["totalMs"] = Math.Round(r.Ms), ["tsnetMs"] = Math.Round(tsMs), ["tsnetInnerMs"] = reply["ms"]?.DeepClone(),
            ["written"] = reply["written"]?.AsArray().Count ?? 0, ["modules"] = reply["modules"]?.DeepClone(),
            ["phases"] = reply["phases"]?.DeepClone(), ["roslynMs"] = Math.Round(r.Ms - tsMs), ["parseMs"] = Math.Round(r.ParseMs),
            ["emitMs"] = Math.Round(r.EmitMs), ["reparsed"] = r.Reparsed, ["files"] = r.Files,
        };
        return r;
    }

    private static string Flat(JsonNode? n) => (n?.GetValue<string>() ?? "").Replace("\n", " ");

    /// <summary>A file of the game as <c>src/main.ts</c> (macOS /private aliases tolerated); others stay absolute.</summary>
    private string GameRelative(string file)
    {
        if (!Path.IsPathRooted(file) || _t.WebGameDir == null) return file;
        static IEnumerable<string> Aliases(string p)
        {
            yield return p;
            if (p.StartsWith("/private/", StringComparison.Ordinal)) yield return p["/private".Length..];
            else if (p.StartsWith("/var/", StringComparison.Ordinal) || p.StartsWith("/tmp/", StringComparison.Ordinal)) yield return "/private" + p;
        }
        foreach (var root in Aliases(_t.WebGameDir))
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
}
