using System.Runtime.CompilerServices;

namespace BdvEngine.Js;

/// <summary>Untyped view of a <see cref="JsPromise{T}"/>.</summary>
public interface IJsPromise
{
    /// <summary>PerformPromiseThen with untyped callbacks.</summary>
    void ThenUntyped(Action<object?> onFulfilled, Action<object?> onRejected);
    bool IsPending
    {
        get;
    }
    /// <summary>This promise seen as a <c>JsPromise&lt;U&gt;</c> (TS promise types are covariant, C# ones are not):
    /// a view that settles synchronously with this one, in the same reaction slot, so no microtask is added.</summary>
    JsPromise<U> As<U>();
}

/// <summary>
/// JS <c>Promise</c>, deterministic and spec-exact: reactions run as microtasks on <see cref="JsEventLoop"/>, resolving
/// with another promise goes through a NewPromiseResolveThenableJob (2 extra ticks, like V8), and TS <c>async</c>
/// functions compile to C# async methods whose builder is <see cref="JsPromiseBuilder{T}"/> — <c>await</c> always
/// yields one microtask, exactly like V8's await.
/// </summary>
[AsyncMethodBuilder(typeof(JsPromiseBuilder<>))]
public sealed class JsPromise<T> : IJsPromise, IJsObject
{
    private enum State : byte
    {
        Pending, Fulfilled, Rejected
    }
    private State _state;
    private T _value = default!;
    private object? _reason;
    private List<(Action<T> ok, Action<object?> err, bool sync)>? _reactions;
    private object? _views;
    private bool _alreadyResolved;
    internal bool _handled;

    public JsPromise()
    {
    }

    /// <summary><c>new Promise((resolve, reject) => …)</c>.</summary>
    public JsPromise(Action<Action<T>, Action<object?>> executor)
    {
        try
        {
            executor(Resolve, Reject);
        }
        catch (Exception e) { Reject(JsError.ToJsValue(e)); }
    }
    /// <summary><c>new Promise(resolve => …)</c>.</summary>
    public JsPromise(Action<Action<T>> executor)
    {
        try
        {
            executor(Resolve);
        }
        catch (Exception e) { Reject(JsError.ToJsValue(e)); }
    }

    public bool IsPending => _state == State.Pending;

    /// <summary>The resolve function (resolving with a value of type T; a promise value adopts its state).</summary>
    public void Resolve(T value)
    {
        if (_alreadyResolved)
            return;
        _alreadyResolved = true;
        if (value is IJsPromise thenable)
        {
            if (ReferenceEquals(thenable, this))
            {
                RejectCore(new JsError.TypeError("Chaining cycle detected for promise #<Promise>"));
                return;
            }
            // NewPromiseResolveThenableJob
            JsEventLoop.QueueMicrotask(() => thenable.ThenUntyped(v => FulfillCore(JsDyn.Coerce<T>(v)), r => RejectCore(r)));
            return;
        }
        if (value is IJsObject && ThenOf(value) is { } then)
        {
            ThenableJob(value, then);
            return;
        }
        FulfillCore(value);
    }
    /// <summary>A thenable's <c>then</c> (an object, not a promise, with a <c>then</c> method), else null.</summary>
    internal static Delegate? ThenOf(object v)
    {
        if (v is not IJsObject j || v is IJsPromise)
            return null;
        if (j.__tryGet("then", out var t))
            return t as Delegate;
        // a method its class declares but does not list (a generic class's): called by name
        if (_hasThen.GetOrAdd(v.GetType(), static t => t.GetMethods().Any(m => m.Name == "then" && !m.IsStatic)))
            return (Func<object?, object?, object?>)((res, rej) => JsDyn.CallMethod(v, "then", res, rej));
        return null;
    }
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, bool> _hasThen = new();
    /// <summary>NewPromiseResolveThenableJob for a thenable: then(resolve, reject) in a microtask; the first call wins, and
    /// resolving with another thenable / promise adopts it in turn.</summary>
    private void ThenableJob(object thenable, Delegate then)
    {
        JsEventLoop.QueueMicrotask(() =>
        {
            bool called = false;
            Action<object?> res = v => { if (called) return; called = true; ResolveValue(v); };
            Action<object?> rej = r => { if (called) return; called = true; RejectCore(r); };
            try
            {
                JsDyn.Call(then, res, rej);
            }
            catch (Exception e) { if (!called) { called = true; RejectCore(JsError.ToJsValue(e)); } }
        });
    }
    private void ResolveValue(object? v)
    {
        if (v is IJsPromise ip && !ReferenceEquals(ip, this))
        {
            JsEventLoop.QueueMicrotask(() => ip.ThenUntyped(x => FulfillCore(JsDyn.Coerce<T>(x)), r => RejectCore(r)));
            return;
        }
        if (v is not null && ThenOf(v) is { } then)
        {
            ThenableJob(v, then);
            return;
        }
        FulfillCore(JsDyn.Coerce<T>(v));
    }
    /// <summary>Resolve with another promise (adopt its state: 2 microtasks, like JS).</summary>
    public void ResolveWith(IJsPromise p)
    {
        if (_alreadyResolved)
            return;
        _alreadyResolved = true;
        JsEventLoop.QueueMicrotask(() => p.ThenUntyped(v => FulfillCore(JsDyn.Coerce<T>(v)), r => RejectCore(r)));
    }
    public void Reject(object? reason)
    {
        if (_alreadyResolved)
            return;
        _alreadyResolved = true;
        RejectCore(reason);
    }

