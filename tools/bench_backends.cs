#:project GateKit/GateKit.csproj
// [wave 3 perf] GL vs WebGPU benchmark table (docs/WEBGPU.md, package 11). Every row runs a game / sketch on both
// backends with the engine's uncapped --bench (Release builds, hidden window, offscreen target, ≤ 2 frames in flight):
// main-thread CPU ms per frame (CLOCK_THREAD_CPUTIME_ID), median frame interval and render ms, engine draw calls and
// WebGPU draw calls. Runs interleave (round r: GL then WebGPU, the next round the other way round); each cell is the
// minimum over rounds of that run's median (load spikes only ever slow a run down). The load average is recorded with
// every run. Prints a Markdown table; --out writes it, --png draws a bar chart of the main-thread ms.
//
//   dotnet run tools/bench_backends.cs -- [--rows netherreign,stress,…] [--rounds 3] [--frames 300] [--warm 240]
//        [--size 1280x720] [--dpr 2 | --dprs 1,2] [--backends gl,webgpu] [--no-build] [--out table.md] [--png chart.png]
//        [--env K=V]… [--list]
//
// --dpr N renders every run at devicePixelRatio N (a Retina window: the CSS size stays --size, the pixels are × N).
// --dprs 1,2 runs every row at each ratio (interleaved like the backends) and adds a scaling table: the frame interval and
// the CPU work (update + render sections) at each ratio and their ratios. A row is flagged when the frame costs more than
// the pixel count justifies (interval ratio > ratio² + 0.5) or its CPU work grows with the pixels (CPU ratio > 2 and
// + 2 ms) — a resolution-dependent slow path (the DOM glyph atlas thrashing at dpr 2 cost Dive or Die 77 ms a frame).
// Quick dpr sweep of the tsnet games on WebGPU:
//   dotnet run tools/bench_backends.cs -- --rows tsnet --dprs 1,2 --backends webgpu --rounds 1 --frames 240 --size 1470x815
//
// Rows: the three hand ports (src/Examples: Netherreign --quick --seed 7, NovaRoma --quick --seed 1234, DarkerBelow
// --quick crypts --seed 3), Delvehold (--quick --seed 7), the eight tsnet-compiled TS games (tools/tsnet/tsnet run …
// under the deterministic --vt protocol, docs/TSNET.md §10.6; `--rows tsnet` selects them all) and the stress scene
// (sketches/stress_scene.cs, 60 000 objects). Engine rows run under --fixed-dt 0.016667 with --bench-warm-frames (every
// run measures the same stretch of the game); tsnet rows on --vt's virtual clock.
using System.Globalization;
using System.Text;
using System.Text.Json;
using GateKit;

var argv = args.ToList();
string? Opt(string k) { int i = argv.IndexOf(k); return i >= 0 && i + 1 < argv.Count ? argv[i + 1] : null; }
int rounds = int.TryParse(Opt("--rounds"), out var r0) ? r0 : 3;
int frames = int.TryParse(Opt("--frames"), out var f0) ? f0 : 300;
int warm = int.TryParse(Opt("--warm"), out var w0) ? w0 : 240;
string size = Opt("--size") ?? "1280x720";
var dprs = (Opt("--dprs") ?? Opt("--dpr") ?? "1").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
    .Select(x => double.Parse(x, CultureInfo.InvariantCulture)).ToArray();
var backends = (Opt("--backends") ?? "gl,webgpu").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
bool noBuild = argv.Contains("--no-build");
string gamesDir = Environment.GetEnvironmentVariable("BDV_GAMES_DIR") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Desktop/Work/bdv-architect");
var extraEnv = new Dictionary<string, string?>();
for (int i = 0; i < argv.Count - 1; i++)
    if (argv[i] == "--env" && argv[i + 1].IndexOf('=') is int eq and > 0) extraEnv[argv[i + 1][..eq]] = argv[i + 1][(eq + 1)..];

