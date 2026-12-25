#:project GateKit/GateKit.csproj
// [underhock] Add.Canvas gate: a Canvas2D as an object of a 2D scene (CanvasComponent) shows its exact pixels, whether it
// draws on the GPU or the CPU, on WebGPU and OpenGL.
//
//   dotnet run tools/check_canvas_scene.cs
//
// sketches/canvas_scene.cs: an opaque stage with the mixing modes, see-through canvases (scaled, faded), y-sorting.
using GateKit;

var pictures = new Dictionary<string, GateImage>();
foreach (var backend in new[] { Gate.WebGpu, Gate.Gl })
{
    string name = backend == Gate.Gl ? "GL" : "WebGPU";
    foreach (string raster in new[] { "gpu", "cpu" })
    {
        string png = Gate.TempFile($"canvas_scene_{name}_{raster}.png");
        string output = Gate.RunSketchOn(backend, "sketches/canvas_scene.cs", "--raster", raster, "--offscreen",
            "--dpr", "1", "--size", "640x360", "--nostats", "--shot", png, "--frames", "30");
        bool onGpu = Gate.Has(output, "gpu=True glass=True");
        Gate.Check($"{name} {raster}: the canvases draw on the {raster.ToUpperInvariant()}", onGpu == (raster == "gpu"), Gate.Text(output, @"(CANVASSCENE .*)") ?? "no report");
        pictures[name + raster] = GateImage.Load(png);
    }
}

var picture = pictures["WebGPUgpu"];
// one canvas pixel is 2 scene pixels and 4 screen pixels wide here, with hard edges: the single white one
Expect("a canvas pixel is a hard 4x4 block", 44, 44, 255, 255, 255);
Expect("… to its last pixel", 47, 47, 255, 255, 255);
Expect("… and not one further", 48, 48, 0x50, 0x68, 0x80);
Expect("half-transparent paint mixes with what is under it", 100, 100, 168, 152, 104);
Expect("the tint fades it once more", 440, 100, 124, 128, 116);
Expect("the canvas whose lower edge is lower is in front", 530, 226, 0xc0, 0x40, 0x40);
foreach (string other in new[] { "WebGPUcpu", "GLgpu", "GLcpu" })
{
    var (largest, count) = Difference(picture, pictures[other]);
    Gate.Check($"same picture as {other}", largest <= 2, $"largest difference {largest}, {count} pixels over 1");
}
return Gate.Report("CANVAS SCENE PASS", "CANVAS SCENE FAIL");

void Expect(string what, int x, int y, int red, int green, int blue)
{
    var pixel = picture[x, y];
    int off = Math.Max(Math.Abs(pixel.R - red), Math.Max(Math.Abs(pixel.G - green), Math.Abs(pixel.B - blue)));
    Gate.Check(what, off <= 2, $"{pixel} at {x},{y}, wanted {red},{green},{blue}");
}

static (int Largest, int Count) Difference(GateImage one, GateImage other)
{
    int largest = 0;
    int count = 0;
    for (int y = 0; y < one.Height; y++)
    {
        for (int x = 0; x < one.Width; x++)
        {
            var a = one[x, y];
            var b = other[x, y];
            int off = Math.Max(Math.Abs(a.R - b.R), Math.Max(Math.Abs(a.G - b.G), Math.Abs(a.B - b.B)));
            largest = Math.Max(largest, off);
            count += off > 1 ? 1 : 0;
        }
    }
    return (largest, count);
}
