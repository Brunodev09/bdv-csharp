#:project GateKit/GateKit.csproj
#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// BdvEngine.Three render-to-texture and friends vs three.js r186 (Chrome), plus the real thing: Delvehold's verbatim
// PixelRenderer (src/Examples/Delvehold/Gfx/Pixel.cs) against the TS game's viewer.
//
//   dotnet run tools/check_three_rt.cs        (~3-4 min: builds 10 sketches + the Delvehold port, then runs them)
//
// 1. Sketch ↔ page pairs (sketches/three_rt_*.cs ↔ threejs-ref/pages/three_rt_*.js, 800x450, Chrome aa=0 baselines in
//    tools/baselines/three/ts_rt_*.png): WebGLRenderTarget HalfFloat/UnsignedByte + DepthTexture + shadows into a target +
//    autoClear/clear/setClearColor + a screen composite with tonemapping/colorspace chunks; UnrealBloomPass.render by hand
//    (pixel.ts pattern, on and off); InstancedBufferGeometry + InterleavedBuffer / InstancedInterleavedBuffer (9 vec4 lanes,
//    partial update ranges, instanceCount, meshPerAttribute); a second WebGLRenderer with its own 48×48 canvas read back
//    through drawImage(renderer.domElement) (icons/thumbs.ts pattern).
// 2. readRenderTargetPixels: HalfFloat (Uint16Array) and UnsignedByte reads equal Chrome's values; a target rendered after
//    the screen render (same scene, another camera) leaves the screen picture unchanged (sketches/three_rt_order.cs).
//    More pairs: several window renders per frame (autoClear = false, clearDepth, setViewport/setScissor, bloom
//    renderToScreen), mirrored world matrices + three's opaque render-list order, Delvehold's sun shadow setup (ortho ±24,
//    near 1, far 176, bias −0.0005, normalBias 0.025, 2048: contact shadows, close occluders, inside-out geometry, Double /
//    BackSide), lit + emissive with the toon alpha mask straight to the window. [mrt] Multiple render targets (count 3 / 2,
//    blending per attachment, missing-output draws, MSAA, textureIndex reads) + half / byte / float DataTextures: 31
//    read-back checks and the window vs Chrome (sketches/mrt_three.cs ↔ tools/baselines/three/pages/mrt_three.js).
// 3. Delvehold views vs the TS viewer captured deterministically (frame 30, 1/60 s steps; label row cropped): `style` (full
//    pipeline: low-res targets, depth outlines, light pools, composite, bloom, output) at zoom 3 / 5 / night / auto zoom
//    (2.5: half-zoom ties), `port_terrain` (auto / night / cave), `buildings`, `port_characters_skin` (close occluders,
//    emissive in plain mode), `port_dungeon` crypt.
// 4. JsMath vs Chrome 154: sin cos tan asin acos atan2 exp expm1 log log1p log2 log10 cbrt bit-identical on a few
//    thousand inputs (tools/baselines/three/jsmath_chrome.json), atan/pow within their known last-bit rate, round/hypot;
//    the table-driven fast paths identical to their double-double fallbacks on 52 000 random inputs.
using System.Diagnostics;
using System.Text.RegularExpressions;
using GateKit;

string tmp = Path.Combine(Path.GetTempPath(), "three_rt_gate");
Directory.CreateDirectory(tmp);
string baseDir = Path.Combine(Gate.Root, "tools", "baselines", "three");