    private void FulfillCore(T v)
    {
        if (_state != State.Pending)
            return;
        _state = State.Fulfilled;
        _value = v;
        var rs = _reactions;
        _reactions = null;
        if (rs != null)
        foreach (var r in rs)
        {
            var ok = r.ok;
            if (r.sync)
                ok(v);
            else
                JsEventLoop.QueueMicrotask(() => ok(v));
        }
    }
    private void RejectCore(object? reason)
    {
        if (_state != State.Pending)
            return;
        _state = State.Rejected;
        _reason = reason;
        var rs = _reactions;
        _reactions = null;
        if (rs != null)
        foreach (var r in rs)
        {
            var err = r.err;
            if (r.sync)
                err(reason);
            else
                JsEventLoop.QueueMicrotask(() => err(reason));
        }
        if (!_handled)
            JsEventLoop.TrackRejection(this);
    }

    /// <summary>PerformPromiseThen: register callbacks (each runs as its own microtask once settled).</summary>
    internal void React(Action<T> ok, Action<object?> err)
    {
        if (!_handled)
        {
            _handled = true;
            JsEventLoop.UntrackRejection(this);
        }
        switch (_state)
        {
            case State.Pending:
                (_reactions ??= new()).Add((ok, err, false));
                break;
            case State.Fulfilled:
                {
                    var v = _value;
                    JsEventLoop.QueueMicrotask(() => ok(v));
                    break;
                }
            case State.Rejected:
                {
                    var r = _reason;
                    JsEventLoop.QueueMicrotask(() => err(r));
                    break;
                }
        }
    }
    void IJsPromise.ThenUntyped(Action<object?> onFulfilled, Action<object?> onRejected) => React(v => onFulfilled(v), onRejected);

    public JsPromise<U> As<U>()
    {
        if (this is JsPromise<U> same)
            return same;
        if (_views is JsPromise<U> cached)
            return cached;
        var p = new JsPromise<U>();
        _views = p;
        if (!_handled)
        {
            _handled = true;
            JsEventLoop.UntrackRejection(this);
        }
        switch (_state)
        {
            case State.Pending:
                (_reactions ??= new()).Add((v => p.SettleView(true, v), r => p.SettleView(false, r), true));
                break;
            case State.Fulfilled:
                p.SettleView(true, _value);
                break;
            case State.Rejected:
                p.SettleView(false, _reason);
                break;
        }
        return p;
    }
    internal void SettleView(bool ok, object? v)
    {
        _alreadyResolved = true;
        if (ok)
            FulfillCore(JsDyn.Coerce<T>(v));
        else
            RejectCore(v);
    }

    internal object? Reason => _reason;
    internal bool IsRejected => _state == State.Rejected;

