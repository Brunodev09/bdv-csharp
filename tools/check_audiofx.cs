#:project GateKit/GateKit.csproj
#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// WebAudio-parity audio gate.
//
//   dotnet run tools/check_audiofx.cs                 (silent: OpenAL Soft loopback device)
//   dotnet run tools/check_audiofx.cs -- --data out.json   also dump the measured curves (for plots)
//
// Measures what the mixer actually outputs (OpenAL Soft's loopback device renders into a buffer) and
// compares it with Chrome's WebAudio, captured once into tools/baselines/audiofx_chrome_ref.json
// (OfflineAudioContext; regenerate with tools/baselines/audiofx_chrome_ref.mjs):
//
//   1. Compressor: AudioCompressor vs Chrome's DynamicsCompressorNode — static curve, step response,
//      a sine burst — offline, then the same burst through the live mix (RenderMix).
//   2. Filters: AudioFilter vs BiquadFilterNode — frequency response formulas, and the impulse
//      response of an exact (software) voice rendered by the mixer, sample by sample; live changes,
//      glides, the seamless switch of a playing voice; the EFX fallback against its model.
//   3. Start offset and scheduled starts: Chrome's start(when, offset) placement, sample-exact sync
//      of sources given the same StartAt, intro -> loop handover, StartTogether.
//   4. Gains above 1: MaxSourceGain, MasterVolume / bus volumes, ListenerGain; the default clamp kept.
//   5. Pan law: WebAudio law vs StereoPannerNode, mono up-mix, PannerNode 'equalpower' (incl.
//      distance); stereo clips without crosstalk; the default OpenAL law unchanged.
//   6. The live master bus on the real output device (silent: listener gain 0) pulls in real time;
//      on macOS, Apple's OpenAL (silent: master volume 0) degrades as documented.
//   7. No device: every new API is a no-op.
using System.Diagnostics;
using System.Numerics;
using System.Text.Json;
using BdvEngine;
using GateKit;

const int SR = 48000;
var cli = Environment.GetCommandLineArgs();
string? dataOut = Arg("--data");
var data = new Dictionary<string, List<double[]>>();

var refPath = Path.Combine(Gate.Root, "tools", "baselines", "audiofx_chrome_ref.json");
using var refDoc = JsonDocument.Parse(File.ReadAllText(refPath));
var R = refDoc.RootElement;

// ── 1. compressor, offline ───────────────────────────────────────────────────
var compStatic = new Dictionary<string, double>();
var compStep = new Dictionary<string, double>();
var compSine = new Dictionary<string, double>();
foreach (var entry in R.GetProperty("compressor").EnumerateObject())
{
    var st = entry.Value.GetProperty("settings");
    AudioCompressor Make() => new()
    {
        Threshold = st.GetProperty("threshold").GetSingle(), Knee = st.GetProperty("knee").GetSingle(),
        Ratio = st.GetProperty("ratio").GetSingle(), Attack = st.GetProperty("attack").GetSingle(),
        Release = st.GetProperty("release").GetSingle(),
    };
    // Static curve: a held DC level, gain at the end (exactly how the Chrome numbers were taken).
    double worstStatic = 0;
    var curve = new List<double[]>();
    foreach (var row in entry.Value.GetProperty("static").EnumerateArray())
    {
        double db = row[0].GetDouble(), chromeGain = row[1].GetDouble();
        float a = MathF.Pow(10, (float)db / 20);
        var x = new float[(int)(1.5 * SR)];
        Array.Fill(x, a);
        var c = Make();
        c.Process(x, 1, SR);
        double gain = 20 * Math.Log10(Math.Abs(x[^1]) / a);
        double model = Make().CurveDb((float)db) - db;
        worstStatic = Math.Max(worstStatic, Math.Abs(gain - chromeGain));
        curve.Add(new[] { db, chromeGain, gain, model });
    }
    compStatic[entry.Name] = worstStatic;
    data[$"comp_static_{entry.Name}"] = curve;

    // Step response: DC 0.02 | 1.0 (0.25–0.75 s) | 0.02, gain every 32 frames.
    {
        int n = 2 * SR;
        var x = new float[n];
        for (int i = 0; i < n; i++) { double t = i / (double)SR; x[i] = t >= 0.25 && t < 0.75 ? 1f : 0.02f; }
        var y = (float[])x.Clone();
        Make().Process(y, 1, SR);
        var chrome = entry.Value.GetProperty("stepGain");
        double worst = 0; int k = 0;
        var trace = new List<double[]>();
        for (int i = 0; i < n; i += 32, k++)
        {
            double g = y[i] / x[Math.Max(0, i - 288)];
            double cg = chrome[k].GetDouble();
            worst = Math.Max(worst, Math.Abs(20 * Math.Log10(Math.Max(g, 1e-9)) - 20 * Math.Log10(Math.Max(cg, 1e-9))));
            if (k % 4 == 0) trace.Add(new[] { i / (double)SR, cg, g });
        }
        compStep[entry.Name] = worst;
        data[$"comp_step_{entry.Name}"] = trace;
    }
    // Sine burst, decimated output samples.
    {
        var x = SineBurst();
        Make().Process(x, 1, SR);
        var chrome = entry.Value.GetProperty("sineDecim7");
        double worst = 0; int k = 0;
        for (int i = 0; i < x.Length; i += 7, k++) worst = Math.Max(worst, Math.Abs(x[i] - chrome[k].GetDouble()));
        compSine[entry.Name] = worst;
    }
}
// Chunked processing must equal one long call (the audio thread feeds arbitrary block sizes).
bool chunkExact;
{
    var a = SineBurst(); var b = (float[])a.Clone();
    new AudioCompressor().Process(a, 1, SR);
    var c = new AudioCompressor();
    var rng = new Random(3);
    for (int i = 0; i < b.Length;) { int n = Math.Min(rng.Next(1, 700), b.Length - i); c.Process(b.AsSpan(i, n), 1, SR); i += n; }
    chunkExact = a.AsSpan().SequenceEqual(b);
}
float makeupDefault = new AudioCompressor().MakeupGainDb;

