using System.Collections;
using System.Runtime.CompilerServices;

namespace BdvEngine.Js;

/// <summary>JS iterator result <c>{ value, done }</c>.</summary>
public sealed class JsIterResult<T> : IJsObject
{
    public T value;
    public bool done;
    /// <summary>A finished iterator's value: the generator's return value (boxed: its type is not T), else undefined.</summary>
    internal object? doneValue;
    public JsIterResult(T value, bool done)
    {
        this.value = value;
        this.done = done;
    }
    /// <summary>A hand-written <c>{ value, done }</c> (an iterator object's <c>next()</c> result).</summary>
    public static JsIterResult<T> Of(object? value, bool done) => new(value is T t ? t : JsDyn.Coerce<T>(value), done) { doneValue = done ? value : null };
    /// <summary>The same result seen with another value type (a narrowed <c>IteratorReturnResult&lt;R&gt;</c>).</summary>
    public JsIterResult<R> Cast<R>() => new(JsDyn.Coerce<R>(done ? doneValue : value), done) { doneValue = doneValue };
    string? IJsObject.__className => null;
    void IJsObject.__keys(List<string> into)
    {
        into.Add("value");
        into.Add("done");
    }
    bool IJsObject.__tryGet(string key, out object? v)
    {
        v = key == "value" ? (done ? doneValue : value) : key == "done" ? done : null;
        return key is "value" or "done";
    }
    bool IJsObject.__trySet(string key, object? v)
    {
        if (key == "value")
            value = JsDyn.Coerce<T>(v);
        else if (key == "done")
            done = Js.Truthy(v);
        else
            return false;
        return true;
    }
}

/// <summary>
/// A JS iterator (what <c>map.keys()</c>, <c>arr.entries()</c> and generator functions return): single-pass,
/// <c>next()</c> works, and it is itself iterable (<c>for…of</c>, spread).
/// TS generators compile to C# iterator methods wrapped in this when their yields are plain statements outside
/// <c>try</c>/<c>catch</c>; every other generator (yield as an expression, <c>yield*</c>, yields under try/catch/finally) is a
/// coroutine (<see cref="JsGenCo{T}"/>): <c>next(v)</c>, <c>throw(e)</c>, <c>return(v)</c> and delegation behave as in JS.
/// </summary>
public sealed class JsIterator<T> : IEnumerable<T>, IJsObject, IJsGen
{
    private IEnumerator<T>? _e;
    private IEnumerable<T>? _src;
    private bool _done;
    /// <summary>Generator objects close (run pending finally blocks) when a for…of over them exits early; built-in
    /// iterators (array/map/set iterators) have no return() and stay resumable.</summary>
    private readonly bool _gen;
    /// <summary>A coroutine generator (two-way: sent values, throw / return at the suspended yield, delegation).</summary>
    private readonly JsGenCo<T>? _co;
    /// <summary>The generator's <c>return x</c> value (set by compiled generator bodies before <c>yield break</c>).</summary>
    public object? __ret;
    public JsIterator(IEnumerator<T> e) => _e = e;
    public JsIterator(IEnumerable<T> e) => _src = e;
    public JsIterator(IEnumerable<T> e, bool generator)
    {
        _src = e;
        _gen = generator;
    }
    public JsIterator(JsGenCo<T> co)
    {
        _co = co;
        _e = co;
        _gen = true;
    }
    /// <summary>A hand-written iterator object (<c>{ next() { … }, return?() { … } }</c>): leaving a for…of early calls its
    /// <c>return()</c> when it has one.</summary>
    public JsIterator(IEnumerator<T> e, bool closable)
    {
        _e = e;
        _gen = closable;
    }
    private IEnumerator<T> E => _e ??= _src!.GetEnumerator();

