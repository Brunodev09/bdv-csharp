#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// Procedural audio: a dungeon game's whole soundscape from code, no audio files.
//
//   dotnet run sketches/synth_demo.cs                     # render, analyse, write shots/synth/*.wav + sheet.png
//   dotnet run sketches/synth_demo.cs -- --shot out.png   # put the contact sheet somewhere else
//   dotnet run sketches/synth_demo.cs -- --play           # ...and play them all (and the ambient bed)
//
// Each recipe is a few lines of Synth. You can't listen to them from here, so the sketch checks them
// the way you would check a render: numbers (peak, DC, length, where the spectral energy sits) and a
// picture (waveform + spectrogram per sound in the sheet). Every sound must pass its checks or the
// sketch prints SYNTH DEMO FAIL.
using BdvEngine;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;

CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
var cli = Environment.GetCommandLineArgs();
string sheet = Arg("--shot") ?? "shots/synth/sheet.png";
string outDir = Path.GetDirectoryName(Path.GetFullPath(sheet))!;
bool play = Array.IndexOf(cli, "--play") >= 0;

var sounds = new List<(string name, Sound s, Func<Sound, string?> check)>();
var clock = System.Diagnostics.Stopwatch.StartNew();
void Add(string name, Sound s, Func<Sound, string?>? check = null) => sounds.Add((name, s, check ?? (_ => null)));

// ── weapons ────────────────────────────────────────────────────────────────

// Sword whoosh: band-passed noise whose centre sweeps up and back down as the blade passes.
Add("sword_whoosh", Synth.Render(0.45f, s =>
    s.Noise().BandPass(s.Ramp((0, 500), (0.17f, 2800), (0.42f, 600)), q: 2.2f)
             .Gain(s.Ramp((0, 0), (0.16f, 1), (0.42f, 0)))
  + s.Noise().BandPass(s.Ramp((0, 1500), (0.17f, 6000), (0.42f, 1800)), q: 4f)
             .Gain(s.Ramp((0, 0), (0.17f, 0.35f), (0.3f, 0))), seed: 1).Normalize(),
    s => Expect(Centroid(s) is > 800 and < 5000, "centroid in the air band"));

// Metal clang: a plate struck hard — dense inharmonic ring plus the tick of contact.
Add("metal_clang", Synth.Render(1.6f, s =>
    s.Strike(380, Modes.Plate, decay: 1.4f, hardness: 0.9f)
  + s.Noise().HighPass(4000).Env(0.0005f, 0.03f) * 0.3f, seed: 2).Normalize(),
    s => Expect(AudioAnalysis.ActiveDuration(s) > 0.8f && Dominant(s) > 300, "rings, metallic partials"));

// Sword clash: two blades — a bright high ring and a short scrape.
Add("sword_clash", Synth.Render(1.0f, s =>
    s.Strike(1240, Modes.Plate, decay: 0.8f, hardness: 1f) * 0.8f
  + s.Strike(1730, Modes.Bar, decay: 0.5f, hardness: 1f) * 0.4f
  + s.Noise().BandPass(s.Exp(5000, 2500, 0.12f), q: 3).Env(0.001f, 0.12f) * 0.5f, seed: 3).Normalize(),
    s => Expect(Centroid(s) > 1500, "bright"));

// Bow release: a low, very bright pluck with a noisy snap.
Add("bow_twang", Synth.Render(0.9f, s =>
    s.Pluck(98, decay: 0.6f, brightness: 0.95f, pick: 0.1f)
  + s.Noise().HighPass(2500).Env(0.0005f, 0.02f) * 0.4f, seed: 4).Normalize(),
    s => Expect(Dominant(s, 60, 150) is > 90 and < 106, "pitched near 98 Hz"));

// ── doors, feet, the dungeon itself ────────────────────────────────────────

// Wood door creak: stick-slip — a jittery click train exciting the wood's resonances, swelling.
Add("door_creak", Synth.Render(1.8f, s =>
{
    var rate = 28 + 22 * s.Sine(0.7f) + 8 * s.Noise().OnePole(3) * 10;
    var clicks = s.Pulse(rate, width: 0.03f).HighPass(300);
    var body = clicks.BandPass(620, q: 14) + clicks.BandPass(1130, q: 16) * 0.7f + clicks.BandPass(1960, q: 18) * 0.4f;
    return body.Gain(s.Ramp((0, 0), (0.25f, 0.8f), (1.0f, 1), (1.55f, 0.6f), (1.8f, 0)));
}, seed: 5).Normalize(), s => Expect(Centroid(s) is > 500 and < 2500, "woody mid band"));

