using System.Diagnostics;
using System.Globalization;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json.Nodes;

namespace BdvLive;

/// <summary>
/// <c>Live shot &lt;target&gt; &lt;out.png&gt; [--frames N] [--size WxH] [--dt S] [--keep] [--port P] [--start] [--timeout S] -- &lt;app args&gt;</c>
/// (wrapped by <c>tools/bdv-shot</c>). Uses the live host serving that target when one is running; with
/// <c>--start</c> launches a headless one in the background first (later shots reuse it); otherwise falls back
/// to a plain one-shot <c>dotnet run … --shot</c>. Prints one JSON line on stdout; exit code 0 when ok.
/// <c>--keep</c> continues the host's running program (N more frames); without <c>--</c> it keeps that program's args,
/// with <c>-- args</c> they must equal them (a running program can't take new ones). When it can't continue, the shot
/// starts the program fresh and says why (<c>"kept": false</c> + <c>keepNote</c>, and a line on stderr).
/// </summary>
static class ShotClient
{
    public static int Run(string[] argv)
    {
        var opts = new List<string>();
        var appArgs = new List<string>();
        int dd = Array.IndexOf(argv, "--");
        bool argsGiven = dd >= 0;   // `--` present (even with nothing after it): these are the app args
        if (dd >= 0) { opts.AddRange(argv[..dd]); appArgs.AddRange(argv[(dd + 1)..]); }
        else opts.AddRange(argv);
        string? target = null, outPng = null, size = null, frames = null, dt = null;
        int? port = null; bool keep = false, start = false, noFallback = false; int timeout = 900;
        for (int i = 0; i < opts.Count; i++)
        {
            string a = opts[i];
            string Next() => i + 1 < opts.Count ? opts[++i] : throw new ArgumentException($"{a} needs a value");
            switch (a)
            {
                case "--frames": frames = Next(); break;
                case "--size": size = Next(); break;
                case "--dt": dt = Next(); break;
                case "--port": port = int.Parse(Next()); break;
                case "--keep": keep = true; break;
                case "--start": start = true; break;
                case "--no-fallback": noFallback = true; break;
                case "--timeout": timeout = int.Parse(Next()); break;
                case "--project": target = Next(); break;
                default:
                    if (a.StartsWith("--")) throw new ArgumentException($"unknown option {a} (app arguments go after --)");
                    if (target == null) target = a; else if (outPng == null) outPng = a;
                    else throw new ArgumentException($"unexpected argument {a}");
                    break;
            }
        }
        if (target == null || outPng == null)
        {
            Console.Error.WriteLine("usage: bdv-shot <sketch.cs | project dir> <out.png> [--frames N] [--size WxH] [--dt S] [--keep] [--port P] [--start] -- <app args>");
            return 2;
        }
        var sw = Stopwatch.StartNew();
        var cwd = Directory.GetCurrentDirectory();
        var t = Target.Resolve(target, cwd);
        outPng = Path.GetFullPath(outPng, cwd);

        int? hostPort = FindHost(t, port);
        if (hostPort == null && start) hostPort = StartHost(t, appArgs, timeout);
        if (hostPort != null)
        {
            var q = new List<string> { "out=" + Uri.EscapeDataString(outPng) };
            if (frames != null) q.Add("frames=" + frames);
            if (size != null) q.Add("size=" + size);
            if (dt != null) q.Add("dt=" + dt);
            if (keep) q.Add("keep=1");
            foreach (var a in appArgs) q.Add("arg=" + Uri.EscapeDataString(a));
            // explicit: no app args (don't inherit the host's) — except --keep without `--`: the running program's args
            if (appArgs.Count == 0 && (argsGiven || !keep)) q.Add("args=");
            q.Add("timeout=" + timeout);
            string json;
            try { json = Get(hostPort.Value, "/shot?" + string.Join('&', q), timeout + 30); }
            catch (Exception e)
            {
                Console.Error.WriteLine($"[bdv-shot] live host on port {hostPort} failed: {e.Message}");
                if (noFallback) return 1;
                return Fallback(t, outPng, frames, size, dt, appArgs, sw, keep);
            }
            var node = JsonNode.Parse(json)!.AsObject();
            node["via"] = $"live:{hostPort}";
            node["clientMs"] = Math.Round(sw.Elapsed.TotalMilliseconds);
            Console.WriteLine(node.ToJsonString());
            Summary(node);
            return node["ok"]?.GetValue<bool>() == true ? 0 : 1;
        }
        if (noFallback) { Console.Error.WriteLine("[bdv-shot] no live host for this target"); return 1; }
        return Fallback(t, outPng, frames, size, dt, appArgs, sw, keep);
    }

