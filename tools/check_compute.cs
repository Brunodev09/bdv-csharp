#:project GateKit/GateKit.csproj
// [malleus-vfx] Compute-fed instancing gate (docs/native/vfx.md): ComputeKernel + GPU-written MeshAttributeBuffer +
// the wide static attribute pool (> 5 custom attributes in a Materials.Shader) + ShaderGlobals in custom shaders.
//
//   dotnet run tools/check_compute.cs          (~1 min: WebGPU cpu / gpu, GL cpu / gpu-fallback)
//
// sketches/compute_feed_test.cs draws 4096 instanced quads from a ring of 9 vec4 per instance two ways — the vertex
// shader reading the 9 lanes (cpu), or a compute kernel evaluating each quad once into a GPU-written instance buffer
// (gpu) — both tinted by a ShaderGlobals uniform. Checks:
//   • WebGPU: the kernel runs (compute=True) and its picture equals the vertex path's;
//   • GL 4.1: no compute → the sketch falls back (compute=False), the picture equals the vertex path's;
//   • both backends draw the same picture (cross-backend);
//   • the global tint reaches the custom shaders (the quads are orange, not white).
using GateKit;

var shots = new Dictionary<string, (GateImage Img, string Out)>();
foreach (var backend in new[] { "webgpu", "gl" })
    foreach (var mode in new[] { "cpu", "gpu" })
    {
        string png = Gate.TempFile($"feed_{backend}_{mode}.png");
        string output = Gate.RunSketchOn(backend, "sketches/compute_feed_test.cs", "--shot", png, "--frames", "20", "--mode", mode, "--nostats", "--size", "800x450");
        shots[$"{backend}/{mode}"] = (GateImage.Load(png), output);
        Gate.Info($"{backend}/{mode}: {Gate.Text(output, @"(\[feed\][^\r\n]*)") ?? "(no [feed] line)"}");
    }
Gate.Blank();

bool Has(string k, string s) => shots[k].Out.Contains(s, StringComparison.Ordinal);
Gate.Check("WebGPU runs the kernel", Has("webgpu/gpu", "compute=True") && !Has("webgpu/gpu", "dispatch failed"), "compute=True, no failed dispatch");
Gate.Check("GL falls back to the vertex path", Has("gl/gpu", "compute=False"), "compute=False on OpenGL 4.1");
Gate.Check("9 custom attribute lanes compile (wide static pool)", Has("webgpu/cpu", "attrs=9") && Has("gl/cpu", "attrs=9") && !Has("gl/cpu", "Too many custom vertex attributes"), "attrs=9 on both backends");

var webCpu = shots["webgpu/cpu"].Img; var webGpu = shots["webgpu/gpu"].Img; var glCpu = shots["gl/cpu"].Img; var glGpu = shots["gl/gpu"].Img;
var d1 = GateImage.Compare(webCpu, webGpu, 8); var d2 = GateImage.Compare(glCpu, glGpu, 8); var d3 = GateImage.Compare(webCpu, glCpu, 8);
Gate.Check("WebGPU compute == vertex path", d1.MeanAbsDiff < 0.3 && d1.PercentOver(8) < 0.2, $"mean {d1.MeanAbsDiff:F3}, >8: {d1.PercentOver(8):F3}%, peak {d1.MaxChannelDiff}");
Gate.Check("GL fallback == vertex path", d2.MeanAbsDiff < 0.01, $"mean {d2.MeanAbsDiff:F3}, peak {d2.MaxChannelDiff}");
Gate.Check("WebGPU == GL", d3.MeanAbsDiff < 0.6 && d3.PercentOver(8) < 1, $"mean {d3.MeanAbsDiff:F3}, >8: {d3.PercentOver(8):F3}%, peak {d3.MaxChannelDiff}");

// the tint: lit quad pixels must be warm (r > g > b clearly), proving the global reached both stages' programs
int warm = 0, lit = 0;
for (int y = 0; y < webGpu.Height; y += 2)
    for (int x = 0; x < webGpu.Width; x += 2)
    {
        var (r, g, b) = webGpu[x, y];
        if (r + g + b < 60) continue;
        lit++; if (r > g + 10 && g > b + 5) warm++;
    }
Gate.Check("ShaderGlobals tint reaches custom shaders", lit > 2000 && warm > lit * 0.8, $"{warm} / {lit} lit pixels warm");
GateImage.WriteComparison(webCpu, webGpu, Gate.TempFile("feed_diff.png"), Gate.TempFile("feed_side.png"), "vertex path", "compute");
Gate.Info("side by side: " + Gate.TempFile("feed_side.png"));

return Gate.Report("COMPUTE PASS — compute-fed instancing equals the vertex path on WebGPU, GL falls back", "COMPUTE FAIL");