// Footsteps on stone: six takes, each a heel thud then a scuff, never identical.
var steps = Synth.Variations(6, 0.28f, s =>
    s.Noise().LowPass(s.Rand(500, 800), q: 1.1f).Env(0.001f, 0.07f)
  + s.Noise().BandPass(s.Rand(1800, 3200), q: 1.5f).Env(0.004f, 0.08f).At(s.Rand(0.03f, 0.06f)) * 0.12f
  + s.Sine(s.Exp(140, 60, 0.05f)).Env(0.001f, 0.06f) * 0.6f, seed: 6)
    .Select(x => x.RemoveDc().Normalize()).ToArray();
Add("footstep_1", steps[0], s => Expect(Centroid(s) < 2500, "a thud, not a hiss"));
Add("footstep_2", steps[1]);
Add("footsteps_walk", Synth.Render(2.2f, s =>
    s.Mix(Enumerable.Range(0, 4).Select(i => s.Sample(steps[i % steps.Length], at: 0.1f + i * 0.5f) * (i % 2 == 0 ? 1f : 0.85f)))
     .Reverb(0.6f, wet: 0.12f), seed: 7).Normalize(),
    s => Expect(Peaks(s, 0.5f) >= 4, "four distinct steps"));

// Water drip in a cave: a bubble — a sine sweeping sharply up — and the cave answering.
Add("water_drip", Synth.Render(1.5f, s =>
    s.Sine(s.Exp(700, 2600, 0.035f)).Env(0.0005f, 0.05f).Reverb(1.3f, wet: 0.5f, damp: 0.3f), seed: 8).Normalize(),
    s => Expect(AudioAnalysis.ActiveDuration(s) > 0.6f, "reverb tail rings on"));

// Torch: crackle (random clicks, band-passed) over a soft roar.
Add("torch_crackle", Synth.Render(3f, s =>
    s.Dust(18).BandPass(2500, q: 0.7f) * 4f
  + s.Dust(90).HighPass(3500) * 1.2f
  + s.Pink().BandPass(350, q: 0.7f) * 0.25f, seed: 9).RemoveDc().Normalize(),
    s => Expect(AudioAnalysis.BandEnergy(s, 1000, 8000) > 0.2f, "crackle in the highs"));

// Wind gust: pink noise through a slowly wandering resonant band-pass.
Add("wind_gust", Synth.Render(4f, s =>
    s.Pink().BandPass(500 + 350 * s.Sine(0.23f) + 200 * s.Noise().OnePole(0.8f) * 8, q: 2.5f)
     .Gain(s.Ramp((0, 0), (1.5f, 1), (2.6f, 0.7f), (4f, 0))), seed: 10).Normalize(),
    s => Expect(Centroid(s) < 1500, "low and airy"));

// ── fire and magic ─────────────────────────────────────────────────────────

// Fireball launch: a rising roar with crackle — brown noise opening up, then trailing off.
Add("fireball_whoosh", Synth.Render(1.3f, s =>
    s.Brown().LowPass(s.Ramp((0, 200), (0.5f, 2200), (1.3f, 400)), q: 1.2f).Gain(s.Ramp((0, 0), (0.45f, 1), (1.3f, 0)))
  + s.Dust(90).BandPass(3000, q: 1).Gain(s.Ramp((0, 0), (0.4f, 0.8f), (1.1f, 0))) * 1.5f, seed: 11).Normalize(),
    s => Expect(Centroid(s) < 2500, "a roar"));

// Fireball impact: thump (dropping sine) + blast (noise through a closing low-pass) + grit + room.
Add("fireball_boom", Synth.Render(2.4f, s =>
    (s.Sine(s.Exp(110, 38, 0.4f)).Env(0.002f, 0.6f) * 0.9f
   + s.Noise().LowPass(s.Exp(4000, 120, 0.9f), q: 0.8f).Env(0.003f, 1.2f)
   + s.Brown().LowPass(300).Env(0.01f, 1.8f) * 0.8f)
    .Drive(1.8f).Reverb(1.6f, wet: 0.25f, damp: 0.6f), seed: 12).Normalize(),
    s => Expect(Centroid(s) < 800 && AudioAnalysis.ActiveDuration(s) > 1f, "deep and long"));

