using System.Numerics;
using System.Runtime.InteropServices;

namespace BdvEngine;

/// <summary>
/// Complex FFT for the native audio code (split real / imaginary arrays): Apple's vDSP DFT on macOS — run on
/// 64-byte-aligned buffers, so results don't depend on where the managed arrays happen to sit — else a managed radix-2
/// with precomputed twiddles. Forward is unnormalised; <see cref="Inverse"/> divides by N, so Inverse(Forward(x)) = x.
/// One instance per thread (it owns its scratch).
/// </summary>
internal sealed unsafe class Fft : IDisposable
{
    public readonly int N;
    private readonly nint _fwd, _inv;
    private readonly float* _ar, _ai, _br, _bi;
    private readonly float[] _twr, _twi;
    private readonly int[] _rev;

    public Fft(int n)
    {
        if (n < 4 || (n & (n - 1)) != 0)
            throw new ArgumentException("FFT size must be a power of two ≥ 4");
        N = n;
        _fwd = Vdsp.DftSetup(n, inverse: false);
        _inv = _fwd != 0 ? Vdsp.DftSetup(n, inverse: true) : 0;
        if (_fwd != 0 && _inv != 0)
        {
            _ar = (float*)NativeMemory.AlignedAlloc((nuint)(n * 4), 64);
            _ai = (float*)NativeMemory.AlignedAlloc((nuint)(n * 4), 64);
            _br = (float*)NativeMemory.AlignedAlloc((nuint)(n * 4), 64);
            _bi = (float*)NativeMemory.AlignedAlloc((nuint)(n * 4), 64);
        }
        _twr = new float[n / 2];
        _twi = new float[n / 2];
        for (int k = 0; k < n / 2; k++)
        {
            double a = -2 * Math.PI * k / n;
            _twr[k] = (float)Math.Cos(a);
            _twi[k] = (float)Math.Sin(a);
        }
        _rev = new int[n];
        int bits = 0;
        while ((1 << bits) < n)
            bits++;
        for (int i = 0; i < n; i++)
        {
            int r = 0;
            for (int b = 0; b < bits; b++)
            if ((i & (1 << b)) != 0)
                r |= 1 << (bits - 1 - b);
            _rev[i] = r;
        }
    }

    public string Backend => _ar != null ? "vDSP" : "managed";

    public void Forward(float[] inR, float[] inI, float[] outR, float[] outI) => Run(inR, inI, outR, outI, false);

    public void Inverse(float[] inR, float[] inI, float[] outR, float[] outI)
    {
        Run(inR, inI, outR, outI, true);
        float k = 1f / N;
        int i = 0;
        if (Vector.IsHardwareAccelerated)
        {
            var kv = new Vector<float>(k);
            int vw = Vector<float>.Count;
            for (; i + vw <= N; i += vw)
            {
                (new Vector<float>(outR, i) * kv).CopyTo(outR, i);
                (new Vector<float>(outI, i) * kv).CopyTo(outI, i);
            }
        }
        for (; i < N; i++)
        {
            outR[i] *= k;
            outI[i] *= k;
        }
    }

    private void Run(float[] inR, float[] inI, float[] outR, float[] outI, bool inverse)
    {
        int n = N;
        if (_ar != null)
        {
            new ReadOnlySpan<float>(inR, 0, n).CopyTo(new Span<float>(_ar, n));
            new ReadOnlySpan<float>(inI, 0, n).CopyTo(new Span<float>(_ai, n));
            Vdsp.Dft(inverse ? _inv : _fwd, _ar, _ai, _br, _bi);
            new ReadOnlySpan<float>(_br, n).CopyTo(outR);
            new ReadOnlySpan<float>(_bi, n).CopyTo(outI);
            return;
        }
        for (int i = 0; i < n; i++)
        {
            int r = _rev[i];
            outR[r] = inR[i];
            outI[r] = inI[i];
        }
        float sign = inverse ? -1f : 1f;
        for (int size = 2; size <= n; size <<= 1)
        {
            int half = size >> 1, step = n / size;
            for (int start = 0; start < n; start += size)
                for (int k = 0; k < half; k++)
                {
                    float wr = _twr[k * step], wi = sign * _twi[k * step];
                    int a = start + k, b = a + half;
                    float xr = outR[b] * wr - outI[b] * wi, xi = outR[b] * wi + outI[b] * wr;
                    outR[b] = outR[a] - xr;
                    outI[b] = outI[a] - xi;
                    outR[a] += xr;
                    outI[a] += xi;
                }
        }
    }

    public void Dispose()
    {
        if (_ar != null)
        {
            NativeMemory.AlignedFree(_ar);
            NativeMemory.AlignedFree(_ai);
            NativeMemory.AlignedFree(_br);
            NativeMemory.AlignedFree(_bi);
        }
    }
}
