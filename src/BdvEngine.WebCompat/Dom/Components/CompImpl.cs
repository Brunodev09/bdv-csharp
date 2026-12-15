using System.Collections;
using System.Reflection;

namespace BdvEngine.Dom.Components;

/// <summary>How one kind of component is created and rendered (function, class, memo, context provider / consumer,
/// portal). One static instance per kind and props type: a VNode holds a reference, nothing is allocated per use.</summary>
internal abstract class CompImpl
{
    internal abstract Component Create(object type, object? props);
    /// <summary>Render: the raw result (a VNode, text, an IEnumerable, or null).</summary>
    internal abstract object? Render(Component c);
    internal abstract string Name(object type);
    /// <summary>The context this component reads (class contextType, Consumer), or null.</summary>
    internal virtual IContext? ContextType(Component c) => null;
    /// <summary>Preact's componentWillUnmount for built-ins (provider, portal).</summary>
    internal virtual void WillUnmount(Component c)
    {
    }

    internal static string MethodName(Delegate d)
    {
        var n = d.Method.Name;
        // local functions: <<Main>$>g__FlyerView|0_3  →  FlyerView; lambdas: <Main>b__0_1 → (lambda)
        int g = n.IndexOf("g__", StringComparison.Ordinal);
        if (g >= 0)
        {
            int bar = n.IndexOf('|', g);
            return bar > g ? n.Substring(g + 3, bar - g - 3) : n[(g + 3)..];
        }
        if (n.StartsWith('<'))
            return "(lambda in " + (d.Method.DeclaringType?.Name ?? "?") + ")";
        return n;
    }
}

/// <summary>A function component <c>static VNode? Name(TProps p)</c>.</summary>
internal sealed class FuncImpl<P> : CompImpl
{
    internal static readonly FuncImpl<P> I = new();
    internal override Component Create(object type, object? props) => new HookComponent();
    internal override object? Render(Component c) => ((Func<P, VNode?>)c._type)((P)c._props!);
    internal override string Name(object type) => MethodName((Delegate)type);
}

/// <summary>A function component without props <c>static VNode? Name()</c>.</summary>
internal sealed class Func0Impl : CompImpl
{
    internal static readonly Func0Impl I = new();
    internal override Component Create(object type, object? props) => new HookComponent();
    internal override object? Render(Component c) => ((Func<VNode?>)c._type)();
    internal override string Name(object type) => MethodName((Delegate)type);
}

/// <summary>A class component.</summary>
internal sealed class ClassImpl<T> : CompImpl where T : Component
{
    internal static readonly ClassImpl<T> I = new();
    private static Func<object?, T>? _factory;
    /// <summary>Preact's <c>new Klass(props, context)</c>: a constructor taking the props if there is one, else the
    /// parameterless one (Props is readable inside it either way).</summary>
    internal override Component Create(object type, object? props)
    {
        _factory ??= Build();
        var keep = Component.ConstructingProps;
        Component.ConstructingProps = props;
        try
        {
            return _factory(props);
        }
        catch (System.Reflection.TargetInvocationException e) when (e.InnerException != null) { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(e.InnerException); throw; }
        finally { Component.ConstructingProps = keep; }
    }
    private static Func<object?, T> Build()
    {
        foreach (var c in typeof(T).GetConstructors())
            if (c.GetParameters().Length == 1)
            {
                var ci = c;
                return p => (T)ci.Invoke(new[] { p });
            }
        var c0 = typeof(T).GetConstructor(Type.EmptyTypes) ?? throw new InvalidOperationException($"{typeof(T).Name} needs a public constructor () or (TProps props)");
        return _ => (T)c0.Invoke(null);
    }
    internal override object? Render(Component c) => c.RenderClass();
    internal override string Name(object type) => typeof(T).Name;
    internal override IContext? ContextType(Component c) => c is IHasContextType h ? h.GetContextType() : null;
}

internal interface IHasContextType
{
    IContext? GetContextType();
}

// ───────────────────────────────────────────── memo

internal interface IMemo
{
    CompImpl Impl
    {
        get;
    }
}

