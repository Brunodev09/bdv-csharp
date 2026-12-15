namespace BdvEngine.WebAudio.Internal;

/// <summary>Blink's <c>HRTFPanner</c> (see <see cref="HrtfDatabase"/>).</summary>
internal sealed class HrtfPanner
{
    private readonly HrtfDatabase _db;
    private readonly float _sampleRate;
    private int _az1 = -1, _az2 = -1;
    private double _el1, _el2;
    private float _crossfadeX, _crossfadeIncr;
    private bool _selection2;   // false: set 1 is the current one
    private readonly Convolver _cl1, _cr1, _cl2, _cr2;
    private readonly DelayLine _dl, _dr;
    private readonly float[] _tl1 = new float[128], _tr1 = new float[128], _tl2 = new float[128], _tr2 = new float[128];
    private readonly float[] _segL = new float[128], _segR = new float[128];

    public HrtfPanner(float sampleRate)
    {
        _sampleRate = sampleRate;
        _db = HrtfDatabase.For(sampleRate);
        int fft = _db.FftSize;
        _cl1 = new Convolver(fft);
        _cr1 = new Convolver(fft);
        _cl2 = new Convolver(fft);
        _cr2 = new Convolver(fft);
        _dl = new DelayLine(sampleRate);
        _dr = new DelayLine(sampleRate);
    }

    /// <summary>Latency added by the convolution (frames).</summary>
    public int LatencyFrames => _db.FftSize / 2;

    public void Reset()
    {
        _az1 = _az2 = -1;
        _crossfadeX = 0;
        _crossfadeIncr = 0;
        _selection2 = false;
        _cl1.Reset();
        _cr1.Reset();
        _cl2.Reset();
        _cr2.Reset();
        _dl.Reset();
        _dr.Reset();
    }

    private static int AzimuthIndex(double azimuth, out double blend)
    {
        if (azimuth < 0)
            azimuth += 360.0;
        const int n = HrtfDatabase.Azimuths;
        double angleBetween = 360.0 / n;
        double f = azimuth / angleBetween;
        int idx = (int)f;
        blend = f - idx;
        return Math.Clamp(idx, 0, n - 1);
    }

    /// <summary>Pan one quantum. <paramref name="srcR"/> is null for a mono input.</summary>
    public void Pan(double desiredAzimuth, double elevation, float[] srcL, float[]? srcR, float[] dstL, float[] dstR, int frames)
    {
        double azimuth = -desiredAzimuth;   // IRCAM azimuths run the other way
        int desired = AzimuthIndex(azimuth, out double blend);
        if (_az1 == -1)
        {
            _az1 = desired;
            _el1 = elevation;
        }
        if (_az2 == -1)
        {
            _az2 = desired;
            _el2 = elevation;
        }
        float fadeFrames = _sampleRate <= 48000 ? 2048 : 4096;
        if (_crossfadeX == 0 && !_selection2)
        {
            if (desired != _az1 || elevation != _el1)
            {
                _crossfadeIncr = 1 / fadeFrames;
                _az2 = desired;
                _el2 = elevation;
            }
        }
        if (_crossfadeX == 1 && _selection2)
        {
            if (desired != _az2 || elevation != _el2)
            {
                _crossfadeIncr = -1 / fadeFrames;
                _az1 = desired;
                _el1 = elevation;
            }
        }
        srcR ??= srcL;
        const int seg = 128;
        for (int off = 0; off < frames; off += seg)
        {
            _db.GetKernels(blend, _az1, _el1, out var kl1, out var kr1, out double dl1, out double dr1);
            _db.GetKernels(blend, _az2, _el2, out var kl2, out var kr2, out double dl2, out double dr2);
            double delayL = (1 - _crossfadeX) * dl1 + _crossfadeX * dl2;
            double delayR = (1 - _crossfadeX) * dr1 + _crossfadeX * dr2;
            _dl.Process(srcL, off, _segL, seg, delayL);
            _dr.Process(srcR, off, _segR, seg, delayR);
            bool fading = _crossfadeIncr != 0;
            if (!_selection2 || fading)
            {
                _cl1.Process(kl1.Frame, _segL, fading ? _tl1 : dstL, fading ? 0 : off, seg);
                _cr1.Process(kr1.Frame, _segR, fading ? _tr1 : dstR, fading ? 0 : off, seg);
            }
            if (_selection2 || fading)
            {
                _cl2.Process(kl2.Frame, _segL, fading ? _tl2 : dstL, fading ? 0 : off, seg);
                _cr2.Process(kr2.Frame, _segR, fading ? _tr2 : dstR, fading ? 0 : off, seg);
            }
            if (fading)
            {
                float x = _crossfadeX, incr = _crossfadeIncr;
                for (int i = 0; i < seg; i++)
                {
                    dstL[off + i] = (1 - x) * _tl1[i] + x * _tl2[i];
                    dstR[off + i] = (1 - x) * _tr1[i] + x * _tr2[i];
                    x += incr;
                }
                _crossfadeX = x;
                if (_crossfadeIncr > 0 && Math.Abs(_crossfadeX - 1) < _crossfadeIncr)
                {
                    _selection2 = true;
                    _crossfadeX = 1;
                    _crossfadeIncr = 0;
                }
                else if (_crossfadeIncr < 0 && Math.Abs(_crossfadeX) < -_crossfadeIncr)
                {
                    _selection2 = false;
                    _crossfadeX = 0;
                    _crossfadeIncr = 0;
                }
            }
        }
    }

