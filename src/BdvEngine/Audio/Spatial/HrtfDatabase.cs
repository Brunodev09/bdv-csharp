namespace BdvEngine;

// 2026-12-14 (engine refactor): the HRTF database is shared by the engine's native spatial audio (Audio/Spatial/HrtfSet.cs)
// and BdvEngine.WebCompat's PannerNode (WebAudio/Internal/HrtfPanner.cs), so it lives in the engine, next to the embedded
// IRCAM set it loads.

/// <summary>
/// Chrome's HRTF for <c>PannerNode.panningModel = 'HRTF'</c>: the IRCAM composite database (Blink's
/// <c>HRTFDatabase</c> / <c>HRTFElevation</c> / <c>HRTFKernel</c>) rebuilt for the context's sample rate — 10 raw
/// elevations (−45°…90°, nearest-lower), 24 raw azimuths interpolated 8× in the frequency domain (log magnitude,
/// unwrapped group delay) to 192 — and BdvEngine.WebCompat's <c>HrtfPanner</c>, Blink's <c>HRTFPanner</c>: per-ear FFT
/// convolution (latency fftSize/2), inter-aural delay lines with linear interpolation, and a ~43 ms crossfade between
/// two kernel sets whenever the azimuth index or elevation changes.
/// </summary>
internal sealed class HrtfDatabase
{
    public const int RawElevations = 10, MinElevation = -45, MaxElevation = 90, ElevationSpacing = 15;
    public const int RawAzimuths = 24, AzimuthSpacing = 15, AzimuthInterpolation = 8, Azimuths = RawAzimuths * AzimuthInterpolation;
    private const int ResponseFrames = 256;
    private const float ResponseRate = 44100;
    private static readonly int[] MaxElevationForAzimuth =
        { 90, 45, 60, 45, 75, 45, 60, 45, 75, 45, 60, 45, 75, 45, 60, 45, 75, 45, 60, 45, 75, 45, 60, 45 };
    private static readonly int[] ElevationIndexTable = { 0, 15, 30, 45, 60, 75, 90, 315, 330, 345 };

    public readonly float SampleRate;
    public readonly int FftSize;
    /// <summary>[elevation][azimuth] kernels per ear.</summary>
    public readonly Kernel[][] Left = new Kernel[RawElevations][], Right = new Kernel[RawElevations][];

    internal sealed class Kernel
    {
        public FftFrame Frame = null!;
        public float FrameDelay;
    }

    private static readonly Dictionary<float, HrtfDatabase> _cache = new();
    private static float[][]? _composite;

    private static readonly Dictionary<float, Task<HrtfDatabase>> _loading = new();

    /// <summary>The database for <paramref name="sampleRate"/> (built once, ~0.1–0.3 s, then shared). Blocks while it is built
    /// (waiting for a background build in flight): what an offline context does (Blink's WaitForHRTFDatabaseLoaderThreadCompletion).</summary>
    public static HrtfDatabase For(float sampleRate)
    {
        Task<HrtfDatabase>? pending;
        lock (_cache)
        {
            if (_cache.TryGetValue(sampleRate, out var db))
                return db;
            if (!_loading.TryGetValue(sampleRate, out pending))
            {
                _cache[sampleRate] = db = new HrtfDatabase(sampleRate);
                return db;
            }
        }
        return pending.GetAwaiter().GetResult();
    }

    /// <summary>[dom-text] Blink's <c>HRTFDatabaseLoader::CreateAndLoadAsynchronouslyIfNecessary</c>: start building the database
    /// for <paramref name="sampleRate"/> on a background thread (once per rate) — a realtime <see cref="AudioContext"/> does it
    /// when it is created, so the render thread never builds it.</summary>
    public static void LoadAsync(float sampleRate)
    {
        lock (_cache)
        {
            if (_cache.ContainsKey(sampleRate) || _loading.ContainsKey(sampleRate))
                return;
            _loading[sampleRate] = Task.Run(() =>
            {
                var db = new HrtfDatabase(sampleRate);
                lock (_cache)
                {
                    _cache[sampleRate] = db;
                    _loading.Remove(sampleRate);
                }
                return db;
            });
        }
    }

