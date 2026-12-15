## Procedural audio — sounds from code

You can make a game's whole soundscape with no audio files: write a **recipe** (a lambda that
builds a signal from oscillators, noise, envelopes, filters, resonators and effects), render it
offline into a `Sound`, load it as a clip. Rendering is fast (the demo's 23 sounds, 48 s of audio, render in ~0.7 s) and
**deterministic**: same recipe + seed = same samples, bit for bit.

```csharp
// render → load → play. Reads like a WebAudio patch.
var whoosh = Synth.Render(0.45f, s =>
    s.Noise().BandPass(s.Ramp((0, 500), (0.17f, 2800), (0.42f, 600)), q: 2.2f)   // sweeping band of air
             .Gain(s.Ramp((0, 0), (0.16f, 1), (0.42f, 0))));
AudioManager.Load("whoosh", whoosh.Normalize());
AudioManager.Play("whoosh");

var clang = Synth.Render(1.6f, s =>
    s.Strike(380, Modes.Plate, decay: 1.4f, hardness: 0.9f)        // the ring
  + s.Noise().HighPass(4000).Env(0.0005f, 0.03f) * 0.3f);          // the tick of contact
AudioManager.Load("clang", clang.Normalize());
AudioManager.PlayAt("clang", hitPoint, new() { PitchVariation = 0.06f });
```

**You can't hear it — measure it.** `sound.Describe()` prints duration, peak, RMS, DC, spectral
centroid, dominant frequency and how long it actually rings. `AudioAnalysis.SaveSheet(path, ...)`
writes a PNG with a waveform and spectrogram per sound — look at it like a screenshot.
`sound.SaveWav(path)` for a human to listen to.

```
metal_clang  1.60s mono peak=0.90 rms=0.043 dc=+0.0001 centroid=787Hz dominant=380Hz rings=0.83s
```

### The recipe toolkit (`s` is the `SynthContext`, every result is a `Sig`)

| | |
|---|---|
| oscillators | `s.Sine(f)`, `s.Saw(f)`, `s.Square(f)`, `s.Pulse(f, width)`, `s.Triangle(f)` — saw/square/pulse are band-limited (polyBLEP) |
| FM | `s.Fm(f, ratio, index)`; or any phase modulation: `s.Sine(220, pm: s.Sine(440) * 3)` |
| noise | `s.Noise()` white, `s.Pink()`, `s.Brown()`, `s.Dust(perSecond)` random clicks, `s.Impulse(at)` |
| envelopes (0..1) | `s.Env(attack, decay, hold)` (exponential, −60 dB at `decay`), `s.Adsr(a, d, s, r, gate)`, `s.Line(a, b, t)`, `s.Exp(a, b, t)` (for pitch/cutoff sweeps), `s.Ramp((t, v), ...)` |
| instruments | `s.Pluck(f, decay, brightness, pick)` (Karplus–Strong, tuned to < 1 cent), `s.Strike(f, Modes.X, decay, hardness)`, `s.Modal(exciter, f, Modes.X, decay)`, `s.Bell(f)`, `s.Voice(pitch, Vowel.A, Vowel.O, morph)` (formants) |
| filters (`Sig.`) | `.LowPass(f, q)`, `.HighPass`, `.BandPass`, `.Notch`, `.Peak(f, dB, q)`, `.LowShelf(f, dB)`, `.HighShelf`, `.LowPass24`, `.OnePole(f)`, `.Formant(vowel)` |
| shaping | `.Drive(amount)` (tanh), `.Fold`, `.Clip`, `.Crush(bits, downsample)`, `.Map(x => ...)` |
| time / space | `.At(seconds)` (place an event), `.Delay(time, feedback, wet, damp)`, `.Reverb(decay, wet, damp, predelay)`, `.ReverbStereo(...)`, `.Convolve(s.Room(decay))`, `.Pan(p)` |
| mixing | `a + b`, `a * b` (ring mod / VCA), `a * 0.5f`, `.Gain(sig)`, `.Db(-6)`, `s.Mix(list)`, `list.Sum()` |
| per-take randomness | `s.Rand(lo, hi)`, `s.RandInt`, `s.Pick(...)`, `s.Chance(p)` |
| music helpers | `Synth.Note("C#4")`, `Synth.Midi(69)` |

Mode sets for `Strike`/`Modal`: `Modes.Plate` (swords, armour, pans), `Modes.Bar` (anvil, chain),
`Modes.Bell` (Risset's bell), `Modes.Wood` (knocks, doors), `Modes.Glass`. Vowels: `Vowel.A/E/I/O/U`,
`.Scale(1.35f)` for a small throat (goblin), `.Scale(0.8f)` for a big one (ogre).

**Every parameter is a number OR a signal.** `s.Sine(220)` and `s.Sine(220 + 8 * s.Sine(5))`
(vibrato) are the same call; `.LowPass(s.Exp(4000, 120, 0.9f))` is a closing filter. That's how
sweeps, whooshes, growls and zaps are built.

**Place events in time with `.At(t)`.** Every generator starts at 0 and lasts the whole render:

```csharp
var lute = Synth.Render(3f, s => s.Mix(
    new[] { "D4", "F4", "A4", "D5" }.Select((n, i) => s.Pluck(Synth.Note(n), decay: 1.6f).At(i * 0.3f))));
```

`Sound` post-processing (each returns a new Sound): `.Normalize(0.9f)`, `.Gain`, `.FadeIn/FadeOut`,
`.Trim()` (silence), `.RemoveDc()`, `.Reverb(decay, wet)` (bakes a tail, extending the clip),
`.Apply(sig => sig.LowPass(800), tail)` (any Sig chain over an existing clip), `.Concat`,
`.ToMono()`, `Sound.FromWav(path)`, `.SaveWav(path)` (16-bit or `bits: 32` float).
`Synth.RenderStereo(sec, s => (left, right))` for music and beds.

### Variations — so it never sounds like one sample on repeat

```csharp
AudioManager.Load("step", Synth.Variations(6, 0.28f, s =>
    s.Noise().LowPass(s.Rand(500, 800)).Env(0.001f, 0.07f)                       // heel
  + s.Noise().BandPass(s.Rand(1800, 3200)).Env(0.004f, 0.08f).At(s.Rand(0.03f, 0.06f)) * 0.12f));
AudioManager.Play("step");      // a random take each time, never the same one twice running
```

Anything drawn from `s.Rand` (and all noise) differs per take. Combine with
`PitchVariation`/`VolumeVariation` on the play for even more spread.

### Playing: options, handles, buses

```csharp
var h = AudioManager.PlayAt("torch", pos, new() {
    Loop = true, Volume = 0.6f, ReferenceDistance = 2, MaxDistance = 25,
    PitchVariation = 0.05f, VolumeVariation = 0.2f, Priority = 1, FadeIn = 0.5f, ReverbSend = 0.6f });
h.SetPosition(p); h.SetVolume(0.3f); h.SetPitch(1.2f); h.FadeTo(0f, 2f);
h.Stop(fadeSeconds: 0.5f);                          // ends a loop without a click

AudioManager.Play("click", new() { Channel = AudioChannel.Ui, Pan = -0.5f });
AudioManager.PlayMusic("theme", volume: 0.7f, fade: 2f);   // crossfades from the current track

AudioManager.MasterVolume / SfxVolume / MusicVolume / AmbienceVolume / UiVolume = 0.8f;
AudioManager.LoadPcm("blip", floats, 44100);        // raw samples; REPLACES (stops users first)
```

Option structs have sensible defaults — write only what you change: `new() { Loop = true }`.

### Voice management (on by default)

- At most `AudioManager.MaxVoices` (32) sounds hold a real voice. When full, the lowest
  `Priority` gives way, then the quietest (`StealPolicy = VoiceSteal.Oldest` to prefer age); if the
  newcomer is the weakest, it's the one dropped.
- **Inaudible sounds aren't started**: below `MinAudibleGain` (1%) at the listener, or **beyond
  their `MaxDistance`** (`CullBeyondMaxDistance`, on by default — OpenAL's clamped curve never drops
  below 1% at the defaults, so without this every far torch would hold a voice forever).
- **Loops go virtual instead of dying**: out of earshot or outranked, a loop releases its voice but
  keeps its clock, and comes back (at the right point in the loop) when the listener walks up.
  `handle.IsVirtual` tells you; everything else on the handle works the same.
- Per clip: `AudioManager.ConfigureClip("hit", maxInstances: 3, minInterval: 0.03f)` — the oldest
  copy gives way, and ten hits in one frame become one.
- `AudioManager.Stats` (real / virtual / stolen / skipped / throttled) for an overlay.

### Muffle and reverb on the mix

```csharp
AudioManager.Muffle = 0.8f;                         // underwater, stunned, behind a door: glides there
AudioManager.SetReverb(ReverbPreset.Cave, mix: 0.4f);   // Room, Hallway, StoneCorridor, Cave, Arena, Forest, Underwater
AudioManager.EffectsBackend;                        // which one you got — see below
```

The muffle applies to Sfx and Ambience (and Music if `MuffleMusic`), never Ui. Reverb send is per
play (`ReverbSend`, default 1 for Sfx/Ambience, 0 for Music/Ui).

**Backends — know which one you're on.** `AudioManager.EffectsBackend` says:

| backend | when | muffle | reverb |
|---|---|---|---|
| `EFX (OpenAL Soft)` | Windows, Linux, Intel Macs; Apple Silicon only with an arm64 OpenAL Soft (`Silk.NET.OpenAL.Soft.Native` ≥ 1.23.1) | real low-pass on every source | aux-slot reverb with the EFX presets |
| `ASA (Apple OpenAL)` | Apple Silicon with the engine's current package (its OpenAL Soft native is x64-only, so macOS's own OpenAL loads) | per-source occlusion (a low-pass, −40 dB at 1) | Apple's room reverb, picked by the preset's decay |
| `none` | anything else | volume duck (−6 dB at 1) | **no-op** — bake it: `sound.Reverb(...)` |

Baking is also right for a sound that should always be "in a cave" regardless of the mix.

### Ambient beds — ambience that never loops audibly

```csharp
var cave = new AmbientBed("cave", seed: 3)
    .Drone("cave_tone", volume: 0.5f, wobble: 0.4f)          // loops whose levels drift independently
    .Drone("wind", volume: 0.3f, wobble: 0.7f)
    .Scatter("drip", minGap: 0.8f, maxGap: 4f, radius: 12f)  // one-shots at random times, placed around you
    .Scatter("growl", 15f, 40f, volume: 0.35f, radius: 30f, minRadius: 18f);
cave.Start(fadeIn: 3f);
cave.Stop(fadeOut: 2f);              // crossfade beds when the player changes area
cave.Plan(60f);                      // exactly when each scattered sound will fire — check without listening
```

Scattered sounds with a `radius` are positioned in 3D, so those clips must be **mono**.

### Testing audio without ears

`AudioManager.InitLoopback()` (OpenAL Soft only) opens a device that renders into a buffer instead
of the speakers; `AudioManager.RenderMix(seconds)` returns the stereo mix, advancing fades and beds
in step. That's how the gate *measures* the muffle (−50 dB above 4 kHz), the reverb tail and the
panning, silently. `AudioManager.Disabled = true` forces the no-device path (servers, CI).

**Rules that matter:**

- **Mono for anything positioned** (`PlayAt`, `AudioSourceComponent`, `Scatter` with a radius).
  `Synth.Render` is mono; `RenderStereo` is for music and beds.
- **Normalize.** Recipes sum freely; end with `.Normalize()` (0.9 peak). Values beyond ±1 clip when
  loaded.
- **Give tails room.** `.Reverb`/`.Delay` on a `Sig` can't outlast the render — render longer, or
  bake with `Sound.Reverb`, which extends the clip.
- **`ReferenceDistance` and `MaxDistance` per play** decide audibility as well as loudness; with
  culling on, a sound past `MaxDistance` is not started.

**Not covered**: real-time synthesis (everything renders offline into clips — fine for SFX,
beds and stingers; no live parameter modulation of a playing synth), streaming long files, MP3/OGG,
per-source EFX filters (the muffle is global), HRTF control.

Gates: `dotnet run tools/check_synth.cs` (silent: loopback + muted device);
`dotnet run sketches/synth_demo.cs` renders 23 sounds to `shots/synth/` (+ `sheet.png`) and checks each.
