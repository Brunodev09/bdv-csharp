#:project GateKit/GateKit.csproj
#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// Procedural audio gate.
//
//   dotnet run tools/check_synth.cs
//
// Silent: the mixer checks run on OpenAL Soft's loopback device (rendered into a buffer, never to
// the speakers), and the Apple-OpenAL checks play at master volume 0.
//
//   1. Buffers are sane: exact lengths, no NaN, no DC, nothing silent that shouldn't be.
//   2. Filters do what the maths says: measured gain of a sine through each biquad shape matches
//      the analytic response within 0.5 dB, across the band.
//   3. Oscillators, plucked strings and resonators are in tune.
//   4. Seeded determinism: same seed → bit-identical; different seed → different; variations
//      differ from each other but reproduce exactly.
//   5. Envelopes and reverb hit their stated times (-60 dB at the decay time).
//   6. PCM round-trips through WAV (16-bit within one LSB, float exactly) and into OpenAL.
//   7. Voice management: the cap is never exceeded, priority and per-clip limits hold, inaudible
//      sounds are skipped, loops go virtual and come back, groups never repeat a take.
//   8. The mix (loopback): the muffle really removes high frequencies, the reverb really adds a
//      tail, and a sound at +x really comes out of the right channel.
//   9. Apple OpenAL: the muffle reaches the driver as occlusion.
//  10. No device: every call is a no-op, nothing throws.
using GateKit;
using BdvEngine;
using System.Numerics;

const int SR = 44100;

// ── 1. buffer sanity ─────────────────────────────────────────────────────────
var recipes = new (string name, float sec, Func<SynthContext, Sig> r)[]
{
    ("noise burst", 0.3f, s => s.Noise().BandPass(1500, q: 2).Env(0.002f, 0.2f)),
    ("clang", 1.2f, s => s.Strike(420, Modes.Plate, decay: 1f)),
    ("pluck", 1.0f, s => s.Pluck(220)),
    ("voice", 0.8f, s => s.Voice(110, Vowel.A, Vowel.O, s.Line(0, 1))),
    ("fm", 0.6f, s => s.Fm(330, 1.4f, s.Line(6, 0)).Env(0.01f, 0.5f)),
    ("reverb", 1.5f, s => s.Impulse().Reverb(1f, wet: 1f)),
    ("convolve", 1.0f, s => s.Impulse().Convolve(s.Room(0.6f), wet: 1f)),
    ("delay", 1.0f, s => s.Sine(440).Env(0.001f, 0.1f).Delay(0.2f, 0.5f, 0.6f)),
    ("drive", 0.3f, s => s.Saw(110).Drive(4)),
    ("dust", 0.5f, s => s.Dust(50)),
};
int sane = 0;
foreach (var (name, sec, r) in recipes)
{
    var snd = Synth.Render(sec, r);
    bool ok = snd.Frames == (int)MathF.Round(sec * SR) && AudioAnalysis.NonFinite(snd) == 0
              && MathF.Abs(AudioAnalysis.Dc(snd)) < 0.02f && snd.Rms > 1e-4f && snd.Peak < 8f;
    if (ok) sane++; else Gate.Info($"insane buffer: {name} {snd.Describe()}");
}

// ── 2. filter frequency response ─────────────────────────────────────────────
float worstDb = 0; string worstAt = "";
int filterPoints = 0;
var shapes = new (FilterType t, float q, float gain)[]
{
    (FilterType.LowPass, 0.7071f, 0), (FilterType.HighPass, 0.7071f, 0), (FilterType.BandPass, 2f, 0),
    (FilterType.Notch, 2f, 0), (FilterType.Peak, 1.5f, 9), (FilterType.LowShelf, 0.7071f, -9), (FilterType.HighShelf, 0.7071f, 6),
    (FilterType.LowPass, 6f, 0),   // resonant
};
foreach (var (t, q, g) in shapes)
foreach (var f in new[] { 100f, 400f, 900f, 1000f, 1100f, 2500f, 8000f })
{
    float expect = Dsp.FilterGain(t, 1000, q, f, SR, g);
    float expectDb = 20 * MathF.Log10(expect + 1e-9f);
    if (expectDb < -40) continue;   // deep stopband: the measurement floor, not the filter
    var input = Synth.Render(1f, s => s.Sine(f));
    var output = Synth.Render(1f, s => s.Sine(f).Filter(t, 1000, q, g));
    float measured = AudioAnalysis.WindowDb(output, 0.5f, 0.5f) - AudioAnalysis.WindowDb(input, 0.5f, 0.5f);
    float err = MathF.Abs(measured - expectDb);
    filterPoints++;
    if (err > worstDb) { worstDb = err; worstAt = $"{t} q={q} @ {f}Hz: {measured:F2} vs {expectDb:F2} dB"; }
}
// A real sweep: low-pass sweeping 200 → 8000 Hz over noise. Brightness must rise with it.
var sweep = Synth.Render(2f, s => s.Noise().LowPass(s.Exp(200, 8000)));
float early = AudioAnalysis.SpectralCentroid(Slice(sweep, 0.1f, 0.3f));
float late = AudioAnalysis.SpectralCentroid(Slice(sweep, 1.6f, 0.3f));

