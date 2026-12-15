using System.Numerics;

namespace BdvEngine;

/// <summary>Biquad filter shapes (the RBJ "Audio EQ Cookbook" set — the same ones WebAudio's
/// BiquadFilterNode offers).</summary>
public enum FilterType
{
    LowPass, HighPass, BandPass, Notch, Peak, LowShelf, HighShelf, AllPass
}

/// <summary>Deterministic RNG for synthesis (SplitMix64). Seeded per render, so a recipe with the
/// same seed produces the same samples bit for bit on every machine.</summary>
public sealed class SynthRng
{
    private ulong _s;

    public SynthRng(int seed) => _s = 0x9E3779B97F4A7C15UL ^ (ulong)(uint)seed * 0xBF58476D1CE4E5B9UL;

    public ulong NextU64()
    {
        ulong z = (_s += 0x9E3779B97F4A7C15UL);
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }

    /// <summary>Uniform in [0, 1).</summary>
    public float Next() => (NextU64() >> 40) * (1f / (1 << 24));

    /// <summary>Uniform in [-1, 1).</summary>
    public float Bipolar() => Next() * 2f - 1f;

    public float Range(float lo, float hi) => lo + Next() * (hi - lo);

    internal SynthRng Clone() => new(0) { _s = _s };
}

/// <summary>
/// The DSP primitives behind <see cref="Sig"/>: biquads, FFT, convolution, reverb, plucked strings,
/// modal resonators and formants. Offline (whole-buffer) implementations — clarity over latency,
/// since everything here renders a clip once rather than running in an audio callback.
/// </summary>
public static class Dsp
{
    // ── biquad ───────────────────────────────────────────────────────────────

    internal struct Coeffs
    {
        public double B0, B1, B2, A1, A2;
    }

    internal static Coeffs Design(FilterType type, double freq, double q, double gainDb, double sr)
    {
        freq = Math.Clamp(freq, 1.0, sr * 0.49);
        if (q <= 0)
            q = type == FilterType.BandPass || type == FilterType.Notch || type == FilterType.Peak ? 1.0 : 0.7071;
        double w0 = 2 * Math.PI * freq / sr;
        double cw = Math.Cos(w0), sw = Math.Sin(w0);
        double alpha = sw / (2 * q);
        double A = Math.Pow(10, gainDb / 40);
        double b0, b1, b2, a0, a1, a2;
        switch (type)
        {
            case FilterType.LowPass:
                b0 = (1 - cw) / 2;
                b1 = 1 - cw;
                b2 = (1 - cw) / 2;
                a0 = 1 + alpha;
                a1 = -2 * cw;
                a2 = 1 - alpha;
                break;
            case FilterType.HighPass:
                b0 = (1 + cw) / 2;
                b1 = -(1 + cw);
                b2 = (1 + cw) / 2;
                a0 = 1 + alpha;
                a1 = -2 * cw;
                a2 = 1 - alpha;
                break;
            case FilterType.BandPass:   // constant 0 dB peak gain
                b0 = alpha;
                b1 = 0;
                b2 = -alpha;
                a0 = 1 + alpha;
                a1 = -2 * cw;
                a2 = 1 - alpha;
                break;
            case FilterType.Notch:
                b0 = 1;
                b1 = -2 * cw;
                b2 = 1;
                a0 = 1 + alpha;
                a1 = -2 * cw;
                a2 = 1 - alpha;
                break;
            case FilterType.AllPass:
                b0 = 1 - alpha;
                b1 = -2 * cw;
                b2 = 1 + alpha;
                a0 = 1 + alpha;
                a1 = -2 * cw;
                a2 = 1 - alpha;
                break;
            case FilterType.Peak:
                b0 = 1 + alpha * A;
                b1 = -2 * cw;
                b2 = 1 - alpha * A;
                a0 = 1 + alpha / A;
                a1 = -2 * cw;
                a2 = 1 - alpha / A;
                break;
            case FilterType.LowShelf:
                {
                    double sa = 2 * Math.Sqrt(A) * alpha;
                    b0 = A * ((A + 1) - (A - 1) * cw + sa);
                    b1 = 2 * A * ((A - 1) - (A + 1) * cw);
                    b2 = A * ((A + 1) - (A - 1) * cw - sa);
                    a0 = (A + 1) + (A - 1) * cw + sa;
                    a1 = -2 * ((A - 1) + (A + 1) * cw);
                    a2 = (A + 1) + (A - 1) * cw - sa;
                    break;
                }
            default: // HighShelf
                {
                    double sa = 2 * Math.Sqrt(A) * alpha;
                    b0 = A * ((A + 1) + (A - 1) * cw + sa);
                    b1 = -2 * A * ((A - 1) + (A + 1) * cw);
                    b2 = A * ((A + 1) + (A - 1) * cw - sa);
                    a0 = (A + 1) - (A - 1) * cw + sa;
                    a1 = 2 * ((A - 1) - (A + 1) * cw);
                    a2 = (A + 1) - (A - 1) * cw - sa;
                    break;
                }
        }
        return new Coeffs { B0 = b0 / a0, B1 = b1 / a0, B2 = b2 / a0, A1 = a1 / a0, A2 = a2 / a0 };
    }

