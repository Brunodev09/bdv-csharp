#:project GateKit/GateKit.csproj
// Shared-material lifetime gate (MaterialManager reference counting), on WebGPU AND OpenGL.
//
//   dotnet run tools/check_materials.cs
//
// Runs sketches/material_refcount_test.cs: unlit cubes share materials made in code (Materials.New + a coloured map on
// a white material, so a material whose maps were wiped draws WHITE), then some users go — RemoveComponent, an
// Unload/Load cycle, a double Unload, a static merge that removes its parts before reusing their material, an instanced
// mesh switching material — and the remaining users must keep drawing their own material. Two distinct materials with
// the same (or an empty) name must not alias; a factory name, a released material object held by code and a
// Persistent material must work again; a scene-style material (by name) is still released with its last user.
// Checks the sketch's own "RC check" lines, the colour under every probe, and that both backends agree.
using GateKit;

// the sketch's colours (sRGB 0..255); a probe is classified as the nearest one
var palette = new (string Name, int R, int G, int B)[]
{
    ("green", 40, 200, 40), ("yellow", 230, 200, 30), ("cyan", 30, 190, 220), ("magenta", 220, 30, 220),
    ("red", 220, 30, 30), ("blue", 30, 30, 220), ("white", 255, 255, 255), ("bg", 15, 15, 17),
};
string Classify((byte R, byte G, byte B) p)
{
    string best = "?"; int bestD = int.MaxValue;
    foreach (var c in palette)
    {
        int d = (p.R - c.R) * (p.R - c.R) + (p.G - c.G) * (p.G - c.G) + (p.B - c.B) * (p.B - c.B);
        if (d < bestD) { bestD = d; best = c.Name; }
    }
    return best;
}

var shots = new Dictionary<string, GateImage>();
foreach (var backend in new[] { Gate.WebGpu, Gate.Gl })
{
    string png = Gate.TempFile($"matgate_{backend}.png");
    string o = Gate.RunSketchOn(backend, "sketches/material_refcount_test.cs", "--shot", png, "--size", "640x360", "--frames", "24", "--nostats");
    if (!Gate.Has(o, "RC report")) { Console.Error.WriteLine($"  {backend}: no report\n{o}"); return 1; }
    string B = backend == Gate.Gl ? "GL    " : "WebGPU";

    var lines = o.Split('\n').Select(l => l.Trim()).ToList();
    foreach (var l in lines.Where(l => l.StartsWith("RC check ")))
    {
        bool ok = l.StartsWith("RC check ok ");
        string rest = l[(ok ? "RC check ok ".Length : "RC check FAIL ".Length)..];
        int dash = rest.IndexOf(" -- ", StringComparison.Ordinal);
        Gate.Check($"{B} {(dash >= 0 ? rest[..dash] : rest)}", ok, dash >= 0 ? rest[(dash + 4)..] : "");
    }

    var im = GateImage.Load(png);
    shots[backend] = im;
    foreach (var l in lines.Where(l => l.StartsWith("RC probe ")))
    {
        var f = l.Split(' ');   // RC probe <name> <fx> <fy> <expect>
        string name = f[2], expect = f[5];
        float fx = float.Parse(f[3], System.Globalization.CultureInfo.InvariantCulture);
        float fy = float.Parse(f[4], System.Globalization.CultureInfo.InvariantCulture);
        var px = im[(int)(fx * im.Width), (int)(fy * im.Height)];
        string got = Classify(px);
        bool ok = expect == "lit" ? got is not ("bg" or "white") : got == expect;
        Gate.Check($"{B} {name.Replace('_', ' ')}: {expect}", ok, $"{got} {px}");
    }
}

var d = GateImage.Compare(shots[Gate.WebGpu], shots[Gate.Gl], 8, 24);
Gate.Info($"WebGPU vs GL: {d}");
Gate.Check("WebGPU and OpenGL draw the same picture", d.Within(0.5, 0.1), d.ToString());

return Gate.Report("MATERIALS PASS — removing a user never breaks the material's other users; same-named materials stay distinct",
                   "MATERIALS FAIL");
