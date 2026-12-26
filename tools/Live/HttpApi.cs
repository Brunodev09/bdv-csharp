using System.Collections.Specialized;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace BdvLive;

/// <summary>Localhost control API of a live host (default port 5320):
/// <c>/status</c>, <c>/log?n=</c>, <c>/errors</c>, <c>/shot?out=&amp;frames=&amp;size=&amp;dt=&amp;keep=&amp;args=</c> (or repeated
/// <c>arg=</c>), <c>/run?target=&amp;args=&amp;wait=load|exit&amp;frames=&amp;dt=</c>, <c>/stop</c>.</summary>
sealed class HttpApi
{
    private readonly LiveHost _host;
    private HttpListener? _listener;

    public HttpApi(LiveHost host) => _host = host;

    public bool Start(int port, out string? error)
    {
        error = null;
        var l = new HttpListener();
        l.Prefixes.Add($"http://127.0.0.1:{port}/");
        l.Prefixes.Add($"http://localhost:{port}/");
        try { l.Start(); }
        catch (Exception e) { error = e.Message; return false; }
        _listener = l;
        new Thread(Loop) { IsBackground = true, Name = "bdv-live-http" }.Start();
        return true;
    }

    public void Stop() { try { _listener?.Stop(); } catch { } }

    private void Loop()
    {
        while (_listener is { IsListening: true })
        {
            HttpListenerContext ctx;
            try { ctx = _listener.GetContext(); }
            catch { return; }
            _ = Task.Run(() => Handle(ctx));
        }
    }