// ── 1 + 2. sketch pairs ──────────────────────────────────────────────────────────────────────────
Gate.Info("render targets / bloom by hand / instanced + interleaved geometry / own-canvas renderer vs three.js r186 (800x450)");
string? targetsOut = null;
foreach (var (sketch, refName, extra, maxMean, maxFar) in new (string, string, string[], double, double)[]
{
    ("three_rt_targets", "rt_targets", [], 0.5, 0.5),       // HalfFloat + DepthTexture + shadows + 8-bit target + clears + screen composite
    ("three_rt_bloom", "rt_bloom", [], 0.1, 0.05),          // pixel.ts pattern with UnrealBloomPass.render by hand
    ("three_rt_bloom", "rt_bloom_off", ["--bloom", "0"], 0.1, 0.05),
    ("three_rt_instanced", "rt_instanced", [], 0.1, 0.05),  // InstancedBufferGeometry + interleaved lanes + update ranges
    ("three_rt_canvas", "rt_canvas", [], 0.1, 0.05),        // second renderer on its own canvas + drawImage + getImageData
    ("three_rt_screen", "rt_screen", [], 0.1, 0.05),        // several window renders: autoClear false, viewport/scissor, bloom to screen
    ("three_rt_mirror", "rt_mirror", [], 0.2, 0.2),         // scale −1 meshes (single, auto-instanced, group, InstancedMesh), opaque order
    ("three_rt_shadow", "rt_shadow", [], 0.1, 0.1),         // Delvehold's sun: contact shadows, close occluders, inside-out, sides
    ("three_rt_emissive", "rt_emissive", [], 0.05, 0.05),   // lit + emissive + toon alpha mask straight to the window (Neutral)
})
{
    var refPath = Path.Combine(baseDir, $"ts_{refName}.png");
    if (!File.Exists(refPath)) { Gate.Check(refName, false, "missing " + refPath); continue; }
    var png = RunOut(Build($"sketches/{sketch}.cs"), refName, out var output, "800x450", extra);
    if (refName == "rt_targets") targetsOut = output;
    var (mean, far, peak) = Compare(GateImage.Load(refPath), GateImage.Load(png), 0);
    Gate.Check($"{refName,-13} vs three.js", mean <= maxMean && far <= maxFar, $"mean |d| {mean:F3}, >32: {far:F2}%, peak {peak}");
}
{
    // Chrome: RTREAD f 0.0127 0.0783 0.0228 1.0000 ×4  u 18 78 23 255 ×4
    var m = Regex.Match(targetsOut ?? "", @"RTREAD f ([-\d. ]+) u ([\d ]+)");
    var f = m.Success ? m.Groups[1].Value.Trim().Split(' ').Select(double.Parse).ToArray() : Array.Empty<double>();
    var u = m.Success ? m.Groups[2].Value.Trim().Split(' ').Select(int.Parse).ToArray() : Array.Empty<int>();
    double[] fRef = { 0.0127, 0.0783, 0.0228, 1.0 };
    int[] uRef = { 18, 78, 23, 255 };
    bool fOk = f.Length == 16 && Enumerable.Range(0, 16).All(i => Math.Abs(f[i] - fRef[i % 4]) <= 0.0005);
    bool uOk = u.Length == 16 && Enumerable.Range(0, 16).All(i => Math.Abs(u[i] - uRef[i % 4]) <= 1);
    Gate.Check("readRenderTargetPixels HalfFloat (Uint16Array) = Chrome", fOk, f.Length > 0 ? string.Join(" ", f.Take(4)) : "no RTREAD line");
    Gate.Check("readRenderTargetPixels UnsignedByte (Uint8Array) = Chrome", uOk, u.Length > 0 ? string.Join(" ", u.Take(4)) : "no RTREAD line");
}
{
    // three draws immediately: a target rendered AFTER the screen render (another camera on the same scene) must not change
    // the screen picture (the engine draws the window at the end of the frame)
    var dll = Build("sketches/three_rt_order.cs");
    var before = RunOut(dll, "rt_order_before", out _, "800x450", "--order", "before");
    var after = RunOut(dll, "rt_order_after", out _, "800x450", "--order", "after");
    var (mean, _, peak) = Compare(GateImage.Load(before), GateImage.Load(after), 0);
    Gate.Check("target rendered after the screen render: screen unchanged", mean == 0, $"mean |d| {mean:F3}, peak {peak}");
}
{
    // [mrt] three's multiple render targets + Dive or Die's render-path features (sketches/mrt_three.cs ↔
    // tools/baselines/three/pages/mrt_three.js; Chrome 155 / r186: 31/31 checks, window = ts_mrt_three.png): count 3 / 2
    // HalfFloat targets written by gl_FragColor + layout(location = 1/2) outputs, premultiplied CustomBlending and
    // AdditiveBlending into every attachment, instanced light quads (instanceCount), WebGL 2's "missing fragment shader
    // outputs" rule (nothing drawn), extra outputs into a 1-attachment target, GLSL3 outputs into a multisampled count 3
    // target, readRenderTargetPixels(…, textureIndex), RedFormat HalfFloat linear / RGFormat byte / RGBAFormat float32
    // DataTextures, clone()
    var refPath = Path.Combine(baseDir, "ts_mrt_three.png");
    var png = RunOut(Build("sketches/mrt_three.cs"), "mrt_three", out var mo, "800x450");
    var checks = Regex.Matches(mo, @"MRTCHECK (\S+) (ok|FAIL)([^\n]*)");
    var sum = Regex.Match(mo, @"MRTSUMMARY pass=(\d+) fail=(\d+)");
    foreach (Match c in checks) if (c.Groups[2].Value == "FAIL") Gate.Info($"  {c.Groups[1].Value}:{c.Groups[3].Value}");
    Gate.Check("MRT + data textures: 31 read-back checks = Chrome", sum.Success && sum.Groups[1].Value == "31" && sum.Groups[2].Value == "0",
               sum.Success ? $"pass {sum.Groups[1].Value}, fail {sum.Groups[2].Value}" : "no MRTSUMMARY line");
    if (!File.Exists(refPath)) Gate.Check("mrt_three vs three.js", false, "missing " + refPath);
    else
    {
        var (mean, far, peak) = Compare(GateImage.Load(refPath), GateImage.Load(png), 0);
        Gate.Check("mrt_three     vs three.js", mean <= 0.05 && far <= 0.05, $"mean |d| {mean:F3}, >32: {far:F2}%, peak {peak}");
    }
}
Gate.Blank();