    // ── then / catch / finally ──────────────────────────────────────────────────────────────────
    public JsPromise<R> then<R>(Func<T, R>? onFulfilled, Func<object?, R>? onRejected = null)
    {
        var p = new JsPromise<R>();
        React(v =>
        {
            if (onFulfilled == null)
            {
                p.Resolve((R)(object?)v!);
                return;
            }
            try
            {
                p.ResolveAny(onFulfilled(v));
            }
            catch (Exception e) { p.Reject(JsError.ToJsValue(e)); }
        }, r =>
        {
            if (onRejected == null)
            {
                p.Reject(r);
                return;
            }
            try
            {
                p.ResolveAny(onRejected(r));
            }
            catch (Exception e) { p.Reject(JsError.ToJsValue(e)); }
        });
        return p;
    }
    /// <summary><c>then</c> whose callback returns a promise (adopted).</summary>
    public JsPromise<R> then<R>(Func<T, JsPromise<R>>? onFulfilled, Func<object?, JsPromise<R>>? onRejected = null)
    {
        var p = new JsPromise<R>();
        React(v =>
        {
            if (onFulfilled == null)
            {
                p.Resolve((R)(object?)v!);
                return;
            }
            try
            {
                p.ResolveWith(onFulfilled(v));
            }
            catch (Exception e) { p.Reject(JsError.ToJsValue(e)); }
        }, r =>
        {
            if (onRejected == null)
            {
                p.Reject(r);
                return;
            }
            try
            {
                p.ResolveWith(onRejected(r));
            }
            catch (Exception e) { p.Reject(JsError.ToJsValue(e)); }
        });
        return p;
    }
    public JsPromise<R> then<R>(Action<T> onFulfilled, Action<object?>? onRejected = null)
        => then<R>((Func<T, R>)(v => { onFulfilled(v); return default!; }), onRejected == null ? (Func<object?, R>?)null : r => { onRejected(r); return default!; });
    public JsPromise<R> @catch<R>(Func<object?, R> onRejected) => then<R>((Func<T, R>?)null, onRejected);
    public JsPromise<R> @catch<R>(Func<object?, JsPromise<R>> onRejected) => then<R>((Func<T, JsPromise<R>>?)null, onRejected);
    public JsPromise<R> @catch<R>(Action<object?> onRejected) => then<R>((Func<T, R>?)null, (Func<object?, R>)(r => { onRejected(r); return default!; }));
    public JsPromise<T> @finally(Action f)
    {
        var p = new JsPromise<T>();
        React(v =>
        {
            try
            {
                f();
            }
            catch (Exception e) { p.Reject(JsError.ToJsValue(e)); return; }
            // spec: finally returns then(() => value) → one more tick
            var q = new JsPromise<object?>();
            q.Resolve(null);
            q.React(_ => p.Resolve(v), r => p.Reject(r));
        }, r =>
        {
            try
            {
                f();
            }
            catch (Exception e) { p.Reject(JsError.ToJsValue(e)); return; }
            var q = new JsPromise<object?>();
            q.Resolve(null);
            q.React(_ => p.Reject(r), r2 => p.Reject(r2));
        });
        return p;
    }

    /// <summary>Resolve with a value that might itself be a promise.</summary>
    internal void ResolveAny(object? v)
    {
        if (v is IJsPromise ip && v is not T)
        {
            ResolveWith(ip);
            return;
        }
        // a thenable of another type than T (`await thenable` resolves with what it passes to resolve)
        if (v is IJsObject && v is not T && ThenOf(v) is { } then)
        {
            if (_alreadyResolved)
                return;
            _alreadyResolved = true;
            ThenableJob(v, then);
            return;
        }
        Resolve(JsDyn.Coerce<T>(v));
    }
    /// <summary><c>await x</c> / <c>Promise.resolve(x)</c> where x may be a thenable: a promise of what it resolves to.</summary>
    public static JsPromise<T> FromAny(object? v)
    {
        if (v is JsPromise<T> same)
            return same;
        var p = new JsPromise<T>();
        p.ResolveAny(v);
        return p;
    }

    // ── await ──────────────────────────────────────────────────────────────────────────────────
    public Awaiter GetAwaiter() => new(this);
    public readonly struct Awaiter : ICriticalNotifyCompletion
    {
        private readonly JsPromise<T> _p;
        public Awaiter(JsPromise<T> p) => _p = p;
        /// <summary>Never synchronously complete: JS <c>await</c> always yields.</summary>
        public bool IsCompleted => false;
        public void OnCompleted(Action continuation) => _p.React(_ => continuation(), _ => continuation());
        public void UnsafeOnCompleted(Action continuation) => OnCompleted(continuation);
        public T GetResult()
        {
            if (_p._state == State.Rejected)
            {
                // a rejected exception keeps the stack of its throw (the awaiting frames are appended)
                if (_p._reason is Exception ex)
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex).Throw();
                throw JsError.FromThrown(_p._reason);
            }
            return _p._value;
        }
    }

    string? IJsObject.__className => "Promise";
    void IJsObject.__keys(List<string> into)
    {
    }
    bool IJsObject.__tryGet(string key, out object? value)
    {
        value = null;
        return false;
    }
    bool IJsObject.__trySet(string key, object? value) => false;
    public override string ToString() => _state switch { State.Pending => "Promise { <pending> }", State.Fulfilled => $"Promise {{ {JsInspect.Inspect(_value)} }}", _ => $"Promise {{ <rejected> {JsInspect.Inspect(_reason)} }}" };
}

