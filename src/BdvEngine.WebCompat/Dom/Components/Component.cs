using System.Reflection;

namespace BdvEngine.Dom.Components;

/// <summary>
/// Base of every mounted component (Preact's <c>Component</c>): function components run on a hidden instance of it, class
/// components derive from <see cref="Component{TProps, TState}"/>. Holds the renderer's bookkeeping (props, dirty flag,
/// callbacks, hook state).
/// </summary>
public abstract class Component
{
    internal Fiber? _fiber;
    internal VNode? _vnode;
    internal SnapshotBox? _snapshot;
    internal object _type = null!;
    internal CompImpl _impl = null!;
    internal object? _props;
    internal object? _context;
    internal ContextFrame? _globalContext;
    internal Node? _parentDom;
    internal Node? _base;
    internal bool _dirty, _force;
    internal readonly List<object> _renderCallbacks = new();    // layout-effect hooks (EffectHook) and Actions (didMount …)
    internal readonly List<Action> _stateCallbacks = new();
    internal HookList? _hooks;
    internal Component? _pendingError, _processingException;
    internal bool _hasScuFromHooks;
    internal Action<Exception, ErrorInfo>? _hookDidCatch;       // useErrorBoundary
    [ThreadStatic] internal static object? ConstructingProps;   // the props while a class component's constructor runs
    internal List<IProvider>? _providers;                        // context providers this component subscribed to

    /// <summary>Re-render this component now-ish (batched like a state change) even if a <c>ShouldComponentUpdate</c> would
    /// skip it. <paramref name="callback"/> runs after the update is committed.</summary>
    public void ForceUpdate(Action? callback = null)
    {
        if (_fiber == null)
            return;
        _force = true;
        if (callback != null)
            _renderCallbacks.Add(callback);
        Scheduler.Enqueue(this);
    }

    /// <summary>Display name (the component function / class).</summary>
    public string DisplayName => _impl?.Name(_type) ?? GetType().Name;

    // ── what the reconciler asks a component (class components override) ──
    internal virtual bool IsClass => false;
    internal virtual ClassInfo? Info => null;
    /// <summary>Has a shouldComponentUpdate (Preact: <c>c.shouldComponentUpdate != null</c>).</summary>
    internal virtual bool HasScu => false;
    internal virtual bool HasWillUpdate => false;
    internal virtual void BeginNextState()
    {
    }
    internal virtual void CommitNextState()
    {
    }
    internal virtual void ApplyDerivedStateFromProps(object? props)
    {
    }
    internal virtual object? StateObj => null;
    internal virtual bool CallShouldUpdate(object? nextProps) => true;
    internal virtual void CallWillMount()
    {
    }
    internal virtual void CallWillReceiveProps(object? nextProps)
    {
    }
    internal virtual void CallWillUpdate(object? nextProps)
    {
    }
    internal virtual void CallDidMount()
    {
    }
    internal virtual void CallDidUpdate(object? prevProps, object? prevState, object? snapshot)
    {
    }
    internal virtual object? CallGetSnapshot(object? prevProps, object? prevState) => null;
    internal virtual void CallWillUnmount()
    {
    }
    internal virtual void CallDidCatch(Exception e, ErrorInfo info)
    {
    }
    internal virtual void CallDerivedStateFromError(Exception e)
    {
    }
    internal virtual object? RenderClass() => null;
    /// <summary>Preact's component.setState: queue a render (class state already merged by the caller).</summary>
    internal void EnqueueSetState()
    {
        if (_fiber != null)
            Scheduler.Enqueue(this);
    }

    /// <summary>Is this component an error boundary right now (has componentDidCatch / getDerivedStateFromError, or a
    /// useErrorBoundary hook)?</summary>
    internal bool HasDidCatch => _hookDidCatch != null || (Info?.DidCatch ?? false);
    internal bool HasDerivedStateFromError => Info?.DerivedStateFromError ?? false;

    internal void DidCatch(Exception e, ErrorInfo info)
    {
        if (_hookDidCatch != null)
            _hookDidCatch(e, info);
        else
            CallDidCatch(e, info);
    }
}

/// <summary>Details passed to <c>ComponentDidCatch</c>: the component stack (innermost first).</summary>
public sealed class ErrorInfo
{
    /// <summary>"in FlyerView\n in Missing\n in Board …" (innermost component first).</summary>
    public string ComponentStack { get; init; } = "";
    public override string ToString() => ComponentStack;
}

