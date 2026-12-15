using System.Runtime.CompilerServices;
using BdvEngine.WebAudio.Internal;
using BdvEngine.Three;

namespace BdvEngine.WebAudio;

public sealed class PeriodicWaveConstraints
{
    public bool disableNormalization;
}

public sealed class PeriodicWaveOptions
{
    /// <summary>JS <c>real</c> / <c>imag</c> (Float32Arrays; float[] converts implicitly).</summary>
    public Float32Array? real;
    public Float32Array? imag;
    public bool disableNormalization;
}

/// <summary>
/// WebAudio <c>PeriodicWave</c> — Chrome's band-limited wavetables: one table per third of an octave
/// (partials above Nyquist culled), built by inverse FFT and normalised by the first table's peak. The
/// built-in "sine" / "square" / "sawtooth" / "triangle" waves are these tables too.
/// </summary>
public sealed class PeriodicWave
{
    private const int NumberOfOctaveBands = 3;
    private const float CentsPerRange = 1200f / NumberOfOctaveBands;

    internal readonly float SampleRate;
    internal readonly int WaveSize;
    internal readonly float RateScale;
    internal readonly float LowestFundamentalFrequency;
    internal readonly int NumberOfRanges;
    internal readonly float[][] Tables;

    public PeriodicWave(BaseAudioContext context, PeriodicWaveOptions? options = null)
        : this((float)context.SampleRateF)
    {
        float[] real, imag;
        if (options?.real != null)
        {
            real = options.real.AsSpan().ToArray();
            imag = options.imag?.AsSpan().ToArray() ?? new float[real.Length];
        }
        else if (options?.imag != null)
        {
            imag = options.imag.AsSpan().ToArray();
            real = new float[imag.Length];
        }
        else
        {
            real = new float[2];
            imag = new float[] { 0, 1 };
        }
        if (real.Length != imag.Length)
            throw new AudioException("IndexSizeError", $"length of real array ({real.Length}) and length of imaginary array ({imag.Length}) must match.");
        if (real.Length < 2)
            throw new AudioException("IndexSizeError", $"The length of the real array provided ({real.Length}) is less than the minimum bound (2).");
        CreateBandLimitedTables(real, imag, options?.disableNormalization ?? false);
    }

    private PeriodicWave(float sampleRate)
    {
        SampleRate = sampleRate;
        WaveSize = sampleRate <= 24000 ? 2048 : sampleRate <= 88200 ? 4096 : 16384;
        float nyquist = 0.5f * sampleRate;
        LowestFundamentalFrequency = nyquist / (WaveSize / 2);
        RateScale = WaveSize / sampleRate;
        NumberOfRanges = (int)(0.5f + NumberOfOctaveBands * LibM.log2f(WaveSize));
        Tables = new float[NumberOfRanges][];
    }

    internal static PeriodicWave CreateBasic(BaseAudioContext ctx, string type)
    {
        var w = new PeriodicWave((float)ctx.SampleRateF);
        int fftSize = w.WaveSize, half = fftSize / 2;
        var real = new float[half];
        var imag = new float[half];
        const float piFloat = (float)Math.PI;
        for (int n = 1; n < half; n++)
        {
            float piFactor = 2 / (n * piFloat);
            float b = type switch
            {
                "sine" => n == 1 ? 1 : 0,
                "square" => (n & 1) != 0 ? 2 * piFactor : 0,
                "sawtooth" => piFactor * ((n & 1) != 0 ? 1 : -1),
                "triangle" => (n & 1) != 0 ? 2 * (piFactor * piFactor) * ((((n - 1) >> 1) & 1) != 0 ? -1 : 1) : 0,
                _ => 0,
            };
            real[n] = 0;
            imag[n] = b;
        }
        w.CreateBandLimitedTables(real, imag, false);
        return w;
    }

    private int NumberOfPartialsForRange(int rangeIndex)
    {
        float centsToCull = rangeIndex * CentsPerRange;
        float cullingScale = (float)Math.Pow(2, -centsToCull / 1200);
        return (int)(uint)(cullingScale * (WaveSize / 2));
    }

