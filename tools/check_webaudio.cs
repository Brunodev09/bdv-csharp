#:project GateKit/GateKit.csproj
#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// BdvEngine.WebAudio gate (silent).
//
//   dotnet run tools/check_webaudio.cs                       everything
//   dotnet run tools/check_webaudio.cs -- --only conv        traces whose name contains "conv"
//   dotnet run tools/check_webaudio.cs -- --skip-traces      API, live and worker checks only
//
//   1. Chrome parity: every trace in tools/baselines/webaudio/ref (synthetic: each node type, automation,
//      mixing/up-mixing, convolver normalize, compressor, wavetables, buffer-source resampling/looping,
//      analyser reads) and tools/baselines/webaudio/delvehold (real Delvehold music / ambience / sfx-bus
//      renders) is replayed against BdvEngine.WebAudio and compared with Chrome's OfflineAudioContext output.
//      Regenerate with: node tools/baselines/webaudio/capture.mjs [--delvehold] (Chrome + the :5205 dev server).
//      tools/baselines/webaudio/malleus: MALLEUS's voice / zone-reverb / ambience graphs with its real recipes and IRs
//      (capture.mjs --malleus, its dev server on :5240). PannerNode('HRTF') is in both sets (Chrome's IRCAM database).
//   2. API semantics: exceptions, chaining, channel rules, live buffers, decodeAudioData, offline suspend and
//      event timing, finished chains disabled, k-rate params.
//   3. Live AudioContext on OpenAL Soft's loopback device: RenderMix output == an offline render of the same
//      graph, suspend / resume / close, currentTime, onended pumped by AudioManager.Update, coexistence with
//      AudioManager voices. Then timed: the loopback device pulled at the wall-clock pace with the render
//      thread + ring running as on a real device — a gapless stream equal to the offline render, graph-lock
//      stalls absorbed by the adaptive ring (no underrun storm), click-free suspend/resume edges. Last, the
//      real output device at listener gain 0 (a gain-0 graph too), leniently: the clock keeps up, no storm.
//   4. JsWorker round trip.
//   5. Fdlibm (all 21 functions, legacy pow included) bit for bit against V8's ieee754.cc compiled by clang with
//      -ffp-contract=off, and V8Math's JS-level pow / ** / hypot / sqrt / round / fround against node — a stored
//      run (tools/baselines/webaudio/math_ref.json, from sketches/fdlibm_vs_v8.cs --save).
using System.Diagnostics;
using System.Text.Json.Nodes;
using BdvEngine;
using BdvEngine.WebAudio;
using BdvEngine.WebAudio.Dev;
using GateKit;

var cli = Environment.GetCommandLineArgs().ToList();
int oi = cli.IndexOf("--only");
string? only = oi >= 0 && oi + 1 < cli.Count ? cli[oi + 1] : null;
bool skipTraces = cli.Contains("--skip-traces");
string refDir = Path.Combine(Gate.Root, "tools", "baselines", "webaudio", "ref");
string dhDir = Path.Combine(Gate.Root, "tools", "baselines", "webaudio", "delvehold");
string mlDir = Path.Combine(Gate.Root, "tools", "baselines", "webaudio", "malleus");

Console.WriteLine($"vDSP (Accelerate) {(WebAudioDsp.AccelerateAvailable ? "on" : "unavailable: managed FFT")}");

