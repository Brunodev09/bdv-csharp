#:project GateKit/GateKit.csproj
// [rr-lit2d] Lit2D gate: the lit 2D world renderer (src/BdvEngine/Graphics/Lit2D) on the reference town.
//
//   dotnet run tools/check_lit2d.cs                         (GL)
//   BDV_GATE_BACKEND=webgpu dotnet run tools/check_lit2d.cs (WebGPU, the engine's default backend)
//   … -- --sheet <dir>                                      (also writes side-by-side PNGs of every pair it compares)
//
// Every check renders sketches/lit2d_board.cs twice with one effect taken away (--nosun, --nolights, --nolightshadows)
// or one thing changed (--spin, --fell) and measures only what that effect adds: the frozen board (--freeze) draws the
// same frame in both runs, so every pixel that differs belongs to the effect.
//   1. sun shadows: long soft shadows over a good part of the picture, darkening ~35–45 % (STYLE.md, Norland)
//   2. night: a dark picture with warm pools around the fires and lamps; the pools are shadowed by walls and people
//   3. turned sprites: tumbling barrels cast their own sun shadows, felled trees lose their long shadows
//   4. culling: floors, decals and people are present in every case; the render allocates nothing per frame once
//      settled (after 3 s, until 60 clean frames in a row over ≥ 1 s; the WebGPU backend's one-off is reported)
//   5. the other backend draws the same night picture
// Runs are visible windows (the engine exits after --shot).
using GateKit;

// The render's allocations are measured once 3 s have passed: the WebGPU backend allocates ~32 KB once, 0.8–1.8 s
// after start in any frame (the warm-up, reported). The board then measures until 60 frames in a row allocated
// nothing, over at least 1 s (capped at 20 s), so a window at 38, 114 or an unpaced 250+ fps measures the same: a
// frame cap starved unpaced runs (0–50 measured frames), and a late warm-up one-off then failed the whole gate.
const int Frames = 180;
const int SettleMs = 3000;
string? sheetDir = ArgValue("--sheet");
Gate.ShowWindows();
string backend = Gate.Backend;
string other = backend == Gate.WebGpu ? Gate.Gl : Gate.WebGpu;
Gate.Info($"backend {backend} (cross-check on {other})");

// ── 1. sun shadows ────────────────────────────────────────────────────────────
var day = Shoot("day", "--case", "day");
var dayNoSun = Shoot("day_nosun", "--case", "day", "--nosun");
var sun = Darkening(day.Image, dayNoSun.Image);
Gate.Check("sun shadows cover the town", sun.Fraction >= 0.12,
    $"{100 * sun.Fraction:F1}% of the picture is in sun shadow");
Gate.Check("sun shadows are Norland-dark", sun.Core is >= 0.33 and <= 0.50,
    $"umbra darkening {100 * sun.Core:F0}% (STYLE.md: ~35–45%), median incl. soft edges {100 * sun.Median:F0}%");
Gate.Check("sun shadows are soft", sun.Median < sun.Core - 0.03,
    $"edges {100 * sun.Median:F0}% vs umbra {100 * sun.Core:F0}%");
Gate.Check("day: casters and statics drawn", day.Stat("casters") > 100 && day.Stat("sprites") > 300,
    $"sprites {day.Stat("sprites")} casters {day.Stat("casters")}");
Sheet("sun", day.Image, dayNoSun.Image, "DAY", "NO SUN");

// ── 2. night ──────────────────────────────────────────────────────────────────
var night = Shoot("night", "--case", "night");
var nightDark = Shoot("night_nolights", "--case", "night", "--nolights");
var nightOpen = Shoot("night_noshadows", "--case", "night", "--nolightshadows");
var pools = Pools(night.Image, nightDark.Image);
Gate.Check("night is dark", night.Image.MeanBrightness() < 75 && nightDark.Image.MeanBrightness() < 45,
    $"mean {night.Image.MeanBrightness():F0} lit / {nightDark.Image.MeanBrightness():F0} unlit");
Gate.Check("night: light pools", pools.Fraction >= 0.03, $"{100 * pools.Fraction:F1}% of the picture lit by lights");
Gate.Check("night: pools are warm (fire, not moonlight)", pools.Warmth >= 20, $"pool red − blue {pools.Warmth:F0}");
Gate.Check("night: lights counted", night.Stat("lights") >= 20, $"lights {night.Stat("lights")}");
var lightShadow = Darkening(night.Image, nightOpen.Image, minBase: 25);
Gate.Check("point lights cast shadows", lightShadow.Fraction >= 0.01,
    $"{100 * lightShadow.Fraction:F2}% of the picture shadowed from the lights");
Sheet("night", night.Image, nightDark.Image, "NIGHT", "NO LIGHTS");
Sheet("lightshadows", night.Image, nightOpen.Image, "NIGHT", "LIGHTS WITHOUT SHADOWS");