/// <summary>Preact compat's memo(): a wrapper component with shouldComponentUpdate = !equal(prev, next) that renders the
/// wrapped component (a child, so its hooks are its own).</summary>
internal sealed class MemoInfo<P> : IMemo
{
    internal readonly Func<P, VNode?> Inner;
    internal readonly Func<P, P, bool>? Equal;
    internal readonly MemoImpl<P> ImplObj;
    public CompImpl Impl => ImplObj;
    internal MemoInfo(Func<P, VNode?> inner, Func<P, P, bool>? equal)
    {
        Inner = inner;
        Equal = equal;
        ImplObj = new MemoImpl<P>(this);
    }
    /// <summary>The delegate handed to the user (its Target is this object, which C() recognises).</summary>
    internal VNode? Invoke(P props) => new VNode(Inner, FuncImpl<P>.I, props);
}

internal sealed class MemoImpl<P> : CompImpl
{
    private readonly MemoInfo<P> _m;
    internal MemoImpl(MemoInfo<P> m)
    {
        _m = m;
    }
    internal override Component Create(object type, object? props) => new MemoComponent<P>(_m);
    internal override object? Render(Component c) => new VNode(_m.Inner, FuncImpl<P>.I, c._props);
    internal override string Name(object type) => "Memo(" + CompImpl.MethodName(_m.Inner) + ")";
}

internal sealed class MemoComponent<P> : Component
{
    private readonly MemoInfo<P> _m;
    internal MemoComponent(MemoInfo<P> m)
    {
        _m = m;
    }
    internal override bool CallShouldUpdate(object? nextProps)
    {
        var a = (P)_props!;
        var b = (P)nextProps!;
        return _m.Equal != null ? !_m.Equal(a, b) : Shallow.Differs(a, b);
    }
    internal override bool HasScu => true;
}

/// <summary>Preact compat's shallowDiffers for props objects: records (and classes overriding Equals) compare with Equals;
/// other classes field by field (=== per field: strings and numbers by value, objects by reference).</summary>
internal static class Shallow
{
    private static readonly Dictionary<Type, Func<object, object, bool>> _cmp = new();

    internal static bool Differs(object? a, object? b)
    {
        if (ReferenceEquals(a, b))
            return false;
        if (a == null || b == null)
            return true;
        var t = a.GetType();
        if (t != b.GetType())
            return true;
        return !Get(t)(a, b);
    }

    private static Func<object, object, bool> Get(Type t)
    {
        lock (_cmp)
        {
            if (_cmp.TryGetValue(t, out var f))
                return f;
            var eq = t.GetMethod("Equals", BindingFlags.Public | BindingFlags.Instance, new[] { typeof(object) });
            if (t.IsValueType || (eq != null && eq.DeclaringType != typeof(object)))
                f = (x, y) => x.Equals(y);
            else
            {
                var fields = t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                f = (x, y) =>
                {
                    foreach (var fi in fields)
                    if (!Same.Eq(fi.GetValue(x), fi.GetValue(y)))
                        return false;
                    return true;
                };
            }
            return _cmp[t] = f;
        }
    }
}

/// <summary>JS <c>===</c> for boxed values: strings and numbers by value, objects by reference.</summary>
internal static class Same
{
    internal static bool Eq(object? a, object? b)
    {
        if (ReferenceEquals(a, b))
            return true;
        if (a == null || b == null)
            return false;
        if (a is string sa)
            return b is string sb && string.Equals(sa, sb, StringComparison.Ordinal);
        var t = a.GetType();
        if (!t.IsValueType)
            return false;
        if (a is double da)
            return b is double db && da == db;
        if (a is float fa)
            return b is float fb && fa == fb;
        return t == b.GetType() && a.Equals(b);
    }

    internal static bool Eq<T>(T a, T b)
    {
        if (typeof(T) == typeof(double))
            return (double)(object)a! == (double)(object)b!;
        if (typeof(T).IsValueType)
            return EqualityComparer<T>.Default.Equals(a, b);
        return Eq((object?)a, (object?)b);
    }

    /// <summary>Preact's argsChanged.</summary>
    internal static bool ArgsChanged(object?[]? oldArgs, object?[]? newArgs)
    {
        if (oldArgs == null || newArgs == null || oldArgs.Length != newArgs.Length)
            return true;
        for (int i = 0; i < newArgs.Length; i++)
        if (!Eq(newArgs[i], oldArgs[i]))
            return true;
        return false;
    }