    public JsIterResult<T> next()
    {
        if (_co != null)
            return Co(JsGenCo<T>.Next, null);
        if (!_done && E.MoveNext())
            return new JsIterResult<T>(E.Current, false);
        var r = new JsIterResult<T>(default!, true);
        if (!_done)
        {
            _done = true;
            r.doneValue = __ret;
            if (__ret is T rt)
                r.value = rt;
        }
        return r;
    }
    /// <summary><c>it.next(v)</c>: <paramref name="sent"/> is what the suspended <c>yield</c> evaluates to (generators that
    /// never read it ignore it, like JS).</summary>
    public JsIterResult<T> next(object? sent) => _co != null ? Co(JsGenCo<T>.Next, sent) : next();
    /// <summary><c>it.return(v)</c>: finish early (runs pending <c>finally</c> blocks of a generator).</summary>
    public JsIterResult<T> @return(object? value = null)
    {
        if (_co != null)
            return Co(JsGenCo<T>.Return, value);
        _done = true;
        _e?.Dispose();
        return new JsIterResult<T>(value is T t ? t : default!, true) { doneValue = value };
    }
    /// <summary><c>it.throw(e)</c>: raise <paramref name="error"/> at the suspended <c>yield</c>.</summary>
    public JsIterResult<T> @throw(object? error)
    {
        if (_co != null)
            return Co(JsGenCo<T>.Throw, error);
        // a generator whose yields are plain statements outside try/catch: nothing in it can catch the error, so it is
        // closed (its finally blocks run) and the error propagates — what JS does
        if (!_gen)
            throw new JsError.TypeError("The iterator does not provide a 'throw' method");
        _done = true;
        _e?.Dispose();
        throw JsError.FromThrown(error);
    }
    private JsIterResult<T> Co(int mode, object? arg)
    {
        if (_co!.Resume(mode, arg))
            return new JsIterResult<T>(_co.Current, false);
        var ret = _co.TakeReturn();
        // `r.value` of a done result is the return value (typed T when the generator's TReturn is its T)
        return new JsIterResult<T>(ret is T t ? t : default!, true) { doneValue = ret };
    }
    /// <summary><see cref="IJsGen"/>: one step of <c>yield*</c> delegation to this iterator.</summary>
    bool IJsGen.__Step(int mode, object? arg, out object? value)
    {
        JsIterResult<T> r;
        if (mode == JsGenCo<T>.Next)
            r = next(arg);
        else if (mode == JsGenCo<T>.Throw)
            r = @throw(arg);
        else if (_co == null && !_gen)
        {
            _done = true;
            value = arg;
            return true;
        }   // no return(): the outer generator returns
        else
            r = @return(arg);
        value = r.done ? r.doneValue : r.value;
        return r.done;
    }

    public IEnumerator<T> GetEnumerator()
    {
        bool finished = false;
        try
        {
            while (!_done && E.MoveNext())
                yield return E.Current;
            finished = true;
            _done = true;
        }
        finally
        {
            // early exit (break / return / throw out of for…of): IteratorClose → generator.return()
            if (!finished && _gen && !_done)
            {
                _done = true;
                _e?.Dispose();
            }
        }
    }
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public JsArray<T> toArray() => new(this);
    /// <summary>Spread of a not-yet-started iterator over a bulk source (map keys/values, an array): append everything at
    /// once and finish the iterator, like consuming it element by element would.</summary>
    internal bool TryBulk(JsArray<T> dst)
    {
        if (_e != null || _done || _gen || _src is not IJsBulk<T> b)
            return false;
        b.AppendTo(dst);
        _done = true;
        return true;
    }

