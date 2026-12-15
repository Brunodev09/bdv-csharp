using BdvEngine.WebAudio.Internal;

namespace BdvEngine.WebAudio;

public sealed class ConvolverOptions : AudioNodeOptions
{
    public AudioBuffer? buffer;
    public bool? disableNormalization;
}

/// <summary>
/// WebAudio <c>ConvolverNode</c> — a port of Chrome's <c>Reverb</c>: a 64-tap direct stage, then
/// uniformly-growing FFT stages (128 … 8192) with Chrome's per-channel render phases and pre/post
/// delays, and Chrome's <c>normalize</c> scale (RMS power, −58 dB calibration, 44.1 kHz reference).
/// Mono or stereo impulse responses (and 4-channel "true stereo"); output 1–2 channels.
/// </summary>
public sealed class ConvolverNode : AudioNode
{
    private const int MaxFftSize = 8192;
    private AudioBuffer? _buffer;
    private Reverb? _reverb;
    private bool _normalize = true;

    public ConvolverNode(BaseAudioContext context, ConvolverOptions? options = null) : base(context, 1, 1, 1, 2)
    {
        ChannelCountModeValue = "clamped-max";
        using (context.Mutate())
            DisableOutputs();   // Chrome: disabled until something connects to it
        if (options != null)
        {
            if (options.disableNormalization is bool dn)
                _normalize = !dn;
            if (options.buffer != null)
                buffer = options.buffer;
            ApplyNodeOptions(options);
        }
    }

    /// <summary>Scale the impulse response to Chrome's calibrated loudness when the buffer is set (default true).</summary>
    public bool normalize
    {
        get => _normalize;
        set => _normalize = value;
    }

    /// <summary>The impulse response (1, 2 or 4 channels at the context's sample rate).</summary>
    public AudioBuffer? buffer
    {
        get => _buffer;
        set
        {
            if (value == null)
            {
                using (context.Mutate())
                {
                    _reverb = null;
                    _buffer = null;
                }
                return;
            }
            if (value.sampleRate != context.SampleRateF)
                throw new AudioException("NotSupportedError", $"The buffer sample rate of {value.sampleRate} does not match the context rate of {context.SampleRateF} Hz.");
            int ch = value.numberOfChannels;
            if (ch != 1 && ch != 2 && ch != 4)
                throw new AudioException("NotSupportedError", $"The buffer must have 1, 2, or 4 channels, not {ch}");
            // Built outside the graph lock (the FFT kernels take a moment for long responses).
            var reverb = new Reverb(value.Channels, (float)value.sampleRate, BaseAudioContext.RenderQuantumFrames, MaxFftSize, _normalize);
            using (context.Mutate())
            {
                _reverb = reverb;
                _buffer = value;
                Outputs[0].SetNumberOfChannels(ComputeOutputChannels(Inputs[0].NumberOfChannels, ch));
            }
        }
    }

    private static int ComputeOutputChannels(int input, int response) => Math.Clamp(Math.Max(input, response), 1, 2);

    internal override void SetChannelCount(int count)
    {
        if (count != 1 && count != 2)
            throw new AudioException("NotSupportedError", $"The channelCount provided ({count}) is outside the range [1, 2].");
        if (ChannelCountValue != count)
        {
            ChannelCountValue = count;
            UpdateChannelsForInputs();
        }
    }

    internal override void SetChannelCountMode(string mode)
    {
        if (mode == "max")
            throw new AudioException("NotSupportedError", "ConvolverNode: channelCountMode cannot be changed to 'max'");
        base.SetChannelCountMode(mode);
    }

    internal override void CheckNumberOfChannelsForInput(AudioNodeInput input)
    {
        int resp = _buffer?.numberOfChannels ?? 1;
        Outputs[0].SetNumberOfChannels(ComputeOutputChannels(input.NumberOfChannels, resp));
        base.CheckNumberOfChannelsForInput(input);
    }

    internal override bool RequiresTailProcessing => true;
    internal override double TailTime => _reverb != null ? _reverb.ImpulseResponseLength / context.SampleRateF : 0;

    internal override void Process(int frames)
    {
        var output = Outputs[0].Bus;
        if (_reverb == null)
        {
            output.Zero();
            return;
        }
        _reverb.Process(Inputs[0].Bus, output, frames);
    }
}
