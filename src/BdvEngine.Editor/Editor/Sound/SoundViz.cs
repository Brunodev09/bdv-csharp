using System.Numerics;

namespace BdvEngine.Editor;

/// <summary>Measurements and pictures of a take for the Sound Hall: min/max waveform columns, levels, a spectrogram.</summary>
internal sealed class SoundTake
{
    public Sound? Sound;
    public string? Error;
    public float Seconds;
    public int SampleRate, Channels;
    public float PeakDb = -120, RmsDb = -120, LoudDb = -120;
    public int Clipped, NonFinite;
    /// <summary>Waveform columns (mono mix): <see cref="Min"/>[i] … <see cref="Max"/>[i].</summary>
    public float[] Min = Array.Empty<float>(), Max = Array.Empty<float>();
    public double RenderMs;

    public bool Clips => PeakDb > -0.05f || Clipped > 0;
    public bool Silent => PeakDb < -60f;

    public string Line => Error != null ? $"error: {Error}"
        : $"{Seconds:0.00} s @{SampleRate} Hz{(Channels == 2 ? " stereo" : "")} · peak {PeakDb:0.0} dB · rms {RmsDb:0.0} · loud {LoudDb:0.0} dB"
          + (Clips ? " · CLIP" : "") + (NonFinite > 0 ? $" · {NonFinite} NaN" : "");

    public static SoundTake Of(Sound? s, int columns, double renderMs, string? error = null)
    {
        var t = new SoundTake { Sound = s, Error = error, RenderMs = renderMs };
        if (s == null)
        {
            t.Error ??= "no samples";
            return t;
        }
        t.Seconds = s.Duration;
        t.SampleRate = s.SampleRate;
        t.Channels = s.Channels;
        var m = SoundViz.Mono(s);
        float peak = 0;
        double sum = 0;
        foreach (var v in m)
        {
            if (!float.IsFinite(v))
            {
                t.NonFinite++;
                continue;
            }
            float a = MathF.Abs(v);
            if (a > peak)
                peak = a;
            if (a >= 0.999f)
                t.Clipped++;
            sum += v * v;
        }
        t.PeakDb = SoundViz.Db(peak);
        t.RmsDb = SoundViz.Db((float)Math.Sqrt(sum / Math.Max(1, m.Length)));
        t.LoudDb = SoundViz.Loudness(m, s.SampleRate);
        (t.Min, t.Max) = SoundViz.Columns(m, columns);
        return t;
    }
}

internal static class SoundViz
{
    public static float Db(float x) => x > 1e-6f ? 20f * MathF.Log10(x) : -120f;

    /// <summary>The mono mix of a take.</summary>
    public static float[] Mono(Sound s)
    {
        if (s.Channels == 1)
            return s.Samples;
        var m = new float[s.Frames];
        for (int i = 0; i < m.Length; i++)
            m[i] = 0.5f * (s.Samples[2 * i] + s.Samples[2 * i + 1]);
        return m;
    }

    /// <summary>The loudest 400 ms window (RMS, 100 ms hop) in dB — how loud it sounds, as opposed to its peak.</summary>
    public static float Loudness(float[] m, int sr)
    {
        int win = Math.Max(1, sr * 2 / 5), hop = Math.Max(1, sr / 10);
        if (m.Length <= win)
        {
            double s0 = 0;
            foreach (var v in m)
                s0 += v * v;
            return Db((float)Math.Sqrt(s0 / Math.Max(1, m.Length)));
        }
        double best = 0;
        for (int a = 0; a + win <= m.Length; a += hop)
        {
            double s = 0;
            for (int i = a; i < a + win; i++)
                s += m[i] * m[i];
            if (s > best)
                best = s;
        }
        return Db((float)Math.Sqrt(best / win));
    }

    public static (float[] Min, float[] Max) Columns(float[] m, int columns)
    {
        columns = Math.Max(1, columns);
        var mn = new float[columns];
        var mx = new float[columns];
        double per = m.Length / (double)columns;
        for (int x = 0; x < columns; x++)
        {
            int a = (int)(x * per), b = Math.Min(m.Length, (int)((x + 1) * per) + 1);
            float lo = 0, hi = 0;
            for (int i = a; i < b; i++)
            {
                var v = m[i];
                if (v < lo)
                    lo = v;
                if (v > hi)
                    hi = v;
            }
            mn[x] = lo;
            mx[x] = hi;
        }
        return (mn, mx);
    }

    /// <summary>Draw waveform columns into a rectangle (with the clip marks of the Sound Hall: red ticks at full scale).</summary>
    public static void DrawWave(ImGuiNET.ImDrawListPtr dl, Vector2 a, Vector2 size, float[] min, float[] max, Vector4 color, bool background = true)
    {
        if (background)
            dl.AddRectFilled(a, a + size, EditorTheme.U32(new Vector4(0.085f, 0.08f, 0.1f, 1)), 2);
        float mid = a.Y + size.Y * 0.5f;
        dl.AddLine(new Vector2(a.X, mid), new Vector2(a.X + size.X, mid), EditorTheme.U32(new Vector4(1, 1, 1, 0.06f)));
        int n = min.Length;
        if (n == 0)
            return;
        uint col = EditorTheme.U32(color), red = EditorTheme.U32(new Vector4(1, 0.2f, 0.2f, 1));
        int w = Math.Max(1, (int)size.X);
        for (int x = 0; x < w; x++)
        {
            int i = Math.Min(n - 1, x * n / w);
            float y0 = mid - max[i] * size.Y * 0.5f, y1 = mid - min[i] * size.Y * 0.5f;
            if (y1 - y0 < 1)
                y1 = y0 + 1;
            dl.AddRectFilled(new Vector2(a.X + x, y0), new Vector2(a.X + x + 1, y1), col);
            if (max[i] >= 0.995f || min[i] <= -0.995f)
            {
                dl.AddRectFilled(new Vector2(a.X + x, a.Y), new Vector2(a.X + x + 1, a.Y + 3), red);
                dl.AddRectFilled(new Vector2(a.X + x, a.Y + size.Y - 3), new Vector2(a.X + x + 1, a.Y + size.Y), red);
            }
        }
    }

