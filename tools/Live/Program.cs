using System.Globalization;
using System.Text.Json.Nodes;
using BdvLive;

// BdvEngine live host — see AGENTS.md "Live reload".
//
//   Live <sketch.cs | project dir> [--port 5320|auto] [--offscreen] [--dpr 2] [--mute|--sound] [--debug] [--max-mem MB] [-- app args]
//   Live shot <target> <out.png> [--frames N] [--size WxH] [--dt S] [--keep] [--port P] [--start] -- <app args>
//   Live status            list running hosts
//   Live stop [--port P | <target>]
//
// Wrappers that skip `dotnet run`'s build step: tools/bdv-live, tools/bdv-shot.

CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

// [wyrdmark-kernel] 2026-11-26: the engine's GC watchdog (GcHygiene.StartWatch, started by every Engine) is a `while (true)`
// thread of the run's own BdvEngine copy with no end: under this host every run left one behind ("bdv-gc-hygiene" × runs in
// `sample`), and that live thread kept the run's load context — its whole world — loaded for the host's life (the "still
// referenced after GC" warning; base Live on the 463e2d0 engine does the same). Hosted runs go without it until the engine
// ends it with the run (REQUESTS); BDV_GC_WATCH set by the caller still wins.
if (Environment.GetEnvironmentVariable("BDV_GC_WATCH") == null) Environment.SetEnvironmentVariable("BDV_GC_WATCH", "0");

if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
{
    Console.WriteLine("""
        BdvEngine live host: edit -> recompile in memory -> restart in the same process -> PNG over HTTP.

          Live <sketch.cs | project dir> [options] [-- app args]
              --port N|auto    HTTP control port (default 5320)          --offscreen   headless (no window, no Dock icon)
              --dpr R          pixel ratio (default: the window's, 1:1; --offscreen 1)   --mute/--sound  (offscreen hosts are muted by default)
              --debug          compile without optimizations              --max-mem MB  restart (exit 75) above this footprint
              --editor         editor host (tools/bdv-editor): the docked editor, /editor/* endpoints; --size WxH window;
                               without a target it opens the Project Manager
          Live shot <target> <out.png> [--frames N] [--size WxH] [--dt S] [--keep] [--port P] [--start] -- <app args>
          Live status | Live stop [--port P | <target>]

        HTTP: /status /log /errors /shot?out=&frames=&size=&dt=&keep=&args= /run?target=&args=&wait=load|exit /stop
              POST /eval (C#) /input (input script) /time?pause=&scale=&step= /complete?pos= /dbg   (docs/native/console.md)
        """);
    return 0;
}

