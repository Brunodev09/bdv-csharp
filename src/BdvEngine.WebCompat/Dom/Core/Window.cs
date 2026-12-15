using Event = BdvEngine.Three.Event;

namespace BdvEngine.Dom;

/// <summary>DOM <c>window</c>: viewport size, timers, animation frames, <c>getComputedStyle</c>, <c>localStorage</c>,
/// and window-level events (keydown/keyup, pointer*, resize, contextmenu). <c>THREE.window</c> IS this object.</summary>
public class Window : EventTarget
{
    public Document document => DOM.document;
    public Window window => this;
    public Window self => this;
    public Window top => this;
    public Window? parent => this;

    /// <summary>Viewport width in CSS pixels (the engine window's logical size; the offscreen size for big captures).</summary>
    public double innerWidth => DOM.ViewportWidth;
    public double innerHeight => DOM.ViewportHeight;
    public double outerWidth => innerWidth;
    public double outerHeight => innerHeight;
    /// <summary>Physical pixels per CSS pixel.</summary>
    public double devicePixelRatio => DOM.DevicePixelRatio;
    public double scrollX => 0;
    public double scrollY => 0;
    public double pageXOffset => 0;
    public double pageYOffset => 0;
    public double screenX => 0;
    public double screenY => 0;
    public Screen screen { get; } = new();
    public Navigator navigator { get; } = new();
    public Location location { get; } = new();
    public BdvEngine.Three.THREE.JsPerformance performance => BdvEngine.Three.THREE.performance;
    public BdvEngine.Three.THREE.JsConsole console => BdvEngine.Three.THREE.console;

    /// <summary>Persistent string storage (a JSON file, see <see cref="Storage.FilePath"/>).</summary>
    public Storage localStorage => Storage.Local;
    public Storage sessionStorage => Storage.Session;
    /// <summary>IndexedDB (databases persisted per project, see <see cref="IDBFactory.directory"/>).</summary>
    public IDBFactory indexedDB => IDBFactory.Instance;

    // ── timers & frames ──────────────────────────────────────────────────────────

    /// <summary>True in a page run by the web host (<c>BdvEngine.Web.WebApp</c>): <c>window.setTimeout</c> /
    /// <c>setInterval</c> / <c>clearTimeout</c> / <c>clearInterval</c> / <c>queueMicrotask</c> / <c>requestAnimationFrame</c> /
    /// <c>cancelAnimationFrame</c> are the page's event loop (<see cref="BdvEngine.Js.JsTimers"/>, what the global
    /// <c>setTimeout</c> of compiled code is): one queue and one id space, as in a browser where
    /// <c>window.setTimeout === setTimeout</c> — <c>clearTimeout(window.setTimeout(f, 10))</c> cancels it, and timers set
    /// either way fire in their due order. Otherwise (engine apps using the DOM) they run on the DOM's own timer queue.</summary>
    public static bool PageEventLoop;

    public int setTimeout(Action handler, double timeout = 0) => PageEventLoop ? (int)BdvEngine.Js.JsTimers.setTimeout(handler, timeout) : DOM.Timers.Add(handler, timeout, repeat: false);
    public int setTimeout(Delegate handler, double timeout, params object?[] args) => setTimeout(() => handler.DynamicInvoke(args), timeout);
    public void clearTimeout(int? id)
    {
        if (id is int i)
        {
            if (PageEventLoop)
                BdvEngine.Js.JsTimers.clearTimeout(i);
            else
                DOM.Timers.Clear(i);
        }
    }
    public int setInterval(Action handler, double timeout = 0) => PageEventLoop ? (int)BdvEngine.Js.JsTimers.setInterval(handler, timeout) : DOM.Timers.Add(handler, timeout, repeat: true);
    public int setInterval(Delegate handler, double timeout, params object?[] args) => setInterval(() => handler.DynamicInvoke(args), timeout);
    public void clearInterval(int? id)
    {
        if (id is int i)
        {
            if (PageEventLoop)
                BdvEngine.Js.JsTimers.clearInterval(i);
            else
                DOM.Timers.Clear(i);
        }
    }
    public void queueMicrotask(Action callback)
    {
        if (PageEventLoop)
            BdvEngine.Js.JsEventLoop.QueueMicrotask(callback);
        else
            DOM.Timers.Queue(callback);
    }
    public int requestIdleCallback(Action callback, object? options = null) => requestIdleCallback(_ => callback(), options);
    /// <summary><c>requestIdleCallback(deadline => …, { timeout })</c>, as Chrome schedules it: the callback runs in the next
    /// idle period — once per frame, in the time the frame leaves of the refresh interval (at most 50 ms), callbacks posted
    /// during an idle period waiting for the next one; <c>deadline.timeRemaining()</c> counts that period down. A callback
    /// still waiting after <c>timeout</c> ms runs anyway (<c>didTimeout</c>, no time remaining). See
    /// <see cref="TimerQueue.RunIdle"/>.</summary>
    public int requestIdleCallback(Action<IdleDeadline> callback, object? options = null)
    {
        double timeout = 0;
        if (options != null)
        {
            try
            {
                timeout = BdvEngine.Js.Js.ToNumber(BdvEngine.Js.JsDyn.Get(options, "timeout"));
            }
            catch { }
        }
        return DOM.Timers.RequestIdle(callback, double.IsNaN(timeout) ? 0 : timeout);
    }
    public void cancelIdleCallback(int id) => DOM.Timers.CancelIdle(id);

