#:project GateKit/GateKit.csproj
// Standard project model gate (AGENTS.md "Making a game (the standard project model)").
//
//   dotnet run tools/check_standard.cs                       (from the repo root; headless; ~3-6 min)
//   dotnet run tools/check_standard.cs -- --shots <dir>      also copy the Starter/template screenshots there
//
// 1. In-process semantics (sketches/standard_test.cs): lifecycle order (enter/ready/process/physics/input/exit),
//    pause modes, edit mode, unique names and paths, exports round-trip (save → load → save identical, only
//    non-defaults), signals from scene files (relative + absolute paths) and code (one-shot, deferred, disconnect,
//    introspection), nested scenes with overrides (export, child keys, added children), editing the source scene
//    updates every instance and keeps overrides/connections/node references, revert/unpack, resources (load, cache,
//    duplicate, hot reload in place, save), autoload order, the input map, layers, inspectables.
// 2. tools/bdv new → build → validate → run → screenshot, for each template (topdown, 3d, 2d).
// 3. src/Examples/Starter: build, validate (every scene save-stable), then --autoplay plays 30 s of game time through
//    the input map and must print STARTER PASS; the final frame must show the world and the HUD.
using System.Diagnostics;
using System.Text.RegularExpressions;
using GateKit;

Gate.TimeoutSeconds = 900;
var root = Gate.Root;
var cli = Environment.GetCommandLineArgs();
string? shotsDir = null;
for (int i = 0; i < cli.Length - 1; i++) if (cli[i] == "--shots") shotsDir = cli[i + 1];
var tmp = Path.Combine(Path.GetTempPath(), $"bdv-standard-gate-{Environment.ProcessId}");
Directory.CreateDirectory(tmp);
var bdv = Path.Combine(root, "tools", "bdv");
var sw = Stopwatch.StartNew();

(int Code, string Output) Run(string exe, string cwd, params string[] args)
{
    var psi = new ProcessStartInfo(exe) { WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true };
    foreach (var a in args) psi.ArgumentList.Add(a);
    using var p = Process.Start(psi)!;
    var o = p.StandardOutput.ReadToEndAsync();
    var e = p.StandardError.ReadToEndAsync();
    if (!p.WaitForExit(Gate.TimeoutSeconds * 1000))
    {
        try { p.Kill(entireProcessTree: true); } catch { }
        return (-1, o.Result + e.Result + "\n(timed out)");
    }
    return (p.ExitCode, o.Result + e.Result);
}

string Tail(string s, int n = 6) => string.Join(" | ", s.Split('\n').Where(l => l.Trim().Length > 0 && !l.StartsWith("GL_")).TakeLast(n));

bool LooksRendered(string png, out string detail)
{
    if (!File.Exists(png)) { detail = "no PNG"; return false; }
    var img = GateImage.Load(png);
    var body = img.Crop(0, 0.12f, 1, 1);
    double mean = body.MeanBrightness(), spread = body.ChannelSpread();
    detail = $"{img.Width}x{img.Height} mean {mean:0} colour {spread:0.0}";
    return mean > 12 && mean < 240 && spread > 6;
}

// ── 1. in-process semantics ───────────────────────────────────────────────────────────────────
Console.WriteLine("standard gate — 1. semantics (sketches/standard_test.cs)");
var t0 = sw.Elapsed;
var selfTest = Gate.RunSketch("sketches/standard_test.cs", "--shot", Path.Combine(tmp, "std.png"), "--size", "320x180", "--nostats");
int checks = 0;
foreach (Match m in Regex.Matches(selfTest, @"^CHECK (\S+) (ok|FAIL)(.*)$", RegexOptions.Multiline))
{
    checks++;
    Gate.Check(m.Groups[1].Value, m.Groups[2].Value == "ok", m.Groups[3].Value.Trim());
}
Gate.Check("semantics: verdict", Gate.Has(selfTest, "STANDARD_TEST PASS") && checks >= 60, $"{checks} checks, {(sw.Elapsed - t0).TotalSeconds:0}s");
if (checks == 0) Console.WriteLine(Tail(selfTest, 30));

