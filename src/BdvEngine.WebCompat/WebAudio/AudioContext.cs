using BdvEngine.WebAudio.Internal;

namespace BdvEngine.WebAudio;

public sealed class AudioContextOptions
{
    /// <summary>"interactive" (default), "balanced", "playback", or seconds as a string.</summary>
    public string? latencyHint;
    public double? sampleRate;
}

/// <summary><c>getOutputTimestamp()</c></summary>
public readonly record struct AudioTimestamp(double contextTime, double performanceTime);

/// <summary>
/// WebAudio <c>AudioContext</c>, live: the graph renders on its own thread in 128-frame quanta into a
/// ring buffer that an OpenAL Soft callback source plays (through the engine's AudioManager device, next
/// to its other sounds). It starts <c>"running"</c> at once — no user gesture needed; <c>resume()</c>,
/// <c>suspend()</c>, <c>close()</c> return completed Tasks. <c>currentTime</c> is the render clock
/// (the device pulls it, so it advances with the device clock).
/// <code>
/// var ctx = new AudioContext(new AudioContextOptions { latencyHint = "interactive" });
/// var osc = ctx.createOscillator(); var g = ctx.createGain();
/// g.gain.value = 0.1; osc.connect(g).connect(ctx.destination);
/// osc.start(); osc.stop(ctx.currentTime + 0.5);
/// osc.onended = () => Console.WriteLine("done");   // runs on the engine frame (AudioManager.Update)
/// </code>
/// <para>Event handlers (<c>onended</c>, <c>statechange</c>) run on the thread that calls
/// <see cref="AudioManager.Update()"/> — the engine's main loop — or <see cref="dispatchEvents"/>.
/// <see cref="AudioManager.Shutdown"/> closes every live context.</para>
/// </summary>
public sealed class AudioContext : BaseAudioContext, IDisposable
{
    private static readonly List<AudioContext> _live = new();
    private LiveOutput? _output;
    private readonly double _baseLatency;
    private long _lastEventFrame;

    static AudioContext()
    {
        BdvEngine.AudioManager.WebAudioPump += PumpAll;
        BdvEngine.AudioManager.WebAudioShutdown += ReleaseDevice;
    }

    public AudioContext() : this((AudioContextOptions?)null) { }

    public AudioContext(AudioContextOptions? options) : base(ChooseRate(options), 2)
    {
        HrtfDatabase.LoadAsync((float)SampleRateF);   // [dom-text] as Chrome: the HRTF database is built off the render thread
        int rate = (int)SampleRateF;
        int update = DeviceUpdateFrames();
        string hint = options?.latencyHint ?? "interactive";
        int target = hint switch
        {
            "balanced" => Math.Max(2048, update * 3),
            "playback" => Math.Max(4096, update * 4),
            "interactive" => Math.Max(512, update * 2),
            _ => double.TryParse(hint, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var s)
                ? Math.Max(256, (int)(s * rate)) : Math.Max(512, update * 2),
        };
        target = (target + RenderQuantumFrames - 1) / RenderQuantumFrames * RenderQuantumFrames;
        _baseLatency = target / (double)rate;
        bool pullOnly = BdvEngine.AudioManager.IsLoopback;
        _output = new LiveOutput(this, rate, target, pullOnly);
        lock (_live)
            _live.Add(this);
        _output.Start();
        SetState("running");
    }

    /// <summary>Anonymous-object form: <c>new AudioContext(new { latencyHint = "interactive" })</c>.</summary>
    public AudioContext(object options) : this(FromObject(options)) { }