// Magic zap: FM with a falling index (bright → pure) on a rising pitch, plus a high shimmer.
Add("magic_zap", Synth.Render(0.7f, s =>
    s.Fm(s.Exp(500, 1400, 0.25f), ratio: 1.5f, index: s.Line(9, 0.5f, 0.5f)).Env(0.004f, 0.5f)
  + s.Sine(s.Exp(2400, 3600, 0.4f)).Env(0.01f, 0.35f) * s.Sine(32).Abs() * 0.3f, seed: 13).Normalize(),
    s => Expect(Centroid(s) > 1000, "bright"));

// Heal / pickup chime: a rising FM-bell arpeggio in a little space.
Add("magic_chime", Synth.Render(2.2f, s =>
    s.Mix(new[] { 72, 76, 79, 84 }.Select((n, i) =>
        s.Fm(Synth.Midi(n), ratio: 2f, index: s.Exp(3, 0.1f, 0.4f)).Env(0.002f, 1.2f).At(i * 0.09f) * 0.5f))
     .Reverb(1.4f, wet: 0.3f, damp: 0.3f), seed: 14).Normalize(),
    s => Expect(Dominant(s, 400, 2000) is > 500 and < 1100, "around C5–C6"));

// ── music and voices ───────────────────────────────────────────────────────

// Lute: a Karplus–Strong phrase in D minor, slightly humanised, through a small body resonance.
Add("lute_phrase", Synth.Render(4.2f, s =>
{
    string[] notes = { "D4", "F4", "A4", "D5", "C5", "A4", "F4", "G4", "A4", "E4", "D4" };
    float[] beats = { 0, 0.3f, 0.6f, 0.9f, 1.5f, 1.8f, 2.1f, 2.4f, 2.7f, 3.0f, 3.3f };
    var line = s.Mix(notes.Select((n, i) =>
        s.Pluck(Synth.Note(n), decay: 1.6f, brightness: 0.45f, pick: 0.18f).At(beats[i] + s.Rand(0, 0.015f))
        * s.Rand(0.7f, 1f)));
    return line.Peak(210, 4, q: 2).Peak(420, 3, q: 2).HighShelf(4000, -6).Reverb(1.2f, wet: 0.2f);
}, seed: 15).Normalize(), s => Expect(Dominant(s, 200, 800) is > 280 and < 600, "D4..D5 range"));

// Goblin chatter: quick high syllables — random vowels, rising/falling pitch, short gaps.
Add("goblin_chatter", Synth.Render(1.6f, s =>
{
    var goblin = Vowel.All.Select(v => v.Scale(1.35f)).ToArray();
    var syllables = new List<Sig>();
    float t = 0.02f;
    while (t < 1.4f)
    {
        float len = s.Rand(0.07f, 0.16f), p0 = s.Rand(320, 520), p1 = p0 * s.Rand(0.75f, 1.35f);
        var v1 = s.Pick(goblin); var v2 = s.Pick(goblin);
        syllables.Add(s.Voice(s.Exp(p0, p1, len), v1, v2, s.Line(0, 1, len), breath: 0.25f, jitter: 0.04f)
                       .Env(0.01f, len, hold: len * 0.4f).At(t));
        t += len + s.Rand(0.02f, s.Chance(0.25f) ? 0.2f : 0.06f);
    }
    return s.Mix(syllables).HighShelf(1800, 6).Drive(1.5f);   // a nasal edge
}, seed: 16).Normalize(), s => Expect(Centroid(s) is > 400 and < 4000 && Peaks(s, 0.3f, gapSeconds: 0.02f) >= 6, "a run of voiced syllables"));