    /// <summary>Next frame callback (milliseconds timestamp). Shares three's queue inside a ThreeApp.</summary>
    public int requestAnimationFrame(Action<double> callback) => PageEventLoop ? (int)BdvEngine.Js.JsTimers.requestAnimationFrame(callback) : DOM.Timers.RequestFrame(callback);
    public int requestAnimationFrame(Action callback) => requestAnimationFrame(_ => callback());
    public void cancelAnimationFrame(int id)
    {
        if (PageEventLoop)
            BdvEngine.Js.JsTimers.cancelAnimationFrame(id);
        else
            DOM.Timers.CancelFrame(id);
    }

    // ── style ────────────────────────────────────────────────────────────────────

    /// <summary>Computed style of an element (or its <c>::before</c> / <c>::after</c>): <c>getPropertyValue('width')</c>,
    /// <c>.display</c>, <c>.color</c> … (resolved values, like Chrome: lengths in px, colours as <c>rgb()</c>).</summary>
    public Css.CSSStyleDeclaration getComputedStyle(Element element, string? pseudoElt = null) => Css.CSSStyleDeclaration.Computed(element, pseudoElt);

    public MediaQueryList matchMedia(string query) => new(query);

    // ── encoding ─────────────────────────────────────────────────────────────────

    public string atob(string data) => WebEncoding.atob(data);
    public string btoa(string data) => WebEncoding.btoa(data);
    /// <summary><c>structuredClone(value)</c>: a deep copy as the browser makes it (plain objects, Maps, Dates, typed arrays …).</summary>
    public object? structuredClone(object? value) => StructuredClone.Clone(value);

    // ── misc ─────────────────────────────────────────────────────────────────────

    public void alert(object? message = null) => System.Console.WriteLine("[alert] " + message);
    public bool confirm(object? message = null)
    {
        System.Console.WriteLine("[confirm] " + message);
        return true;
    }
    public string? prompt(object? message = null, string? def = null)
    {
        System.Console.WriteLine("[prompt] " + message);
        return def;
    }
    public void focus()
    {
    }
    public void blur()
    {
    }
    public void scrollTo(double x, double y)
    {
    }
    public void scrollTo(object? options)
    {
    }
    public void scrollBy(double x, double y)
    {
    }
    public void open(string? url = null)
    {
    }
    /// <summary><c>window.close()</c>: runs <see cref="OnClose"/> (a web host ends the app cleanly); no-op otherwise.</summary>
    public void close() => OnClose?.Invoke();
    /// <summary>What <see cref="close"/> does (set by <c>BdvEngine.Web.WebApp</c>: exit the app).</summary>
    public static Action? OnClose;
    public void print()
    {
    }
    /// <summary>[dom-text] The document's selection.</summary>
    public Selection getSelection() => DOM.document.getSelection();

    public Delegate? onresize
    {
        get => GetHandler("resize"); set => SetHandler("resize", value);
    }
    public Delegate? onkeydown
    {
        get => GetHandler("keydown"); set => SetHandler("keydown", value);
    }
    public Delegate? onkeyup
    {
        get => GetHandler("keyup"); set => SetHandler("keyup", value);
    }
    public Delegate? onload
    {
        get => GetHandler("load"); set => SetHandler("load", value);
    }
    public Delegate? onblur
    {
        get => GetHandler("blur"); set => SetHandler("blur", value);
    }
    public Delegate? onfocus
    {
        get => GetHandler("focus"); set => SetHandler("focus", value);
    }
    public Delegate? onbeforeunload
    {
        get => GetHandler("beforeunload"); set => SetHandler("beforeunload", value);
    }

    internal override void Add(string type, object key, Action<Event> invoke, object? options)
    {
        base.Add(type, key, invoke, options);
        if (type is "keydown" or "keyup" or "pointermove" or "mousemove")
            DOM.EnsureHooked();
    }
}

public sealed class Screen
{
    public double width => DOM.ViewportWidth;
    public double height => DOM.ViewportHeight;
    public double availWidth => width;
    public double availHeight => height;
    public int colorDepth => 24;
    public int pixelDepth => 24;
}

