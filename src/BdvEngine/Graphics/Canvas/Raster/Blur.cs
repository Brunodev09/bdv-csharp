namespace BdvEngine.CanvasRaster;

/// <summary>
/// Skia's CPU Gaussian approximation (SkMaskBlurFilter "PlanGauss" / SVG feGaussianBlur): for σ ≥ 2 three box passes
/// of size d = ⌊σ·3·√(2π)/4 + ½⌋ (two of d and one of d+1 when d is even), integer sums, rounded; below σ = 2 a true
/// Gaussian kernel. Separable, X then Y, 8-bit intermediate — like Chrome's shadowBlur (σ = blur/2) and filter: blur(σ).
/// </summary>
internal static class Blur
{
    private sealed class Kernel
    {
        public int[] K = Array.Empty<int>(); public int Radius; public ulong Weight; public bool Gauss; public int S0, S1, S2;
    }

    // [wyrdmark-perf-ui] kernels are immutable once made: kept per sigma (a shadowed draw built its arrays every call)
    private static readonly Dictionary<double, Kernel> _kernels = new();
    private static Kernel Make(double sigma)
    {
        lock (_kernels)
        {
            if (_kernels.TryGetValue(sigma, out var hit))
                return hit;
            var made = MakeNew(sigma);
            if (_kernels.Count > 256)
                _kernels.Clear();
            _kernels[sigma] = made;
            return made;
        }
    }
    /// <summary>[perf-canvas] Skia's blur IMAGE filter (canvas <c>filter: blur()</c>, <c>drop-shadow()</c> — SkBlurImageFilter's
    /// GaussPass): the three-box approximation at every σ, window d = max(1, ⌊σ·3·√(2π)/4 + ½⌋); d = 1 (σ below ≈ 0.798) is no
    /// blur at all along that axis. (The mask filter behind <c>shadowBlur</c> takes a true Gaussian below σ 2: <see cref="Make"/>.)</summary>
    private static readonly Dictionary<double, Kernel?> _boxKernels = new();
    private static Kernel? MakeBox(double sigma)
    {
        lock (_boxKernels)
        {
            if (_boxKernels.TryGetValue(sigma, out var hit))
                return hit;
            int window = Math.Max(1, (int)Math.Floor(sigma * 3 * Math.Sqrt(2 * Math.PI) / 4 + 0.5));
            Kernel? made = window <= 1 ? null : sigma >= 2 ? MakeNew(sigma) : BoxKernel(window);
            if (_boxKernels.Count > 256)
                _boxKernels.Clear();
            _boxKernels[sigma] = made;
            return made;
        }
    }
    private static Kernel BoxKernel(int window)
    {
        var k = new Kernel();
        int s0 = window, s1 = window, s2 = (window & 1) == 1 ? window : window + 1;
        int[] kk = Conv(Conv(Ones(s0), Ones(s1)), Ones(s2));
        k.K = kk;
        k.Radius = kk.Length / 2;
        k.S0 = s0;
        k.S1 = s1;
        k.S2 = s2;
        long divisor = (window & 1) == 1 ? (long)window * window * window : (long)window * window * window + (long)window * window;
        k.Weight = (ulong)Math.Round(1.0 / divisor * (1UL << 32));
        return k;
    }

    /// <summary>[perf-canvas] Blur as Skia's blur image filter does on the CPU (see <see cref="MakeBox"/>).</summary>
    public static void BlurImageFilterInPlace(byte[] data, int w, int h, int channels, double sigmaX, double sigmaY)
    {
        if (w <= 0 || h <= 0)
            return;
        var kx = sigmaX > 0.03 ? MakeBox(sigmaX) : null;
        var ky = sigmaY > 0.03 ? MakeBox(sigmaY) : null;
        if (kx == null && ky == null)
            return;
        var tmp = Canvas2D.FastPaths && _tmp is { } t0 && t0.Length >= data.Length ? t0 : _tmp = new byte[data.Length];
        if (kx != null)
            Pass(data, tmp, w, h, channels, kx, horizontal: true);
        else
            Array.Copy(data, tmp, data.Length);
        if (ky != null)
            Pass(tmp, data, w, h, channels, ky, horizontal: false);
        else
            Array.Copy(tmp, data, data.Length);
    }

    /// <summary>[wyrdmark-perf-ui] How far (px) one blur pass reaches: an output depends on the inputs within ± this.</summary>
    internal static int Reach(double sigma) => sigma > 0.03 ? Make(sigma).Radius : 0;

    private static Kernel MakeNew(double sigma)
    {
        var k = new Kernel();
        if (sigma >= 2)
        {
            int window = Math.Max(1, (int)Math.Floor(sigma * 3 * Math.Sqrt(2 * Math.PI) / 4 + 0.5));
            int s0 = window, s1 = window, s2 = (window & 1) == 1 ? window : window + 1;
            int[] kk = Conv(Conv(Ones(s0), Ones(s1)), Ones(s2));
            k.K = kk;
            k.Radius = kk.Length / 2;
            k.S0 = s0;
            k.S1 = s1;
            k.S2 = s2;
            long divisor = (window & 1) == 1 ? (long)window * window * window : (long)window * window * window + (long)window * window;
            k.Weight = (ulong)Math.Round(1.0 / divisor * (1UL << 32));
            return k;
        }
        // small sigma: Gaussian with 16.16 weights summing to 65536
        int radius = Math.Max(1, (int)Math.Ceiling(sigma * 3));
        var wts = new double[2 * radius + 1];
        double sum = 0;
        for (int i = -radius; i <= radius; i++)
        {
            wts[i + radius] = Math.Exp(-(i * i) / (2 * sigma * sigma));
            sum += wts[i + radius];
        }
        var ik = new int[wts.Length];
        int tot = 0;
        for (int i = 0; i < wts.Length; i++)
        {
            ik[i] = (int)Math.Round(wts[i] / sum * 65536);
            tot += ik[i];
        }
        ik[radius] += 65536 - tot;
        k.K = ik;
        k.Radius = radius;
        k.Gauss = true;
        return k;
    }

