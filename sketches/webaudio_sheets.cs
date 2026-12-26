#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// Contact sheets (waveform + spectrogram) of Chrome's renders next to BdvEngine.WebAudio's, for the dev-hub feed:
//   dotnet run sketches/webaudio_sheets.cs [-- outDir]
// Writes ts_<trace>.png (Chrome L/R), cs_<trace>.png (C# L/R) and diff_<trace>.png (|C# − Chrome| × 1e5).
using BdvEngine;
using BdvEngine.WebAudio.Dev;

string outDir = args.Length > 0
    ? args[0]
    : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
        + "/Desktop/Work/bdv-architect/delvehold/shots/engine-webaudio";
Directory.CreateDirectory(outDir);
foreach (var dir in new[] { "tools/baselines/webaudio/delvehold", "tools/baselines/webaudio/ref" })
foreach (var name in WebAudioTrace.List(dir))
{
    if (dir.EndsWith("ref") && !(name.StartsWith("osc_saw") || name.StartsWith("conv_long") || name.StartsWith("biquad_lfo") || name.StartsWith("comp_delvehold"))) continue;
    var t = WebAudioTrace.Load(dir, name);
    var r = t.Replay();
    int sr = (int)t.SampleRate, n = t.Length;
    Sound Ch(float[] a) => new Sound(a, sr, 1);
    var chrome = Enumerable.Range(0, t.Channels).Select(c => t.ChromeOutput.AsSpan(c * n, n).ToArray()).ToArray();
    string[] lr = t.Channels == 2 ? new[] { "L", "R" } : new[] { "mono" };
    AudioAnalysis.SaveSheet(Path.Combine(outDir, $"ts_{name}.png"), chrome.Select((c, i) => ($"Chrome {name} {lr[i]}", Ch(c))).ToList(), 2, 640, 240);
    AudioAnalysis.SaveSheet(Path.Combine(outDir, $"cs_{name}.png"), r.Output.Select((c, i) => ($"C# {name} {lr[i]}", Ch(c))).ToList(), 2, 640, 240);
    var diff = r.Output.Select((c, ch) => c.Select((v, i) => (float)((v - chrome[ch][i]) * 1e5)).ToArray()).ToArray();
    AudioAnalysis.SaveSheet(Path.Combine(outDir, $"diff_{name}.png"), diff.Select((c, i) => ($"(C# - Chrome) x1e5 {lr[i]}  max {r.MaxAbs:E1}", Ch(c))).ToList(), 2, 640, 240);
    Console.WriteLine(r);
}
