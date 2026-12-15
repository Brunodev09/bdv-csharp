namespace BdvEngine;

/// <summary>
/// Numbers and pictures for sound you can't hear. An AI building a soundscape has no ears; these
/// turn a clip into facts it can check — "is it clipping", "is there DC", "is the energy where a
/// metal clang's should be", "does the reverb tail actually ring for two seconds" — and a contact
/// sheet of waveforms and spectrograms it can look at.
/// </summary>
public static class AudioAnalysis
{
    public static float Peak(Sound s) => s.Peak;
    public static float Rms(Sound s) => s.Rms;

    /// <summary>Mean sample value. Should be ~0; anything above ~0.01 is an audible DC offset.</summary>
    public static float Dc(Sound s)
    {
        double sum = 0;
        foreach (var v in s.Samples)
            sum += v;
        return s.Samples.Length == 0 ? 0f : (float)(sum / s.Samples.Length);
    }

    public static int NonFinite(Sound s) => s.Samples.Count(v => !float.IsFinite(v));

    /// <summary>Average power spectrum (Welch, Hann-windowed) of the mono mix. Returns the power per
    /// bin; <paramref name="binHz"/> is the bin width.</summary>
    public static double[] PowerSpectrum(Sound s, out float binHz, int fftSize = 4096)
    {
        var x = s.ToMono().Samples;
        int n = Math.Min(Dsp.NextPow2(Math.Max(64, fftSize)), Dsp.NextPow2(Math.Max(64, x.Length)));
        binHz = s.SampleRate / (float)n;
        var power = new double[n / 2];
        var re = new double[n];
        var im = new double[n];
        int hop = n / 2, frames = 0;
        for (int start = 0; start == 0 || start + n <= x.Length; start += hop)
        {
            for (int i = 0; i < n; i++)
            {
                double w = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (n - 1));
                re[i] = (start + i < x.Length ? x[start + i] : 0) * w;
                im[i] = 0;
            }
            Dsp.Fft(re, im);
            for (int k = 0; k < n / 2; k++)
                power[k] += re[k] * re[k] + im[k] * im[k];
            frames++;
            if (start + n >= x.Length)
                break;
        }
        for (int k = 0; k < power.Length; k++)
            power[k] /= frames;
        return power;
    }

    /// <summary>Power-weighted mean frequency: the "brightness" of a sound. A thud sits in the
    /// low hundreds of Hz, a hiss in the kHz.</summary>
    public static float SpectralCentroid(Sound s)
    {
        var p = PowerSpectrum(s, out float bin);
        double num = 0, den = 0;
        for (int k = 1; k < p.Length; k++)
        {
            num += k * bin * p[k];
            den += p[k];
        }
        return den <= 0 ? 0f : (float)(num / den);
    }

    /// <summary>Fraction (0..1) of the sound's energy between two frequencies.</summary>
    public static float BandEnergy(Sound s, float loHz, float hiHz)
    {
        var p = PowerSpectrum(s, out float bin);
        double band = 0, total = 0;
        for (int k = 1; k < p.Length; k++)
        {
            total += p[k];
            float f = k * bin;
            if (f >= loHz && f < hiHz)
                band += p[k];
        }
        return total <= 0 ? 0f : (float)(band / total);
    }

    /// <summary>Frequency of the strongest spectral peak in a range, refined between bins.</summary>
    public static float DominantFrequency(Sound s, float minHz = 30f, float maxHz = 16000f)
    {
        var p = PowerSpectrum(s, out float bin, 8192);
        int k0 = Math.Max(1, (int)(minHz / bin)), k1 = Math.Min(p.Length - 2, (int)(maxHz / bin));
        int best = k0;
        for (int k = k0; k <= k1; k++)
        if (p[k] > p[best])
            best = k;
        double a = Math.Log(p[best - 1] + 1e-30), b = Math.Log(p[best] + 1e-30), c = Math.Log(p[best + 1] + 1e-30);
        double denom = a - 2 * b + c;
        double off = Math.Abs(denom) < 1e-12 ? 0 : 0.5 * (a - c) / denom;
        return (float)((best + Math.Clamp(off, -0.5, 0.5)) * bin);
    }

    /// <summary>Seconds until the sound last rises above <paramref name="thresholdDb"/> relative
    /// to its peak — how long it actually rings, as opposed to how long the buffer is.</summary>
    public static float ActiveDuration(Sound s, float thresholdDb = -50f)
    {
        float thr = s.Peak * MathF.Pow(10f, thresholdDb / 20f);
        for (int i = s.Samples.Length - 1; i >= 0; i--)
            if (MathF.Abs(s.Samples[i]) > thr)
                return (i / s.Channels + 1) / (float)s.SampleRate;
        return 0f;
    }

    /// <summary>RMS of a time window, in dB relative to full scale.</summary>
    public static float WindowDb(Sound s, float start, float length)
    {
        int a = Math.Clamp((int)(start * s.SampleRate) * s.Channels, 0, s.Samples.Length);
        int b = Math.Clamp((int)((start + length) * s.SampleRate) * s.Channels, a, s.Samples.Length);
        double sum = 0;
        for (int i = a; i < b; i++)
            sum += s.Samples[i] * s.Samples[i];
        double rms = b > a ? Math.Sqrt(sum / (b - a)) : 0;
        return (float)(20 * Math.Log10(rms + 1e-12));
    }

    // ── loudness (ITU-R BS.1770-4 / EBU R128) ───────────────────────────────

    /// <summary>
    /// Integrated loudness in LUFS (ITU-R BS.1770-4, what EBU R128 and every streaming / console loudness spec measure):
    /// K-weighted mean square over 400 ms blocks (75 % overlap), gated at −70 LUFS and then 10 LU below the ungated mean.
    /// The number to match between music tracks, ambience beds and the whole mix ("consistent loudness") — RMS can't,
    /// it overweights the bass a listener hardly hears. Silence (or nothing above the gate) → −200.
    /// </summary>
    public static float Loudness(Sound s)
    {
        var z = LoudnessBlocks(s, 0.4f, 0.1f);
        double sumAbs = 0;
        int nAbs = 0;
        foreach (var v in z)
        if (BlockLufs(v) > -70)
        {
            sumAbs += v;
            nAbs++;
        }
        if (nAbs == 0)
            return -200f;
        double rel = BlockLufs(sumAbs / nAbs) - 10;
        double sum = 0;
        int n = 0;
        foreach (var v in z)
        {
            double l = BlockLufs(v);
            if (l > -70 && l > rel)
            {
                sum += v;
                n++;
            }
        }
        return n == 0 ? -200f : (float)BlockLufs(sum / n);
    }

    /// <summary>
    /// Loudness over time in LUFS, one value per <paramref name="hop"/> seconds over a <paramref name="window"/>-second
    /// window: 0.4 s = momentary, 3 s = short-term (EBU R128). The loudest value of the momentary curve is how loud a
    /// one-shot (a click, a stinger) is perceived; compare it with the music's integrated loudness.
    /// </summary>
    public static float[] LoudnessCurve(Sound s, float window = 0.4f, float hop = 0.1f)
    {
        var z = LoudnessBlocks(s, window, hop);
        var r = new float[z.Length];
        for (int i = 0; i < z.Length; i++)
            r[i] = (float)Math.Max(-200, BlockLufs(z[i]));
        return r;
    }

    /// <summary>The loudest momentary (0.4 s) loudness of the sound, in LUFS: the perceived level of a one-shot.</summary>
    public static float MomentaryMax(Sound s)
    {
        var c = LoudnessCurve(s, 0.4f, 0.05f);
        return c.Length == 0 ? -200f : c.Max();
    }

    /// <summary>The loudest short-term (3 s) loudness of the sound, in LUFS: a music section's or a stinger's level.</summary>
    public static float ShortTermMax(Sound s)
    {
        var c = LoudnessCurve(s, 3f, 0.1f);
        return c.Length == 0 ? -200f : c.Max();
    }

    /// <summary>True peak in dBTP (BS.1770-4 Annex 2: the peak of the 4× oversampled signal, which catches the
    /// inter-sample overs a DAC or a lossy encoder turns into clipping; sample peak can read 0.5–3 dB low).</summary>
    public static float TruePeakDb(Sound s)
    {
        const int Up = 4, Taps = 12;   // 48-tap polyphase interpolator (Hann-windowed sinc), as in the recommendation
        var h = new double[Up, Taps];
        for (int p = 0; p < Up; p++)
            for (int k = 0; k < Taps; k++)
            {
                double t = k - Taps / 2 + 1 - p / (double)Up;                  // position of tap k relative to the output point
                double sinc = Math.Abs(t) < 1e-12 ? 1 : Math.Sin(Math.PI * t) / (Math.PI * t);
                double w = 0.5 + 0.5 * Math.Cos(Math.PI * t / (Taps / 2.0));
                h[p, k] = sinc * w;
            }
        int ch = s.Channels, frames = s.Frames;
        var x = s.Samples;
        // phase 0 is the samples themselves; between samples, an over can only rise a few dB above its neighbours, so
        // only the stretches within 6 dB of the sample peak are interpolated (the same result on real signals, far faster)
        double samplePeak = 0;
        foreach (var v in x)
        {
            double a = Math.Abs(v);
            if (a > samplePeak)
                samplePeak = a;
        }
        double peak = samplePeak, gate = samplePeak * 0.5;
        var xc = new double[frames];
        for (int c = 0; c < ch; c++)
        {
            for (int i = 0; i < frames; i++)
                xc[i] = x[i * ch + c];
            for (int i = 0; i < frames; i++)
            {
                if (Math.Abs(xc[i]) < gate && (i + 1 >= frames || Math.Abs(xc[i + 1]) < gate))
                    continue;
                for (int p = 1; p < Up; p++)
                {
                    double acc = 0;
                    for (int k = 0; k < Taps; k++)
                    {
                        int j = i + k - Taps / 2 + 1;
                        if ((uint)j < (uint)frames)
                            acc += h[p, k] * xc[j];
                    }
                    double a = Math.Abs(acc);
                    if (a > peak)
                        peak = a;
                }
            }
        }
        return (float)(20 * Math.Log10(peak + 1e-12));
    }

    static double BlockLufs(double meanSquareSum) => meanSquareSum <= 0 ? -200 : -0.691 + 10 * Math.Log10(meanSquareSum);

    /// <summary>K-weighted mean square per block, summed over channels (L/R weights 1).</summary>
    static double[] LoudnessBlocks(Sound s, float window, float hop)
    {
        int ch = s.Channels, frames = s.Frames, sr = s.SampleRate;
        if (frames == 0)
            return Array.Empty<double>();
        // K-weighting: the BS.1770 pre-filter (high shelf, +4 dB) and RLB high-pass, recomputed for this sample rate
        // (libebur128's bilinear forms of the 48 kHz coefficients in the recommendation).
        double K = Math.Tan(Math.PI * 1681.974450955533 / sr), Q = 0.7071752369554196;
        double Vh = Math.Pow(10, 3.999843853973347 / 20), Vb = Math.Pow(Vh, 0.4996667741545416);
        double a0 = 1 + K / Q + K * K;
        double pb0 = (Vh + Vb * K / Q + K * K) / a0, pb1 = 2 * (K * K - Vh) / a0, pb2 = (Vh - Vb * K / Q + K * K) / a0;
        double pa1 = 2 * (K * K - 1) / a0, pa2 = (1 - K / Q + K * K) / a0;
        K = Math.Tan(Math.PI * 38.13547087602444 / sr);
        Q = 0.5003270373238773;
        double ra1 = 2 * (K * K - 1) / (1 + K / Q + K * K), ra2 = (1 - K / Q + K * K) / (1 + K / Q + K * K);
        var sq = new double[frames];
        var xs = s.Samples;
        for (int c = 0; c < ch; c++)
        {
            double x1 = 0, x2 = 0, y1 = 0, y2 = 0, v1 = 0, v2 = 0;
            for (int i = 0; i < frames; i++)
            {
                double x = xs[i * ch + c];
                double y = pb0 * x + pb1 * x1 + pb2 * x2 - pa1 * y1 - pa2 * y2;   // pre-filter
                double v = y - 2 * y1 + y2 - ra1 * v1 - ra2 * v2;                 // RLB high-pass (b = 1, -2, 1)
                x2 = x1;
                x1 = x;
                y2 = y1;
                y1 = y;
                v2 = v1;
                v1 = v;
                sq[i] += v * v;
            }
        }
        int win = Math.Max(1, (int)Math.Round(window * sr)), step = Math.Max(1, (int)Math.Round(hop * sr));
        if (frames < win)
            win = frames;
        var prefix = new double[frames + 1];
        for (int i = 0; i < frames; i++)
            prefix[i + 1] = prefix[i] + sq[i];
        int count = (frames - win) / step + 1;
        var z = new double[count];
        for (int b = 0; b < count; b++)
            z[b] = (prefix[b * step + win] - prefix[b * step]) / win;
        return z;
    }

    public static string Describe(Sound s)
    {
        if (s.Samples.Length == 0)
            return "empty";
        return $"{s.Duration:F2}s {(s.Channels == 2 ? "stereo" : "mono")} peak={s.Peak:F2} rms={s.Rms:F3} " +
               $"dc={Signed(Dc(s))} centroid={SpectralCentroid(s):F0}Hz " +
               $"dominant={DominantFrequency(s):F0}Hz rings={ActiveDuration(s):F2}s";
    }

    private static string Signed(float v)
    {
        float r = MathF.Round(v, 4);
        return (r >= 0 ? "+" : "-") + MathF.Abs(r).ToString("F4", System.Globalization.CultureInfo.InvariantCulture);
    }

    // ── pictures ─────────────────────────────────────────────────────────────

    /// <summary>
    /// Write a PNG contact sheet: per sound a label, a waveform (min/max per pixel column) and a
    /// log-frequency spectrogram (40 Hz at the bottom to 16 kHz at the top, brighter = louder,
    /// 70 dB range). Look at it the way you'd look at a screenshot.
    /// </summary>
    public static void SaveSheet(string path, IReadOnlyList<(string Label, Sound Sound)> items, int columns = 4,
                                 int cellWidth = 320, int cellHeight = 180)
    {
        int rows = (items.Count + columns - 1) / Math.Max(1, columns);
        int W = columns * cellWidth, H = Math.Max(1, rows) * cellHeight;
        var img = new byte[W * H * 4];
        for (int i = 0; i < W * H; i++)
        {
            img[i * 4] = 16;
            img[i * 4 + 1] = 17;
            img[i * 4 + 2] = 22;
            img[i * 4 + 3] = 255;
        }

        for (int n = 0; n < items.Count; n++)
        {
            int cx = (n % columns) * cellWidth, cy = (n / columns) * cellHeight;
            DrawCell(img, W, cx + 6, cy + 6, cellWidth - 12, cellHeight - 12, items[n].Label, items[n].Sound);
        }
        PngWriter.SavePng(path, W, H, img);
    }

    /// <summary>
    /// The same contact sheet from two parallel lists (<paramref name="labels"/>[i] names <paramref name="sounds"/>[i]) —
    /// the form TypeScript scripts can call (a tuple list has no TS spelling):
    /// <c>AudioAnalysis.SaveSheet("shots/sfx.png", ["key", "click"], [keySound, clickSound])</c>.
    /// </summary>
    public static void SaveSheet(string path, IReadOnlyList<string> labels, IReadOnlyList<Sound> sounds, int columns = 4,
                                 int cellWidth = 320, int cellHeight = 180)
    {
        if (labels.Count != sounds.Count)
            throw new ArgumentException($"SaveSheet: {labels.Count} labels for {sounds.Count} sounds");
        var items = new List<(string, Sound)>(sounds.Count);
        for (int i = 0; i < sounds.Count; i++)
            items.Add((labels[i], sounds[i]));
        SaveSheet(path, items, columns, cellWidth, cellHeight);
    }

    private static void DrawCell(byte[] img, int W, int x0, int y0, int w, int h, string label, Sound s)
    {
        Fill(img, W, x0, y0, w, h, 26, 28, 36);
        DrawText(img, W, x0 + 4, y0 + 4, label, 2, 230, 230, 235, maxX: x0 + w - 70);
        string dur = $"{s.Duration:F2}S";
        DrawText(img, W, x0 + w - 4 - dur.Length * 12, y0 + 4, dur, 2, 150, 160, 180, maxX: x0 + w);

        int waveTop = y0 + 22, waveH = 44;
        int specTop = waveTop + waveH + 4, specH = h - (specTop - y0) - 2;
        if (s.Samples.Length == 0 || specH < 8)
            return;

        // Waveform: min/max envelope per column.
        var mono = s.ToMono().Samples;
        int mid = waveTop + waveH / 2;
        for (int x = 0; x < w; x++)
        {
            int a = (int)((long)x * mono.Length / w), b = Math.Max(a + 1, (int)((long)(x + 1) * mono.Length / w));
            float lo = 0, hi = 0;
            for (int i = a; i < b && i < mono.Length; i++)
            {
                lo = MathF.Min(lo, mono[i]);
                hi = MathF.Max(hi, mono[i]);
            }
            int y1 = mid - (int)(hi * waveH / 2), y2 = mid - (int)(lo * waveH / 2);
            for (int y = Math.Max(waveTop, y1); y <= Math.Min(waveTop + waveH - 1, y2); y++)
                Px(img, W, x0 + x, y, 120, 200, 255);
            Px(img, W, x0 + x, mid, 60, 70, 90);
        }

        // Spectrogram.
        const int N = 1024;
        var re = new double[N];
        var im = new double[N];
        var col = new double[specH];
        float fLo = 40f, fHi = MathF.Min(16000f, s.SampleRate / 2f);
        double maxDb = -1e9;
        var cols = new double[w][];
        for (int x = 0; x < w; x++)
        {
            int center = (int)((x + 0.5) * mono.Length / w);
            for (int i = 0; i < N; i++)
            {
                int k = center - N / 2 + i;
                double win = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (N - 1));
                re[i] = (k >= 0 && k < mono.Length ? mono[k] : 0) * win;
                im[i] = 0;
            }
            Dsp.Fft(re, im);
            cols[x] = new double[specH];
            for (int r = 0; r < specH; r++)
            {
                double f = fLo * Math.Pow(fHi / fLo, (specH - 1 - r) / (double)(specH - 1));
                int k = Math.Clamp((int)(f * N / s.SampleRate), 1, N / 2 - 1);
                double p = re[k] * re[k] + im[k] * im[k] + re[k + 1] * re[k + 1] + im[k + 1] * im[k + 1];
                double db = 10 * Math.Log10(p + 1e-20);
                cols[x][r] = db;
                if (db > maxDb)
                    maxDb = db;
            }
        }
        for (int x = 0; x < w; x++)
            for (int r = 0; r < specH; r++)
            {
                double t = Math.Clamp((cols[x][r] - (maxDb - 70)) / 70, 0, 1);
                var (cr, cg, cb) = Heat(t);
                Px(img, W, x0 + x, specTop + r, cr, cg, cb);
            }
    }

    // Dark purple → magenta → orange → pale yellow.
    private static (byte, byte, byte) Heat(double t)
    {
        double r = Math.Clamp(1.6 * t - 0.1, 0, 1), g = Math.Clamp(1.8 * t - 0.8, 0, 1), b = Math.Clamp(0.35 + 0.9 * t - 1.6 * t * t + 0.9 * t * t * t, 0, 1);
        return ((byte)(r * 255), (byte)(g * 240 + 10 * t), (byte)(b * 200 + 20));
    }

    private static void Px(byte[] img, int W, int x, int y, byte r, byte g, byte b)
    {
        int H = img.Length / 4 / W;
        if (x < 0 || y < 0 || x >= W || y >= H)
            return;
        int o = (y * W + x) * 4;
        img[o] = r;
        img[o + 1] = g;
        img[o + 2] = b;
        img[o + 3] = 255;
    }

    private static void Fill(byte[] img, int W, int x0, int y0, int w, int h, byte r, byte g, byte b)
    {
        for (int y = y0; y < y0 + h; y++)
            for (int x = x0; x < x0 + w; x++)
                Px(img, W, x, y, r, g, b);
    }

    // A 5x7 bitmap font, enough for labels: A–Z, 0–9 and a little punctuation.
    private static readonly Dictionary<char, byte[]> Glyphs = new()
    {
        ['0'] = new byte[] { 0x0E, 0x11, 0x13, 0x15, 0x19, 0x11, 0x0E },
        ['1'] = new byte[] { 0x04, 0x0C, 0x04, 0x04, 0x04, 0x04, 0x0E },
        ['2'] = new byte[] { 0x0E, 0x11, 0x01, 0x02, 0x04, 0x08, 0x1F },
        ['3'] = new byte[] { 0x1F, 0x02, 0x04, 0x02, 0x01, 0x11, 0x0E },
        ['4'] = new byte[] { 0x02, 0x06, 0x0A, 0x12, 0x1F, 0x02, 0x02 },
        ['5'] = new byte[] { 0x1F, 0x10, 0x1E, 0x01, 0x01, 0x11, 0x0E },
        ['6'] = new byte[] { 0x06, 0x08, 0x10, 0x1E, 0x11, 0x11, 0x0E },
        ['7'] = new byte[] { 0x1F, 0x01, 0x02, 0x04, 0x08, 0x08, 0x08 },
        ['8'] = new byte[] { 0x0E, 0x11, 0x11, 0x0E, 0x11, 0x11, 0x0E },
        ['9'] = new byte[] { 0x0E, 0x11, 0x11, 0x0F, 0x01, 0x02, 0x0C },
        ['A'] = new byte[] { 0x0E, 0x11, 0x11, 0x11, 0x1F, 0x11, 0x11 },
        ['B'] = new byte[] { 0x1E, 0x11, 0x11, 0x1E, 0x11, 0x11, 0x1E },
        ['C'] = new byte[] { 0x0E, 0x11, 0x10, 0x10, 0x10, 0x11, 0x0E },
        ['D'] = new byte[] { 0x1C, 0x12, 0x11, 0x11, 0x11, 0x12, 0x1C },
        ['E'] = new byte[] { 0x1F, 0x10, 0x10, 0x1E, 0x10, 0x10, 0x1F },
        ['F'] = new byte[] { 0x1F, 0x10, 0x10, 0x1E, 0x10, 0x10, 0x10 },
        ['G'] = new byte[] { 0x0E, 0x11, 0x10, 0x17, 0x11, 0x11, 0x0F },
        ['H'] = new byte[] { 0x11, 0x11, 0x11, 0x1F, 0x11, 0x11, 0x11 },
        ['I'] = new byte[] { 0x0E, 0x04, 0x04, 0x04, 0x04, 0x04, 0x0E },
        ['J'] = new byte[] { 0x07, 0x02, 0x02, 0x02, 0x02, 0x12, 0x0C },
        ['K'] = new byte[] { 0x11, 0x12, 0x14, 0x18, 0x14, 0x12, 0x11 },
        ['L'] = new byte[] { 0x10, 0x10, 0x10, 0x10, 0x10, 0x10, 0x1F },
        ['M'] = new byte[] { 0x11, 0x1B, 0x15, 0x15, 0x11, 0x11, 0x11 },
        ['N'] = new byte[] { 0x11, 0x11, 0x19, 0x15, 0x13, 0x11, 0x11 },
        ['O'] = new byte[] { 0x0E, 0x11, 0x11, 0x11, 0x11, 0x11, 0x0E },
        ['P'] = new byte[] { 0x1E, 0x11, 0x11, 0x1E, 0x10, 0x10, 0x10 },
        ['Q'] = new byte[] { 0x0E, 0x11, 0x11, 0x11, 0x15, 0x12, 0x0D },
        ['R'] = new byte[] { 0x1E, 0x11, 0x11, 0x1E, 0x14, 0x12, 0x11 },
        ['S'] = new byte[] { 0x0F, 0x10, 0x10, 0x0E, 0x01, 0x01, 0x1E },
        ['T'] = new byte[] { 0x1F, 0x04, 0x04, 0x04, 0x04, 0x04, 0x04 },
        ['U'] = new byte[] { 0x11, 0x11, 0x11, 0x11, 0x11, 0x11, 0x0E },
        ['V'] = new byte[] { 0x11, 0x11, 0x11, 0x11, 0x11, 0x0A, 0x04 },
        ['W'] = new byte[] { 0x11, 0x11, 0x11, 0x15, 0x15, 0x15, 0x0A },
        ['X'] = new byte[] { 0x11, 0x11, 0x0A, 0x04, 0x0A, 0x11, 0x11 },
        ['Y'] = new byte[] { 0x11, 0x11, 0x11, 0x0A, 0x04, 0x04, 0x04 },
        ['Z'] = new byte[] { 0x1F, 0x01, 0x02, 0x04, 0x08, 0x10, 0x1F },
        [' '] = new byte[7],
        ['-'] = new byte[] { 0, 0, 0, 0x1F, 0, 0, 0 },
        ['.'] = new byte[] { 0, 0, 0, 0, 0, 0x0C, 0x0C },
        ['_'] = new byte[] { 0, 0, 0, 0, 0, 0, 0x1F },
        [':'] = new byte[] { 0, 0x0C, 0x0C, 0, 0x0C, 0x0C, 0 },
        ['/'] = new byte[] { 0, 0x01, 0x02, 0x04, 0x08, 0x10, 0 },
        ['('] = new byte[] { 0x02, 0x04, 0x08, 0x08, 0x08, 0x04, 0x02 },
        [')'] = new byte[] { 0x08, 0x04, 0x02, 0x02, 0x02, 0x04, 0x08 },
        ['='] = new byte[] { 0, 0, 0x1F, 0, 0x1F, 0, 0 },
        ['+'] = new byte[] { 0, 0x04, 0x04, 0x1F, 0x04, 0x04, 0 },
        [','] = new byte[] { 0, 0, 0, 0, 0x0C, 0x04, 0x08 },
        ['#'] = new byte[] { 0x0A, 0x0A, 0x1F, 0x0A, 0x1F, 0x0A, 0x0A },
    };

    private static void DrawText(byte[] img, int W, int x, int y, string text, int scale, byte r, byte g, byte b,
                                 int maxX = int.MaxValue)
    {
        foreach (char raw in text)
        {
            if (x + 5 * scale > maxX)
                break;
            char ch = char.ToUpperInvariant(raw);
            if (Glyphs.TryGetValue(ch, out var rows))
                for (int ry = 0; ry < 7; ry++)
                    for (int rx = 0; rx < 5; rx++)
                        if ((rows[ry] >> (4 - rx) & 1) != 0)
                            for (int sy = 0; sy < scale; sy++)
                                for (int sx = 0; sx < scale; sx++)
                                    Px(img, W, x + rx * scale + sx, y + ry * scale + sy, r, g, b);
            x += 6 * scale;
        }
    }
}
