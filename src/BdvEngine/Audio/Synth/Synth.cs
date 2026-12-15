namespace BdvEngine;

/// <summary>
/// Sounds from code. A recipe is a lambda that builds a <see cref="Sig"/> out of oscillators,
/// noise, envelopes, filters, resonators and effects; <see cref="Render"/> runs it offline into a
/// <see cref="Sound"/>, which <see cref="AudioManager.Load(string, Sound)"/> turns into a clip.
///
/// <code>
/// var clang = Synth.Render(1.4f, s =>
///     s.Strike(380, Modes.Plate, decay: 1.2f)                         // the ring
///   + s.Noise().HighPass(3000).Env(0.001f, 0.04f) * 0.4f);           // the tick of contact
/// AudioManager.Load("clang", clang.Normalize());
/// AudioManager.PlayAt("clang", hitPoint, new() { PitchVariation = 0.06f });
///
/// // six takes of a footstep, picked at random (never twice running) on every Play("step"):
/// AudioManager.Load("step", Synth.Variations(6, 0.25f, s =>
///     s.Noise().BandPass(s.Rand(300, 500), q: 1.2f).Env(0.002f, 0.09f)));
/// </code>
///
/// <para><b>Deterministic.</b> Every random choice (noise, <see cref="SynthContext.Rand"/>, detune)
/// comes from a seeded generator, so a recipe + seed is the same sound bit for bit forever. You
/// can't hear the result — check it with <see cref="Sound.Describe"/> and
/// <see cref="AudioAnalysis"/>, or write it out with <see cref="Sound.SaveWav"/>.</para>
/// </summary>
public static class Synth
{
    public const int DefaultSampleRate = 44100;

    /// <summary>Render a mono recipe of <paramref name="seconds"/>.</summary>
    public static Sound Render(float seconds, Func<SynthContext, Sig> recipe, int seed = 0,
                               int sampleRate = DefaultSampleRate)
        => RenderOne(seconds, recipe, seed, 0, sampleRate);

    /// <summary>Render a stereo recipe — for music and ambient beds. Anything spatial (PlayAt,
    /// AudioSourceComponent) must be mono: OpenAL plays stereo clips flat, ignoring position.</summary>
    public static Sound RenderStereo(float seconds, Func<SynthContext, (Sig L, Sig R)> recipe, int seed = 0,
                                     int sampleRate = DefaultSampleRate)
    {
        var ctx = new SynthContext(seconds, sampleRate, seed, 0);
        var (l, r) = recipe(ctx);
        var d = new float[ctx.Length * 2];
        for (int i = 0; i < ctx.Length; i++)
        {
            d[2 * i] = i < l.Length ? l.Data[i] : 0f;
            d[2 * i + 1] = i < r.Length ? r.Data[i] : 0f;
        }
        return new Sound(Sanitize(d), sampleRate, 2);
    }

    /// <summary>
    /// <paramref name="count"/> takes of the same recipe, each with its own seed. Anything the
    /// recipe draws from <see cref="SynthContext.Rand"/> (and all noise) differs per take, so
    /// <c>s.Rand(300, 500)</c> as a filter frequency gives six footsteps that are clearly one
    /// person's but never the same twice. Load them as a group with
    /// <see cref="AudioManager.Load(string, IReadOnlyList{Sound})"/>.
    /// </summary>
    public static Sound[] Variations(int count, float seconds, Func<SynthContext, Sig> recipe, int seed = 0,
                                     int sampleRate = DefaultSampleRate)
    {
        var all = new Sound[count];
        for (int i = 0; i < count; i++)
            all[i] = RenderOne(seconds, recipe, seed, i, sampleRate);
        return all;
    }