try
{
    switch (args[0])
    {
        case "shot": return ShotClient.Run(args[1..]);
        case "leaktest":
        {
            if (Array.IndexOf(args, "--") is var ddi and >= 0) LeakTest.ExtraArgs = args[(ddi + 1)..];
            var t = Target.Resolve(args[1], Directory.GetCurrentDirectory());
            var c = new LiveCompiler(t, optimize: true);
            var srcs = t.SourceFiles().ToDictionary(f => f, f => 1L);
            // a web project: the game's C# from its last build (obj/tsnet-web, written by tools/bdv run / editor / dotnet build)
            if (t.IsWeb && Directory.Exists(Path.Combine(t.Path, "obj", "tsnet-web")))
                foreach (var f in Directory.GetFiles(Path.Combine(t.Path, "obj", "tsnet-web"), "*.cs")) srcs[f] = 1L;
            var r = c.Build(srcs);
            if (!r.Success) { Console.WriteLine(string.Join("\n", r.Errors)); return 1; }
            var (_, epe, epdb) = LiveCompiler.EngineImage();
            foreach (var mode in new[] { "engine-only", "load-user", "invoke", "run" })
            {
                var weak = LeakTest.Once(mode, r, epe, epdb, t);
                Console.WriteLine($"  cleared framework caches in {Proc.ClearFrameworkCaches():0.0} ms");
                for (int i = 0; i < 10 && weak.IsAlive; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); }
                // a thread of the run still finishing its work (a Web Worker's job: .NET cannot abort it) unloads it late
                var late = System.Diagnostics.Stopwatch.StartNew();
                while (weak.IsAlive && late.ElapsedMilliseconds < 10_000) { Thread.Sleep(100); GC.Collect(); GC.WaitForPendingFinalizers(); }
                Console.WriteLine($"leaktest {mode}: {(weak.IsAlive ? "STILL LOADED" : late.ElapsedMilliseconds > 150 ? $"unloaded after {late.ElapsedMilliseconds} ms (a thread of the run was finishing)" : "unloaded")}");
                if (weak.IsAlive) LeakTest.FindRoots();
            }
            return 0;
        }
        case "bench":
        {
            // Live bench <target> [warm builds]: cold build, then rebuilds that each re-parse one file.
            var t = Target.Resolve(args[1], Directory.GetCurrentDirectory());
            var c = new LiveCompiler(t, optimize: !args.Contains("--debug"));
            var files = t.SourceFiles().ToDictionary(f => f, f => 1L);
            int n = args.Length > 2 && int.TryParse(args[2], out var nn) ? nn : 3;
            for (int i = 0; i <= n; i++)
            {
                if (i > 0) files[files.Keys.First()] = i + 1;   // pretend the first file was edited
                var r = c.Build(files);
                Console.WriteLine($"{(i == 0 ? "cold" : "warm")} build: {r.Ms:0} ms (parse {r.ParseMs:0}, generators {r.GenMs:0}, emit {r.EmitMs:0}) " +
                                  $"{r.Reparsed}/{r.Files} files, {(r.Success ? "ok" : r.Errors.Count + " errors")}");
            }
            return 0;
        }
        case "status":
        {
            var hosts = Registry.Live();
            if (hosts.Count == 0) Console.WriteLine("no live hosts running");
            foreach (var h in hosts)
            {
                string state;
                try { state = JsonNode.Parse(ShotClient.Get(h.Port, "/status", 3))!["state"]?.ToString() ?? "?"; }
                catch { state = "not responding"; }
                Console.WriteLine($"  port {h.Port}  pid {h.Pid}  {h.Kind,-7} {h.Target}  [{state}]");
            }
            return 0;
        }
        case "stop":
        {
            int stopped = 0;
            int pi = Array.IndexOf(args, "--port");
            var hosts = Registry.Live();
            foreach (var h in hosts)
            {
                bool match = pi >= 0 ? h.Port == int.Parse(args[pi + 1])
                           : args.Length < 2 || Path.GetFullPath(args[1]).TrimEnd('/') == h.Target.TrimEnd('/')
                                             || Path.GetFullPath(args[1]).TrimEnd('/') == Path.GetDirectoryName(h.Target);
                if (!match) continue;
                try { ShotClient.Get(h.Port, "/stop", 10); stopped++; Console.WriteLine($"stopped port {h.Port} ({h.Target})"); }
                catch (Exception e) { Console.WriteLine($"port {h.Port}: {e.Message}"); }
            }
            if (stopped == 0) Console.WriteLine("nothing stopped");
            return 0;
        }
    }
}
catch (Exception e)
{
    Console.Error.WriteLine($"error: {e.Message}");
    return 2;
}

// ── serve ──
var o = new HostOptions();
bool portGiven = false;
{
    int dd = Array.IndexOf(args, "--");
    var opts = dd >= 0 ? args[..dd] : args;
    if (dd >= 0) o.AppArgs.AddRange(args[(dd + 1)..]);
    for (int i = 0; i < opts.Length; i++)
    {
        string a = opts[i];
        string Next() => i + 1 < opts.Length ? opts[++i] : throw new ArgumentException($"{a} needs a value");
        try
        {
            switch (a)
            {
                case "--port": { var v = Next(); o.Port = v == "auto" ? ShotClient.FreePort(5320) : int.Parse(v); portGiven = v != "auto"; break; }
                case "--offscreen": o.Offscreen = true; break;
                case "--hidden": o.Hidden = true; break;   // the window exists but is never shown (automated runs; BDV_HIDDEN=1)
                case "--visible": o.Offscreen = false; break;
                case "--dpr": o.Dpr = float.Parse(Next(), CultureInfo.InvariantCulture); o.DprSet = true; break;
                case "--mute": o.Mute = true; break;
                case "--sound": o.Mute = false; break;
                case "--debug": o.Optimize = false; break;
                case "--no-idle": o.Idle = false; break;
                case "--max-mem": o.MaxMemMb = int.Parse(Next()); break;
                case "--project": o.TargetSpec = Next(); break;
                case "--editor": o.Editor = true; break;
                case "--size":
                {
                    var v = Next().ToLowerInvariant().Split('x');
                    o.EditorW = int.Parse(v[0]); o.EditorH = int.Parse(v[1]);
                    break;
                }
                default:
                    if (a.StartsWith("--")) throw new ArgumentException($"unknown option {a} (app arguments go after --)");
                    o.TargetSpec ??= a;
                    break;
            }
        }
        catch (Exception e) { Console.Error.WriteLine($"error: {e.Message}"); return 2; }
    }
}
if (o.TargetSpec == null && !o.Editor) { Console.Error.WriteLine("error: no target (a sketch .cs file or a project folder)"); return 2; }
if (o.Editor && !portGiven) o.Port = 5330;   // editor hosts live on 5330+ (bdv-shot's headless hosts on 5320+)