    /// <summary>The analytic magnitude response of a biquad, linear gain at <paramref name="atHz"/>.
    /// What the measured response of <see cref="Sig.Filter"/> is checked against.</summary>
    public static float FilterGain(FilterType type, float cutoff, float q, float atHz,
                                   int sampleRate = 44100, float gainDb = 0f)
    {
        var c = Design(type, cutoff, q, gainDb, sampleRate);
        var z1 = Complex.FromPolarCoordinates(1, -2 * Math.PI * atHz / sampleRate);
        var z2 = z1 * z1;
        var h = (c.B0 + c.B1 * z1 + c.B2 * z2) / (1 + c.A1 * z1 + c.A2 * z2);
        return (float)h.Magnitude;
    }

    /// <summary>Run a biquad over <paramref name="x"/>. Parameters may vary per sample; the
    /// coefficients are then redesigned every few samples, which is what makes a filter sweep
    /// (the whoosh of a swung sword) possible.</summary>
    internal static float[] Biquad(float[] x, FilterType type, Param freq, Param q, Param gainDb, int sr)
    {
        var y = new float[x.Length];
        bool varying = !freq.IsConstant || !q.IsConstant || !gainDb.IsConstant;
        var c = Design(type, freq[0], q[0], gainDb[0], sr);
        double z1 = 0, z2 = 0;
        for (int n = 0; n < x.Length; n++)
        {
            if (varying && (n & 7) == 0 && n > 0)
                c = Design(type, freq[n], q[n], gainDb[n], sr);
            double xi = x[n];
            double yi = c.B0 * xi + z1;
            z1 = c.B1 * xi - c.A1 * yi + z2;
            z2 = c.B2 * xi - c.A2 * yi;
            y[n] = (float)yi;
        }
        return y;
    }

    // ── FFT and convolution ──────────────────────────────────────────────────

