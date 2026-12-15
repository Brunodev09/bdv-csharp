#:project GateKit/GateKit.csproj
#:project ../src/BdvEngine.Core/BdvEngine.Core.csproj
// [wyrdmark-ocean] The engine ocean (docs/native/ocean.md): the CPU half in-process (spectrum, SIMD FFT vs a direct sum,
// determinism, thread-safe lock-free queries, allocation-free, costs), then the GPU half through sketches/ocean_test.cs on
// WebGPU (compute FFT) and GL (CPU field uploaded): the surface the GPU draws vs the CPU queries at calm / moderate /
// storm / sea-storm states, the wake field, frame costs, and the look scenes (noon, golden hour, night, storm, shallows,
// wake, under water) saved for review.
//
//   dotnet run tools/check_ocean.cs                   (~3-5 min; the sketch is built once, Release)
//   dotnet run tools/check_ocean.cs -- --cpu-only     (the in-process CPU checks: seconds)
//   OCEAN_GATE_DLL=<built ocean_test.dll> dotnet run tools/check_ocean.cs   (skip building the sketch)
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Text.RegularExpressions;
using BdvEngine;
using BdvEngine.Physics3D;
using GateKit;

var argv = Environment.GetCommandLineArgs().Skip(1).ToArray();
bool cpuOnly = argv.Contains("--cpu-only");
string? onlyArg = argv.SkipWhile(a => a != "--only").Skip(1).FirstOrDefault() ?? Environment.GetEnvironmentVariable("OCEAN_GATE_ONLY");
bool Section(string name) => onlyArg == null || onlyArg.Split(',').Contains(name);
string shots = Path.Combine(Gate.Root, "shots", "ocean", "gate");
Directory.CreateDirectory(shots);
string tmp = Path.Combine(Path.GetTempPath(), "bdv_ocean_gate");
var extraEnv = new Dictionary<string, string>();
Directory.CreateDirectory(tmp);

// ── 1. the CPU half (BdvEngine.Core, no GPU) ────────────────────────────────────────────────────────────────────────
Gate.Info("CPU half (BdvEngine.Core): spectrum, FFT, queries");
if (Section("cpu"))
{
    // FFT: one 2D inverse transform against a direct O(n^4) sum on a random spectrum
    var fft = new OceanFft(16);
    var rng = new Random(3);
    var re = new float[256]; var im = new float[256];
    for (int i = 0; i < 256; i++) { re[i] = (float)(rng.NextDouble() - 0.5); im[i] = (float)(rng.NextDouble() - 0.5); }
    var r0 = (float[])re.Clone(); var i0 = (float[])im.Clone();
    fft.Inverse2D(re, im);
    double maxErr = 0;
    for (int z = 0; z < 16; z++)
        for (int x = 0; x < 16; x++)
        {
            double sr = 0, si = 0;
            for (int kz = 0; kz < 16; kz++)
                for (int kx = 0; kx < 16; kx++)
                {
                    double a = 2 * Math.PI * (kx * x + kz * z) / 16.0, c = Math.Cos(a), s = Math.Sin(a);
                    sr += r0[kz * 16 + kx] * c - i0[kz * 16 + kx] * s; si += r0[kz * 16 + kx] * s + i0[kz * 16 + kx] * c;
                }
            maxErr = Math.Max(maxErr, Math.Max(Math.Abs(sr - re[z * 16 + x]), Math.Abs(si - im[z * 16 + x])));
        }
    Gate.Check("SIMD 2D FFT == direct DFT (16²)", maxErr < 1e-4, $"max |Δ| {maxErr:E2}");

    // the spectrum normalisation: an art-directed rms is what the waves have
    var w = new OceanWaves(7) { Async = false };
    foreach (var S in new[] { 0.1f, 0.3f, 0.75f, 1.0f })
    {
        w.Sea.CopyFrom(OceanSeaState.FromSeaState(S, 0.4f));
        w.Evaluate(100 + S);
        double v = 0; int n = 0;
        for (int i = 0; i < 4000; i++) { var d = w.DisplacementAtRest(i * 7.31f % 900f - 450f, i * 13.7f % 900f - 450f, 100 + S); v += d.Y * d.Y; n++; }
        double rms = Math.Sqrt(v / n), want = w.Applied.RmsHeight;
        // (the CPU drops the sub-metre tail: a few mm; a 900 m window holds a sample of the 487 m tile's modes)
        Gate.Check($"rms height at sea state {S:F2}", Math.Abs(rms - want) < 0.12 * want + 0.01, $"{rms:F3} m (spectrum {want:F3} m)");
    }

    // the CPU FFT field == a direct sum over the same modes (the packing, the phases, the Catmull-Rom)
    w.Sea.CopyFrom(OceanSeaState.FromSeaState(0.5f, 0.4f));
    w.Evaluate(42.0);
    double e2 = 0, emax = 0;
    for (int i = 0; i < 24; i++)
    {
        float px = (float)(rng.NextDouble() * 600 - 300), pz = (float)(rng.NextDouble() * 600 - 300);
        var a = w.DisplacementAtRest(px, pz, 42.0); var b = w.DirectDisplacement(px, pz, 42.0);
        double e = (a - b).Length(); e2 += e * e; emax = Math.Max(emax, e);
    }
    Gate.Check("CPU field (FFT + Catmull-Rom) vs direct sum, moderate sea", Math.Sqrt(e2 / 24) < 0.02, $"rms {Math.Sqrt(e2 / 24) * 100:F2} cm, max {emax * 100:F2} cm");

    // queries land on the surface: the point found is displaced onto (x, z)
    double resid = 0;
    for (int i = 0; i < 500; i++)
    {
        float x = (float)(rng.NextDouble() * 600 - 300), z = (float)(rng.NextDouble() * 600 - 300);
        w.Sample(x, z, 42.0, out var s);
        if (s.Jacobian < 0.3f) continue;
        var rest = new Vector2(x - s.Displacement.X, z - s.Displacement.Z);
        var d = w.DisplacementAtRest(rest.X, rest.Y, 42.0);
        resid = Math.Max(resid, Math.Max(Math.Abs(rest.X + d.X - x), Math.Abs(rest.Y + d.Z - z)));
    }
    Gate.Check("height queries invert the choppy displacement", resid < 0.01, $"max horizontal residual {resid * 1000:F2} mm");

    // the inversion converges under folding storm crests too (continuation + multi-start fallbacks)
    {
        var ws = new OceanWaves(7) { Async = false };
        ws.Sea.CopyFrom(OceanSeaState.FromSeaState(1.0f, 0.6f));
        ws.Evaluate(30.0);
        int off = 0; double worst = 0; var r5 = new Random(5);
        for (int i = 0; i < 4000; i++)
        {
            float x = (float)(r5.NextDouble() * 500 - 900), z = (float)(r5.NextDouble() * 500 - 250);
            ws.Sample(x, z, 30.0, out var s);
            var d = ws.DisplacementAtRest(x - s.Displacement.X, z - s.Displacement.Z, 30.0);
            double r = Math.Sqrt((x - s.Displacement.X + d.X - x) * (x - s.Displacement.X + d.X - x) + (z - s.Displacement.Z + d.Z - z) * (z - s.Displacement.Z + d.Z - z));
            worst = Math.Max(worst, r); if (r > 0.01) off++;
        }
        Gate.Check("sea storm: every height query lands on the surface", off == 0, $"{off} of 4000 off by > 1 cm, worst {worst * 100:F2} cm");
    }

    // velocity = the time derivative of the field (central difference over 1 ms)
    var vp = Enumerable.Range(0, 200).Select(_ => new Vector2((float)(rng.NextDouble() * 600 - 300), (float)(rng.NextDouble() * 600 - 300))).ToArray();
    w.Evaluate(42.0005); var dps = vp.Select(q => w.DisplacementAtRest(q.X, q.Y, 42.0005)).ToArray();
    w.Evaluate(41.9995); var dms = vp.Select(q => w.DisplacementAtRest(q.X, q.Y, 41.9995)).ToArray();
    w.Evaluate(42.0);
    double vErr = 0, vMag = 0; int vn = 0;
    for (int i = 0; i < vp.Length; i++)
    {
        var fd = (dps[i] - dms[i]) / 0.001f;
        var d = w.DisplacementAtRest(vp[i].X, vp[i].Y, 42.0);
        w.Sample(vp[i].X + d.X, vp[i].Y + d.Z, 42.0, out var s);
        if (s.Jacobian < 0.3f) continue;   // (a folding crest: the point found may be another sheet)
        vErr = Math.Max(vErr, (fd - s.Velocity).Length()); vMag = Math.Max(vMag, fd.Length()); vn++;
    }
    Gate.Check("velocities = d(displacement)/dt", vErr < 0.03 * vMag + 0.01 && vn > 100, $"max |Δ| {vErr:F4} m/s of max {vMag:F3} m/s ({vn} points)");

    // determinism: two instances, same seed and inputs → the same bits
    var w2 = new OceanWaves(7) { Async = false };
    w2.Sea.CopyFrom(w.Sea); w2.Evaluate(42.0);
    w.Evaluate(42.0);
    bool same = true;
    for (int i = 0; i < 300 && same; i++) { float x = i * 3.7f - 500, z = i * 1.3f; same = w.HeightAt(x, z, 42.0) == w2.HeightAt(x, z, 42.0); }
    Gate.Check("deterministic (same seed + time → identical heights)", same, same ? "bit-identical" : "differs");

    // a storm builds smoothly: the spectrum follows the sea state with no jump
    var w3 = new OceanWaves(7) { Async = false, ApplyInterval = 0.1f };
    w3.Sea.CopyFrom(OceanSeaState.FromSeaState(0.2f, 0.4f)); w3.Evaluate(10);
    var target = OceanSeaState.FromSeaState(0.9f, 0.6f);
    float prev = w3.HeightAt(5, 5, 10), maxStep = 0;
    for (int f = 1; f <= 600; f++)
    {
        double t = 10 + f / 60.0;
        w3.Sea.Approach(target, 1f / 60f / 8f);
        w3.Evaluate(t);
        float h = w3.HeightAt(5, 5, t);
        maxStep = MathF.Max(maxStep, MathF.Abs(h - prev)); prev = h;
    }
    Gate.Check("storm build-up is continuous (10 s, per-frame height steps)", maxStep < 0.25f, $"max step {maxStep:F3} m / frame");

    // thread safety: 6 threads query while the background evaluator updates 300 times
    var wa = new OceanWaves(11);
    wa.Sea.CopyFrom(OceanSeaState.FromSeaState(0.6f, 1f));
    wa.Update(0); wa.Sync();
    long queries = 0; int bad = 0; bool stop = false;
    var threads = Enumerable.Range(0, 6).Select(k => new Thread(() =>
    {
        var r = new Random(k); long q = 0;
        while (!Volatile.Read(ref stop))
        {
            wa.Sample((float)(r.NextDouble() * 400 - 200), (float)(r.NextDouble() * 400 - 200), out var s);
            if (!float.IsFinite(s.Height) || MathF.Abs(s.Height) > 20 || MathF.Abs(s.Normal.Length() - 1) > 1e-3f) Interlocked.Increment(ref bad);
            q++;
        }
        Interlocked.Add(ref queries, q);
    })).ToArray();
    foreach (var t in threads) t.Start();
    var swT = Stopwatch.StartNew();
    for (int f = 0; f < 300; f++) { wa.Update(f / 60.0); Thread.Sleep(1); }
    wa.Sync();
    Volatile.Write(ref stop, true);
    foreach (var t in threads) t.Join();
    Gate.Check("thread-safe: 6 query threads × 300 async updates", bad == 0 && wa.Evaluations >= 50, $"{queries:N0} queries, {bad} bad, {wa.Evaluations} evaluations in {swT.ElapsedMilliseconds} ms");

    // costs: one evaluation (3 × 128² × 4 complex FFTs + modes) on the product's own thread — the waves' background thread at
    // its user-interactive QoS — timed by that thread's CPU clock (its cost) and by the wall clock (what the scheduler gave it
    // under the machine's load); one query; allocations
    var wb = new OceanWaves(5) { Async = true };
    wb.Sea.CopyFrom(OceanSeaState.FromSeaState(0.5f, 0f));
    for (int i = 0; i < 5; i++) { wb.Update(i * 0.05); wb.Sync(); }
    var ev = new List<double>(); var evC = new List<double>(); var evF = new List<double>();
    for (int i = 0; i < 60; i++) { wb.Update(1 + i * 0.05); wb.Sync(); ev.Add(wb.LastEvalMs); evC.Add(wb.LastEvalCpuMs); evF.Add(wb.LastFftMs); }
    ev.Sort(); evC.Sort(); evF.Sort();
    wb.Dispose();
    var load = new double[3]; int nLoad = 0; try { nLoad = GetLoadAvg(load, 3); } catch { }
    var wc = new OceanWaves(5) { Async = false };
    wc.Sea.CopyFrom(OceanSeaState.FromSeaState(0.5f, 0f));
    for (int i = 0; i < 5; i++) wc.Evaluate(i / 60.0);
    int nq = 20000; var pts = new float[nq * 2]; for (int i = 0; i < pts.Length; i++) pts[i] = (float)(rng.NextDouble() * 400 - 200);
    for (int i = 0; i < 2000; i++) wc.HeightAt(pts[i * 2], pts[i * 2 + 1]);
    long a0 = GC.GetAllocatedBytesForCurrentThread();
    double usPerQuery = 1e9, usHeight = 1e9;
    for (int rep = 0; rep < 5; rep++)
    {
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < nq; i++) wc.Sample(pts[i * 2], pts[i * 2 + 1], out _);
        usPerQuery = Math.Min(usPerQuery, sw.Elapsed.TotalMilliseconds * 1000 / nq);
        sw.Restart();
        for (int i = 0; i < nq; i++) wc.HeightAt(pts[i * 2], pts[i * 2 + 1]);
        usHeight = Math.Min(usHeight, sw.Elapsed.TotalMilliseconds * 1000 / nq);
    }
    long alloc = GC.GetAllocatedBytesForCurrentThread() - a0;
    for (int i = 0; i < 5; i++) wc.Evaluate(3 + i / 60.0);
    long a1 = GC.GetAllocatedBytesForCurrentThread();
    for (int i = 0; i < 20; i++) wc.Evaluate(4 + i / 60.0);
    long allocEval = GC.GetAllocatedBytesForCurrentThread() - a1;
    Gate.Info($"cost: evaluation on the waves' thread (user-interactive QoS; load average {(nLoad > 0 ? load[0].ToString("F1", CultureInfo.InvariantCulture) : "?")}): CPU min {evC[0]:F2} / p50 {evC[evC.Count / 2]:F2} / p90 {evC[evC.Count * 9 / 10]:F2} ms, wall min {ev[0]:F2} / p50 {ev[ev.Count / 2]:F2} / p90 {ev[ev.Count * 9 / 10]:F2} ms (FFTs wall min {evF[0]:F2} / p50 {evF[evF.Count / 2]:F2} ms; 30 Hz), HeightAt {usHeight:F2} µs, full Sample {usPerQuery:F2} µs (best of 5 × {nq})");
    Gate.Check("queries allocate nothing (amortised)", alloc < 256, $"{alloc} B over {nq} queries (one-time JIT/tiering bytes at most)");
    Gate.Check("evaluations allocate nothing (steady state)", allocEval == 0, $"{allocEval} B over 20 evaluations");
    bool cpuClock = !double.IsNaN(evC[0]);
    Gate.Check("evaluation fits a frame on one core (its thread's CPU time, best of 60)", (cpuClock ? evC[0] : ev[0]) < 6,
        $"{(cpuClock ? evC[0] : ev[0]):F2} ms CPU{(cpuClock ? "" : " (wall: no thread CPU clock here)")}; wall p50 {ev[ev.Count / 2]:F2} ms under load average {(nLoad > 0 ? load[0].ToString("F1", CultureInfo.InvariantCulture) : "?")}");
}

