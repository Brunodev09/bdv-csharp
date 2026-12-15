using System.Numerics;

namespace BdvEngine;

/// <summary>The eight WebAudio <c>BiquadFilterNode</c> types.</summary>
public enum AudioFilterType
{
    LowPass, HighPass, BandPass, LowShelf, HighShelf, Peaking, Notch, AllPass
}

/// <summary>
/// A per-source filter, with WebAudio <c>BiquadFilterNode</c> semantics: same types, same parameter
/// meanings (for low/high-pass <see cref="Q"/> is the resonance in dB, default 1 — exactly WebAudio's
/// convention), same coefficient formulas (Chrome's <c>Biquad::Set*Params</c>). Chain stages with
/// <see cref="Then"/> (WebAudio <c>a.connect(b)</c>).
///
/// <code>
/// var h = AudioManager.Play("drone", new() { Loop = true, Filter = AudioFilter.LowPass(800) });
/// h.SetFilter(AudioFilter.LowPass(4000), glideSeconds: 0.5f);      // open it up
/// AudioFilter.HighPass(120).Then(AudioFilter.LowPass(3000, q: 6));   // band-limited, resonant top
/// </code>
///
/// <para>Immutable: change a playing sound's filter by passing a new one to
/// <see cref="AudioHandle.SetFilter"/>. <see cref="ResponseDb"/> is WebAudio's
/// <c>getFrequencyResponse</c> — what the exact backend plays.</para>
/// </summary>
public sealed record AudioFilter
{
    public AudioFilterType Type { get; init; } = AudioFilterType.LowPass;
    /// <summary>Hz (WebAudio default 350).</summary>
    public float Frequency { get; init; } = 350f;
    /// <summary>Low/high-pass: resonance in dB (WebAudio convention; 1 = default, ~-3 dB at the
    /// cutoff like a Butterworth). Band-pass, notch, peaking, all-pass: the usual linear Q.
    /// Shelves ignore it (slope 1, like WebAudio).</summary>
    public float Q { get; init; } = 1f;
    /// <summary>dB, for the shelves and peaking.</summary>
    public float Gain
    {
        get; init;
    }
    /// <summary>Cents (WebAudio <c>detune</c>): frequency × 2^(detune/1200).</summary>
    public float Detune
    {
        get; init;
    }
    /// <summary>The next stage in series, or null.</summary>
    public AudioFilter? Next
    {
        get; init;
    }

    public static AudioFilter LowPass(float frequency, float q = 1f) => new() { Type = AudioFilterType.LowPass, Frequency = frequency, Q = q };
    public static AudioFilter HighPass(float frequency, float q = 1f) => new() { Type = AudioFilterType.HighPass, Frequency = frequency, Q = q };
    public static AudioFilter BandPass(float frequency, float q = 1f) => new() { Type = AudioFilterType.BandPass, Frequency = frequency, Q = q };
    public static AudioFilter Notch(float frequency, float q = 1f) => new() { Type = AudioFilterType.Notch, Frequency = frequency, Q = q };
    public static AudioFilter AllPass(float frequency, float q = 1f) => new() { Type = AudioFilterType.AllPass, Frequency = frequency, Q = q };
    public static AudioFilter Peaking(float frequency, float gainDb, float q = 1f) => new() { Type = AudioFilterType.Peaking, Frequency = frequency, Q = q, Gain = gainDb };
    public static AudioFilter LowShelf(float frequency, float gainDb) => new() { Type = AudioFilterType.LowShelf, Frequency = frequency, Gain = gainDb };
    public static AudioFilter HighShelf(float frequency, float gainDb) => new() { Type = AudioFilterType.HighShelf, Frequency = frequency, Gain = gainDb };

    /// <summary>This chain followed by <paramref name="next"/> (appended at the end).</summary>
    public AudioFilter Then(AudioFilter next) => this with { Next = Next == null ? next : Next.Then(next) };

    /// <summary>Number of biquad stages in the chain.</summary>
    public int Stages => 1 + (Next?.Stages ?? 0);

    /// <summary>|H| of the whole chain at <paramref name="hz"/>, linear — WebAudio
    /// <c>getFrequencyResponse</c> at a context running at <paramref name="sampleRate"/>.</summary>
    public float Magnitude(float hz, float sampleRate = 48000f)
    {
        double m = 1;
        for (var f = this; f != null; f = f.Next)
            m *= Biquad.Magnitude(Biquad.Coefficients(f, sampleRate, 1f), hz, sampleRate);
        return (float)m;
    }