// Ogre growl: low glottal buzz morphing O → A, rough and driven, with a slow tremble.
Add("ogre_growl", Synth.Render(1.8f, s =>
    s.Voice(s.Ramp((0, 70), (0.6f, 95), (1.8f, 60)), Vowel.O.Scale(0.8f), Vowel.A.Scale(0.8f), s.Line(0, 1),
            breath: 0.35f, jitter: 0.08f)
     .Gain(1 - 0.35f * s.Sine(9).Abs()).Drive(3f).LowPass(2500)
     .Adsr(0.15f, 0.3f, 0.8f, 0.5f), seed: 17).Normalize(),
    s => Expect(Centroid(s) < 1200, "low"));

// Heartbeat: lub-dub, three beats at 72 bpm — dropping sine thumps, felt more than heard.
Add("heartbeat", Synth.Render(2.6f, s =>
    s.Mix(Enumerable.Range(0, 3).SelectMany(i => new[]
    {
        s.Sine(s.Exp(70, 40, 0.1f)).Env(0.004f, 0.16f).At(i * 0.83f),
        s.Sine(s.Exp(60, 35, 0.1f)).Env(0.004f, 0.14f).At(i * 0.83f + 0.25f) * 0.7f,
    })).LowPass(180), seed: 18).Normalize(),
    s => Expect(Centroid(s) < 200 && Peaks(s, 0.2f) >= 6, "six thumps, sub-bass"));

// Bell toll: Risset's bell, long.
Add("bell_toll", Synth.Render(6f, s => s.Bell(220, decay: 9f), seed: 19).FadeOut(0.3f).Normalize(),
    s => Expect(AudioAnalysis.ActiveDuration(s) > 3f, "long ring"));

// ── interface ──────────────────────────────────────────────────────────────

Add("ui_click", Synth.Render(0.06f, s => s.Sine(s.Exp(2200, 1400, 0.03f)).Env(0.0005f, 0.035f), seed: 20).Normalize(0.7f),
    s => Expect(s.Duration < 0.1f, "short"));
Add("coin_pickup", Synth.Render(0.35f, s =>
    s.Square(Synth.Note("B5")).Env(0.001f, 0.08f, hold: 0.05f) * 0.5f
  + s.Square(Synth.Note("E6")).Env(0.001f, 0.25f, hold: 0.05f).At(0.07f) * 0.5f, seed: 21).Normalize(0.8f),
    s => Expect(Dominant(s, 900, 1600) is > 950 and < 1400, "B5/E6"));

// ── a dark ambient bed (stereo) ────────────────────────────────────────────

Add("dark_ambience", Synth.RenderStereo(8f, s =>
{
    var drone = s.Saw(55 + 0.4f * s.Sine(0.07f)) + s.Saw(55.3f) + s.Saw(82.6f + 0.3f * s.Sine(0.05f)) * 0.6f;
    var bed = drone.LowPass(220 + 140 * s.Sine(0.09f), q: 1.5f) * 0.25f
            + s.Brown().LowPass(160) * 0.8f
            + s.Pink().BandPass(900 + 300 * s.Sine(0.13f), q: 4) * 0.12f;
    var (l, r) = bed.ReverbStereo(3.5f, wet: 0.5f, damp: 0.6f, predelay: 0.03f);
    return (l.FadeIn(1.5f).FadeOut(1.5f), r.FadeIn(1.5f).FadeOut(1.5f));
}, seed: 22).Normalize(0.8f), s => Expect(Centroid(s) < 600 && s.Channels == 2, "dark, wide"));

// ── analyse, write, check ───────────────────────────────────────────────────

double renderMs = clock.Elapsed.TotalMilliseconds;
Directory.CreateDirectory(outDir);
int failed = 0;
Console.WriteLine($"{"sound",-16} summary");
foreach (var (name, s, check) in sounds)
{
    s.SaveWav(Path.Combine(outDir, name + ".wav"));
    var problems = new List<string>();
    if (s.Peak > 0.95f) problems.Add($"peak {s.Peak:F2} > 0.95");
    if (AudioAnalysis.NonFinite(s) > 0) problems.Add("NaN/Inf");
    if (MathF.Abs(AudioAnalysis.Dc(s)) > 0.01f) problems.Add($"DC {AudioAnalysis.Dc(s):F3}");
    if (s.Rms < 0.01f) problems.Add("near-silent");
    if (s.Duration < 0.03f || s.Duration > 10f) problems.Add($"duration {s.Duration:F2}s");
    var specific = check(s);
    if (specific != null) problems.Add(specific);
    if (problems.Count > 0) failed++;
    Console.WriteLine($"{name,-16} {s.Describe()}  {(problems.Count == 0 ? "ok" : "FAIL: " + string.Join("; ", problems))}");
}

