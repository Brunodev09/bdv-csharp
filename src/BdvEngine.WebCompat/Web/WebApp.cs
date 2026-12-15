using System.Text.RegularExpressions;
using BdvEngine.Dom;
using BdvEngine.Js;
using BdvEngine.Three;
using Path = System.IO.Path;

namespace BdvEngine.Web;

/// <summary>How to run a web page (a Vite project: <c>index.html</c> + its module script) — see <see cref="WebApp"/>.</summary>
public sealed class WebAppOptions
{
    /// <summary>Web root: <c>index.html</c> lives here; Vite's <c>public/</c> is served at "/".</summary>
    public string ProjectDir = "";
    public string IndexHtml = "index.html";
    /// <summary>Runs the page's <c>&lt;script type="module"&gt;</c> (the compiled program's module inits, in ESM order).</summary>
    public Action? Entry;
    /// <summary>CSS viewport (Chrome reference shots use 1600x900, deviceScaleFactor 1). <c>--size WxH</c> overrides.</summary>
    public int Width = 1600, Height = 900;
    /// <summary>Window title (default: the page's <c>&lt;title&gt;</c>).</summary>
    public string? Title;
    /// <summary><c>location.search</c> ("a=1&amp;b=2" or "?a=1&amp;b=2"); null = from the app's arguments (<see cref="WebApp.QueryFromArgs"/>).</summary>
    public string? Query;
    /// <summary>The app's own command-line arguments (what follows <c>--</c>); null = taken from the process command line.</summary>
    public string[]? Args;
    /// <summary>Scripted input, e.g. <c>"30:click #start; 40:key Space; 50:type hello"</c> (also <c>--input "…"</c>); see <see cref="WebApp"/>.</summary>
    public string? Input;
    /// <summary>Deterministic run spec (also <c>--vt "…"</c>): see <see cref="WebHarness"/>.</summary>
    public string? VirtualTime;
}

/// <summary>
/// The web app host: runs a compiled web page (TypeScript three.js / DOM / Canvas2D / WebAudio game compiled by tsnet)
/// the way a browser runs it.
/// <para><b>Page.</b> <c>index.html</c> becomes the engine document (<see cref="BdvEngine.Dom"/>): <c>&lt;html&gt;</c> / <c>&lt;body&gt;</c>
/// attributes, <c>&lt;title&gt;</c>, inline <c>&lt;style&gt;</c>, <c>&lt;link rel="stylesheet"&gt;</c> to local CSS (inlined, its
/// <c>url()</c>s rebased), Google Fonts links / <c>@import</c>s (each family mapped to a bundled font, an installed one or a
/// fallback — one report line per family), the body markup without <c>&lt;script&gt;</c>s (the module script's src is
/// <see cref="EntryScript"/>: the program <see cref="WebAppOptions.Entry"/> implements). <c>&lt;meta&gt;</c> / icons are ignored.</para>
/// <para><b>Event loop</b> (per engine frame, like Chrome): input events → DOM listeners, tasks + microtasks, due timers
/// (<c>JsTimers</c> and the DOM's), requestAnimationFrame callbacks (<c>JsTimers</c>, <c>window</c> and <c>THREE</c> share one
/// queue; timestamp = the frame time), every renderer's <c>setAnimationLoop</c> callback, then the DOM paints. The page
/// clock (<c>performance.now()</c>, rAF timestamps, <c>event.timeStamp</c>) is the engine clock: deterministic under
/// <c>--fixed-dt</c> (where it advances 1 µs per <c>performance.now()</c> call inside a frame, so busy-wait loops end).
/// Uncaught exceptions of callbacks and unhandled rejections are printed with their stack (TS file:line through
/// <c>#line</c>) and the page keeps running; <see cref="UncaughtErrors"/> counts them.</para>
/// <para><b>Canvas.</b> The first <c>new WebGLRenderer()</c> without a canvas draws to the window; its <c>domElement</c> is a
/// DOM <c>&lt;canvas&gt;</c> (<see cref="HTMLCanvasElement.isWebGLSurface"/>) — append it anywhere, size it with CSS / <c>setSize</c>; the
/// DOM paints the 3D frame in its place (page background below, UI above) and it receives pointer / wheel / keyboard
/// events. Further renderers without a canvas get their own offscreen canvas, like browser canvases.</para>
/// <para><b>location.search</b> = <see cref="WebAppOptions.Query"/>, else <c>--query "a=1&amp;b=2"</c> / <c>BDV_QUERY</c> verbatim, else
/// the app's <c>--key value</c> arguments (bare <c>--flag</c> → <c>flag=1</c>) minus the engine / host flags
/// (<see cref="HostFlags"/>: shot, frames, size, offscreen, fixed-dt, nostats, exit-after, dpr, no-vsync, editor, input; `--title` reaches the page).
/// The app's arguments are <see cref="WebAppOptions.Args"/>, else what follows <c>--</c> on the command line (else all of it).</para>
/// <para><b>URLs</b> (<see cref="ResolveUrl"/>): page URLs resolve against "/index.html"; a path is looked up in
/// <c>ProjectDir/public</c> first, then <c>ProjectDir</c> (Vite's dev server); <see cref="Origin"/> URLs and absolute file paths
/// work too. <c>img.src</c>, CSS <c>url()</c>, <c>@font-face</c> and three's <c>TextureLoader</c> use it.</para>
/// <para><b>Scripted input</b> (<c>--input</c> / <see cref="WebAppOptions.Input"/>): <c>"frame:action; …"</c> with actions
/// <c>move X Y</c>, <c>click X Y</c>, <c>click &lt;selector&gt;</c>, <c>down [button]</c>, <c>up [button]</c>, <c>key &lt;Key&gt;</c> (Silk key name:
/// Space, A, Escape, Left…), <c>keydown / keyup &lt;Key&gt;</c>, <c>type &lt;text&gt;</c>, <c>wheel N</c>, <c>exit</c>; run after that frame's callbacks,
/// seen by the page on the next frame (the real input path: <see cref="SimulatedInput"/>).</para>
/// </summary>
public static class WebApp
{
    /// <summary>The page's origin (<c>location.origin</c>; <see cref="ModuleUrl"/> URLs start with it).</summary>
    public const string Origin = "http://localhost";

