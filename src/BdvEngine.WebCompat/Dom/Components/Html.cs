using Event = BdvEngine.Three.Event;

namespace BdvEngine.Dom.Components;

/// <summary>
/// JSX for C# — <c>using static BdvEngine.Dom.Components.Html;</c> (with <c>using static …Hooks;</c> for the hooks).
/// <code>
/// static VNode Bar(BarProps p) =&gt;
///     Div(new() { Class = "ml-ui-bar " + (p.Class ?? ""), Style = new() { Height = p.H } },
///         I(new() { Style = new() { Width = Pct(Math.Clamp(p.V, 0, 1) * 100), Background = p.Color } }),
///         p.Label != null ? Span(p.Label) : null);
///
/// Render(C(App), document.getElementById("root")!);
/// </code>
/// Elements: <c>Div(props, children…)</c> / <c>Div(children…)</c> for every HTML tag, <c>Svg…</c> for SVG
/// (<c>SvgPath</c>, <c>SvgCircle</c> …), <c>El("any-tag", props, children…)</c>. Children: strings, numbers (printed like JS
/// <c>String(n)</c>), VNodes, null / bools (skipped), and any IEnumerable (lists, LINQ) — one list argument is the
/// children, several arguments each count as one child (a list among them is a fragment), exactly as in JSX.
/// Components: <c>C(FlyerView, new FlyerProps { … })</c>, class components <c>C&lt;Boundary&gt;(props, children…)</c>.
/// </summary>
public static partial class Html
{
    internal static VNode Element(string tag, Props? props, object?[]? children, bool svg) => new(tag, props, children ?? Array.Empty<object?>(), svg);

    /// <summary>Any element by tag name (custom elements, tags without a factory such as <c>&lt;s&gt;</c>): created in the
    /// namespace of where it is rendered (inside <c>&lt;svg&gt;</c>: SVG).</summary>
    [System.Runtime.CompilerServices.OverloadResolutionPriority(1)]
    public static VNode El(string tag, Props? props, params object?[] children) => new(tag, props, children, false);

    /// <summary>Any element by tag name, without attributes.</summary>
    public static VNode El(string tag, params object?[] children) => new(tag, null, children, false);

    /// <summary>A fragment (JSX <c>&lt;&gt;…&lt;/&gt;</c>): several children without a wrapper element. Key it with
    /// <see cref="VNode.WithKey"/>.</summary>
    public static VNode Frag(params object?[] children) => new(children);

    // ── components ──

    /// <summary>A function component without props: <c>C(Spinner)</c>.</summary>
    public static VNode C(Func<VNode?> component) => new(component, Func0Impl.I, null);

    /// <summary>A function component: <c>C(FlyerView, new FlyerProps { F = f, Mad = mad })</c> — JSX
    /// <c>&lt;FlyerView f={f} mad={mad} /&gt;</c>. Never call a component like a method: its hooks would belong to the caller.</summary>
    public static VNode C<P>(Func<P, VNode?> component, P props) =>
        new(component, component.Target is IMemo m ? m.Impl : FuncImpl<P>.I, props);

    /// <summary>A function component with children (its props implement <see cref="IChildren"/>):
    /// <c>C(Board, new BoardProps { Path = "/" }, Div(…), Div(…))</c>.</summary>
    public static VNode C<P>(Func<P, VNode?> component, P props, params object?[] children) where P : IChildren
    {
        props.Children = children.Length == 1 ? children[0] : children;
        return C(component, props);
    }

    /// <summary>A class component without props: <c>C&lt;Clock&gt;()</c>.</summary>
    public static VNode C<T>() where T : Component => new(typeof(T), ClassImpl<T>.I, null);

    /// <summary>A class component: <c>C&lt;Boundary&gt;(new BoundaryProps { K = k }, page)</c> (children need props that
    /// implement <see cref="IChildren"/>).</summary>
    public static VNode C<T>(object? props, params object?[] children) where T : Component
    {
        if (children.Length > 0)
        {
            if (props is IChildren ic)
                ic.Children = children.Length == 1 ? children[0] : children;
            else
                throw new ArgumentException($"{typeof(T).Name}: children need props that implement IChildren");
        }
        return new(typeof(T), ClassImpl<T>.I, props);
    }

    /// <summary>Preact's <c>memo(Component, arePropsEqual?)</c>: a component that skips re-rendering while its props are equal
    /// (records compare by value; other classes field by field like Preact's shallow compare). Keep the result in a static
    /// field: <c>static readonly Func&lt;RowProps, VNode?&gt; MemoRow = Memo&lt;RowProps&gt;(Row);</c> then <c>C(MemoRow, …)</c>.</summary>
    public static Func<P, VNode?> Memo<P>(Func<P, VNode?> component, Func<P, P, bool>? arePropsEqual = null) =>
        new MemoInfo<P>(component, arePropsEqual).Invoke;

    /// <summary>Render <paramref name="children"/> into another DOM node (preact/compat's createPortal) — a dialog layer, a
    /// tooltip under <c>document.body</c> — keeping this place's context.</summary>
    public static VNode Portal(Node container, params object?[] children) =>
        new(PortalImpl.I, PortalImpl.I, new PortalProps { Container = container, Kids = children });

    /// <summary>A context: <c>static readonly Context&lt;T&gt; Theme = CreateContext(defaultValue)</c>.</summary>
    public static Context<T> CreateContext<T>(T defaultValue, string? name = null) => new(defaultValue) { Name = name };

