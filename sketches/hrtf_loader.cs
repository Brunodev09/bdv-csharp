#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// [dom-text] The HRTF database is built off the render thread when an AudioContext is created (Chrome's HRTFDatabaseLoader):
// times the context creation, the background build, and the first renders of an HRTF panner (silent until the database is
// there, then sound) on the loopback device — no window, no audible output.
//   dotnet run sketches/hrtf_loader.cs
using System.Diagnostics;
using BdvEngine;
using BdvEngine.WebAudio;

var dbType = typeof(AudioContext).Assembly.GetType("BdvEngine.WebAudio.Internal.HrtfDatabase")!;
var loaded = dbType.GetMethod("Loaded")!;
if (!AudioManager.InitLoopback(48000)) { Console.WriteLine("HRTF no loopback device"); return 1; }
var sw = Stopwatch.StartNew();
var ctx = new AudioContext();
double ctorMs = sw.Elapsed.TotalMilliseconds;
var p = ctx.createPanner(); p.panningModel = "HRTF"; p.positionX.value = 1;
var s = ctx.createOscillator(); s.connect(p); p.connect(ctx.destination); s.start();
// render right away: the first quanta come while the database may still be building
sw.Restart();
var first = AudioManager.RenderMix(0.02f);
double firstRenderMs = sw.Elapsed.TotalMilliseconds;
double firstPeak = first.Max(v => Math.Abs(v));
sw.Restart();
while (loaded.Invoke(null, new object[] { (float)ctx.sampleRate }) == null && sw.Elapsed.TotalSeconds < 10) Thread.Sleep(2);
double waitMs = sw.Elapsed.TotalMilliseconds;
var later = AudioManager.RenderMix(0.1f);
double laterPeak = later.Max(v => Math.Abs(v));
Console.WriteLine($"HRTF ctor {ctorMs:F1} ms · first 20 ms render {firstRenderMs:F1} ms (peak {firstPeak:F3}) · database ready {waitMs:F0} ms later · then peak {laterPeak:F3}");
bool ok = ctorMs < 50 && firstRenderMs < 50 && laterPeak > 0.01;
Console.WriteLine(ok ? "HRTF PASS — built off the render thread, panner sounds once it is ready" : "HRTF FAIL");
return ok ? 0 : 1;