    private static void Summary(JsonObject n)
    {
        string S(string k) => n[k]?.ToString() ?? "-";
        Console.Error.WriteLine($"[bdv-shot] {(n["ok"]?.GetValue<bool>() == true ? "ok" : "FAILED")} {S("path")}  total {S("totalMs")} ms " +
                                $"(compile {S("compileMs")}, load {S("loadMs")}, step {S("stepMs")}, capture {S("captureMs")})  via {S("via")}");
        if (n["kept"] is JsonNode kept)
            Console.Error.WriteLine(kept.GetValue<bool>()
                ? $"[bdv-shot] --keep: continued run {S("run")} to frame {S("frame")} ({S("stepped")} more){(n["keepNote"] != null ? " — " + S("keepNote") : "")}"
                : $"[bdv-shot] --keep: {S("keepNote")}");
        if (n["error"] != null) Console.Error.WriteLine($"[bdv-shot] {S("error")}");
        if (n["errors"] is JsonArray errs) foreach (var e in errs.Take(20)) Console.Error.WriteLine("  " + e);
        if (n["crash"] != null) Console.Error.WriteLine(S("crash"));
    }

    /// <summary>A host serving this target: --port if given, else the registry (~/.bdv-live).</summary>
    public static int? FindHost(Target t, int? port)
    {
        var ports = port != null ? new List<int> { port.Value } : Registry.Live().Where(e => SamePath(e.Target, t.Path)).Select(e => e.Port).ToList();
        foreach (var p in ports)
        {
            try
            {
                var st = JsonNode.Parse(Get(p, "/status", 3))!;
                if (SamePath(st["target"]!.GetValue<string>(), t.Path)) return p;
                if (port != null) Console.Error.WriteLine($"[bdv-shot] host on port {p} serves {st["target"]}, not {t.Path}");
            }
            catch { }
        }
        return null;
    }

    private static bool SamePath(string a, string b) =>
        string.Equals(Path.GetFullPath(a).TrimEnd('/'), Path.GetFullPath(b).TrimEnd('/'), StringComparison.Ordinal);