const string Vt = "seed=1;uuidSeed=0x5eed;start=playing;pause=0;frames=1000000";
var all = new Row[]
{
    new("netherreign", "Netherreign (hand port)", "project", "src/Examples/Netherreign", "--quick --seed 7"),
    new("novaroma", "NovaRoma (hand port)", "project", "src/Examples/NovaRoma", "--quick --seed 1234"),
    new("darkerbelow", "DarkerBelow (hand port)", "project", "src/Examples/DarkerBelow", "--quick crypts --seed 3"),
    new("delvehold", "Delvehold (three.js + DOM)", "project", "src/Examples/Delvehold", "--quick --seed 7"),
    new("tsnet_netherreign", "Netherreign (tsnet TS)", "tsnet", "netherreign", "--quick 1 --seed 7", Vt),
    new("tsnet_darkerbelow", "Darker Below menu (tsnet TS)", "tsnet", "darker-below", "", "seed=1;uuidSeed=0x5eed;start=fonts;frames=1000000"),
    new("tsnet_novaroma", "Nova Roma (tsnet TS)", "tsnet", "nova-roma", "--quick 1 --seed 7", "seed=1;uuidSeed=0x5eed;start=load;frames=1000000"),
    new("tsnet_delvehold", "Delvehold (tsnet TS)", "tsnet", "delvehold", "--quick 1 --seed 1234", Vt),
    new("tsnet_rocketshop", "Rocket Shop street (tsnet TS)", "tsnet", "rocket-shop", "--quick 1", "seed=1;uuidSeed=0x5eed;start=fonts;frames=1000000", "--bench-ready station"),
    new("tsnet_pummelquest", "Pummel Quest bot run (tsnet TS)", "tsnet", "punch-quest", "--quick 1 --bot 1 --seed 7", "seed=1;uuidSeed=0x5eed;start=load;frames=1000000", "--mute"),
    new("tsnet_foldlamb", "Fold of the Lamb base (tsnet TS)", "tsnet", "cult-lamb", "--quick base", "seed=1;uuidSeed=0x5eed;start=ready;vaudio=1;frames=1000000", "--mute"),
    new("tsnet_diveordie", "Dive or Die dive (tsnet TS)", "tsnet", "dive-or-die", "--quick dive", "seed=1;uuidSeed=0x5eed;start=ready;vaudio=1;frames=1000000", "--mute"),
    new("stress", "Stress scene, 60k objects (10 % dynamic)", "sketch", "sketches/stress_scene.cs", "--objects 60000"),
};
if (argv.Contains("--list")) { foreach (var row in all) Console.WriteLine($"  {row.Name,-20} {row.Title}"); return 0; }
var want = Opt("--rows")?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
var rows = want == null ? all : all.Where(r => want.Contains(r.Name) || (want.Contains("tsnet") && r.Kind == "tsnet")).ToArray();

// ── build once (Release) ──
if (!noBuild)
{
    foreach (var row in rows.Where(r => r.Kind != "tsnet"))
    {
        Console.WriteLine($"[bench] building {row.Target} (Release)");
        var b = Gate.Exec("dotnet", ["build", "-c", "Release", "-nologo", "-v", "q", row.Target], Gate.Root, null, 900);
        if (b.ExitCode != 0) { Console.WriteLine(b.Output); return 1; }
    }
}

var results = new Dictionary<(string row, string backend, double dpr), List<Run>>();
for (int round = 0; round < rounds; round++)
    foreach (var row in rows)
        foreach (var backend in (round % 2 == 0 ? backends : Enumerable.Reverse(backends).ToArray()))
            foreach (var dpr in (round % 2 == 0 ? dprs : Enumerable.Reverse(dprs).ToArray()))
            {
                var run = RunOnce(row, backend, dpr);
                if (!results.TryGetValue((row.Name, backend, dpr), out var l)) results[(row.Name, backend, dpr)] = l = new();
                if (run != null) l.Add(run);
                string at = dprs.Length > 1 || dpr != 1 ? $" dpr {dpr:0.##}" : "";
                Console.WriteLine(run == null ? $"[bench] {row.Name,-20} {backend,-6}{at} FAILED"
                    : $"[bench] {row.Name,-20} {backend,-6}{at} round {round + 1}: main {run.Thread,6:F2} ms  frame {run.Interval,6:F2}  update {run.Update,6:F2}  render {run.Render,6:F2}  wait {run.Wait,6:F2}  draws {run.Draws,5:F0}{(run.GpuDraws >= 0 ? $" / {run.GpuDraws:F0} WebGPU" : "")}  load {run.Load}");
            }

