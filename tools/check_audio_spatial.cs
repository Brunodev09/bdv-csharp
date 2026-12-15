#:project GateKit/GateKit.csproj
#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// Native spatial audio gate (silent; offline renders of SpatialAudio, no device needed).
//
//   dotnet run tools/check_audio_spatial.cs
//
//   1. HRTF set: minimum-phase HRIRs keep ≥ 99 % of each measured response's energy; interaural delays plausible.
//   2. Fidelity against Chrome's PannerNode HRTF (the same IRCAM heads; tools/baselines/webaudio/ref/hrtf_ring_off_48k):
//      per-direction band magnitudes, interaural level and time differences.
//   3. Smoother than Chrome when a source moves: a 1 kHz tone circling the head, rendered natively and through
//      BdvEngine.WebAudio's Chrome-identical HRTF panner — the energy outside the tone (zipper / crossfade
//      artefacts) must be lower here.
//   4. Distance models, far fade, cone (gain + outside low-pass), air absorption against ISO 9613-1, occlusion and
//      obstruction through an IAudioOcclusion hook, Doppler.
//   5. Reverb zones: measured RT60 of each preset ≈ its DecayTime; the listener walking from one zone into another
//      crossfades without a click.
//   6. Cost: 64 moving HRTF voices + 2 zones, CPU per second of audio; no allocation while rendering.
//   5b. [malleus-kernel] master stage: MasterLowpass (smoothed, Web Audio lowpass Q 1 dB), per-voice Lowpass,
//       MasterCompressor (Chrome's DynamicsCompressor on the mix).
//   7. AudioManager.PlaySpatial on OpenAL Soft's loopback device: the shared mixer renders on pull, places a source,
//      follows MasterVolume, moves and stops through the handle.
using System.Diagnostics;
using System.Numerics;
using BdvEngine;
using BdvEngine.WebAudio;
using BdvEngine.WebAudio.Dev;
using GateKit;

const int SR = 48000;

SpatialAudio NewMixer()
{
    var m = SpatialAudio.CreateOffline(SR);
    m.ListenerFromAudioManager = false;
    m.SetListener(Vector3.Zero, -Vector3.UnitZ, Vector3.UnitY);
    return m;
}
float[] Render(SpatialAudio m, int frames) { var b = new float[frames * 2]; m.Render(b); return b; }
static Vector3 Dir(float azDeg, float elDeg, float d = 1)
{
    float a = azDeg * MathF.PI / 180, e = elDeg * MathF.PI / 180;
    return new Vector3(d * MathF.Sin(a) * MathF.Cos(e), d * MathF.Sin(e), -d * MathF.Cos(a) * MathF.Cos(e));
}
static double Rms(ReadOnlySpan<float> x, int stride = 1, int offset = 0) { double s = 0; int n = 0; for (int i = offset; i < x.Length; i += stride) { s += x[i] * x[i]; n++; } return Math.Sqrt(s / Math.Max(1, n)); }
static double Db(double v) => 20 * Math.Log10(Math.Max(1e-12, v));
// band levels (dB) of a response via a direct DFT at log-spaced frequencies
static double[] Bands(float[] x, int start, int len, int rate, double[] freqs)
{
    var o = new double[freqs.Length];
    for (int b = 0; b < freqs.Length; b++)
    {
        double re = 0, im = 0, w = 2 * Math.PI * freqs[b] / rate;
        for (int i = 0; i < len; i++) { double v = x[start + i]; re += v * Math.Cos(w * i); im -= v * Math.Sin(w * i); }
        o[b] = 10 * Math.Log10(re * re + im * im + 1e-20);
    }
    return o;
}

var imp = new float[SR / 10]; imp[0] = 1;
var impulse = new SpatialClip(imp, SR);
var dry = new SpatialSettings { ReverbSend = 0, AirAbsorption = 0, Doppler = 0, FarFade = 0 };

