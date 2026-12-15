using System.Runtime.CompilerServices;

namespace BdvEngine.Js;

/// <summary>
/// An async generator object (tsnet: <c>async function*</c>, docs/TSNET.md §3): <c>next(v)</c> / <c>return(v)</c> /
/// <c>throw(e)</c> return promises of <c>{ value, done }</c>, queued and settled in order. The body is a C# async lambda
/// (<see cref="JsGenTask"/>) that awaits promises like any async function and awaits this object at each <c>yield</c>.
/// </summary>
public sealed class JsAsyncGen<T> : IJsObject, IJsAsyncIter<T>, IJsAsyncIterBoxed, ICriticalNotifyCompletion
{
    private const int Next = JsGenCo<T>.Next, Throw = JsGenCo<T>.Throw, Return = JsGenCo<T>.Return;
    private Func<JsGenTask>? _start;
    private JsGenTask? _task;
    private Action? _cont;
    private bool _running, _finished, _protected;
    private int _mode; private object? _arg;
    private readonly Queue<(int mode, object? arg, JsPromise<JsIterResult<T>> p)> _queue = new();
    /// <summary>The body's <c>return x</c> value.</summary>
    public object? __ret;

    public void __Start(Func<JsGenTask> body) => _start = body;

    public JsPromise<JsIterResult<T>> next() => Enqueue(Next, null);
    public JsPromise<JsIterResult<T>> next(object? sent) => Enqueue(Next, sent);
    public JsPromise<JsIterResult<T>> @return(object? value = null) => Enqueue(Return, value);
    public JsPromise<JsIterResult<T>> @throw(object? error) => Enqueue(Throw, error);

    private JsPromise<JsIterResult<T>> Enqueue(int mode, object? arg)
    {
        var p = new JsPromise<JsIterResult<T>>();
        _queue.Enqueue((mode, arg, p));
        if (!_running)
            Drain();
        return p;
    }

    /// <summary>Serve the queued requests while the body is suspended (AsyncGeneratorDrainQueue / ResumeNext).</summary>
    private void Drain()
    {
        while (_queue.Count > 0 && !_running)
        {
            var (mode, arg, p) = _queue.Peek();
            if (_finished || (_task == null && mode != Next))
            {
                // completed (or closed before it started): next → done; return(v) → { v, done }; throw(e) → rejected
                _finished = true;
                _start = null;
                _queue.Dequeue();
                if (mode == Throw)
                    p.Reject(arg);
                else if (mode == Return)
                {
                    var rp = new JsPromise<object?>();
                    rp.ResolveAny(arg);
                    ((IJsPromise)rp).ThenUntyped(v => p.Resolve(JsIterResult<T>.Of(v, true)), r => p.Reject(r));
                }
                else
                    p.Resolve(new JsIterResult<T>(default!, true));
                continue;
            }
            _running = true;
            if (_task == null)
            {
                var s = _start!;
                _start = null;
                _task = s();
                _task.Done = OnBodyDone;
                if (_task.IsDone)
                    OnBodyDone();
            }
            else if (mode == Return && !_protected)
            {
                _running = false;
                _finished = true;
                _cont = null;
                continue;
            }   // nothing to unwind: just closed
            else
            {
                _mode = mode;
                _arg = arg;
                var c = _cont!;
                _cont = null;
                c();
            }
            // the body either yielded (resolved the request, _running = false), finished (OnBodyDone) or awaits a promise
            // (still running: it resumes from that promise's reaction)
        }
    }

    private void OnBodyDone()
    {
        _finished = true;
        _running = false;
        if (_queue.Count > 0)
        {
            var (_, _, p) = _queue.Dequeue();
            var e = _task!.Error;
            if (e is JsGenReturn gr)
                p.Resolve(JsIterResult<T>.Of(gr.Value, true));
            else if (e != null)
                p.Reject(JsError.ToJsValue(e));
            else
            {
                var r = __ret;
                __ret = null;
                p.Resolve(JsIterResult<T>.Of(r, true));
            }
        }
        if (_queue.Count > 0)
            JsEventLoop.QueueMicrotask(Drain);
    }

