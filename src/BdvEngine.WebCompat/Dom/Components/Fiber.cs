namespace BdvEngine.Dom.Components;

internal enum FKind : byte
{
    Element, Text, Component, Fragment, Root
}

/// <summary>
/// A mounted node of the component tree (the state Preact keeps on its vnodes: DOM node, children, component instance).
/// One Fiber lives as long as its DOM / component instance; each render diffs the new VNodes against it in place, so an
/// unchanged re-render allocates no tree of its own. Text children get no Fiber: the parent's <see cref="Kids"/> holds
/// their DOM <see cref="BdvEngine.Dom.Text"/> node directly (a list of 2,000 rows of text is 2,000 fibers, not 10,000).
/// </summary>
internal sealed class Fiber
{
    internal FKind Kind;
    /// <summary>Identity for matching: the tag (elements), the component type, <see cref="Reconciler.FragmentType"/>.</summary>
    internal object? Type;
    internal object? Key;
    /// <summary>The VNode of the last render (elements, components, Frag nodes).</summary>
    internal VNode? V;
    internal Fiber? Parent;
    /// <summary>Children in render order: a <see cref="Fiber"/>, the DOM <see cref="BdvEngine.Dom.Text"/> node of a text child,
    /// or null (a hole: null / bool child).</summary>
    internal object?[] Kids = Empty;
    internal int KidN;
    internal int Index, OldIdx, Depth;
    /// <summary>Element: its node. Component / fragment / root: the first DOM node of its subtree (Preact's _dom).</summary>
    internal Node? Dom;
    internal Component? Comp;
    internal int Flags;
    internal EventBinding? Events;
    internal IRef? Ref;
    /// <summary>While this fiber's children are being diffed: its old children and their DOM as they were (Preact's old vnodes).</summary>
    internal DiffFrame? Frame;

    internal const int ERRORED = 8;
    /// <summary>This fiber or one below it has unmount work (a component, a ref): set on mount, propagated to the ancestors.
    /// An element subtree without it is dropped in one step on unmount (its DOM goes with its root node).</summary>
    internal const int UNMOUNT_WORK = 16;

    internal void MarkUnmountWork()
    {
        for (var p = this; p != null && (p.Flags & UNMOUNT_WORK) == 0; p = p.Parent)
            p.Flags |= UNMOUNT_WORK;
    }
    internal static readonly object?[] Empty = Array.Empty<object?>();

    /// <summary>Preact's <c>typeof vnode.type == 'function'</c>: components, fragments and the root own no DOM node.</summary>
    internal bool IsComponentLike => Kind is FKind.Component or FKind.Fragment or FKind.Root;

    /// <summary>The DOM node a child entry starts with (a fiber's first node, a text node itself).</summary>
    internal static Node? DomOf(object? kid) => kid is Fiber f ? f.Dom : kid as Node;

    public override string ToString() => Kind switch
    {
        FKind.Element => "<" + Type + ">",
        FKind.Component => Comp?.DisplayName ?? "component",
        _ => Kind.ToString(),
    };
}

/// <summary>The state of one DiffChildren call: the old children and their DOM as they were (read by getDomSibling while the
/// parent is being diffed) and the scratch arrays of the matching pass. Pooled per nesting level, so a diff allocates nothing.</summary>
internal sealed class DiffFrame
{
    public object?[] OldKids = Fiber.Empty;
    public int OldN;
    public Node?[] OldDoms = new Node?[16];
    public object?[] Tmp = new object?[16];
    public int[] Match = new int[16];
    public byte[] Flags = new byte[16];
    public bool[] Matched = new bool[16];

    [ThreadStatic] private static Stack<DiffFrame>? _free;

    public static DiffFrame Rent(int n, int oldN)
    {
        var f = (_free ??= new()).Count > 0 ? _free.Pop() : new DiffFrame();
        if (f.Tmp.Length < n)
        {
            int c = Math.Max(n, f.Tmp.Length * 2);
            f.Tmp = new object?[c];
            f.Match = new int[c];
            f.Flags = new byte[c];
        }
        if (f.OldDoms.Length < oldN)
        {
            int c = Math.Max(oldN, f.OldDoms.Length * 2);
            f.OldDoms = new Node?[c];
            f.Matched = new bool[c];
        }
        return f;
    }

    public static void Return(DiffFrame f, int n)
    {
        Array.Clear(f.Tmp, 0, n);
        Array.Clear(f.OldDoms, 0, f.OldN);
        f.OldKids = Fiber.Empty;
        f.OldN = 0;
        if (f.Tmp.Length <= 4096 && (_free ??= new()).Count < 64)
            _free.Push(f);   // a huge list's arrays are not kept
    }
}