// ── 1. the HRTF set ─────────────────────────────────────────────────────────────────────────
Console.WriteLine("1. HRTF set");
var set = NewMixer().Hrtf;
Gate.Check("minimum-phase HRIRs keep the energy", set.EnergyKept >= 0.9f && set.MedianEnergyKept >= 0.99f, $"{set.Taps} taps: worst {set.EnergyKept:P2}, median {set.MedianEnergyKept:P2}");
Gate.Check("interaural delays", set.MaxDelay / SR > 0.0005 && set.MaxDelay / SR < 0.0012, $"max {set.MaxDelay / SR * 1000:F2} ms");

// ── 2. against Chrome's HRTF ────────────────────────────────────────────────────────────────
Console.WriteLine("2. fidelity vs Chrome's PannerNode HRTF (same measured heads)");
{
    var t = WebAudioTrace.Load(Path.Combine(Gate.Root, "tools/baselines/webaudio/ref"), "hrtf_ring_off_48k");
    int len = t.Length, step = (int)Math.Round(0.1 * SR);
    var freqs = new[] { 250.0, 500, 1000, 2000, 3000, 4000, 6000, 8000, 10000, 12000 };
    double worstBand = 0, sumBand = 0, worstIld = 0, worstItd = 0; int nb = 0, dirs = 0;
    for (int k = 0; k < len / step - 1; k++)
    {
        float az = -170 + 23.3f * k;
        if (az >= 180) break;
        var m = NewMixer();
        m.Play(impulse, Dir(az, 0), dry);
        var o = Render(m, 2048);
        var L = Enumerable.Range(0, 2048).Select(i => o[2 * i]).ToArray(); var R = Enumerable.Range(0, 2048).Select(i => o[2 * i + 1]).ToArray();
        var cL = t.ChromeOutput.AsSpan(k * step, step).ToArray(); var cR = t.ChromeOutput.AsSpan(len + k * step, step).ToArray();
        int On(float[] x) { float p = x.Max(Math.Abs); for (int i = 0; i < x.Length; i++) if (Math.Abs(x[i]) >= 0.2f * p) return i; return 0; }
        int cOn = Math.Min(On(cL), On(cR)), mOn = Math.Min(On(L), On(R));
        // magnitudes: 512-sample windows from just before each onset
        int c0 = Math.Max(0, cOn - 32), m0 = Math.Max(0, mOn - 32);
        var bcL = Bands(cL, c0, 512, SR, freqs); var bcR = Bands(cR, c0, 512, SR, freqs);
        var bmL = Bands(L, m0, 512, SR, freqs); var bmR = Bands(R, m0, 512, SR, freqs);
        for (int b = 0; b < freqs.Length; b++)
        {
            // only bands with real energy (deep contralateral notches are not comparable to a dB)
            if (bcL[b] > -40) { double d = Math.Abs(bcL[b] - bmL[b]); worstBand = Math.Max(worstBand, d); sumBand += d; nb++; }
            if (bcR[b] > -40) { double d = Math.Abs(bcR[b] - bmR[b]); worstBand = Math.Max(worstBand, d); sumBand += d; nb++; }
        }
        double ildC = Db(Rms(cR)) - Db(Rms(cL)), ildM = Db(Rms(R)) - Db(Rms(L));
        worstIld = Math.Max(worstIld, Math.Abs(ildC - ildM));
        double itdC = On(cR) - On(cL), itdM = On(R) - On(L);
        worstItd = Math.Max(worstItd, Math.Abs(itdC - itdM));
        dirs++;
    }
    Gate.Check("band magnitudes ≈ Chrome", sumBand / nb < 1.5 && worstBand < 6, $"{dirs} directions: mean |Δ| {sumBand / nb:F2} dB, worst {worstBand:F1} dB");
    Gate.Check("ILD ≈ Chrome", worstIld < 2.5, $"worst |ΔILD| {worstIld:F2} dB");
    Gate.Check("ITD ≈ Chrome", worstItd <= 3, $"worst |ΔITD| {worstItd:F0} samples ({worstItd / SR * 1e6:F0} µs)");
}

