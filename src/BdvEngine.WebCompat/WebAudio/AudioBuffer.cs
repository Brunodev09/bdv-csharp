using BdvEngine.WebAudio.Internal;
using BdvEngine.Three;

namespace BdvEngine.WebAudio;

/// <summary><c>new AudioBuffer({ length, sampleRate, numberOfChannels })</c> — fields are JS numbers.</summary>
public sealed class AudioBufferOptions
{
    public double length;
    public double sampleRate;
    public double numberOfChannels = 1;
}

/// <summary>
/// WebAudio <c>AudioBuffer</c>: planar float PCM. <c>getChannelData(c)</c> is a LIVE
/// <see cref="Float32Array"/> view (writes land in the buffer, as in JS); <c>.array</c> on it is the raw
/// <c>float[]</c> for bulk code. Buffers are context-free (any context can play any buffer; a
/// different sample rate is resampled by the source node, like Chrome).
/// <code>
/// var b = new AudioBuffer(new AudioBufferOptions { length = n, sampleRate = 44100, numberOfChannels = 1 });
/// b.copyToChannel(pcm, 0);
/// var L = buf.getChannelData(0);   // L[i], L.length, L.array
/// </code>
/// </summary>
public sealed class AudioBuffer
{
    internal readonly float[][] Channels;
    private readonly Float32Array?[] _views;
    private readonly float _sampleRate;

    public AudioBuffer(AudioBufferOptions options)
        : this((int)options.numberOfChannels, (int)options.length, options.sampleRate) { }

    /// <summary>Anonymous-object form: <c>new AudioBuffer(new { length = n, sampleRate = sr, numberOfChannels = 1 })</c>.</summary>
    public AudioBuffer(object options) : this(OptionsFrom(options)) { }

    internal AudioBuffer(int numberOfChannels, int length, double sampleRate)
    {
        if (numberOfChannels < 1 || numberOfChannels > BaseAudioContext.MaxNumberOfChannels)
            throw new AudioException("NotSupportedError", $"The number of channels provided ({numberOfChannels}) is outside the range [1, {BaseAudioContext.MaxNumberOfChannels}].");
        if (length < 1)
            throw new AudioException("NotSupportedError", $"The number of frames provided ({length}) is less than or equal to the minimum bound (0).");
        if (!(sampleRate >= 3000 && sampleRate <= 768000))
            throw new AudioException("NotSupportedError", $"The sample rate provided ({sampleRate}) is outside the range [3000, 768000].");
        _sampleRate = (float)sampleRate;
        Channels = new float[numberOfChannels][];
        for (int c = 0; c < numberOfChannels; c++)
            Channels[c] = new float[length];
        _views = new Float32Array?[numberOfChannels];
    }

    /// <summary>Wrap existing planar data without copying (engine-side helper).</summary>
    public static AudioBuffer FromChannels(float[][] channels, double sampleRate)
    {
        var b = new AudioBuffer(channels.Length, channels[0].Length, sampleRate);
        for (int c = 0; c < channels.Length; c++)
        {
            if (channels[c].Length != channels[0].Length)
                throw new ArgumentException("channels must have equal lengths");
            b.Channels[c] = channels[c];
        }
        return b;
    }

    private static AudioBufferOptions OptionsFrom(object o)
    {
        if (o is AudioBufferOptions abo)
            return abo;
        var r = new AudioBufferOptions();
        foreach (var (name, v) in OptionMembers.Of(o))
        {
            double d = Convert.ToDouble(v, System.Globalization.CultureInfo.InvariantCulture);
            switch (name)
            {
                case "length":
                    r.length = d;
                    break;
                case "sampleRate":
                    r.sampleRate = d;
                    break;
                case "numberOfChannels":
                    r.numberOfChannels = d;
                    break;
            }
        }
        return r;
    }

    public double sampleRate => _sampleRate;
    public int length => Channels[0].Length;
    public double duration => length / (double)_sampleRate;
    public int numberOfChannels => Channels.Length;

    /// <summary>Live view of channel <paramref name="channel"/> (writes go into the buffer).</summary>
    public Float32Array getChannelData(int channel)
    {
        if (channel < 0 || channel >= Channels.Length)
            throw new AudioException("IndexSizeError", $"channel index ({channel}) exceeds number of channels ({Channels.Length})");
        return _views[channel] ??= new Float32Array(Channels[channel]);
    }

    /// <summary>The raw samples of a channel (same memory as <see cref="getChannelData"/>).</summary>
    public float[] GetChannelArray(int channel) => Channels[channel];

    /// <summary>JS <c>copyFromChannel</c> into a Float32Array (a view over another array's buffer included: the copy
    /// lands in that memory).</summary>
    public void copyFromChannel(Float32Array destination, int channelNumber, int bufferOffset = 0)
    {
        if (!destination.IsStorageView)
        {
            copyFromChannel(destination.array, channelNumber, bufferOffset);
            return;
        }
        if (channelNumber < 0 || channelNumber >= Channels.Length)
            throw new AudioException("IndexSizeError", $"The channelNumber provided ({channelNumber}) is outside the range [0, {Channels.Length - 1}].");
        var src = Channels[channelNumber];
        if (bufferOffset < 0 || bufferOffset >= src.Length)
            return;
        var dst = destination.AsSpan();
        int n = Math.Min(dst.Length, src.Length - bufferOffset);
        src.AsSpan(bufferOffset, n).CopyTo(dst);
    }

    public void copyFromChannel(float[] destination, int channelNumber, int bufferOffset = 0)
    {
        if (channelNumber < 0 || channelNumber >= Channels.Length)
            throw new AudioException("IndexSizeError", $"The channelNumber provided ({channelNumber}) is outside the range [0, {Channels.Length - 1}].");
        var src = Channels[channelNumber];
        if (bufferOffset < 0 || bufferOffset >= src.Length)
            return;
        int n = Math.Min(destination.Length, src.Length - bufferOffset);
        Array.Copy(src, bufferOffset, destination, 0, n);
    }

    public void copyToChannel(Float32Array source, int channelNumber, int bufferOffset = 0)
        => copyToChannel(source.IsStorageView ? (float[])source.Raw : source.array, channelNumber, bufferOffset);

    public void copyToChannel(TypedArray source, int channelNumber, int bufferOffset = 0)
    {
        if (source is Float32Array f)
        {
            copyToChannel(f, channelNumber, bufferOffset);
            return;
        }
        var tmp = new float[source.length];
        for (int i = 0; i < tmp.Length; i++)
            tmp[i] = (float)source[i];
        copyToChannel(tmp, channelNumber, bufferOffset);
    }

    public void copyToChannel(float[] source, int channelNumber, int bufferOffset = 0)
    {
        if (channelNumber < 0 || channelNumber >= Channels.Length)
            throw new AudioException("IndexSizeError", $"The channelNumber provided ({channelNumber}) is outside the range [0, {Channels.Length - 1}].");
        var dst = Channels[channelNumber];
        if (bufferOffset < 0 || bufferOffset >= dst.Length)
            return;
        int n = Math.Min(source.Length, dst.Length - bufferOffset);
        Array.Copy(source, 0, dst, bufferOffset, n);
    }

    public void copyToChannel(double[] source, int channelNumber, int bufferOffset = 0)
        => copyToChannel(Array.ConvertAll(source, v => (float)v), channelNumber, bufferOffset);
}