// ── 1b. sea-keeping: the EXPORTED karve on Physics3D, the ocean's CPU waves as its water ─────────────────────────────
Gate.Info("sea-keeping: the exported WYRDMARK karve (port-assets hull piece) on Physics3D, OpenHull hull-shape buoyancy vs the ship.ts probe model");
if (Section("seakeep")) SeaKeeping.Run(Path.Combine(Gate.Root, "sketches/assets/wyrdmark-ships/pieces"));

if (cpuOnly) return Gate.Report("OCEAN PASS (cpu)", "OCEAN FAIL (cpu)");

// ── 2. the GPU half through the sketch ──────────────────────────────────────────────────────────────────────────────
var dll = Environment.GetEnvironmentVariable("OCEAN_GATE_DLL") ?? Build("sketches/ocean_test.cs");
var num = CultureInfo.InvariantCulture;
double V(string o, string key) => double.Parse(Regex.Match(o, key + @"=(-?[\d.]+)").Groups[1].Value, num);

Gate.Info("the surface the GPU draws vs the CPU queries (displacement at rest points; heights where the sea does not fold)");
if (Section("verify"))
foreach (var be in new[] { "webgpu", "gl" })
    foreach (var (S, restMax, heightMax) in new[] { (0.2, 0.006, 0.006), (0.5, 0.012, 0.012), (0.85, 0.02, 0.03), (1.0, 0.025, 0.04) })
    {
        if (be == "gl" && S > 0.5) continue;
        RunOut(dll, $"verify_{be}_{S}", out var o, "800x450", "--scene", "noon", "--sea", S.ToString(num), "--verify", "--frames", "25", "--" + be);
        var line = Regex.Match(o, @"\[verify\] backend=.*").Value;
        if (line.Length == 0) { Gate.Check($"{be} sea {S}: verify ran", false, o.Length > 600 ? o[^600..] : o); continue; }
        double rest = V(line, "restDyRms"), restMx = V(line, "restDyMax"), h = V(line, "heightRms"), hMax = V(line, "heightMax"), hz = V(line, "horizRms"), sig = V(line, "signalRms");
        Gate.Check($"{be,-6} sea {S:F2}: GPU surface vs CPU (signal rms {sig:F2} m)", rest < restMax && h < heightMax && hz < heightMax,
            $"rest-point displacement rms {rest * 100:F2} cm (max {restMx * 100:F2}); CPU answers on the drawn surface: height rms {h * 100:F2} cm (max {hMax * 100:F2}), horizontal rms {hz * 100:F2} cm; backend {Regex.Match(line, "backend=(\\S+)").Groups[1].Value}");
    }

