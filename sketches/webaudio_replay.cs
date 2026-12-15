#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// Replay Chrome WebAudio traces (tools/baselines/webaudio/ref) against BdvEngine.WebAudio and print the parity.
//   dotnet run sketches/webaudio_replay.cs [-- name-filter] [--dir path]
using BdvEngine.WebAudio.Dev;

var cli = args.ToList();
string dir = "tools/baselines/webaudio/ref";
int di = cli.IndexOf("--dir");
if (di >= 0) { dir = cli[di + 1]; cli.RemoveRange(di, 2); }
bool noEnded = cli.Remove("--no-ended");
if (cli.Remove("--managed")) WebAudioDsp.UseAccelerate = false;
Console.WriteLine($"vDSP available {WebAudioDsp.AccelerateAvailable}, used {WebAudioDsp.UseAccelerate && WebAudioDsp.AccelerateAvailable}");
int repeat = 1;
int ri = cli.IndexOf("--repeat");
if (ri >= 0) { repeat = int.Parse(cli[ri + 1]); cli.RemoveRange(ri, 2); }
string? filter = cli.FirstOrDefault();
foreach (var name in WebAudioTrace.List(dir))
{
    if (filter != null && !name.Contains(filter)) continue;
    try
    {
        var t = WebAudioTrace.Load(dir, name);
        t.ReplayEndedHandlers = !noEnded;
        var r = t.Replay();
        for (int k = 1; k < repeat; k++) r = t.Replay();
        Console.WriteLine(r);
        foreach (var rd in r.Reads) Console.WriteLine("    " + rd);
    }
    catch (Exception e) { Console.WriteLine($"{name,-26} ERROR {e.GetType().Name}: {e.Message}\n{e.StackTrace}"); }
}
