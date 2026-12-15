using BdvEngine.Three;
using BdvEngine.WebAudio.Internal;

namespace BdvEngine.WebAudio;

public sealed class AnalyserOptions : AudioNodeOptions
{
    public double? fftSize, maxDecibels, minDecibels, smoothingTimeConstant;
}

/// <summary>
/// WebAudio <c>AnalyserNode</c> — Chrome's <c>RealtimeAnalyser</c>: a 32768-sample history of the
/// down-mixed input, Blackman window, FFT, smoothing over time, dB conversion and byte scaling.
/// <c>getByteFrequencyData</c> / <c>getFloatFrequencyData</c> / <c>getByteTimeDomainData</c> /
/// <c>getFloatTimeDomainData</c> accept <see cref="Uint8Array"/> / <see cref="Float32Array"/> (or raw arrays).
/// Passes its input through unchanged; analyses even when its output isn't connected.
/// </summary>
public sealed class AnalyserNode : AudioNode
{
    private const int MinFFTSize = 32, MaxFFTSize = 32768, InputBufferSize = MaxFFTSize * 2;
    private int _fftSize = 2048;
    private FftFrame _frame = new(2048);
    private float[] _magnitude = new float[1024];
    private readonly float[] _input = new float[InputBufferSize];
    private int _writeIndex;
    private double _minDecibels = -100, _maxDecibels = -30, _smoothing = 0.8;
    private double _lastAnalysisTime = -1;
    private readonly AudioBus _downMix = new(1, BaseAudioContext.RenderQuantumFrames);

    public AnalyserNode(BaseAudioContext context, AnalyserOptions? options = null) : base(context, 1, 1, 1, 2)
    {
        using (context.Mutate())
            context.AutomaticPullNodes.Add(this);
        if (options != null)
        {
            if (options.fftSize is double f)
                fftSize = (int)f;
            if (options.maxDecibels is double mx)
                maxDecibels = mx;
            if (options.minDecibels is double mn)
                minDecibels = mn;
            if (options.smoothingTimeConstant is double s)
                smoothingTimeConstant = s;
            ApplyNodeOptions(options);
        }
    }

    public int fftSize
    {
        get => _fftSize;
        set
        {
            if (value > MaxFFTSize || value < MinFFTSize || (value & (value - 1)) != 0)
                throw new AudioException("IndexSizeError", $"The value provided ({value}) is not a power of two in [32, 32768].");
            using (context.Mutate())
            {
                if (_fftSize != value)
                {
                    _frame = new FftFrame(value);
                    _magnitude = new float[value / 2];
                    _fftSize = value;
                }
            }
        }
    }

    public int frequencyBinCount => _fftSize / 2;

    public double minDecibels
    {
        get => _minDecibels;
        set
        {
            if (value < _maxDecibels)
                _minDecibels = value;
            else
                throw new AudioException("IndexSizeError", $"minDecibels ({value}) must be less than maxDecibels ({_maxDecibels}).");
        }
    }

    public double maxDecibels
    {
        get => _maxDecibels;
        set
        {
            if (value > _minDecibels)
                _maxDecibels = value;
            else
                throw new AudioException("IndexSizeError", $"maxDecibels ({value}) must be greater than minDecibels ({_minDecibels}).");
        }
    }

    public double smoothingTimeConstant
    {
        get => _smoothing;
        set
        {
            if (value < 0 || value > 1)
                throw new AudioException("IndexSizeError", $"smoothingTimeConstant ({value}) must be in [0, 1].");
            _smoothing = value;
        }
    }

    // ── JS getters ───────────────────────────────────────────────────────────────────────────

    public void getFloatFrequencyData(Float32Array array) => getFloatFrequencyData(array.array);
    public void getFloatFrequencyData(float[] array)
    {
        lock (context.GraphLock)
        {
            double now = context.currentTime;
            if (now > _lastAnalysisTime)
            {
                _lastAnalysisTime = now;
                DoFFTAnalysis();
            }
            int len = Math.Min(_magnitude.Length, array.Length);
            for (int i = 0; i < len; i++)
                array[i] = (float)(20 * LibM.log10f(_magnitude[i]));
        }
    }