// ── 2a. filter formulas vs getFrequencyResponse ─────────────────────────────
var freqs = R.GetProperty("biquadFreqs").EnumerateArray().Select(e => e.GetSingle()).ToArray();
var biquads = R.GetProperty("biquad").EnumerateArray().ToArray();
AudioFilter FilterOf(JsonElement b) => new()
{
    Type = b.GetProperty("type").GetString() switch
    {
        "lowpass" => AudioFilterType.LowPass, "highpass" => AudioFilterType.HighPass, "bandpass" => AudioFilterType.BandPass,
        "notch" => AudioFilterType.Notch, "peaking" => AudioFilterType.Peaking, "lowshelf" => AudioFilterType.LowShelf,
        "highshelf" => AudioFilterType.HighShelf, _ => AudioFilterType.AllPass,
    },
    Frequency = b.GetProperty("frequency").GetSingle(), Q = b.GetProperty("Q").GetSingle(), Gain = b.GetProperty("gain").GetSingle(),
};
double worstFormula = 0; string worstFormulaAt = "";
foreach (var b in biquads)
{
    var f = FilterOf(b);
    var mag = b.GetProperty("magDb").EnumerateArray().Select(e => e.GetDouble()).ToArray();
    for (int i = 0; i < freqs.Length; i++)
    {
        if (mag[i] < -100) continue;
        double e = Math.Abs(f.ResponseDb(freqs[i], SR) - mag[i]);
        if (e > worstFormula) { worstFormula = e; worstFormulaAt = $"{f.Type} {f.Frequency}Hz q={f.Q} @ {freqs[i]:F0}Hz"; }
    }
}

// ── loopback ────────────────────────────────────────────────────────────────
bool loopback = AudioManager.InitLoopback(SR);
string describe = loopback ? AudioManager.Describe() : "loopback unavailable";
var L = new LoopResults();
if (loopback) RunLoopback(L);
AudioManager.Shutdown();
AudioManager.PanLaw = AudioPanLaw.OpenAL;
AudioManager.MaxSourceGain = 1f;
AudioManager.Compressor = null;

// ── 6. live master bus (real device, silent) ────────────────────────────────
string busInfo = "skipped";
bool busOk = true, busRan = false;
double busRate = 0;
{
    AudioManager.MasterBus = true;
    AudioManager.ListenerGain = 0f;     // the real device gets silence
    AudioManager.Compressor = new AudioCompressor();
    if (AudioManager.HasDevice && AudioManager.MasterBusActive)
    {
        busRan = true;
        AudioManager.Load("bus_tone", new Sound(Sine(0.5f, 440, 0.5f), SR));
        var h = AudioManager.Play("bus_tone", new PlayOptions { Loop = true, Filter = AudioFilter.LowPass(800) });
        long f0 = AudioManager.MasterBusFrames;
        double t0 = AudioManager.Time;
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed.TotalSeconds < 0.6) { AudioManager.Update(); Thread.Sleep(20); }
        double secs = sw.Elapsed.TotalSeconds;
        busRate = (AudioManager.MasterBusFrames - f0) / secs;
        double clock = AudioManager.Time - t0;
        busOk = h != null && h.IsPlaying() && h.FilterBackend == "exact"
                && Math.Abs(busRate / AudioManager.SampleRate - 1) < 0.25 && Math.Abs(clock / secs - 1) < 0.25;
        busInfo = $"pulled {busRate:F0} frames/s at {AudioManager.SampleRate} Hz, clock {clock:F2}s over {secs:F2}s, filter {h?.FilterBackend}";
    }
    else busInfo = AudioManager.HasDevice ? "device opened directly (no OpenAL Soft loopback)" : "no output device";
    AudioManager.Shutdown();
    AudioManager.MasterBus = false;
    AudioManager.Compressor = null;
    AudioManager.ListenerGain = 1f;
}

// ── 6b. Apple's OpenAL (macOS fallback): the degraded paths, silent (master volume 0) ──
string appleInfo = "not macOS";
bool appleOk = true, appleRan = false;
if (OperatingSystem.IsMacOS())
{
    AudioManager.PreferOpenALSoft = false;
    AudioManager.MasterVolume = 0f;
    if (AudioManager.HasDevice && !AudioManager.Backend.Contains("ALSOFT"))
    {
        appleRan = true;
        AudioManager.Load("ap", new Sound(Sine(0.5f, 300, 0.3f), SR));
        double t0 = AudioManager.Time;
        var hs = AudioManager.Play("ap", new PlayOptions { Loop = true, StartAt = t0 + 0.05, Filter = AudioFilter.LowPass(800) });
        AudioManager.Update(0.03f);
        bool waiting = hs != null && hs.IsScheduled && hs.IsPlaying();
        AudioManager.Update(0.03f);
        bool started = hs != null && !hs.IsScheduled && hs.IsPlaying();
        string fb = hs?.FilterBackend ?? "?";
        float occ = hs != null ? AudioManager.DebugReadOcclusion(hs) : float.NaN;
        AudioManager.MaxSourceGain = 4;
        var hg = AudioManager.Play("ap", new PlayOptions { Volume = 3, Loop = true });
        AudioManager.PanLaw = AudioPanLaw.WebAudio;
        hg?.SetPan(0.3f);
        AudioManager.Update(0.02f);
        AudioManager.PanLaw = AudioPanLaw.OpenAL;
        AudioManager.MaxSourceGain = 1;
        appleOk = !AudioManager.SampleAccurateStart && waiting && started && fb == "asa-occlusion" && occ < -5f && hg != null && hg.IsPlaying();
        appleInfo = $"{AudioManager.EffectsBackend}: scheduled {waiting}->{started} (per-update), filter {fb} (occlusion {occ:F1} dB), gain>1 via listener headroom, WebAudio law runs";
    }
    else appleInfo = "Apple OpenAL not available";
    AudioManager.Shutdown();
    AudioManager.PreferOpenALSoft = true;
    AudioManager.MasterVolume = 1f;
}

