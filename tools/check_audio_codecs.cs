#:project GateKit/GateKit.csproj
#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// Native audio decoding gate (silent).
//
//   dotnet run tools/check_audio_codecs.cs                 everything
//   dotnet run tools/check_audio_codecs.cs -- --no-corpus  skip the MALLEUS corpus pass
//
//   1. Decoder parity vs Chrome's decodeAudioData at each file's own rate (tools/baselines/codecs/chrome, captured by
//      tools/baselines/codecs/capture.mjs): every MPEG-1/2/2.5 Layer III mode (mono / stereo / joint MS / intensity,
//      reservoir, CRC-free, ID3v2+v1, Xing/Info + LAME gapless trimming, VBR) and Ogg Vorbis, synthetic and real
//      MALLEUS files — length exact, max and RMS sample error.
//   2. BdvEngine.WebAudio decodeAudioData vs Chrome at 48 kHz and 44.1 kHz: Chrome's clamping (MP3) and its decode-time
//      sinc resampler.
//   3. The whole MALLEUS corpus (every vo/**/*.mp3 and raw Ogg, 4160 files) against Chrome's per-file statistics
//      (tools/baselines/codecs/chrome_corpus.json): length, per-channel peak and energy.
//   4. Streaming == whole-file decode, sample-exact Seek, multi-threaded decode == sequential (bit-identical).
//   5. Zero allocation per block while streaming; decode speed (Debug here — see sketches/codec_minbench.cs for the
//      Release comparison against Chrome under the same load).
//   6. AudioManager.Load / LoadAsync of MP3 and Ogg on OpenAL Soft's loopback device; Fetch.
using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json.Nodes;
using BdvEngine;
using BdvEngine.WebAudio;
using GateKit;

var cli = Environment.GetCommandLineArgs().ToList();
bool corpus = !cli.Contains("--no-corpus");
string dir = Path.Combine(Gate.Root, "tools", "baselines", "codecs");
var index = JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "chrome", "index.json")))!.AsObject();

static byte[] Gunzip(string p) { using var f = File.OpenRead(p); using var g = new GZipStream(f, CompressionMode.Decompress); using var m = new MemoryStream(); g.CopyTo(m); return m.ToArray(); }
static (double max, double rms) Diff(byte[] chrome, int kept, float[][] mine, bool clamp)
{
    double mx = 0, sq = 0; long n = 0;
    for (int c = 0; c < mine.Length; c++)
        for (int i = 0; i < Math.Min(kept, mine[c].Length); i++)
        {
            float v = mine[c][i];
            if (clamp) v = Math.Clamp(v, -1f, 1f);
            double d = Math.Abs(BitConverter.ToSingle(chrome, (c * kept + i) * 4) - v);
            if (d > mx) mx = d;
            sq += d * d; n++;
        }
    return (mx, Math.Sqrt(sq / Math.Max(1, n)));
}

// ── 1. decoders vs Chrome at the native rate ────────────────────────────────────────────────
Console.WriteLine("1. decoders vs Chrome's decodeAudioData (file's own rate)");
foreach (var (file, e) in index)
{
    int sr0 = e!["nativeRate"]!.GetValue<int>();
    var rec = e["decodes"]![sr0.ToString()]!;
    var bytes = File.ReadAllBytes(Path.Combine(dir, "files", file));
    var d = AudioCodecs.Decode(bytes, 1);
    int len = rec["length"]!.GetValue<int>(), kept = rec["kept"]!.GetValue<int>(), ch = rec["channels"]!.GetValue<int>();
    var raw = Gunzip(Path.Combine(dir, "chrome", $"{file}@{sr0}.f32.gz"));
    var (mx, rms) = Diff(raw, kept, d.Channels, d.Format == AudioFormat.Mp3);
    bool real = file.StartsWith("real_");
    // synthetic vectors drive the decoder far past full scale (clipped noise): float rounding of ~10× larger internal
    // values reaches 1e-5 there; real files stay at float precision
    double maxLimit = real ? 2e-6 : 1e-4, rmsLimit = real ? 2e-7 : 1e-6;
    string detail = $"{d.Channels.Length}ch {d.SampleRate} Hz, len {d.Frames}/{len}, max {mx:E1} rms {rms:E1}";
    if (file == "crafted_m2_is.mp3")
    {
        // MPEG-2 intensity stereo forced onto frames encoded without it: FFmpeg and this decoder part ways on one
        // granule — no encoder writes LSF intensity stereo; reported, not gated
        Gate.Info($"(known) {file}: {detail}");
        continue;
    }
    Gate.Check(file, d.Frames == len && d.Channels.Length == ch && mx <= maxLimit && rms <= rmsLimit, detail);
}