    private void CreateBandLimitedTables(float[] realData, float[] imagData, bool disableNormalization)
    {
        float normalizationScale = 0.5f;
        int fftSize = WaveSize, half = fftSize / 2;
        int numberOfComponents = Math.Min(realData.Length, half);
        var frame = new FftFrame(fftSize, allowVdsp: false);
        for (int range = 0; range < NumberOfRanges; range++)
        {
            var real = frame.Real;
            var imag = frame.Imag;
            float scale = fftSize;
            for (int i = 0; i < numberOfComponents; i++)
                real[i] = realData[i] * scale;
            scale = -scale;
            for (int i = 0; i < numberOfComponents; i++)
                imag[i] = imagData[i] * scale;
            int partials = NumberOfPartialsForRange(range);
            for (int i = Math.Min(numberOfComponents, partials + 1); i < half; i++)
            {
                real[i] = 0;
                imag[i] = 0;
            }
            real[0] = 0;
            imag[0] = 0;
            var table = new float[fftSize];
            Tables[range] = table;
            frame.DoInverseFFT(table);
            if (!disableNormalization && range == 0)
            {
                float max = 0;
                for (int i = 0; i < fftSize; i++)
                    max = Math.Max(max, Math.Abs(table[i]));
                if (max != 0)
                    normalizationScale = 1.0f / max;
            }
            for (int i = 0; i < fftSize; i++)
                table[i] *= normalizationScale;
        }
    }

    /// <summary>Scalar <c>WaveDataForFundamentalFrequency</c>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void WaveDataForFundamentalFrequency(float fundamental, out float[] lower, out float[] higher, out float tableInterpolationFactor)
    {
        fundamental = MathF.Abs(fundamental);
        float ratio = fundamental > 0 ? fundamental / LowestFundamentalFrequency : 0.5f;
        float cents = LibM.log2f(ratio) * 1200;
        float pitchRange = 1 + cents / CentsPerRange;
        pitchRange = MathF.Max(pitchRange, 0.0f);
        pitchRange = MathF.Min(pitchRange, NumberOfRanges - 1);
        int r1 = (int)(uint)pitchRange;
        int r2 = r1 < NumberOfRanges - 1 ? r1 + 1 : r1;
        lower = Tables[r2];
        higher = Tables[r1];
        tableInterpolationFactor = pitchRange - r1;
    }

    /// <summary>The NEON 4-wide variant (multiplies by reciprocals instead of dividing).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void WaveDataForFundamentalFrequency4(float fundamental, out float[] lower, out float[] higher, out float tableInterpolationFactor)
    {
        float frequency = MathF.Abs(fundamental);
        float ratio = frequency > 0 ? frequency * (1 / LowestFundamentalFrequency) : 0.5f;
        float cents = LibM.log2f(ratio) * 1200;
        float pitchRange = 1.0f + cents * (1 / CentsPerRange);
        pitchRange = MathF.Max(pitchRange, 0);
        pitchRange = MathF.Min(pitchRange, NumberOfRanges - 1);
        uint i1 = (uint)pitchRange;
        uint i2 = Math.Min(i1 + 1, (uint)(NumberOfRanges - 1));
        lower = Tables[i2];
        higher = Tables[i1];
        tableInterpolationFactor = pitchRange - (float)i1;
    }
}

public sealed class OscillatorOptions : AudioNodeOptions
{
    public string? type;
    public double? frequency;
    public double? detune;
    public PeriodicWave? periodicWave;
}

/// <summary>
/// WebAudio <c>OscillatorNode</c> — a port of Chrome's <c>OscillatorHandler</c>: band-limited
/// wavetables (even for "sine"), linear interpolation for audible frequencies and 3-/5-point Lagrange
/// for very slow LFOs, a-rate <c>frequency</c>/<c>detune</c> (connect an LFO into them), sub-sample
/// start phase. <c>type</c> is the JS string ("sine", "square", "sawtooth", "triangle"; "custom" after
/// <see cref="setPeriodicWave"/>).
/// </summary>
public sealed class OscillatorNode : AudioScheduledSourceNode
{
    internal const float Interpolate2Point = 0.3f;
    internal const float Interpolate3Point = 0.16f;

    public AudioParam frequency
    {
        get;
    }
    public AudioParam detune
    {
        get;
    }

