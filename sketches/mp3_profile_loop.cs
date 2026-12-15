#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
#:property Configuration=Release
// Decodes a few MP3s in a loop for a sampling profiler (dotnet-trace).
using BdvEngine;
var files = args.Length > 0 ? args : new[] { "tools/baselines/codecs/files/real_demon_24k.mp3", "tools/baselines/codecs/files/real_nps_44k_joint_id3.mp3" };
var data = files.Select(File.ReadAllBytes).ToArray();
var end = DateTime.UtcNow.AddSeconds(12);
int n = 0;
while (DateTime.UtcNow < end) { foreach (var b in data) AudioCodecs.Decode(b, 1); n++; }
Console.WriteLine($"{n} loops");