public sealed class Navigator
{
    public string userAgent => "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36 (KHTML, like Gecko) BdvEngine Chrome/140.0 Safari/537.36";
    public string platform => OperatingSystem.IsMacOS() ? "MacIntel" : OperatingSystem.IsWindows() ? "Win32" : "Linux x86_64";
    public string language => "en-US";
    public List<string> languages => new() { "en-US", "en" };
    public int hardwareConcurrency => Environment.ProcessorCount;
    public double maxTouchPoints => 0;
    public bool onLine => false;
    public Clipboard clipboard { get; } = new();
    /// <summary>The Gamepad API: four slots, <c>null</c> where no pad is connected (<see cref="Gamepad"/>).</summary>
    public List<Gamepad?> getGamepads() => Gamepad.Snapshot();
}

public sealed class Clipboard
{
    public Task writeText(string text)
    {
        BdvEngine.Gui.Clipboard.SetText(text);
        return Task.CompletedTask;
    }
    public Task<string> readText() => Task.FromResult(BdvEngine.Gui.Clipboard.GetText() ?? "");
}

/// <summary><c>location</c>. A native app has no URL, so the page's query string comes from the command line:
/// <c>--key value</c> → <c>?key=value</c>, a bare <c>--flag</c> → <c>flag=1</c> (so <c>new URLSearchParams(location.search).get('flag')</c>
/// is truthy); <c>--query "a=1&amp;b=2"</c> or the env var <c>BDV_QUERY</c> give it verbatim instead. Assign
/// <see cref="search"/> / <see cref="href"/> to change it (tests). <see cref="href"/> is <c>http://localhost/</c> + search + hash.</summary>
public sealed class Location
{
    private string? _search;
    public string search
    {
        get => _search ??= FromCommandLine(Environment.GetCommandLineArgs().Skip(1).ToArray());
        set => _search = value.Length == 0 || value == "?" ? "" : value[0] == '?' ? value : "?" + value;
    }
    public string hash { get; set; } = "";
    public string pathname { get; set; } = "/";
    public string href
    {
        get => "http://localhost" + pathname + search + hash;
        set
        {
            var u = new URL(value, "http://localhost/");
            pathname = u.pathname;
            search = u.search;
            hash = u.hash;
        }
    }
    public string origin => "http://localhost";
    public string host => "localhost";
    public string hostname => "localhost";
    public string port => "";
    public string protocol => "http:";
    public void reload()
    {
    }
    public void assign(string url) => href = url;
    public void replace(string url) => href = url;
    public override string ToString() => href;

    /// <summary>The query string for a command line (see the class summary).</summary>
    public static string FromCommandLine(string[] args)
    {
        var env = Environment.GetEnvironmentVariable("BDV_QUERY");
        for (int i = 0; i + 1 < args.Length; i++)
        if (args[i] == "--query")
            return Q(args[i + 1]);
        if (!string.IsNullOrEmpty(env))
            return Q(env);
        var p = new URLSearchParams();
        for (int i = 0; i < args.Length; i++)
        {
            var a = args[i];
            if (!a.StartsWith("--") || a.Length <= 2)
                continue;
            var k = a[2..];
            int eq = k.IndexOf('=');
            if (eq > 0)
            {
                p.append(k[..eq], k[(eq + 1)..]);
                continue;
            }
            if (i + 1 < args.Length && !args[i + 1].StartsWith("--"))
                p.append(k, args[++i]);
            else
                p.append(k, "1");
        }
        var s = p.toString();
        return s.Length == 0 ? "" : "?" + s;
        static string Q(string q) => q.Length == 0 ? "" : q[0] == '?' ? q : "?" + q;
    }
}

/// <summary><c>matchMedia</c>: width / height / orientation / prefers-* features evaluated against the viewport.</summary>
public sealed class MediaQueryList : EventTarget
{
    public string media
    {
        get;
    }
    public MediaQueryList(string media)
    {
        this.media = media;
    }
    public bool matches => Css.MediaQuery.Evaluate(media);
    public void addListener(Action<Event> fn) => addEventListener("change", fn);
    public void removeListener(Action<Event> fn) => removeEventListener("change", fn);
}

/// <summary>The argument of a <c>requestIdleCallback</c> callback: the idle period's deadline.</summary>
public sealed class IdleDeadline
{
    /// <summary>Idle period length (ms of wall time) when there is no engine frame to measure (headless DOM ticks).</summary>
    public static double Budget = 8;
    private readonly long _start;
    private readonly double _budget;
    public bool didTimeout
    {
        get;
    }
    public IdleDeadline() : this(System.Diagnostics.Stopwatch.GetTimestamp(), Budget, false) { }
    /// <summary>An idle period that began at <paramref name="start"/> (Stopwatch ticks) and lasts <paramref name="budgetMs"/>.</summary>
    public IdleDeadline(long start, double budgetMs, bool timedOut)
    {
        _start = start;
        _budget = budgetMs;
        didTimeout = timedOut;
    }
    public double timeRemaining() => didTimeout ? 0 : Math.Max(0, _budget - System.Diagnostics.Stopwatch.GetElapsedTime(_start).TotalMilliseconds);
}
