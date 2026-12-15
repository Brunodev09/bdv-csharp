using System.Numerics;
using BdvEngine.WebAudio.Internal;

namespace BdvEngine.WebAudio;

public sealed class BiquadFilterOptions : AudioNodeOptions
{
    public string? type;
    public double? Q;
    public double? detune;
    public double? frequency;
    public double? gain;
}

/// <summary>
/// WebAudio <c>BiquadFilterNode</c> — a port of Chrome's <c>BiquadFilterHandler</c> + <c>Biquad</c>:
/// the eight types with Chrome's coefficient formulas (fdlibm sin/cos, float pow10), coefficients per
/// sample while a parameter is automated or modulated (e.g. an LFO into <c>frequency</c>), double state
/// (the Mac vDSP path: full-precision feedback), Chrome's tail time.
/// </summary>
public sealed class BiquadFilterNode : AudioNode
{
    private const double MaxTailTime = 30.0;

    public AudioParam frequency
    {
        get;
    }
    public AudioParam detune
    {
        get;
    }
    public AudioParam Q
    {
        get;
    }
    public AudioParam gain
    {
        get;
    }

    private string _type = "lowpass";
    private int _typeCode;   // index into BiquadKernel.Types (no per-sample string switch)
    private readonly double _nyquist;
    private BiquadKernel[] _kernels = Array.Empty<BiquadKernel>();
    private bool _hasJustReset = true;
    private float _prevFreq = float.NaN, _prevQ = float.NaN, _prevGain = float.NaN, _prevDetune = float.NaN;
    private double _tailTime = double.PositiveInfinity;
    private readonly float[] _freqValues = new float[BaseAudioContext.RenderQuantumFrames];
    private readonly float[] _qValues = new float[BaseAudioContext.RenderQuantumFrames];
    private readonly float[] _gainValues = new float[BaseAudioContext.RenderQuantumFrames];
    private readonly float[] _detuneValues = new float[BaseAudioContext.RenderQuantumFrames];

    public BiquadFilterNode(BaseAudioContext context, BiquadFilterOptions? options = null) : base(context, 1, 1)
    {
        float nyquist = (float)(context.SampleRateF / 2);
        _nyquist = 0.5 * context.SampleRateF;
        frequency = new AudioParam(context, "BiquadFilter.frequency", 350.0, 0, nyquist);
        Q = new AudioParam(context, "BiquadFilter.Q", 1.0, float.MinValue, float.MaxValue);
        gain = new AudioParam(context, "BiquadFilter.gain", 0.0, float.MinValue, 40 * MathF.Log10(float.MaxValue));
        float maxDetune = 1200 * MathF.Log2(float.MaxValue);
        detune = new AudioParam(context, "BiquadFilter.detune", 0.0, -maxDetune, maxDetune);
        Initialize(1);
        if (options != null)
        {
            if (options.type != null)
                type = options.type;
            if (options.Q is double q)
                Q.value = q;
            if (options.detune is double d)
                detune.value = d;
            if (options.frequency is double f)
                frequency.value = f;
            if (options.gain is double g)
                gain.value = g;
            ApplyNodeOptions(options);
        }
    }

    /// <summary>"lowpass" | "highpass" | "bandpass" | "lowshelf" | "highshelf" | "peaking" | "notch" | "allpass".</summary>
    public string type
    {
        get => _type;
        set
        {
            if (value is not ("lowpass" or "highpass" or "bandpass" or "lowshelf" or "highshelf" or "peaking" or "notch" or "allpass"))
                return;
            using (context.Mutate())
            {
                if (value == _type)
                    return;
                _type = value;
                _typeCode = Array.IndexOf(BiquadKernel.Types, value);
                foreach (var k in _kernels)
                    k.Reset();
                _hasJustReset = true;
            }
        }
    }

    private void Initialize(int channels)
    {
        _kernels = new BiquadKernel[channels];
        for (int i = 0; i < channels; i++)
            _kernels[i] = new BiquadKernel();
        _hasJustReset = true;
    }

