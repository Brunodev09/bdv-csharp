#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// Live AudioContext robustness on the REAL output device, silently (listener gain 0 and every graph ends in
// a gain-0 node): a game-like load — a continuous pad through a long reverb, short voices spawned from the
// main loop every frame, garbage for the GC, optional CPU burners — for N seconds, then the output's stats:
// underruns (silence the device had to play), quanta rendered inline by the device callback, the lowest
// buffer level seen, the adaptive target, and how far currentTime drifted from the wall clock.
//   dotnet run sketches/webaudio_live_stress.cs [-- --seconds 10] [--burn 8] [--hint interactive|balanced|playback]
using System.Diagnostics;
using BdvEngine;
using BdvEngine.WebAudio;

var argl = args.ToList();
string Arg(string name, string dflt) { int i = argl.IndexOf(name); return i >= 0 && i + 1 < argl.Count ? argl[i + 1] : dflt; }
double seconds = double.Parse(Arg("--seconds", "10"), System.Globalization.CultureInfo.InvariantCulture);
int burn = int.Parse(Arg("--burn", "0"));
string hint = Arg("--hint", "interactive");

AudioManager.ListenerGain = 0f;   // silent: never play anything audible on the speakers
if (!AudioManager.HasDevice) { Console.WriteLine("STRESS no audio device"); return; }
Console.WriteLine(AudioManager.Describe());
var ctx = new AudioContext(new AudioContextOptions { latencyHint = hint });
var mute = ctx.createGain(); mute.gain.value = 0; mute.connect(ctx.destination);

// a pad through a 2.5 s stereo reverb (the expensive node) — always running
var ir = ctx.createBuffer(2, (int)(2.5 * ctx.sampleRate), ctx.sampleRate);
var rnd = new Random(3);
for (int c = 0; c < 2; c++) { var d = ir.getChannelData(c).array; for (int i = 0; i < d.Length; i++) d[i] = (float)((rnd.NextDouble() * 2 - 1) * Math.Exp(-5.0 * i / d.Length)); }
var verb = ctx.createConvolver(); verb.buffer = ir; verb.connect(mute);
foreach (double f in new[] { 110.0, 164.8, 220.0 })
{
    var o = ctx.createOscillator(); o.type = "sawtooth"; o.frequency.value = f;
    var lp = ctx.createBiquadFilter(); lp.frequency.value = 900;
    o.connect(lp).connect(verb); lp.connect(mute); o.start();
}

var stop = false;
var burners = Enumerable.Range(0, burn).Select(_ => new Thread(() => { double x = 0; while (!Volatile.Read(ref stop)) x += Math.Sqrt(x + 1); }) { IsBackground = true }).ToList();
burners.ForEach(t => t.Start());

int spawned = 0, ended = 0;
var garbage = new List<byte[]>();
var sw = Stopwatch.StartNew();
double t0 = ctx.currentTime;
long frames = 0;
while (sw.Elapsed.TotalSeconds < seconds)
{
    // a game frame: a few short voices, some allocation, the engine's audio pump
    double now = ctx.currentTime;
    for (int k = 0; k < 3; k++)
    {
        var o = ctx.createOscillator(); o.frequency.value = 300 + 50 * k;
        var g = ctx.createGain(); g.gain.setValueAtTime(0, now + 0.02); g.gain.linearRampToValueAtTime(0.2, now + 0.03); g.gain.setTargetAtTime(0, now + 0.06, 0.02);
        var p = ctx.createStereoPanner(); p.pan.value = k - 1;
        o.connect(g).connect(p).connect(mute); p.connect(verb);
        o.start(now + 0.02); o.stop(now + 0.15);
        o.onended = () => ended++;
        spawned++;
    }
    for (int k = 0; k < 40; k++) garbage.Add(new byte[2048 + k * 64]);
    if (garbage.Count > 4000) garbage.Clear();
    AudioManager.Update();
    frames++;
    Thread.Sleep(16);
}
double wall = sw.Elapsed.TotalSeconds, adv = ctx.currentTime - t0;
Volatile.Write(ref stop, true);
for (int i = 0; i < 20; i++) { Thread.Sleep(16); AudioManager.Update(); }
Console.WriteLine(ctx.Describe());
Console.WriteLine($"STRESS {seconds:F0} s hint {hint} burners {burn} | frames {frames} voices {spawned} ended {ended} | rendered {adv:F3} s in {wall:F3} s wall " +
                  $"| underruns {ctx.Underruns} | gen0 GCs {GC.CollectionCount(0)} gen2 {GC.CollectionCount(2)}");
ctx.close();
AudioManager.Shutdown();