// ── 3. tuning ────────────────────────────────────────────────────────────────
float worstCents = 0; string worstTune = "";
void Tune(string what, float expect, Sound snd, float lo, float hi)
{
    float got = AudioAnalysis.DominantFrequency(snd, lo, hi);
    float cents = MathF.Abs(1200 * MathF.Log2(got / expect));
    if (cents > worstCents) { worstCents = cents; worstTune = $"{what}: {got:F1} vs {expect:F1}"; }
}
foreach (var f in new[] { 110f, 220f, 440f, 880f })
{
    Tune($"sine {f}", f, Synth.Render(1f, s => s.Sine(f)), f * 0.5f, f * 1.5f);
    Tune($"saw {f}", f, Synth.Render(1f, s => s.Saw(f)), f * 0.5f, f * 1.5f);
    Tune($"pluck {f}", f, Synth.Render(1f, s => s.Pluck(f)), f * 0.7f, f * 1.3f);
}
Tune("A4 by name", 440f, Synth.Render(1f, s => s.Sine(Synth.Note("A4"))), 300, 600);
Tune("modal fundamental", 500f, Synth.Render(1f, s => s.Modal(s.Impulse(), 500, Modes.Bar, 1f)), 400, 600);
// Band-limiting: a 5 kHz saw's aliases land below its fundamental; polyBLEP keeps them down.
var saw5k = Synth.Render(1f, s => s.Saw(4950));
float aliasShare = AudioAnalysis.BandEnergy(saw5k, 20, 4500);

// ── 4. determinism ───────────────────────────────────────────────────────────
Func<SynthContext, Sig> rich = s => s.Noise().BandPass(s.Rand(400, 4000), q: 2).Env(0.001f, 0.3f)
                                  + s.Pluck(s.Rand(100, 400)) * 0.5f + s.Dust(30);
var a1 = Synth.Render(0.5f, rich, seed: 42);
var a2 = Synth.Render(0.5f, rich, seed: 42);
var b1 = Synth.Render(0.5f, rich, seed: 43);
bool sameSeedSame = a1.Samples.SequenceEqual(a2.Samples);
bool otherSeedDiffers = !a1.Samples.SequenceEqual(b1.Samples);
var v1 = Synth.Variations(5, 0.3f, rich, seed: 7);
var v2 = Synth.Variations(5, 0.3f, rich, seed: 7);
bool variationsReproduce = v1.Zip(v2).All(p => p.First.Samples.SequenceEqual(p.Second.Samples));
bool variationsDiffer = v1.Select(v => v.Samples.Sum(MathF.Abs)).Distinct().Count() == 5;

// ── 5. envelopes and reverb timing ───────────────────────────────────────────
var env = Synth.Render(1f, s => s.Env(0.01f, 0.5f));
float envAt = env.Samples[(int)(0.51f * SR)];                       // should be 10^-3 (−60 dB)
var adsr = Synth.Render(1f, s => s.Adsr(0.05f, 0.1f, 0.5f, 0.2f, gate: 0.6f));
float sustain = adsr.Samples[(int)(0.5f * SR)];
float released = adsr.Samples[(int)(0.81f * SR)];
float rt60 = MeasureRt60(Synth.Render(3f, s => s.Impulse().Reverb(1.5f, wet: 1f, damp: 0.2f)));
var dry = Synth.Render(0.2f, s => s.Noise().Env(0.001f, 0.1f));
var baked = dry.Reverb(1.2f, wet: 0.5f);
bool bakeExtends = MathF.Abs(baked.Duration - (dry.Duration + 1.2f * 1.1f + 0.01f)) < 0.02f
                   && AudioAnalysis.ActiveDuration(baked) > dry.Duration + 0.5f;
