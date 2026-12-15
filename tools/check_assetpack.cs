#:project GateKit/GateKit.csproj
#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// [wyrdmark-assets] Asset-pack gate (docs/native/assets.md): the exported WYRDMARK pack (wyrdmark/port-assets) through the
// engine's GlbLoader / AssetCatalog / AssetPack.
//
//   dotnet run -c Release tools/check_assetpack.cs                 (CPU parts + the GPU sketch on GL)
//   dotnet run -c Release tools/check_assetpack.cs -- --webgpu     (the GPU sketch on WebGPU)
//   … -- --cpu-only    skip the sketch      … -- --pack <dir>   another pack root      … -- --load-only (timings only)
//
// Checks:
//   A1 every GLB the manifests name decodes (GlbLoader.Decode, the streaming path) with every attribute array bit-equal to the
//      live three.js geometry's fingerprint (manifest `prints`: SHA-256 of the typed array — positions, normals, uvs, colours,
//      aMat, aTint, skin indices / weights, shared-mode indices, exact morph targets): 17 048 arrays today;
//   A2 Parse (synchronous) == Decode (streaming) per primitive, bit for bit;
//   A3 clips: every channel of every clip samples to its baked keys at the key times and to three's interpolation between
//      them; markers == the manifest's events in order with repeated names kept;
//   A4 swatch PNGs (982) == the raw array's layers, texel for texel (the GPU arrays are checked by the sketch);
//   A5 bake: the fast binary format round-trips bit-exact; cold (GLB) vs warm (bake) load of the whole pack, memory;
//   A6 (sketch) texture arrays uploaded texel-equal on the GPU (swatch raw + ground PNG array), mips in linear space;
//      morph targets blend; a streamed Instantiate == a synchronous Parse on screen; the upload footprint stays bounded;
//      the lineup shots.
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using BdvEngine;
using GateKit;

