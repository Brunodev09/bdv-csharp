using System.Numerics;

namespace BdvEngine;

/// <summary>
/// The native spatial mixer's HRTF: the IRCAM LISTEN composite set (the measured heads Chrome's PannerNode uses —
/// 24 azimuths × 10 elevations, 44.1 kHz) converted once for the output rate into minimum-phase HRIRs (cepstral
/// folding, magnitude kept exactly) plus a separate interaural time difference per ear. A direction is rendered from
/// the four surrounding measurements, blended bilinearly — HRIRs and delays both — so a moving source glides
/// continuously instead of stepping through nearest kernels with crossfades (Chrome's 1.875° steps / 43 ms fades).
/// Minimum phase also makes the filters short: <see cref="Taps"/> taps (192 at 48 kHz, 4 ms) hold ≥ 99.4 % of every response's
/// energy, so a voice's HRTF is a short SIMD FIR per ear.
/// </summary>
public sealed class HrtfSet
{
    /// <summary>Taps per minimum-phase HRIR at <see cref="SampleRate"/>.</summary>
    public readonly int Taps;
    public readonly int SampleRate;
    /// <summary>Longest interaural delay in the set (samples), for delay-line sizing.</summary>
    public readonly float MaxDelay;
    /// <summary>Energy the truncated minimum-phase filters keep, worst case over the set (1 = all).</summary>
    public readonly float EnergyKept;
    /// <summary>Median energy kept over the set.</summary>
    public readonly float MedianEnergyKept;

    private const int Az = 24, El = 10, AzStep = 15, ElStep = 15, MinEl = -45;
    private static readonly int[] MaxElevationForAzimuth =
        { 90, 45, 60, 45, 75, 45, 60, 45, 75, 45, 60, 45, 75, 45, 60, 45, 75, 45, 60, 45, 75, 45, 60, 45 };
    private static readonly int[] ElevationIndexTable = { 0, 15, 30, 45, 60, 75, 90, 315, 330, 345 };
    // [el * Az + az] → taps (left / right), delays
    private readonly float[] _l, _r;
    private readonly float[] _dl, _dr;

    private static readonly Dictionary<(int, int), HrtfSet> _cache = new();

    /// <summary>The set for an output rate (built once per rate, ~20 ms, then shared).</summary>
    public static HrtfSet For(int sampleRate, int taps = 0)
    {
        if (taps <= 0)
            taps = sampleRate > 50000 ? 384 : 192;   // ≥ 99.4 % of every response's energy (median 99.94 %)
        lock (_cache)
        {
            if (!_cache.TryGetValue((sampleRate, taps), out var s))
                _cache[(sampleRate, taps)] = s = new HrtfSet(sampleRate, taps);
            return s;
        }
    }

    private HrtfSet(int sampleRate, int taps)
    {
        SampleRate = sampleRate;
        Taps = taps;
        _l = new float[Az * El * taps];
        _r = new float[Az * El * taps];
        _dl = new float[Az * El];
        _dr = new float[Az * El];
        var comp = HrtfDatabase.Composite();
        const int nfft = 4096;   // long enough that the folded cepstrum doesn't alias
        var fft = new ComplexFft(nfft);
        var re = new double[nfft];
        var im = new double[nfft];
        float minDelay = float.MaxValue, maxDelay = 0, worstKept = 1;
        var keptAll = new List<float>();
        var delays = new float[Az * El * 2];
        for (int e = 0; e < El; e++)
            for (int a = 0; a < Az; a++)
            {
                int elevation = MinEl + e * ElStep;
                int actual = Math.Min(elevation, MaxElevationForAzimuth[a]);
                int pos = actual < 0 ? actual + 360 : actual;
                int index = a * El + Array.IndexOf(ElevationIndexTable, pos);
                for (int ear = 0; ear < 2; ear++)
                {
                    var ir = comp[ear].AsSpan(index * 256, 256).ToArray();
                    if (sampleRate != 44100)
                        ir = Resample(ir, 44100, sampleRate);
                    float delay = OnsetDelay(ir);
                    var mp = MinimumPhase(ir, fft, re, im, nfft, taps, out float kept);
                    worstKept = Math.Min(worstKept, kept);
                    keptAll.Add(kept);
                    mp.CopyTo((ear == 0 ? _l : _r).AsSpan((e * Az + a) * taps, taps));
                    delays[(e * Az + a) * 2 + ear] = delay;
                    minDelay = Math.Min(minDelay, delay);
                }
            }
        for (int i = 0; i < Az * El; i++)
        {
            _dl[i] = delays[i * 2] - minDelay;
            _dr[i] = delays[i * 2 + 1] - minDelay;
            maxDelay = Math.Max(maxDelay, Math.Max(_dl[i], _dr[i]));
        }
        MaxDelay = maxDelay;
        EnergyKept = worstKept;
        keptAll.Sort();
        MedianEnergyKept = keptAll[keptAll.Count / 2];
    }

