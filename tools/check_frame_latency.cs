#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// Frame-latency pacing gate (src/BdvEngine/Graphics/Rhi/WebGpu/FrameLatencyPacer.cs): the swap chain's latency 1 ↔ 2 decisions,
// on a simulated 60 Hz clock — no window, no GPU, < 1 s.
//
//   dotnet run tools/check_frame_latency.cs        (from the repo root)
//
// Cases: a clean run never leaves 1; a Mac where latency 1 always misses vsync gets 4 retries (after 30, 60, 120, 240 s clean)
// then stays at 2, printing 2 lines (before: a retry every ~40 s all session, 2 lines each); so does a Mac where latency 1
// holds 150 s then misses (the real M4 Air run); a retry that holds 10 min forgets the failures; a failed retry followed by
// a held one resets the back-off; misses at latency 2 never trigger a retry.
using BdvEngine.Rhi.WebGpu;

int fails = 0;
void Check(bool ok, string what) { Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {what}"); if (!ok) fails++; }

// Runs the pacer for `seconds` at 60 Hz. missAt(t, latency) says whether the present at t missed vsync.
// Returns (time, new latency, printed line) for every change.
List<(double T, int L, string? Log)> Run(FrameLatencyPacer p, double from, double seconds, Func<double, int, bool> missAt)
{
    var changes = new List<(double, int, string?)>();
    int n = (int)(seconds * 60);
    for (int i = 0; i < n; i++)
    {
        double t = from + i / 60.0;
        if (p.Step(t, missAt(t, p.Latency), out var log)) changes.Add((t, p.Latency, log));
    }
    return changes;
}
// a miss every 0.5 s while the swap chain is at latency 1 (4 in 2 s): this Mac in Mothlight
static bool MissAtOne(double t, int lat) => lat == 1 && (long)Math.Round(t * 60) % 30 == 0;

{
    var p = new FrameLatencyPacer();
    var ch = Run(p, 0, 3600, (_, _) => false);
    Check(ch.Count == 0 && p.Latency == 1, $"clean hour: stays at latency 1 ({ch.Count} changes)");
}
{
    var p = new FrameLatencyPacer();
    var ch = Run(p, 0, 3600, MissAtOne);
    var raises = ch.Where(c => c.L == 2).Select(c => c.T).ToList();
    var drops = ch.Where(c => c.L == 1).Select(c => c.T).ToList();
    Check(raises.Count == 5 && drops.Count == 4, $"latency 1 always misses: 1 raise + 4 retries in an hour ({raises.Count} raises, {drops.Count} retries; the old pacer: ~90)");
    var waits = drops.Select((d, i) => d - raises[i]).ToList();
    bool spaced = waits.Count == 4 && new[] { 30.0, 60, 120, 240 }.Select((w, i) => Math.Abs(waits[i] - w) < 0.1).All(x => x);
    Check(spaced, $"retries after 30, 60, 120, 240 s clean (got {string.Join(", ", waits.Select(w => w.ToString("0.0")))})");
    Check(p.Settled && p.Latency == 2 && raises[^1] < 600, $"settles at latency 2 after the 4th failed retry (at {raises.LastOrDefault():0} s)");
    var printed = ch.Where(c => c.Log != null).Select(c => c.Log!).ToList();
    if (!FrameLatencyPacer.LogAll)
        Check(printed.Count == 2 && printed[0].Contains("1 → 2") && printed[1].Contains("rest of the run"), $"prints 2 lines: the first raise and the give-up ({printed.Count})");
    foreach (var l in printed) Console.WriteLine("       " + l);
}
{
    // misses only in the first 10 s (a heavy start), then clean
    var p = new FrameLatencyPacer();
    var ch = Run(p, 0, 900, (t, lat) => t < 10 && MissAtOne(t, lat));
    Check(ch.Count == 2 && ch[0].L == 2 && ch[1].L == 1 && p.Latency == 1 && !p.Settled, $"a retry that holds stays at 1 ({ch.Count} changes)");
    Check(p.FailedRetries == 0 && p.RetryWaitS == FrameLatencyPacer.FirstRetryS, "no failures counted, next back-off 30 s");
    // a later heavy stretch: raised again (not printed: once per run), retried after 30 s
    var later = Run(p, 900, 60, (t, lat) => t < 910 && MissAtOne(t, lat));
    Check(later.Count == 2 && (later[0].Log == null || FrameLatencyPacer.LogAll) && Math.Abs(later[1].T - later[0].T - 30) < 0.1, "a later stretch of misses: raised quietly, retried after 30 s");
}
{
    // the first retry fails (misses until 45 s), the second (60 s later) holds: after 120 s at 1 the back-off resets
    var p = new FrameLatencyPacer();
    var ch = Run(p, 0, 800, (t, lat) => t < 45 && MissAtOne(t, lat));
    Check(ch.Count == 4 && ch[^1].L == 1 && Math.Abs(ch[2].T - ch[1].T) < 3 && Math.Abs(ch[3].T - ch[2].T - 60) < 0.1, $"failed retry → next after 60 s ({ch.Count} changes)");
    Check(p.FailedRetries == 0 && p.RetryWaitS == FrameLatencyPacer.FirstRetryS && p.Latency == 1, $"held retry resets the back-off (failed {p.FailedRetries}, wait {p.RetryWaitS:0} s)");
}
{
    // the real M4 Air run: each retry at latency 1 holds ~150 s, then misses again
    var p = new FrameLatencyPacer();
    var ch = new List<(double T, int L, string? Log)>();
    double oneSince = 0;
    for (int i = 0; i < 3600 * 60; i++)
    {
        double t = i / 60.0;
        bool miss = p.Latency == 1 && t - oneSince > (ch.Count == 0 ? 0 : 150) && (long)Math.Round(t * 60) % 30 == 0;
        if (p.Step(t, miss, out var log)) { ch.Add((t, p.Latency, log)); if (p.Latency == 1) oneSince = t; }
    }
    int printed = ch.Count(c => c.Log != null);
    Check(p.Settled && p.Latency == 2 && ch.Count == 9, $"latency 1 holds 150 s then misses: settles at 2 after 4 failed retries ({ch.Count} changes, last at {ch.LastOrDefault().T:0} s)");
    if (!FrameLatencyPacer.LogAll) Check(printed == 2, $"... printing 2 lines ({printed})");
}
{
    // misses at latency 2 (a slow page) keep it at 2 but don't count as failed retries
    var p = new FrameLatencyPacer();
    var ch = Run(p, 0, 120, (t, lat) => (long)Math.Round(t * 60) % 30 == 0);
    Check(ch.Count == 1 && p.Latency == 2 && p.FailedRetries == 0 && !p.Settled, $"misses at 2: no retry while they last ({ch.Count} changes)");
}

Console.WriteLine(fails == 0 ? "check_frame_latency: PASS" : $"check_frame_latency: {fails} FAILED");
return fails == 0 ? 0 : 1;
