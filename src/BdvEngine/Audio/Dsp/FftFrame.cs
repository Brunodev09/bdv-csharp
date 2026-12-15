namespace BdvEngine;

// 2026-12-14 (engine refactor): shared by the engine's native spatial audio (Audio/Spatial: HRTF minimum-phase kernels)
// and BdvEngine.WebCompat's Web Audio nodes (convolver, analyser, HRTF panner), so it lives in the engine.

/// <summary>
/// Chrome's <c>FFTFrame</c> (with the RustFFT backend Chrome 154 ships): a real FFT of size N held as
/// N/2 packed bins — <c>Real[0]</c> = DC, <c>Imag[0]</c> = Nyquist — computed with a half-size complex FFT
/// and the same even/odd reconstruction as <c>rustfft_ffi.rs</c>. The complex FFT here runs in double
/// precision (RustFFT runs in float), so bins agree with Chrome to float rounding (~1e-7 relative).
/// Forward is the plain DFT, inverse is scaled so <c>x == IFFT(FFT(x))</c>.
/// </summary>
internal sealed unsafe class FftFrame
{
    public readonly int Size;
    private readonly bool _vdsp;      // Accelerate's vDSP_fft_zrip (macOS), else the managed FFT
    private readonly int _log2;
    private float[]? _pad;
    public readonly float[] Real, Imag;
    private readonly ComplexFft _fft;
    private readonly double[] _twRe, _twIm;      // 0.5·W^k, W = e^{-2πi/N}, k < N/2 (as rustfft_ffi, rounded to float) — shared per size
    // [perf-mem] the managed FFT's scratch, made on first use: a frame that only holds bins (HRTF kernels, convolver
    // partitions, wavetables) or runs on vDSP never needs it. Twiddles are shared per size. Per 512-point frame this was
    // 11 KB (two twiddle + two scratch double arrays + the pad) for 2 KB of bins: the 48 kHz HRTF database's 3,840 kernels
    // took 42 MB (Chrome's: ~8 MB).
    private double[] _zr = null!, _zi = null!;   // (EnsureScratch at the top of every managed transform)
    private void EnsureScratch()
    {
        if (_zr == null)
        {
            _zr = new double[Size / 2];
            _zi = new double[Size / 2];
        }
    }

    private static readonly Dictionary<int, ComplexFft> _plans = new();
    private static readonly Dictionary<int, (double[] Re, double[] Im)> _twiddles = new();

    /// <param name="allowVdsp">false forces the managed double-precision FFT (wavetables: built once, and
    /// closer to Chrome's RustFFT tables than vDSP's float FFT).</param>
    public FftFrame(int size, bool allowVdsp = true)
    {
        if (size < 2 || (size & (size - 1)) != 0)
            throw new ArgumentException("FFT size must be a power of two");
        Size = size;
        int half = size / 2;
        Real = new float[half];
        Imag = new float[half];
        while ((1 << _log2) < size)
            _log2++;
        _vdsp = allowVdsp && Accelerate.Use && size >= 4;
        lock (_plans)
        {
            if (!_plans.TryGetValue(half, out var p))
            {
                p = new ComplexFft(half);
                _plans[half] = p;
            }
            _fft = p;
            if (!_twiddles.TryGetValue(size, out var tw))
            {
                tw = (new double[half], new double[half]);
                for (int k = 0; k < half; k++)
                {
                    double angle = -2.0 * Math.PI * k / size;
                    tw.Re[k] = (float)(0.5 * Math.Cos(angle));
                    tw.Im[k] = (float)(0.5 * Math.Sin(angle));
                }
                _twiddles[size] = tw;
            }
            _twRe = tw.Re;
            _twIm = tw.Im;
        }
    }

    /// <summary>[perf-mem] Drop the transform scratch (a frame kept only for its bins: kernels). Made again if needed.</summary>
    public void TrimScratch()
    {
        _pad = null;
        _zr = null!;
        _zi = null!;
    }

    /// <summary>Forward FFT of <paramref name="data"/> (length ≥ Size) into Real/Imag.</summary>
    public void DoFFT(ReadOnlySpan<float> data)
    {
        if (_vdsp)
        {
            fixed (float* d = data, r = Real, im = Imag)
                Accelerate.RealFft(d, r, im, Size, _log2);
            return;
        }
        int half = Size / 2;
        EnsureScratch();
        for (int m = 0; m < half; m++)
        {
            _zr[m] = data[2 * m];
            _zi[m] = data[2 * m + 1];
        }
        _fft.Transform(_zr, _zi, inverse: false);
        Reconstruct();
    }