    /// <summary>Windowed-sinc resampling (64 taps, Kaiser β=8) of a short response — an offline, quality path.</summary>
    private static float[] Resample(float[] x, int from, int to)
    {
        double ratio = (double)to / from;
        int n = (int)Math.Ceiling(x.Length * ratio);
        var y = new float[n];
        double cutoff = Math.Min(1.0, ratio) * 0.97;
        const int half = 32;
        double I0(double v)
        {
            double s = 1, t = 1;
            for (int k = 1; k < 30; k++)
            {
                t *= v * v / (4 * k * k);
                s += t;
            }
            return s;
        }
        double i0b = I0(8.0);
        for (int j = 0; j < n; j++)
        {
            double t = j / ratio;
            int c = (int)Math.Floor(t);
            double acc = 0;
            for (int k = c - half + 1; k <= c + half; k++)
            {
                if (k < 0 || k >= x.Length)
                    continue;
                double d = t - k;
                double s = d == 0 ? cutoff : Math.Sin(Math.PI * cutoff * d) / (Math.PI * d);
                double w = Math.Abs(d) >= half ? 0 : I0(8.0 * Math.Sqrt(1 - (d / half) * (d / half))) / i0b;
                acc += x[k] * s * w;
            }
            y[j] = (float)acc;
        }
        return y;
    }

    /// <summary>Sub-sample onset: where the response first reaches 20 % of its peak (linear interpolation).</summary>
    private static float OnsetDelay(float[] ir)
    {
        float peak = 0;
        foreach (var v in ir)
            peak = Math.Max(peak, Math.Abs(v));
        float th = peak * 0.2f;
        for (int i = 1; i < ir.Length; i++)
        {
            float a = Math.Abs(ir[i - 1]), b = Math.Abs(ir[i]);
            if (b >= th)
                return a >= th ? i - 1 : i - 1 + (th - a) / Math.Max(1e-12f, b - a);
        }
        return 0;
    }

    /// <summary>Minimum-phase version of <paramref name="ir"/> (real cepstrum, folded), truncated to
    /// <paramref name="taps"/> with a short raised-cosine fade.</summary>
    private static float[] MinimumPhase(float[] ir, ComplexFft fft, double[] re, double[] im, int n, int taps, out float kept)
    {
        Array.Clear(re);
        Array.Clear(im);
        for (int i = 0; i < ir.Length && i < n; i++)
            re[i] = ir[i];
        fft.Transform(re, im, inverse: false);
        double peak = 0;
        for (int k = 0; k < n; k++)
            peak = Math.Max(peak, re[k] * re[k] + im[k] * im[k]);
        double floor = Math.Sqrt(peak) * 1e-4;   // −80 dB: the band above the resampler's cut-off is empty, log(0) would ring
        for (int k = 0; k < n; k++)
        {
            re[k] = Math.Log(Math.Max(floor, Math.Sqrt(re[k] * re[k] + im[k] * im[k])));
            im[k] = 0;
        }
        fft.Transform(re, im, inverse: true);
        for (int k = 0; k < n; k++)
        {
            re[k] /= n;
            im[k] = 0;
        }
        for (int k = 1; k < n / 2; k++)
            re[k] *= 2;
        for (int k = n / 2 + 1; k < n; k++)
            re[k] = 0;
        fft.Transform(re, im, inverse: false);
        for (int k = 0; k < n; k++)
        {
            double m = Math.Exp(re[k]), p = im[k];
            re[k] = m * Math.Cos(p);
            im[k] = m * Math.Sin(p);
        }
        fft.Transform(re, im, inverse: true);
        double total = 0, inTaps = 0;
        for (int i = 0; i < n; i++)
        {
            double v = re[i] / n;
            total += v * v;
            if (i < taps)
                inTaps += v * v;
        }
        kept = (float)(inTaps / Math.Max(1e-30, total));
        var o = new float[taps];
        int fade = Math.Max(4, taps / 8);
        for (int i = 0; i < taps; i++)
        {
            double v = re[i] / n;
            if (i >= taps - fade)
                v *= 0.5 * (1 + Math.Cos(Math.PI * (i - (taps - fade) + 1) / (fade + 1)));
            o[i] = (float)v;
        }
        return o;
    }