// ── 1. Chrome parity ────────────────────────────────────────────────────────────────────────
void Parity(string dir, string label, double relLimit)
{
    if (!Directory.Exists(dir)) { Gate.Info($"{label}: no traces in {dir}"); return; }
    int n = 0, exact = 0;
    double worst = 0; string worstName = "";
    double renderMs = 0, audioSec = 0;
    foreach (var name in WebAudioTrace.List(dir))
    {
        if (only != null && !name.Contains(only)) continue;
        var t = WebAudioTrace.Load(dir, name);
        WebAudioTrace.Result r;
        try { r = t.Replay(); }
        catch (Exception e) { Gate.Check($"{label} {name} replays", false, e.GetType().Name + ": " + e.Message); continue; }
        Console.WriteLine("  " + r);
        n++;
        if (r.MaxAbs == 0) exact++;
        if (r.Relative > worst) { worst = r.Relative; worstName = name; }
        renderMs += r.RenderMs;
        audioSec += t.Length / t.SampleRate;
        // HRTF: Chrome's kernels come out of a dB/phase interpolation and group-delay extraction run through its FFT;
        // here the same algorithm in double precision — the renders agree to ~1e-4 of the peak
        double limit = name.StartsWith("hrtf_") ? 1e-3 : relLimit;
        Gate.Check($"{label} {name}", r.Relative <= limit && r.Notes.Count == 0, $"max|Δ| {r.MaxAbs:E2} rel {r.Relative:E2} (limit {limit:E0})");
        if (r.Reads.Count > 0)
            Gate.Check($"{label} {name} analyser reads", r.WorstReadError <= 1e-3, string.Join(", ", r.Reads));
    }
    if (n > 0) Gate.Info($"{label}: {n} renders, {exact} bit-exact, worst rel {worst:E2} ({worstName}); rendered {audioSec:F1} s of audio in {renderMs / 1000:F2} s");
}
if (!skipTraces)
{
    Parity(refDir, "chrome", 5e-6);   // oscillator wavetables: double FFT here, RustFFT (f32) in Chrome — see AGENTS.md
    Parity(dhDir, "delvehold", 2e-6);
    // MALLEUS's own graphs (malleus_cases.js: recipe sounds through voices.ts' voice graph with HRTF panners, its zone
    // impulse responses in normalize=false convolvers, ambience beds, the kernel compressor): HRTF-limited
    Parity(mlDir, "malleus", 1e-3);
}
if (only != null) return Gate.Report("WEBAUDIO PASS", "WEBAUDIO FAIL");

