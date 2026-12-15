#:project GateKit/GateKit.csproj
// [wyrdmark-perf-render] The P3 render cuts on the WYRDMARK world board (docs/native/perfrender.md): every cut that claims the
// same picture is proven in-frame (RenderAB: the same frame rendered with the cut and without it); the variant machinery and
// the dim-sun freeze are checked by their log lines. WebGPU (the board's backend); needs the Wyrdmark Debug build.
//
//   dotnet run tools/check_perfrender.cs                      (~2 min: 2 runs per spot, the freeze pair, the hut + dungeon routes)
//   dotnet run tools/check_perfrender.cs -- --spots coast_1500 --only foglate,regrab
using System.Globalization;
using GateKit;

var argv = Environment.GetCommandLineArgs().Skip(1).ToArray();
string? Opt(string n) { int i = Array.IndexOf(argv, n); return i >= 0 && i + 1 < argv.Length ? argv[i + 1] : null; }
var spots = (Opt("--spots") ?? "hearth_noon,coast_1500").Split(',', StringSplitOptions.RemoveEmptyEntries);
var only = Opt("--only")?.Split(',');
string exe = Path.Combine(Gate.Root, "src/Examples/Wyrdmark/bin/Debug/net10.0/Wyrdmark");
if (!File.Exists(exe)) { Console.Error.WriteLine("  build src/Examples/Wyrdmark first (" + exe + ")"); return 1; }
string dir = Gate.TempFile("perfrender");
Directory.CreateDirectory(dir);