    string? IJsObject.__className => "Object [Generator]";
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

/// <summary>One step of <c>yield*</c> delegation (any element type): mode 0 next, 1 throw, 2 return; returns done, with the
/// yielded value or (done) the iterator's return value.</summary>
public interface IJsGen
{
    bool __Step(int mode, object? arg, out object? value);
}

/// <summary>
/// A coroutine generator: a compiled <c>function*</c> body is a C# <c>async</c> lambda (<see cref="JsGenTask"/>) whose
/// <c>yield</c>s are awaits on this object. <c>next(v)</c> resumes the suspended body with v as the yield's value,
/// <c>throw(e)</c> raises e there (catch / finally blocks see it), <c>return(v)</c> finishes it there (only finally blocks
/// run: <see cref="JsGenReturn"/>, which compiled catch clauses let through). <c>yield* inner</c> forwards next / throw /
/// return to the inner iterator and evaluates to its return value. Re-entering a running generator is a TypeError.
/// </summary>
public sealed class JsGenCo<T> : IEnumerator<T>, ICriticalNotifyCompletion
{
    public const int Next = 0, Throw = 1, Return = 2;
    private Func<JsGenTask>? _start;
    private JsGenTask? _task;
    private Action? _cont;
    private T _cur = default!;
    private bool _running, _finished;
    // the completion the suspended yield resumes with
    private int _mode;
    private object? _arg;
    private Exception? _exc;
    // the suspended yield is inside a try with a finally block (return() must unwind through it)
    private bool _protected;
    // yield*: the iterator being delegated to, and whether the delegation finished at once
    private IJsGen? _deleg;
    private bool _ready;
    /// <summary>The body's <c>return x</c> value.</summary>
    public object? __ret;

    public JsGenCo()
    {
    }
    /// <summary>The body (an async lambda); it runs on the first next().</summary>
    public void __Start(Func<JsGenTask> body) => _start = body;

    public T Current => _cur;
    object? IEnumerator.Current => _cur;
    public bool MoveNext()
    {
        if (Resume(Next, null))
            return true;
        __ret = null;
        return false;
    }
    public void Reset() => throw new NotSupportedException();
    /// <summary>for…of left early: generator.return() (pending finally blocks run).</summary>
    public void Dispose()
    {
        if (!_finished && !_running)
            Resume(Return, null);
    }

    internal object? TakeReturn()
    {
        var r = __ret;
        __ret = null;
        return r;
    }

    /// <summary>Resume the generator with a completion: true when it yielded again (<see cref="Current"/>), false when it
    /// finished (its return value in <see cref="__ret"/>). Exceptions the body lets escape propagate (it is then done).</summary>
    public bool Resume(int mode, object? arg)
    {
        if (_running)
            throw new JsError.TypeError("Generator is already running");
        if (_finished)
        {
            if (mode == Throw)
                throw JsError.FromThrown(arg);
            __ret = mode == Return ? arg : null;
            return false;
        }
        _running = true;
        try
        {
            if (_task == null)
            {
                // suspendedStart: throw / return finish it without running the body
                if (mode != Next)
                {
                    _finished = true;
                    _start = null;
                    if (mode == Throw)
                        throw JsError.FromThrown(arg);
                    __ret = arg;
                    return false;
                }
                var start = _start!;
                _start = null;
                _task = start();
                return Settle();
            }
            if (_deleg != null)
            {
                // yield*: forward to the inner iterator; the body stays suspended while it yields
                bool done;
                object? v;
                try
                {
                    done = _deleg.__Step(mode, arg, out v);
                }
                catch (Exception e) { _deleg = null; return Continue(Throw, null, e); }
                if (!done)
                {
                    _cur = JsDyn.Coerce<T>(v);
                    return true;
                }
                _deleg = null;
                return Continue(mode == Return ? Return : Next, v, null);
            }
            return Continue(mode, arg, null);
        }
        finally { _running = false; }
    }

    private bool Continue(int mode, object? arg, Exception? exc)
    {
        if (mode == Return && !_protected)
        {
            // no finally block encloses the suspended yield: the body just ends there
            _finished = true;
            _cont = null;
            __ret = arg;
            return false;
        }
        _mode = mode;
        _arg = arg;
        _exc = exc;
        var c = _cont!;
        _cont = null;
        c();
        return Settle();
    }

    private bool Settle()
    {
        if (!_task!.IsDone)
            return true;
        _finished = true;
        var e = _task.Error;
        if (e == null)
            return false;
        if (e is JsGenReturn gr)
        {
            __ret = gr.Value;
            return false;
        }
        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e).Throw();
        return false;
    }