    /// <summary>The web root of the running app (absolute).</summary>
    public static string ProjectDir { get; private set; } = "";
    /// <summary>The <c>src</c> of the page's module script (<c>"/src/main.ts"</c>), or null.</summary>
    public static string? EntryScript
    {
        get; internal set;
    }
    /// <summary>True while <see cref="Run"/> runs.</summary>
    public static bool IsRunning
    {
        get; private set;
    }
    /// <summary>Uncaught exceptions / unhandled rejections reported so far (the module script's included).</summary>
    public static int UncaughtErrors
    {
        get; private set;
    }
    /// <summary>The module script (<see cref="WebAppOptions.Entry"/>) threw.</summary>
    public static bool EntryFailed
    {
        get; private set;
    }
    /// <summary>Engine frames the page has run.</summary>
    public static int FrameCount
    {
        get; private set;
    }

    /// <summary>Engine / host command-line flags that never reach <c>location.search</c> (name → takes a value). Not
    /// <c>--title</c>: a page's window title is its <c>document.title</c>, and pages use <c>?title=</c> themselves (MALLEUS's
    /// <c>?title=0</c> skips its title screen).</summary>
    public static readonly IReadOnlyDictionary<string, bool> HostFlags = new Dictionary<string, bool>
    {
        ["shot"] = true,
        ["frames"] = true,
        ["size"] = true,
        ["fixed-dt"] = true,
        ["exit-after"] = true,
        ["dpr"] = true,
        ["input"] = true,
        ["vt"] = true,
        ["bench"] = true,
        ["bench-warm"] = true,
        ["bench-warm-frames"] = true,
        ["bench-ready"] = true,
        ["offscreen"] = false,
        ["nostats"] = false,
        ["no-vsync"] = false,
        ["editor"] = false,
        ["mute"] = false,
        ["gl"] = false,
        ["webgpu"] = false,
        ["runtime-report"] = true,
        ["status-port"] = true,
        ["console"] = false,
        ["hidden"] = false,
    };

    private static WebAppOptions _opts = new();
    private static WebHarness? _harness;
    private static List<(int frame, string action)> _script = new();
    private static bool? _pageBackground;
    private static bool _warnedDetached;

    /// <summary>Boot the window and run the page; returns when the app exits (window closed, <c>--shot</c> taken,
    /// <see cref="Exit"/>).</summary>
    public static void Run(WebAppOptions o)
    {
        _opts = o;
        ProjectDir = Path.GetFullPath(string.IsNullOrEmpty(o.ProjectDir) ? "." : o.ProjectDir);
        var indexPath = Path.Combine(ProjectDir, o.IndexHtml);
        if (!File.Exists(indexPath))
            throw new FileNotFoundException($"WebApp: no {o.IndexHtml} in {ProjectDir}", indexPath);
        string html = File.ReadAllText(indexPath);
        var appArgs = o.Args ?? AppArgsFromCommandLine();
        string query = o.Query ?? QueryFromArgs(appArgs);
        _script = ParseInput(o.Input ?? ArgValue(appArgs, "--input") ?? ArgValue(BdvEngine.Dev.LiveHosting.CommandLineArgs(), "--input"));
        // --vt "seed=1;frames=60;…": deterministic run (virtual time, seeded Math.random) for comparisons with Chrome
        _harness = WebHarness.Install(o.VirtualTime ?? ArgValue(appArgs, "--vt") ?? ArgValue(BdvEngine.Dev.LiveHosting.CommandLineArgs(), "--vt"));
        if (Engine.Benchmarking)
            Engine.BenchReadyProbe ??= WebHarness.PageReady;   // --bench: measure once a game is playing
        // localStorage per page origin, as a browser keeps it (one dev server per project): not the working directory's file
        // that every page run from there would share. BDV_LOCALSTORAGE=file overrides.
        Storage.FilePath = Environment.GetEnvironmentVariable("BDV_LOCALSTORAGE") is { Length: > 0 } lsPath ? lsPath : OriginStoragePath(ProjectDir);
        // IndexedDB per page origin too (a browser keeps both per origin): next to the page's localStorage — `indexeddb/` in
        // its folder, or `<file>.indexeddb/` beside a BDV_LOCALSTORAGE file — not one folder every web game shares.
        // BDV_INDEXEDDB_DIR overrides; databases an older build kept in the shared folder are copied over on first open.
        if (IDBFactory.directory == null && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("BDV_INDEXEDDB_DIR")))
        {
            IdbStorage.LegacyRoot = IdbStorage.DefaultRoot();
            IDBFactory.directory = Environment.GetEnvironmentVariable("BDV_LOCALSTORAGE") is { Length: > 0 } ls2
                ? Path.ChangeExtension(Path.GetFullPath(ls2), null) + ".indexeddb"
                : Path.Combine(Path.GetDirectoryName(Storage.FilePath)!, "indexeddb");
        }
        // canvases blend like Chrome's GPU-accelerated 2D canvas (BDV_CANVAS_GPU=0: its software canvas)
        Canvas2D.EmulateChromeGpuCanvas = Environment.GetEnvironmentVariable("BDV_CANVAS_GPU") != "0";
        // --mute: no audio device (the page's AudioContexts render to the null sink at the wall-clock rate; BDV_AUDIO_CAPTURE
        // still records them)
        if (BdvEngine.Dev.LiveHosting.CommandLineArgs().Contains("--mute") || appArgs.Contains("--mute"))
            AudioManager.Disabled = true;
        string title = o.Title ?? WebPage.TitleOf(html) ?? Path.GetFileName(ProjectDir);
        InstallHooks();
        // the run-time console (graceful engine gaps, uncaught errors, console.error / warn): the F12 overlay, /status
        // (--status-port N), the summary and --runtime-report file.json on exit (docs/TSNET.md §12)
        BdvEngine.Dev.DevConsole.Enabled = true;
        var statusPort = ArgValue(appArgs, "--status-port") ?? ArgValue(BdvEngine.Dev.LiveHosting.CommandLineArgs(), "--status-port") ?? Environment.GetEnvironmentVariable("BDV_STATUS_PORT");
        var status = int.TryParse(statusPort, out var sp) && sp > 0 ? WebStatus.StartOnce(sp) : null;   // [wyrdmark-editor] (Engine.Run may have started it from BDV_STATUS_PORT)
        IsRunning = true;
        try
        {
            ThreeApp.Run(app => Boot(html, query), title, o.Width, o.Height);
        }
        finally
        {
            IsRunning = false;
            try
            {
                Storage.Local.Flush();
            }
            catch { }   // (a hosted run's localStorage: no ProcessExit hook, see Storage)
            status?.Stop();
            Console.Out.Flush();
            Console.WriteLine(JsDiag.Summary(ProjectDir));
            var report = ArgValue(appArgs, "--runtime-report") ?? ArgValue(BdvEngine.Dev.LiveHosting.CommandLineArgs(), "--runtime-report");
            if (report != null)
            {
                try
                {
                    File.WriteAllText(report, StatusJson().ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
                }
                catch (Exception e) { Console.Error.WriteLine($"[web] --runtime-report {report}: {e.Message}"); }
            }
        }
    }

