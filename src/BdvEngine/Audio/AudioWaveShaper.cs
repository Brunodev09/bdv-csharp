namespace BdvEngine;

/// <summary>
/// [wyrdmark-audio] Web Audio's <c>WaveShaperNode</c> as a stage of the native mixer (<see cref="SpatialAudio.MasterShaper"/>,
/// after the master compressor — WYRDMARK's master bus is gain → DynamicsCompressor → WaveShaper soft clip). The curve is
/// read exactly as Chrome's <c>WaveShaperDSPKernel::ProcessCurve</c> reads it (v = (N − 1)·(x + 1)/2, linear interpolation
/// between neighbours, the end values beyond ±1); <see cref="Oversample"/> 2 or 4 runs the curve at 2× / 4× the rate between a
/// half-band up-sampler and down-sampler (windowed-sinc FIR, 63 taps per 2× stage) like the node's '2x' / '4x' — the
/// aliasing of a non-linear curve folds back far less. Allocation-free while it runs; set the curve on any thread (the
/// mixer picks the new array at the next block).
/// <code>
/// var curve = new float[2048]; for (int i = 0; i &lt; 2048; i++) { float x = i / 2047f * 2 - 1, a = MathF.Abs(x); curve[i] = a &lt; 0.8f ? x : MathF.Sign(x) * (0.8f + 0.2f * MathF.Tanh((a - 0.8f) / 0.2f)); }
/// mixer.MasterShaper = new AudioWaveShaper { Curve = curve, Oversample = 2 };
/// </code>
/// Gate: <c>tools/check_audio_wyrdmark.cs</c> (identity below the knee to float rounding, the curve law, the oversampled path's
/// passband and its aliasing vs the plain curve, 0 bytes per block).
/// </summary>
public sealed class AudioWaveShaper
{
    /// <summary>The transfer curve over x ∈ [−1, 1] (null or fewer than 2 points: pass-through).</summary>
    public volatile float[]? Curve;
    /// <summary>1 (none), 2 or 4 — Web Audio's 'none' / '2x' / '4x'.</summary>
    public int Oversample = 1;
    public bool Enabled = true;

    private const int Taps = 63, Half = Taps / 2;
    private static readonly float[] Kernel = BuildKernel();
    // per channel, per 2× stage: up-sampler and down-sampler histories (ring of Taps at the higher rate)
    private readonly float[][] _upHist = { new float[Taps * 2], new float[Taps * 2], new float[Taps * 2], new float[Taps * 2] };
    private readonly float[][] _dnHist = { new float[Taps * 2], new float[Taps * 2], new float[Taps * 2], new float[Taps * 2] };
    private readonly int[] _upPos = new int[4], _dnPos = new int[4];
    private float[] _work = new float[SpatialAudio.BlockFrames * 4], _work2 = new float[SpatialAudio.BlockFrames * 4];

    /// <summary>Half-band low-pass at a quarter of the high rate (Blackman-windowed sinc, unity DC gain at the high rate).</summary>
    private static float[] BuildKernel()
    {
        var k = new float[Taps];
        double sum = 0;
        for (int i = 0; i < Taps; i++)
        {
            int n = i - Half;
            double s = n == 0 ? 0.5 : Math.Sin(Math.PI * n / 2) / (Math.PI * n);
            double w = 0.42 - 0.5 * Math.Cos(2 * Math.PI * i / (Taps - 1)) + 0.08 * Math.Cos(4 * Math.PI * i / (Taps - 1));
            k[i] = (float)(s * w);
            sum += k[i];
        }
        for (int i = 0; i < Taps; i++)
            k[i] = (float)(k[i] / sum);
        return k;
    }

    /// <summary>Chrome's curve read for one sample.</summary>
    public static float Shape(float[] curve, float x)
    {
        int n = curve.Length;
        float v = (n - 1) * 0.5f * (x + 1);
        if (!(v > 0))
            return curve[0];          // (NaN → the first value, as Chrome)
        if (v >= n - 1)
            return curve[n - 1];
        int k = (int)v;
        float f = v - k;
        return (1 - f) * curve[k] + f * curve[k + 1];
    }

    /// <summary>Shape <paramref name="frames"/> frames of <paramref name="x"/> in place (channel <paramref name="ch"/> 0 or 1).</summary>
    public void Process(float[] x, int frames, int ch)
    {
        var curve = Curve;
        if (!Enabled || curve == null || curve.Length < 2)
            return;
        int os = Oversample >= 4 ? 4 : Oversample >= 2 ? 2 : 1;
        if (os == 1)
        {
            for (int i = 0; i < frames; i++)
                x[i] = Shape(curve, x[i]);
            return;
        }
        if (_work.Length < frames * os)
        {
            _work = new float[frames * os];
            _work2 = new float[frames * os];
        }   // (only if a block grew)
        // up: 1× → 2× (→ 4×)
        Up(x, frames, _work, ch * 2 + 0);
        int n = frames * 2;
        if (os == 4)
        {
            Up(_work, n, _work2, ch * 2 + 1);
            (_work, _work2) = (_work2, _work);
            n *= 2;
        }
        for (int i = 0; i < n; i++)
            _work[i] = Shape(curve, _work[i]);
        // down: (4× →) 2× → 1×
        if (os == 4)
        {
            Down(_work, n, _work2, ch * 2 + 1);
            (_work, _work2) = (_work2, _work);
            n /= 2;
        }
        Down(_work, n, x, ch * 2 + 0);
    }

    /// <summary>Zero-stuff to twice the rate and low-pass (gain 2 to keep the level).</summary>
    private void Up(float[] src, int frames, float[] dst, int s)
    {
        var h = _upHist[s];
        int p = _upPos[s];
        for (int i = 0; i < frames * 2; i++)
        {
            float v = (i & 1) == 0 ? src[i >> 1] * 2f : 0f;
            h[p] = v;
            h[p + Taps] = v;
            if (++p == Taps)
                p = 0;
            float acc = 0;
            for (int t = 0; t < Taps; t++)
                acc += Kernel[t] * h[p + t];
            dst[i] = acc;
        }
        _upPos[s] = p;
    }
    /// <summary>Low-pass and keep every second sample.</summary>
    private void Down(float[] src, int frames, float[] dst, int s)
    {
        var h = _dnHist[s];
        int p = _dnPos[s];
        for (int i = 0; i < frames; i++)
        {
            float v = src[i];
            h[p] = v;
            h[p + Taps] = v;
            if (++p == Taps)
                p = 0;
            if ((i & 1) == 1)
            {
                float acc = 0;
                for (int t = 0; t < Taps; t++)
                    acc += Kernel[t] * h[p + t];
                dst[i >> 1] = acc;
            }
        }
        _dnPos[s] = p;
    }

    /// <summary>Delay the oversampled path adds (frames at the base rate): what a sample-aligned comparison shifts by.</summary>
    public int Latency => Oversample >= 4 ? Half + Half / 2 : Oversample >= 2 ? Half : 0;

    public void Reset()
    {
        foreach (var a in _upHist)
            Array.Clear(a);
        foreach (var a in _dnHist)
            Array.Clear(a);
        Array.Clear(_upPos);
        Array.Clear(_dnPos);
    }
}