AudioAnalysis.SaveSheet(sheet, sounds.Select(x => (x.name, x.s)).ToList(), columns: 4);
Console.WriteLine($"SYNTH rendered {sounds.Count} sounds ({sounds.Sum(x => x.s.Duration):F1}s of audio) in {renderMs:F0} ms");
Console.WriteLine($"SYNTH wrote {sounds.Count} wavs to {outDir}, sheet {sheet}");
Console.WriteLine(failed == 0 ? $"SYNTH DEMO PASS — {sounds.Count} sounds" : $"SYNTH DEMO FAIL — {failed} of {sounds.Count}");

if (play) Audition();
return failed == 0 ? 0 : 1;

// ── helpers ─────────────────────────────────────────────────────────────────

void Audition()
{
    if (!AudioManager.HasDevice) { Console.WriteLine("no audio device"); return; }
    Console.WriteLine($"audio: {AudioManager.Backend}, effects: {AudioManager.EffectsBackend}");
    foreach (var (name, s, _) in sounds)
    {
        AudioManager.Load(name, s);
        Console.WriteLine($"playing {name}");
        AudioManager.Play(name);
        Wait(Math.Min(s.Duration, 4f) + 0.3f);
    }
    // The generative bed: the drone plus drips, crackle and a far-off growl, placed around you.
    AudioManager.Load("drip", sounds.First(x => x.name == "water_drip").s);
    AudioManager.Load("growl", sounds.First(x => x.name == "ogre_growl").s);
    AudioManager.Load("crackle", sounds.First(x => x.name == "torch_crackle").s);
    var bed = new AmbientBed("dungeon", seed: 1)
        .Drone("dark_ambience", volume: 0.6f, wobble: 0.4f)
        .Drone("crackle", volume: 0.25f, wobble: 0.6f, wobbleSeconds: 3f)
        .Scatter("drip", 0.7f, 3f, volume: 0.6f, radius: 10f, minRadius: 3f)
        .Scatter("growl", 6f, 12f, volume: 0.4f, radius: 25f, minRadius: 15f, referenceDistance: 8f);
    AudioManager.SetReverb(ReverbPreset.Cave, 0.4f);
    Console.WriteLine("ambient bed for 15s (muffled for the middle 5)");
    bed.Start(fadeIn: 2f);
    for (int i = 0; i < 150; i++)
    {
        AudioManager.Muffle = i is > 50 and < 100 ? 0.8f : 0f;
        Wait(0.1f);
    }
    bed.Stop(2f);
    Wait(2.2f);
}

static void Wait(float seconds)
{
    var end = DateTime.UtcNow.AddSeconds(seconds);
    while (DateTime.UtcNow < end) { AudioManager.Update(); Thread.Sleep(10); }
}

static string? Expect(bool ok, string what) => ok ? null : $"expected {what}";
static float Centroid(Sound s) => AudioAnalysis.SpectralCentroid(s);
static float Dominant(Sound s, float lo = 30, float hi = 16000) => AudioAnalysis.DominantFrequency(s, lo, hi);

// Count separate loud events: rises above `rel` × peak after at least `gapSeconds` below it.
static int Peaks(Sound s, float rel, float gapSeconds = 0.08f)
{
    var x = s.ToMono().Samples;
    float thr = s.Peak * rel;
    int gap = (int)(gapSeconds * s.SampleRate), count = 0, quiet = gap;
    int win = s.SampleRate / 200;
    for (int i = 0; i < x.Length; i += win)
    {
        float m = 0;
        for (int k = i; k < Math.Min(x.Length, i + win); k++) m = MathF.Max(m, MathF.Abs(x[k]));
        if (m > thr) { if (quiet >= gap) count++; quiet = 0; }
        else quiet += win;
    }
    return count;
}

string? Arg(string flag)
{
    int i = Array.IndexOf(cli, flag);
    return i >= 0 && i + 1 < cli.Length ? cli[i + 1] : null;
}
