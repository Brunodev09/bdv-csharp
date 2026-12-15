namespace BdvEngine;

/// <summary>
/// A number OR a signal. Every frequency, gain, Q and time a synth block takes is a Param, so a
/// constant and a modulation source are interchangeable: <c>s.Sine(220)</c> and
/// <c>s.Sine(220 + s.Sine(5) * 8)</c> (vibrato) are the same call. This is WebAudio's AudioParam
/// idea without the scheduling API.
/// </summary>
public readonly struct Param
{
    private readonly float _c;
    private readonly float[]? _b;

    public Param(float constant)
    {
        _c = constant;
        _b = null;
    }
    public Param(float[] buffer)
    {
        _c = buffer.Length > 0 ? buffer[0] : 0f;
        _b = buffer;
    }

    public static implicit operator Param(float v) => new(v);
    public static implicit operator Param(Sig s) => new(s.Data);

    public bool IsConstant => _b == null;

    /// <summary>Value at sample <paramref name="i"/>; a constant is the same everywhere.</summary>
    public float this[int i] => _b == null ? _c : _b[i < _b.Length ? i : _b.Length - 1];
}

/// <summary>
/// A mono signal: one buffer the length of the render, plus the operations that make recipes read
/// like a patch. Every operation returns a NEW signal, so a Sig can be reused in several places of
/// one recipe. Combine with <c>+ - *</c>; shape with the fluent methods.
///
/// <code>
/// Synth.Render(0.6f, s =>
///     s.Noise().BandPass(1800, q: 2).Env(0.005f, 0.4f)      // the "ssh"
///   + s.Sine(s.Exp(220, 80)).Env(0.002f, 0.3f) * 0.6f);   // the thump, pitch-dropping
/// </code>
/// </summary>
public sealed class Sig
{
    public readonly float[] Data;
    public readonly SynthContext Ctx;

    internal Sig(SynthContext ctx, float[] data)
    {
        Ctx = ctx;
        Data = data;
    }

    public int Length => Data.Length;
    private int Sr => Ctx.SampleRate;
    private Sig New(float[] d) => new(Ctx, d);

    // ── arithmetic ───────────────────────────────────────────────────────────

    public static Sig operator +(Sig a, Sig b) => Zip(a, b, static (x, y) => x + y);
    public static Sig operator -(Sig a, Sig b) => Zip(a, b, static (x, y) => x - y);
    public static Sig operator *(Sig a, Sig b) => Zip(a, b, static (x, y) => x * y);
    public static Sig operator +(Sig a, float k) => a.Map(x => x + k);
    public static Sig operator +(float k, Sig a) => a.Map(x => x + k);
    public static Sig operator -(Sig a, float k) => a.Map(x => x - k);
    public static Sig operator -(float k, Sig a) => a.Map(x => k - x);
    public static Sig operator *(Sig a, float k) => a.Map(x => x * k);
    public static Sig operator *(float k, Sig a) => a.Map(x => x * k);
    public static Sig operator /(Sig a, float k) => a.Map(x => x / k);
    public static Sig operator -(Sig a) => a.Map(static x => -x);

    private static Sig Zip(Sig a, Sig b, Func<float, float, float> f)
    {
        int n = Math.Max(a.Length, b.Length);
        var d = new float[n];
        for (int i = 0; i < n; i++)
            d[i] = f(i < a.Length ? a.Data[i] : 0f, i < b.Length ? b.Data[i] : 0f);
        return new Sig(a.Ctx, d);
    }

    /// <summary>Apply any per-sample function — the escape hatch for a shaper the toolkit lacks.</summary>
    public Sig Map(Func<float, float> f)
    {
        var d = new float[Length];
        for (int i = 0; i < d.Length; i++)
            d[i] = f(Data[i]);
        return New(d);
    }

    /// <summary>Multiply by a gain, constant or modulated (tremolo: <c>.Gain(1 - 0.5f * s.Sine(6).Abs())</c>).</summary>
    public Sig Gain(Param g)
    {
        var d = new float[Length];
        for (int i = 0; i < d.Length; i++)
            d[i] = Data[i] * g[i];
        return New(d);
    }

    /// <summary>Gain in decibels: <c>.Db(-6)</c> halves the amplitude.</summary>
    public Sig Db(float db) => this * MathF.Pow(10f, db / 20f);

    public Sig Abs() => Map(MathF.Abs);

    // ── envelopes ────────────────────────────────────────────────────────────

    /// <summary>Multiply by an attack/decay envelope (see <see cref="SynthContext.Env"/>).</summary>
    public Sig Env(float attack, float decay, float hold = 0f) => this * Ctx.Env(attack, decay, hold);

    /// <summary>Multiply by an ADSR envelope (see <see cref="SynthContext.Adsr"/>).</summary>
    public Sig Adsr(float attack, float decay, float sustain, float release, float gate = -1f)
        => this * Ctx.Adsr(attack, decay, sustain, release, gate);

