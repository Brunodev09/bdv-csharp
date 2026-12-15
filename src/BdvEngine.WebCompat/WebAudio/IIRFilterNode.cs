using BdvEngine.WebAudio.Internal;

namespace BdvEngine.WebAudio;

public sealed class IIRFilterOptions : AudioNodeOptions
{
    public double[] feedforward = Array.Empty<double>();
    public double[] feedback = Array.Empty<double>();
}

/// <summary>
/// WebAudio <c>IIRFilterNode</c> — a port of Chrome's <c>IIRFilterHandler</c> / <c>IIRFilter</c>: a general
/// IIR filter (up to 20 feedforward and 20 feedback coefficients, normalised by <c>feedback[0]</c>), Direct
/// Form I in double precision with Chrome's 32-entry circular history, one kernel per input channel (a change
/// of channel count starts fresh kernels), Chrome's tail time (the impulse response's last 128-frame block
/// above 1/32768, up to 10 s; 10 s for an unstable filter) and <c>getFrequencyResponse</c>.
/// <code>var hp = ctx.createIIRFilter(new[] { 0.9, -0.9 }, new[] { 1.0, -0.8 });   // a one-pole DC blocker
/// src.connect(hp).connect(ctx.destination);</code>
/// </summary>
public sealed class IIRFilterNode : AudioNode
{
    internal const int MaxCoefficients = 20;   // IIRFilter::kMaxOrder + 1
    private readonly double[] _feedforward, _feedback;
    private readonly IIRKernel _response;
    private IIRKernel[] _kernels;
    private readonly double _tailTime;
    private readonly float _nyquist;

    public IIRFilterNode(BaseAudioContext context, IIRFilterOptions options) : base(context, 1, 1)
    {
        if (options == null)
            throw new AudioException("TypeError", "IIRFilterNode needs feedforward and feedback coefficients");
        var ff = options.feedforward ?? Array.Empty<double>();
        var fb = options.feedback ?? Array.Empty<double>();
        if (fb.Length == 0 || fb.Length > MaxCoefficients)
            throw new AudioException("NotSupportedError", $"The number of feedback coefficients provided ({fb.Length}) is outside the range [1, {MaxCoefficients}].");
        if (ff.Length == 0 || ff.Length > MaxCoefficients)
            throw new AudioException("NotSupportedError", $"The number of feedforward coefficients provided ({ff.Length}) is outside the range [1, {MaxCoefficients}].");
        if (fb[0] == 0)
            throw new AudioException("InvalidStateError", "First feedback coefficient cannot be zero.");
        if (Array.TrueForAll(ff, k => k == 0))
            throw new AudioException("InvalidStateError", "At least one feedforward coefficient must be non-zero.");
        bool stable = IsFilterStable(fb);
        if (!stable)
            Console.WriteLine($"[webaudio] Unstable IIRFilter with feedback coefficients: [{string.Join(", ", fb)}]");

        _feedforward = (double[])ff.Clone();
        _feedback = (double[])fb.Clone();
        if (fb[0] != 1)
        {
            double scale = fb[0];
            for (int k = 1; k < _feedback.Length; k++)
                _feedback[k] /= scale;
            for (int k = 0; k < _feedforward.Length; k++)
                _feedforward[k] /= scale;
            _feedback[0] = 1;
        }
        _nyquist = (float)(0.5 * context.SampleRateF);
        _response = new IIRKernel(_feedforward, _feedback);
        _tailTime = _response.TailTime(context.SampleRateF, stable, BaseAudioContext.RenderQuantumFrames);
        _kernels = new[] { new IIRKernel(_feedforward, _feedback) };
        ApplyNodeOptions(options);
    }

    /// <summary>Chrome's IsFilterStable: the reflection coefficients (step-down recursion) all inside the unit circle.</summary>
    private static bool IsFilterStable(double[] feedback)
    {
        var coef = (double[])feedback.Clone();
        int order = coef.Length - 1;
        if (coef[0] != 1)
        {
            for (int m = 1; m <= order; m++)
                coef[m] /= coef[0];
            coef[0] = 1;
        }
        var work = new double[order + 1];
        for (int n = order; n >= 1; n--)
        {
            double k = coef[n];
            if (Math.Abs(k) >= 1)
                return false;
            double factor = 1 - k * k;
            for (int m = 0; m <= n; m++)
                work[m] = (coef[m] - k * coef[n - m]) / factor;
            (coef, work) = (work, coef);
        }
        return true;
    }