    internal override void CheckNumberOfChannelsForInput(AudioNodeInput input)
    {
        int n = input.NumberOfChannels;
        if (n != Outputs[0].NumberOfChannels || _kernels.Length != n)
        {
            Outputs[0].SetNumberOfChannels(n);
            Initialize(n);
        }
        base.CheckNumberOfChannelsForInput(input);
    }

    internal override double TailTime => _tailTime;
    internal override bool RequiresTailProcessing => true;

    private static double NormalizeFrequency(float frequency, double nyquist, float detune)
    {
        double normalized = frequency / nyquist;
        return detune != 0 ? normalized * LibM.exp2f(detune / 1200f) : normalized;
    }

    internal override void Process(int frames)
    {
        var dest = Outputs[0].Bus;
        var src = Inputs[0].Bus;
        if (!Inputs[0].IsConnected)
            src.Zero();

        bool dirty = false, sampleAccurate = false, audioRate = false;
        if (frequency.HasSampleAccurateValues() || Q.HasSampleAccurateValues() || gain.HasSampleAccurateValues() || detune.HasSampleAccurateValues())
        {
            dirty = true;
            sampleAccurate = true;
            audioRate = frequency.IsAudioRate || Q.IsAudioRate || gain.IsAudioRate || detune.IsAudioRate;
        }
        else if (_hasJustReset)
        {
            _prevFreq = _prevQ = _prevGain = _prevDetune = float.NaN;
            dirty = true;
            _hasJustReset = false;
        }
        else
        {
            float f = frequency.FinalValue(), q = Q.FinalValue(), g = gain.FinalValue(), d = detune.FinalValue();
            if (_prevFreq != f || _prevQ != q || _prevGain != g || _prevDetune != d)
            {
                dirty = true;
                _prevFreq = f;
                _prevQ = q;
                _prevGain = g;
                _prevDetune = d;
            }
        }

        if (dirty)
        {
            if (sampleAccurate && audioRate)
            {
                frequency.CalculateSampleAccurateValues(_freqValues.AsSpan(0, frames));
                Q.CalculateSampleAccurateValues(_qValues.AsSpan(0, frames));
                gain.CalculateSampleAccurateValues(_gainValues.AsSpan(0, frames));
                detune.CalculateSampleAccurateValues(_detuneValues.AsSpan(0, frames));
                bool constant = IsConstant(_freqValues, frames) && IsConstant(_qValues, frames) && IsConstant(_gainValues, frames) && IsConstant(_detuneValues, frames);
                int needed = constant ? 1 : frames;
                foreach (var k in _kernels)
                {
                    k.HasSampleAccurateValues = needed > 1;
                    for (int i = 0; i < needed; i++)
                        k.SetParams(_typeCode, i, NormalizeFrequency(_freqValues[i], _nyquist, _detuneValues[i]), _qValues[i], _gainValues[i]);
                }
                double tail = _kernels[0].TailFrame(needed - 1, MaxTailTime * context.SampleRateF) / context.SampleRateF;
                _tailTime = Math.Clamp(tail, 0.0, MaxTailTime);
            }
            else
            {
                _freqValues[0] = frequency.FinalValue();
                _qValues[0] = Q.FinalValue();
                _gainValues[0] = gain.FinalValue();
                _detuneValues[0] = detune.FinalValue();
                foreach (var k in _kernels)
                {
                    k.HasSampleAccurateValues = false;
                    k.SetParams(_typeCode, 0, NormalizeFrequency(_freqValues[0], _nyquist, _detuneValues[0]), _qValues[0], _gainValues[0]);
                }
                double tail = _kernels[0].TailFrame(0, MaxTailTime * context.SampleRateF) / context.SampleRateF;
                _tailTime = Math.Clamp(tail, 0.0, MaxTailTime);
            }
        }

        for (int i = 0; i < _kernels.Length; i++)
            _kernels[i].Process(src.Channel(Math.Min(i, src.NumberOfChannels - 1)).Data, dest.Channel(i).Mutable, frames);
    }

    private static bool IsConstant(float[] v, int n)
    {
        float x = v[0];
        for (int i = 1; i < n; i++)
        if (v[i] != x)
            return false;
        return true;
    }

    private AudioParam[]? _wake;
    internal override AudioParam[] ParamsForWake => _wake ??= new[] { frequency, Q, gain, detune };

