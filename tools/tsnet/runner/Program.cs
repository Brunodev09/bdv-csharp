// TsnetRunner — compile tsnet output in memory and run it.
//   TsnetRunner <generated-dir | prebuilt.dll> [--emit out.dll | --emit-only out.dll] [--runtime-src <dir>] [--tests <expected-dir> <actual-dir>] [--entry <name>] [--release] [--time]
//   TsnetRunner <generated-dir | prebuilt.dll> --web <projectDir> [--html index.html] [--query "a=1&b=2"] [--input "30:click #start"] [engine flags] [-- app args]
// --tests: run every entry of __Program.Entries, write <actual-dir>/<entry>.txt and compare with <expected-dir>/<entry>.txt.
// --web: run the program as the page's module script in a window (BdvEngine.Web.WebApp: index.html → DOM, event loop,
//        the app's WebGL canvas); app args after -- become location.search (minus engine flags); engine flags
//        (--shot out.png --frames N --size WxH --offscreen --fixed-dt S --nostats --exit-after N --dpr R) go anywhere.
//        Exit code 1 when the module script or any callback threw (printed with TS file:line stacks).
// Without --tests / --web: run __Program.Main (or one --entry), streaming console output.
using System.Collections;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Text;

if (args.Length >= 2 && args[0] == "--api-dump") return ApiDump.Run(args[1], args.Length >= 4 && args[2] == "--engine" ? args[3] : null);
// --project-api <project dir> <out.json> <root namespace>: the project's own C# classes for its TypeScript scripts (ProjectApi.cs)
if (args.Length >= 4 && args[0] == "--project-api") return ProjectApi.Run(args[1], args[2], args[3]);
var argv = args.ToList();
if (argv.Count == 0) { Console.Error.WriteLine("usage: TsnetRunner <generated-dir> [--runtime-src dir] [--tests expected actual] [--entry name] [--debug]"); return 2; }
string genDir = argv[0];
string? runtimeSrc = null, expectedDir = null, actualDir = null, entry = null, filter = null;
bool debug = false, time = false;
int testTimeout = 30;
string? outFile = null, emitFile = null;
bool emitOnly = false;   // --emit-only out.dll: compile and save the assembly, do not run it (run it from a fresh process)
int watchdog = 0;
string? webDir = null, webHtml = null, webQuery = null, webInput = null;   // --web mode (BdvEngine.Web.WebApp)
var runArgs = new List<string>();
for (int i = 1; i < argv.Count; i++)
{
    switch (argv[i])
    {
        case "--runtime-src": runtimeSrc = argv[++i]; break;
        case "--tests": expectedDir = argv[++i]; actualDir = argv[++i]; break;
        case "--entry": entry = argv[++i]; break;
        case "--filter": filter = argv[++i]; break;
        case "--debug": debug = true; break;
        case "--time": time = true; break;
        case "--timeout": testTimeout = int.Parse(argv[++i]); break;
        case "--out": outFile = argv[++i]; break;
        case "--emit": emitFile = argv[++i]; break;
        case "--emit-only": emitFile = argv[++i]; emitOnly = true; break;
        case "--watchdog": watchdog = int.Parse(argv[++i]); break;
        case "--web": webDir = argv[++i]; break;
        case "--html": webHtml = argv[++i]; break;
        case "--query": webQuery = argv[++i]; break;
        case "--input": webInput = argv[++i]; break;
        // engine flags (read by the engine from the process command line): accepted before -- too
        case "--shot": case "--frames": case "--size": case "--fixed-dt": case "--exit-after": case "--dpr": case "--title": i++; break;
        case "--offscreen": case "--nostats": case "--no-vsync": case "--mute": case "--hidden": break;
        case "--": runArgs.AddRange(argv.Skip(i + 1)); i = argv.Count; break;
        default: Console.Error.WriteLine("unknown arg " + argv[i]); return 2;
    }
}

var sw = Stopwatch.StartNew();
var parse = new CSharpParseOptions(LanguageVersion.Preview);
var trees = new List<SyntaxTree>();
bool preBuilt = genDir.EndsWith(".dll");   // a previously --emit'ted assembly: no Roslyn step (benchmarks)
if (!preBuilt)
foreach (var f in Directory.GetFiles(genDir, "*.cs", SearchOption.AllDirectories).OrderBy(x => x, StringComparer.Ordinal))
    trees.Add(CSharpSyntaxTree.ParseText(SourceText.From(File.ReadAllText(f), Encoding.UTF8), parse, f));