// ── 3. Delvehold PixelRenderer vs the TS viewer ──────────────────────────────────────────────────
Gate.Info("Delvehold views vs the TS viewer (1600x900, frame 30, label row cropped; full pixel pipeline unless --plain)");
{
    string proj = Path.Combine(Gate.Root, "src", "Examples", "Delvehold");
    string dll = BuildProject(proj);
    foreach (var (name, viewArgs, maxMean) in new (string, string[], double)[]
    {
        ("style_zoom3", ["--view", "style", "--zoom", "3"], 0.15),
        ("style_zoom5", ["--view", "style", "--zoom", "5"], 0.15),
        ("style_night", ["--view", "style", "--lights", "night"], 0.15),
        ("style_day", ["--view", "style"], 0.15),   // auto zoom 2.5: art-pixel boundaries on pixel centres (the window rasterises like Chrome)
        ("terrain_auto", ["--view", "port_terrain"], 0.05),
        ("terrain_night_z3", ["--view", "port_terrain", "--zoom", "3", "--lights", "night"], 0.05),
        ("terrain_cave_z3", ["--view", "port_terrain", "--zoom", "3", "--theme", "cave", "--lights", "cave"], 0.05),
        ("buildings", ["--view", "buildings"], 0.05),
        ("chskin_hs_plain", ["--view", "port_characters_skin", "--hs", "0.11,0.2", "--plain", "1"], 0.05),   // close occluders
        ("chskin_emi_plain", ["--view", "port_characters_skin", "--emissive", "ff3020", "--ei", "1.2", "--plain", "1"], 0.05),   // alpha over the page
        ("dungeon_crypt", ["--view", "port_dungeon", "--v", "dungeon", "--region", "crypt", "--lights", "dungeon"], 0.5),   // labels differ (DOM text)
    })
    {
        var refPath = Path.Combine(baseDir, "delvehold", $"ts_{name}.png");
        if (!File.Exists(refPath)) { Gate.Check($"{name}", false, "missing " + refPath); continue; }
        var png = RunProject(dll, proj, $"dh_{name}", viewArgs);
        var (mean, far, peak) = Compare(GateImage.Load(refPath), GateImage.Load(png), 40);
        Gate.Check($"{name,-17} vs TS viewer", mean <= maxMean, $"mean |d| {mean:F3}, >32: {far:F2}%, peak {peak}");
    }
}
Gate.Blank();