// ── 3. the look (saved for review) + the wake field + costs ─────────────────────────────────────────────────────────
Gate.Info("look scenes (1600×900, WebGPU) → shots/ocean/gate/");
if (Section("look"))
foreach (var sc in new[] { "noon", "golden", "night", "storm", "shallows", "wake", "under", "far" })
{
    var png = RunOut(dll, "look_" + sc, out var o, "1600x900", "--scene", sc, "--frames", sc == "wake" ? "420" : "90", "--webgpu");
    var img = GateImage.Load(png);
    double lum = 0; int n = 0;
    for (int y = 0; y < img.Height; y += 8) for (int x = 0; x < img.Width; x += 8) { var (r, g, b) = img[x, y]; lum += (r + g + b) / 3.0; n++; }
    lum /= n;
    File.Copy(png, Path.Combine(shots, "look_" + sc + ".png"), true);
    Gate.Check($"look {sc,-9} renders", lum > (sc == "night" ? 4 : 30) && lum < 250, $"mean level {lum:F0}");
}
// the region looks (OceanRegionLook presets) in the weather of WYRDMARK's viewer scenes (shots/ocean/ref: wm_fen, wm_cinder, wm_frost)
if (Section("look"))
foreach (var (rg, rargs) in new[] { ("fen", new[] { "--light", "fen", "--sea", "0.15" }), ("cinder", new[] { "--light", "cinder", "--sea", "0.3" }), ("frost", new[] { "--light", "frost", "--sea", "0.3" }),
                                    ("river", new[] { "--sea", "0.2" }), ("lake", new[] { "--sea", "0.2" }),
                                    ("border", new[] { "--light", "cinder", "--sea", "0.3", "--regionr", "120", "--cam", "-60,30,140", "--look", "2,0,31" }) })
{
    var png = RunOut(dll, "region_" + rg, out var o, "1600x900", new[] { "--scene", "noon", "--region", rg == "border" ? "cinder" : rg, "--nohull", "--frames", "90", "--webgpu" }.Concat(rargs).ToArray());
    var img = GateImage.Load(png);
    double lum = 0; int n = 0;
    for (int y = img.Height / 2; y < img.Height; y += 8) for (int x = 0; x < img.Width; x += 8) { var (r, g, b) = img[x, y]; lum += (r + g + b) / 3.0; n++; }
    File.Copy(png, Path.Combine(shots, "region_" + rg + ".png"), true);
    Gate.Check($"region look {rg,-7} renders", lum / n is > 8 and < 240, $"mean level of the water half {lum / n:F0}");
}
// the exported WYRDMARK karve (port-assets) floated with WYRDMARK's sailing parameters, at the reference's times / weather
if (Section("karve"))
foreach (var (nm, sargs) in new[] { ("karve_noon", new[] { "--scene", "boat", "--ship", "karve" }), ("karve_golden", new[] { "--scene", "boat", "--ship", "karve", "--golden" }),
                                     ("karve_storm", new[] { "--scene", "storm", "--ship", "karve" }), ("karve_wake", new[] { "--scene", "wake", "--ship", "karve", "--sea", "0.08" }) })
{
    var png = RunOut(dll, "look_" + nm, out var o, "1600x900", sargs.Concat(new[] { "--frames", "420", "--webgpu" }).ToArray());
    if (File.Exists(png)) File.Copy(png, Path.Combine(shots, "look_" + nm + ".png"), true);
    var sub = Regex.Match(o, @"\[hull\] submerged=([\d.]+) wet=([\d.]+) tilt=([\d.]+)");
    // the karve is a Physics3D body with the hull-shape buoyancy (submerged = displaced / design volume, ~1 afloat): in the
    // water ≥ 98 % of the storm's frames (the sea-keeping section measures the same over 60 s), upright in calm seas
    bool storm = nm.Contains("storm");
    bool floats = sub.Success && double.Parse(sub.Groups[1].Value, num) is > 0.3 and < 2.5 && double.Parse(sub.Groups[2].Value, num) >= (storm ? 0.98 : 0.995)
                  && double.Parse(sub.Groups[3].Value, num) < (storm ? 50 : 15);
    Gate.Check($"look {nm,-12} renders, the exported ship floats", File.Exists(png) && floats,
        sub.Success ? $"mean displacement {sub.Groups[1].Value} × design, in the water {double.Parse(sub.Groups[2].Value, num) * 100:F0} % of frames, max tilt {sub.Groups[3].Value}°" : "(no hull report)");
}
if (Section("gl"))
{
    var png = RunOut(dll, "look_noon_gl", out _, "1600x900", "--scene", "noon", "--frames", "90", "--gl");
    File.Copy(png, Path.Combine(shots, "look_noon_gl.png"), true);
    Gate.Check("look noon renders on GL (CPU field)", File.Exists(png), "");
    var pw = RunOut(dll, "look_karve_wake_gl", out var ow, "1600x900", "--scene", "wake", "--ship", "karve", "--sea", "0.08", "--frames", "420", "--gl");
    if (File.Exists(pw)) File.Copy(pw, Path.Combine(shots, "look_karve_wake_gl.png"), true);
    Gate.Check("GL wakes (iWave in fragment passes) render", File.Exists(pw) && !ow.Contains("interaction field (fragment) unavailable"), ow.Contains("unavailable") ? "fragment path failed" : "");
}

// [bocean] WYRDMARK's surface.ts lighting on the engine ocean (painted ripples, soft foam light, two-lobe glitter — the surface
// lights itself: no engine light loop) renders on both backends; land culling: a view over land draws no patch and does no GPU work
if (Section("wm"))
{
    foreach (var be in new[] { "webgpu", "gl" })
    {
        var png = RunOut(dll, $"tslook_{be}", out var o, "1280x720", "--scene", "noon", "--tslook", "--frames", "60", "--" + be);
        bool ok = File.Exists(png) && !Regex.IsMatch(o, @"shader_failed=[1-9]");
        double lum = 0; int n = 0;
        if (ok) { var img = GateImage.Load(png); for (int y = img.Height / 2; y < img.Height; y += 8) for (int x = 0; x < img.Width; x += 8) { var (r, g, b) = img[x, y]; lum += (r + g + b) / 3.0; n++; } lum /= Math.Max(1, n); }
        if (be == "webgpu" && File.Exists(png)) File.Copy(png, Path.Combine(shots, "look_tslook.png"), true);
        Gate.Check($"{be,-6}: surface.ts look (self-lit, ripples, soft foam, glitter) renders", ok && lum is > 20 and < 240, ok ? $"mean level of the water half {lum:F0}" : (o.Length > 400 ? o[^400..] : o));
    }
    string[] land = { "--scene", "noon", "--nohull", "--cam", "-1000,150,-1000", "--look", "-1000,0,-1080", "--frames", "40", "--gate", "--webgpu" };
    RunOut(dll, "land_off", out var lo, "640x360", land);
    RunOut(dll, "land_on", out var ln, "640x360", land.Append("--landtest").ToArray());
    var mo = Regex.Matches(lo, @"\[ocean\] frame=\d+ (\{.*\})"); var mn = Regex.Matches(ln, @"\[ocean\] frame=\d+ (\{.*\})");
    if (mo.Count == 0 || mn.Count == 0) Gate.Check("land culling ran", false, (mo.Count == 0 ? lo : ln) is var t && t.Length > 400 ? t[^400..] : "");
    else
    {
        var so = System.Text.Json.JsonDocument.Parse(mo[^1].Groups[1].Value).RootElement; var sn = System.Text.Json.JsonDocument.Parse(mn[^1].Groups[1].Value).RootElement;
        int po = so.GetProperty("patches").GetInt32(), pn = sn.GetProperty("patches").GetInt32(), dc = sn.GetProperty("dryCulled").GetInt32();
        bool skipped = sn.GetProperty("gpuSkipped").GetBoolean();
        Gate.Check("a view over land draws no sea and does no ocean GPU work (OceanComponent.LandMap)", po > 0 && pn == 0 && dc > 0 && skipped,
            $"{po} patches without the land map, {pn} with it ({dc} culled as dry land), GPU work {(skipped ? "skipped" : "NOT skipped")}");
    }
    // [ocean4] the sea behind a 40 m ridge (OceanComponent.Occlusion): its patches are dropped, the water in front stays
    string[] ridge = { "--scene", "noon", "--nohull", "--noisland", "--ridgetest", "--cam", "-1300,8,-1000", "--look", "-900,4,-1000", "--frames", "40", "--gate", "--webgpu" };
    RunOut(dll, "ridge_occ", out var ro, "640x360", ridge);
    RunOut(dll, "ridge_noocc", out var rn, "640x360", ridge.Append("--noocc").ToArray());
    var m1 = Regex.Matches(ro, @"\[ocean\] frame=\d+ (\{.*\})"); var m2 = Regex.Matches(rn, @"\[ocean\] frame=\d+ (\{.*\})");
    if (m1.Count == 0 || m2.Count == 0) Gate.Check("ridge occlusion ran", false, (m1.Count == 0 ? ro : rn) is var t2 && t2.Length > 400 ? t2[^400..] : "");
    else
    {
        var a = System.Text.Json.JsonDocument.Parse(m1[^1].Groups[1].Value).RootElement; var b = System.Text.Json.JsonDocument.Parse(m2[^1].Groups[1].Value).RootElement;
        int pa = a.GetProperty("patches").GetInt32(), pb = b.GetProperty("patches").GetInt32(), hid = a.GetProperty("hidden").GetInt32(), hidB = b.GetProperty("hidden").GetInt32();
        Gate.Check("the sea behind a ridge is not drawn; the water before it is (OceanComponent.Occlusion)", hid > 0 && pa > 0 && pa < pb && hidB == 0,
            FormattableString.Invariant($"{pa} patches drawn ({hid} hidden behind the ridge, horizon built in {a.GetProperty("horizonMs").GetDouble():F2} ms) vs {pb} without occlusion"));
    }
}