/// <summary>Static <c>Promise.*</c>.</summary>
public static class JsPromise
{
    public static JsPromise<T> Resolve<T>(T value)
    {
        if (value is JsPromise<T> same)
            return same;
        var p = new JsPromise<T>();
        p.Resolve(value);
        return p;
    }
    public static JsPromise<T> Resolve<T>(JsPromise<T> value)
    {
        if (value != null)
            return value;
        var p = new JsPromise<T>();
        p.Resolve(default!);
        return p;   // Promise.resolve(undefined) binds here when T is object
    }
    public static JsPromise<T> Reject<T>(object? reason)
    {
        var p = new JsPromise<T>();
        p.Reject(reason);
        return p;
    }

    /// <summary><c>return p</c> inside an async function where p is a promise: the async function's promise adopts p
    /// through a NewPromiseResolveThenableJob, exactly like JS (signalled to the builder by an exception that compiled
    /// catch clauses filter out).</summary>
    public static T AdoptReturn<T>(IJsPromise p) => throw new JsAdoptReturn(p);

    public static JsPromise<JsArray<T>> All<T>(IEnumerable<JsPromise<T>> items)
    {
        var list = items.ToList();
        var result = new JsPromise<JsArray<T>>();
        var values = JsArray<T>.WithLength(list.Count);
        int remaining = list.Count;
        if (remaining == 0)
        {
            result.Resolve(values);
            return result;
        }
        for (int i = 0; i < list.Count; i++)
        {
            int idx = i;
            // Promise.all calls promiseResolve(p).then(...): for native promises, one reaction each
            list[i].React(v => { values[idx] = v; if (--remaining == 0) result.Resolve(values); }, r => result.Reject(r));
        }
        return result;
    }
    public static JsPromise<T> Race<T>(IEnumerable<JsPromise<T>> items)
    {
        var result = new JsPromise<T>();
        foreach (var p in items)
            p.React(v => result.Resolve(v), r => result.Reject(r));
        return result;
    }
    public static JsPromise<T> Any<T>(IEnumerable<JsPromise<T>> items)
    {
        var list = items.ToList();
        var result = new JsPromise<T>();
        int remaining = list.Count;
        var errors = new object?[list.Count];
        if (remaining == 0)
        {
            result.Reject(new JsError.AggregateError(errors, "All promises were rejected"));
            return result;
        }
        for (int i = 0; i < list.Count; i++)
        {
            int idx = i;
            list[i].React(v => result.Resolve(v), r => { errors[idx] = r; if (--remaining == 0) result.Reject(new JsError.AggregateError(errors, "All promises were rejected")); });
        }
        return result;
    }
    public static JsPromise<JsArray<JsObject>> AllSettled<T>(IEnumerable<JsPromise<T>> items)
    {
        var list = items.ToList();
        var result = new JsPromise<JsArray<JsObject>>();
        var values = JsArray<JsObject>.WithLength(list.Count);
        int remaining = list.Count;
        if (remaining == 0)
        {
            result.Resolve(values);
            return result;
        }
        for (int i = 0; i < list.Count; i++)
        {
            int idx = i;
            list[i].React(v => { values[idx] = JsObject.Of("status", "fulfilled", "value", v); if (--remaining == 0) result.Resolve(values); },
                          r => { values[idx] = JsObject.Of("status", "rejected", "reason", r); if (--remaining == 0) result.Resolve(values); });
        }
        return result;
    }
    /// <summary>Promise.all over a dynamic array (mixed promises / values).</summary>
    public static JsPromise<object?> AllDyn(object? arr)
    {
        var items = JsDyn.Iterate(arr).ToList();
        var result = new JsPromise<object?>();
        var values = JsArray<object?>.WithLength(items.Count);
        int remaining = items.Count;
        if (remaining == 0)
        {
            result.Resolve(values);
            return result;
        }
        for (int i = 0; i < items.Count; i++)
        {
            int idx = i;
            IJsPromise p = items[i] as IJsPromise ?? Resolve<object?>(items[i]);
            p.ThenUntyped(v => { values[idx] = v; if (--remaining == 0) result.Resolve(values); }, r => result.Reject(r));
        }
        return result;
    }
    private static List<JsPromise<object?>> DynItems(object? arr)
        => JsDyn.Iterate(arr).Select(it => it is IJsPromise p ? p.As<object?>() : Resolve<object?>(it)).ToList();
    public static JsPromise<object?> AllSettledDyn(object? arr) => AllSettled<object?>(DynItems(arr)).As<object?>();
    public static JsPromise<object?> AnyDyn(object? arr) => Any<object?>(DynItems(arr));
    public static JsPromise<object?> RaceDyn(object? arr)
    {
        var result = new JsPromise<object?>();
        foreach (var it in JsDyn.Iterate(arr))
            (it as IJsPromise ?? Resolve<object?>(it)).ThenUntyped(v => result.Resolve(v), r => result.Reject(r));
        return result;
    }
}