// ── 2. API semantics ────────────────────────────────────────────────────────────────────────
bool Throws(string name, Action a)
{
    try { a(); return false; } catch (AudioException e) { return e.name == name; } catch { return false; }
}
{
    var oc = new OfflineAudioContext(2, 4800, 48000);
    var s = oc.createBufferSource();
    var g = oc.createGain();
    Gate.Check("connect chains (returns the destination)", ReferenceEquals(s.connect(g), g), "");
    s.start(0);
    Gate.Check("start twice -> InvalidStateError", Throws("InvalidStateError", () => s.start(0)), "");
    Gate.Check("disconnect from an unconnected node -> InvalidAccessError", Throws("InvalidAccessError", () => s.disconnect(oc.destination)), "");
    Gate.Check("exponentialRamp to 0 -> RangeError", Throws("RangeError", () => g.gain.exponentialRampToValueAtTime(0, 1)), "");
    g.gain.setValueCurveAtTime(new float[] { 0, 1 }, 0.01, 0.02);
    Gate.Check("event inside a value curve -> NotSupportedError", Throws("NotSupportedError", () => g.gain.setValueAtTime(1, 0.015)), "");
    Gate.Check("playbackRate automationRate is fixed", Throws("InvalidStateError", () => s.playbackRate.automationRate = "a-rate"), "");
    Gate.Check("negative start -> RangeError", Throws("RangeError", () => oc.createOscillator().start(-1)), "");
    Gate.Check("buffer set twice -> InvalidStateError", Throws("InvalidStateError", () =>
    {
        var b = oc.createBuffer(1, 10, 48000); var x = oc.createBufferSource(); x.buffer = b; x.buffer = b;
    }), "");
    Gate.Check("StereoPanner channelCountMode 'max' -> NotSupportedError", Throws("NotSupportedError", () => oc.createStereoPanner().channelCountMode = "max"), "");
}
{
    // channel rules: mono through a max-mode gain stays mono, the destination up-mixes it to L = R
    var oc = new OfflineAudioContext(2, 256, 48000);
    var c = oc.createConstantSource(); c.offset.value = 0.25;
    var g = oc.createGain();
    c.connect(g).connect(oc.destination); c.start();
    var b = oc.startRendering().Result;
    Gate.Check("mono up-mixes to both channels", b.getChannelData(0)[100] == 0.25 && b.getChannelData(1)[100] == 0.25, $"{b.getChannelData(0)[100]} {b.getChannelData(1)[100]}");
    Gate.Check("context state closed after rendering", oc.state == "closed", oc.state);
}
{
    // buffers: options objects, live views, copies
    var b = new AudioBuffer(new { length = 8, sampleRate = 22050, numberOfChannels = 2 });
    var view = b.getChannelData(1);
    view[3] = 0.5;
    var copy = new float[8];
    b.copyFromChannel(copy, 1);
    b.copyToChannel(new float[] { 1, 2 }, 0, 6);
    Gate.Check("AudioBuffer (anonymous options), live getChannelData, copy*Channel",
        b.numberOfChannels == 2 && b.length == 8 && Math.Abs(b.duration - 8 / 22050.0) < 1e-12 && copy[3] == 0.5f && b.getChannelData(0)[7] == 2,
        $"{b.numberOfChannels} {b.length} {copy[3]} {b.getChannelData(0)[7]}");
    var typed = new AudioBuffer(new AudioBufferOptions { length = Math.Max(1, 5.0), sampleRate = 44100 });
    Gate.Check("AudioBufferOptions with JS-number fields", typed.length == 5 && typed.numberOfChannels == 1, "");
    // TS object literals compiled by tsnet arrive as JsObject (key/value pairs with an indexer)
    var jsBuf = new AudioBuffer((object)BdvEngine.Js.JsObject.Of("length", 6d, "sampleRate", 16000d, "numberOfChannels", 2d));
    var jsOff = new OfflineAudioContext((object)BdvEngine.Js.JsObject.Of("numberOfChannels", 1d, "length", 64d, "sampleRate", 8000d));
    Gate.Check("option objects from TS literals (JsObject)", jsBuf.length == 6 && jsBuf.numberOfChannels == 2 && jsBuf.sampleRate == 16000
        && jsOff.length == 64 && jsOff.sampleRate == 8000, $"{jsBuf.length} {jsBuf.numberOfChannels} {jsBuf.sampleRate} / {jsOff.length} {jsOff.sampleRate}");
}
{
    // decodeAudioData: a 16-bit WAV round trip
    var wav = new MemoryStream();
    var w = new BinaryWriter(wav);
    short[] pcm = { 0, 16384, -16384, 32767 };
    w.Write("RIFF"u8.ToArray()); w.Write(36 + pcm.Length * 2); w.Write("WAVE"u8.ToArray());
    w.Write("fmt "u8.ToArray()); w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(8000); w.Write(16000); w.Write((short)2); w.Write((short)16);
    w.Write("data"u8.ToArray()); w.Write(pcm.Length * 2); foreach (var v in pcm) w.Write(v);
    var oc = new OfflineAudioContext(1, 128, 8000);
    var b = oc.decodeAudioData(wav.ToArray()).Result;
    Gate.Check("decodeAudioData (WAV)", b.length == 4 && b.sampleRate == 8000 && b.getChannelData(0)[1] == 0.5, $"{b.length} {b.sampleRate} {b.getChannelData(0)[1]}");
}
{
    // offline event timing: onended at the end of the render (Chrome-like) or right after its quantum
    foreach (bool during in new[] { false, true })
    {
        var oc = new OfflineAudioContext(1, 48000, 48000) { dispatchEventsDuringRender = during };
        var o = oc.createOscillator(); var g = oc.createGain();
        o.connect(g).connect(oc.destination); o.start(0); o.stop(0.25);
        double at = -1;
        o.onended = () => at = oc.currentTime;
        oc.startRendering();
        Gate.Check($"offline onended {(during ? "right after its quantum" : "after the render")}", during ? Math.Abs(at - 0.2533) < 0.003 : at == 1.0, $"fired at currentTime {at:F4}");
    }
    // suspend: resolves at the frame, then rendering continues
    var sc = new OfflineAudioContext(1, 4800, 48000);
    var cs = sc.createConstantSource(); cs.connect(sc.destination); cs.start();
    double susAt = -1;
    sc.suspend(0.05).ContinueWith(_ => { susAt = sc.currentTime; cs.offset.value = 0.5; }, TaskContinuationOptions.ExecuteSynchronously);
    var sb = sc.startRendering().Result;
    Gate.Check("offline suspend(t) resolves at t and the graph can change there", Math.Abs(susAt - 2432 / 48000.0) < 1e-9 && sb.getChannelData(0)[2431] == 1 && sb.getChannelData(0)[2432] == 0.5f,
        $"resolved at {susAt * 48000:F0} frames, values {sb.getChannelData(0)[2431]} / {sb.getChannelData(0)[2432]}");
}
{
    // a finished chain is disabled (stops being pulled), as in Chrome: after the render no voice is left
    // in the bus's rendering inputs. (Timing is informational: the machine may be busy.)
    var oc = new OfflineAudioContext(2, 48000 * 4, 48000);
    var bus = oc.createGain(); bus.connect(oc.destination);
    var buf = oc.createBuffer(1, 480, 48000);
    for (int i = 0; i < 1000; i++)
    {
        var s = oc.createBufferSource(); s.buffer = buf;
        var f = oc.createBiquadFilter(); var g = oc.createGain(); var p = oc.createStereoPanner();
        s.connect(f); f.connect(g); g.connect(p); p.connect(bus);
        s.start(i * 0.0038);
    }
    var sw = Stopwatch.StartNew();
    oc.startRendering();
    double ms = sw.Elapsed.TotalMilliseconds;
    var (enabled, disabled) = WebAudioDsp.InputConnections(bus);
    Gate.Check("finished voices are disabled (1000 voices x 4 nodes)", enabled == 0 && disabled == 1000, $"bus inputs enabled {enabled}, disabled {disabled}; rendered 4 s in {ms:F0} ms");
}

