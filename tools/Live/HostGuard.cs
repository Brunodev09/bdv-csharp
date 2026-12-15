using System.Diagnostics;
using System.Runtime.InteropServices;

namespace BdvLive;

/// <summary>
/// [wyrdmark-kernel] Guards of a live host started by a gate or a script (2026-11-26: a gate's host outlived its gate and grew
/// to a 21 GB footprint — RSS 1.9 GB, the rest compressed and swapped — stalling every build on the machine):
/// <list type="bullet">
/// <item><c>BDV_LIVE_PARENT_PID=N</c>: the host exits (code 3) as soon as process N is gone — a gate killed by SIGKILL or a
/// timeout no longer leaves its host running;</item>
/// <item><c>BDV_LIVE_MAX_FOOTPRINT_MB=M</c>: the host exits (code 76) when its physical footprint passes M MB, whatever runs;</item>
/// <item><see cref="FootprintMb"/>: the physical footprint (macOS ri_phys_footprint: resident + compressed + swapped), which
/// the memory valve (--max-mem) and /status use — the working set alone misses compressed and swapped pages.</item>
/// </list>
/// </summary>
static class HostGuard
{
    public static void Start(Action<string> log)
    {
        int parent = int.TryParse(Environment.GetEnvironmentVariable("BDV_LIVE_PARENT_PID"), out var pp) ? pp : 0;
        long maxMb = long.TryParse(Environment.GetEnvironmentVariable("BDV_LIVE_MAX_FOOTPRINT_MB"), out var mm) ? mm : 0;
        if (parent <= 0 && maxMb <= 0) return;
        if (parent > 0) log($"guard: exits when its parent (pid {parent}) is gone");
        if (maxMb > 0) log($"guard: exits above a {maxMb} MB footprint");
        new Thread(() =>
        {
            while (true)
            {
                Thread.Sleep(1000);
                if (parent > 0 && !Alive(parent)) { log($"guard: parent pid {parent} is gone — exiting"); Environment.Exit(3); }
                if (maxMb > 0) { long mb = FootprintMb(); if (mb > maxMb) { log($"guard: footprint {mb} MB > {maxMb} MB — exiting (76)"); Environment.Exit(76); } }
            }
        }) { IsBackground = true, Name = "live-host-guard" }.Start();
    }

    private static bool Alive(int pid) { try { using var p = Process.GetProcessById(pid); return !p.HasExited; } catch { return false; } }

    /// <summary>This process's physical footprint in MB (the working set where the platform has no footprint).</summary>
    public static long FootprintMb()
    {
        if (OperatingSystem.IsMacOS())
        {
            var buf = new byte[256];
            if (proc_pid_rusage(Environment.ProcessId, 0, buf) == 0) return BitConverter.ToInt64(buf, 72) >> 20;
        }
        return Environment.WorkingSet >> 20;
    }
    [DllImport("libproc", SetLastError = true)] private static extern int proc_pid_rusage(int pid, int flavor, byte[] buffer);

    /// <summary>A gate's host never rebuilds the engine behind the machine's build lock (BDV_LIVE_NO_ENGINE_WATCH=1).</summary>
    public static bool NoEngineWatch => Environment.GetEnvironmentVariable("BDV_LIVE_NO_ENGINE_WATCH") == "1";
}
