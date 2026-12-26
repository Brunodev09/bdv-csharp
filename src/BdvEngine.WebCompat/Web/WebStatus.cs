using System.Net;
using System.Text;

namespace BdvEngine.Web;

/// <summary>The web host's localhost status endpoint (<c>tsnet run … --status-port N</c>, or <c>BDV_STATUS_PORT</c>):
/// <c>/status</c> — the run and its run-time console (<see cref="WebApp.StatusJson"/>: graceful gap sites hit, uncaught
/// errors, console.error / warn, with counts) — and <c>/console</c> (every entry). What agents and gates poll while a web
/// game runs outside the live host (whose own <c>/status</c> carries the same <c>"console"</c> object).</summary>
public sealed class WebStatus
{
    private readonly HttpListener _l;
    private WebStatus(HttpListener l) => _l = l;

    public static WebStatus? Start(int port)
    {
        var l = new HttpListener();
        l.Prefixes.Add($"http://127.0.0.1:{port}/");
        l.Prefixes.Add($"http://localhost:{port}/");
        try
        {
            l.Start();
        }
        catch (Exception e) { Console.Error.WriteLine($"[web] --status-port {port}: {e.Message}"); return null; }
        var s = new WebStatus(l);
        new Thread(s.Loop) { IsBackground = true, Name = "bdv-web-status" }.Start();
        Console.WriteLine($"[web] status: http://127.0.0.1:{port}/status");
        return s;
    }

    public void Stop()
    {
        try
        {
            _l.Stop();
        }
        catch { }
    }

    // [wyrdmark-editor] one endpoint per process: a plain run's BDV_STATUS_PORT (Engine.Run) and a web page's --status-port
    // (WebApp) share it instead of fighting over the port
    private static WebStatus? s_current; private static int s_currentPort;
    public static WebStatus? StartOnce(int port)
    {
        if (s_current != null && s_currentPort == port)
            return s_current;
        var s = Start(port);
        if (s != null)
        {
            s_current = s;
            s_currentPort = port;
        }
        return s;
    }

    // ── /editor/* of a page run with --editor: the docked editor's HTTP API (the live host's /editor/* endpoints,
    //    EditorApi.Handle), run on the main thread between frames ──
    private static readonly System.Collections.Concurrent.ConcurrentQueue<(string Cmd, Dictionary<string, string> Q, TaskCompletionSource<string> Done)> _editor = new();
    private static string Editor(string cmd, System.Collections.Specialized.NameValueCollection qs)
    {
        if (EditorHooks.EditorRunning?.Invoke() != true)
            return "{\"ok\":false,\"error\":\"no editor in this run (tsnet run … --editor)\"}";
        var q = new Dictionary<string, string>();
        foreach (string? k in qs.AllKeys)
            if (k != null)
                q[k] = qs[k] ?? "";
        var done = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        _editor.Enqueue((cmd, q, done));
        return done.Task.Wait(TimeSpan.FromSeconds(15)) ? done.Task.Result : "{\"ok\":false,\"error\":\"the main thread did not answer in 15 s\"}";
    }
    /// <summary>The engine's main thread, every update: answer pending <c>/editor/*</c> requests (a cheap test when none).</summary>
    public static void DrainOnMainThread()
    {
        while (_editor.TryDequeue(out var r))
        {
            try
            {
                r.Done.TrySetResult(EditorHooks.EditorRequest?.Invoke(r.Cmd, r.Q) ?? "{\"ok\":false,\"error\":\"no editor\"}");
            }
            catch (Exception e) { r.Done.TrySetResult(new System.Text.Json.Nodes.JsonObject { ["ok"] = false, ["error"] = e.Message }.ToJsonString()); }
        }
    }

    // ── [console] the C# console (docs/native/console.md): POST /eval /input /complete, GET /time /dbg — what the live host
    //    serves, for a page run by `tsnet run … --status-port N` (C#: the page's compiled modules, the engine; the compiler is
    //    the runner's Roslyn) ──
    private static string Eval(string kind, HttpListenerRequest req)
    {
        string code = "";
        if (req.HasEntityBody)
        {
            using var r = new StreamReader(req.InputStream, req.ContentEncoding ?? Encoding.UTF8);
            code = r.ReadToEnd();
        }
        else
            code = req.QueryString["code"] ?? "";
        var opts = new Dictionary<string, string> { ["kind"] = kind };
        foreach (string? k in req.QueryString.AllKeys)
            if (k != null && k != "code")
                opts[k] = req.QueryString[k] ?? "";
        double timeout = double.TryParse(opts.GetValueOrDefault("timeout"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var t) && t > 0 ? t : 30;
        var task = BdvEngine.Dev.EvalService.EvaluateAsync(code, opts);
        return task.Wait(TimeSpan.FromSeconds(timeout + 10)) ? task.Result
            : "{\"ok\":false,\"error\":\"runaway\",\"message\":\"no reply: the main thread is still busy\"}";
    }

    private static void Refuse(HttpListenerContext context, string why)
    {
        try
        {
            context.Response.StatusCode = 403;
            var bytes = Encoding.UTF8.GetBytes($"{{\"ok\":false,\"error\":\"{why}\"}}");
            context.Response.ContentType = "application/json; charset=utf-8";
            context.Response.Close(bytes, willBlock: false);
        }
        catch
        {
            // the caller went away
        }
    }

    private void Loop()
    {
        while (_l.IsListening)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = _l.GetContext();
            }
            catch { return; }
            if (BdvEngine.Dev.LocalOnly.Refusal(ctx.Request) is { } refusal)
            {
                Refuse(ctx, refusal);
                continue;
            }
            string path0 = ctx.Request.Url!.AbsolutePath.TrimEnd('/');
            if (path0 is "/eval" or "/input" or "/complete" or "/time" or "/dbg")
            {
                // an eval may wait for frames: answer it off this loop
                var c = ctx;
                Task.Run(() =>
                {
                    try
                    {
                        var body = Eval(path0 switch
                        {
                            "/eval" => "cs",
                            "/input" => "input",
                            "/complete" => "complete",
                            "/time" => "time",
                            _ => "help"
                        }, c.Request);
                        var bytes = Encoding.UTF8.GetBytes(body);
                        c.Response.ContentType = "application/json; charset=utf-8";
                        c.Response.ContentLength64 = bytes.Length;
                        c.Response.OutputStream.Write(bytes);
                    }
                    catch { }
                    finally { try { c.Response.Close(); } catch { } }
                });
                continue;
            }
            try
            {
                string path = ctx.Request.Url!.AbsolutePath.TrimEnd('/');
                string body = path switch
                {
                    "/status" or "" => WebApp.StatusJson().ToJsonString(),
                    "/console" => WebApp.StatusJson(BdvEngine.Js.JsDiag.MaxEntries)["console"]!.ToJsonString(),
                    _ when path.StartsWith("/editor/", StringComparison.Ordinal) => Editor(path["/editor/".Length..], ctx.Request.QueryString),
                    _ => "{\"ok\":false,\"error\":\"unknown path (try /status, /console, /editor/*, POST /eval)\"}",
                };
                var bytes = Encoding.UTF8.GetBytes(body);
                ctx.Response.ContentType = "application/json; charset=utf-8";
                ctx.Response.ContentLength64 = bytes.Length;
                ctx.Response.OutputStream.Write(bytes);
            }
            catch { }
            finally { try { ctx.Response.Close(); } catch { } }
        }
    }
}