// Any Sig chain runs over an existing clip: a low-pass must darken it, the echo must lengthen it.
var processed = dry.Apply(x => x.LowPass(400).Delay(0.15f, 0.5f, 0.8f), tail: 0.6f);
bool applyWorks = AudioAnalysis.SpectralCentroid(processed) < AudioAnalysis.SpectralCentroid(dry) * 0.5f
                  && processed.Duration > dry.Duration + 0.5f && AudioAnalysis.ActiveDuration(processed) > 0.3f;

// ── 6. PCM round trips ───────────────────────────────────────────────────────
var dir = Path.Combine(Path.GetTempPath(), "bdv_check_synth");
Directory.CreateDirectory(dir);
var src = Synth.Render(0.5f, s => (s.Saw(220) * 0.5f + s.Noise() * 0.3f).Gain(s.Line(1, -1)), seed: 3);
src.SaveWav(Path.Combine(dir, "s16.wav"));
src.SaveWav(Path.Combine(dir, "f32.wav"), bits: 32);
var back16 = Sound.FromWav(Path.Combine(dir, "s16.wav"));
var back32 = Sound.FromWav(Path.Combine(dir, "f32.wav"));
float err16 = src.Samples.Zip(back16.Samples, (x, y) => MathF.Abs(x - y)).Max();
bool f32Exact = src.Samples.SequenceEqual(back32.Samples);
var st = Synth.RenderStereo(0.2f, s => (s.Sine(300), s.Sine(600)));
st.SaveWav(Path.Combine(dir, "st.wav"));
var stBack = Sound.FromWav(Path.Combine(dir, "st.wav"));
bool stereoOk = stBack.Channels == 2 && stBack.Frames == st.Frames;

// ── 7–9. the runtime: Apple OpenAL first (if this is a Mac), then the loopback ─
string appleBackend = "not tried";
bool appleReverb = false;
float occlusionRead = float.NaN;
var vm = new VoiceResults();

if (OperatingSystem.IsMacOS())
{
    AudioManager.PreferOpenALSoft = false;
    if (AudioManager.HasDevice)
    {
        appleBackend = $"{AudioManager.Backend} / {AudioManager.EffectsBackend}";
        if (AudioManager.EffectsBackend.StartsWith("ASA"))
        {
            AudioManager.MasterVolume = 0f;
            AudioManager.Load("hum", Synth.Render(1f, s => s.Sine(200) * 0.3f));
            var h = AudioManager.Play("hum", new PlayOptions { Loop = true });
            AudioManager.MuffleSeconds = 0.01f;
            AudioManager.Muffle = 1f;
            AudioManager.Update(0.05f);
            occlusionRead = h != null ? AudioManager.DebugReadOcclusion(h) : float.NaN;
            AudioManager.Muffle = 0f;
            AudioManager.Update(0.05f);
            AudioManager.SetReverb(ReverbPreset.Cave, 0.5f);
            appleReverb = AudioManager.ReverbActive;
            AudioManager.ReverbMix = 0f;
        }
    }
    AudioManager.Shutdown();
    AudioManager.PreferOpenALSoft = true;
}

bool loopback = AudioManager.InitLoopback(SR);
string loopBackend = loopback ? $"{AudioManager.Backend} / {AudioManager.EffectsBackend}" : "unavailable";
float hfDropDb = float.NaN, tailDb = float.NaN, dryTailDb = float.NaN, panDb = float.NaN;
if (loopback || AudioManager.HasDevice)
{
    AudioManager.MasterVolume = loopback ? 1f : 0f;   // a real device stays silent
    RunVoiceChecks(vm);
}
if (loopback)
{
    // Muffle: steady noise, clear vs fully muffled; compare high-frequency energy.
    AudioManager.StopAll();
    AudioManager.Load("noise", Synth.Render(2f, s => s.Noise() * 0.3f, seed: 5));
    AudioManager.Muffle = 0f; AudioManager.MuffleSeconds = 0.01f;
    AudioManager.Play("noise", new PlayOptions { Loop = true });
    AudioManager.RenderMix(0.1f);
    var clear = Mix(AudioManager.RenderMix(0.5f));
    AudioManager.Muffle = 1f;
    AudioManager.RenderMix(0.1f);
    var muffled = Mix(AudioManager.RenderMix(0.5f));
    AudioManager.Muffle = 0f;
    AudioManager.StopAll();
    hfDropDb = 10 * MathF.Log10(HfPower(clear) / MathF.Max(HfPower(muffled), 1e-20f));

    // Reverb: a click, then measure what is left 0.3–0.5 s later, dry vs into a cave.
    AudioManager.Load("click", Synth.Render(0.02f, s => s.Noise().Env(0.0005f, 0.01f)));
    AudioManager.RenderMix(0.3f);
    AudioManager.Play("click");
    var dryMix = Mix(AudioManager.RenderMix(0.6f));
    AudioManager.SetReverb(ReverbPreset.Cave, 1f);
    AudioManager.RenderMix(0.3f);
    AudioManager.Play("click");
    var wetMix = Mix(AudioManager.RenderMix(0.6f));
    AudioManager.ReverbMix = 0f;
    dryTailDb = AudioAnalysis.WindowDb(dryMix, 0.3f, 0.2f);
    tailDb = AudioAnalysis.WindowDb(wetMix, 0.3f, 0.2f);

    // Pan: listener at the origin facing -Z; a source at +x must be louder on the right.
    AudioManager.SetListener(Vector3.Zero, -Vector3.UnitZ, Vector3.UnitY);
    AudioManager.Load("tone", Synth.Render(1f, s => s.Sine(500) * 0.5f));
    AudioManager.PlayAt("tone", new Vector3(5, 0, 0), new Play3DOptions { Loop = true, ReferenceDistance = 3 });
    AudioManager.RenderMix(0.1f);
    var stereo = AudioManager.RenderMix(0.3f);
    AudioManager.StopAll();
    double l = 0, r = 0;
    for (int i = 0; i < stereo.Length; i += 2) { l += stereo[i] * stereo[i]; r += stereo[i + 1] * stereo[i + 1]; }
    panDb = (float)(10 * Math.Log10(r / Math.Max(l, 1e-20)));
}
AudioManager.Shutdown();