    private string _type = "sine";
    private PeriodicWave? _wave;
    private double _virtualReadIndex;
    private readonly float[] _phaseIncrements = new float[BaseAudioContext.RenderQuantumFrames];
    private readonly float[] _detuneValues = new float[BaseAudioContext.RenderQuantumFrames];
    private readonly float[] _tf4 = new float[4];
    private readonly float[][] _lowers4 = new float[4][], _highers4 = new float[4][];

    public OscillatorNode(BaseAudioContext context, OscillatorOptions? options = null) : base(context, 1)
    {
        float nyquist = (float)(context.SampleRateF / 2);
        frequency = new AudioParam(context, "Oscillator.frequency", 440, -nyquist, nyquist);
        // Chrome: detune range ±1200·log2(FLT_MAX)
        float maxDetune = 1200 * MathF.Log2(float.MaxValue);
        detune = new AudioParam(context, "Oscillator.detune", 0, -maxDetune, maxDetune);
        if (options?.periodicWave != null)
            setPeriodicWave(options.periodicWave);
        else
            type = options?.type ?? "sine";
        if (options?.frequency is double f)
            frequency.value = f;
        if (options?.detune is double d)
            detune.value = d;
        ApplyNodeOptions(options);
    }

    /// <summary>"sine" | "square" | "sawtooth" | "triangle" ("custom" is read-only: use setPeriodicWave).</summary>
    public string type
    {
        get => _type;
        set
        {
            if (value == "custom")
                throw new AudioException("InvalidStateError", "'type' cannot be set directly to 'custom'.  Use setPeriodicWave() to create a custom Oscillator type.");
            if (value != "sine" && value != "square" && value != "sawtooth" && value != "triangle")
                return;   // invalid enum: ignored, like JS
            var w = context.BasicWave(value);
            using (context.Mutate())
            {
                _wave = w;
                _type = value;
            }
        }
    }

    public void setPeriodicWave(PeriodicWave periodicWave)
    {
        using (context.Mutate())
        {
            _wave = periodicWave;
            _type = "custom";
        }
    }

    // ── rendering ───────────────────────────────────────────────────────────────────────────

    internal override bool PropagatesSilence => !IsPlayingOrScheduled || HasFinished || _wave == null || PendingBeyondQuantum;

    internal override void HandleStoppableSourceNode()
    {
        double now = context.CurrentTimeRender;
        if (EndTime != UnknownTime && IsPlayingOrScheduled && now >= EndTime + ExtraStopFrames / context.SampleRateF)
            Finish();
    }

    private static float DetuneToFrequencyMultiplier(float detune) => LibM.exp2f(detune / 1200);

    private static float ClampFrequency(float f, float nyquist) => float.IsNaN(f) ? nyquist : Math.Clamp(f, -nyquist, nyquist);

    private bool CalculateSampleAccuratePhaseIncrements(int frames)
    {
        var wave = _wave!;
        bool hasSampleAccurate = false, hasFrequencyChanges = false;
        var phase = _phaseIncrements.AsSpan(0, frames);
        float finalScale = wave.RateScale;
        if (frequency.HasSampleAccurateValues() && frequency.IsAudioRate)
        {
            hasSampleAccurate = true;
            hasFrequencyChanges = true;
            frequency.CalculateSampleAccurateValues(phase);
        }
        else
        {
            float f = frequency.FinalValue();
            finalScale *= f;
        }
        if (detune.HasSampleAccurateValues() && detune.IsAudioRate)
        {
            hasSampleAccurate = true;
            var dv = hasFrequencyChanges ? _detuneValues.AsSpan(0, frames) : phase;
            detune.CalculateSampleAccurateValues(dv);
            float k = (float)(1.0 / 1200);
            for (int i = 0; i < frames; i++)
                dv[i] = dv[i] * k;
            for (int i = 0; i < frames; i++)
                dv[i] = LibM.exp2f(dv[i]);
            if (hasFrequencyChanges)
            for (int i = 0; i < frames; i++)
                phase[i] = dv[i] * phase[i];
        }
        else
        {
            float d = detune.FinalValue();
            finalScale *= DetuneToFrequencyMultiplier(d);
        }
        if (hasSampleAccurate)
        {
            float nyquist = (float)(context.SampleRateF / 2);
            for (int i = 0; i < frames; i++)
                phase[i] = ClampFrequency(phase[i], nyquist);
            for (int i = 0; i < frames; i++)
                phase[i] = phase[i] * finalScale;
        }
        return hasSampleAccurate;
    }

