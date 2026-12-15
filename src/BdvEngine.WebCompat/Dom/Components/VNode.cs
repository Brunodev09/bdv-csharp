using System.Collections;

namespace BdvEngine.Dom.Components;

internal enum VKind : byte
{
    Element, Component, Fragment
}

/// <summary>
/// A virtual DOM node: what one JSX expression evaluates to. Made by the element factories (<c>Div(…)</c>,
/// <c>SvgPath(…)</c>, <c>El("x-tag", …)</c>), <c>C(Component, props)</c> and <c>Frag(…)</c>; rendered with
/// <c>Render(vnode, container)</c> or returned from a component. A VNode is a description: it can be kept and returned
/// again (an unchanged VNode object skips its whole subtree on re-render, like Preact).
/// </summary>
public sealed class VNode
{
    internal readonly VKind Kind;
    /// <summary>Element tag ("div", "linearGradient").</summary>
    internal readonly string? Tag;
    internal readonly bool Svg;
    internal readonly Props? Props;
    /// <summary>Raw children of elements, fragments and providers (strings, numbers, VNodes, IEnumerables, null).</summary>
    internal readonly object?[] Kids;
    /// <summary>Component identity: the function (delegate), the class (System.Type), a Context (provider) …</summary>
    internal readonly object? Type;
    internal readonly CompImpl? Impl;
    /// <summary>Component props (your props object).</summary>
    internal readonly object? CProps;
    internal object? _key;
    internal IRef? _ref;

    internal VNode(string tag, Props? props, object?[] kids, bool svg)
    {
        Kind = VKind.Element;
        Tag = tag;
        Props = props;
        Kids = kids;
        Svg = svg;
        if (props != null)
        {
            _key = props._key;
            _ref = props._ref;
        }
    }

    internal VNode(object type, CompImpl impl, object? props, object?[]? kids = null)
    {
        Kind = VKind.Component;
        Type = type;
        Impl = impl;
        CProps = props;
        Kids = kids ?? Array.Empty<object?>();
    }

    internal VNode(object?[] kids)
    {
        Kind = VKind.Fragment;
        Kids = kids;
    }

    /// <summary>The key (set with <c>Key = …</c> in an element's props or <see cref="WithKey"/>).</summary>
    public object? Key => _key;

    /// <summary>Give this node a key (component and fragment nodes in a list):
    /// <c>items.Select(f =&gt; C(FlyerView, new FlyerProps { F = f }).WithKey(f.Id))</c>. Returns this node.</summary>
    public VNode WithKey(object? key)
    {
        _key = key;
        return this;
    }

    /// <summary>A ref filled with the class component instance (or the element) once mounted.</summary>
    public VNode WithRef(IRef? r)
    {
        _ref = r;
        return this;
    }

    /// <summary>The element tag, or the component's name.</summary>
    public string Name => Kind switch
    {
        VKind.Element => Tag!,
        VKind.Fragment => "Fragment",
        _ => Impl!.Name(Type!),
    };

    public override string ToString() => Kind == VKind.Element ? $"<{Tag}{(Props?._class != null ? " class=\"" + Props._class + "\"" : "")}>" : "<" + Name + ">";
}

/// <summary>Props of a component that takes children: <c>C(Board, new BoardProps { Path = "/" }, child1, child2)</c> stores
/// the children here (one child as is, several as an <c>object?[]</c>); render them with <c>Div(…, p.Children)</c>.
/// TS's <c>children: ComponentChildren</c>.</summary>
public interface IChildren
{
    object? Children
    {
        get; set;
    }
}

/// <summary>A ref an element or class component fills in (<c>Props.Ref</c>, <c>VNode.WithRef</c>): <see cref="Ref{T}"/>,
/// <see cref="Html.RefFn"/>.</summary>
public interface IRef
{
    /// <summary>The current value (untyped).</summary>
    object? CurrentObject
    {
        get;
    }
    /// <summary>Called by the renderer: the element / instance after mount, null on unmount.</summary>
    void SetCurrent(object? value);
}