/// <summary>Internal signal: an async function returned a promise (see <see cref="JsPromise.AdoptReturn{T}"/>).</summary>
public sealed class JsAdoptReturn : Exception
{
    public readonly IJsPromise Promise;
    public JsAdoptReturn(IJsPromise p) : base("tsnet async return-adoption signal") => Promise = p;
}

/// <summary>The C# async method builder behind TS <c>async</c> functions.</summary>
public struct JsPromiseBuilder<T>
{
    private JsPromise<T> _promise;
    private IAsyncStateMachine? _sm;

    public static JsPromiseBuilder<T> Create() => new() { _promise = new JsPromise<T>() };
    public JsPromise<T> Task => _promise;

    public void Start<TSM>(ref TSM stateMachine) where TSM : IAsyncStateMachine => stateMachine.MoveNext();
    public void SetStateMachine(IAsyncStateMachine stateMachine) => _sm = stateMachine;
    public void SetResult(T result) => _promise.ResolveAny(result);
    public void SetException(Exception exception)
    {
        if (exception is JsAdoptReturn ar)
            _promise.ResolveWith(ar.Promise);
        else
            _promise.Reject(JsError.ToJsValue(exception));
    }

    public void AwaitOnCompleted<TA, TSM>(ref TA awaiter, ref TSM stateMachine) where TA : INotifyCompletion where TSM : IAsyncStateMachine
    {
        if (_sm == null)
        {
            var boxed = (IAsyncStateMachine)stateMachine;
            boxed.SetStateMachine(boxed);
            _sm = boxed;
        }
        awaiter.OnCompleted(_sm.MoveNext);
    }
    public void AwaitUnsafeOnCompleted<TA, TSM>(ref TA awaiter, ref TSM stateMachine) where TA : ICriticalNotifyCompletion where TSM : IAsyncStateMachine
        => AwaitOnCompleted(ref awaiter, ref stateMachine);
}

/// <summary>
/// The JS event loop: a microtask queue (promise reactions, queueMicrotask) and timers (<see cref="JsTimers"/>).
/// Tests call <see cref="Run"/> (drain everything, virtual time); the engine calls <see cref="Frame"/> once per frame.
/// </summary>
public static class JsEventLoop
{
    private static readonly Queue<Action> _mainMicro = new();
    private static readonly Queue<Action> _mainTasks = new();
    private static readonly List<IJsPromise> _mainUnhandled = new();
    // a Web Worker's thread has its own loop (JsWorker): promise reactions, tasks and unhandled rejections of code running
    // there stay there, never on the page's queues (which are single-threaded)
    [ThreadStatic] private static Queue<Action>? _wMicro, _wTasks;
    [ThreadStatic] private static List<IJsPromise>? _wUnhandled;
    private static Queue<Action> _micro => _wMicro ?? _mainMicro;
    private static Queue<Action> _tasks => _wTasks ?? _mainTasks;
    private static List<IJsPromise> _unhandled => _wUnhandled ?? _mainUnhandled;
    /// <summary>Make the calling thread a worker's event loop (JsWorker's thread, before the worker script runs).</summary>
    public static void EnterWorkerThread()
    {
        _wMicro = new();
        _wTasks = new();
        _wUnhandled = new();
        _wRef = new LoopRef(Environment.CurrentManagedThreadId, new());
    }