    public void getByteFrequencyData(Uint8Array array) => getByteFrequencyData(array.array);
    public void getByteFrequencyData(byte[] array)
    {
        lock (context.GraphLock)
        {
            double now = context.currentTime;
            if (now > _lastAnalysisTime)
            {
                _lastAnalysisTime = now;
                DoFFTAnalysis();
            }
            int len = Math.Min(_magnitude.Length, array.Length);
            double range = _maxDecibels == _minDecibels ? 1.0 : 1.0 / (_maxDecibels - _minDecibels);
            for (int i = 0; i < len; i++)
            {
                double db = 20 * LibM.log10f(_magnitude[i]);
                double scaled = 255 * (db - _minDecibels) * range;
                array[i] = (byte)Math.Clamp(scaled, 0, 255);
            }
        }
    }

    public void getFloatTimeDomainData(Float32Array array) => getFloatTimeDomainData(array.array);
    public void getFloatTimeDomainData(float[] array)
    {
        lock (context.GraphLock)
        {
            int len = Math.Min(_fftSize, array.Length);
            for (int i = 0; i < len; i++)
                array[i] = _input[(i + _writeIndex - _fftSize + InputBufferSize) % InputBufferSize];
        }
    }

    public void getByteTimeDomainData(Uint8Array array) => getByteTimeDomainData(array.array);
    public void getByteTimeDomainData(byte[] array)
    {
        lock (context.GraphLock)
        {
            int len = Math.Min(_fftSize, array.Length);
            for (int i = 0; i < len; i++)
            {
                float v = _input[(i + _writeIndex - _fftSize + InputBufferSize) % InputBufferSize];
                double scaled = 128 * (v + 1.0);
                array[i] = (byte)Math.Clamp(scaled, 0, 255);
            }
        }
    }

    // ── rendering ────────────────────────────────────────────────────────────────────────────

    internal override bool RequiresTailProcessing => true;
    internal override double TailTime => MaxFFTSize / context.SampleRateF;

    internal override void Process(int frames)
    {
        var input = Inputs[0].Bus;
        WriteInput(input, frames);
        var o = Outputs[0];
        if (!o.IsConnected)
            return;
        var output = o.Bus;
        if (!Inputs[0].IsConnected)
        {
            output.Zero();
            return;
        }
        if (!ReferenceEquals(input, output))
            output.CopyFrom(input);
    }

    internal override void CheckNumberOfChannelsForInput(AudioNodeInput input)
    {
        Outputs[0].SetNumberOfChannels(input.NumberOfChannels);
        base.CheckNumberOfChannelsForInput(input);
    }

    private void WriteInput(AudioBus bus, int frames)
    {
        _downMix.Zero();
        _downMix.SumFrom(bus);
        var src = _downMix.Channel(0).Data;
        int toEnd = InputBufferSize - _writeIndex;
        if (frames <= toEnd)
            Array.Copy(src, 0, _input, _writeIndex, frames);
        else
        {
            Array.Copy(src, 0, _input, _writeIndex, toEnd);
            Array.Copy(src, toEnd, _input, 0, frames - toEnd);
        }
        _writeIndex = (_writeIndex + frames) % InputBufferSize;
    }

    private float[]? _temp, _window;   // cached per fftSize (main-thread getters call this per frame)

    private void DoFFTAnalysis()
    {
        int n = _fftSize;
        if (_temp == null || _temp.Length != n)
        {
            _temp = new float[n];
            _window = new float[n];
            const double alpha = 0.16, a0 = 0.5 * (1 - alpha), a1 = 0.5, a2 = 0.5 * alpha;
            for (int i = 0; i < n; i++)
            {
                double x = (double)i / n;
                _window[i] = (float)(a0 - a1 * Math.Cos(2 * Math.PI * x) + a2 * Math.Cos(2 * Math.PI * 2.0 * x));
            }
        }
        var temp = _temp;
        var win = _window!;
        int w = _writeIndex;
        if (w < n)
        {
            Array.Copy(_input, w - n + InputBufferSize, temp, 0, n - w);
            Array.Copy(_input, 0, temp, n - w, w);
        }
        else
            Array.Copy(_input, w - n, temp, 0, n);
        for (int i = 0; i < n; i++)
            temp[i] *= win[i];
        _frame.DoFFT(temp);
        var real = _frame.Real;
        var imag = _frame.Imag;
        imag[0] = 0;
        double scale = 1.0 / n;
        double k = Math.Clamp(_smoothing, 0.0, 1.0);
        for (int i = 0; i < _magnitude.Length; i++)
        {
            double mag = Math.Sqrt((double)real[i] * real[i] + (double)imag[i] * imag[i]) * scale;
            float v = (float)(k * _magnitude[i] + (1 - k) * mag);
            _magnitude[i] = float.IsFinite(v) ? v : 0;
        }
    }
}
