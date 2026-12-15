namespace BdvEngine.WebAudio.Internal;

/// <summary>Chrome's <c>UpSampler</c>: 2× with a 128-tap half-band (windowed-sinc, Blackman) filter for the odd
/// samples and the input delayed by half the kernel for the even ones.</summary>
internal sealed class UpSampler
{
    private const int KernelSize = 128;
    private readonly int _blockSize;
    private readonly float[] _temp, _input;
    private readonly DirectConvolver? _direct;
    private readonly SimpleFftConvolver? _fft;

    public UpSampler(int inputBlockSize)
    {
        _blockSize = inputBlockSize;
        _temp = new float[inputBlockSize];
        _input = new float[KernelSize / 2 + inputBlockSize];
        var kernel = MakeKernel(KernelSize);
        if (inputBlockSize <= KernelSize)
            _direct = new DirectConvolver(inputBlockSize, kernel);
        else
            _fft = new SimpleFftConvolver(inputBlockSize, kernel);
    }

    private static float[] MakeKernel(int n)
    {
        var k = new float[n];
        const double alpha = 0.16, a0 = 0.5 * (1.0 - alpha), a1 = 0.5, a2 = 0.5 * alpha;
        int half = n / 2;
        const double subsampleOffset = -0.5;
        for (int i = 0; i < n; i++)
        {
            double s = Math.PI * (i - half - subsampleOffset);
            double sinc = s == 0 ? 1.0 : Fdlibm.sin(s) / s;
            double x = (i - subsampleOffset) / n;
            double window = a0 - a1 * Fdlibm.cos(2 * Math.PI * x) + a2 * Fdlibm.cos(2 * Math.PI * 2.0 * x);
            k[i] = (float)(sinc * window);
        }
        return k;
    }

    public int LatencyFrames => KernelSize / 2;

    /// <summary><paramref name="source"/>[0, block) → <paramref name="dest"/>[0, 2·block).</summary>
    public void Process(float[] source, int sourceOffset, float[] dest)
    {
        int n = _blockSize, half = KernelSize / 2;
        Array.Copy(source, sourceOffset, _input, half, n);
        for (int i = 0; i < n; i++)
            dest[i * 2] = _input[i];
        if (_direct != null)
            _direct.Process(source, sourceOffset, _temp, n, false);
        else
            _fft!.Process(source, sourceOffset, _temp);
        for (int i = 0; i < n; i++)
            dest[i * 2 + 1] = _temp[i];
        Array.Copy(_input, n, _input, 0, half);
    }

    public void Reset()
    {
        _direct?.Reset();
        _fft?.Reset();
        Array.Clear(_input);
    }
}

/// <summary>Chrome's <c>DownSampler</c>: 2× decimation with the odd taps of a 256-tap half-band filter (the
/// even taps are zero but the centre one, ½).</summary>
internal sealed class DownSampler
{
    private const int KernelSize = 256;
    private readonly int _blockSize;
    private readonly float[] _temp, _input;
    private readonly DirectConvolver? _direct;
    private readonly SimpleFftConvolver? _fft;

    public DownSampler(int inputBlockSize)
    {
        _blockSize = inputBlockSize;
        _temp = new float[inputBlockSize / 2];
        _input = new float[KernelSize / 2 + inputBlockSize];
        var kernel = MakeReducedKernel(KernelSize);
        if (inputBlockSize <= KernelSize)
            _direct = new DirectConvolver(inputBlockSize / 2, kernel);
        else
            _fft = new SimpleFftConvolver(inputBlockSize / 2, kernel);
    }

    private static float[] MakeReducedKernel(int size)
    {
        var k = new float[size / 2];
        const double alpha = 0.16, a0 = 0.5 * (1.0 - alpha), a1 = 0.5, a2 = 0.5 * alpha;
        int n = size, half = n / 2;
        const double sincScale = 0.5;
        for (int i = 1; i < n; i += 2)
        {
            double s = sincScale * Math.PI * (i - half);
            double sinc = s == 0 ? 1.0 : Fdlibm.sin(s) / s;
            sinc *= sincScale;
            double x = (double)i / n;
            double window = a0 - a1 * Fdlibm.cos(2 * Math.PI * x) + a2 * Fdlibm.cos(2 * Math.PI * 2.0 * x);
            k[(i - 1) / 2] = (float)(sinc * window);
        }
        return k;
    }

    public int LatencyFrames => KernelSize / 4;   // the reduced kernel's size / 2

    /// <summary><paramref name="source"/>[0, block) → <paramref name="dest"/>[offset, offset + block/2).</summary>
    public void Process(float[] source, float[] dest, int destOffset)
    {
        int n = _blockSize, outN = n / 2, half = KernelSize / 2;
        Array.Copy(source, 0, _input, half, n);
        for (int i = 0; i < outN; i++)
            _temp[i] = _input[half - 1 + i * 2];
        if (_direct != null)
            _direct.ProcessTo(_temp, dest, destOffset, outN);
        else
            _fft!.ProcessTo(_temp, dest, destOffset);
        for (int i = 0; i < outN; i++)
            dest[destOffset + i] += 0.5f * _input[i * 2];
        Array.Copy(_input, n, _input, 0, half);
    }

    public void Reset()
    {
        _direct?.Reset();
        _fft?.Reset();
        Array.Clear(_input);
    }
}

/// <summary>Chrome's <c>SimpleFFTConvolver</c>: one FFT block of 2·block frames, overlap-add.</summary>
internal sealed unsafe class SimpleFftConvolver
{
    private readonly int _block;
    private readonly FftFrame _kernel, _frame;
    private readonly float[] _input, _output, _overlap;

    public SimpleFftConvolver(int inputBlockSize, float[] kernel)
    {
        _block = inputBlockSize;
        _kernel = new FftFrame(2 * inputBlockSize);
        _frame = new FftFrame(2 * inputBlockSize);
        _input = new float[2 * inputBlockSize];
        _output = new float[2 * inputBlockSize];
        _overlap = new float[inputBlockSize];
        _kernel.DoPaddedFFT(kernel);
        _kernel.TrimScratch();   // [perf-mem]
    }

    public void Process(float[] source, int sourceOffset, float[] dest)
    {
        Array.Copy(source, sourceOffset, _input, 0, _block);
        Run(dest, 0);
    }

    public void ProcessTo(float[] source, float[] dest, int destOffset)
    {
        Array.Copy(source, 0, _input, 0, _block);
        Run(dest, destOffset);
    }

    private void Run(float[] dest, int destOffset)
    {
        _frame.DoFFT(_input);
        _frame.Multiply(_kernel);
        _frame.DoInverseFFT(_output);
        if (Accelerate.Use)
        {
            fixed (float* o = _output, v = _overlap, d = dest)
                Accelerate.Vadd(o, v, d + destOffset, _block);
        }
        else
        for (int i = 0; i < _block; i++)
            dest[destOffset + i] = _output[i] + _overlap[i];
        Array.Copy(_output, _block, _overlap, 0, _block);
    }

    public void Reset() => Array.Clear(_overlap);
}