// ── 3. turned sprites ───────────────────────────────────────────────────────────
var close = Shoot("close", "--case", "close");
var spin = Shoot("close_spin", "--case", "close", "--spin");
var closeNoSun = Shoot("close_nosun", "--case", "close", "--nosun");
var spinNoSun = Shoot("close_spin_nosun", "--case", "close", "--spin", "--nosun");
int barrelShadow = ShadowOnly(close.Image, spin.Image, closeNoSun.Image, spinNoSun.Image, darker: true);
Gate.Check("tumbling barrels cast sun shadows", barrelShadow >= 800, $"{barrelShadow} px of new shadow");
var lake = Shoot("lake", "--case", "day", "--spot", "lake");
var fell = Shoot("lake_fell", "--case", "day", "--spot", "lake", "--fell", "1.4");
var lakeNoSun = Shoot("lake_nosun", "--case", "day", "--spot", "lake", "--nosun");
var fellNoSun = Shoot("lake_fell_nosun", "--case", "day", "--spot", "lake", "--fell", "1.4", "--nosun");
int lostShadow = ShadowOnly(lake.Image, fell.Image, lakeNoSun.Image, fellNoSun.Image, darker: false);
Gate.Check("felled trees lose their long shadows", lostShadow >= 3000, $"{lostShadow} px of shadow gone");
Sheet("spin", close.Image, spin.Image, "CLOSE", "TUMBLING BARRELS");
Sheet("fell", lake.Image, fell.Image, "LAKE", "FELLED TREES");

// ── 4. culling + allocation ─────────────────────────────────────────────────────
var rainNight = Shoot("rainnight", "--case", "rainnight");
foreach (var run in new[] { day, night, close, rainNight })
{
    Gate.Check($"{run.Name}: floors and people culled in", run.Stat("ground") > 0 && run.Stat("sprites") > 100,
        $"ground {run.Stat("ground")} sprites {run.Stat("sprites")}");
}
Gate.Check("rain night: rain particles", rainNight.Stat("particles") > 1000,
    $"particles {rainNight.Stat("particles")}");
long alloc = 0;
long warmAlloc = 0;
long fewest = long.MaxValue;
long shortestTail = long.MaxValue;
long mostHits = 0;
int oneOffRuns = 0;
foreach (var run in new[] { day, night, close, spin, fell, rainNight })
{
    alloc += run.Stat("renderAllocBytes");
    warmAlloc += run.Stat("warmAllocBytes");
    fewest = Math.Min(fewest, run.Stat("allocFrames"));
    shortestTail = Math.Min(shortestTail, run.Stat("cleanTail"));
    mostHits = Math.Max(mostHits, run.Stat("allocHits"));
    oneOffRuns += run.Stat("allocHits") > 0 ? 1 : 0;
}
// every run ends on 60 clean frames after the settle (a per-frame or recurring allocation, or a starved run, never
// does); a one-off after the settle (≤ 3 frames, ≤ 64 KB: a late warm-up) is reported with its steps above, not failed,
// unless it shows in more than 2 of the 6 runs: an allocation every second or so lands in every run's ≥ 1 s
bool clean = shortestTail >= 60 && mostHits <= 3 && oneOffRuns <= 2 && alloc <= 65536 * oneOffRuns;
Gate.Check("render allocates nothing per frame", clean,
    $"{alloc} bytes over 6 runs × ≥{fewest} frames after {SettleMs / 1000} s, each ending on ≥{shortestTail} clean "
    + $"frames; one-offs in {oneOffRuns} runs, ≤{mostHits} frames each (warm-up: {warmAlloc} B)");

// ── 5. the other backend ──────────────────────────────────────────────────────────
var nightOther = Shoot("night_" + other, other, "--case", "night");
var parity = GateImage.Compare(night.Image, nightOther.Image, 8, 24);
Gate.Check($"{other} draws the same night", parity.Within(6.0, 1.0), parity.ToString());
Sheet("backends", night.Image, nightOther.Image, backend.ToUpperInvariant(), other.ToUpperInvariant());

return Gate.Report("LIT2D PASS — sun, night lights, turned sprites, culling and both backends",
    "LIT2D FAIL");

// ── helpers ─────────────────────────────────────────────────────────────────────

static string? ArgValue(string name)
{
    var argv = Environment.GetCommandLineArgs();
    int i = Array.IndexOf(argv, name);
    return i >= 0 && i + 1 < argv.Length ? argv[i + 1] : null;
}

