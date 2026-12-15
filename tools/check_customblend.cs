#:project GateKit/GateKit.csproj
// [wyrdmark-fp-look] Material.CustomBlend on BOTH backends (WYRDMARK fp-look item 5: three's Subtractive / Multiply / Custom
// blending — "CustomBlend only on GL" was reported). sketches/customblend_test.cs draws one unlit quad per blend (src
// (0.8, 0.4, 0.2), α 0.5) over a mid-grey card (0.5), as plain meshes (row 0) and as transparent InstancedMeshComponents
// (row 1). Each tile's centre must equal the analytic blend (the output encoding learned from the card) on GL 4.1 and on
// WebGPU, and the two backends must agree. Min / Max keep three's blendSrc / blendDst (GL ignores factors for them; WebGPU
// requires One / One — the RHI must map them, or the pipeline is invalid and the draw is lost).
//
//   ~/dev/bdv-mal/tools/onelock.sh game dotnet run tools/check_customblend.cs
using GateKit;

const int W = 800, H = 400;
var src = (r: 0.8, g: 0.4, b: 0.2); const double A = 0.5, B = 0.5;
static double C(double v) => Math.Clamp(v, 0, 1);
var expect = new (string name, (double, double, double) rgb)[]
{
    ("alpha", (C(src.r * A + B * (1 - A)), C(src.g * A + B * (1 - A)), C(src.b * A + B * (1 - A)))),
    ("additive", (C(src.r * A + B), C(src.g * A + B), C(src.b * A + B))),
    ("subtractive", (C(B * (1 - src.r)), C(B * (1 - src.g)), C(B * (1 - src.b)))),
    ("multiply", (C(B * src.r), C(B * src.g), C(B * src.b))),
    ("revsub", (C(B - src.r), C(B - src.g), C(B - src.b))),
    ("sub", (C(src.r - B), C(src.g - B), C(src.b - B))),
    ("min", (Math.Min(src.r, B), Math.Min(src.g, B), Math.Min(src.b, B))),
    ("max", (Math.Max(src.r, B), Math.Max(src.g, B), Math.Max(src.b, B))),
    ("premul", (C(src.r + B * (1 - A)), C(src.g + B * (1 - A)), C(src.b + B * (1 - A)))),
};
int n = expect.Length;
var shots = new Dictionary<string, GateImage>();
foreach (var be in new[] { "gl", "webgpu" })
{
    string png = Gate.TempFile($"customblend_{be}.png");
    if (File.Exists(png)) File.Delete(png);
    var log = Gate.RunSketchOn(be, "sketches/customblend_test.cs", "--shot", png, "--size", $"{W}x{H}", "--dpr", "1", "--frames", "6", "--nostats", be == "gl" ? "--gl" : "--webgpu");
    if (!File.Exists(png)) { Console.Error.WriteLine($"  {be}: no picture\n{log}"); Environment.Exit(1); }
    var img = GateImage.Load(png);
    shots[be] = img;
    // the output encoding: the card (linear 0.5) is either 128 (linear) or 188 (sRGB)
    var card = img[(int)(img.Width * 0.5), (int)(img.Height * 0.12)];
    bool srgb = Math.Abs(card.R - 188) < Math.Abs(card.R - 128);
    double Enc(double v) => 255 * (srgb ? (v <= 0.0031308 ? v * 12.92 : 1.055 * Math.Pow(v, 1 / 2.4) - 0.055) : v);
    Gate.Info($"[{be}] card {card.R},{card.G},{card.B} → output {(srgb ? "sRGB" : "linear")}");
    for (int row = 0; row < 2; row++)
        for (int i = 0; i < n; i++)
        {
            var (name, (er, eg, eb)) = expect[i];
            double x = 0.5 + (-(n - 1) * 0.75 + i * 1.5) / (2 * 12 * Math.Tan(20 * Math.PI / 180) * W / H);
            double y = row == 0 ? 0.5 - 1 / (2 * 12 * Math.Tan(20 * Math.PI / 180)) : 0.5 + 1 / (2 * 12 * Math.Tan(20 * Math.PI / 180));
            var p = img[(int)(x * img.Width), (int)(y * img.Height)];
            double dr = p.R - Enc(er), dg = p.G - Enc(eg), db = p.B - Enc(eb);
            double d = Math.Max(Math.Abs(dr), Math.Max(Math.Abs(dg), Math.Abs(db)));
            Gate.Check($"[{be}] {(row == 0 ? "mesh" : "instanced")} {name}", d <= 4,
                $"{p.R},{p.G},{p.B} vs {Enc(er):F0},{Enc(eg):F0},{Enc(eb):F0} (max |Δ| {d:F0})");
        }
}
int diff = GateImage.CountDiffering(shots["gl"], shots["webgpu"], 6);
Gate.Check("gl and webgpu agree", diff < shots["gl"].PixelCount / 200, $"{diff} px differ by > 6");
return Gate.Report("CUSTOMBLEND PASS — three's Subtractive / Multiply / Custom (Subtract, ReverseSubtract, Min, Max, premultiplied) on GL and WebGPU, meshes and instanced",
                   "CUSTOMBLEND FAIL");