if (runtimeSrc != null)
{
    foreach (var f in Directory.GetFiles(runtimeSrc, "*.cs", SearchOption.AllDirectories))
        trees.Add(CSharpSyntaxTree.ParseText(SourceText.From(File.ReadAllText(f), Encoding.UTF8), parse, f));
    // the engine project's implicit usings
    trees.Add(CSharpSyntaxTree.ParseText(SourceText.From("global using System; global using System.Collections.Generic; global using System.IO; global using System.Linq; global using System.Threading; global using System.Threading.Tasks;", Encoding.UTF8), parse, Path.Combine(runtimeSrc, "__usings.cs")));
}

var refs = new List<MetadataReference>();
var tpa = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator);
foreach (var p in tpa) if (!p.Contains("Microsoft.CodeAnalysis")) refs.Add(MetadataReference.CreateFromFile(p));
var engine = Path.Combine(AppContext.BaseDirectory, "BdvEngine.dll");
if (!tpa.Any(p => p.EndsWith("BdvEngine.dll"))) refs.Add(MetadataReference.CreateFromFile(engine));

var opts = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: debug ? OptimizationLevel.Debug : OptimizationLevel.Release,
    allowUnsafe: true, nullableContextOptions: NullableContextOptions.Disable, concurrentBuild: true)
    .WithSpecificDiagnosticOptions(new Dictionary<string, ReportDiagnostic> { ["CS0436"] = ReportDiagnostic.Suppress, ["CS8632"] = ReportDiagnostic.Suppress });

