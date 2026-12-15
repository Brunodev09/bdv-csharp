using System.Globalization;
using System.Text;

namespace BdvEngine;

/// <summary>
/// [malleus-perf2] <c>BDV_AB=&lt;feature&gt;</c> + <c>BDV_AB_AT=n1,n2,…</c> (measured <c>--bench</c> frames; WebGPU; diagnostics):
/// the proof that a rendering technique leaves the picture as it was, inside ONE run — at each listed frame the engine
/// renders the frame three times from the same state: A (as configured), A again (the noise floor: any difference there
/// is the renderer's own nondeterminism, not the technique's), and B (the feature flipped). It reads back each back
/// buffer and reports the pixels that differ (any channel), the largest difference, and writes A, B and an amplified
/// |A − B| map to <c>BDV_CENSUS_OUT</c> (./census). Features register a flip with <see cref="Register"/> (the engine's:
/// <c>cutoutlast</c>, <c>staticmerge</c>, <c>gpuscene</c>). The frame shown is the last render (A).
/// </summary>
public static class RenderAB
{
    public static readonly string? Feature = Environment.GetEnvironmentVariable("BDV_AB") is { Length: > 0 } f ? f : null;
    private static readonly HashSet<int> At = (Environment.GetEnvironmentVariable("BDV_AB_AT") ?? "60")
        .Split(',', StringSplitOptions.RemoveEmptyEntries).Select(s => int.TryParse(s, out var v) ? v : -1).Where(v => v >= 0).ToHashSet();
    private static readonly Dictionary<string, Action<bool>> _flips = new(StringComparer.OrdinalIgnoreCase)
    {
        ["cutoutlast"] = on => MeshRenderer.CutoutLastAB = on ? !(MeshRenderer.CutoutLastCurrent) : null,
        ["cutoutprepass"] = on => MeshRenderer.CutoutPrePassAB = on ? !MeshRenderer.CutoutPrePassEnabled : null,
        ["staticmerge"] = on => MeshRenderer.StaticMergeAB = on ? !MeshRenderer.StaticMergeCurrent : null,
        ["gpuscene"] = _ => MeshRenderer.GpuSceneEnabled = !MeshRenderer.GpuSceneEnabled,
        ["shadowcache"] = on => MeshRenderer.ShadowCacheAB = on ? !MeshRenderer.ShadowCacheCurrent : null,
        ["lightrange"] = on => MeshRenderer.LightRangeCutAB = on ? !MeshRenderer.LightRangeCut : null,
        ["gpuoverrides"] = on => MeshRenderer.GpuOverridesAB = on ? !MeshRenderer.GpuOverridesCurrent : null,
        ["solid"] = on => { MeshRenderer.SolidAB = on ? !MeshRenderer.SolidProgramsEnv : null; MeshRenderer.SolidDepthAB = on ? !MeshRenderer.SolidDepthEnv : null; },
        ["solidcolor"] = on => MeshRenderer.SolidAB = on ? !MeshRenderer.SolidProgramsEnv : null,
        ["soliddepth"] = on => MeshRenderer.SolidDepthAB = on ? !MeshRenderer.SolidDepthEnv : null,
        ["doftiles"] = on => DepthOfFieldEffect.ForceTiles = on,   // [wyrdmark-perf-render]
        ["foglate"] = on => FroxelFog.LateAB = on,   // [wyrdmark-perf-render]
        ["regrab"] = on => FramePipeline.RegrabAB = on,   // [wyrdmark-perf-render]
        ["overlay"] = on => SceneTextures.OverlayMask = !on,   // [overlay] on = post effects see no viewmodel (the old look)
        ["recvcull"] = on => MeshRenderer.ShadowReceiverCullAB = on,   // [wyrdmark-perf-render]
        ["belt"] = on => Rhi.RhiGl.BeltAB = on,   // [wyrdmark-perf-render] on = queue.writeBuffer staging (no upload belt)
        ["sundark"] = on => VolumetricSunEffect.SunDarkAB = on,   // [wyrdmark-perf-render] on = the sun march with no sun
        ["aokernel"] = on => GtaoEffect.SharedKernelAB = on,   // [wyrdmark-perf-render]
        ["fxaa"] = on => FxaaEffect.FastLumaAB = on ? !FxaaEffect.FastLumaEnabled : null,
        ["uidirectblend"] = on => Gui.Box.DirectBlendAB = on ? !Gui.Box.DirectBlendEnabled : null,
        ["shadowhook"] = on => SurfaceHookPrograms.SkipNonDisplacingShadowAB = on ? !SurfaceHookPrograms.SkipNonDisplacingShadow : null,
    };
    /// <summary>Register a feature's flip: called with true before the B render (flip it), false after (put it back).</summary>
    public static void Register(string name, Action<bool> flip) => _flips[name] = flip;
    internal static int Frame = -1;
    public static string? Summary
    {
        get; private set;
    }
    private static readonly StringBuilder _sum = new();