    /// <summary>In-place iterative radix-2 FFT. <paramref name="re"/>.Length must be a power of two.</summary>
    public static void Fft(double[] re, double[] im, bool inverse = false)
    {
        int n = re.Length;
        for (int i = 1, j = 0; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1)
                j ^= bit;
            j ^= bit;
            if (i < j)
            {
                (re[i], re[j]) = (re[j], re[i]);
                (im[i], im[j]) = (im[j], im[i]);
            }
        }
        for (int len = 2; len <= n; len <<= 1)
        {
            double ang = 2 * Math.PI / len * (inverse ? 1 : -1);
            double wr = Math.Cos(ang), wi = Math.Sin(ang);
            for (int i = 0; i < n; i += len)
            {
                double cr = 1, ci = 0;
                for (int k = 0; k < len / 2; k++)
                {
                    int a = i + k, b = a + len / 2;
                    double tr = re[b] * cr - im[b] * ci, ti = re[b] * ci + im[b] * cr;
                    re[b] = re[a] - tr;
                    im[b] = im[a] - ti;
                    re[a] += tr;
                    im[a] += ti;
                    double ncr = cr * wr - ci * wi;
                    ci = cr * wi + ci * wr;
                    cr = ncr;
                }
            }
        }
        if (inverse)
            for (int i = 0; i < n; i++)
            {
                re[i] /= n;
                im[i] /= n;
            }
    }

    public static int NextPow2(int n)
    {
        int p = 1;
        while (p < n)
            p <<= 1;
        return p;
    }

    /// <summary>Linear convolution via one big FFT (offline, so no partitioning needed). The output
    /// is <c>x.Length + h.Length - 1</c> long.</summary>
    public static float[] Convolve(float[] x, float[] h)
    {
        int len = x.Length + h.Length - 1;
        int n = NextPow2(len);
        var ar = new double[n];
        var ai = new double[n];
        var br = new double[n];
        var bi = new double[n];
        for (int i = 0; i < x.Length; i++)
            ar[i] = x[i];
        for (int i = 0; i < h.Length; i++)
            br[i] = h[i];
        Fft(ar, ai);
        Fft(br, bi);
        for (int i = 0; i < n; i++)
        {
            double r = ar[i] * br[i] - ai[i] * bi[i];
            double im = ar[i] * bi[i] + ai[i] * br[i];
            ar[i] = r;
            ai[i] = im;
        }
        Fft(ar, ai, inverse: true);
        var y = new float[len];
        for (int i = 0; i < len; i++)
            y[i] = (float)ar[i];
        return y;
    }

    // ── reverb ───────────────────────────────────────────────────────────────

    private static readonly int[] CombTuning = { 1116, 1188, 1277, 1356, 1422, 1491, 1557, 1617 };
    private static readonly int[] AllpassTuning = { 556, 441, 341, 225 };
    private const int StereoSpread = 23;

    /// <summary>
    /// Freeverb's topology (8 damped feedback combs into 4 allpasses, after Jezar's public-domain
    /// design) with one change: each comb's feedback is derived from <paramref name="decay"/>, the
    /// RT60 in seconds, rather than an abstract "room size". The input gain is normalised so a
    /// fully wet reverb of steady noise is about as loud as the dry noise, whatever the decay.
    /// Returns the WET signal only; the output may be longer than the input (pass a tail).
    /// </summary>
    internal static float[] Reverb(float[] x, int outLength, int sr, float decay, float damp,
                                   float predelay, float size, int spread)
    {
        var y = new float[outLength];
        decay = MathF.Max(decay, 0.05f);
        damp = Math.Clamp(damp, 0f, 0.95f);
        float scale = sr / 44100f * Math.Clamp(size, 0.2f, 3f);

        int nc = CombTuning.Length;
        var combs = new float[nc][];
        var cIdx = new int[nc];
        var cStore = new float[nc];
        var cFb = new float[nc];
        double norm = 0;
        for (int i = 0; i < nc; i++)
        {
            int len = Math.Max(8, (int)((CombTuning[i] + spread) * scale));
            combs[i] = new float[len];
            cFb[i] = MathF.Min(0.985f, MathF.Pow(10f, -3f * len / (decay * sr)));
            norm += 1.0 / (1.0 - cFb[i] * cFb[i]);
        }
        float inGain = (float)(1.0 / Math.Sqrt(norm));

        var aps = new float[AllpassTuning.Length][];
        var aIdx = new int[AllpassTuning.Length];
        for (int i = 0; i < aps.Length; i++)
            aps[i] = new float[Math.Max(4, (int)((AllpassTuning[i] + spread) * scale))];

        int pre = Math.Max(0, (int)(predelay * sr));
        for (int n = 0; n < outLength; n++)
        {
            int src = n - pre;
            float input = src >= 0 && src < x.Length ? x[src] * inGain : 0f;
            float acc = 0f;
            for (int i = 0; i < nc; i++)
            {
                var buf = combs[i];
                float o = buf[cIdx[i]];
                cStore[i] = o * (1f - damp) + cStore[i] * damp;
                buf[cIdx[i]] = input + cStore[i] * cFb[i];
                if (++cIdx[i] >= buf.Length)
                    cIdx[i] = 0;
                acc += o;
            }
            for (int i = 0; i < aps.Length; i++)
            {
                var buf = aps[i];
                float b = buf[aIdx[i]];
                float o = -acc + b;
                buf[aIdx[i]] = acc + b * 0.5f;
                if (++aIdx[i] >= buf.Length)
                    aIdx[i] = 0;
                acc = o;
            }
            y[n] = acc;
        }
        return y;
    }

    /// <summary>Synthetic room impulse response: a few sparse early reflections, then exponentially
    /// decaying noise that also darkens as it decays (high frequencies die first in real rooms).</summary>
    internal static float[] ImpulseResponse(int sr, float decay, float damp, float predelay, SynthRng rng)
    {
        int len = Math.Max(16, (int)((decay * 1.1f + predelay) * sr));
        var ir = new float[len];
        int pre = (int)(predelay * sr);
        for (int k = 0; k < 8; k++)
        {
            int at = pre + (int)(rng.Range(0.002f, 0.04f) * sr);
            if (at < len)
                ir[at] += rng.Bipolar() * 0.6f * MathF.Exp(-6.9f * (at - pre) / (decay * sr));
        }
        float lp = 0f;
        for (int n = pre; n < len; n++)
        {
            float t = (n - pre) / (float)sr;
            float env = MathF.Exp(-6.9f * t / decay);
            // One-pole lowpass whose cutoff falls over the tail.
            float a = Math.Clamp(1f - damp * (0.2f + t / decay), 0.02f, 1f);
            lp += a * (rng.Bipolar() - lp);
            ir[n] += lp * env * 0.35f;
        }
        return ir;
    }

    // ── plucked string (Karplus–Strong, extended) ────────────────────────────

    /// <summary>
    /// Karplus–Strong with the Jaffe–Smith extensions that make it playable: a decay time in
    /// seconds instead of "whatever the averaging filter does", an allpass for exact tuning (plain
    /// KS can only hit integer delay lengths, so high notes go audibly flat), a brightness control,
    /// and a pick-position comb on the excitation.
    /// </summary>
    internal static float[] Pluck(int length, int sr, float freq, float decay, float brightness,
                                  float pick, SynthRng rng)
    {
        var y = new float[length];
        freq = Math.Clamp(freq, 20f, sr * 0.3f);
        brightness = Math.Clamp(brightness, 0f, 1f);
        double period = sr / (double)freq;

        // Loop lowpass y = (1-S) x[n] + S x[n-1]: S=0.5 is classic KS, smaller is brighter.
        double S = 0.5 - 0.45 * brightness;
        double frac = period - S;
        int L = Math.Max(2, (int)Math.Floor(frac - 0.1));
        double delta = frac - L;                       // in [0.1, 1.1): allpass's comfortable range
        double C = (1 - delta) / (1 + delta);

        // Per-period loss for the requested T60, compensating the loop filter's own loss at f0.
        double w = 2 * Math.PI * freq / sr;
        double filterGain = Math.Sqrt((1 - S) * (1 - S) + S * S + 2 * S * (1 - S) * Math.Cos(w));
        double g = Math.Pow(10, -3.0 / (Math.Max(decay, 0.02) * freq)) / Math.Max(filterGain, 1e-6);
        g = Math.Min(g, 0.99999);

        // Excitation: one period of noise, softened for darker plucks, combed for pick position.
        var line = new double[L];
        double lp = 0;
        double soft = 0.04 + 0.96 * brightness * brightness;
        var exc = new double[L];
        for (int i = 0; i < L; i++)
        {
            lp += soft * (rng.Bipolar() - lp);
            exc[i] = lp;
        }
        int pd = Math.Clamp((int)(pick * L), 0, L - 1);
        double mean = 0;
        for (int i = 0; i < L; i++)
        {
            line[i] = exc[i] - (pd > 0 && i >= pd ? exc[i - pd] : 0);
            mean += line[i];
        }
        mean /= L;
        for (int i = 0; i < L; i++)
            line[i] -= mean;   // no DC thump

        int idx = 0;
        double prev = 0, apX = 0, apY = 0;
        for (int n = 0; n < length; n++)
        {
            double x = line[idx];
            double f = (1 - S) * x + S * prev;
            prev = x;
            double ap = C * f + apX - C * apY;          // fractional-delay allpass
            apX = f;
            apY = ap;
            line[idx] = ap * g;
            if (++idx >= L)
                idx = 0;
            y[n] = (float)x;
        }
        return y;
    }

    // ── modal resonators ─────────────────────────────────────────────────────

    /// <summary>A bank of two-pole resonators — each one a decaying sinusoid when struck. Struck
    /// objects (bells, bars, plates, wood) are well described by a handful of such modes at
    /// inharmonic ratios, which is why this is the go-to model for impacts.</summary>
    internal static float[] Modal(float[] excite, int sr, float baseFreq, ModeSet modes, float decay,
                                  float detune, SynthRng rng)
    {
        var y = new float[excite.Length];
        for (int m = 0; m < modes.Ratios.Length; m++)
        {
            float f = baseFreq * modes.Ratios[m] * (1f + detune * rng.Bipolar());
            if (f <= 0 || f >= sr * 0.45f)
                continue;
            float t60 = MathF.Max(decay * modes.Decays[m], 0.005f);
            double r = Math.Pow(10, -3.0 / (t60 * sr));
            double th = 2 * Math.PI * f / sr;
            double a1 = 2 * r * Math.Cos(th), a2 = -r * r;
            double gain = modes.Gains[m] * Math.Sin(th);
            double y1 = 0, y2 = 0;
            for (int n = 0; n < excite.Length; n++)
            {
                double v = a1 * y1 + a2 * y2 + gain * excite[n];
                y2 = y1;
                y1 = v;
                y[n] += (float)v;
            }
        }
        return y;
    }

    // ── formants ─────────────────────────────────────────────────────────────

    /// <summary>Parallel band-pass bank at a vowel's formants, morphing between two vowels.</summary>
    internal static float[] Formant(float[] x, int sr, Vowel a, Vowel b, Param morph)
    {
        var y = new float[x.Length];
        int nf = Math.Min(a.Freqs.Length, b.Freqs.Length);
        for (int k = 0; k < nf; k++)
        {
            var c = default(Coeffs);
            double z1 = 0, z2 = 0;
            double amp = 1;
            for (int n = 0; n < x.Length; n++)
            {
                if ((n & 7) == 0)
                {
                    float m = Math.Clamp(morph[n], 0f, 1f);
                    float f = a.Freqs[k] + (b.Freqs[k] - a.Freqs[k]) * m;
                    float bw = a.Bandwidths[k] + (b.Bandwidths[k] - a.Bandwidths[k]) * m;
                    float db = a.GainsDb[k] + (b.GainsDb[k] - a.GainsDb[k]) * m;
                    c = Design(FilterType.BandPass, f, f / MathF.Max(bw, 10f), 0, sr);
                    amp = Math.Pow(10, db / 20.0);
                }
                double xi = x[n];
                double yi = c.B0 * xi + z1;
                z1 = c.B1 * xi - c.A1 * yi + z2;
                z2 = c.B2 * xi - c.A2 * yi;
                y[n] += (float)(yi * amp);
            }
        }
        return y;
    }

    // ── oscillators ──────────────────────────────────────────────────────────

    /// <summary>PolyBLEP residual: subtracting this at each discontinuity removes most of the
    /// aliasing a naive sawtooth or square produces, for the cost of two branches.</summary>
    internal static double PolyBlep(double t, double dt)
    {
        if (dt <= 0)
            return 0;
        if (t < dt)
        {
            t /= dt;
            return t + t - t * t - 1;
        }
        if (t > 1 - dt)
        {
            t = (t - 1) / dt;
            return t * t + t + t + 1;
        }
        return 0;
    }
}