// ── 10. no device ────────────────────────────────────────────────────────────
bool noDeviceOk;
try
{
    AudioManager.Disabled = true;
    AudioManager.Load("x", Synth.Render(0.1f, s => s.Sine(440)));
    AudioManager.LoadPcm("y", new float[100], SR);
    var none = AudioManager.Play("x") ?? AudioManager.PlayAt("x", Vector3.One);
    var bed = new AmbientBed("silent").Drone("x").Scatter("x", 0.1f, 0.2f);
    bed.Start(0.1f);
    AudioManager.Muffle = 0.5f;
    AudioManager.ReverbMix = 0.5f;
    AudioManager.Update(0.1f);
    bed.Stop(0.1f);
    noDeviceOk = none == null && !AudioManager.HasDevice && AudioManager.EffectsBackend == "none";
}
catch (Exception e) { Gate.Info($"no-device path threw: {e.Message}"); noDeviceOk = false; }
finally { AudioManager.Disabled = false; AudioManager.Shutdown(); }

// ── loudness (BS.1770-4) ─────────────────────────────────────────────────────
// The recommendation's own calibration: a 997 Hz sine at 0 dBFS in one channel reads -3.01 LUFS; both channels 0.00;
// 20 dB down -23.01; silence after a 2 s tone is gated out (the 3 blocks straddling its end stay: 18.5 / 20 of the
// tone's power = -23.35); a quarter-rate sine sampled at ±45° peaks at -3.01 dBFS per
// sample but 0 dBTP between them.
Sound Tone(double amp, double hz, double sec, double silenceAfter = 0, int ch = 1, double phase = 0, int rate = 48000)
{
    int n = (int)(sec * rate), m = (int)(silenceAfter * rate);
    var x = new float[(n + m) * ch];
    for (int i = 0; i < n; i++) for (int c = 0; c < ch; c++) x[i * ch + c] = (float)(amp * Math.Sin(2 * Math.PI * hz * i / rate + phase));
    return new Sound(x, rate, ch);
}
float lufsMono = AudioAnalysis.Loudness(Tone(1, 997, 5));
float lufsStereo = AudioAnalysis.Loudness(Tone(1, 997, 5, ch: 2));
float lufs20 = AudioAnalysis.Loudness(Tone(0.1, 997, 5));
float lufsGated = AudioAnalysis.Loudness(Tone(0.1, 997, 2, silenceAfter: 8));
float lufs44 = AudioAnalysis.Loudness(Tone(1, 997, 5, rate: 44100));
var quarter = Tone(1, 12000, 1, phase: Math.PI / 4);
float tpDb = AudioAnalysis.TruePeakDb(quarter), spDb = 20 * MathF.Log10(quarter.Peak);
float momMax = AudioAnalysis.MomentaryMax(Tone(0.1, 997, 0.5, silenceAfter: 2.5));