    // ── what the compiled body awaits ──
    /// <summary><c>yield v</c> (<paramref name="inFinallyScope"/>: inside a try that has a finally block).</summary>
    public JsGenCo<T> __Yield(T v, bool inFinallyScope)
    {
        _cur = v;
        _protected = inFinallyScope;
        _ready = false;
        return this;
    }
    /// <summary><c>yield* inner</c>: evaluates to the inner iterator's return value.</summary>
    public JsGenCo<T> __YieldFrom(IJsGen inner, bool inFinallyScope)
    {
        _protected = inFinallyScope;
        if (inner.__Step(Next, null, out var v))
        {
            _ready = true;
            _mode = Next;
            _arg = v;
            _exc = null;
            return this;
        }
        _ready = false;
        _cur = JsDyn.Coerce<T>(v);
        _deleg = inner;
        return this;
    }
    public JsGenCo<T> GetAwaiter() => this;
    public bool IsCompleted => _ready;
    public void OnCompleted(Action continuation) => _cont = continuation;
    public void UnsafeOnCompleted(Action continuation) => _cont = continuation;
    /// <summary>The yield's value: what next(v) sent; throw(e) raises e here; return(v) unwinds from here.</summary>
    public object? GetResult()
    {
        _ready = false;
        var a = _arg;
        _arg = null;
        switch (_mode)
        {
            case Throw:
                var x = _exc;
                _exc = null;
                if (x != null)
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(x).Throw();
                throw JsError.FromThrown(a);
            case Return:
                throw new JsGenReturn(a);
            default:
                return a;
        }
    }
}

/// <summary>Internal signal: <c>generator.return(v)</c> unwinding a suspended generator body (finally blocks run, catch
/// clauses of compiled code let it through).</summary>
public sealed class JsGenReturn : Exception
{
    public readonly object? Value;
    public JsGenReturn(object? value) : base("tsnet generator return signal") => Value = value;
}

/// <summary>The task-like type of a coroutine generator's body (see <see cref="JsGenCo{T}"/>).</summary>
[AsyncMethodBuilder(typeof(JsGenBuilder))]
public sealed class JsGenTask
{
    internal bool IsDone;
    internal Exception? Error;
    internal Action? MoveNext;
    /// <summary>Called when the body finishes after an await (async generators settle their pending request then).</summary>
    internal Action? Done;
}

/// <summary>The C# async method builder behind coroutine generator bodies: runs synchronously, never schedules.</summary>
public struct JsGenBuilder
{
    private JsGenTask _t;
    public static JsGenBuilder Create() => new() { _t = new JsGenTask() };
    public JsGenTask Task => _t;
    public void Start<TSM>(ref TSM stateMachine) where TSM : IAsyncStateMachine => stateMachine.MoveNext();
    public void SetStateMachine(IAsyncStateMachine stateMachine)
    {
    }
    public void SetResult()
    {
        _t.IsDone = true;
        _t.Done?.Invoke();
    }
    public void SetException(Exception exception)
    {
        _t.IsDone = true;
        _t.Error = exception;
        _t.Done?.Invoke();
    }
    public void AwaitOnCompleted<TA, TSM>(ref TA awaiter, ref TSM stateMachine) where TA : INotifyCompletion where TSM : IAsyncStateMachine
    {
        if (_t.MoveNext == null)
        {
            var boxed = (IAsyncStateMachine)stateMachine;
            boxed.SetStateMachine(boxed);
            _t.MoveNext = boxed.MoveNext;
        }
        awaiter.OnCompleted(_t.MoveNext);
    }
    public void AwaitUnsafeOnCompleted<TA, TSM>(ref TA awaiter, ref TSM stateMachine) where TA : ICriticalNotifyCompletion where TSM : IAsyncStateMachine
        => AwaitOnCompleted(ref awaiter, ref stateMachine);
}