    /// <summary>[dom-text] The database when it is built, else null without waiting (Blink's <c>IsHRTFDatabaseLoaded</c>).</summary>
    public static HrtfDatabase? Loaded(float sampleRate)
    {
        lock (_cache)
            return _cache.TryGetValue(sampleRate, out var db) ? db : null;
    }

    /// <summary>The raw composite: 2 channels × 61440 frames (24 azimuths × 10 elevations × 256) at 44.1 kHz.</summary>
    internal static float[][] Composite()
    {
        if (_composite != null)
            return _composite;
        using var s = typeof(HrtfDatabase).Assembly.GetManifestResourceStream("BdvEngine.Hrtf.IrcamComposite.wav")
                      ?? throw new InvalidOperationException("HRTF resource missing");
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        var (pcm, _, ch) = BdvEngine.WavDecoder.DecodeFloat(ms.ToArray());
        int n = pcm.Length / ch;
        var c = new float[2][] { new float[n], new float[n] };
        for (int i = 0; i < n; i++)
        {
            c[0][i] = pcm[i * ch];
            c[1][i] = pcm[i * ch + 1];
        }
        return _composite = c;
    }

    /// <summary>Blink's <c>HRTFPanner::FftSizeForSampleRate</c>.</summary>
    public static int FftSizeFor(float sampleRate)
    {
        double resampled = 256 * (sampleRate / 44100.0);
        int analysis = 1 << (int)Math.Log2(resampled);   // (truncating: 48 kHz → 278.6 → 256 → FFT 512)
        return 2 * analysis;
    }

    private HrtfDatabase(float sampleRate)
    {
        SampleRate = sampleRate;
        FftSize = FftSizeFor(sampleRate);
        var comp = Composite();
        for (int e = 0; e < RawElevations; e++)
        {
            int elevation = MinElevation + e * ElevationSpacing;
            var kl = Left[e] = new Kernel[Azimuths];
            var kr = Right[e] = new Kernel[Azimuths];
            for (int raw = 0; raw < RawAzimuths; raw++)
            {
                int actual = Math.Min(elevation, MaxElevationForAzimuth[raw]);
                var (l, r) = KernelsFor(comp, raw * AzimuthSpacing, actual);
                kl[raw * AzimuthInterpolation] = l;
                kr[raw * AzimuthInterpolation] = r;
            }
            for (int i = 0; i < Azimuths; i += AzimuthInterpolation)
            {
                int j = (i + AzimuthInterpolation) % Azimuths;
                for (int jj = 1; jj < AzimuthInterpolation; jj++)
                {
                    float x = (float)jj / AzimuthInterpolation;
                    kl[i + jj] = Interpolated(kl[i], kl[j], x);
                    kr[i + jj] = Interpolated(kr[i], kr[j], x);
                }
            }
        }
    }

    private (Kernel, Kernel) KernelsFor(float[][] comp, int azimuth, int elevation)
    {
        int positive = elevation < 0 ? elevation + 360 : elevation;
        int ei = Array.IndexOf(ElevationIndexTable, positive);
        int index = azimuth / AzimuthSpacing * RawElevations + ei;
        int start = index * ResponseFrames;
        var l = comp[0].AsSpan(start, ResponseFrames).ToArray();
        var r = comp[1].AsSpan(start, ResponseFrames).ToArray();
        if (SampleRate != ResponseRate)
        {
            double ratio = ResponseRate / (double)SampleRate;
            l = new SincResampler(ratio).Process(l);
            r = new SincResampler(ratio).Process(r);
        }
        return (MakeKernel(l), MakeKernel(r));
    }