// TransparentAfterResolve with WYRDMARK's post (TAA, GTAO in the world pass after the opaque lane, the froxel fog): the
// resolve-first order keeps the multisampled path's picture, and GTAO still darkens the opaque world (not lost to the resolve)
if (Section("tar"))
foreach (var be in new[] { "webgpu", "gl" })
{
    string[] Args(bool tar, bool ao) => new[] { "--scene", "noon", "--nohull", "--post", "--cam", "150,10,45", "--look", "180,3,0", "--frames", "60", "--" + be }.Concat(tar ? Array.Empty<string>() : new[] { "--notar" }).Concat(ao ? Array.Empty<string>() : new[] { "--noao" }).ToArray();
    var pTa = RunOut(dll, $"tar_{be}_ao", out var o1, "1280x720", Args(true, true));
    var pMa = RunOut(dll, $"msaa_{be}_ao", out var o2, "1280x720", Args(false, true));
    var pTn = RunOut(dll, $"tar_{be}_noao", out var o3, "1280x720", Args(true, false));
    var pMn = RunOut(dll, $"msaa_{be}_noao", out var o4, "1280x720", Args(false, false));
    if (!(File.Exists(pTa) && File.Exists(pMa) && File.Exists(pTn) && File.Exists(pMn)))
    {
        var bad = !File.Exists(pTa) ? o1 : !File.Exists(pMa) ? o2 : !File.Exists(pTn) ? o3 : o4;
        Gate.Check($"{be}: TransparentAfterResolve with TAA + GTAO + froxel fog renders", false, bad.Length > 600 ? bad[^600..] : bad); continue;
    }
    if (be == "webgpu") File.Copy(pTa, Path.Combine(shots, "tar_post_webgpu.png"), true);
    var (ta, ma, tn, mn) = (GateImage.Load(pTa), GateImage.Load(pMa), GateImage.Load(pTn), GateImage.Load(pMn));
    static double Mad(GateImage a, GateImage b, bool topHalf = false)
    {
        double s = 0; int n = 0;
        for (int y = 0; y < (topHalf ? a.Height / 2 : a.Height); y += 2) for (int x = 0; x < a.Width; x += 2)
        { var (r1, g1, b1) = a[x, y]; var (r2, g2, b2) = b[x, y]; s += (Math.Abs(r1 - r2) + Math.Abs(g1 - g2) + Math.Abs(b1 - b2)) / 3.0; n++; }
        return s / n;
    }
    double same = Mad(ta, ma);
    // GTAO's darkening where it acts (the pixels the multisampled path's GTAO changes by > 1.5 levels: the rock's foot, its
    // shading): the same there with the transparent lane after the resolve
    double dT = 0, dM = 0; int nMask = 0;
    for (int y = 0; y < ma.Height; y++) for (int x = 0; x < ma.Width; x++)
    {
        static double L((int r, int g, int b) c) => (c.r + c.g + c.b) / 3.0;
        double m = L(mn[x, y]) - L(ma[x, y]);
        if (m <= 1.5) continue;
        nMask++; dM += m; dT += L(tn[x, y]) - L(ta[x, y]);
    }
    Gate.Check($"{be,-6}: TransparentAfterResolve with TAA + GTAO + froxel fog = the multisampled path (mean |Δ| < 1.5 levels)", same < 1.5,
        FormattableString.Invariant($"mean |Δ| {same:F2} levels (only the transparent lane's edges are single-sampled)"));
    Gate.Check($"{be,-6}: GTAO composites before the transparent lane after the resolve too (its darkening within 20 % of the multisampled path's)",
        nMask > 400 && Math.Abs(dT - dM) <= 0.2 * dM, FormattableString.Invariant($"where GTAO acts ({nMask} px): {dT / Math.Max(1, nMask):F2} levels darker with it, {dM / Math.Max(1, nMask):F2} without"));
}

Gate.Info("costs (1600×900, 4× MSAA, the transparent lane after the resolve; the machine is shared: the ocean's draw from GPU timers around it in separate processes, features from in-process A/B blocks of uniform toggles)");
var lane = new Dictionary<string, (double ocean, double opaque)>();
if (Section("cost"))
foreach (var be in (Environment.GetEnvironmentVariable("OCEAN_GATE_BACKENDS") ?? "webgpu,gl").Split(','))
{
    RunOut(dll, $"bench_{be}", out var on, "1600x900", "--scene", "noon", "--ocbench", "60", "--frames", "240", "--" + be, "--nohull", be == "webgpu" ? "--computetime" : "--gate");
    RunOut(dll, $"bench_{be}_off", out var off, "1600x900", "--scene", "noon", "--ocbench", "60", "--frames", "240", "--" + be, "--nohull", "--noocean");
    var a = Regex.Match(on, @"\[bench\] ocean.*").Value; var b = Regex.Match(off, @"\[bench\] ocean.*").Value;
    if (a.Length == 0 || b.Length == 0) { var bad = a.Length == 0 ? on : off; Gate.Check($"{be} bench ran ({(a.Length == 0 ? "with" : "without")} the ocean)", false, bad.Length > 600 ? bad[^600..] : bad); continue; }
    Gate.Info($"{be,-6}: ocean update's own allocations {V(a, "oceanUpdateAllocB"):F0} B/frame; wake field {V(a, "interactionMs"):F3} ms, wave field {V(a, "fieldMs"):F3} ms (GL upload {V(a, "glUploadMs"):F3}, mips {V(a, "glMipMs"):F3}) (last frame)");
    RunOut(dll, $"alloc_{be}", out var an, "1600x900", "--scene", "noon", "--ocbench", "60", "--frames", "240", "--" + be, "--nohull", "--notiming");
    RunOut(dll, $"alloc_{be}_off", out var af, "1600x900", "--scene", "noon", "--ocbench", "60", "--frames", "240", "--" + be, "--nohull", "--notiming", "--noocean");
    var an1 = Regex.Match(an, @"\[bench\] ocean.*").Value; var af1 = Regex.Match(af, @"\[bench\] ocean.*").Value;
    Gate.Info($"{be,-6}: main-thread ocean update {V(a, "cpuUpdateMs"):F3} ms (CDLOD {V(a, "selectMs"):F3}), wave eval {V(a, "waveEvalMs"):F2} ms on its thread, {V(a, "patches"):F0} patches / {V(a, "tris") / 1000:F0}k tris; frame GPU {V(a, "frameGpuMs"):F2} ms with the ocean vs {V(b, "frameGpuMs"):F2} ms without (separate processes)"
        + (be == "webgpu" ? $"; FFT compute pass {V(a, "computeGpuMs"):F3} ms GPU" : ""));
    // the ocean's draw: GPU timers around the world renderer's lanes (the ocean is the noon scene's only transparent draw),
    // with and without TransparentAfterResolve; the opaque island's lane as the contention reference of the same process
    foreach (var tar in new[] { true, false })
    {
        extraEnv["BDV_GPUTIME"] = "3"; extraEnv["BDV_GPUTIME_FRAMES"] = "60";
        var largs = new List<string> { "--scene", "noon", "--" + be, "--nohull", "--frames", "200" };
        if (!tar) largs.Add("--notar");
        RunOut(dll, $"lanes_{be}_{(tar ? "tar" : "msaa")}", out var lo, "1600x900", largs.ToArray());
        extraEnv.Clear();
        var oc = Regex.Matches(lo, @"\[gputime\]\s+([\d.]+) ms/frame.*world: transparent").Select(m => double.Parse(m.Groups[1].Value, num)).ToList();
        var op = Regex.Matches(lo, @"\[gputime\]\s+([\d.]+) ms/frame.*world: opaque singles").Select(m => double.Parse(m.Groups[1].Value, num)).ToList();
        if (oc.Count == 0 || op.Count == 0) { Gate.Info($"{be} lanes ({(tar ? "after resolve" : "in the MSAA pass")}): no result"); continue; }
        lane[$"{be}_{tar}"] = (oc.Min(), op.Min());
        Gate.Info($"{be,-6}: the ocean's draw {(tar ? "after the resolve " : "in the MSAA pass ")} {oc.Min():F2} ms (best block; blocks {string.Join(" / ", oc.Select(x => x.ToString("F2", num)))}), the opaque island {op.Min():F2} ms");
    }
    foreach (var flag in be == "webgpu" ? new[] { "ssr", "wakes", "vcr", "pcss" } : new[] { "ssr" })
    {
        RunOut(dll, $"ab_{be}_{flag}", out var ab, "1600x900", "--scene", "noon", "--ab", "40", "--abflag", flag, "--frames", "520", "--" + be, "--nohull");
        var l = Regex.Match(ab, @"\[ab\][^\n]*").Value;
        if (l.Length == 0) { Gate.Info($"{be} A/B {flag}: no result"); continue; }
        Gate.Info($"{be,-6}: GPU cost of {(flag == "pcss" ? "fast shadow filter vs PCSS on the water" : flag),-16} {V(l, "delta"):F2} ms (frame {V(l, "gpuA"):F2} vs {V(l, "gpuB"):F2} ms)");
    }
    if (be == "webgpu")
    {
        extraEnv["BDV_PIPE_ALLOC"] = "1";
        RunOut(dll, "bench_webgpu_alloc", out var al, "1600x900", "--scene", "noon", "--ocbench", "60", "--frames", "160", "--webgpu", "--nohull");
        extraEnv.Clear();
        foreach (var l in al.Split('\n').Where(l => l.Contains("alloc", StringComparison.OrdinalIgnoreCase) && !l.Contains("[bench]")).Distinct().Take(8)) Gate.Info("  " + l.Trim());
    }
    // the main thread's own CPU time (its thread clock); the wall time adds the scheduler's share under load and any wait for
    // the wave thread (MaxLag: the offscreen bench's fixed-dt clock runs faster than real time on a loaded machine)
    Gate.Check($"{be} ocean main-thread CPU < 1 ms (thread CPU time)", V(a, "cpuThreadMs") < 1.0,
        $"{V(a, "cpuThreadMs"):F3} ms CPU, {V(a, "cpuUpdateMs"):F3} ms wall, {V(a, "waveWaits"):F0} waits for the wave thread in {V(a, "frames"):F0} frames" + (be == "gl" ? $" (last frame's field upload {V(a, "glUploadMs"):F3} ms + mips {V(a, "glMipMs"):F3} ms wall: pixel-unpack-buffer streamed)" : ""));
    if (an1.Length > 0 && af1.Length > 0)
        Gate.Check($"{be} the ocean adds no per-frame allocations (no GPU timers)", V(an1, "allocBytesPerFrame") - V(af1, "allocBytesPerFrame") < 64 && V(an1, "oceanUpdateAllocB") < 64,
            $"{V(an1, "allocBytesPerFrame"):F0} vs {V(af1, "allocBytesPerFrame"):F0} B/frame; the ocean update itself {V(an1, "oceanUpdateAllocB"):F0} B");
}
if (lane.TryGetValue("webgpu_True", out var lw) && lane.TryGetValue("gl_True", out var lg))
{
    // contention differs between processes: compare each backend's ocean against its own opaque island lane
    double rw = lw.ocean / Math.Max(0.05, lw.opaque), rg = lg.ocean / Math.Max(0.05, lg.opaque);
    Gate.Check("WebGPU's ocean draw costs no more than GL's (each against its own process's island lane, ±15 %)", rw <= rg * 1.15,
        $"WebGPU {rw:F1}× the island ({lw.ocean:F2} ms), GL {rg:F1}× ({lg.ocean:F2} ms)");
    if (lane.TryGetValue("webgpu_False", out var lm))
    {
        double rm = lm.ocean / Math.Max(0.05, lm.opaque);
        Gate.Check("WebGPU: the transparent lane after the resolve makes the ocean cheaper (each against its own process's island)", rw < rm,
            $"{rw:F1}× the island ({lw.ocean:F2} ms) vs {rm:F1}× ({lm.ocean:F2} ms) in the MSAA pass");
    }
}

