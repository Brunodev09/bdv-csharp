namespace BdvEngine.WebAudio.Dev;

/// <summary>Switches for the DSP back ends (tests and benchmarks).</summary>
public static class WebAudioDsp
{
    /// <summary>True on macOS when Apple's Accelerate (vDSP) loaded.</summary>
    public static bool AccelerateAvailable => Accelerate.Available;

    /// <summary>Use vDSP (FFT, convolution, vector ops — Chrome's own Mac routines) when available. Default true.
    /// Takes effect for nodes created afterwards.</summary>
    public static bool UseAccelerate
    {
        get => Accelerate.Enabled;
        set => Accelerate.Enabled = value;
    }

    /// <summary>(enabled, disabled) connections of input 0 of <paramref name="node"/> — finished upstream chains
    /// are disabled (no longer pulled), as in Chrome.</summary>
    public static (int enabled, int disabled) InputConnections(AudioNode node)
    {
        lock (node.context.GraphLock)
            return node.Inputs.Length == 0 ? (0, 0) : (node.Inputs[0].Outputs.Count, node.Inputs[0].DisabledOutputs.Count);
    }

    /// <summary>Accumulate the time each node type spends in Process (exclusive of its inputs) — for benchmarks.</summary>
    public static bool Profile;
    private static readonly Dictionary<string, (long ticks, long calls)> _profile = new();
    internal static void Account(string type, long ticks)
    {
        lock (_profile)
        {
            _profile.TryGetValue(type, out var v);
            _profile[type] = (v.ticks + ticks, v.calls + 1);
        }
    }
    /// <summary>The profile so far (ms and calls per node type), then cleared.</summary>
    public static List<(string type, double ms, long calls)> TakeProfile()
    {
        lock (_profile)
        {
            var r = _profile.Select(kv => (kv.Key, kv.Value.ticks * 1000.0 / System.Diagnostics.Stopwatch.Frequency, kv.Value.calls))
                            .OrderByDescending(x => x.Item2).ToList();
            _profile.Clear();
            return r;
        }
    }

    /// <summary>Tests: live contexts created on the OpenAL Soft loopback device run their render thread and ring
    /// buffer as on a real device (default: pull-only, the device callback renders on demand).</summary>
    public static bool LoopbackRenderThread
    {
        get => Internal.LiveOutput.LoopbackRenderThread;
        set => Internal.LiveOutput.LoopbackRenderThread = value;
    }

    /// <summary>Tests: hold the context's graph lock for <paramref name="ms"/> milliseconds (a stalled game thread
    /// in the middle of a graph change), on the calling thread.</summary>
    public static void HoldGraphLock(BaseAudioContext context, int ms)
    {
        lock (context.GraphLock)
            Thread.Sleep(ms);
    }
}