// ── table ──
var sb = new StringBuilder();
var chart = new List<(string label, double gl, double wg)>();
bool both = backends.Contains("gl") && backends.Contains("webgpu");
foreach (var dpr in both ? dprs : Array.Empty<double>())
{
    sb.AppendLine($"GL vs WebGPU, {size}{(dpr != 1 ? $" at dpr {dpr:0.##}" : "")}, Release, `--bench {frames}` after {warm} warm-up frames, min over {rounds} interleaved rounds of each run's median; {DateTime.Now:yyyy-MM-dd HH:mm}, {Environment.MachineName}.");
    sb.AppendLine();
    sb.AppendLine("| Row | main thread GL | main thread WebGPU | WebGPU / GL | frame GL | frame WebGPU | render GL | render WebGPU | draws (engine) | WebGPU draws / passes / submits | load (1 min) |");
    sb.AppendLine("|---|---|---|---|---|---|---|---|---|---|---|");
    foreach (var row in rows)
    {
        var g = results.GetValueOrDefault((row.Name, "gl", dpr)) ?? new();
        var w = results.GetValueOrDefault((row.Name, "webgpu", dpr)) ?? new();
        if (g.Count == 0 || w.Count == 0) { sb.AppendLine($"| {row.Title} | {(g.Count == 0 ? "failed" : "")} | {(w.Count == 0 ? "failed" : "")} | | | | | | | | |"); continue; }
        double gt = g.Min(x => x.Thread), wt = w.Min(x => x.Thread);
        var loads = g.Concat(w).Select(x => double.TryParse(x.Load.Split(' ')[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : double.NaN).Where(double.IsFinite).ToList();
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
            $"| {row.Title} | {gt:F2} | **{wt:F2}** | {wt / gt:F2} | {g.Min(x => x.Interval):F2} | {w.Min(x => x.Interval):F2} | {g.Min(x => x.Render):F2} | {w.Min(x => x.Render):F2} | {g.Min(x => x.Draws):F0} | {w.Min(x => x.GpuDraws):F0} / {w.Min(x => x.Passes):F0} / {w.Min(x => x.Submits):F0} | {(loads.Count > 0 ? $"{loads.Min():F1}–{loads.Max():F1}" : "?")} |"));
        if (dpr == dprs[0]) chart.Add((row.Title, gt, wt));
    }
    sb.AppendLine();
}
// ── dpr scaling: does a frame cost what its pixel count justifies? ──
int flagged = 0;
if (dprs.Length > 1)
{
    double d0 = dprs[0];
    sb.AppendLine($"devicePixelRatio scaling, {size} CSS px, min over {rounds} round(s); frame = median interval, CPU = median update + render sections (ms). Flag: interval ratio > (dpr ratio)² + 0.5, or CPU ratio > 2 and + 2 ms.");
    sb.AppendLine();
    sb.AppendLine("| Row | backend | " + string.Join(" | ", dprs.Select(d => $"frame @{d:0.##}")) + " | " + string.Join(" | ", dprs.Select(d => $"CPU @{d:0.##}")) + " | frame ratio | CPU ratio | |");
    sb.AppendLine("|---|---|" + string.Concat(Enumerable.Repeat("---|", dprs.Length * 2)) + "---|---|---|");
    foreach (var row in rows)
        foreach (var backend in backends)
        {
            var per = dprs.Select(d => results.GetValueOrDefault((row.Name, backend, d)) ?? new()).ToArray();
            if (per.Any(l => l.Count == 0)) { sb.AppendLine($"| {row.Title} | {backend} | failed |"); flagged++; continue; }
            var iv = per.Select(l => l.Min(x => x.Interval)).ToArray();
            var cpu = per.Select(l => l.Min(x => x.Update + x.Render)).ToArray();
            double ir = iv[^1] / iv[0], cr = cpu[^1] / cpu[0], px = dprs[^1] / d0 * (dprs[^1] / d0);
            bool bad = ir > px + 0.5 || (cr > 2 && cpu[^1] - cpu[0] > 2);
            if (bad) flagged++;
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"| {row.Title} | {backend} | {string.Join(" | ", iv.Select(x => x.ToString("F2", CultureInfo.InvariantCulture)))} | {string.Join(" | ", cpu.Select(x => x.ToString("F2", CultureInfo.InvariantCulture)))} | {ir:F2} | {cr:F2} | {(bad ? "**out of proportion**" : "ok")} |"));
        }
    sb.AppendLine();
}
Console.WriteLine();
Console.Write(sb.ToString());
if (Opt("--out") is { } outPath) { File.WriteAllText(outPath, sb.ToString()); Console.WriteLine($"[bench] wrote {outPath}"); }
if (Opt("--png") is { } png && chart.Count > 0) { Chart(chart, png); Console.WriteLine($"[bench] wrote {png}"); }
return flagged > 0 ? 3 : 0;

