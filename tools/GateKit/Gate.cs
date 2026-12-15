using System.Diagnostics;
using System.Text.RegularExpressions;

namespace GateKit;

/// <summary>
/// Test plumbing for the gates in <c>tools/</c>: run a sketch, read numbers out of what it printed,
/// record pass/fail lines, and turn the tally into an exit code.
///
/// <para>A gate is a single-file C# program:</para>
/// <code>
/// var run = Gate.RunSketch("sketches/lod_test.cs", "--shot", "/tmp/a.png", "--frames", "40");
/// Gate.Check("vertices fall", Gate.Int(run, @"VERTS=(\d+)") &lt; 200_000, "...");
/// return Gate.Report("LOD PASS", "LOD FAIL");
/// </code>
///
/// <para><b>Backends.</b> A plain gate run is pinned to <b>GL</b> ([wave 4]: the engine's own default is WebGPU since the
/// flip, so the gate sets <c>BDV_BACKEND=gl</c> in its environment and every process it starts inherits it). Every gate
/// can be repeated on the WebGPU backend without editing it:
/// <c>BDV_GATE_BACKEND=webgpu dotnet run tools/check_x.cs</c> or <c>dotnet run tools/check_x.cs -- --webgpu</c>.
/// <see cref="Backend"/> is then <c>"webgpu"</c>, every sketch <see cref="RunSketch"/> starts boots on WebGPU
/// (<c>BDV_BACKEND=webgpu</c> in its environment, which the engine honours), and so does every process the gate
/// starts by hand (the variable is set in the gate's own environment too, so it is inherited). Drivers that need both
/// backends in one process use <see cref="RunSketchOn"/> / <see cref="TryRunSketchOn"/> / <see cref="RunGateOn"/>
/// (<c>tools/check_backends.cs</c>).</para>
/// </summary>
public static class Gate
{
    private static readonly List<(string Name, bool Ok, string Detail)> _checks = new();

    /// <summary>Repository root, found by walking up from the executing assembly until the
    /// directory holding <c>sketches/</c> turns up. Gates then work from any working directory —
    /// the same problem <c>ContentPath</c> solves for the engine's own assets.</summary>
    public static string Root { get; } = FindRoot();

    /// <summary>The graphics backend this gate's sketches run on: <c>"gl"</c> (default: pinned, see the class summary) or <c>"webgpu"</c>.
    /// From the gate's <c>--webgpu</c> argument, else <c>BDV_GATE_BACKEND</c> (gl | webgpu), else an inherited
    /// <c>BDV_BACKEND=webgpu</c> (every child would boot on WebGPU anyway, so the gate says so).</summary>
    public static string Backend { get; } = DetectBackend();

    /// <summary><see cref="Backend"/> is WebGPU.</summary>
    public static bool IsWebGpu => Backend == WebGpu;

    public const string Gl = "gl";
    public const string WebGpu = "webgpu";

    static Gate()
    {
        // Gates never put windows on the user's screen: every process a gate starts inherits BDV_HIDDEN=1 (engine runs, the web
        // host, live hosts: the window is created invisible and the frames render offscreen at the window's pixel ratio; a run
        // with --present-capture still shows its window, briefly). A gate that needs real windows (injected OS input) calls
        // ShowWindows(), or passes RealWindowEnvironment to one process. BDV_HIDDEN set by the caller (0 to watch) wins.
        if (Environment.GetEnvironmentVariable("BDV_HIDDEN") == null) Environment.SetEnvironmentVariable("BDV_HIDDEN", "1");
        if (IsWebGpu)
        {
            // Inherited by every process this gate starts, including the ones gates spawn with their own
            // ProcessStartInfo (prebuilt dlls, projects): the whole gate runs on WebGPU.
            Environment.SetEnvironmentVariable("BDV_BACKEND", WebGpu);
            Console.WriteLine("  [gate] backend=webgpu: every sketch this gate starts boots on WebGPU (BDV_BACKEND=webgpu)");
        }
        else
            // [wave 4] the engine's default is WebGPU now (GraphicsBackend.Auto): a gate that isn't asked for WebGPU pins every
            // process it starts to GL, so Backend == "gl" stays true and the GL baselines keep comparing GL with GL. (Also
            // makes an explicit BDV_GATE_BACKEND=gl win over an inherited BDV_BACKEND, as before.) WebGPU: --webgpu,
            // BDV_GATE_BACKEND=webgpu, an inherited BDV_BACKEND=webgpu, or tools/check_backends.cs (both backends).
            Environment.SetEnvironmentVariable("BDV_BACKEND", Gl);
    }

    /// <summary>This gate's processes show their windows (input injected into a real window). See the static constructor.</summary>
    public static void ShowWindows() => Environment.SetEnvironmentVariable("BDV_HIDDEN", "0");