EvalCompiler.Register();          // [console] the engine's C# console finds Roslyn through AppContext (docs/native/console.md)
EvalCompiler.WarmUpInBackground();
var tee = new ConsoleTee();
LiveHost host;
try { host = new LiveHost(o, tee); }
catch (Exception e) { Console.Error.WriteLine($"error: {e.Message}"); return 2; }

var api = new HttpApi(host);
if (!api.Start(o.Port, out var err))
{
    if (portGiven)
    {
        Console.Error.WriteLine($"error: cannot listen on port {o.Port} ({err}) — another live host? pass another --port or --port auto");
        return 2;
    }
    int busy = o.Port;
    o.Port = ShotClient.FreePort(o.Port + 1);   // several agents → several hosts; the shot CLI finds them via ~/.bdv-live
    host.SetPort(o.Port);
    if (!api.Start(o.Port, out err)) { Console.Error.WriteLine($"error: cannot listen on port {o.Port} ({err})"); return 2; }
    Console.WriteLine($"[live] port {busy} is taken (another live host?) — using {o.Port}");
}
Registry.Write(o.Port, host.TargetPath, host.TargetKind, o.Offscreen);
Console.WriteLine($"[live] listening on http://127.0.0.1:{o.Port}/  ({(o.Offscreen ? "offscreen" : "window")}, pid {Environment.ProcessId})");
Console.CancelKeyPress += (_, e) => { e.Cancel = true; host.RequestQuit(); };
HostGuard.Start(s => Console.WriteLine("[live] " + s));   // [wyrdmark-kernel] BDV_LIVE_PARENT_PID / BDV_LIVE_MAX_FOOTPRINT_MB
AppDomain.CurrentDomain.ProcessExit += (_, _) => Registry.Remove(o.Port);
try { host.Run(); }
finally
{
    api.Stop();
    Registry.Remove(o.Port);
}
return host.ExitCode;

static class LeakTest
{
    public static string[] ExtraArgs = Array.Empty<string>();
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    public static WeakReference Once(string mode, BuildResult r, byte[] epe, byte[]? epdb, Target t)
    {
        var alc = new RunLoadContext("leaktest-" + mode, epe, epdb, r.Libraries);   // [wyrdmark-kernel]
        if (mode == "engine-only") _ = alc.Engine.GetType("BdvEngine.Color");
        else
        {
            var asm = alc.LoadFromStream(new MemoryStream(r.Pe!), new MemoryStream(r.Pdb!));
            if (mode == "invoke" || mode == "run")
            {
                var host = new Dictionary<string, object?> { ["args"] = new[] { t.Path, "--nostats" }.Concat(ExtraArgs).ToArray(), ["mute"] = true,
                    ["viewProxy"] = (Func<Silk.NET.Windowing.IView, Func<Silk.NET.Maths.Vector2D<int>>, Func<Silk.NET.Maths.Vector2D<int>>, Silk.NET.Windowing.IView>)ViewProxy.Create,
                    ["drive"] = (Action<IDictionary<string, object?>>)(ops => { var f = (Func<double, int>)ops["frame"]!; for (int i = 0; i < 3; i++) f(1 / 60.0); }) };
                AppContext.SetData("BdvEngine.Live.Host", host);
                try { asm.EntryPoint!.Invoke(null, asm.EntryPoint.GetParameters().Length == 0 ? null : new object[] { Array.Empty<string>() }); }
                catch (Exception e) { Console.WriteLine("invoke: " + e.GetBaseException().Message); }
                AppContext.SetData("BdvEngine.Live.Host", null);
            }
        }
        var w = new WeakReference(alc);
        alc.Unload();
        return w;
    }