// ── 3. moving source: smoother than Chrome ──────────────────────────────────────────────────
Console.WriteLine("3. moving source artefacts vs Chrome's crossfading panner");
{
    int n = SR * 2;
    var tone = new float[n]; for (int i = 0; i < n; i++) tone[i] = 0.5f * MathF.Sin(2 * MathF.PI * 4000 * i / SR);
    Vector3 PosAt(double t) { double a = t * Math.PI * 1.3; return new Vector3((float)(2 * Math.Sin(a)), 0, (float)(-2 * Math.Cos(a))); }
    // native
    var m = NewMixer();
    var h = m.Play(new SpatialClip(tone, SR), PosAt(0), new SpatialSettings { ReverbSend = 0, AirAbsorption = 0, Doppler = 0, FarFade = 0 });
    var nat = new float[n * 2];
    for (int b = 0; b < n / 128; b++) { h.SetPosition(PosAt(b * 128.0 / SR)); m.Render(nat.AsSpan(b * 256, 256)); }
    // Chrome's algorithm (BdvEngine.WebAudio's PannerNode('HRTF') matches Chrome's renders)
    var oc = new OfflineAudioContext(2, n, SR);
    var buf = oc.createBuffer(1, n, SR); tone.CopyTo(buf.getChannelData(0).array, 0);
    var s = oc.createBufferSource(); s.buffer = buf;
    var p = oc.createPanner(); p.panningModel = "HRTF";
    for (int q = 0; q < n / 128; q++) { var v = PosAt(q * 128.0 / SR); p.positionX.setValueAtTime(v.X, q * 128.0 / SR); p.positionY.setValueAtTime(v.Y, q * 128.0 / SR); p.positionZ.setValueAtTime(v.Z, q * 128.0 / SR); }
    s.connect(p).connect(oc.destination); s.start(0);
    var ch = oc.startRendering().Result;
    // continuity: a 4 kHz tone on a source moving steadily should keep a smooth level at each ear. Chrome's panner
    // holds one kernel, then crossfades for 43 ms to the next one 1.875° on — two filters with different phase mixed
    // 50/50 cancel partly, so the level dips at every switch. Roughness = RMS deviation (dB) of the 128-sample level
    // from its 20 ms moving average, both ears.
    static double Roughness(float[] x)
    {
        var lv = new List<double>();
        for (int s0 = SR / 5; s0 + 128 <= x.Length; s0 += 128) { double e = 0; for (int i = s0; i < s0 + 128; i++) e += x[i] * x[i]; lv.Add(10 * Math.Log10(e + 1e-12)); }
        double acc = 0; int n = 0;
        for (int i = 4; i < lv.Count - 4; i++) { double avg = 0; for (int k = -4; k <= 4; k++) avg += lv[i + k]; avg /= 9; acc += (lv[i] - avg) * (lv[i] - avg); n++; }
        return Math.Sqrt(acc / n);
    }
    var natL = Enumerable.Range(0, n).Select(i => nat[2 * i]).ToArray();
    var natR = Enumerable.Range(0, n).Select(i => nat[2 * i + 1]).ToArray();
    double rn = (Roughness(natL) + Roughness(natR)) / 2, rc = (Roughness(ch.getChannelData(0).array) + Roughness(ch.getChannelData(1).array)) / 2;
    Gate.Check("moving source: smoother than Chrome", rn < rc * 0.7, $"level roughness {rn:F3} dB here vs {rc:F3} dB with Chrome's crossfading panner");
}