    internal override void ProcessOnlyAudioParams(int frames)
    {
        frequency.ProcessOnly(frames);
        Q.ProcessOnly(frames);
        gain.ProcessOnly(frames);
        detune.ProcessOnly(frames);
    }

    /// <summary><c>getFrequencyResponse(frequencyHz, magResponse, phaseResponse)</c>.</summary>
    public void getFrequencyResponse(float[] frequencyHz, float[] magResponse, float[] phaseResponse)
    {
        var k = new BiquadKernel();
        float f, q, g, d;
        lock (context.GraphLock)
        {
            f = frequency.IntrinsicValue;
            q = Q.IntrinsicValue;
            g = gain.IntrinsicValue;
            d = detune.IntrinsicValue;
        }
        k.SetParams(_typeCode, 0, NormalizeFrequency(f, _nyquist, d), q, g);
        int n = Math.Min(frequencyHz.Length, Math.Min(magResponse.Length, phaseResponse.Length));
        for (int i = 0; i < n; i++)
        {
            float fr = (float)(frequencyHz[i] / _nyquist);
            k.Response(fr, out magResponse[i], out phaseResponse[i]);
        }
    }

    public void getFrequencyResponse(BdvEngine.Three.Float32Array frequencyHz, BdvEngine.Three.Float32Array magResponse, BdvEngine.Three.Float32Array phaseResponse)
        => getFrequencyResponse(frequencyHz.array, magResponse.array, phaseResponse.array);
}

/// <summary>Chrome's <c>Biquad</c> kernel (one channel).</summary>
internal sealed class BiquadKernel
{
    private readonly double[] _b0 = new double[BaseAudioContext.RenderQuantumFrames];
    private readonly double[] _b1 = new double[BaseAudioContext.RenderQuantumFrames];
    private readonly double[] _b2 = new double[BaseAudioContext.RenderQuantumFrames];
    private readonly double[] _a1 = new double[BaseAudioContext.RenderQuantumFrames];
    private readonly double[] _a2 = new double[BaseAudioContext.RenderQuantumFrames];
    private double _x1, _x2, _y1, _y2;
    public bool HasSampleAccurateValues;

    public BiquadKernel()
    {
        SetNormalized(0, 1, 0, 0, 1, 0, 0);
    }

    public void Reset()
    {
        _x1 = _x2 = _y1 = _y2 = 0;
    }

    private static double FlushDenormal(double v) => Math.Abs(v) < FloatLimits.Min ? 0 : v;

    public void Process(float[] source, float[] dest, int frames)
    {
        if (HasSampleAccurateValues)
        {
            double x1 = _x1, x2 = _x2, y1 = _y1, y2 = _y2;
            for (int k = 0; k < frames; k++)
            {
                float x = source[k];
                float y = (float)(_b0[k] * x + _b1[k] * x1 + _b2[k] * x2 - _a1[k] * y1 - _a2[k] * y2);
                dest[k] = y;
                x2 = x1;
                x1 = x;
                y2 = y1;
                y1 = y;
            }
            _x1 = FlushDenormal(x1);
            _x2 = FlushDenormal(x2);
            _y1 = FlushDenormal(y1);
            _y2 = FlushDenormal(y2);
        }
        else
        {
            // Mac: vDSP_deq22D — double input history and double output history.
            double b0 = _b0[0], b1 = _b1[0], b2 = _b2[0], a1 = _a1[0], a2 = _a2[0];
            double x1 = _x1, x2 = _x2, y1 = _y1, y2 = _y2;
            for (int k = 0; k < frames; k++)
            {
                double x = source[k];
                double y = b0 * x + b1 * x1 + b2 * x2 - a1 * y1 - a2 * y2;
                dest[k] = (float)y;
                x2 = x1;
                x1 = x;
                y2 = y1;
                y1 = y;
            }
            _x1 = x1;
            _x2 = x2;
            _y1 = y1;
            _y2 = y2;
        }
    }

    private void SetNormalized(int i, double b0, double b1, double b2, double a0, double a1, double a2)
    {
        double inv = 1 / a0;
        _b0[i] = b0 * inv;
        _b1[i] = b1 * inv;
        _b2[i] = b2 * inv;
        _a1[i] = a1 * inv;
        _a2[i] = a2 * inv;
    }

