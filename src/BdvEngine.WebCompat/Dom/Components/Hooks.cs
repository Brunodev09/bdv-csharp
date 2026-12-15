namespace BdvEngine.Dom.Components;

/// <summary>
/// Preact hooks (<c>preact/hooks</c>), same semantics and timing: <c>using static BdvEngine.Dom.Components.Hooks;</c>
/// <code>
/// var (open, setOpen) = UseState(false);                 // setOpen(true) · setOpen.Update(o =&gt; !o)
/// var box = UseRef&lt;HTMLDivElement&gt;();                    // Div(new() { Ref = box }) · box.Current
/// UseEffect(() =&gt; { var id = setInterval(Tick, 1000); return () =&gt; clearInterval(id); }, []);
/// var sorted = UseMemo(() =&gt; list.OrderBy(x =&gt; x.Name).ToList(), [list]);
/// </code>
/// Call hooks only while a component renders, unconditionally and in the same order every render. Dependency arrays are
/// C# collection expressions (<c>[a, b]</c>); values compare like JS <c>===</c> (strings and numbers by value, objects by
/// reference); no array = run after every render, <c>[]</c> = once.
/// </summary>
public static class Hooks
{
    /// <summary>State that survives re-renders: <c>var (n, setN) = UseState(0)</c>. Setting a value equal to the current
    /// one (JS ===) does not re-render; several sets in one handler re-render once. Functional update:
    /// <c>setN.Update(x =&gt; x + 1)</c>.</summary>
    public static (T Value, Action<T> Set) UseState<T>(T initial)
    {
        var h = HookRuntime.Get<StateHook<T>>(HookRuntime.KState, "UseState");
        if (h.Comp == null)
        {
            h.Value = initial;
            h.Init(HookRuntime.Current!);
        }
        return (h.HasNext ? h.Next : h.Value, h.Setter!);
    }

    /// <summary>Lazy initial state (computed on the first render only): <c>UseState(() =&gt; Expensive())</c>.</summary>
    public static (T Value, Action<T> Set) UseState<T>(Func<T> init)
    {
        var h = HookRuntime.Get<StateHook<T>>(HookRuntime.KState, "UseState");
        if (h.Comp == null)
        {
            h.Value = init();
            h.Init(HookRuntime.Current!);
        }
        return (h.HasNext ? h.Next : h.Value, h.Setter!);
    }

    /// <summary>Functional state update (TS <c>setN(n =&gt; n + 1)</c>): <c>setN.Update(n =&gt; n + 1)</c>. Works on setters from
    /// <see cref="UseState{T}(T)"/>; the function gets the latest pending value (updates in one batch compose).</summary>
    public static void Update<T>(this Action<T> setState, Func<T, T> update)
    {
        if (setState.Target is StateHook<T> h)
            h.Apply(update);
        else
            throw new InvalidOperationException("Update(...) needs the setter returned by UseState (not a wrapper around it)");
    }

    /// <summary><c>var (state, dispatch) = UseReducer(Reduce, initial)</c>.</summary>
    public static (TState State, Action<TAction> Dispatch) UseReducer<TState, TAction>(Func<TState, TAction, TState> reducer, TState initial)
    {
        var h = HookRuntime.Get<ReducerHook<TState, TAction>>(HookRuntime.KState, "UseReducer");
        h.Reducer = reducer;
        if (h.Comp == null)
        {
            h.Value = initial;
            h.Init(HookRuntime.Current!);
        }
        return (h.HasNext ? h.Next : h.Value, h.Dispatch!);
    }

    /// <summary><c>UseReducer(reducer, arg, init)</c>: the initial state is <c>init(arg)</c>.</summary>
    public static (TState State, Action<TAction> Dispatch) UseReducer<TState, TAction, TArg>(Func<TState, TAction, TState> reducer, TArg arg, Func<TArg, TState> init)
    {
        var h = HookRuntime.Get<ReducerHook<TState, TAction>>(HookRuntime.KState, "UseReducer");
        h.Reducer = reducer;
        if (h.Comp == null)
        {
            h.Value = init(arg);
            h.Init(HookRuntime.Current!);
        }
        return (h.HasNext ? h.Next : h.Value, h.Dispatch!);
    }

    /// <summary>Run <paramref name="effect"/> after the frame paints, when <paramref name="deps"/> changed (null: after every
    /// render; <c>[]</c>: once).</summary>
    public static void UseEffect(Action effect, object?[]? deps = null) => HookRuntime.Effect(effect, deps, false);