return Gate.Report("OCEAN PASS", "OCEAN FAIL");

// ── helpers ──
[System.Runtime.InteropServices.DllImport("libc", EntryPoint = "getloadavg")] static extern int GetLoadAvg(double[] loadavg, int nelem);
static string Build(string sketch)
{
    var psi = new ProcessStartInfo("dotnet") { WorkingDirectory = Gate.Root, RedirectStandardOutput = true, RedirectStandardError = true };
    psi.ArgumentList.Add("build"); psi.ArgumentList.Add(sketch); psi.ArgumentList.Add("-c"); psi.ArgumentList.Add("Release");
    using var p = Process.Start(psi)!;
    var o = p.StandardOutput.ReadToEndAsync(); var e = p.StandardError.ReadToEndAsync();
    p.WaitForExit();
    var m = Regex.Match(o.Result, @"-> (.+\.dll)\s*$", RegexOptions.Multiline | RegexOptions.RightToLeft);
    if (p.ExitCode != 0 || !m.Success) { Console.Error.WriteLine($"  gate: building {sketch} failed:\n{o.Result}{e.Result}"); Environment.Exit(1); }
    return m.Groups[1].Value.Trim();
}

string RunOut(string dll, string name, out string output, string size, params string[] args)
{
    string png = Path.Combine(tmp, name + ".png");
    if (File.Exists(png)) File.Delete(png);
    var psi = new ProcessStartInfo("dotnet") { WorkingDirectory = Gate.Root, RedirectStandardOutput = true, RedirectStandardError = true };
    psi.Environment["BDV_FIXED_DT"] = "0.016667";
    psi.Environment["BDV_HIDDEN"] = "1";
    psi.Environment.Remove("BDV_BACKEND");
    foreach (var kv in extraEnv) psi.Environment[kv.Key] = kv.Value;
    psi.ArgumentList.Add(dll);
    foreach (var a in args) psi.ArgumentList.Add(a);
    foreach (var a in new[] { "--shot", png, "--size", size, "--nostats", "--offscreen", "--dpr", "1" }) psi.ArgumentList.Add(a);
    using var p = Process.Start(psi)!;
    var o = p.StandardOutput.ReadToEndAsync(); var e = p.StandardError.ReadToEndAsync();
    if (!p.WaitForExit(Gate.TimeoutSeconds * 1000)) { try { p.Kill(true); } catch { } output = "timeout"; return png; }
    output = o.Result + e.Result;
    return png;
}


/// <summary>[wyrdmark-ocean] The karve sailing WYRDMARK's way (sailing/ship.ts forces(): hull drag c1/c2, keel clat, the sail at its
/// centre of effort with its side push, a rudder holding the course) on the engine ocean's CPU waves, in Physics3D (Jolt).</summary>
static class SeaKeeping
{
    public sealed class Result
    {
        public string Model = ""; public float S, Heading; public double T0;
        public int Frames, Airborne; public float LongestAir, MaxTilt, RollRms, PitchRms, HeaveRms, Speed; public bool Capsized; public int CrewLost; public double StepMs;
        public float AirFrac => Airborne / (float)Math.Max(1, Frames);
        public string LostHow = "";
        public override string ToString() => FormattableString.Invariant($"{Model,-5} S {S:F2} t0 {T0,3:F0} heading {Heading,3:F0}°: in the water {100 - AirFrac * 100:F1} % (longest out {LongestAir:F2} s), max tilt {MaxTilt:F1}°, roll rms {RollRms:F1}°, pitch rms {PitchRms:F1}°, heave rms {HeaveRms:F2} m/s, {Speed:F1} m/s" ) + (CrewLost >= 0 ? $", crew lost {CrewLost}/4{LostHow}" : "");
    }

    // WYRDMARK sailing/defs.ts karve
    const float Mass = 1800, C1 = 0.08f, C2 = 0.012f, Clat = 1.6f, Vmax = 8f, DeckY = 0.5f, Turn = 0.45f;
    static readonly Vector3 SailCe = new(0, DeckY + (7.0f - DeckY - 4.3f * 0.5f) * 0.32f, 0.45f);

