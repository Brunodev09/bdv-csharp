namespace BdvEngine.Rhi.WebGpu;

/// <summary>[web pacing] Picks the swap chain's frame latency (WgpuSurface.FrameLatency) from the run's presents. Starts at 1
/// (a frame shows on the next vsync); 4 missed vsyncs in 10 s with short frames → 2 (CPU and GPU overlap one more frame).
/// Back to 1 after a clean stretch at 2 — the first retry after 30 s, then 60, 120, 240 s; a retry that misses again within
/// 10 min counts as failed, one that holds 10 min forgets the failures. After 4 failed retries it stays at 2 for the rest of
/// the run: on an M4 Air latency 1 failed within seconds or held a few minutes, and retrying every 30 s cost ~4 dropped
/// frames every ~40 s all session (Mothlight, 2026-12-09; a 2-min "held" bar kept resetting the back-off there). Prints the run's first raise and
/// the give-up; every change with <c>BDV_WEBGPU_PACING_LOG=1</c>. Pure: the caller passes the
/// time and whether this present missed vsync (Engine.WebGpu AdaptFrameLatency); tools/check_frame_latency.cs tests it.</summary>
public sealed class FrameLatencyPacer
{
    public const int MissesToRaise = 4;
    public const double MissWindowS = 10;
    public const double FirstRetryS = 30;
    public const double RetryHeldS = 600;
    public const int MaxFailedRetries = 4;

    public static readonly bool LogAll = Environment.GetEnvironmentVariable("BDV_WEBGPU_PACING_LOG") == "1";

    public int Latency { get; private set; } = 1;
    /// <summary>Clean seconds at 2 before the next try at 1.</summary>
    public double RetryWaitS { get; private set; } = FirstRetryS;
    public int FailedRetries
    {
        get; private set;
    }
    /// <summary>Latency 1 failed <see cref="MaxFailedRetries"/> retries in a row: 2 for the rest of the run.</summary>
    public bool Settled
    {
        get; private set;
    }

    private readonly Queue<double> _misses = new();
    private double _changedAt = double.NaN;
    private bool _retrying;   // the current latency 1 is a retry after a raise
    private bool _printedRaise;

    /// <summary>One present at <paramref name="nowS"/> (seconds, any origin). True when <see cref="Latency"/> changed;
    /// <paramref name="log"/> is the line to print (null: nothing to print).</summary>
    public bool Step(double nowS, bool missed, out string? log)
    {
        log = null;
        if (missed)
            _misses.Enqueue(nowS);
        while (_misses.Count > 0 && nowS - _misses.Peek() > MissWindowS)
            _misses.Dequeue();
        double since = double.IsNaN(_changedAt) ? double.MaxValue : nowS - _changedAt;
        if (Latency == 1 && _retrying && since > RetryHeldS)
        {
            _retrying = false;
            FailedRetries = 0;
            RetryWaitS = FirstRetryS;
        }

        if (Latency == 1 && _misses.Count >= MissesToRaise)
        {
            string head = $"[webgpu] presents keep missing vsync ({_misses.Count} in {MissWindowS:0} s with short frames): swap-chain frame latency 1 → 2";
            if (_retrying)
            {
                FailedRetries++;
                RetryWaitS *= 2;
                if (FailedRetries >= MaxFailedRetries)
                    Settled = true;
            }
            log = Settled ? $"[webgpu] frame latency 1 missed vsync again on {FailedRetries} retries: latency 2 for the rest of the run"
                : !_retrying && !_printedRaise ? $"{head} (tries 1 again after {RetryWaitS:0} s clean, backing off)"
                : LogAll ? $"{head} ({(FailedRetries > 0 && _retrying ? $"retry {FailedRetries} failed; " : "")}next try after {RetryWaitS:0} s clean)" : null;
            Latency = 2;
            _retrying = false;
            _printedRaise = true;
        }
        else if (Latency == 2 && !Settled && _misses.Count == 0 && since > RetryWaitS)
        {
            log = LogAll ? $"[webgpu] {RetryWaitS:0} s without a missed vsync: swap-chain frame latency 2 → 1 (retry {FailedRetries + 1})" : null;
            Latency = 1;
            _retrying = true;
        }
        else
            return false;

        _changedAt = nowS;
        _misses.Clear();
        return true;
    }
}
