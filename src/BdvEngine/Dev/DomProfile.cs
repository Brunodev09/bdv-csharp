using System.Diagnostics;

namespace BdvEngine.Dom;

/// <summary>Section timers for the DOM's own profiling (env <c>BDV_DOM_PROF=1</c>); nested sections overlap.
/// In core (namespace kept) because canvas text and emoji decoding report into the same sections as the DOM
/// painter.</summary>
internal static class Prof
{
    public static readonly bool On = Environment.GetEnvironmentVariable("BDV_DOM_PROF") == "1";
    private static readonly Dictionary<string, (long ticks, long n)> _acc = new();
    public static long T() => On ? Stopwatch.GetTimestamp() : 0;
    public static void Add(string key, long t0)
    {
        if (!On)
            return;
        long d = Stopwatch.GetTimestamp() - t0;
        _acc.TryGetValue(key, out var a);
        _acc[key] = (a.ticks + d, a.n + 1);
        if (SpikeMs > 0)
        {
            _frameAcc.TryGetValue(key, out var f);
            _frameAcc[key] = (f.ticks + d, f.n + 1);
        }
    }

    /// <summary>BDV_DOM_SPIKE=ms (with BDV_DOM_PROF=1): print the sections of every frame slower than that.</summary>
    public static readonly double SpikeMs = double.TryParse(Environment.GetEnvironmentVariable("BDV_DOM_SPIKE"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var sp) ? sp : 0;
    private static readonly Dictionary<string, (long ticks, long n)> _frameAcc = new();
    private static int _gc0, _gc1, _gc2;

    private static TimeSpan _cpu0;
    /// <summary>Start of a rendered frame (spike report: process CPU time vs wall time tells preemption from work).</summary>
    public static void FrameStart()
    {
        if (On && SpikeMs > 0)
            _cpu0 = Environment.CpuUsage.TotalTime;
    }

    /// <summary>End of rendered DOM frame <paramref name="frame"/> (spike report).</summary>
    public static void FrameEnd(double totalMs, int frame)
    {
        if (!On || SpikeMs <= 0)
            return;
        double cpuMs = (Environment.CpuUsage.TotalTime - _cpu0).TotalMilliseconds;
        int g0 = GC.CollectionCount(0), g1 = GC.CollectionCount(1), g2 = GC.CollectionCount(2);
        if (totalMs >= SpikeMs)
        {
            var sb = new System.Text.StringBuilder($"[dom spike] frame {frame}: {totalMs:0.00} ms, cpu {cpuMs:0.00} ms (gc {g0 - _gc0}/{g1 - _gc1}/{g2 - _gc2})");
            foreach (var (k, (t, n)) in _frameAcc.OrderByDescending(kv => kv.Value.ticks).Take(10).Concat(_frameAcc.Where(kv => kv.Key.StartsWith("glyph"))).Distinct())
                sb.Append($"  {k} {t * 1000.0 / Stopwatch.Frequency:0.00}ms×{n}");
            Console.WriteLine(sb.ToString());
        }
        _gc0 = g0;
        _gc1 = g1;
        _gc2 = g2;
        _frameAcc.Clear();
    }
    public static void Count(string key, long n = 1)
    {
        if (!On)
            return;
        _acc.TryGetValue(key, out var a);
        _acc[key] = (a.ticks, a.n + n);
        if (SpikeMs > 0)
        {
            _frameAcc.TryGetValue(key, out var f);
            _frameAcc[key] = (f.ticks, f.n + n);
        }
    }
    public static void Reset() => _acc.Clear();
    public static string Report(int frames)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var (k, (t, n)) in _acc.OrderBy(kv => kv.Key))
            sb.Append($"  {k,-28} {t * 1000.0 / Stopwatch.Frequency / Math.Max(1, frames),8:0.000} ms/frame   {n / (double)Math.Max(1, frames),8:0.0} calls/frame\n");
        return sb.ToString();
    }
}
