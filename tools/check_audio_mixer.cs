#:project GateKit/GateKit.csproj
#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// [malleus-sound] Native mixer features gate (silent; offline renders of SpatialAudio, no device needed).
//
//   dotnet run -c Release tools/check_audio_mixer.cs
//
//   1. Panning modes (Web Audio parity): Direct (mono → both ears at unity; stereo L/R), Stereo (StereoPannerNode law,
//      mono and stereo inputs), Spatial equal-power with a stereo input (PannerNode's stereo law), HRTF with a stereo input
//      (L through the left ear's filter only, R through the right's).
//   2. Per-voice low-pass Q (resonance at the cut-off).
//   3. Submixes: gain, low-pass, nesting into a parent, meters (RMS of a known tone).
//   4. Explicit aux sends + convolution zones: a 1.3 s random stereo impulse convolved by the partitioned engine equals the
//      direct convolution (in line and on the thread pool); a zone sharing another's input (InputFrom); muted zones skip;
//      a convolver whose input has been silent longer than its impulse pauses and resumes exactly.
//   5. Procedural sources (ISpatialSource) and sample-accurate scheduled starts.
//   6. Cost and allocation: 32 stereo voices + 3 convolution zones (5.2 s church-length impulse) + submixes.
using System.Diagnostics;
using System.Numerics;
using BdvEngine;
using GateKit;

const int SR = 48000, B = SpatialAudio.BlockFrames;
int fails = 0;
void C(bool ok, string what, string detail) { Console.WriteLine($"  {(ok ? "ok  " : "FAIL")} {what,-52} {detail}"); if (!ok) fails++; }
static float[] Sine(double f, double sec, double amp = 0.5) { var a = new float[(int)(SR * sec)]; for (int i = 0; i < a.Length; i++) a[i] = (float)(amp * Math.Sin(2 * Math.PI * f * i / SR)); return a; }
static (float[] L, float[] R) Render(SpatialAudio m, double sec) { int n = (int)(sec * SR) / B * B; var il = new float[n * 2]; m.Render(il); var L = new float[n]; var R = new float[n]; for (int i = 0; i < n; i++) { L[i] = il[2 * i]; R[i] = il[2 * i + 1]; } return (L, R); }
static double Rms(float[] x, int a = 0, int b = -1) { if (b < 0) b = x.Length; double s = 0; for (int i = a; i < b; i++) s += (double)x[i] * x[i]; return Math.Sqrt(s / Math.Max(1, b - a)); }
static SpatialAudio Mixer() { var m = SpatialAudio.CreateOffline(SR); m.ListenerFromAudioManager = false; m.SetListener(Vector3.Zero, -Vector3.UnitZ, Vector3.UnitY); m.DefaultZone.Wet = 0; m.DefaultZone.EarlyReflections = 0; return m; }
var plain = new SpatialSettings { Distance = SpatialDistanceModel.None, AirAbsorption = 0, Doppler = 0, Occlude = false, ReverbSend = 0, MaxDistance = 1e9f, FarFade = 0 };

