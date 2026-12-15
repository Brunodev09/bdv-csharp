#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// WebAudio performance (CPU time, so a busy machine doesn't inflate it): Delvehold trace replays, many scheduled
// notes, a convolver-heavy bus, and the cost per quantum of a pending voice.
//   dotnet run sketches/webaudio_bench.cs            (Debug — what most runs use)
//   dotnet run -c Release sketches/webaudio_bench.cs
using System.Diagnostics;
using BdvEngine.WebAudio;
using BdvEngine.WebAudio.Dev;

var proc = Process.GetCurrentProcess();
double Cpu(Action a, int reps = 3)
{
    double best = double.MaxValue;
    for (int r = 0; r < reps; r++)
    {
        proc.Refresh(); var t0 = proc.TotalProcessorTime;
        a();
        proc.Refresh(); best = Math.Min(best, (proc.TotalProcessorTime - t0).TotalMilliseconds);
    }
    return best;
}
var dbg = (DebuggableAttribute?)Attribute.GetCustomAttribute(typeof(AudioNode).Assembly, typeof(DebuggableAttribute));
Console.WriteLine($"engine JIT-optimised: {!(dbg?.IsJITOptimizerDisabled ?? false)}   vDSP: {WebAudioDsp.AccelerateAvailable}");
var argl = args.ToList();
bool prof = argl.Remove("--profile");
WebAudioDsp.Profile = prof;
string only = argl.FirstOrDefault() ?? "";
void Prof() { if (!prof) return; foreach (var (type, ms, calls) in WebAudioDsp.TakeProfile().Take(8)) Console.WriteLine($"      {type,-24} {ms,8:F1} ms  {calls,8} calls  {ms * 1e6 / Math.Max(1, calls),7:F0} ns/call"); }

if (only == "" || only == "traces")
{
    double audio = 0, cpu = 0;
    foreach (var name in WebAudioTrace.List("tools/baselines/webaudio/delvehold"))
    {
        var t = WebAudioTrace.Load("tools/baselines/webaudio/delvehold", name);
        double ms = Cpu(() => t.Replay(), 2);
        audio += t.Length / t.SampleRate; cpu += ms;
        Console.WriteLine($"  {name,-22} {t.Length / t.SampleRate,5:F2} s audio  {ms,8:F0} ms cpu  ({ms / 10 / (t.Length / t.SampleRate):F1}% of real time)");
    }
    Console.WriteLine($"delvehold traces: {audio:F1} s audio in {cpu / 1000:F2} s cpu  ({cpu / 10 / audio:F1}% of real time)");
    Prof();
}
if (only == "" || only == "pending")
{
    foreach (int voices in new[] { 1000 })
    {
        OfflineAudioContext? oc = null;
        double build = Cpu(() =>
        {
            oc = new OfflineAudioContext(2, 48000 * 4, 48000);
            var bus = oc.createGain(); bus.connect(oc.destination);
            var buf = oc.createBuffer(1, 480, 48000);
            for (int i = 0; i < voices; i++)
            {
                var s = oc.createBufferSource(); s.buffer = buf;
                var f = oc.createBiquadFilter(); var g = oc.createGain(); var p = oc.createStereoPanner();
                g.gain.setValueAtTime(0.5, i * 0.0038 + 0.005); g.gain.linearRampToValueAtTime(0, i * 0.0038 + 0.009);
                s.connect(f); f.connect(g); g.connect(p); p.connect(bus);
                s.start(i * 0.0038);
            }
        }, 1);
        double render = Cpu(() => oc!.startRendering(), 1);
        Console.WriteLine($"{voices} scheduled notes (src→biquad→gain(automated)→panner), 4 s: build {build:F0} ms + render {render:F0} ms cpu");
        Prof();
        // the same chains all waiting past the end: the pure cost of a pending voice per quantum
        var idle = new OfflineAudioContext(2, 48000 * 4, 48000);
        var ibus = idle.createGain(); ibus.connect(idle.destination);
        var ibuf = idle.createBuffer(1, 480, 48000);
        for (int i = 0; i < voices; i++)
        {
            var s = idle.createBufferSource(); s.buffer = ibuf;
            var f = idle.createBiquadFilter(); var g = idle.createGain(); var p = idle.createStereoPanner();
            g.gain.setValueAtTime(0.5, 10 + i * 0.0038); g.gain.linearRampToValueAtTime(0, 10.01 + i * 0.0038);
            s.connect(f); f.connect(g); g.connect(p); p.connect(ibus);
            s.start(10 + i * 0.0038);
        }
        double idleMs = Cpu(() => idle.startRendering(), 1);
        Console.WriteLine($"{voices} pending chains (start after the end), 4 s: {idleMs:F0} ms cpu = {idleMs * 1e6 / voices / 1500:F0} ns per voice per quantum");
    }
}
if (only == "" || only == "verb")
{
    // the live Delvehold bus at 48 kHz: 3 stereo convolvers (cathedral 5 s, cave 3.6 s, field 1.4 s) + compressor + analyser
    int sr = 48000;
    var irs = new List<float[][]>();
    var rnd = new Random(1);
    foreach (double secs in new[] { 5.0, 3.6, 1.4 })
    {
        var chans = new float[2][];
        for (int c = 0; c < 2; c++) { var d = chans[c] = new float[(int)(secs * sr)]; for (int i = 0; i < d.Length; i++) d[i] = (float)((rnd.NextDouble() * 2 - 1) * Math.Exp(-6.9 * i / (secs * sr))); }
        irs.Add(chans);
    }
    double build = 0, render = 0;
    for (int rep = 0; rep < 2; rep++)
    {
        OfflineAudioContext? oc = null;
        double b = Cpu(() =>
        {
            oc = new OfflineAudioContext(2, sr * 2, sr);
            var comp = oc.createDynamicsCompressor(); var an = oc.createAnalyser();
            comp.connect(an); an.connect(oc.destination);
            foreach (var chans in irs)
            {
                var ir = oc.createBuffer(2, chans[0].Length, sr);
                for (int c = 0; c < 2; c++) ir.copyToChannel(chans[c], c);
                var conv = oc.createConvolver(); conv.buffer = ir;
                var src = oc.createOscillator(); var p = oc.createStereoPanner(); p.pan.value = 0.3;
                src.connect(p).connect(conv).connect(comp); src.start();
            }
        }, 1);
        double r = Cpu(() => oc!.startRendering(), 1);
        if (rep == 0 || b + r < build + render) { build = b; render = r; }
    }
    Console.WriteLine($"3 stereo reverbs (10 s of IR) + compressor + analyser, 2 s @48k: build {build:F0} ms + render {render:F0} ms cpu ({render / 20:F1}% of real time)");
    Prof();
}