// one frozen frame of the board → image + its stats line
static Run Shoot(string name, params string[] args)
{
    string backend = Gate.Backend;
    var rest = args;
    if (args.Length > 0 && (args[0] == Gate.Gl || args[0] == Gate.WebGpu))
    {
        backend = args[0];
        rest = args[1..];
    }
    string png = Gate.TempFile($"lit2d_{name}.png");
    var argv = new List<string> { "run", "-c", "Release", "sketches/lit2d_board.cs", "--" };
    argv.AddRange(rest);
    argv.AddRange(["--freeze", "--nostats", "--shot", png, "--frames", Frames.ToString(), "--settle-ms",
        SettleMs.ToString()]);
    var env = new Dictionary<string, string?>(Gate.BackendEnvironment(backend, Gate.BackendTempDir(backend)))
    {
        ["BDV_HIDDEN"] = "0",
    };
    var run = Gate.Exec("dotnet", argv, Gate.Root, env, 300);
    if (run.TimedOut || !File.Exists(png))
    {
        Console.WriteLine(run.Output.Length > 3000 ? run.Output[^3000..] : run.Output);
        Gate.Check($"{name}: rendered", false, run.TimedOut ? "timed out" : $"no shot (exit {run.ExitCode})");
        Environment.Exit(Gate.Report("", "LIT2D FAIL"));
    }
    string? stats = Gate.Text(run.Output, @"(\[lit2d\] stats .*)");
    Gate.Info($"{name,-18} {stats?["[lit2d] stats ".Length..] ?? "(no stats line)"}");
    // which frames allocated (warm-up or measured): the evidence when the allocation check fails
    foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(run.Output,
        @"\[lit2d\] render allocated .*"))
        Gate.Info($"{name,-18} {m.Value.Trim()["[lit2d] ".Length..]}");
    if (stats == null || !stats.Contains("backend " + backend, StringComparison.Ordinal))
        Gate.Check($"{name}: ran on {backend}", false, stats ?? "no stats line");
    return new Run(name, GateImage.Load(png), stats ?? "");
}

// pixels darker in `lit` than in `open` (same frame without the effect) and how much darker (median ratio)
static (double Fraction, double Median, double Core) Darkening(GateImage lit, GateImage open, int minBase = 30)
{
    var ratios = new List<float>();
    int counted = 0;
    for (int y = 0; y < lit.Height; y += 2)
    {
        for (int x = 0; x < lit.Width; x += 2)
        {
            float a = Luma(lit[x, y]);
            float b = Luma(open[x, y]);
            counted++;
            if (b >= minBase && a < b * 0.88f)
                ratios.Add(1f - a / b);
        }
    }
    ratios.Sort();
    double median = ratios.Count > 0 ? ratios[ratios.Count / 2] : 0;
    // the umbra: the darkest fifth (the rest is penumbra and the light blur of the soft edge)
    double core = ratios.Count > 0 ? ratios[ratios.Count * 4 / 5] : 0;
    return ((double)ratios.Count / counted, median, core);
}

// pixels the lights brighten, and how warm they are (mean red − blue of the added light)
static (double Fraction, double Warmth) Pools(GateImage lit, GateImage dark)
{
    int counted = 0;
    int pool = 0;
    double warm = 0;
    for (int y = 0; y < lit.Height; y += 2)
    {
        for (int x = 0; x < lit.Width; x += 2)
        {
            counted++;
            var a = lit[x, y];
            var b = dark[x, y];
            if (Luma(a) > Luma(b) + 20f)
            {
                pool++;
                warm += (a.R - b.R) - (a.B - b.B);
            }
        }
    }
    return ((double)pool / counted, pool > 0 ? warm / pool : 0);
}

// pixels where the sun pair changed (darker / brighter by > 12) while the no-sun pair did not: a change of shadow only
static int ShadowOnly(GateImage baseSun, GateImage changedSun, GateImage baseNoSun, GateImage changedNoSun, bool darker)
{
    int n = 0;
    for (int y = 0; y < baseSun.Height; y++)
    {
        for (int x = 0; x < baseSun.Width; x++)
        {
            float d = Luma(changedSun[x, y]) - Luma(baseSun[x, y]);
            float still = MathF.Abs(Luma(changedNoSun[x, y]) - Luma(baseNoSun[x, y]));
            bool hit = darker ? d < -12f : d > 12f;
            if (hit && still < 4f)
                n++;
        }
    }
    return n;
}

static float Luma((byte R, byte G, byte B) c) => 0.2126f * c.R + 0.7152f * c.G + 0.0722f * c.B;

void Sheet(string name, GateImage a, GateImage b, string labelA, string labelB)
{
    if (sheetDir == null)
        return;
    GateImage.WriteComparison(a, b, null, Path.Combine(sheetDir, $"lit2d_gate_{name}.png"), labelA, labelB, 4, 2);
}

sealed record Run(string Name, GateImage Image, string Stats)
{
    public long Stat(string key)
    {
        var m = System.Text.RegularExpressions.Regex.Match(Stats, $@"\b{key} (\d+)");
        return m.Success ? long.Parse(m.Groups[1].Value) : -1;
    }
}