/// <summary>
/// A class component (Preact <c>class X extends Component&lt;P, S&gt;</c>): state, lifecycle and error boundaries.
/// <code>
/// sealed class Boundary : Component&lt;BoundaryProps, Exception?&gt;
/// {
///     public override void ComponentDidCatch(Exception e, ErrorInfo info) { ReportError(e); SetState(e); }
///     public override VNode? Render() =&gt; State != null ? Div(new() { Class = "err" }, State.Message) : Children(Props.Children);
/// }
/// // mount: C&lt;Boundary&gt;(new BoundaryProps { K = k }, page)
/// </code>
/// <see cref="Props"/> and <see cref="State"/> are read-only to the component: change state with <see cref="SetState(TState, Action?)"/>
/// (batched; one render per flush) or mutate a state object and call <see cref="Component.ForceUpdate"/>.
/// </summary>
public abstract class Component<TProps, TState> : Component
{
    private TState _state = default!;
    private TState _next = default!;
    private bool _hasNext;

    /// <summary>The props of the current render.</summary>
    public TProps Props => (TProps)(_props ?? (_fiber == null ? ConstructingProps : null))!;

    /// <summary>The current state. Assign it in the constructor for the initial state; afterwards use SetState.</summary>
    public TState State
    {
        get => _state;
        protected set
        {
            if (_fiber != null)
                throw new InvalidOperationException($"{GetType().Name}: assign State in the constructor; use SetState(...) afterwards");
            _state = value;
        }
    }

    /// <summary>The value of <see cref="ContextType"/>'s nearest provider (or its default).</summary>
    public object? Context => _context;

    /// <summary>Replace the state and queue a render; <paramref name="callback"/> runs after it is committed.</summary>
    public void SetState(TState next, Action? callback = null)
    {
        _next = next;
        _hasNext = true;
        if (_fiber != null)
        {
            if (callback != null)
                _stateCallbacks.Add(callback);
            Scheduler.Enqueue(this);
        }
    }

    /// <summary>Compute the next state from the pending one (several updates in one batch compose); return null to skip.</summary>
    public void SetState(Func<TState, TProps, TState?> updater, Action? callback = null)
    {
        var cur = _hasNext ? _next : _state;
        var r = updater(cur, Props);
        if (r is null)
            return;
        SetState(r, callback);
    }

    /// <summary>Render the component (read <see cref="Props"/> / <see cref="State"/>).</summary>
    public abstract VNode? Render();

    public virtual void ComponentDidMount()
    {
    }
    public virtual void ComponentDidUpdate(TProps prevProps, TState prevState, object? snapshot)
    {
    }
    public virtual void ComponentWillUnmount()
    {
    }
    /// <summary>Return false to skip a render (not called for ForceUpdate).</summary>
    public virtual bool ShouldComponentUpdate(TProps nextProps, TState nextState) => true;
    public virtual object? GetSnapshotBeforeUpdate(TProps prevProps, TState prevState) => null;
    /// <summary>Overriding this makes the component an error boundary: called with an error thrown by a descendant's render,
    /// effect or lifecycle method. Call SetState to show a fallback (an error a boundary doesn't handle goes further up).</summary>
    public virtual void ComponentDidCatch(Exception error, ErrorInfo info)
    {
    }
    /// <summary>Overriding this makes the component an error boundary: the state to render after a descendant threw
    /// (return null to pass the error on).</summary>
    public virtual TState? GetDerivedStateFromError(Exception error) => default;
    /// <summary>Called before every render with the new props: return a new state, or null to keep it.</summary>
    public virtual TState? GetDerivedStateFromProps(TProps props, TState state) => default;
    public virtual void ComponentWillMount()
    {
    }
    public virtual void ComponentWillReceiveProps(TProps nextProps)
    {
    }
    public virtual void ComponentWillUpdate(TProps nextProps, TState nextState)
    {
    }
    /// <summary>A context whose value this class reads as <see cref="Context"/> (Preact's <c>static contextType</c>).</summary>
    public virtual IContext? ContextType => null;

