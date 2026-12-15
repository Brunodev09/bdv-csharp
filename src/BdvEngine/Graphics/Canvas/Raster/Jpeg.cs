namespace BdvEngine.CanvasRaster;

/// <summary>
/// [perf-canvas] What Chrome shows for <c>canvas.toDataURL('image/jpeg', q)</c>: the canvas JPEG-encoded the way Blink does it
/// (Skia's SkJpegEncoder over libjpeg-turbo: alpha blended on black, quality ⌊q·100 + ½⌋, IJG tables scaled by
/// jpeg_quality_scaling with force_baseline, 4:2:0 chroma below quality 100 and 4:4:4 at 100, the integer colour converter, the
/// ISLOW forward DCT and libjpeg-turbo's reciprocal quantiser) and decoded the way Blink's JPEGImageDecoder does (ISLOW inverse
/// DCT, fancy (triangle) h2v2 upsampling, the integer YCbCr→RGB converter). The entropy coding in between is lossless, so the
/// round trip goes straight from quantised coefficients to the decoder — the pixels an &lt;img&gt; of that data URL shows.
/// </summary>
internal static class Jpeg
{
    private const int CONST_BITS = 13, PASS1_BITS = 2;
    private const int FIX_0_298631336 = 2446, FIX_0_390180644 = 3196, FIX_0_541196100 = 4433, FIX_0_765366865 = 6270,
        FIX_0_899976223 = 7373, FIX_1_175875602 = 9633, FIX_1_501321110 = 12299, FIX_1_847759065 = 15137, FIX_1_961570560 = 16069,
        FIX_2_053119869 = 16819, FIX_2_562915447 = 20995, FIX_3_072711026 = 25172;

    private static readonly int[] StdLuma =
    {
        16, 11, 10, 16, 24, 40, 51, 61, 12, 12, 14, 19, 26, 58, 60, 55, 14, 13, 16, 24, 40, 57, 69, 56, 14, 17, 22, 29, 51, 87, 80, 62,
        18, 22, 37, 56, 68, 109, 103, 77, 24, 35, 55, 64, 81, 104, 113, 92, 49, 64, 78, 87, 103, 121, 120, 101, 72, 92, 95, 98, 112, 100, 103, 99,
    };
    private static readonly int[] StdChroma =
    {
        17, 18, 24, 47, 99, 99, 99, 99, 18, 21, 26, 66, 99, 99, 99, 99, 24, 26, 56, 99, 99, 99, 99, 99, 47, 66, 99, 99, 99, 99, 99, 99,
        99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99,
    };

    /// <summary>Blink's ImageEncoder::ComputeJpegQuality: q in [0, 1] → ⌊q·100 + ½⌋, else 92.</summary>
    internal static int ChromeQuality(double q) => q >= 0 && q <= 1 ? (int)(q * 100 + 0.5) : 92;