bool cpuOnly = args.Contains("--cpu-only"), loadOnly = args.Contains("--load-only");
if (ArgOf("--load-child") is { } childBake) return LoadChild(childBake);
string pack = ArgOf("--pack") ?? Path.Combine(Environment.GetEnvironmentVariable("HOME")!, "Desktop/Work/bdv-architect/wyrdmark/port-assets");
string? ArgOf(string k) { int i = Array.IndexOf(args, k); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
var names = new Dictionary<string, string> { ["_AMAT"] = "aMat", ["_ATINT"] = "aTint", ["_SKININDEX"] = "skinIndex", ["_SKINWEIGHT"] = "skinWeight" };
var opts = new GlbOptions { AttributeNames = names };
Console.WriteLine($"Asset-pack gate — pack {pack}, {Environment.ProcessorCount} processors");
var cat = AssetCatalog.Open(pack);
if (loadOnly) goto load;

// every (file → print entries) pair, as the TS verifier collects them
var jobs = new Dictionary<string, List<(JsonElement Prints, JsonElement Clips, string Ctx)>>(StringComparer.Ordinal);
foreach (var kind in cat.Kinds) Collect(cat.Manifest(kind), kind);
void Collect(JsonElement v, string ctx)
{
    if (v.ValueKind == JsonValueKind.Array) { int i = 0; foreach (var x in v.EnumerateArray()) Collect(x, $"{ctx}[{i++}]"); return; }
    if (v.ValueKind != JsonValueKind.Object) return;
    if (v.TryGetProperty("file", out var f) && f.ValueKind == JsonValueKind.String && f.GetString()!.EndsWith(".glb"))
    {
        if (!jobs.TryGetValue(f.GetString()!, out var l)) jobs[f.GetString()!] = l = new();
        l.Add((v.TryGetProperty("prints", out var p) ? p : default, v.TryGetProperty("clips", out var c) ? c : default, ctx));
    }
    foreach (var p in v.EnumerateObject()) if (p.Name != "prints") Collect(p.Value, $"{ctx}.{p.Name}");
}
Gate.Info($"{jobs.Count} GLBs named by {cat.Kinds.Count} manifests");

// ═════════════════════════════════ A1 + A2 + A3: decode, fingerprints, clips ═════════════════════════════════
long attrs = 0, exact = 0, morphs = 0, clipsN = 0, chans = 0, keyChecks = 0, markerClips = 0, markerBad = 0, parseDiff = 0, parsed = 0;
double maxKeyErr = 0, maxMidErr = 0, decodeMs = 0;
var bad = new System.Collections.Concurrent.ConcurrentQueue<string>();
var files = jobs.Keys.ToArray();
long t0 = Stopwatch.GetTimestamp();
Parallel.ForEach(files, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(2, Environment.ProcessorCount - 2) }, file =>
{
    GlbDecoded d;
    long ta = Stopwatch.GetTimestamp();
    try { d = GlbLoader.Decode(Path.Combine(pack, file), opts); }
    catch (Exception e) { bad.Enqueue($"{file}: decode threw {e.GetType().Name}: {e.Message}"); return; }
    Add(ref decodeMs, Stopwatch.GetElapsedTime(ta).TotalMilliseconds);
    using var doc = JsonDocument.Parse(d.JsonBytes);
    var J = doc.RootElement;
    var checkedMesh = new HashSet<int>();
    long la = 0, le = 0, lm = 0;
    foreach (var ent in jobs[file])
    {
        if (ent.Prints.ValueKind != JsonValueKind.Array) continue;
        foreach (var pr in ent.Prints.EnumerateArray())
        {
            int mi = pr.GetProperty("mesh").GetInt32();
            if (!checkedMesh.Add(mi)) continue;
            var prims = d.MeshPrimitives(mi);
            var mj = J.GetProperty("meshes")[mi];
            string mode = mj.TryGetProperty("extras", out var mx) && mx.TryGetProperty("geometry", out var g) && g.TryGetProperty("mode", out var md) ? md.GetString()! : "split";
            var print = pr.GetProperty("print");
            foreach (var a in print.GetProperty("attrs").EnumerateObject())
            {
                if (a.Value.TryGetProperty("instanced", out var ins) && ins.ValueKind == JsonValueKind.True) continue;
                la++;
                string type = a.Value.GetProperty("type").GetString()!; int item = a.Value.GetProperty("itemSize").GetInt32();
                byte[]? full = mode == "split" ? Concat(prims.Select(m => Expand(Stream(m, a.Name, item), item, Indices(m)))) : TypedOrNull(Stream(prims.Length > 0 ? prims[0] : null, a.Name, item), type);
                if (mode == "split" && full != null) full = Typed(Floats(full), type);
                if (full != null && Hex(SHA256.HashData(full)) == a.Value.GetProperty("sha").GetString()) le++;
                else bad.Enqueue($"{file} mesh {mi} {a.Name} ({type} × {item}): {(full == null ? "missing" : "differs")} ({ent.Ctx})");
            }
            if (mode == "shared" && print.TryGetProperty("index", out var ix) && ix.ValueKind == JsonValueKind.Object)
            {
                la++;
                var all = prims.SelectMany(m => Indices(m)).ToArray();
                byte[] b = ix.GetProperty("type").GetString() == "Uint32Array" ? System.Runtime.InteropServices.MemoryMarshal.AsBytes<uint>(all.Select(x => (uint)x).ToArray()).ToArray()
                                                                              : System.Runtime.InteropServices.MemoryMarshal.AsBytes<ushort>(all.Select(x => (ushort)x).ToArray()).ToArray();
                if (Hex(SHA256.HashData(b)) == ix.GetProperty("sha").GetString()) le++; else bad.Enqueue($"{file} mesh {mi}: index differs");
            }
            if (print.TryGetProperty("morph", out var mo) && mo.TryGetProperty("position", out var mpos) && mpos.ValueKind == JsonValueKind.Array)
            {
                int ti = 0;
                foreach (var mt in mpos.EnumerateArray())
                {
                    la++; lm++;
                    byte[]? full = mode == "split"
                        ? Concat(prims.Select(m => Expand(m.Morphs?.Absolute[ti], 3, Indices(m))))
                        : (prims.Length > 0 && prims[0].Morphs?.Absolute[ti] is { } ab ? Typed(ab, "Float32Array") : null);
                    if (full != null && Hex(SHA256.HashData(full)) == mt.GetProperty("sha").GetString()) le++; else bad.Enqueue($"{file} mesh {mi} morph {ti} differs");
                    ti++;
                }
            }
        }
    }
    Interlocked.Add(ref attrs, la); Interlocked.Add(ref exact, le); Interlocked.Add(ref morphs, lm);

    // A3: clips — keys and midpoints, markers vs the manifest's events
    if (d.Clips != null)
    {
        double ke = 0, me = 0; long kc = 0, ch = 0;
        foreach (var c in d.Clips)
            foreach (var cn in c.Channels)
            {
                ch++;
                var s = cn.Sampler; int k = s.Components;
                for (int i = 0; i < s.Times.Length; i++)
                {
                    kc++;
                    if (k == 4)
                    {
                        var q = s.SampleQuaternion(s.Times[i]);
                        ke = Math.Max(ke, QErr(q, s.Values, i * 4));
                        if (i + 1 < s.Times.Length)
                        {
                            float tm = s.Times[i] + (s.Times[i + 1] - s.Times[i]) * 0.5f;
                            float f = (tm - s.Times[i]) / (s.Times[i + 1] - s.Times[i]);
                            me = Math.Max(me, QErr(s.SampleQuaternion(tm), SlerpFlat(s.Values, i * 4, (i + 1) * 4, f), 0));
                        }
                    }
                    else
                    {
                        var v = s.SampleVec3(s.Times[i]);
                        ke = Math.Max(ke, Math.Max(Math.Abs(v.X - s.Values[i * 3]), Math.Max(Math.Abs(v.Y - s.Values[i * 3 + 1]), Math.Abs(v.Z - s.Values[i * 3 + 2]))));
                        if (i + 1 < s.Times.Length)
                        {
                            float tm = s.Times[i] + (s.Times[i + 1] - s.Times[i]) * 0.5f, f = (tm - s.Times[i]) / (s.Times[i + 1] - s.Times[i]);
                            var w = s.SampleVec3(tm);
                            for (int c3 = 0; c3 < 3; c3++)
                            {
                                double a0 = s.Values[i * 3 + c3], a1 = s.Values[(i + 1) * 3 + c3];
                                me = Math.Max(me, Math.Abs((c3 == 0 ? w.X : c3 == 1 ? w.Y : w.Z) - (a0 + (a1 - a0) * f)));
                            }
                        }
                    }
                }
            }
        lock (bad) { maxKeyErr = Math.Max(maxKeyErr, ke); maxMidErr = Math.Max(maxMidErr, me); keyChecks += kc; chans += ch; clipsN += d.Clips.Length; }
        foreach (var ent in jobs[file])
        {
            if (ent.Clips.ValueKind != JsonValueKind.Array) continue;
            foreach (var mc in ent.Clips.EnumerateArray())
            {
                if (!mc.TryGetProperty("name", out var nm) || !mc.TryGetProperty("events", out var ev) || ev.ValueKind != JsonValueKind.Array) continue;
                var clip = d.Clips.FirstOrDefault(c => c.Name == nm.GetString());
                if (clip == null) continue;
                Interlocked.Increment(ref markerClips);
                var want = ev.EnumerateArray().Select(e => (T: e[0].GetSingle(), N: e[1].GetString()!)).OrderBy(e => e.T).ToList();
                var got = clip.MarkerList;
                bool ok = got.Count == want.Count;
                for (int i = 0; ok && i < got.Count; i++) ok = got[i].Name == want[i].N && Math.Abs(got[i].Time - want[i].T) < 1e-5;
                if (!ok) { Interlocked.Increment(ref markerBad); bad.Enqueue($"{file} clip {nm.GetString()}: markers [{string.Join(",", got.Select(g => g.Name))}] vs events [{string.Join(",", want.Select(w => w.N))}]"); }
            }
        }
    }
    else if (J.TryGetProperty("animations", out var an) && an.GetArrayLength() > 0) bad.Enqueue($"{file}: clips not prebuilt (node names repeat?)");

    // A2: the synchronous parse path builds the same primitives (every 7th file: it re-reads the GLB)
    if (Math.Abs(file.GetHashCode()) % 7 == 0)
    {
        Interlocked.Increment(ref parsed);
        var again = GlbLoader.Decode(File.ReadAllBytes(Path.Combine(pack, file)), "again", opts);
        foreach (var (k, m) in d.PrimitiveMeshes)
            if (!again.PrimitiveMeshes.TryGetValue(k, out var m2) || !m.VertexData.SequenceEqual(m2.VertexData)) Interlocked.Increment(ref parseDiff);
    }
});
double wall = Stopwatch.GetElapsedTime(t0).TotalSeconds;
foreach (var b in bad.Take(12)) Gate.Info("  " + b);
Gate.Check("A1 every attribute array bit-equal to the live geometry", exact == attrs && attrs > 0 && bad.IsEmpty,
    $"{exact} / {attrs} arrays exact ({morphs} exact morph targets) across {files.Length} GLBs; {bad.Count} problems; decode + verify {wall:F1} s wall ({decodeMs / 1000:F1} s of decode on {Environment.ProcessorCount - 2} threads)");