/// <summary>Preact's <c>{ current }</c> ref: <c>UseRef&lt;HTMLDivElement&gt;()</c> for an element, <c>UseRef(0)</c> for a value
/// that survives re-renders without causing one.</summary>
public sealed class Ref<T> : IRef
{
    /// <summary>The value (the element once mounted, for element refs).</summary>
    public T? Current;
    public Ref()
    {
    }
    public Ref(T? initial)
    {
        Current = initial;
    }
    object? IRef.CurrentObject => Current;
    void IRef.SetCurrent(object? value)
    {
        if (value is T t)
            Current = t;
        else if (value == null)
            Current = default;
        else
            Scheduler.Warn($"Ref<{typeof(T).Name}> attached to a {value.GetType().Name}: left unset (use Ref<{value.GetType().Name}> or Ref<Element>)");
    }
    public override string ToString() => $"Ref({Current})";
}

/// <summary>A callback ref (<c>ref={el =&gt; …}</c>): called with the element after mount and null on unmount.</summary>
internal sealed class CallbackRef : IRef
{
    private readonly Action<object?> _fn;
    private object? _cur;
    public CallbackRef(Action<object?> fn)
    {
        _fn = fn;
    }
    public object? CurrentObject => _cur;
    public void SetCurrent(object? value)
    {
        _cur = value;
        _fn(value);
    }
}

/// <summary>Children of a VNode / render result as a list (no copy for arrays and ILists; a pooled list for lazy
/// sequences).</summary>
internal readonly struct ChildList
{
    private readonly object?[]? _arr;
    private readonly IList? _list;
    private readonly object? _one;
    private readonly int _n;
    internal readonly List<object?>? Pooled;

    private ChildList(object?[]? arr, IList? list, int n, List<object?>? pooled, object? one = null)
    {
        _arr = arr;
        _list = list;
        _n = n;
        Pooled = pooled;
        _one = one;
    }

    public int Count => _n;
    public object? this[int i] => _arr != null ? _arr[i] : _list != null ? _list[i] : _one;

    internal static readonly ChildList Empty = new(Array.Empty<object?>(), null, 0, null);

    /// <summary>Children given as JSX children arguments: one IEnumerable argument IS the children (Preact:
    /// <c>&lt;div&gt;{list}&lt;/div&gt;</c>), otherwise each argument is a child.</summary>
    internal static ChildList FromArgs(object?[] kids)
    {
        // (exact-type checks first: an interface test on a string / boxed number is the slow path)
        if (kids.Length == 1 && kids[0] is not (null or string or VNode or int or double) && kids[0] is IEnumerable e)
            return FromEnumerable(e);
        return new ChildList(kids, null, kids.Length, null);
    }

    /// <summary>A single render result: a VNode (or text) is one child; an IEnumerable its items.</summary>
    internal static ChildList FromResult(object? result)
    {
        if (result is not (null or VNode or string) && result is IEnumerable e)
            return FromEnumerable(e);
        return new ChildList(null, null, 1, null, result);
    }

    internal static ChildList FromEnumerable(IEnumerable e)
    {
        if (e is object?[] arr)
            return new ChildList(arr, null, arr.Length, null);
        if (e is IList l)
            return new ChildList(null, l, l.Count, null);
        var p = Pool.Rent();
        foreach (var x in e)
            p.Add(x);
        return new ChildList(null, p, p.Count, p);
    }

    internal void Release()
    {
        if (Pooled != null)
            Pool.Return(Pooled);
    }

    private static class Pool
    {
        private static readonly Stack<List<object?>> _free = new();
        public static List<object?> Rent() => _free.Count > 0 ? _free.Pop() : new List<object?>(16);
        public static void Return(List<object?> l)
        {
            l.Clear();
            if (_free.Count < 64)
                _free.Push(l);
        }
    }
}