// ── report ───────────────────────────────────────────────────────────────────
Gate.Info($"loudness    : 997 Hz 0 dBFS mono {lufsMono:F2} / stereo {lufsStereo:F2} / -20 dB {lufs20:F2} / gated {lufsGated:F2} / 44.1k {lufs44:F2} LUFS; " +
          $"quarter-rate sine sample peak {spDb:F2} dBFS, true peak {tpDb:F2} dBTP; 0.5 s burst momentary max {momMax:F2}");
Gate.Info($"filters     : {filterPoints} points, worst error {worstDb:F2} dB ({worstAt})");
Gate.Info($"sweep       : centroid {early:F0} Hz early -> {late:F0} Hz late");
Gate.Info($"tuning      : worst {worstCents:F1} cents ({worstTune}); 5 kHz saw alias share {aliasShare * 100:F2}%");
Gate.Info($"envelopes   : AD at decay end {20 * MathF.Log10(envAt):F1} dB; ADSR sustain {sustain:F3}, after release {released:F4}");
Gate.Info($"reverb      : asked 1.50 s, measured RT60 {rt60:F2} s; bake {dry.Duration:F2}s -> {baked.Duration:F2}s");
Gate.Info($"wav         : 16-bit max error {err16 * 32768:F2} LSB, float exact={f32Exact}");
Gate.Info($"apple       : {appleBackend}; occlusion read back {occlusionRead:F1} dB");
Gate.Info($"loopback    : {loopBackend}");
Gate.Info($"voices      : peak real {vm.PeakReal}/{vm.Cap}, stolen {vm.Stolen}, rejected {vm.Rejected}, " +
          $"clip cap peak {vm.ClipPeak}/3, group repeats {vm.GroupRepeats}, takes used {vm.TakesUsed}/4");
Gate.Info($"mix         : muffle -{hfDropDb:F1} dB above 4 kHz; reverb tail {dryTailDb:F0} -> {tailDb:F0} dBFS; " +
          $"pan right-left {panDb:F1} dB");
Gate.Blank();

Gate.Check("buffers sane", sane == recipes.Length, $"{sane}/{recipes.Length} (length, NaN, DC, level)");
Gate.Check("BS.1770 loudness calibrated", MathF.Abs(lufsMono + 3.01f) < 0.05f && MathF.Abs(lufsStereo) < 0.05f && MathF.Abs(lufs20 + 23.01f) < 0.05f
           && MathF.Abs(lufsGated + 23.35f) < 0.02f && MathF.Abs(lufs44 + 3.01f) < 0.05f, $"{lufsMono:F2} / {lufsStereo:F2} / {lufs20:F2} / {lufsGated:F2} / {lufs44:F2} LUFS");
Gate.Check("true peak finds inter-sample overs", MathF.Abs(tpDb) < 0.3f && MathF.Abs(spDb + 3.01f) < 0.05f, $"sample {spDb:F2} dBFS, true {tpDb:F2} dBTP");
Gate.Check("momentary max of a burst", MathF.Abs(momMax + 23.01f) < 0.3f, $"{momMax:F2} LUFS for a 0.5 s -20 dB tone");
Gate.Check("filter response matches maths", worstDb < 0.5f, $"worst {worstDb:F2} dB over {filterPoints} points");
Gate.Check("filter sweeps", late > early * 4, $"{early:F0} -> {late:F0} Hz");
Gate.Check("oscillators and strings in tune", worstCents < 5, $"worst {worstCents:F1} cents");
Gate.Check("saw is band-limited", aliasShare < 0.01f, $"{aliasShare * 100:F2}% of energy below the fundamental");
Gate.Check("same seed, same samples", sameSeedSame, "bit-identical");
Gate.Check("different seed, different sound", otherSeedDiffers, "");
Gate.Check("variations reproduce and differ", variationsReproduce && variationsDiffer, "5 takes");
Gate.Check("envelope hits -60 dB at decay", MathF.Abs(20 * MathF.Log10(envAt) + 60) < 1.5f, $"{20 * MathF.Log10(envAt):F1} dB");
Gate.Check("ADSR sustains and releases", MathF.Abs(sustain - 0.5f) < 0.02f && released < 0.01f, $"{sustain:F3} / {released:F4}");
Gate.Check("reverb RT60 as asked", MathF.Abs(rt60 - 1.5f) < 0.4f, $"{rt60:F2}s for 1.50s");
Gate.Check("baked reverb extends the clip", bakeExtends, $"{dry.Duration:F2} -> {baked.Duration:F2}s");
Gate.Check("Sig chains run over a clip", applyWorks, "Sound.Apply: low-pass + echo with a tail");
Gate.Check("16-bit WAV round trip", err16 <= 0.51f / 32768f && back16.Frames == src.Frames, $"{err16 * 32768:F2} LSB");
Gate.Check("float WAV round trip exact", f32Exact && stereoOk, "and stereo keeps its channels");