/// <summary>Mode frequencies (as ratios of the struck note), relative decay times and gains for
/// <see cref="SynthContext.Modal"/>. Use the presets or make your own.</summary>
public sealed class ModeSet
{
    public readonly float[] Ratios, Decays, Gains;

    public ModeSet(float[] ratios, float[] decays, float[] gains)
    {
        if (ratios.Length != decays.Length || ratios.Length != gains.Length)
            throw new ArgumentException("ModeSet: ratios, decays and gains must be the same length");
        Ratios = ratios;
        Decays = decays;
        Gains = gains;
    }
}

/// <summary>Measured / classic mode sets for struck objects.</summary>
public static class Modes
{
    /// <summary>Risset's additive bell: the hum, prime, tierce, quint and nominal partials with
    /// two slightly detuned pairs that make it beat.</summary>
    public static readonly ModeSet Bell = new(
        new[] { 0.56f, 0.5627f, 0.92f, 0.9277f, 1.19f, 1.7f, 2f, 2.74f, 3f, 3.76f, 4.07f },
        new[] { 1f, 0.9f, 0.65f, 0.55f, 0.325f, 0.35f, 0.25f, 0.2f, 0.15f, 0.1f, 0.075f },
        new[] { 1f, 0.67f, 1f, 1.8f, 2.67f, 1.67f, 1.46f, 1.33f, 1.33f, 1f, 1.33f });

