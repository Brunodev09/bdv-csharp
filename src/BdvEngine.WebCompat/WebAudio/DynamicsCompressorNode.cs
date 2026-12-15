using BdvEngine.WebAudio.Internal;

namespace BdvEngine.WebAudio;

public sealed class DynamicsCompressorOptions : AudioNodeOptions
{
    public double? attack, knee, ratio, release, threshold;
}

/// <summary>
/// WebAudio <c>DynamicsCompressorNode</c> — a port of Chrome's <c>DynamicsCompressor</c> (static curve
/// with exponential knee, automatic makeup gain, 6 ms look-ahead, adaptive release, 32-frame divisions,
/// metering): k-rate <c>threshold</c>, <c>knee</c>, <c>ratio</c>, <c>attack</c>, <c>release</c>, and
/// <c>reduction</c> (dB). Output is always stereo (a mono input feeds both channels), like Chrome.
/// </summary>
public sealed class DynamicsCompressorNode : AudioNode
{
    public AudioParam threshold
    {
        get;
    }
    public AudioParam knee
    {
        get;
    }
    public AudioParam ratio
    {
        get;
    }
    public AudioParam attack
    {
        get;
    }
    public AudioParam release
    {
        get;
    }
    private readonly ChromeCompressor _kernel;
    private readonly float[] _values = new float[BaseAudioContext.RenderQuantumFrames];
    private volatile float _reduction;

    public DynamicsCompressorNode(BaseAudioContext context, DynamicsCompressorOptions? options = null) : base(context, 1, 1, 2, 2)
    {
        threshold = new AudioParam(context, "DynamicsCompressor.threshold", -24, -100, 0, audioRate: false, rateFixed: true);
        knee = new AudioParam(context, "DynamicsCompressor.knee", 30, 0, 40, audioRate: false, rateFixed: true);
        ratio = new AudioParam(context, "DynamicsCompressor.ratio", 12, 1, 20, audioRate: false, rateFixed: true);
        attack = new AudioParam(context, "DynamicsCompressor.attack", 0.003, 0, 1, audioRate: false, rateFixed: true);
        release = new AudioParam(context, "DynamicsCompressor.release", 0.250, 0, 1, audioRate: false, rateFixed: true);
        ChannelCountModeValue = "clamped-max";
        _kernel = new ChromeCompressor((float)context.SampleRateF);
        if (options != null)
        {
            if (options.attack is double a)
                attack.value = a;
            if (options.knee is double k)
                knee.value = k;
            if (options.ratio is double r)
                ratio.value = r;
            if (options.release is double re)
                release.value = re;
            if (options.threshold is double t)
                threshold.value = t;
            ApplyNodeOptions(options);
        }
    }

    /// <summary>Current gain reduction in dB (≤ 0).</summary>
    public double reduction => _reduction;

    internal override void SetChannelCount(int count)
    {
        if (count < 1 || count > 2)
            throw new AudioException("NotSupportedError", $"The channelCount provided ({count}) is outside the range [1, 2].");
        base.SetChannelCount(count);
    }

    internal override void SetChannelCountMode(string mode)
    {
        if (mode == "max")
            throw new AudioException("NotSupportedError", "The provided value 'max' is not an allowed value for ChannelCountMode");
        base.SetChannelCountMode(mode);
    }

    internal override double TailTime => ChromeCompressor.TailTimeSeconds;
    internal override bool RequiresTailProcessing => true;
    internal override double LatencyTime => _kernel.LatencyFrames / context.SampleRateF;

    internal override void Process(int frames)
    {
        float th = threshold.FinalValue(), kn = knee.FinalValue(), ra = ratio.FinalValue(), at = attack.FinalValue(), rel = release.FinalValue();
        _kernel.Process(Inputs[0].Bus, Outputs[0].Bus, frames, th, kn, ra, at, rel);
        _reduction = _kernel.Reduction;
    }

    private AudioParam[]? _wake;
    internal override AudioParam[] ParamsForWake => _wake ??= new[] { threshold, knee, ratio, attack, release };

    internal override void ProcessOnlyAudioParams(int frames)
    {
        threshold.ProcessOnly(frames);
        knee.ProcessOnly(frames);
        ratio.ProcessOnly(frames);
        attack.ProcessOnly(frames);
        release.ProcessOnly(frames);
    }
}