    /// <summary>The web host's <c>/status</c> (<c>--status-port N</c>) and <c>--runtime-report</c> JSON: the run and its
    /// run-time console (<see cref="JsDiag.ToJson"/>).</summary>
    public static System.Text.Json.Nodes.JsonObject StatusJson(int maxEntries = 200) => new()
    {
        ["ok"] = true,
        ["kind"] = "web",
        ["pid"] = Environment.ProcessId,
        ["project"] = ProjectDir,
        ["running"] = IsRunning,
        ["frames"] = FrameCount,
        ["uncaughtErrors"] = UncaughtErrors,
        ["entryFailed"] = EntryFailed,
        ["console"] = JsDiag.ToJson(maxEntries),
    };

    /// <summary>Where a page's localStorage lives: the user's application data, one folder per project directory
    /// (<c>~/Library/Application Support/BdvEngine/web-storage/&lt;name&gt;-&lt;hash&gt;/localStorage.json</c> on macOS).</summary>
    public static string OriginStoragePath(string projectDir)
    {
        string full = Path.GetFullPath(projectDir).TrimEnd(Path.DirectorySeparatorChar);
        string hash = Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(full)))[..8].ToLowerInvariant();
        string root = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.DoNotVerify);
        if (string.IsNullOrEmpty(root))
            root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".bdv");
        return Path.Combine(root, "BdvEngine", "web-storage", $"{Path.GetFileName(full)}-{hash}", "localStorage.json");
    }

    private static void Boot(string html, string query)
    {
        // the page's event loop replaces ThreeApp's requestAnimationFrame queue (set before any page code can ask for frames)
        ThreeApp.FrameDriver = Frame;
        WebGLRenderer.WindowElementFactory = r => HTMLCanvasElement.ForSurface(new WebGLRenderer.WindowSurface(r), (int)Math.Floor(r.getPixelRatio() * THREE.window.innerWidth), (int)Math.Floor(r.getPixelRatio() * THREE.window.innerHeight));
        WebGLRenderer.BrowserCanvases = true;
        WebGLRenderer.LoopsViaRaf = true;
        DOM.whiteCanvas = true;
        DOM.location.pathname = "/";
        DOM.location.search = query;
        SetPageBackground(true);
        WebPage.Load(html);
        // the module script: compiled module inits in ESM order, then its microtask checkpoint
        try
        {
            _opts.Entry?.Invoke();
        }
        catch (Exception e) { EntryFailed = true; ReportError(e, "module script " + (EntryScript ?? "")); }
        JsEventLoop.RunMicrotasks();
        // module scripts are deferred: DOMContentLoaded after them, load on the next task
        try
        {
            DOM.document.dispatchEvent(new DomEvent("DOMContentLoaded", new EventInit { bubbles = true }));
        }
        catch (Exception e) { ReportError(e, "DOMContentLoaded"); }
        JsEventLoop.RunMicrotasks();
        JsEventLoop.QueueTask(() => DOM.window.dispatchEvent(new DomEvent("load")));
    }

    /// <summary>One engine frame of the page (called by ThreeApp after the DOM's input / timer tick).</summary>
    private static void Frame(double engineMs)
    {
        long benchT0 = Engine.Benchmarking ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        long allocT0 = RenderStats.Enabled ? GC.GetAllocatedBytesForCurrentThread() : 0;
        try
        {
            Frame0(engineMs);
        }
        finally
        {
            if (RenderStats.Enabled)
                RenderStats.Section("allocKB.js", (GC.GetAllocatedBytesForCurrentThread() - allocT0) / 1024.0);
            // --bench: the page's JavaScript per frame (tasks, timers, rAF callbacks incl. renderer.render's submission) —
            // what Chrome's main thread runs; the engine's render section is the DOM paint + compositing
            if (Engine.Benchmarking)
                Engine.BenchSections["js"] = System.Diagnostics.Stopwatch.GetElapsedTime(benchT0).TotalMilliseconds;
        }
    }

    private static void Frame0(double engineMs)
    {
        FrameCount++;
        double ft = WebClock.FrameTime;
        JsEventLoop.RunMicrotasks();
        JsEventLoop.RunTasks();
        var vt = _harness;
        bool held = false;
        if (vt != null && vt.VirtualTimers && vt.Running)
        {
            // --vt "…;vtimers=1" (chrome_page.mjs --vtimers 1): between the frames the input / eval steps due now run (the
            // timer clock still at the frame just shown, as Playwright's input between Chrome's held frames), then the clock
            // advances a frame and the page's timers due by it fire before its animation frames — on the virtual clock once it
            // runs (a step per frame it advances, none while frames are held). Before the clock runs (loading) the frame goes
            // as without vtimers: the timers due by the frame time first, then the frame (Chrome's real-time timers run
            // between its frames, before vtime's check that starts the clock)
            vt.BeforeTimers();
            JsEventLoop.RunMicrotasks();
            held = vt.FrameStart();
            JsTimers.Advance(vt.TimerAdvance(ft, JsTimers.Now));
            JsEventLoop.RunMicrotasks();
        }
        else
        {
            // timers due by the frame time (each followed by a microtask checkpoint), then animation frames
            JsTimers.Advance(Math.Max(0, ft - JsTimers.Now));
            JsEventLoop.RunMicrotasks();
            if (vt != null)
                held = vt.FrameStart();
        }
        if (vt == null)
        {
            JsTimers.RunAnimationFrames();
            foreach (var loop in WebGLRenderer.AnimationLoops())
            {
                try
                {
                    loop(ft);
                }
                catch (Exception e) { ReportError(e, "animation loop"); }
                JsEventLoop.RunMicrotasks();
            }
        }
        else if (!held)
        {
            // deterministic run: virtual timestamps, the game clock paused when play starts, held frames skipped
            vt.PauseIfPlaying();
            JsTimers.RunAnimationFrames(vt.Now);
            foreach (var loop in WebGLRenderer.AnimationLoops())
            {
                vt.PauseIfPlaying();
                if (vt.SkipLoops)
                    continue;
                try
                {
                    loop(vt.Now);
                }
                catch (Exception e) { ReportError(e, "animation loop"); }
                JsEventLoop.RunMicrotasks();
            }
            // (animation loops normally run inside the rAF queue: WebGLRenderer.LoopsViaRaf)
        }
        UpdatePageBackground();
        // the frame's idle period (requestIdleCallback), after the page's timers and animation frames
        DOM.RunIdlePeriod();
        JsEventLoop.RunMicrotasks();
        RunScript();
        if (FrameLog.On)
            LogFrame(ft);
        if (_canvasDumpFrame > 0 && Engine.FramesRendered + 1 == _canvasDumpFrame)
        {
            // BDV_CANVAS_DUMP=file BDV_CANVAS_DUMP_FRAME=N: the page's first 2D canvas as this frame's script left it
            // (compare with --present-capture of the same frame: is the canvas shown in the frame it was drawn?)
            foreach (var c in DOM.document.getElementsByTagName("canvas"))
                if (c is HTMLCanvasElement ce && ce._surface == null)
                {
                    ce._canvas.SavePng(_canvasDump!);
                    Console.Error.WriteLine($"[web] canvas dump (frame {_canvasDumpFrame}) → {_canvasDump}");
                    break;
                }
        }
    }
    private static readonly string? _canvasDump = Environment.GetEnvironmentVariable("BDV_CANVAS_DUMP");
    private static readonly int _canvasDumpFrame = int.TryParse(Environment.GetEnvironmentVariable("BDV_CANVAS_DUMP_FRAME"), out var cdf) && _canvasDump != null ? cdf : 0;

    // BDV_FRAMELOG: the frame's rAF timestamp, how many rAF callbacks ran, the content versions of the page's 2D canvases
    // (a duplicate frame shows an unchanged version) and BDV_FRAMELOG_PROBE (a page path, e.g. __app.scene.hero.state)
    private static readonly string? _frameProbe = Environment.GetEnvironmentVariable("BDV_FRAMELOG_PROBE");
    private static void LogFrame(double ft)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append(ft.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)).Append('\t').Append(JsTimers.LastAnimationFrameCallbacks).Append('\t');
        foreach (var c in DOM.document.getElementsByTagName("canvas"))
            if (c is HTMLCanvasElement ce && ce._surface == null)
                sb.Append(ce._canvas.ContentVersion).Append(',');
        sb.Append('\t').Append(GC.CollectionCount(0)).Append(',').Append(GC.CollectionCount(1)).Append(',').Append(GC.CollectionCount(2))
          .Append(',').Append(GC.GetTotalPauseDuration().TotalMilliseconds.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture))
          .Append(',').Append(GC.GetTotalAllocatedBytes() >> 10);
        if (_frameProbe != null)
        {
            // several paths: `a.b|c.d` (tab-separated values); under --vt the harness frame first
            sb.Append('\t');
            if (WebHarness.Current is { } h)
                sb.Append("vt").Append(h.Frame).Append(' ');
            int k = 0;
            foreach (var path in _frameProbe.Split('|'))
            {
                if (k++ > 0)
                    sb.Append(' ');
                try
                {
                    sb.Append(WebHarness.ProbePath(path.Trim()));
                }
                catch (Exception e) { sb.Append('!').Append(e.GetType().Name); }
            }
        }
        FrameLog.Tag = sb.ToString();
    }

    /// <summary>The page background (root / body) is painted under the canvas when the window canvas is in the document
    /// (or no window renderer exists); a window renderer whose canvas was never appended still shows full-window, under
    /// the DOM, like a ThreeApp sketch.</summary>
    private static void UpdatePageBackground()
    {
        var r = WebGLRenderer.Current;
        bool windowRenderer = r != null && !r._implicitDefault && r._surfaceEl != null;
        bool shown = !windowRenderer || r!._surfaceEl!._connected;
        if (windowRenderer && !shown && !_warnedDetached && FrameCount > 2)
        {
            _warnedDetached = true;
            Console.Error.WriteLine("[web] the WebGL canvas (renderer.domElement) is not in the document: the 3D view is drawn full-window under the whole page (page backgrounds hide it)");
        }
        SetPageBackground(shown);
    }

    private static void SetPageBackground(bool on)
    {
        if (_pageBackground == on)
            return;
        _pageBackground = on;
        DOM.paintCanvasBackground = on ? true : null;
        BdvEngine.Dom.Paint.Painter.InvalidateAll();
    }

    /// <summary>End the app cleanly at the next frame (<c>window.close()</c> does this too).</summary>
    public static void Exit() => Engine.Quit();

    // ── hooks ────────────────────────────────────────────────────────────────────

    private static void InstallHooks()
    {
        // a page runs like Chrome: its Array.prototype.sort (V8 ≥ 14.x powersort), not Node 25's classic TimSort
        JsSort.Mode = JsSort.Variant.Powersort;
        WebClock.MainThread = Environment.CurrentManagedThreadId;
        // performance.now(): the engine frame clock — unless a --vt harness runs the page on virtual time (it installed
        // its clock before boot and keeps it)
        if (_harness == null)
        {
            JsDate.PerfClock = WebClock.Now;
            THREE.JsPerformance.Clock = WebClock.Now;
        }
        // setTimeout counts from the real page clock (not from a frame clock that a long boot inside one frame left seconds
        // behind: a 25 s timeout set then fired after 3 s). --fixed-dt and a --vt harness's virtual timers (once its clock
        // runs) keep the purely virtual timer clock; a harness's loading phase runs its timers on real time like Chrome's
        JsTimers.Clock = () => Engine.ActiveFixedDelta > 0 || (_harness is { VirtualTimers: true, Running: true }) ? double.NegativeInfinity
            : WebClock.Now();
        DOM.urlResolver = ResolveUrl;
        // window.setTimeout & co are the page's event loop, as the global setTimeout is (one queue, one id space)
        Window.PageEventLoop = true;
        Window.OnClose = Exit;
        JsEventLoop.OnUncaught = e => ReportError(e, null);
        JsEventLoop.OnTaskError = e => ReportError(e, "task");
        JsEventLoop.OnUnhandledRejection = ReportRejection;
        DOM.onListenerError = (type, e) => ReportError(e, $"'{type}' listener");
        JsDiag.FrameSource = () => FrameCount;
        JsDiag.RelativeTo = ProjectDir;
    }

    /// <summary>Print an uncaught exception like the browser console (message, then the stack: compiled code maps its
    /// frames to the .ts sources) and count it.</summary>
    public static void ReportError(Exception e, string? where)
    {
        UncaughtErrors++;
        while (e is System.Reflection.TargetInvocationException { InnerException: { } ie })
            e = ie;
        JsDiag.Log(JsDiagLevel.Error, "uncaught", "Uncaught " + Describe(e), kind: e is JsError je ? je.name : e.GetType().Name, note: where, e: e);
        Console.Out.Flush();
        Console.Error.WriteLine("Uncaught " + Describe(e) + (string.IsNullOrEmpty(where) ? "" : "   [" + where + "]"));
        // BDV_WEB_FULLSTACK=1: the whole .NET exception (host frames, inner exceptions) — debugging the engine side
        var st = Environment.GetEnvironmentVariable("BDV_WEB_FULLSTACK") == "1" ? e.ToString() : StackOf(e);
        if (st.Length > 0)
            Console.Error.WriteLine(st);
    }

    private static void ReportRejection(object? reason)
    {
        UncaughtErrors++;
        JsDiag.Log(JsDiagLevel.Error, "rejection", "Uncaught (in promise) " + (reason is Exception rx ? Describe(rx) : JsInspect.Inspect(reason)),
            kind: reason is JsError rj ? rj.name : null, e: reason as Exception);
        Console.Out.Flush();
        Console.Error.WriteLine("Uncaught (in promise) " + (reason is Exception ex ? Describe(ex) : JsInspect.Inspect(reason)));
        if (reason is Exception e2 && StackOf(e2) is { Length: > 0 } st)
            Console.Error.WriteLine(st);
    }

    private static string Describe(Exception e) => e switch
    {
        JsError je => je.ToString(),
        JsThrown t => BdvEngine.Js.Js.ToStr(t.Value),
        _ => e.GetType().Name + ": " + e.Message,
    };

    /// <summary>The exception's stack without the host's own frames (event loop, engine, windowing).</summary>
    private static string StackOf(Exception e)
    {
        // (a graceful engine gap's TypeError is thrown by the runtime helper at the page's call site: only the page's frames)
        var lines = (e.StackTrace ?? "").Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0 && !l.Contains(" BdvEngine.Js.JsGaps.")).ToList();
        static bool Host(string l) => l.Contains(" BdvEngine.") || l.Contains(" System.") || l.Contains(" Silk.NET.");
        // engine frames above / between the page's frames (an engine API that threw, runtime helpers calling back) stay;
        // the ones below the page's outermost frame (event dispatch, timers, the frame loop) go
        int lastUser = lines.FindLastIndex(l => !Host(l));
        int cut = lastUser >= 0 ? lastUser + 1
            : lines.FindIndex(l => l.Contains(" BdvEngine.Web.") || l.Contains(" BdvEngine.Js.JsTimers.") || l.Contains(" BdvEngine.Js.JsEventLoop.")
                                   || l.Contains(" BdvEngine.Three.ThreeApp.") || l.Contains(" BdvEngine.Engine.") || l.Contains(" Silk.NET."));
        if (cut > 0)
            lines = lines.Take(cut).ToList();
        if (e.InnerException != null && e is not JsError)
            lines.Add("   (inner) " + Describe(e.InnerException));
        return string.Join("\n", lines);
    }

    // ── styles ───────────────────────────────────────────────────────────────────

    /// <summary><c>import './x.css'</c>: the stylesheet goes into <c>&lt;head&gt;</c> as a <c>&lt;style&gt;</c> (what Vite injects);
    /// <paramref name="href"/> (the CSS file's page URL or project path) rebases its relative <c>url()</c>s and <c>@import</c>s.</summary>
    public static void AddStyleSheet(string cssText, string? href = null)
    {
        var st = (HTMLElement)DOM.document.createElement("style");
        st.setAttribute("type", "text/css");
        if (href != null)
            st.setAttribute("data-vite-dev-id", ResolveUrl(PagePath(href)));
        st.textContent = WebPage.ProcessCss(cssText, href != null ? PagePath(href) : "/");
        DOM.document.head.appendChild(st);
    }

    // ── URLs ─────────────────────────────────────────────────────────────────────

    /// <summary>A page URL → local file (Vite dev server rules): resolved against "/index.html" ("assets/x.json" and
    /// "./x.json" → "/assets/x.json"), then <c>ProjectDir/public/&lt;path&gt;</c> if it exists, else <c>ProjectDir/&lt;path&gt;</c>.
    /// <see cref="Origin"/> URLs (<c>import.meta.url</c>-based) and <c>file://</c> URLs map the same way; an absolute file path
    /// that exists is returned as is; <c>data:</c> / remote URLs are returned unchanged.</summary>
    public static string ResolveUrl(string url)
    {
        if (string.IsNullOrEmpty(url))
            return url;
        url = url.Trim();
        if (url.StartsWith("data:", StringComparison.OrdinalIgnoreCase) || url.StartsWith("blob:", StringComparison.OrdinalIgnoreCase))
            return url;
        if (url.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
            return new Uri(url).LocalPath;
        if (Regex.IsMatch(url, @"^[a-zA-Z][a-zA-Z0-9+.-]*://") && !url.StartsWith(Origin + "/", StringComparison.Ordinal) && url != Origin)
            return url;
        string rel = Uri.UnescapeDataString(StripQuery(PagePath(url))).TrimStart('/');
        string root = ProjectDir.Length > 0 ? ProjectDir : Directory.GetCurrentDirectory();
        var pub = Path.Combine(root, "public", rel);
        if (File.Exists(pub))
            return pub;
        var src = Path.Combine(root, rel);
        if (File.Exists(src) || Directory.Exists(src))
            return src;
        // an absolute file path (not a page path)
        var abs = StripQuery(url);
        if (Path.IsPathRooted(abs) && !abs.StartsWith(Origin, StringComparison.Ordinal) && File.Exists(abs))
            return abs;
        return src;
    }

    /// <summary><c>import.meta.url</c> of a module: <c>"src/audio/bank.ts"</c> → <c>"http://localhost/src/audio/bank.ts"</c>
    /// (same origin as <c>location.href</c>; <see cref="ResolveUrl"/> maps it back).</summary>
    public static string ModuleUrl(string projectRelativePath)
    {
        var p = projectRelativePath.Replace('\\', '/');
        if (Path.IsPathRooted(p) && ProjectDir.Length > 0 && p.StartsWith(ProjectDir.Replace('\\', '/') + "/"))
            p = p[(ProjectDir.Length + 1)..];
        while (p.StartsWith("./"))
            p = p[2..];
        return Origin + "/" + p.TrimStart('/');
    }

    /// <summary>A URL as a normalised absolute page path ("/a/b.png"): relative to "/" (the page is /index.html), origin
    /// stripped, "." / ".." segments resolved.</summary>
    internal static string PagePath(string url) => PagePath(url, "/");

    internal static string PagePath(string url, string baseDir)
    {
        if (url.StartsWith(Origin, StringComparison.Ordinal))
            url = url[Origin.Length..];
        if (url.Length == 0)
            url = "/";
        string q = "";
        int qi = url.IndexOfAny(new[] { '?', '#' });
        if (qi >= 0)
        {
            q = url[qi..];
            url = url[..qi];
        }
        string full = url.StartsWith('/') ? url : (baseDir.EndsWith('/') ? baseDir : baseDir + "/") + url;
        var parts = new List<string>();
        foreach (var seg in full.Split('/'))
        {
            if (seg is "" or ".")
                continue;
            if (seg == "..")
            {
                if (parts.Count > 0)
                    parts.RemoveAt(parts.Count - 1);
                continue;
            }
            parts.Add(seg);
        }
        return "/" + string.Join("/", parts) + (full.EndsWith('/') && parts.Count > 0 ? "/" : "") + q;
    }

    private static string StripQuery(string s)
    {
        int i = s.IndexOfAny(new[] { '?', '#' });
        return i >= 0 ? s[..i] : s;
    }

    // ── location.search ──────────────────────────────────────────────────────────

    /// <summary>The query string for the app's arguments (see the class summary): <c>--query</c> / <c>BDV_QUERY</c>
    /// verbatim, else the <c>--key value</c> pairs that are not <see cref="HostFlags"/>. "" or "?…".</summary>
    public static string QueryFromArgs(IReadOnlyList<string> appArgs)
    {
        for (int i = 0; i + 1 < appArgs.Count; i++)
        if (appArgs[i] == "--query")
            return Q(appArgs[i + 1]);
        var env = Environment.GetEnvironmentVariable("BDV_QUERY");
        if (!string.IsNullOrEmpty(env))
            return Q(env);
        var kept = new List<string>();
        for (int i = 0; i < appArgs.Count; i++)
        {
            var a = appArgs[i];
            if (a.StartsWith("--") && a.Length > 2)
            {
                var name = a[2..];
                int eq = name.IndexOf('=');
                if (eq > 0)
                    name = name[..eq];
                if (HostFlags.TryGetValue(name, out bool takesValue))
                {
                    if (takesValue && eq < 0 && i + 1 < appArgs.Count)
                        i++;
                    continue;
                }
            }
            kept.Add(a);
        }
        var p = new URLSearchParams();
        for (int i = 0; i < kept.Count; i++)
        {
            var a = kept[i];
            if (!a.StartsWith("--") || a.Length <= 2)
                continue;
            var k = a[2..];
            int eq = k.IndexOf('=');
            if (eq > 0)
            {
                p.append(k[..eq], k[(eq + 1)..]);
                continue;
            }
            if (i + 1 < kept.Count && !kept[i + 1].StartsWith("--"))
                p.append(k, kept[++i]);
            else
                p.append(k, "1");
        }
        var s = p.toString();
        return s.Length == 0 ? "" : "?" + s;
        static string Q(string q) => q.Length == 0 ? "" : q[0] == '?' ? q : "?" + q;
    }

    /// <summary>The app's arguments on the process command line: what follows the first <c>--</c>, else all of it.</summary>
    public static string[] AppArgsFromCommandLine()
    {
        var a = BdvEngine.Dev.LiveHosting.CommandLineArgs();
        int dd = Array.IndexOf(a, "--");
        return dd >= 0 ? a[(dd + 1)..] : a.Length > 0 ? a[1..] : a;
    }

    private static string? ArgValue(IReadOnlyList<string> args, string flag)
    {
        for (int i = 0; i + 1 < args.Count; i++)
        if (args[i] == flag)
            return args[i + 1];
        return null;
    }

    // ── scripted input ───────────────────────────────────────────────────────────

    private static List<(int, string)> ParseInput(string? script)
    {
        var list = new List<(int, string)>();
        if (string.IsNullOrWhiteSpace(script))
            return list;
        foreach (var part in script.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int c = part.IndexOf(':');
            if (c <= 0 || !int.TryParse(part[..c], out int f))
            {
                Console.Error.WriteLine($"[web] --input: bad step '{part}' (want frame:action)");
                continue;
            }
            list.Add((f, part[(c + 1)..].Trim()));
        }
        return list;
    }

    private static void RunScript()
    {
        foreach (var (f, action) in _script)
        {
            if (f != FrameCount)
                continue;
            try
            {
                RunAction(action);
            }
            catch (Exception e) { Console.Error.WriteLine($"[web] --input '{action}': {e.Message}"); }
        }
    }

    private static void RunAction(string action)
    {
        int sp = action.IndexOf(' ');
        string verb = (sp < 0 ? action : action[..sp]).ToLowerInvariant(), rest = sp < 0 ? "" : action[(sp + 1)..].Trim();
        var nums = rest.Split(new[] { ' ', ',' }, StringSplitOptions.RemoveEmptyEntries);
        double N(int i) => double.Parse(nums[i], System.Globalization.CultureInfo.InvariantCulture);
        BdvEngine.Key K(string name) => name.Length == 1 && char.IsDigit(name[0]) && Enum.TryParse<BdvEngine.Key>("Number" + name, out var d) ? d
            : Enum.TryParse<BdvEngine.Key>(name, true, out var k) ? k : throw new ArgumentException("unknown key " + name);
        switch (verb)
        {
            case "move":
                SimulatedInput.mouseMove(N(0), N(1));
                break;
            case "click" when nums.Length >= 2 && double.TryParse(nums[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _):
                SimulatedInput.click(N(0), N(1), nums.Length > 2 ? (int)N(2) : 0);
                break;
            case "click":
                var el = DOM.document.querySelector(rest) ?? throw new ArgumentException("no element matches " + rest);
                SimulatedInput.click(el);
                break;
            case "down":
                SimulatedInput.mouseDown(nums.Length > 0 ? (int)N(0) : 0);
                break;
            case "up":
                SimulatedInput.mouseUp(nums.Length > 0 ? (int)N(0) : 0);
                break;
            case "key":
                SimulatedInput.press(K(rest));
                break;
            case "keydown":
                SimulatedInput.keyDown(K(rest));
                break;
            case "keyup":
                SimulatedInput.keyUp(K(rest));
                break;
            case "type":
                SimulatedInput.type(rest);
                break;
            case "wheel":
                SimulatedInput.wheel(N(0));
                break;
            case "exit":
                Exit();
                break;
            default:
                throw new ArgumentException("unknown action " + verb);
        }
    }
}

/// <summary>The page clock: <c>performance.now()</c>, requestAnimationFrame timestamps and <c>JsTimers</c> time follow the
/// engine frame clock (<see cref="Time.Total"/>). In real time, <c>performance.now()</c> also advances within a frame (wall
/// time since the frame's first read); under <c>--fixed-dt</c> it is the frame time plus 1 µs per call (deterministic, and
/// busy-wait loops on it still end). Never goes backwards: if a frame starts before a value already handed out (a long
/// boot), the page clock shifts forward.
/// <para><b>Vsync-snapped rAF timestamps</b> (real time with vsync, no <c>--vt</c> harness): like Chrome's BeginFrame time,
/// the requestAnimationFrame timestamp advances by whole refresh intervals — k = round((wall − last timestamp) / interval):
/// 1 per vsync-paced frame, 2 after a dropped frame, 0 when frames come faster than the display — phase-locked to the
/// wall clock (never more than half an interval away). The interval
/// (the monitor's refresh rate, else the measured frame deltas snapped to 60 / 75 / 90 / 100 / 120 / 144 / 165 / 240 Hz)
/// is rounded up to a 1/1024 ms grid, so every timestamp difference is exact and ≥ the true interval: a game stepping a
/// fixed 1/60 s sim from rAF deltas takes exactly one step per frame at 60 Hz (0/1 alternating at 120 Hz) instead of the
/// 0/1/2 steps that the wall clock's jitter (16.1, 17.3, 16.0 … ms between engine updates) produces.
/// <c>BDV_WEB_PACING=1</c> prints the rAF delta distribution and the steps/frame of such a 60 Hz fixed-step loop at exit.</para></summary>
internal static class WebClock
{
    private static double _frameTotal = double.NaN, _frameMs, _offset, _last = double.NegativeInfinity;
    private static double _rafMs = double.NaN, _prevTotal = double.NaN;
    private static long _frameTicks;
    private static long _calls;

    private static bool Fixed => Engine.ActiveFixedDelta > 0;
    /// <summary>rAF timestamps snapped to the refresh interval (see the class summary).</summary>
    private static bool Snap => !Fixed && WebHarness.Current == null && Engine.VSyncActive && Environment.GetEnvironmentVariable("BDV_WEB_NOSNAP") != "1";

    private static void Sync()
    {
        double total = Time.Total * 1000.0;
        if (total == _frameTotal)
            return;
        double prevTotal = _frameTotal;
        _frameTotal = total;
        double ft = total + _offset;
        if (ft < _last)
        {
            _offset += _last - ft;
            ft = _last;
        }
        _frameMs = ft;
        _frameTicks = System.Diagnostics.Stopwatch.GetTimestamp();
        _calls = 0;
        if (Snap)
            SnapFrame(double.IsNaN(prevTotal) ? double.NaN : total - prevTotal);
        else
            _rafMs = _frameMs;
        Pacing.Record(_rafMs);
    }

    // ── vsync-snapped frame time ──────────────────────────────────────────────────────────────
    private const double Grid = 1.0 / 1024;   // ms: exact binary fractions, so timestamp differences are exact
    private static readonly double[] _deltas = new double[31];
    private static int _nDeltas, _iDelta;
    private static readonly double[] CommonHz = { 60, 75, 90, 100, 120, 144, 165, 240 };

    /// <summary>The refresh interval (ms) on the 1/1024 ms grid, rounded up.</summary>
    private static double Interval()
    {
        double hz = Engine.DisplayRefreshHz;
        if (!(hz > 0) && _nDeltas >= 8)
        {
            var sorted = _deltas.Take(_nDeltas).OrderBy(x => x).ToArray();
            double median = sorted[sorted.Length / 2];
            hz = 1000.0 / median;
            foreach (var c in CommonHz)
            if (Math.Abs(hz - c) / c < 0.08)
            {
                hz = c;
                break;
            }
        }
        if (!(hz > 0))
            hz = 60;
        return Math.Ceiling(1000.0 / hz / Grid) * Grid;
    }

    private static void SnapFrame(double measured)
    {
        if (measured > 0 && measured < 250)
        {
            _deltas[_iDelta] = measured;
            _iDelta = (_iDelta + 1) % _deltas.Length;
            if (_nDeltas < _deltas.Length)
                _nDeltas++;
        }
        double iv = Interval();
        double wall = _frameMs;
        if (double.IsNaN(_rafMs) || double.IsNaN(measured))
        {
            _rafMs = Math.Floor(wall / Grid) * Grid;
            return;
        }
        // whole intervals between the last timestamp and the wall clock: 1 per vsync-paced frame (its ±ms jitter rounds
        // away), 2+ after a dropped frame, 0 when the engine presents faster than the display (vsync not pacing it — an
        // occluded window: the timestamp then repeats, like a frame Chrome would not have produced). Phase-locked to the
        // wall clock, so the page clock never runs fast or slow.
        long k = (long)Math.Round((wall - _rafMs) / iv);
        if (k > 0)
            _rafMs += k * iv;
    }

    /// <summary>This frame's time (ms): the requestAnimationFrame timestamp.</summary>
    public static double FrameTime
    {
        get
        {
            Sync();
            if (_frameMs > _last)
                _last = _frameMs;
            return _rafMs;
        }
    }

    /// <summary>The page's (main) thread: other threads (workers) read the clock without advancing it.</summary>
    internal static int MainThread = -1;

    /// <summary><c>performance.now()</c>.</summary>
    public static double Now()
    {
        if (Environment.CurrentManagedThreadId != MainThread && MainThread >= 0)
            return Fixed ? _frameMs : _frameMs + System.Diagnostics.Stopwatch.GetElapsedTime(_frameTicks).TotalMilliseconds;
        Sync();
        double t = Fixed ? _frameMs + ++_calls * 0.001 : _frameMs + System.Diagnostics.Stopwatch.GetElapsedTime(_frameTicks).TotalMilliseconds;
        if (t < _last)
            t = _last;
        _last = t;
        return t;
    }

    /// <summary>BDV_WEB_PACING=1: the distribution of rAF timestamp deltas and the steps per frame a fixed 1/60 s
    /// accumulator loop (`acc += dt; while (acc ≥ 1/60) step`) takes on them, printed at exit.</summary>
    internal static class Pacing
    {
        static readonly bool On = Environment.GetEnvironmentVariable("BDV_WEB_PACING") == "1";
        static double _prev = double.NaN, _acc;
        static readonly SortedDictionary<double, int> _dt = new();
        static readonly int[] _steps = new int[5];
        static int _n;
        static bool _hooked;
        public static void Record(double t)
        {
            if (!On)
                return;
            if (!_hooked)
            {
                _hooked = true;
                BdvEngine.Dev.LiveHosting.AtExit(Print);
            }   // [malleus-glue] (#51)
            if (!double.IsNaN(_prev))
            {
                double d = t - _prev;
                double key = Math.Round(d, 1);
                _dt[key] = _dt.GetValueOrDefault(key) + 1;
                _acc += Math.Max(0, Math.Min(0.1, d / 1000));
                int n = 0;
                while (_acc >= 1.0 / 60 && n < 4)
                {
                    _acc -= 1.0 / 60;
                    n++;
                }
                _steps[n]++;
                _n++;
            }
            _prev = t;
        }
        static void Print()
        {
            if (_n == 0)
                return;
            var top = _dt.OrderByDescending(kv => kv.Value).Take(8).Select(kv => $"{kv.Key:0.0}ms×{kv.Value}");
            Console.Error.WriteLine($"[pacing] {_n} frames (snap {(Snap ? "on" : "off")}, interval {Interval():0.####} ms, display {Engine.DisplayRefreshHz} Hz): rAF Δ {string.Join(" ", top)}");
            Console.Error.WriteLine($"[pacing] 60 Hz fixed-step loop, steps/frame: 0×{_steps[0]} 1×{_steps[1]} 2×{_steps[2]} 3+×{_steps[3] + _steps[4]} ({100.0 * _steps[1] / _n:0.0}% one step)");
        }
    }
}