    /// <summary>The decoded pixels (opaque RGBA) of a premultiplied RGBA image JPEG-encoded at <paramref name="quality"/> (1–100).</summary>
    internal static byte[] RoundTrip(byte[] premul, int w, int h, int quality)
    {
        quality = Math.Clamp(quality, 1, 100);
        int scale = quality < 50 ? 5000 / quality : 200 - quality * 2;
        var qy = new int[64];
        var qc = new int[64];
        for (int i = 0; i < 64; i++)
        {
            qy[i] = (int)Math.Clamp((StdLuma[i] * (long)scale + 50) / 100, 1, 255);
            qc[i] = (int)Math.Clamp((StdChroma[i] * (long)scale + 50) / 100, 1, 255);
        }
        bool sub = quality < 100;   // 4:2:0 (Skia / Blink), 4:4:4 at quality 100
        // ── colour conversion (jccolor.c rgb_ycc_convert, alpha blended on black = the premultiplied colour) ──
        int n = w * h;
        var Y = new byte[n];
        var Cb = new byte[n];
        var Cr = new byte[n];
        const int SB = 16;
        const long HALF = 1L << (SB - 1), CBCR = 128L << SB;
        static long Fix(double x) => (long)(x * (1L << 16) + 0.5);
        long fRY = Fix(0.29900), fGY = Fix(0.58700), fBY = Fix(0.11400), fRCb = -Fix(0.16874), fGCb = -Fix(0.33126), fB5 = Fix(0.5),
             fGCr = -Fix(0.41869), fBCr = -Fix(0.08131);
        for (int i = 0; i < n; i++)
        {
            int r = premul[i * 4], g = premul[i * 4 + 1], b = premul[i * 4 + 2];
            Y[i] = (byte)((fRY * r + fGY * g + fBY * b + HALF) >> SB);
            Cb[i] = (byte)((fRCb * r + fGCb * g + fB5 * b + CBCR + HALF - 1) >> SB);
            Cr[i] = (byte)((fB5 * r + fGCr * g + fBCr * b + CBCR + HALF - 1) >> SB);
        }
        // ── component planes padded the way libjpeg pads them (edge samples replicated) ──
        int mcu = sub ? 16 : 8;
        int pw = (w + mcu - 1) / mcu * mcu, ph = (h + mcu - 1) / mcu * mcu;
        var yPlane = Pad(Y, w, h, pw, ph);
        byte[] cbPlane, crPlane;
        int cw, ch, cdw, cdh;
        if (sub)
        {
            // jcprepct + jcsample h2v2_downsample: the input rows completed to the row group (2 rows) and the right edge expanded
            // to the blocks' width (edge samples replicated), averaged 2×2 with bias 1, 2, 1, 2… along a row; then the downsampled
            // rows replicated down to the MCU row
            int dw = (w + 1) / 2, dh = (h + 1) / 2;
            cw = pw / 2;
            ch = ph / 2;
            var cbF = Pad(Cb, w, h, cw * 2, dh * 2);
            var crF = Pad(Cr, w, h, cw * 2, dh * 2);
            var cbD = new byte[cw * dh];
            var crD = new byte[cw * dh];
            for (int y = 0; y < dh; y++)
            {
                int bias = 1;
                for (int x = 0; x < cw; x++)
                {
                    int a = (2 * y) * cw * 2 + 2 * x, c2 = a + cw * 2;
                    cbD[y * cw + x] = (byte)((cbF[a] + cbF[a + 1] + cbF[c2] + cbF[c2 + 1] + bias) >> 2);
                    crD[y * cw + x] = (byte)((crF[a] + crF[a + 1] + crF[c2] + crF[c2 + 1] + bias) >> 2);
                    bias ^= 3;
                }
            }
            cdw = dw;
            cdh = dh;
            cbPlane = Pad(cbD, cw, dh, cw, ch);
            crPlane = Pad(crD, cw, dh, cw, ch);
        }
        else
        {
            cdw = w;
            cdh = h;
            cw = pw;
            ch = ph;
            cbPlane = Pad(Cb, w, h, pw, ph);
            crPlane = Pad(Cr, w, h, pw, ph);
        }
        // ── per 8×8 block: forward DCT, quantise, dequantise, inverse DCT ──
        Coded(yPlane, pw, ph, qy);
        Coded(cbPlane, cw, ch, qc);
        Coded(crPlane, cw, ch, qc);
        // ── decode: upsample the chroma (fancy h2v2), YCbCr → RGB ──
        byte[] cbUp, crUp;
        if (sub)
        {
            cbUp = FancyH2V2(cbPlane, cw, cdw, cdh, w, h);
            crUp = FancyH2V2(crPlane, cw, cdw, cdh, w, h);
        }
        else
        {
            cbUp = Crop(cbPlane, cw, w, h);
            crUp = Crop(crPlane, cw, w, h);
        }
        var o = new byte[n * 4];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int i = y * w + x, yy = yPlane[y * pw + x], cb = cbUp[i] - 128, cr = crUp[i] - 128;
                int r = yy + (int)((Fix(1.40200) * cr + HALF) >> SB);
                int g = yy + (int)(((-Fix(0.34414)) * cb + HALF + (-Fix(0.71414)) * cr) >> SB);
                int b = yy + (int)((Fix(1.77200) * cb + HALF) >> SB);
                o[i * 4] = (byte)Math.Clamp(r, 0, 255);
                o[i * 4 + 1] = (byte)Math.Clamp(g, 0, 255);
                o[i * 4 + 2] = (byte)Math.Clamp(b, 0, 255);
                o[i * 4 + 3] = 255;
            }
        return o;
    }

    private static byte[] Pad(byte[] src, int w, int h, int pw, int ph)
    {
        var o = new byte[pw * ph];
        for (int y = 0; y < ph; y++)
        {
            int sy = Math.Min(y, h - 1);
            Array.Copy(src, sy * w, o, y * pw, w);
            byte last = src[sy * w + w - 1];
            for (int x = w; x < pw; x++)
                o[y * pw + x] = last;
        }
        return o;
    }

    private static byte[] Crop(byte[] src, int sw, int w, int h)
    {
        var o = new byte[w * h];
        for (int y = 0; y < h; y++)
            Array.Copy(src, y * sw, o, y * w, w);
        return o;
    }

    /// <summary>libjpeg-turbo's reciprocal quantiser (compute_reciprocal + quantize, 16-bit DCTELEM as in its SIMD build).</summary>
    private static (int recip, int corr, int shift) Reciprocal(int divisor)
    {
        if (divisor == 1)
            return (1, 0, 0);
        int b = 31 - System.Numerics.BitOperations.LeadingZeroCount((uint)divisor);   // flss(divisor) − 1
        int r = 16 + b;
        long fq = (1L << r) / divisor, fr = (1L << r) % divisor;
        int c = divisor / 2;
        if (fr == 0)
        {
            fq >>= 1;
            r--;
        }
        else if (fr <= divisor / 2)
            c++;
        else
            fq++;
        return ((int)fq, c, r);
    }

    private static void Coded(byte[] plane, int pw, int ph, int[] q)
    {
        Span<int> ws = stackalloc int[64];
        Span<int> co = stackalloc int[64];
        var rec = new (int recip, int corr, int shift)[64];
        for (int i = 0; i < 64; i++)
            rec[i] = Reciprocal(q[i] * 8);
        for (int by = 0; by < ph; by += 8)
            for (int bx = 0; bx < pw; bx += 8)
            {
                for (int y = 0; y < 8; y++)
                for (int x = 0; x < 8; x++)
                    ws[y * 8 + x] = plane[(by + y) * pw + bx + x] - 128;
                FdctIslow(ws);
                for (int i = 0; i < 64; i++)
                {
                    int t = ws[i];
                    var (recip, corr, shift) = rec[i];
                    long abs = Math.Abs(t);
                    long v = recip == 1 && corr == 0 ? abs : ((abs + corr) * recip) >> shift;
                    co[i] = (int)(t < 0 ? -v : v);
                }
                IdctIslow(co, q, plane, bx, by, pw);
            }
    }

    // jfdctint.c (jpeg_fdct_islow): rows, then columns; output scaled up by 8
    private static void FdctIslow(Span<int> d)
    {
        for (int r = 0; r < 64; r += 8)
        {
            long tmp0 = d[r] + d[r + 7], tmp7 = d[r] - d[r + 7], tmp1 = d[r + 1] + d[r + 6], tmp6 = d[r + 1] - d[r + 6];
            long tmp2 = d[r + 2] + d[r + 5], tmp5 = d[r + 2] - d[r + 5], tmp3 = d[r + 3] + d[r + 4], tmp4 = d[r + 3] - d[r + 4];
            long tmp10 = tmp0 + tmp3, tmp13 = tmp0 - tmp3, tmp11 = tmp1 + tmp2, tmp12 = tmp1 - tmp2;
            d[r] = (int)((tmp10 + tmp11) << PASS1_BITS);
            d[r + 4] = (int)((tmp10 - tmp11) << PASS1_BITS);
            long z1 = (tmp12 + tmp13) * FIX_0_541196100;
            d[r + 2] = (int)Descale(z1 + tmp13 * FIX_0_765366865, CONST_BITS - PASS1_BITS);
            d[r + 6] = (int)Descale(z1 + tmp12 * -FIX_1_847759065, CONST_BITS - PASS1_BITS);
            z1 = tmp4 + tmp7;
            long z2 = tmp5 + tmp6, z3 = tmp4 + tmp6, z4 = tmp5 + tmp7;
            long z5 = (z3 + z4) * FIX_1_175875602;
            tmp4 *= FIX_0_298631336;
            tmp5 *= FIX_2_053119869;
            tmp6 *= FIX_3_072711026;
            tmp7 *= FIX_1_501321110;
            z1 *= -FIX_0_899976223;
            z2 *= -FIX_2_562915447;
            z3 *= -FIX_1_961570560;
            z4 *= -FIX_0_390180644;
            z3 += z5;
            z4 += z5;
            d[r + 7] = (int)Descale(tmp4 + z1 + z3, CONST_BITS - PASS1_BITS);
            d[r + 5] = (int)Descale(tmp5 + z2 + z4, CONST_BITS - PASS1_BITS);
            d[r + 3] = (int)Descale(tmp6 + z2 + z3, CONST_BITS - PASS1_BITS);
            d[r + 1] = (int)Descale(tmp7 + z1 + z4, CONST_BITS - PASS1_BITS);
        }
        for (int c = 0; c < 8; c++)
        {
            long tmp0 = d[c] + d[c + 56], tmp7 = d[c] - d[c + 56], tmp1 = d[c + 8] + d[c + 48], tmp6 = d[c + 8] - d[c + 48];
            long tmp2 = d[c + 16] + d[c + 40], tmp5 = d[c + 16] - d[c + 40], tmp3 = d[c + 24] + d[c + 32], tmp4 = d[c + 24] - d[c + 32];
            long tmp10 = tmp0 + tmp3, tmp13 = tmp0 - tmp3, tmp11 = tmp1 + tmp2, tmp12 = tmp1 - tmp2;
            d[c] = (int)Descale(tmp10 + tmp11, PASS1_BITS);
            d[c + 32] = (int)Descale(tmp10 - tmp11, PASS1_BITS);
            long z1 = (tmp12 + tmp13) * FIX_0_541196100;
            d[c + 16] = (int)Descale(z1 + tmp13 * FIX_0_765366865, CONST_BITS + PASS1_BITS);
            d[c + 48] = (int)Descale(z1 + tmp12 * -FIX_1_847759065, CONST_BITS + PASS1_BITS);
            z1 = tmp4 + tmp7;
            long z2 = tmp5 + tmp6, z3 = tmp4 + tmp6, z4 = tmp5 + tmp7;
            long z5 = (z3 + z4) * FIX_1_175875602;
            tmp4 *= FIX_0_298631336;
            tmp5 *= FIX_2_053119869;
            tmp6 *= FIX_3_072711026;
            tmp7 *= FIX_1_501321110;
            z1 *= -FIX_0_899976223;
            z2 *= -FIX_2_562915447;
            z3 *= -FIX_1_961570560;
            z4 *= -FIX_0_390180644;
            z3 += z5;
            z4 += z5;
            d[c + 56] = (int)Descale(tmp4 + z1 + z3, CONST_BITS + PASS1_BITS);
            d[c + 40] = (int)Descale(tmp5 + z2 + z4, CONST_BITS + PASS1_BITS);
            d[c + 24] = (int)Descale(tmp6 + z2 + z3, CONST_BITS + PASS1_BITS);
            d[c + 8] = (int)Descale(tmp7 + z1 + z4, CONST_BITS + PASS1_BITS);
        }
    }

    private static long Descale(long x, int n) => (x + (1L << (n - 1))) >> n;

    // jidctint.c (jpeg_idct_islow): dequantise, columns then rows, range-limited into the plane
    private static void IdctIslow(Span<int> coef, int[] q, byte[] plane, int bx, int by, int pw)
    {
        Span<long> ws = stackalloc long[64];
        for (int c = 0; c < 8; c++)
        {
            if (coef[c + 8] == 0 && coef[c + 16] == 0 && coef[c + 24] == 0 && coef[c + 32] == 0 && coef[c + 40] == 0 && coef[c + 48] == 0 && coef[c + 56] == 0)
            {
                long dc = (long)coef[c] * q[c] << PASS1_BITS;
                for (int k = 0; k < 8; k++)
                    ws[c + k * 8] = dc;
                continue;
            }
            long z2 = (long)coef[c + 16] * q[c + 16], z3 = (long)coef[c + 48] * q[c + 48];
            long z1 = (z2 + z3) * FIX_0_541196100;
            long tmp2 = z1 + z3 * -FIX_1_847759065, tmp3 = z1 + z2 * FIX_0_765366865;
            z2 = (long)coef[c] * q[c];
            z3 = (long)coef[c + 32] * q[c + 32];
            long tmp0 = (z2 + z3) << CONST_BITS, tmp1 = (z2 - z3) << CONST_BITS;
            long tmp10 = tmp0 + tmp3, tmp13 = tmp0 - tmp3, tmp11 = tmp1 + tmp2, tmp12 = tmp1 - tmp2;
            long t0 = (long)coef[c + 56] * q[c + 56], t1 = (long)coef[c + 40] * q[c + 40], t2 = (long)coef[c + 24] * q[c + 24], t3 = (long)coef[c + 8] * q[c + 8];
            z1 = t0 + t3;
            z2 = t1 + t2;
            z3 = t0 + t2;
            long z4 = t1 + t3;
            long z5 = (z3 + z4) * FIX_1_175875602;
            t0 *= FIX_0_298631336;
            t1 *= FIX_2_053119869;
            t2 *= FIX_3_072711026;
            t3 *= FIX_1_501321110;
            z1 *= -FIX_0_899976223;
            z2 *= -FIX_2_562915447;
            z3 *= -FIX_1_961570560;
            z4 *= -FIX_0_390180644;
            z3 += z5;
            z4 += z5;
            t0 += z1 + z3;
            t1 += z2 + z4;
            t2 += z2 + z3;
            t3 += z1 + z4;
            ws[c] = Descale(tmp10 + t3, CONST_BITS - PASS1_BITS);
            ws[c + 56] = Descale(tmp10 - t3, CONST_BITS - PASS1_BITS);
            ws[c + 8] = Descale(tmp11 + t2, CONST_BITS - PASS1_BITS);
            ws[c + 48] = Descale(tmp11 - t2, CONST_BITS - PASS1_BITS);
            ws[c + 16] = Descale(tmp12 + t1, CONST_BITS - PASS1_BITS);
            ws[c + 40] = Descale(tmp12 - t1, CONST_BITS - PASS1_BITS);
            ws[c + 24] = Descale(tmp13 + t0, CONST_BITS - PASS1_BITS);
            ws[c + 32] = Descale(tmp13 - t0, CONST_BITS - PASS1_BITS);
        }
        const int S = CONST_BITS + PASS1_BITS + 3;
        for (int r = 0; r < 64; r += 8)
        {
            int o = (by + r / 8) * pw + bx;
            long z2 = ws[r + 2], z3 = ws[r + 6];
            long z1 = (z2 + z3) * FIX_0_541196100;
            long tmp2 = z1 + z3 * -FIX_1_847759065, tmp3 = z1 + z2 * FIX_0_765366865;
            long tmp0 = (ws[r] + ws[r + 4]) << CONST_BITS, tmp1 = (ws[r] - ws[r + 4]) << CONST_BITS;
            long tmp10 = tmp0 + tmp3, tmp13 = tmp0 - tmp3, tmp11 = tmp1 + tmp2, tmp12 = tmp1 - tmp2;
            long t0 = ws[r + 7], t1 = ws[r + 5], t2 = ws[r + 3], t3 = ws[r + 1];
            z1 = t0 + t3;
            z2 = t1 + t2;
            z3 = t0 + t2;
            long z4 = t1 + t3;
            long z5 = (z3 + z4) * FIX_1_175875602;
            t0 *= FIX_0_298631336;
            t1 *= FIX_2_053119869;
            t2 *= FIX_3_072711026;
            t3 *= FIX_1_501321110;
            z1 *= -FIX_0_899976223;
            z2 *= -FIX_2_562915447;
            z3 *= -FIX_1_961570560;
            z4 *= -FIX_0_390180644;
            z3 += z5;
            z4 += z5;
            t0 += z1 + z3;
            t1 += z2 + z4;
            t2 += z2 + z3;
            t3 += z1 + z4;
            plane[o] = Lim(Descale(tmp10 + t3, S));
            plane[o + 7] = Lim(Descale(tmp10 - t3, S));
            plane[o + 1] = Lim(Descale(tmp11 + t2, S));
            plane[o + 6] = Lim(Descale(tmp11 - t2, S));
            plane[o + 2] = Lim(Descale(tmp12 + t1, S));
            plane[o + 5] = Lim(Descale(tmp12 - t1, S));
            plane[o + 3] = Lim(Descale(tmp13 + t0, S));
            plane[o + 4] = Lim(Descale(tmp13 - t0, S));
        }
    }

    /// <summary>libjpeg's IDCT range limit: sample + 128, clamped (the masked table wraps only for corrupt data).</summary>
    private static byte Lim(long v) => (byte)Math.Clamp(v + 128, 0, 255);

    /// <summary>jdsample.c h2v2_fancy_upsample over the decoded chroma (<paramref name="dw"/>×<paramref name="dh"/> real samples of a
    /// plane <paramref name="pw"/> wide): the rows above the first / below the last repeat the edge row, as libjpeg's context rows do.</summary>
    private static byte[] FancyH2V2(byte[] plane, int pw, int dw, int dh, int w, int h)
    {
        var o = new byte[w * h];
        int ow = dw * 2;
        var row = new byte[ow];
        for (int iy = 0; iy < dh; iy++)
        {
            for (int v = 0; v < 2; v++)
            {
                int oy = iy * 2 + v;
                if (oy >= h)
                    break;
                int ny = v == 0 ? Math.Max(0, iy - 1) : Math.Min(dh - 1, iy + 1);
                int p0 = iy * pw, p1 = ny * pw;
                if (dw == 1)
                {
                    int s = plane[p0] * 3 + plane[p1];
                    row[0] = (byte)((s * 4 + 8) >> 4);
                    row[1] = (byte)((s * 4 + 7) >> 4);
                }
                else
                {
                    int thiscol = plane[p0] * 3 + plane[p1], nextcol = plane[p0 + 1] * 3 + plane[p1 + 1];
                    row[0] = (byte)((thiscol * 4 + 8) >> 4);
                    row[1] = (byte)((thiscol * 3 + nextcol + 7) >> 4);
                    int lastcol = thiscol;
                    thiscol = nextcol;
                    int k = 2;
                    for (int x = 2; x < dw; x++)
                    {
                        nextcol = plane[p0 + x] * 3 + plane[p1 + x];
                        row[k++] = (byte)((thiscol * 3 + lastcol + 8) >> 4);
                        row[k++] = (byte)((thiscol * 3 + nextcol + 7) >> 4);
                        lastcol = thiscol;
                        thiscol = nextcol;
                    }
                    row[k++] = (byte)((thiscol * 3 + lastcol + 8) >> 4);
                    row[k] = (byte)((thiscol * 4 + 7) >> 4);
                }
                Array.Copy(row, 0, o, oy * w, w);
            }
        }
        return o;
    }
}