    /// <summary><see cref="Magnitude"/> in dB.</summary>
    public float ResponseDb(float hz, float sampleRate = 48000f)
        => 20f * MathF.Log10(MathF.Max(Magnitude(hz, sampleRate), 1e-12f));

    /// <summary>The response the EFX fallback plays for this chain (dB) — two fixed OpenAL Soft
    /// shelves fitted to <see cref="ResponseDb"/>. Compare the two to see what the fallback costs.</summary>
    public float FallbackResponseDb(float hz, float sampleRate = 48000f)
    {
        var shelf = FallbackShelf(sampleRate);
        return (float)EfxFit.ModelDb(shelf, hz, sampleRate);
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<AudioFilter, Tuple<float, EfxFit.Shelf>> _fits = new();

    internal EfxFit.Shelf FallbackShelf(float sampleRate)
    {
        if (_fits.TryGetValue(this, out var t) && t.Item1 == sampleRate)
            return t.Item2;
        var shelf = EfxFit.Fit(this, sampleRate);
        _fits.AddOrUpdate(this, Tuple.Create(sampleRate, shelf));
        return shelf;
    }

    /// <summary>True if the EFX approximation can represent the chain at all (low/high/band-pass
    /// stages). Shelves, peaking, notch and all-pass need the exact backend.</summary>
    internal bool EfxRepresentable
    {
        get
        {
            for (var f = this; f != null; f = f.Next)
                if (f.Type is not (AudioFilterType.LowPass or AudioFilterType.HighPass or AudioFilterType.BandPass))
                    return false;
            return true;
        }
    }

    /// <summary>Interpolate towards <paramref name="to"/> (glides): frequency exponentially, Q and
    /// gain linearly, stage by stage. Chains of different shape snap at the end.</summary>
    internal static AudioFilter Lerp(AudioFilter from, AudioFilter to, float t)
    {
        if (t >= 1f || from.Stages != to.Stages)
            return t >= 1f ? to : from;
        return Blend(from, to, t);

        static AudioFilter Blend(AudioFilter a, AudioFilter b, float t) => new()
        {
            Type = b.Type,
            Frequency = MathF.Exp(MathF.Log(MathF.Max(a.Frequency, 1f)) + (MathF.Log(MathF.Max(b.Frequency, 1f)) - MathF.Log(MathF.Max(a.Frequency, 1f))) * t),
            Q = a.Q + (b.Q - a.Q) * t,
            Gain = a.Gain + (b.Gain - a.Gain) * t,
            Detune = a.Detune + (b.Detune - a.Detune) * t,
            Next = a.Next != null && b.Next != null ? Blend(a.Next, b.Next, t) : b.Next,
        };
    }
}

/// <summary>
/// Chrome's biquad (third_party/blink/renderer/platform/audio/biquad.cc): coefficient formulas for
/// every WebAudio type, normalised by a0, and the direct-form-I step with double state and a float
/// output, as Chrome runs it.
/// </summary>
internal static class Biquad
{
    /// <summary>b0, b1, b2, a1, a2 (a0 = 1).</summary>
    internal readonly record struct Coefs(double B0, double B1, double B2, double A1, double A2)
    {
        public static readonly Coefs Identity = new(1, 0, 0, 0, 0);
        public static readonly Coefs Zero = new(0, 0, 0, 0, 0);
    }

    /// <summary>Coefficients for one stage at <paramref name="sampleRate"/>. <paramref name="freqScale"/>
    /// multiplies the frequency (the exact backend filters in the clip's time base, so a sound played
    /// at pitch r is filtered at f / r there and lands on f at the output).</summary>
    public static Coefs Coefficients(AudioFilter f, double sampleRate, double freqScale)
    {
        double nyquist = sampleRate * 0.5;
        double hz = Math.Clamp((double)f.Frequency, 0, nyquist);
        double norm = hz / nyquist;
        if (f.Detune != 0)
            norm *= Math.Pow(2, f.Detune / 1200.0);
        norm *= freqScale;
        double q = f.Q, g = f.Gain;
        return f.Type switch
        {
            AudioFilterType.LowPass => Lowpass(norm, q),
            AudioFilterType.HighPass => Highpass(norm, q),
            AudioFilterType.BandPass => Bandpass(norm, q),
            AudioFilterType.LowShelf => LowShelf(norm, g),
            AudioFilterType.HighShelf => HighShelf(norm, g),
            AudioFilterType.Peaking => Peaking(norm, q, g),
            AudioFilterType.Notch => Notch(norm, q),
            AudioFilterType.AllPass => Allpass(norm, q),
            _ => Coefs.Identity,
        };
    }