// ── 3. live AudioContext ────────────────────────────────────────────────────────────────────
void Voice(BaseAudioContext c, double t0, Action? ended = null)
{
    var o = c.createOscillator(); o.type = "sawtooth"; o.frequency.value = 220;
    var f = c.createBiquadFilter(); f.frequency.value = 1500;
    var g = c.createGain(); g.gain.setValueAtTime(0, t0); g.gain.linearRampToValueAtTime(0.3, t0 + 0.1); g.gain.setTargetAtTime(0, t0 + 0.4, 0.05);
    var p = c.createStereoPanner(); p.pan.value = -0.3;
    o.connect(f).connect(g).connect(p).connect(c.destination);
    o.start(t0); o.stop(t0 + 0.7);
    if (ended != null) o.onended = ended;
}
if (AudioManager.InitLoopback(48000))
{
    var ctx = new AudioContext();
    Gate.Check("AudioContext starts running without a gesture", ctx.state == "running" && ctx.sampleRate == 48000, $"{ctx.state} {ctx.sampleRate}");
    int ended = 0;
    Voice(ctx, 0.05, () => ended++);
    var mix = AudioManager.RenderMix(1.0f);
    var oc = new OfflineAudioContext(2, 48000, 48000);
    Voice(oc, 0.05);
    var off = oc.startRendering().Result;
    double maxD = 0, peak = 0;
    for (int i = 0; i < 48000; i++)
    {
        maxD = Math.Max(maxD, Math.Max(Math.Abs(mix[2 * i] - off.GetChannelArray(0)[i]), Math.Abs(mix[2 * i + 1] - off.GetChannelArray(1)[i])));
        peak = Math.Max(peak, Math.Abs(off.GetChannelArray(0)[i]));
    }
    Gate.Check("live mix (OpenAL loopback) == offline render, sample for sample", maxD == 0 && peak > 0.1, $"max|Δ| {maxD:E2}, peak {peak:F3}");
    Gate.Check("currentTime follows the device clock", Math.Abs(ctx.currentTime - 1.0) < 0.01, $"{ctx.currentTime:F4} s after 1 s of mix");
    Gate.Check("onended delivered by AudioManager.Update", ended == 1, $"{ended}");
    // coexistence with AudioManager voices
    var tone = new float[4800]; for (int i = 0; i < tone.Length; i++) tone[i] = 0.2f * MathF.Sin(i * 0.05f);
    AudioManager.LoadPcm("wa_gate_tone", tone, 48000);
    AudioManager.Play("wa_gate_tone", new() { Channel = AudioChannel.Ui });
    var c2 = ctx.createConstantSource(); c2.offset.value = 0.1; c2.connect(ctx.destination); c2.start(ctx.currentTime); c2.stop(ctx.currentTime + 0.05);
    var both = AudioManager.RenderMix(0.05f);
    double bothPeak = both.Max(Math.Abs);
    Gate.Check("AudioManager voices and the AudioContext mix together", bothPeak > 0.15, $"peak {bothPeak:F3}");
    AudioManager.StopAll();
    AudioManager.RenderMix(0.1f);
    ctx.suspend();
    double ts = ctx.currentTime;
    var quiet = AudioManager.RenderMix(0.2f);
    Gate.Check("suspend(): silent output, clock holds", quiet.Max(Math.Abs) < 1e-6 && ctx.currentTime == ts && ctx.state == "suspended", $"{quiet.Max(Math.Abs):E1} {ctx.currentTime:F4}");
    ctx.resume();
    AudioManager.RenderMix(0.1f);
    Gate.Check("resume(): the clock runs again", ctx.currentTime > ts + 0.09 && ctx.state == "running", $"{ctx.currentTime:F4}");
    ctx.close();
    Gate.Check("close()", ctx.state == "closed", ctx.state);
    Gate.Info(ctx.Describe());
    AudioManager.Shutdown();
}
else Gate.Info("no OpenAL Soft loopback device: live-mix checks skipped");