// ── 1. panning modes ─────────────────────────────────────────────────────────────────────────
Console.WriteLine("1. panning modes (Web Audio parity)");
{
    var tone = Sine(500, 1.0);
    var m = Mixer(); m.Play(new SpatialClip(tone, SR), Vector3.Zero, plain with { Panning = SpatialPanning.Direct, Hrtf = false });
    var (L, R) = Render(m, 0.5); double l = Rms(L, 4800), r = Rms(R, 4800), want = 0.5 / Math.Sqrt(2);
    C(Math.Abs(l / want - 1) < 1e-3 && Math.Abs(r / want - 1) < 1e-3, "Direct mono → both ears at unity (Web Audio up-mix)", $"L {l:F5} R {r:F5} (want {want:F5})");
    m = Mixer(); m.Play(new SpatialClip(tone, new float[tone.Length], SR), Vector3.Zero, plain with { Panning = SpatialPanning.Direct, Hrtf = false });
    (L, R) = Render(m, 0.5);
    C(Math.Abs(Rms(L, 4800) / want - 1) < 1e-3 && Rms(R, 4800) < 1e-7, "Direct stereo: L → left, R → right", $"L {Rms(L, 4800):F5} R {Rms(R, 4800):E1}");
    foreach (var pan in new[] { -0.6f, 0.1f, 0.8f })
    {
        m = Mixer(); m.Play(new SpatialClip(tone, SR), Vector3.Zero, plain with { Panning = SpatialPanning.Stereo, Pan = pan, Hrtf = false });
        (L, R) = Render(m, 0.5); double x = (pan + 1) / 2, gl = Math.Cos(x * Math.PI / 2), gr = Math.Sin(x * Math.PI / 2);
        C(Math.Abs(Rms(L, 4800) / (want * gl) - 1) < 2e-3 && Math.Abs(Rms(R, 4800) / (want * gr) - 1) < 2e-3, $"StereoPanner mono pan {pan:+0.0;-0.0}", $"gL {Rms(L, 4800) / want:F4} (want {gl:F4}) gR {Rms(R, 4800) / want:F4} (want {gr:F4})");
    }
    // stereo input, pan −0.5: outL = L + R·cos(x·π/2), outR = R·sin(x·π/2), x = pan + 1 = 0.5
    {
        var tl = Sine(500, 1.0); var tr = Sine(700, 1.0);
        m = Mixer(); m.Play(new SpatialClip(tl, tr, SR), Vector3.Zero, plain with { Panning = SpatialPanning.Stereo, Pan = -0.5f, Hrtf = false });
        (L, R) = Render(m, 0.5); double gx = Math.Cos(0.5 * Math.PI / 2), gy = Math.Sin(0.5 * Math.PI / 2), err = 0;
        for (int i = 4800; i < L.Length; i++) { err = Math.Max(err, Math.Abs(L[i] - (tl[i] + tr[i] * gx))); err = Math.Max(err, Math.Abs(R[i] - tr[i] * gy)); }
        C(err < 1e-5, "StereoPanner stereo law (pan −0.5)", $"max |Δ| {err:E1}");
    }
    // spatial equal-power, stereo input at azimuth +45°: x = az/90 = 0.5 → outL = L·cos, outR = R + L·sin
    {
        var tl = Sine(500, 1.0); var tr = Sine(700, 1.0);
        m = Mixer(); var p = new Vector3(MathF.Sin(MathF.PI / 4), 0, -MathF.Cos(MathF.PI / 4)) * 3;
        m.Play(new SpatialClip(tl, tr, SR), p, plain with { Hrtf = false });
        (L, R) = Render(m, 0.5); double gc = Math.Cos(0.5 * Math.PI / 2), gs = Math.Sin(0.5 * Math.PI / 2), err = 0;
        for (int i = 4800; i < L.Length; i++) { err = Math.Max(err, Math.Abs(L[i] - tl[i] * gc)); err = Math.Max(err, Math.Abs(R[i] - (tr[i] + tl[i] * gs))); }
        C(err < 1e-4, "PannerNode equal-power stereo law (az +45°)", $"max |Δ| {err:E1}");
    }
    // HRTF stereo: (x, 0) gives exactly the left ear of the mono x, and nothing on the right
    {
        var rnd = new Random(3); var nz = new float[SR]; for (int i = 0; i < nz.Length; i++) nz[i] = (float)(rnd.NextDouble() * 2 - 1) * 0.3f;
        var p = new Vector3(0.6f, 0.2f, -1f) * 2;
        var m1 = Mixer(); m1.Play(new SpatialClip(nz, SR), p, plain with { Hrtf = true });
        var m2 = Mixer(); m2.Play(new SpatialClip(nz, new float[nz.Length], SR), p, plain with { Hrtf = true });
        var (aL, aR) = Render(m1, 0.5); var (bL, bR) = Render(m2, 0.5);
        double eL = 0; for (int i = 0; i < aL.Length; i++) eL = Math.Max(eL, Math.Abs(aL[i] - bL[i]));
        C(eL < 1e-4 && Rms(bR) < 1e-6 && Rms(aR) > 1e-3, "HRTF stereo: L only through the left ear's filter", $"max |Δ| vs mono left {eL:E1}, right {Rms(bR):E1}");
    }
}

