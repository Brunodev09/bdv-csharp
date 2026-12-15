#:project GateKit/GateKit.csproj
#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// [wyrdmark-audio] WYRDMARK's engine additions to the native mixer: the master WaveShaper stage and post-pan sends
// (silent; offline renders of SpatialAudio, no device needed).
//
//   dotnet run -c Release tools/check_audio_wyrdmark.cs
//
//   1. The curve law = Chrome's WaveShaperDSPKernel::ProcessCurve (interpolated reads, end values beyond ±1, NaN → curve[0]).
//   2. Oversample 1 with WYRDMARK's soft clip: identity below the 0.8 knee (to float rounding) through a whole offline mixer.
//   3. Oversample 2 / 4: a 1 kHz tone at −20 dBFS passes within 0.05 dB (after the reported latency); a 7 kHz tone driven to
//      +6 dBFS into the clip folds back less aliasing (its 7th harmonic, 49 kHz, lands at 1 kHz at 48 kHz: energy 200 Hz–5 kHz)
//      than the plain curve.
//   4. 0 bytes allocated per block with the shaper on.
//   5. SpatialSettings.SendPanned: a hard-right mono voice's explicit send into a convolution zone reaches only the right
//      impulse channel (Web Audio: panner → send → convolver); a centred one reaches both at cos 45°; off = both at the send.
using System.Numerics;
using BdvEngine;

const int SR = 48000, B = SpatialAudio.BlockFrames;
int fails = 0;
void C(bool ok, string what, string detail) { Console.WriteLine($"  {(ok ? "ok  " : "FAIL")} {what,-56} {detail}"); if (!ok) fails++; }
static float[] SoftClip() { var c = new float[2048]; for (int i = 0; i < c.Length; i++) { float x = i / 2047f * 2 - 1, a = MathF.Abs(x); c[i] = a < 0.8f ? x : MathF.Sign(x) * (0.8f + 0.2f * MathF.Tanh((a - 0.8f) / 0.2f)); } return c; }
static double Db(double g) => 20 * Math.Log10(Math.Max(1e-12, g));
static double Rms(float[] x, int a, int b) { double s = 0; for (int i = a; i < b; i++) s += (double)x[i] * x[i]; return Math.Sqrt(s / Math.Max(1, b - a)); }

