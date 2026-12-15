using System.Collections.Concurrent;

namespace BdvEngine.WebAudio;

/// <summary>The options of <c>new Worker(url, options)</c> (<c>{ type: 'module' }</c>).</summary>
public sealed class WorkerOptions
{
    public string type = "classic", credentials = "same-origin";
    public string? name;
}

/// <summary>A worker message (<c>e.data</c>).</summary>
public sealed class JsMessageEvent
{
    public object? data
    {
        get;
    }
    /// <summary>The worker a message came from (main side) or the worker's scope (worker side) — <c>e.target ===
    /// worker</c> finds the pool slot that answered.</summary>
    public object? target
    {
        get;
    }
    public object? currentTarget => target;
    public string type => "message";
    public JsMessageEvent(object? data)
    {
        this.data = data;
    }
    public JsMessageEvent(object? data, object? target)
    {
        this.data = data;
        this.target = target;
    }
}

/// <summary>The worker side (<c>self</c> in a worker script): <c>onmessage</c>, <c>postMessage</c>,
/// <c>setTimeout</c> (a macrotask on the worker thread, like JS: lets new messages jump the queue).</summary>
public sealed class JsWorkerScope
{
    private readonly JsWorker _owner;
    internal readonly ConcurrentQueue<(double due, Action fn)> Timers = new();
    /// <summary>The scope of the worker running on this thread (<c>self</c> in a compiled worker script), else null.</summary>
    [ThreadStatic] public static JsWorkerScope? Current;
    public Action<JsMessageEvent>? onmessage;
    internal JsWorkerScope(JsWorker owner)
    {
        _owner = owner;
    }

    /// <summary>Send a message to the main thread (delivered by the engine frame / <see cref="JsWorker.dispatchMessages"/>).
    /// <c>transfer</c> lists are accepted and ignored (C# arrays are passed by reference).</summary>
    public void postMessage(object? message, object? transfer = null) => _owner.ToMain.Enqueue(message);

    public void setTimeout(Action fn, double ms = 0) => Timers.Enqueue((BdvEngine.Three.THREE.performance.now() + ms, fn));
}

/// <summary>
/// A minimal Web Worker for ported TS (e.g. Delvehold's <c>renderWorker.ts</c>): the script is a C#
/// function run on a dedicated background thread that installs <c>scope.onmessage</c>; messages are
/// plain objects passed by reference. Replies arrive on the main thread through <c>onmessage</c>, from
/// the engine frame (AudioManager.Update) or an explicit <see cref="dispatchMessages"/> call.
/// <code>
/// // TS: new Worker(new URL('./renderWorker.ts', import.meta.url), { type: 'module' })
/// var worker = new JsWorker(RenderWorker.main);          // static void main(JsWorkerScope self) { self.onmessage = e => ...; }
/// worker.onmessage = e => { var d = (Reply)e.data!; ... };
/// worker.postMessage(new Request { keys = fresh, front = true });
/// </code>
/// For one-off jobs plain <c>Task.Run(() => renderKey(key))</c> is the simpler mapping.
/// </summary>
public sealed class JsWorker : IDisposable
{
    private static readonly List<WeakReference<JsWorker>> _all = new();
    private readonly ConcurrentQueue<object?> _toWorker = new();
    internal readonly ConcurrentQueue<object?> ToMain = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly Thread _thread;
    private volatile bool _terminated;
    private readonly JsWorkerScope _scope;

    /// <summary>Messages from the worker (run on the main thread).</summary>
    public Action<JsMessageEvent>? onmessage;
    /// <summary>An exception thrown by the worker script, as the DOM's <c>ErrorEvent</c> (run on the main thread):
    /// <c>message</c> "Uncaught Error: …", <c>error</c> the thrown value; unless the handler calls <c>preventDefault()</c>
    /// the error is also printed, like the browser's console.</summary>
    public Action<BdvEngine.Dom.ErrorEvent>? onerror;

    static JsWorker()
    {
        BdvEngine.AudioManager.WebAudioPump += DispatchAll;
    }

    /// <summary><c>new Worker(url, { type: 'module', name })</c> with the module compiled to <paramref name="main"/>:
    /// <c>options</c> is a <see cref="WorkerOptions"/> or any option bag (its <c>name</c> names the thread; <c>type</c> /
    /// <c>credentials</c> are accepted — every worker here is a module).</summary>
    public JsWorker(Action<JsWorkerScope> main, object? options)
        : this(main, options is string s ? s : (options as WorkerOptions)?.name ?? BdvEngine.Dom.EventInitReader.Get(options, "name") as string) { }

    public JsWorker(Action<JsWorkerScope> main, string? name = null)
    {
        _scope = new JsWorkerScope(this);
        _thread = new Thread(() => Run(main), 64 * 1024 * 1024)
        {   // (a deep stack, as a browser worker's: JsStack keeps runaway recursion a RangeError)
            IsBackground = true,
            Name = name ?? "JsWorker",
            Priority = ThreadPriority.BelowNormal
        };
        lock (_all)
            _all.Add(new WeakReference<JsWorker>(this));
        _thread.Start();
    }