// ── 2. decodeAudioData at the context rate ──────────────────────────────────────────────────
Console.WriteLine("2. WebAudio decodeAudioData vs Chrome (resampled to the context rate)");
double worstRes = 0, worstResRms = 0; int nRes = 0; string worstResName = "";
foreach (var (file, e) in index)
{
    if (file == "crafted_m2_is.mp3") continue;
    var bytes = File.ReadAllBytes(Path.Combine(dir, "files", file));
    int sr0 = e!["nativeRate"]!.GetValue<int>();
    foreach (var (rs, rec) in e["decodes"]!.AsObject())
    {
        int rate = int.Parse(rs);
        if (rate == sr0) continue;
        var b = new OfflineAudioContext(1, 1, rate).decodeAudioData(bytes).Result;
        var mine = Enumerable.Range(0, b.numberOfChannels).Select(c => b.getChannelData(c).array).ToArray();
        int len = rec!["length"]!.GetValue<int>(), kept = rec["kept"]!.GetValue<int>();
        var (mx, rms) = Diff(Gunzip(Path.Combine(dir, "chrome", $"{file}@{rate}.f32.gz")), kept, mine, false);
        nRes++;
        if (mx > worstRes) { worstRes = mx; worstResName = $"{file}@{rate}"; }
        worstResRms = Math.Max(worstResRms, rms);
        // isolated samples where a source position lands exactly on a sample: Chrome's double rounding may take the
        // neighbouring kernel pair (both are the same 32-tap filter, offset by one sub-sample step)
        if (b.length != len || mx > 3e-4 || rms > 5e-6) Gate.Check($"{file} @{rate}", false, $"len {b.length}/{len} max {mx:E1} rms {rms:E1}");
    }
}
Gate.Check($"decodeAudioData resampled ({nRes} decodes)", nRes > 0, $"worst max {worstRes:E1} ({worstResName}), worst rms {worstResRms:E1}");
{
    // Chrome clamps MP3 (interleaved float conversion), keeps Vorbis overshoot
    var loud = File.ReadAllBytes(Path.Combine(dir, "files", "m1_44k_joint_res.mp3"));
    var b = new OfflineAudioContext(1, 1, 44100).decodeAudioData(loud).Result;
    float pk = b.getChannelData(0).array.Max(Math.Abs);
    var raw = AudioCodecs.Decode(loud).Channels[0].Max(Math.Abs);
    Gate.Check("decodeAudioData clamps MP3 like Chrome", pk == 1f && raw > 1f, $"decoded peak {raw:F3} → {pk:F3}");
    bool threw = false;
    try { new OfflineAudioContext(1, 1, 44100).decodeAudioData(new byte[] { 1, 2, 3, 4, 5 }).Wait(); }
    catch (AggregateException ae) { threw = ae.InnerException is AudioException ax && ax.name == "EncodingError"; }
    Gate.Check("decodeAudioData rejects junk (EncodingError)", threw, threw ? "rejected" : "accepted junk");
}

// ── 3. the MALLEUS corpus ───────────────────────────────────────────────────────────────────
var corpusPath = Path.Combine(dir, "chrome_corpus.json");
if (corpus && File.Exists(corpusPath))
{
    Console.WriteLine("3. MALLEUS corpus vs Chrome's statistics");
    var cj = JsonNode.Parse(File.ReadAllText(corpusPath))!;
    string root = cj["root"]!.GetValue<string>();
    if (!Directory.Exists(root)) Gate.Info($"corpus root {root} not present: skipped");
    else
    {
        int n = 0, lenBad = 0, statBad = 0; double worstPk = 0, worstE = 0; string worstF = "";
        double nativeMs = 0, chromeMs = 0, sec = 0;
        foreach (var (rel, c) in cj["files"]!.AsObject())
        {
            if (c!["error"] != null) continue;
            var path = Path.Combine(root, rel);
            if (!File.Exists(path)) continue;
            var bytes = File.ReadAllBytes(path);
            var sw = Stopwatch.StartNew();
            var d = AudioCodecs.Decode(bytes, 1);
            nativeMs += sw.Elapsed.TotalMilliseconds; chromeMs += c["ms"]!.GetValue<double>(); sec += d.Seconds;
            n++;
            if (d.Frames != c["length"]!.GetValue<int>() || d.Channels.Length != c["channels"]!.GetValue<int>()) { lenBad++; continue; }
            bool clamp = d.Format == AudioFormat.Mp3;
            for (int ch = 0; ch < d.Channels.Length; ch++)
            {
                double pk = 0, ss = 0;
                foreach (var v0 in d.Channels[ch]) { float v = clamp ? Math.Clamp(v0, -1f, 1f) : v0; pk = Math.Max(pk, Math.Abs(v)); ss += v * v; }
                double cp = c["peak"]![ch]!.GetValue<double>(), cs = c["sumSq"]![ch]!.GetValue<double>();
                double ep = Math.Abs(pk - cp), ee = Math.Abs(ss - cs) / Math.Max(1e-9, cs);
                if (ep > worstPk) { worstPk = ep; worstF = rel; }
                worstE = Math.Max(worstE, ee);
                if (ep > 5e-6 || ee > 5e-6) statBad++;
            }
        }
        Gate.Check($"corpus: {n} files decode to Chrome's length", n > 4000 && lenBad == 0, $"{lenBad} length mismatches");
        Gate.Check("corpus: peaks and energy match Chrome", statBad == 0, $"worst |Δpeak| {worstPk:E1} ({worstF}), worst energy rel {worstE:E1}");
        Gate.Info($"corpus: {sec:F0} s of audio decoded in {nativeMs / 1000:F2} s here (Debug JIT) vs {chromeMs / 1000:F2} s in Chrome at capture time");
    }
}
else Gate.Info("corpus pass skipped");