    /// <summary>An environment overlay for one process that must have a real, visible window (merge into its env).</summary>
    public static IReadOnlyDictionary<string, string?> RealWindowEnvironment { get; } = new Dictionary<string, string?> { ["BDV_HIDDEN"] = "0" };

    private static string FindRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "sketches"))) dir = dir.Parent;
        return dir?.FullName ?? Directory.GetCurrentDirectory();
    }

    private static string DetectBackend()
    {
        if (Environment.GetCommandLineArgs().Contains("--webgpu")) return WebGpu;
        var g = Environment.GetEnvironmentVariable("BDV_GATE_BACKEND");
        if (!string.IsNullOrWhiteSpace(g)) return NormalizeBackend(g);
        var b = Environment.GetEnvironmentVariable("BDV_BACKEND");
        return b != null && b.Trim().Equals(WebGpu, StringComparison.OrdinalIgnoreCase) ? WebGpu : Gl;
    }

    /// <summary><c>"gl"</c> / <c>"opengl"</c> → <c>"gl"</c>; <c>"webgpu"</c> / <c>"wgpu"</c> → <c>"webgpu"</c>.</summary>
    public static string NormalizeBackend(string backend) => backend.Trim().ToLowerInvariant() switch
    {
        "gl" or "opengl" => Gl,
        "webgpu" or "wgpu" => WebGpu,
        _ => throw new ArgumentException($"gate: unknown backend '{backend}' (gl | webgpu)"),
    };

    /// <summary>Environment overrides that make a child engine process boot on <paramref name="backend"/>
    /// (null value = remove the variable): <c>BDV_BACKEND=gl</c> or <c>=webgpu</c>. With <paramref name="tempDir"/>
    /// the child also gets <c>TMPDIR</c> = that directory (created), so its <c>Path.GetTempPath()</c> files never
    /// collide with another backend's or another run's.</summary>
    public static IReadOnlyDictionary<string, string?> BackendEnvironment(string backend, string? tempDir = null)
    {
        // [wave 3] GL is named explicitly (was: the variable removed = the engine's default), so a GL child stays on GL if the
        // engine's default backend ever becomes WebGPU (docs/WEBGPU.md §13)
        var env = new Dictionary<string, string?> { ["BDV_BACKEND"] = NormalizeBackend(backend) == WebGpu ? WebGpu : Gl };
        if (tempDir != null)
        {
            Directory.CreateDirectory(tempDir);
            env["TMPDIR"] = Path.TrimEndingDirectorySeparator(Path.GetFullPath(tempDir)) + "/";
        }
        return env;
    }

    /// <summary>A per-backend temp directory under this process's own temp directory (<c>&lt;tmp&gt;/bdv-gl</c>,
    /// <c>&lt;tmp&gt;/bdv-webgpu</c>; created): the <c>TMPDIR</c> of every child <see cref="RunSketchOn"/>,
    /// <see cref="TryRunSketchOn"/> and (by default) <see cref="RunGateOn"/> start.</summary>
    public static string BackendTempDir(string backend)
    {
        var dir = Path.Combine(Path.GetTempPath(), "bdv-" + NormalizeBackend(backend));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string? _runDir;
    /// <summary>[webgpu wave 2] This gate run's own scratch directory (<c>&lt;tmp&gt;/bdv-gate-&lt;name&gt;-&lt;pid&gt;</c>, created on
    /// first use, removed by <see cref="Report"/>): gates write their shots here instead of fixed <c>/tmp</c> names, so two
    /// runs (two agents, GL and WebGPU side by side) never overwrite each other's pictures.</summary>
    public static string RunDir
    {
        get
        {
            if (_runDir != null) return _runDir;
            string gate = Path.GetFileNameWithoutExtension(Environment.GetCommandLineArgs().FirstOrDefault() ?? "gate");
            _runDir = Path.Combine(Path.GetTempPath(), $"bdv-gate-{gate}-{Environment.ProcessId}");
            Directory.CreateDirectory(_runDir);
            return _runDir;
        }
    }

    /// <summary>A file in <see cref="RunDir"/> (e.g. <c>Gate.TempFile("lodgate_near.png")</c>).</summary>
    public static string TempFile(string name) => Path.Combine(RunDir, name);

    /// <summary>How long a single sketch run may take before the gate gives up on it.</summary>
    public static int TimeoutSeconds { get => Math.Max(_timeoutSeconds, EnvTimeout); set => _timeoutSeconds = value; }
    private static int _timeoutSeconds = 180;
    /// <summary>[malleus-perf] <c>BDV_GATE_TIMEOUT=S</c>: a floor for every gate's per-run timeout (a machine shared by many
    /// agents builds and boots sketches several times slower: gates timed out there, not failed).</summary>
    private static readonly int EnvTimeout = int.TryParse(Environment.GetEnvironmentVariable("BDV_GATE_TIMEOUT"), out var t) ? t : 0;

    /// <summary>Run a sketch to completion and return everything it wrote to stdout (stderr
    /// appended, so a crash is visible rather than silently producing no matches). Runs on
    /// <see cref="Backend"/>.
    ///
    /// <para>Always pass <c>--shot</c>: the engine exits after capturing, and a run without it
    /// never terminates.</para></summary>
    public static string RunSketch(string sketch, params string[] args)
        => RunSketchOrExit(sketch, args, IsWebGpu ? BackendEnvironment(WebGpu) : null);

    /// <summary><see cref="RunSketch"/> on an explicit backend (<c>"gl"</c> | <c>"webgpu"</c>), whatever
    /// <see cref="Backend"/> is — for drivers that render the same sketch on both. The child's temp directory is
    /// <see cref="BackendTempDir"/>(backend), so the two backends never share temp files: pass explicit output paths
    /// (<c>--shot</c>, <c>--out</c>) rather than relying on the sketch's own temp path.</summary>
    public static string RunSketchOn(string backend, string sketch, params string[] args)
        => RunSketchOrExit(sketch, args, BackendEnvironment(backend, BackendTempDir(backend)));

    /// <summary>Like <see cref="RunSketchOn"/> but never exits the gate: a timeout or crash comes back in the
    /// result (exit code, <see cref="GateRun.TimedOut"/>, the output so far).</summary>
    public static GateRun TryRunSketchOn(string backend, string sketch, string[] args, int? timeoutSeconds = null)
        => Exec("dotnet", ["run", sketch, "--", .. args], Root, BackendEnvironment(backend, BackendTempDir(backend)), timeoutSeconds);

    /// <summary>Run a whole gate (<c>tools/check_x.cs</c>) on a backend: webgpu sets <c>BDV_GATE_BACKEND=webgpu</c>
    /// (and <c>BDV_BACKEND</c>), gl removes both. The gate and everything it starts get <c>TMPDIR</c> =
    /// <paramref name="tempDir"/> (default <see cref="BackendTempDir"/>): gates write fixed names under the temp
    /// directory, so two runs sharing one would overwrite each other's files. Never exits; parse the output with
    /// <see cref="ParseTally"/>.</summary>
    public static GateRun RunGateOn(string backend, string gate, string[] args, int? timeoutSeconds = null, string? tempDir = null)
    {
        bool wg = NormalizeBackend(backend) == WebGpu;
        var env = new Dictionary<string, string?>(BackendEnvironment(backend, tempDir ?? BackendTempDir(backend)))
        {
            ["BDV_GATE_BACKEND"] = wg ? WebGpu : null,
        };
        return Exec("dotnet", ["run", gate, "--", .. args], Root, env, timeoutSeconds);
    }

    private static string RunSketchOrExit(string sketch, string[] args, IReadOnlyDictionary<string, string?>? env)
    {
        var run = Exec("dotnet", ["run", sketch, "--", .. args], Root, env, TimeoutSeconds);
        if (run.TimedOut)
        {
            Console.Error.WriteLine(
                $"  gate: '{sketch}' did not exit within {TimeoutSeconds}s and was killed.\n" +
                "  A sketch only exits when it has been given --shot: the engine's capture path is\n" +
                "  what ends the run. A gate that omits it hangs forever.");
            Environment.Exit(1);
        }
        return run.Output;
    }

    /// <summary>Start a process, drain stdout + stderr concurrently, wait (killing the whole tree after
    /// <paramref name="timeoutSeconds"/>, default <see cref="TimeoutSeconds"/>). <paramref name="env"/> overrides the
    /// inherited environment (a null value removes the variable). Never exits the gate.</summary>
    public static GateRun Exec(string fileName, IEnumerable<string> args, string? workingDirectory = null,
                               IReadOnlyDictionary<string, string?>? env = null, int? timeoutSeconds = null)
    {
        var psi = new ProcessStartInfo(fileName)
        {
            WorkingDirectory = workingDirectory ?? Root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        if (env != null)
            foreach (var (k, v) in env)
                if (v == null) psi.Environment.Remove(k); else psi.Environment[k] = v;

        var sw = Stopwatch.StartNew();
        using var p = Process.Start(psi)!;

        // Read both pipes concurrently. Draining one to EOF before touching the other deadlocks
        // as soon as the child fills the other pipe's buffer and blocks writing to it -- classic,
        // silent, and it looks exactly like the child hanging.
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit((timeoutSeconds ?? TimeoutSeconds) * 1000))
        {
            try { p.Kill(entireProcessTree: true); } catch { /* already gone */ }
            p.WaitForExit(10_000);
            string Drain(Task<string> t) => t.Wait(10_000) ? t.Result : "";
            return new GateRun(Drain(stdout) + Drain(stderr) + $"\n[gate] killed after {timeoutSeconds ?? TimeoutSeconds}s\n",
                               -1, true, sw.Elapsed.TotalSeconds);
        }
        string output = stdout.Result + stderr.Result;
        p.WaitForExit();
        return new GateRun(output, p.ExitCode, false, sw.Elapsed.TotalSeconds);
    }

    // ── reading values back out of a run ────────────────────────────────────

    public static string? Text(string output, string pattern, int group = 1)
    {
        var m = Regex.Match(output, pattern);
        return m.Success ? m.Groups[group].Value : null;
    }

    /// <summary>Parse an int out of the output, or fail the gate loudly. A missing number means the
    /// sketch crashed or changed its wording, and silently returning 0 would turn that into a
    /// confusing assertion failure three lines later.</summary>
    public static int Int(string output, string pattern, int group = 1)
    {
        var t = Text(output, pattern, group);
        if (t == null || !int.TryParse(t, out var v)) return Missing(output, pattern);
        return v;
    }

    public static float Float(string output, string pattern, int group = 1)
    {
        var t = Text(output, pattern, group);
        if (t == null || !float.TryParse(t, System.Globalization.NumberStyles.Float,
                                         System.Globalization.CultureInfo.InvariantCulture, out var v))
            return Missing(output, pattern);
        return v;
    }

    public static bool Has(string output, string needle) => output.Contains(needle, StringComparison.Ordinal);

    private static int Missing(string output, string pattern)
    {
        Console.Error.WriteLine($"  gate: no match for /{pattern}/ in the sketch output:");
        Console.Error.WriteLine(Indent(output));
        Environment.Exit(1);
        return 0;
    }

    private static string Indent(string s)
        => string.Join('\n', s.Split('\n').Take(40).Select(l => "    " + l));

    /// <summary>The ok / FAIL lines a gate printed through <see cref="Check"/> (<c>"  ok   name  detail"</c> /
    /// <c>"  FAIL name  detail"</c>), the names of the failing checks and the verdict line (the last non-empty line).</summary>
    public static GateTally ParseTally(string output)
    {
        int ok = 0;
        var failed = new List<string>();
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.StartsWith("  ok   ", StringComparison.Ordinal)) ok++;
            else if (line.StartsWith("  FAIL ", StringComparison.Ordinal))
            {
                var rest = line[7..];
                // names are padded to 34 columns and followed by the detail: cut at the first double space
                int cut = rest.IndexOf("  ", StringComparison.Ordinal);
                failed.Add((cut > 0 ? rest[..cut] : rest.Length > 40 ? rest[..40] : rest).Trim());
            }
        }
        var verdict = output.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Length > 0) ?? "";
        return new GateTally(ok, failed.Count, failed, verdict);
    }

    // ── tallying ────────────────────────────────────────────────────────────

    public static void Check(string name, bool ok, string detail)
    {
        _checks.Add((name, ok, detail));
        Console.WriteLine($"  {(ok ? "ok  " : "FAIL")} {name,-34} {detail}");
    }

    public static void Info(string line) => Console.WriteLine($"  {line}");

    public static void Blank() => Console.WriteLine();

    /// <summary>Print the verdict and return the process exit code: 0 when everything passed. On WebGPU the
    /// verdict ends with <c>[backend=webgpu]</c>, so a log is never ambiguous about what ran.</summary>
    public static int Report(string passMessage, string failMessage)
    {
        LiveGuard.Finish();   // [wyrdmark-kernel] the bounded live hosts: killed if still running, their peak footprints as checks
        int failed = _checks.Count(c => !c.Ok);
        string tag = IsWebGpu ? " [backend=webgpu]" : "";
        Console.WriteLine();
        Console.WriteLine((failed == 0 ? passMessage : $"{failMessage} — {failed} of {_checks.Count} checks failed") + tag);
        if (_runDir != null && failed == 0 && Environment.GetEnvironmentVariable("BDV_GATE_KEEP") != "1")
            try { Directory.Delete(_runDir, true); } catch { /* a child still holds a file */ }
        return failed == 0 ? 0 : 1;
    }
}

/// <summary>A finished child process: everything it printed (stdout, then stderr), its exit code (-1 when killed
/// after the timeout), whether it timed out, and how long it took.</summary>
public sealed record GateRun(string Output, int ExitCode, bool TimedOut, double Seconds)
{
    public bool Ok => !TimedOut && ExitCode == 0;
}

/// <summary>What a gate printed: ok / FAIL counts, the failing checks' names, its verdict line.</summary>
public sealed record GateTally(int Ok, int Failed, IReadOnlyList<string> FailedChecks, string Verdict)
{
    public int Total => Ok + Failed;
}
