#:project GateKit/GateKit.csproj
// tsnet gate: the TypeScript → C# compiler (tools/tsnet) and its runtime (src/BdvEngine.WebCompat/Js).
//
//   dotnet run tools/check_tsnet.cs                 (from the repo root; needs Node ≥ 22 on PATH)
//   dotnet run tools/check_tsnet.cs -- --quick      (differential suite only, no Netherreign proof)
//
// Part 1 — differential suite: every tools/tsnet/tests/*.ts runs in Node and compiled through tsnet → C# (Roslyn,
//          in memory); the console output must be byte-identical (tools/tsnet/test.mjs). Plus the subset rule:
//          every tools/tsnet/tests/unsupported/*.ts must be refused with an error at its file:line.
// Part 2 — real code: Netherreign's simulation (≈100 modules), staged headless, runs 10 game days in Node and as
//          compiled C#; the traces (every log line + per-hour state digests, RNG counts, entity ids) must match
//          (tools/tsnet/proof/netherreign/run.mjs). Skipped when the Netherreign sources are not present.
using System.Diagnostics;
using GateKit;

Gate.TimeoutSeconds = 1800;
bool quick = args.Contains("--quick");
string root = Gate.Root;

(int Code, string Out) Node(params string[] a)
{
    var psi = new ProcessStartInfo("node") { WorkingDirectory = root, RedirectStandardOutput = true, RedirectStandardError = true };
    foreach (var x in a) psi.ArgumentList.Add(x);
    using var p = Process.Start(psi)!;
    var o = p.StandardOutput.ReadToEndAsync();
    var e = p.StandardError.ReadToEndAsync();
    if (!p.WaitForExit(Gate.TimeoutSeconds * 1000)) { try { p.Kill(true); } catch { } return (-1, "timeout"); }
    return (p.ExitCode, o.Result + e.Result);
}

Console.WriteLine("tsnet gate — part 1: differential suite (Node vs compiled C#)");
var (code, output) = Node("tools/tsnet/test.mjs");
var fails = output.Split('\n').Where(l => l.StartsWith("FAIL ")).ToList();
foreach (var f in fails.Take(20)) Gate.Info(f);
int pass = Gate.Int(output, @"TSNET TESTS: (\d+)/\d+ passed");
int total = Gate.Int(output, @"TSNET TESTS: \d+/(\d+) passed");
Gate.Check("differential tests identical", code == 0 && pass == total && total >= 250, $"{pass}/{total} byte-identical");
foreach (var f in output.Split('\n').Where(l => l.StartsWith("UNSUPPORTED-CONSTRUCT FAIL")).Take(10)) Gate.Info(f);
int uok = Gate.Int(output, @"TSNET UNSUPPORTED-CONSTRUCT TESTS: (\d+)/\d+");
int utot = Gate.Int(output, @"TSNET UNSUPPORTED-CONSTRUCT TESTS: \d+/(\d+)");
Gate.Check("unsupported constructs refused with file:line errors", utot > 0 && uok == utot, $"{uok}/{utot} (tools/tsnet/tests/unsupported)");
var fb = Gate.Text(output, @"tsnet report: ([^\n]*)") ?? "";
Gate.Info("compile report: " + fb);

if (!quick)
{
    Console.WriteLine();
    Console.WriteLine("tsnet gate — part 2: Netherreign simulation (Node vs compiled C#)");
    var src = Environment.GetEnvironmentVariable("NETHERREIGN_SRC") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Desktop/Work/bdv-architect/netherreign/src");
    if (!Directory.Exists(src)) Gate.Info($"skipped: no Netherreign sources at {src} (set NETHERREIGN_SRC)");
    else
    {
        var (c2, o2) = Node("tools/tsnet/proof/netherreign/run.mjs", "--days", "10");
        foreach (var l in o2.Split('\n').Where(l => l.StartsWith("node:") || l.StartsWith("C#:") || l.StartsWith("tsnet:") || l.StartsWith("staged"))) Gate.Info(l.Trim());
        Gate.Check("Netherreign traces identical", c2 == 0 && Gate.Has(o2, "NETHERREIGN TRACES IDENTICAL"), Gate.Text(o2, @"(NETHERREIGN TRACES [^\n]*)") ?? o2.Split('\n').FirstOrDefault(l => l.Contains("DIFFER")) ?? "no verdict");
    }
}
return Gate.Report("TSNET PASS", "TSNET FAIL");