    private static Sound RenderOne(float seconds, Func<SynthContext, Sig> recipe, int seed, int variation, int sr)
    {
        var ctx = new SynthContext(seconds, sr, seed, variation);
        var sig = recipe(ctx);
        var d = new float[ctx.Length];
        Array.Copy(sig.Data, d, Math.Min(d.Length, sig.Length));
        return new Sound(Sanitize(d), sr, 1);
    }

    private static float[] Sanitize(float[] d)
    {
        int bad = 0;
        for (int i = 0; i < d.Length; i++)
            if (!float.IsFinite(d[i]))
            {
                d[i] = 0f;
                bad++;
            }
        if (bad > 0)
            Console.WriteLine($"[synth] {bad} non-finite samples zeroed — an unstable filter or a division by zero in the recipe");
        return d;
    }

    /// <summary>Frequency of a MIDI note number (69 = A4 = 440 Hz; 60 = middle C).</summary>
    public static float Midi(float note) => 440f * MathF.Pow(2f, (note - 69f) / 12f);

    /// <summary>Frequency of a note name: <c>"A4"</c>, <c>"C#3"</c>, <c>"Eb5"</c>.</summary>
    public static float Note(string name)
    {
        name = name.Trim();
        int semis = char.ToUpperInvariant(name[0]) switch
        {
            'C' => 0,
            'D' => 2,
            'E' => 4,
            'F' => 5,
            'G' => 7,
            'A' => 9,
            'B' => 11,
            _ => throw new ArgumentException($"Not a note name: '{name}'"),
        };
        int i = 1;
        while (i < name.Length && (name[i] == '#' || name[i] == 'b'))
            semis += name[i++] == '#' ? 1 : -1;
        int octave = i < name.Length ? int.Parse(name[i..]) : 4;
        return Midi(12 * (octave + 1) + semis);
    }
}

/// <summary>
/// What a recipe lambda receives: the render's length and sample rate, a seeded random source, and
/// every generator. Generators return full-length <see cref="Sig"/>s starting at time 0; place them
/// later with <see cref="Sig.At"/>.
/// </summary>
public sealed class SynthContext
{
    public int SampleRate
    {
        get;
    }
    /// <summary>Samples in the render.</summary>
    public int Length
    {
        get;
    }
    /// <summary>Seconds in the render.</summary>
    public float Duration
    {
        get;
    }
    public int Seed
    {
        get;
    }
    /// <summary>Which take of <see cref="Synth.Variations"/> this is (0 for a plain render).</summary>
    public int Variation
    {
        get;
    }
    public SynthRng Rng
    {
        get;
    }

    internal SynthContext(float seconds, int sampleRate, int seed, int variation)
    {
        SampleRate = Math.Max(8000, sampleRate);
        Length = Math.Max(1, (int)MathF.Round(MathF.Max(seconds, 0f) * SampleRate));
        Duration = Length / (float)SampleRate;
        Seed = seed;
        Variation = variation;
        Rng = new SynthRng(seed * 7919 + variation * 104729 + 17);
    }

    private Sig New(float[] d) => new(this, d);
    private float[] Buf() => new float[Length];

    // ── randomness (per take) ────────────────────────────────────────────────

    /// <summary>Uniform random number in [lo, hi), different per variation, fixed per seed.</summary>
    public float Rand(float lo = 0f, float hi = 1f) => Rng.Range(lo, hi);
    public int RandInt(int lo, int hiExclusive) => lo + (int)(Rng.Next() * (hiExclusive - lo));
    public bool Chance(float p) => Rng.Next() < p;
    public T Pick<T>(params T[] items) => items[RandInt(0, items.Length)];

    // ── oscillators ──────────────────────────────────────────────────────────

    /// <summary>Sine. <paramref name="pm"/> is phase modulation in radians — feed another
    /// oscillator in for FM: <c>s.Sine(220, pm: s.Sine(440) * 3)</c>.</summary>
    public Sig Sine(Param freq, Param pm = default, float phase = 0f)
    {
        var d = Buf();
        double ph = phase;
        for (int i = 0; i < d.Length; i++)
        {
            d[i] = (float)Math.Sin(2 * Math.PI * ph + pm[i]);
            ph += freq[i] / (double)SampleRate;
            ph -= Math.Floor(ph);
        }
        return New(d);
    }

