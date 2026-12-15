#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// decodeAudioData (BdvEngine.WebAudio) vs Chrome's decodeAudioData at every captured rate (tools/baselines/codecs/chrome).
//   dotnet run sketches/codec_compare_wa.cs [-- filter]
using System.IO.Compression;
using System.Text.Json.Nodes;
using BdvEngine.WebAudio;

string root = Directory.GetCurrentDirectory();
string dir = Path.Combine(root, "tools/baselines/codecs");
var index = JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "chrome/index.json")))!.AsObject();
string? filter = args.Length > 0 ? args[0] : null;
foreach (var (file, e) in index)
{
    if (filter != null && !file.Contains(filter)) continue;
    var bytes = File.ReadAllBytes(Path.Combine(dir, "files", file));
    foreach (var (rateS, rec) in e!["decodes"]!.AsObject())
    {
        if (rec!["error"] != null) continue;
        int rate = int.Parse(rateS), len = rec["length"]!.GetValue<int>(), ch = rec["channels"]!.GetValue<int>(), kept = rec["kept"]!.GetValue<int>();
        var raw = Gunzip(Path.Combine(dir, "chrome", $"{file}@{rate}.f32.gz"));
        AudioBuffer b;
        try { b = new OfflineAudioContext(1, 1, rate).decodeAudioData(bytes).Result; }
        catch (Exception ex) { Console.WriteLine($"{file} @{rate} THREW {ex.Message}"); continue; }
        double maxAbs = 0, sq = 0; long n = 0; int firstBad = -1;
        for (int c = 0; c < Math.Min(ch, b.numberOfChannels); c++)
        {
            var d = b.getChannelData(c).array;
            for (int i = 0; i < Math.Min(kept, d.Length); i++)
            {
                double df = Math.Abs(BitConverter.ToSingle(raw, (c * kept + i) * 4) - d[i]);
                if (df > maxAbs) maxAbs = df;
                if (df > 1e-4 && firstBad < 0) firstBad = i;
                sq += df * df; n++;
            }
        }
        Console.WriteLine($"{file,-28} @{rate,-5} len {b.length}/{len} {(b.length == len ? "  " : "!!")} max {maxAbs:E2} rms {Math.Sqrt(sq / Math.Max(1, n)):E2} {(firstBad >= 0 ? "firstBad@" + firstBad : "")}");
    }
}
static byte[] Gunzip(string p) { using var f = File.OpenRead(p); using var g = new GZipStream(f, CompressionMode.Decompress); using var m = new MemoryStream(); g.CopyTo(m); return m.ToArray(); }