// ── 2. per-voice low-pass Q ──────────────────────────────────────────────────────────────────
Console.WriteLine("2. per-voice low-pass Q");
{
    double At(float q) { var m = Mixer(); m.Play(new SpatialClip(Sine(2000, 1.0), SR), Vector3.Zero, plain with { Panning = SpatialPanning.Direct, Lowpass = 2000, LowpassQ = q }); var (L, _) = Render(m, 0.6); return 20 * Math.Log10(Rms(L, 9600) / (0.5 / Math.Sqrt(2))); }
    double d707 = At(0.7071f), d2 = At(2f);
    C(Math.Abs(d707 + 3.01) < 0.3 && Math.Abs(d2 - 6.02) < 0.3, "resonance at the cut-off follows Q", $"Q 0.707: {d707:F2} dB (want −3.01), Q 2: {d2:F2} dB (want +6.02)");
}

// ── 3. submixes ─────────────────────────────────────────────────────────────────────────────
Console.WriteLine("3. submixes (buses)");
{
    var m = Mixer(); var bus = new AudioSubmix { Name = "sfx", Gain = 0.5f, GainTime = 0.001f }; int b1 = m.AddSubmix(bus);
    var child = new AudioSubmix { Name = "outdoor", Parent = b1, Lowpass = 400, LowpassTime = 0.001f }; int b2 = m.AddSubmix(child);
    m.Play(new SpatialClip(Sine(200, 2), SR), Vector3.Zero, plain with { Panning = SpatialPanning.Direct, Submix = b1 });
    m.Play(new SpatialClip(Sine(4000, 2), SR), Vector3.Zero, plain with { Panning = SpatialPanning.Direct, Submix = b2 });
    var (L, _) = Render(m, 1.0);
    // separate the two tones by their spectra: the 200 Hz one at ×0.5, the 4 kHz one through 400 Hz LP (−40 dB) × 0.5
    double Band(float[] x, double f) { double re = 0, im = 0; for (int i = 24000; i < 48000; i++) { re += x[i] * Math.Cos(2 * Math.PI * f * i / SR); im += x[i] * Math.Sin(2 * Math.PI * f * i / SR); } return 2 * Math.Sqrt(re * re + im * im) / 24000; }
    double a200 = Band(L, 200), a4k = Band(L, 4000);
    C(Math.Abs(a200 / 0.25 - 1) < 0.01, "submix gain 0.5", $"200 Hz amplitude {a200:F4} (want 0.25)");
    C(20 * Math.Log10(a4k / 0.25) < -35, "child submix low-pass into its parent", $"4 kHz through 400 Hz LP: {20 * Math.Log10(a4k / 0.25):F1} dB");
    double rmsWant = 20 * Math.Log10(0.25 / Math.Sqrt(2));
    C(Math.Abs(bus.RmsDb - rmsWant) < 0.5, "meter: RMS of the bus output", $"{bus.RmsDb:F2} dB (want ≈ {rmsWant:F2})");
}

