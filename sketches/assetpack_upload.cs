#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// [wyrdmark-assets] Texture-array upload memory probe: WYRDMARK's 982-layer swatch array (port-assets raw .bin) uploaded layer
// by layer; prints the process footprint before / after the uploads, after the mip build and over the first frames.
//   dotnet run -c Release sketches/assetpack_upload.cs -- --exit-after 40 [--nomips] [--whole]
using System.Numerics;
using BdvEngine;

var cli = Environment.GetCommandLineArgs();
string? Arg(string k) { int i = Array.IndexOf(cli, k); return i >= 0 && i + 1 < cli.Length ? cli[i + 1] : null; }
string root = Arg("--assets") ?? Path.Combine(Environment.GetEnvironmentVariable("HOME")!, "Desktop/Work/bdv-architect/wyrdmark/port-assets");
bool mips = !cli.Contains("--nomips"), whole = cli.Contains("--whole");
int frame = 0; long peak0 = 0;
static void Mem(string at) => Console.WriteLine($"[upload-mem] {at}: footprint {ProcessMemory.PhysFootprint / 1048576} MB, peak {ProcessMemory.PhysFootprintPeak / 1048576} MB");
Sketch.Run(
    setup: w =>
    {
        var raw = File.ReadAllBytes(Directory.GetFiles(Path.Combine(root, "tex/swatches"), "swatches_rgba8.*.bin")[0]);
        int layers = raw.Length / (64 * 64 * 4);
        Mem($"before ({layers} layers, {raw.Length >> 20} MB raw)");
        peak0 = ProcessMemory.PhysFootprintPeak;
        var t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        var sw = Texture.CreateArray("probe_swatches", 64, 64, layers, new TextureOptions { Srgb = true, Smooth = true, Mipmaps = mips, Wrap = TextureWrap.Repeat, Anisotropy = 4 }, register: false);
        if (whole) sw.SetLayers(0, layers, raw, regenerateMipmaps: mips);
        else for (int l = 0; l < layers; l++) sw.SetLayer(l, raw.AsSpan(l * 64 * 64 * 4, 64 * 64 * 4), regenerateMipmaps: mips && l == layers - 1);
        Console.WriteLine($"[upload] {layers} layers queued in {System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds:F1} ms");
        Mem("after uploads (before first submit)");
        var m = Materials.New("probe", Color.White);
        m.Set("u_layers", sw);
        w.Add(Primitives.Plane(2)).Material(m);
        w.Camera.Position = new Vector3(0, 3, 3); w.Camera.Target = Vector3.Zero;
    },
    update: (w, dt) =>
    {
        frame++;
        if (frame is 1 or 2 or 3 or 10 or 30) Mem($"frame {frame}");
        if (frame == 30) Console.WriteLine($"UPLOADPEAK {(ProcessMemory.PhysFootprintPeak - peak0) / 1048576}");
    },
    title: "swatch upload probe");