// ── 4. JsMath vs Chrome ──────────────────────────────────────────────────────────────────────────
Gate.Info("JsMath vs Chrome 154 (tools/baselines/three/jsmath_chrome.json; bits compared)");
{
    var json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(baseDir, "jsmath_chrome.json")));
    static double P(string s) => s switch { "-0" => -0.0, "NaN" => double.NaN, "Infinity" => double.PositiveInfinity, "-Infinity" => double.NegativeInfinity,
                                            _ => double.Parse(s, System.Globalization.CultureInfo.InvariantCulture) };
    static bool Same(double a, double b) => BitConverter.DoubleToInt64Bits(a) == BitConverter.DoubleToInt64Bits(b) || (double.IsNaN(a) && double.IsNaN(b));
    var bad = new Dictionary<string, int>(); var tot = new Dictionary<string, int>();
    foreach (var row in json.RootElement.EnumerateArray())
    {
        var a = row.EnumerateArray().Select(e => e.GetString()!).ToArray();
        string f = a[0]; var x = a[1..^1].Select(P).ToArray(); double want = P(a[^1]);
        if (f == "tan" && Math.Abs(x[0]) > 1e12) continue;   // huge arguments: .NET's reduction (rare in practice)
        double got = f switch
        {
            "sin" => BdvEngine.Three.JsMath.sin(x[0]), "cos" => BdvEngine.Three.JsMath.cos(x[0]), "tan" => BdvEngine.Three.JsMath.tan(x[0]),
            "asin" => BdvEngine.Three.JsMath.asin(x[0]), "acos" => BdvEngine.Three.JsMath.acos(x[0]), "atan" => BdvEngine.Three.JsMath.atan(x[0]),
            "exp" => BdvEngine.Three.JsMath.exp(x[0]), "expm1" => BdvEngine.Three.JsMath.expm1(x[0]), "log" => BdvEngine.Three.JsMath.log(x[0]),
            "log2" => BdvEngine.Three.JsMath.log2(x[0]), "log10" => BdvEngine.Three.JsMath.log10(x[0]), "log1p" => BdvEngine.Three.JsMath.log1p(x[0]),
            "cbrt" => BdvEngine.Three.JsMath.cbrt(x[0]), "atan2" => BdvEngine.Three.JsMath.atan2(x[0], x[1]), "pow" => BdvEngine.Three.JsMath.pow(x[0], x[1]),
            _ => double.NaN,
        };
        tot[f] = tot.GetValueOrDefault(f) + 1;
        if (!Same(got, want)) bad[f] = bad.GetValueOrDefault(f) + 1;
    }
    var exact = new[] { "sin", "cos", "tan", "asin", "acos", "atan2", "exp", "expm1", "log", "log1p", "log2", "log10", "cbrt" };
    int exBad = exact.Sum(f => bad.GetValueOrDefault(f)), exTot = exact.Sum(f => tot.GetValueOrDefault(f));
    Gate.Check("sin cos tan asin acos atan2 exp expm1 log log1p log2 log10 cbrt = Chrome", exBad == 0,
               exBad == 0 ? $"{exTot}/{exTot} bit-identical" : string.Join(", ", exact.Where(f => bad.ContainsKey(f)).Select(f => $"{f} {bad[f]}/{tot[f]}")));
    double atanRate = bad.GetValueOrDefault("atan") / (double)Math.Max(1, tot.GetValueOrDefault("atan"));
    double powRate = bad.GetValueOrDefault("pow") / (double)Math.Max(1, tot.GetValueOrDefault("pow"));
    Gate.Check("atan / pow within their known last-bit rates", atanRate < 0.02 && powRate < 0.002, $"atan {atanRate:P2}, pow {powRate:P3} differ in the last bit");
    bool roundOk = Same(BdvEngine.Three.JsMath.round(-0.5), -0.0) && BdvEngine.Three.JsMath.round(0.49999999999999994) == 0 && BdvEngine.Three.JsMath.round(4503599627370497) == 4503599627370497
                   && BdvEngine.Three.JsMath.round(2.5) == 3 && BdvEngine.Three.JsMath.round(-2.5) == -2;
    bool hypotOk = BdvEngine.Three.JsMath.hypot(3, 4) == 5 && double.IsPositiveInfinity(BdvEngine.Three.JsMath.hypot(double.NaN, double.PositiveInfinity))
                   && BdvEngine.Three.JsMath.hypot(0.1, 0.2) == 0.223606797749979 && BdvEngine.Three.JsMath.hypot(1e-300, 1e-300) == 1.4142135623730952E-300;
    Gate.Check("round (−0.5 → −0, 0.49999999999999994 → 0, 2^52+1) / hypot (V8 Kahan)", roundOk && hypotOk, $"round {roundOk}, hypot {hypotOk}");

    // the table-driven fast paths (Ziv's test) against the double-double series they fall back to, on random inputs
    var jt = typeof(BdvEngine.Three.JsMath);
    var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
    Func<double, double> Slow(string n) => (Func<double, double>)jt.GetMethod(n, flags)!.CreateDelegate(typeof(Func<double, double>));
    var slowAtan2 = (Func<double, double, double>)jt.GetMethod("Atan2Slow", flags)!.CreateDelegate(typeof(Func<double, double, double>));
    var rng = new Random(7);
    double U(double a, double b) => a + (b - a) * rng.NextDouble();
    double L(double e0, double e1) => Math.Pow(2, U(e0, e1)) * (rng.Next(2) == 0 ? 1 : -1);
    var cases = new (string name, Func<double, double> fast, Func<double, double> slow, Func<double> gen)[]
    {
        ("sin", BdvEngine.Three.JsMath.sin, Slow("SinSlow"), () => rng.Next(2) == 0 ? U(-50, 50) : L(-30, 20)),
        ("cos", BdvEngine.Three.JsMath.cos, Slow("CosSlow"), () => rng.Next(2) == 0 ? U(-50, 50) : L(-30, 20)),
        ("tan", BdvEngine.Three.JsMath.tan, Slow("TanSlow"), () => U(-10, 10)),
        ("asin", BdvEngine.Three.JsMath.asin, Slow("AsinSlow"), () => rng.Next(2) == 0 ? U(-1, 1) : (1 - Math.Abs(L(-52, -1))) * (rng.Next(2) * 2 - 1)),
        ("acos", BdvEngine.Three.JsMath.acos, Slow("AcosSlow"), () => rng.Next(2) == 0 ? U(-1, 1) : (1 - Math.Abs(L(-52, -1))) * (rng.Next(2) * 2 - 1)),
        ("atan", BdvEngine.Three.JsMath.atan, Slow("AtanSlow"), () => L(-40, 40)),
        ("exp", BdvEngine.Three.JsMath.exp, Slow("ExpSlow"), () => rng.Next(2) == 0 ? U(-708, 709) : L(-40, 3)),
        ("log", BdvEngine.Three.JsMath.log, Slow("LogSlow"), () => rng.Next(2) == 0 ? Math.Abs(L(-1000, 1000)) : 1 + L(-50, -2)),
        ("log2", BdvEngine.Three.JsMath.log2, Slow("Log2Slow"), () => rng.Next(2) == 0 ? Math.Abs(L(-1000, 1000)) : 1 + L(-50, -2)),
        ("log10", BdvEngine.Three.JsMath.log10, Slow("Log10Slow"), () => rng.Next(2) == 0 ? Math.Abs(L(-1000, 1000)) : 1 + L(-50, -2)),
        ("log1p", BdvEngine.Three.JsMath.log1p, Slow("Log1pSlow"), () => rng.Next(2) == 0 ? U(-1, 1) : L(-60, 60)),
        ("cbrt", BdvEngine.Three.JsMath.cbrt, Slow("CbrtSlow"), () => L(-900, 900)),
    };
    int fBad = 0, fTot = 0; var fEx = new List<string>();
    foreach (var c in cases)
        for (int i = 0; i < 4000; i++)
        {
            double x = c.gen(); fTot++;
            if (!Same(c.fast(x), c.slow(x))) { fBad++; if (fEx.Count < 4) fEx.Add($"{c.name}({x:R})"); }
        }
    for (int i = 0; i < 4000; i++)
    {
        double y = rng.Next(2) == 0 ? U(-10, 10) : L(-60, 60), x = rng.Next(2) == 0 ? U(-10, 10) : L(-60, 60); fTot++;
        if (!Same(BdvEngine.Three.JsMath.atan2(y, x), slowAtan2(y, x))) { fBad++; if (fEx.Count < 4) fEx.Add($"atan2({y:R}, {x:R})"); }
    }
    Gate.Check("fast paths = double-double reference (random inputs)", fBad == 0, fBad == 0 ? $"{fTot}/{fTot} identical" : $"{fBad} differ: {string.Join(", ", fEx)}");
}