    private Kernel MakeKernel(float[] ir)
    {
        var k = new Kernel { FrameDelay = ExtractAverageGroupDelay(ir, FftSize / 2) };
        int truncated = Math.Min(ir.Length, FftSize / 2);
        int fade = (int)(SampleRate / 4410);
        if (fade < truncated)
            for (int i = truncated - fade; i < truncated; i++)
            {
                float x = 1.0f - (float)(i - (truncated - fade)) / fade;
                ir[i] *= x;
            }
        k.Frame = new FftFrame(FftSize);
        k.Frame.DoPaddedFFT(ir.AsSpan(0, truncated));
        k.Frame.TrimScratch();   // [perf-mem] a kernel only keeps its bins
        return k;
    }

    /// <summary>Blink's <c>ExtractAverageGroupDelay</c>: the IR's average group delay (minus 20 frames of
    /// headroom) is measured, removed from the IR in place, and returned. Needs an IR at least as long as the
    /// analysis FFT; shorter ones (other sample rates) keep their delay and report 0.</summary>
    private static float ExtractAverageGroupDelay(float[] ir, int analysisSize)
    {
        if (ir.Length < analysisSize)
            return 0;
        var f = new FftFrame(analysisSize);
        f.DoFFT(ir);
        float delay = (float)ExtractAverageGroupDelay(f);
        f.DoInverseFFT(ir);
        return delay;
    }

    private static double ExtractAverageGroupDelay(FftFrame f)
    {
        var re = f.Real;
        var im = f.Imag;
        double aveSum = 0, weightSum = 0, lastPhase = 0;
        int half = f.Size / 2;
        double samplePhaseDelay = 2.0 * Math.PI / f.Size;
        for (int i = 0; i < half; i++)
        {
            double mag = Math.Sqrt((double)re[i] * re[i] + (double)im[i] * im[i]);
            double phase = Math.Atan2(im[i], re[i]);
            double delta = phase - lastPhase;
            lastPhase = phase;
            if (delta < -Math.PI)
                delta += 2.0 * Math.PI;
            if (delta > Math.PI)
                delta -= 2.0 * Math.PI;
            aveSum += mag * delta;
            weightSum += mag;
        }
        double ave = aveSum / weightSum;
        double aveSampleDelay = -ave / samplePhaseDelay;
        if (aveSampleDelay > 20.0)
            aveSampleDelay -= 20.0;
        AddConstantGroupDelay(f, -aveSampleDelay);
        re[0] = 0f;
        return aveSampleDelay;
    }

    private static void AddConstantGroupDelay(FftFrame f, double sampleFrameDelay)
    {
        int half = f.Size / 2;
        var re = f.Real;
        var im = f.Imag;
        double phaseAdj = -sampleFrameDelay * (2.0 * Math.PI / f.Size);
        for (int i = 1; i < half; i++)
        {
            double mag = Math.Sqrt((double)re[i] * re[i] + (double)im[i] * im[i]);
            double phase = Math.Atan2(im[i], re[i]) + i * phaseAdj;
            re[i] = (float)(mag * Math.Cos(phase));
            im[i] = (float)(mag * Math.Sin(phase));
        }
    }

    private Kernel Interpolated(Kernel k1, Kernel k2, float x)
    {
        float delay = (1 - x) * k1.FrameDelay + x * k2.FrameDelay;
        var f = new FftFrame(FftSize);
        InterpolateFrequencyComponents(f, k1.Frame, k2.Frame, x);
        // the second half of the response must be zero (no circular aliasing in the convolver)
        var buf = new float[FftSize];
        f.DoInverseFFT(buf);
        Array.Clear(buf, FftSize / 2, FftSize / 2);
        f.DoFFT(buf);
        f.TrimScratch();   // [perf-mem]
        return new Kernel { Frame = f, FrameDelay = delay };
    }