    internal static bool Due => Feature != null && At.Contains(Frame);

    /// <summary>Render the frame A, A, B (<paramref name="render"/> draws it, <paramref name="read"/> reads the back buffer).</summary>
    internal static void Run(Action render, Func<(byte[] px, int w, int h)> read)
    {
        // BDV_AB may list several features (comma-separated): A, A again, then one B per feature, from the same state
        render();
        var a = read();
        render();
        var a2 = read();
        var (noise, noiseMax) = Compare(a, a2, null);
        var dir = Environment.GetEnvironmentVariable("BDV_CENSUS_OUT") is { Length: > 0 } d ? d : Path.Combine(Environment.CurrentDirectory, "census");
        Directory.CreateDirectory(dir);
        Dev.FrameCapture.WritePng(Path.Combine(dir, $"ab_{Frame}_A.png"), a.px, a.w, a.h, true);
        foreach (var feature in Feature!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!_flips.TryGetValue(feature, out var flip))
            {
                Console.WriteLine($"[ab] unknown feature '{feature}' (known: {string.Join(", ", _flips.Keys)})");
                continue;
            }
            flip(true);
            try
            {
                render();
            }
            finally { flip(false); }
            var b = read();
            var diff = new byte[a.px.Length];
            var (n, max) = Compare(a, b, diff);
            int px = a.w * a.h;
            int n2 = 0, n8 = 0, n16 = 0;
            for (int i = 0; i < px; i++)
            {
                int o = i * 4, m = 0;
                for (int c = 0; c < 3; c++)
                    m = Math.Max(m, Math.Abs(a.px[o + c] - b.px[o + c]));
                if (m > 2)
                    n2++;
                if (m > 8)
                    n8++;
                if (m > 16)
                    n16++;
            }
            string line = string.Format(CultureInfo.InvariantCulture, "[ab] {0} frame {1}: A vs A again {2} px differ (max {3}), A vs B {4} px differ = {5:F4} % (max {6}/255; > 2/255: {7}, > 8: {8}, > 16: {9})",
                                        feature, Frame, noise, noiseMax, n, 100.0 * n / Math.Max(1, px), max, n2, n8, n16);
            Console.WriteLine(line);
            _sum.AppendLine(line);
            Dev.FrameCapture.WritePng(Path.Combine(dir, $"ab_{feature}_{Frame}_B.png"), b.px, b.w, b.h, true);
            Dev.FrameCapture.WritePng(Path.Combine(dir, $"ab_{feature}_{Frame}_diff.png"), diff, a.w, a.h, true);
            File.AppendAllText(Path.Combine(dir, "ab.txt"), line + "\n");
        }
        Summary = _sum.ToString();
        render();   // the frame shown: A
    }

    /// <summary>Pixels whose RGB differ at all, and the largest channel difference; <paramref name="map"/>: |Δ| × 16 (alpha 255).</summary>
    private static (int n, int max) Compare((byte[] px, int w, int h) a, (byte[] px, int w, int h) b, byte[]? map)
    {
        if (a.w != b.w || a.h != b.h)
            return (-1, -1);
        int n = 0, max = 0;
        for (int i = 0; i < a.w * a.h; i++)
        {
            int o = i * 4, m = 0;
            for (int c = 0; c < 3; c++)
                m = Math.Max(m, Math.Abs(a.px[o + c] - b.px[o + c]));
            if (m > 0)
                n++;
            if (m > max)
                max = m;
            if (map != null)
            {
                byte v = (byte)Math.Min(255, m * 16);
                map[o] = v;
                map[o + 1] = v;
                map[o + 2] = v;
                map[o + 3] = 255;
            }
        }
        return (n, max);
    }
}