    // ── what the compiled body awaits at a yield ──
    public JsAsyncGen<T> __Yield(T v, bool inFinallyScope)
    {
        _protected = inFinallyScope;
        var (_, _, p) = _queue.Dequeue();
        _running = false;
        p.Resolve(new JsIterResult<T>(v, false));
        return this;
    }
    public JsAsyncGen<T> GetAwaiter() => this;
    public bool IsCompleted => false;
    public void OnCompleted(Action continuation)
    {
        _cont = continuation;
        // more requests queued while the body ran: serve them once the body has stopped
        if (_queue.Count > 0)
            JsEventLoop.QueueMicrotask(() => { if (!_running) Drain(); });
    }
    public void UnsafeOnCompleted(Action continuation) => OnCompleted(continuation);
    public object? GetResult()
    {
        var a = _arg;
        _arg = null;
        switch (_mode)
        {
            case Throw:
                throw JsError.FromThrown(a);
            case Return:
                throw new JsGenReturn(a);
            default:
                return a;
        }
    }

    JsPromise<JsIterResult<T>> IJsAsyncIter<T>.NextAsync() => next();
    JsPromise<JsIterResult<object?>> IJsAsyncIterBoxed.NextBoxed() => next().then<JsIterResult<object?>>((Func<JsIterResult<T>, JsIterResult<object?>>)(r => JsIterResult<object?>.Of(r.done ? r.doneValue : r.value, r.done)));
    JsPromise<JsIterResult<object?>>? IJsAsyncIterBoxed.ReturnBoxed() => @return().then<JsIterResult<object?>>((Func<JsIterResult<T>, JsIterResult<object?>>)(r => new JsIterResult<object?>(null, true)));
    JsPromise<JsIterResult<T>>? IJsAsyncIter<T>.ReturnAsync() => @return();
    string? IJsObject.__className => "Object [AsyncGenerator]";
    void IJsObject.__keys(List<string> into)
    {
    }
    bool IJsObject.__tryGet(string key, out object? value)
    {
        value = null;
        return false;
    }
    bool IJsObject.__trySet(string key, object? value) => false;
}

/// <summary>An async iterator (<c>for await</c>): next() → a promise of <c>{ value, done }</c>; return() closes it early.</summary>
public interface IJsAsyncIter<T>
{
    JsPromise<JsIterResult<T>> NextAsync();
    JsPromise<JsIterResult<T>>? ReturnAsync();
}

/// <summary>An async iterator of any element type, values boxed (adapting one element type to another).</summary>
public interface IJsAsyncIterBoxed
{
    JsPromise<JsIterResult<object?>> NextBoxed();
    JsPromise<JsIterResult<object?>>? ReturnBoxed();
}

/// <summary>An object with <c>[Symbol.asyncIterator]()</c> (a compiled class declaring it).</summary>
public interface IJsAsyncIterable<T>
{
    IJsAsyncIter<T> GetAsyncIterator();
}

public static class JsAsyncIter
{
    /// <summary>The async iterator <c>for await (x of src)</c> walks: an async generator / iterator, else a sync iterable
    /// whose values are awaited (CreateAsyncFromSyncIterator).</summary>
    public static IJsAsyncIter<T> Of<T>(object? src)
    {
        if (src is IJsAsyncIter<T> a)
            return a;
        if (src is IJsAsyncIterable<T> ai)
            return ai.GetAsyncIterator();
        if (src is IJsAsyncIterBoxed ab)
            return new Boxed<T>(ab);
        if (src is null or JsNull)
            throw new JsError.TypeError("undefined is not async iterable");
        return new FromSync<T>(JsDyn.Iterate(src).GetEnumerator());
    }
    private sealed class Boxed<T>(IJsAsyncIterBoxed inner) : IJsAsyncIter<T>
    {
        public JsPromise<JsIterResult<T>> NextAsync() => inner.NextBoxed().then<JsIterResult<T>>((Func<JsIterResult<object?>, JsIterResult<T>>)(r => JsIterResult<T>.Of(r.done ? r.doneValue : r.value, r.done)));
        public JsPromise<JsIterResult<T>>? ReturnAsync() => inner.ReturnBoxed()?.then<JsIterResult<T>>((Func<JsIterResult<object?>, JsIterResult<T>>)(r => new JsIterResult<T>(default!, true)));
    }
    private sealed class FromSync<T>(IEnumerator<object?> e) : IJsAsyncIter<T>
    {
        public JsPromise<JsIterResult<T>> NextAsync()
        {
            var p = new JsPromise<JsIterResult<T>>();
            if (!e.MoveNext())
            {
                p.Resolve(new JsIterResult<T>(default!, true));
                return p;
            }
            var v = new JsPromise<object?>();
            v.ResolveAny(e.Current);
            ((IJsPromise)v).ThenUntyped(x => p.Resolve(new JsIterResult<T>(JsDyn.Coerce<T>(x), false)), r => p.Reject(r));
            return p;
        }
        public JsPromise<JsIterResult<T>>? ReturnAsync()
        {
            e.Dispose();
            return null;
        }
    }
}
