using System.Runtime.CompilerServices;

namespace BdvEngine.WebAudio;

/// <summary>
/// fdlibm as V8 ships it (<c>src/base/ieee754.cc</c>, Sun's fdlibm as modified by Google — the same code as
/// Chromium's <c>third_party/fdlibm</c> that Blink's WebAudio calls): the functions behind JavaScript's
/// <c>Math.sin/cos/tan/asin/acos/atan/atan2/sinh/cosh/tanh/asinh/acosh/atanh/exp/expm1/log/log1p/log2/log10/cbrt</c>,
/// ported line by line so every result is bit-identical to V8's (node's) — not merely close, like
/// <see cref="System.Math"/> (the platform libm). Chrome compiles with <c>-ffp-contract=off</c> and .NET never
/// fuses either, so plain C# arithmetic rounds exactly like the C++. Verified bit for bit against node
/// (tools/check_webaudio.cs, sketches/fdlibm_vs_v8.cs).
/// <para><see cref="pow"/> is fdlibm's <c>__ieee754_pow</c> (Blink's audio code and V8's "legacy" pow); JavaScript's
/// <c>Math.pow</c> / <c>**</c> in V8 ≥ 12 calls the platform <c>std::pow</c> instead — see <see cref="V8Math.pow"/>.
/// The float helpers (<see cref="sinf"/>, <see cref="expf"/> …) are Blink's: the double function, rounded once.</para>
/// <code>using BdvEngine.WebAudio;
/// double y = Fdlibm.sin(x);        // == Math.sin(x) in node, every bit
/// </code>
/// </summary>
public static class Fdlibm
{
    // Word access through pointers (no BitConverter call: Debug builds run these unoptimised).
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe int Hi(double d) => (int)(*(ulong*)&d >> 32);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe uint Lo(double d) => *(uint*)&d;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe double Words(int hi, uint lo)
    {
        ulong b = ((ulong)(uint)hi << 32) | lo;
        return *(double*)&b;
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe double SetHi(double d, int hi)
    {
        ulong b = (*(ulong*)&d & 0x00000000FFFFFFFFUL) | ((ulong)(uint)hi << 32);
        return *(double*)&b;
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe double SetLo(double d, uint lo)
    {
        ulong b = (*(ulong*)&d & 0xFFFFFFFF00000000UL) | lo;
        return *(double*)&b;
    }

    // ── trig ─────────────────────────────────────────────────────────────────────────────────

    private static readonly int[] NPio2Hw =
    {
        0x3FF921FB, 0x400921FB, 0x4012D97C, 0x401921FB, 0x401F6A7A, 0x4022D97C,
        0x4025FDBB, 0x402921FB, 0x402C463A, 0x402F6A7A, 0x4031475C, 0x4032D97C,
        0x40346B9C, 0x4035FDBB, 0x40378FDB, 0x403921FB, 0x403AB41B, 0x403C463A,
        0x403DD85A, 0x403F6A7A, 0x40407E4C, 0x4041475C, 0x4042106C, 0x4042D97C,
        0x4043A28C, 0x40446B9C, 0x404534AC, 0x4045FDBB, 0x4046C6CB, 0x40478FDB,
        0x404858EB, 0x404921FB,
    };

    /// <summary>__ieee754_rem_pio2: x rem π/2 into (y0, y1), returning n (mod 8 for huge arguments).</summary>
    private static int RemPio2(double x, out double y0, out double y1)
    {
        const double half = 5.00000000000000000000e-01,
            invpio2 = 6.36619772367581382433e-01,
            pio2_1 = 1.57079632673412561417e+00,
            pio2_1t = 6.07710050650619224932e-11,
            pio2_2 = 6.07710050630396597660e-11,
            pio2_2t = 2.02226624879595063154e-21,
            pio2_3 = 2.02226624871116645580e-21,
            pio2_3t = 8.47842766036889956997e-32,
            two24 = 1.67772160000000000000e+07;
        double z, w, t, r, fn;
        int hx = Hi(x), ix = hx & 0x7FFFFFFF;
        if (ix <= 0x3FE921FB)
        {
            y0 = x;
            y1 = 0;
            return 0;
        }
        if (ix < 0x4002D97C)
        {
            if (hx > 0)
            {
                z = x - pio2_1;
                if (ix != 0x3FF921FB)
                {
                    y0 = z - pio2_1t;
                    y1 = (z - y0) - pio2_1t;
                }
                else
                {
                    z -= pio2_2;
                    y0 = z - pio2_2t;
                    y1 = (z - y0) - pio2_2t;
                }
                return 1;
            }
            z = x + pio2_1;
            if (ix != 0x3FF921FB)
            {
                y0 = z + pio2_1t;
                y1 = (z - y0) + pio2_1t;
            }
            else
            {
                z += pio2_2;
                y0 = z + pio2_2t;
                y1 = (z - y0) + pio2_2t;
            }
            return -1;
        }
        if (ix <= 0x413921FB)
        {
            t = Math.Abs(x);
            int n = (int)(t * invpio2 + half);
            fn = n;
            r = t - fn * pio2_1;
            w = fn * pio2_1t;
            if (n < 32 && ix != NPio2Hw[n - 1])
                y0 = r - w;
            else
            {
                int j = ix >> 20;
                y0 = r - w;
                int i = j - ((Hi(y0) >> 20) & 0x7FF);
                if (i > 16)
                {
                    t = r;
                    w = fn * pio2_2;
                    r = t - w;
                    w = fn * pio2_2t - ((t - r) - w);
                    y0 = r - w;
                    i = j - ((Hi(y0) >> 20) & 0x7FF);
                    if (i > 49)
                    {
                        t = r;
                        w = fn * pio2_3;
                        r = t - w;
                        w = fn * pio2_3t - ((t - r) - w);
                        y0 = r - w;
                    }
                }
            }
            y1 = (r - y0) - w;
            if (hx < 0)
            {
                y0 = -y0;
                y1 = -y1;
                return -n;
            }
            return n;
        }
        if (ix >= 0x7FF00000)
        {
            y0 = y1 = x - x;
            return 0;
        }
        // all other (large) arguments: z = scalbn(|x|, ilogb(x) - 23) split into 24-bit pieces
        double zz = SetLo(0.0, Lo(x));
        int e0 = (ix >> 20) - 1046;
        zz = SetHi(zz, ix - (int)((uint)e0 << 20));
        var tx = new double[3];
        for (int i = 0; i < 2; i++)
        {
            tx[i] = (int)zz;
            zz = (zz - tx[i]) * two24;
        }
        tx[2] = zz;
        int nx = 3;
        while (tx[nx - 1] == 0.0)
            nx--;
        var yy = new double[2];
        int nn = KernelRemPio2(tx, yy, e0, nx, 2);
        if (hx < 0)
        {
            y0 = -yy[0];
            y1 = -yy[1];
            return -nn;
        }
        y0 = yy[0];
        y1 = yy[1];
        return nn;
    }

    private static readonly int[] TwoOverPi =
    {
        0xA2F983, 0x6E4E44, 0x1529FC, 0x2757D1, 0xF534DD, 0xC0DB62, 0x95993C,
        0x439041, 0xFE5163, 0xABDEBB, 0xC561B7, 0x246E3A, 0x424DD2, 0xE00649,
        0x2EEA09, 0xD1921C, 0xFE1DEB, 0x1CB129, 0xA73EE8, 0x8235F5, 0x2EBB44,
        0x84E99C, 0x7026B4, 0x5F7E41, 0x3991D6, 0x398353, 0x39F49C, 0x845F8B,
        0xBDF928, 0x3B1FF8, 0x97FFDE, 0x05980F, 0xEF2F11, 0x8B5A0A, 0x6D1F6D,
        0x367ECF, 0x27CB09, 0xB74F46, 0x3F669E, 0x5FEA2D, 0x7527BA, 0xC7EBE5,
        0xF17B3D, 0x0739F7, 0x8A5292, 0xEA6BFB, 0x5FB11F, 0x8D5D08, 0x560330,
        0x46FC7B, 0x6BABF0, 0xCFBC20, 0x9AF436, 0x1DA9E3, 0x91615E, 0xE61B08,
        0x659985, 0x5F14A0, 0x68408D, 0xFFD880, 0x4D7327, 0x310606, 0x1556CA,
        0x73A8C9, 0x60E27B, 0xC08C6B,
    };

    private static readonly double[] PIo2 =
    {
        1.57079625129699707031e+00, 7.54978941586159635335e-08, 5.39030252995776476554e-15, 3.28200341580791294123e-22,
        1.27065575308067607349e-29, 1.22933308981111328932e-36, 2.73370053816464559624e-44, 2.16741683877804819444e-51,
    };

    private static readonly int[] InitJk = { 2, 3, 4, 6 };

    /// <summary>__kernel_rem_pio2 (prec 2 — the only precision __ieee754_rem_pio2 asks for).</summary>
    private static int KernelRemPio2(double[] x, double[] y, int e0, int nx, int prec)
    {
        const double zero = 0.0, one = 1.0, two24 = 1.67772160000000000000e+07, twon24 = 5.96046447753906250000e-08;
        int jz, jx, jv, jp, jk, carry, n, i, j, k, m, q0, ih;
        var iq = new int[20];
        double z, fw;
        var f = new double[20];
        var fq = new double[20];
        var q = new double[20];
        jk = InitJk[prec];
        jp = jk;
        jx = nx - 1;
        jv = (e0 - 3) / 24;
        if (jv < 0)
            jv = 0;
        q0 = e0 - 24 * (jv + 1);
        j = jv - jx;
        m = jx + jk;
        for (i = 0; i <= m; i++, j++)
            f[i] = j < 0 ? zero : TwoOverPi[j];
        for (i = 0; i <= jk; i++)
        {
            for (j = 0, fw = 0.0; j <= jx; j++)
                fw += x[j] * f[jx + i - j];
            q[i] = fw;
        }
        jz = jk;
    recompute:
        for (i = 0, j = jz, z = q[jz]; j > 0; i++, j--)
        {
            fw = (int)(twon24 * z);
            iq[i] = (int)(z - two24 * fw);
            z = q[j - 1] + fw;
        }
        z = Math.ScaleB(z, q0);
        z -= 8.0 * Math.Floor(z * 0.125);
        n = (int)z;
        z -= n;
        ih = 0;
        if (q0 > 0)
        {
            i = iq[jz - 1] >> (24 - q0);
            n += i;
            iq[jz - 1] -= i << (24 - q0);
            ih = iq[jz - 1] >> (23 - q0);
        }
        else if (q0 == 0)
            ih = iq[jz - 1] >> 23;
        else if (z >= 0.5)
            ih = 2;
        if (ih > 0)
        {
            n += 1;
            carry = 0;
            for (i = 0; i < jz; i++)
            {
                j = iq[i];
                if (carry == 0)
                {
                    if (j != 0)
                    {
                        carry = 1;
                        iq[i] = 0x1000000 - j;
                    }
                }
                else
                    iq[i] = 0xFFFFFF - j;
            }
            if (q0 > 0)
            {
                switch (q0)
                {
                    case 1:
                        iq[jz - 1] &= 0x7FFFFF;
                        break;
                    case 2:
                        iq[jz - 1] &= 0x3FFFFF;
                        break;
                }
            }
            if (ih == 2)
            {
                z = one - z;
                if (carry != 0)
                    z -= Math.ScaleB(one, q0);
            }
        }
        if (z == zero)
        {
            j = 0;
            for (i = jz - 1; i >= jk; i--)
                j |= iq[i];
            if (j == 0)
            {
                for (k = 1; jk >= k && iq[jk - k] == 0; k++)
                {
                }
                for (i = jz + 1; i <= jz + k; i++)
                {
                    f[jx + i] = TwoOverPi[jv + i];
                    for (j = 0, fw = 0.0; j <= jx; j++)
                        fw += x[j] * f[jx + i - j];
                    q[i] = fw;
                }
                jz += k;
                goto recompute;
            }
        }
        if (z == 0.0)
        {
            jz -= 1;
            q0 -= 24;
            while (iq[jz] == 0)
            {
                jz--;
                q0 -= 24;
            }
        }
        else
        {
            z = Math.ScaleB(z, -q0);
            if (z >= two24)
            {
                fw = (int)(twon24 * z);
                iq[jz] = (int)(z - two24 * fw);
                jz += 1;
                q0 += 24;
                iq[jz] = (int)fw;
            }
            else
                iq[jz] = (int)z;
        }
        fw = Math.ScaleB(one, q0);
        for (i = jz; i >= 0; i--)
        {
            q[i] = fw * iq[i];
            fw *= twon24;
        }
        for (i = jz; i >= 0; i--)
        {
            for (fw = 0.0, k = 0; k <= jp && k <= jz - i; k++)
                fw += PIo2[k] * q[i + k];
            fq[jz - i] = fw;
        }
        fw = 0.0;
        for (i = jz; i >= 0; i--)
            fw += fq[i];
        y[0] = ih == 0 ? fw : -fw;
        fw = fq[0] - fw;
        for (i = 1; i <= jz; i++)
            fw += fq[i];
        y[1] = ih == 0 ? fw : -fw;
        return n & 7;
    }

    private static double KernelCos(double x, double y)
    {
        const double one = 1.0, C1 = 4.16666666666666019037e-02, C2 = -1.38888888888741095749e-03,
            C3 = 2.48015872894767294178e-05, C4 = -2.75573143513906633035e-07, C5 = 2.08757232129817482790e-09,
            C6 = -1.13596475577881948265e-11;
        int ix = Hi(x) & 0x7FFFFFFF;
        if (ix < 0x3E400000)
        {
            if ((int)x == 0)
                return one;
        }
        double z = x * x;
        double r = z * (C1 + z * (C2 + z * (C3 + z * (C4 + z * (C5 + z * C6)))));
        if (ix < 0x3FD33333)
            return one - (0.5 * z - (z * r - x * y));
        double qx = ix > 0x3FE90000 ? 0.28125 : Words(ix - 0x00200000, 0);
        double iz = 0.5 * z - qx;
        double a = one - qx;
        return a - (iz - (z * r - x * y));
    }

    private static double KernelSin(double x, double y, int iy)
    {
        const double half = 5.00000000000000000000e-01, S1 = -1.66666666666666324348e-01, S2 = 8.33333333332248946124e-03,
            S3 = -1.98412698298579493134e-04, S4 = 2.75573137070700676789e-06, S5 = -2.50507602534068634195e-08,
            S6 = 1.58969099521155010221e-10;
        int ix = Hi(x) & 0x7FFFFFFF;
        if (ix < 0x3E400000)
        {
            if ((int)x == 0)
                return x;
        }
        double z = x * x, v = z * x;
        double r = S2 + z * (S3 + z * (S4 + z * (S5 + z * S6)));
        if (iy == 0)
            return x + v * (S1 + z * r);
        return x - ((z * (half * y - v * r) - y) - v * S1);
    }

    public static double sin(double x)
    {
        int ix = Hi(x) & 0x7FFFFFFF;
        if (ix <= 0x3FE921FB)
            return KernelSin(x, 0.0, 0);
        if (ix >= 0x7FF00000)
            return x - x;
        int n = RemPio2(x, out double y0, out double y1);
        return (n & 3) switch
        {
            0 => KernelSin(y0, y1, 1),
            1 => KernelCos(y0, y1),
            2 => -KernelSin(y0, y1, 1),
            _ => -KernelCos(y0, y1),
        };
    }

    public static double cos(double x)
    {
        int ix = Hi(x) & 0x7FFFFFFF;
        if (ix <= 0x3FE921FB)
            return KernelCos(x, 0.0);
        if (ix >= 0x7FF00000)
            return x - x;
        int n = RemPio2(x, out double y0, out double y1);
        return (n & 3) switch
        {
            0 => KernelCos(y0, y1),
            1 => -KernelSin(y0, y1, 1),
            2 => -KernelCos(y0, y1),
            _ => KernelSin(y0, y1, 1),
        };
    }

    public static double asin(double x)
    {
        const double one = 1.0, huge = 1.000e+300,
            pio2_hi = 1.57079632679489655800e+00, pio2_lo = 6.12323399573676603587e-17, pio4_hi = 7.85398163397448278999e-01,
            pS0 = 1.66666666666666657415e-01, pS1 = -3.25565818622400915405e-01, pS2 = 2.01212532134862925881e-01,
            pS3 = -4.00555345006794114027e-02, pS4 = 7.91534994289814532176e-04, pS5 = 3.47933107596021167570e-05,
            qS1 = -2.40339491173441421878e+00, qS2 = 2.02094576023350569471e+00, qS3 = -6.88283971605453293030e-01,
            qS4 = 7.70381505559019352791e-02;
        double t = 0, w, p, q, c, r, s;
        int hx = Hi(x), ix = hx & 0x7FFFFFFF;
        if (ix >= 0x3FF00000)
        {
            uint lx = Lo(x);
            if (((ix - 0x3FF00000) | (int)lx) == 0)
                return x * pio2_hi + x * pio2_lo;
            return double.NaN;
        }
        if (ix < 0x3FE00000)
        {
            if (ix < 0x3E400000)
            {
                if (huge + x > one)
                    return x;
            }
            else
                t = x * x;
            p = t * (pS0 + t * (pS1 + t * (pS2 + t * (pS3 + t * (pS4 + t * pS5)))));
            q = one + t * (qS1 + t * (qS2 + t * (qS3 + t * qS4)));
            w = p / q;
            return x + x * w;
        }
        w = one - Math.Abs(x);
        t = w * 0.5;
        p = t * (pS0 + t * (pS1 + t * (pS2 + t * (pS3 + t * (pS4 + t * pS5)))));
        q = one + t * (qS1 + t * (qS2 + t * (qS3 + t * qS4)));
        s = Math.Sqrt(t);
        if (ix >= 0x3FEF3333)
        {
            w = p / q;
            t = pio2_hi - (2.0 * (s + s * w) - pio2_lo);
        }
        else
        {
            w = SetLo(s, 0);
            c = (t - w * w) / (s + w);
            r = p / q;
            p = 2.0 * s * r - (pio2_lo - 2.0 * c);
            q = pio4_hi - 2.0 * w;
            t = pio4_hi - (p - q);
        }
        return hx > 0 ? t : -t;
    }

    // ── exp / pow ────────────────────────────────────────────────────────────────────────────

    public static double exp(double x)
    {
        const double one = 1.0,
            o_threshold = 7.09782712893383973096e+02, u_threshold = -7.45133219101941108420e+02,
            invln2 = 1.44269504088896338700e+00,
            P1 = 1.66666666666666019037e-01, P2 = -2.77777777770155933842e-03, P3 = 6.61375632143793436117e-05,
            P4 = -1.65339022054652515390e-06, P5 = 4.13813679705723846039e-08, E = 2.718281828459045,
            huge = 1.0e+300, twom1000 = 9.33263618503218878990e-302, two1023 = 8.988465674311579539e307;
        double y, hi = 0.0, lo = 0.0, c, t, twopk;
        int k = 0;
        uint hx = (uint)Hi(x);
        int xsb = (int)((hx >> 31) & 1);
        hx &= 0x7FFFFFFF;
        if (hx >= 0x40862E42)
        {
            if (hx >= 0x7FF00000)
            {
                uint lx = Lo(x);
                if (((hx & 0xFFFFF) | lx) != 0)
                    return x + x;
                return xsb == 0 ? x : 0.0;
            }
            if (x > o_threshold)
                return huge * huge;
            if (x < u_threshold)
                return twom1000 * twom1000;
        }
        if (hx > 0x3FD62E42)
        {
            if (hx < 0x3FF0A2B2)
            {
                if (x == 1.0)
                    return E;
                hi = x - (xsb == 0 ? 6.93147180369123816490e-01 : -6.93147180369123816490e-01);
                lo = xsb == 0 ? 1.90821492927058770002e-10 : -1.90821492927058770002e-10;
                k = 1 - xsb - xsb;
            }
            else
            {
                k = (int)(invln2 * x + (xsb == 0 ? 0.5 : -0.5));
                t = k;
                hi = x - t * 6.93147180369123816490e-01;
                lo = t * 1.90821492927058770002e-10;
            }
            x = hi - lo;
        }
        else if (hx < 0x3E300000)
        {
            if (huge + x > one)
                return one + x;
        }
        else
            k = 0;

        t = x * x;
        if (k >= -1021)
            twopk = Words(0x3FF00000 + (int)((uint)k << 20), 0);
        else
            twopk = Words(0x3FF00000 + (int)((uint)(k + 1000) << 20), 0);
        c = x - t * (P1 + t * (P2 + t * (P3 + t * (P4 + t * P5))));
        if (k == 0)
            return one - ((x * c) / (c - 2.0) - x);
        y = one - ((lo - (x * c) / (2.0 - c)) - hi);
        if (k >= -1021)
        {
            if (k == 1024)
                return y * 2.0 * two1023;
            return y * twopk;
        }
        return y * twopk * twom1000;
    }

    private static double Scalbn(double x, int n) => Math.ScaleB(x, n);

    private static readonly double[] bp = { 1.0, 1.5 }, dp_h = { 0.0, 5.84962487220764160156e-01 }, dp_l = { 0.0, 1.35003920212974897128e-08 };

    /// <summary>fdlibm's <c>__ieee754_pow</c> (V8's <c>ieee754::legacy::pow</c>, Blink's <c>fdlibm::pow</c>).</summary>
    public static double pow(double x, double y)
    {
        const double zero = 0.0, one = 1.0, two = 2.0, two53 = 9007199254740992.0, huge = 1.0e300, tiny = 1.0e-300,
            L1 = 5.99999999999994648725e-01, L2 = 4.28571428578550184252e-01, L3 = 3.33333329818377432918e-01,
            L4 = 2.72728123808534006489e-01, L5 = 2.30660745775561754067e-01, L6 = 2.06975017800338417784e-01,
            P1 = 1.66666666666666019037e-01, P2 = -2.77777777770155933842e-03, P3 = 6.61375632143793436117e-05,
            P4 = -1.65339022054652515390e-06, P5 = 4.13813679705723846039e-08,
            lg2 = 6.93147180559945286227e-01, lg2_h = 6.93147182464599609375e-01, lg2_l = -1.90465429995776804525e-09,
            ovt = 8.0085662595372944372e-0017, cp = 9.61796693925975554329e-01, cp_h = 9.61796700954437255859e-01,
            cp_l = -7.02846165095275826516e-09, ivln2 = 1.44269504088896338700e+00, ivln2_h = 1.44269502162933349609e+00,
            ivln2_l = 1.92596299112661746887e-08;
        double z, ax, z_h, z_l, p_h, p_l, y1, t1, t2, r, s, t, u, v, w;
        int i, j, k, yisint, n;
        int hx = Hi(x), hy = Hi(y);
        uint lx = Lo(x), ly = Lo(y);
        int ix = hx & 0x7fffffff, iy = hy & 0x7fffffff;

        if ((iy | (int)ly) == 0)
            return one;
        if (ix > 0x7ff00000 || (ix == 0x7ff00000 && lx != 0) || iy > 0x7ff00000 || (iy == 0x7ff00000 && ly != 0))
            return x + y;

        yisint = 0;
        if (hx < 0)
        {
            if (iy >= 0x43400000)
                yisint = 2;
            else if (iy >= 0x3ff00000)
            {
                k = (iy >> 20) - 0x3ff;
                if (k > 20)
                {
                    j = (int)(ly >> (52 - k));
                    if ((j << (52 - k)) == (int)ly)
                        yisint = 2 - (j & 1);
                }
                else if (ly == 0)
                {
                    j = iy >> (20 - k);
                    if ((j << (20 - k)) == iy)
                        yisint = 2 - (j & 1);
                }
            }
        }

        if (ly == 0)
        {
            if (iy == 0x7ff00000)
            {
                if (((ix - 0x3ff00000) | (int)lx) == 0)
                    return y - y;
                if (ix >= 0x3ff00000)
                    return hy >= 0 ? y : zero;
                return hy < 0 ? -y : zero;
            }
            if (iy == 0x3ff00000)
                return hy < 0 ? one / x : x;
            if (hy == 0x40000000)
                return x * x;
            if (hy == 0x3fe00000 && hx >= 0)
                return Math.Sqrt(x);
        }

        ax = Math.Abs(x);
        if (lx == 0)
        {
            if (ix == 0x7ff00000 || ix == 0 || ix == 0x3ff00000)
            {
                z = ax;
                if (hy < 0)
                    z = one / z;
                if (hx < 0)
                {
                    if (((ix - 0x3ff00000) | yisint) == 0)
                        z = double.NaN;
                    else if (yisint == 1)
                        z = -z;
                }
                return z;
            }
        }

        n = (hx >> 31) + 1;
        if ((n | yisint) == 0)
            return double.NaN;

        s = one;
        if ((n | (yisint - 1)) == 0)
            s = -one;

        if (iy > 0x41e00000)
        {
            if (iy > 0x43f00000)
            {
                if (ix <= 0x3fefffff)
                    return hy < 0 ? huge * huge : tiny * tiny;
                if (ix >= 0x3ff00000)
                    return hy > 0 ? huge * huge : tiny * tiny;
            }
            if (ix < 0x3fefffff)
                return hy < 0 ? s * huge * huge : s * tiny * tiny;
            if (ix > 0x3ff00000)
                return hy > 0 ? s * huge * huge : s * tiny * tiny;
            t = ax - one;
            w = (t * t) * (0.5 - t * (0.3333333333333333333333 - t * 0.25));
            u = ivln2_h * t;
            v = t * ivln2_l - w * ivln2;
            t1 = u + v;
            t1 = SetLo(t1, 0);
            t2 = v - (t1 - u);
        }
        else
        {
            double ss, s2, s_h, s_l, t_h, t_l;
            n = 0;
            if (ix < 0x00100000)
            {
                ax *= two53;
                n -= 53;
                ix = Hi(ax);
            }
            n += (ix >> 20) - 0x3ff;
            j = ix & 0x000fffff;
            ix = j | 0x3ff00000;
            if (j <= 0x3988E)
                k = 0;
            else if (j < 0xBB67A)
                k = 1;
            else
            {
                k = 0;
                n += 1;
                ix -= 0x00100000;
            }
            ax = SetHi(ax, ix);

            u = ax - bp[k];
            v = one / (ax + bp[k]);
            ss = u * v;
            s_h = SetLo(ss, 0);
            t_h = SetHi(zero, ((ix >> 1) | 0x20000000) + 0x00080000 + (k << 18));
            t_l = ax - (t_h - bp[k]);
            s_l = v * ((u - s_h * t_h) - s_h * t_l);
            s2 = ss * ss;
            r = s2 * s2 * (L1 + s2 * (L2 + s2 * (L3 + s2 * (L4 + s2 * (L5 + s2 * L6)))));
            r += s_l * (s_h + ss);
            s2 = s_h * s_h;
            t_h = 3.0 + s2 + r;
            t_h = SetLo(t_h, 0);
            t_l = r - ((t_h - 3.0) - s2);
            u = s_h * t_h;
            v = s_l * t_h + t_l * ss;
            p_h = u + v;
            p_h = SetLo(p_h, 0);
            p_l = v - (p_h - u);
            z_h = cp_h * p_h;
            z_l = cp_l * p_h + p_l * cp + dp_l[k];
            t = n;
            t1 = ((z_h + z_l) + dp_h[k]) + t;
            t1 = SetLo(t1, 0);
            t2 = z_l - (((t1 - t) - dp_h[k]) - z_h);
        }

        y1 = SetLo(y, 0);
        p_l = (y - y1) * t1 + y * t2;
        p_h = y1 * t1;
        z = p_l + p_h;
        j = Hi(z);
        i = (int)Lo(z);
        if (j >= 0x40900000)
        {
            if (((j - 0x40900000) | i) != 0)
                return s * huge * huge;
            if (p_l + ovt > z - p_h)
                return s * huge * huge;
        }
        else if ((j & 0x7fffffff) >= 0x4090cc00)
        {
            if (((j - unchecked((int)0xc090cc00)) | i) != 0)
                return s * tiny * tiny;
            if (p_l <= z - p_h)
                return s * tiny * tiny;
        }
        i = j & 0x7fffffff;
        k = (i >> 20) - 0x3ff;
        n = 0;
        if (i > 0x3fe00000)
        {
            n = j + (0x00100000 >> (k + 1));
            k = ((n & 0x7fffffff) >> 20) - 0x3ff;
            t = SetHi(zero, n & ~(0x000fffff >> k));
            n = ((n & 0x000fffff) | 0x00100000) >> (20 - k);
            if (j < 0)
                n = -n;
            p_h -= t;
        }
        t = p_l + p_h;
        t = SetLo(t, 0);
        u = t * lg2_h;
        v = (p_l - (t - p_h)) * lg2 + t * lg2_l;
        z = u + v;
        w = v - (z - u);
        t = z * z;
        t1 = z - t * (P1 + t * (P2 + t * (P3 + t * (P4 + t * P5))));
        r = (z * t1) / ((t1 - two) - (w + z * w));
        z = one - (r - z);
        j = Hi(z);
        j += (int)((uint)n << 20);
        if ((j >> 20) <= 0)
            z = Scalbn(z, n);
        else
            z = SetHi(z, Hi(z) + (int)((uint)n << 20));
        return s * z;
    }

    // ── float wrappers (ieee754.cc: defined through the double functions) ─────────────────────

    public static float powf(float x, float y) => (float)pow(x, y);
    public static float expf(float x) => (float)exp(x);
    public static float asinf(double x) => (float)asin(x);
    public static float sinf(double x) => (float)sin(x);

    // ── tan ──────────────────────────────────────────────────────────────────────────────────

    private static readonly double[] TanT =
    {
        3.33333333333334091986e-01, 1.33333333333201242699e-01, 5.39682539762260521377e-02, 2.18694882948595424599e-02,
        8.86323982359930005737e-03, 3.59207910759131235356e-03, 1.45620945432529025516e-03, 5.88041240820264096874e-04,
        2.46463134818469906812e-04, 7.81794442939557092300e-05, 7.14072491382608190305e-05, -1.85586374855275456654e-05,
        2.59073051863633712884e-05,
    };

    private static double KernelTan(double x, double y, int iy)
    {
        const double one = 1.0, pio4 = 7.85398163397448278999e-01, pio4lo = 3.06161699786838301793e-17;
        var T = TanT;
        double z, r, v, w, s;
        int hx = Hi(x), ix = hx & 0x7FFFFFFF;
        if (ix < 0x3E300000)
        {
            if ((int)x == 0)
            {
                uint low = Lo(x);
                if (((ix | (int)low) | (iy + 1)) == 0)
                    return one / Math.Abs(x);
                if (iy == 1)
                    return x;
                double a0, t0;
                z = w = x + y;
                z = SetLo(z, 0);
                v = y - (z - x);
                t0 = a0 = -one / w;
                t0 = SetLo(t0, 0);
                s = one + t0 * z;
                return t0 + a0 * (s + t0 * v);
            }
        }
        if (ix >= 0x3FE59428)
        {
            if (hx < 0)
            {
                x = -x;
                y = -y;
            }
            z = pio4 - x;
            w = pio4lo - y;
            x = z + w;
            y = 0.0;
        }
        z = x * x;
        w = z * z;
        r = T[1] + w * (T[3] + w * (T[5] + w * (T[7] + w * (T[9] + w * T[11]))));
        v = z * (T[2] + w * (T[4] + w * (T[6] + w * (T[8] + w * (T[10] + w * T[12])))));
        s = z * x;
        r = y + z * (s * (r + v) + y);
        r += T[0] * s;
        w = x + r;
        if (ix >= 0x3FE59428)
        {
            v = iy;
            return (1 - ((hx >> 30) & 2)) * (v - 2.0 * (x - (w * w / (w + v) - r)));
        }
        if (iy == 1)
            return w;
        double a, t;
        z = SetLo(w, 0);
        v = r - (z - x);
        t = a = -1.0 / w;
        t = SetLo(t, 0);
        s = 1.0 + t * z;
        return t + a * (s + t * v);
    }

    public static double tan(double x)
    {
        int ix = Hi(x) & 0x7FFFFFFF;
        if (ix <= 0x3FE921FB)
            return KernelTan(x, 0.0, 1);
        if (ix >= 0x7FF00000)
            return x - x;
        int n = RemPio2(x, out double y0, out double y1);
        return KernelTan(y0, y1, 1 - ((n & 1) << 1));
    }

    // ── inverse trig ─────────────────────────────────────────────────────────────────────────

    public static double acos(double x)
    {
        const double one = 1.00000000000000000000e+00, pi = 3.14159265358979311600e+00,
            pio2_hi = 1.57079632679489655800e+00, pio2_lo = 6.12323399573676603587e-17,
            pS0 = 1.66666666666666657415e-01, pS1 = -3.25565818622400915405e-01, pS2 = 2.01212532134862925881e-01,
            pS3 = -4.00555345006794114027e-02, pS4 = 7.91534994289814532176e-04, pS5 = 3.47933107596021167570e-05,
            qS1 = -2.40339491173441421878e+00, qS2 = 2.02094576023350569471e+00, qS3 = -6.88283971605453293030e-01,
            qS4 = 7.70381505559019352791e-02;
        double z, p, q, r, w, s, c, df;
        int hx = Hi(x), ix = hx & 0x7FFFFFFF;
        if (ix >= 0x3FF00000)
        {
            uint lx = Lo(x);
            if (((ix - 0x3FF00000) | (int)lx) == 0)
                return hx > 0 ? 0.0 : pi + 2.0 * pio2_lo;
            return double.NaN;
        }
        if (ix < 0x3FE00000)
        {
            if (ix <= 0x3C600000)
                return pio2_hi + pio2_lo;
            z = x * x;
            p = z * (pS0 + z * (pS1 + z * (pS2 + z * (pS3 + z * (pS4 + z * pS5)))));
            q = one + z * (qS1 + z * (qS2 + z * (qS3 + z * qS4)));
            r = p / q;
            return pio2_hi - (x - (pio2_lo - x * r));
        }
        if (hx < 0)
        {
            z = (one + x) * 0.5;
            p = z * (pS0 + z * (pS1 + z * (pS2 + z * (pS3 + z * (pS4 + z * pS5)))));
            q = one + z * (qS1 + z * (qS2 + z * (qS3 + z * qS4)));
            s = Math.Sqrt(z);
            r = p / q;
            w = r * s - pio2_lo;
            return pi - 2.0 * (s + w);
        }
        z = (one - x) * 0.5;
        s = Math.Sqrt(z);
        df = SetLo(s, 0);
        c = (z - df * df) / (s + df);
        p = z * (pS0 + z * (pS1 + z * (pS2 + z * (pS3 + z * (pS4 + z * pS5)))));
        q = one + z * (qS1 + z * (qS2 + z * (qS3 + z * qS4)));
        r = p / q;
        w = r * s + c;
        return 2.0 * (df + w);
    }

    private static readonly double[] AtanHi = { 4.63647609000806093515e-01, 7.85398163397448278999e-01, 9.82793723247329054082e-01, 1.57079632679489655800e+00 };
    private static readonly double[] AtanLo = { 2.26987774529616870924e-17, 3.06161699786838301793e-17, 1.39033110312309984516e-17, 6.12323399573676603587e-17 };
    private static readonly double[] AT =
    {
        3.33333333333329318027e-01, -1.99999999998764832476e-01, 1.42857142725034663711e-01, -1.11111104054623557880e-01,
        9.09088713343650656196e-02, -7.69187620504482999495e-02, 6.66107313738753120669e-02, -5.83357013379057348645e-02,
        4.97687799461593236017e-02, -3.65315727442169155270e-02, 1.62858201153657823623e-02,
    };

    public static double atan(double x)
    {
        const double one = 1.0, huge = 1.0e300;
        var aT = AT;
        double w, s1, s2, z;
        int id;
        int hx = Hi(x), ix = hx & 0x7FFFFFFF;
        if (ix >= 0x44100000)
        {
            uint low = Lo(x);
            if (ix > 0x7FF00000 || (ix == 0x7FF00000 && low != 0))
                return x + x;
            return hx > 0 ? AtanHi[3] + AtanLo[3] : -AtanHi[3] - AtanLo[3];
        }
        if (ix < 0x3FDC0000)
        {
            if (ix < 0x3E400000)
            {
                if (huge + x > one)
                    return x;
            }
            id = -1;
        }
        else
        {
            x = Math.Abs(x);
            if (ix < 0x3FF30000)
            {
                if (ix < 0x3FE60000)
                {
                    id = 0;
                    x = (2.0 * x - one) / (2.0 + x);
                }
                else
                {
                    id = 1;
                    x = (x - one) / (x + one);
                }
            }
            else
            {
                if (ix < 0x40038000)
                {
                    id = 2;
                    x = (x - 1.5) / (one + 1.5 * x);
                }
                else
                {
                    id = 3;
                    x = -1.0 / x;
                }
            }
        }
        z = x * x;
        w = z * z;
        s1 = z * (aT[0] + w * (aT[2] + w * (aT[4] + w * (aT[6] + w * (aT[8] + w * aT[10])))));
        s2 = w * (aT[1] + w * (aT[3] + w * (aT[5] + w * (aT[7] + w * aT[9]))));
        if (id < 0)
            return x - x * (s1 + s2);
        z = AtanHi[id] - ((x * (s1 + s2) - AtanLo[id]) - x);
        return hx < 0 ? -z : z;
    }

    public static double atan2(double y, double x)
    {
        const double tiny = 1.0e-300, zero = 0.0, pi_o_4 = 7.8539816339744827900E-01, pi_o_2 = 1.5707963267948965580E+00,
            pi = 3.1415926535897931160E+00, pi_lo = 1.2246467991473531772E-16;
        double z;
        int k, m;
        int hx = Hi(x), ix = hx & 0x7FFFFFFF;
        uint lx = Lo(x);
        int hy = Hi(y), iy = hy & 0x7FFFFFFF;
        uint ly = Lo(y);
        if (double.IsNaN(x) || double.IsNaN(y))
            return x + y;
        if (((hx - 0x3FF00000) | (int)lx) == 0)
            return atan(y);
        m = ((hy >> 31) & 1) | ((hx >> 30) & 2);
        if ((iy | (int)ly) == 0)
        {
            switch (m)
            {
                case 0:
                case 1:
                    return y;
                case 2:
                    return pi + tiny;
                default:
                    return -pi - tiny;
            }
        }
        if ((ix | (int)lx) == 0)
            return hy < 0 ? -pi_o_2 - tiny : pi_o_2 + tiny;
        if (ix == 0x7FF00000)
        {
            if (iy == 0x7FF00000)
            {
                switch (m)
                {
                    case 0:
                        return pi_o_4 + tiny;
                    case 1:
                        return -pi_o_4 - tiny;
                    case 2:
                        return 3.0 * pi_o_4 + tiny;
                    default:
                        return -3.0 * pi_o_4 - tiny;
                }
            }
            switch (m)
            {
                case 0:
                    return zero;
                case 1:
                    return -zero;
                case 2:
                    return pi + tiny;
                default:
                    return -pi - tiny;
            }
        }
        if (iy == 0x7FF00000)
            return hy < 0 ? -pi_o_2 - tiny : pi_o_2 + tiny;
        k = (iy - ix) >> 20;
        if (k > 60)
        {
            z = pi_o_2 + 0.5 * pi_lo;
            m &= 1;
        }
        else if (hx < 0 && k < -60)
            z = 0.0;
        else
            z = atan(Math.Abs(y / x));
        switch (m)
        {
            case 0:
                return z;
            case 1:
                return -z;
            case 2:
                return pi - (z - pi_lo);
            default:
                return (z - pi_lo) - pi;
        }
    }

    // ── hyperbolic ───────────────────────────────────────────────────────────────────────────

    public static double sinh(double x)
    {
        const double KSINH_OVERFLOW = 710.4758600739439, TWO_M28 = 3.725290298461914e-9, LOG_MAXD = 709.7822265625, shuge = 1.0e307;
        double h = x < 0 ? -0.5 : 0.5;
        double ax = Math.Abs(x);
        if (ax < 22)
        {
            if (ax < TWO_M28)
                return x;
            double t = expm1(ax);
            if (ax < 1)
                return h * (2 * t - t * t / (t + 1));
            return h * (t + t / (t + 1));
        }
        if (ax < LOG_MAXD)
            return h * exp(ax);
        if (ax <= KSINH_OVERFLOW)
        {
            double w = exp(0.5 * ax);
            double t = h * w;
            return t * w;
        }
        return x * shuge;
    }

    public static double cosh(double x)
    {
        const double KCOSH_OVERFLOW = 710.4758600739439, one = 1.0, half = 0.5, huge = 1.0e+300;
        int ix = Hi(x) & 0x7FFFFFFF;
        if (ix < 0x3FD62E43)
        {
            double t = expm1(Math.Abs(x));
            double w = one + t;
            if (ix < 0x3C800000)
                return w;
            return one + (t * t) / (w + w);
        }
        if (ix < 0x40360000)
        {
            double t = exp(Math.Abs(x));
            return half * t + half / t;
        }
        if (ix < 0x40862E42)
            return half * exp(Math.Abs(x));
        if (Math.Abs(x) <= KCOSH_OVERFLOW)
        {
            double w = exp(half * Math.Abs(x));
            double t = half * w;
            return t * w;
        }
        if (ix >= 0x7FF00000)
            return x * x;
        return huge * huge;
    }

    public static double tanh(double x)
    {
        const double tiny = 1.0e-300, one = 1.0, two = 2.0, huge = 1.0e300;
        double t, z;
        int jx = Hi(x), ix = jx & 0x7FFFFFFF;
        if (ix >= 0x7FF00000)
            return jx >= 0 ? one / x + one : one / x - one;
        if (ix < 0x40360000)
        {
            if (ix < 0x3E300000)
            {
                if (huge + x > one)
                    return x;
            }
            if (ix >= 0x3FF00000)
            {
                t = expm1(two * Math.Abs(x));
                z = one - two / (t + two);
            }
            else
            {
                t = expm1(-two * Math.Abs(x));
                z = -t / (t + two);
            }
        }
        else
            z = one - tiny;
        return jx >= 0 ? z : -z;
    }

    public static double asinh(double x)
    {
        const double one = 1.0, ln2 = 6.93147180559945286227e-01, huge = 1.0e+300;
        double t, w;
        int hx = Hi(x), ix = hx & 0x7FFFFFFF;
        if (ix >= 0x7FF00000)
            return x + x;
        if (ix < 0x3E300000)
        {
            if (huge + x > one)
                return x;
        }
        if (ix > 0x41B00000)
            w = log(Math.Abs(x)) + ln2;
        else if (ix > 0x40000000)
        {
            t = Math.Abs(x);
            w = log(2.0 * t + one / (Math.Sqrt(x * x + one) + t));
        }
        else
        {
            t = x * x;
            w = log1p(Math.Abs(x) + t / (one + Math.Sqrt(one + t)));
        }
        return hx > 0 ? w : -w;
    }

    public static double acosh(double x)
    {
        const double one = 1.0, ln2 = 6.93147180559945286227e-01;
        double t;
        int hx = Hi(x);
        uint lx = Lo(x);
        if (hx < 0x3FF00000)
            return double.NaN;
        if (hx >= 0x41B00000)
        {
            if (hx >= 0x7FF00000)
                return x + x;
            return log(x) + ln2;
        }
        if (((hx - 0x3FF00000) | (int)lx) == 0)
            return 0.0;
        if (hx > 0x40000000)
        {
            t = x * x;
            return log(2.0 * x - one / (x + Math.Sqrt(t - one)));
        }
        t = x - one;
        return log1p(t + Math.Sqrt(2.0 * t + t * t));
    }

    public static double atanh(double x)
    {
        const double one = 1.0, huge = 1e300, zero = 0.0;
        double t;
        int hx = Hi(x), ix = hx & 0x7FFFFFFF;
        uint lx = Lo(x);
        if (ix > 0x3FF00000 || (ix == 0x3FF00000 && lx != 0))
            return double.NaN;
        if (ix == 0x3FF00000)
            return x > 0 ? double.PositiveInfinity : double.NegativeInfinity;
        if (ix < 0x3E300000 && (huge + x) > zero)
            return x;
        x = SetHi(x, ix);
        if (ix < 0x3FE00000)
        {
            t = x + x;
            t = 0.5 * log1p(t + t * x / (one - x));
        }
        else
            t = 0.5 * log1p((x + x) / (one - x));
        return hx >= 0 ? t : -t;
    }

    // ── logarithms ───────────────────────────────────────────────────────────────────────────

    private const double Lg1 = 6.666666666666735130e-01, Lg2 = 3.999999999940941908e-01, Lg3 = 2.857142874366239149e-01,
        Lg4 = 2.222219843214978396e-01, Lg5 = 1.818357216161805012e-01, Lg6 = 1.531383769920937332e-01, Lg7 = 1.479819860511658591e-01;

    public static double log(double x)
    {
        const double ln2_hi = 6.93147180369123816490e-01, ln2_lo = 1.90821492927058770002e-10, two54 = 1.80143985094819840000e+16,
            zero = 0.0;
        double hfsq, f, s, z, R, w, t1, t2, dk;
        int k, i, j;
        int hx = Hi(x);
        uint lx = Lo(x);
        k = 0;
        if (hx < 0x00100000)
        {
            if (((hx & 0x7FFFFFFF) | (int)lx) == 0)
                return double.NegativeInfinity;
            if (hx < 0)
                return double.NaN;
            k -= 54;
            x *= two54;
            hx = Hi(x);
        }
        if (hx >= 0x7FF00000)
            return x + x;
        k += (hx >> 20) - 1023;
        hx &= 0x000FFFFF;
        i = (hx + 0x95F64) & 0x100000;
        x = SetHi(x, hx | (i ^ 0x3FF00000));
        k += i >> 20;
        f = x - 1.0;
        if ((0x000FFFFF & (2 + hx)) < 3)
        {
            if (f == zero)
            {
                if (k == 0)
                    return zero;
                dk = k;
                return dk * ln2_hi + dk * ln2_lo;
            }
            R = f * f * (0.5 - 0.33333333333333333 * f);
            if (k == 0)
                return f - R;
            dk = k;
            return dk * ln2_hi - ((R - dk * ln2_lo) - f);
        }
        s = f / (2.0 + f);
        dk = k;
        z = s * s;
        i = hx - 0x6147A;
        w = z * z;
        j = 0x6B851 - hx;
        t1 = w * (Lg2 + w * (Lg4 + w * Lg6));
        t2 = z * (Lg1 + w * (Lg3 + w * (Lg5 + w * Lg7)));
        i |= j;
        R = t2 + t1;
        if (i > 0)
        {
            hfsq = 0.5 * f * f;
            if (k == 0)
                return f - (hfsq - s * (hfsq + R));
            return dk * ln2_hi - ((hfsq - (s * (hfsq + R) + dk * ln2_lo)) - f);
        }
        if (k == 0)
            return f - s * (f - R);
        return dk * ln2_hi - ((s * (f - R) - dk * ln2_lo) - f);
    }

    public static double log1p(double x)
    {
        const double ln2_hi = 6.93147180369123816490e-01, ln2_lo = 1.90821492927058770002e-10, two54 = 1.80143985094819840000e+16,
            Lp1 = 6.666666666666735130e-01, Lp2 = 3.999999999940941908e-01, Lp3 = 2.857142874366239149e-01,
            Lp4 = 2.222219843214978396e-01, Lp5 = 1.818357216161805012e-01, Lp6 = 1.531383769920937332e-01,
            Lp7 = 1.479819860511658591e-01, zero = 0.0;
        double hfsq, f = 0, c = 0, s, z, R, u;
        int k, hu = 0, ax;
        int hx = Hi(x);
        ax = hx & 0x7FFFFFFF;
        k = 1;
        if (hx < 0x3FDA827A)
        {
            if (ax >= 0x3FF00000)
            {
                if (x == -1.0)
                    return double.NegativeInfinity;
                return double.NaN;
            }
            if (ax < 0x3E200000)
            {
                if (two54 + x > zero && ax < 0x3C900000)
                    return x;
                return x - x * x * 0.5;
            }
            if (hx > 0 || hx <= unchecked((int)0xBFD2BEC4))
            {
                k = 0;
                f = x;
                hu = 1;
            }
        }
        if (hx >= 0x7FF00000)
            return x + x;
        if (k != 0)
        {
            if (hx < 0x43400000)
            {
                u = 1.0 + x;
                hu = Hi(u);
                k = (hu >> 20) - 1023;
                c = k > 0 ? 1.0 - (u - x) : x - (u - 1.0);
                c /= u;
            }
            else
            {
                u = x;
                hu = Hi(u);
                k = (hu >> 20) - 1023;
                c = 0;
            }
            hu &= 0x000FFFFF;
            if (hu < 0x6A09E)
                u = SetHi(u, hu | 0x3FF00000);
            else
            {
                k += 1;
                u = SetHi(u, hu | 0x3FE00000);
                hu = (0x00100000 - hu) >> 2;
            }
            f = u - 1.0;
        }
        hfsq = 0.5 * f * f;
        if (hu == 0)
        {
            if (f == zero)
            {
                if (k == 0)
                    return zero;
                c += k * ln2_lo;
                return k * ln2_hi + c;
            }
            R = hfsq * (1.0 - 0.66666666666666666 * f);
            if (k == 0)
                return f - R;
            return k * ln2_hi - ((R - (k * ln2_lo + c)) - f);
        }
        s = f / (2.0 + f);
        z = s * s;
        R = z * (Lp1 + z * (Lp2 + z * (Lp3 + z * (Lp4 + z * (Lp5 + z * (Lp6 + z * Lp7))))));
        if (k == 0)
            return f - (hfsq - s * (hfsq + R));
        return k * ln2_hi - ((hfsq - (s * (hfsq + R) + (k * ln2_lo + c))) - f);
    }

    private static double KLog1p(double f)
    {
        double s = f / (2.0 + f);
        double z = s * s;
        double w = z * z;
        double t1 = w * (Lg2 + w * (Lg4 + w * Lg6));
        double t2 = z * (Lg1 + w * (Lg3 + w * (Lg5 + w * Lg7)));
        double R = t2 + t1;
        double hfsq = 0.5 * f * f;
        return s * (hfsq + R);
    }

    public static double log2(double x)
    {
        const double two54 = 1.80143985094819840000e+16, ivln2hi = 1.44269504072144627571e+00, ivln2lo = 1.67517131648865118353e-10;
        double f, hfsq, hi, lo, r, val_hi, val_lo, w, y;
        int i, k;
        int hx = Hi(x);
        uint lx = Lo(x);
        k = 0;
        if (hx < 0x00100000)
        {
            if (((hx & 0x7FFFFFFF) | (int)lx) == 0)
                return double.NegativeInfinity;
            if (hx < 0)
                return double.NaN;
            k -= 54;
            x *= two54;
            hx = Hi(x);
        }
        if (hx >= 0x7FF00000)
            return x + x;
        if (hx == 0x3FF00000 && lx == 0)
            return 0.0;
        k += (hx >> 20) - 1023;
        hx &= 0x000FFFFF;
        i = (hx + 0x95F64) & 0x100000;
        x = SetHi(x, hx | (i ^ 0x3FF00000));
        k += i >> 20;
        y = k;
        f = x - 1.0;
        hfsq = 0.5 * f * f;
        r = KLog1p(f);
        hi = f - hfsq;
        hi = SetLo(hi, 0);
        lo = (f - hi) - hfsq + r;
        val_hi = hi * ivln2hi;
        val_lo = (lo + hi) * ivln2lo + lo * ivln2hi;
        w = y + val_hi;
        val_lo += (y - w) + val_hi;
        val_hi = w;
        return val_lo + val_hi;
    }

    public static double log10(double x)
    {
        const double two54 = 1.80143985094819840000e+16, ivln10 = 4.34294481903251816668e-01,
            log10_2hi = 3.01029995663611771306e-01, log10_2lo = 3.69423907715893078616e-13;
        double y;
        int i, k;
        int hx = Hi(x);
        uint lx = Lo(x);
        k = 0;
        if (hx < 0x00100000)
        {
            if (((hx & 0x7FFFFFFF) | (int)lx) == 0)
                return double.NegativeInfinity;
            if (hx < 0)
                return double.NaN;
            k -= 54;
            x *= two54;
            hx = Hi(x);
            lx = Lo(x);
        }
        if (hx >= 0x7FF00000)
            return x + x;
        if (hx == 0x3FF00000 && lx == 0)
            return 0.0;
        k += (hx >> 20) - 1023;
        i = k < 0 ? 1 : 0;                       // (k & 0x80000000) >> 31, unsigned
        hx = (hx & 0x000FFFFF) | ((0x3FF - i) << 20);
        y = k + i;
        x = SetHi(x, hx);
        x = SetLo(x, lx);
        double z = y * log10_2lo + ivln10 * log(x);
        return z + y * log10_2hi;
    }

    // ── expm1 / cbrt ─────────────────────────────────────────────────────────────────────────

    public static double expm1(double x)
    {
        const double one = 1.0, tiny = 1.0e-300, o_threshold = 7.09782712893383973096e+02,
            ln2_hi = 6.93147180369123816490e-01, ln2_lo = 1.90821492927058770002e-10, invln2 = 1.44269504088896338700e+00,
            Q1 = -3.33333333333331316428e-02, Q2 = 1.58730158725481460165e-03, Q3 = -7.93650757867487942473e-05,
            Q4 = 4.00821782732936239552e-06, Q5 = -2.01099218183624371326e-07, huge = 1.0e+300;
        double y, hi, lo, c = 0, t, e, hxs, hfx, r1, twopk;
        int k;
        uint hx = (uint)Hi(x);
        uint xsb = hx & 0x80000000;
        hx &= 0x7FFFFFFF;
        if (hx >= 0x4043687A)
        {
            if (hx >= 0x40862E42)
            {
                if (hx >= 0x7FF00000)
                {
                    uint low = Lo(x);
                    if (((hx & 0xFFFFF) | low) != 0)
                        return x + x;
                    return xsb == 0 ? x : -1.0;
                }
                if (x > o_threshold)
                    return huge * huge;
            }
            if (xsb != 0)
            {
                if (x + tiny < 0.0)
                    return tiny - one;
            }
        }
        if (hx > 0x3FD62E42)
        {
            if (hx < 0x3FF0A2B2)
            {
                if (xsb == 0)
                {
                    hi = x - ln2_hi;
                    lo = ln2_lo;
                    k = 1;
                }
                else
                {
                    hi = x + ln2_hi;
                    lo = -ln2_lo;
                    k = -1;
                }
            }
            else
            {
                k = (int)(invln2 * x + (xsb == 0 ? 0.5 : -0.5));
                t = k;
                hi = x - t * ln2_hi;
                lo = t * ln2_lo;
            }
            x = hi - lo;
            c = (hi - x) - lo;
        }
        else if (hx < 0x3C900000)
        {
            t = huge + x;
            return x - (t - (huge + x));
        }
        else
            k = 0;
        hfx = 0.5 * x;
        hxs = x * hfx;
        r1 = one + hxs * (Q1 + hxs * (Q2 + hxs * (Q3 + hxs * (Q4 + hxs * Q5))));
        t = 3.0 - r1 * hfx;
        e = hxs * ((r1 - t) / (6.0 - x * t));
        if (k == 0)
            return x - (x * e - hxs);
        twopk = Words(0x3FF00000 + (int)((uint)k << 20), 0);
        e = (x * (e - c) - c);
        e -= hxs;
        if (k == -1)
            return 0.5 * (x - e) - 0.5;
        if (k == 1)
        {
            if (x < -0.25)
                return -2.0 * (e - (x + 0.5));
            return one + 2.0 * (x - e);
        }
        if (k <= -2 || k > 56)
        {
            y = one - (e - x);
            if (k == 1024)
                y = y * 2.0 * 8.98846567431158e+307;
            else
                y = y * twopk;
            return y - one;
        }
        t = one;
        if (k < 20)
        {
            t = SetHi(t, 0x3FF00000 - (0x200000 >> k));
            y = t - (e - x);
            y = y * twopk;
        }
        else
        {
            t = SetHi(t, (0x3FF - k) << 20);
            y = x - (e + t);
            y += one;
            y = y * twopk;
        }
        return y;
    }

    public static double cbrt(double x)
    {
        const uint B1 = 715094163, B2 = 696219795;
        const double P0 = 1.87595182427177009643, P1 = -1.88497979543377169875, P2 = 1.621429720105354466140,
            P3 = -0.758397934778766047437, P4 = 0.145996192886612446982;
        double r, s, t = 0.0, w;
        int hx = Hi(x);
        uint low = Lo(x);
        uint sign = (uint)hx & 0x80000000;
        hx = (int)((uint)hx ^ sign);
        if (hx >= 0x7FF00000)
            return x + x;
        if (hx < 0x00100000)
        {
            if ((hx | (int)low) == 0)
                return x;
            t = SetHi(t, 0x43500000);
            t *= x;
            uint high = (uint)Hi(t);
            t = Words((int)(sign | ((high & 0x7FFFFFFF) / 3 + B2)), 0);
        }
        else
            t = Words((int)(sign | ((uint)(hx / 3) + B1)), 0);
        r = (t * t) * (t / x);
        t = t * ((P0 + r * (P1 + r * P2)) + ((r * r) * r) * (P3 + r * P4));
        ulong bits = BitConverter.DoubleToUInt64Bits(t);
        bits = (bits + 0x80000000UL) & 0xFFFFFFFFC0000000UL;
        t = BitConverter.UInt64BitsToDouble(bits);
        s = t * t;
        r = x / s;
        w = t + t;
        r = (r - t) / (w + r);
        t = t + t * r;
        return t;
    }

    /// <summary>log10f as Blink's fdlibm defines it: the double function, rounded once.</summary>
    public static float log10f(float x) => (float)log10(x);
}