    public static string Get(int port, string pathAndQuery, int timeoutS)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(timeoutS) };
        return http.GetStringAsync($"http://127.0.0.1:{port}{pathAndQuery}").GetAwaiter().GetResult();
    }

    public static int FreePort(int from = 5321)
    {
        var used = Registry.Live().Select(e => e.Port).ToHashSet();
        for (int p = from; p < from + 200; p++)
        {
            if (used.Contains(p)) continue;
            try { var l = new TcpListener(System.Net.IPAddress.Loopback, p); l.Start(); l.Stop(); return p; }
            catch { }
        }
        throw new InvalidOperationException("no free port");
    }

    /// <summary>Start a headless live host for the target in the background (it outlives this command).</summary>
    private static int? StartHost(Target t, List<string> appArgs, int timeoutS)
    {
        int port = FreePort();
        var exe = Environment.ProcessPath!;
        Directory.CreateDirectory(Registry.Dir);
        var log = Path.Combine(Registry.Dir, $"{port}.log");
        var cmd = $"nohup {Proc.Quote(exe)} {Proc.Quote(t.IsSketch ? t.Path : t.Path)} --offscreen --port {port} -- " +
                  string.Join(' ', appArgs.Select(Proc.Quote)) + $" > {Proc.Quote(log)} 2>&1 < /dev/null &";
        var psi = new ProcessStartInfo("/bin/sh") { UseShellExecute = false, WorkingDirectory = Directory.GetCurrentDirectory() };
        psi.ArgumentList.Add("-c"); psi.ArgumentList.Add(cmd);
        Process.Start(psi)!.WaitForExit();
        Console.Error.WriteLine($"[bdv-shot] started a live host on port {port} (log {log})");
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed.TotalSeconds < timeoutS)
        {
            Thread.Sleep(250);
            try
            {
                var st = JsonNode.Parse(Get(port, "/status", 2))!;
                if (st["build"] != null) return port;   // first build finished (ok or not): ready to serve
            }
            catch { }
        }
        Console.Error.WriteLine("[bdv-shot] the live host did not come up in time");
        return null;
    }

    /// <summary>No live host: a plain one-shot run, exactly what you'd type by hand.</summary>
    private static int Fallback(Target t, string outPng, string? frames, string? size, string? dt, List<string> appArgs, Stopwatch sw, bool keep = false)
    {
        string? keepNote = keep ? "not continued: no live host serves this target, so no program is running — a one-shot `dotnet run` starts it fresh (--start launches a host; later --keep shots continue its program)" : null;
        if (keepNote != null) Console.Error.WriteLine($"[bdv-shot] --keep: {keepNote}");
        var psi = new ProcessStartInfo("dotnet") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        psi.ArgumentList.Add("run");
        if (t.IsSketch) { psi.ArgumentList.Add(t.Path); psi.WorkingDirectory = Directory.GetCurrentDirectory(); }
        else psi.WorkingDirectory = t.Path;
        psi.ArgumentList.Add("--");
        foreach (var a in appArgs) psi.ArgumentList.Add(a);
        psi.ArgumentList.Add("--shot"); psi.ArgumentList.Add(outPng);
        if (frames != null) { psi.ArgumentList.Add("--frames"); psi.ArgumentList.Add(frames); }
        if (size != null) { psi.ArgumentList.Add("--size"); psi.ArgumentList.Add(size); }
        if (dt != null) psi.Environment["BDV_FIXED_DT"] = dt;
        Console.Error.WriteLine($"[bdv-shot] no live host for {t.Path}: one-shot `dotnet run` (start one with `tools/bdv-live` or pass --start)");
        using var p = Process.Start(psi)!;
        var tail = new List<string>();
        void Pump(StreamReader r) { string? l; while ((l = r.ReadLine()) != null) { Console.Error.WriteLine(l); lock (tail) { tail.Add(l); if (tail.Count > 40) tail.RemoveAt(0); } } }
        var t1 = Task.Run(() => Pump(p.StandardOutput));
        var t2 = Task.Run(() => Pump(p.StandardError));
        p.WaitForExit(); t1.Wait(); t2.Wait();
        bool ok = p.ExitCode == 0 && File.Exists(outPng) && File.GetLastWriteTimeUtc(outPng) > DateTime.UtcNow - sw.Elapsed - TimeSpan.FromSeconds(2);
        var j = new JsonObject
        {
            ["ok"] = ok, ["path"] = ok ? outPng : null, ["exitCode"] = p.ExitCode, ["via"] = "dotnet run",
            ["totalMs"] = Math.Round(sw.Elapsed.TotalMilliseconds), ["console"] = new JsonArray(tail.Select(l => (JsonNode?)l).ToArray()),
        };
        if (keepNote != null) { j["kept"] = false; j["keepNote"] = keepNote; }
        Console.WriteLine(j.ToJsonString());
        Console.Error.WriteLine($"[bdv-shot] {(ok ? "ok" : "FAILED")} {outPng}  total {sw.Elapsed.TotalMilliseconds:0} ms via dotnet run");
        return ok ? 0 : 1;
    }
}
