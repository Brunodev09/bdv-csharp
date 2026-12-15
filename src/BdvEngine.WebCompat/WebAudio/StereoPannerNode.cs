using BdvEngine.WebAudio.Internal;

namespace BdvEngine.WebAudio;

public sealed class StereoPannerOptions : AudioNodeOptions
{
    public double? pan;
}

/// <summary>
/// WebAudio <c>StereoPannerNode</c> — Chrome's equal-power formulas (fdlibm cos/sin in double): a mono
/// input goes to L·cos, R·sin of (pan+1)·π/4; a stereo input folds one side into the other.
/// channelCountMode is "clamped-max" (≤ 2 channels); output is always stereo.
/// </summary>
public sealed class StereoPannerNode : AudioNode
{
    public AudioParam pan
    {
        get;
    }
    private readonly float[] _values = new float[BaseAudioContext.RenderQuantumFrames];

    public StereoPannerNode(BaseAudioContext context, StereoPannerOptions? options = null) : base(context, 1, 1, 2, 2)
    {
        pan = new AudioParam(context, "StereoPanner.pan", 0, -1, 1);
        ChannelCountModeValue = "clamped-max";
        if (options?.pan is double p)
            pan.value = p;
        ApplyNodeOptions(options);
    }

    internal override void SetChannelCount(int count)
    {
        if (count < 1 || count > 2)
            throw new AudioException("NotSupportedError", $"The channelCount provided ({count}) is outside the range [1, 2].");
        base.SetChannelCount(count);
    }

    internal override void SetChannelCountMode(string mode)
    {
        if (mode == "max")
            throw new AudioException("NotSupportedError", "StereoPanner: 'max' is not allowed");
        base.SetChannelCountMode(mode);
    }

    private const double PiOverTwo = Math.PI / 2;

    internal override void Process(int frames)
    {
        var output = Outputs[0].Bus;
        if (!Inputs[0].IsConnected)
        {
            output.Zero();
            return;
        }
        var input = Inputs[0].Bus;
        bool sampleAccurate = pan.HasSampleAccurateValues();
        var srcL = input.Channel(0).Data;
        var srcR = input.NumberOfChannels > 1 ? input.Channel(1).Data : srcL;
        var dL = output.Channel(0).Mutable;
        var dR = output.Channel(1).Mutable;
        if (sampleAccurate && pan.IsAudioRate)
        {
            pan.CalculateSampleAccurateValues(_values.AsSpan(0, frames));
            if (input.NumberOfChannels == 1)
            {
                for (int i = 0; i < frames; i++)
                {
                    float inL = srcL[i];
                    double p = Math.Clamp((double)_values[i], -1.0, 1.0);
                    double rad = (p * 0.5 + 0.5) * PiOverTwo;
                    double gl = Fdlibm.cos(rad), gr = Fdlibm.sin(rad);
                    dL[i] = (float)(inL * gl);
                    dR[i] = (float)(inL * gr);
                }
            }
            else
            {
                for (int i = 0; i < frames; i++)
                {
                    float inL = srcL[i], inR = srcR[i];
                    double p = Math.Clamp((double)_values[i], -1.0, 1.0);
                    double rad = (p <= 0 ? p + 1 : p) * PiOverTwo;
                    double gl = Fdlibm.cos(rad), gr = Fdlibm.sin(rad);
                    if (p <= 0)
                    {
                        dL[i] = (float)(inL + inR * gl);
                        dR[i] = (float)(inR * gr);
                    }
                    else
                    {
                        dL[i] = (float)(inL * gl);
                        dR[i] = (float)(inR + inL * gr);
                    }
                }
            }
            return;
        }
        float panValue = sampleAccurate ? pan.FinalValue() : pan.RenderValue();
        float target = Math.Clamp(panValue, -1.0f, 1.0f);
        if (input.NumberOfChannels == 1)
        {
            double rad = (target * 0.5 + 0.5) * PiOverTwo;
            double gl = Fdlibm.cos(rad), gr = Fdlibm.sin(rad);
            for (int i = 0; i < frames; i++)
            {
                float inL = srcL[i];
                dL[i] = (float)(inL * gl);
                dR[i] = (float)(inL * gr);
            }
        }
        else
        {
            double rad = (target <= 0 ? target + 1 : target) * PiOverTwo;
            double gl = Fdlibm.cos(rad), gr = Fdlibm.sin(rad);
            for (int i = 0; i < frames; i++)
            {
                float inL = srcL[i], inR = srcR[i];
                if (target <= 0)
                {
                    dL[i] = (float)(inL + inR * gl);
                    dR[i] = (float)(inR * gr);
                }
                else
                {
                    dL[i] = (float)(inL * gl);
                    dR[i] = (float)(inR + inL * gr);
                }
            }
        }
    }

    internal override void ProcessOnlyAudioParams(int frames) => pan.ProcessOnly(frames);
    private AudioParam[]? _wake;
    internal override AudioParam[] ParamsForWake => _wake ??= new[] { pan };
}
