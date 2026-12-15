#:project GateKit/GateKit.csproj
// [malleus-perf] Mesh memory (docs/native/perf.md "Mesh memory"): compact GPU vertex layouts (Mesh.GpuFormat) and the CPU copy
// released after the upload (Mesh.CpuCopy), read back from the GPU on demand. Scene: sketches/meshmemory_gate.cs.
//
//   dotnet run tools/check_meshmemory.cs            (GL; BDV_GATE_BACKEND=webgpu or -- --webgpu for WebGPU)
//
// Checks: the compact formats render what float32 renders (a few grey levels at most, on a handful of pixels); they take
// the expected strides (24 B lit, 20 B with 8-bit normals, 40 B-class coloured with packed data); released copies are gone
// after the upload and read back exactly (positions, indices) or within the format's bound (normals, uvs, colours);
// UpdateVertexData on a released compact mesh works (float32 + a kept copy from then on).
using GateKit;

string be = Gate.Backend;
Gate.TimeoutSeconds = 900;
(string png, string log) Shot(string format, string cpu)
{
    string png = Gate.TempFile($"meshmemory_{format}_{cpu}.png");
    var log = Gate.RunSketchOn(be, "sketches/meshmemory_gate.cs", "--shot", png, "--size", "640x360", "--dpr", "1", "--frames", "12", "--nostats", "--format", format, "--cpu", cpu);
    return (png, log);
}

var (refPng, refLog) = Shot("float32", "keep");
var (cPng, cLog) = Shot("compact", "release");
var (c8Png, c8Log) = Shot("compact8", "release");
var refIm = GateImage.Load(refPng); var cIm = GateImage.Load(cPng); var c8Im = GateImage.Load(c8Png);

int Stride(string log, string name) => Gate.Int(log, $@"\[meshgate\] mesh {name} verts=\d+ gpuBytes=\d+ stride=(\d+)");
bool Released(string log, string name) => Gate.Text(log, $@"\[meshgate\] mesh {name} verts=\d+ gpuBytes=\d+ stride=\d+ released=(\w+)") == "True";
foreach (var (label, log) in new[] { ("float32", refLog), ("compact", cLog), ("compact8", c8Log) })
    Gate.Info($"{label}: strides sphere {Stride(log, "sphere")} B · tinted {Stride(log, "tinted")} B · bytes {Stride(log, "bytes")} B · " + Gate.Text(log, @"\[meshgate\] memory (.*)"));

Gate.Check("float32 layout: 32 B a lit vertex, 48 B coloured", Stride(refLog, "sphere") == 32 && Stride(refLog, "tinted") == 48 && Stride(refLog, "bytes") == 48,
    $"{Stride(refLog, "sphere")} / {Stride(refLog, "tinted")} / {Stride(refLog, "bytes")} B");
Gate.Check("compact: 24 B lit (snorm16 normal, unorm16 uv), bytes colours 28 B (unorm8), packed colours ≤ 40 B", Stride(cLog, "sphere") == 24 && Stride(cLog, "bytes") == 28 && Stride(cLog, "tinted") <= 40,
    $"{Stride(cLog, "sphere")} / {Stride(cLog, "tinted")} / {Stride(cLog, "bytes")} B");
Gate.Check("compact8: 20 B lit (snorm8 normal)", Stride(c8Log, "sphere") == 20, $"{Stride(c8Log, "sphere")} B");
Gate.Check("keep: copies kept; release: copies gone after the upload", !Released(refLog, "sphere") && Released(cLog, "sphere") && Released(cLog, "tinted"),
    $"keep released={Released(refLog, "sphere")}, release released={Released(cLog, "sphere")}/{Released(cLog, "tinted")}");

float RB(string log, string k) => Gate.Float(log, $@"\[meshgate\] readback .*{k}=([0-9.eE+-]+)");
Gate.Check("readback (float32 kept): exact", RB(refLog, "maxPos") == 0 && RB(refLog, "maxNrm") == 0 && RB(refLog, "maxUv") == 0 && RB(refLog, "maxCol") == 0 && Gate.Has(refLog, "idx=1"),
    Gate.Text(refLog, @"\[meshgate\] readback (.*)") ?? "?");
Gate.Check("readback (compact, released): positions + indices exact, normals ≤ 2e-5, uvs ≤ 1/8192, colours ≤ 1/2048 relative",
    RB(cLog, "maxPos") == 0 && RB(cLog, "maxNrm") <= 2e-5 && RB(cLog, "maxUv") <= 1.0 / 8192 && RB(cLog, "maxCol") <= 1.0 / 2048 && Gate.Has(cLog, "idx=1") && Gate.Int(cLog, @"readbacks=(\d+)") > 0,
    Gate.Text(cLog, @"\[meshgate\] readback (.*)") ?? "?");
Gate.Check("readback (compact8): normals ≤ 0.0045", RB(c8Log, "maxNrm") <= 0.0045 && Gate.Has(c8Log, "idx=1"), Gate.Text(c8Log, @"\[meshgate\] readback (.*)") ?? "?");
Gate.Check("UpdateVertexData on a released compact mesh: exact, float32 from then on", Gate.Has(cLog, "update ok=1") && Gate.Has(cLog, "update ok=1 err=0 released=False gpuBytes=53792"),
    Gate.Text(cLog, @"\[meshgate\] update (.*)") ?? "?");

int d1 = GateImage.CountDiffering(refIm, cIm, 2), d3 = GateImage.CountDiffering(refIm, cIm, 4);
int e1 = GateImage.CountDiffering(refIm, c8Im, 6);
Gate.Check("compact renders what float32 renders (≤ 0.5 % of pixels beyond 2 levels, none beyond 4)", d1 <= refIm.Width * refIm.Height / 200 && d3 == 0, $"{d1} px > 2 levels, {d3} px > 4");
Gate.Check("compact8 renders within 6 levels on ≥ 98 % of pixels (three's Int8 normals)", e1 <= refIm.Width * refIm.Height / 50, $"{e1} px > 6 levels");
return Gate.Report("MESHMEMORY PASS — compact vertex formats + released CPU copies", "MESHMEMORY FAIL");