    /// <summary>
    /// The HRIRs and delays for a direction: <paramref name="azimuth"/> in degrees (0 ahead, positive to the right),
    /// <paramref name="elevation"/> in degrees (positive up). Writes <see cref="Taps"/> taps per ear.
    /// </summary>
    public void Sample(float azimuth, float elevation, Span<float> left, Span<float> right, out float delayL, out float delayR)
    {
        // IRCAM azimuths increase to the left: measurement az = −azimuth
        float a = -azimuth;
        a %= 360f;
        if (a < 0)
            a += 360f;
        float fa = a / AzStep;
        int a0 = (int)fa;
        float ta = fa - a0;
        a0 %= Az;
        int a1 = (a0 + 1) % Az;
        float fe = (Math.Clamp(elevation, MinEl, 90f) - MinEl) / ElStep;
        int e0 = Math.Min((int)fe, El - 1);
        float te = fe - e0;
        int e1 = Math.Min(e0 + 1, El - 1);
        float w00 = (1 - ta) * (1 - te), w01 = ta * (1 - te), w10 = (1 - ta) * te, w11 = ta * te;
        int i00 = e0 * Az + a0, i01 = e0 * Az + a1, i10 = e1 * Az + a0, i11 = e1 * Az + a1;
        Blend(_l, i00, i01, i10, i11, w00, w01, w10, w11, left);
        Blend(_r, i00, i01, i10, i11, w00, w01, w10, w11, right);
        delayL = w00 * _dl[i00] + w01 * _dl[i01] + w10 * _dl[i10] + w11 * _dl[i11];
        delayR = w00 * _dr[i00] + w01 * _dr[i01] + w10 * _dr[i10] + w11 * _dr[i11];
    }

    private void Blend(float[] set, int i00, int i01, int i10, int i11, float w00, float w01, float w10, float w11, Span<float> dst)
    {
        int t = Taps;
        var s00 = set.AsSpan(i00 * t, t);
        var s01 = set.AsSpan(i01 * t, t);
        var s10 = set.AsSpan(i10 * t, t);
        var s11 = set.AsSpan(i11 * t, t);
        int i = 0;
        if (Vector.IsHardwareAccelerated)
        {
            int vw = Vector<float>.Count;
            var v00 = new Vector<float>(w00);
            var v01 = new Vector<float>(w01);
            var v10 = new Vector<float>(w10);
            var v11 = new Vector<float>(w11);
            for (; i + vw <= t; i += vw)
                Vector.FusedMultiplyAdd(new Vector<float>(s11.Slice(i)), v11, Vector.FusedMultiplyAdd(new Vector<float>(s10.Slice(i)), v10, Vector.FusedMultiplyAdd(new Vector<float>(s01.Slice(i)), v01, new Vector<float>(s00.Slice(i)) * v00))).CopyTo(dst.Slice(i));
        }
        for (; i < t; i++)
            dst[i] = MathF.FusedMultiplyAdd(s11[i], w11, MathF.FusedMultiplyAdd(s10[i], w10, MathF.FusedMultiplyAdd(s01[i], w01, s00[i] * w00)));
    }

    /// <summary>A measured (not blended) HRIR, for tests: grid indices.</summary>
    internal (float[] l, float[] r, float dl, float dr) Measured(int azIndex, int elIndex)
    {
        int i = elIndex * Az + azIndex;
        return (_l.AsSpan(i * Taps, Taps).ToArray(), _r.AsSpan(i * Taps, Taps).ToArray(), _dl[i], _dr[i]);
    }
}
