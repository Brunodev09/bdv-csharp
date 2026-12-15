#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// A look at the native audio work without ears: waveform + spectrogram sheets (AudioAnalysis.SaveSheet).
//   dotnet run sketches/audio_native_sheet.cs -- <out dir>
// 1. a MALLEUS demon line and a recording: Chrome's decodeAudioData vs the native decoders, and their difference ×1000;
// 2. a 4 kHz tone circling the head: native SpatialAudio HRTF vs Chrome's HRTF panner (BdvEngine.WebAudio port).
using System.IO.Compression;
using System.Numerics;
using BdvEngine;
using BdvEngine.WebAudio;

string outDir = args.Length > 0 ? args[0] : "shots/audio_native";
Directory.CreateDirectory(outDir);
string dir = "tools/baselines/codecs";
static byte[] Gunzip(string p) { using var f = File.OpenRead(p); using var g = new GZipStream(f, CompressionMode.Decompress); using var m = new MemoryStream(); g.CopyTo(m); return m.ToArray(); }
var items = new List<(string, Sound)>();
foreach (var (file, sr) in new[] { ("real_demon_24k.mp3", 24000), ("real_bsb_48k_stereo.ogg", 48000) })
{
    var raw = Gunzip(Path.Combine(dir, "chrome", $"{file}@{sr}.f32.gz"));
    var d = AudioCodecs.Decode(File.ReadAllBytes(Path.Combine(dir, "files", file)));
    int kept = raw.Length / 4 / d.Channels.Length;
    var c = new float[kept]; var m = new float[kept]; var df = new float[kept];
    for (int i = 0; i < kept; i++) { c[i] = BitConverter.ToSingle(raw, i * 4); m[i] = d.Format == AudioFormat.Mp3 ? Math.Clamp(d.Channels[0][i], -1, 1) : d.Channels[0][i]; df[i] = (m[i] - c[i]) * 1000; }
    items.Add(($"{file}: Chrome", new Sound(c, sr)));
    items.Add(($"{file}: native", new Sound(m, sr)));
    items.Add(($"{file}: (native − Chrome) × 1000", new Sound(df, sr)));
}
{
    const int SR = 48000; int n = SR * 2;
    var tone = new float[n]; for (int i = 0; i < n; i++) tone[i] = 0.5f * MathF.Sin(2 * MathF.PI * 4000 * i / SR);
    Vector3 PosAt(double t) { double a = t * Math.PI * 1.3; return new Vector3((float)(2 * Math.Sin(a)), 0, (float)(-2 * Math.Cos(a))); }
    var m = SpatialAudio.CreateOffline(SR); m.ListenerFromAudioManager = false; m.SetListener(Vector3.Zero, -Vector3.UnitZ, Vector3.UnitY);
    var h = m.Play(new SpatialClip(tone, SR), PosAt(0), new SpatialSettings { ReverbSend = 0, AirAbsorption = 0, Doppler = 0, FarFade = 0 });
    var nat = new float[n * 2];
    for (int b = 0; b < n / 128; b++) { h.SetPosition(PosAt(b * 128.0 / SR)); m.Render(nat.AsSpan(b * 256, 256)); }
    var oc = new OfflineAudioContext(2, n, SR);
    var buf = oc.createBuffer(1, n, SR); tone.CopyTo(buf.getChannelData(0).array, 0);
    var s = oc.createBufferSource(); s.buffer = buf;
    var p = oc.createPanner(); p.panningModel = "HRTF";
    for (int q = 0; q < n / 128; q++) { var v = PosAt(q * 128.0 / SR); p.positionX.setValueAtTime(v.X, q * 128.0 / SR); p.positionZ.setValueAtTime(v.Z, q * 128.0 / SR); }
    s.connect(p).connect(oc.destination); s.start(0);
    var ch = oc.startRendering().Result;
    var nl = Enumerable.Range(0, n).Select(i => nat[2 * i]).ToArray();
    items.Add(("4 kHz circling: native HRTF (left ear)", new Sound(nl, SR)));
    items.Add(("4 kHz circling: Chrome's HRTF panner (left ear)", new Sound(ch.getChannelData(0).array, SR)));
}
var path = Path.Combine(outDir, "audio_native_sheet.png");
AudioAnalysis.SaveSheet(path, items, columns: 3, cellWidth: 420, cellHeight: 200);
Console.WriteLine(path);