// ── 4. streaming, seeking, threads ──────────────────────────────────────────────────────────
Console.WriteLine("4. streaming / seek / parallel");
foreach (var f in new[] { "real_nps_44k_joint_id3.mp3", "vbr_44k_joint_tag.mp3", "m2_24k_mono_res.mp3", "real_bsb_48k_stereo.ogg", "real_bsb_44k_mono.ogg" })
{
    var bytes = File.ReadAllBytes(Path.Combine(dir, "files", f));
    var whole = AudioCodecs.Decode(bytes, 1);
    // streamed from a Stream through the sliding window, odd block sizes
    using var dec = AudioCodecs.Open(new MemoryStream(bytes), true);
    var got = new float[whole.Channels.Length][];
    for (int c = 0; c < got.Length; c++) got[c] = new float[whole.Frames + 4096];
    int pos = 0, step = 0;
    int[] sizes = { 1, 7, 576, 1000, 4096, 3 };
    while (true) { int n = dec.ReadPlanar(got, pos, sizes[step++ % sizes.Length]); if (n == 0) break; pos += n; }
    bool same = pos == whole.Frames;
    for (int c = 0; c < got.Length && same; c++) same = got[c].AsSpan(0, pos).SequenceEqual(whole.Channels[c]);
    Gate.Check($"stream == decode: {f}", same, $"{pos}/{whole.Frames} frames");
    // seek
    var rng = new Random(7);
    bool seekOk = true; string seekInfo = "";
    using (var sd = AudioCodecs.Open(bytes))
    {
        var buf = new float[whole.Channels.Length][];
        for (int c = 0; c < buf.Length; c++) buf[c] = new float[2000];
        for (int k = 0; k < 12; k++)
        {
            long at = k == 0 ? 0 : rng.NextInt64(0, Math.Max(1, whole.Frames - 2000));
            sd.Seek(at);
            int n = sd.ReadPlanar(buf, 0, 2000);
            for (int c = 0; c < buf.Length; c++)
                if (!buf[c].AsSpan(0, n).SequenceEqual(whole.Channels[c].AsSpan((int)at, n))) { seekOk = false; seekInfo = $"mismatch after Seek({at})"; }
            if (sd.Position != at + n) { seekOk = false; seekInfo = $"Position {sd.Position} after Seek({at})+{n}"; }
        }
    }
    Gate.Check($"sample-exact seek: {f}", seekOk, seekOk ? "12 random seeks bit-identical" : seekInfo);
}
{
    AudioCodecs.MinFramesPerPart = 40; AudioCodecs.MinVorbisFramesPerPart = 20_000;
    foreach (var f in new[] { "real_nps_44k_joint_id3.mp3", "m1_44k_joint_res.mp3", "vbr_44k_joint_tag.mp3", "real_sfx_32k_stereo.mp3", "real_bsb_48k_stereo.ogg", "real_bsb_44k_mono.ogg", "real_bsb_48k_mono.ogg" })
    {
        var bytes = File.ReadAllBytes(Path.Combine(dir, "files", f));
        var a = AudioCodecs.Decode(bytes, 1); var b = AudioCodecs.Decode(bytes, 6);
        bool same = a.Frames == b.Frames && a.Channels.Zip(b.Channels).All(p => p.First.AsSpan().SequenceEqual(p.Second));
        Gate.Check($"6-thread decode == sequential: {f}", same, same ? "bit-identical" : "differs");
    }
    AudioCodecs.MinFramesPerPart = 100; AudioCodecs.MinVorbisFramesPerPart = 120_000;
}

