#:project GateKit/GateKit.csproj
// [wyrdmark-terrain] The engine GPU terrain (docs/native/terrain.md): CDLOD selection, seamless morphing, edits patched in
// place on the GPU, exact thread-safe queries, physics chunks, edit persistence, draws per pass, zero garbage while streaming.
// Scenes: sketches/terrain_world.cs (a 10 km procedural island — the ENGINE TEST RIG, not WYRDMARK's look).
//
//   dotnet run tools/check_terrain.cs            (GL; BDV_GATE_BACKEND=webgpu or -- --webgpu for WebGPU)
using GateKit;

string be = Gate.Backend;
Gate.TimeoutSeconds = 1500;   // a loaded machine (many agents) builds + boots a sketch slowly
const string Sk = "sketches/terrain_world.cs";
string Shot(string name, params string[] extra)
{
    string png = Gate.TempFile($"terrain_{name}.png");
    var a = new List<string> { "--shot", png, "--size", "960x540", "--dpr", "1", "--frames", "6", "--nostats", "--fixed-dt", "0.016667" };
    a.AddRange(extra);
    var o = Gate.RunSketchOn(be, Sk, a.ToArray());
    File.WriteAllText(Gate.TempFile($"terrain_{name}.log"), o);
    return png;
}

// 1. CPU side: coverage, in-place edits == regenerated, queries, chunks, persistence (+ the in-place edit picture)
var pInPlace = Shot("edits_inplace", "--spot", "dig", "--edits", "1", "--selftest");
var log = File.ReadAllText(Gate.TempFile("terrain_edits_inplace.log"));
int nSelf = 0;
foreach (var line in log.Split('\n'))
{
    if (!line.StartsWith("[selftest]")) continue;
    nSelf++;
    bool ok = line.StartsWith("[selftest] PASS");
    string body = line["[selftest] PASS ".Length..];
    int c = body.IndexOf(": ");
    Gate.Check(c > 0 ? body[..c] : body, ok, c > 0 ? body[(c + 2)..] : "");
}
Gate.Check("selftest ran (9 checks)", nSelf == 9, $"{nSelf} lines");

// 2. edits patched in place render exactly what tiles generated with the edits render
var pBaked = Shot("edits_baked", "--spot", "dig", "--edits", "2");
var a1 = GateImage.Load(pInPlace); var a2 = GateImage.Load(pBaked);
int diff = GateImage.CountDiffering(a1, a2, 2);
Gate.Check("edits in place == edits baked by generation (picture)", diff <= a1.Width * a1.Height / 2000, $"{diff} px differ (> 2/255)");

// 3. seams: the sky is pure magenta; any magenta below the terrain's horizon is a crack between LOD levels
foreach (var (name, cam) in new[] { ("down", "300,140,-250,520,-90,-60"), ("grazing", "800,3,600,1500,0,1300"), ("mountain", "2400,40,700,3000,-30,1200") })
{
    var p = Shot("seams_" + name, "--magenta", "--cam", cam, "--spot", "meadow");
    var im = GateImage.Load(p);
    // count magenta only in the lower 55 % (the terrain; the sky above the horizon is magenta by design)
    int n = 0; for (int y = (int)(im.Height * 0.45); y < im.Height; y++) for (int x = 0; x < im.Width; x++) { var (r, g, b) = im[x, y]; if (r > 240 && g < 16 && b > 240) n++; }
    Gate.Check($"no cracks between LOD levels ({name} view)", n == 0, $"{n} magenta px in the terrain area");
}

