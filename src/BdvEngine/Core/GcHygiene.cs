namespace BdvEngine;

/// <summary>
/// [malleus-memdiet] Big long-lived arrays that a game drops at runtime (CPU copies after their upload, data packed while it
/// waits) die in gen 2, and gen 2 is collected rarely in a game that makes little garbage: the memory stays committed — in the
/// process's footprint — until some later full collection. Systems that release a lot report it here
/// (<see cref="Released"/>); past <see cref="ThresholdBytes"/> a BACKGROUND gen-2 collection is requested from a pool thread
/// (concurrent with the game: only its short suspensions touch a frame), and the GC then returns the emptied regions over its
/// next collections. <c>BDV_GC_HYGIENE=0</c> turns it off (A/B).
/// </summary>
public static class GcHygiene
{
    public static readonly bool Enabled = Environment.GetEnvironmentVariable("BDV_GC_HYGIENE") != "0";
    /// <summary>Released bytes that request a background collection (default 64 MB).</summary>
    public static long ThresholdBytes = 64L << 20;
    private static long _pending;
    private static int _queued;
    /// <summary>Background collections requested so far.</summary>
    public static int Requested;

    /// <summary>Watchdog: once the app is playing (<see cref="Engine.BenchReadyProbe"/>) — first <see cref="FirstSeconds"/> s into
    /// play, then whenever no full collection ran for <see cref="PeriodSeconds"/> s — a background gen-2 collection is requested:
    /// data that died in gen 2 during play (uploaded CPU copies, finished bakes, released caches; a game that makes little garbage
    /// rarely collects gen 2) is swept instead of staying committed. <c>BDV_GC_WATCH=0</c>: off (A/B).</summary>
    public static double FirstSeconds = 20, PeriodSeconds = 120;
    private static Thread? _watch;
    // [wyrdmark-kernel] the watch thread ends with the program: under the live host a run is a load context that must unload,
    // and a thread still running code from it pinned every finished run (2026-11-26: one leaked run per reload)
    private static volatile bool _stopWatch;
    /// <summary>Background collections the watchdog requested.</summary>
    public static int WatchRequested;
    internal static void StartWatch()
    {
        if (!Enabled || _watch != null || Environment.GetEnvironmentVariable("BDV_GC_WATCH") == "0")
            return;
        _stopWatch = false;
        BdvEngine.Dev.LiveHosting.AtExit(() => _stopWatch = true);   // [wyrdmark-kernel] hosted: at the run's teardown
        _watch = new Thread(() =>
        {
            var sinceFull = new System.Diagnostics.Stopwatch();
            var sinceReady = new System.Diagnostics.Stopwatch();
            int lastCount = GC.CollectionCount(2);
            bool first = true;
            while (!_stopWatch)
            {
                Thread.Sleep(1000);
                try
                {
                    bool playing = Engine.BenchReadyProbe?.Invoke() ?? false;
                    if (!playing)
                    {
                        sinceReady.Reset();
                        continue;
                    }
                    if (!sinceReady.IsRunning)
                    {
                        sinceReady.Start();
                        sinceFull.Restart();
                    }
                    if (GC.CollectionCount(2) != lastCount)
                    {
                        lastCount = GC.CollectionCount(2);
                        sinceFull.Restart();
                    }
                    bool due = first ? sinceReady.Elapsed.TotalSeconds >= FirstSeconds : sinceFull.Elapsed.TotalSeconds >= PeriodSeconds;
                    if (!due)
                        continue;
                    first = false;
                    Interlocked.Increment(ref WatchRequested);
                    Interlocked.Increment(ref Requested);
                    GC.Collect(2, GCCollectionMode.Forced, blocking: false, compacting: false);
                    sinceFull.Restart();
                }
                catch { }
            }
        })
        {
            IsBackground = true,
            Name = "bdv-gc-hygiene",
            Priority = ThreadPriority.BelowNormal
        };
        _watch.Start();
    }

    /// <summary>Compactions <see cref="CompactNow"/> ran, and the bytes they gave back.</summary>
    public static int Compactions; public static long CompactedBytes;
    /// <summary>The app says a pause is invisible now (a menu over a paused game, a fade to black, a loading screen): if the GC keeps
    /// more than <paramref name="minSlackBytes"/> committed beyond what was alive at its last collection (free space that background
    /// collections leave inside their regions), one blocking compacting collection gives it back to the OS (~50–150 ms for a
    /// 1–1.5 GB heap). Main thread. Returns true when it ran.</summary>
    public static bool CompactNow(long minSlackBytes = 256L << 20)
    {
        if (!Enabled)
            return false;
        var gi = GC.GetGCMemoryInfo();
        long slack = gi.TotalCommittedBytes - (gi.HeapSizeBytes - gi.FragmentedBytes);
        if (slack < minSlackBytes)
            return false;
        long before = gi.TotalCommittedBytes;
        System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        Compactions++;
        CompactedBytes += Math.Max(0, before - GC.GetGCMemoryInfo().TotalCommittedBytes);
        return true;
    }

    /// <summary>A system dropped <paramref name="bytes"/> of long-lived data (any thread).</summary>
    public static void Released(long bytes)
    {
        if (!Enabled || bytes <= 0)
            return;
        if (Interlocked.Add(ref _pending, bytes) < ThresholdBytes)
            return;
        if (Interlocked.Exchange(ref _queued, 1) == 1)
            return;
        Interlocked.Exchange(ref _pending, 0);
        ThreadPool.UnsafeQueueUserWorkItem(_ =>
        {
            try
            {
                Interlocked.Increment(ref Requested);
                GC.Collect(2, GCCollectionMode.Forced, blocking: false, compacting: false);
            }
            finally { Volatile.Write(ref _queued, 0); }
        }, null);
    }
}
