namespace BdvEngine;

// In core: the engine's HRTF spatial audio and FFT share it with the web plugin's Web Audio nodes.

/// <summary>
/// Chrome's decode-time sample-rate converter (Blink <c>SincResampler</c> as <c>AudioBus::CreateBySampleRateConverting</c>
/// uses it after <c>decodeAudioData</c>): a 32-tap Blackman-windowed sinc, cutoff 0.9 × the lower Nyquist, 32 sub-sample
/// kernel offsets with linear interpolation between the two neighbouring kernels, and a 1024-frame input block. The block
/// size matters beyond buffering: it is where the double-precision source position wraps, which decides which kernel
/// pair a position that lands (almost) on a sample uses — measured against Chrome 156 (tools/check_audio_codecs.cs),
/// where 512 or a straight accumulation differ by up to 1e-4 on bright material and 1024 matches to float rounding.
/// </summary>
internal sealed class SincResampler
{
    private const int KernelSize = 32, KernelOffsets = 32, BlockSize = 1024;
    private readonly double _scale;              // source rate / destination rate
    private readonly float[] _kernels = new float[KernelSize * (KernelOffsets + 1)];
    private readonly float[] _input = new float[BlockSize + KernelSize];
    private double _virtualIndex;
    private bool _primed;
    private float[] _src = Array.Empty<float>();
    private int _srcPos;

    public SincResampler(double scaleFactor)
    {
        _scale = scaleFactor;
        const double alpha = 0.16, a0 = 0.5 * (1.0 - alpha), a1 = 0.5, a2 = 0.5 * alpha;
        double sincScale = scaleFactor > 1.0 ? 1.0 / scaleFactor : 1.0;
        sincScale *= 0.9;
        const int n = KernelSize, half = n / 2;
        for (int o = 0; o <= KernelOffsets; o++)
        {
            double sub = (double)o / KernelOffsets;
            for (int i = 0; i < n; i++)
            {
                double s = sincScale * Math.PI * (i - half - sub);
                double sinc = s == 0 ? 1.0 : Math.Sin(s) / s;
                sinc *= sincScale;
                double x = (i - sub) / n;
                double window = a0 - a1 * Math.Cos(2.0 * Math.PI * x) + a2 * Math.Cos(2.0 * Math.PI * 2.0 * x);
                _kernels[i + o * n] = (float)(sinc * window);
            }
        }
    }

    /// <summary>Resample <paramref name="source"/> into <c>(int)(source.Length / scale)</c> frames.</summary>
    public float[] Process(float[] source)
    {
        int dstLen = (int)(source.Length / _scale);
        var dst = new float[dstLen];
        _src = source;
        _srcPos = 0;
        ProcessBlock(dst, 0, dstLen);
        return dst;
    }

    private void Consume(int at, int frames)
    {
        int copy = Math.Max(0, Math.Min(frames, _src.Length - _srcPos));
        if (copy > 0)
        {
            Array.Copy(_src, _srcPos, _input, at, copy);
            _srcPos += copy;
        }
        if (copy < frames)
            Array.Clear(_input, at + copy, frames - copy);
    }

    private void ProcessBlock(float[] dst, int dstOff, int frames)
    {
        const int r0 = KernelSize / 2, r1 = 0, r2 = r0, r3 = r0 + BlockSize - KernelSize / 2, r4 = r0 + BlockSize, r5 = r0 + KernelSize / 2;
        if (frames <= 0)
            return;
        if (!_primed)
        {
            Consume(r0, BlockSize + KernelSize / 2);
            _primed = true;
        }
        var k = _kernels;
        var input = _input;
        while (true)
        {
            while (_virtualIndex < BlockSize)
            {
                int si = (int)_virtualIndex;
                double rem = _virtualIndex - si;
                double vOff = rem * KernelOffsets;
                int oi = (int)vOff;
                int k1 = oi * KernelSize, k2 = k1 + KernelSize;
                int ip = r1 + si;
                float sum1 = 0, sum2 = 0;
                for (int i = 0; i < KernelSize; i++)
                {
                    float x = input[ip + i];
                    sum1 += x * k[k1 + i];
                    sum2 += x * k[k2 + i];
                }
                double f = vOff - oi;
                dst[dstOff++] = (float)((1.0 - f) * sum1 + f * sum2);
                _virtualIndex += _scale;
                if (--frames == 0)
                    return;
            }
            _virtualIndex -= BlockSize;
            Array.Copy(input, r3, input, r1, KernelSize / 2);
            Array.Copy(input, r4, input, r2, KernelSize / 2);
            Consume(r5, BlockSize);
        }
    }
}