    /// <summary>Band-limited (polyBLEP) sawtooth: bright, buzzy — strings, brass, growls.</summary>
    public Sig Saw(Param freq, float phase = 0f)
    {
        var d = Buf();
        double ph = phase;
        for (int i = 0; i < d.Length; i++)
        {
            double dt = Math.Abs(freq[i]) / SampleRate;
            d[i] = (float)(2 * ph - 1 - Dsp.PolyBlep(ph, dt));
            ph += dt;
            ph -= Math.Floor(ph);
        }
        return New(d);
    }

    /// <summary>Band-limited square: hollow, clarinet-ish, chiptune.</summary>
    public Sig Square(Param freq) => Pulse(freq, 0.5f);

    /// <summary>Band-limited pulse; <paramref name="width"/> 0..1 (0 → 0.5). Narrow pulses are
    /// nasal and reedy; modulating width gives the classic PWM chorus.</summary>
    public Sig Pulse(Param freq, Param width = default)
    {
        var d = Buf();
        double ph = 0;
        for (int i = 0; i < d.Length; i++)
        {
            double w = width[i] <= 0 ? 0.5 : Math.Clamp(width[i], 0.02, 0.98);
            double dt = Math.Abs(freq[i]) / SampleRate;
            double v = ph < w ? 1 : -1;
            v += Dsp.PolyBlep(ph, dt);
            double t2 = ph - w;
            if (t2 < 0)
                t2 += 1;
            v -= Dsp.PolyBlep(t2, dt);
            d[i] = (float)v;
            ph += dt;
            ph -= Math.Floor(ph);
        }
        return New(d);
    }

    /// <summary>Triangle: soft, flute-like. Its harmonics fall at 12 dB/octave, so the naive form
    /// aliases little enough not to need correction.</summary>
    public Sig Triangle(Param freq)
    {
        var d = Buf();
        double ph = 0.25;
        for (int i = 0; i < d.Length; i++)
        {
            d[i] = (float)(4 * Math.Abs(ph - 0.5) - 1);
            ph += Math.Abs(freq[i]) / SampleRate;
            ph -= Math.Floor(ph);
        }
        return New(d);
    }

    /// <summary>
    /// Two-operator FM: a sine carrier phase-modulated by a sine at <paramref name="ratio"/> × the
    /// carrier. <paramref name="index"/> is brightness — sweep it down with an envelope and you get
    /// bells (inharmonic ratios like 1.4, 3.5), electric pianos (ratio 1, 14), brass (ratio 1,
    /// index following the amplitude) and the classic "magic" shimmer.
    /// </summary>
    public Sig Fm(Param freq, float ratio, Param index, float feedback = 0f)
    {
        var d = Buf();
        double pc = 0, pm = 0, last = 0;
        for (int i = 0; i < d.Length; i++)
        {
            double mod = Math.Sin(2 * Math.PI * pm + feedback * last);
            last = mod;
            d[i] = (float)Math.Sin(2 * Math.PI * pc + index[i] * mod);
            double f = freq[i];
            pc += f / SampleRate;
            pc -= Math.Floor(pc);
            pm += f * ratio / SampleRate;
            pm -= Math.Floor(pm);
        }
        return New(d);
    }

    // ── noise and impulses ───────────────────────────────────────────────────

    /// <summary>White noise, ±1. Filter it: band-passed noise is wind, whooshes, hiss, rain,
    /// footsteps, the attack of almost every impact.</summary>
    public Sig Noise()
    {
        var d = Buf();
        for (int i = 0; i < d.Length; i++)
            d[i] = Rng.Bipolar();
        return New(d);
    }