Gate.Check("A2 decode is deterministic (path == bytes)", parseDiff == 0 && parsed > 0, $"{parsed} files decoded twice: {parseDiff} primitives differ (Parse == streamed Instantiate on the GPU: A6)");
Gate.Check("A3 clips sample to their baked keys", maxKeyErr < 2e-6 && maxMidErr < 2e-5 && clipsN > 0,
    $"{clipsN} clips, {chans} channels, {keyChecks} keys: max error at keys {maxKeyErr:E2}, between keys vs three's slerpFlat / lerp {maxMidErr:E2}");
Gate.Check("A3 markers == manifest events (repeats kept)", markerBad == 0 && markerClips > 0, $"{markerClips} clips with events compared, {markerBad} differ");

// ═════════════════════════════════ A7: glTF features the export does not use (a synthetic GLB) ═════════════════════════════════
{
    var (glb, expect) = SyntheticGlb.Build();
    var d = GlbLoader.Decode(glb, "synthetic", new GlbOptions { AttributeNames = new Dictionary<string, string> { ["_PAIR"] = "aPair" } });
    var m = d.MeshPrimitives(0)[0];
    var probs = new List<string>();
    var v = m.VertexData;
    for (int i = 0; i < 4; i++) for (int c = 0; c < 3; c++) if (v[i * m.Stride + c] != expect.Pos[i * 3 + c]) probs.Add($"position {i}.{c} {v[i * m.Stride + c]} ≠ {expect.Pos[i * 3 + c]} (strided view)");
    var uv1 = m.GetAttribute("uv1");
    if (uv1 == null || uv1.SourceComponent != AttributeComponent.UInt16 || !uv1.SourceNormalized || Math.Abs(uv1.Data[2] - 65535 / 65535f) > 0 || Math.Abs(uv1.Data[1] - 32768 / 65535f) > 1e-7) probs.Add("TEXCOORD_1 (normalised u16) → uv1");
    else if (!uv1.SourceBytes().AsSpan().SequenceEqual(expect.Uv1Bytes)) probs.Add("uv1 SourceBytes ≠ the file's u16 array");
    if (!m.HasColors || Math.Abs(v[0 * m.Stride + m.ColorOffset + 3] - 128 / 255f) > 1e-7) probs.Add("COLOR_0 normalised u8 VEC4");
    var pair = m.GetAttribute("aPair");
    if (pair == null || pair.ItemSize != 2 || pair.SourceComponent != AttributeComponent.Int16 || pair.Data[3] != -7) probs.Add("_PAIR (i16 VEC2) → aPair");
    if (m.Morphs == null || m.Morphs.Count != 1 || m.Morphs.Positions[0][3 * 2 + 1] != 0.5f || m.Morphs.Positions[0][0] != 0f || m.Morphs.Names[0] != "lift") probs.Add("sparse morph target (count 1 → vertex 2 y += 0.5), targetNames");
    var clip = d.Clips?.FirstOrDefault();
    if (clip == null || clip.MorphChannels.Count != 1) probs.Add("weights channel");
    else
    {
        Span<float> w = stackalloc float[1];
        clip.MorphChannels[0].Sampler.SampleInto(0.25f, w); if (w[0] != 0f) probs.Add($"STEP weights at 0.25 = {w[0]}");
        clip.MorphChannels[0].Sampler.SampleInto(0.75f, w); if (w[0] != 1f) probs.Add($"STEP weights at 0.75 = {w[0]}");
        var marks = clip.MarkerList;
        if (marks.Count != 3 || marks[0].Name != "step" || marks[2].Name != "step" || marks[1].Name != "hit") probs.Add($"repeated markers [{string.Join(",", marks.Select(x => x.Name))}]");
    }
    Gate.Check("A7 strides, normalised / integer types, UV sets, sparse morphs, weights clips, repeated markers", probs.Count == 0, probs.Count == 0 ? "a synthetic GLB with every glTF accessor feature the export does not use: all read as the spec says" : string.Join("; ", probs));
}