// tests: exclude files whose compile errors would block the rest (each test lives in its own namespace)
var excludedTests = new Dictionary<string, List<string>>();
int compileRounds = 0;
byte[] pe = null!, pdb = null!;
if (preBuilt) { pe = File.ReadAllBytes(genDir); var pdbF = Path.ChangeExtension(genDir, ".pdb"); pdb = File.Exists(pdbF) ? File.ReadAllBytes(pdbF) : null!; }
CSharpCompilation? comp = null;
EmitResult? res = null;
while (!preBuilt)
{
    comp = CSharpCompilation.Create("TsnetGen_" + Guid.NewGuid().ToString("N")[..8], trees, refs, opts);
    using var peS = new MemoryStream();
    using var pdbS = new MemoryStream();
    res = comp.Emit(peS, pdbS, options: new EmitOptions(debugInformationFormat: DebugInformationFormat.PortablePdb));
    var errs = res.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
    if (res.Success) { pe = peS.ToArray(); pdb = pdbS.ToArray(); break; }
    if (expectedDir == null)
    {
        foreach (var e in errs.Take(60)) Console.Error.WriteLine(Fmt(e));
        Console.Error.WriteLine($"tsnet runner: {errs.Count} C# errors");
        return 1;
    }
    // map errors to the generated file → its test (first path segment of the generated file name); errors in shared
    // files (__program.cs, __types.cs) are attributed through the test namespaces named on the failing line
    var badTests = new HashSet<string>();
    foreach (var e in errs)
    {
        var tree = e.Location.SourceTree;
        if (tree == null || (runtimeSrc != null && tree.FilePath.StartsWith(runtimeSrc)))
        {
            foreach (var x in errs.Take(40)) Console.Error.WriteLine(Fmt(x));
            Console.Error.WriteLine("tsnet runner: errors outside test files"); return 1;
        }
        string test;
        if (Path.GetFileName(tree.FilePath).StartsWith("__"))
        {
            var lineText = tree.GetText().Lines[e.Location.GetLineSpan().StartLinePosition.Line].ToString();
            var m = System.Text.RegularExpressions.Regex.Match(lineText, @"global::\w+\.(\w+)\.");
            if (!m.Success) { foreach (var x in errs.Take(40)) Console.Error.WriteLine(Fmt(x)); Console.Error.WriteLine("tsnet runner: unattributable errors in " + tree.FilePath); return 1; }
            test = m.Groups[1].Value;
        }
        else test = TestOf(tree.FilePath);
        badTests.Add(test);
        if (!excludedTests.TryGetValue(test, out var l)) excludedTests[test] = l = new();
        if (l.Count < 5) l.Add(Fmt(e));
    }
    var before = trees.Count;
    trees = trees.Where(t => !badTests.Contains(TestOf(t.FilePath)) || (runtimeSrc != null && t.FilePath.StartsWith(runtimeSrc)) || Path.GetFileName(t.FilePath).StartsWith("__")).ToList();
    // __program.cs references every test entry: drop the entries of excluded tests
    trees = trees.Select(t => Path.GetFileName(t.FilePath) == "__program.cs" ? FilterProgram(t, excludedTests.Keys.ToHashSet()) : t).ToList();
    if (++compileRounds > 12) { Console.Error.WriteLine("tsnet runner: giving up after 12 compile rounds"); return 1; }
}
static string TestOf(string file)
{
    var name = Path.GetFileNameWithoutExtension(file);
    int dot = name.IndexOf('.');
    return dot > 0 ? name[..dot] : name;
}
SyntaxTree FilterProgram(SyntaxTree t, HashSet<string> badTests)
{
    var lines = t.GetText().ToString().Split('\n').Where(l =>
    {
        foreach (var b in badTests)
            if (l.Contains($"[\"{b}.ts\"]") || l.Contains($"[\"{b}/") || System.Text.RegularExpressions.Regex.IsMatch(l, $@"global::\w+\.{System.Text.RegularExpressions.Regex.Escape(b)}\.")) return false;
        return true;
    });
    return CSharpSyntaxTree.ParseText(SourceText.From(string.Join('\n', lines), Encoding.UTF8), parse, t.FilePath);
}
static string Fmt(Diagnostic d)
{
    var span = d.Location.GetMappedLineSpan();
    var file = span.HasMappedPath ? span.Path : d.Location.SourceTree?.FilePath ?? "?";
    var msg = $"{file}({span.StartLinePosition.Line + 1},{span.StartLinePosition.Character + 1}): {d.Id}: {d.GetMessage()}";
    // TSNET_CS_CONTEXT=1: also the generated C# around the error (#line maps lines, not columns)
    if (Environment.GetEnvironmentVariable("TSNET_CS_CONTEXT") == "1" && d.Location.SourceTree is { } tr)
    {
        var ls = d.Location.GetLineSpan();
        var text = tr.GetText().Lines[ls.StartLinePosition.Line].ToString();
        int c = ls.StartLinePosition.Character, a = Math.Max(0, c - 80), b = Math.Min(text.Length, c + 80);
        msg += $"\n    {Path.GetFileName(tr.FilePath)}:{ls.StartLinePosition.Line + 1}: …{text[a..c]}⟨{text[c..b]}…";
    }
    return msg;
}
long compileMs = sw.ElapsedMilliseconds;
if (!preBuilt && !emitOnly)
{
    // the compilation (syntax trees, semantic caches: hundreds of MB for a big program) is garbage now: collect it before
    // the program runs, or every gen1/gen2 collection of the run would trace and compact it again
    comp = null; res = null; trees = null!; refs = null!;
    GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
    if (time) Console.Error.WriteLine($"[tsnet runner] heap after compile {GC.GetTotalMemory(false) >> 20} MB");
}

var jitLog = Environment.GetEnvironmentVariable("TSNET_JITLOG") == "1" ? new JitLog() : null;
var allocLog = Environment.GetEnvironmentVariable("TSNET_ALLOCLOG") == "1" ? new AllocLog() : null;
var alc = new AssemblyLoadContext("tsnet", isCollectible: false);
if (emitFile != null) { File.WriteAllBytes(emitFile, pe); File.WriteAllBytes(Path.ChangeExtension(emitFile, ".pdb"), pdb); }
if (emitOnly) { if (time) Console.Error.WriteLine($"[tsnet runner] compile {compileMs} ms"); return 0; }
var asm = preBuilt && Environment.GetEnvironmentVariable("TSNET_LOAD_FILE") == "1" ? alc.LoadFromAssemblyPath(Path.GetFullPath(genDir))
    : alc.LoadFromStream(new MemoryStream(pe), pdb == null ? null : new MemoryStream(pdb));
// the runtime types the generated code binds to (source copy when --runtime-src, else the engine's)
Type RT(string name) => asm.GetType("BdvEngine.Js." + name) ?? typeof(BdvEngine.Js.Js).Assembly.GetType("BdvEngine.Js." + name)!;
var consoleT = RT("JsConsole");
var loopT = RT("JsEventLoop");
var outField = consoleT.GetField("ThreadOut")!;
var errField = consoleT.GetField("ThreadErr")!;
var runLoop = loopT.GetMethod("Run")!;
var resetLoop = loopT.GetMethod("Reset")!;
var programT = asm.GetTypes().FirstOrDefault(t => t.Name == "__Program") ?? throw new Exception("no __Program");