// ── 4. distance, cone, air, occlusion, Doppler ──────────────────────────────────────────────
Console.WriteLine("4. distance / cone / air / occlusion / Doppler");
{
    var noise = new float[SR]; var rng = new Random(3); for (int i = 0; i < SR; i++) noise[i] = (float)(rng.NextDouble() * 2 - 1) * 0.3f;
    var clip = new SpatialClip(noise, SR);
    double Level(Vector3 pos, SpatialSettings st, Action<SpatialAudio>? setup = null)
    {
        var m = NewMixer(); setup?.Invoke(m);
        var hh = m.Play(clip, pos, st, loop: true);
        Render(m, 4096);   // settle
        for (int i = 0; i < 10; i++) m.Update();
        Render(m, 4096);
        var o = Render(m, SR / 2);
        return Rms(o);
    }
    var basis = new SpatialSettings { ReverbSend = 0, AirAbsorption = 0, Doppler = 0, FarFade = 0, Hrtf = false, ReferenceDistance = 1, MaxDistance = 1000 };
    double r1 = Level(new Vector3(0, 0, -1), basis);
    double r4 = Level(new Vector3(0, 0, -4), basis);
    Gate.Check("inverse distance law", Math.Abs(Db(r4 / r1) - Db(1 / 4.0)) < 0.3, $"4 m vs 1 m: {Db(r4 / r1):F2} dB (want {Db(0.25):F2})");
    var lin = basis; lin.Distance = SpatialDistanceModel.Linear; lin.MaxDistance = 11;
    double rl = Level(new Vector3(0, 0, -6), lin);
    Gate.Check("linear distance model", Math.Abs(rl / r1 - 0.5) < 0.02, $"6 m of 1…11 m: ×{rl / r1:F3} (want 0.5)");
    var far = basis; far.MaxDistance = 20; far.FarFade = 0.3f;
    double rf = Level(new Vector3(0, 0, -19.9f), far), rf2 = Level(new Vector3(0, 0, -12), far);
    Gate.Check("far fade reaches silence at MaxDistance", rf / r1 < 0.002 && Math.Abs(Db(rf2 / r1) - Db(1 / 12.0)) < 0.3, $"19.9 m {Db(rf / r1):F0} dB, 12 m {Db(rf2 / r1):F2} dB");
    var cone = basis; cone.ConeInner = 60; cone.ConeOuter = 120; cone.ConeOuterGain = 0.25f; cone.ConeOuterLowpass = 1500;
    // the source faces away (forward +Z, listener at origin, source at −Z): fully outside
    var mC = NewMixer(); var hc = mC.Play(clip, new Vector3(0, 0, -1), cone, loop: true, forward: new Vector3(0, 0, -1));
    Render(mC, 8192); var oc2 = Render(mC, SR / 2);
    var mF = NewMixer(); mF.Play(clip, new Vector3(0, 0, -1), cone, loop: true, forward: new Vector3(0, 0, 1));
    Render(mF, 8192); var of2 = Render(mF, SR / 2);
    var hf = new[] { 6000.0 };
    double hiBehind = Bands(oc2, 0, 8192, SR, hf)[0], hiFront = Bands(of2, 0, 8192, SR, hf)[0];
    Gate.Check("cone: outside gain + low-pass", Rms(oc2) / Rms(of2) < 0.3 && hiFront - hiBehind > 20, $"level ×{Rms(oc2) / Rms(of2):F2}, 6 kHz {hiBehind - hiFront:F0} dB");
    // air absorption at 200 m vs ISO 9613-1 (sine levels with and without)
    double SineLevel(float f, float air)
    {
        var m = NewMixer();
        var sn = new float[SR]; for (int i = 0; i < SR; i++) sn[i] = 0.5f * MathF.Sin(2 * MathF.PI * f * i / SR);
        var st = basis; st.AirAbsorption = air; st.MaxDistance = 5000;
        m.Play(new SpatialClip(sn, SR), new Vector3(0, 0, -200), st, loop: true);
        Render(m, 8192);
        return Db(Rms(Render(m, 8192)));
    }
    var airInfo = new List<string>(); double airWorst = 0;
    foreach (var fa in new[] { 1000f, 4000f, 8000f, 10000f })
    {
        double loss = SineLevel(fa, 0) - SineLevel(fa, 1), iso = SpatialAudio.AirAbsorptionDbPerMetre(fa, 15, 60) * 200;
        airWorst = Math.Max(airWorst, Math.Abs(loss - iso));
        airInfo.Add($"{fa / 1000:F0}k {loss:F1}/{iso:F1}");
    }
    Gate.Check("air absorption ≈ ISO 9613-1", airWorst < 5, $"200 m, 15 °C, 60 %: dB lost / ISO: {string.Join(", ", airInfo)}");
    // occlusion
    var occ = new SpatialSettings { ReverbSend = 0, AirAbsorption = 0, Doppler = 0, FarFade = 0, Hrtf = false };
    double clear = Level(new Vector3(0, 0, -3), occ);
    var wall = new Wall(1, 0);
    var mO = NewMixer(); mO.Occlusion = wall; mO.Play(clip, new Vector3(0, 0, -3), occ, loop: true);
    for (int i = 0; i < 40; i++) { mO.Update(); Render(mO, 1024); }
    var oo = Render(mO, 16384);
    var mOc = NewMixer(); mOc.Play(clip, new Vector3(0, 0, -3), occ, loop: true); Render(mOc, 8192); var ooc = Render(mOc, 16384);
    var b4 = new[] { 150.0, 4000.0 };
    double[] lo = new double[2], cl = new double[2];
    for (int w = 0; w < 2; w++) { var x = Bands(oo, w * 8192, 8192, SR, b4); var y = Bands(ooc, w * 8192, 8192, SR, b4); for (int b = 0; b < 2; b++) { lo[b] += x[b] / 2; cl[b] += y[b] / 2; } }
    double lowGain = lo[0] - cl[0], hiDrop = cl[1] - lo[1];
    Gate.Check("occlusion hook: gain + low-pass", Math.Abs(lowGain - Db(0.13)) < 3 && hiDrop > 25, $"150 Hz {lowGain:F1} dB (OcclusionGain {Db(0.13):F1} dB), 4 kHz −{hiDrop:F0} dB, {wall.Calls} queries");
    // Doppler: approaching at 34 m/s → pitch × c/(c−v)
    var sine = new float[SR]; for (int i = 0; i < SR; i++) sine[i] = 0.5f * MathF.Sin(2 * MathF.PI * 500 * i / SR);
    var md = NewMixer();
    var dop = new SpatialSettings { ReverbSend = 0, AirAbsorption = 0, FarFade = 0, Hrtf = false, MaxDistance = 1000, Doppler = 1 };
    var hd = md.Play(new SpatialClip(sine, SR), new Vector3(0, 0, -100), dop, loop: true);
    hd.SetVelocity(new Vector3(0, 0, 34));
    Render(md, 4096);
    var od = Render(md, SR / 2);
    int zc = 0; for (int i = 1; i < SR / 2; i++) if (od[2 * (i - 1)] < 0 && od[2 * i] >= 0) zc++;
    double f = zc / 0.5, want = 500 * 343.3 / (343.3 - 34);
    Gate.Check("Doppler", Math.Abs(f - want) < 6, $"{f:F0} Hz (want {want:F0} Hz)");
}