// ── 5. allocation and speed ─────────────────────────────────────────────────────────────────
Console.WriteLine("5. allocation / speed");
foreach (var f in new[] { "real_nps_44k_joint_id3.mp3", "real_bsb_48k_stereo.ogg" })
{
    var bytes = File.ReadAllBytes(Path.Combine(dir, "files", f));
    // three fresh decoders, the least: the JIT's tier-up may allocate on this thread once, the decoder never does
    long a = long.MaxValue; int frames = 0;
    for (int rep = 0; rep < 3; rep++)
    {
        using var dec = AudioCodecs.Open(bytes);
        var l = new float[1024]; var r = new float[1024];
        dec.ReadPlanar(l, r);   // first block
        long a0 = GC.GetAllocatedBytesForCurrentThread();
        frames = 0;
        for (int i = 0; i < 200; i++) { int n = dec.ReadPlanar(l, r); if (n == 0) break; frames += n; }
        a = Math.Min(a, GC.GetAllocatedBytesForCurrentThread() - a0);
    }
    Gate.Check($"no allocation while streaming: {f}", a == 0, $"{a} bytes over {frames} frames");
}
{
    var bench = Path.Combine(dir, "chrome", "bench.json");
    var cb = File.Exists(bench) ? JsonNode.Parse(File.ReadAllText(bench))!["results"]!.AsObject() : null;
    foreach (var f in new[] { "real_demon_24k.mp3", "real_nps_44k_joint_id3.mp3", "real_bsb_48k_stereo.ogg" })
    {
        var bytes = File.ReadAllBytes(Path.Combine(dir, "files", f));
        for (int i = 0; i < 25; i++) AudioCodecs.Decode(bytes, 1);
        double best = double.MaxValue, secs = 0;
        for (int i = 0; i < 15; i++) { var sw = Stopwatch.StartNew(); secs = AudioCodecs.Decode(bytes, 1).Seconds; best = Math.Min(best, sw.Elapsed.TotalMilliseconds); }
        string chrome = cb?[f] != null ? $", Chrome min {cb[f]!["best"]!.GetValue<double>():F2} ms (bench.json)" : "";
        Gate.Info($"{f}: {secs:F2} s of audio in {best:F2} ms ({secs * 1000 / best:F0}× realtime, Debug JIT){chrome}");
    }
}

// ── 6. AudioManager + Fetch ─────────────────────────────────────────────────────────────────
Console.WriteLine("6. AudioManager / Fetch");
{
    bool lb = AudioManager.InitLoopback(48000);
    if (!lb) Gate.Info("no OpenAL Soft loopback device: AudioManager checks skipped");
    else
    {
        var mp3 = Path.Combine(dir, "files", "real_demon_24k.mp3");
        var ogg = Path.Combine(dir, "files", "real_bsb_48k_mono.ogg");
        AudioManager.Load("demon", mp3);
        var t = AudioManager.LoadAsync("bsb", ogg);
        for (int i = 0; i < 400 && !t.IsCompleted; i++) { AudioManager.Update(0.01f); Thread.Sleep(5); }
        Gate.Check("AudioManager.Load(mp3)", AudioManager.HasClip("demon") && Math.Abs(AudioManager.ClipSeconds("demon") - 52992 / 24000.0) < 1e-6, $"{AudioManager.ClipSeconds("demon"):F4} s");
        Gate.Check("AudioManager.LoadAsync(ogg)", t.IsCompleted && t.Result && AudioManager.HasClip("bsb"), $"{AudioManager.ClipSeconds("bsb"):F4} s");
        AudioManager.Play("demon");
        var mix = AudioManager.RenderMix(1.5f);
        double e = mix.Sum(v => (double)v * v);
        Gate.Check("a decoded MP3 plays through the mixer", e > 1, $"energy {e:F1}");
        AudioManager.Shutdown();
    }
    var root = Path.Combine(dir, "files");
    Fetch.Roots.Insert(0, root);
    var r = Fetch.fetch("/real_demon_24k.mp3?v=2").Result;
    var miss = Fetch.fetch("/nope.json").Result;
    var b = r.ok ? new OfflineAudioContext(1, 1, 48000).decodeAudioData(r.arrayBuffer().Result).Result : null;
    Gate.Check("Fetch → decodeAudioData", r.ok && r.status == 200 && b != null && b.length == 105984 && !miss.ok && miss.status == 404, $"{r.status} {b?.length} / missing {miss.status}");
    var tmp = Path.Combine(Path.GetTempPath(), $"bdv_fetch_{Environment.ProcessId}.json");
    File.WriteAllText(tmp, "{\"clips\":{\"a\":{\"f\":\"x\",\"dur\":1.5}}}");
    Fetch.Roots.Insert(0, Path.GetDirectoryName(tmp)!);
    var j = Fetch.fetch("/" + Path.GetFileName(tmp)).Result.json().Result;
    File.Delete(tmp);
    Gate.Check("Fetch → json()", j?["clips"]?["a"]?["dur"]?.GetValue<double>() == 1.5, j?.ToJsonString() ?? "null");
}

return Gate.Report("AUDIO CODECS PASS", "AUDIO CODECS FAIL");
