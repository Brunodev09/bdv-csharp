#:project GateKit/GateKit.csproj
// Raw-draw gate (src/BdvEngine/Graphics/RawDraw.cs: VertexBuffer, IndexBuffer, VertexLayout, RenderState), on WebGPU AND
// OpenGL.
//
//   dotnet run tools/check_rawdraw.cs
//
// Runs sketches/rawdraw_test.cs on both backends. Its quads sit at known clip-space places; the gate checks the colour
// of each one in the screenshot: instanced quads filled by two partial uploads, three draws inside one Bind() with a
// uniform shift, the premultiplied blend function (an alpha-0 quad adds), 32-bit indices, an index buffer shared by
// two layouts, a dynamic index buffer rewritten after creation. Then: the draw code allocates nothing per frame,
// buffers released from a worker thread are deleted on the main thread, and both backends draw the same picture.
using GateKit;

var probes = new (string Name, float X, float Y)[]
{
    ("red", -0.75f, 0.5f), ("green", -0.25f, 0.5f), ("blue", 0.25f, 0.5f), ("white", 0.75f, 0.5f),
    ("grey1", -0.5f, 0f), ("grey2", 0f, 0f), ("grey+add", 0.5f, 0f),
    ("yellow", -0.75f, -0.5f), ("magenta", -0.25f, -0.5f), ("cyan", 0.25f, -0.5f), ("orange", 0.75f, -0.5f),
    ("gap", 0f, 0.5f),
};
var seen = new Dictionary<string, Dictionary<string, (byte R, byte G, byte B)>>();
foreach (var backend in new[] { Gate.WebGpu, Gate.Gl })
{
    string png = Gate.TempFile($"rawdraw_{backend}.png");
    string o = Gate.RunSketchOn(backend, "sketches/rawdraw_test.cs", "--shot", png, "--size", "640x360", "--frames", "45",
                                "--nostats");
    string B = backend == Gate.Gl ? "GL    " : "WebGPU";
    if (!Gate.Has(o, "RAWDRAW report"))
    {
        Gate.Check($"{B} sketch reports", false, "no RAWDRAW report");
        Console.Error.WriteLine(o);
        continue;
    }
    var im = GateImage.Load(png);
    var px = new Dictionary<string, (byte R, byte G, byte B)>();
    foreach (var (name, x, y) in probes)
        px[name] = im[(int)((x + 1) / 2 * (im.Width - 1)), (int)((1 - y) / 2 * (im.Height - 1))];
    seen[backend] = px;
    Gate.Info($"{B} " + string.Join("  ", probes.Select(p => $"{p.Name} {px[p.Name]}")));

    bool Red((byte R, byte G, byte B) c) => c.R > 120 && c.G < 60 && c.B < 60;
    bool Green((byte R, byte G, byte B) c) => c.G > 120 && c.R < 60 && c.B < 60;
    bool Blue((byte R, byte G, byte B) c) => c.B > 120 && c.R < 60 && c.G < 60;
    bool White((byte R, byte G, byte B) c) => c.R > 180 && c.G > 180 && c.B > 180;
    bool Grey((byte R, byte G, byte B) c) => c.R > 60 && Math.Abs(c.R - c.G) < 8 && Math.Abs(c.R - c.B) < 8;
    Gate.Check($"{B} instanced quads, instance data from two partial uploads",
        Red(px["red"]) && Green(px["green"]) && Blue(px["blue"]) && White(px["white"]),
        $"{px["red"]} {px["green"]} {px["blue"]} {px["white"]}");
    var ga = px["grey+add"];
    Gate.Check($"{B} three draws in one Bind() with a uniform between them", Grey(px["grey1"]) && Grey(px["grey2"]) && ga.R > 60,
        $"{px["grey1"]} {px["grey2"]} {ga}");
    Gate.Check($"{B} RenderState.BlendFunc premultiplied: an alpha-0 quad adds", ga.B > ga.R + 40 && Math.Abs(ga.R - ga.G) < 8,
        $"{ga} over grey {px["grey2"]}");
    var (ye, ma, cy, or) = (px["yellow"], px["magenta"], px["cyan"], px["orange"]);
    Gate.Check($"{B} 32-bit indices (IndexBuffer.Dynamic32 + Upload)", ye.R > 120 && ye.G > 120 && ye.B < 60, $"{ye}");
    Gate.Check($"{B} one index buffer shared by two layouts",
        ma.R > 120 && ma.B > 120 && ma.G < 60 && cy.G > 120 && cy.B > 120 && cy.R < 60, $"{ma} {cy}");
    Gate.Check($"{B} dynamic 16-bit indices rewritten after creation", or.R > 150 && or.G > 40 && or.G < or.R - 40 && or.B < 40,
        $"{or}");
    var gap = px["gap"];
    Gate.Check($"{B} nothing drawn between the quads", gap.R < 40 && gap.G < 40 && gap.B < 60, $"{gap}");
    long alloc = Gate.Int(o, @"RAWDRAW alloc (\d+) bytes");
    Gate.Check($"{B} no allocation in the draw code (20 frames)", Gate.Has(o, "RAWDRAW alloc") && alloc == 0, $"{alloc} bytes");
    int deferred = Gate.Int(o, @"RAWDRAW deferred (\d+)");
    Gate.Check($"{B} buffers released from a worker thread are deleted on the main thread",
        Gate.Has(o, "RAWDRAW deferred") && deferred == 0, $"{deferred} waiting at frame 15");
    (int R, int G, int B) T(string name)
    {
        var m = System.Text.RegularExpressions.Regex.Match(o, $@"RAWDRAW thumb .*?{name} (\d+),(\d+),(\d+)");
        return m.Success ? (int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value)) : (-1, -1, -1);
    }
    var (tr, tb, ty, tc, tg) = (T("red"), T("blue"), T("yellow"), T("cyan"), T("gap"));
    Gate.Check($"{B} RenderTexture.CopyFromCurrent from the HUD pass (thumbnail, read back async)",
        tr.R > 120 && tr.G < 70 && tb.B > 120 && tb.R < 70 && ty.R > 120 && ty.G > 120 && ty.B < 70
        && tc.G > 120 && tc.B > 120 && tc.R < 70 && tg.R is >= 0 and < 50,
        $"red {tr} blue {tb} yellow {ty} cyan {tc} gap {tg}");
}

if (seen.Count == 2)
{
    int worst = 0;
    string at = "";
    foreach (var (name, _, _) in probes)
    {
        var a = seen[Gate.WebGpu][name];
        var b = seen[Gate.Gl][name];
        int d = Math.Max(Math.Abs(a.R - b.R), Math.Max(Math.Abs(a.G - b.G), Math.Abs(a.B - b.B)));
        if (d > worst) { worst = d; at = name; }
    }
    Gate.Check("WebGPU and OpenGL draw the same picture", worst <= 6, $"max channel difference {worst} ({at})");
}
return Gate.Report("RAWDRAW PASS — vertex/index buffers, layouts and render state on both backends", "RAWDRAW FAIL");
