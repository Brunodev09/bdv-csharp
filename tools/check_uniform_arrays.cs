#:project GateKit/GateKit.csproj
// [malleus-environment] vec4 uniform arrays + ShaderGlobals in custom GLSL programs, on both backends.
//
//   dotnet run tools/check_uniform_arrays.cs
//
// sketches/uniform_arrays_test.cs draws six tiles top-down; each "under test" tile must match its plain-vec4 twin:
//   1. a Materials.Shader reading uArr[2] — the array starts wrong and is fixed IN PLACE at frame 10 (no re-Set)
//   2. a Materials.Shader reading a ShaderGlobals uniform (globals reach custom programs)
//   3. a hooked physical material whose emissive is uHArr[1]
// and no tile may stay at the array's wrong initial colour (green in slot 2). Run on WebGPU and on --gl.
using GateKit;

foreach (var backend in new[] { "webgpu", "gl" })
{
    string png = Gate.TempFile($"uarrays_{backend}.png");
    string output = Gate.RunSketchOn(backend, "sketches/uniform_arrays_test.cs", "--shot", png, "--frames", "40", "--size", "1280x720");
    Gate.Info($"{backend}: {Gate.Text(output, @"\[ua\] (backend=\w+)") ?? "no [ua] line"}");
    var im = GateImage.Load(png);
    // tile centres (fractions of the frame; the sketch's fixed top-down camera)
    (double x, double y) arrT = (0.252, 0.206), refT = (0.417, 0.206), globT = (0.583, 0.206), ref2T = (0.748, 0.206), harrT = (0.417, 0.647), hrefT = (0.583, 0.647);
    (int r, int g, int b) At((double x, double y) p) { var c = im[(int)(p.x * im.Width), (int)(p.y * im.Height)]; return (c.R, c.G, c.B); }
    static int D((int r, int g, int b) a, (int r, int g, int b) b) => Math.Max(Math.Abs(a.r - b.r), Math.Max(Math.Abs(a.g - b.g), Math.Abs(a.b - b.b)));
    static bool Lit((int r, int g, int b) c) => c.r + c.g + c.b > 90;
    var a = At(arrT); var r1 = At(refT); var gl = At(globT); var r2 = At(ref2T); var ha = At(harrT); var hr = At(hrefT);
    Gate.Check($"{backend}: custom-shader vec4 array edited in place == plain vec4", Lit(r1) && D(a, r1) <= 3, $"{a} vs {r1}");
    Gate.Check($"{backend}: array not stuck at its initial value", !(a.g > 200 && a.r < 60 && a.b < 60), $"{a}");
    Gate.Check($"{backend}: ShaderGlobals uniform in a custom shader == plain vec4", Lit(r2) && D(gl, r2) <= 3, $"{gl} vs {r2}");
    Gate.Check($"{backend}: hooked-material vec4 array == plain vec4", Lit(hr) && D(ha, hr) <= 3, $"{ha} vs {hr}");
    Gate.Blank();
}

return Gate.Report("UNIFORM ARRAYS PASS — vec4 arrays (custom GLSL + hooks, edited in place) and ShaderGlobals in custom shaders, both backends", "UNIFORM ARRAYS FAIL");
