#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// Compare native decodes with Chrome's decodeAudioData (tools/baselines/codecs/chrome) at the file's own rate.
//   dotnet run sketches/codec_compare.cs [-- filter]
using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json.Nodes;
using BdvEngine;

string root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../.."));
foreach (var cand in new[] { Directory.GetCurrentDirectory(), root }) if (File.Exists(Path.Combine(cand, "AGENTS.md"))) { root = cand; break; }
string dir = Path.Combine(root, "tools/baselines/codecs");
var index = JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "chrome/index.json")))!.AsObject();
string? filter = args.Length > 0 ? args[0] : null;
foreach (var (file, e) in index)
{
    if (filter != null && !file.Contains(filter)) continue;
    int sr0 = e!["nativeRate"]!.GetValue<int>();
    var rec = e["decodes"]![sr0.ToString()]!;
    if (rec["error"] != null) { Console.WriteLine($"{file}: chrome error"); continue; }
    int len = rec["length"]!.GetValue<int>(), ch = rec["channels"]!.GetValue<int>(), kept = rec["kept"]!.GetValue<int>();
    var raw = Gunzip(Path.Combine(dir, "chrome", $"{file}@{sr0}.f32.gz"));
    var bytes = File.ReadAllBytes(Path.Combine(dir, "files", file));
    DecodedAudio d;
    var sw = Stopwatch.StartNew();
    try { d = AudioCodecs.Decode(bytes, 1); }
    catch (Exception ex) { Console.WriteLine($"{file,-28} THREW {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}"); continue; }
    double ms = sw.Elapsed.TotalMilliseconds;
    double maxAbs = 0, sq = 0; long cnt = 0; int firstBad = -1;
    for (int c = 0; c < Math.Min(ch, d.Channels.Length); c++)
        for (int i = 0; i < Math.Min(kept, d.Frames); i++)
        {
            float cr = BitConverter.ToSingle(raw, (c * kept + i) * 4);
            float mine = d.Format == AudioFormat.Mp3 ? Math.Clamp(d.Channels[c][i], -1f, 1f) : d.Channels[c][i];
            double df = Math.Abs(cr - mine);
            if (df > maxAbs) maxAbs = df;
            if (df > 1e-3 && firstBad < 0) firstBad = i;
            sq += df * df; cnt++;
        }
    Console.WriteLine($"{file,-28} {sr0,5} ch {d.Channels.Length}/{ch} len {d.Frames}/{len} {(d.Frames == len ? "  " : "!!")} max {maxAbs:E2} rms {Math.Sqrt(sq / Math.Max(1, cnt)):E2} {(firstBad >= 0 ? $"firstBad@{firstBad}" : "")} {ms:F1} ms");
}

static byte[] Gunzip(string p)
{
    using var f = File.OpenRead(p); using var g = new GZipStream(f, CompressionMode.Decompress); using var m = new MemoryStream();
    g.CopyTo(m); return m.ToArray();
}