    /// <summary>A thread's event loop, for web APIs whose work is shared between the page and its workers (IndexedDB:
    /// one database's opens and transactions run one at a time across threads): <see cref="LoopRef.QueueTask"/> queues a
    /// task on that loop from any thread.</summary>
    public sealed class LoopRef
    {
        internal readonly int Thread;
        internal readonly System.Collections.Concurrent.ConcurrentQueue<Action> Inbox;
        internal LoopRef(int thread, System.Collections.Concurrent.ConcurrentQueue<Action> inbox)
        {
            Thread = thread;
            Inbox = inbox;
        }
        /// <summary>The calling thread is this loop's.</summary>
        public bool IsCurrent => Environment.CurrentManagedThreadId == Thread;
        /// <summary>A task on this loop (on its own thread: <see cref="JsEventLoop.QueueTask"/>, in order with the others).</summary>
        public void QueueTask(Action a)
        {
            if (IsCurrent)
                JsEventLoop.QueueTask(a);
            else
                Inbox.Enqueue(a);
        }
        /// <summary>Run <paramref name="a"/> now when called on this loop's thread, else as a task there.</summary>
        public void RunOrQueue(Action a)
        {
            if (IsCurrent)
                a();
            else
                Inbox.Enqueue(a);
        }
    }
    [ThreadStatic] private static LoopRef? _wRef;
    private static LoopRef? _mainRef;
    /// <summary>The calling thread's loop (a worker's, else the page's).</summary>
    public static LoopRef Current => _wRef ?? (_mainRef ??= new LoopRef(Environment.CurrentManagedThreadId, _posted));
    /// <summary>A worker thread's turn: its queued tasks (each followed by a microtask checkpoint) after a checkpoint.
    /// True when something ran.</summary>
    public static bool RunWorkerTurn()
    {
        if (_wMicro == null)
            return false;
        // tasks other threads queued on this loop (LoopRef.QueueTask)
        if (_wRef != null)
        while (_wRef.Inbox.TryDequeue(out var posted))
            _wTasks!.Enqueue(posted);
        bool any = _wMicro.Count > 0 || _wTasks!.Count > 0;
        RunMicrotasks();
        int n = _wTasks!.Count;
        for (int i = 0; i < n && _wTasks.Count > 0; i++)
        {
            var t = _wTasks.Dequeue();
            try
            {
                t();
            }
            catch (Exception e) { OnTaskError(e); }
            RunMicrotasks();
        }
        return any;
    }
    /// <summary>Called for promise rejections nobody handled by the end of a microtask checkpoint.</summary>
    public static Action<object?> OnUnhandledRejection = r => Console.Error.WriteLine("Uncaught (in promise) " + (r is JsError e ? e.ToString() : JsInspect.Inspect(r)));
    /// <summary>Called when a task throws (the browser reports it and the loop carries on).</summary>
    public static Action<Exception> OnTaskError = e => Console.Error.WriteLine("Uncaught " + (JsError.ToJsValue(e) is JsError je ? je.ToString() : e.ToString()));
    /// <summary>A browser-like host (<c>BdvEngine.Web.WebApp</c>) sets this: an exception thrown by a timer, a
    /// requestAnimationFrame callback or a microtask is reported through it and the loop carries on (like the browser
    /// console), and every requestAnimationFrame callback is followed by a microtask checkpoint. Null (default, tests):
    /// exceptions propagate to the caller of <see cref="Run"/> / <see cref="Frame"/>.</summary>
    public static Action<Exception>? OnUncaught;

    public static void QueueMicrotask(Action a) => _micro.Enqueue(a);
    /// <summary>[dom-text] Microtasks are waiting (the DOM runs a checkpoint after a listener of a browser-dispatched event).</summary>
    public static bool HasMicrotasks => _micro.Count > 0;

    /// <summary>Queue a task (a macrotask: what IndexedDB request events and similar web APIs post). Tasks run in FIFO
    /// order, each followed by a microtask checkpoint — before due timers in <see cref="Run"/> and <see cref="Frame"/>,
    /// and from the DOM tick when the engine drives the page (<see cref="RunTasks"/>).</summary>
    public static void QueueTask(Action a) => _tasks.Enqueue(a);
    private static readonly System.Collections.Concurrent.ConcurrentQueue<Action> _posted = new();
    /// <summary>Queue a task from any thread (engine work finishing on a pool thread): it runs on the loop's thread with
    /// the next <see cref="RunTasks"/> / <see cref="Run"/> / <see cref="Frame"/>.</summary>
    public static void Post(Action a)
    {
        if (_wTasks != null)
            _wTasks.Enqueue(a);
        else
            _posted.Enqueue(a);
    }
    private static void DrainPosted()
    {
        while (_posted.TryDequeue(out var a))
            _tasks.Enqueue(a);
    }
    /// <summary>Tasks waiting to run.</summary>
    public static int PendingTasks => _tasks.Count;

    /// <summary>Run the tasks queued before this call (tasks they queue wait for the next call), each followed by a
    /// microtask checkpoint. Returns how many ran.</summary>
    public static int RunTasks()
    {
        DrainPosted();
        int n = _tasks.Count, ran = 0;
        RunMicrotasks();
        while (ran < n && _tasks.Count > 0)
        {
            var t = _tasks.Dequeue();
            ran++;
            try
            {
                t();
            }
            catch (Exception e) { OnTaskError(e); }
            RunMicrotasks();
        }
        return ran;
    }