    /// <summary>An effect returning its cleanup (run before the next run and on unmount):
    /// <c>UseEffect(() =&gt; { var id = setInterval(f, 500); return () =&gt; clearInterval(id); }, [])</c>.</summary>
    public static void UseEffect(Func<Action?> effect, object?[]? deps = null) => HookRuntime.Effect(effect, deps, false);

    /// <summary>Like UseEffect but synchronous after the DOM update, before paint (measure / scroll / focus).</summary>
    public static void UseLayoutEffect(Action effect, object?[]? deps = null) => HookRuntime.Effect(effect, deps, true);

    /// <summary>A layout effect returning its cleanup.</summary>
    public static void UseLayoutEffect(Func<Action?> effect, object?[]? deps = null) => HookRuntime.Effect(effect, deps, true);

    /// <summary>A mutable box kept across renders (<c>.Current</c>); changing it does not re-render. For an element:
    /// <c>var box = UseRef&lt;HTMLDivElement&gt;(); … Div(new() { Ref = box })</c>.</summary>
    public static Ref<T> UseRef<T>(T? initial = default)
    {
        var h = HookRuntime.Get<RefHook<T>>(HookRuntime.KRef, "UseRef");
        return h.R ??= new Ref<T>(initial);
    }

    /// <summary>A value computed when <paramref name="deps"/> change.</summary>
    public static T UseMemo<T>(Func<T> factory, object?[]? deps)
    {
        var h = HookRuntime.Get<MemoHook<T>>(HookRuntime.KMemo, "UseMemo");
        if (Same.ArgsChanged(h.Args, deps))
        {
            h.Value = factory();
            h.Args = deps;
        }
        return h.Value;
    }

    /// <summary>The same delegate instance until <paramref name="deps"/> change.</summary>
    public static T UseCallback<T>(T callback, object?[]? deps) where T : Delegate
    {
        var h = HookRuntime.Get<MemoHook<T>>(HookRuntime.KMemo, "UseCallback");
        if (Same.ArgsChanged(h.Args, deps))
        {
            h.Value = callback;
            h.Args = deps;
        }
        return h.Value;
    }

    /// <summary>The nearest provider's value (or the context's default); re-renders when it changes.</summary>
    public static T UseContext<T>(Context<T> context)
    {
        var c = HookRuntime.Current ?? throw HookRuntime.Outside("UseContext");
        var provider = ContextFrame.Find(c._globalContext, context);
        var h = HookRuntime.Get<ContextHook>(HookRuntime.KContext, "UseContext");
        h.Ctx = context;
        if (provider == null)
            return context.DefaultValue;
        if (!h.Subscribed)
        {
            h.Subscribed = true;
            provider.Sub(c);
        }
        return (T)provider.ValueObj!;
    }

    /// <summary>React 18's useSyncExternalStore (preact/compat's implementation): returns <paramref name="getSnapshot"/>()
    /// and re-renders when the store calls the listener given to <paramref name="subscribe"/> and the snapshot changed
    /// (===). <paramref name="subscribe"/> returns the unsubscribe action; keep it the same delegate across renders.</summary>
    public static T UseSyncExternalStore<T>(Func<Action, Action> subscribe, Func<T> getSnapshot)
    {
        var value = getSnapshot();
        var (w, force) = UseState(() => new StoreWrap<T>(new StoreBox<T> { Value = value, GetSnapshot = getSnapshot }));
        var inst = w.Inst;
        UseLayoutEffect(() =>
        {
            inst.Value = value;
            inst.GetSnapshot = getSnapshot;
            if (inst.Changed())
                force(new StoreWrap<T>(inst));
        }, [subscribe, value, getSnapshot]);
        UseEffect(() =>
        {
            if (inst.Changed())
                force(new StoreWrap<T>(inst));
            return subscribe(() => { if (inst.Changed()) force(new StoreWrap<T>(inst)); });
        }, [subscribe]);
        return value;
    }