    /// <summary>Zero-padded forward FFT (impulse responses shorter than the FFT).</summary>
    public void DoPaddedFFT(ReadOnlySpan<float> data)
    {
        if (_vdsp)
        {
            _pad ??= new float[Size];
            Array.Clear(_pad);
            data[..Math.Min(data.Length, Size)].CopyTo(_pad);
            DoFFT(_pad);
            return;
        }
        int half = Size / 2;
        EnsureScratch();
        for (int m = 0; m < half; m++)
        {
            int i0 = 2 * m, i1 = 2 * m + 1;
            _zr[m] = i0 < data.Length ? data[i0] : 0;
            _zi[m] = i1 < data.Length ? data[i1] : 0;
        }
        _fft.Transform(_zr, _zi, inverse: false);
        Reconstruct();
    }

    private void Reconstruct()
    {
        int half = Size / 2;
        int limit = (half - 1) / 2;
        Real[0] = (float)(_zr[0] + _zi[0]);
        Imag[0] = (float)(_zr[0] - _zi[0]);
        for (int k = 1; k <= limit; k++)
        {
            double zkr = _zr[k], zki = _zi[k], zmr = _zr[half - k], zmi = _zi[half - k];
            double fer = 0.5 * (zkr + zmr), fei = 0.5 * (zki - zmi);
            double for_ = zki + zmi, foi = -(zkr - zmr);
            double wr = _twRe[k] * for_ - _twIm[k] * foi;
            double wi = _twRe[k] * foi + _twIm[k] * for_;
            Real[k] = (float)(fer + wr);
            Imag[k] = (float)(fei + wi);
            Real[half - k] = (float)(fer - wr);
            Imag[half - k] = (float)(-(fei - wi));
        }
        if ((half & 1) == 0 && half >= 2)
        {
            int k = half / 2;
            Real[k] = (float)_zr[k];
            Imag[k] = (float)(-_zi[k]);
        }
    }

    /// <summary>Inverse FFT of Real/Imag into <paramref name="data"/> (length ≥ Size).</summary>
    public void DoInverseFFT(Span<float> data)
    {
        if (_vdsp)
        {
            // vDSP transforms in place: the bins are consumed (as in Chrome's Mac FFTFrame).
            fixed (float* d = data, r = Real, im = Imag)
                Accelerate.RealIfft(r, im, d, Size, _log2);
            return;
        }
        int half = Size / 2;
        int limit = (half - 1) / 2;
        EnsureScratch();
        _zr[0] = 0.5 * ((double)Real[0] + Imag[0]);
        _zi[0] = 0.5 * ((double)Real[0] - Imag[0]);
        for (int k = 1; k <= limit; k++)
        {
            double rk = Real[k], ik = Imag[k], rm = Real[half - k], im = Imag[half - k];
            // x_k = (rk, ik), x_mk_conj = (rm, -im)
            double fer = (rk + rm) * 0.5, fei = (ik - im) * 0.5;
            double dr = rk - rm, di = ik + im;
            // f_odd = conj(tw) * diff
            double tr = _twRe[k], ti = -_twIm[k];
            double odr = tr * dr - ti * di, odi = tr * di + ti * dr;
            // i * f_odd = (-odi, odr)
            _zr[k] = fer - odi;
            _zi[k] = fei + odr;
            // conj(f_even - i f_odd)
            _zr[half - k] = fer + odi;
            _zi[half - k] = -(fei - odr);
        }
        if ((half & 1) == 0 && half >= 2)
        {
            int k = half / 2;
            _zr[k] = Real[k];
            _zi[k] = -Imag[k];
        }
        _fft.Transform(_zr, _zi, inverse: true);
        double scale = 1.0 / half;
        for (int m = 0; m < half; m++)
        {
            data[2 * m] = (float)(_zr[m] * scale);
            data[2 * m + 1] = (float)(_zi[m] * scale);
        }
    }