    /// <summary>Run microtasks until the queue is empty (a microtask checkpoint).</summary>
    public static void RunMicrotasks()
    {
        if (OnUncaught is { } report)
            while (_micro.Count > 0)
            {
                var m = _micro.Dequeue();
                try
                {
                    m();
                }
                catch (Exception e) { report(e); }
            }
        else
            while (_micro.Count > 0)
                _micro.Dequeue()();
        if (_unhandled.Count > 0)
        {
            var list = _unhandled.ToArray();
            _unhandled.Clear();
            foreach (var p in list)
                OnUnhandledRejection(p.GetType().GetProperty("Reason", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)?.GetValue(p));
        }
    }
    internal static void TrackRejection(IJsPromise p) => _unhandled.Add(p);
    internal static void UntrackRejection(IJsPromise p) => _unhandled.Remove(p);

    /// <summary>Drain microtasks, then fire timers in due order (virtual time jumps ahead), until nothing is left.</summary>
    public static void Run(int maxTimers = 10_000_000)
    {
        RunMicrotasks();
        int n = 0;
        while (n++ < maxTimers)
        {
            DrainPosted();
            if (_tasks.Count > 0)
            {
                var t = _tasks.Dequeue();
                try
                {
                    t();
                }
                catch (Exception e) { OnTaskError(e); }
                RunMicrotasks();
                continue;
            }
            if (!JsTimers.RunNext())
                break;
            RunMicrotasks();
        }
    }

    /// <summary>One engine frame: queued tasks, then advance time by <paramref name="dtMs"/> running due timers, then
    /// requestAnimationFrame callbacks.</summary>
    public static void Frame(double dtMs)
    {
        RunMicrotasks();
        RunTasks();
        JsTimers.Advance(dtMs);
        RunMicrotasks();
        JsTimers.RunAnimationFrames();
        RunMicrotasks();
    }

    /// <summary>Forget all pending work (between independent runs).</summary>
    public static void Reset()
    {
        _micro.Clear();
        _tasks.Clear();
        _unhandled.Clear();
        JsTimers.Reset();
    }
}

/// <summary><c>setTimeout</c> / <c>setInterval</c> / <c>requestAnimationFrame</c> on a scheduler the engine loop drives.</summary>
public static class JsTimers
{
    private sealed class Timer
    {
        public int Id; public double Due; public long Seq; public Action Fn = null!; public double Interval = -1; public bool Cancelled;
    }
    private static readonly PriorityQueue<Timer, (double, long)> _q = new();
    private static readonly Dictionary<int, Timer> _byId = new();
    private static readonly List<(int Id, Action<double> Fn)> _raf = new();
    private static int _nextId = 1;
    private static long _seq;
    /// <summary>Scheduler time in ms (virtual: advanced by <see cref="RunNext"/> / <see cref="Advance"/>).</summary>
    public static double Now;
    /// <summary>The page clock (<c>performance.now()</c>) when the host runs in real time, else null. A timer is due
    /// <c>delay</c> ms after it was set; the virtual timer clock above only moves per frame (and 1 ms per chained
    /// <c>setTimeout(0)</c> step, which keeps those batched within a frame), so after a long stretch of script inside one
    /// frame (a game's boot) it can be seconds behind the page — a <c>setTimeout(fn, 25000)</c> set then would fire long
    /// before 25 s. The base of a long timer (≥ <see cref="LongTimerMs"/>) is therefore never more than
    /// <see cref="MaxLagMs"/> behind this clock.</summary>
    public static Func<double>? Clock;
    /// <summary>How far the base of a new timer may trail <see cref="Clock"/> (ms).</summary>
    public const double MaxLagMs = 100;
    /// <summary>Only timers this long (ms) or longer count from <see cref="Clock"/>. Shorter ones keep the frame's timer clock:
    /// a chain like <c>setTimeout(next, 1)</c> after a slow first task (seconds here, milliseconds in Chrome) still runs before
    /// the next frame, as in Chrome, while a load timeout (<c>setTimeout(giveUp, 25000)</c>) waits its real 25 s.</summary>
    public const double LongTimerMs = 1000;

    private static double Clamp(double ms) => double.IsNaN(ms) || ms < 1 || ms > 2147483647 ? 1 : Math.Floor(ms);