// ── 5. reverb zones ─────────────────────────────────────────────────────────────────────────
Console.WriteLine("5. reverb zones");
{
    foreach (var (name, make) in new (string, Func<ReverbZone>)[] {
        ("church", () => ReverbZone.Church(Vector3.Zero, new Vector3(20, 10, 40))),
        ("room", () => ReverbZone.Room(Vector3.Zero, new Vector3(3, 2, 3))),
        ("cave", () => ReverbZone.Cave(Vector3.Zero, new Vector3(10, 5, 10))) })
    {
        var z = make();
        var m = NewMixer();
        m.DefaultZone.Wet = 0;
        m.AddZone(z);
        var st = new SpatialSettings { ReverbSend = 1, AirAbsorption = 0, Doppler = 0, FarFade = 0, Hrtf = false };
        var longImp = new float[SR * 6]; longImp[0] = 1;
        m.Play(new SpatialClip(longImp, SR), new Vector3(0, 0, -2), st);
        var o = Render(m, (int)(SR * Math.Max(2, z.DecayTime * 1.4)));
        // Schroeder backward integration, T60 from the −5…−25 dB slope
        int n = o.Length / 2; var e = new double[n]; double acc = 0;
        for (int i = n - 1; i >= 0; i--) { acc += o[2 * i] * o[2 * i] + o[2 * i + 1] * o[2 * i + 1]; e[i] = acc; }
        int skip = SR / 50;   // past the direct sound and the early reflections
        double e0 = e[skip];
        int i5 = Array.FindIndex(e, skip, x => 10 * Math.Log10(x / e0) <= -5), i25 = Array.FindIndex(e, skip, x => 10 * Math.Log10(x / e0) <= -25);
        double t60 = i5 > 0 && i25 > i5 ? (i25 - i5) / (double)SR * 3 : 0;
        Gate.Check($"zone {name}: RT60", Math.Abs(t60 - z.DecayTime) < z.DecayTime * 0.25, $"{t60:F2} s measured (DecayTime {z.DecayTime:F2} s)");
    }
    // walk from the outdoor zone into a church: no click
    var mz = NewMixer();
    var ch = ReverbZone.Church(new Vector3(0, 0, -30), new Vector3(8, 6, 15)); ch.BlendDistance = 4;
    mz.AddZone(ch);
    var low = new float[SR]; for (int i = 0; i < SR; i++) low[i] = 0.3f * MathF.Sin(2 * MathF.PI * 60 * i / SR);
    var st2 = new SpatialSettings { ReverbSend = 1, AirAbsorption = 0, Doppler = 0, FarFade = 0, MaxDistance = 1000 };
    var hz = mz.Play(new SpatialClip(low, SR), new Vector3(0, 0, -20), st2, loop: true);
    var walk = new float[SR * 3 * 2];
    double maxJump = 0;
    for (int b = 0; b < SR * 3 / 128; b++)
    {
        float z = -(float)(b * 128.0 / SR) * 8;   // 8 m/s toward the church
        mz.SetListener(new Vector3(0, 0, z), -Vector3.UnitZ, Vector3.UnitY);
        mz.Render(walk.AsSpan(b * 256, 256));
    }
    for (int i = 2; i < walk.Length; i += 2) maxJump = Math.Max(maxJump, Math.Abs(walk[i] - walk[i - 2]));
    // a 60 Hz tone (and its reverb) moves at most ~0.02 per sample at this level: a click would be far above that
    Gate.Check("zone crossfade without clicks", maxJump < 0.03 && ch.Audible > 0.99f, $"largest step {maxJump:F4}, ends in the church (weight {ch.Audible:F2})");
}

