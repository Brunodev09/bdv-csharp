using System.Diagnostics;

/// <summary>
/// A live host's engine is the BdvEngine.dll next to it (tools/Live/bin): runs load a fresh copy of it and TypeScript
/// scripts bind to its API. When the engine's sources change (another agent / session edits the engine), the host
/// rebuilds itself in the background (tools/Live, which builds the engine into the same folder); the new dll then reloads
/// the target like any rebuilt engine. One host builds at a time (a lock file); a build that fails waits for the next
/// source change.
/// </summary>
static class EngineWatch
{
    private static long _lastCheck;
    private static DateTime _attemptedFor = DateTime.MinValue;
    private static Task? _building;

    /// <summary>Called from the host's poll loop: at most every few seconds, start a rebuild when the sources are newer.</summary>
    public static void Poll(Action<string> log)
    {
        if (_building is { IsCompleted: false }) return;
        if (BdvLive.HostGuard.NoEngineWatch) return;   // [wyrdmark-kernel] a gate's host never rebuilds the engine itself
        long now = Stopwatch.GetTimestamp();
        if (Stopwatch.GetElapsedTime(_lastCheck, now).TotalSeconds < 5) return;
        _lastCheck = now;
        var root = RepoRoot();
        if (root == null) return;
        var dll = Path.Combine(AppContext.BaseDirectory, "BdvEngine.dll");
        if (!File.Exists(dll)) return;
        // the engine and its plugins (their code was inside src/BdvEngine before the 2026-12-14 split): each source
        // folder against its own dll, since a rebuild only rewrites the assemblies whose sources changed
        var newest = DateTime.MinValue;
        bool stale = false;
        foreach (var assembly in EngineAssemblies)
        {
            var sources = Newest(Path.Combine(root, "src", assembly));
            var built = Path.Combine(AppContext.BaseDirectory, assembly + ".dll");
            bool behind = !File.Exists(built) || sources > File.GetLastWriteTimeUtc(built).AddSeconds(2);
            stale |= behind && sources > _attemptedFor;
            if (sources > newest) newest = sources;
        }
        if (!stale) return;
        _attemptedFor = newest;
        _building = Task.Run(() => Rebuild(root, log));
    }

    private static void Rebuild(string root, Action<string> log)
    {
        var lockFile = Path.Combine(root, "tools", "Live", "obj", ".engine-rebuild.lock");
        FileStream? held = null;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(lockFile)!);
            try { held = new FileStream(lockFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) { return; }   // another host is rebuilding: its new dll reaches this host too
            log("engine sources changed: rebuilding the host's engine (tools/Live)");
            var psi = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            foreach (var a in new[] { "build", Path.Combine(root, "tools", "Live", "Live.csproj"), "-c", "Release", "-nologo", "-v", "q" }) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;
            var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
            p.WaitForExit();
            if (p.ExitCode != 0)
                log("engine rebuild failed (the engine does not build right now; retried after the next change): " +
                    string.Join(" | ", output.Split('\n').Where(l => l.Contains(" error ")).Take(3).Select(l => l.Trim())));
        }
        catch (Exception e) { log("engine rebuild: " + e.Message); }
        finally { held?.Dispose(); }
    }

    private static readonly string[] EngineAssemblies = { "BdvEngine", "BdvEngine.WebCompat", "BdvEngine.Editor" };

    private static DateTime Newest(string dir)
    {
        var m = DateTime.MinValue;
        var stack = new Stack<string>();
        stack.Push(dir);
        while (stack.Count > 0)
        {
            var d = stack.Pop();
            IEnumerable<string> files, dirs;
            try { files = Directory.EnumerateFiles(d); dirs = Directory.EnumerateDirectories(d); } catch { continue; }
            foreach (var f in files) if (f.EndsWith(".cs", StringComparison.Ordinal) || f.EndsWith(".csproj", StringComparison.Ordinal)) { var t = File.GetLastWriteTimeUtc(f); if (t > m) m = t; }
            foreach (var s in dirs) { var n = Path.GetFileName(s); if (n is "bin" or "obj" || n.StartsWith('.')) continue; stack.Push(s); }
        }
        return m;
    }

    private static string? RepoRoot()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "src", "BdvEngine", "BdvEngine.csproj"))) return d.FullName;
        return null;
    }
}