// 4. draws per pass and zero garbage while flying at 15 m/s (tiles stream, morph, upload)
var benchT = Gate.RunSketchOn(be, Sk, "--bench", "240", "--bench-warm-frames", "60", "--fixed-dt", "0.016667", "--fly", "15", "--spot", "meadow", "--size", "960x540", "--dpr", "1", "--nostats");
var benchN = Gate.RunSketchOn(be, Sk, "--bench", "60", "--bench-warm-frames", "20", "--fixed-dt", "0.016667", "--spot", "meadow", "--noterrain", "--size", "960x540", "--dpr", "1", "--nostats");
int dT = Gate.Int(benchT, "\"drawCalls\":\\{\"median\":([0-9]+)"), dN = Gate.Int(benchN, "\"drawCalls\":\\{\"median\":([0-9]+)");
int cascades = 3;
// [wyrdmark-terrain] the casters are ONE bounded shadow-only component by default (InstancedMeshComponent.CullBounds): every
// sun cascade sees it; with --shadowclusters 256 they are split by 256 m cell and each cascade draws only the cells its box
// (extruded toward the sun) touches — at least the one under the camera, fewer than all of them
Gate.Check($"terrain = 1 camera draw + 1 per sun cascade ({be})", dT - dN == 1 + cascades, $"{dT} draws with terrain, {dN} without → {dT - dN} (expected {1 + cascades})");
var benchC = Gate.RunSketchOn(be, Sk, "--bench", "60", "--bench-warm-frames", "20", "--fixed-dt", "0.016667", "--spot", "meadow", "--shadowclusters", "256", "--size", "960x540", "--dpr", "1", "--nostats");
var benchS = Gate.RunSketchOn(be, Sk, "--bench", "60", "--bench-warm-frames", "20", "--fixed-dt", "0.016667", "--spot", "meadow", "--size", "960x540", "--dpr", "1", "--nostats");
int dC = Gate.Int(benchC, "\"drawCalls\":\\{\"median\":([0-9]+)"), dS = Gate.Int(benchS, "\"drawCalls\":\\{\"median\":([0-9]+)");
int clusters = (int)Gate.Float(benchC, "\"terrainClusters\":\\{\"median\":([0-9.]+)");
int clusterDraws = dC - dS + cascades;   // the 256 m run's terrain shadow draws (the default run draws 1 per cascade)
Gate.Check($"256 m caster clusters: each cascade draws only the cells it sees ({be})", clusterDraws >= cascades && clusterDraws < cascades * clusters,
    $"{clusterDraws} shadow draws for {clusters} clusters × {cascades} cascades ({cascades * clusters} unculled; standing, meadow)");
float kb = Gate.Float(benchT, "\"allocKBPerFrame\":([0-9.]+)");
float tms = Gate.Float(benchT, "\"terrainMs\":\\{\"median\":([0-9.]+)");
float tp95 = Gate.Float(benchT, "\"terrainMs\":\\{\"median\":[0-9.]+,\"p95\":([0-9.]+)");
float up = Gate.Float(benchT, "\"terrainUploads\":\\{\"median\":[0-9.]+,\"p95\":[0-9.]+,\"mean\":([0-9.]+)");
Gate.Info($"fly 15 m/s: terrain main-thread {tms:F3} ms median / {tp95:F3} p95, uploads {up:F2} tiles/frame, {kb:F1} KB garbage/frame");
Gate.Check($"flying 15 m/s allocates (almost) nothing per frame ({be})", kb < 4, $"{kb:F1} KB/frame (whole sketch)");
Gate.Check("terrain main-thread work while streaming < 1 ms median", tms < 1.0, $"{tms:F3} ms median, {tp95:F3} ms p95");