// ── 4. explicit sends + convolution zones ──────────────────────────────────────────────────
Console.WriteLine("4. convolution zones");
{
    var rnd = new Random(11); int irN = (int)(1.3 * SR);
    var irL = new float[irN]; var irR = new float[irN];
    for (int i = 0; i < irN; i++) { double e = Math.Exp(-i / (0.3 * SR)); irL[i] = (float)((rnd.NextDouble() * 2 - 1) * e * 0.05); irR[i] = (float)((rnd.NextDouble() * 2 - 1) * e * 0.05); }
    var x = new float[SR / 2]; for (int i = 0; i < x.Length; i++) x[i] = (float)((rnd.NextDouble() * 2 - 1) * 0.5);
    // direct convolution reference
    int outN = 2 * SR; var refL = new double[outN]; var refR = new double[outN];
    for (int n = 0; n < x.Length; n++) { double xv = x[n]; if (xv == 0) continue; int lim = Math.Min(irN, outN - n); for (int k = 0; k < lim; k++) { refL[n + k] += xv * irL[k]; refR[n + k] += xv * irR[k]; } }
    double peak = refL.Max(Math.Abs);
    foreach (bool pool in new[] { false, true })
    {
        var m = Mixer(); m.ConvolutionOnPool = pool;
        var z = new ReverbZone { Name = "conv", Explicit = true, ReturnLevel = 1 }; z.SetImpulse(irL, irR); m.AddZone(z);
        m.Play(new SpatialClip(x, SR), Vector3.Zero, plain with { Panning = SpatialPanning.Direct, ReverbSend = 1, SendTo = z, Lowpass = 20000 }, volume: 0);
        var (L, R) = Render(m, outN / (double)SR);
        double err = 0; for (int i = 0; i < L.Length; i++) { err = Math.Max(err, Math.Abs(L[i] - refL[i])); err = Math.Max(err, Math.Abs(R[i] - refR[i])); }
        C(err / peak < 1e-4, $"partitioned = direct convolution ({(pool ? "tail on the thread pool" : "in line")})", $"max |Δ| / peak {err / peak:E2} over {outN} frames, IR {irN} frames");
    }
    {
        var m = Mixer();
        var a = new ReverbZone { Explicit = true, ReturnLevel = 0 }; a.SetImpulse(irL, irR); m.AddZone(a);
        var bz = new ReverbZone { Explicit = true, ReturnLevel = 1, InputFrom = a }; bz.SetImpulse(irL, irR); m.AddZone(bz);
        m.Play(new SpatialClip(x, SR), Vector3.Zero, plain with { Panning = SpatialPanning.Direct, ReverbSend = 1, SendTo = a }, volume: 0);
        var (L, _) = Render(m, 1.0);
        double err = 0; for (int i = 0; i < L.Length; i++) err = Math.Max(err, Math.Abs(L[i] - refL[i]));
        C(err / peak < 1e-4, "InputFrom: one send feeds a second zone (A muted, B heard)", $"max |Δ| / peak {err / peak:E2}");
    }
    foreach (bool pool in new[] { false, true })
    {   // a send, 2.5 s of silence (longer than 1.2 × the 1.3 s impulse: the convolver pauses), the same send again → both tails exact
        var m = Mixer(); m.ConvolutionOnPool = pool;
        var z = new ReverbZone { Explicit = true, ReturnLevel = 1 }; z.SetImpulse(irL, irR); m.AddZone(z);
        double d = 3.0; int dn = (int)Math.Round(d * SR);
        var st = plain with { Panning = SpatialPanning.Direct, ReverbSend = 1, SendTo = z, Lowpass = 20000 };
        m.Play(new SpatialClip(x, SR), Vector3.Zero, st, volume: 0); m.Play(new SpatialClip(x, SR), Vector3.Zero, st, volume: 0, startDelay: d);
        var (L, R) = Render(m, d + outN / (double)SR);
        double err = 0, gap = 0;
        for (int i = 0; i < L.Length; i++)
        {
            double wl = (i < outN ? refL[i] : 0) + (i >= dn && i - dn < outN ? refL[i - dn] : 0), wr = (i < outN ? refR[i] : 0) + (i >= dn && i - dn < outN ? refR[i - dn] : 0);
            err = Math.Max(err, Math.Max(Math.Abs(L[i] - wl), Math.Abs(R[i] - wr)));
            if (i > (int)(2.0 * SR) && i < dn) gap = Math.Max(gap, Math.Abs(L[i]));
        }
        C(err / peak < 1e-4 && gap < 1e-6, $"paused while silent, resumed exact ({(pool ? "tail on the pool" : "in line")})", $"max |Δ| / peak {err / peak:E2}, in the pause {gap:E1}");
    }
}