    /// <summary>Circular plate modes: dense and inharmonic — a sword striking armour, a shield,
    /// a pan, a metal door.</summary>
    public static readonly ModeSet Plate = new(
        new[] { 1f, 1.594f, 2.136f, 2.296f, 2.653f, 2.918f, 3.156f, 3.501f, 3.6f, 4.06f },
        new[] { 1f, 0.8f, 0.7f, 0.65f, 0.55f, 0.5f, 0.45f, 0.4f, 0.38f, 0.3f },
        new[] { 1f, 0.8f, 0.7f, 0.6f, 0.65f, 0.5f, 0.45f, 0.4f, 0.35f, 0.3f });

    /// <summary>Free-free bar (xylophone blank, anvil, chain link): sparse, very inharmonic.</summary>
    public static readonly ModeSet Bar = new(
        new[] { 1f, 2.756f, 5.404f, 8.933f, 13.344f },
        new[] { 1f, 0.6f, 0.4f, 0.25f, 0.15f },
        new[] { 1f, 0.6f, 0.4f, 0.25f, 0.15f });

    /// <summary>Wood: the bar's ratios with high modes dying very fast — a knock, not a ring.</summary>
    public static readonly ModeSet Wood = new(
        new[] { 1f, 2.572f, 4.644f, 6.984f },
        new[] { 1f, 0.35f, 0.16f, 0.08f },
        new[] { 1f, 0.5f, 0.3f, 0.15f });