// ── 3b. the threaded live path, timed: the loopback device pulled in 10 ms periods at the wall-clock pace,
// with the render thread and ring buffer running as on a real device ─────────────────────────────────
if (AudioManager.InitLoopback(48000))
{
    WebAudioDsp.LoopbackRenderThread = true;
    try
    {
        var ctx = new AudioContext();
        var sine = ctx.createOscillator(); sine.frequency.value = 440;
        var sg = ctx.createGain(); sg.gain.value = 0.3;
        sine.connect(sg).connect(ctx.destination); sine.start(0.1);
        Voice(ctx, 0.2);
        var oc = new OfflineAudioContext(2, 96000, 48000);
        var osine = oc.createOscillator(); osine.frequency.value = 440;
        var osg = oc.createGain(); osg.gain.value = 0.3;
        osine.connect(osg).connect(oc.destination); osine.start(0.1);
        Voice(oc, 0.2);
        var off = oc.startRendering().Result;

        // Pull `seconds` at the device's pace (late wake-ups catch up, like a device after a hiccup).
        float[] Pull(double seconds)
        {
            var o = new List<float>();
            var clock = Stopwatch.StartNew();
            double pulled = 0;
            while (pulled < seconds - 1e-9)
            {
                while (pulled < Math.Min(seconds, clock.Elapsed.TotalSeconds + 0.01) - 1e-9) { o.AddRange(AudioManager.RenderMix(0.01f)); pulled += 0.01; }
                Thread.Sleep(2);
            }
            return o.ToArray();
        }

        var mix = Pull(2.0);
        double maxD = 0;
        for (int i = 0; i < 96000 && 2 * i + 1 < mix.Length; i++)
            maxD = Math.Max(maxD, Math.Max(Math.Abs(mix[2 * i] - off.GetChannelArray(0)[i]), Math.Abs(mix[2 * i + 1] - off.GetChannelArray(1)[i])));
        Gate.Check("timed: 2 s through the render thread + ring at device pace == offline render, no underruns",
                   maxD == 0 && mix.Length == 192000 && ctx.Underruns == 0, $"max|Δ| {maxD:E2}, underruns {ctx.Underruns}, target {ctx.BufferTargetFrames} frames");

        // A game thread that stalls inside a graph change for 45 ms (longer than the 40 ms ring) eight times:
        // the first stall costs a callback or two of silence, the ring target grows, the rest play through
        // (without adaptation every stall would underrun: ≥ 8).
        long u0 = ctx.Underruns;
        int target0 = ctx.BufferTargetFrames;
        var perStall = new long[8];
        var staller = new Thread(() =>
        {
            for (int k = 0; k < 8; k++)
            {
                Thread.Sleep(200);
                perStall[k] = ctx.Underruns;
                WebAudioDsp.HoldGraphLock(ctx, 45);
            }
        });
        staller.Start();
        Pull(2.4);
        staller.Join();
        long stallUnderruns = ctx.Underruns - u0, lateUnderruns = ctx.Underruns - perStall[4];
        Gate.Check("timed: 45 ms graph-lock stalls x8 — no underrun storm, the ring adapts",
                   stallUnderruns <= 6 && lateUnderruns <= 1 && (stallUnderruns == 0 || ctx.BufferTargetFrames > target0),
                   $"underruns {stallUnderruns} (last four stalls {lateUnderruns}), target {target0} -> {ctx.BufferTargetFrames} frames");

        // suspend / resume edges: no clicks (the sine's own largest step is 0.3·2π·440/48000 = 0.0173)
        Pull(0.1);
        var before = Pull(0.1);
        ctx.suspend();
        double ts = ctx.currentTime;
        var during = Pull(0.15);
        bool silentAfterFade = during.Skip(during.Length / 2).All(v => v == 0);
        bool held = ctx.currentTime == ts;
        ctx.resume();
        var after = Pull(0.1);
        var edge = before.Concat(during).Concat(after).ToArray();
        double maxStep = 0;
        for (int i = 2; i < edge.Length; i++) maxStep = Math.Max(maxStep, Math.Abs(edge[i] - edge[i - 2]));
        Gate.Check("timed: suspend fades out, then silence; resume fades in (no clicks)",
                   maxStep < 0.025 && silentAfterFade && held && after.Skip(after.Length / 2).Max(Math.Abs) > 0.25 &&
                   ctx.currentTime > ts + 0.09 && ctx.currentTime < ts + 0.1 + ctx.BufferTargetFrames / 48000.0 + 0.05,
                   $"largest step {maxStep:F4}, silent after fade {silentAfterFade}, clock held {held}, {ts:F3} -> {ctx.currentTime:F3} (rendered ahead {ctx.BufferTargetFrames} frames)");
        Gate.Info(ctx.Describe());
        ctx.close();
    }
    finally { WebAudioDsp.LoopbackRenderThread = false; }
    AudioManager.Shutdown();
}

