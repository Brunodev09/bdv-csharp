#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
#:property Configuration=Release
// CPU per second of audio: N moving HRTF voices through the native SpatialAudio mixer (with a church zone, distance, air,
// occlusion filters, resampling), then the same voices through BdvEngine.WebAudio's Chrome-identical HRTF PannerNode.
// Real Chrome on the same scene: node tools/baselines/webaudio/bench_chrome_hrtf.mjs
//   dotnet run -c Release sketches/spatial_bench.cs
using System.Diagnostics;
using System.Numerics;
using BdvEngine;
using BdvEngine.WebAudio;
const int SR = 48000;
foreach (int voices in new[] { 16, 64 })
{
var m = SpatialAudio.CreateOffline(SR); m.ListenerFromAudioManager = false; m.SetListener(Vector3.Zero, -Vector3.UnitZ, Vector3.UnitY);
m.AddZone(ReverbZone.Church(new Vector3(0, 0, -10), new Vector3(10, 5, 10)));
var noise = new float[SR * 2]; var rng = new Random(5); for (int i = 0; i < noise.Length; i++) noise[i] = (float)(rng.NextDouble() * 2 - 1) * 0.1f;
var clip = new SpatialClip(noise, SR);
Vector3 Dir(float az, float el, float d) { float a = az * MathF.PI / 180, e = el * MathF.PI / 180; return new Vector3(d * MathF.Sin(a) * MathF.Cos(e), d * MathF.Sin(e), -d * MathF.Cos(a) * MathF.Cos(e)); }
var hs = new SpatialSound[voices];
for (int i = 0; i < voices; i++) hs[i] = m.Play(clip, Dir(i * 5.6f, (i % 9) * 10 - 40, 3 + i % 7), new SpatialSettings { MaxDistance = 200 }, loop: true);
var block = new float[256];
for (int b = 0; b < 400; b++) m.Render(block);
double best = 1e9;
for (int rep = 0; rep < 3; rep++)
{
    var sw = Stopwatch.StartNew(); int blocks = SR * 2 / 128;
    for (int b = 0; b < blocks; b++) { if ((b & 1) == 0) for (int i = 0; i < voices; i++) hs[i].SetPosition(Dir(i * 5.6f + b * 0.3f, (i % 9) * 10 - 40, 3 + i % 7)); m.Render(block); }
    best = Math.Min(best, sw.Elapsed.TotalMilliseconds / 2);
}
Console.WriteLine($"{voices} moving HRTF voices: {best:F1} ms CPU per second of audio ({best / 10:F1}% of a core)");
}
foreach (int voices in new[] { 16, 64 })
{
    double best = 1e9;
    for (int rep = 0; rep < 3; rep++)
    {
        int n = SR * 2;
        var oc = new OfflineAudioContext(2, n, SR);
        var buf = oc.createBuffer(1, n, SR); var d = buf.getChannelData(0).array; var rng = new Random(5); for (int i = 0; i < n; i++) d[i] = (float)(rng.NextDouble() * 2 - 1) * 0.1f;
        for (int v = 0; v < voices; v++)
        {
            var s = oc.createBufferSource(); s.buffer = buf;
            var p = oc.createPanner(); p.panningModel = "HRTF";
            for (int q = 0; q < n / 256; q++) { double t = q * 256.0 / SR, a = (v * 5.6 + q * 0.3) * Math.PI / 180; p.positionX.setValueAtTime(3 * Math.Sin(a), t); p.positionZ.setValueAtTime(-3 * Math.Cos(a), t); }
            s.connect(p).connect(oc.destination); s.start(0);
        }
        var sw = Stopwatch.StartNew();
        oc.startRendering().Wait();
        best = Math.Min(best, sw.Elapsed.TotalMilliseconds / 2);
    }
    Console.WriteLine($"Chrome's HRTF algorithm (BdvEngine.WebAudio, vDSP FFT): {voices} moving voices: {best:F1} ms CPU per second of audio");
}