    /// <summary>Preact's key comparison (<c>key == oldVNode.key</c>, loose: 1 == "1").</summary>
    internal static bool Key(object? a, object? b)
    {
        if (ReferenceEquals(a, b))
            return true;
        if (a == null || b == null)
            return false;
        if (a is string sa && b is string sb)
            return string.Equals(sa, sb, StringComparison.Ordinal);
        if (a.GetType() == b.GetType())
            return a.Equals(b);
        if (a is string s1 && IsNum(b))
            return double.TryParse(s1, System.Globalization.CultureInfo.InvariantCulture, out var d1) && d1 == Convert.ToDouble(b);
        if (b is string s2 && IsNum(a))
            return double.TryParse(s2, System.Globalization.CultureInfo.InvariantCulture, out var d2) && d2 == Convert.ToDouble(a);
        if (IsNum(a) && IsNum(b))
            return Convert.ToDouble(a) == Convert.ToDouble(b);
        return a.Equals(b);
    }

    private static bool IsNum(object o) => o is int or long or double or float or short or byte or uint or ulong or decimal;

    /// <summary>Component / element type identity (Preact's <c>type == oldVNode.type</c>).</summary>
    internal static bool Type(object? a, object? b)
    {
        if (ReferenceEquals(a, b))
            return true;
        if (a is string sa)
            return b is string sb && string.Equals(sa, sb, StringComparison.Ordinal);
        if (a is Delegate da)
            return b is Delegate db && da.Equals(db);
        return false;
    }
}

// ───────────────────────────────────────────── context

/// <summary>A context created with <c>CreateContext(defaultValue)</c> (untyped view).</summary>
public interface IContext
{
    object? DefaultObject
    {
        get;
    }
}

/// <summary>
/// Preact's <c>createContext</c>: a value passed down the tree without props.
/// <code>
/// static readonly Context&lt;string&gt; Theme = CreateContext("light");
/// Theme.Provider("dark", C(Page))                   // &lt;Theme.Provider value="dark"&gt;&lt;Page/&gt;&lt;/Theme.Provider&gt;
/// var theme = UseContext(Theme);                    // in any component below
/// </code>
/// When the provided value changes, every component that read it re-renders (even below a Memo).
/// </summary>
public sealed class Context<T> : IContext
{
    /// <summary>The value seen without a provider above.</summary>
    public T DefaultValue
    {
        get;
    }
    object? IContext.DefaultObject => DefaultValue;
    internal readonly ProviderImpl<T> ProviderImplObj;
    internal readonly ConsumerImpl<T> ConsumerImplObj;
    internal string? Name;
    public Context(T defaultValue)
    {
        DefaultValue = defaultValue;
        ProviderImplObj = new ProviderImpl<T>(this);
        ConsumerImplObj = new ConsumerImpl<T>(this);
    }

    /// <summary><c>&lt;Ctx.Provider value={v}&gt;children&lt;/Ctx.Provider&gt;</c>.</summary>
    public VNode Provider(T value, params object?[] children) => new(this, ProviderImplObj, value, children);

    /// <summary><c>&lt;Ctx.Consumer&gt;{v =&gt; …}&lt;/Ctx.Consumer&gt;</c>.</summary>
    public VNode Consumer(Func<T, VNode?> render) => new(ConsumerImplObj, ConsumerImplObj, render);

    /// <summary>The current value at <paramref name="c"/>'s position (provider value or default).</summary>
    internal T ValueFor(ContextFrame? frame)
    {
        var p = ContextFrame.Find(frame, this);
        return p != null ? ((ProviderComponent<T>)p).Value : DefaultValue;
    }
}

internal interface IProvider
{
    void Sub(Component c);
    void Unsub(Component c);
    object? ValueObj
    {
        get;
    }
}

/// <summary>An immutable chain of the providers above a point of the tree (Preact's globalContext object).</summary>
internal sealed class ContextFrame
{
    public readonly object Ctx;
    public readonly IProvider Provider;
    public readonly ContextFrame? Next;
    public ContextFrame(object ctx, IProvider provider, ContextFrame? next)
    {
        Ctx = ctx;
        Provider = provider;
        Next = next;
    }
    public static IProvider? Find(ContextFrame? f, object ctx)
    {
        for (; f != null; f = f.Next)
        if (ReferenceEquals(f.Ctx, ctx))
            return f.Provider;
        return null;
    }
}

