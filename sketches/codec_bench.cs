#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
#:property Configuration=Release
// Decode the whole MALLEUS corpus natively and compare with Chrome's stats (tools/baselines/codecs/chrome_corpus.json):
// lengths, peaks, energy; timing per format vs Chrome's decodeAudioData time.
//   dotnet run -c Release sketches/codec_bench.cs [-- threads]
using System.Diagnostics;
using System.Text.Json.Nodes;
using BdvEngine;

var corpus = JsonNode.Parse(File.ReadAllText("tools/baselines/codecs/chrome_corpus.json"))!;
string root = corpus["root"]!.GetValue<string>();
int threads = args.Length > 0 ? int.Parse(args[0]) : 1;
#if DEBUG
Console.WriteLine("(Debug build)");
#else
Console.WriteLine("(Release build)");
#endif
var files = corpus["files"]!.AsObject().ToList();
// warm up the JIT
foreach (var (f, _) in files.Take(20)) AudioCodecs.Decode(File.ReadAllBytes(Path.Combine(root, f)), threads);
var data = files.Select(kv => (kv.Key, File.ReadAllBytes(Path.Combine(root, kv.Key)), kv.Value!)).ToList();
double mine = 0, chrome = 0, audioSec = 0; int bad = 0, n = 0; double worstPeak = 0, worstEnergy = 0; string worstF = "";
var byFmt = new Dictionary<string, (double mine, double chrome, double sec, int n)>();
long alloc0 = GC.GetAllocatedBytesForCurrentThread();
foreach (var (f, bytes, c) in data)
{
    if (c["error"] != null) continue;
    var sw = Stopwatch.StartNew();
    var d = AudioCodecs.Decode(bytes, threads);
    double ms = sw.Elapsed.TotalMilliseconds;
    n++;
    int len = c["length"]!.GetValue<int>();
    if (d.Frames != len) { bad++; Console.WriteLine($"LENGTH {f}: {d.Frames} vs {len}"); continue; }
    for (int ch = 0; ch < d.Channels.Length; ch++)
    {
        double pk = 0, ss = 0;
        bool clamp = d.Format == AudioFormat.Mp3;
        foreach (var v0 in d.Channels[ch]) { float v = clamp ? Math.Clamp(v0, -1f, 1f) : v0; pk = Math.Max(pk, Math.Abs(v)); ss += v * v; }
        double cp = c["peak"]![ch]!.GetValue<double>(), cs = c["sumSq"]![ch]!.GetValue<double>();
        double ep = Math.Abs(pk - cp), ee = Math.Abs(ss - cs) / Math.Max(1e-9, cs);
        if (ep > worstPeak) { worstPeak = ep; worstF = f; }
        if (ep > 1e-5 || ee > 1e-5) Console.WriteLine($"  MISMATCH {f} ch{ch}: peak {pk:F6} vs {cp:F6}, energy rel {ee:E2}, {d.SampleRate} Hz {d.Channels.Length} ch");
        worstEnergy = Math.Max(worstEnergy, ee);
    }
    string fmt = Path.GetExtension(f);
    var e = byFmt.GetValueOrDefault(fmt);
    byFmt[fmt] = (e.mine + ms, e.chrome + c["ms"]!.GetValue<double>(), e.sec + d.Seconds, e.n + 1);
    mine += ms; chrome += c["ms"]!.GetValue<double>(); audioSec += d.Seconds;
}
long alloc = GC.GetAllocatedBytesForCurrentThread() - alloc0;
Console.WriteLine($"{n} files, {audioSec:F0} s of audio; length mismatches {bad}; worst |Δpeak| {worstPeak:E2} ({worstF}); worst energy rel {worstEnergy:E2}");
foreach (var (fmt, e) in byFmt) Console.WriteLine($"  {fmt}: {e.n} files, {e.sec:F0} s audio: native {e.mine:F0} ms vs Chrome {e.chrome:F0} ms  ({e.chrome / e.mine:F2}x)  {e.sec / (e.mine / 1000):F0}x realtime");
Console.WriteLine($"total native {mine:F0} ms vs Chrome {chrome:F0} ms; allocated {alloc / 1048576.0:F0} MB (output arrays {audioSec * 0 :F0})");
// a loader decoding many files at once: one file per thread (how AudioManager.LoadAsync calls overlap)
{
    var list = data.Where(t => t.Item3["error"] == null).Select(t => t.Item2).ToArray();
    var sw = Stopwatch.StartNew();
    Parallel.ForEach(list, b => AudioCodecs.Decode(b, 1));
    Console.WriteLine($"whole corpus, files decoded in parallel ({Environment.ProcessorCount} cores): {sw.Elapsed.TotalMilliseconds:F0} ms wall");
}