{
    // the real output device, silent (listener gain 0 and a gain-0 graph). Lenient: this machine may be
    // running a dozen other jobs — the timed loopback checks above are the strict ones.
    AudioManager.ListenerGain = 0f;
    if (AudioManager.HasDevice)
    {
        var ctx = new AudioContext();
        var o = ctx.createOscillator(); var g = ctx.createGain(); g.gain.value = 0;
        o.connect(g).connect(ctx.destination); o.start(); o.stop(0.3);
        int ended = 0; o.onended = () => ended++;
        var sw = Stopwatch.StartNew();
        double t0 = ctx.currentTime;
        for (int i = 0; i < 50; i++) { Thread.Sleep(16); AudioManager.Update(); }
        double wall = sw.Elapsed.TotalSeconds, adv = ctx.currentTime - t0;
        Gate.Check("real device: the render clock keeps up with the wall clock", Math.Abs(adv - wall) < 0.25, $"rendered {adv:F3} s in {wall:F3} s");
        Gate.Check("real device: onended delivered, no underrun storm", ended == 1 && ctx.Underruns <= 12, $"underruns {ctx.Underruns}, ended {ended}");
        Gate.Info(ctx.Describe());
        ctx.close();
        AudioManager.Shutdown();
    }
    else Gate.Info("no audio device: real-device check skipped");
}

