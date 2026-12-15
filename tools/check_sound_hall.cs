#:project GateKit/GateKit.csproj
// Sound Hall gate (editor panel View ▸ Sound Hall; docs/EDITOR.md "Sound Hall").
//
//   dotnet run tools/check_sound_hall.cs            (from the repo root; headless, no window, no sound)
//
// A temp sketch with its own ISoundHallSource (known tones: a 440/880 Hz pair of takes, one that clips, one that is
// silent, a drone bed) and a .wav file next to it, in a headless editor host. Checks: the game's source comes first
// with the built-in ones after it; the list and its take stats; every take of a sound in detail; the audit finds the
// clipping and the silent sound and nothing else; bed toggles; the listener pad's spatial readout; render to a WAV;
// the project's audio files; the panel draws. Then each example game that has a Sound Hall source: it lists its
// sounds and they render.
using System.Diagnostics;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using GateKit;

Gate.TimeoutSeconds = 900;
var root = Gate.Root;
var tmp = Path.Combine(Path.GetTempPath(), $"bdv-sound-gate-{Environment.ProcessId}");
Directory.CreateDirectory(Path.Combine(tmp, "sounds"));

Console.WriteLine("sound hall gate — building tools/Live (Release)");
var build = Process.Start(new ProcessStartInfo("dotnet", $"build \"{Path.Combine(root, "tools", "Live")}\" -c Release -v q --nologo") { RedirectStandardOutput = true, RedirectStandardError = true })!;
var bo = build.StandardOutput.ReadToEndAsync(); var be = build.StandardError.ReadToEndAsync();
build.WaitForExit();
if (build.ExitCode != 0) { Console.Error.WriteLine(bo.Result + be.Result); return 1; }
var live = Path.Combine(root, "tools", "Live", "bin", "Release", "net10.0", "Live");

// ── the temp sketch and its sounds ──
var sketch = Path.Combine(tmp, "sound_gate.cs");
File.WriteAllText(sketch, """
    using BdvEngine;
    using BdvEngine.Editor;
    using System.Numerics;

    Sketch.Run(setup: w => w.Environment.Sky = new Vector3(0.1f, 0.1f, 0.12f));

    public sealed class GateSounds : ISoundHallSource
    {
        public string Title => "Gate sounds";
        static Sound Tone(float hz, float sec, float amp)
        {
            int sr = 44100;
            var a = new float[(int)(sr * sec)];
            for (int i = 0; i < a.Length; i++) a[i] = Math.Clamp(amp * MathF.Sin(2 * MathF.PI * hz * i / sr), -1f, 1f);
            return new Sound(a, sr);
        }
        public IReadOnlyList<SoundHallEntry> Entries() => new SoundHallEntry[]
        {
            new() { Id = "beep", Group = "Tones", Description = "440 Hz, then 880 Hz", Variants = 2, Bus = "sfx", Snippet = "Gate.Play(\"beep\");" },
            new() { Id = "loud", Group = "Tones", Description = "too hot: clips" },
            new() { Id = "hush", Group = "Tones", Description = "next to nothing" },
            new() { Id = "drone", Group = "Beds", Kind = SoundKind.Ambience, Description = "a 110 Hz bed" },
        };
        bool _drone;
        public bool Play(SoundHallEntry e, int variant, Vector2? at) => false;
        public bool Toggle(SoundHallEntry e) { if (e.Id == "drone") _drone = !_drone; return _drone; }
        public bool IsPlaying(SoundHallEntry e) => e.Id == "drone" && _drone;
        public void StopAll() => _drone = false;
        public Sound? Render(SoundHallEntry e, int variant, float maxSeconds) => e.Id switch
        {
            "beep" => Tone(variant == 0 ? 440 : 880, 0.5f, 0.5f),
            "loud" => Tone(220, 0.3f, 1.4f),
            "hush" => Tone(440, 0.3f, 0.0001f),
            "drone" => Tone(110, Math.Min(maxSeconds, 12), 0.3f),
            _ => null,
        };
        public SoundHallSpatial? Spatial(SoundHallEntry e, float x, float y)
        {
            float d = MathF.Sqrt(x * x + y * y);
            return new SoundHallSpatial(MathF.Max(0, 1 - d / 30), Math.Clamp(x / 30, -1, 1), 0, 0, d);
        }
        public float PadRange => 30;
    }
    """);
WriteWav(Path.Combine(tmp, "sounds", "tone.wav"), 660, 0.25f);