// ═════════════════════════════════ A4: swatch PNGs == raw array ═════════════════════════════════
{
    var sw = cat.Manifest("swatches").GetProperty("swatches");
    int size = sw.GetProperty("size").GetInt32(), layerBytes = size * size * 4;
    var raw = File.ReadAllBytes(cat.FullPath(sw.GetProperty("rawFile").GetString()!));
    int n = 0, ok = 0;
    foreach (var e in sw.GetProperty("entries").EnumerateArray())
    {
        n++;
        var (w, h, px) = TextureArrays.Decode(cat.FullPath(e.GetProperty("file").GetString()!));
        int l = e.GetProperty("layer").GetInt32();
        if (w == size && h == size && raw.AsSpan(l * layerBytes, layerBytes).SequenceEqual(px)) ok++;
    }
    Gate.Check("A4 swatch PNGs == raw array layers", ok == n && n == sw.GetProperty("layers").GetInt32(), $"{ok} / {n} layers texel-equal ({raw.Length >> 20} MB raw, {size}² RGBA8)");
}

load:
// ═════════════════════════════════ A5: bake + whole-pack load times ═════════════════════════════════
{
    string bakeDir = Gate.TempFile("bake");
    if (Directory.Exists(bakeDir)) Directory.Delete(bakeDir, true);
    long f0 = ProcessMemory.PhysFootprint;
    var packA = AssetPack.Open(pack, new AssetPackOptions { AttributeNames = names, BakeDir = bakeDir });
    long tc = Stopwatch.GetTimestamp();
    packA.Preload().Complete();
    double coldS = Stopwatch.GetElapsedTime(tc).TotalSeconds;
    long resident = packA.Bytes, f1 = ProcessMemory.PhysFootprint;
    Gate.Info($"cold (GLB decode + bake write, Preload on {Jobs.GraphWorkers} job workers): {packA.Loaded} models in {coldS:F2} s; {packA.BakesWritten} bakes written ({DirBytes(bakeDir) >> 20} MB); resident decoded data {resident >> 20} MB, footprint +{(f1 - f0) >> 20} MB");
    // bit-exact round trip of every bake against its GLB decode
    long same = 0, diff = 0;
    foreach (var (file, el, kind) in cat.Files(".glb"))
    {
        var full = cat.FullPath(file);
        var sha = el.TryGetProperty("sha", out var sh) ? sh.GetString() : AssetCatalog.ShaFromName(file);
        var path = Directory.GetFiles(bakeDir, sha + ".*.bdvb").FirstOrDefault();
        var fromBake = path != null ? GlbLoader.ReadBake(path, opts) : null;
        var fromGlb = StreamedAssets.Request(full).Glb;
        if (fromBake != null && fromGlb != null && SameDecode(fromGlb, fromBake)) same++; else { diff++; if (diff <= 5) Gate.Info($"  bake differs: {file}"); }
    }
    Gate.Check("A5 bakes round-trip bit-exact", diff == 0 && same == packA.Loaded, $"{same} bakes == their GLB decode (meshes, typed streams, morphs, skins, instancing, clips, markers); {diff} differ");
    var childW = Gate.Exec("dotnet", ["run", "-c", "Release", Path.Combine(Gate.Root, "tools/check_assetpack.cs"), "--", "--load-child", bakeDir, "--pack", pack, "--mode", "warm"], Gate.Root, null, 900);
    var childN = Gate.Exec("dotnet", ["run", "-c", "Release", Path.Combine(Gate.Root, "tools/check_assetpack.cs"), "--", "--load-child", bakeDir, "--pack", pack, "--mode", "nobake"], Gate.Root, null, 900);
    string? warm = Gate.Text(childW.Output, @"LOAD ([0-9.]+) s");
    string? cold2 = Gate.Text(childN.Output, @"LOAD ([0-9.]+) s");
    foreach (var o in new[] { childW.Output, childN.Output }) foreach (var l in o.Split('\n')) if (l.StartsWith("LOAD")) Gate.Info("  " + l.Trim());
    double warmS = warm != null ? double.Parse(warm, System.Globalization.CultureInfo.InvariantCulture) : double.NaN;
    // WYRDMARK in Chrome: /?quick=1&biome=hearth boots to __ready in 7.1–7.3 s (scripts/eval.mjs, 2026-11-26), building only the
    // start zone's assets; here: every model of the pack
    Gate.Check("A5 whole pack loads faster than Chrome's first load", warmS < 7.1 && coldS < 7.1,
        $"new process, warm bakes: {warm ?? "?"} s; GLBs without bakes: {cold2 ?? "?"} s; first run (GLB + bake writes) {coldS:F2} s — for all {packA.Loaded} models (Chrome: 7.1–7.3 s to ready for the start zone)");
}