    internal override bool RequiresTailProcessing => true;
    internal override double TailTime => _tailTime;

    internal override void CheckNumberOfChannelsForInput(AudioNodeInput input)
    {
        int n = input.NumberOfChannels;
        if (n != Outputs[0].NumberOfChannels || _kernels.Length != n)
        {
            Outputs[0].SetNumberOfChannels(n);
            _kernels = new IIRKernel[n];
            for (int i = 0; i < n; i++)
                _kernels[i] = new IIRKernel(_feedforward, _feedback);
        }
        base.CheckNumberOfChannelsForInput(input);
    }

    internal override void Process(int frames)
    {
        var dest = Outputs[0].Bus;
        var src = Inputs[0].Bus;
        if (!Inputs[0].IsConnected)
            src.Zero();
        for (int i = 0; i < _kernels.Length && i < dest.NumberOfChannels; i++)
            _kernels[i].Process(src.Channel(Math.Min(i, src.NumberOfChannels - 1)).Data, dest.Channel(i).Mutable, frames);
    }

    /// <summary><c>getFrequencyResponse(frequencyHz, magResponse, phaseResponse)</c> (all the same length).</summary>
    public void getFrequencyResponse(float[] frequencyHz, float[] magResponse, float[] phaseResponse)
    {
        int n = frequencyHz.Length;
        if (magResponse.Length != n)
            throw new AudioException("InvalidAccessError", $"The magResponse length provided ({magResponse.Length}) is outside the range [{n}, {n}].");
        if (phaseResponse.Length != n)
            throw new AudioException("InvalidAccessError", $"The phaseResponse length provided ({phaseResponse.Length}) is outside the range [{n}, {n}].");
        if (n == 0)
            return;
        var f = new float[n];
        for (int k = 0; k < n; k++)
            f[k] = frequencyHz[k] / _nyquist;
        _response.GetFrequencyResponse(f, magResponse, phaseResponse);
    }

    public void getFrequencyResponse(BdvEngine.Three.Float32Array frequencyHz, BdvEngine.Three.Float32Array magResponse, BdvEngine.Three.Float32Array phaseResponse)
        => getFrequencyResponse(frequencyHz.array, magResponse.array, phaseResponse.array);
}

/// <summary>Chrome's <c>IIRFilter</c> (platform/audio/iir_filter.cc).</summary>
internal sealed unsafe class IIRKernel
{
    private const int BufferLength = 32;
    private readonly double[] _ff, _fb;
    private readonly double[] _x = new double[BufferLength], _y = new double[BufferLength];
    private int _index;

    public IIRKernel(double[] feedforward, double[] feedback)
    {
        _ff = feedforward;
        _fb = feedback;
    }

    public void Reset()
    {
        Array.Clear(_x);
        Array.Clear(_y);
        _index = 0;
    }

    public void Process(float[] source, float[] dest, int frames)
    {
        int fbLen = _fb.Length, ffLen = _ff.Length, minLen = Math.Min(fbLen, ffLen);
        int idx = _index;
        fixed (double* ff = _ff, fb = _fb, xb = _x, yb = _y)
        fixed (float* s = source, d = dest)
        {
            for (int n = 0; n < frames; n++)
            {
                double yn = ff[0] * s[n];
                for (int k = 1; k < minLen; k++)
                {
                    int m = (idx - k) & (BufferLength - 1);
                    yn += ff[k] * xb[m];
                    yn -= fb[k] * yb[m];
                }
                for (int k = minLen; k < ffLen; k++)
                    yn += ff[k] * xb[(idx - k) & (BufferLength - 1)];
                for (int k = minLen; k < fbLen; k++)
                    yn -= fb[k] * yb[(idx - k) & (BufferLength - 1)];
                xb[idx] = s[n];
                yb[idx] = yn;
                idx = (idx + 1) & (BufferLength - 1);
                d[n] = (float)yn;
            }
        }
        _index = idx;
    }

    public double TailTime(double sampleRate, bool stable, int quantum)
    {
        const double MaxTailTime = 10;
        const float MaxTailAmplitude = 1 / 32768.0f;
        if (!stable)
            return MaxTailTime;
        int blocks = (int)Math.Ceiling(sampleRate * MaxTailTime / quantum);
        var input = new float[quantum];
        var output = new float[quantum];
        var magnitudes = new float[blocks];
        input[0] = 1;
        Process(input, output, quantum);
        magnitudes[0] = MaxMagnitude(output);
        input[0] = 0;
        for (int k = 1; k < blocks; k++)
        {
            Process(input, output, quantum);
            magnitudes[k] = MaxMagnitude(output);
        }
        Reset();
        int index = blocks - 1;
        for (int k = index; k >= 0; k--)
            if (magnitudes[k] > MaxTailAmplitude)
            {
                index = k;
                break;
            }
        return (index + 1) * quantum / sampleRate;
    }