    private async Task Handle(HttpListenerContext ctx)
    {
        string body;
        int status = 200;
        string type = "application/json; charset=utf-8";
        try
        {
            var q = ctx.Request.QueryString;
            string? refusal = BdvEngine.Dev.LocalOnly.Refusal(ctx.Request);
            switch (refusal != null ? "refused" : ctx.Request.Url!.AbsolutePath.TrimEnd('/'))
            {
                case "refused":
                    status = 403;
                    body = new JsonObject { ["ok"] = false, ["error"] = refusal }.ToJsonString();
                    break;
                case "/status": body = _host.StatusJson(); break;
                case "/errors": body = _host.ErrorsJson(); break;
                case "/log":
                    body = string.Join("\n", _host.LogTail(Int(q, "n") ?? 200)) + "\n";
                    type = "text/plain; charset=utf-8";
                    break;
                case "/shot": body = await Await(ParseShot(q), Int(q, "timeout") ?? 900); break;
                case "/run":
                    body = await Await(new RunCommand
                    {
                        Target = q["target"],
                        Args = Args(q),
                        Wait = q["wait"] ?? "load",
                        MaxFrames = Int(q, "frames") ?? 100_000,
                        Dt = Dbl(q, "dt") ?? 1.0 / 60.0,
                    }, Int(q, "timeout") ?? 900);
                    break;
                case "/stop": body = await Await(new StopCommand(), 30); break;
                // [console] the C# console (docs/native/console.md): code in the POST body (or ?code=), options in the query
                case "/eval": body = await _host.Eval("cs", await Code(ctx), Opts(q)); break;
                case "/input": body = await _host.Eval("input", await Code(ctx), Opts(q)); break;
                case "/complete": body = await _host.Eval("complete", await Code(ctx), Opts(q)); break;
                case "/time": body = await _host.Eval("time", "", Opts(q)); break;
                case "/dbg": body = await _host.Eval("help", "", Opts(q)); break;
                case "/eval/reset": body = await _host.Eval("reset", "", Opts(q)); break;
                case var ep when ep.StartsWith("/editor", StringComparison.Ordinal):
                {
                    var cmd = new EditorCommand { Name = ep.Length > 8 ? ep[8..] : "help" };
                    foreach (string? k in q.AllKeys) if (k != null) cmd.Query[k] = q[k] ?? "";
                    body = await Await(cmd, Int(q, "timeout") ?? 120);
                    break;
                }
                case "/roots":   // diagnostics: which static caches still reference finished runs
                    for (int i = 0; i < 8; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); }
                    LeakTest.FindRoots();
                    body = string.Join("\n", _host.LogTail(20)) + "\n";
                    type = "text/plain; charset=utf-8";
                    break;
                case "/window": body = _host.CaptureWindow(Path.GetFullPath(q["out"] ?? throw new ArgumentException("out= is required"))); break;
                case "":
                    type = "text/plain; charset=utf-8";
                    body = "BdvEngine live host\n  /status  /log?n=200  /errors\n  /shot?out=/abs/x.png&frames=30&size=1600x900&dt=0.016667&keep=0&args=--night%200.9\n" +
                           "  /run?target=sketches/x.cs&args=...&wait=load|exit&frames=N\n  /stop\n" +
                           "  /editor/<cmd>?...  (editor hosts: tree select inspect set get undo redo play pause step frames camera screenshot console source context owners state stats reload)\n" +
                           "  POST /eval  (C# snippet in the body; ?timeout=S&depth=N&items=N&privates=1&shot=/abs.png&shotSize=WxH)\n" +
                           "  POST /input (hold W 2s; turn 30; press Space; ...)   /time?pause=1|0&scale=0.5&step=N   POST /complete?pos=N   /dbg   /eval/reset\n";
                    break;
                default: status = 404; body = "{\"ok\":false,\"error\":\"unknown endpoint\"}"; break;
            }
        }
        catch (Exception e)
        {
            status = 400;
            body = new JsonObject { ["ok"] = false, ["error"] = e.Message }.ToJsonString();
        }
        try
        {
            var bytes = Encoding.UTF8.GetBytes(body);
            ctx.Response.StatusCode = status;
            ctx.Response.ContentType = type;
            ctx.Response.ContentLength64 = bytes.Length;
            await ctx.Response.OutputStream.WriteAsync(bytes);
            ctx.Response.Close();
        }
        catch { /* client went away */ }
    }

    private ShotCommand ParseShot(NameValueCollection q)
    {
        var outPath = q["out"];
        if (string.IsNullOrWhiteSpace(outPath)) throw new ArgumentException("out= is required (absolute .png path)");
        outPath = Path.GetFullPath(outPath);
        var size = q["size"];
        if (size != null && !System.Text.RegularExpressions.Regex.IsMatch(size, @"^\d+x\d+$")) throw new ArgumentException("size must be WxH");
        return new ShotCommand
        {
            Out = outPath,
            Frames = Int(q, "frames"),
            Size = size,
            Dt = Dbl(q, "dt") ?? 1.0 / 60.0,
            Keep = q["keep"] is "1" or "true",
            Args = Args(q),
        };
    }

    /// <summary>[console] The request's code: the POST body, else <c>?code=</c>.</summary>
    private static async Task<string> Code(HttpListenerContext ctx)
    {
        if (ctx.Request.HasEntityBody)
        {
            using var r = new StreamReader(ctx.Request.InputStream, ctx.Request.ContentEncoding ?? Encoding.UTF8);
            return await r.ReadToEndAsync();
        }
        return ctx.Request.QueryString["code"] ?? "";
    }

    private static Dictionary<string, string> Opts(NameValueCollection q)
    {
        var d = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string? k in q.AllKeys) if (k != null && k != "code") d[k] = q[k] ?? "";
        return d;
    }

    private static string[]? Args(NameValueCollection q)
    {
        var list = q.GetValues("arg");
        if (list != null) return list;
        var s = q["args"];
        return s == null ? null : Proc.SplitArgs(s);
    }

    private static int? Int(NameValueCollection q, string k) => int.TryParse(q[k], out var v) ? v : null;
    private static double? Dbl(NameValueCollection q, string k) =>
        double.TryParse(q[k], NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;

    private async Task<string> Await(Command c, int timeoutS)
    {
        _host.Enqueue(c);
        // [malleus-glue] WaitAsync: no timer left behind once the command is done (see LiveHost.Eval)
        try { return await c.Done.Task.WaitAsync(TimeSpan.FromSeconds(timeoutS)); }
        catch (TimeoutException) { return new JsonObject { ["ok"] = false, ["error"] = $"timed out after {timeoutS} s (the host is still working on it)" }.ToJsonString(); }
    }
}