    internal override void Process(int frames)
    {
        var output = Outputs[0].Bus;
        var wave = _wave;
        if (wave == null)
        {
            output.Zero();
            return;
        }
        var (quantumFrameOffset, nonSilent, startFrameOffset) = UpdateSchedulingInfo(frames, output);
        if (nonSilent == 0)
        {
            output.Zero();
            return;
        }

        double virtualReadIndex = _virtualReadIndex;
        float rateScale = wave.RateScale;
        bool sampleAccurate = CalculateSampleAccuratePhaseIncrements(frames);
        float freq = 0;
        if (!sampleAccurate)
        {
            freq = frequency.FinalValue();
            float dt = detune.FinalValue();
            freq *= DetuneToFrequencyMultiplier(dt);
            freq = ClampFrequency(freq, (float)(context.SampleRateF / 2));
        }
        int destIndex = quantumFrameOffset;
        int n = nonSilent;
        if (startFrameOffset > 0)
        {
            ++destIndex;
            --n;
            virtualReadIndex += (1 - startFrameOffset) * freq * rateScale;
        }
        else if (startFrameOffset < 0)
        {
            virtualReadIndex = -startFrameOffset * freq * rateScale;
        }
        var dest = output.Channel(0).Mutable.AsSpan(destIndex, n);
        if (sampleAccurate)
            virtualReadIndex = ProcessARate(n, dest, virtualReadIndex, _phaseIncrements);
        else
            virtualReadIndex = ProcessKRate(n, dest, virtualReadIndex, wave);
        _virtualReadIndex = virtualReadIndex;
        output.ClearSilentFlag();
    }

    private static float DoInterpolation(double virtualReadIndex, float incr, uint mask, float tableFactor, float[] lower, float[] higher)
    {
        double sampleLower = 0, sampleHigher = 0;
        uint r0 = (uint)virtualReadIndex;
        if (incr >= Interpolate2Point)
        {
            uint r2 = r0 + 1;
            r0 &= mask;
            r2 &= mask;
            float s1l = lower[r0], s2l = lower[r2], s1h = higher[r0], s2h = higher[r2];
            double f = (float)virtualReadIndex - r0;
            sampleHigher = (1 - f) * s1h + f * s2h;
            sampleLower = (1 - f) * s1l + f * s2l;
        }
        else if (incr >= Interpolate3Point)
        {
            uint i0 = (r0 - 1) & mask, i1 = r0 & mask, i2 = (r0 + 1) & mask;
            double t = virtualReadIndex - r0;
            double a0 = 0.5 * t * (t - 1), a1 = 1 - t * t, a2 = 0.5 * t * (t + 1);
            sampleLower += a0 * lower[i0];
            sampleHigher += a0 * higher[i0];
            sampleLower += a1 * lower[i1];
            sampleHigher += a1 * higher[i1];
            sampleLower += a2 * lower[i2];
            sampleHigher += a2 * higher[i2];
        }
        else
        {
            uint i0 = (r0 - 2) & mask, i1 = (r0 - 1) & mask, i2 = r0 & mask, i3 = (r0 + 1) & mask, i4 = (r0 + 2) & mask;
            double t = virtualReadIndex - r0, t2 = t * t;
            double a0 = t * (t2 - 1) * (t - 2) / 24;
            double a1 = -t * (t - 1) * (t2 - 4) / 6;
            double a2 = (t2 - 1) * (t2 - 4) / 4;
            double a3 = -t * (t + 1) * (t2 - 4) / 6;
            double a4 = t * (t2 - 1) * (t + 2) / 24;
            sampleLower += a0 * lower[i0];
            sampleHigher += a0 * higher[i0];
            sampleLower += a1 * lower[i1];
            sampleHigher += a1 * higher[i1];
            sampleLower += a2 * lower[i2];
            sampleHigher += a2 * higher[i2];
            sampleLower += a3 * lower[i3];
            sampleHigher += a3 * higher[i3];
            sampleLower += a4 * lower[i4];
            sampleHigher += a4 * higher[i4];
        }
        float sample = (float)((1 - tableFactor) * sampleHigher + tableFactor * sampleLower);
        return sample;
    }