// In-frame proofs (RenderAB, BDV_AB): at one measured frame the engine renders the frame A, A again (the noise floor), then B with
// one cut switched back off — the same state, so any pixel that differs is the cut's. The temporal effects (froxel fog history,
// auto-exposure, shafts, bloom) and the grass's wind clock advance per render, so they are off for these proofs; the froxel
// fog's own cut (foglate) is proven with them on, against the A-vs-A floor.
var exact = new (string Name, string What)[]
{
    ("groundfull", "every tile on the full ground shader (no specialised variant)"),
    ("oceanfull", "the full water shader (no specialised variant)"),
    ("recvcull", "every caster in sun cascade 0 (no receiver extrusion)"),
    ("aokernel", "SAO in the shared GTAO/SAO kernel"),
    ("doftiles", "DOF near tiles + near layer without a near blur"),
    ("regrab", "post depth re-grab although nothing wrote depth"),
    ("belt", "buffer uploads staged by queue.writeBuffer (no upload belt)"),
};
foreach (var spot in spots)
{
    var feats = exact.Where(e => only == null || only.Contains(e.Name)).Select(e => e.Name).ToList();
    if (only == null || only.Contains("csm")) feats.Add("csm");
    if (feats.Count == 0) continue;
    var r = Run(spot, "ab", ["--look-off", "fog,ae,shafts,bloom,grass"], ("BDV_AB", string.Join(",", feats)));
    Gate.Info($"── {spot}: in-frame proofs (A, A again, B per cut; 1600×900) ──");
    Gate.Check($"{spot}: ground variant drawn", r.Contains("[ground] variant ", StringComparison.Ordinal), Line(r, "[ground] variant"));
    if (spot.StartsWith("coast", StringComparison.Ordinal)) Gate.Check($"{spot}: water variant drawn", r.Contains("[ocean] variant ", StringComparison.Ordinal), Line(r, "[ocean] variant"));
    var belt = System.Text.RegularExpressions.Regex.Match(r, "\"uploadBelt\":\\{\"jobs\":(\\d+),\"fallbacks\":(\\d+),\"chunks\":(\\d+),\"MB\":([\\d.]+)");
    Gate.Check($"{spot}: upload belt carries the uploads (no queue.writeBuffer per submit)", belt.Success && int.Parse(belt.Groups[1].Value) > 0 && double.Parse(belt.Groups[4].Value, CultureInfo.InvariantCulture) <= 32,
               belt.Success ? $"jobs {belt.Groups[1].Value}, staging fallbacks {belt.Groups[2].Value}, {belt.Groups[3].Value} chunks, {belt.Groups[4].Value} MB" : "(no uploadBelt in the bench line)");
    foreach (var f in feats)
    {
        var (noise, n2, n8) = Ab(r, f);
        if (noise < 0) { Gate.Check($"{spot}: {f} proof ran", false, "no [ab] line"); continue; }
        if (f == "csm")
            Gate.Check($"{spot}: csm three r186 5-tap PCF vs engine 8 taps + blend: shadow edges only", n8 < 0.2, $"> 2/255: {n2:F3}%, > 8/255: {n8:F4}%");
        else
            Gate.Check($"{spot}: {f,-10} the same picture ({exact.First(e => e.Name == f).What})", noise <= 64 && n2 <= 0.005,
                       $"A vs A again {noise} px; A vs B > 2/255: {n2:F4}% of pixels, > 8/255: {n8:F4}%");
    }
    if (only == null || only.Contains("sundark"))
    {
        // [round 2] the sun march skipped with no sun: the fog's sun scaled to 0 (BDV_VOLFOG_SUN_SCALE, gates only) makes the spot
        // sunless; B marches anyway. The froxel fog is temporal: against the A-A floor, as foglate
        var sd = Run(spot, "absun", ["--look-off", "ae,shafts,bloom,grass"], ("BDV_AB", "sundark"), ("BDV_VOLFOG_SUN_SCALE", "0"));
        var m2 = System.Text.RegularExpressions.Regex.Match(sd, @"\[ab\] sundark frame \d+: A vs A again (\d+) px differ \(max (\d+)\), A vs B (\d+) px differ");
        int saa = m2.Success ? int.Parse(m2.Groups[1].Value) : -1, sab = m2.Success ? int.Parse(m2.Groups[3].Value) : -1;
        Gate.Check($"{spot}: sundark    the same picture (sun march skipped with no sun; temporal fog: vs the A-A floor)", m2.Success && sab <= Math.Max(2 * saa, 64) + 2000,
                   m2.Success ? $"A vs A again {saa} px, A vs B {sab} px" : "(no [ab] line)");
    }
    if (only == null || only.Contains("foglate"))
    {
        var fr = Run(spot, "abfog", ["--look-off", "ae,shafts,bloom,grass"], ("BDV_AB", "foglate"));
        var m = System.Text.RegularExpressions.Regex.Match(fr, @"\[ab\] foglate frame \d+: A vs A again (\d+) px differ \(max (\d+)\), A vs B (\d+) px differ");
        int aa = m.Success ? int.Parse(m.Groups[1].Value) : -1, ab = m.Success ? int.Parse(m.Groups[3].Value) : -1;
        Gate.Check($"{spot}: foglate    the same picture (froxel fog after the shadow passes; temporal fog: vs the A-A floor)", m.Success && ab <= Math.Max(2 * aa, 64) + 2000,
                   m.Success ? $"A vs A again {aa} px, A vs B {ab} px" : "(no [ab] line)");
    }
    Gate.Blank();
}

string Run(string spot, string tag, string[] extra, params (string k, string? v)[] env)
{
    var e = new Dictionary<string, string?> { ["BDV_HIDDEN"] = "1", ["WYRDMARK_GROUND_VARIANTS"] = "log", ["BDV_OCEAN_VARIANTS"] = "log",
                                              ["BDV_AB_AT"] = "70", ["BDV_CENSUS_OUT"] = Path.Combine(dir, spot + "_" + tag) };
    foreach (var (k, v) in env) e[k] = v;
    // (--no-locations: since perf-bench the board builds the game's locations, whose props animate per render — drift between the
    //  renders A, A again and B that is not the cut's; the cuts are proven on the bare world)
    var a = new List<string> { "--view", "board", "--spot", spot, "--bench", "90", "--bench-warm", "2500", "--size", "1600x900", "--nostats", "--fx", "time=5", "--no-locations" };
    a.AddRange(extra);
    var run = Gate.Exec(exe, a, Gate.Root, e, 900);
    return run.Output;
}
static (int noise, double over2, double over8) Ab(string log, string f)
{
    var m = System.Text.RegularExpressions.Regex.Match(log, @"\[ab\] " + f + @" frame \d+: A vs A again (\d+) px differ \(max \d+\), A vs B \d+ px differ = [\d.]+ % \(max \d+/255; > 2/255: (\d+), > 8: (\d+)");
    if (!m.Success) return (-1, 0, 0);
    double px = 1600.0 * 900.0;
    return (int.Parse(m.Groups[1].Value), 100.0 * int.Parse(m.Groups[2].Value) / px, 100.0 * int.Parse(m.Groups[3].Value) / px);
}