// ═════════════════════════════════ A6: the GPU half (sketch) ═════════════════════════════════
if (!cpuOnly)
{
    var o = Gate.RunSketch("sketches/assetpack_gate.cs", "--checks", "--exit-after", "40", "--size", "640x400", "--nostats", "--pack", pack);
    foreach (var l in o.Split('\n')) if (l.TrimStart().StartsWith("ok ") || l.TrimStart().StartsWith("FAIL") || l.StartsWith("[upload-mem]") || l.StartsWith("[assets]")) Gate.Info("  " + l.Trim());
    foreach (var t in new[] { "T1", "T2", "T3", "T4", "M1", "P1" })
        Gate.Check($"A6 {t} ({Gate.Backend})", System.Text.RegularExpressions.Regex.IsMatch(o, @"^\s*ok\s+" + t + " ", System.Text.RegularExpressions.RegexOptions.Multiline), Gate.Text(o, @"(?m)^\s*(?:ok|FAIL)\s+" + t + @" ([^\n]*)") ?? "no result line (the sketch did not run to the end: see its output)");
    if (ArgOf("--shots") is { } shots)
    {
        Directory.CreateDirectory(shots);
        foreach (var what in new[] { "creatures", "pieces", "hero" })
        {
            string png = Path.Combine(shots, $"lineup_{what}_{Gate.Backend}.png");
            Gate.RunSketch("sketches/assetpack_gate.cs", "--lineup", what, "--shot", png, "--frames", "40", "--size", "1600x900", "--nostats", "--pack", pack);
            Gate.Info($"  shot {png} {(File.Exists(png) ? "written" : "MISSING")}");
        }
    }
}

return Gate.Report("ASSETPACK PASS", "ASSETPACK FAIL");