    // ── reconciler plumbing ──
    internal override bool IsClass => true;
    internal override bool HasScu => Info.ShouldUpdate;
    internal override bool HasWillUpdate => Info.WillUpdate;
    private ClassInfo? _info;
    internal override ClassInfo Info => _info ??= ClassInfo.For(GetType());
    internal override object? StateObj => _state;
    internal override void BeginNextState()
    {
        if (!_hasNext)
        {
            _next = _state;
            _hasNext = true;
        }
    }
    internal override void CommitNextState()
    {
        if (_hasNext)
        {
            _state = _next;
            _hasNext = false;
        }
    }
    internal override void ApplyDerivedStateFromProps(object? props)
    {
        if (!Info.DerivedStateFromProps)
            return;
        BeginNextState();
        var r = GetDerivedStateFromProps((TProps)props!, _next);
        if (r is not null)
            _next = r;
    }
    internal override bool CallShouldUpdate(object? nextProps) => ShouldComponentUpdate((TProps)nextProps!, _hasNext ? _next : _state);
    internal override void CallWillMount() => ComponentWillMount();
    internal override void CallWillReceiveProps(object? nextProps) => ComponentWillReceiveProps((TProps)nextProps!);
    internal override void CallWillUpdate(object? nextProps) => ComponentWillUpdate((TProps)nextProps!, _hasNext ? _next : _state);
    internal override void CallDidMount() => ComponentDidMount();
    internal override void CallDidUpdate(object? prevProps, object? prevState, object? snapshot) => ComponentDidUpdate((TProps)prevProps!, (TState)prevState!, snapshot);
    internal override object? CallGetSnapshot(object? prevProps, object? prevState) => GetSnapshotBeforeUpdate((TProps)prevProps!, (TState)prevState!);
    internal override void CallWillUnmount() => ComponentWillUnmount();
    internal override void CallDidCatch(Exception e, ErrorInfo info) => ComponentDidCatch(e, info);
    internal override void CallDerivedStateFromError(Exception e)
    {
        var s = GetDerivedStateFromError(e);
        if (s is not null)
            SetState(s);
    }
    internal override object? RenderClass() => Render();
}

/// <summary>The instance behind a function component (holds its hooks).</summary>
internal sealed class HookComponent : Component
{
    // Preact hooks install a shouldComponentUpdate on components with state hooks: skip the render when every pending
    // state update ended at the current value and the props object is the same; a forced render still applies them
    internal override bool HasScu => _hasScuFromHooks;
    internal override bool HasWillUpdate => _hasScuFromHooks;
    internal override bool CallShouldUpdate(object? nextProps) => HookRuntime.UpdateHookState(this, nextProps);
    internal override void CallWillUpdate(object? nextProps)
    {
        if (_force)
            HookRuntime.UpdateHookState(this, nextProps);
    }
}

/// <summary>Which lifecycle methods a class overrides (Preact checks <c>c.componentDidMount != null</c> …).</summary>
internal sealed class ClassInfo
{
    public bool DidMount, DidUpdate, WillUnmount, ShouldUpdate, Snapshot, DidCatch, DerivedStateFromError, DerivedStateFromProps,
        WillMount, WillReceiveProps, WillUpdate;
    private static readonly Dictionary<Type, ClassInfo> _cache = new();

    public static ClassInfo For(Type t)
    {
        lock (_cache)
        {
            if (_cache.TryGetValue(t, out var ci))
                return ci;
            bool O(string name)
            {
                for (var x = t; x != null && x != typeof(object); x = x.BaseType)
                {
                    if (x.IsGenericType && x.GetGenericTypeDefinition() == typeof(Component<,>))
                        return false;
                    var m = x.GetMethod(name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
                    if (m != null)
                        return true;
                }
                return false;
            }
            ci = new ClassInfo
            {
                DidMount = O("ComponentDidMount"),
                DidUpdate = O("ComponentDidUpdate"),
                WillUnmount = O("ComponentWillUnmount"),
                ShouldUpdate = O("ShouldComponentUpdate"),
                Snapshot = O("GetSnapshotBeforeUpdate"),
                DidCatch = O("ComponentDidCatch"),
                DerivedStateFromError = O("GetDerivedStateFromError"),
                DerivedStateFromProps = O("GetDerivedStateFromProps"),
                WillMount = O("ComponentWillMount"),
                WillReceiveProps = O("ComponentWillReceiveProps"),
                WillUpdate = O("ComponentWillUpdate"),
            };
            return _cache[t] = ci;
        }
    }
}