    private static double Pow10(double x) => Fdlibm.expf((float)(x * 2.30258509299404568402));

    public static readonly string[] Types = { "lowpass", "highpass", "bandpass", "lowshelf", "highshelf", "peaking", "notch", "allpass" };

    public void SetParams(int type, int i, double frequency, double q, double gain)
    {
        switch (type)
        {
            case 0:
                Lowpass(i, frequency, q);
                break;
            case 1:
                Highpass(i, frequency, q);
                break;
            case 2:
                Bandpass(i, frequency, q);
                break;
            case 3:
                LowShelf(i, frequency, gain);
                break;
            case 4:
                HighShelf(i, frequency, gain);
                break;
            case 5:
                Peaking(i, frequency, q, gain);
                break;
            case 6:
                Notch(i, frequency, q);
                break;
            case 7:
                Allpass(i, frequency, q);
                break;
        }
    }

    private void Lowpass(int i, double cutoff, double resonance)
    {
        cutoff = Math.Clamp(cutoff, 0.0, 1.0);
        if (cutoff == 1)
            SetNormalized(i, 1, 0, 0, 1, 0, 0);
        else if (cutoff > 0)
        {
            resonance = Pow10(resonance / 20);
            double theta = Math.PI * cutoff;
            double alpha = Fdlibm.sin(theta) / (2 * resonance);
            double cosw = Fdlibm.cos(theta);
            double beta = (1 - cosw) / 2;
            SetNormalized(i, beta, 2 * beta, beta, 1 + alpha, -2 * cosw, 1 - alpha);
        }
        else
            SetNormalized(i, 0, 0, 0, 1, 0, 0);
    }

    private void Highpass(int i, double cutoff, double resonance)
    {
        cutoff = Math.Clamp(cutoff, 0.0, 1.0);
        if (cutoff == 1)
            SetNormalized(i, 0, 0, 0, 1, 0, 0);
        else if (cutoff > 0)
        {
            resonance = Pow10(resonance / 20);
            double theta = Math.PI * cutoff;
            double alpha = Fdlibm.sin(theta) / (2 * resonance);
            double cosw = Fdlibm.cos(theta);
            double beta = (1 + cosw) / 2;
            SetNormalized(i, beta, -2 * beta, beta, 1 + alpha, -2 * cosw, 1 - alpha);
        }
        else
            SetNormalized(i, 1, 0, 0, 1, 0, 0);
    }

    private void LowShelf(int i, double frequency, double dbGain)
    {
        frequency = Math.Clamp(frequency, 0.0, 1.0);
        double a = Pow10(dbGain / 40);
        if (frequency == 1)
            SetNormalized(i, a * a, 0, 0, 1, 0, 0);
        else if (frequency > 0)
        {
            double w0 = Math.PI * frequency;
            double s = 1;
            double alpha = 0.5 * Fdlibm.sin(w0) * Math.Sqrt((a + 1 / a) * (1 / s - 1) + 2);
            double k = Fdlibm.cos(w0);
            double k2 = 2 * Math.Sqrt(a) * alpha;
            double ap = a + 1, am = a - 1;
            SetNormalized(i, a * (ap - am * k + k2), 2 * a * (am - ap * k), a * (ap - am * k - k2),
                          ap + am * k + k2, -2 * (am + ap * k), ap + am * k - k2);
        }
        else
            SetNormalized(i, 1, 0, 0, 1, 0, 0);
    }

    private void HighShelf(int i, double frequency, double dbGain)
    {
        frequency = Math.Clamp(frequency, 0.0, 1.0);
        double a = Pow10(dbGain / 40);
        if (frequency == 1)
            SetNormalized(i, 1, 0, 0, 1, 0, 0);
        else if (frequency > 0)
        {
            double w0 = Math.PI * frequency;
            double s = 1;
            double alpha = 0.5 * Fdlibm.sin(w0) * Math.Sqrt((a + 1 / a) * (1 / s - 1) + 2);
            double k = Fdlibm.cos(w0);
            double k2 = 2 * Math.Sqrt(a) * alpha;
            double ap = a + 1, am = a - 1;
            SetNormalized(i, a * (ap + am * k + k2), -2 * a * (am + ap * k), a * (ap + am * k - k2),
                          ap - am * k + k2, 2 * (am - ap * k), ap - am * k - k2);
        }
        else
            SetNormalized(i, a * a, 0, 0, 1, 0, 0);
    }