// ── 2. bdv new → build → validate → run → screenshot ───────────────────────────────────────────
Gate.Blank();
Console.WriteLine("standard gate — 2. tools/bdv new → build → validate → run");
foreach (var template in new[] { "topdown", "3d", "2d" })
{
    t0 = sw.Elapsed;
    var name = $"Gate{char.ToUpper(template[0])}{template[1..]}";
    var (code, outp) = Run(bdv, tmp, "new", name, "--template", template, "--dir", tmp);
    var dir = Path.Combine(tmp, name);
    Gate.Check($"new {template}: created", code == 0 && File.Exists(Path.Combine(dir, "project.json")) && File.Exists(Path.Combine(dir, "AGENTS.md")), Tail(outp, 1));
    (code, outp) = Run("dotnet", dir, "build", "-v", "q", "--nologo");
    Gate.Check($"new {template}: builds", code == 0, code == 0 ? "" : Tail(outp, 4));
    if (code != 0) continue;
    (code, outp) = Run("dotnet", dir, "run", "--no-build", "--", "--validate", "--offscreen", "--size", "320x180");
    Gate.Check($"new {template}: validates", code == 0 && Gate.Has(outp, "VALIDATE PASS"), Tail(outp, 1));
    var png = Path.Combine(tmp, $"template_{template}.png");
    (code, outp) = Run("dotnet", dir, "run", "--no-build", "--", "--shot", png, "--frames", "40", "--size", "1280x720", "--nostats", "--fixed-dt", "0.0166667");
    bool rendered = LooksRendered(png, out var detail);
    Gate.Check($"new {template}: runs + renders", code == 0 && rendered && !Regex.IsMatch(outp, @"Exception|\[scene\]|\[res\]|\[export\]|\[input\]"), $"{detail}, {(sw.Elapsed - t0).TotalSeconds:0}s");
    if (shotsDir != null && File.Exists(png)) { Directory.CreateDirectory(shotsDir); File.Copy(png, Path.Combine(shotsDir, $"template_{template}.png"), true); }
}
// script/scene/resource templates
{
    var dir = Path.Combine(tmp, "GateTopdown");
    var a = Run(bdv, dir, "new-script", ".", "Turret");
    var b = Run(bdv, dir, "new-scene", ".", "turret", "--script", "Turret");
    var c = Run(bdv, dir, "new-resource", ".", "TurretStats", "heavy");
    var build = Run("dotnet", dir, "build", "-v", "q", "--nologo");
    var val = Run("dotnet", dir, "run", "--no-build", "--", "--validate", "--offscreen", "--size", "320x180");
    Gate.Check("new-script/new-scene/new-resource", a.Code == 0 && b.Code == 0 && c.Code == 0 && build.Code == 0 && Gate.Has(val.Output, "VALIDATE PASS"),
               Tail(val.Output, 1));
}

// ── 3. the Starter game ────────────────────────────────────────────────────────────────────────
Gate.Blank();
Console.WriteLine("standard gate — 3. src/Examples/Starter");
var starter = Path.Combine(root, "src", "Examples", "Starter");
t0 = sw.Elapsed;
var sb = Run("dotnet", starter, "build", "-v", "q", "--nologo");
Gate.Check("starter: builds", sb.Code == 0, sb.Code == 0 ? $"{(sw.Elapsed - t0).TotalSeconds:0}s" : Tail(sb.Output, 4));
if (sb.Code == 0)
{
    var sv = Run("dotnet", starter, "run", "--no-build", "--", "--validate", "--offscreen", "--size", "320x180");
    Gate.Check("starter: validates (save-stable)", sv.Code == 0 && Gate.Has(sv.Output, "VALIDATE PASS") && Gate.Has(sv.Output, "save-stable"), Tail(sv.Output, 1));
    t0 = sw.Elapsed;
    var png = Path.Combine(tmp, "starter_autoplay.png");
    var sp = Run("dotnet", starter, "run", "--no-build", "--", "--autoplay", "--shot", png, "--frames", "1870", "--fixed-dt", "0.0166667", "--nostats");
    var verdict = Gate.Text(sp.Output, @"(STARTER (PASS|FAIL)[^\n]*)") ?? Tail(sp.Output, 3);
    Gate.Check("starter: plays 30 s (autoplay)", sp.Code == 0 && Gate.Has(sp.Output, "STARTER PASS") && !Gate.Has(sp.Output, "Exception"),
               $"{verdict.Trim()} ({(sw.Elapsed - t0).TotalSeconds:0}s)");
    bool rendered = LooksRendered(png, out var detail);
    var hud = File.Exists(png) ? GateImage.Load(png).Crop(0.01f, 0.02f, 0.2f, 0.11f) : null;   // the HP panel, top-left
    Gate.Check("starter: frame shows world + HUD", rendered && hud != null && hud.MeanBrightness() < 90, detail);
    if (shotsDir != null && File.Exists(png)) File.Copy(png, Path.Combine(shotsDir, "starter_autoplay.png"), true);
}

Console.WriteLine($"\n  total {sw.Elapsed.TotalSeconds:0}s");
try { Directory.Delete(tmp, true); } catch { }
return Gate.Report("STANDARD PASS", "STANDARD FAIL");
