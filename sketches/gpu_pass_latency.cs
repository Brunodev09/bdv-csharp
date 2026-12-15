#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// Full-screen pass latency bench (dom-gpu): what one stand-alone FullscreenPass costs, split into its parts, on WebGPU and GL.
//
//   dotnet run sketches/gpu_pass_latency.cs -- --hidden --nostats [--gl] [--size 640x360]
//
// The MOTHLIGHT gfx harness measured "R renders back to back, then a 1-pixel blocking readback (= gl.finish()), wall / R"
// (the same method as its Chrome side). That number mixes three costs; this bench measures each on its own:
//   sync    one 1x1 pass + a blocking 1-pixel readback, no other work: the fixed cost of "wait for the GPU"
//   R=n     n passes (960x540 Rgba8, 22 simplex-noise octaves = the fx layer's cost class) + the 1-pixel readback: wall / n
//   cpu     n passes without the readback: CPU (encode) time per pass
//   gpu     GpuTimer around n passes / n (busy = the passes' own GPU time)
//   frame   wall time of a whole frame that renders 1 pass + presents (no readback)
//   gpu timeline (macOS WebGPU with BDV_MTL_TIMELINE=1): the GPU's own span for 12 renders into 12 targets / into ONE target
//           (Metal command-buffer times), per render
// R passes go to R DIFFERENT targets: a GL driver (Apple's) and Chrome merge passes into one target into one render pass and
// a tile GPU shades only the last opaque draw, so "R into one target" measures that merge (its own row), not the pass.
// Every line is a median over 40 frames. Prints "PASSLAT <name> = <ms> ms" lines (tools/check_dom_gpu_canvas.cs parses them);
// BDV_WEBGPU_PASSMERGE=0 for the WebGPU path without merged passes.
using BdvEngine;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

const string Snoise = """
vec3 permute(vec3 x) { return mod(((x * 34.0) + 1.0) * x, 289.0); }
float snoise(vec2 v) {
  const vec4 C = vec4(0.211324865405187, 0.366025403784439, -0.577350269189626, 0.024390243902439);
  vec2 i = floor(v + dot(v, C.yy));
  vec2 x0 = v - i + dot(i, C.xx);
  vec2 i1 = (x0.x > x0.y) ? vec2(1.0, 0.0) : vec2(0.0, 1.0);
  vec4 x12 = x0.xyxy + C.xxzz;
  x12.xy -= i1;
  i = mod(i, 289.0);
  vec3 p = permute(permute(i.y + vec3(0.0, i1.y, 1.0)) + i.x + vec3(0.0, i1.x, 1.0));
  vec3 m = max(0.5 - vec3(dot(x0, x0), dot(x12.xy, x12.xy), dot(x12.zw, x12.zw)), 0.0);
  m = m * m; m = m * m;
  vec3 x = 2.0 * fract(p * C.www) - 1.0;
  vec3 h = abs(x) - 0.5;
  vec3 ox = floor(x + 0.5);
  vec3 a0 = x - ox;
  m *= 1.79284291400159 - 0.85373472095314 * (a0 * a0 + h * h);
  vec3 g;
  g.x = a0.x * x0.x + h.x * x0.y;
  g.yz = a0.yz * x12.xz + h.yz * x12.yw;
  return 130.0 * dot(m, g);
}
""";

var cli = Environment.GetCommandLineArgs();
int Frames = 40;
RenderTexture? rt = null, px1 = null;
FullscreenPass? noise = null, sync1 = null, tiny = null;
GpuTimer? timer = null;
var cases = new List<(string Name, Func<double> Run)>();
var results = new List<(string Name, double Ms)>();
int ci = 0, fi = 0;
var samples = new List<double>();
var frameSw = new Stopwatch();
var frameTimes = new List<double>();
long submitsBefore = 0;
var submitsPerFrame = new List<long>();

double Median(List<double> v) { var o = v.OrderBy(x => x).ToList(); return o.Count == 0 ? 0 : o[o.Count / 2]; }