    private void Peaking(int i, double frequency, double q, double dbGain)
    {
        frequency = Math.Clamp(frequency, 0.0, 1.0);
        q = Math.Max(0.0, q);
        double a = Pow10(dbGain / 40);
        if (frequency > 0 && frequency < 1)
        {
            if (q > 0)
            {
                double w0 = Math.PI * frequency;
                double alpha = Fdlibm.sin(w0) / (2 * q);
                double k = Fdlibm.cos(w0);
                SetNormalized(i, 1 + alpha * a, -2 * k, 1 - alpha * a, 1 + alpha / a, -2 * k, 1 - alpha / a);
            }
            else
                SetNormalized(i, a * a, 0, 0, 1, 0, 0);
        }
        else
            SetNormalized(i, 1, 0, 0, 1, 0, 0);
    }

    private void Allpass(int i, double frequency, double q)
    {
        frequency = Math.Clamp(frequency, 0.0, 1.0);
        q = Math.Max(0.0, q);
        if (frequency > 0 && frequency < 1)
        {
            if (q > 0)
            {
                double w0 = Math.PI * frequency;
                double alpha = Fdlibm.sin(w0) / (2 * q);
                double k = Fdlibm.cos(w0);
                SetNormalized(i, 1 - alpha, -2 * k, 1 + alpha, 1 + alpha, -2 * k, 1 - alpha);
            }
            else
                SetNormalized(i, -1, 0, 0, 1, 0, 0);
        }
        else
            SetNormalized(i, 1, 0, 0, 1, 0, 0);
    }

    private void Notch(int i, double frequency, double q)
    {
        frequency = Math.Clamp(frequency, 0.0, 1.0);
        q = Math.Max(0.0, q);
        if (frequency > 0 && frequency < 1)
        {
            if (q > 0)
            {
                double w0 = Math.PI * frequency;
                double alpha = Fdlibm.sin(w0) / (2 * q);
                double k = Fdlibm.cos(w0);
                SetNormalized(i, 1, -2 * k, 1, 1 + alpha, -2 * k, 1 - alpha);
            }
            else
                SetNormalized(i, 0, 0, 0, 1, 0, 0);
        }
        else
            SetNormalized(i, 1, 0, 0, 1, 0, 0);
    }

    private void Bandpass(int i, double frequency, double q)
    {
        frequency = Math.Max(0.0, frequency);
        q = Math.Max(0.0, q);
        if (frequency > 0 && frequency < 1)
        {
            double w0 = Math.PI * frequency;
            if (q > 0)
            {
                double alpha = Fdlibm.sin(w0) / (2 * q);
                double k = Fdlibm.cos(w0);
                SetNormalized(i, alpha, 0, -alpha, 1 + alpha, -2 * k, 1 - alpha);
            }
            else
                SetNormalized(i, 1, 0, 0, 1, 0, 0);
        }
        else
            SetNormalized(i, 0, 0, 0, 1, 0, 0);
    }

    public void Response(float frequency, out float mag, out float phase)
    {
        if (frequency < 0 || frequency > 1)
        {
            mag = float.NaN;
            phase = float.NaN;
            return;
        }
        double b0 = _b0[0], b1 = _b1[0], b2 = _b2[0], a1 = _a1[0], a2 = _a2[0];
        double omega = -Math.PI * frequency;
        var z = new Complex(Fdlibm.cos(omega), Fdlibm.sin(omega));
        var num = b0 + (b1 + b2 * z) * z;
        var den = new Complex(1, 0) + (a1 + a2 * z) * z;
        var r = num / den;
        mag = (float)r.Magnitude;
        phase = (float)Math.Atan2(r.Imaginary, r.Real);
    }