    public static void Run(string dir)
    {
        var glb = Directory.Exists(dir) ? Directory.GetFiles(dir, "karve.*.glb").FirstOrDefault() : null;
        if (glb == null) { Gate.Check("sea-keeping: the exported karve hull is in sketches/assets/wyrdmark-ships/pieces", false, dir); return; }
        var pos = GlbPositions(glb);
        var hull = OpenHull.FromMesh(pos, new OpenHullOptions { DeckY = DeckY, MaxHullY = 2.6f, Sections = 12, Mass = Mass, Draft = 0.42f, FullDepth = 0.85f });
        // both models sail at ship.ts's design mass (the hull-shape model scales its volumes to float it at the design draft: the
        // same accelerations as at the displaced mass in real water — mass and water scale together — and ship.ts's collisions /
        // crew weight relative to the hull stay WYRDMARK's)
        ShapeHull = hull; ShapeMass = Mass;
        var hs = hull.Sections!;
        Gate.Info(FormattableString.Invariant($"karve: {Path.GetFileName(glb)} ({pos.Length} vertices): {hs.Count} sections, the mesh displaces {hs.DesignVolume / hs.VolumeScale:F2} m³ at the design draft 0.42 = {hull.DisplacedMass / 1000:F2} t of water against ship.ts's design mass {Mass / 1000:F2} t (volume scale {hs.VolumeScale:F2}), {hull.Length:F1} × {hull.Beam:F2} m"));
        // still water: the design draft, level
        foreach (var shape in new[] { true, false })
        {
            using var w = new PhysicsWorld3D(new Physics3DSettings { Threads = 2 });
            w.Water = new FlatWater(0);
            var ship = Ship(w, hull, shape, new Vector3(0, 0.1f, 0), Quaternion.Identity);
            for (int i = 0; i < 900; i++) w.Step(1 / 60f);
            var p = w.GetPosition(ship); float tilt = Tilt(w.GetRotation(ship));
            Gate.Check($"{(shape ? "hull-shape" : "probe (ship.ts)")} model: the karve floats at its design draft, level", MathF.Abs(-p.Y - 0.42f) < 0.04f && tilt < 1.5f,
                FormattableString.Invariant($"waterline at mesh y {-p.Y:F3} (design 0.42), tilt {tilt:F2}°"));
        }
        // exploration: OCEAN_SK_VARIANTS="addedMass:dampingRatio:crossFlowDrag;…" runs the hull-shape model only, prints, no checks
        if (Environment.GetEnvironmentVariable("OCEAN_SK_CREWPROBE") == "1") { CrewProbe(hull); return; }
        if (Environment.GetEnvironmentVariable("OCEAN_SK_VARIANTS") is string vars)
        {
            var sl = (Environment.GetEnvironmentVariable("OCEAN_SK_S") ?? "0.2,0.5,0.85,1.05").Split(',').Select(x => float.Parse(x, CultureInfo.InvariantCulture)).ToArray();
            foreach (var cfg in (Environment.GetEnvironmentVariable("OCEAN_SK_CONFIGS") ?? "").Split(';'))
            foreach (var v in vars.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                Cfg = cfg.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(kv => kv.Split('=')).ToDictionary(kv => kv[0], kv => kv[1]);
                if (cfg.Length > 0) Gate.Info($"config {cfg}");
                var f = v.Split(':').Select(x => float.Parse(x, CultureInfo.InvariantCulture)).ToArray();
                Variant = (f[0], f[1], f[2], f.Length > 3 ? f[3] : 0.2f);
                Gate.Info($"variant addedMass {f[0]} dampingRatio {f[1]} crossFlowDrag {f[2]} rollDamping {Variant.zr}");
                foreach (var S in sl)
                    foreach (var t0 in Environment.GetEnvironmentVariable("OCEAN_SK_T0") is string t0s ? t0s.Split(',').Select(x => double.Parse(x, CultureInfo.InvariantCulture)).ToArray() : S > 0.8f ? new[] { 30.0, 330.0 } : new[] { 30.0 })
                    {
                        using var wv = new OceanWaves(7) { Async = false };
                        foreach (var hd in (Environment.GetEnvironmentVariable("OCEAN_SK_HD") ?? "0,45,90").Split(',').Select(x => float.Parse(x, CultureInfo.InvariantCulture)))
                            Gate.Info($"  t0 {t0,3:F0} " + Sail(wv, hull, true, S, hd, crew: hd == 45f, t0: t0));
                    }
            }
            return;
        }
        var res = new List<Result>();
        foreach (var S in new[] { 0.2f, 0.5f, 0.85f, 1.05f })
            // the storms twice: two stretches of the same sea (wave clock 30 s and 330 s) — capsizes and flights are rare events
            foreach (var t0 in S > 0.8f ? new[] { 30.0, 330.0 } : new[] { 30.0 })
            {
                using var waves = new OceanWaves(7) { Async = false };   // (one per sea state: the spectrum is applied at once)
                foreach (var hd in new[] { 0f, 45f, 90f })
                    foreach (var shape in new[] { true, false })
                    {
                        var r = Sail(waves, hull, shape, S, hd, crew: hd == 45f, t0: t0);
                        res.Add(r);
                        Gate.Info("  " + r);
                    }
            }
        // thresholds (the karve, 10.6 m, 1.8 t): S 0.85 is an 8 m significant-height sea with near-breaking crests — a hull bridging
        // a sharp crest may unload completely for a moment as it passes amidships, but never fly (≤ 1 % of frames, no episode over
        // 0.35 s: a longer one is a ballistic hop); no knock-down past 50° up to S 0.85, never past 90° (capsize) in the S 1.05
        // sea storm (WYRDMARK's sea_storm weather: S 0.96–1.03, 11.7 m significant height); a standing crew stays aboard
        foreach (var r in res.Where(r => r.Model == "shape"))
        {
            var pm = res.First(q => q.Model == "probe" && q.S == r.S && q.Heading == r.Heading && q.T0 == r.T0);
            if (r.S is > 0.8f and < 0.9f)
                Gate.Check(FormattableString.Invariant($"storm S {r.S:F2} (t0 {r.T0:F0}), heading {r.Heading:F0}° off the waves: the karve stays in the water"), r.AirFrac <= 0.01f && r.LongestAir <= 0.35f,
                    FormattableString.Invariant($"out of the water {r.AirFrac * 100:F1} % of frames (≤ 1 %), longest {r.LongestAir:F2} s (≤ 0.35 s); the probe (ship.ts) model: {pm.AirFrac * 100:F1} %, longest {pm.LongestAir:F2} s"));
            float lim = r.S > 1f ? 90 : 50;
            Gate.Check(FormattableString.Invariant($"S {r.S:F2} (t0 {r.T0:F0}), heading {r.Heading:F0}°: no capsize{(r.S > 1f ? "" : ", no knock-down")} (max tilt < {lim:F0}°)"), !r.Capsized && r.MaxTilt < lim,
                FormattableString.Invariant($"max tilt {r.MaxTilt:F1}°; the probe model: {pm.MaxTilt:F1}°{(pm.Capsized ? " (capsized)" : "")}"));
            if (r.CrewLost >= 0 && r.S < 1f) Gate.Check(FormattableString.Invariant($"S {r.S:F2} (t0 {r.T0:F0}): the crew stays aboard (4 standing on the floor boards, 60 s)"), r.CrewLost == 0, $"lost {r.CrewLost}{r.LostHow}");
            if (r.CrewLost >= 0 && r.S > 1f) Gate.Info(FormattableString.Invariant($"S {r.S:F2} sea storm: standing crew lost {r.CrewLost}/4{r.LostHow}"));
        }
        // ship.ts feel in calm and moderate seas: the speed close to the probe model's on the same sea (checked); roll / pitch
        // (what the camera shows) reported — the sailing port decides that feel with the user (the probe model is a stiff,
        // underdamped spring on its probes: it rolls about twice as much on this sea); heave reported only
        foreach (var S in new[] { 0.2f, 0.5f })
            foreach (var hd in new[] { 0f, 45f, 90f })
            {
                var a = res.First(q => q.Model == "shape" && q.S == S && q.Heading == hd); var b = res.First(q => q.Model == "probe" && q.S == S && q.Heading == hd);
                static bool Near(float x, float y, float tol, float floor) => MathF.Abs(x - y) <= MathF.Max(floor, tol * MathF.Max(x, y));
                Gate.Check(FormattableString.Invariant($"S {S:F2}, heading {hd:F0}°: sails at ship.ts's speed (within 20 % of the probe model)"), Near(a.Speed, b.Speed, 0.2f, 0.3f),
                    FormattableString.Invariant($"{a.Speed:F1} vs {b.Speed:F1} m/s"));
                Gate.Info(FormattableString.Invariant($"  feel (for the sailing port): roll rms {a.RollRms:F1}° vs ship.ts's {b.RollRms:F1}°, pitch {a.PitchRms:F1}° vs {b.PitchRms:F1}°, heave {a.HeaveRms:F2} vs {b.HeaveRms:F2} m/s{(Near(a.RollRms, b.RollRms, 0.45f, 0.8f) && Near(a.PitchRms, b.PitchRms, 0.45f, 0.8f) ? "" : " (beyond 45 %)")}"));
            }
        double stepMs = res.Where(r => r.Model == "shape").Average(r => r.StepMs);
        Gate.Info(FormattableString.Invariant($"hull-shape buoyancy + Jolt step with the karve: {stepMs:F3} ms per 60 Hz step (wave evaluation excluded)"));
    }

    static (float am, float zeta, float cd, float zr) Variant = (0.4f, 0.3f, 0.8f, 0.3f);
    // (exploration) the A/B knobs: OCEAN_SK_<NAME> or, in variants mode, one entry of OCEAN_SK_CONFIGS="AWLIM=0.5,HFK=0;…"
    static Dictionary<string, string> Cfg = new();
    static string? Opt(string name) => Cfg.TryGetValue(name, out var v) ? v : Environment.GetEnvironmentVariable("OCEAN_SK_" + name);
    static OpenHull ShapeHull = null!;
    static float ShapeMass = Mass;