// A child process: the whole pack through AssetPack.Preload (job workers), from warm bakes or from the GLBs alone (no bake
// dir); every model stays resident (the footprint is what holding the whole pack costs)
int LoadChild(string bakeDir)
{
    string root = ArgOf("--pack")!; bool warmMode = ArgOf("--mode") != "nobake";
    var n = new Dictionary<string, string> { ["_AMAT"] = "aMat", ["_ATINT"] = "aTint", ["_SKININDEX"] = "skinIndex", ["_SKINWEIGHT"] = "skinWeight" };
    long f0 = ProcessMemory.PhysFootprint;
    var p = AssetPack.Open(root, new AssetPackOptions { AttributeNames = n, BakeDir = warmMode ? bakeDir : "" });
    long t = Stopwatch.GetTimestamp();
    p.Preload().Complete();
    double s1 = Stopwatch.GetElapsedTime(t).TotalSeconds;
    Console.WriteLine($"LOAD {s1:F2} s {(warmMode ? "warm bakes" : "GLBs, no bake")}: {p.Loaded} models, {p.BakeHits} bake hits, resident {p.Bytes >> 20} MB, footprint +{(ProcessMemory.PhysFootprint - f0) >> 20} MB, peak {ProcessMemory.PhysFootprintPeak >> 20} MB, decode CPU {p.DecodeMsTotal / 1000:F1} s");
    return 0;
}

static long DirBytes(string d) => Directory.Exists(d) ? Directory.GetFiles(d).Sum(f => new FileInfo(f).Length) : 0;

static bool SameDecode(GlbDecoded a, GlbDecoded b)
{
    if (a.PrimitiveMeshes.Count != b.PrimitiveMeshes.Count) return false;
    foreach (var (k, m) in a.PrimitiveMeshes)
    {
        if (!b.PrimitiveMeshes.TryGetValue(k, out var n)) return false;
        if (!m.VertexData.SequenceEqual(n.VertexData) || !m.Indices16.SequenceEqual(n.Indices16) || !m.Indices32.SequenceEqual(n.Indices32)) return false;
        if (m.IsSkinned != n.IsSkinned || m.HasColors != n.HasColors || m.CustomAttributes.Count != n.CustomAttributes.Count) return false;
        foreach (var at in m.CustomAttributes)
            if (n.GetAttribute(at.Name) is not { } bt || !at.Data.AsSpan().SequenceEqual(bt.Data) || at.SourceComponent != bt.SourceComponent || at.ItemSize != bt.ItemSize) return false;
        if ((m.Morphs == null) != (n.Morphs == null)) return false;
        if (m.Morphs != null)
            for (int t = 0; t < m.Morphs.Count; t++)
                if (!m.Morphs.Positions[t].AsSpan().SequenceEqual(n.Morphs!.Positions[t]) || !(m.Morphs.Absolute[t] ?? Array.Empty<float>()).AsSpan().SequenceEqual(n.Morphs.Absolute[t] ?? Array.Empty<float>())) return false;
    }
    var ca = a.Clips ?? Array.Empty<AnimationClip>(); var cb = b.Clips ?? Array.Empty<AnimationClip>();
    if (ca.Length != cb.Length) return false;
    for (int i = 0; i < ca.Length; i++)
    {
        if (ca[i].Name != cb[i].Name || ca[i].Duration != cb[i].Duration || ca[i].Channels.Count != cb[i].Channels.Count) return false;
        if (!ca[i].MarkerList.SequenceEqual(cb[i].MarkerList)) return false;
        for (int c = 0; c < ca[i].Channels.Count; c++)
        {
            var x = ca[i].Channels[c]; var y = cb[i].Channels[c];
            if (x.JointName != y.JointName || x.Path != y.Path || !x.Sampler.Times.AsSpan().SequenceEqual(y.Sampler.Times) || !x.Sampler.Values.AsSpan().SequenceEqual(y.Sampler.Values)) return false;
        }
    }
    return true;
}