    /// <summary>Re-render this component when <paramref name="store"/> is bumped, at most <paramref name="hz"/> times a second
    /// (the trailing bump always lands). Returns the store version of the last re-render. This is MOTHLIGHT's
    /// <c>useGame(hz)</c> line for line (useState + a useEffect subscription with the same throttle), so render counts
    /// and timing match the TS game.</summary>
    public static int UseStore(Store store, double hz = 10)
    {
        var (v, set) = UseState(0);
        UseEffect(() =>
        {
            double last = 0;
            int timer = 0;
            void F()
            {
                double now = store.Clock(), gap = 1000 / hz;
                if (now - last >= gap)
                {
                    last = now;
                    set(store.Version);
                }
                else if (timer == 0)
                    timer = DOM.setTimeout(() => { timer = 0; last = store.Clock(); set(store.Version); }, gap - (now - last));
            }
            Action f = F;
            store.Add(f);
            return () => { store.Remove(f); DOM.clearTimeout(timer); };
        }, [hz, store]);
        return v;
    }

    /// <summary>An id unique within the root, stable across renders (<c>"P0-0"</c>, like Preact's useId).</summary>
    public static string UseId()
    {
        var h = HookRuntime.Get<IdHook>(HookRuntime.KId, "UseId");
        return h.Value ??= "P" + HookRuntime.NextId();
    }

    /// <summary>Make this function component an error boundary: <c>var (error, reset) = UseErrorBoundary();</c> — errors
    /// thrown below it are caught and re-render it with <c>error</c> set; <c>reset()</c> clears it.</summary>
    public static (Exception? Error, Action Reset) UseErrorBoundary(Action<Exception, ErrorInfo>? onError = null)
    {
        var c = HookRuntime.Current ?? throw HookRuntime.Outside("UseErrorBoundary");
        var h = HookRuntime.Get<ErrorHook>(HookRuntime.KError, "UseErrorBoundary");
        h.Cb = onError;
        var (err, setErr) = UseState<Exception?>((Exception?)null);
        h.SetErr = setErr;
        if (c._hookDidCatch == null)
            c._hookDidCatch = (e, info) => { h.Cb?.Invoke(e, info); h.SetErr!(e); };
        return (err, h.Reset ??= () => h.SetErr!(null));
    }

    /// <summary>Expose a value through a parent's ref (<c>useImperativeHandle</c>).</summary>
    public static void UseImperativeHandle<T>(Ref<T>? r, Func<T> create, object?[]? deps = null)
    {
        UseLayoutEffect(() =>
        {
            if (r == null)
                return null;
            r.Current = create();
            return () => r.Current = default;
        }, deps == null ? null : [.. deps, r]);
    }
}

/// <summary>A source of "something changed" bumps that components follow with <see cref="Hooks.UseStore"/> (MOTHLIGHT's
/// <c>bump()</c> / <c>useGame</c>): <see cref="Bump"/> any number of times a frame; subscribers are told once, in the
/// next animation frame, and each re-renders at most at its own rate.</summary>
public sealed class Store
{
    private readonly List<Action> _subs = new();
    private bool _pending;
    /// <summary>Incremented by every <see cref="Bump"/>.</summary>
    public int Version
    {
        get; private set;
    }
    /// <summary>The clock used for throttling (ms); default the page clock <c>performance.now()</c>.</summary>
    public Func<double> Clock { get; set; } = () => BdvEngine.Three.THREE.performance.now();

    /// <summary>Mark state changed: every subscribed component re-renders (batched per animation frame).</summary>
    public void Bump()
    {
        Version++;
        if (_pending)
            return;
        _pending = true;
        DOM.requestAnimationFrame(_ =>
        {
            _pending = false;
            foreach (var s in _subs.ToArray())
                s();
        });
    }

    /// <summary>Subscribe a listener (called once per animation frame after bumps).</summary>
    public void Add(Action listener) => _subs.Add(listener);
    public void Remove(Action listener) => _subs.Remove(listener);
}

// ───────────────────────────────────────────── hook state

/// <summary>Thrown for hooks called in a different order than on the previous render, or outside a render.</summary>
public sealed class HookOrderException : InvalidOperationException
{
    public HookOrderException(string message) : base(message) { }
}

internal abstract class HookBase
{
}
internal interface IStateHook
{
    bool HasPending
    {
        get;
    }
    bool ApplyNext();
}

internal sealed class StoreWrap<T>
{
    public readonly StoreBox<T> Inst; public StoreWrap(StoreBox<T> i)
    {
        Inst = i;
    }
}

internal sealed class StoreBox<T>
{
    public T Value = default!;
    public Func<T> GetSnapshot = null!;
    public bool Changed()
    {
        try
        {
            return !Same.Eq(Value, GetSnapshot());
        }
        catch (Exception) { return true; }
    }
}