// ── 7. no device ────────────────────────────────────────────────────────────
bool noDeviceOk;
try
{
    AudioManager.Disabled = true;
    AudioManager.Load("x", new Sound(new float[100], SR));
    var none = AudioManager.Play("x", new PlayOptions { Offset = 0.1f, StartAt = 1, Filter = AudioFilter.LowPass(500) });
    using (AudioManager.StartTogether()) AudioManager.Play("x");
    AudioManager.PanLaw = AudioPanLaw.WebAudio;
    AudioManager.MaxSourceGain = 4; AudioManager.ListenerGain = 2;
    AudioManager.Compressor = new AudioCompressor();
    AudioManager.Update(0.1f);
    noDeviceOk = none == null && AudioManager.Time >= 0 && AudioManager.Describe() == "audio: no device" && !AudioManager.MasterBusActive;
}
catch (Exception e) { Gate.Info($"no-device path threw: {e.Message}"); noDeviceOk = false; }
finally
{
    AudioManager.Disabled = false; AudioManager.PanLaw = AudioPanLaw.OpenAL; AudioManager.MaxSourceGain = 1;
    AudioManager.ListenerGain = 1; AudioManager.Compressor = null; AudioManager.Shutdown();
}

// ── report ──────────────────────────────────────────────────────────────────
Gate.Info(describe);
Gate.Info($"compressor  : static max |d| {string.Join(", ", compStatic.Select(p => $"{p.Key} {p.Value:F4} dB"))}; makeup (defaults) {makeupDefault:F2} dB");
Gate.Info($"              step  max |d| {string.Join(", ", compStep.Select(p => $"{p.Key} {p.Value:F4} dB"))}");
Gate.Info($"              sine  max |d| {string.Join(", ", compSine.Select(p => $"{p.Key} {p.Value:E1}"))}; live mix {L.CompLive:E1}");
Gate.Info($"filters     : formula max |d| {worstFormula:F4} dB ({worstFormulaAt}); mixer impulse responses max |d| {L.IrWorst:E1} over {L.IrCount} filters");
Gate.Info($"              mixer response (sines) max |d| {L.RespWorst:F3} dB; EFX fallback vs its model {L.EfxModelWorst:F3} dB, vs WebAudio LP1k {L.EfxVsWeb:F1} dB");
Gate.Info($"              live change {L.LiveDetail}; glide {L.GlideDetail}; switch {L.SwitchDetail}");
Gate.Info($"start       : {L.StartDetail}");
Gate.Info($"gain        : {L.GainDetail}");
Gate.Info($"pan law     : {L.PanDetail}");
Gate.Info($"master bus  : {busInfo}");
Gate.Blank();

Gate.Check("compressor static curve = Chrome", compStatic.Values.All(v => v < 0.01), $"worst {compStatic.Values.Max():F4} dB over {compStatic.Count} settings x 37 levels");
Gate.Check("compressor step response = Chrome", compStep.Values.All(v => v < 0.05), $"worst {compStep.Values.Max():F4} dB (attack, release, look-ahead)");
Gate.Check("compressor sine burst = Chrome", compSine.Values.All(v => v < 1e-3), $"worst {compSine.Values.Max():E1} abs");
Gate.Check("compressor chunking exact", chunkExact, "random block sizes == one call, bit for bit");
Gate.Check("biquad formulas = Chrome", worstFormula < 0.01, $"worst {worstFormula:F4} dB, 12 filters x 48 freqs");
if (loopback)
{
    Gate.Check("compressor on the live mix", L.CompLive < 2e-3, $"RenderMix vs Chrome, worst {L.CompLive:E1} abs");
    Gate.Check("exact filter voice = Chrome IR", L.IrWorst < 2e-4, $"worst {L.IrWorst:E1} over {L.IrCount} impulse responses (mixer output)");
    Gate.Check("exact filter response (mixer)", L.RespWorst < 0.05, $"worst {L.RespWorst:F3} dB vs WebAudio, sines through the mix");
    Gate.Check("filter changes live", L.LiveOk, L.LiveDetail);
    Gate.Check("filter glides", L.GlideOk, L.GlideDetail);
    Gate.Check("plain voice switches seamlessly", L.SwitchOk, L.SwitchDetail);
    Gate.Check("EFX fallback matches its model", L.EfxModelWorst < 0.1, $"worst {L.EfxModelWorst:F3} dB (backend {L.EfxBackend})");
    Gate.Check("start offset (Chrome placement)", L.OffsetOk, L.OffsetDetail);
    Gate.Check("same StartAt, same sample", L.SyncOk, L.SyncDetail);
    Gate.Check("intro -> loop handover exact", L.HandoverOk, L.HandoverDetail);
    Gate.Check("StartTogether lines up", L.TogetherOk, L.TogetherDetail);
    Gate.Check("gain above 1", L.GainOk, L.GainDetail);
    Gate.Check("default gain clamp kept", L.ClampOk, "Volume 2 with the default ceiling = Volume 1");
    Gate.Check("WebAudio pan law = StereoPanner", L.PanWorst < 0.002, $"worst {L.PanWorst:E1} per-channel gain, 17 pans + unpanned up-mix");
    Gate.Check("WebAudio law = PannerNode equalpower", L.EqWorst < 0.002, $"worst {L.EqWorst:E1}, 10 positions incl. distance");
    Gate.Check("stereo clips: L/R and StereoPanner", L.StereoOk, L.StereoDetail);
    Gate.Check("default pan law unchanged", L.DefaultPanOk, L.DefaultPanDetail);
}
else Gate.Info("loopback unavailable — mixer checks skipped (needs OpenAL Soft)");
Gate.Check("live master bus pulls", !busRan || busOk, busRan ? busInfo : busInfo + " — skipped");
Gate.Check("Apple OpenAL fallbacks", !appleRan || appleOk, appleRan ? appleInfo : appleInfo + " — skipped");
Gate.Check("no device: graceful no-op", noDeviceOk, "offset/StartAt/filter/StartTogether/pan law/gains/compressor");

if (dataOut != null)
{
    // (file-based apps have reflection-based JSON off; the data is plain number tables)
    var inv = System.Globalization.CultureInfo.InvariantCulture;
    File.WriteAllText(dataOut, "{" + string.Join(",", data.Select(kv => $"\"{kv.Key}\":[" +
        string.Join(",", kv.Value.Select(row => "[" + string.Join(",", row.Select(v => double.IsFinite(v) ? v.ToString("R", inv) : "null")) + "]")) + "]")) + "}");
    Gate.Info($"data -> {dataOut}");
}
return Gate.Report("AUDIOFX PASS — offsets, scheduling, filters, gains, pan law and compressor match WebAudio", "AUDIOFX FAIL");