    // ── spectrogram ──

    public static void Fft(float[] re, float[] im)
    {
        int n = re.Length;
        for (int i = 1, j = 0; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1)
                j ^= bit;
            j ^= bit;
            if (i < j)
            {
                (re[i], re[j]) = (re[j], re[i]);
                (im[i], im[j]) = (im[j], im[i]);
            }
        }
        for (int len = 2; len <= n; len <<= 1)
        {
            double ang = -2 * Math.PI / len;
            float wr = (float)Math.Cos(ang), wi = (float)Math.Sin(ang);
            for (int i = 0; i < n; i += len)
            {
                float cr = 1, ci = 0;
                for (int k = 0; k < len / 2; k++)
                {
                    int p = i + k, q = p + len / 2;
                    float br = re[q] * cr - im[q] * ci, bi = re[q] * ci + im[q] * cr;
                    re[q] = re[p] - br;
                    im[q] = im[p] - bi;
                    re[p] += br;
                    im[p] += bi;
                    float nr = cr * wr - ci * wi;
                    ci = cr * wi + ci * wr;
                    cr = nr;
                }
            }
        }
    }

    /// <summary>Ember palette: void → indigo → copper → torch orange → parchment (Delvehold's Sound Hall).</summary>
    public static (byte R, byte G, byte B) Heat(float v)
    {
        var st = HeatStops;
        float x = Math.Clamp(v, 0, 1);
        for (int i = 1; i < 5; i++)
        {
            if (x > st[i * 4])
                continue;
            float t = (x - st[(i - 1) * 4]) / (st[i * 4] - st[(i - 1) * 4]);
            int a = (i - 1) * 4, b = i * 4;
            return ((byte)(st[a + 1] + (st[b + 1] - st[a + 1]) * t), (byte)(st[a + 2] + (st[b + 2] - st[a + 2]) * t), (byte)(st[a + 3] + (st[b + 3] - st[a + 3]) * t));
        }
        return (245, 230, 190);
    }

    private static readonly float[] HeatStops = { 0, 18, 17, 22, 0.3f, 43, 43, 70, 0.55f, 140, 80, 60, 0.78f, 230, 140, 60, 1, 245, 230, 190 };

    /// <summary>A log-frequency spectrogram as top-down RGBA rows (<paramref name="w"/> × <paramref name="h"/>).</summary>
    public static byte[] Spectrogram(float[] m, int sr, int w, int h, float fmin = 40, int n = 1024, float fmaxIn = 0)
    {
        var img = new byte[w * h * 4];
        var win = new float[n];
        for (int i = 0; i < n; i++)
            win[i] = 0.5f - 0.5f * MathF.Cos(2 * MathF.PI * i / (n - 1));
        float fmax = fmaxIn > 0 ? fmaxIn : sr / 2f, lmin = MathF.Log(fmin), lmax = MathF.Log(fmax);
        var re = new float[n];
        var im = new float[n];
        var mag = new float[n / 2];
        // the row → bin range map is the same for every column
        var k0s = new int[h];
        var k1s = new int[h];
        for (int y = 0; y < h; y++)
        {
            float f = MathF.Exp(lmin + (lmax - lmin) * (1 - (y + 0.5f) / h)), kf = f / sr * n;
            k0s[y] = Math.Clamp((int)kf, 2, n / 2 - 1);
            k1s[y] = Math.Max(k0s[y], Math.Min(n / 2 - 1, (int)(kf * 1.06f) + 1));
        }
        for (int x = 0; x < w; x++)
        {
            int s0 = (int)((x + 0.5) / w * m.Length) - n / 2;
            for (int i = 0; i < n; i++)
            {
                int j = s0 + i;
                re[i] = (j >= 0 && j < m.Length ? m[j] : 0) * win[i];
                im[i] = 0;
            }
            Fft(re, im);
            for (int k = 0; k < n / 2; k++)
                mag[k] = MathF.Sqrt(re[k] * re[k] + im[k] * im[k]) / (n / 4f);
            for (int y = 0; y < h; y++)
            {
                float mm = 0;
                for (int k = k0s[y]; k <= k1s[y]; k++)
                if (mag[k] > mm)
                    mm = mag[k];
                var (r, g, b) = Heat((Db(mm) + 90) / 90);
                int o = (y * w + x) * 4;
                img[o] = r;
                img[o + 1] = g;
                img[o + 2] = b;
                img[o + 3] = 255;
            }
        }
        return img;
    }

    /// <summary>The y of frequency <paramref name="f"/> in a spectrogram drawn by <see cref="Spectrogram"/> (0 top … 1 bottom).</summary>
    public static float FreqY(float f, int sr, float fmin = 40, float fmaxIn = 0)
    {
        float fmax = fmaxIn > 0 ? fmaxIn : sr / 2f;
        return 1 - (MathF.Log(f) - MathF.Log(fmin)) / (MathF.Log(fmax) - MathF.Log(fmin));
    }
}