internal sealed class HookList
{
    public readonly List<HookBase> List = new();
    public readonly List<EffectHook> PendingEffects = new();
    public readonly List<int> Kinds = new();
    public int LastCount = -1;
}

internal sealed class StateHook<T> : HookBase, IStateHook
{
    public T Value = default!, Next = default!;
    public bool HasNext;
    public Component? Comp;
    public Action<T>? Setter;
    public bool HasPending => HasNext;
    public void Init(Component c)
    {
        Comp = c;
        Setter = Set;
        c._hasScuFromHooks = true;
    }
    public void Set(T v)
    {
        var cur = HasNext ? Next : Value;
        if (!Same.Eq(cur, v))
        {
            Next = v;
            HasNext = true;
            Comp!.EnqueueSetState();
        }
    }
    public void Apply(Func<T, T> f) => Set(f(HasNext ? Next : Value));
    public bool ApplyNext()
    {
        if (!HasNext)
            return false;
        var cur = Value;
        Value = Next;
        HasNext = false;
        Next = default!;
        return !Same.Eq(cur, Value);
    }
}

internal sealed class ReducerHook<TState, TAction> : HookBase, IStateHook
{
    public TState Value = default!, Next = default!;
    public bool HasNext;
    public Component? Comp;
    public Func<TState, TAction, TState> Reducer = null!;
    public Action<TAction>? Dispatch;
    public bool HasPending => HasNext;
    public void Init(Component c)
    {
        Comp = c;
        Dispatch = Do;
        c._hasScuFromHooks = true;
    }
    private void Do(TAction a)
    {
        var cur = HasNext ? Next : Value;
        var nv = Reducer(cur, a);
        if (!Same.Eq(cur, nv))
        {
            Next = nv;
            HasNext = true;
            Comp!.EnqueueSetState();
        }
    }
    public bool ApplyNext()
    {
        if (!HasNext)
            return false;
        var cur = Value;
        Value = Next;
        HasNext = false;
        Next = default!;
        return !Same.Eq(cur, Value);
    }
}

internal sealed class EffectHook : HookBase
{
    public Delegate? Value;           // Action or Func<Action?>, null once run
    public Action? Cleanup;
    public object?[]? Args, PendingArgs;
    public bool HasPendingArgs;
}

internal sealed class MemoHook<T> : HookBase
{
    public T Value = default!; public object?[]? Args;
}
internal sealed class RefHook<T> : HookBase
{
    public Ref<T>? R;
}
internal sealed class ContextHook : HookBase
{
    public object? Ctx; public bool Subscribed;
}
internal sealed class IdHook : HookBase
{
    public string? Value;
}
internal sealed class ErrorHook : HookBase
{
    public Action<Exception, ErrorInfo>? Cb; public Action<Exception?>? SetErr; public Action? Reset;
}

/// <summary>The hooks runtime (Preact's options._render / diffed / _commit / unmount).</summary>
internal static class HookRuntime
{
    internal const int KState = 1, KEffect = 3, KLayout = 4, KRef = 5, KMemo = 7, KContext = 9, KError = 10, KId = 11, KStore = 12;
    internal static Component? Current;
    internal static int Index;
    private static Component? _previous;
    private static int _ids;

    internal static int NextId() => _ids++;

    internal static Exception Outside(string hook) =>
        new HookOrderException($"{hook} was called outside a component render. Hooks run only inside a function component " +
                               "that is rendered through C(Component, props) — calling the component like a method (Component(props)) runs its " +
                               "hooks on the caller.");

    internal static T Get<T>(int kind, string name) where T : HookBase, new()
    {
        var c = Current ?? throw Outside(name);
        var hooks = c._hooks ??= new HookList();
        int i = Index++;
        if (i < hooks.List.Count)
        {
            if (hooks.List[i] is T t)
                return t;
            throw new HookOrderException($"{c.DisplayName}: hook #{i + 1} is {name} on this render but was {Describe(hooks.List[i])} on the previous one. " +
                                         "Hooks must be called in the same order on every render (not inside if / loops / after an early return).");
        }
        var h = new T();
        hooks.List.Add(h);
        return h;
    }