    private static Coefs Norm(double b0, double b1, double b2, double a0, double a1, double a2)
    {
        double s = 1.0 / a0;
        return new Coefs(b0 * s, b1 * s, b2 * s, a1 * s, a2 * s);
    }

    private static Coefs Lowpass(double cutoff, double resonanceDb)
    {
        cutoff = Math.Clamp(cutoff, 0, 1);
        if (cutoff == 1)
            return Coefs.Identity;
        if (cutoff <= 0)
            return Coefs.Zero;
        double res = Math.Pow(10, resonanceDb / 20);
        double theta = Math.PI * cutoff, alpha = Math.Sin(theta) / (2 * res), cosw = Math.Cos(theta);
        double beta = (1 - cosw) / 2;
        return Norm(beta, 2 * beta, beta, 1 + alpha, -2 * cosw, 1 - alpha);
    }

    private static Coefs Highpass(double cutoff, double resonanceDb)
    {
        cutoff = Math.Clamp(cutoff, 0, 1);
        if (cutoff == 1)
            return Coefs.Zero;
        if (cutoff <= 0)
            return Coefs.Identity;
        double res = Math.Pow(10, resonanceDb / 20);
        double theta = Math.PI * cutoff, alpha = Math.Sin(theta) / (2 * res), cosw = Math.Cos(theta);
        double beta = (1 + cosw) / 2;
        return Norm(beta, -2 * beta, beta, 1 + alpha, -2 * cosw, 1 - alpha);
    }

    private static Coefs LowShelf(double freq, double dbGain)
    {
        freq = Math.Clamp(freq, 0, 1);
        double a = Math.Pow(10, dbGain / 40);
        if (freq == 1)
            return new Coefs(a * a, 0, 0, 0, 0);
        if (freq <= 0)
            return Coefs.Identity;
        double w0 = Math.PI * freq, alpha = 0.5 * Math.Sin(w0) * Math.Sqrt((a + 1 / a) * (1 / 1.0 - 1) + 2);
        double k = Math.Cos(w0), k2 = 2 * Math.Sqrt(a) * alpha, ap = a + 1, am = a - 1;
        return Norm(a * (ap - am * k + k2), 2 * a * (am - ap * k), a * (ap - am * k - k2),
                    ap + am * k + k2, -2 * (am + ap * k), ap + am * k - k2);
    }

    private static Coefs HighShelf(double freq, double dbGain)
    {
        freq = Math.Clamp(freq, 0, 1);
        double a = Math.Pow(10, dbGain / 40);
        if (freq == 1)
            return Coefs.Identity;
        if (freq <= 0)
            return new Coefs(a * a, 0, 0, 0, 0);
        double w0 = Math.PI * freq, alpha = 0.5 * Math.Sin(w0) * Math.Sqrt((a + 1 / a) * (1 / 1.0 - 1) + 2);
        double k = Math.Cos(w0), k2 = 2 * Math.Sqrt(a) * alpha, ap = a + 1, am = a - 1;
        return Norm(a * (ap + am * k + k2), -2 * a * (am + ap * k), a * (ap + am * k - k2),
                    ap - am * k + k2, 2 * (am - ap * k), ap - am * k - k2);
    }

    private static Coefs Peaking(double freq, double q, double dbGain)
    {
        freq = Math.Clamp(freq, 0, 1);
        q = Math.Max(0, q);
        double a = Math.Pow(10, dbGain / 40);
        if (!(freq > 0 && freq < 1))
            return Coefs.Identity;
        if (q <= 0)
            return new Coefs(a * a, 0, 0, 0, 0);
        double w0 = Math.PI * freq, alpha = Math.Sin(w0) / (2 * q), k = Math.Cos(w0);
        return Norm(1 + alpha * a, -2 * k, 1 - alpha * a, 1 + alpha / a, -2 * k, 1 - alpha / a);
    }

