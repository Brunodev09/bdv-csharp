// [wyrdmark-ocean] A SIMD 2D complex FFT for square power-of-two grids (the CPU half of the ocean).
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace BdvEngine;

/// <summary>
/// [wyrdmark-ocean] In-place 2D complex FFT of an n×n grid held as two float planes (real, imaginary), n a power of two ≥ 8.
/// Radix-2 over whole ROWS: every butterfly combines two rows element-wise, so the inner loop runs on contiguous memory with
/// <see cref="Vector{T}"/> (NEON / AVX), no gathers. The 2D transform is: rows-as-vectors pass (along z), transpose, the
/// same pass again (along x), transpose back. Allocation-free once constructed (one instance per thread).
/// </summary>
public sealed class OceanFft
{
    public readonly int N;
    private readonly int _log;
    private readonly float[] _twr, _twi;   // exp(+2πi k / n), k < n/2 (the inverse transform's twiddles)
    private readonly int[] _rev;

    public OceanFft(int n)
    {
        if (n < 8 || (n & (n - 1)) != 0)
            throw new ArgumentException("OceanFft: n must be a power of two ≥ 8");
        if (n % Vector<float>.Count != 0)
            throw new ArgumentException("OceanFft: n must be a multiple of the SIMD width");
        N = n;
        _log = BitOperations.Log2((uint)n);
        _twr = new float[n / 2];
        _twi = new float[n / 2];
        for (int k = 0; k < n / 2; k++)
        {
            double a = 2 * Math.PI * k / n;
            _twr[k] = (float)Math.Cos(a);
            _twi[k] = (float)Math.Sin(a);
        }
        _rev = new int[n];
        for (int i = 0; i < n; i++)
        {
            int r = 0, v = i;
            for (int b = 0; b < _log; b++)
            {
                r = (r << 1) | (v & 1);
                v >>= 1;
            }
            _rev[i] = r;
        }
    }

    /// <summary>f(x) = Σ_k F(k) e^{+i k·x} (no 1/n²): the inverse transform, unnormalised. Index = z·n + x, standard order.</summary>
    public void Inverse2D(Span<float> re, Span<float> im)
    {
        Columns(re, im);
        Transpose(re);
        Transpose(im);
        Columns(re, im);
        Transpose(re);
        Transpose(im);
    }

    /// <summary><see cref="Inverse2D"/> without the final transpose: the result is stored TRANSPOSED (index = x·n + z) — half the
    /// transposes, for callers that read the grid out once anyway.</summary>
    public void Inverse2DTransposed(Span<float> re, Span<float> im)
    {
        Columns(re, im);
        Transpose(re);
        Transpose(im);
        Columns(re, im);
    }

    /// <summary>The 1D inverse transform along z of every column (rows are vectors).</summary>
    private void Columns(Span<float> re, Span<float> im)
    {
        int n = N;
        // bit-reversal permutation of the rows
        for (int i = 0; i < n; i++)
        {
            int j = _rev[i];
            if (j <= i)
                continue;
            re.Slice(i * n, n).CopyTo(_swap);
            re.Slice(j * n, n).CopyTo(re.Slice(i * n, n));
            _swap.AsSpan(0, n).CopyTo(re.Slice(j * n, n));
            im.Slice(i * n, n).CopyTo(_swap);
            im.Slice(j * n, n).CopyTo(im.Slice(i * n, n));
            _swap.AsSpan(0, n).CopyTo(im.Slice(j * n, n));
        }
        var vre = MemoryMarshal.Cast<float, Vector<float>>(re);
        var vim = MemoryMarshal.Cast<float, Vector<float>>(im);
        int vpr = n / Vector<float>.Count;   // vectors per row
        for (int len = 2; len <= n; len <<= 1)
        {
            int half = len >> 1, step = n / len;
            for (int j = 0; j < half; j++)
            {
                var wr = new Vector<float>(_twr[j * step]);
                var wi = new Vector<float>(_twi[j * step]);
                bool trivial = j == 0;
                for (int s = 0; s < n; s += len)
                {
                    int a = (s + j) * vpr, b = (s + j + half) * vpr;
                    for (int x = 0; x < vpr; x++)
                    {
                        Vector<float> br = vre[b + x], bi = vim[b + x], tr, ti;
                        if (trivial)
                        {
                            tr = br;
                            ti = bi;
                        }
                        else
                        {
                            tr = br * wr - bi * wi;
                            ti = br * wi + bi * wr;
                        }
                        Vector<float> ar = vre[a + x], ai = vim[a + x];
                        vre[b + x] = ar - tr;
                        vim[b + x] = ai - ti;
                        vre[a + x] = ar + tr;
                        vim[a + x] = ai + ti;
                    }
                }
            }
        }
    }

    private float[] _swap => _swapArr ??= new float[N];
    private float[]? _swapArr;

    /// <summary>In-place square transpose, 4×4 tiles: a tile pair is loaded as eight Vector4 rows and stored back transposed.</summary>
    private void Transpose(Span<float> m)
    {
        int n = N;
        var v = MemoryMarshal.Cast<float, Vector4>(m);
        int vr = n / 4;   // Vector4s per row
        for (int bi = 0; bi < n; bi += 4)
            for (int bj = bi; bj < n; bj += 4)
            {
                // tile A at (bi, bj), tile B at (bj, bi)
                int a0 = bi * vr + bj / 4, b0 = bj * vr + bi / 4;
                Vector4 a1 = v[a0], a2 = v[a0 + vr], a3 = v[a0 + 2 * vr], a4 = v[a0 + 3 * vr];
                var ta1 = new Vector4(a1.X, a2.X, a3.X, a4.X);
                var ta2 = new Vector4(a1.Y, a2.Y, a3.Y, a4.Y);
                var ta3 = new Vector4(a1.Z, a2.Z, a3.Z, a4.Z);
                var ta4 = new Vector4(a1.W, a2.W, a3.W, a4.W);
                if (bi == bj)
                {
                    v[a0] = ta1;
                    v[a0 + vr] = ta2;
                    v[a0 + 2 * vr] = ta3;
                    v[a0 + 3 * vr] = ta4;
                    continue;
                }
                Vector4 b1 = v[b0], b2 = v[b0 + vr], b3 = v[b0 + 2 * vr], b4 = v[b0 + 3 * vr];
                v[a0] = new Vector4(b1.X, b2.X, b3.X, b4.X);
                v[a0 + vr] = new Vector4(b1.Y, b2.Y, b3.Y, b4.Y);
                v[a0 + 2 * vr] = new Vector4(b1.Z, b2.Z, b3.Z, b4.Z);
                v[a0 + 3 * vr] = new Vector4(b1.W, b2.W, b3.W, b4.W);
                v[b0] = ta1;
                v[b0 + vr] = ta2;
                v[b0 + 2 * vr] = ta3;
                v[b0 + 3 * vr] = ta4;
            }
    }
}