if (webDir != null && expectedDir == null)
{
    // the page: index.html → the engine document, the compiled program = its module script, run in the engine's window on
    // this (main) thread — GLFW needs it on macOS
    if (time) Console.Error.WriteLine($"[tsnet runner] compile {compileMs} ms");
    if (runtimeSrc != null) Console.Error.WriteLine("tsnet runner: --web drives the engine's own runtime (BdvEngine.Js); --runtime-src copies are not driven");
    var init = programT.GetMethod("Init", BindingFlags.Public | BindingFlags.Static, Type.EmptyTypes) ?? throw new Exception("__Program has no static Init()");
    if (Environment.GetEnvironmentVariable("TSNET_PREJIT") != "0") { if (Environment.GetEnvironmentVariable("TSNET_PREJIT_RT") != "0") PreJit.StartRuntime(RT("Js").Assembly); PreJit.Start(asm, programT); }
    BdvLive.EvalCompiler.Register();   // [console] POST /eval on --status-port (docs/native/console.md)
    var page = new BdvEngine.Web.WebAppOptions
    {
        ProjectDir = webDir, IndexHtml = webHtml ?? "index.html", Entry = (Action)Delegate.CreateDelegate(typeof(Action), init),
        Args = runArgs.ToArray(), Query = webQuery, Input = webInput,
    };
    try { BdvEngine.Web.WebApp.Run(page); }
    catch (Exception e)
    {
        Console.Out.Flush();
        Console.Error.WriteLine("tsnet runner: web app failed: " + e);
        return 1;
    }
    Console.Out.Flush();
    int errors = BdvEngine.Web.WebApp.UncaughtErrors;
    allocLog?.Report(40);
    if (errors > 0) Console.Error.WriteLine($"[web] {errors} uncaught error(s){(BdvEngine.Web.WebApp.EntryFailed ? " (the module script threw)" : "")}");
    return errors > 0 ? 1 : 0;
}