    /// <summary>Wine glass / crystal: few modes, long and pure.</summary>
    public static readonly ModeSet Glass = new(
        new[] { 1f, 2.32f, 4.25f, 6.63f, 9.38f },
        new[] { 1f, 0.7f, 0.5f, 0.35f, 0.25f },
        new[] { 1f, 0.4f, 0.2f, 0.12f, 0.06f });
}

/// <summary>A vowel as formant frequencies, bandwidths and gains (adult male averages, five
/// formants). <see cref="Scale"/> shifts every formant — above 1 for a smaller throat (goblin,
/// child), below 1 for a bigger one (ogre).</summary>
public sealed class Vowel
{
    public readonly float[] Freqs, Bandwidths, GainsDb;
    public readonly string Name;

    public Vowel(string name, float[] freqs, float[] bandwidths, float[] gainsDb)
    {
        Name = name;
        Freqs = freqs;
        Bandwidths = bandwidths;
        GainsDb = gainsDb;
    }

    public Vowel Scale(float factor)
        => new(Name, Freqs.Select(f => f * factor).ToArray(), Bandwidths.Select(b => b * factor).ToArray(), GainsDb);

    public static readonly Vowel A = new("a", new[] { 800f, 1150f, 2900f, 3900f, 4950f }, new[] { 80f, 90f, 120f, 130f, 140f }, new[] { 0f, -6f, -32f, -20f, -50f });
    public static readonly Vowel E = new("e", new[] { 400f, 1600f, 2700f, 3300f, 4950f }, new[] { 60f, 80f, 120f, 150f, 200f }, new[] { 0f, -24f, -30f, -35f, -60f });
    public static readonly Vowel I = new("i", new[] { 290f, 1870f, 2800f, 3250f, 3540f }, new[] { 40f, 90f, 100f, 120f, 120f }, new[] { 0f, -15f, -18f, -20f, -30f });
    public static readonly Vowel O = new("o", new[] { 400f, 800f, 2600f, 2800f, 3000f }, new[] { 40f, 80f, 100f, 120f, 120f }, new[] { 0f, -10f, -12f, -12f, -26f });
    public static readonly Vowel U = new("u", new[] { 350f, 600f, 2700f, 2900f, 3300f }, new[] { 40f, 80f, 100f, 120f, 120f }, new[] { 0f, -20f, -17f, -14f, -26f });

    public static readonly Vowel[] All = { A, E, I, O, U };
}