// 6. [wyrdmark-terrain] culled casters cast exactly what unculled ones cast. (a) the one bounded caster vs 256 m clusters, high
// and low sun (long shadows from far casters, where a wrongly culled cell would show), meadow and mountain views; (b) WebGPU:
// RenderAB renders one frame culled and again with every caster component unculled in every shadow view (BDV_AB=terrainclusters)
foreach (var (name, extra) in new[] {
    ("meadow", new[] { "--spot", "meadow" }),
    ("meadow, low sun", new[] { "--spot", "meadow", "--sun", "-0.945,0.2178,0.244" }),
    ("mountain, low sun", new[] { "--cam", "2400,40,700,3000,-30,1200", "--spot", "meadow", "--sun", "0.9,0.16,-0.4" }) })
{
    string tag = name.Replace(", ", "_").Replace(' ', '_');
    var i1 = GateImage.Load(Shot("onecaster_" + tag, extra));
    var ic = GateImage.Load(Shot("clusters_" + tag, [.. extra, "--shadowclusters", "256"]));
    int d = GateImage.CountDiffering(ic, i1, 2);
    Gate.Check($"256 m caster clusters == the one bounded caster ({name}, {be})", d <= ic.Width * ic.Height / 5000, $"{d} px differ (> 2/255)");
}
if (Gate.IsWebGpu)
{
    string abDir = Gate.TempFile("terrain_ab"); Directory.CreateDirectory(abDir);
    Environment.SetEnvironmentVariable("BDV_AB", "terrainclusters"); Environment.SetEnvironmentVariable("BDV_AB_AT", "20"); Environment.SetEnvironmentVariable("BDV_CENSUS_OUT", abDir);
    foreach (var (name, extra) in new[] { ("low sun, one caster", new[] { "--sun", "-0.945,0.2178,0.244" }), ("low sun, 256 m clusters", new[] { "--sun", "-0.945,0.2178,0.244", "--shadowclusters", "256" }) })
    {
        var o = Gate.RunSketchOn(be, Sk, [.. new[] { "--bench", "30", "--bench-warm-frames", "20", "--fixed-dt", "0.016667", "--spot", "meadow", "--size", "960x540", "--dpr", "1", "--nostats" }, .. extra]);
        var m = System.Text.RegularExpressions.Regex.Match(o, @"\[ab\] terrainclusters frame \d+: A vs A again (\d+) px differ \(max (\d+)\), A vs B (\d+) px differ");
        Gate.Check($"culled casters == every caster in every shadow view, same frame ({name}, {be})", m.Success && int.Parse(m.Groups[3].Value) <= int.Parse(m.Groups[1].Value),
            m.Success ? $"A vs B {m.Groups[3].Value} px differ (A vs A again {m.Groups[1].Value}: the noise floor)" : "no [ab] line");
    }
    Environment.SetEnvironmentVariable("BDV_AB", null); Environment.SetEnvironmentVariable("BDV_AB_AT", null); Environment.SetEnvironmentVariable("BDV_CENSUS_OUT", null);
}

// 5. [wyrdmark-terrain] the cell split option, both splits (sketches/terrain_split.cs): on a non-planar field, at 4 000 random
// points, the drawn surface (the grid mesh's real triangles over the resident tiles), the CPU query, downward Jolt rays and
// CharacterVirtual ground contacts agree — exact chunks to 1e-4 m, compressed chunks within their 8-bit quantisation — and
// the other split is centimetres away (the field really tests the split)
foreach (var sp in new[] { "diag", "anti" })
{
    var o = Gate.RunSketchOn(be, "sketches/terrain_split.cs", "--split", sp, "--shot", Gate.TempFile($"terrain_split_{sp}.png"), "--size", "640x360", "--dpr", "1", "--frames", "3", "--nostats");
    int n = 0;
    foreach (var line in o.Split('\n'))
    {
        if (!line.StartsWith("[split] PASS") && !line.StartsWith("[split] FAIL")) { if (line.StartsWith("[split] info")) Gate.Info(line[8..]); continue; }
        n++;
        string body = line[13..]; int c = body.IndexOf(": ");
        Gate.Check("split " + (c > 0 ? body[..c] : body), line.StartsWith("[split] PASS"), c > 0 ? body[(c + 2)..] : "");
    }
    Gate.Check($"split test ran ({sp}: 8 checks)", n == 8, $"{n} lines");
}

return Gate.Report($"check_terrain: all checks passed ({be})", $"check_terrain: FAILED ({be})");