public static class JsIterator
{
    public static JsIterator<T> From<T>(IEnumerable<T> e) => new(e);
    /// <summary>A generator object (compiled <c>function*</c> body).</summary>
    public static JsIterator<T> Gen<T>(IEnumerable<T> e) => new(e, true);
    /// <summary>A coroutine generator object: <paramref name="co"/>'s body starts on the first next().</summary>
    public static JsIterator<T> Co<T>(JsGenCo<T> co) => new(co);
    /// <summary>Any iterator / iterable value as a <c>JsIterator&lt;T&gt;</c>: a JsIterator, an IEnumerable, else an object with
    /// a <c>next()</c> method (and maybe <c>return()</c>) called dynamically.</summary>
    public static JsIterator<T> FromAny<T>(object? o)
    {
        if (o is JsIterator<T> it)
            return it;
        if (o is IEnumerable<T> en)
            return new JsIterator<T>(en);
        if (o is null or JsNull)
            throw new JsError.TypeError("Result of the Symbol.iterator method is not an object");
        Func<JsIterResult<T>> next = () =>
        {
            var r = JsDyn.CallMethod(o, "next");
            if (r is null or JsNull)
                throw new JsError.TypeError("Iterator result undefined is not an object");
            var done = Js.Truthy(JsDyn.Get(r, "done"));
            return JsIterResult<T>.Of(JsDyn.Get(r, "value"), done);
        };
        Func<JsIterResult<T>>? ret = o is IJsObject jo && jo.__tryGet("return", out var rf) && rf is Delegate ? () => { JsDyn.CallMethod(o, "return"); return new JsIterResult<T>(default!, true); }
        : null;
        return FromNext(next, ret);
    }
    /// <summary>An iterator object written by hand (<c>{ next: () => ({ value, done }) }</c>).</summary>
    public static JsIterator<T> FromNext<T>(Func<JsIterResult<T>> next, Func<JsIterResult<T>>? ret = null) => new(new NextEnumerator<T>(next, ret), ret != null);
    private sealed class NextEnumerator<T> : IEnumerator<T>
    {
        private readonly Func<JsIterResult<T>> _next;
        private readonly Func<JsIterResult<T>>? _ret;
        private T _cur = default!;
        private bool _done;
        public NextEnumerator(Func<JsIterResult<T>> next, Func<JsIterResult<T>>? ret)
        {
            _next = next;
            _ret = ret;
        }
        public T Current => _cur;
        object? System.Collections.IEnumerator.Current => _cur;
        public bool MoveNext()
        {
            if (_done)
                return false;
            var r = _next();
            if (r == null)
                throw new JsError.TypeError("Iterator result undefined is not an object");
            if (r.done)
            {
                _done = true;
                return false;
            }
            _cur = r.value;
            return true;
        }
        public void Reset() => throw new NotSupportedException();
        public void Dispose()
        {
            if (!_done)
            {
                _done = true;
                _ret?.Invoke();
            }
        }
    }
    /// <summary><c>yield* x</c> of a dynamic value: a generator / iterator object delegates fully, any other iterable
    /// element by element.</summary>
    public static IJsGen AsGen<T>(object? o) => o as IJsGen ?? new JsIterator<T>(System.Linq.Enumerable.Select(JsDyn.Iterate(o), x => JsDyn.Coerce<T>(x)));
}

/// <summary>Turns dynamic objects (<see cref="JsObject"/> from JSON.parse, objects of another shape) into instances of
/// generated classes when TS code asserts <c>value as Foo</c>. Generated code registers one factory per interface.</summary>
/// <summary>A generated view class (one object seen through another interface).</summary>
public interface IJsView
{
    IJsObject Backing
    {
        get;
    }
}

/// <summary>A generated object-literal class whose declared members can be absent (a materialised copy of JSON that lacks
/// them: <c>JSON.parse(old) as Settings</c>): not own keys, skipped by spreads, <c>in</c>, Object.keys, JSON.</summary>
public interface IJsAbsent
{
    bool __gone(string key);
    bool __delete(string key);
    /// <summary>The literal's extra-key table (keys its class does not declare — symbol keys among them), if any.</summary>
    JsObject? __extBag => null;
}