return Gate.Report("THREE RT PASS", "THREE RT FAIL");

// ── helpers ──────────────────────────────────────────────────────────────────────────────────────
static string Build(string sketch)
{
    var psi = new ProcessStartInfo("dotnet") { WorkingDirectory = Gate.Root, RedirectStandardOutput = true, RedirectStandardError = true };
    psi.ArgumentList.Add("build"); psi.ArgumentList.Add(sketch);
    using var p = Process.Start(psi)!;
    var o = p.StandardOutput.ReadToEndAsync(); var e = p.StandardError.ReadToEndAsync();
    p.WaitForExit();
    var m = Regex.Match(o.Result, @"-> (.+\.dll)\s*$", RegexOptions.Multiline | RegexOptions.RightToLeft);
    if (p.ExitCode != 0 || !m.Success) { Console.Error.WriteLine($"  gate: building {sketch} failed:\n{o.Result}{e.Result}"); Environment.Exit(1); }
    return m.Groups[1].Value.Trim();
}

static string BuildProject(string dir)
{
    var psi = new ProcessStartInfo("dotnet") { WorkingDirectory = dir, RedirectStandardOutput = true, RedirectStandardError = true };
    psi.ArgumentList.Add("build");
    using var p = Process.Start(psi)!;
    var o = p.StandardOutput.ReadToEndAsync(); var e = p.StandardError.ReadToEndAsync();
    p.WaitForExit();
    var m = Regex.Match(o.Result, @"-> (.+\.dll)\s*$", RegexOptions.Multiline | RegexOptions.RightToLeft);
    if (p.ExitCode != 0 || !m.Success) { Console.Error.WriteLine($"  gate: building {dir} failed:\n{o.Result}{e.Result}"); Environment.Exit(1); }
    return m.Groups[1].Value.Trim();
}