    /// <summary>Blink's <c>FFTFrame::InterpolateFrequencyComponents</c>: magnitudes blended in dB (with a bias that
    /// keeps deep high-frequency notches), phase deltas blended and re-accumulated.</summary>
    private static void InterpolateFrequencyComponents(FftFrame dst, FftFrame f1, FftFrame f2, double interp)
    {
        var re = dst.Real;
        var im = dst.Imag;
        var re1 = f1.Real;
        var im1 = f1.Imag;
        var re2 = f2.Real;
        var im2 = f2.Imag;
        int n = dst.Size / 2;
        double s1base = 1.0 - interp, s2base = interp;
        double phaseAccum = 0, lastPhase1 = 0, lastPhase2 = 0;
        re[0] = (float)(s1base * re1[0] + s2base * re2[0]);
        im[0] = (float)(s1base * im1[0] + s2base * im2[0]);
        for (int i = 1; i < n; i++)
        {
            double mag1 = Math.Sqrt((double)re1[i] * re1[i] + (double)im1[i] * im1[i]);
            double mag2 = Math.Sqrt((double)re2[i] * re2[i] + (double)im2[i] * im2[i]);
            double mag1db = 20.0 * Math.Log10(mag1), mag2db = 20.0 * Math.Log10(mag2);
            double s1 = s1base, s2 = s2base;
            double magdbdiff = mag1db - mag2db;
            double threshold = i > 16 ? 5.0 : 2.0;
            if (magdbdiff < -threshold && mag1db < 0.0)
            {
                s1 = Math.Pow(s1, 0.75);
                s2 = 1.0 - s1;
            }
            else if (magdbdiff > threshold && mag2db < 0.0)
            {
                s2 = Math.Pow(s2, 0.75);
                s1 = 1.0 - s2;
            }
            double magdb = s1 * mag1db + s2 * mag2db;
            double mag = Math.Pow(10.0, 0.05 * magdb);
            double phase1 = Math.Atan2(im1[i], re1[i]), phase2 = Math.Atan2(im2[i], re2[i]);
            double dp1 = phase1 - lastPhase1, dp2 = phase2 - lastPhase2;
            lastPhase1 = phase1;
            lastPhase2 = phase2;
            if (dp1 > Math.PI)
                dp1 -= 2.0 * Math.PI;
            if (dp1 < -Math.PI)
                dp1 += 2.0 * Math.PI;
            if (dp2 > Math.PI)
                dp2 -= 2.0 * Math.PI;
            if (dp2 < -Math.PI)
                dp2 += 2.0 * Math.PI;
            double blend;
            if (dp1 - dp2 > Math.PI)
                blend = s1 * dp1 + s2 * (2.0 * Math.PI + dp2);
            else if (dp2 - dp1 > Math.PI)
                blend = s1 * (2.0 * Math.PI + dp1) + s2 * dp2;
            else
                blend = s1 * dp1 + s2 * dp2;
            phaseAccum += blend;
            if (phaseAccum > Math.PI)
                phaseAccum -= 2.0 * Math.PI;
            if (phaseAccum < -Math.PI)
                phaseAccum += 2.0 * Math.PI;
            re[i] = (float)(mag * Math.Cos(phaseAccum));
            im[i] = (float)(mag * Math.Sin(phaseAccum));
        }
    }

    /// <summary>Kernels and (azimuth-interpolated) delays for an azimuth index / blend and an elevation in degrees.</summary>
    public void GetKernels(double azimuthBlend, int azimuthIndex, double elevation, out Kernel kl, out Kernel kr, out double delayL, out double delayR)
    {
        elevation = Math.Clamp(elevation, MinElevation, MaxElevation);
        int ei = (int)((elevation - MinElevation) / ElevationSpacing);
        var L = Left[ei];
        var R = Right[ei];
        kl = L[azimuthIndex];
        kr = R[azimuthIndex];
        int i2 = (azimuthIndex + 1) % Azimuths;
        delayL = (1.0 - azimuthBlend) * kl.FrameDelay + azimuthBlend * L[i2].FrameDelay;
        delayR = (1.0 - azimuthBlend) * kr.FrameDelay + azimuthBlend * R[i2].FrameDelay;
    }
}