    public Sig FadeIn(float seconds)
    {
        var d = (float[])Data.Clone();
        int n = Math.Min(d.Length, (int)(seconds * Sr));
        for (int i = 0; i < n; i++)
            d[i] *= i / (float)n;
        return New(d);
    }

    public Sig FadeOut(float seconds)
    {
        var d = (float[])Data.Clone();
        int n = Math.Min(d.Length, (int)(seconds * Sr));
        for (int i = 0; i < n; i++)
            d[d.Length - 1 - i] *= i / (float)n;
        return New(d);
    }

    // ── filters ──────────────────────────────────────────────────────────────

    /// <summary>Any biquad shape. Frequency, Q and gain may all be signals (sweeps).</summary>
    public Sig Filter(FilterType type, Param freq, Param q = default, Param gainDb = default)
        => New(Dsp.Biquad(Data, type, freq, q, gainDb, Sr));

    /// <summary>12 dB/oct low-pass. q 0 → 0.707 (Butterworth, no peak); higher resonates.</summary>
    public Sig LowPass(Param freq, Param q = default) => Filter(FilterType.LowPass, freq, q);
    public Sig HighPass(Param freq, Param q = default) => Filter(FilterType.HighPass, freq, q);
    /// <summary>Band-pass with 0 dB at the centre. Higher q → narrower, more "pitched" noise.</summary>
    public Sig BandPass(Param freq, Param q = default) => Filter(FilterType.BandPass, freq, q);
    public Sig Notch(Param freq, Param q = default) => Filter(FilterType.Notch, freq, q);
    public Sig Peak(Param freq, Param gainDb, Param q = default) => Filter(FilterType.Peak, freq, q, gainDb);
    public Sig LowShelf(Param freq, Param gainDb) => Filter(FilterType.LowShelf, freq, 0.7071f, gainDb);
    public Sig HighShelf(Param freq, Param gainDb) => Filter(FilterType.HighShelf, freq, 0.7071f, gainDb);

    /// <summary>24 dB/oct low-pass (two cascaded biquads) for when 12 isn't steep enough.</summary>
    public Sig LowPass24(Param freq, Param q = default) => LowPass(freq, q).LowPass(freq, q);

    /// <summary>Cheap 6 dB/oct smoothing — tone control, envelope smoothing, DC blocking when
    /// subtracted.</summary>
    public Sig OnePole(Param freq)
    {
        var d = new float[Length];
        float y = 0f;
        for (int i = 0; i < d.Length; i++)
        {
            float a = 1f - MathF.Exp(-2f * MathF.PI * MathF.Max(freq[i], 0.1f) / Sr);
            y += a * (Data[i] - y);
            d[i] = y;
        }
        return New(d);
    }

    /// <summary>Formant filter: the source "says" a vowel. Feed it a buzzy source (saw, pulse,
    /// noise) — see <see cref="SynthContext.Voice"/> for a complete voice.</summary>
    public Sig Formant(Vowel vowel) => New(Dsp.Formant(Data, Sr, vowel, vowel, 0f));

    /// <summary>Formant filter morphing from one vowel to another as <paramref name="morph"/> goes
    /// 0 → 1 — "wah", "oi", the vowel slide of a growl.</summary>
    public Sig Formant(Vowel from, Vowel to, Param morph) => New(Dsp.Formant(Data, Sr, from, to, morph));

    // ── shaping ──────────────────────────────────────────────────────────────

    /// <summary>tanh saturation, normalised so ±1 stays ±1. 1 is warm, 5 is fuzz, 20 is a square.</summary>
    public Sig Drive(float amount = 2f)
    {
        float k = MathF.Max(amount, 1e-3f), norm = 1f / MathF.Tanh(k);
        return Map(x => MathF.Tanh(k * x) * norm);
    }

    /// <summary>Wavefolding: bright, metallic harmonics that grow with <paramref name="amount"/>.</summary>
    public Sig Fold(float amount = 2f) => Map(x => MathF.Sin(x * amount * MathF.PI * 0.5f));

    /// <summary>Hard clip at ±<paramref name="level"/>.</summary>
    public Sig Clip(float level = 1f) => Map(x => Math.Clamp(x, -level, level));

    /// <summary>Bit and sample-rate reduction, for lo-fi or "broken radio".</summary>
    public Sig Crush(int bits = 8, int downsample = 1)
    {
        float steps = MathF.Pow(2, Math.Clamp(bits, 1, 24) - 1);
        var d = new float[Length];
        float held = 0;
        for (int i = 0; i < d.Length; i++)
        {
            if (i % Math.Max(1, downsample) == 0)
                held = MathF.Round(Data[i] * steps) / steps;
            d[i] = held;
        }
        return New(d);
    }

    // ── time ─────────────────────────────────────────────────────────────────

    /// <summary>Start this signal <paramref name="seconds"/> later (the end is cut at the render
    /// length). How events are placed in time: <c>s.Pluck(440).At(0.25f)</c>.</summary>
    public Sig At(float seconds)
    {
        int off = (int)MathF.Round(seconds * Sr);
        var d = new float[Length];
        if (off >= 0)
            Array.Copy(Data, 0, d, Math.Min(off, d.Length), Math.Max(0, d.Length - off));
        else
            Array.Copy(Data, -off, d, 0, Math.Max(0, d.Length + off));
        return New(d);
    }

