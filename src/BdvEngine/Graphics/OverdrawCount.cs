using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace BdvEngine.Graphics;

/// <summary>
/// [malleus-perf2] <c>BDV_OVERDRAW=N</c> (measurement only, WebGPU; run with <c>BDV_PIPELINE_PRECACHE=0</c>): every fragment
/// program is wrapped so that, after its own code (its <c>discard</c>s included), it writes (1, D, 0, 1) to its first
/// output — D = 1 when the program can discard (alpha-tested) — and every pipeline drawing into the world pass's colour
/// target after the shadow passes blends additively (alpha adds 1 only for draws that blend in the real frame). The world's
/// HDR target then holds, per pixel, the number of fragments that passed the depth test at their turn and were not
/// discarded — what an immediate-mode GPU shades; Apple's tile GPUs remove the hidden opaque ones before shading (HSR), but
/// not alpha-tested or blended ones. On the N-th measured <c>--bench</c> frame (default 60) the target is read back:
/// mean / p95 / max per pixel, the share of fragments that were later covered, the alpha-tested and blended shares, a
/// heat map (<c>BDV_CENSUS_OUT</c>/overdraw.png, default ./census). The frame shown is meaningless in this mode.
/// The program sources change (their translation-cache keys with them), so nothing is cached under a normal key.
/// </summary>
public static class OverdrawCount
{
    public static readonly bool On = Environment.GetEnvironmentVariable("BDV_OVERDRAW") is { Length: > 0 } v && v != "0";
    public static readonly int AtFrame = int.TryParse(Environment.GetEnvironmentVariable("BDV_OVERDRAW"), out var n) && n > 1 ? n : 60;
    /// <summary>The world renderer's colour lanes are drawing (pipelines get the counting blend).</summary>
    internal static bool Active;
    internal static bool Armed;
    public static string? Summary;

    private static readonly Regex MainRx = new(@"\bvoid\s+main\s*\(\s*(void)?\s*\)", RegexOptions.Compiled);
    private static readonly Regex OutRx = new(@"(?:layout\s*\(\s*location\s*=\s*(\d+)\s*\)\s*)?\bout\s+(?:(?:highp|mediump|lowp)\s+)?vec4\s+(\w+)\s*;", RegexOptions.Compiled);

    /// <summary>The counting wrapper of a GL fragment program (null: leave it as it is — no vec4 output).</summary>
    internal static string? WrapFragment(string fs)
    {
        if (!On)
            return null;
        string? name = null;
        foreach (Match m in OutRx.Matches(fs))
        {
            int loc = m.Groups[1].Success ? int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
            if (loc == 0)
            {
                name = m.Groups[2].Value;
                break;
            }
        }
        if (name == null || !MainRx.IsMatch(fs))
            return null;
        bool discards = fs.Contains("discard", StringComparison.Ordinal);
        var body = MainRx.Replace(fs, "void bdv_od_main()", 1);
        return body + $"\nvoid main() {{ bdv_od_main(); {name} = vec4(1.0, {(discards ? "1.0" : "0.0")}, 0.0, 1.0); }}\n";
    }

    /// <summary>The pipeline blend while <see cref="Active"/>: colour adds, alpha adds only for draws that blend.</summary>
    internal static Rhi.GpuBlendState Blend(bool blends) => new()
    {
        Color = new Rhi.GpuBlendComponent(Rhi.GpuBlendFactor.One, Rhi.GpuBlendFactor.One, Rhi.BlendOperation.Add),
        Alpha = new Rhi.GpuBlendComponent(blends ? Rhi.GpuBlendFactor.One : Rhi.GpuBlendFactor.Zero, Rhi.GpuBlendFactor.One, Rhi.BlendOperation.Add),
    };