    private static Coefs Allpass(double freq, double q)
    {
        freq = Math.Clamp(freq, 0, 1);
        q = Math.Max(0, q);
        if (!(freq > 0 && freq < 1))
            return Coefs.Identity;
        if (q <= 0)
            return new Coefs(-1, 0, 0, 0, 0);
        double w0 = Math.PI * freq, alpha = Math.Sin(w0) / (2 * q), k = Math.Cos(w0);
        return Norm(1 - alpha, -2 * k, 1 + alpha, 1 + alpha, -2 * k, 1 - alpha);
    }

    private static Coefs Notch(double freq, double q)
    {
        freq = Math.Clamp(freq, 0, 1);
        q = Math.Max(0, q);
        if (!(freq > 0 && freq < 1))
            return Coefs.Identity;
        if (q <= 0)
            return Coefs.Zero;
        double w0 = Math.PI * freq, alpha = Math.Sin(w0) / (2 * q), k = Math.Cos(w0);
        return Norm(1, -2 * k, 1, 1 + alpha, -2 * k, 1 - alpha);
    }

    private static Coefs Bandpass(double freq, double q)
    {
        freq = Math.Max(0, freq);
        q = Math.Max(0, q);
        if (!(freq > 0 && freq < 1))
            return Coefs.Zero;
        if (q <= 0)
            return Coefs.Identity;
        double w0 = Math.PI * freq, alpha = Math.Sin(w0) / (2 * q), k = Math.Cos(w0);
        return Norm(alpha, 0, -alpha, 1 + alpha, -2 * k, 1 - alpha);
    }

    /// <summary>|H(e^jw)| at <paramref name="hz"/>.</summary>
    public static double Magnitude(in Coefs c, double hz, double sampleRate)
    {
        double w = 2 * Math.PI * hz / sampleRate;
        var z1 = new Complex(Math.Cos(w), -Math.Sin(w));
        var z2 = z1 * z1;
        return ((c.B0 + c.B1 * z1 + c.B2 * z2) / (1 + c.A1 * z1 + c.A2 * z2)).Magnitude;
    }
}

/// <summary>
/// The EFX approximation of a filter chain, for when the exact (software) backend can't run: OpenAL
/// Soft's direct filter is not a cutoff filter but a pair of fixed shelves — AL_LOWPASS is an RBJ
/// high shelf at 5 kHz (A = GAINHF, slope 1), AL_HIGHPASS a low shelf at 250 Hz (A = GAINLF),
/// AL_BANDPASS both (measured on the loopback device: the model below matches it to 0.01 dB). The
/// fit picks GAINHF / GAINLF / GAIN minimising the dB error to the WebAudio response over 20 Hz–20 kHz.
/// </summary>
internal static class EfxFit
{
    internal readonly record struct Shelf(float Gain, float GainLF, float GainHF)
    {
        public static readonly Shelf None = new(1f, 1f, 1f);
        public bool IsNone => Gain == 1f && GainLF == 1f && GainHF == 1f;
    }

    private static readonly double[] Grid = BuildGrid();

    private static double[] BuildGrid()
    {
        var g = new double[31];
        for (int i = 0; i < g.Length; i++)
            g[i] = 20 * Math.Pow(1000, i / (double)(g.Length - 1));
        return g;
    }

    /// <summary>OpenAL Soft's shelf (alu.cpp: setParamsFromSlope(HighShelf/LowShelf, ref/rate, gain, 1)).</summary>
    public static double ShelfMagnitude(double hz, double refHz, double gain, double sampleRate, bool high)
    {
        gain = Math.Max(gain, 0.001);
        double w0 = 2 * Math.PI * refHz / sampleRate, c = Math.Cos(w0), sn = Math.Sin(w0);
        double alpha = sn / 2 * Math.Sqrt((gain + 1 / gain) * (1 / 1.0 - 1) + 2);
        double sga2 = 2 * Math.Sqrt(gain) * alpha;
        double b0, b1, b2, a0, a1, a2;
        if (high)
        {
            b0 = gain * ((gain + 1) + (gain - 1) * c + sga2);
            b1 = -2 * gain * ((gain - 1) + (gain + 1) * c);
            b2 = gain * ((gain + 1) + (gain - 1) * c - sga2);
            a0 = (gain + 1) - (gain - 1) * c + sga2;
            a1 = 2 * ((gain - 1) - (gain + 1) * c);
            a2 = (gain + 1) - (gain - 1) * c - sga2;
        }
        else
        {
            b0 = gain * ((gain + 1) - (gain - 1) * c + sga2);
            b1 = 2 * gain * ((gain - 1) - (gain + 1) * c);
            b2 = gain * ((gain + 1) - (gain - 1) * c - sga2);
            a0 = (gain + 1) + (gain - 1) * c + sga2;
            a1 = -2 * ((gain - 1) + (gain + 1) * c);
            a2 = (gain + 1) + (gain - 1) * c - sga2;
        }
        double w = 2 * Math.PI * hz / sampleRate;
        var z1 = new Complex(Math.Cos(w), -Math.Sin(w));
        var z2 = z1 * z1;
        return ((b0 + b1 * z1 + b2 * z2) / (a0 + a1 * z1 + a2 * z2)).Magnitude;
    }