    /// <summary>Pink noise (−3 dB/oct, Paul Kellet's filter): even energy per octave — rain,
    /// surf, a fire's roar.</summary>
    public Sig Pink()
    {
        var d = Buf();
        double b0 = 0, b1 = 0, b2 = 0, b3 = 0, b4 = 0, b5 = 0, b6 = 0;
        for (int i = 0; i < d.Length; i++)
        {
            double w = Rng.Bipolar();
            b0 = 0.99886 * b0 + w * 0.0555179;
            b1 = 0.99332 * b1 + w * 0.0750759;
            b2 = 0.96900 * b2 + w * 0.1538520;
            b3 = 0.86650 * b3 + w * 0.3104856;
            b4 = 0.55000 * b4 + w * 0.5329522;
            b5 = -0.7616 * b5 - w * 0.0168980;
            d[i] = (float)((b0 + b1 + b2 + b3 + b4 + b5 + b6 + w * 0.5362) * 0.11);
            b6 = w * 0.115926;
        }
        return New(d);
    }

    /// <summary>Brown (red) noise, −6 dB/oct: rumble, distant thunder, the body of a drone.</summary>
    public Sig Brown()
    {
        var d = Buf();
        double y = 0;
        for (int i = 0; i < d.Length; i++)
        {
            y = (y + 0.02 * Rng.Bipolar()) / 1.02;
            d[i] = (float)(y * 3.5);
        }
        return New(d);
    }

    /// <summary>A single-sample click at <paramref name="at"/> seconds — the ideal exciter for a
    /// resonator (<see cref="Modal"/>), or a tick.</summary>
    public Sig Impulse(float at = 0f, float amp = 1f)
    {
        var d = Buf();
        int i = (int)(at * SampleRate);
        if (i >= 0 && i < d.Length)
            d[i] = amp;
        return New(d);
    }

    /// <summary>Random clicks, <paramref name="density"/> per second on average, random height —
    /// fire crackle, rain on a roof, Geiger counter. Filter to taste.</summary>
    public Sig Dust(Param density, float amp = 1f)
    {
        var d = Buf();
        for (int i = 0; i < d.Length; i++)
            if (Rng.Next() < density[i] / SampleRate)
                d[i] = amp * Rng.Bipolar();
        return New(d);
    }

    public Sig Const(float value)
    {
        var d = Buf();
        Array.Fill(d, value);
        return New(d);
    }

    public Sig Silence() => New(Buf());

    /// <summary>Bring an already-rendered (or loaded) sound into a recipe, mixed to mono, starting
    /// at <paramref name="at"/> seconds and resampled by <paramref name="rate"/>.</summary>
    public Sig Sample(Sound sound, float at = 0f, float rate = 1f)
    {
        var mono = sound.Channels == 1 ? sound.Samples : sound.ToMono().Samples;
        var d = Buf();
        double step = rate * sound.SampleRate / (double)SampleRate;
        int off = (int)(at * SampleRate);
        double p = 0;
        for (int i = Math.Max(0, off); i < d.Length; i++, p += step)
        {
            int k = (int)p;
            if (k + 1 >= mono.Length)
                break;
            float f = (float)(p - k);
            d[i] = mono[k] * (1 - f) + mono[k + 1] * f;
        }
        return New(d);
    }

    // ── envelopes (0..1 signals; multiply things by them) ────────────────────

    /// <summary>
    /// Attack/decay: a linear rise over <paramref name="attack"/> seconds, an optional
    /// <paramref name="hold"/> at full, then an exponential fall reaching −60 dB after
    /// <paramref name="decay"/> seconds. The exponential is what makes it sound natural — a linear
    /// fade sounds like a volume knob being turned.
    /// </summary>
    public Sig Env(float attack, float decay, float hold = 0f)
    {
        var d = Buf();
        float a = MathF.Max(attack, 1e-5f), dcy = MathF.Max(decay, 1e-4f);
        for (int i = 0; i < d.Length; i++)
        {
            float t = i / (float)SampleRate;
            d[i] = t < a ? t / a
                 : t < a + hold ? 1f
                 : MathF.Exp(-6.9078f * (t - a - hold) / dcy);
        }
        return New(d);
    }