// ═════════════════════════════════════════════════════════════════════════════

void RunLoopback(LoopResults r)
{
    AudioManager.SetListener(Vector3.Zero, -Vector3.UnitZ, Vector3.UnitY);
    AudioManager.MinAudibleGain = 0f;

    // ── 3. offsets and scheduling ──
    // Chrome: impulse buffer (1 @0, 0.5 @12000): s1.start(0.01); s2.start(0.1, 0.2) -> hits at 480, 7200, 12480.
    {
        var buf = new float[SR / 2]; buf[0] = 1f; buf[12000] = 0.5f;
        AudioManager.Load("imp2", new Sound(buf, SR));
        AudioManager.PanLaw = AudioPanLaw.WebAudio;     // unity up-mix: the output is the clip itself
        double t0 = AudioManager.Time;
        AudioManager.Play("imp2", new PlayOptions { StartAt = t0 + 0.01 });
        AudioManager.Play("imp2", new PlayOptions { StartAt = t0 + 0.1, Offset = 0.2f });
        var m = AudioManager.RenderMix(1f);
        var hits = Hits(m, 0, 1e-3f);
        var chrome = R.GetProperty("schedule").GetProperty("hits").EnumerateArray().Select(h => (h[0].GetInt32(), h[1].GetSingle())).ToList();
        r.OffsetOk = hits.Count == chrome.Count && hits.Zip(chrome).All(p => p.First.Frame == p.Second.Item1 && MathF.Abs(p.First.Value - p.Second.Item2) < 1e-3f);
        r.OffsetDetail = $"hits {string.Join(" ", hits.Select(h => $"{h.Frame}:{h.Value:F3}"))} vs Chrome {string.Join(" ", chrome.Select(h => $"{h.Item1}:{h.Item2:F3}"))}";
        Flush();

        // Loops wrap the offset; RandomOffset picks a phase.
        var lp = new float[4800]; lp[0] = 1f;
        AudioManager.Load("lp", new Sound(lp, SR));
        AudioManager.Play("lp", new PlayOptions { Loop = true, Offset = 0.1f + 0.075f });   // 1.75 loops in: next impulse at 1200
        var lm = AudioManager.RenderMix(0.05f);
        var lh = Hits(lm, 0, 0.5f);
        bool wraps = lh.Count > 0 && lh[0].Frame == 1200;
        Flush();
        var phases = new HashSet<int>();
        for (int i = 0; i < 4; i++)
        {
            AudioManager.Play("lp", new PlayOptions { Loop = true, RandomOffset = true });
            var pm = Hits(AudioManager.RenderMix(0.1f), 0, 0.5f);
            if (pm.Count > 0) phases.Add(pm[0].Frame);
            Flush();
        }
        r.OffsetOk &= wraps && phases.Count >= 3;
        r.OffsetDetail += $"; loop offset wraps={wraps}; random phases {phases.Count}/4 distinct";
    }
    {
        // Same StartAt -> same sample, including a mix between the two calls and a positioned + a filtered voice.
        // Markers sit a few samples into the clips, as in real audio (a plain voice may skip up to 3 leading
        // samples to stay on OpenAL's 4-frame start grid; a software voice pads with silence instead).
        var imp = new float[SR / 4]; imp[0] = 1f;
        AudioManager.Load("imp", new Sound(imp, SR));
        AudioManager.Load("imp_b", new Sound(imp.Select(v => v * 0.5f).ToArray(), SR));
        // "mk" is raw PCM (samples not kept: the plain path, markers after OpenAL's 64-sample fade-in),
        // "mk_b" a Sound (kept: padded software voice), "imp" a filtered voice with its marker on sample 0.
        var mk = new float[SR / 4]; mk[80] = 1f;
        AudioManager.LoadPcm("mk", mk, SR);
        AudioManager.Load("mk_b", new Sound(mk.Select(v => v * 0.5f).ToArray(), SR));
        double when = AudioManager.Time + 0.0371234;
        int whenFrame = (int)Math.Round(0.0371234 * SR);
        AudioManager.Play("mk", new PlayOptions { StartAt = when });
        var m0 = AudioManager.RenderMix(0.012f);                        // a mix in between the calls
        AudioManager.PlayAt("mk_b", new Vector3(3, 0, -2), new Play3DOptions { StartAt = when, ReferenceDistance = 50 });
        AudioManager.Play("imp", new PlayOptions { StartAt = when, Filter = AudioFilter.LowPass(24000), Volume = 0.25f });   // exact voice, marker at 0
        var m = m0.Concat(AudioManager.RenderMix(0.06f)).ToArray();
        var hl = Hits(m, 0, 1e-3f);
        // WebAudio law: mk at unity (1.0) + mk_b at az 56.3 deg, L = 0.5 * cos(0.8128 * pi/2)
        double mkbL = 0.5 * Math.Cos((Math.Atan2(3, 2) * 180 / Math.PI + 90) / 180 * Math.PI / 2);
        r.SyncOk = hl.Count == 2 && hl[0].Frame == whenFrame && MathF.Abs(hl[0].Value - 0.25f) < 1e-3f
                   && hl[1].Frame == whenFrame + 80 && Math.Abs(hl[1].Value - (1 + mkbL)) < 2e-3;
        r.SyncDetail = $"marker frames {string.Join(" ", hl.Select(h => $"{h.Frame}:{h.Value:F3}"))} (exact voice at {whenFrame}, plain + positioned at {whenFrame + 80}, {1 + mkbL:F3})";
        Flush();

        // Intro -> loop: intro = impulse at 0 and at the end - 1; loop starts at t0 + intro length.
        int introLen = 7777;
        // (a real intro ends in silence: OpenAL holds a non-zero last sample briefly to declick)
        var intro = new float[introLen]; intro[0] = 1f; intro[introLen - 2] = 0.25f;
        var loopc = new float[2000]; loopc[5] = 0.5f;
        AudioManager.Load("intro", new Sound(intro, SR));
        AudioManager.Load("loopc", new Sound(loopc, SR));
        double t0 = AudioManager.Time + 0.02;
        AudioManager.Play("intro", new PlayOptions { StartAt = t0, Channel = AudioChannel.Music });
        AudioManager.Play("loopc", new PlayOptions { StartAt = t0 + AudioManager.ClipSeconds("intro"), Loop = true, Channel = AudioChannel.Music });
        var hm = Hits(AudioManager.RenderMix(0.4f), 0, 1e-3f);
        int i0 = hm.Count > 0 ? hm[0].Frame : -1;
        var rel = hm.Select(h => h.Frame - i0).ToList();
        r.HandoverOk = rel.Count >= 4 && rel[1] == introLen - 2 && rel[2] == introLen + 5 && rel[3] == introLen + 2005;
        r.HandoverDetail = $"impulses at +{string.Join(" +", rel.Take(5))} (intro end {introLen - 2}, loop marker {introLen + 5}, {introLen + 2005})";
        if (!r.HandoverOk) r.HandoverDetail += " values " + string.Join(" ", hm.Take(6).Select(h => $"{h.Value:F4}"));
        Flush();

        // StartTogether: a mix happens between the two Play calls; inside the scope they still line up.
        using (AudioManager.StartTogether())
        {
            AudioManager.Play("imp");
            AudioManager.RenderMix(0.0035f);
            AudioManager.Play("imp_b");
        }
        var tm = Hits(AudioManager.RenderMix(0.05f), 0, 1e-3f);
        Flush();
        AudioManager.Play("imp");
        var um0 = AudioManager.RenderMix(0.0035f);
        AudioManager.Play("imp_b");
        var um = Hits(um0.Concat(AudioManager.RenderMix(0.05f)).ToArray(), 0, 1e-3f);
        Flush();
        r.TogetherOk = tm.Count == 1 && MathF.Abs(tm[0].Value - 1.5f) < 1e-3f && um.Count == 2;
        r.TogetherDetail = $"together: {tm.Count} frame(s) value {(tm.Count > 0 ? tm[0].Value : 0):F3}; without: {um.Count} frames {(um.Count == 2 ? um[1].Frame - um[0].Frame : 0)} apart";
        r.StartDetail = $"{r.OffsetDetail} | {r.SyncDetail} | {r.HandoverDetail} | {r.TogetherDetail} | sample-accurate={AudioManager.SampleAccurateStart}";
    }

    // ── 4. gains ──
    {
        AudioManager.PanLaw = AudioPanLaw.OpenAL;
        AudioManager.Load("tone", new Sound(Sine(1f, 1000, 0.25f), SR));
        double Level(PlayOptions o)
        {
            o.Loop = true;
            AudioManager.Play("tone", o);
            AudioManager.RenderMix(0.05f);
            var m = AudioManager.RenderMix(0.2f);
            Flush();
            return Rms(m, 0);
        }
        double unit = Level(new PlayOptions());
        double clamp2 = Level(new PlayOptions { Volume = 2 });
        AudioManager.MaxSourceGain = 4;
        double v2 = Level(new PlayOptions { Volume = 2 });
        AudioManager.MasterVolume = 2;
        double m2 = Level(new PlayOptions());
        AudioManager.MasterVolume = 1;
        AudioManager.SetBusVolume(AudioChannel.Music, 1.5f);
        double b15 = Level(new PlayOptions { Channel = AudioChannel.Music });
        AudioManager.SetBusVolume(AudioChannel.Music, 1f);
        double v8 = Level(new PlayOptions { Volume = 8 });      // ceiling 4
        AudioManager.ListenerGain = 2;
        double lg = Level(new PlayOptions { Volume = 2 });
        AudioManager.ListenerGain = 1;
        AudioManager.MaxSourceGain = 1;
        r.ClampOk = Math.Abs(clamp2 / unit - 1) < 1e-3;
        r.GainOk = Math.Abs(v2 / unit - 2) < 2e-3 && Math.Abs(m2 / unit - 2) < 2e-3 && Math.Abs(b15 / unit - 1.5) < 2e-3
                   && Math.Abs(v8 / unit - 4) < 4e-3 && Math.Abs(lg / unit - 4) < 4e-3;
        r.GainDetail = $"x{v2 / unit:F4} (Volume 2), x{m2 / unit:F4} (Master 2), x{b15 / unit:F4} (Music bus 1.5), x{v8 / unit:F4} (Volume 8, ceiling 4), x{lg / unit:F4} (Volume 2 + ListenerGain 2); default ceiling: x{clamp2 / unit:F4}";
    }

    // ── 5. pan law ──
    {
        AudioManager.Load("dc", new Sound(Enumerable.Repeat(0.5f, SR / 2).ToArray(), SR));
        (double l, double rr) Gains(Func<AudioHandle?> play)
        {
            var h = play();
            AudioManager.RenderMix(0.02f);
            var m = AudioManager.RenderMix(0.05f);
            Flush();
            return (Mean(m, 0) / 0.5, Mean(m, 1) / 0.5);
        }
        // default law unchanged: centre 0.5957, pan 0.5 -> (0.2141, 0.9212) as measured by the ports
        AudioManager.PanLaw = AudioPanLaw.OpenAL;
        var c0 = Gains(() => AudioManager.Play("dc", new PlayOptions { Loop = true }));
        var c5 = Gains(() => AudioManager.Play("dc", new PlayOptions { Loop = true, Pan = 0.5f }));
        r.DefaultPanOk = Math.Abs(c0.l - 0.5957) < 1e-3 && Math.Abs(c0.rr - 0.5957) < 1e-3 && Math.Abs(c5.l - 0.2141) < 1e-3 && Math.Abs(c5.rr - 0.9212) < 1e-3;
        r.DefaultPanDetail = $"centre ({c0.l:F4}, {c0.rr:F4}), pan 0.5 ({c5.l:F4}, {c5.rr:F4})";

        AudioManager.PanLaw = AudioPanLaw.WebAudio;
        double worst = 0;
        var panRows = new List<double[]>();
        foreach (var row in R.GetProperty("stereoPanner").EnumerateArray())
        {
            float p = row[0].GetSingle();
            double cl = row[1].GetDouble(), cr = row[2].GetDouble();
            var g = Gains(() => AudioManager.Play("dc", new PlayOptions { Loop = true, Pan = p }));
            worst = Math.Max(worst, Math.Max(Math.Abs(g.l - cl), Math.Abs(g.rr - cr)));
            AudioManager.PanLaw = AudioPanLaw.OpenAL;
            var o = Gains(() => AudioManager.Play("dc", new PlayOptions { Loop = true, Pan = p }));
            AudioManager.PanLaw = AudioPanLaw.WebAudio;
            panRows.Add(new[] { p, cl, cr, g.l, g.rr, o.l, o.rr });
        }
        data["pan"] = panRows;
        var up = Gains(() => AudioManager.Play("dc", new PlayOptions { Loop = true }));
        var chromeUp = R.GetProperty("monoUpmix");
        worst = Math.Max(worst, Math.Max(Math.Abs(up.l - chromeUp[0].GetDouble()), Math.Abs(up.rr - chromeUp[1].GetDouble())));
        // SetPan on a playing voice follows the law too.
        var hp = AudioManager.Play("dc", new PlayOptions { Loop = true, Pan = -1 });
        hp!.SetPan(0.25f);
        AudioManager.RenderMix(0.02f);
        var mp = AudioManager.RenderMix(0.05f);
        Flush();
        var (el, er) = EqualPower(0.25);
        worst = Math.Max(worst, Math.Max(Math.Abs(Mean(mp, 0) / 0.5 - el), Math.Abs(Mean(mp, 1) / 0.5 - er)));
        r.PanWorst = worst;

        double eqWorst = 0;
        foreach (var row in R.GetProperty("equalPower").EnumerateArray())
        {
            double az = row[0].GetDouble() * Math.PI / 180, dist = row[1].GetDouble();
            var pos = new Vector3((float)(Math.Sin(az) * dist), 0, (float)(-Math.Cos(az) * dist));
            var g = Gains(() => AudioManager.PlayAt("dc", pos, new Play3DOptions { Loop = true, ReferenceDistance = 1, MaxDistance = 10000 }));
            eqWorst = Math.Max(eqWorst, Math.Max(Math.Abs(g.l - row[2].GetDouble()), Math.Abs(g.rr - row[3].GetDouble())));
        }
        // The listener turning (a rotated frame) is re-applied on the next update.
        var hh = AudioManager.PlayAt("dc", new Vector3(0, 0, -2), new Play3DOptions { Loop = true, ReferenceDistance = 2, MaxDistance = 10000 });
        AudioManager.SetListener(Vector3.Zero, Vector3.UnitX, Vector3.UnitY);   // now the source is on the left (az -90)
        AudioManager.RenderMix(0.02f);
        var tm = AudioManager.RenderMix(0.05f);
        Flush();
        AudioManager.SetListener(Vector3.Zero, -Vector3.UnitZ, Vector3.UnitY);
        eqWorst = Math.Max(eqWorst, Math.Max(Math.Abs(Mean(tm, 0) / 0.5 - 1), Math.Abs(Mean(tm, 1) / 0.5)));
        r.EqWorst = eqWorst;
        r.PanDetail = $"StereoPanner worst {worst:E1}, PannerNode worst {eqWorst:E1}, exact output mode={AudioManager.PanLawExact}; default law {r.DefaultPanDetail}";

        // Stereo clip, left channel only.
        var st = new float[SR / 2 * 2];
        for (int i = 0; i < st.Length; i += 2) st[i] = 0.5f;
        AudioManager.Load("stl", new Sound(st, SR, 2));
        var sw = Gains(() => AudioManager.Play("stl", new PlayOptions { Loop = true }));
        AudioManager.PanLaw = AudioPanLaw.OpenAL;
        var so = Gains(() => AudioManager.Play("stl", new PlayOptions { Loop = true }));
        // Panned stereo clips: StereoPanner's stereo-input formula (a software voice), vs Chrome.
        AudioManager.PanLaw = AudioPanLaw.WebAudio;
        var sr2 = new float[SR / 2 * 2];
        for (int i = 1; i < sr2.Length; i += 2) sr2[i] = 0.5f;
        AudioManager.Load("str", new Sound(sr2, SR, 2));
        double stWorst = 0;
        foreach (var row in R.GetProperty("stereoPannerStereo").EnumerateArray())
        {
            float p = row[0].GetSingle();
            var fl = Gains(() => AudioManager.Play("stl", new PlayOptions { Loop = true, Pan = p }));
            var fr = Gains(() => AudioManager.Play("str", new PlayOptions { Loop = true, Pan = p }));
            stWorst = Math.Max(stWorst, new[] { Math.Abs(fl.l - row[1].GetDouble()), Math.Abs(fl.rr - row[2].GetDouble()),
                                                Math.Abs(fr.l - row[3].GetDouble()), Math.Abs(fr.rr - row[4].GetDouble()) }.Max());
        }
        // SetPan on a playing plain stereo voice: it migrates to a software voice.
        var hs2 = AudioManager.Play("stl", new PlayOptions { Loop = true });
        AudioManager.RenderMix(0.02f);
        hs2!.SetPan(0.5f);
        AudioManager.RenderMix(0.02f);
        var sm = AudioManager.RenderMix(0.05f);
        Flush();
        stWorst = Math.Max(stWorst, Math.Max(Math.Abs(Mean(sm, 0) / 0.5 - Math.Cos(0.5 * Math.PI / 2)), Math.Abs(Mean(sm, 1) / 0.5 - Math.Sin(0.5 * Math.PI / 2))));
        r.StereoOk = Math.Abs(sw.l - 1) < 1e-3 && Math.Abs(sw.rr) < 1e-4 && stWorst < 1e-3;
        r.StereoDetail = $"unpanned L={sw.l:F4} R={sw.rr:F4} (direct channels; OpenAL law L={so.l:F4} R={so.rr:F4}); panned vs Chrome StereoPanner (stereo input) worst {stWorst:E1}";
    }

    // ── 2b. exact filters through the mixer ──
    {
        AudioManager.PanLaw = AudioPanLaw.WebAudio;   // unity: output == the voice's samples
        var imp = new float[512]; imp[0] = 1f;
        AudioManager.Load("ir", new Sound(imp, SR));
        double worst = 0; int count = 0;
        foreach (var b in biquads)
        {
            var f = FilterOf(b);
            var h = AudioManager.Play("ir", new PlayOptions { Filter = f });
            if (h == null || h.FilterBackend != "exact") { worst = 1; Gate.Info($"no exact voice for {f.Type}: {h?.FilterBackend}"); continue; }
            var m = AudioManager.RenderMix(0.02f);
            var ir = b.GetProperty("impulse").EnumerateArray().Select(e => e.GetDouble()).ToArray();
            const double q16 = 32767.0 / 32768.0;    // the clip is 16-bit: 1.0 is stored as 32767
            double fw = 0;
            for (int i = 0; i < ir.Length; i++) fw = Math.Max(fw, Math.Abs(m[2 * i] / q16 - ir[i]));
            if (fw > 2e-4) Gate.Info($"IR {f.Type} {f.Frequency} q={f.Q} g={f.Gain}: worst {fw:E2}; first {string.Join(" ", Enumerable.Range(0, 4).Select(i => $"{m[2 * i] / q16:F5}/{ir[i]:F5}"))}");
            worst = Math.Max(worst, fw);
            count++;
            Flush();
        }
        r.IrWorst = worst; r.IrCount = count;

        // Frequency response with sines (the plot data) — exact voice and EFX fallback, LP 1 kHz and HP 2 kHz q6.
        var plotF = new[] { 50f, 100f, 200f, 400f, 700f, 1000f, 1400f, 2000f, 3000f, 5000f, 8000f, 12000f, 16000f };
        double respWorst = 0, efxModelWorst = 0;
        var resp = new List<double[]>();
        int sr = SR;
        foreach (var (name, filt) in new[] { ("lp1k", AudioFilter.LowPass(1000)), ("hp2k_q6", AudioFilter.HighPass(2000, 6)), ("bp_chain", AudioFilter.HighPass(300).Then(AudioFilter.LowPass(3000))) })
        {
            var shelf = new List<double[]>();
            foreach (var hz in plotF)
            {
                AudioManager.Load("sine", new Sound(Sine(0.4f, hz, 0.5f), SR));
                AudioManager.ExactFilters = true;
                var h = AudioManager.Play("sine", new PlayOptions { Loop = true, Filter = filt });
                AudioManager.RenderMix(0.1f);
                double ex = 20 * Math.Log10(Rms(AudioManager.RenderMix(0.2f), 0) / (0.5 / Math.Sqrt(2)));
                Flush();
                AudioManager.ExactFilters = false;
                var he = AudioManager.Play("sine", new PlayOptions { Loop = true, Filter = filt });
                r.EfxBackend = he?.FilterBackend ?? "?";
                AudioManager.RenderMix(0.1f);
                double ef = 20 * Math.Log10(Rms(AudioManager.RenderMix(0.2f), 0) / (0.5 / Math.Sqrt(2)));
                Flush();
                AudioManager.ExactFilters = true;
                double web = filt.ResponseDb(hz, sr);
                double model = EfxModelDb(filt, hz, sr);
                if (web > -60) respWorst = Math.Max(respWorst, Math.Abs(ex - web));
                efxModelWorst = Math.Max(efxModelWorst, Math.Abs(ef - model));
                resp.Add(new[] { name == "lp1k" ? 0 : name == "hp2k_q6" ? 1 : 2, hz, web, ex, ef });
                if (name == "lp1k" && web > -40) r.EfxVsWeb = Math.Max(r.EfxVsWeb, Math.Abs(ef - web));
            }
        }
        data["filter_response"] = resp;
        // dense formula curves for the plot
        var dense = new List<double[]>();
        for (int i = 0; i <= 120; i++)
        {
            double hz = 20 * Math.Pow(1000, i / 120.0);
            dense.Add(new[] { hz, AudioFilter.LowPass(1000).ResponseDb((float)hz, sr), EfxModelDb(AudioFilter.LowPass(1000), hz, sr),
                              AudioFilter.HighPass(2000, 6).ResponseDb((float)hz, sr), EfxModelDb(AudioFilter.HighPass(2000, 6), hz, sr),
                              AudioFilter.HighPass(300).Then(AudioFilter.LowPass(3000)).ResponseDb((float)hz, sr), EfxModelDb(AudioFilter.HighPass(300).Then(AudioFilter.LowPass(3000)), hz, sr) });
        }
        data["filter_dense"] = dense;
        r.RespWorst = respWorst; r.EfxModelWorst = efxModelWorst;

        // Live change: noise loop, a low-pass at 500 Hz arrives within one update.
        AudioManager.Load("noise", Synth.Render(1f, s => s.Noise() * 0.3f, seed: 9, sampleRate: SR));
        var hn = AudioManager.Play("noise", new PlayOptions { Loop = true, Filter = AudioFilter.LowPass(20000) });
        AudioManager.RenderMix(0.05f);
        double before = HfRatio(AudioManager.RenderMix(0.1f));
        hn!.SetLowPass(500);
        var after = AudioManager.RenderMix(0.1f);
        double afterHf = HfRatio(after.AsSpan(2 * 960).ToArray());     // skip 20 ms
        r.LiveOk = before > 0.3 && afterHf < 0.01;
        r.LiveDetail = $"HF share {before:F2} -> {afterHf:F4}";
        // Glide 500 -> 8000 Hz over 0.5 s: brightness rises step by step.
        hn.SetLowPass(8000, glideSeconds: 0.5f);
        var cents = new List<double>();
        for (int i = 0; i < 6; i++) cents.Add(Centroid(AudioManager.RenderMix(0.1f)));
        Flush();
        r.GlideOk = cents.Zip(cents.Skip(1)).Take(4).All(p => p.Second > p.First * 1.05) && cents[5] > cents[0] * 3;
        r.GlideDetail = $"centroid {string.Join(" ", cents.Select(c => $"{c:F0}"))} Hz";

        // A plain (static-buffer) voice given a filter while playing switches to a software voice at the same sample.
        AudioManager.Load("sw", new Sound(Sine(1f, 375, 0.5f), SR));     // 375 Hz: an integer number of periods per 1 s loop
        var hs = AudioManager.Play("sw", new PlayOptions { Loop = true });
        var pre = AudioManager.RenderMix(0.1f);
        bool wasPlain = hs!.FilterBackend == "none";
        hs.SetFilter(AudioFilter.LowPass(24000));                         // at Nyquist: identity, the waveform must just continue
        var post = AudioManager.RenderMix(0.1f);
        string backend = hs.FilterBackend;
        Flush();
        // Continuity: the output should continue the sine where it left off.
        double maxJump = 0, maxErr = 0;
        int n0 = pre.Length / 2;
        for (int i = 0; i < 480; i++)
        {
            double expect = 0.5 * Math.Sin(2 * Math.PI * 375 * (n0 + i) / SR);
            maxErr = Math.Max(maxErr, Math.Abs(post[2 * i] - expect));
        }
        for (int i = 1; i < 480; i++) maxJump = Math.Max(maxJump, Math.Abs(post[2 * i] - post[2 * i - 2]));
        r.SwitchOk = wasPlain && backend == "exact" && maxErr < 0.01;
        r.SwitchDetail = $"{(wasPlain ? "plain" : "?")} -> {backend}, max deviation from the continued sine {maxErr:E1} in the first 10 ms";

        // Compressor on the live mix: Chrome's sine burst through RenderMix.
        var burst = SineBurst();
        AudioManager.Load("burst", new Sound(burst, SR));
        AudioManager.Compressor = new AudioCompressor();
        AudioManager.RenderMix(0.01f);                                    // let the bus settle into a 32-frame grid
        AudioManager.Compressor = new AudioCompressor();                  // fresh state, aligned to the next block
        AudioManager.Play("burst");
        var cm = AudioManager.RenderMix(1.5f);
        AudioManager.Compressor = null;
        var chrome = R.GetProperty("compressor").GetProperty("webaudio_default").GetProperty("sineDecim7");
        double cw = 0; int k = 0;
        for (int i = 0; i < cm.Length / 2; i += 7, k++) cw = Math.Max(cw, Math.Abs(cm[2 * i] - chrome[k].GetDouble()));
        r.CompLive = cw;
        Flush();
    }
    AudioManager.PanLaw = AudioPanLaw.OpenAL;
}

