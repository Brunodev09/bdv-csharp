using System.Diagnostics;
using System.Runtime.InteropServices;

namespace GateKit;

/// <summary>
/// [wyrdmark-kernel] Every gate that starts a live host (tools/Live) starts it through <see cref="Start"/>, which bounds it
/// (2026-11-26: a check_live_libs host left running grew to a 21 GB footprint, mostly compressed + swap, and stalled every
/// build on the machine for 25 minutes):
/// <list type="bullet">
/// <item>a memory ceiling on the child's PHYSICAL FOOTPRINT (macOS <c>ri_phys_footprint</c>: resident + compressed + swapped —
/// RSS alone stayed at 1.9 GB while the footprint was 21 GB), sampled every second: above it the child is killed and the
/// gate fails with the numbers;</item>
/// <item>a hard deadline for the child's whole life;</item>
/// <item>the child dies with the gate: killed on exit / Ctrl-C / an unhandled exception, and told the gate's PID
/// (<c>BDV_LIVE_PARENT_PID</c>: the host exits by itself when the gate is gone, even after a SIGKILL of the gate);</item>
/// <item>the host's own guards (<c>BDV_LIVE_MAX_FOOTPRINT_MB</c>) and no engine auto-rebuild inside a gate
/// (<c>BDV_LIVE_NO_ENGINE_WATCH</c>: a gate never starts an engine build behind the build lock's back).</item>
/// </list>
/// <see cref="Gate.Report"/> prints each child's peak footprint and adds a check per child (bounded or not).
/// <code>var host = LiveGuard.Start(psi, "editor host", maxMb: 4096, maxSeconds: 900);</code>
/// </summary>
public static class LiveGuard
{
    public sealed class Child
    {
        public required Process Process;
        public required string Label;
        public required long MaxMb;
        public required double MaxSeconds;
        public readonly Stopwatch Age = Stopwatch.StartNew();
        public long PeakMb, LastMb;
        public string? Aborted;
        public int Pid;
    }

    private static readonly List<Child> _children = new();
    private static Thread? _watch;
    private static bool _hooked;

    /// <summary>Default ceiling (MB of physical footprint) for a gate's live host: <c>BDV_GATE_LIVE_MAX_MB</c> overrides.</summary>
    public static long DefaultMaxMb => long.TryParse(Environment.GetEnvironmentVariable("BDV_GATE_LIVE_MAX_MB"), out var v) ? v : 4096;

    /// <summary>Start a live host bounded by a footprint ceiling and a deadline; it dies with the gate.</summary>
    public static Process Start(ProcessStartInfo psi, string label, long maxMb = 0, double maxSeconds = 900)
    {
        if (maxMb <= 0) maxMb = DefaultMaxMb;
        psi.Environment["BDV_LIVE_PARENT_PID"] = Environment.ProcessId.ToString();
        psi.Environment["BDV_LIVE_MAX_FOOTPRINT_MB"] = (maxMb + 256).ToString();   // (the host's own guard, a little above ours)
        psi.Environment["BDV_LIVE_NO_ENGINE_WATCH"] = "1";
        var p = Process.Start(psi) ?? throw new InvalidOperationException("live host did not start");
        var c = new Child { Process = p, Label = label, MaxMb = maxMb, MaxSeconds = maxSeconds, Pid = p.Id };
        lock (_children) _children.Add(c);
        Hook();
        if (_watch == null) { _watch = new Thread(Watch) { IsBackground = true, Name = "gate-live-guard" }; _watch.Start(); }
        Console.WriteLine($"  [guard] {label}: pid {p.Id}, footprint ceiling {maxMb} MB, deadline {maxSeconds:0} s");
        return p;
    }

    /// <summary>The child's footprint now (MB), its peak so far, and whether the guard aborted it.</summary>
    public static (long NowMb, long PeakMb, string? Aborted) Of(Process p)
    {
        lock (_children) foreach (var c in _children) if (c.Process == p) return (c.LastMb, c.PeakMb, c.Aborted);
        return (-1, -1, null);
    }

    /// <summary>A process's physical footprint in MB (macOS: ri_phys_footprint — what Activity Monitor's "Memory" shows,
    /// compressed and swapped pages included; elsewhere the working set), -1 if gone.</summary>
    public static long FootprintMb(int pid)
    {
        if (OperatingSystem.IsMacOS())
        {
            var buf = new byte[256];   // rusage_info_v0: uuid[16], user, system, idle wkups, intr wkups, pageins, wired, resident, phys_footprint …
            return proc_pid_rusage(pid, 0, buf) == 0 ? BitConverter.ToInt64(buf, 72) >> 20 : -1;
        }
        try { using var p = Process.GetProcessById(pid); return p.WorkingSet64 >> 20; } catch { return -1; }
    }
    [DllImport("libproc", SetLastError = true)] private static extern int proc_pid_rusage(int pid, int flavor, byte[] buffer);

    private static void Watch()
    {
        while (true)
        {
            Thread.Sleep(1000);
            List<Child> list; lock (_children) list = _children.ToList();
            foreach (var c in list)
            {
                if (c.Aborted != null) continue;
                bool exited; try { exited = c.Process.HasExited; } catch { exited = true; }
                if (exited) continue;
                long mb = FootprintMb(c.Pid);
                if (mb < 0) continue;
                c.LastMb = mb; if (mb > c.PeakMb) c.PeakMb = mb;
                if (mb > c.MaxMb) Abort(c, $"footprint {mb} MB > ceiling {c.MaxMb} MB after {c.Age.Elapsed.TotalSeconds:0} s");
                else if (c.Age.Elapsed.TotalSeconds > c.MaxSeconds) Abort(c, $"still running after the {c.MaxSeconds:0} s deadline (footprint {mb} MB)");
            }
        }
    }

    private static void Abort(Child c, string why)
    {
        c.Aborted = why;
        Console.Error.WriteLine($"  [guard] {c.Label} (pid {c.Pid}) ABORTED: {why} — killed");
        Kill(c);
    }

    private static void Kill(Child c)
    {
        try { if (!c.Process.HasExited) { c.Process.Kill(entireProcessTree: true); c.Process.WaitForExit(5000); } } catch { /* already gone */ }
    }

    private static void Hook()
    {
        if (_hooked) return;
        _hooked = true;
        AppDomain.CurrentDomain.ProcessExit += (_, _) => KillAll();
        AppDomain.CurrentDomain.UnhandledException += (_, _) => KillAll();
        Console.CancelKeyPress += (_, _) => KillAll();
    }

    /// <summary>Kill every guarded child still running (our own children only, by their Process objects).</summary>
    public static void KillAll() { List<Child> list; lock (_children) list = _children.ToList(); foreach (var c in list) Kill(c); }

    /// <summary>Called by <see cref="Gate.Report"/>: kill what is left, print each child's peak footprint, one check per child.</summary>
    public static void Finish()
    {
        List<Child> list; lock (_children) list = _children.ToList();
        foreach (var c in list)
        {
            Kill(c);
            Gate.Check($"[guard] {c.Label} bounded", c.Aborted == null,
                c.Aborted ?? $"peak footprint {c.PeakMb} MB ≤ {c.MaxMb} MB over {c.Age.Elapsed.TotalSeconds:0} s");
        }
        lock (_children) _children.Clear();
    }
}