    /// <summary>A ref object outside a component (class components, module level): <c>CreateRef&lt;HTMLDivElement&gt;()</c>.</summary>
    public static Ref<T> CreateRef<T>() => new();

    /// <summary>A callback ref: called with the element after mount and with null on unmount.</summary>
    public static IRef RefFn(Action<Element?> callback) => new CallbackRef(o => callback(o as Element));

    // ── rendering ──

    private static readonly Dictionary<Node, Fiber> _roots = new(ReferenceEqualityComparer.Instance);

    /// <summary>Preact's <c>render(vnode, container)</c>: render into <paramref name="container"/> (its previous content is
    /// replaced); calling it again with a new tree updates in place; <c>null</c> unmounts. Synchronous: the DOM is updated
    /// and layout effects have run when it returns; effects run after the next frame.</summary>
    public static void Render(VNode? vnode, Node container)
    {
        if (!_roots.TryGetValue(container, out var root))
        {
            if (vnode == null)
                return;
            root = new Fiber { Kind = FKind.Root };
            _roots[container] = root;
            while (container.lastChild != null)
                container.removeChild(container.lastChild);
        }
        Reconciler.RenderRoot(root, container, vnode == null ? ChildList.Empty : ChildList.FromResult(vnode), null);
        if (vnode == null)
            _roots.Remove(container);
    }

    /// <summary>Unmount whatever <see cref="Render"/> put into <paramref name="container"/> (cleanups run).</summary>
    public static void Unmount(Node container) => Render(null, container);

    /// <summary>Tests and tools: run everything that is pending now — queued re-renders, layout effects and the effects
    /// waiting for the next frame — until nothing is left (Preact test-utils' <c>act()</c>).</summary>
    public static void Flush() => Scheduler.Flush();

    /// <summary>Run <paramref name="action"/> (state changes, simulated input), then <see cref="Flush"/>.</summary>
    public static void Act(Action action)
    {
        action();
        Flush();
    }

    /// <summary>Component re-renders waiting for the next flush, effects waiting for the next frame.</summary>
    public static (int Renders, int Effects) Pending => (Scheduler.Pending, Scheduler.PendingEffects);

    /// <summary>Where uncaught component errors go (component name + stack); default: stderr, prefixed <c>[ui]</c>.
    /// MOTHLIGHT's kernel routes it to its error list.</summary>
    public static Action<Exception, string>? OnError
    {
        get; set;
    }

    /// <summary>Inspection for tools and tests (a devtools-like view of what the components made).</summary>
    public static class DevTools
    {
        /// <summary>Record which fiber made each element from now on (off by default: a weak table entry per element).</summary>
        public static bool Track;
        internal static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Element, Fiber> Fibers = new();

        /// <summary>The props the element was last rendered with (needs <see cref="Track"/>).</summary>
        public static Props? PropsOf(Element el) => Fibers.TryGetValue(el, out var f) ? f.V?.Props : null;

        /// <summary>The name of the component that rendered the element (needs <see cref="Track"/>).</summary>
        public static string? ComponentOf(Element el)
        {
            if (!Fibers.TryGetValue(el, out var f))
                return null;
            for (var p = f.Parent; p != null; p = p.Parent)
            if (p.Comp != null)
                return p.Comp.DisplayName;
            return null;
        }

        /// <summary>The element's style prop in Preact's setStyle form, sorted: <c>width=80px</c>, <c>opacity=0.5</c>,
        /// <c>--x=3</c>, or <c>css=…</c> for a string style (what the component layer handed to the DOM).</summary>
        public static List<string> StyleOf(Element el)
        {
            var l = new List<string>();
            var st = PropsOf(el)?._style;
            if (st == null)
                return l;
            if (st._cssText != null)
            {
                l.Add("css=" + st._cssText);
                return l;
            }
            for (int i = 0; i < st._count; i++)
                l.Add(st._items![i].Key.Camel + "=" + StyleMap.CssValue(st._items[i].Key, st._items[i].Value));
            l.Sort(StringComparer.Ordinal);
            return l;
        }
    }

    // ── formatting helpers (JS-exact) ──

    /// <summary>JS <c>String(n)</c> (<c>`${n}`</c>): 0.1 + 0.2 → "0.30000000000000004", 1e21 → "1e+21".</summary>
    public static string Num(double n) => BdvEngine.Three.JsNum.String(n);
    /// <summary><c>`${n}px`</c>.</summary>
    public static string Px(double n) => BdvEngine.Three.JsNum.String(n) + "px";
    /// <summary><c>`${n}%`</c>.</summary>
    public static string Pct(double n) => BdvEngine.Three.JsNum.String(n) + "%";

    /// <summary>JS truthiness (<c>{x &amp;&amp; …}</c>, <c>x ? a : b</c> on a number | string | null): false for null, false, 0, NaN
    /// and "".</summary>
    public static bool Truthy(object? v) => PropDef.Truthy(v);

    // ── events ──

    /// <summary>TS <c>(e.target as HTMLInputElement)</c>: <c>e.Target&lt;HTMLInputElement&gt;().value</c>.</summary>
    public static T Target<T>(this Event e) where T : class =>
        e.target as T ?? throw new InvalidCastException($"event target is {e.target?.GetType().Name ?? "null"}, not {typeof(T).Name}");

    /// <summary>TS <c>(e.currentTarget as HTMLElement)</c>.</summary>
    public static T CurrentTarget<T>(this Event e) where T : class =>
        e.currentTarget as T ?? throw new InvalidCastException($"event currentTarget is {e.currentTarget?.GetType().Name ?? "null"}, not {typeof(T).Name}");
}