public static class JsMaterialize
{
    private static readonly Dictionary<Type, Func<IJsObject, object>> _factories = new();
    private static readonly Dictionary<Type, Func<IJsObject, object>> _views = new();
    public static void Register(Type t, Func<IJsObject, object> f)
    {
        lock (_factories)
            _factories[t] = f;
    }
    /// <summary>Does the object have every one of these keys (a union constituent's required members)?</summary>
    public static bool HasAll(IJsObject o, string[] keys)
    {
        foreach (var k in keys)
        if (!o.__tryGet(k, out _))
            return false;
        return true;
    }
    public static void RegisterView(Type t, Func<IJsObject, object> f)
    {
        lock (_factories)
            _views[t] = f;
    }
    // generic object types (open definitions): their literal class (static __from) and view class; a closed instantiation's
    // factory / view is made the first time a dynamic object is cast to it (`loadGame<T>(): { meta: M; data: T }`)
    private static readonly Dictionary<Type, Type> _genericLit = new(), _genericView = new();
    /// <summary>A generic object type <paramref name="t"/> (open: <c>typeof(IPair&lt;,&gt;)</c>) and its class with a static
    /// <c>__from(IJsObject)</c> copying a dynamic object (open too).</summary>
    public static void RegisterGeneric(Type t, Type cls)
    {
        lock (_factories)
            _genericLit[t] = cls;
    }
    /// <summary>A generic object type (open) and its view class over a dynamic object (open; constructor <c>(IJsObject)</c>).</summary>
    public static void RegisterGenericView(Type t, Type view)
    {
        lock (_factories)
            _genericView[t] = view;
    }
    private static (Func<IJsObject, object>? F, Func<IJsObject, object>? View) Closed(Type t)
    {
        Type? lit, vw;
        var def = t.GetGenericTypeDefinition();
        lock (_factories)
        {
            _genericLit.TryGetValue(def, out lit);
            _genericView.TryGetValue(def, out vw);
        }
        if (lit == null && vw == null)
            return (null, null);
        var args = t.GetGenericArguments();
        Func<IJsObject, object>? f = null, view = null;
        try
        {
            if (lit != null && lit.MakeGenericType(args).GetMethod("__from", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static, new[] { typeof(IJsObject) }) is { } m)
                f = (Func<IJsObject, object>)Delegate.CreateDelegate(typeof(Func<IJsObject, object>), m);
            if (vw != null && vw.MakeGenericType(args).GetConstructor(new[] { typeof(IJsObject) }) is { } ci)
                view = o => ci.Invoke(new object[] { o });
        }
        catch (ArgumentException) { }   // type arguments outside the class's constraints
        lock (_factories)
        {
            if (f != null)
                _factories[t] = f;
            if (view != null)
                _views[t] = view;
        }
        return (f, view);
    }
    /// <summary>Write member <paramref name="key"/> of an object by name (views; unknown members go to the expando).</summary>
    /// <summary>The keys of <paramref name="o"/> outside <paramref name="declared"/> (kept when it is materialised as a class).</summary>
    public static JsObject? Extra(IJsObject o, string[] declared)
    {
        var keys = new List<string>();
        JsKeys.Own(o, keys);
        JsObject? r = null;
        foreach (var k in keys)
        if (Array.IndexOf(declared, k) < 0)
        {
            o.__tryGet(k, out var v);
            (r ??= new JsObject()).set(k, v);
        }
        return r;
    }
    /// <summary>The key order of <paramref name="o"/> (for a materialised copy to enumerate like the source).</summary>
    public static string[]? KeyOrder(IJsObject o)
    {
        var keys = new List<string>();
        JsKeys.Own(o, keys);
        return keys.Count == 0 ? null : keys.ToArray();
    }
    public static void SetField<T>(IJsObject o, string key, T value)
    {
        object? v = value;
        if (!o.__trySet(key, v))
            JsExpando.Set(o, key, v);
    }
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, Dictionary<Type, object>> _made = new();
    /// <summary>Materialise <paramref name="v"/> as <paramref name="t"/>; repeated casts of the same object return the same
    /// instance (so a dynamic object cast to an interface twice keeps one identity and one state).</summary>
    public static object? TryMaterialize(Type t, object v)
    {
        if (v is not IJsObject o)
            return null;
        var per = _made.GetOrCreateValue(v);
        if (per.TryGetValue(t, out var done))
            return done;
        var r = TryMaterializeCore(t, o, v);
        if (r != null)
            per[t] = r;
        return r;
    }
    /// <summary>A live view of dynamic object <paramref name="o"/> as interface <paramref name="t"/> (the same view each time;
    /// it replaces a copy made earlier), or null when <paramref name="t"/> has no view class.</summary>
    public static object? TryView(Type t, IJsObject o)
    {
        var per = _made.GetOrCreateValue(o);
        lock (per)
        if (per.TryGetValue(t, out var done) && done is IJsView)
            return done;
        Func<IJsObject, object>? view;
        lock (_factories)
            _views.TryGetValue(t, out view);
        if (view == null && t.IsGenericType && !t.IsGenericTypeDefinition)
            view = Closed(t).View;
        if (view == null)
            return null;
        var r = view(o);
        lock (per)
            per[t] = r;
        return r;
    }
    /// <summary>Member <paramref name="key"/> of a view's backing object as <typeparamref name="T"/>: an object member is viewed
    /// too (it lives in the backing object: writes through it reach the backing object's data), arrays and typed records are
    /// converted once and kept in the object, like <see cref="Field{T}"/>.</summary>
    public static T ViewField<T>(IJsObject o, string key) => o.__tryGet(key, out var v) ? Kept(o, key, v, JsDyn.View<T>(v)) : JsExpando.TryGet(o, key, out var x) ? Kept(o, key, x, JsDyn.View<T>(x))
        : typeof(T) == typeof(double) ? (T)(object)double.NaN : default!;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, bool> _declaresMethods = new();
    /// <summary>Does interface <paramref name="t"/> (or a base interface) declare a method (not a property accessor)?</summary>
    private static bool DeclaresMethods(Type t) => t.IsInterface && _declaresMethods.GetOrAdd(t, static tt =>
        tt.GetMethods().Concat(tt.GetInterfaces().SelectMany(i => i.GetMethods())).Any(m => !m.IsSpecialName));
    private static object? TryMaterializeCore(Type t, IJsObject o, object v)
    {
        Func<IJsObject, object>? f, view;
        lock (_factories)
        {
            _factories.TryGetValue(t, out f);
            _views.TryGetValue(t, out view);
        }
        if (f == null && view == null && t.IsGenericType && !t.IsGenericTypeDefinition)
            (f, view) = Closed(t);
        // a typed object (an instance of another generated class) is viewed, not copied: state stays shared
        if (view != null && o is not JsObject)
            return view(o is IJsView iv ? iv.Backing : o);
        // a dynamic object is copied into the literal class for fast fields, unless the copy would change what it does: its
        // getters would be read once (`get axis() { … }` must stay live) and the class's methods aren't filled from the
        // object's function members. Then view it live, as JS would (a type assertion never copies).
        if (view != null && o is JsObject jo && (jo.HasAccessors || DeclaresMethods(t)))
            return view(o);
        if (f != null && f(o) is { } fo)
            return fo;
        // no literal class to copy into (a union of object shapes whose factory finds no constituent for the object — JS
        // takes any object there): the live view
        if (view != null)
            return view(o);
        if (t.IsGenericType)
        {
            var g = t.GetGenericTypeDefinition();
            if (g == typeof(JsArray<>) && v is IJsArray src)
            {
                var r = (IJsArray)Activator.CreateInstance(t)!;
                for (int i = 0; i < src.Count; i++)
                    r.AddBoxed(src.GetBoxed(i));
                return r;
            }
            if (g == typeof(JsRecord<>) && v is IJsObject so)
            {
                var r = (IJsObject)Activator.CreateInstance(t)!;
                var keys = new List<string>();
                // Math / JSON / console seen as a record (`pick(Math, "max")`): their non-enumerable members too (a record's
                // keys are all enumerable — the documented property-attribute deviation)
                if (so is JsBuiltinNs ns)
                    ns.AllKeys(keys);
                else
                    JsKeys.Own(so, keys);
                foreach (var k in keys)
                {
                    so.__tryGet(k, out var x);
                    r.__trySet(k, x);
                }
                return r;
            }
        }
        return null;
    }
    /// <summary><c>{ ...v }</c> where only the runtime type of <paramref name="v"/> is known (a value of a union of object
    /// types): a shallow copy of the same generated class (its factory copies every member and the extra keys), else a
    /// plain object with <paramref name="v"/>'s own enumerable properties.</summary>
    public static object? Copy(object? v)
    {
        if (v == null || v is JsNull)
            return new JsObject();
        if (v is IJsObject && v is not JsObject && v is not IJsArray && v.GetType().GetField("__ko") != null)
        {
            // a generated object-literal class: the same class, members copied (its extra-keys bag copied too)
            var c = _clone(v);
            if (v.GetType().GetField("__ext") is { } ext && ext.GetValue(v) is JsObject bag)
            {
                var b2 = new JsObject();
                JsObj.Assign(b2, bag);
                ext.SetValue(c, b2);
            }
            return c;
        }
        Func<IJsObject, object>? f = null;
        if (v is IJsObject && v is not JsObject)
        lock (_factories)
            _factories.TryGetValue(v.GetType(), out f);
        if (f != null)
            return f((IJsObject)v);
        var r = new JsObject();
        JsObj.Assign(r, v);
        return r;
    }
    private static readonly Func<object, object> _clone = (Func<object, object>)Delegate.CreateDelegate(typeof(Func<object, object>), null,
        typeof(object).GetMethod("MemberwiseClone", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!);
    /// <summary>Set member <paramref name="key"/> of <paramref name="o"/> and return <paramref name="o"/> (object literal chains).</summary>
    public static object? With(object? o, string key, object? value)
    {
        JsDyn.Set(o, key, value);
        return o;
    }
    /// <summary>Read member <paramref name="key"/> of a dynamic object as <typeparamref name="T"/> (generated factories use it).
    /// A missing number reads NaN (undefined in arithmetic).</summary>
    public static T Field<T>(IJsObject o, string key) => o.__tryGet(key, out var v) ? Kept(o, key, v, JsDyn.Coerce<T>(v)) : JsExpando.TryGet(o, key, out var x) ? Kept(o, key, x, JsDyn.Coerce<T>(x))
        : typeof(T) == typeof(double) ? (T)(object)double.NaN : default!;
    private static bool IsTypedRecord(Type t) => t.IsGenericType && t.GetGenericTypeDefinition() == typeof(JsRecord<>) && t != typeof(JsRecord<object?>);
    /// <summary>A view's array or record member over a dynamic one (`data.cands` of parsed save data read as `string[]`,
    /// `progress` as `Record<string, number>`): the typed copy made from it replaces it in the object, so writes through the view
    /// (`push`, `[i] =`, `[k]++`) reach the object and the next read, as in JS, instead of landing in a fresh copy each time.</summary>
    private static T Kept<T>(IJsObject o, string key, object? v, T r)
    {
        if (ReferenceEquals(v, r) || o is IJsView)
            return r;
        if ((v is JsArray<object?> && r is IJsArray) || (v is JsRecord<object?> && r is not null && IsTypedRecord(r.GetType())))
            if (!o.__trySet(key, r))
                JsExpando.Set(o, key, r);
        return r;
    }
    /// <summary>The keys among <paramref name="keys"/> that <paramref name="o"/> has, in its key order, or null.</summary>
    public static string[]? Present(IJsObject o, string[] keys)
    {
        List<string>? r = null;
        var own = new List<string>();
        JsKeys.Own(o, own);
        foreach (var k in own)
        if (Array.IndexOf(keys, k) >= 0)
            (r ??= new()).Add(k);
        return r?.ToArray();
    }
    /// <summary>The required members <paramref name="o"/> lacks (a materialised copy keeps them absent), or null.</summary>
    public static string[]? Absent(IJsObject o, string[] required)
    {
        List<string>? r = null;
        foreach (var k in required)
        if (!o.__tryGet(k, out _) && !JsExpando.TryGet(o, k, out _))
            (r ??= new()).Add(k);
        return r?.ToArray();
    }
}
