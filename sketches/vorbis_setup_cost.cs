#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
#:property Configuration=Release
// Cost of a VorbisDecoder's header setup and of a Seek, vs a whole decode (sizes the parallel split).
using System.Diagnostics;
using BdvEngine;
var b = File.ReadAllBytes("tools/baselines/codecs/files/real_bsb_48k_stereo.ogg");
for (int w = 0; w < 30; w++) { using var d = new VorbisDecoder(b); d.Seek(d.Length / 2); AudioCodecs.Decode(b, 1); }
double ctor = 1e9, seek = 1e9;
for (int i = 0; i < 30; i++)
{
    var sw = Stopwatch.StartNew(); var d = new VorbisDecoder(b); ctor = Math.Min(ctor, sw.Elapsed.TotalMilliseconds);
    sw.Restart(); d.Seek(d.Length / 2); seek = Math.Min(seek, sw.Elapsed.TotalMilliseconds); d.Dispose();
}
Console.WriteLine($"ctor {ctor:F3} ms, seek {seek:F3} ms");