int port = FreePort();
var log = new List<string>();
var psi = new ProcessStartInfo(live) { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = root };
psi.Environment["BDV_EDITOR_HOME"] = Path.Combine(tmp, "home");
foreach (var a in new[] { sketch, "--editor", "--offscreen", "--size", "1500x950", "--port", port.ToString() }) psi.ArgumentList.Add(a);
var host = LiveGuard.Start(psi, "editor host", maxSeconds: 900);   // [wyrdmark-kernel] bounded
host.OutputDataReceived += (_, e) => { if (e.Data != null) lock (log) log.Add(e.Data); };
host.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (log) log.Add(e.Data); };
host.BeginOutputReadLine(); host.BeginErrorReadLine();
var http = new HttpClient { Timeout = TimeSpan.FromSeconds(Gate.TimeoutSeconds) };
string Esc(string s) => Uri.EscapeDataString(s);
JsonObject Get(string q) => JsonNode.Parse(http.GetStringAsync($"http://127.0.0.1:{port}{q}").GetAwaiter().GetResult())!.AsObject();
JsonObject E(string q) => Get("/editor/" + q);
bool Ok(JsonObject j) => j["ok"]?.GetValue<bool>() == true;
string S(JsonNode? n) => n?.ToString() ?? "";
double D(JsonNode? n) => n == null ? double.NaN : n.GetValue<double>();
JsonObject? Until(Func<JsonObject?> probe, double seconds)
{
    var sw = Stopwatch.StartNew();
    while (sw.Elapsed.TotalSeconds < seconds) { try { if (probe() is { } r) return r; } catch { } Thread.Sleep(300); }
    return null;
}
JsonObject? Running(string target, double s = 300) => Until(() =>
{
    var st = Get("/status");
    return S(st["target"]) == target && st["run"]?["idle"]?.GetValue<bool>() == false && st["run"]?["loaded"]?.GetValue<bool>() == true ? st : null;
}, s);