    /// <summary>Blink's <c>FFTConvolver</c>: overlap-add with half-FFT blocks (input collected until half full).</summary>
    private sealed class Convolver
    {
        private readonly FftFrame _frame;
        private readonly int _half;
        private readonly float[] _in, _out, _overlap;
        private int _rw;

        public Convolver(int fftSize)
        {
            _frame = new FftFrame(fftSize);
            _half = fftSize / 2;
            _in = new float[fftSize];
            _out = new float[fftSize];
            _overlap = new float[_half];
        }

        public void Reset()
        {
            Array.Clear(_in);
            Array.Clear(_out);
            Array.Clear(_overlap);
            _rw = 0;
        }

        public void Process(FftFrame kernel, float[] src, float[] dst, int dstOff, int frames)
        {
            int divisions = _half <= frames ? frames / _half : 1;
            int size = divisions == 1 ? frames : _half;
            int s = 0, d = dstOff;
            for (int i = 0; i < divisions; i++, s += size, d += size)
            {
                Array.Copy(src, s, _in, _rw, size);
                Array.Copy(_out, _rw, dst, d, size);
                _rw += size;
                if (_rw == _half)
                {
                    _frame.DoFFT(_in);
                    _frame.Multiply(kernel);
                    _frame.DoInverseFFT(_out);
                    for (int k = 0; k < _half; k++)
                        _out[k] += _overlap[k];
                    Array.Copy(_out, _half, _overlap, 0, _half);
                    _rw = 0;
                }
            }
        }
    }

    /// <summary>Blink's k-rate <c>AudioDelayDSPKernel</c> (linear interpolation, ≤ 2 ms).</summary>
    private sealed class DelayLine
    {
        private readonly float[] _buf;
        private readonly float _sr;
        private int _w;
        private const double MaxDelay = 0.002;

        public DelayLine(float sr)
        {
            _sr = sr;
            _buf = new float[1 + (int)Math.Round(MaxDelay * sr) + 128];
        }

        public void Reset()
        {
            Array.Clear(_buf);
            _w = 0;
        }

        public void Process(float[] src, int srcOff, float[] dst, int frames, double delayFrames)
        {
            int len = _buf.Length;
            double delayTime = Math.Clamp(delayFrames / _sr, 0.0, MaxDelay);
            double desired = delayTime * _sr;
            double readPos = _w + len - desired;
            if (readPos >= len)
                readPos -= len;
            int r1 = (int)readPos;
            float f = (float)(readPos - r1);
            for (int i = 0; i < frames; i++)
            {
                _buf[_w] = src[srcOff + i];
                if (++_w == len)
                    _w = 0;
            }
            int r = r1;
            if (f == 0)
                for (int i = 0; i < frames; i++)
                {
                    dst[i] = _buf[r];
                    if (++r == len)
                        r = 0;
                }
            else
                for (int i = 0; i < frames; i++)
                {
                    int r2 = r + 1 == len ? 0 : r + 1;
                    dst[i] = (1 - f) * _buf[r] + f * _buf[r2];
                    if (++r == len)
                        r = 0;
                }
        }
    }
}
