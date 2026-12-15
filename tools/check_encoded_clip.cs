#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// [malleus-memdiet] Encoded clips (BdvEngine EncodedClip: kept compressed, decoded by the mixer as they play) give the SAME
// samples as a whole decode, bit for bit. Silent, CPU only (offline mixers, no device).
//
//   dotnet run -c Release tools/check_encoded_clip.cs [folder-of-mp3s] [--all]
//
// Default folder: MALLEUS's recordings (src/Examples/Malleus/assets/vo/sfx). Without --all: every file over 1 s (the clips the
// game keeps encoded) + 40 shorter ones; --all: every file.
//   1. Decoder: per file, the exact length, the kept edges, a sequential read and 24 sample-exact seeks (random, near the
//      start, near the end) against the whole decode (AudioCodecs.Decode + clamp, what the game's bank held) — every sample.
//   2. Mixer: the same clip played as a float clip and as an encoded clip in two offline mixers with the same settings —
//      one-shots and loops, pitches 0.61 / 1 / 1.37 / 2.0 (the voice's step crosses the sample grid both ways), start
//      offsets, the loop seam, HRTF and panned, a loop silenced (the mixer only keeps its clock) and brought back, voices
//      stopped and their decoders reused — the interleaved outputs compared sample by sample (identical).
//   3. Cost: the mixer's CPU per second of audio with 24 encoded voices vs the same 24 as float clips, and allocation on
//      the rendering thread after warm-up (0 bytes).
using System.Diagnostics;
using System.Numerics;
using BdvEngine;

int fails = 0;
void C(bool ok, string what, string detail = "") { Console.WriteLine($"  {(ok ? "ok  " : "FAIL")} {what,-60} {detail}"); if (!ok) fails++; }

string root = AppContext.BaseDirectory;
string? FindUp(string start, string rel) { var d = new DirectoryInfo(start); while (d != null) { var p = Path.Combine(d.FullName, rel); if (Directory.Exists(p)) return p; d = d.Parent; } return null; }
string? folder = args.FirstOrDefault(a => !a.StartsWith("--")) ?? FindUp(Directory.GetCurrentDirectory(), "src/Examples/Malleus/assets/vo/sfx");
bool all = args.Contains("--all");
if (folder == null || !Directory.Exists(folder)) { Console.WriteLine("no folder of MP3s"); return 2; }
var files = Directory.GetFiles(folder, "*.mp3", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.Ordinal).ToList();
Console.WriteLine($"{files.Count} MP3s under {folder}");

static void Clamp(float[] x) { for (int i = 0; i < x.Length; i++) { float v = x[i]; x[i] = v > 1 ? 1 : v < -1 ? -1 : v; } }
static (float[] L, float[]? R, int Sr) Reference(byte[] b)
{
    var d = AudioCodecs.Decode(b);
    foreach (var ch in d.Channels) Clamp(ch);
    return (d.Channels[0], d.Channels.Length >= 2 ? d.Channels[1] : null, d.SampleRate);
}
static bool Same(ReadOnlySpan<float> a, ReadOnlySpan<float> b) { if (a.Length != b.Length) return false; for (int i = 0; i < a.Length; i++) if (BitConverter.SingleToInt32Bits(a[i]) != BitConverter.SingleToInt32Bits(b[i])) return false; return true; }

