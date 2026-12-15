#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// Loudness report of a recorded game session — what a player actually heard, measured.
//
//   BDV_AUDIO_CAPTURE=/abs/session.wav dotnet run --project <game> -- --mute --dbg "…; quit"   # record (silently)
//   dotnet run sketches/audio_report.cs -- /abs/session.wav [--seg 10] [--sheet /abs/sheet.png] [--marks "0:boot,12:map"]
//
// Prints the whole session's integrated loudness (BS.1770 LUFS), true peak, loudness range (short-term 10th..95th
// percentile, EBU R128 LRA style), then per segment: integrated / short-term max / momentary max loudness, sample and
// true peak, band balance — and warns about clipping, near-full-scale peaks and long silences. The sheet shows each
// segment's waveform and spectrogram (engine AudioAnalysis.SaveSheet). Generic: any game's BDV_AUDIO_CAPTURE output.
using BdvEngine;
using System.Globalization;

CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
var argv = args.ToList();
if (argv.Count == 0 || argv[0].StartsWith("--")) { Console.WriteLine("usage: audio_report.cs <session.wav> [--seg 10] [--sheet out.png] [--marks \"0:boot,12:map\"]"); return 2; }
string path = argv[0];
float seg = 10f; string? sheet = null; var marks = new SortedDictionary<float, string>();
for (int i = 1; i < argv.Count; i++)
{
    if (argv[i] == "--seg" && i + 1 < argv.Count) seg = float.Parse(argv[++i], CultureInfo.InvariantCulture);
    else if (argv[i] == "--sheet" && i + 1 < argv.Count) sheet = argv[++i];
    else if (argv[i] == "--marks" && i + 1 < argv.Count)
        foreach (var m in argv[++i].Split(',', StringSplitOptions.RemoveEmptyEntries))
        { var kv = m.Split(':', 2); marks[float.Parse(kv[0], CultureInfo.InvariantCulture)] = kv.Length > 1 ? kv[1] : ""; }
}

var s = Sound.FromWav(path);
float Db(double x) => (float)(20 * Math.Log10(Math.Max(1e-12, x)));
Sound Slice(Sound src, float t0, float t1)
{
    int ch = src.Channels, a = Math.Clamp((int)(t0 * src.SampleRate), 0, src.Frames), b = Math.Clamp((int)(t1 * src.SampleRate), a, src.Frames);
    var x = new float[(b - a) * ch];
    Array.Copy(src.Samples, a * ch, x, 0, x.Length);
    return new Sound(x, src.SampleRate, ch);
}

var st = AudioAnalysis.LoudnessCurve(s, 3f, 0.1f).Where(v => v > -70).OrderBy(v => v).ToArray();
float P(float q) => st.Length == 0 ? -200 : st[Math.Clamp((int)(q * (st.Length - 1)), 0, st.Length - 1)];
Console.WriteLine($"{Path.GetFileName(path)}: {s.Duration:F1} s, {s.Channels} ch @ {s.SampleRate} Hz");
Console.WriteLine($"  integrated {AudioAnalysis.Loudness(s):F1} LUFS   short-term max {AudioAnalysis.ShortTermMax(s):F1}   momentary max {AudioAnalysis.MomentaryMax(s):F1}   " +
                  $"LRA {P(0.95f) - P(0.10f):F1} LU   sample peak {Db(s.Peak):F1} dBFS   true peak {AudioAnalysis.TruePeakDb(s):F1} dBTP");
int clipped = s.Samples.Count(v => MathF.Abs(v) >= 0.999f);
if (clipped > 0) Console.WriteLine($"  WARN {clipped} clipped samples");
Console.WriteLine($"  {"segment",-16} {"lufs",6} {"stmax",6} {"mmax",6} {"peak",6} {"tp",6}   bands <250/250-2k/2-6k/>6k");
var labels = new List<string>(); var cells = new List<Sound>();
for (float t = 0; t < s.Duration - 0.05f; t += seg)
{
    var c = Slice(s, t, Math.Min(s.Duration, t + seg));
    string mark = string.Join(" ", marks.Where(m => m.Key >= t && m.Key < t + seg).Select(m => m.Value));
    string name = $"{t:F0}-{Math.Min(s.Duration, t + seg):F0}s";
    float lufs = AudioAnalysis.Loudness(c), stm = AudioAnalysis.ShortTermMax(c), mm = AudioAnalysis.MomentaryMax(c), tp = AudioAnalysis.TruePeakDb(c);
    int B(float lo, float hi) => (int)MathF.Round(AudioAnalysis.BandEnergy(c, lo, hi) * 100);
    Console.WriteLine($"  {name,-16} {lufs,6:F1} {stm,6:F1} {mm,6:F1} {Db(c.Peak),6:F1} {tp,6:F1}   {B(0, 250),3} {B(250, 2000),3} {B(2000, 6000),3} {B(6000, 24000),3}  {mark}" +
                      (tp > -1 ? "  WARN true peak above -1 dBTP" : "") + (lufs < -60 ? "  (silent)" : ""));
    labels.Add($"{name} {lufs:F0}LUFS {mark}".Trim()); cells.Add(c);
}
if (sheet != null) { AudioAnalysis.SaveSheet(sheet, labels, cells, 3, 420, 200); Console.WriteLine($"  sheet -> {sheet}"); }
return 0;