// ── 4. JsWorker ─────────────────────────────────────────────────────────────────────────────
{
    var worker = new JsWorker(self => self.onmessage = e => self.postMessage((int)e.data! * 2));
    int got = 0;
    worker.onmessage = e => got = (int)e.data!;
    worker.postMessage(21);
    var sw = Stopwatch.StartNew();
    while (got == 0 && sw.ElapsedMilliseconds < 2000) { Thread.Sleep(5); worker.dispatchMessages(); }
    worker.terminate();
    Gate.Check("JsWorker postMessage round trip", got == 42, $"{got}");
}

// ── 5. Fdlibm / V8Math ──────────────────────────────────────────────────────────────────────
{
    string mref = Path.Combine(Gate.Root, "tools", "baselines", "webaudio", "math_ref.json");
    if (!File.Exists(mref)) Gate.Info("no tools/baselines/webaudio/math_ref.json: Fdlibm checks skipped");
    else
    {
        var root = JsonNode.Parse(File.ReadAllText(mref))!;
        int fdFuncs = 0, fdArgs = 0, v8Funcs = 0, v8Args = 0;
        var fdBad = new List<string>(); var v8Bad = new List<string>();
        foreach (var f in root["funcs"]!.AsArray())
        {
            string name = (string)f!["name"]!;
            int n = (int)f["n"]!;
            var spec = MathRef.Functions.First(sp => sp.Name == name);
            var x = MathRef.Inputs(spec, n);
            if (MathRef.Hash(x) != (string)f["argsHash"]!) { Gate.Check($"math {name}: the stored run matches today's inputs", false, "regenerate with sketches/fdlibm_vs_v8.cs --save"); continue; }
            bool strict = f["strict"] != null;
            var want = MathRef.Doubles(Convert.FromBase64String((string)f[strict ? "strict" : "node"]!));
            double[]? got;
            if (strict && name == "pow") { got = new double[n]; for (int i = 0; i < n; i++) got[i] = Fdlibm.pow(x[2 * i], x[2 * i + 1]); }
            else got = MathRef.Eval(spec, x, strict ? MathRef.Impl.Fdlibm : MathRef.Impl.V8Math);
            int bad = 0;
            for (int i = 0; i < n; i++) if (got == null || !MathRef.Same(got[i], want[i])) bad++;
            if (strict) { fdFuncs++; fdArgs += n; if (bad > 0) fdBad.Add($"{name} {bad}"); }
            else { v8Funcs++; v8Args += n; if (bad > 0) v8Bad.Add($"{name} {bad}"); }
        }
        Gate.Check($"Fdlibm == V8's fdlibm (ieee754.cc, clang -ffp-contract=off) bit for bit: {fdFuncs} functions, {fdArgs} args",
                   fdBad.Count == 0 && fdFuncs >= 21, fdBad.Count == 0 ? "" : string.Join(", ", fdBad));
        Gate.Check($"V8Math ** (pow) / hypot / sqrt / round / fround == node's Math bit for bit: {v8Funcs} functions, {v8Args} args",
                   v8Bad.Count == 0 && v8Funcs >= 6, v8Bad.Count == 0 ? $"({root["node"]})" : string.Join(", ", v8Bad));
    }
}

return Gate.Report("WEBAUDIO PASS", "WEBAUDIO FAIL");