int exit = 1;
try
{
    var up = Running(sketch, 120);
    Gate.Check("editor up on the sketch", up != null, up != null ? $"build {S(up["build"]?["ms"])} ms" : "no");

    var src = E("sound/sources");
    var titles = (src["sources"] as JsonArray ?? new()).Select(s => S(s!["title"])).ToList();
    Gate.Check("game source first", titles.Count == 3 && titles[0] == "Gate sounds" && titles.Contains("Loaded clips") && titles.Any(t => t.StartsWith("Audio files")),
        string.Join(" | ", titles));

    var list = E("sound/list?analyse=1");
    var sounds = (list["sounds"] as JsonArray ?? new()).Select(x => x!.AsObject()).ToList();
    var beep = sounds.FirstOrDefault(x => S(x["id"]) == "beep");
    Gate.Check("list + take stats", sounds.Count == 4 && Math.Abs(D(beep?["take0"]?["seconds"]) - 0.5) < 0.01 && Math.Abs(D(beep?["take0"]?["peakDb"]) - (-6.0)) < 0.3,
        $"{sounds.Count} sounds; beep take 0: {S(beep?["take0"]?["seconds"])} s, peak {S(beep?["take0"]?["peakDb"])} dB, loud {S(beep?["take0"]?["loudDb"])} dB");

    var det = E("sound/detail?id=beep");
    var takes = (det["takes"] as JsonArray ?? new()).Select(x => x!.AsObject()).ToList();
    Gate.Check("detail renders every take", takes.Count == 2 && takes.All(t => Math.Abs(D(t["seconds"]) - 0.5) < 0.01) && S(det["snippet"]).Contains("beep"),
        $"{takes.Count} takes, {string.Join(", ", takes.Select(t => $"{S(t["seconds"])} s"))}");

    var audit = E("sound/audit");
    var problems = (audit["problems"] as JsonArray ?? new()).Select(S).ToList();
    Gate.Check("audit: clipping + silence", problems.Count == 2 && problems.Any(p => p.StartsWith("loud#0") && p.Contains("clips")) && problems.Any(p => p.StartsWith("hush#0") && p.Contains("silent")),
        $"{S(audit["summary"])}: {string.Join(" | ", problems)}");

    var t1 = E("sound/play?id=drone"); var t2 = E("sound/play?id=drone");
    Gate.Check("bed toggles", t1["playing"]?.GetValue<bool>() == true && t2["playing"]?.GetValue<bool>() == false, $"on {S(t1["playing"])}, off {S(t2["playing"])}");

    var pad = E("sound/pad?id=beep&x=15&y=0");
    Gate.Check("listener pad spatial", Math.Abs(D(pad["spatial"]?["gain"]) - 0.5) < 1e-3 && Math.Abs(D(pad["spatial"]?["pan"]) - 0.5) < 1e-3,
        $"gain {S(pad["spatial"]?["gain"])}, pan {S(pad["spatial"]?["pan"])} at (15, 0)");

    var wav = Path.Combine(tmp, "beep1.wav");
    var ren = E($"sound/render?id=beep&variant=1&out={Esc(wav)}");
    Gate.Check("render to WAV", Ok(ren) && File.Exists(wav) && new FileInfo(wav).Length > 40_000, $"{(File.Exists(wav) ? new FileInfo(wav).Length : 0):N0} bytes");

    E("focus?panel=soundhall");
    E("sound/source?name=Gate");
    Get("/editor/frames?n=20");
    var shot = E($"screenshot?what=editor&out={Esc(Path.Combine(tmp, "hall.png"))}");
    Gate.Check("the hall draws", Ok(shot) && D(shot["stddev"]) > 5, $"σ {S(shot["stddev"])}");

    E("sound/source?name=files");
    var files = (E("sound/list?analyse=1")["sounds"] as JsonArray ?? new()).Select(x => x!.AsObject()).ToList();
    var tone = files.FirstOrDefault(f => S(f["id"]) == "sounds/tone.wav");
    Gate.Check("project audio files", tone != null && Math.Abs(D(tone["take0"]?["seconds"]) - 0.25) < 0.01, tone != null ? $"sounds/tone.wav {S(tone["take0"]?["seconds"])} s" : "not listed");

    // ── the example games' own sources ──
    foreach (var (game, gameArgs) in new[] { ("Netherreign", "--quick --seed 7"), ("NovaRoma", "--quick --seed 1234"), ("DarkerBelow", "--quick crypts --seed 3") })
    {
        var dir = Path.Combine(root, "src", "Examples", game);
        if (!Directory.Exists(Path.Combine(dir, "EditorExt")) || !Directory.GetFiles(Path.Combine(dir, "EditorExt"), "*SoundHall*.cs").Any()) { Gate.Info($"{game}: no Sound Hall source — skipped"); continue; }
        Get($"/run?target={Esc(dir)}&args={Esc(gameArgs)}&timeout=600");
        var run = Running(dir, 600);
        var gs = run != null ? E("sound/sources") : null;
        var first = S((gs?["sources"] as JsonArray)?[0]?["title"]);
        var gl = run != null ? E("sound/list") : null;
        var gsounds = (gl?["sounds"] as JsonArray ?? new()).Select(x => x!.AsObject()).ToList();
        var sfx = gsounds.Where(x => S(x["kind"]) == "sfx").ToList();
        var sample = sfx.Where((_, i) => i % Math.Max(1, sfx.Count / 6) == 0).Take(6).ToList();
        var rendered = sample.Select(x => E($"sound/detail?id={Esc(S(x["id"]))}")).ToList();
        bool allRender = rendered.Count > 0 && rendered.All(r => (r["takes"] as JsonArray)?.All(t => t?["error"] == null && D(t!["seconds"]) > 0) == true);
        Gate.Check($"{game}: its own sounds", run != null && !first.StartsWith("Loaded") && !first.StartsWith("Audio files") && sfx.Count >= 10 && allRender,
            $"\"{first}\": {gsounds.Count} entries ({sfx.Count} sfx, {gsounds.Count(x => S(x["kind"]) == "music")} music, {gsounds.Count(x => S(x["kind"]) == "ambience")} ambience); {rendered.Count} sampled sounds render");
    }

    // [wave 3] a WebGPU run of this gate must really host its runs on WebGPU (BDV_BACKEND=webgpu reaches the hosted engine)
    if (Gate.IsWebGpu) { bool wg; lock (log) wg = log.Any(l => l.Contains("hosted (headless device")); Gate.Check("runs on WebGPU (hosted)", wg, wg ? "[webgpu] hosted runs (headless device)" : "no [webgpu] hosted line in the host log"); }
    exit = Gate.Report("SOUND HALL GATE PASS", "SOUND HALL GATE FAIL");
}
catch (Exception e)
{
    Console.Error.WriteLine($"gate error: {e}");
    lock (log) foreach (var l in log.TakeLast(60)) Console.Error.WriteLine("  | " + l);
    exit = 1;
}
finally
{
    try { http.GetStringAsync($"http://127.0.0.1:{port}/stop").Wait(TimeSpan.FromSeconds(20)); } catch { }
    if (!host.WaitForExit(30_000)) { try { host.Kill(true); } catch { } }
}
if (exit != 0) lock (log) foreach (var l in log.TakeLast(40)) Console.Error.WriteLine("  | " + l);
else try { Directory.Delete(tmp, true); } catch { }
return exit;

static void WriteWav(string path, float hz, float seconds)
{
    int sr = 44100, n = (int)(sr * seconds);
    using var bw = new BinaryWriter(File.Create(path));
    bw.Write(Encoding.ASCII.GetBytes("RIFF")); bw.Write(36 + n * 2); bw.Write(Encoding.ASCII.GetBytes("WAVE"));
    bw.Write(Encoding.ASCII.GetBytes("fmt ")); bw.Write(16); bw.Write((short)1); bw.Write((short)1); bw.Write(sr); bw.Write(sr * 2); bw.Write((short)2); bw.Write((short)16);
    bw.Write(Encoding.ASCII.GetBytes("data")); bw.Write(n * 2);
    for (int i = 0; i < n; i++) bw.Write((short)(MathF.Sin(2 * MathF.PI * hz * i / sr) * 0.4f * 32767));
}

static int FreePort()
{
    for (int p = 5440; p < 5490; p++)
    {
        try { var l = new TcpListener(System.Net.IPAddress.Loopback, p); l.Start(); l.Stop(); return p; } catch { }
    }
    return 5499;
}