    /// <summary>ADSR: attack to 1, decay to <paramref name="sustain"/>, hold it until
    /// <paramref name="gate"/> seconds (default: so the release ends with the render), then
    /// release to silence.</summary>
    public Sig Adsr(float attack, float decay, float sustain, float release, float gate = -1f)
    {
        var d = Buf();
        float a = MathF.Max(attack, 1e-5f), dc = MathF.Max(decay, 1e-4f), r = MathF.Max(release, 1e-4f);
        float g = gate < 0 ? MathF.Max(Duration - r, a) : gate;
        float levelAtGate = 0f;
        for (int i = 0; i < d.Length; i++)
        {
            float t = i / (float)SampleRate;
            float v;
            if (t < g)
            {
                v = t < a ? t / a : sustain + (1f - sustain) * MathF.Exp(-4.6f * (t - a) / dc);
                levelAtGate = v;
            }
            else
                v = levelAtGate * MathF.Exp(-6.9078f * (t - g) / r);
            d[i] = v;
        }
        return New(d);
    }

    /// <summary>Straight line from → to over <paramref name="time"/> seconds (default: the whole
    /// render), then holding at <paramref name="to"/>.</summary>
    public Sig Line(float from, float to, float time = -1f)
    {
        var d = Buf();
        float T = time <= 0 ? Duration : time;
        for (int i = 0; i < d.Length; i++)
        {
            float u = MathF.Min(i / (float)SampleRate / T, 1f);
            d[i] = from + (to - from) * u;
        }
        return New(d);
    }

    /// <summary>Exponential glide from → to (both above 0). The right curve for pitch and filter
    /// sweeps, because the ear hears frequency logarithmically: <c>s.Saw(s.Exp(800, 60, 0.4f))</c>.</summary>
    public Sig Exp(float from, float to, float time = -1f)
    {
        var d = Buf();
        float T = time <= 0 ? Duration : time;
        float lf = MathF.Log(MathF.Max(from, 1e-6f)), lt = MathF.Log(MathF.Max(to, 1e-6f));
        for (int i = 0; i < d.Length; i++)
        {
            float u = MathF.Min(i / (float)SampleRate / T, 1f);
            d[i] = MathF.Exp(lf + (lt - lf) * u);
        }
        return New(d);
    }

    /// <summary>Breakpoint envelope, linear between (seconds, value) points:
    /// <c>s.Ramp((0, 0), (0.02f, 1), (0.3f, 0.4f), (1, 0))</c>.</summary>
    public Sig Ramp(params (float t, float v)[] points)
    {
        var d = Buf();
        if (points.Length == 0)
            return New(d);
        int k = 0;
        for (int i = 0; i < d.Length; i++)
        {
            float t = i / (float)SampleRate;
            while (k < points.Length - 1 && t >= points[k + 1].t)
                k++;
            if (t <= points[0].t)
            {
                d[i] = points[0].v;
                continue;
            }
            if (k >= points.Length - 1)
            {
                d[i] = points[^1].v;
                continue;
            }
            var (t0, v0) = points[k];
            var (t1, v1) = points[k + 1];
            d[i] = v0 + (v1 - v0) * (t - t0) / MathF.Max(t1 - t0, 1e-6f);
        }
        return New(d);
    }

    // ── physical-ish instruments ─────────────────────────────────────────────