// ── 5. procedural sources, scheduled starts ────────────────────────────────────────────────
Console.WriteLine("5. procedural sources, scheduled starts");
{
    var src = new SineSource(440, 0.3);
    var m = Mixer(); m.Play(new SpatialClip(src), Vector3.Zero, plain with { Panning = SpatialPanning.Direct }, loop: true);
    var (L, R) = Render(m, 0.5);
    double err = 0; for (int i = 0; i < L.Length; i++) err = Math.Max(err, Math.Abs(L[i] - 0.3 * Math.Sin(2 * Math.PI * 440 * i / SR)));
    C(err < 1e-4, "ISpatialSource rendered at the mixer's rate", $"max |Δ| {err:E1} over {L.Length} frames");
    var click = new float[64]; click[0] = 1;
    double delay = 0.10031;
    m = Mixer(); m.Play(new SpatialClip(click, SR), Vector3.Zero, plain with { Panning = SpatialPanning.Direct }, startDelay: delay);
    (L, _) = Render(m, 0.2); int first = Array.FindIndex(L, v => Math.Abs(v) > 1e-6f);
    C(first == (int)Math.Round(delay * SR), "sample-accurate scheduled start", $"first sample at {first} (want {(int)Math.Round(delay * SR)})");
}

// ── 6. cost and allocation ─────────────────────────────────────────────────────────────────
Console.WriteLine("6. cost and allocation");
{
    var m = Mixer(); m.ConvolutionOnPool = false;
    int smx = m.AddSubmix(new AudioSubmix { Name = "sfx", Gain = 0.8f }); int amb = m.AddSubmix(new AudioSubmix { Name = "amb", Lowpass = 2000 });
    var rnd = new Random(5); int irN = (int)(5.2 * SR); var ir = new float[irN]; for (int i = 0; i < irN; i++) ir[i] = (float)((rnd.NextDouble() * 2 - 1) * Math.Exp(-i / (0.9 * SR)) * 0.02);
    var zs = new List<ReverbZone>();
    for (int k = 0; k < 3; k++) { var z = new ReverbZone { Explicit = true, ReturnLevel = 0.5f, Submix = smx }; z.SetImpulse(ir, ir); m.AddZone(z); zs.Add(z); }
    var nz = new float[SR * 4]; for (int i = 0; i < nz.Length; i++) nz[i] = (float)((rnd.NextDouble() * 2 - 1) * 0.1);
    for (int v = 0; v < 32; v++)
    {
        var p = new Vector3(MathF.Cos(v), 0.3f, MathF.Sin(v)) * (3 + v);
        m.Play(new SpatialClip(nz, nz, SR), p, new SpatialSettings { Hrtf = v < 16, Submix = v % 2 == 0 ? smx : amb, ReverbSend = 0.3f, SendTo = zs[v % 3], LowpassQ = 1.06f, Lowpass = 8000 }, loop: true);
    }
    var buf = new float[B * 2]; for (int i = 0; i < 400; i++) m.Render(buf);   // past the tail stage's first runs (JIT)
    int blocks = SR * 3 / B;
    for (int i = 0; i < blocks; i++) m.Render(buf);   // a first pass: every code path (tier-1 JIT, the tail stage) has run
    var sw = new Stopwatch(); long a0 = GC.GetAllocatedBytesForCurrentThread(); sw.Start();
    for (int i = 0; i < blocks; i++) m.Render(buf);
    double ms = sw.Elapsed.TotalMilliseconds; long alloc = GC.GetAllocatedBytesForCurrentThread() - a0;
    C(ms < 3000, "32 stereo voices (16 HRTF) + 3 × 5.2 s convolution zones + 2 buses", $"3 s of audio in {ms:F0} ms ({ms / 3:F0} ms per second, tail stage in line)");
    C(alloc == 0, "no allocation while mixing", $"{alloc} bytes over {blocks} blocks");
}

Console.WriteLine(fails == 0 ? "\nAUDIO MIXER PASS" : $"\nAUDIO MIXER FAIL ({fails})");
return fails == 0 ? 0 : 1;

sealed class SineSource(double f, double a) : ISpatialSource
{
    private double _ph;
    public int Channels => 1;
    public bool Render(Span<float> left, Span<float> right, int sampleRate)
    {
        for (int i = 0; i < left.Length; i++) { left[i] = (float)(a * Math.Sin(_ph)); _ph += 2 * Math.PI * f / sampleRate; }
        return true;
    }
}