// ───────────────────────────────────────────── helpers
static void Add(ref double target, double v) { double o, n; do { o = target; n = o + v; } while (Interlocked.CompareExchange(ref target, n, o) != o); }
static string Hex(byte[] h) => Convert.ToHexString(h).ToLowerInvariant();
static int[] Indices(Mesh m) => m.Indices32.Length > 0 ? m.Indices32.ToArray().Select(x => (int)x).ToArray() : m.Indices16.ToArray().Select(x => (int)x).ToArray();
static float[]? Stream(Mesh? m, string key, int item)
{
    if (m == null) return null;
    int off = key switch { "position" => 0, "normal" => 3, "uv" => 6, "color" => m.HasColors ? m.ColorOffset : -1, "skinIndex" => m.IsSkinned ? 8 : -2, "skinWeight" => m.IsSkinned ? 12 : -2, _ => -2 };
    if (off == -1) return null;
    if (off == -2) return m.GetAttribute(key) is { } a ? a.Data : null;
    var v = m.VertexData; int n = m.VertexCount, st = m.Stride;
    var r = new float[n * item];
    for (int i = 0; i < n; i++) for (int c = 0; c < item; c++) r[i * item + c] = v[i * st + off + c];
    return r;
}
static float[]? Expand(float[]? data, int item, int[] idx)
{
    if (data == null) return null;
    var r = new float[idx.Length * item];
    for (int i = 0; i < idx.Length; i++) Array.Copy(data, idx[i] * item, r, i * item, item);
    return r;
}
static byte[]? Concat(IEnumerable<float[]?> parts)
{
    var l = parts.ToList();
    if (l.Count == 0 || l.Any(p => p == null)) return null;
    var all = l.SelectMany(p => p!).ToArray();
    return System.Runtime.InteropServices.MemoryMarshal.AsBytes<float>(all).ToArray();
}
static float[] Floats(byte[] b) => System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(b).ToArray();
static byte[]? TypedOrNull(float[]? f, string type) => f == null ? null : Typed(f, type);
static byte[] Typed(float[] f, string type) => type switch
{
    "Float32Array" => GlbLoader.ToComponentBytes(f, AttributeComponent.Float32, false),
    "Uint8Array" => GlbLoader.ToComponentBytes(f, AttributeComponent.UInt8, false),
    "Int8Array" => GlbLoader.ToComponentBytes(f, AttributeComponent.Int8, false),
    "Uint16Array" => GlbLoader.ToComponentBytes(f, AttributeComponent.UInt16, false),
    "Int16Array" => GlbLoader.ToComponentBytes(f, AttributeComponent.Int16, false),
    "Uint32Array" => GlbLoader.ToComponentBytes(f, AttributeComponent.UInt32, false),
    _ => throw new NotSupportedException(type),
};
static double QErr(System.Numerics.Quaternion q, float[] v, int o)
{
    double d = q.X * v[o] + q.Y * v[o + 1] + q.Z * v[o + 2] + q.W * v[o + 3];
    double s = d < 0 ? -1 : 1;
    return Math.Max(Math.Max(Math.Abs(q.X - s * v[o]), Math.Abs(q.Y - s * v[o + 1])), Math.Max(Math.Abs(q.Z - s * v[o + 2]), Math.Abs(q.W - s * v[o + 3])));
}
// three.js Quaternion.slerpFlat (what AnimationMixer's QuaternionLinearInterpolant runs), in doubles
static float[] SlerpFlat(float[] v, int a, int b, double t)
{
    double x0 = v[a], y0 = v[a + 1], z0 = v[a + 2], w0 = v[a + 3], x1 = v[b], y1 = v[b + 1], z1 = v[b + 2], w1 = v[b + 3];
    if (w0 != w1 || x0 != x1 || y0 != y1 || z0 != z1)
    {
        double s = 1 - t, cos = x0 * x1 + y0 * y1 + z0 * z1 + w0 * w1, dir = cos >= 0 ? 1 : -1, sqrSin = 1 - cos * cos;
        if (sqrSin > double.Epsilon) { double sin = Math.Sqrt(sqrSin), len = Math.Atan2(sin, cos * dir); s = Math.Sin(s * len) / sin; t = Math.Sin(t * len) / sin; }
        double tDir = t * dir;
        x0 = x0 * s + x1 * tDir; y0 = y0 * s + y1 * tDir; z0 = z0 * s + z1 * tDir; w0 = w0 * s + w1 * tDir;
        if (s == 1 - t) { double f = 1 / Math.Sqrt(x0 * x0 + y0 * y0 + z0 * z0 + w0 * w0); x0 *= f; y0 *= f; z0 *= f; w0 *= f; }
    }
    return new[] { (float)x0, (float)y0, (float)z0, (float)w0 };
}