    private static string Describe(HookBase h)
    {
        var t = h.GetType();
        string n = t.Name.Split('`')[0].Replace("Hook", "");
        n = n switch
        {
            "State" => "UseState",
            "Reducer" => "UseReducer",
            "Effect" => "UseEffect/UseLayoutEffect",
            "Memo" => "UseMemo/UseCallback",
            "Ref" => "UseRef",
            "Context" => "UseContext",
            "Id" => "UseId",
            "Error" => "UseErrorBoundary",
            "Store" => "UseSyncExternalStore",
            "Throttle" => "UseStore",
            _ => n
        };
        return t.IsGenericType ? $"{n}<{string.Join(", ", t.GetGenericArguments().Select(a => a.Name))}>" : n;
    }

    internal static void Effect(Delegate effect, object?[]? deps, bool layout)
    {
        var h = Get<EffectHook>(layout ? KLayout : KEffect, layout ? "UseLayoutEffect" : "UseEffect");
        if (!Same.ArgsChanged(h.Args, deps))
            return;
        h.Value = effect;
        h.PendingArgs = deps;
        h.HasPendingArgs = true;
        if (layout)
            Current!._renderCallbacks.Add(h);
        else
            Current!._hooks!.PendingEffects.Add(h);
    }

    /// <summary>options._diff: no component is rendering.</summary>
    internal static void BeginDiff() => Current = null;

    /// <summary>options._render.</summary>
    internal static void BeginRender(Component c)
    {
        Current = c;
        Index = 0;
        var hooks = c._hooks;
        if (hooks != null)
        {
            if (ReferenceEquals(_previous, c))
            {
                // re-running in the same diff (setState during render): drop this render's queued effects, keep the new state
                hooks.PendingEffects.Clear();
                c._renderCallbacks.Clear();
                foreach (var h in hooks.List)
                {
                    if (h is IStateHook s)
                        s.ApplyNext();
                    if (h is EffectHook e)
                    {
                        e.PendingArgs = null;
                        e.HasPendingArgs = false;
                    }
                }
            }
            else
            {
                // effects still waiting for the frame run now, before the component renders again
                var pe = hooks.PendingEffects;
                for (int i = 0; i < pe.Count; i++)
                    InvokeCleanup(pe[i]);
                for (int i = 0; i < pe.Count; i++)
                    InvokeEffect(pe[i]);
                pe.Clear();
                Index = 0;
            }
        }
        _previous = c;
    }

    /// <summary>After a completed render: warn when the number of hooks changed (Preact tolerates it; it is a bug magnet).</summary>
    internal static void EndRender(Component c)
    {
        var hooks = c._hooks;
        if (hooks == null || !ReferenceEquals(Current, c))
            return;
        if (hooks.LastCount >= 0 && Index != hooks.LastCount)
            Scheduler.Warn($"{c.DisplayName} called {Index} hooks this render and {hooks.LastCount} on the previous one — a hook is called conditionally?");
        hooks.LastCount = Index;
    }

    /// <summary>options.diffed: schedule the passive effects, commit the effect deps.</summary>
    internal static void Diffed(Component? c)
    {
        if (c?._hooks is { } hooks)
        {
            if (hooks.PendingEffects.Count > 0)
                Scheduler.AfterPaint(c);
            foreach (var h in hooks.List)
                if (h is EffectHook e && e.HasPendingArgs)
                {
                    e.Args = e.PendingArgs;
                    e.PendingArgs = null;
                    e.HasPendingArgs = false;
                }
        }
        _previous = Current = null;
    }

    /// <summary>The shouldComponentUpdate Preact installs on components with state hooks.</summary>
    internal static bool UpdateHookState(Component c, object? nextProps)
    {
        var hooks = c._hooks;
        if (hooks == null)
            return true;
        bool updated = false, shouldUpdate = !ReferenceEquals(c._props, nextProps);
        foreach (var h in hooks.List)
            if (h is IStateHook s && s.HasPending)
            {
                updated = true;
                if (s.ApplyNext())
                    shouldUpdate = true;
            }
        return !updated || shouldUpdate;
    }

    internal static void InvokeCleanup(EffectHook h)
    {
        var comp = Current;
        var cleanup = h.Cleanup;
        if (cleanup != null)
        {
            h.Cleanup = null;
            cleanup();
        }
        Current = comp;
    }

    internal static void InvokeEffect(EffectHook h)
    {
        var v = h.Value;
        if (v == null)
            return;
        var comp = Current;
        h.Value = null;
        h.Cleanup = v switch
        {
            Func<Action?> f => f(),
            Action a => Run(a),
            _ => null,
        };
        Current = comp;
    }

    private static Action? Run(Action a)
    {
        a();
        return null;
    }
}