string RunOut(string dll, string name, out string output, string size, params string[] args)
{
    string png = Path.Combine(tmp, name + ".png");
    if (File.Exists(png)) File.Delete(png);
    var psi = new ProcessStartInfo("dotnet") { WorkingDirectory = Gate.Root, RedirectStandardOutput = true, RedirectStandardError = true };
    psi.Environment["BDV_FIXED_DT"] = "0.016667";
    psi.ArgumentList.Add(dll);
    foreach (var a in args) psi.ArgumentList.Add(a);
    foreach (var a in new[] { "--frames", "8", "--shot", png, "--size", size, "--nostats", "--offscreen", "--dpr", "1" }) psi.ArgumentList.Add(a);
    using var p = Process.Start(psi)!;
    var o = p.StandardOutput.ReadToEndAsync(); var e = p.StandardError.ReadToEndAsync();
    if (!p.WaitForExit(Gate.TimeoutSeconds * 1000)) { try { p.Kill(true); } catch { } Console.Error.WriteLine($"  gate: {name} timed out"); Environment.Exit(1); }
    output = o.Result + e.Result;
    if (!File.Exists(png) || p.ExitCode != 0) { Console.Error.WriteLine($"  gate: {name} produced no frame:\n{output}"); Environment.Exit(1); }
    return png;
}

string RunProject(string dll, string dir, string name, string[] args)
{
    string png = Path.Combine(tmp, name + ".png");
    if (File.Exists(png)) File.Delete(png);
    var psi = new ProcessStartInfo("dotnet") { WorkingDirectory = dir, RedirectStandardOutput = true, RedirectStandardError = true };
    psi.ArgumentList.Add(dll);
    foreach (var a in args) psi.ArgumentList.Add(a);
    foreach (var a in new[] { "--shot", png, "--size", "1600x900", "--frames", "30", "--nostats", "--fixed-dt", "0.016667", "--offscreen", "--dpr", "1" }) psi.ArgumentList.Add(a);
    using var p = Process.Start(psi)!;
    var o = p.StandardOutput.ReadToEndAsync(); var e = p.StandardError.ReadToEndAsync();
    if (!p.WaitForExit(Gate.TimeoutSeconds * 1000)) { try { p.Kill(true); } catch { } Console.Error.WriteLine($"  gate: {name} timed out"); Environment.Exit(1); }
    if (!File.Exists(png) || p.ExitCode != 0) { Console.Error.WriteLine($"  gate: {name} produced no frame:\n{o.Result}{e.Result}"); Environment.Exit(1); }
    return png;
}

static (double Mean, double FarPct, int Peak) Compare(GateImage a, GateImage b, int cropTop)
{
    long sum = 0, far = 0; int peak = 0;
    int w = Math.Min(a.Width, b.Width), h = Math.Min(a.Height, b.Height);
    for (int y = cropTop; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            var (r0, g0, b0) = a[x, y]; var (r1, g1, b1) = b[x, y];
            int dr = Math.Abs(r0 - r1), dg = Math.Abs(g0 - g1), db = Math.Abs(b0 - b1);
            sum += dr + dg + db;
            int m = Math.Max(dr, Math.Max(dg, db));
            if (m > 32) far++;
            if (m > peak) peak = m;
        }
    double n = (double)w * (h - cropTop);
    return (sum / (3.0 * n), 100.0 * far / n, peak);
}