internal sealed class ProviderComponent<T> : Component, IProvider, IChildContext
{
    internal readonly Context<T> Ctx;
    private HashSet<Component>? _subs = new();
    internal ContextFrame? Frame;
    internal ProviderComponent(Context<T> ctx)
    {
        Ctx = ctx;
    }
    internal T Value => (T)_props!;
    public object? ValueObj => _props;
    public void Sub(Component c)
    {
        if (_subs == null || !_subs.Add(c))
            return;
        (c._providers ??= new()).Add(this);
    }
    public void Unsub(Component c) => _subs?.Remove(c);
    internal override bool HasScu => true;
    internal override bool CallShouldUpdate(object? nextProps)
    {
        // Preact: `if (this.props.value != _props.value) subs.forEach(c => { c._force = true; enqueueRender(c) })` — returns
        // undefined, so the provider itself always renders
        if (_subs != null && !Same.Eq(_props, nextProps))
            foreach (var c in _subs.ToArray())
            {
                c._force = true;
                Scheduler.Enqueue(c);
            }
        return true;
    }
    internal void Unmounted()
    {
        _subs = null;
    }
    public ContextFrame ChildFrame(ContextFrame? parent) => Frame != null && ReferenceEquals(Frame.Next, parent) ? Frame : (Frame = new ContextFrame(Ctx, this, parent));
}

internal sealed class ProviderImpl<T> : CompImpl
{
    private readonly Context<T> _ctx;
    internal ProviderImpl(Context<T> ctx)
    {
        _ctx = ctx;
    }
    internal override Component Create(object type, object? props) => new ProviderComponent<T>(_ctx);
    internal override object? Render(Component c) => c._vnode!.Kids;   // the children (Preact: props.children)
    internal override string Name(object type) => (_ctx.Name ?? "Context") + ".Provider";
    internal override void WillUnmount(Component c) => ((ProviderComponent<T>)c).Unmounted();
}

internal sealed class ConsumerImpl<T> : CompImpl
{
    private readonly Context<T> _ctx;
    internal ConsumerImpl(Context<T> ctx)
    {
        _ctx = ctx;
    }
    internal override Component Create(object type, object? props) => new HookComponent();
    internal override object? Render(Component c) => ((Func<T, VNode?>)c._props!)((T)c._context!);
    internal override string Name(object type) => (_ctx.Name ?? "Context") + ".Consumer";
    internal override IContext? ContextType(Component c) => _ctx;
}

// ───────────────────────────────────────────── portal

internal sealed class PortalProps
{
    public Node Container = null!;
    public object?[] Kids = Array.Empty<object?>();
}

/// <summary>Preact compat's createPortal: renders its children into another container (a separate root, committed when the
/// portal renders), with the context of its place in the tree.</summary>
internal sealed class PortalImpl : CompImpl
{
    internal static readonly PortalImpl I = new();
    internal override Component Create(object type, object? props) => new PortalComponent();
    internal override object? Render(Component c)
    {
        var pc = (PortalComponent)c;
        var p = (PortalProps)c._props!;
        if (pc.Container != null && !ReferenceEquals(pc.Container, p.Container))
            pc.UnmountRoot();
        pc.Container = p.Container;
        pc.Root ??= new Fiber { Kind = FKind.Root, Depth = c._fiber!.Depth + 1 };
        pc.Root.Parent = c._fiber;   // errors inside the portal reach boundaries above it
        Reconciler.RenderRoot(pc.Root, p.Container, ChildList.FromArgs(p.Kids), c._globalContext);
        return null;
    }
    internal override string Name(object type) => "Portal";
    internal override void WillUnmount(Component c) => ((PortalComponent)c).UnmountRoot();
}

internal sealed class PortalComponent : Component
{
    internal Node? Container;
    internal Fiber? Root;
    internal void UnmountRoot()
    {
        if (Root != null && Container != null)
            Reconciler.RenderRoot(Root, Container, ChildList.Empty, null);
        Root = null;
        Container = null;
    }
}