// 1. curve law
{
    var c = new float[] { -1, 0, 0.5f };
    bool ok = AudioWaveShaper.Shape(c, -2) == -1 && AudioWaveShaper.Shape(c, 2) == 0.5f && AudioWaveShaper.Shape(c, 0) == 0 && Math.Abs(AudioWaveShaper.Shape(c, 0.5f) - 0.25f) < 1e-7 && AudioWaveShaper.Shape(c, float.NaN) == -1;
    C(ok, "curve read (Chrome's ProcessCurve)", $"0.5 → {AudioWaveShaper.Shape(c, 0.5f)}");
}
// 2. identity below the knee through a mixer
{
    var m = SpatialAudio.CreateOffline(SR); m.ListenerFromAudioManager = false; m.DefaultZone.Wet = 0; m.DefaultZone.EarlyReflections = 0;
    var tone = new float[SR]; for (int i = 0; i < tone.Length; i++) tone[i] = (float)(0.7 * Math.Sin(2 * Math.PI * 440 * i / SR));
    var direct = new SpatialSettings { Panning = SpatialPanning.Direct, ReverbSend = 0, Occlude = false, Doppler = 0, AirAbsorption = 0 };
    m.Play(new SpatialClip(tone, SR), Vector3.Zero, direct);
    var a = new float[SR / 2 / B * B * 2]; m.Render(a);
    var m2 = SpatialAudio.CreateOffline(SR); m2.ListenerFromAudioManager = false; m2.DefaultZone.Wet = 0; m2.DefaultZone.EarlyReflections = 0;
    m2.MasterShaper = new AudioWaveShaper { Curve = SoftClip(), Oversample = 1 };
    m2.Play(new SpatialClip(tone, SR), Vector3.Zero, direct);
    var b = new float[a.Length]; m2.Render(b);
    double maxd = 0; for (int i = 0; i < a.Length; i++) maxd = Math.Max(maxd, Math.Abs(a[i] - b[i]));
    C(maxd < 2e-7, "oversample 1: identity below the knee (0.7 peak tone)", $"max |Δ| {maxd:E1} (the interpolated read's float rounding)");
}
// 3. oversampled paths
foreach (int os in new[] { 2, 4 })
{
    var sh = new AudioWaveShaper { Curve = SoftClip(), Oversample = os };
    int n = SR; var x = new float[n]; for (int i = 0; i < n; i++) x[i] = (float)(0.1 * Math.Sin(2 * Math.PI * 1000 * i / SR));
    var y = (float[])x.Clone(); for (int i = 0; i < n; i += B) { var blk = new float[B]; Array.Copy(y, i, blk, 0, B); sh.Process(blk, B, 0); Array.Copy(blk, 0, y, i, B); }
    int L = sh.Latency; double r0 = Rms(x, 1000, n - 1000 - L), r1 = Rms(y, 1000 + L, n - 1000);
    C(Math.Abs(Db(r1 / r0)) < 0.05, $"oversample {os}: 1 kHz −20 dBFS passes", $"{Db(r1 / r0):F4} dB, latency {L} frames");
    // aliasing: a 7 kHz tone at +6 dBFS into the clip — energy 200 Hz–5 kHz (no harmonic of 7 kHz lies there; aliases do)
    var hot = new float[n]; for (int i = 0; i < n; i++) hot[i] = (float)(2.0 * Math.Sin(2 * Math.PI * 7000 * i / SR));
    var plain = (float[])hot.Clone(); var shp = new AudioWaveShaper { Curve = SoftClip(), Oversample = 1 }; for (int i = 0; i < n; i += B) { var blk = new float[B]; Array.Copy(plain, i, blk, 0, B); shp.Process(blk, B, 0); Array.Copy(blk, 0, plain, i, B); }
    var over = (float[])hot.Clone(); var sh2 = new AudioWaveShaper { Curve = SoftClip(), Oversample = os }; for (int i = 0; i < n; i += B) { var blk = new float[B]; Array.Copy(over, i, blk, 0, B); sh2.Process(blk, B, 0); Array.Copy(blk, 0, over, i, B); }
    static double Band(float[] s, double f0, double f1) { double e = 0; int N = 8192; for (double f = f0; f <= f1; f += 50) { double re = 0, im = 0; for (int i = 0; i < N; i++) { double w = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (N - 1)); re += s[8000 + i] * w * Math.Cos(2 * Math.PI * f * i / 48000); im += s[8000 + i] * w * Math.Sin(2 * Math.PI * f * i / 48000); } e += re * re + im * im; } return e; }
    double ap = Band(plain, 200, 5000), ao = Band(over, 200, 5000);
    C(ao < ap, $"oversample {os}: less aliasing below 5 kHz than the plain curve", $"{10 * Math.Log10(ao / ap):F1} dB vs plain");
}
// 4. allocation per block
{
    var m = SpatialAudio.CreateOffline(SR); m.ListenerFromAudioManager = false;
    m.MasterShaper = new AudioWaveShaper { Curve = SoftClip(), Oversample = 2 };
    var tone = new float[SR * 2]; for (int i = 0; i < tone.Length; i++) tone[i] = (float)(0.9 * Math.Sin(2 * Math.PI * 300 * i / SR));
    m.Play(new SpatialClip(tone, SR), new Vector3(1, 0, -2), new SpatialSettings { Hrtf = false, Occlude = false, Doppler = 0 }, loop: true);
    var buf = new float[B * 2]; for (int i = 0; i < 50; i++) m.Render(buf);
    long a0 = GC.GetAllocatedBytesForCurrentThread(); for (int i = 0; i < 400; i++) m.Render(buf); long a1 = GC.GetAllocatedBytesForCurrentThread();
    C(a1 - a0 == 0, "0 bytes per block (shaper 2×, a looping voice)", $"{a1 - a0} B over 400 blocks");
}
// 5. post-pan sends
{
    (double L, double R) Wet(bool panned, Vector3 at)
    {
        var m = SpatialAudio.CreateOffline(SR); m.ListenerFromAudioManager = false; m.SetListener(Vector3.Zero, -Vector3.UnitZ, Vector3.UnitY);
        m.DefaultZone.Wet = 0; m.DefaultZone.EarlyReflections = 0;
        int sub = m.AddSubmix(new AudioSubmix { Name = "wet" });
        var z = new ReverbZone { Explicit = true, ReturnLevel = 1, Submix = sub };
        var ir = new float[256]; ir[0] = 1; z.SetImpulse(ir, (float[])ir.Clone()); m.AddZone(z);
        var tone = new float[SR]; for (int i = 0; i < tone.Length; i++) tone[i] = (float)(0.5 * Math.Sin(2 * Math.PI * 500 * i / SR));
        // the direct path silent (volume 0): only the send is heard
        m.Play(new SpatialClip(tone, SR), at, new SpatialSettings { Hrtf = false, Distance = SpatialDistanceModel.None, Occlude = false, Doppler = 0, AirAbsorption = 0, MaxDistance = 1e9f, FarFade = 0, SendTo = z, ReverbSend = 1, SendPanned = panned }, volume: 0);
        int n = SR / 2 / B * B; var il = new float[n * 2]; m.Render(il);
        double sl = 0, sr = 0; for (int i = n / 2; i < n; i++) { sl += il[2 * i] * il[2 * i]; sr += il[2 * i + 1] * il[2 * i + 1]; }
        return (Math.Sqrt(sl / (n / 2)), Math.Sqrt(sr / (n / 2)));
    }
    var right = Wet(true, new Vector3(5, 0, 0)); var centre = Wet(true, new Vector3(0, 0, -5)); var off = Wet(false, new Vector3(5, 0, 0));
    double toneRms = 0.5 / Math.Sqrt(2);
    C(right.L < 1e-6 && Math.Abs(right.R / toneRms - 1) < 1e-3, "SendPanned: hard right → the right impulse channel only", $"L {Db(right.L):F1} dB R {Db(right.R / toneRms):F3} dB re the tone");
    C(Math.Abs(centre.L / toneRms - 0.7071) < 2e-3 && Math.Abs(centre.R / toneRms - 0.7071) < 2e-3, "SendPanned: centred → both at cos 45°", $"L {centre.L / toneRms:F4} R {centre.R / toneRms:F4}");
    C(Math.Abs(off.L / toneRms - 1) < 1e-3 && Math.Abs(off.R / toneRms - 1) < 1e-3, "SendPanned off: the mono source into both channels", $"L {off.L / toneRms:F4} R {off.R / toneRms:F4}");
}
Console.WriteLine($"[check_audio_wyrdmark] {(fails == 0 ? "PASS" : "FAIL")} — {fails} failures");
return fails == 0 ? 0 : 1;
