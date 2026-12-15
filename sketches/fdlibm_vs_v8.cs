#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// Bit-for-bit check of BdvEngine.WebAudio.Fdlibm / V8Math against V8's Math in node (and, with --chrome, headless
// Chrome), on a large random + edge-case sample per function. Also shows System.Math (the platform libm) for scale.
//   dotnet run sketches/fdlibm_vs_v8.cs [-- --n 20000] [--chrome] [--save tools/baselines/webaudio/math_ref.json]
// --save writes a small stored run (inputs, node's results, Chrome's where they differ) for tools/check_webaudio.cs.
// --cref <dir>: also compare with V8's ieee754.cc itself compiled by clang (<dir>/fdlibm_strict built with
//   -ffp-contract=off, <dir>/fdlibm_fma with -ffp-contract=on; each reads float64 args on stdin: `<bin> <name> <arity>`).
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using BdvEngine.WebAudio;
using BdvEngine.WebAudio.Dev;

var argl = args.ToList();
string Arg(string name, string dflt) { int i = argl.IndexOf(name); return i >= 0 && i + 1 < argl.Count ? argl[i + 1] : dflt; }
int N = int.Parse(Arg("--n", "20000"));
bool chrome = argl.Contains("--chrome");
string? save = argl.Contains("--save") ? Arg("--save", "tools/baselines/webaudio/math_ref.json") : null;
if (save != null) N = Math.Min(N, 1000);

var specs = MathRef.Functions;
var inputs = specs.ToDictionary(s => s.Name, s => MathRef.Inputs(s, N));
string dir = Path.Combine(Path.GetTempPath(), "fdlibm_vs_v8_" + Environment.ProcessId);
Directory.CreateDirectory(dir);
var spec = new JsonObject { ["funcs"] = new JsonArray(specs.Select(s => (JsonNode)new JsonObject
{
    ["name"] = s.Name, ["arity"] = s.Arity, ["args"] = Convert.ToBase64String(MathRef.Bytes(inputs[s.Name])),
}).ToArray()) };
File.WriteAllText(Path.Combine(dir, "in.json"), spec.ToJsonString());

Dictionary<string, double[]> Run(string mode)
{
    var psi = new ProcessStartInfo("node", $"tools/baselines/webaudio/mathref.mjs {mode} {Path.Combine(dir, "in.json")} {Path.Combine(dir, mode + ".json")}")
    { RedirectStandardError = true, RedirectStandardOutput = true };
    using var p = Process.Start(psi)!;
    string err = p.StandardError.ReadToEnd();
    p.WaitForExit();
    if (p.ExitCode != 0) throw new Exception($"node {mode} failed: {err}");
    var o = JsonNode.Parse(File.ReadAllText(Path.Combine(dir, mode + ".json")))!;
    Console.WriteLine($"{mode}: {o["engine"]}");
    return o["funcs"]!.AsArray().ToDictionary(f => (string)f!["name"]!, f => MathRef.Doubles(Convert.FromBase64String((string)f!["out"]!)));
}

var node = Run("eval");
string? cref = argl.Contains("--cref") ? Arg("--cref", "") : null;
double[]? C(string bin, MathRef.Func f)
{
    if (cref == null || f.Name is not ("sin" or "cos" or "tan" or "asin" or "acos" or "atan" or "atan2" or "sinh" or "cosh" or "tanh" or "asinh"
        or "acosh" or "atanh" or "exp" or "expm1" or "log" or "log1p" or "log2" or "log10" or "cbrt" or "pow")) return null;
    var psi = new ProcessStartInfo(Path.Combine(cref, bin), $"{f.Name} {f.Arity}") { RedirectStandardInput = true, RedirectStandardOutput = true };
    using var p = Process.Start(psi)!;
    var inBytes = MathRef.Bytes(inputs[f.Name]);
    var reader = Task.Run(() => { using var ms = new MemoryStream(); p.StandardOutput.BaseStream.CopyTo(ms); return ms.ToArray(); });
    p.StandardInput.BaseStream.Write(inBytes); p.StandardInput.Close();
    var outBytes = reader.Result;
    p.WaitForExit();
    return MathRef.Doubles(outBytes);
}
var chromeOut = chrome ? Run("chrome") : null;

