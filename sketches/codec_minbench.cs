#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
#:property Configuration=Release
// Min-of-N native decode time for a few representative files (robust to a busy machine).
//   dotnet run -c Release sketches/codec_minbench.cs
using System.Diagnostics;
using BdvEngine;
string dir = "tools/baselines/codecs/files";
if (Environment.GetEnvironmentVariable("MINPART") is string mp) AudioCodecs.MinFramesPerPart = int.Parse(mp);
if (Environment.GetEnvironmentVariable("MINVPART") is string vp) AudioCodecs.MinVorbisFramesPerPart = int.Parse(vp);
var names = new[] { "real_demon_24k.mp3", "real_angel_24k.mp3", "real_sfx_32k_stereo.mp3", "real_nps_44k_joint_id3.mp3", "m1_44k_joint_res.mp3", "real_bsb_48k_mono.ogg", "real_bsb_48k_stereo.ogg" };
// warm up: tiered JIT reaches optimized code before timing (Chrome's decoders are ahead-of-time compiled)
for (int w = 0; w < 40; w++) foreach (var f in names) AudioCodecs.Decode(File.ReadAllBytes(Path.Combine(dir, f)), 1);
foreach (var f in new[] { "real_demon_24k.mp3", "real_angel_24k.mp3", "real_sfx_32k_stereo.mp3", "real_nps_44k_joint_id3.mp3", "m1_44k_joint_res.mp3", "real_bsb_48k_mono.ogg", "real_bsb_48k_stereo.ogg" })
{
    var b = File.ReadAllBytes(Path.Combine(dir, f));
    double best = double.MaxValue, sec = 0;
    for (int i = 0; i < 30; i++) { var sw = Stopwatch.StartNew(); var d = AudioCodecs.Decode(b, 1); best = Math.Min(best, sw.Elapsed.TotalMilliseconds); sec = d.Seconds; }
    double bestP = double.MaxValue;
    for (int i = 0; i < 10; i++) { var sw = Stopwatch.StartNew(); AudioCodecs.Decode(b, 0); bestP = Math.Min(bestP, sw.Elapsed.TotalMilliseconds); }
    Console.WriteLine($"{f,-28} {sec,6:F2} s audio: {best,7:F2} ms single-thread ({sec * 1000 / best,5:F0}x realtime), {bestP,7:F2} ms auto-threaded");
}
