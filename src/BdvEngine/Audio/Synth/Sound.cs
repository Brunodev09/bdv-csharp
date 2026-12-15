using System.Buffers.Binary;

namespace BdvEngine;

/// <summary>
/// Rendered audio: float samples (interleaved when stereo), a sample rate and a channel count. What
/// <see cref="Synth.Render"/> returns and <see cref="AudioManager.Load(string, Sound)"/> accepts.
/// Every processing method returns a NEW Sound, so they chain:
/// <c>Synth.Render(...).Reverb(1.2f).Normalize().FadeOut(0.05f)</c>.
/// </summary>
public sealed class Sound
{
    public float[] Samples
    {
        get;
    }
    public int SampleRate
    {
        get;
    }
    public int Channels
    {
        get;
    }
    public int Frames => Samples.Length / Channels;
    public float Duration => Frames / (float)SampleRate;

    public Sound(float[] samples, int sampleRate, int channels = 1)
    {
        if (channels != 1 && channels != 2)
            throw new ArgumentException("Sound: mono or stereo only");
        Samples = samples;
        SampleRate = sampleRate;
        Channels = channels;
    }

    /// <summary>Decode a WAV (8/16/24/32-bit PCM or 32-bit float) into a Sound — to process a
    /// recorded clip with the synth toolkit, or to read back what you saved.</summary>
    public static Sound FromWav(string path)
    {
        var (s, rate, ch) = WavDecoder.DecodeFloat(path);
        return new Sound(s, rate, ch);
    }

    public static Sound Stereo(Sound left, Sound right)
    {
        int n = Math.Max(left.Frames, right.Frames);
        var l = left.ToMono().Samples;
        var r = right.ToMono().Samples;
        var d = new float[n * 2];
        for (int i = 0; i < n; i++)
        {
            d[2 * i] = i < l.Length ? l[i] : 0f;
            d[2 * i + 1] = i < r.Length ? r[i] : 0f;
        }
        return new Sound(d, left.SampleRate, 2);
    }

    public float Peak
    {
        get
        {
            float p = 0;
            foreach (var v in Samples)
                p = MathF.Max(p, MathF.Abs(v));
            return p;
        }
    }

    public float Rms
    {
        get
        {
            double s = 0;
            foreach (var v in Samples)
                s += v * v;
            return Samples.Length == 0 ? 0f : (float)Math.Sqrt(s / Samples.Length);
        }
    }

    private Sound With(float[] d) => new(d, SampleRate, Channels);

    /// <summary>Scale so the peak is <paramref name="peak"/> (default 0.9 ≈ −1 dBFS, leaving
    /// headroom for pitch-shifted or overlapping playback).</summary>
    public Sound Normalize(float peak = 0.9f)
    {
        float p = Peak;
        return p < 1e-9f ? this : Gain(peak / p);
    }

    public Sound Gain(float g)
    {
        var d = new float[Samples.Length];
        for (int i = 0; i < d.Length; i++)
            d[i] = Samples[i] * g;
        return With(d);
    }

    public Sound FadeIn(float seconds)
    {
        var d = (float[])Samples.Clone();
        int n = Math.Min(Frames, (int)(seconds * SampleRate));
        for (int f = 0; f < n; f++)
            for (int c = 0; c < Channels; c++)
                d[f * Channels + c] *= f / (float)n;
        return With(d);
    }

    public Sound FadeOut(float seconds)
    {
        var d = (float[])Samples.Clone();
        int n = Math.Min(Frames, (int)(seconds * SampleRate));
        for (int f = 0; f < n; f++)
            for (int c = 0; c < Channels; c++)
                d[(Frames - 1 - f) * Channels + c] *= f / (float)n;
        return With(d);
    }

    /// <summary>Cut leading and trailing silence (anything below <paramref name="thresholdDb"/>
    /// relative to the peak), keeping a few milliseconds either side so the edges don't click.</summary>
    public Sound Trim(float thresholdDb = -60f, float padSeconds = 0.005f)
    {
        float thr = Peak * MathF.Pow(10f, thresholdDb / 20f);
        int first = -1, last = -1;
        for (int f = 0; f < Frames; f++)
            for (int c = 0; c < Channels; c++)
                if (MathF.Abs(Samples[f * Channels + c]) > thr)
                {
                    if (first < 0)
                        first = f;
                    last = f;
                }
        if (first < 0)
            return With(Array.Empty<float>());
        int pad = (int)(padSeconds * SampleRate);
        first = Math.Max(0, first - pad);
        last = Math.Min(Frames - 1, last + pad);
        var d = new float[(last - first + 1) * Channels];
        Array.Copy(Samples, first * Channels, d, 0, d.Length);
        return With(d);
    }

    /// <summary>Remove DC offset (a 5 Hz high-pass). Asymmetric shaping and some resonators leave
    /// one, which wastes headroom and thumps when the clip starts and stops.</summary>
    public Sound RemoveDc()
    {
        var d = new float[Samples.Length];
        float R = 1f - 2f * MathF.PI * 5f / SampleRate;
        for (int c = 0; c < Channels; c++)
        {
            float x1 = 0, y1 = 0;
            for (int f = 0; f < Frames; f++)
            {
                int i = f * Channels + c;
                float y = Samples[i] - x1 + R * y1;
                x1 = Samples[i];
                y1 = y;
                d[i] = y;
            }
        }
        return With(d);
    }