// ── 5b. [malleus-kernel] master low-pass, per-voice low-pass, master compressor ─────────────────
Console.WriteLine("5b. master stage (low-pass, per-voice low-pass, compressor)");
{
    float[] Sine(double f, double amp = 0.5) { var a = new float[SR]; for (int i = 0; i < SR; i++) a[i] = (float)(amp * Math.Sin(2 * Math.PI * f * i / SR)); return a; }
    var st = new SpatialSettings { ReverbSend = 0, AirAbsorption = 0, Doppler = 0, FarFade = 0, Hrtf = false, Distance = SpatialDistanceModel.None, Spread = 1 };
    double Lvl(double f, Action<SpatialAudio>? setup = null, SpatialSettings? s2 = null, double amp = 0.5)
    {
        var m = NewMixer(); setup?.Invoke(m);
        m.Play(new SpatialClip(Sine(f, amp), SR), new Vector3(0, 0, -1), s2 ?? st, loop: true);
        Render(m, 8192); return Rms(Render(m, SR / 4));
    }
    double hi = Lvl(8000), lo = Lvl(200);
    double hiM = Lvl(8000, m => { m.MasterLowpass = 600; m.MasterLowpassTime = 0.001f; }), loM = Lvl(200, m => { m.MasterLowpass = 600; m.MasterLowpassTime = 0.001f; });
    Gate.Check("MasterLowpass 600 Hz", Db(hiM / hi) < -30 && Db(loM / lo) > -2, $"8 kHz {Db(hiM / hi):F1} dB, 200 Hz {Db(loM / lo):F1} dB");
    var sm = NewMixer(); sm.MasterLowpass = 600; sm.MasterLowpassTime = 0.15f; sm.Play(new SpatialClip(Sine(8000), SR), new Vector3(0, 0, -1), st, loop: true);
    double early = Rms(Render(sm, 1024)); Render(sm, SR / 2); double late = Rms(Render(sm, 4096));
    Gate.Check("MasterLowpass eases (time constant)", early > late * 3, $"first 21 ms {Db(early / hi):F1} dB, after 0.5 s {Db(late / hi):F1} dB");
    var vlp = st; vlp.Lowpass = 1000;
    double hiV = Lvl(8000, null, vlp), loV = Lvl(200, null, vlp);
    Gate.Check("per-voice Lowpass 1 kHz", Db(hiV / hi) < -25 && Db(loV / lo) > -2, $"8 kHz {Db(hiV / hi):F1} dB, 200 Hz {Db(loV / lo):F1} dB");
    double loud = Lvl(200, null, null, 4), loudC = Lvl(200, m => m.MasterCompressor = new AudioCompressor { Threshold = -10, Ratio = 3 }, null, 4);   // +9 dBFS: past the knee
    Gate.Check("MasterCompressor (−10 dB, 3:1) reduces a loud mix", loudC < loud * 0.95, $"{Db(loudC / loud):F1} dB");
}

