#:project GateKit/GateKit.csproj
// [bounce] Bounced light gate (BouncedLightSettings, docs/native/postfx2.md §9): the amount is right (a grey ball in an
// evenly glowing room), colours carry over, a lit room does not shine through its wall, a light that goes out takes its
// bounces along, and nothing flickers. WebGPU only (compute); --gl checks that the setting then changes nothing.
//
//   dotnet run -c Release tools/check_bounce.cs [-- --gl] [--window] [--keep DIR]
using GateKit;

if (Array.IndexOf(args, "--window") >= 0)
    Gate.ShowWindows();
bool openGl = Array.IndexOf(args, "--gl") >= 0;
Environment.SetEnvironmentVariable("BDV_BACKEND", openGl ? "gl" : "webgpu");
int keepAt = Array.IndexOf(args, "--keep");
string? keep = keepAt >= 0 ? args[keepAt + 1] : null;
string dir = Gate.TempFile("bounce");
Directory.CreateDirectory(dir);
string log = Gate.RunSketch("sketches/bounce_test.cs", "--batch", dir, "--size", "960x600", "--nostats",
    "--fixed-dt", "0.016667", "--exit-after", "2000", openGl ? "--gl" : "--webgpu");
if (!Gate.Has(log, "[batch] done"))
{
    Console.Error.WriteLine(log);
    Environment.Exit(1);
}

GateImage Picture(string name)
{
    var image = GateImage.Load(Path.Combine(dir, name + ".ppm"));
    if (keep != null)
    {
        Directory.CreateDirectory(keep);
        image.SavePng(Path.Combine(keep, name + ".png"));
    }
    return image;
}

var off = Picture("room.off");
var on = Picture("room.on");
if (openGl)
{
    Gate.Check("without compute the setting changes nothing", GateImage.CountDiffering(off, on, 2) == 0,
        $"{GateImage.CountDiffering(off, on, 2)} pixels differ");
    return Gate.Report("bounced light OK (OpenGL: off)", "bounced light FAILED");
}

foreach (var name in new[] { "furnace", "furnace.pbr" })
{
    var picture = Picture(name);
    double wall = Light(picture, 0.03f, 0.3f, 0.2f, 0.7f).G;
    double ball = Light(picture, 0.42f, 0.38f, 0.58f, 0.58f).G;
    Gate.Check($"{name}: a grey ball in a glowing room has the right brightness",
        Math.Abs(ball / (wall * 0.5) - 1) < 0.08,
        $"wall {wall:F3}, ball {ball:F3}, expected {wall * 0.5:F3}");
}
var physical = Picture("room.pbr");
var ceilingOff = Light(off, 0.45f, 0.02f, 0.7f, 0.12f);
var ceilingOn = Light(on, 0.45f, 0.02f, 0.7f, 0.12f);
var ceilingPhysical = Light(physical, 0.45f, 0.02f, 0.7f, 0.12f);
Gate.Check("a sunlit floor lights the ceiling", ceilingOn.G > 0.01
    && ceilingOff.G < 0.001, $"{ceilingOff.G:F4} → {ceilingOn.G:F4}");
Gate.Check("physical materials get the same light", Math.Abs(ceilingPhysical.G / ceilingOn.G - 1) < 0.4,
    $"{ceilingOn.G:F4} and {ceilingPhysical.G:F4}");
var besideRed = Light(on, 0.155f, 0.45f, 0.2f, 0.7f);
var besideGreen = Light(on, 0.8f, 0.3f, 0.85f, 0.55f);
Gate.Check("a red wall reddens the white one beside it", besideRed.R / besideRed.G > 1.12,
    $"red / green {besideRed.R / besideRed.G:F2}");
Gate.Check("a green wall does the opposite", besideGreen.R / besideGreen.G < 1.0,
    $"red / green {besideGreen.R / besideGreen.G:F2}");

var night = Picture("room.night");
var nightOff = Picture("room.nightoff");
double left = Light(night, 0.1f, 0.2f, 0.9f, 0.9f).G - Light(nightOff, 0.1f, 0.2f, 0.9f, 0.9f).G;
double had = Light(on, 0.1f, 0.2f, 0.9f, 0.9f).G - Light(off, 0.1f, 0.2f, 0.9f, 0.9f).G;
Gate.Check("without the sun its bounces are gone", left < had * 0.03, $"{had:F4} by day, {left:F4} by night");

double leaked = Light(Picture("leak.on"), 0.1f, 0.3f, 0.9f, 0.9f).G - Light(Picture("leak.off"), 0.1f, 0.3f, 0.9f,
    0.9f).G;
Gate.Check("a 0.6 m wall keeps the light in its room", leaked < had * 0.03,
    $"{had:F4} in the lit room, {leaked:F4} behind the wall");

var again = Picture("room.on2");
double change = 0;
for (int y = 0; y < on.Height; y++)
{
    for (int x = 0; x < on.Width; x++)
        change += Math.Abs(on[x, y].G - again[x, y].G);
}
change /= on.PixelCount;
Gate.Check("a still picture holds still", change < 0.35, $"mean change per frame {change:F3} of 255");
return Gate.Report("bounced light OK", "bounced light FAILED");

// mean linear light of a part of the picture
static (double R, double G, double B) Light(GateImage image, float x0, float y0, float x1, float y1)
{
    var part = image.Crop(x0, y0, x1, y1);
    double r = 0;
    double g = 0;
    double b = 0;
    for (int y = 0; y < part.Height; y++)
    {
        for (int x = 0; x < part.Width; x++)
        {
            var pixel = part[x, y];
            r += Linear(pixel.R);
            g += Linear(pixel.G);
            b += Linear(pixel.B);
        }
    }
    return (r / part.PixelCount, g / part.PixelCount, b / part.PixelCount);
}

static double Linear(byte value)
{
    double v = value / 255.0;
    return v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
}