    /// <summary>Walk static fields of every type in the default context looking for paths into collectible contexts.</summary>
    /// <summary>[malleus-glue] Only paths into these load contexts (null = any collectible one, e.g. the leaktest's).</summary>
    [ThreadStatic] private static HashSet<System.Runtime.Loader.AssemblyLoadContext>? _only;
    /// <summary>[malleus-glue] How deep the walk follows references (BDV_LIVE_LEAKDEPTH, default 7).</summary>
    private static readonly int MaxDepth = int.TryParse(Environment.GetEnvironmentVariable("BDV_LIVE_LEAKDEPTH"), out var md) ? md : 7;
    public static void FindRoots(HashSet<System.Runtime.Loader.AssemblyLoadContext>? only)
    {
        _only = only;
        try { FindRoots(); } finally { _only = null; }
    }

    public static void FindRoots()
    {
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        int found = 0;
        foreach (var asm in System.Runtime.Loader.AssemblyLoadContext.Default.Assemblies.ToArray())
        {
            Type[] types;
            try { types = asm.GetTypes(); } catch (System.Reflection.ReflectionTypeLoadException e) { types = e.Types.Where(x => x != null).ToArray()!; }
            foreach (var ty in types)
            {
                if (ty.ContainsGenericParameters) continue;
                System.Reflection.FieldInfo[] fields;
                try { fields = ty.GetFields(System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic); } catch { continue; }
                foreach (var f in fields)
                {
                    if (f.FieldType.IsPrimitive || f.IsLiteral || f.DeclaringType == typeof(LeakTest)) continue;   // [malleus-glue] not our own
                    object? v;
                    try { v = f.GetValue(null); } catch { continue; }
                    if (v == null) continue;
                    var path = Walk(v, 0, seen);
                    if (path != null && found++ < 15) Console.WriteLine($"  ROOT {asm.GetName().Name}: {ty.FullName}.{f.Name} -> {path}");
                }
            }
        }
        if (found == 0) Console.WriteLine("  no static root found (GC handle / native / thread-local?)");
    }

    private static bool InCollectible(Type t) => InCollectible(t.Assembly);
    private static bool InCollectible(System.Reflection.Assembly a) => System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(a) is { IsCollectible: true } c && (_only == null || _only.Contains(c));

    private static string? Walk(object o, int depth, HashSet<object> seen)
    {
        if (depth > MaxDepth || !seen.Add(o)) return null;
        var t = o.GetType();
        if (InCollectible(t)) return t.FullName;
        if (o is Type ty) return InCollectible(ty) ? "Type " + ty.FullName : null;
        if (o is System.Reflection.MemberInfo mi) return mi.DeclaringType != null && InCollectible(mi.DeclaringType) ? "Member " + mi : null;
        if (o is System.Reflection.Assembly a) return InCollectible(a) ? "Assembly " + a.GetName().Name : null;
        if (o is Delegate d)
        {
            foreach (var inv in d.GetInvocationList())
            {
                if (InCollectible(inv.Method.DeclaringType ?? typeof(object))) return "Delegate " + inv.Method;
                if (inv.Target != null && Walk(inv.Target, depth + 1, seen) is { } p) return "Delegate.Target -> " + p;
            }
            return null;
        }
        if (o is string || t.IsPrimitive || t.IsPointer) return null;
        if (o is System.Collections.IEnumerable en && o is not System.Collections.IDictionary)
        {
            int i = 0;
            try { foreach (var item in en) { if (item != null && Walk(item, depth + 1, seen) is { } p) return $"[{i}] -> {p}"; if (++i > 5000) break; } } catch { }
        }
        if (o is System.Collections.IDictionary dict)
        {
            try { foreach (System.Collections.DictionaryEntry e in dict) { if (Walk(e.Key, depth + 1, seen) is { } pk) return $"key -> {pk}"; if (e.Value != null && Walk(e.Value, depth + 1, seen) is { } pv) return $"[{e.Key}] -> {pv}"; } } catch { }
        }
        if (t.IsArray) return null;
        for (var bt = t; bt != null && bt != typeof(object); bt = bt.BaseType)
        foreach (var f in bt.GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly))
        {
            if (f.FieldType.IsPrimitive || f.FieldType.IsPointer) continue;
            object? v;
            try { v = f.GetValue(o); } catch { continue; }
            if (v != null && Walk(v, depth + 1, seen) is { } p) return $"{t.Name}.{f.Name} -> {p}";
        }
        return null;
    }
}
