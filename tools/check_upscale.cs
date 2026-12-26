#:project GateKit/GateKit.csproj
// [upscale] Temporal upscaling gate (TaaEffect.Upscale, docs/native/postfx2.md §6b): at the same low resolution the
// upscaled picture has to be clearly closer to a supersampled reference than the enlarged one, keep the detail, hold
// still when nothing moves and leave no trails behind what does.
//
//   dotnet run -c Release tools/check_upscale.cs -- --webgpu   # compute
//   dotnet run -c Release tools/check_upscale.cs               # OpenGL 4.1
//   … -- --window    a visible window     … -- --keep DIR   save the pictures as PNG
using GateKit;

if (Array.IndexOf(args, "--window") >= 0)
    Gate.ShowWindows();
int keepAt = Array.IndexOf(args, "--keep");
string? keep = keepAt >= 0 ? args[keepAt + 1] : null;
string dir = Gate.TempFile("upscale");
Directory.CreateDirectory(dir);
int variantsAt = Array.IndexOf(args, "--variants");
string[] names = (variantsAt >= 0 ? args[variantsAt + 1] : "ref native old50 up50 up50nomotion up67 up33").Split(' ');
int frames = names.Length * (72 + 73 + 112 + 112 + 8) + 20;
string log = Gate.RunSketch("sketches/upscale_test.cs", "--batch", dir, "--size", "1280x720", "--nostats",
    "--fixed-dt", "0.016667", "--exit-after", frames.ToString(), "--variants", string.Join(' ', names));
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

var refStill = Picture("ref.still");
var refPan = Picture("ref.pan");
var refMove = Picture("ref.move");
var stillError = new Dictionary<string, double>();
var panError = new Dictionary<string, double>();
var moveError = new Dictionary<string, double>();
var detail = new Dictionary<string, double>();
var flicker = new Dictionary<string, double>();
Gate.Info($"{"variant",-16} {"still err",10} {"pan err",10} {"move err",10} {"detail",8} {"flicker",8} {"GPU ms",8}");
foreach (var name in names)
{
    var still = Picture(name + ".still");
    var again = Picture(name + ".still2");
    var pan = Picture(name + ".pan");
    stillError[name] = Error(still, refStill);
    panError[name] = Error(pan, refPan);
    moveError[name] = Error(Picture(name + ".move"), refMove);
    detail[name] = Detail(still) / Detail(refStill);
    flicker[name] = Error(still, again);
    float gpu = Gate.Float(log, @"\[step\] " + name + @"\.still gpuMs=([0-9.]+)");
    Gate.Info($"{name,-16} {stillError[name],10:F3} {panError[name],10:F3} {moveError[name],10:F3} "
        + $"{detail[name],8:F2} {flicker[name],8:F3} {gpu,8:F2}");
}
Gate.Blank();
if (variantsAt >= 0)
    return 0;
Gate.Check("a still picture at half resolution comes much closer to the reference",
    stillError["up50"] < stillError["old50"] * 0.7,
    $"{stillError["old50"]:F3} enlarged → {stillError["up50"]:F3} upscaled");
Gate.Check("half resolution keeps most of full resolution's detail", detail["up50"] > detail["native"] * 0.75,
    $"{detail["old50"] / detail["native"]:P0} enlarged → {detail["up50"] / detail["native"]:P0} upscaled");
Gate.Check("at two thirds it stays close to full resolution", stillError["up67"] < stillError["native"] * 1.25,
    $"native {stillError["native"]:F3}, two thirds {stillError["up67"]:F3}");
Gate.Check("a turning camera with moving balls is closer too", panError["up50"] < panError["old50"],
    $"{panError["old50"]:F3} enlarged → {panError["up50"]:F3} upscaled");
var (followed, cameraOnly, changed) = ErrorWhereDifferent(Picture("up50.move"), Picture("up50nomotion.move"), refMove);
Gate.Check("moving objects are followed", changed > 1000 && followed < cameraOnly * 0.7,
    $"where it matters ({changed} px): {cameraOnly:F1} with the camera's motion only → {followed:F1}");
Gate.Check("a still picture holds still", flicker["up50"] < 0.6, $"mean change per frame {flicker["up50"]:F3} of 255");
return Gate.Report("temporal upscaling OK", "temporal upscaling FAILED");

// how far two variants are from the reference where they differ from each other
static (double A, double B, int Pixels) ErrorWhereDifferent(GateImage a, GateImage b, GateImage reference)
{
    double sumA = 0;
    double sumB = 0;
    int count = 0;
    for (int y = 0; y < a.Height; y++)
    {
        for (int x = 0; x < a.Width; x++)
        {
            if (Difference(a[x, y], b[x, y]) < 24)
                continue;
            sumA += Difference(a[x, y], reference[x, y]);
            sumB += Difference(b[x, y], reference[x, y]);
            count++;
        }
    }
    double scale = 1 / (3.0 * Math.Max(count, 1));
    return (sumA * scale, sumB * scale, count);
}

static int Difference((byte R, byte G, byte B) a, (byte R, byte G, byte B) b) =>
    Math.Abs(a.R - b.R) + Math.Abs(a.G - b.G) + Math.Abs(a.B - b.B);

static double Error(GateImage a, GateImage b)
{
    double sum = 0;
    for (int y = 0; y < a.Height; y++)
    {
        for (int x = 0; x < a.Width; x++)
        {
            sum += Difference(a[x, y], b[x, y]);
        }
    }
    return sum / (3.0 * a.PixelCount);
}

// mean absolute Laplacian of the brightness: how much fine detail there is
static double Detail(GateImage image)
{
    double sum = 0;
    for (int y = 1; y < image.Height - 1; y++)
    {
        for (int x = 1; x < image.Width - 1; x++)
        {
            double around = Luma(image, x - 1, y) + Luma(image, x + 1, y) + Luma(image, x, y - 1)
                + Luma(image, x, y + 1);
            sum += Math.Abs(4 * Luma(image, x, y) - around);
        }
    }
    return sum / image.PixelCount;
}

static double Luma(GateImage image, int x, int y)
{
    var p = image[x, y];
    return 0.2126 * p.R + 0.7152 * p.G + 0.0722 * p.B;
}