// ── 1. decoder ─────────────────────────────────────────────────────────────────────────────────
Console.WriteLine("1. decoder: every sample of the encoded path against the whole decode");
var rng = new Random(1487);
var picked = new List<(string F, EncodedClip E, float[] L, float[]? R, int Sr)>();
long pcmBytes = 0, encBytes = 0; int nLong = 0, nShortChecked = 0, nFiles = 0, badFiles = 0;
foreach (var f in files)
{
    var bytes = File.ReadAllBytes(f);
    bool isLong = EncodedClip.TryCreate(bytes, clampUnit: true, minSeconds: 1) != null;   // what the game keeps encoded (Bank.StreamAboveSeconds)
    if (!all && !isLong && nShortChecked >= 40) continue;
    if (!isLong) nShortChecked++; else nLong++;
    nFiles++;
    var (L, R, sr) = Reference(bytes);
    var e = EncodedClip.TryCreate(bytes, clampUnit: true);
    if (e == null) { C(false, "encoded clip " + Path.GetRelativePath(folder, f), "TryCreate returned null"); badFiles++; continue; }
    bool ok = e.Frames == L.Length && e.SampleRate == sr && e.Channels == (R != null ? 2 : 1);
    string why = ok ? "" : $"frames {e.Frames}/{L.Length} sr {e.SampleRate}/{sr} ch {e.Channels}";
    // the encoded clip's own whole decode (what DecodeAll / a fallback gives)
    if (ok) { var (dl, dr) = e.DecodeAll(); ok = Same(dl, L) && (R == null || Same(dr!, R)); if (!ok) why = "DecodeAll differs"; }
    // seeks: random, near the start, near the end
    if (ok)
    {
        var d = new Mp3Decoder(bytes);
        var bl = new float[3000]; var br = new float[3000];
        var starts = new List<long> { 0, 1, 7, 8, 9, 1151, 1152, 1153, 2304 + 529, Math.Max(0, L.Length - 3000), Math.Max(0, L.Length - 1), Math.Max(0, L.Length / 2) };
        while (starts.Count < 24) starts.Add(rng.NextInt64(0, Math.Max(1, L.Length)));
        foreach (var s0 in starts.OrderBy(_ => rng.Next()))
        {
            d.Seek(s0);
            int want = (int)Math.Min(3000, L.Length - s0);
            int got = 0;
            while (got < want) { int k = d.ReadPlanar(bl.AsSpan(got, want - got), R != null ? br.AsSpan(got, want - got) : Span<float>.Empty); if (k == 0) break; got += k; }
            Clamp(bl); if (R != null) Clamp(br);
            if (got != want || !Same(bl.AsSpan(0, want), L.AsSpan((int)s0, want)) || R != null && !Same(br.AsSpan(0, want), R.AsSpan((int)s0, want))) { ok = false; why = $"seek {s0}: got {got}/{want}, samples differ"; break; }
        }
        d.Dispose();
    }
    if (!ok) { C(false, Path.GetRelativePath(folder, f), why); badFiles++; }
    pcmBytes += (long)L.Length * (R != null ? 2 : 1) * 4; encBytes += bytes.Length;
    if (isLong && picked.Count < 10 && (picked.Count < 5 || rng.Next(4) == 0)) picked.Add((f, e, L, R, sr));
}
C(badFiles == 0, $"{nFiles} files ({nLong} over 1 s): length, edges, whole decode, 24 seeks each", $"{badFiles} differ");
Console.WriteLine($"     ({(all ? "every file" : "every file over 1 s + 40 shorter; --all: every file")})");
Console.WriteLine($"     float PCM {pcmBytes / 1048576.0:F1} MB · encoded {encBytes / 1048576.0:F1} MB");
// a short clip too (the mixer's edges and one-shot end on a clip that fits its window)
foreach (var f in files)
{
    var bytes = File.ReadAllBytes(f);
    var e = EncodedClip.TryCreate(bytes, clampUnit: true);
    if (e == null || e.Frames > 6000) continue;
    var (L, R, sr) = Reference(bytes);
    picked.Add((f, e, L, R, sr)); break;
}

