# Native audio: decoders, Web Audio parity, spatial audio

What the engine adds so a game's whole soundscape runs natively at Chrome quality or better: MP3 and Ogg Vorbis decoding,
`decodeAudioData` for them (Chrome's exact post-processing), `PannerNode('HRTF')` with Chrome's HRTF, a native 3D mixer
built the way a game engine's is (HRTF, distance, cones, air, occlusion, reverb zones, its own thread), streaming playback
and a `fetch`-shaped file read. Gates: `tools/check_audio_codecs.cs`, `tools/check_audio_spatial.cs`,
`tools/check_webaudio.cs` (Chrome parity, now with HRTF and MALLEUS's own graphs).

## 1. Decoding — `AudioCodecs`, `Mp3Decoder`, `VorbisDecoder`

```csharp
DecodedAudio d = AudioCodecs.DecodeFile("vo/demon/a1c8f2771a4e72.mp3");   // planar float, exact length
float[] left = d.Channels[0]; int rate = d.SampleRate;                   // 24000 for Kokoro lines
using var dec = AudioCodecs.OpenFile("music/night.ogg");                  // streaming, ~64 KB window
var l = new float[4096]; var r = new float[4096];
while (dec.ReadPlanar(l, r) > 0) { ... }                                 // no allocation per block
dec.Seek(48000 * 30);                                                    // sample-exact
AudioFormat f = AudioCodecs.Sniff(bytes);                                // by content: Wav / Mp3 / Vorbis
```

| | |
|---|---|
| **MP3** | MPEG-1, 2 and 2.5 Layer III; CBR, VBR, free of allocation once open; mono, stereo, joint (mid/side, intensity — MPEG-1 and LSF); long, short, mixed blocks; bit reservoir with FFmpeg's semantics (a frame whose `main_data_begin` overreaches decodes as Chrome decodes it); ID3v2 (several, footer), ID3v1 and APEv2 skipped; Xing/Info/VBRI frame skipped; **gapless**: LAME/Lavf/Lavc tag → skip encoder delay + 529, trim the padding (what FFmpeg — and so Chrome — outputs). Huffman via two-level lookup tables with the bits in a 64-bit register refilled a few bytes at a time (a pair's lookup depends on a shift of the register, not on a reload from memory) and branch-free signs; requantisation matches FFmpeg's `l3_unscale` rounding for large values; IMDCT and the polyphase synthesis are SIMD (`Vector128`, NEON) — the synthesis matrixing is a fast 32-point DCT run on four time slots at once. |
| **Ogg Vorbis** | Vorbis I: floor 0 and 1, residue 0/1/2, coupling, any block sizes, 1–8 channels; the IMDCT is a DCT-IV (Apple vDSP on macOS, on aligned buffers — deterministic; a managed FFT elsewhere); gapless from granule positions (last page trims the end, a negative start offset trims the beginning). |
| **Threads** | `AudioCodecs.Decode(bytes, threads: 0)` splits a clip across cores and stays **bit-identical** to one sequential decode (gated): MP3 at frame boundaries, each part restarting early enough to rebuild the reservoir and filter-bank state (`MinFramesPerPart` = 100 frames ≈ 2.6 s at 44.1 kHz); Vorbis at sample positions, each part its own decoder seeking with a two-page pre-roll (`MinVorbisFramesPerPart` = 120 000 ≈ 2.5 s at 48 kHz; headers ~0.2 ms, seek ~0.6 ms per part). Many files at once (a loader) go one file per thread. |
| **Determinism** | Every vector multiply-add is an explicit fused one and vDSP runs on 64-byte-aligned buffers, so a decode gives the same bits on every call, thread and seek (the JIT's tiering and managed-array alignment no longer leak into the results). |
| **WAV** | `WavStreamDecoder`: PCM 8/16/24/32 and float, through the same interface. |

Output is float, not clipped (lossy codecs overshoot on loud material). Chrome clips MP3 and not Vorbis — see §2.

**Accuracy (vs Chrome 156's `decodeAudioData` at the file's own rate, `tools/check_audio_codecs.cs`):** real files
(MALLEUS voice lines at 24 kHz, 22.05/32 kHz sfx, a 44.1 kHz joint-stereo ID3 file, three Ogg recordings) max |Δ|
≤ 6e-7, RMS ≤ 6e-8, lengths exact; synthetic vectors driven far past full scale (every MPEG version / mode, reservoir,
VBR + Xing/LAME gapless, ID3, intensity stereo) max ≤ 6e-5 (float rounding of ~10× larger internal values), RMS ≤ 4e-7.
**All 4160 MALLEUS audio files** (every `vo/**/*.mp3`, the raw Ogg/MP3 recordings): lengths identical, peaks within
7e-7, energy within 8e-7 of Chrome's. One deviation, reported not gated: MPEG-2 intensity stereo forced onto a
stream that wasn't encoded with it (`crafted_m2_is.mp3`) — no encoder writes LSF intensity stereo.

**Speed (Release, min of N, concurrently with Chrome on the same busy machine — `sketches/codec_minbench.cs`,
`tools/baselines/codecs/bench_chrome.mjs`):** see the table in §6.

## 2. Web Audio `decodeAudioData` (BdvEngine.WebAudio)

`ctx.decodeAudioData(bytes)` (Promise-style `Task`, plus the legacy `(bytes, success, error)` form and
`decodeAudioDataAsync` on a worker) now takes WAV, MP3 and Ogg Vorbis and applies what Chrome applies to the decoder
output:

- **MP3 is clamped to [-1, 1]** (Chrome takes FFmpeg's interleaved float and converts with clamping); **Vorbis is not**
  (planar output is copied) — measured: Chrome's Vorbis peaks reach 1.05.
- **Resampled to the context rate** with Chrome's decode-time sinc resampler (`WebAudio/Internal/SincResampler.cs`:
  32 taps, Blackman, cutoff 0.9 × the lower Nyquist, 32 kernel offsets, 1024-frame block). 24 → 48 kHz matches to 6e-7;
  other ratios to RMS ≤ 1.3e-6, max ≤ 1.3e-4 at isolated samples where a source position lands exactly on a sample
  and Chrome's double rounding takes the neighbouring kernel pair.
- Junk rejects with `AudioException("EncodingError")`.

## 3. `PannerNode('HRTF')` — Chrome's HRTF (BdvEngine.WebAudio)

`panningModel = "HRTF"` was equal-power before; it is now Blink's HRTF, ported: the IRCAM LISTEN composite set
(`Audio/Spatial/hrtf_ircam_composite.wav`, embedded: 24 azimuths × 10 elevations × 256 taps at 44.1 kHz — the data Chrome
ships) rebuilt per sample rate exactly as `HRTFDatabase`/`HRTFElevation`/`HRTFKernel` do (resampling with Chrome's sinc,
average group delay extracted, 10-frame fade, 8× azimuth interpolation in the frequency domain with dB magnitudes and
blended group delay), and `HRTFPanner` (FFT size 512 at 44.1/48 kHz, nearest-lower elevation, azimuth index with
interpolated delays, a 2048-frame crossfade whenever the index or elevation changes, linear-interpolating delay lines).
Azimuth and elevation follow Chrome's float (`gfx::Vector3dF`) arithmetic, so kernel choices agree; distance and cone
gains per sample when the positions are automated. Tail and latency are reported, so a panner keeps ringing after its
source stops.

Parity (`tools/check_webaudio.cs`, 7 HRTF traces at 44.1/48 kHz: rings of directions, elevations −44…90°, a source
circling the head, stereo input + cone + exponential distance): ≤ 8.6e-4 of the peak, RMS ~1e-6. The residue comes from
the interpolated kernels (the same algorithm in double precision here). Directions exactly on a kernel-index boundary
(every 1.875° of azimuth, 15° of elevation) can pick either neighbour depending on float rounding, in Chrome and here.

## 4. Native spatial audio — `SpatialAudio`

A 3D mixer designed as an engine's own (not a Web Audio graph): voices in preallocated slots, rendered in 128-frame
blocks on the mixer's own thread (OpenAL Soft callback source, direct stereo), every parameter ramped across the block,
no allocation per block.

```csharp
var sa = SpatialAudio.Shared;                                  // on the engine's device (or SpatialAudio.CreateOffline(48000))
sa.Occlusion = new MyRaycastOcclusion();                       // IAudioOcclusion: the game's raycasts
sa.AddZone(ReverbZone.Church(new Vector3(0, 5, -30), new Vector3(8, 6, 15)));
var clip = SpatialClip.Load("vo/sfx/dog_bark/0.mp3");           // or SpatialClip.From(decoded) / From(sound)
var bark = sa.Play(clip, dogPos, new SpatialSettings { ReferenceDistance = 3, MaxDistance = 120, ConeInner = 90, ConeOuter = 220, ConeOuterGain = 0.3f });
bark.SetPosition(p); bark.SetVelocity(v); bark.Stop(0.2f);
// AudioManager.Update() runs sa.Update(): listener from the camera, occlusion queries (OcclusionQueriesPerUpdate per frame)
```

| feature | how | vs Chrome / Web Audio |
|---|---|---|
| HRTF | `HrtfSet`: the same IRCAM heads converted to **minimum-phase** HRIRs (cepstral folding, magnitude kept) + per-ear interaural delay, **bilinear between the four nearest measurements** (taps and delays), applied in the **frequency domain**: both ears' HRIRs packed into one complex spectrum `FFT(hL + i·hR)`, so one FFT in and one inverse FFT out give both ears; delays on fractional (Lagrange) lines; a direction change crossfades the filter within the block | Chrome: nearest kernel of 192 × 10, 1.875° steps, 43 ms crossfades whose 50/50 mixes of two phase responses dip the level. Gated: a tone on a source circling the head — level roughness **0.048 dB vs 0.475 dB** with Chrome's panner; band magnitudes within 0.66 dB mean of Chrome's, ILD ≤ 1.9 dB, ITD ≤ 3 samples. Memory: **245 KB** for the set vs ~8 MB for Chrome's per-rate database. |
| distance | `SpatialDistanceModel` Inverse / Linear / Exponential / None, `ReferenceDistance`, `MaxDistance`, `Rolloff`, plus **`FarFade`** (smooth fade to silence over the last fraction of `MaxDistance` — the inverse law never reaches zero) | Web Audio's three models, plus the fade games need |
| cones | `ConeInner` / `ConeOuter` / `ConeOuterGain` and **`ConeOuterLowpass`** (behind a source it is duller, not just quieter) | Web Audio: gain only |
| air absorption | ISO 9613-1 at `Temperature` / `Humidity` (`AirAbsorptionDbPerMetre`), per voice four one-poles whose cut-off follows distance (loss ∝ f² like air), `AirAbsorption` scale per source (fog > 1) | none in Web Audio; gated: 200 m at 15 °C / 60 %: 1/4/8/10 kHz lose 0.9/10.8/25.0/30.5 dB (ISO 0.8/6.1/22.0/32.9) |
| occlusion / obstruction | `IAudioOcclusion.Occlusion(listener, source, out obstruction)` called on the game thread, round-robin, smoothed on the mixer (`OcclusionSmoothing`); occlusion → `OcclusionGain` + low-pass to `OcclusionLowpass` on the direct path and a reduced reverb send; obstruction → direct low-pass only (`ObstructionLowpass`), room path kept | — |
| reverb zones | `ReverbZone`: box + `BlendDistance`, presets Outdoor/Forest/Room/Hall/Church/Cave; each an 8-line FDN (Householder, per-line HF damping from `HighFrequencyDecay`, input diffusion, pre-delay, early reflections scaled by `Size`); voices send to the zones they stand in, the listener hears the zones it stands in, both blended at the edges; `DefaultZone` covers the rest | convolution reverb is still there in Web Audio; zones are new. Gated: RT60 of church/room/cave within 25 % of `DecayTime`, walking into the church crossfades without a click |
| Doppler | from voice and listener velocities (`SpeedOfSound`, per-source `Doppler`) | gated: 500 Hz approaching at 34 m/s → 554 Hz (555 expected) |
| voices | `MaxVoices` slots (128), quietest one-shot stolen, one-shots past `MaxDistance` not started, silent loops keep their clock without DSP; equal-power panning (`Hrtf = false`) for voices that don't need HRTF; `Spread` toward a centred image | |
| cost | 64 moving HRTF voices + a zone: **122 ms CPU per second of audio** (Release); 16 voices 34–37 ms | real Chrome 156, bare HRTF panners: 270–442 ms / 65 ms; Chrome's algorithm run natively (BdvEngine.WebAudio, vDSP FFTs): 116–118 ms / 37–58 ms |

`SpatialAudio.CreateOffline(rate)` + `Render(span)` renders deterministically without a device (tests, bakes);
`Stats` reports voices, HRTF voices, active zones, render cost, underruns and the sink. On OpenAL Soft's loopback
device (`AudioManager.InitLoopback`) the shared mixer runs without its thread: `AudioManager.RenderMix` pulls its blocks
inside the device callback, so captures are deterministic.

**[malleus-kernel] Master stage and per-voice low-pass** (Web Audio's master `BiquadFilterNode('lowpass')` →
`DynamicsCompressorNode` chain and a source's own low-pass, which MALLEUS's audio host uses for indoors / deafness / muffled
sources): `SpatialAudio.MasterLowpass` (Hz, ≥ 20000 = off; RBJ low-pass with Web Audio's Q of 1 dB) eases toward its
value with time constant `MasterLowpassTime` (log-frequency, as `setTargetAtTime`); `SpatialAudio.MasterCompressor`
(an `AudioCompressor`: Chrome's DynamicsCompressor) runs on the mix after it; `SpatialSettings.Lowpass` (Hz) low-passes
one voice's direct path (it combines with occlusion / obstruction / cone filtering). All allocation-free on the mixer
thread. Gate: `tools/check_audio_spatial.cs` §5b (600 Hz master: 8 kHz −46.7 dB, 200 Hz +0.6 dB; easing; per-voice
1 kHz: 8 kHz −37.8 dB; the compressor at +9 dBFS).

**[malleus-sound] Buses, aux sends, convolution, procedural voices** (what a Web Audio graph does with GainNodes, a
ConvolverNode, StereoPannerNode and AudioBufferSourceNodes — MALLEUS's sound agent plays its whole voice graph on this mixer):

| feature | API | notes |
|---|---|---|
| panning modes | `SpatialSettings.Panning` = `Spatial` (HRTF / equal-power, PannerNode laws incl. the equal-power **stereo** law) · `Direct` (Web Audio up-mix: mono → both ears at unity, stereo L/R) · `Stereo` + `Pan` (StereoPannerNode, mono and stereo laws); HRTF with a stereo input sends L through the left ear's filter and R through the right's | gated to 1e-7 against the Web Audio formulas |
| per-voice low-pass Q | `SpatialSettings.LowpassQ` (linear; Web Audio's Q in dB → 10^(dB/20)) | the direct biquad is bypassed when unfiltered |
| stereo clips, procedural voices | `new SpatialClip(left, right, sr)`; `new SpatialClip(ISpatialSource)` — `Render(left, right, sampleRate)` called on the mixer thread per block (generators, real-time filters) | |
| submixes (buses) | `AddSubmix(new AudioSubmix { Name, Parent, Gain, GainTime, Lowpass, LowpassQ, LowpassTime })` → index for `SpatialSettings.Submix` / `ReverbZone.Submix`; nested (children before parents), eased gain and low-pass, meters `RmsDb` / `PeakDb`; `ClearSubmixes()` when a game unloads; `ReadTap(span)` = the last 8192 frames of the master (spectra) | |
| aux sends | `SpatialSettings.SendTo` (a zone) + `ReverbSend` (an absolute, ramped send taken before the voice's filter, distance and pan — a GainNode off the source); `ReverbZone.Explicit` (no box: heard at `ReturnLevel` into its `Submix`), `InputFrom` (a second zone hears the first one's send: A/B crossfades) | |
| convolution reverb | `ImpulseResponse.Prepare(left, right)` (any thread) → `ReverbZone.SetImpulse(ir)`: non-uniformly partitioned (128 / 1024 / 8192-frame stages, half spectra, both channels in one packed FFT, SIMD multiply-accumulate); the 8192 stage runs on the thread pool (`ConvolutionOnPool`, in line offline); an impulse swaps at a block boundary; a convolver whose input has been silent longer than its impulse is paused (costs nothing, resumes exactly) | partitioned = direct convolution to 2.7e-7; 2 active 2.2 s / 4.5 s convolvers ≈ 12 ms CPU per s each |
| scheduling, clock | `Play(…, startDelay)` starts sample-accurately; `Time` = seconds rendered (the `currentTime` analogue) | |

All allocation-free on the mixer thread. Gate: `tools/check_audio_mixer.cs` (panning laws, Q, submixes and meters,
convolution in line / on the pool, InputFrom, pause and resume, procedural sources, scheduled starts, cost, 0 bytes).

**[malleus-memdiet] Clips kept compressed: `EncodedClip`.** These are "compressed in memory" clips, which Unity and Wwise also
have. The MP3 bytes stay in memory and the mixer decodes each voice as it plays, instead of holding 4 bytes per sample.

```csharp
var clip = SpatialClip.LoadFile(path, streamAboveSeconds: 1, clampUnit: true);   // MP3 > 1 s: encoded; else decoded whole
sa.Play(clip, pos, settings);                                                   // same API, same samples
var (l, r) = clip.Pcm();                                                         // the samples as arrays (tools; decodes)
```

How it plays:
- **Bit-identical.** Every sample a voice reads equals the sample a whole decode (`AudioCodecs.Decode`) gives at that index.
  - The voice's decoder runs forward into a 4,096-sample window.
  - A jump (a start offset, a loop's wrap, a silent loop catching up) re-enters through `Mp3Decoder.Seek`. That seek is
    sample-exact and restarts early enough to be bit-identical to a sequential decode.
  - The first and last 8 samples stay decoded, so the resampler's 4-tap window across a loop's seam never seeks.
- **No allocation on the mixer thread.** Decoders are pooled per clip and rented on the game thread at `Play`.
- **Fast path.** A block whose read range lies inside the clip runs the same cubic-Hermite loop on the window's arrays.

Gate: `tools/check_encoded_clip.cs [folder] [--all]`. It covers:
- every sample of every file;
- 24 seeks per file: random, at the edges, at frame boundaries;
- 51 mixer renders, float clip against encoded clip, all identical: one-shots, loops across their seam at pitches 0.61 / 1 /
  1.37 / 2, start offsets, HRTF and panned, a silenced loop brought back, staggered voices of one clip with decoders reused;
- the cost, and 0 bytes allocated after warm-up.

MALLEUS's 621 recordings: all PASS, 518.9 MB of float PCM → 38.6 MB encoded. Cost: ~0.6 ms of mixer CPU per second of audio
per sounding encoded voice (24 voices: +50–90 % over float clips, in the gate's offline renders).

From the engine's own API:

```csharp
SpatialSound s = AudioManager.PlaySpatial("dog_bark", dogPos, new SpatialSettings { ReferenceDistance = 3 }, volume: 0.8f);
// any loaded clip or group; MP3 / Ogg play from a float decode of their file; scaled by the channel's bus volume;
// AudioManager.MasterVolume scales the whole native mixer
entity.AddComponent(new AudioSourceComponent { Clip = "brook", Loop = true, NativeSpatial = true });
// the component's distances / falloff / volume / pitch / channel carry over; NativeSettings gives cone, air,
// occlusion, spread; position, velocity (from motion) and forward follow the entity every frame
```

## 5. Playback helpers

- `AudioManager.Load(name, path)` now loads MP3 and Ogg as well as WAV (by content); `AudioManager.LoadAsync(name, path)`
  decodes on a worker and uploads on the next `AudioManager.Update()` (no hitch for a voice line or a bank).
- `AudioManager.PlayStream(path, options)` → `AudioStream`: decodes on its own thread into a ~1 s ring while an OpenAL Soft
  callback source plays it (music, long beds; memory = ring + decoder); seamless loop (sample-exact seek to 0),
  `FadeTo`, `Stop(fade)`, follows its bus volume. Without callback buffers it decodes whole and plays a clip.
- `Fetch.fetch(url)` → `FetchResponse` (`ok`, `status`, `arrayBuffer()`, `json()`, `text()`): a URL path is looked up
  under `Fetch.Roots` (add a web game's `public/` folder first) and read on the thread pool; a missing file answers 404.
  `Fetch.BytesAsync` / `Fetch.JsonAsync` are the short forms.

## 6. Measured

Release builds, the shared Apple M4 (10 cores: 4 performance + 6 efficiency) with five other agents at work; two rounds each, min of N per round
(`sketches/codec_minbench.cs` vs `tools/baselines/codecs/bench_chrome.mjs`, `sketches/codec_bench.cs`,
`sketches/spatial_bench.cs` vs `tools/baselines/webaudio/bench_chrome_hrtf.mjs`). Chrome's `performance.now()` is
coarsened to 0.1 ms, so its sub-millisecond figures are ±0.1 ms.

| | native | Chrome 156 |
|---|---|---|
| demon voice line, 2.2 s MP3 24 kHz mono | 0.32 ms | 0.30 ms |
| angel line, 4.7 s MP3 24 kHz mono | 0.84 ms | 0.90–1.00 ms |
| 12 s MP3 32 kHz stereo | 5.35–5.38 ms one thread, **1.95–1.97 ms** threaded | 6.2 ms |
| 8.7 s MP3 44.1 kHz joint stereo | 5.60–5.69 ms one thread, **2.07–2.15 ms** threaded | 5.9–6.1 ms |
| 0.66 s Ogg 48 kHz mono | 0.34 ms | 0.50 ms |
| 23.6 s Ogg 48 kHz stereo | 22.6–22.9 ms one thread, **6.8–6.9 ms** threaded | 20.3–20.6 ms |
| whole MALLEUS corpus (4160 files, 6 h): sum of per-file decodes | 7.1 s one thread per file, 4.9 s threaded, **2.0–2.2 s** wall decoding files in parallel | 17.5 s (sum of per-call times at capture) |
| a long bed played streaming (`AudioStream`) instead of decoded whole | ~1 s ring (384 KB at 48 kHz stereo) + 64 KB file window + the decoder | the whole `AudioBuffer`: 9.1 MB for the 23.6 s bed |
| decoder memory | MP3 ~50 KB per decoder | FFmpeg comparable |
| HRTF data | 245 KB (native set); the Chrome-parity `PannerNode` database (~8 MB at 48 kHz, Blink's layout) is built only if a panner uses HRTF | ~8 MB per sample rate |
| 16 moving HRTF voices | **34–37 ms CPU/s** (with distance, air, occlusion filters, resampling, a church zone) | 65 ms CPU/s (bare HRTF panners, OfflineAudioContext) |
| 64 moving HRTF voices | **122 ms CPU/s** | 270–442 ms CPU/s |

The single-threaded Vorbis decode of the long stereo bed is ~10 % behind Chrome's; threaded it is 3× ahead, and a bed
that streams decodes at ~1000× real time on one thread. The MP3 Huffman stage (about half of an MP3 decode, by a
sampling profile) keeps its bits in a 64-bit register with branch-free signs, which brought one-thread MP3 decoding
level with Chrome's or ahead of it.

## 7. Not covered

- **Opus**: not implemented (CELT + SILK is a large codec; nothing in MALLEUS uses it).
- **FLAC**: not implemented (Chrome decodes it in `decodeAudioData`; no MALLEUS asset uses it).
- LSF intensity stereo on non-conforming streams differs from FFmpeg (see §1).
- `AudioManager.PlayAt` and `AudioSourceComponent` without `NativeSpatial` still use OpenAL's own spatialisation (and
  its voice management, buses, filters and reverb); `PlaySpatial` / `NativeSpatial` opt into the native mixer, whose
  output does not pass through the OpenAL master bus effects (muffle, compressor). AudioManager's OpenAL clips are
  16-bit (a −96 dBFS floor; Chrome keeps float) — `PlaySpatial`, `AudioStream` and BdvEngine.WebAudio stay float.
- The FDN's measured RT60 runs ~15–20 % under `DecayTime`.
- The live `SpatialAudio` sink and `AudioStream` need OpenAL Soft callback buffers (present in the engine's bundled
  OpenAL Soft); on Apple's OpenAL the mixer runs into a null sink and streams fall back to whole-file clips.

Sources: the MP3 Huffman / scalefactor-band tables and the synthesis window are ISO/IEC 11172-3 data
(`Mp3Tables.cs`, generated by `tools/baselines/codecs/gen_mp3_tables.mjs`); the HRTF set is the IRCAM LISTEN
composite C_R0195 as Chromium distributes it (extracted from the installed Chrome's resources; Chromium's licence and
IRCAM's terms apply).

## 8. [wyrdmark-audio] Master WaveShaper and post-pan sends

What WYRDMARK's TS audio graph needs from the native mixer beyond MALLEUS's (its master bus is gain → DynamicsCompressor →
WaveShaper soft clip; its voices send AFTER their panner into stereo convolvers):

| feature | API | notes |
|---|---|---|
| master WaveShaper | `SpatialAudio.MasterShaper = new AudioWaveShaper { Curve = float[], Oversample = 1 \| 2 \| 4 }` — after `MasterCompressor` | Chrome's `ProcessCurve` read (v = (N − 1)(x + 1)/2, linear between neighbours, the end values beyond ±1, NaN → curve[0]); 2× / 4× run the curve between 63-tap Blackman half-band up / down-samplers (`Latency` frames reported); allocation-free |
| post-pan sends | `SpatialSettings.SendPanned = true` (with `SendTo` a convolution zone) | a positional mono voice's explicit send carries its equal-power pan gains (L × gL, R × gR) — Web Audio's PannerNode → GainNode → ConvolverNode wiring, the reverb on the source's side; spread blends toward cos 45° |

Gate: `tools/check_audio_wyrdmark.cs` (curve law; oversample 1 identity below the knee (to float rounding) through a whole mixer; 2× / 4×
passband within 0.05 dB and less aliasing than the plain curve; 0 bytes per block; post-pan send: hard right → right impulse
channel only, centred → both at cos 45°, off → both at the send level). The game's `--selftest audio` exercises both against
the TS AudioEngine's own offline renders (Wyrdmark/Audio/README.md).