if (only == null || only.Contains("freeze"))
{
    // a dim sun: the cascades keep their maps — no depth pass — and the programs keep their shadow variant (TS autoUpdate)
    // (WYRDMARK's dim light — interiors, dungeons: intensity ≤ 0.02 — forced on the board by the threshold override)
    var night = Gate.Exec(exe, new[] { "--view", "board", "--spot", "hearth_noon", "--bench", "60", "--bench-warm", "1000", "--size", "800x450", "--nostats" },
                          Gate.Root, new Dictionary<string, string?> { ["BDV_HIDDEN"] = "1", ["BDV_SHADOW_REFRESH_MIN"] = "1e9" }, 600);
    Gate.Check("freeze: a dim sun keeps the cascades' maps (no depth pass)", night.Output.Contains("[shadows] sun at or below RefreshMinSun", StringComparison.Ordinal), Line(night.Output, "[shadows] sun at"));
    var day = Gate.Exec(exe, new[] { "--view", "board", "--spot", "hearth_noon", "--bench", "60", "--bench-warm", "1000", "--size", "800x450", "--nostats" },
                        Gate.Root, new Dictionary<string, string?> { ["BDV_HIDDEN"] = "1" }, 600);
    Gate.Check("freeze: a bright sun refreshes them", !day.Output.Contains("[shadows] sun at or below RefreshMinSun", StringComparison.Ordinal), "noon: no freeze line");
}

// [wyrdmark-perf-render round 2] game routes (Dev/gamebench.json): the fire's shadow cube on TS's cadence (lights.ts: every other
// frame, at once on a new source) and the sun march skipped where there is no sun (the dungeon pocket) — the same frame
if (only == null || only.Contains("routes"))
{
    var gbj = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(Gate.Root, "src/Examples/Wyrdmark/Dev/gamebench.json")));
    string[] RouteArgs(string id)
    {
        foreach (var r in gbj.RootElement.GetProperty("routes").EnumerateArray())
            if (r.GetProperty("id").GetString() == id)
                return r.GetProperty("native").GetString()!.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                        .Concat(new[] { "--gbench-at", r.GetProperty("at").ToString(), "--gbench", id }).ToArray();
        throw new Exception("no route " + id);
    }
    string RunRoute(string id, int frames, params (string k, string? v)[] env)
    {
        var saves = Path.Combine(dir, "saves_" + id + "_" + env.Length); Directory.CreateDirectory(saves);
        var e = new Dictionary<string, string?> { ["BDV_HIDDEN"] = "1", ["BDV_FIXED_DT"] = "0.0166667" };
        foreach (var (k, v) in env) e[k] = v;
        var a = RouteArgs(id).Concat(new[] { "--saves", saves, "--bench", frames.ToString(), "--bench-warm", "2500", "--size", "1600x900", "--nostats" }).ToList();
        return Gate.Exec(exe, a, Gate.Root, e, 900).Output;
    }
    static long BenchNum(string log, string key) { var m = System.Text.RegularExpressions.Regex.Match(log, "\"" + key + "\":(\\d+)"); return m.Success ? long.Parse(m.Groups[1].Value) : -1; }
    Gate.Info("── game routes ──");
    var hut = RunRoute("hut", 240);
    long kept = BenchNum(hut, "keptPointCubes");
    Gate.Check("hut: the fire's shadow cube keeps its map on the frames TS does not refresh it (lights.ts cadence)", kept > 60, $"cubes kept {kept} over ~240 measured frames + warm-up");
    var dun = RunRoute("dungeon", 90);
    long skipped = BenchNum(dun, "sunMarchSkipped");
    Gate.Check("dungeon: no sun → the sun march is skipped", skipped > 30, $"skipped {skipped}");
    // (the dungeon's pixels drift per render — fire, particles, temporal fog —: the in-frame proof of the skip is on the board above)
}

return Gate.Report("perfrender: all checks passed", "perfrender: FAILURES above");

static string Line(string o, string prefix) { foreach (var l in o.Split('\n')) if (l.Contains(prefix, StringComparison.Ordinal)) return l.Trim(); return "(missing)"; }