// A small GLB using the glTF features WYRDMARK's export does not: an interleaved (byteStride) POSITION + _PAIR view, a
// normalised u16 TEXCOORD_1, a normalised u8 VEC4 COLOR_0, a sparse morph target with no base view, mesh.weights +
// extras.targetNames, a STEP "weights" animation and repeated markers.
static class SyntheticGlb
{
    public sealed record Expect(float[] Pos, byte[] Uv1Bytes);
    public static (byte[] Glb, Expect Expect) Build()
    {
        var bin = new List<byte>();
        void Pad() { while (bin.Count % 4 != 0) bin.Add(0); }
        int Add(byte[] b) { Pad(); int o = bin.Count; bin.AddRange(b); return o; }
        float[] pos = { 0, 0, 0, 1, 0, 0, 1, 1, 0, 0, 1, 0 };
        short[] pair = { 1, -1, 2, -7, 3, 5, 4, 9 };
        // interleaved: pos (12 B) + pair (4 B) = stride 16
        var inter = new byte[4 * 16];
        for (int i = 0; i < 4; i++) { Buffer.BlockCopy(pos, i * 12, inter, i * 16, 12); Buffer.BlockCopy(pair, i * 4, inter, i * 16 + 12, 4); }
        int oInter = Add(inter);
        ushort[] uv1 = { 0, 32768, 65535, 0, 65535, 65535, 0, 65535 };
        var uv1b = new byte[16]; Buffer.BlockCopy(uv1, 0, uv1b, 0, 16);
        int oUv1 = Add(uv1b);
        byte[] col = { 255, 0, 0, 128, 0, 255, 0, 255, 0, 0, 255, 255, 255, 255, 255, 255 };
        int oCol = Add(col);
        ushort[] idx = { 0, 1, 2, 0, 2, 3 };
        var idxb = new byte[12]; Buffer.BlockCopy(idx, 0, idxb, 0, 12);
        int oIdx = Add(idxb);
        int oSpIdx = Add(new byte[] { 2, 0, 0, 0 });                                   // u16 index 2 (+ pad)
        int oSpVal = Add(BitConverter.GetBytes(0f).Concat(BitConverter.GetBytes(0.5f)).Concat(BitConverter.GetBytes(0f)).ToArray());
        float[] times = { 0f, 0.5f, 1f }; float[] wv = { 0f, 1f, 1f };
        var tb = new byte[12]; Buffer.BlockCopy(times, 0, tb, 0, 12); int oT = Add(tb);
        var wb = new byte[12]; Buffer.BlockCopy(wv, 0, wb, 0, 12); int oW = Add(wb);
        Pad();
        string json = """
        {"asset":{"version":"2.0"},"scene":0,"scenes":[{"nodes":[0]}],"nodes":[{"name":"quad","mesh":0}],
         "buffers":[{"byteLength":@bin_Count@}],
         "bufferViews":[{"buffer":0,"byteOffset":@oInter@,"byteLength":64,"byteStride":16},{"buffer":0,"byteOffset":@oUv1@,"byteLength":16},
                        {"buffer":0,"byteOffset":@oCol@,"byteLength":16},{"buffer":0,"byteOffset":@oIdx@,"byteLength":12},
                        {"buffer":0,"byteOffset":@oSpIdx@,"byteLength":2},{"buffer":0,"byteOffset":@oSpVal@,"byteLength":12},
                        {"buffer":0,"byteOffset":@oT@,"byteLength":12},{"buffer":0,"byteOffset":@oW@,"byteLength":12}],
         "accessors":[{"bufferView":0,"byteOffset":0,"componentType":5126,"count":4,"type":"VEC3","min":[0,0,0],"max":[1,1,0]},
                      {"bufferView":0,"byteOffset":12,"componentType":5122,"count":4,"type":"VEC2"},
                      {"bufferView":1,"componentType":5123,"normalized":true,"count":4,"type":"VEC2"},
                      {"bufferView":2,"componentType":5121,"normalized":true,"count":4,"type":"VEC4"},
                      {"bufferView":3,"componentType":5123,"count":6,"type":"SCALAR"},
                      {"componentType":5126,"count":4,"type":"VEC3","sparse":{"count":1,"indices":{"bufferView":4,"componentType":5123},"values":{"bufferView":5}}},
                      {"bufferView":6,"componentType":5126,"count":3,"type":"SCALAR","min":[0],"max":[1]},
                      {"bufferView":7,"componentType":5126,"count":3,"type":"SCALAR"}],
         "meshes":[{"primitives":[{"attributes":{"POSITION":0,"_PAIR":1,"TEXCOORD_1":2,"COLOR_0":3},"indices":4,"targets":[{"POSITION":5}]}],
                    "weights":[0],"extras":{"targetNames":["lift"]}}],
         "animations":[{"name":"lift","samplers":[{"input":6,"output":7,"interpolation":"STEP"}],"channels":[{"sampler":0,"target":{"node":0,"path":"weights"}}],
                        "extras":{"markers":[{"name":"step","time":0.1},{"name":"hit","time":0.5},{"name":"step","time":0.9}]}}]}
        """;
        json = json.Replace("@bin_Count@", (bin.Count).ToString());
        json = json.Replace("@oCol@", (oCol).ToString());
        json = json.Replace("@oIdx@", (oIdx).ToString());
        json = json.Replace("@oInter@", (oInter).ToString());
        json = json.Replace("@oSpIdx@", (oSpIdx).ToString());
        json = json.Replace("@oSpVal@", (oSpVal).ToString());
        json = json.Replace("@oT@", (oT).ToString());
        json = json.Replace("@oUv1@", (oUv1).ToString());
        json = json.Replace("@oW@", (oW).ToString());
        var jb = System.Text.Encoding.UTF8.GetBytes(json);
        int jl = (jb.Length + 3) & ~3;
        var outp = new List<byte>();
        void U32(int x) => outp.AddRange(BitConverter.GetBytes((uint)x));
        U32(0x46546C67); U32(2); U32(12 + 8 + jl + 8 + bin.Count);
        U32(jl); U32(0x4E4F534A); outp.AddRange(jb); for (int i = jb.Length; i < jl; i++) outp.Add(0x20);
        U32(bin.Count); U32(0x004E4942); outp.AddRange(bin);
        return (outp.ToArray(), new Expect(pos, uv1b));
    }
}