    /// <summary>this ·= frame (bin-wise complex multiply; DC and Nyquist are real).</summary>
    public void Multiply(FftFrame frame)
    {
        float real0 = Real[0], imag0 = Imag[0];
        var r2 = frame.Real;
        var i2 = frame.Imag;
        if (_vdsp)
        {
            fixed (float* ra = Real, ia = Imag, rb = r2, ib = i2)
                Accelerate.Zvmul(ra, ia, rb, ib, ra, ia, Real.Length);
        }
        else
        {
            for (int k = 0; k < Real.Length; k++)
            {
                float a = Real[k], b = Imag[k], c = r2[k], d = i2[k];
                Real[k] = a * c - b * d;
                Imag[k] = a * d + b * c;
            }
        }
        Real[0] = real0 * r2[0];
        Imag[0] = imag0 * i2[0];
    }

    public bool IsFinite()
    {
        for (int k = 0; k < Real.Length; k++)
        if (!float.IsFinite(Real[k]) || !float.IsFinite(Imag[k]))
            return false;
        return true;
    }

    public void ScaleFFT(float factor)
    {
        for (int k = 0; k < Real.Length; k++)
        {
            Real[k] *= factor;
            Imag[k] *= factor;
        }
    }

    /// <summary>Which FFT backs this frame ("vDSP" or "managed").</summary>
    public string Backend => _vdsp ? "vDSP" : "managed";
}

/// <summary>Iterative radix-2 complex FFT (double precision, unnormalised; inverse uses e^{+i}), with
/// per-stage contiguous twiddles and a precomputed bit-reversal swap list.</summary>
internal sealed unsafe class ComplexFft
{
    private readonly int _n;
    private readonly int[] _swaps;          // pairs (i, j), i < j
    private readonly double[] _twRe, _twIm; // stage with half-size h stores h twiddles at offset h-1

    public ComplexFft(int n)
    {
        _n = n;
        int bits = 0;
        while ((1 << bits) < n)
            bits++;
        var swaps = new List<int>();
        for (int i = 0; i < n; i++)
        {
            int r = 0;
            for (int b = 0; b < bits; b++)
            if ((i & (1 << b)) != 0)
                r |= 1 << (bits - 1 - b);
            if (r > i)
            {
                swaps.Add(i);
                swaps.Add(r);
            }
        }
        _swaps = swaps.ToArray();
        _twRe = new double[Math.Max(1, n)];
        _twIm = new double[Math.Max(1, n)];
        for (int h = 1; h < n; h <<= 1)
            for (int k = 0; k < h; k++)
            {
                double a = -Math.PI * k / h;
                _twRe[h - 1 + k] = Math.Cos(a);
                _twIm[h - 1 + k] = Math.Sin(a);
            }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    public void Transform(double[] re, double[] im, bool inverse)
    {
        int n = _n;
        if (n <= 1)
            return;
        fixed (double* r = re, m = im, tr = _twRe, ti = _twIm)
        fixed (int* sw = _swaps)
        {
            for (int s = 0; s < _swaps.Length; s += 2)
            {
                int a = sw[s], b = sw[s + 1];
                double t0 = r[a];
                r[a] = r[b];
                r[b] = t0;
                double t1 = m[a];
                m[a] = m[b];
                m[b] = t1;
            }
            // size-2 butterflies (twiddle 1)
            for (int a = 0; a < n; a += 2)
            {
                double xr = r[a + 1], xi = m[a + 1];
                r[a + 1] = r[a] - xr;
                m[a + 1] = m[a] - xi;
                r[a] += xr;
                m[a] += xi;
            }
            double sgn = inverse ? -1.0 : 1.0;
            for (int h = 2; h < n; h <<= 1)
            {
                double* wr = tr + h - 1, wi = ti + h - 1;
                int size = h << 1;
                for (int start = 0; start < n; start += size)
                {
                    double* ar = r + start, ai = m + start, br = ar + h, bi = ai + h;
                    for (int k = 0; k < h; k++)
                    {
                        double c = wr[k], d = sgn * wi[k];
                        double xr = br[k] * c - bi[k] * d;
                        double xi = br[k] * d + bi[k] * c;
                        double yr = ar[k], yi = ai[k];
                        br[k] = yr - xr;
                        bi[k] = yi - xi;
                        ar[k] = yr + xr;
                        ai[k] = yi + xi;
                    }
                }
            }
        }
    }
}