    /// <summary>The EFX filter's magnitude (dB) for a fitted shelf.</summary>
    public static double ModelDb(in Shelf s, double hz, double sampleRate)
        => 20 * Math.Log10(Math.Max(1e-12, s.Gain * ShelfMagnitude(hz, 5000, s.GainHF, sampleRate, true)
                                                  * ShelfMagnitude(hz, 250, s.GainLF, sampleRate, false)));

    public static Shelf Fit(AudioFilter? chain, double sampleRate)
    {
        if (chain == null || !chain.EfxRepresentable)
            return Shelf.None;
        int n = Grid.Length;
        var target = new double[n];
        bool hasLow = false, hasHigh = false;
        for (var f = chain; f != null; f = f.Next)
        {
            if (f.Type is AudioFilterType.LowPass or AudioFilterType.BandPass)
                hasHigh = true;
            if (f.Type is AudioFilterType.HighPass or AudioFilterType.BandPass)
                hasLow = true;
        }
        for (int i = 0; i < n; i++)
            target[i] = Math.Max(-60, Math.Min(0, 20 * Math.Log10(Math.Max(1e-12, chain.Magnitude((float)Grid[i], (float)sampleRate)))));

        double lhf = 0, llf = 0, lg = 0;   // log10 of GainHF, GainLF, Gain
        double Err(double hf, double lf, double g)
        {
            double e = 0;
            var s = new Shelf((float)Math.Pow(10, g), (float)Math.Pow(10, lf), (float)Math.Pow(10, hf));
            for (int i = 0; i < n; i++)
            {
                double d = Math.Max(-60, ModelDb(s, Grid[i], sampleRate)) - target[i];
                e += d * d;
            }
            return e;
        }
        static double Golden(Func<double, double> f, double lo, double hi)
        {
            const double r = 0.6180339887498949;
            double a = lo, b = hi, c = b - r * (b - a), d = a + r * (b - a), fc = f(c), fd = f(d);
            for (int i = 0; i < 28; i++)
            {
                if (fc < fd)
                {
                    b = d;
                    d = c;
                    fd = fc;
                    c = b - r * (b - a);
                    fc = f(c);
                }
                else
                {
                    a = c;
                    c = d;
                    fc = fd;
                    d = a + r * (b - a);
                    fd = f(d);
                }
            }
            return (a + b) / 2;
        }
        for (int round = 0; round < 3; round++)
        {
            if (hasHigh)
                lhf = Golden(x => Err(x, llf, lg), -3, 0);
            if (hasLow)
                llf = Golden(x => Err(lhf, x, lg), -3, 0);
            lg = Golden(x => Err(lhf, llf, x), -3, 0);
        }
        return new Shelf((float)Math.Pow(10, lg), (float)Math.Pow(10, llf), (float)Math.Pow(10, lhf));
    }

    /// <summary>Worst |dB| error of the fitted shelf against the WebAudio response, over the bins where
    /// the target is above <paramref name="floorDb"/> — how good the fallback is for this chain.</summary>
    public static double WorstErrorDb(AudioFilter chain, in Shelf s, double sampleRate, double floorDb = -40)
    {
        double worst = 0;
        foreach (var hz in Grid)
        {
            double t = 20 * Math.Log10(Math.Max(1e-12, chain.Magnitude((float)hz, (float)sampleRate)));
            if (t < floorDb)
                continue;
            worst = Math.Max(worst, Math.Abs(ModelDb(s, hz, sampleRate) - t));
        }
        return worst;
    }
}