// ── 2. mixer renders: float clip vs encoded clip ─────────────────────────────────────────────────
Console.WriteLine("2. mixer: float clip vs encoded clip, rendered (interleaved output compared bit for bit)");
const int SR = 48000, B = SpatialAudio.BlockFrames;
static SpatialAudio Mixer() { var m = SpatialAudio.CreateOffline(SR); m.ListenerFromAudioManager = false; m.SetListener(Vector3.Zero, -Vector3.UnitZ, Vector3.UnitY); return m; }
var spatial = new SpatialSettings { MaxDistance = 1e9f };
var panned = spatial with { Hrtf = false };
int scen = 0, scenBad = 0;
foreach (var (f, e, L, R, sr) in picked)
{
    var floatClip = R != null ? new SpatialClip(L, R, sr) : new SpatialClip(L, sr);
    var encClip = new SpatialClip(e);
    double len = L.Length / (double)sr;
    var cases = new List<(string Name, bool Loop, float Pitch, double Offset, SpatialSettings S, double Secs, Action<SpatialAudio, SpatialSound>? Script)>
    {
        ("one-shot HRTF pitch 1", false, 1f, 0, spatial, Math.Min(len + 0.3, 12), null),
        ("one-shot panned pitch 1.37 offset", false, 1.37f, len * 0.4, panned, Math.Min(len * 0.6 / 1.37 + 0.3, 10), null),
        ("loop seam pitch 0.61", true, 0.61f, Math.Max(0, len - 0.4), spatial, 2.5, null),
        ("loop seam pitch 2.0", true, 2.0f, Math.Max(0, len - 0.7), panned, 3.0, null),
        ("loop, silenced (clock only) then back", true, 1f, len * 0.25, panned, 9, (m, h) => { h.SetVolume(0); }),
    };
    foreach (var c in cases)
    {
        int n = (int)(c.Secs * SR) / B * B;
        float[] Out(SpatialClip clip)
        {
            var m = Mixer();
            var h = m.Play(clip, new Vector3(1.5f, 0.2f, -2f), c.S, 0.8f, c.Pitch, c.Loop, c.Offset);
            var o = new float[n * 2];
            if (c.Script == null) { m.Render(o); return o; }
            int third = n / 3 / B * B;
            m.Render(o.AsSpan(0, third * 2));
            c.Script(m, h);
            m.Render(o.AsSpan(third * 2, third * 2));   // silent: the mixer only advances the loop's clock
            h.SetVolume(0.8f);
            m.Render(o.AsSpan(third * 4));
            return o;
        }
        var a = Out(floatClip); var b = Out(encClip);
        int firstDiff = -1; for (int i = 0; i < a.Length; i++) if (BitConverter.SingleToInt32Bits(a[i]) != BitConverter.SingleToInt32Bits(b[i])) { firstDiff = i; break; }
        double rms = 0; for (int i = 0; i < a.Length; i++) rms += (double)a[i] * a[i]; rms = Math.Sqrt(rms / Math.Max(1, a.Length));
        scen++;
        if (firstDiff >= 0 || rms < 1e-6) { scenBad++; C(false, $"{Path.GetFileName(Path.GetDirectoryName(f))}/{Path.GetFileName(f)} {c.Name}", firstDiff >= 0 ? $"differs from sample {firstDiff / 2}" : "silent render"); }
    }
}
// voices stopped mid-way and the pool's decoders reused by the next voices (several voices of one clip at once)
{
    var (f, e, L, R, sr) = picked[0];
    var floatClip = R != null ? new SpatialClip(L, R, sr) : new SpatialClip(L, sr);
    var encClip = new SpatialClip(e);
    float[] Out(SpatialClip clip)
    {
        var m = Mixer(); int n = SR * 6 / B * B; var o = new float[n * 2]; int step = n / 6 / B * B, w = 0;
        var hs = new List<SpatialSound>();
        for (int k = 0; k < 6; k++)
        {
            hs.Add(m.Play(clip, new Vector3(k - 3, 0, -2), panned, 0.3f, 0.8f + 0.1f * k, k % 2 == 0, k * 0.37));
            if (k >= 2) hs[k - 2].Stop(0.05f);
            m.Render(o.AsSpan(w * 2, step * 2)); w += step;
        }
        return o;
    }
    var a = Out(floatClip); var b = Out(encClip);
    bool same = Same(a, b);
    scen++; if (!same) scenBad++;
    C(same, "6 voices of one clip, staggered, stopped, decoders reused");
}
C(scenBad == 0, $"{scen} mixer scenarios on {picked.Count} clips: identical output", $"{scenBad} differ");

// ── 3. cost ───────────────────────────────────────────────────────────────────────────────────────
Console.WriteLine("3. cost: 24 voices for 10 s of audio, float vs encoded (best of 3)");
{
    var longs = picked.Where(p => p.L.Length > 48000 * 6).Take(6).ToList();
    if (longs.Count == 0) longs = picked.Take(1).ToList();
    double Time(bool enc, out long alloc)
    {
        double best = double.MaxValue; alloc = 0;
        for (int round = 0; round < 3; round++)
        {
            var m = Mixer();
            for (int k = 0; k < 24; k++)
            {
                var p = longs[k % longs.Count];
                var clip = enc ? new SpatialClip(p.E) : p.R != null ? new SpatialClip(p.L, p.R, p.Sr) : new SpatialClip(p.L, p.Sr);
                m.Play(clip, new Vector3(MathF.Sin(k), 0, -2 - k * 0.3f), k % 3 == 0 ? spatial : panned, 0.1f, 0.9f + 0.01f * k, true, k * 0.41);
            }
            var o = new float[B * 2 * 16];
            for (int w = 0; w < 30; w++) m.Render(o);   // warm-up: voices started, decoders positioned
            int blocks = SR * 10 / (B * 16);
            long a0 = GC.GetAllocatedBytesForCurrentThread();
            long t0 = Stopwatch.GetTimestamp();
            for (int w = 0; w < blocks; w++) m.Render(o);
            double ms = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            best = Math.Min(best, ms / 10);
            alloc = GC.GetAllocatedBytesForCurrentThread() - a0;
        }
        return best;
    }
    double tf = Time(false, out var af), te = Time(true, out var ae);
    Console.WriteLine($"     float clips {tf:F1} ms CPU per second of audio, encoded {te:F1} ms ({(te / tf - 1) * 100:+0;-0} %)");
    C(ae == 0 && af == 0, "no allocation on the rendering thread after warm-up", $"float {af} B, encoded {ae} B");
    C(te < 1000 * 0.25, "encoded voices well inside real time (< 25 % of a core for 24 voices)", $"{te:F1} ms / s");
}

Console.WriteLine(fails == 0 ? "PASS" : $"FAIL ({fails})");
return fails == 0 ? 0 : 1;