    public void postMessage(object? message, object? transfer = null)
    {
        if (_terminated)
            return;
        _toWorker.Enqueue(message);
        _wake.Set();
    }

    public void terminate()
    {
        _terminated = true;
        _wake.Set();
    }

    public void Dispose() => terminate();

    /// <summary>Terminate every live worker (the engine's shutdown): a worker thread still waiting for messages would
    /// keep running the compiled script after its page is gone (and, in a hot-reloading host, keep that run loaded).</summary>
    public static void TerminateAll()
    {
        JsWorker[] live;
        lock (_all)
        {
            live = _all.Select(w => w.TryGetTarget(out var x) ? x : null).Where(x => x != null).ToArray()!;
            _all.Clear();
        }
        foreach (var w in live)
            w.terminate();
        foreach (var w in live)
            w._thread.Join(500);
    }

    /// <summary>Deliver queued worker → main messages now (the engine frame also does this).</summary>
    public int dispatchMessages()
    {
        int n = 0;
        while (ToMain.TryDequeue(out var m))
        {
            n++;
            if (m is WorkerError err)
            {
                var ev = BdvEngine.Dom.ErrorEvent.From(err.Exception);
                try
                {
                    onerror?.Invoke(ev);
                }
                catch (Exception e) { Console.WriteLine($"[worker] onerror threw: {e.Message}"); }
                if (!ev.defaultPrevented)
                    Console.WriteLine($"[worker] {ev.message}");
                continue;
            }
            try
            {
                onmessage?.Invoke(new JsMessageEvent(m, this));
            }
            catch (Exception e) { Console.WriteLine($"[worker] onmessage threw: {e.Message}"); }
        }
        return n;
    }

    private sealed record WorkerError(Exception Exception);

    private void Run(Action<JsWorkerScope> main)
    {
        // compiled TS on this thread: `self` is this scope, and setTimeout queues a worker macrotask (not the page's timers)
        JsWorkerScope.Current = _scope;
        BdvEngine.Three.JsMath._workerRandom = true;
        BdvEngine.Js.JsEventLoop.EnterWorkerThread();
        BdvEngine.Js.JsTimers.ThreadTimeout = (fn, ms) => _scope.setTimeout(fn, ms);
        try
        {
            main(_scope);
            BdvEngine.Js.JsEventLoop.RunWorkerTurn();
        }
        catch (Exception e) { ToMain.Enqueue(new WorkerError(e)); return; }
        while (!_terminated)
        {
            bool worked = false;
            if (_toWorker.TryDequeue(out var msg))
            {
                worked = true;
                try
                {
                    _scope.onmessage?.Invoke(new JsMessageEvent(msg, _scope));
                    BdvEngine.Js.JsEventLoop.RunWorkerTurn();
                }
                catch (Exception e) { ToMain.Enqueue(new WorkerError(e)); }
            }
            // one due timer per turn (a macrotask), after pending messages
            int timers = _scope.Timers.Count;
            double now = BdvEngine.Three.THREE.performance.now();
            for (int i = 0; i < timers && _toWorker.IsEmpty; i++)
            {
                if (!_scope.Timers.TryDequeue(out var t))
                    break;
                if (t.due > now)
                {
                    _scope.Timers.Enqueue(t);
                    continue;
                }
                worked = true;
                try
                {
                    t.fn();
                    BdvEngine.Js.JsEventLoop.RunWorkerTurn();
                }
                catch (Exception e) { ToMain.Enqueue(new WorkerError(e)); }
                break;
            }
            // (promise reactions and tasks of the worker's own loop — an IndexedDB request, a promise another thread resolved)
            if (BdvEngine.Js.JsEventLoop.RunWorkerTurn())
                worked = true;
            if (worked)
                _busyTurns++;
            if (!worked)
                _wake.WaitOne(_scope.Timers.IsEmpty ? 50 : 1);
        }
        if (_stats)
            Console.Error.WriteLine($"[worker] {_thread.Name}: {_busyTurns} busy turns, {GC.GetAllocatedBytesForCurrentThread() / 1048576.0:F0} MB allocated, {_cpu.Elapsed.TotalSeconds:F1} s");
    }
    private static readonly bool _stats = Environment.GetEnvironmentVariable("BDV_WORKER_STATS") == "1";
    private long _busyTurns;
    private readonly System.Diagnostics.Stopwatch _cpu = System.Diagnostics.Stopwatch.StartNew();

    private static void DispatchAll()
    {
        JsWorker[] live;
        lock (_all)
        {
            _all.RemoveAll(w => !w.TryGetTarget(out var x) || x._terminated && x.ToMain.IsEmpty);
            live = _all.Select(w => w.TryGetTarget(out var x) ? x : null).Where(x => x != null).ToArray()!;
        }
        foreach (var w in live)
            w.dispatchMessages();
    }
}