    /// <summary>[exploration] Where does a standing crew drift on the sailing karve: flat water, then the FFT sea.</summary>
    static void CrewProbe(OpenHull hull)
    {
        foreach (var (name, S) in new[] { ("flat water", -1f), ("sea 0.2", 0.2f), ("sea 0.5", 0.5f) })
            foreach (var sail in new[] { false, true })
            {
                using var waves = new OceanWaves(7) { Async = false };
                if (S >= 0) waves.Sea.CopyFrom(OceanSeaState.FromSeaState(S, 0.6f));
                waves.Evaluate(30);
                using var w = new PhysicsWorld3D(new Physics3DSettings { Threads = 2, Deterministic = true });
                w.Water = S < 0 ? new FlatWater(0) : new OceanWater(waves) { ClockOffset = 30 };
                var rot = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2 - (0.6f + MathF.PI / 4));
                var ship = Ship(w, hull, true, new Vector3(0, -0.4f, 0), rot);
                var crew = new List<PhysicsCharacter>(); var l0 = new List<Vector3>();
                float maxDrift = 0; string firstSlip = "";
                for (int i = 0; i < 60 * 40; i++)
                {
                    if (S >= 0 && i % 2 == 0) waves.Evaluate(30 + w.Time);
                    if (i == 120)
                        foreach (var lp in new[] { new Vector3(0.45f, 0.62f, 1.5f), new Vector3(-0.45f, 0.62f, 0.5f), new Vector3(0.45f, 0.62f, -0.8f), new Vector3(-0.45f, 0.62f, -2.2f) })
                        { crew.Add(w.CreateCharacter(new CharacterDesc(), w.GetPosition(ship) + Vector3.Transform(lp, w.GetRotation(ship)))); }
                    if (sail) Forces(w, ship, true, new Vector3(MathF.Cos(0.6f), 0, MathF.Sin(0.6f)), 0.7f, new Vector3(MathF.Cos(0.6f + MathF.PI / 4), 0, MathF.Sin(0.6f + MathF.PI / 4)), 1 / 60f);
                    foreach (var c in crew) c.Move(Vector3.Zero);
                    w.Step(1 / 60f);
                    if (i == 180) foreach (var c in crew) l0.Add(Vector3.Transform(c.Position - w.GetPosition(ship), Quaternion.Conjugate(w.GetRotation(ship))));
                    if (i > 180)
                        for (int k = 0; k < crew.Count; k++)
                        {
                            var lp = Vector3.Transform(crew[k].Position - w.GetPosition(ship), Quaternion.Conjugate(w.GetRotation(ship)));
                            float d = new Vector2(lp.X - l0[k].X, lp.Z - l0[k].Z).Length();
                            if (d > 0.3f && firstSlip.Length == 0) firstSlip = FormattableString.Invariant($" first slip > 0.3 m: crew {k} at {(i - 180) / 60f:F1} s, grounded {crew[k].Grounded}, ground {crew[k].Ground}, ship v {w.GetLinearVelocity(ship).Length():F1} m/s");
                            maxDrift = MathF.Max(maxDrift, d);
                        }
                }
                var fin = string.Join(" ", crew.Select((c, k) => { var lp = Vector3.Transform(c.Position - w.GetPosition(ship), Quaternion.Conjugate(w.GetRotation(ship))); return FormattableString.Invariant($"({lp.X:F2},{lp.Y:F2},{lp.Z:F2})"); }));
                Gate.Info(FormattableString.Invariant($"crew probe {name,-10} sailing {sail,-5}: max drift {maxDrift:F2} m; final local {fin}{firstSlip}"));
            }
    }
    static BodyHandle Ship(PhysicsWorld3D w, OpenHull hull, bool shape, Vector3 at, Quaternion rot)
    {
        // ship.ts initPhysics(): Rapier's additional mass properties — box inertia × 1.5, roll × 1.6 more (len 10.6, beam 2.9, H = D + 0.5)
        float L = 10.6f, B = 2.9f, H = 1.15f + 0.5f, k = 1.5f;
        float m = shape ? ShapeMass : Mass;
        if (shape) hull = ShapeHull;
        var inertia = new Vector3(m / 12 * (H * H + L * L) * k, m / 12 * (B * B + L * L) * k, m / 12 * (B * B + H * H) * k * 1.6f);
        var ship = w.CreateBody(RigidBodyDesc.Dynamic(hull.Shape, at, rot, mass: m) with { AllowSleep = false, AngularDamping = 0.55f, LinearDamping = 0.02f, Inertia = inertia });
        var bdesc = shape ? hull.ShapeBuoyancy(drag: 0.015f, addedMass: Variant.am, dampingRatio: Variant.zeta, crossFlowDrag: Variant.cd, rollDamping: Variant.zr) : hull.Buoyancy(damping: 2.4f, drag: 0.06f, lateral: 0f, fullDepth: 0.85f);
        if (shape && Opt("HFK") is string hfk)   // (A/B: 0 = off, sway = across the hull only, or the surge share)
        { if (hfk == "0") bdesc.HorizontalFroudeKrylov = false; else bdesc.SurgeFroudeKrylov = hfk == "sway" ? 0 : float.Parse(hfk, CultureInfo.InvariantCulture); }
        if (shape && Opt("AWLIM") is string awl) bdesc.MaxWaterAcceleration = float.Parse(awl, CultureInfo.InvariantCulture);   // (A/B)
        if (shape && Opt("ZETA") is string zt) bdesc.DampingRatio = float.Parse(zt, CultureInfo.InvariantCulture);   // (A/B)
        w.SetBuoyancy(ship, bdesc);
        return ship;
    }

    static float Tilt(Quaternion q) => MathF.Acos(Math.Clamp(Vector3.Transform(Vector3.UnitY, q).Y, -1, 1)) * 180 / MathF.PI;

    static float AngleFactor(float th) => th <= MathF.PI / 2 ? 1 - 0.22f * (th / (MathF.PI / 2)) : MathF.Max(0, 0.78f * (1 - MathF.Pow((th - MathF.PI / 2) / (MathF.PI * 0.3f), 2)));

    public static Result Sail(OceanWaves waves, OpenHull hull, bool shape, float S, float headingDeg, bool crew, float seconds = 60, float warm = 10, double t0 = 30)
    {
        const float dt = 1 / 60f;
        float windAng = 0.6f;
        waves.Sea.CopyFrom(OceanSeaState.FromSeaState(S, windAng));
        waves.Evaluate(t0);
        using var w = new PhysicsWorld3D(new Physics3DSettings { Threads = 2, Deterministic = true });
        var water = new OceanWater(waves) { ClockOffset = t0 };
        w.Water = water;
        // heading: headingDeg off the direction the waves (and the wind) travel
        float a = windAng + headingDeg * MathF.PI / 180f;
        var hdir = new Vector3(MathF.Cos(a), 0, MathF.Sin(a));
        var rot = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2 - a);
        var start = new Vector3(0, 0, 0);
        waves.Sample(start.X, start.Z, out var s0);
        var ship = Ship(w, hull, shape, new Vector3(start.X, s0.Height - 0.42f, start.Z), rot);
        var wind = new Vector3(MathF.Cos(windAng), 0, MathF.Sin(windAng));
        float ws = MathF.Min(1.15f, 0.55f + 0.7f * S);
        var crewList = new List<PhysicsCharacter>();
        var r = new Result { Model = shape ? "shape" : "probe", S = S, Heading = headingDeg, T0 = t0, CrewLost = crew ? 0 : -1 };
        int n = (int)((seconds + warm) / dt), nWarm = (int)(warm / dt);
        float air = 0; double sr = 0, sp = 0, sh = 0, ssp = 0; long tk = 0; int nt = 0;
        int mask0 = waves.DebugCascadeMask;
        if (shape && Opt("MASK") is string msk) waves.DebugCascadeMask = int.Parse(msk);   // (A/B: the cascades the hull feels)
        var lost = new bool[4];
        var dg = Environment.GetEnvironmentVariable("OCEAN_SK_DIAG")?.Split(',');
        bool diag = shape && dg is { Length: 3 } && float.Parse(dg[0], CultureInfo.InvariantCulture) == S && float.Parse(dg[1], CultureInfo.InvariantCulture) == headingDeg && double.Parse(dg[2], CultureInfo.InvariantCulture) == t0;
        var hist = new string[32];
        bool crewDiag = Environment.GetEnvironmentVariable("OCEAN_SK_CREWDIAG") == "1";
        var chist = new string[4, 40];
        for (int i = 0; i < n; i++)
        {
            double tw = t0 + w.Time;
            if (i % 2 == 0) waves.Evaluate(tw);
            if (crew && crewList.Count == 0 && i >= 60 && Tilt(w.GetRotation(ship)) < 8)   // (on a level deck: a spawn on a heeled one falls)
                foreach (var lp in new[] { new Vector3(0.45f, 0.62f, 1.5f), new Vector3(-0.45f, 0.62f, 0.5f), new Vector3(0.45f, 0.62f, -0.8f), new Vector3(-0.45f, 0.62f, -2.2f) })
                {
                    // boarding a moving deck: the crew starts with the deck's velocity there (a spawn at rest drops behind a ship
                    // sailing 5–8 m/s before its feet touch the floor boards)
                    var sp0 = w.GetPosition(ship) + Vector3.Transform(lp, w.GetRotation(ship));
                    var ch = w.CreateCharacter(new CharacterDesc(), sp0);
                    ch.AddImpulse(w.GetPointVelocity(ship, sp0));
                    crewList.Add(ch);
                }
            Forces(w, ship, shape, wind, ws, hdir, dt, water);
            foreach (var c in crewList) c.Move(Vector3.Zero);
            long q0 = Stopwatch.GetTimestamp();
            w.Step(dt);
            tk += Stopwatch.GetTimestamp() - q0; nt++;
            if (i < nWarm) continue;
            var q = w.GetRotation(ship);
            var ex = Vector3.Transform(Vector3.UnitX, q); var ez = Vector3.Transform(Vector3.UnitZ, q);
            float tilt = Tilt(q), roll = MathF.Asin(Math.Clamp(ex.Y, -1, 1)) * 180 / MathF.PI, pitch = MathF.Asin(Math.Clamp(ez.Y, -1, 1)) * 180 / MathF.PI;
            r.Frames++;
            bool out_ = w.GetSubmerged(ship) <= 0;
            if (diag)   // (OCEAN_SK_DIAG=S,heading,t0: what the water and the hull do around each flight)
            {
                var cp = w.GetCenterOfMass(ship); var cv = w.GetLinearVelocity(ship);
                water.Sample(cp, w.Time, out var ws0);
                hist[i % hist.Length] = FormattableString.Invariant($"t {i * dt - warm,6:F2} sub {w.GetSubmerged(ship):F2} com-water {cp.Y - ws0.Height,5:F2} vy {cv.Y,5:F2} water vy {ws0.Velocity.Y,5:F2} ay {ws0.Acceleration.Y,6:F2} slope {MathF.Sqrt(1 - ws0.Normal.Y * ws0.Normal.Y) / ws0.Normal.Y:F2} aer {ws0.Aeration:F2} roll {roll,6:F1} vlat {Vector3.Dot(cv, ex),5:F2} wlat {Vector3.Dot(ws0.Velocity, ex),5:F2}");
                if (out_ && air == 0) { Console.WriteLine("    -- flight"); for (int k = 24; k >= 1; k -= 3) if (i - k >= 0 && hist[(i - k) % hist.Length] != null) Console.WriteLine("      " + hist[(i - k) % hist.Length]); }
                if (out_ || air > 0) Console.WriteLine("    * " + hist[i % hist.Length]);
            }
            if (out_) { r.Airborne++; air += dt; r.LongestAir = MathF.Max(r.LongestAir, air); } else air = 0;
            r.MaxTilt = MathF.Max(r.MaxTilt, tilt);
            if (Vector3.Transform(Vector3.UnitY, q).Y < 0) r.Capsized = true;
            var v = w.GetLinearVelocity(ship);
            sr += roll * roll; sp += pitch * pitch; sh += v.Y * v.Y; ssp += new Vector2(v.X, v.Z).Length();
            for (int k = 0; k < crewList.Count; k++)
            {
                var lp = Vector3.Transform(crewList[k].Position - w.GetPosition(ship), Quaternion.Conjugate(q));
                if (crewDiag) chist[k, i % 40] = FormattableString.Invariant($"t {i * dt - warm,6:F2} local ({lp.X,5:F2}, {lp.Y,5:F2}, {lp.Z,5:F2}) grounded {(crewList[k].Grounded ? 1 : 0)} steep {(crewList[k].OnSteepGround ? 1 : 0)} onChar {(crewList[k].OnCharacter ? 1 : 0)} ground {(crewList[k].Ground == ship ? "ship" : crewList[k].Ground.Raw == 0xFFFFFFFF ? "none" : "other")} mode {crewList[k].Mode} tilt {tilt,4:F0} roll {roll,5:F1} pitch {pitch,5:F1} sub {w.GetSubmerged(ship):F2} v ({crewList[k].Velocity.X:F1},{crewList[k].Velocity.Y:F1},{crewList[k].Velocity.Z:F1})");
                if (lp.Y < DeckY - 0.4f || MathF.Abs(lp.X) > 1.7f || MathF.Abs(lp.Z) > 5.6f)
                {
                    if (crewDiag && !lost[k]) { Console.WriteLine($"    -- crew {k} lost"); for (int j = 39; j >= 0; j -= 2) if (i - j >= 0 && chist[k, (i - j) % 40] != null) Console.WriteLine("      " + chist[k, (i - j) % 40]); }
                    if (!lost[k]) r.LostHow += FormattableString.Invariant($" [{(MathF.Abs(lp.X) > 1.7f ? "overboard" : MathF.Abs(lp.Z) > 5.6f ? "off an end" : "through the floor")} at {i * dt - warm:F1} s, tilt {tilt:F0}°, local ({lp.X:F1}, {lp.Y:F1}, {lp.Z:F1})]");
                    lost[k] = true;
                }
            }
        }
        waves.DebugCascadeMask = mask0;
        r.RollRms = (float)Math.Sqrt(sr / r.Frames); r.PitchRms = (float)Math.Sqrt(sp / r.Frames); r.HeaveRms = (float)Math.Sqrt(sh / r.Frames); r.Speed = (float)(ssp / r.Frames);
        if (crew) r.CrewLost = lost.Count(x => x);
        r.StepMs = tk * 1000.0 / Stopwatch.Frequency / nt;
        return r;
    }

    /// <summary>ship.ts forces() (no current, full sail, the course held by the rudder).</summary>
    static void Forces(PhysicsWorld3D w, BodyHandle b, bool shape, Vector3 windTo, float ws, Vector3 course, float dt, IWaterSurface? water = null)
    {
        float Mass = w.GetMass(b);   // (ship.ts: every force × the ship's mass)
        float sub = w.GetSubmerged(b);
        float wet = shape ? MathF.Min(1, sub) : MathF.Min(1, MathF.Min(1, sub * 2.4f) * 1.5f);
        var q = w.GetRotation(b);
        var f = Vector3.Transform(Vector3.UnitZ, q); f.Y = 0; f = f.LengthSquared() < 1e-6f ? Vector3.UnitZ : Vector3.Normalize(f);
        var l = new Vector3(f.Z, 0, -f.X);
        var lv = w.GetLinearVelocity(b);
        var pos = w.GetPosition(b);
        // ship.ts: hull drag and keel act relative to the water (ocean.flowAt: the waves' orbital velocity + currents), × wet
        if (water != null && water.Sample(pos, w.Time, out var ws0) && ws0.Wet) lv -= new Vector3(ws0.Velocity.X, 0, ws0.Velocity.Z) * wet;
        float vf = Vector3.Dot(lv, f), vl = Vector3.Dot(lv, l);
        w.AddForce(b, f * (-Mass * (C1 * vf + C2 * vf * MathF.Abs(vf)) * wet));
        w.AddForce(b, l * (-Mass * Clat * vl * wet), pos + Vector3.Transform(new Vector3(0, 0.1f, 0), q));
        float wx = Vector3.Dot(windTo, l), wz = Vector3.Dot(windTo, f);
        float th = MathF.Abs(MathF.Atan2(wx, wz));
        float vt = Vmax * AngleFactor(th) * ws;
        if (wet > 0.05f && vt > 0)
        {
            var ce = pos + Vector3.Transform(SailCe, q);
            w.AddForce(b, f * (Mass * (C1 * vt + C2 * vt * vt) * wet), ce);
            w.AddForce(b, l * (Mass * 0.2f * ws * MathF.Sin(th) * MathF.Sign(wx) * wet), ce);
        }
        // the helmsman holds the course (ship.ts: rudder → yaw-rate controller)
        float err = MathF.Atan2(Vector3.Cross(f, course).Y, Vector3.Dot(f, course));
        float rudder = Math.Clamp(-err * 2f, -1, 1);
        float eff = MathF.Min(1, 0.22f + MathF.Abs(vf) / (Vmax * 0.45f));
        float wT = -rudder * Turn * eff * MathF.Max(0.2f, wet);
        float Iy = Mass * (10.6f * 10.6f + 2.9f * 2.9f) / 12f * 1.5f;   // (ship.ts this.I.y)
        float ty = Iy * (wT - w.GetAngularVelocity(b).Y) * MathF.Min(1, 2.6f * dt) * (wet > 0.05f ? 1 : 0.1f);
        w.AddAngularImpulse(b, new Vector3(0, ty, 0));
    }

    /// <summary>Every POSITION of every primitive in a GLB (float VEC3 accessors; the exported pieces have no node transforms).</summary>
    public static Vector3[] GlbPositions(string path)
    {
        var b = File.ReadAllBytes(path);
        int jl = BitConverter.ToInt32(b, 12);
        var j = System.Text.Json.JsonDocument.Parse(new ReadOnlyMemory<byte>(b, 20, jl)).RootElement;
        int bin = 20 + jl + 8;
        var list = new List<Vector3>();
        foreach (var mesh in j.GetProperty("meshes").EnumerateArray())
            foreach (var prim in mesh.GetProperty("primitives").EnumerateArray())
            {
                var acc = j.GetProperty("accessors")[prim.GetProperty("attributes").GetProperty("POSITION").GetInt32()];
                var bv = j.GetProperty("bufferViews")[acc.GetProperty("bufferView").GetInt32()];
                int off = bin + (bv.TryGetProperty("byteOffset", out var bo) ? bo.GetInt32() : 0) + (acc.TryGetProperty("byteOffset", out var ao) ? ao.GetInt32() : 0);
                int stride = bv.TryGetProperty("byteStride", out var st) ? st.GetInt32() : 12, count = acc.GetProperty("count").GetInt32();
                for (int i = 0; i < count; i++) list.Add(new Vector3(BitConverter.ToSingle(b, off + i * stride), BitConverter.ToSingle(b, off + i * stride + 4), BitConverter.ToSingle(b, off + i * stride + 8)));
            }
        return list.ToArray();
    }
}