int Mismatch(double[] a, double[] b) { int n = 0; for (int i = 0; i < a.Length; i++) if (!MathRef.Same(a[i], b[i])) n++; return n; }
Console.WriteLine($"{"function",-8} {"inputs",7} | {"Fdlibm≠node",11} {"V8Math≠node",11} {"System.Math≠node",16}" +
    (argl.Contains("--cref") ? $" | {"Fdlibm≠C(strict)",14} {"C(fma)≠node",12}" : "") + (chrome ? $" | {"Chrome≠node",11} {"V8Math≠Chrome",13} {"Fdlibm≠Chrome",13} {"System≠Chrome",13}" : ""));
int bad = 0;
foreach (var s in specs)
{
    var x = inputs[s.Name];
    var fd = MathRef.Eval(s, x, MathRef.Impl.Fdlibm);
    var v8 = MathRef.Eval(s, x, MathRef.Impl.V8Math);
    var sys = MathRef.Eval(s, x, MathRef.Impl.SystemMath);
    var nd = node[s.Name];
    int mf = fd == null ? -1 : Mismatch(fd, nd), mv = Mismatch(v8, nd), ms = Mismatch(sys, nd);
    string line = $"{s.Name,-8} {nd.Length,7} | {(mf < 0 ? "-" : mf.ToString()),11} {mv,11} {ms,16}";
    if (cref != null)
    {
        var cs = C("fdlibm_strict", s); var cf = C("fdlibm_fma", s);
        var mine = s.Name == "pow" ? MathRef.Eval(s, x, MathRef.Impl.Fdlibm) ?? FdPow(x) : fd;
        line += cs == null ? $" | {"-",14} {"-",12}" : $" | {(mine == null ? "-" : Mismatch(mine, cs).ToString()),14} {Mismatch(cf!, nd),12}";
    }
    if (chromeOut != null)
    {
        var ch = chromeOut[s.Name];
        line += $" | {Mismatch(ch, nd),11} {Mismatch(v8, ch),13} {(fd == null ? "-" : Mismatch(fd, ch).ToString()),13} {Mismatch(sys, ch),13}";
    }
    Console.WriteLine(line);
    if (mf > 0 || mv > 0) bad++;
    if (mf > 0 && fd != null)
    {
        int shown = 0;
        for (int i = 0; i < nd.Length && shown < 3; i++)
            if (!MathRef.Same(fd[i], nd[i]))
            {
                Console.WriteLine($"    {s.Name}({string.Join(", ", Enumerable.Range(0, s.Arity).Select(k => x[i * s.Arity + k].ToString("R")))}) = {fd[i]:R} node {nd[i]:R}");
                shown++;
            }
    }
}
Console.WriteLine(bad == 0 ? "FDLIBM ALL BIT-EXACT vs node" : $"FDLIBM {bad} functions differ from node");

if (save != null)
{
    // The gate's stored run: per function the input count and a hash of the (regenerated) inputs, then the
    // reference results — V8's fdlibm compiled strictly (clang -ffp-contract=off, needs --cref) for the fdlibm
    // functions and legacy pow, node's Math for the JS-level ones (pow, **, hypot, sqrt, round, fround).
    if (cref == null) throw new Exception("--save needs --cref <dir> (the clang-built strict fdlibm)");
    var root = new JsonObject { ["node"] = JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "eval.json")))!["engine"]!.ToString(), ["funcs"] = new JsonArray() };
    foreach (var s in specs)
    {
        var f = new JsonObject { ["name"] = s.Name, ["arity"] = s.Arity, ["n"] = N, ["argsHash"] = MathRef.Hash(inputs[s.Name]) };
        var strict = C("fdlibm_strict", s);
        if (strict != null) f["strict"] = Convert.ToBase64String(MathRef.Bytes(strict));
        else f["node"] = Convert.ToBase64String(MathRef.Bytes(node[s.Name]));
        root["funcs"]!.AsArray().Add(f);
    }
    File.WriteAllText(save, root.ToJsonString());
    Console.WriteLine($"saved {save} ({new FileInfo(save).Length / 1024} KB)");
}
Directory.Delete(dir, true);

static double[] FdPow(double[] x) { var o = new double[x.Length / 2]; for (int i = 0; i < o.Length; i++) o[i] = Fdlibm.pow(x[2 * i], x[2 * i + 1]); return o; }