    /// <summary>
    /// Bake reverb into the clip, extending it by the tail. The offline fallback for when the
    /// audio device has no effects support (see <see cref="AudioManager.EffectsBackend"/>), and the
    /// right tool for a sound that should always sound "in a cave" regardless of the mix.
    /// </summary>
    public Sound Reverb(float decay = 1.5f, float wet = 0.35f, float damp = 0.4f, float predelay = 0.01f,
                        float size = 1f)
    {
        int tail = (int)((decay * 1.1f + predelay) * SampleRate);
        int outFrames = Frames + tail;
        var d = new float[outFrames * Channels];
        for (int c = 0; c < Channels; c++)
        {
            var x = Channel(c);
            var r = Dsp.Reverb(x, outFrames, SampleRate, decay, damp, predelay, size, c == 0 ? 0 : 23);
            for (int f = 0; f < outFrames; f++)
                d[f * Channels + c] = (f < x.Length ? x[f] : 0f) + wet * r[f];
        }
        return With(d);
    }

    /// <summary>Run any <see cref="Sig"/> chain over this sound (each channel separately), with
    /// <paramref name="tail"/> seconds of room for echoes: <c>clip.Apply(x => x.LowPass(900))</c>.</summary>
    public Sound Apply(Func<Sig, Sig> process, float tail = 0f, int seed = 0)
    {
        int outFrames = Frames + (int)(tail * SampleRate);
        var d = new float[outFrames * Channels];
        for (int c = 0; c < Channels; c++)
        {
            var ctx = new SynthContext(outFrames / (float)SampleRate, SampleRate, seed, c);
            var buf = new float[ctx.Length];
            Array.Copy(Channel(c), buf, Math.Min(Frames, buf.Length));
            var y = process(new Sig(ctx, buf)).Data;
            for (int f = 0; f < outFrames && f < y.Length; f++)
                d[f * Channels + c] = y[f];
        }
        return With(d);
    }

    public Sound Concat(Sound other, float gapSeconds = 0f)
    {
        var o = other.Channels == Channels ? other : Channels == 1 ? other.ToMono() : Stereo(other, other);
        int gap = (int)(gapSeconds * SampleRate) * Channels;
        var d = new float[Samples.Length + gap + o.Samples.Length];
        Array.Copy(Samples, d, Samples.Length);
        Array.Copy(o.Samples, 0, d, Samples.Length + gap, o.Samples.Length);
        return With(d);
    }

    public Sound ToMono()
    {
        if (Channels == 1)
            return this;
        var d = new float[Frames];
        for (int f = 0; f < Frames; f++)
            d[f] = 0.5f * (Samples[2 * f] + Samples[2 * f + 1]);
        return new Sound(d, SampleRate, 1);
    }

    /// <summary>One channel's samples, deinterleaved.</summary>
    public float[] Channel(int c)
    {
        if (Channels == 1)
            return Samples;
        var d = new float[Frames];
        for (int f = 0; f < Frames; f++)
            d[f] = Samples[f * Channels + c];
        return d;
    }

    /// <summary>One-line numeric summary — duration, peak, RMS, DC, centroid, dominant pitch. What
    /// you read instead of listening.</summary>
    public string Describe() => AudioAnalysis.Describe(this);

    // ── WAV ──────────────────────────────────────────────────────────────────

    /// <summary>Encode as a WAV file: 16-bit PCM (default) or 32-bit float.</summary>
    public byte[] ToWav(int bits = 16)
    {
        bool fl = bits == 32;
        int bytesPer = fl ? 4 : 2;
        int dataLen = Samples.Length * bytesPer;
        var b = new byte[44 + dataLen];
        void Str(int at, string s)
        {
            for (int i = 0; i < 4; i++)
                b[at + i] = (byte)s[i];
        }
        Str(0, "RIFF");
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(4), 36 + dataLen);
        Str(8, "WAVE");
        Str(12, "fmt ");
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(16), 16);
        BinaryPrimitives.WriteInt16LittleEndian(b.AsSpan(20), (short)(fl ? 3 : 1));
        BinaryPrimitives.WriteInt16LittleEndian(b.AsSpan(22), (short)Channels);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(24), SampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(28), SampleRate * Channels * bytesPer);
        BinaryPrimitives.WriteInt16LittleEndian(b.AsSpan(32), (short)(Channels * bytesPer));
        BinaryPrimitives.WriteInt16LittleEndian(b.AsSpan(34), (short)(bytesPer * 8));
        Str(36, "data");
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(40), dataLen);
        int p = 44;
        foreach (var v in Samples)
        {
            if (fl)
            {
                BinaryPrimitives.WriteSingleLittleEndian(b.AsSpan(p), v);
                p += 4;
            }
            else
            {
                BinaryPrimitives.WriteInt16LittleEndian(b.AsSpan(p), ToPcm16(v));
                p += 2;
            }
        }
        return b;
    }

    public void SaveWav(string path, int bits = 16)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        File.WriteAllBytes(path, ToWav(bits));
    }

    /// <summary>Float → 16-bit with the same 32768 scale the decoder divides by, so a round trip
    /// is within half a step.</summary>
    internal static short ToPcm16(float v)
        => (short)Math.Clamp((int)MathF.Round(v * 32768f), -32768, 32767);
}