bool haveRuntime = loopback || vm.Ran;
Gate.Check("PCM clip uploads", !haveRuntime || vm.PcmOk, vm.Ran ? vm.PcmDetail : "no device: skipped");
Gate.Check("voice cap respected", !haveRuntime || (vm.PeakReal <= vm.Cap && vm.Stolen > 0),
           vm.Ran ? $"never above {vm.Cap}, {vm.Stolen} stolen" : "skipped");
Gate.Check("priority wins, weakest refused", !haveRuntime || vm.PriorityOk, vm.Ran ? vm.PriorityDetail : "skipped");
Gate.Check("per-clip cap and throttle", !haveRuntime || (vm.ClipPeak <= 3 && vm.ThrottleOk), vm.Ran ? $"peak {vm.ClipPeak}, throttle {vm.ThrottleOk}" : "skipped");
Gate.Check("inaudible one-shots skipped", !haveRuntime || vm.SkipOk, vm.Ran ? "past MaxDistance or below 1% -> not started" : "skipped");
Gate.Check("loops go virtual and come back", !haveRuntime || vm.VirtualOk, vm.Ran ? vm.VirtualDetail : "skipped");
Gate.Check("variation groups don't repeat", !haveRuntime || (vm.GroupRepeats == 0 && vm.TakesUsed == 4), vm.Ran ? $"{vm.GroupRepeats} repeats" : "skipped");
Gate.Check("fades and fade-stops", !haveRuntime || vm.FadeOk, vm.Ran ? vm.FadeDetail : "skipped");
Gate.Check("ambient bed schedules as planned", !haveRuntime || vm.BedOk, vm.Ran ? vm.BedDetail : "skipped");
if (loopback)
{
    Gate.Check("muffle cuts the highs (mix)", hfDropDb > 12, $"-{hfDropDb:F1} dB above 4 kHz");
    Gate.Check("reverb adds a tail (mix)", tailDb > dryTailDb + 30, $"{dryTailDb:F0} -> {tailDb:F0} dBFS at +0.3 s");
    Gate.Check("+x is on the right (mix)", panDb > 6, $"right louder by {panDb:F1} dB");
}
else Gate.Info("loopback unavailable — mixer-level checks skipped (needs OpenAL Soft)");
if (appleBackend.Contains("ASA"))
{
    Gate.Check("muffle reaches Apple OpenAL", MathF.Abs(occlusionRead + 40f) < 0.5f, $"occlusion {occlusionRead:F1} dB");
    Gate.Check("Apple ASA reverb switches on", appleReverb, "alcASASetListener(rvon) accepted");
}
Gate.Check("no device: graceful no-op", noDeviceOk, "every call returns, Play gives null");

return Gate.Report("SYNTH PASS — sounds are sane, filters exact, voices managed, the mix does what it says",
                   "SYNTH FAIL");

// ── helpers ──────────────────────────────────────────────────────────────────

static Sound Slice(Sound s, float start, float len)
{
    int a = (int)(start * s.SampleRate), n = (int)(len * s.SampleRate);
    return new Sound(s.Samples.Skip(a).Take(n).ToArray(), s.SampleRate);
}

static Sound Mix(float[] stereo) => new Sound(stereo, SR, 2).ToMono();

static float HfPower(Sound s)
{
    var p = AudioAnalysis.PowerSpectrum(s, out float bin);
    double sum = 0;
    for (int k = (int)(4000 / bin); k < p.Length; k++) sum += p[k];
    return (float)sum;
}

// Time for the energy envelope (Schroeder backward integration) to fall 60 dB, extrapolated from
// the -5..-25 dB slope as acousticians do — the tail's noise floor makes a direct -60 unreliable.
static float MeasureRt60(Sound s)
{
    var x = s.Samples;
    var e = new double[x.Length];
    double acc = 0;
    for (int i = x.Length - 1; i >= 0; i--) { acc += x[i] * (double)x[i]; e[i] = acc; }
    double total = e[0];
    int i5 = -1, i25 = -1;
    for (int i = 0; i < x.Length; i++)
    {
        double db = 10 * Math.Log10(e[i] / total + 1e-30);
        if (i5 < 0 && db <= -5) i5 = i;
        if (i25 < 0 && db <= -25) { i25 = i; break; }
    }
    if (i5 < 0 || i25 < 0) return float.NaN;
    return (float)((i25 - i5) / (double)s.SampleRate * 3.0);
}