    private static float MaxMagnitude(float[] v)
    {
        if (Accelerate.Use)
        fixed (float* p = v)
            return Accelerate.Maxmgv(p, v.Length);
        float m = 0;
        foreach (float x in v)
        {
            float a = Math.Abs(x);
            if (a > m)
                m = a;
        }
        return m;
    }

    public void GetFrequencyResponse(float[] frequency, float[] mag, float[] phase)
    {
        for (int k = 0; k < frequency.Length; k++)
        {
            if (frequency[k] < 0 || frequency[k] > 1)
            {
                mag[k] = float.NaN;
                phase[k] = float.NaN;
                continue;
            }
            double omega = -Math.PI * frequency[k];
            double zr = Fdlibm.cos(omega), zi = Fdlibm.sin(omega);
            Horner(_ff, zr, zi, out double nr, out double ni);
            Horner(_fb, zr, zi, out double dr, out double di);
            LibcxxDivide(nr, ni, dr, di, out double rr, out double ri);
            mag[k] = (float)LibM.hypot(rr, ri);
            phase[k] = (float)Fdlibm.atan2(ri, rr);
        }
    }

    /// <summary>EvaluatePolynomial: Horner over the reversed coefficients, std::complex&lt;double&gt; arithmetic.</summary>
    private static void Horner(double[] coef, double zr, double zi, out double rr, out double ri)
    {
        rr = 0;
        ri = 0;
        for (int i = coef.Length - 1; i >= 0; i--)
        {
            double a = rr * zr - ri * zi;
            double b = rr * zi + ri * zr;
            rr = a + coef[i];
            ri = b + 0.0;   // + complex(c, 0): −0 becomes +0, as in C++
        }
    }

    /// <summary>libc++'s <c>operator/(complex, complex)</c> (logb/scalbn-scaled, as Chrome is built).</summary>
    private static void LibcxxDivide(double a, double b, double c, double d, out double x, out double y)
    {
        int ilogbw = 0;
        double logbw = LogB(Math.Max(Math.Abs(c), Math.Abs(d)));
        if (double.IsFinite(logbw))
        {
            ilogbw = (int)logbw;
            c = Math.ScaleB(c, -ilogbw);
            d = Math.ScaleB(d, -ilogbw);
        }
        double denom = c * c + d * d;
        x = Math.ScaleB((a * c + b * d) / denom, -ilogbw);
        y = Math.ScaleB((b * c - a * d) / denom, -ilogbw);
        if (double.IsNaN(x) && double.IsNaN(y))
        {
            if (denom == 0 && (!double.IsNaN(a) || !double.IsNaN(b)))
            {
                x = CopySign(double.PositiveInfinity, c) * a;
                y = CopySign(double.PositiveInfinity, c) * b;
            }
            else if ((double.IsInfinity(a) || double.IsInfinity(b)) && double.IsFinite(c) && double.IsFinite(d))
            {
                a = CopySign(double.IsInfinity(a) ? 1 : 0, a);
                b = CopySign(double.IsInfinity(b) ? 1 : 0, b);
                x = double.PositiveInfinity * (a * c + b * d);
                y = double.PositiveInfinity * (b * c - a * d);
            }
            else if (double.IsInfinity(logbw) && logbw > 0 && double.IsFinite(a) && double.IsFinite(b))
            {
                c = CopySign(double.IsInfinity(c) ? 1 : 0, c);
                d = CopySign(double.IsInfinity(d) ? 1 : 0, d);
                x = 0 * (a * c + b * d);
                y = 0 * (b * c - a * d);
            }
        }
    }

    private static double CopySign(double m, double s) => Math.CopySign(m, s);

    /// <summary>C <c>logb</c>: the unbiased exponent as a double (−∞ for 0, +∞ for ±∞, NaN for NaN).</summary>
    private static double LogB(double v)
    {
        if (double.IsNaN(v))
            return v;
        if (double.IsInfinity(v))
            return double.PositiveInfinity;
        if (v == 0)
            return double.NegativeInfinity;
        return Math.ILogB(v);
    }
}