    // NEON helpers (Chrome's arm64 kernels: float lanes, truncating conversions).
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float WrapVirtualIndexVector(float x, float waveSize, float invWaveSize)
    {
        float r = x * invWaveSize;
        int f = (int)r;                       // vcvtq_s32_f32 (truncate)
        if (r < (float)f)
            f -= 1;             // floor for negatives
        return x - (float)f * waveSize;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint CvtU32(float x) => x <= 0 ? 0u : x >= 4294967296f ? uint.MaxValue : (uint)x;   // vcvtq_u32_f32 (saturating)

    private unsafe double ProcessKRate(int n, Span<float> dest, double virtualReadIndex, PeriodicWave wave)
    {
        int waveSize = wave.WaveSize;
        double invWaveSize = 1.0 / waveSize;
        uint mask = (uint)(waveSize - 1);
        float freq = frequency.FinalValue();
        float detuneScale = DetuneToFrequencyMultiplier(detune.FinalValue());
        freq *= detuneScale;
        freq = ClampFrequency(freq, (float)(context.SampleRateF / 2));
        wave.WaveDataForFundamentalFrequency(freq, out var lower, out var higher, out float tableFactor);
        float rateScale = wave.RateScale;
        float incr = freq * rateScale;
        if (incr >= Interpolate2Point)
        {
            // ProcessKRateVector (NEON): float phase, 4 lanes, wrap per step.
            float vWave = waveSize;
            float vInv = 1.0f / waveSize;
            float vIncr = 4 * incr;
            float flt = (float)virtualReadIndex;
            float v0 = WrapVirtualIndexVector(flt + 0 * incr, vWave, vInv);
            float v1 = WrapVirtualIndexVector(flt + 1 * incr, vWave, vInv);
            float v2 = WrapVirtualIndexVector(flt + 2 * incr, vWave, vInv);
            float v3 = WrapVirtualIndexVector(flt + 3 * incr, vWave, vInv);
            int k = 0;
            int loops = n / 4;
            // KLane + WrapVirtualIndexVector written out over pinned pointers: Debug builds don't inline.
            float* lane = stackalloc float[4];
            lane[0] = v0;
            lane[1] = v1;
            lane[2] = v2;
            lane[3] = v3;
            fixed (float* d = dest, lo = lower, hi = higher)
                for (int loop = 0; loop < loops; loop++, k += 4)
                    for (int m = 0; m < 4; m++)
                    {
                        float v = lane[m];
                        uint r0 = (v <= 0 ? 0u : v >= 4294967296f ? uint.MaxValue : (uint)v) & mask;
                        uint r1 = (r0 + 1) & mask;
                        float f = v - (float)r0;
                        float sh = hi[r0] + f * (hi[r1] - hi[r0]);
                        float sl = lo[r0] + f * (lo[r1] - lo[r0]);
                        d[k + m] = sh + tableFactor * (sl - sh);
                        float x = v + vIncr;
                        float r = x * vInv;
                        int fl = (int)r;
                        if (r < (float)fl)
                            fl -= 1;
                        lane[m] = x - (float)fl * vWave;
                    }
            double vIndex = virtualReadIndex;
            vIndex += (float)k * incr;
            vIndex -= Math.Floor(vIndex * invWaveSize) * waveSize;
            if (k < n)
            {
                // ProcessKRateScalar
                for (int j = k; j < n; j++)
                {
                    uint r0 = (uint)vIndex & mask;
                    uint r1 = (r0 + 1) & mask;
                    float s1l = lower[r0], s2l = lower[r1], s1h = higher[r0], s2h = higher[r1];
                    float f = (float)vIndex - r0;
                    float sh = s1h + f * (s2h - s1h);
                    float sl = s1l + f * (s2l - s1l);
                    dest[j] = sh + tableFactor * (sl - sh);
                    vIndex += incr;
                    vIndex -= Math.Floor(vIndex * invWaveSize) * waveSize;
                }
            }
            virtualReadIndex += (float)n * incr;
            virtualReadIndex -= Math.Floor(virtualReadIndex * invWaveSize) * waveSize;
        }
        else
        {
            float aincr = MathF.Abs(incr);
            for (int k = 0; k < n; k++)
            {
                dest[k] = DoInterpolation(virtualReadIndex, aincr, mask, tableFactor, lower, higher);
                virtualReadIndex += incr;
                virtualReadIndex -= Math.Floor(virtualReadIndex * invWaveSize) * waveSize;
            }
        }
        return virtualReadIndex;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float KLane(float v, uint mask, float[] lower, float[] higher, float tableFactor)
    {
        uint r0 = CvtU32(v) & mask;
        uint r1 = (r0 + 1) & mask;
        float f = v - (float)r0;
        float sh = higher[r0] + f * (higher[r1] - higher[r0]);
        float sl = lower[r0] + f * (lower[r1] - lower[r0]);
        return sh + tableFactor * (sl - sh);
    }

    private double ProcessARate(int n, Span<float> dest, double virtualReadIndex, float[] phaseIncrements)
    {
        var wave = _wave!;
        float rateScale = wave.RateScale;
        float invRateScale = 1 / rateScale;
        int waveSize = wave.WaveSize;
        double invWaveSize = 1.0 / waveSize;
        uint mask = (uint)(waveSize - 1);
        // phase increments are indexed from the start of the quantum buffer, as in Chrome (the
        // destination span already starts at the offset).
        int k = 0;
        int loops = n / 4;
        var tf = _tf4;
        var lowers = _lowers4;
        var highers = _highers4;
        Span<double> vi = stackalloc double[4];
        for (int loop = 0; loop < loops; loop++, k += 4)
        {
            bool big = true;
            for (int m = 0; m < 4; m++)
            {
                float pi = phaseIncrements[k + m];
                big = big && MathF.Abs(pi) >= Interpolate2Point;
                float f = invRateScale * pi;
                wave.WaveDataForFundamentalFrequency4(f, out lowers[m], out highers[m], out tf[m]);
            }
            if (big)
            {
                // ProcessARateVectorKernel (NEON)
                double i0 = phaseIncrements[k];
                double i1 = i0 + phaseIncrements[k + 1];
                double i2 = i1 + phaseIncrements[k + 2];
                double i3 = i2 + phaseIncrements[k + 3];
                vi[0] = Wrap(virtualReadIndex, waveSize, invWaveSize);
                vi[1] = Wrap(virtualReadIndex + i0, waveSize, invWaveSize);
                vi[2] = Wrap(virtualReadIndex + i1, waveSize, invWaveSize);
                vi[3] = Wrap(virtualReadIndex + i2, waveSize, invWaveSize);
                float vWave = waveSize, vInv = (float)invWaveSize;
                for (int m = 0; m < 4; m++)
                {
                    float v = WrapVirtualIndexVector((float)vi[m], vWave, vInv);
                    uint r0 = CvtU32(v) & mask;
                    uint r1 = (r0 + 1) & mask;
                    var lo = lowers[m];
                    var hi = highers[m];
                    float f = v - (float)r0;
                    float sh = hi[r0] + f * (hi[r1] - hi[r0]);
                    float sl = lo[r0] + f * (lo[r1] - lo[r0]);
                    dest[k + m] = sh + tf[m] * (sl - sh);
                }
                virtualReadIndex = Wrap(virtualReadIndex + i3, waveSize, invWaveSize);
            }
            else
            {
                for (int m = 0; m < 4; m++)
                {
                    dest[k + m] = DoInterpolation(virtualReadIndex, MathF.Abs(phaseIncrements[k + m]), mask, tf[m], lowers[m], highers[m]);
                    virtualReadIndex += phaseIncrements[k + m];
                    virtualReadIndex -= Math.Floor(virtualReadIndex * invWaveSize) * waveSize;
                }
            }
        }
        // ProcessARateScalar
        for (int m = k; m < n; m++)
        {
            float incr = phaseIncrements[m];
            float f = invRateScale * incr;
            wave.WaveDataForFundamentalFrequency(f, out var lo, out var hi, out float tfs);
            dest[m] = DoInterpolation(virtualReadIndex, MathF.Abs(incr), mask, tfs, lo, hi);
            virtualReadIndex += incr;
            virtualReadIndex -= Math.Floor(virtualReadIndex * invWaveSize) * waveSize;
        }
        return virtualReadIndex;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double Wrap(double v, int size, double inv) => v - Math.Floor(v * inv) * size;
}