    private static int[] Ones(int n)
    {
        var a = new int[n];
        Array.Fill(a, 1);
        return a;
    }
    private static int[] Conv(int[] a, int[] b)
    {
        var r = new int[a.Length + b.Length - 1];
        for (int i = 0; i < a.Length; i++)
        for (int j = 0; j < b.Length; j++)
            r[i + j] += a[i] * b[j];
        return r;
    }

    private static byte Out(Kernel k, long sum)
    {
        if (k.Gauss)
        {
            long v = (sum + 32768) >> 16;
            return (byte)(v > 255 ? 255 : v < 0 ? 0 : v);
        }
        ulong r = ((ulong)sum * k.Weight + (1UL << 31)) >> 32;
        return (byte)(r > 255 ? 255 : r);
    }

    /// <summary>Blur <paramref name="channels"/>-interleaved 8-bit data in place (1 = A8 mask, 4 = premul RGBA).</summary>
    [ThreadStatic] private static byte[]? _tmp;
    public static void BlurInPlace(byte[] data, int w, int h, int channels, double sigmaX, double sigmaY)
    {
        if (w <= 0 || h <= 0)
            return;
        // [wyrdmark-perf-ui] a per-thread scratch (every shadowed / blurred canvas draw allocated one as large as the layer)
        var tmp = Canvas2D.FastPaths && _tmp is { } t0 && t0.Length >= data.Length ? t0 : _tmp = new byte[data.Length];
        if (sigmaX > 0.03)
            Pass(data, tmp, w, h, channels, Make(sigmaX), horizontal: true);
        else
            Array.Copy(data, tmp, data.Length);
        if (sigmaY > 0.03)
            Pass(tmp, data, w, h, channels, Make(sigmaY), horizontal: false);
        else
            Array.Copy(tmp, data, data.Length);
    }

    private static void Pass(byte[] src, byte[] dst, int w, int h, int ch, Kernel k, bool horizontal)
    {
        int lines = horizontal ? h : w, len = horizontal ? w : h;
        int stride = horizontal ? ch : w * ch;          // step along the line
        int lineStep = horizontal ? w * ch : ch;         // step between lines
        var K = k.K;
        int R = k.Radius;
        if (!k.Gauss)
        {
            // the 3-box kernel as three running sums (exact: the same integer sums as the full convolution, O(1) per pixel)
            int L = K.Length;   // = 2R + 1 (odd)
            Parallel.For(0, lines, new ParallelOptions { MaxDegreeOfParallelism = lines * len > 65536 ? -1 : 1 }, () => new long[3 * (len + L)], (line, _, buf) =>
            {
                int baseIdx = line * lineStep, n = len + L;
                var b = buf.AsSpan(0, n);
                var c = buf.AsSpan(n, n);
                var d = buf.AsSpan(2 * n, n);
                for (int ch0 = 0; ch0 < ch; ch0++)
                {
                    // b[q] = Σ a[q-S0+1 .. q], c = box S1 of b, d = box S2 of c (a is 0 outside [0, len))
                    long acc = 0;
                    for (int q = 0; q < n; q++)
                    {
                        if (q < len)
                            acc += src[baseIdx + q * stride + ch0];
                        int o = q - k.S0;
                        if (o >= 0 && o < len)
                            acc -= src[baseIdx + o * stride + ch0];
                        b[q] = acc;
                    }
                    acc = 0;
                    for (int q = 0; q < n; q++)
                    {
                        acc += b[q];
                        if (q >= k.S1)
                            acc -= b[q - k.S1];
                        c[q] = acc;
                    }
                    acc = 0;
                    for (int q = 0; q < n; q++)
                    {
                        acc += c[q];
                        if (q >= k.S2)
                            acc -= c[q - k.S2];
                        d[q] = acc;
                    }
                    // the kernel is symmetric: output i = Σ_j a[j]·K[j − i + R] = d[i + R]
                    for (int i = 0; i < len; i++)
                        dst[baseIdx + i * stride + ch0] = Out(k, d[i + R]);
                }
                return buf;
            }, _ => { });
            return;
        }
        Parallel.For(0, lines, new ParallelOptions { MaxDegreeOfParallelism = lines * len > 65536 ? -1 : 1 }, line =>
        {
            int baseIdx = line * lineStep;
            for (int c = 0; c < ch; c++)
            {
                for (int i = 0; i < len; i++)
                {
                    long sum = 0;
                    int j0 = Math.Max(0, i - R), j1 = Math.Min(len - 1, i + R);
                    for (int j = j0; j <= j1; j++)
                    {
                        int v = src[baseIdx + j * stride + c];
                        if (v != 0)
                            sum += (long)v * K[j - i + R];
                    }
                    dst[baseIdx + i * stride + c] = Out(k, sum);
                }
            }
        });
    }
}