// ── 6. cost ─────────────────────────────────────────────────────────────────────────────────
Console.WriteLine("6. cost");
{
    var m = NewMixer();
    m.AddZone(ReverbZone.Church(new Vector3(0, 0, -10), new Vector3(10, 5, 10)));
    var noise = new float[SR * 2]; var rng = new Random(5); for (int i = 0; i < noise.Length; i++) noise[i] = (float)(rng.NextDouble() * 2 - 1) * 0.1f;
    var clip = new SpatialClip(noise, SR);
    var hs = new SpatialSound[64];
    for (int i = 0; i < 64; i++) hs[i] = m.Play(clip, Dir(i * 5.6f, (i % 9) * 10 - 40, 3 + i % 7), new SpatialSettings { MaxDistance = 200 }, loop: true);
    var block = new float[256];
    for (int b = 0; b < 200; b++) m.Render(block);   // warm up (JIT)
    int blocks = SR * 3 / 128;
    long alloc = long.MaxValue; double ms = 0;
    for (int rep = 0; rep < 2; rep++)
    {
        var sw = Stopwatch.StartNew();
        long a0 = GC.GetAllocatedBytesForCurrentThread();
        for (int b = 0; b < blocks; b++)
        {
            if ((b & 7) == 0) for (int i = 0; i < 64; i++) hs[i].SetPosition(Dir(i * 5.6f + b * 0.3f, (i % 9) * 10 - 40, 3 + i % 7));
            m.Render(block);
        }
        alloc = Math.Min(alloc, GC.GetAllocatedBytesForCurrentThread() - a0);
        ms = sw.Elapsed.TotalMilliseconds;
    }
    var stats = m.Stats;
    // (Debug JIT here: sketches/spatial_bench.cs measures Release against Chrome's HRTF algorithm; tools/baselines/webaudio/bench_chrome_hrtf.mjs times real Chrome)
    Gate.Check("64 moving HRTF voices + zones in real time", ms < 3000, $"3 s of audio in {ms:F0} ms ({ms / 3:F0} ms per second; {stats.HrtfVoices} HRTF voices, {stats.ActiveZones} zones; Debug JIT)");
    Gate.Check("no allocation while mixing", alloc == 0, $"{alloc} bytes over {blocks} blocks");
}