Run? RunOnce(Row row, string backend, double dpr)
{
    var bench = new List<string> { "--bench", frames.ToString(), "--size", size, "--nostats" };
    if (dpr != 1) bench.AddRange(["--dpr", dpr.ToString(CultureInfo.InvariantCulture)]);
    var env = new Dictionary<string, string?>(extraEnv) { ["BDV_BACKEND"] = null };
    GateRun res;
    if (row.Kind == "tsnet")
    {
        var a = new List<string> { "run", Path.Combine(gamesDir, row.Target) };
        a.AddRange(bench);
        a.AddRange(["--bench-warm-frames", warm.ToString(), "--vt", row.Vt!]);
        a.AddRange(Split(row.Host));
        a.Add(backend == "webgpu" ? "--webgpu" : "--gl");   // [wave 4] explicit both ways (the engine's default is WebGPU now)
        a.Add("--");
        a.AddRange(Split(row.Args));
        res = Gate.Exec(Path.Combine(Gate.Root, "tools/tsnet/tsnet"), a, Gate.Root, env, 900);
    }
    else
    {
        var a = new List<string>();
        a.AddRange(Split(row.Args));
        a.AddRange(bench);
        a.AddRange(["--bench-warm-frames", warm.ToString(), "--fixed-dt", "0.016667"]);
        a.Add(backend == "webgpu" ? "--webgpu" : "--gl");   // [wave 4] explicit both ways (the engine's default is WebGPU now)
        if (row.Kind == "sketch")
            res = Gate.Exec("dotnet", ["run", "-c", "Release", "--no-build", row.Target, "--", .. a], Gate.Root, env, 900);
        else
        {
            string name = Path.GetFileName(row.Target);
            string dir = Path.Combine(Gate.Root, row.Target);
            res = Gate.Exec("dotnet", [Path.Combine(dir, "bin/Release/net10.0", name + ".dll"), .. a], dir, env, 900);
        }
    }
    var line = res.Output.Split('\n').FirstOrDefault(l => l.StartsWith("[bench] {"));
    if (line == null) { Console.WriteLine(string.Join('\n', res.Output.Split('\n').TakeLast(8))); return null; }
    using var j = JsonDocument.Parse(line[8..]);
    var d = j.RootElement;
    double Med(string k) => d.TryGetProperty(k, out var o) && o.ValueKind == JsonValueKind.Object ? o.GetProperty("median").GetDouble() : -1;
    return new Run(d.GetProperty("threadCpuMsPerFrame").GetDouble(), Med("interval"), Med("render"), Med("drawCalls"), Med("gpuDraws"), Med("passes"), Med("submits"),
                   d.TryGetProperty("load", out var ld) ? ld.GetString() ?? "" : "", Med("update"), Med("wait"));
}

static string[] Split(string s) => s.Split(' ', StringSplitOptions.RemoveEmptyEntries);

// A bar chart of the main-thread ms (GL grey, WebGPU blue), one group per row.
static void Chart(List<(string label, double gl, double wg)> data, string path)
{
    int w = 1200, rowH = 64, top = 60, h = top + data.Count * rowH + 40, left = 380, right = 60;
    var px = new byte[w * h * 3];
    void Fill(int x0, int y0, int x1, int y1, byte r, byte g, byte b)
    {
        for (int y = Math.Max(0, y0); y < Math.Min(h, y1); y++)
            for (int x = Math.Max(0, x0); x < Math.Min(w, x1); x++) { int o = (y * w + x) * 3; px[o] = r; px[o + 1] = g; px[o + 2] = b; }
    }
    Fill(0, 0, w, h, 250, 250, 248);
    double max = data.Max(d => Math.Max(d.gl, d.wg)) * 1.08;
    double Px(double v) => v / max * (w - left - right);
    for (int i = 0; i < data.Count; i++)
    {
        int y = top + i * rowH;
        Fill(left, y + 8, left + (int)Px(data[i].gl), y + 28, 150, 150, 150);
        Fill(left, y + 32, left + (int)Px(data[i].wg), y + 52, 60, 120, 220);
    }
    Fill(left, top - 4, left + 1, top + data.Count * rowH, 80, 80, 80);
    var img = GateImage.FromRgb(w, h, px);
    img.DrawText(16, 16, "main-thread CPU ms per frame (lower is better): GL grey, WebGPU blue", 2, 30, 30, 30);
    for (int i = 0; i < data.Count; i++)
    {
        int y = top + i * rowH;
        img.DrawText(12, y + 22, data[i].label.Length > 30 ? data[i].label[..30] : data[i].label, 2, 30, 30, 30, maxX: left - 8);
        img.DrawText(left + (int)Px(data[i].gl) + 6, y + 12, data[i].gl.ToString("F2", CultureInfo.InvariantCulture), 2, 90, 90, 90);
        img.DrawText(left + (int)Px(data[i].wg) + 6, y + 36, data[i].wg.ToString("F2", CultureInfo.InvariantCulture), 2, 30, 70, 160);
    }
    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
    img.SavePng(path);
}

record Row(string Name, string Title, string Kind, string Target, string Args, string? Vt = null, string Host = "");
record Run(double Thread, double Interval, double Render, double Draws, double GpuDraws, double Passes, double Submits, string Load, double Update, double Wait);