    /// <summary>After the world pass of the armed frame: read the counts back, summarise, write the heat map.</summary>
    internal static void AfterWorld(Rhi.GpuTexture? colour)
    {
        if (!Armed || colour == null || Gfx.Rhi is not { } rhi)
            return;
        Armed = false;
        try
        {
            if (colour.SampleCount > 1 || colour.Format != Rhi.GpuFormat.Rgba16Float)
            {
                Console.WriteLine($"[overdraw] colour target {colour.Format} ×{colour.SampleCount}: not supported");
                return;
            }
            rhi.Flush();
            rhi.FinishPending();
            var raw = rhi.Device.ReadTexture(colour);
            int W = colour.Width, H = colour.Height, N = W * H;
            var half = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, Half>(raw.AsSpan(0, N * 8));
            var counts = new int[N];
            long sum = 0, sumD = 0, sumT = 0;
            int covered = 0, max = 0;
            var hist = new long[65];
            for (int i = 0; i < N; i++)
            {
                int c = (int)MathF.Round((float)half[i * 4]), d = (int)MathF.Round((float)half[i * 4 + 1]), t = (int)MathF.Round((float)half[i * 4 + 3]) - 1;
                counts[i] = c;
                sum += c;
                sumD += d;
                sumT += Math.Max(0, t);
                if (c > 0)
                    covered++;
                if (c > max)
                    max = c;
                hist[Math.Min(64, c)]++;
            }
            int P(double q)
            {
                long acc = 0, target = (long)Math.Ceiling(q * N);
                for (int k = 0; k <= 64; k++)
                {
                    acc += hist[k];
                    if (acc >= target)
                        return k;
                }
                return 64;
            }
            var s = new StringBuilder();
            s.Append(CultureInfo.InvariantCulture, $"[overdraw] {W}x{H}: fragments {sum} = {(double)sum / N:F2} per pixel (covered pixels {100.0 * covered / N:F1} %, {(double)sum / Math.Max(1, covered):F2} per covered pixel), p50 {P(0.5)} p95 {P(0.95)} p99 {P(0.99)} max {max}\n");
            s.Append(CultureInfo.InvariantCulture, $"[overdraw] shaded then covered: {100.0 * (sum - covered) / Math.Max(1, sum):F1} % of the colour pass's fragments; alpha-tested programs {100.0 * sumD / Math.Max(1, sum):F1} % of fragments; blended draws {100.0 * sumT / Math.Max(1, sum):F1} %\n");
            s.Append("[overdraw] histogram (count: % of pixels):");
            for (int k = 0; k <= 16; k++)
                s.Append(CultureInfo.InvariantCulture, $" {k}:{100.0 * hist[k] / N:F1}");
            s.Append(CultureInfo.InvariantCulture, $" 17+:{100.0 * hist.Skip(17).Sum() / N:F1}\n");
            Summary = s.ToString();
            Console.Write(Summary);
            var dir = Environment.GetEnvironmentVariable("BDV_CENSUS_OUT") is { Length: > 0 } dd ? dd : Path.Combine(Environment.CurrentDirectory, "census");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "overdraw.txt"), Summary);
            // heat map: 0 black, 1 dark blue, 2 green, 3 yellow, 4 orange, 5-6 red, 7-9 magenta, 10+ white
            var img = new byte[N * 4];
            for (int i = 0; i < N; i++)
            {
                var (r, g, b) = counts[i] switch
                {
                    0 => (0, 0, 0),
                    1 => (20, 40, 140),
                    2 => (30, 150, 60),
                    3 => (220, 220, 40),
                    4 => (240, 140, 20),
                    5 or 6 => (220, 30, 20),
                    >= 7 and <= 9 => (220, 40, 220),
                    _ => (255, 255, 255),
                };
                img[i * 4] = (byte)r;
                img[i * 4 + 1] = (byte)g;
                img[i * 4 + 2] = (byte)b;
                img[i * 4 + 3] = 255;
            }
            Dev.FrameCapture.WritePng(Path.Combine(dir, "overdraw.png"), img, W, H, true);
        }
        catch (Exception e) { Console.WriteLine("[overdraw] failed: " + e); }
    }
}