    private static double RepeatedRootResponse(double n, double c1, double c2, double r, double logEps)
        => (n - 2) * Math.Log(Math.Abs(r)) + Math.Log(Math.Abs(c1 * (n + 1) * r * r + c2)) - logEps;

    private static double RootFinder(double low, double high, double fLow, double fHigh, double logEps, double c1, double c2, double r)
    {
        const double accuracy = 0.5;
        int side = 0;
        double root = 0;
        for (int it = 0; it < 10; ++it)
        {
            root = (fLow * high - fHigh * low) / (fLow - fHigh);
            if (Math.Abs(high - low) < accuracy * Math.Abs(high + low))
                break;
            double fr = RepeatedRootResponse(root, c1, c2, r, logEps);
            if (fr * fHigh > 0)
            {
                high = root;
                fHigh = fr;
                side = -1;
            }
            else if (fLow * fr > 0)
            {
                low = root;
                fLow = fr;
                if (side == 1)
                    fHigh /= 2;
                side = 1;
            }
            else
                break;
        }
        return root;
    }

    public double TailFrame(int i, double maxFrame)
    {
        const double maxTailAmplitude = 1 / 32768.0;
        double a1 = _a1[i], a2 = _a2[i], b0 = _b0[i], b1 = _b1[i], b2 = _b2[i];
        if (!double.IsFinite(a1) || !double.IsFinite(a2) || !double.IsFinite(b0) || !double.IsFinite(b1) || !double.IsFinite(b2))
            return 0;
        double tail = 0;
        double discrim = a1 * a1 - 4 * a2;
        if (discrim > 0)
        {
            double rplus = (-a1 + Math.Sqrt(discrim)) / 2, rminus = (-a1 - Math.Sqrt(discrim)) / 2;
            double r1 = Math.Abs(rplus) >= Math.Abs(rminus) ? rplus : rminus;
            double r2 = a2 / r1;
            double c1 = (b0 * r1 * r1 + b1 * r1 + b2) / (r2 - r1);
            double c2 = (b0 * r2 * r2 + b1 * r2 + b2) / (r2 - r1);
            tail = Math.Max(1 + Math.Log(maxTailAmplitude / (Math.Abs(c1) + Math.Abs(c2))) / Math.Log(Math.Abs(r1)), 0);
            if (double.IsNaN(tail))
                tail = 0;
        }
        else if (discrim < 0)
        {
            double x = -a1 / 2, y = Math.Sqrt(-discrim) / 2;
            var r1 = new Complex(x, y);
            var r2 = new Complex(x, -y);
            double r = Math.Sqrt(x * x + y * y);
            if (r == 1)
                tail = maxFrame;
            else
            {
                double c1 = ((b0 * r1 * r1 + b1 * r1 + b2) / (r2 - r1)).Magnitude;
                double c2 = ((b0 * r2 * r2 + b1 * r2 + b2) / (r2 - r1)).Magnitude;
                tail = 1 + Math.Log(maxTailAmplitude / (c1 + c2)) / Math.Log(r);
                if (c1 == 0 && c2 == 0)
                    tail = 0;
            }
        }
        else
        {
            double r = -a1 / 2;
            if (r == 0)
                tail = 2;
            else if (Math.Abs(r) >= 1)
                tail = double.PositiveInfinity;
            else
            {
                double c1 = (b0 * r * r + b1 * r + b2) / (r * r);
                double c2 = b1 * r + 2 * b2;
                if (c1 == 0 && c2 == 0)
                    tail = 0;
                else
                {
                    double logR = Math.Log(Math.Abs(r));
                    double low = Math.Clamp(-(1 + logR) / logR, 1.0, maxFrame - 1);
                    double high = maxFrame;
                    double logEps = Math.Log(maxTailAmplitude);
                    double fLow = RepeatedRootResponse(low, c1, c2, r, logEps);
                    double fHigh = RepeatedRootResponse(high, c1, c2, r, logEps);
                    if (fLow <= 0)
                        tail = 0;
                    else if (fHigh >= 0)
                        tail = high;
                    else
                        tail = RootFinder(low, high, fLow, fHigh, logEps, c1, c2, r);
                }
            }
        }
        return tail;
    }
}