// ── helpers ─────────────────────────────────────────────────────────────────

// Stop everything and let OpenAL finish fading the stopped voices (it ramps them out at the start of the
// next mix), so the next measurement starts from silence.
static void Flush()
{
    AudioManager.StopAll();
    AudioManager.RenderMix(0.02f);
}

static float[] Sine(float seconds, float hz, float amp)
{
    var x = new float[(int)(seconds * SR)];
    for (int i = 0; i < x.Length; i++) x[i] = amp * MathF.Sin(2 * MathF.PI * hz * i / SR);
    return x;
}

static float[] SineBurst()
{
    int n = (int)(1.5 * SR);
    var x = new float[n];
    for (int i = 0; i < n; i++)
    {
        double t = i / (double)SR;
        double a = t >= 0.3 && t < 0.8 ? 1.0 : 0.0316;
        x[i] = (float)(a * Math.Sin(2 * Math.PI * 440 * t));
    }
    return x;
}

static List<(int Frame, float Value)> Hits(float[] stereo, int ch, float threshold)
{
    var r = new List<(int, float)>();
    for (int i = 0; i < stereo.Length / 2; i++) if (MathF.Abs(stereo[2 * i + ch]) > threshold) r.Add((i, stereo[2 * i + ch]));
    return r;
}