    private static AudioContextOptions FromObject(object o)
    {
        if (o is AudioContextOptions ao)
            return ao;
        var r = new AudioContextOptions();
        foreach (var (name, v) in OptionMembers.Of(o))
        {
            if (name == "latencyHint")
                r.latencyHint = v is string s ? s : Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture);
            else if (name == "sampleRate")
                r.sampleRate = Convert.ToDouble(v, System.Globalization.CultureInfo.InvariantCulture);
        }
        return r;
    }

    private static double ChooseRate(AudioContextOptions? options)
    {
        if (options?.sampleRate is double sr)
        {
            if (!(sr >= 3000 && sr <= 768000))
                throw new AudioException("NotSupportedError", $"The sampleRate provided ({sr}) is outside the range [3000, 768000].");
            return sr;
        }
        _ = BdvEngine.AudioManager.HasDevice;            // opens the device if nobody did yet
        int rate = BdvEngine.AudioManager.WebAudioDeviceRate;
        return rate > 0 ? rate : 48000;
    }

    private static int DeviceUpdateFrames()
    {
        int rate = BdvEngine.AudioManager.WebAudioDeviceRate;
        return rate > 0 ? Math.Max(256, rate / 50) : 1024;   // OpenAL Soft mixes ~20 ms updates by default
    }

    /// <summary>Seconds of audio the context renders ahead of the device (the ring buffer target).</summary>
    public double baseLatency => _baseLatency;

    /// <summary>Estimated device latency in seconds (OpenAL Soft update + ring buffer).</summary>
    public double outputLatency => _output == null ? 0 : (DeviceUpdateFrames() + _output.BufferedFrames) / SampleRateF;

    /// <summary>Where the device is: (context time being heard now, performance.now()).</summary>
    public AudioTimestamp getOutputTimestamp()
        => new(Math.Max(0, currentTime - outputLatency), BdvEngine.Three.THREE.performance.now());

    public Task resume()
    {
        if (state == "closed")
            return Task.FromException(new AudioException("InvalidStateError", "Cannot resume a closed AudioContext."));
        _output?.Start();
        SetState("running");
        return Task.CompletedTask;
    }

    public Task suspend()
    {
        if (state == "closed")
            return Task.FromException(new AudioException("InvalidStateError", "Cannot suspend a closed AudioContext."));
        _output?.Pause();
        SetState("suspended");
        return Task.CompletedTask;
    }

    public Task close()
    {
        if (state == "closed")
            return Task.CompletedTask;
        _output?.Dispose();   // fades out first (≤ 50 ms)
        _output = null;
        SetState("closed");
        lock (_live)
            _live.Remove(this);
        DrainMainThreadEvents();
        return Task.CompletedTask;
    }

    public void Dispose() => close();

    /// <summary>Run queued event handlers (<c>onended</c>, <c>statechange</c>) now, on this thread. The engine
    /// does this every frame (AudioManager.Update); call it yourself in a program without the engine loop.</summary>
    public int dispatchEvents() => DrainMainThreadEvents();

    /// <summary>Diagnostics: output sink, buffered frames, quanta rendered by the thread / inline, underruns.</summary>
    public string Describe()
    {
        var o = _output;
        return o == null ? $"AudioContext {state}" :
            $"AudioContext {state} {SampleRateF} Hz | sink {o.Sink} | target {o.TargetFrames} frames (base {o.BaseTargetFrames} = {_baseLatency * 1000:F1} ms, " +
            $"peak {o.PeakTargetFrames}, max {o.MaxTargetFrames}) | buffered {o.BufferedFrames}, lowest {(o.MinBuffered == long.MaxValue ? 0 : o.MinBuffered)} | " +
            $"callbacks {o.Callbacks} of {o.LastRequestFrames}, short {o.ShortCallbacks} | quanta thread {o.ThreadQuanta} inline {o.InlineQuanta} | " +
            $"underruns {o.Underruns} (callbacks #{o.FirstUnderrunCallback}..#{o.LastUnderrunCallback}) | render thread {o.ThreadPriorityInfo}" +
            (o.PullOnly ? " | pull-only (loopback device)" : "");
    }

    /// <summary>Callbacks that had to play silence because the graph couldn't be rendered in time.</summary>
    public long Underruns => _output?.Underruns ?? 0;

    /// <summary>The ring buffer's current target (frames): starts at the latency hint's, grows when the device
    /// finds the ring short, decays back after a calm spell.</summary>
    public int BufferTargetFrames => _output?.TargetFrames ?? 0;

    internal void OnQuantumRendered()
    {
        _lastEventFrame = CurrentSampleFrame;
    }

    private static void PumpAll()
    {
        AudioContext[] all;
        lock (_live)
            all = _live.ToArray();
        foreach (var c in all)
            c.DrainMainThreadEvents();
    }

    /// <summary>AudioManager.Shutdown (engine exit, live-reload unload, device switch): live contexts close
    /// with the device they play through (their render threads stop).</summary>
    private static void ReleaseDevice()
    {
        AudioContext[] all;
        lock (_live)
            all = _live.ToArray();
        foreach (var c in all)
            c.close();
    }
}