    /// <summary>Set on a worker thread (JsWorker): setTimeout there queues a worker macrotask instead.</summary>
    [ThreadStatic] public static Action<Action, double>? ThreadTimeout;
    public static double setTimeout(Action fn, double ms = 0)
    {
        if (ThreadTimeout != null)
        {
            ThreadTimeout(fn, ms);
            return 0;
        }
        return Add(fn, Clamp(ms), -1);
    }
    public static double setInterval(Action fn, double ms = 0)
    {
        var d = Clamp(ms);
        return Add(fn, d, d);
    }
    private static double Add(Action fn, double delay, double interval)
    {
        double now = Now;
        if (Clock != null && delay >= LongTimerMs)
        {
            double page = Clock();
            if (page - MaxLagMs > now)
                now = page - MaxLagMs;
        }
        var t = new Timer { Id = _nextId++, Due = now + delay, Seq = _seq++, Fn = fn, Interval = interval };
        _byId[t.Id] = t;
        _q.Enqueue(t, (t.Due, t.Seq));
        return t.Id;
    }
    public static void clearTimeout(double? id)
    {
        if (id is double d && _byId.Remove((int)d, out var t))
            t.Cancelled = true;
    }
    public static void clearInterval(double? id) => clearTimeout(id);
    public static double requestAnimationFrame(Action<double> fn)
    {
        int id = _nextId++;
        _raf.Add((id, fn));
        return id;
    }
    public static void cancelAnimationFrame(double? id)
    {
        if (id is double d)
            _raf.RemoveAll(r => r.Id == (int)d);
    }

    /// <summary>Fire the next timer (advancing virtual time to it); false when none are pending.</summary>
    public static bool RunNext()
    {
        while (_q.TryDequeue(out var t, out _))
        {
            if (t.Cancelled)
                continue;
            if (t.Due > Now)
                Now = t.Due;
            Fire(t);
            return true;
        }
        if (_raf.Count > 0)
        {
            Now += 16;
            RunAnimationFrames();
            return true;
        }
        return false;
    }
    private static void Fire(Timer t, double lateEnd = double.NaN)
    {
        if (t.Interval >= 0)
        {
            t.Due = Now + t.Interval;
            // an interval more than a second behind the frame being advanced to (a long hitch) resumes from the frame
            // instead of firing once per missed period (like the browser / the DOM timers)
            if (t.Due <= lateEnd - 1000)
                t.Due = lateEnd + t.Interval;
            t.Seq = _seq++;
            _q.Enqueue(t, (t.Due, t.Seq));
        }
        else
            _byId.Remove(t.Id);
        if (JsEventLoop.OnUncaught is { } report)
        {
            try
            {
                t.Fn();
            }
            catch (Exception e) { report(e); }
        }
        else
            t.Fn();
    }
    /// <summary>Advance time by <paramref name="ms"/>, firing every timer that falls due (microtasks drained after each).</summary>
    public static void Advance(double ms)
    {
        double end = Now + ms;
        while (_q.TryPeek(out var t, out _) && t.Due <= end)
        {
            _q.Dequeue();
            if (t.Cancelled)
                continue;
            Now = Math.Max(Now, t.Due);
            Fire(t, end);
            JsEventLoop.RunMicrotasks();
        }
        Now = end;
    }
    /// <summary>Called before each requestAnimationFrame callback (deterministic harnesses).</summary>
    public static Action? BeforeAnimationFrame;
    public static void RunAnimationFrames() => RunAnimationFrames(null);
    /// <summary>Run the queued requestAnimationFrame callbacks with <paramref name="timestamp"/> (default: the timer clock).</summary>
    /// <summary>How many requestAnimationFrame callbacks the last <see cref="RunAnimationFrames(double?)"/> ran (frame logs).</summary>
    public static int LastAnimationFrameCallbacks;
    public static void RunAnimationFrames(double? timestamp)
    {
        LastAnimationFrameCallbacks = _raf.Count;
        if (_raf.Count == 0)
            return;
        var batch = _raf.ToArray();
        _raf.Clear();
        double ts = timestamp ?? Now;
        if (JsEventLoop.OnUncaught is { } report)
        {
            // browser host: each callback is followed by a microtask checkpoint; one that throws is reported
            foreach (var (_, fn) in batch)
            {
                BeforeAnimationFrame?.Invoke();
                try
                {
                    fn(ts);
                }
                catch (Exception e) { report(e); }
                JsEventLoop.RunMicrotasks();
            }
            return;
        }
        foreach (var (_, fn) in batch)
            fn(ts);
    }
    public static void Reset()
    {
        _q.Clear();
        _byId.Clear();
        _raf.Clear();
        Now = 0;
    }
}