    public Sig Reverse()
    {
        var d = (float[])Data.Clone();
        Array.Reverse(d);
        return New(d);
    }

    /// <summary>Feedback delay (echo). <paramref name="time"/> may be modulated, which gives
    /// chorus and flanger. <paramref name="damp"/> darkens each repeat. Output = dry + wet·echo.</summary>
    public Sig Delay(Param time, float feedback = 0.35f, float wet = 0.5f, float damp = 0.2f)
    {
        int max = 2;
        if (time.IsConstant)
            max = Math.Max(max, (int)(time[0] * Sr) + 2);
        else
        for (int i = 0; i < Length; i++)
            max = Math.Max(max, (int)(time[i] * Sr) + 2);
        var buf = new float[max + 1];
        int w = 0;
        float lp = 0;
        var d = new float[Length];
        for (int i = 0; i < Length; i++)
        {
            float dt = Math.Clamp(time[i] * Sr, 1f, max - 1);
            float rp = w - dt;
            if (rp < 0)
                rp += buf.Length;
            int r0 = (int)rp;
            float fr = rp - r0;
            float echo = buf[r0] * (1 - fr) + buf[(r0 + 1) % buf.Length] * fr;
            lp += (1f - damp) * (echo - lp);
            buf[w] = Data[i] + lp * feedback;
            if (++w >= buf.Length)
                w = 0;
            d[i] = Data[i] + wet * lp;
        }
        return New(d);
    }

    /// <summary>
    /// Algorithmic reverb (Freeverb topology, RT60-parameterised). <paramref name="decay"/> is
    /// seconds to fall 60 dB; <paramref name="wet"/> the reverb level added to the dry signal.
    /// Give the render enough length for the tail, or bake with <see cref="Sound.Reverb"/>, which
    /// extends the clip.
    /// </summary>
    public Sig Reverb(float decay = 1.5f, float wet = 0.3f, float damp = 0.4f, float predelay = 0.01f,
                      float size = 1f)
    {
        var r = Dsp.Reverb(Data, Length, Sr, decay, damp, predelay, size, 0);
        var d = new float[Length];
        for (int i = 0; i < d.Length; i++)
            d[i] = Data[i] + wet * r[i];
        return New(d);
    }

    /// <summary>Stereo reverb: the right channel uses Freeverb's spread tunings, so the tail is
    /// decorrelated and wide. For <see cref="Synth.RenderStereo"/>.</summary>
    public (Sig L, Sig R) ReverbStereo(float decay = 1.5f, float wet = 0.3f, float damp = 0.4f,
                                       float predelay = 0.01f, float size = 1f)
    {
        var l = Dsp.Reverb(Data, Length, Sr, decay, damp, predelay, size, 0);
        var r = Dsp.Reverb(Data, Length, Sr, decay, damp, predelay, size, 23);
        var dl = new float[Length];
        var dr = new float[Length];
        for (int i = 0; i < Length; i++)
        {
            dl[i] = Data[i] + wet * l[i];
            dr[i] = Data[i] + wet * r[i];
        }
        return (New(dl), New(dr));
    }

    /// <summary>Convolve with an impulse response (e.g. <see cref="SynthContext.Room"/>). Output =
    /// dry + wet·(x ∗ ir), truncated to the render length.</summary>
    public Sig Convolve(Sig ir, float wet = 0.3f)
    {
        var c = Dsp.Convolve(Data, ir.Data);
        var d = new float[Length];
        for (int i = 0; i < d.Length; i++)
            d[i] = Data[i] + wet * c[i];
        return New(d);
    }

    /// <summary>Constant-power pan into a stereo pair (−1 left … +1 right).</summary>
    public (Sig L, Sig R) Pan(float pan)
    {
        float a = (Math.Clamp(pan, -1f, 1f) + 1f) * MathF.PI / 4f;
        return (this * MathF.Cos(a), this * MathF.Sin(a));
    }

    // ── level ────────────────────────────────────────────────────────────────

    public float Peak()
    {
        float p = 0;
        foreach (var v in Data)
            p = MathF.Max(p, MathF.Abs(v));
        return p;
    }

    /// <summary>Scale so the loudest sample is <paramref name="peak"/>. Silence stays silent.</summary>
    public Sig Normalize(float peak = 0.9f)
    {
        float p = Peak();
        return p < 1e-9f ? this : this * (peak / p);
    }
}

public static class SigExtensions
{
    /// <summary>Mix any number of signals: <c>notes.Select(...).Sum()</c>.</summary>
    public static Sig Sum(this IEnumerable<Sig> sigs)
    {
        Sig? acc = null;
        foreach (var s in sigs)
            acc = acc == null ? s : acc + s;
        return acc ?? throw new InvalidOperationException("Sum of no signals — nothing to mix");
    }
}