void RunVoiceChecks(VoiceResults v)
{
    v.Ran = true;
    AudioManager.StopAll();
    AudioManager.SetListener(Vector3.Zero, -Vector3.UnitZ, Vector3.UnitY);
    var tone = Synth.Render(1.5f, s => s.Sine(330) * 0.2f);

    // PCM upload.
    AudioManager.LoadPcm("pcm", tone.Samples, tone.SampleRate);
    var ph = AudioManager.Play("pcm");
    v.PcmOk = ph != null && ph.IsPlaying() && MathF.Abs(AudioManager.ClipDuration("pcm") - 1.5f) < 0.001f;
    v.PcmDetail = $"duration {AudioManager.ClipDuration("pcm"):F3}s, playing={ph?.IsPlaying()}";
    AudioManager.LoadPcm("pcm", tone.Samples.Take(SR / 2).ToArray(), SR);   // replace while playing
    v.PcmOk &= ph!.Stopped && MathF.Abs(AudioManager.ClipDuration("pcm") - 0.5f) < 0.001f;
    AudioManager.StopAll();

    // Cap.
    v.Cap = AudioManager.MaxVoices = 8;
    var before = AudioManager.Stats;
    AudioManager.Load("tone", tone);
    for (int i = 0; i < 40; i++)
    {
        AudioManager.PlayAt("tone", new Vector3(i % 7 - 3, 0, -2 - i % 5), new Play3DOptions { Volume = 0.3f + (i % 4) * 0.2f });
        v.PeakReal = Math.Max(v.PeakReal, AudioManager.RealVoiceCount);
        AudioManager.Update(0.01f);
    }
    v.Stolen = AudioManager.Stats.Stolen - before.Stolen;
    AudioManager.StopAll();

    // Priority: eight priority-0 voices, then a priority-5 sound must get in; then with all eight
    // at priority 5, a priority-0 sound must be refused.
    for (int i = 0; i < 8; i++) AudioManager.Play("tone", new PlayOptions { Volume = 0.5f });
    var vip = AudioManager.Play("tone", new PlayOptions { Volume = 0.1f, Priority = 5 });
    bool vipPlaying = vip != null && vip.IsPlaying() && AudioManager.RealVoiceCount == 8;
    AudioManager.StopAll();
    for (int i = 0; i < 8; i++) AudioManager.Play("tone", new PlayOptions { Priority = 5 });
    var pleb = AudioManager.Play("tone", new PlayOptions { Volume = 1f });
    v.Rejected = AudioManager.Stats.Rejected;
    v.PriorityOk = vipPlaying && pleb == null && AudioManager.RealVoiceCount == 8;
    v.PriorityDetail = $"vip {(vip != null ? "played" : "refused")}, low-priority {(pleb == null ? "refused" : "played")}";
    AudioManager.StopAll();

    // Per-clip cap and throttle.
    AudioManager.MaxVoices = 32;
    AudioManager.Load("hit", Synth.Render(0.5f, s => s.Noise().Env(0.001f, 0.4f) * 0.3f));
    AudioManager.ConfigureClip("hit", maxInstances: 3);
    for (int i = 0; i < 10; i++)
    {
        AudioManager.Play("hit");
        v.ClipPeak = Math.Max(v.ClipPeak, AudioManager.Voices.Count(h => !h.Stopped && h.Clip == "hit"));
    }
    AudioManager.Load("spam", Synth.Render(0.3f, s => s.Noise() * 0.2f));
    AudioManager.ConfigureClip("spam", minInterval: 0.05f);
    var s1 = AudioManager.Play("spam");
    var s2 = AudioManager.Play("spam");      // same instant: dropped
    AudioManager.Update(0.06f);
    var s3 = AudioManager.Play("spam");      // later: plays
    v.ThrottleOk = s1 != null && s2 == null && s3 != null;
    AudioManager.StopAll();

    // Inaudible one-shots are not started.
    long skipped = AudioManager.Stats.SkippedInaudible;
    var far = AudioManager.PlayAt("tone", new Vector3(1000, 0, 0));                  // beyond MaxDistance
    var faint = AudioManager.PlayAt("tone", new Vector3(500, 0, 0), new Play3DOptions { MaxDistance = 2000 }); // 0.2%
    var near = AudioManager.PlayAt("tone", new Vector3(3, 0, 0));
    v.SkipOk = far == null && faint == null && near != null && AudioManager.Stats.SkippedInaudible == skipped + 2;

    // A loop out of earshot is virtual, comes back when the listener walks up, leaves again.
    AudioManager.Load("loop", Synth.Render(1f, s => s.Sine(220) * 0.2f));
    var lp = AudioManager.PlayAt("loop", new Vector3(500, 0, 0), new Play3DOptions { Loop = true });
    bool startedVirtual = lp != null && lp.IsVirtual && lp.IsPlaying();
    AudioManager.SetListener(new Vector3(498, 0, 0), -Vector3.UnitZ, Vector3.UnitY);
    AudioManager.Update(0.05f);
    bool cameBack = lp != null && !lp.IsVirtual && lp.IsPlaying();
    AudioManager.SetListener(Vector3.Zero, -Vector3.UnitZ, Vector3.UnitY);
    AudioManager.Update(0.05f);
    bool wentAgain = lp != null && lp.IsVirtual;
    v.VirtualOk = startedVirtual && cameBack && wentAgain;
    v.VirtualDetail = $"start virtual={startedVirtual}, near real={cameBack}, far virtual again={wentAgain}";
    AudioManager.StopAll();

    // Groups: four takes, twenty plays, never the same twice running.
    AudioManager.Load("step", Synth.Variations(4, 0.1f, s => s.Noise().BandPass(s.Rand(300, 3000)).Env(0.001f, 0.05f)));
    string last = "";
    var used = new HashSet<string>();
    for (int i = 0; i < 20; i++)
    {
        var h = AudioManager.Play("step");
        if (h == null) continue;
        if (h.Clip == last) v.GroupRepeats++;
        last = h.Clip;
        used.Add(h.Clip);
    }
    v.TakesUsed = used.Count;
    AudioManager.StopAll();

    // Fades.
    var f = AudioManager.Play("loop", new PlayOptions { Loop = true, FadeIn = 0.2f });
    AudioManager.Update(0.1f);
    float mid = f!.Volume;
    AudioManager.Update(0.15f);
    float full = f.Volume;
    f.Stop(0.2f);
    AudioManager.Update(0.1f);
    float half = f.Volume;
    AudioManager.Update(0.15f);
    v.FadeOk = MathF.Abs(mid - 0.5f) < 0.05f && full == 1f && MathF.Abs(half - 0.5f) < 0.05f && f.Stopped;
    v.FadeDetail = $"in {mid:F2}->{full:F2}, out {half:F2}->stopped={f.Stopped}";
    AudioManager.StopAll();

    // Ambient bed: its own plan predicts exactly what fires.
    AudioManager.Load("drip", Synth.Render(0.2f, s => s.Sine(s.Exp(700, 2600, 0.03f)).Env(0.0005f, 0.05f)));
    var bed = new AmbientBed("cave", seed: 4)
        .Drone("loop", volume: 0.3f, wobble: 0.5f, wobbleSeconds: 1f)
        .Scatter("drip", 0.3f, 1.2f, radius: 8f, minRadius: 2f)
        .Scatter("hit", 2f, 4f);
    var plan = bed.Plan(20f);
    bed.Start(fadeIn: 0.5f);
    float minVol = 1, maxVol = 0;
    for (int i = 0; i < 2000; i++)
    {
        AudioManager.Update(0.01f);
        var drone = AudioManager.Voices.FirstOrDefault(h => h.Clip == "loop" && h.Loop);
        if (i > 100 && drone != null) { minVol = MathF.Min(minVol, drone.Volume); maxVol = MathF.Max(maxVol, drone.Volume); }
    }
    int fired = bed.EventsFired;
    bed.Stop(0.3f);
    AudioManager.Update(0.4f);
    var gaps = plan.Zip(plan.Skip(1), (x, y) => y.Time - x.Time).ToList();
    v.BedOk = fired == plan.Count && plan.Count > 15 && !bed.Playing
              && maxVol - minVol > 0.05f && gaps.Distinct().Count() == gaps.Count;
    v.BedDetail = $"{fired} fired / {plan.Count} planned in 20 s, drone drifted {minVol:F2}..{maxVol:F2}";
    AudioManager.StopAll();
    AudioManager.MaxVoices = 32;
}

sealed class VoiceResults
{
    public bool Ran, PcmOk, PriorityOk, ThrottleOk, SkipOk, VirtualOk, FadeOk, BedOk;
    public string PcmDetail = "", PriorityDetail = "", VirtualDetail = "", FadeDetail = "", BedDetail = "";
    public int Cap, PeakReal, ClipPeak, GroupRepeats, TakesUsed;
    public long Stolen, Rejected;
}
