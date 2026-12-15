// [wyrdmark-nav] CPU time of the calling thread: what a piece of work costs, independent of how long the OS left the thread
// waiting (a machine shared by several builds and games stretches wall time 3–5×, CPU time barely moves). Gates and stats use it
// to measure work; latency stays wall time. macOS / Linux: clock_gettime(CLOCK_THREAD_CPUTIME_ID); Windows: GetThreadTimes.
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace BdvEngine;

public static class ThreadCpu
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Timespec
    {
        public long Sec, Nsec;
    }
    [DllImport("libc", EntryPoint = "clock_gettime")] private static extern int ClockGettime(int clk, out Timespec ts);
    [DllImport("kernel32")] private static extern nint GetCurrentThread();
    [DllImport("kernel32")] private static extern bool GetThreadTimes(nint thread, out long created, out long exited, out long kernel, out long user);

    private static readonly int ClockThreadCpu = OperatingSystem.IsMacOS() ? 16 : 3;   // CLOCK_THREAD_CPUTIME_ID
    private static int _state;   // 0 unknown, 1 available, -1 unavailable

    /// <summary>True when the platform reports per-thread CPU time (else <see cref="Ms"/> falls back to wall time).</summary>
    public static bool Available
    {
        get
        {
            if (_state == 0)
                Ms();
            return _state > 0;
        }
    }

    /// <summary>CPU time the calling thread has used, ms (wall time where the platform cannot tell). Take two readings on the
    /// same thread and subtract.</summary>
    public static double Ms()
    {
        if (_state >= 0)
        {
            try
            {
                if (OperatingSystem.IsWindows())
                {
                    if (GetThreadTimes(GetCurrentThread(), out _, out _, out long k, out long u))
                    {
                        _state = 1;
                        return (k + u) / 10_000.0;
                    }
                }
                else if (ClockGettime(ClockThreadCpu, out var ts) == 0)
                {
                    _state = 1;
                    return ts.Sec * 1000.0 + ts.Nsec / 1e6;
                }
            }
            catch { }
            _state = -1;
        }
        return Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency;
    }

    /// <summary>The same clock in seconds. (2026-11-27: the renderer's own <c>BdvEngine.Rhi.ThreadCpu</c> folded into this one — two
    /// public classes of one name made every file importing both namespaces ambiguous; this one also covers Windows.)</summary>
    public static double Seconds() => Ms() / 1000.0;
}