RenderTexture[] rts = [];
Sketch.Run(setup: w =>
{
    // 48 distinct targets: a GL driver may drop a pass whose target is cleared again before anything reads it (Apple's GL
    // does: R passes into ONE target cost the same as one), so the batches write a different target per pass
    rts = Enumerable.Range(0, 48).Select(i => new RenderTexture($"lat_rt{i}", 960, 540, RenderTextureFormat.Rgba8)).ToArray();
    rt = rts[0];
    px1 = new RenderTexture("lat_px1", 1, 1, RenderTextureFormat.Rgba8);
    noise = new FullscreenPass("lat_noise", Snoise + "uniform float uT; in vec2 v_uv; out vec4 fragColor;\n" +
        "void main(){ float s = 0.0; vec2 q = v_uv * 7.0 + uT; for (int i = 0; i < 22; i++) { s += snoise(q + float(i) * 1.7); } fragColor = vec4(s * 0.05 + 0.5); }");
    sync1 = new FullscreenPass("lat_sync1", "uniform sampler2D t; in vec2 v_uv; out vec4 fragColor; void main(){ fragColor = texture(t, v_uv); }");
    tiny = new FullscreenPass("lat_tiny", "out vec4 fragColor; void main(){ fragColor = vec4(0.25); }");
    timer = new GpuTimer(Frames);

    void Sync(RenderTexture last) { sync1!.SetTexture("t", last).Draw(px1!); px1!.ReadPixels(); }
    double Batch(FullscreenPass p, int n, bool distinct)
    {
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < n; i++) p.Set("uT", i * 0.01f).Draw(distinct ? rts[i % rts.Length] : rt!);
        Sync(distinct ? rts[(n - 1) % rts.Length] : rt!);
        return sw.Elapsed.TotalMilliseconds / n;
    }
    cases.Add(("sync (1x1 pass + 1-px readback)", () => { var sw = Stopwatch.StartNew(); tiny!.Draw(px1!); px1!.ReadPixels(); return sw.Elapsed.TotalMilliseconds; }));
    foreach (int n in new[] { 1, 4, 12, 48 }) cases.Add(($"R={n} noise passes (distinct targets) + readback, wall/R", () => Batch(noise!, n, true)));
    cases.Add(("R=12 noise passes, ONE target + readback, wall/R (the harness method)", () => Batch(noise!, 12, false)));
    FullscreenPass Frag(string name, string body) => new FullscreenPass(name, "uniform float uT; in vec2 v_uv; out vec4 fragColor;\n" + body);
    var flat = Frag("lat_flat", "void main(){ fragColor = vec4(v_uv, uT, 1.0); }");
    var alu = Frag("lat_alu", "void main(){ vec2 q = v_uv + uT; float s = 0.0; for (int i = 0; i < 200; i++) { q = q * 1.0001 + vec2(0.37, 0.11); s += q.x * q.y; } fragColor = vec4(s * 1e-6); }");
    var fl = Frag("lat_floor", "void main(){ vec2 q = v_uv * 7.0 + uT; float s = 0.0; for (int i = 0; i < 100; i++) { q = fract(q * 1.31 + 0.17) + floor(q * 0.5); s += mod(q.x, 3.0); } fragColor = vec4(s * 1e-3); }");
    var unrolled = Frag("lat_unrolled", Snoise + "void main(){ vec2 q = v_uv * 7.0 + uT; float s = snoise(q) + snoise(q + 1.7) + snoise(q + 3.4) + snoise(q + 5.1) + snoise(q + 6.8) + snoise(q + 8.5); fragColor = vec4(s * 0.05 + 0.5); }");
    foreach (var (nm, p) in new[] { ("flat", flat), ("alu 200 mad", alu), ("fract/floor/mod x100", fl), ("snoise x6 unrolled", unrolled) })
        cases.Add(($"R=48 {nm} (distinct targets) + readback, wall/R", () => Batch(p, 48, true)));
    cases.Add(("cpu: 12 passes, encode only, per pass", () =>
    {
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < 12; i++) noise!.Set("uT", i * 0.01f).Draw(rts[i]);
        return sw.Elapsed.TotalMilliseconds / 12;
    }));
    cases.Add(("gpu: 12 passes, GpuTimer per pass", () =>
    {
        timer!.Begin();
        for (int i = 0; i < 12; i++) noise!.Set("uT", i * 0.01f).Draw(rts[i]);
        timer.End();
        return timer.Samples > 0 ? timer.LastBusyMs / 12 : double.NaN;
    }));
    cases.Add(("frame: 1 pass a frame, frame wall", () => { noise!.Set("uT", fi * 0.01f).Draw(rt!); return double.NaN; }));
    // [macOS WebGPU, BDV_MTL_TIMELINE=1] the GPU's own time for 12 renders: Metal command-buffer times (first pass start to
    // last pass end), into 12 targets and into ONE target (merged passes: one render pass, hidden-surface removal)
    if (BdvEngine.Rhi.WebGpu.MetalTimeline.Enabled && BdvEngine.Rhi.WebGpu.MetalTimeline.Install())
        foreach (bool one in new[] { false, true })
            cases.Add(($"gpu timeline: 12 renders into {(one ? "ONE target" : "12 targets")}, GPU span per render", () =>
            {
                var T = BdvEngine.Rhi.WebGpu.MetalTimeline.Records;
                BdvEngine.Rhi.WebGpu.MetalTimeline.Poll();
                Sync(rts[0]);   // (the GPU is idle when the renders start)
                BdvEngine.Rhi.WebGpu.MetalTimeline.Poll();
                T.Clear();
                BdvEngine.Rhi.WebGpu.MetalTimeline.Recording = true;
                BdvEngine.Rhi.WebGpu.MetalTimeline.Frame = fi;
                for (int i = 0; i < 12; i++) noise!.Set("uT", i * 0.01f).Draw(one ? rts[0] : rts[i]);
                Gfx.Rhi!.Flush();
                double committed = BdvEngine.Rhi.WebGpu.MetalTimeline.Now();   // every render's command buffer is committed by now
                Sync(one ? rts[0] : rts[11]);
                BdvEngine.Rhi.WebGpu.MetalTimeline.Poll();
                BdvEngine.Rhi.WebGpu.MetalTimeline.Recording = false;
                // the renders' command buffers: those committed before the sync's
                var renders = T.Where(c => c.GpuEnd > 0 && c.GpuStart > 0 && c.Commit <= committed).ToList();
                if (renders.Count == 0) return double.NaN;
                double span = renders.Max(c => c.GpuEnd) - renders.Min(c => c.GpuStart);
                if (fi == Frames + 7)
                    Console.WriteLine($"PASSLAT-timeline {(one ? "one" : "distinct")}: {renders.Count} command buffers for the 12 renders, GPU span {1000 * span:F3} ms");
                return 1000 * span / 12;
            }));
},
update: (w, dt) =>
{
    if (frameSw.IsRunning) frameTimes.Add(frameSw.Elapsed.TotalMilliseconds);
    frameSw.Restart();
    var rhi = Gfx.Rhi;
    if (rhi != null) { submitsPerFrame.Add(rhi.SubmitCount - submitsBefore); submitsBefore = rhi.SubmitCount; }
    if (ci >= cases.Count)
    {
        Console.WriteLine($"PASSLAT backend {(Gfx.IsRhi ? "webgpu" : "gl")}");
        foreach (var (n, ms) in results) Console.WriteLine($"PASSLAT {n} = {ms:F3} ms");
        if (rhi != null) Console.WriteLine($"PASSLAT counters: passes {rhi.PassCount}, merged clears {rhi.MergedClears}, resumed passes {rhi.ResumedPasses}, submits {rhi.SubmitCount}, merge {BdvEngine.Rhi.RhiGl.PassMerge}");
        Console.WriteLine("PASSLAT done");
        Environment.Exit(0);
        return;
    }
    var (name, run) = cases[ci];
    if (fi == 0) { frameTimes.Clear(); submitsPerFrame.Clear(); }
    double v = run();
    if (fi >= 8 && !double.IsNaN(v)) samples.Add(v);   // 8 warm-up frames
    fi++;
    if (fi == Frames + 8)
    {
        double m = name.StartsWith("frame") ? Median(frameTimes.Skip(8).ToList()) : Median(samples);
        if (name.StartsWith("gpu")) m = timer!.MinMs > 0 ? Median(samples) : m;
        results.Add((name, m));
        if (rhi != null && name.StartsWith("frame")) results.Add(("submits per frame (1 pass; count, not ms)", submitsPerFrame.Count > 0 ? submitsPerFrame.Skip(4).Select(x => (double)x).DefaultIfEmpty(0).Average() : 0));
        samples.Clear(); fi = 0; ci++;
    }
});
