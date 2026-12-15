using BdvEngine.WebAudio.Internal;

namespace BdvEngine.WebAudio;

public sealed class GainOptions : AudioNodeOptions
{
    public double? gain;
}

/// <summary>WebAudio <c>GainNode</c>: out = in · gain (a-rate; per-sample when automated or modulated).</summary>
public sealed class GainNode : AudioNode
{
    public AudioParam gain
    {
        get;
    }
    private readonly float[] _values = new float[BaseAudioContext.RenderQuantumFrames];

    public GainNode(BaseAudioContext context, GainOptions? options = null) : base(context, 1, 1)
    {
        gain = new AudioParam(context, "Gain.gain", 1.0, float.MinValue, float.MaxValue);
        if (options?.gain is double g)
            gain.value = g;
        ApplyNodeOptions(options);
    }

    internal override void Process(int frames)
    {
        var output = Outputs[0].Bus;
        if (!Inputs[0].IsConnected)
        {
            output.Zero();
            return;
        }
        var input = Inputs[0].Bus;
        if (gain.HasSampleAccurateValues() && gain.IsAudioRate)
        {
            var v = _values.AsSpan(0, frames);
            gain.CalculateSampleAccurateValues(v);
            output.CopyWithSampleAccurateGainValuesFrom(input, _values, frames);
            return;
        }
        float g = gain.HasSampleAccurateValues() ? gain.FinalValue() : gain.RenderValue();
        if (g == 0)
            output.Zero();
        else
            output.CopyWithGainFrom(input, g);
    }

    internal override void ProcessOnlyAudioParams(int frames) => gain.ProcessOnly(frames);
    private AudioParam[]? _wake;
    internal override AudioParam[] ParamsForWake => _wake ??= new[] { gain };

    internal override void CheckNumberOfChannelsForInput(AudioNodeInput input)
    {
        Outputs[0].SetNumberOfChannels(input.NumberOfChannels);
        base.CheckNumberOfChannelsForInput(input);
    }
}

public sealed class ConstantSourceOptions
{
    public double? offset;
}

/// <summary>WebAudio <c>ConstantSourceNode</c>: outputs <c>offset</c> (a-rate) while playing.</summary>
public sealed class ConstantSourceNode : AudioScheduledSourceNode
{
    public AudioParam offset
    {
        get;
    }
    private readonly float[] _values = new float[BaseAudioContext.RenderQuantumFrames];

    public ConstantSourceNode(BaseAudioContext context, ConstantSourceOptions? options = null) : base(context, 1)
    {
        offset = new AudioParam(context, "ConstantSource.offset", 1.0, float.MinValue, float.MaxValue);
        if (options?.offset is double o)
            offset.value = o;
    }

    internal override bool PropagatesSilence => !IsPlayingOrScheduled || HasFinished || PendingBeyondQuantum;

    internal override void HandleStoppableSourceNode()
    {
        double now = context.CurrentTimeRender;
        if (EndTime != UnknownTime && IsPlayingOrScheduled && now >= EndTime + ExtraStopFrames / context.SampleRateF)
            Finish();
    }

    internal override void Process(int frames)
    {
        var output = Outputs[0].Bus;
        var (offsetFrames, nonSilent, _) = UpdateSchedulingInfo(frames, output);
        if (nonSilent == 0)
        {
            output.Zero();
            return;
        }
        var dst = output.Channel(0).Mutable;
        if (offset.HasSampleAccurateValues() && offset.IsAudioRate)
        {
            offset.CalculateSampleAccurateValues(_values.AsSpan(0, frames));
            Array.Copy(_values, offsetFrames, dst, offsetFrames, nonSilent);
        }
        else
        {
            float v = offset.HasSampleAccurateValues() ? offset.FinalValue() : offset.RenderValue();
            if (v == 0)
            {
                output.Zero();
                return;
            }
            dst.AsSpan(offsetFrames, nonSilent).Fill(v);
        }
        output.ClearSilentFlag();
    }
    // (Chrome's ConstantSourceHandler has no ProcessOnlyAudioParams: the offset timeline is first evaluated
    // when the source starts, which matters — events scheduled in the past are clamped to that moment.)
}