    /// <summary>
    /// Plucked string (Karplus–Strong): lute, harp, guitar, a twanged bowstring. <paramref name="decay"/>
    /// is seconds to −60 dB; <paramref name="brightness"/> 0 (felt, thumb) … 1 (pick, metal);
    /// <paramref name="pick"/> is where along the string it's plucked (0.5 = middle, hollow).
    /// </summary>
    public Sig Pluck(float freq, float decay = 1.5f, float brightness = 0.5f, float pick = 0.15f)
        => New(Dsp.Pluck(Length, SampleRate, freq, decay, brightness, pick, Rng));

    /// <summary>Excite a bank of resonant modes (see <see cref="Modes"/>) with any signal: an
    /// <see cref="Impulse"/> for a clean strike, a noise burst for a mallet, <see cref="Dust"/> for
    /// a rattle. <paramref name="detune"/> randomises each mode slightly per variation.</summary>
    public Sig Modal(Sig exciter, float freq, ModeSet modes, float decay = 1f, float detune = 0f)
        => New(Dsp.Modal(exciter.Data, SampleRate, freq, modes, decay, detune, Rng));

    /// <summary>Strike a resonant object: a short mallet (noise burst whose brightness is
    /// <paramref name="hardness"/>) exciting <paramref name="modes"/>. Metal: <see cref="Modes.Plate"/>,
    /// bells: <see cref="Modes.Bell"/>, wood: <see cref="Modes.Wood"/>.</summary>
    public Sig Strike(float freq, ModeSet modes, float decay = 1f, float hardness = 0.6f, float detune = 0.004f)
    {
        float contact = 0.0005f + (1f - hardness) * 0.004f;
        var mallet = Noise().LowPass(800 + hardness * 9000).Env(0.0002f, contact);
        return Modal(mallet, freq, modes, decay, detune);
    }

    /// <summary>A bell: Risset's modes struck cleanly. <paramref name="freq"/> is the strike pitch.</summary>
    public Sig Bell(float freq, float decay = 4f) => Modal(Impulse(), freq, Modes.Bell, decay) * 0.5f;

    /// <summary>
    /// A voice: a buzzing glottal source (sawtooth with pitch jitter, plus breath noise) through
    /// formants. Low pitch and <c>Vowel.X.Scale(0.8f)</c> is an ogre; high pitch and
    /// <c>Scale(1.3f)</c> is a goblin. Morph between two vowels with <paramref name="morph"/>.
    /// </summary>
    public Sig Voice(Param pitch, Vowel from, Vowel to, Param morph, float breath = 0.1f, float jitter = 0.01f)
    {
        // Slow random wobble so the pitch is alive rather than a test tone.
        var wob = Noise().OnePole(6f);
        float wobPeak = MathF.Max(wob.Peak(), 1e-6f);
        var d = Buf();
        for (int i = 0; i < d.Length; i++)
            d[i] = pitch[i] * (1f + jitter * wob.Data[i] / wobPeak);
        var src = Saw(new Param(d)).OnePole(2200f) + Noise().HighPass(1200f) * breath;
        return src.Formant(from, to, morph);
    }

    public Sig Voice(Param pitch, Vowel vowel, float breath = 0.1f, float jitter = 0.01f)
        => Voice(pitch, vowel, vowel, 0f, breath, jitter);

    /// <summary>A synthetic room impulse response for <see cref="Sig.Convolve"/>: early reflections
    /// then a darkening noise tail falling 60 dB in <paramref name="decay"/> seconds.</summary>
    public Sig Room(float decay = 1.2f, float damp = 0.5f, float predelay = 0.01f)
    {
        var ir = Dsp.ImpulseResponse(SampleRate, decay, damp, predelay, Rng);
        var d = Buf();
        Array.Copy(ir, d, Math.Min(ir.Length, d.Length));
        return New(d);
    }

    // ── mixing ───────────────────────────────────────────────────────────────

    public Sig Mix(params Sig[] sigs) => sigs.Length == 0 ? Silence() : sigs.Sum();
    public Sig Mix(IEnumerable<Sig> sigs) => Mix(sigs.ToArray());
}