if (expectedDir == null)
{
    if (time) Console.Error.WriteLine($"[tsnet runner] compile {compileMs} ms");
    if (outFile != null)
    {
        // stream the program's console output to a file as it is written (progress of long runs is visible)
        var sw2 = new StreamWriter(outFile, false, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
        consoleT.GetField("Out")!.SetValue(null, sw2);
    }
    var t0 = Stopwatch.StartNew();
    if (jitLog != null) { jitLog.RunStart = DateTime.UtcNow; jitLog.MainThread = JitLog.OsThreadId(); }
    // background pre-JIT: compile the program's methods (tier 0) on spare cores while the main thread starts running,
    // in module evaluation order — the main thread then mostly finds its code compiled (TSNET_PREJIT=0 disables)
    if (Environment.GetEnvironmentVariable("TSNET_PREJIT") != "0") { if (Environment.GetEnvironmentVariable("TSNET_PREJIT_RT") != "0") PreJit.StartRuntime(RT("Js").Assembly); PreJit.Start(asm, programT); }
    var traceT = RT("JsTrace");
    if (watchdog > 0)
    {
        // every `watchdog` seconds: print the last function entries (programs compiled with tsnet --trace-calls)
        new Thread(() =>
        {
            while (true)
            {
                Thread.Sleep(watchdog * 1000);
                var last = (string[])traceT.GetMethod("Last")!.Invoke(null, new object[] { 12 })!;
                Console.Error.WriteLine($"[watchdog {t0.Elapsed.TotalSeconds:F0}s] calls={traceT.GetProperty("Count")!.GetValue(null)} last: " + string.Join(" | ", last));
            }
        }) { IsBackground = true }.Start();
    }
    try
    {
        if (entry != null)
        {
            var entries = (IDictionary)programT.GetField("Entries")!.GetValue(null)!;
            var key = entries.Keys.Cast<string>().FirstOrDefault(k => k == entry) ?? entries.Keys.Cast<string>().FirstOrDefault(k => entry.EndsWith(k) || k.EndsWith(entry))
                      ?? throw new Exception($"no entry '{entry}' (have: {string.Join(", ", entries.Keys.Cast<string>())})");
            ((Action)entries[key]!)();
            runLoop.Invoke(null, new object[] { 10_000_000 });
        }
        else programT.GetMethod("Main")!.Invoke(null, null);
    }
    catch (Exception e)
    {
        var inner = e is TargetInvocationException t && t.InnerException != null ? t.InnerException : e;
        Console.Out.Flush();
        Console.Error.WriteLine("Uncaught " + inner.GetType().Name + ": " + inner.Message + "\n" + inner.StackTrace);
        return 1;
    }
    finally { Console.Out.Flush(); }
    if (time) Console.Error.WriteLine($"[tsnet runner] run {t0.ElapsedMilliseconds} ms; GC gen0/1/2 {GC.CollectionCount(0)}/{GC.CollectionCount(1)}/{GC.CollectionCount(2)}, pause {GC.GetTotalPauseDuration().TotalMilliseconds:F0} ms, allocated {GC.GetTotalAllocatedBytes() >> 20} MB; JIT {System.Runtime.JitInfo.GetCompiledMethodCount()} methods {System.Runtime.JitInfo.GetCompilationTime().TotalMilliseconds:F0} ms");
    jitLog?.Report(40);
    allocLog?.Report(40);
    if (Environment.GetEnvironmentVariable("TSNET_PROFILE") == "1") Console.Error.WriteLine(RT("JsProf").GetMethod("Report")!.Invoke(null, new object[] { 45 }));
    return 0;
}

// ── differential tests ──────────────────────────────────────────────────────────────────────────
Directory.CreateDirectory(actualDir!);
var all = (IDictionary)programT.GetField("Entries")!.GetValue(null)!;
int pass = 0, fail = 0;
var failures = new List<string>();
var names = new List<string>();
foreach (DictionaryEntry kv in all) names.Add((string)kv.Key);
names.Sort(StringComparer.Ordinal);
foreach (var (test, errs) in excludedTests)
{
    if (filter != null && !test.Contains(filter)) continue;
    fail++;
    failures.Add($"{test}: C# compile errors\n    " + string.Join("\n    ", errs));
    File.WriteAllText(Path.Combine(actualDir!, test + ".txt"), "<<C# compile errors>>\n" + string.Join("\n", errs) + "\n");
}
foreach (var name in names)
{
    var test = name.EndsWith(".ts") ? name[..^3] : name;
    if (test.Contains('/')) continue;   // helper modules of multi-file tests are not entries
    if (filter != null && !test.Contains(filter)) continue;
    var expFile = Path.Combine(expectedDir, test + ".txt");
    if (!File.Exists(expFile)) continue;
    var sb = new StringWriter();
    sb.NewLine = "\n";
    string? crash = null;
    // each test on its own thread: a hung program (infinite loop) is abandoned after the timeout, the suite goes on
    var th = new Thread(() =>
    {
        outField.SetValue(null, sb);
        errField.SetValue(null, TextWriter.Null);
        try
        {
            resetLoop.Invoke(null, null);
            ((Action)all[name]!)();
            runLoop.Invoke(null, new object[] { 1_000_000 });
        }
        catch (Exception e)
        {
            var inner = e is TargetInvocationException tie && tie.InnerException != null ? tie.InnerException : e;
            crash = "<<uncaught " + inner.GetType().Name + ": " + inner.Message + ">>\n" + (Environment.GetEnvironmentVariable("TSNET_FULL_STACK") == "1" ? inner.StackTrace : inner.StackTrace?.Split('\n').FirstOrDefault(l => l.Contains(".ts:"))) + "\n";
        }
    }, 64 << 20) { IsBackground = true };
    th.Start();
    if (!th.Join(TimeSpan.FromSeconds(testTimeout)))
    {
        fail++;
        failures.Add($"{test}: timed out after {testTimeout} s (abandoned)");
        File.WriteAllText(Path.Combine(actualDir!, test + ".txt"), "<<timeout>>\n");
        continue;
    }
    if (crash != null) sb.Write(crash);
    var actual = sb.ToString();
    File.WriteAllText(Path.Combine(actualDir!, test + ".txt"), actual);
    var expected = File.ReadAllText(expFile);
    if (actual == expected) pass++;
    else
    {
        fail++;
        var el = expected.Split('\n'); var al = actual.Split('\n');
        int k = 0; while (k < el.Length && k < al.Length && el[k] == al[k]) k++;
        failures.Add($"{test}: line {k + 1}\n    expected: {(k < el.Length ? el[k] : "<eof>")}\n    actual:   {(k < al.Length ? al[k] : "<eof>")}");
    }
}
foreach (var f in failures) Console.WriteLine("FAIL " + f);
Console.WriteLine($"tsnet differential: {pass} passed, {fail} failed, {pass + fail} total (C# compile {compileMs} ms)");
Console.Out.Flush();
Environment.Exit(fail == 0 ? 0 : 1);
return 0;

/// <summary>TSNET_JITLOG=1: per-method JIT times (runtime events, in process) — which generated methods cost the most to compile.</summary>
sealed class JitLog : System.Diagnostics.Tracing.EventListener
{
    private readonly Dictionary<long, DateTime> _start = new();
    private readonly List<(string Name, double Ms, int IL)> _done = new();
    private readonly List<long> _thr = new();
    public long MainThread = -1;
    [System.Runtime.InteropServices.DllImport("libc")] private static extern int pthread_threadid_np(IntPtr thread, out ulong tid);
    public static long OsThreadId() { try { pthread_threadid_np(IntPtr.Zero, out var t); return (long)t; } catch { return Environment.CurrentManagedThreadId; } }
    private readonly Dictionary<long, int> _il = new();
    private readonly List<double> _at = new();
    public DateTime RunStart = DateTime.UtcNow;
    protected override void OnEventSourceCreated(System.Diagnostics.Tracing.EventSource src)
    {
        if (src.Name == "Microsoft-Windows-DotNETRuntime") EnableEvents(src, System.Diagnostics.Tracing.EventLevel.Verbose, (System.Diagnostics.Tracing.EventKeywords)0x10);
    }
    protected override void OnEventWritten(System.Diagnostics.Tracing.EventWrittenEventArgs e)
    {
        lock (_done)
        {
            if (e.EventName == "MethodJittingStarted_V1") { var id = Convert.ToInt64(e.Payload![0]); _start[id] = e.TimeStamp; _il[id] = Convert.ToInt32(e.Payload[3]); }
            else if (e.EventName != null && e.EventName.StartsWith("MethodLoadVerbose"))
            {
                var id = Convert.ToInt64(e.Payload![0]);
                if (_start.Remove(id, out var t0))
                    { _done.Add(($"{e.Payload[6]}::{e.Payload[7]}", (e.TimeStamp - t0).TotalMilliseconds, _il.GetValueOrDefault(id))); _at.Add((e.TimeStamp - RunStart).TotalMilliseconds); _thr.Add(e.OSThreadId); }
            }
        }
    }
    public void Report(int top)
    {
        Thread.Sleep(500);
        lock (_done)
        {
            Console.Error.WriteLine($"[jit] {_done.Count} methods, {_done.Sum(x => x.Ms):F0} ms, IL {_done.Sum(x => (long)x.IL)} bytes");
            // TSNET_JITLOG_UNTIL=ms: list only methods compiled in the first ms of the run (e.g. the boot)
            double until = double.TryParse(Environment.GetEnvironmentVariable("TSNET_JITLOG_UNTIL"), out var u) ? u : double.MaxValue;
            var sel = Enumerable.Range(0, _done.Count).Where(i => _at[i] <= until).Select(i => _done[i]).ToList();
            if (until < double.MaxValue)
            {
                var mainIdx = Enumerable.Range(0, _done.Count).Where(i => _at[i] <= until && _thr[i] == MainThread).ToList();
                Console.Error.WriteLine($"[jit] first {until} ms on the main thread: {mainIdx.Count} methods, {mainIdx.Sum(i => _done[i].Ms):F0} ms");
                foreach (var g in mainIdx.GroupBy(i => { var n = _done[i].Name; return n.StartsWith("Netherreign") ? (n.Contains("<>c") || n.Contains("b__") ? "generated lambdas" : n.Contains("__Module::__init") ? "generated module init" : n.Contains("::__") ? "generated __members" : "generated") : n.StartsWith("BdvEngine") ? "BdvEngine" : n.Split('.').Take(2).Aggregate((a, b) => a + "." + b); }).OrderByDescending(g => g.Sum(i => _done[i].Ms)).Take(14))
                    Console.Error.WriteLine($"[jit]   {g.Key}: {g.Count()} methods {g.Sum(i => _done[i].Ms):F0} ms");
                // TSNET_JITLOG_MAIN=n: the n slowest of those main-thread compilations
                if (int.TryParse(Environment.GetEnvironmentVariable("TSNET_JITLOG_MAIN"), out var nm))
                    foreach (var i in mainIdx.OrderByDescending(i => _done[i].Ms).Take(nm)) Console.Error.WriteLine($"[jit]   main {_done[i].Ms,6:F1} ms  IL {_done[i].IL,6}  {_done[i].Name}");
            }
            if (until < double.MaxValue) Console.Error.WriteLine($"[jit] first {until} ms: {sel.Count} methods, {sel.Sum(x => x.Ms):F0} ms, IL {sel.Sum(x => (long)x.IL)} bytes; by class: " +
                string.Join(", ", sel.GroupBy(x => x.Name.Split("::")[0]).OrderByDescending(g => g.Sum(x => x.Ms)).Take(25).Select(g => $"{g.Key} {g.Count()}/{g.Sum(x => x.Ms):F0}ms")));
            foreach (var x in sel.OrderByDescending(x => x.Ms).Take(top)) Console.Error.WriteLine($"[jit] {x.Ms,7:F1} ms  IL {x.IL,6}  {x.Name}");
            var win = new SortedDictionary<int, (int N, double Ms)>();
            for (int i = 0; i < _done.Count; i++) { int k = (int)(_at[i] / 250); var w = win.GetValueOrDefault(k); win[k] = (w.N + 1, w.Ms + _done[i].Ms); }
            Console.Error.WriteLine("[jit] per 250 ms of run time: " + string.Join("  ", win.Select(kv => $"{kv.Key * 250}+: {kv.Value.N}/{kv.Value.Ms:F0}ms")));
            foreach (var g in _done.GroupBy(x => x.Name.StartsWith("Netherreign") || x.Name.Contains("TsnetGen") ? "generated" : x.Name.StartsWith("BdvEngine") ? "BdvEngine" : "other").OrderByDescending(g => g.Sum(x => x.Ms)))
                Console.Error.WriteLine($"[jit] by origin: {g.Key}: {g.Count()} methods {g.Sum(x => x.Ms):F0} ms");
        }
    }
}

/// <summary>TSNET_ALLOCLOG=1: sampled allocations by type (GC AllocationTick events, one per ~100 KB allocated).</summary>
sealed class AllocLog : System.Diagnostics.Tracing.EventListener
{
    private readonly Dictionary<string, long> _bytes = new();
    protected override void OnEventSourceCreated(System.Diagnostics.Tracing.EventSource src)
    {
        if (src.Name == "Microsoft-Windows-DotNETRuntime") EnableEvents(src, System.Diagnostics.Tracing.EventLevel.Verbose, (System.Diagnostics.Tracing.EventKeywords)0x1);
    }
    protected override void OnEventWritten(System.Diagnostics.Tracing.EventWrittenEventArgs e)
    {
        if (e.EventName == null || !e.EventName.StartsWith("GCAllocationTick")) return;
        int ti = e.PayloadNames!.IndexOf("TypeName"), ai = e.PayloadNames.IndexOf("AllocationAmount64");
        var name = ti >= 0 ? e.Payload![ti] as string ?? "?" : "?";
        long amt = ai >= 0 ? Convert.ToInt64(e.Payload![ai]) : 100_000;
        lock (_bytes) _bytes[name] = _bytes.GetValueOrDefault(name) + amt;
    }
    public void Report(int top)
    {
        Thread.Sleep(300);
        lock (_bytes)
        {
            long tot = _bytes.Values.Sum();
            Console.Error.WriteLine($"[alloc] sampled {tot >> 20} MB");
            foreach (var kv in _bytes.OrderByDescending(kv => kv.Value).Take(top)) Console.Error.WriteLine($"[alloc] {kv.Value >> 10,8} KB {100.0 * kv.Value / tot,5:F1}%  {kv.Key}");
        }
    }
}

/// <summary>Compiles the generated assembly's methods on background threads (JIT work moves off the main thread;
/// semantics are untouched: compiling runs no user code).</summary>
static class PreJit
{
    public static void Start(System.Reflection.Assembly asm, Type programT)
    {
        var order = new List<System.Reflection.MethodBase>();
        var seen = new HashSet<Type>();
        var types = asm.GetTypes();
        // modules in ESM evaluation order first (their __init and functions), then everything else
        var modNames = (programT.GetField("Modules")?.GetValue(null) as string[]) ?? Array.Empty<string>();
        var byNs = types.Where(t => t.Name == "__Module").ToDictionary(t => t.Namespace ?? "", t => t);
        var ordered = new List<Type>();
        foreach (var t in types.Where(t => t.Name == "__Module")) { }
        // namespace of a module file: Root.a.b for a/b.ts
        string root = programT.Namespace ?? "";
        foreach (var m in modNames)
        {
            var ns = root + "." + string.Join(".", m.Replace('\\', '/').Replace(".ts", "").Split('/').Select(seg => System.Text.RegularExpressions.Regex.Replace(seg, "[^A-Za-z0-9_]", "_")));
            if (byNs.TryGetValue(ns, out var mt)) ordered.Add(mt);
        }
        foreach (var t in ordered) Add(t, order, seen);
        foreach (var t in types) Add(t, order, seen);
        int n = Math.Max(1, Math.Min(6, Environment.ProcessorCount - 2));
        int next = -1;
        for (int k = 0; k < n; k++)
            new Thread(() =>
            {
                int i;
                while ((i = Interlocked.Increment(ref next)) < order.Count)
                {
                    try { System.Runtime.CompilerServices.RuntimeHelpers.PrepareMethod(order[i].MethodHandle); } catch { }
                }
            }) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "tsnet-prejit" }.Start();
    }
    /// <summary>The JS runtime the program binds to (BdvEngine.Js, the JS core types of BdvEngine.Three), compiled on one
    /// background thread: non-generic types as they are, generic ones for the instantiations compiled code uses most
    /// (reference types share one canonical body; numbers, booleans).</summary>
    public static void StartRuntime(System.Reflection.Assembly rt)
    {
        var work = new List<(RuntimeMethodHandle M, RuntimeTypeHandle[]? Inst)>();
        const System.Reflection.BindingFlags F = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.DeclaredOnly;
        Type[][] args1 = { new[] { typeof(object) }, new[] { typeof(double) }, new[] { typeof(bool) } };
        Type[][] args2 = { new[] { typeof(double), typeof(object) }, new[] { typeof(object), typeof(object) }, new[] { typeof(double), typeof(double) }, new[] { typeof(double), typeof(bool) }, new[] { typeof(object), typeof(bool) }, new[] { typeof(object), typeof(double) } };
        bool Core(Type t) => t.Namespace == "BdvEngine.Js" || (t.Namespace == "BdvEngine.Three" && (t.Name.StartsWith("Js") || t.Name.EndsWith("Array") || t.Name.StartsWith("TypedArray")));
        void AddType(Type t)
        {
            foreach (var m in t.GetMethods(F))
                if (!m.IsAbstract && !m.ContainsGenericParameters && m.GetMethodBody() != null)
                    work.Add((m.MethodHandle, t.IsGenericType ? t.GetGenericArguments().Select(a => a.TypeHandle).ToArray() : null));
            foreach (var c in t.GetConstructors(F))
                if (c.GetMethodBody() != null) work.Add((c.MethodHandle, t.IsGenericType ? t.GetGenericArguments().Select(a => a.TypeHandle).ToArray() : null));
        }
        Type[] types;
        try { types = rt.GetTypes(); } catch (System.Reflection.ReflectionTypeLoadException e) { types = e.Types.Where(t => t != null).ToArray()!; }
        foreach (var t in types)
        {
            if (!Core(t)) continue;
            if (!t.IsGenericTypeDefinition) { if (!t.ContainsGenericParameters) AddType(t); continue; }
            var n = t.GetGenericArguments().Length;
            foreach (var a in n == 1 ? args1 : n == 2 ? args2 : Array.Empty<Type[]>())
                try { AddType(t.MakeGenericType(a)); } catch { }
        }
        new Thread(() =>
        {
            foreach (var (m, inst) in work)
                try { if (inst == null) System.Runtime.CompilerServices.RuntimeHelpers.PrepareMethod(m); else System.Runtime.CompilerServices.RuntimeHelpers.PrepareMethod(m, inst); } catch { }
        }) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "tsnet-prejit-runtime" }.Start();
    }
    static void Add(Type t, List<System.Reflection.MethodBase> order, HashSet<Type> seen)
    {
        if (!seen.Add(t) || t.ContainsGenericParameters) return;
        const System.Reflection.BindingFlags F = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.DeclaredOnly;
        // __init first: it runs at program start
        foreach (var m in t.GetMethods(F).OrderBy(m => m.Name == "__init" ? 0 : 1))
            if (!m.IsAbstract && !m.ContainsGenericParameters && m.GetMethodBody() != null) order.Add(m);
        foreach (var c in t.GetConstructors(F)) if (!c.IsStatic && c.GetMethodBody() != null) order.Add(c);
        foreach (var nt in t.GetNestedTypes(F)) Add(nt, order, seen);
    }
}