// ── 7. engine hook: AudioManager.PlaySpatial through the shared mixer, on OpenAL Soft's loopback device ──────────
Console.WriteLine("7. AudioManager.PlaySpatial (loopback device)");
if (!AudioManager.InitLoopback(48000)) Gate.Info("no OpenAL Soft loopback device: PlaySpatial checks skipped");
else
{
    const int LR = 48000;
    var tone = new float[LR * 2];
    for (int i = 0; i < tone.Length; i++) tone[i] = 0.1f * MathF.Sin(2 * MathF.PI * 1000 * i / LR);
    AudioManager.Load("tone", new Sound(tone, LR, 1));
    AudioManager.SetListener(Vector3.Zero, -Vector3.UnitZ, Vector3.UnitY);
    static (double l, double r) Energy(float[] mix, int from)
    {
        double l = 0, r = 0;
        for (int i = from; i < mix.Length / 2; i++) { l += mix[2 * i] * mix[2 * i]; r += mix[2 * i + 1] * mix[2 * i + 1]; }
        return (l, r);
    }
    var st = new SpatialSettings { ReferenceDistance = 3, Occlude = false, AirAbsorption = 0, ReverbSend = 0 };
    var h = AudioManager.PlaySpatial("tone", new Vector3(3, 0, 0), st, loop: true);
    var (l1, r1) = Energy(AudioManager.RenderMix(0.5f), LR / 10);
    double ild = 10 * Math.Log10(r1 / Math.Max(1e-12, l1));
    string sink = SpatialAudio.Shared?.Stats.Sink ?? "none";
    Gate.Check("PlaySpatial: a source on the right, mixed natively", h.IsValid && h.IsPlaying && ild > 6 && r1 > 1, $"ILD {ild:F1} dB, right energy {r1:F1}; sink: {sink}");
    AudioManager.MasterVolume = 0.5f;
    var (l2, r2) = Energy(AudioManager.RenderMix(0.5f), LR / 10);
    AudioManager.MasterVolume = 1f;
    double db = 10 * Math.Log10((l2 + r2) / Math.Max(1e-12, l1 + r1));
    Gate.Check("MasterVolume scales the native mixer", Math.Abs(db + 6.02) < 0.5, $"{db:F2} dB at MasterVolume 0.5");
    h.SetPosition(new Vector3(-3, 0, 0));
    AudioManager.RenderMix(0.2f);
    var (l3, r3) = Energy(AudioManager.RenderMix(0.3f), 0);
    Gate.Check("the handle moves the voice (now on the left)", l3 > r3 * 4, $"ILD {10 * Math.Log10(l3 / Math.Max(1e-12, r3)):F1} dB toward the left");
    h.Stop(0.01f);
    AudioManager.RenderMix(0.1f);
    var (l4, r4) = Energy(AudioManager.RenderMix(0.2f), 0);
    Gate.Check("Stop silences it", l4 + r4 < 1e-6 && !h.IsPlaying, $"energy {l4 + r4:E1} after stop");
    AudioManager.Shutdown();
}

return Gate.Report("AUDIO SPATIAL PASS", "AUDIO SPATIAL FAIL");

sealed class Wall : IAudioOcclusion
{
    private readonly float _occ, _obs;
    public int Calls;
    public Wall(float occ, float obs) { _occ = occ; _obs = obs; }
    public float Occlusion(Vector3 listener, Vector3 source, out float obstruction) { Calls++; obstruction = _obs; return _occ; }
}
