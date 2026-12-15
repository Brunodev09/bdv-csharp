#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// Live AudioContext through the engine's OpenAL output, measured silently on OpenAL Soft's loopback device:
// the mix RenderMix pulls must equal an OfflineAudioContext render of the same graph.
//   dotnet run sketches/webaudio_live.cs
using BdvEngine;
using BdvEngine.WebAudio;

if (!AudioManager.InitLoopback(48000)) { Console.WriteLine("LIVE no loopback device"); return; }
var ctx = new AudioContext();
Console.WriteLine(ctx.Describe());
Console.WriteLine($"state {ctx.state} sampleRate {ctx.sampleRate} currentTime {ctx.currentTime} baseLatency {ctx.baseLatency * 1000:F1} ms");

int ended = 0;
void Build(BaseAudioContext c, double t0)
{
    var o = c.createOscillator(); o.type = "sawtooth"; o.frequency.value = 220;
    var f = c.createBiquadFilter(); f.frequency.value = 1500;
    var g = c.createGain(); g.gain.setValueAtTime(0, t0); g.gain.linearRampToValueAtTime(0.3, t0 + 0.1); g.gain.setTargetAtTime(0, t0 + 0.4, 0.05);
    var p = c.createStereoPanner(); p.pan.value = -0.3;
    o.connect(f).connect(g).connect(p).connect(c.destination);
    o.start(t0); o.stop(t0 + 0.7);
    o.onended = () => ended++;
}
Build(ctx, 0.05);
var mix = AudioManager.RenderMix(1.0f);
Console.WriteLine($"after RenderMix(1 s): currentTime {ctx.currentTime:F4} ended {ended} | {ctx.Describe()}");

var oc = new OfflineAudioContext(2, 48000, 48000);
Build(oc, 0.05);
var off = oc.startRendering().Result;
var L = off.GetChannelArray(0); var R = off.GetChannelArray(1);
// best alignment (OpenAL may add a fixed delay)
int bestLag = 0; double bestErr = double.MaxValue;
for (int lag = -64; lag <= 1024; lag++)
{
    double e = 0; int n = 0;
    for (int i = 4800; i < 40000; i += 7)
    {
        int j = i + lag; if (j < 0 || j >= mix.Length / 2) continue;
        e += Math.Abs(mix[j * 2] - L[i]) + Math.Abs(mix[j * 2 + 1] - R[i]); n++;
    }
    e /= Math.Max(1, n);
    if (e < bestErr) { bestErr = e; bestLag = lag; }
}
double maxD = 0, peak = 0;
for (int i = 0; i + bestLag < mix.Length / 2 && i < 48000; i++)
{
    int j = i + bestLag; if (j < 0) continue;
    maxD = Math.Max(maxD, Math.Max(Math.Abs(mix[j * 2] - L[i]), Math.Abs(mix[j * 2 + 1] - R[i])));
    peak = Math.Max(peak, Math.Abs(L[i]));
}
Console.WriteLine($"LIVE lag {bestLag} frames  max|Δ| vs offline {maxD:E2}  peak {peak:F3}  ended {ended}");

// suspend / resume
ctx.suspend();
double t1 = ctx.currentTime;
var quiet = AudioManager.RenderMix(0.2f);
double qmax = quiet.Max(Math.Abs);
Console.WriteLine($"SUSPEND currentTime {t1:F4} -> {ctx.currentTime:F4}  output peak {qmax:E2}  state {ctx.state}");
ctx.resume();
AudioManager.RenderMix(0.1f);
Console.WriteLine($"RESUME currentTime {ctx.currentTime:F4} state {ctx.state}");
ctx.close();
Console.WriteLine($"CLOSED state {ctx.state}");
AudioManager.Shutdown();