static double Rms(float[] stereo, int ch)
{
    double s = 0; int n = stereo.Length / 2;
    for (int i = 0; i < n; i++) s += stereo[2 * i + ch] * (double)stereo[2 * i + ch];
    return Math.Sqrt(s / Math.Max(1, n));
}

static double Mean(float[] stereo, int ch)
{
    double s = 0; int n = stereo.Length / 2;
    for (int i = 0; i < n; i++) s += stereo[2 * i + ch];
    return s / Math.Max(1, n);
}

static double HfRatio(float[] stereo)
{
    var mono = new Sound(stereo, SR, 2).ToMono();
    var p = AudioAnalysis.PowerSpectrum(mono, out float bin);
    double hi = 0, all = 0;
    for (int k = 1; k < p.Length; k++) { all += p[k]; if (k * bin > 2000) hi += p[k]; }
    return hi / Math.Max(all, 1e-30);
}

static double Centroid(float[] stereo) => AudioAnalysis.SpectralCentroid(new Sound(stereo, SR, 2).ToMono());

static (double L, double R) EqualPower(double pan)
{
    double x = (pan + 1) * 0.5;
    return (Math.Cos(x * Math.PI / 2), Math.Sin(x * Math.PI / 2));
}

// What the EFX fallback should produce for a filter (OpenAL Soft's 5 kHz / 250 Hz shelves with the
// engine's fitted parameters) — the gate checks the mixer against it.
static double EfxModelDb(AudioFilter f, double hz, double sr) => f.FallbackResponseDb((float)hz, (float)sr);

string? Arg(string name)
{
    int i = Array.IndexOf(cli, name);
    return i >= 0 && i + 1 < cli.Length ? cli[i + 1] : null;
}

sealed class LoopResults
{
    public bool OffsetOk, SyncOk, HandoverOk, TogetherOk, GainOk, ClampOk, StereoOk, DefaultPanOk, LiveOk, GlideOk, SwitchOk;
    public string OffsetDetail = "", SyncDetail = "", HandoverDetail = "", TogetherDetail = "", StartDetail = "", GainDetail = "",
                  PanDetail = "", StereoDetail = "", DefaultPanDetail = "", LiveDetail = "", GlideDetail = "", SwitchDetail = "", EfxBackend = "";
    public double PanWorst, EqWorst, IrWorst, RespWorst, EfxModelWorst, EfxVsWeb, CompLive;
    public int IrCount;
}
