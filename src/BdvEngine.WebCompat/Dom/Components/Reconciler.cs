using System.Buffers;
using System.Collections;
using Event = BdvEngine.Three.Event;

namespace BdvEngine.Dom.Components;

/// <summary>
/// The diff — a line-by-line port of Preact 10.29's <c>diff/index.js</c>, <c>diff/children.js</c> and <c>diff/props.js</c>
/// (matching with skew, moves, unmount order, commit queue, refs, error routing), over <see cref="Fiber"/>s that are
/// updated in place instead of new vnode objects per render. Where Preact reads an *old* vnode (getDomSibling of an old
/// node, the old child's _dom after a move), the parent being diffed keeps a snapshot of its old children
/// (<see cref="Fiber.Frame"/>: <see cref="DiffFrame.OldKids"/> / <see cref="DiffFrame.OldDoms"/>), so DOM placement is the same as Preact's.
/// </summary>
internal static class Reconciler
{
    internal const string XHTML = Element.HTML_NS, SVG = Element.SVG_NS, MATH = "http://www.w3.org/1998/Math/MathML";
    internal static readonly object TextType = new(), FragmentType = new();

    // ───────────────────────────────────────────── roots

    internal static void RenderRoot(Fiber root, Node container, ChildList kids, ContextFrame? ctx)
    {
        var cq = Scheduler.RentCommitQueue();
        var rq = Scheduler.RentRefQueue();
        Scheduler.Rendering++;
        try
        {
            string? ns = container is Element ce ? ce.namespaceURI : null;
            Node? oldDom = root.KidN > 0 ? root.Dom : null;
            DiffChildren(container, kids, root, ctx, ns, cq, oldDom, rq);
            CommitRoot(cq, rq);
        }
        finally
        {
            Scheduler.Rendering--;
            kids.Release();
            Scheduler.ReturnQueues(cq, rq);
        }
    }

    /// <summary>Preact's renderComponent: re-render one dirty component in place.</summary>
    internal static void RenderComponent(Component c)
    {
        if (c._parentDom == null || !c._dirty || c._fiber == null)
            return;
        var f = c._fiber;
        var oldDom = f.Dom;
        var cq = Scheduler.RentCommitQueue();
        var rq = Scheduler.RentRefQueue();
        Scheduler.Rendering++;
        try
        {
            string? ns = (c._parentDom as Element)?.namespaceURI;
            Diff(c._parentDom, f.V, f, false, c._globalContext, ns, cq, oldDom ?? DomSiblingOld(f), rq, rerender: true);
            CommitRoot(cq, rq);
            if (!ReferenceEquals(f.Dom, oldDom))
                UpdateParentDomPointers(f);
        }
        finally
        {
            Scheduler.Rendering--;
            Scheduler.ReturnQueues(cq, rq);
        }
    }

    private static void UpdateParentDomPointers(Fiber f)
    {
        for (var p = f.Parent; p != null && p.IsComponentLike; p = p.Parent)
        {
            p.Dom = FirstChildDom(p);
            if (p.Comp != null)
                p.Comp._base = p.Dom;
            if (p.Kind == FKind.Root)
                break;
        }
    }

    // ───────────────────────────────────────────── children

    /// <summary>What a raw child is: false for holes (null, booleans, functions). Exact-type checks come first: an
    /// <c>is IEnumerable</c> test on a boxed number scans the dozens of interfaces Int32 / Double implement.</summary>
    private static bool Classify(object? raw, out FKind kind, out object? type, out object? key)
    {
        key = null;
        if (raw is VNode v)
        {
            key = v._key;
            switch (v.Kind)
            {
                case VKind.Element:
                    kind = FKind.Element;
                    type = v.Tag;
                    return true;
                case VKind.Fragment:
                    kind = FKind.Fragment;
                    type = FragmentType;
                    return true;
                default:
                    kind = FKind.Component;
                    type = v.Type;
                    return true;
            }
        }
        kind = FKind.Text;
        type = TextType;
        if (raw is string || raw is int || raw is double || raw is long || raw is float)
            return true;
        if (raw is null || raw is bool || raw is Delegate)
        {
            type = null;
            return false;
        }
        if (raw is IEnumerable and not string)
        {
            kind = FKind.Fragment;
            type = FragmentType;
        }
        return true;
    }

    internal static string TextOf(object raw) => raw switch
    {
        string s => s,
        int i => i.ToString(System.Globalization.CultureInfo.InvariantCulture),
        double d => BdvEngine.Three.JsNum.String(d),
        float f => BdvEngine.Three.JsNum.String(f),
        long l => l.ToString(System.Globalization.CultureInfo.InvariantCulture),
        IFormattable fm => fm.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
        _ => raw.ToString() ?? "",
    };

    // a text child's entry while the diff that creates its DOM node has not reached it yet
    private static readonly object PendingText = new();
    private const byte F_NEW = 1, F_INSERT = 2;

    private static object? KeyOf(object o) => o is Fiber f ? f.Key : null;
    private static object? TypeOf(object o) => o is Fiber f ? f.Type : TextType;

    private static int FindMatchingIndex(object? type, object? key, object?[] old, int oldN, bool[] matched, int skewed, int remaining)
    {
        bool inRange = skewed >= 0 && skewed < oldN;
        var o = inRange ? old[skewed] : null;
        bool available = o != null && !matched[skewed];
        bool shouldSearch = remaining > (available ? 1 : 0);
        if ((inRange && o == null && key == null) || (available && Same.Key(key, KeyOf(o!)) && Same.Type(type, TypeOf(o!))))
            return skewed;
        if (shouldSearch)
        {
            int x = skewed - 1, y = skewed + 1;
            while (x >= 0 || y < oldN)
            {
                int ci = x >= 0 ? x-- : y++;
                o = ci >= 0 && ci < oldN ? old[ci] : null;
                if (o != null && !matched[ci] && Same.Key(key, KeyOf(o)) && Same.Type(type, TypeOf(o)))
                    return ci;
            }
        }
        return -1;
    }

    /// <summary>Preact's diffChildren (+ constructNewChildrenArray): match, unmount the unmatched, diff, place. Text children
    /// are DOM Text nodes held in the parent's Kids (no fiber); the per-child flags live in pooled scratch arrays.</summary>
    internal static Node? DiffChildren(Node parentDom, ChildList src, Fiber parent, ContextFrame? ctx, string? ns,
                                       List<Component> cq, Node? oldDom, RefQueue rq)
    {
        int n = src.Count;
        var oldKids = parent.Kids;
        int oldN = parent.KidN;
        var frame = DiffFrame.Rent(n, oldN);
        var tmp = frame.Tmp;
        var match = frame.Match;
        var flags = frame.Flags;
        var matched = frame.Matched;
        var oldDoms = frame.OldDoms;
        for (int k = 0; k < oldN; k++)
        {
            var o = oldKids[k];
            matched[k] = false;
            if (o is Fiber of)
            {
                of.OldIdx = k;
                oldDoms[k] = of.Dom;
            }
            else
                oldDoms[k] = o as Node;
        }
        var savedFrame = parent.Frame;
        frame.OldKids = oldKids;
        frame.OldN = oldN;
        parent.Frame = frame;
        try
        {
            // ── constructNewChildrenArray ──
            int remaining = oldN, skew = 0;
            for (int i = 0; i < n; i++)
            {
                if (!Classify(src[i], out var kind, out var type, out var key))
                {
                    tmp[i] = null;
                    match[i] = -1;
                    flags[i] = 0;
                    continue;
                }
                int skewed = i + skew;
                int mi = FindMatchingIndex(type, key, oldKids, oldN, matched, skewed, remaining);
                object? old = null;
                if (mi != -1)
                {
                    old = oldKids[mi];
                    remaining--;
                    if (old != null)
                        matched[mi] = true;
                }
                bool isMounting = old == null || (old is Fiber ef && (ef.Flags & Fiber.ERRORED) != 0);
                byte fl = old == null ? F_NEW : (byte)0;
                if (kind == FKind.Text)
                    tmp[i] = old ?? PendingText;   // its Text node is created when the diff reaches it
                else
                {
                    var f = (Fiber?)old ?? new Fiber { Kind = kind, Type = type };
                    f.Key = key;
                    f.Parent = parent;
                    f.Depth = parent.Depth + 1;
                    tmp[i] = f;
                }
                match[i] = old == null ? -1 : mi;
                if (isMounting)
                {
                    if (mi == -1)
                    {
                        if (n > oldN)
                            skew--;
                        else if (n < oldN)
                            skew++;
                    }
                    if (kind is FKind.Element or FKind.Text)
                        fl |= F_INSERT;
                }
                else if (mi != skewed)
                {
                    if (mi == skewed - 1)
                        skew--;
                    else if (mi == skewed + 1)
                        skew++;
                    else
                    {
                        if (mi > skewed)
                            skew--;
                        else
                            skew++;
                        fl |= F_INSERT;
                    }
                }
                flags[i] = fl;
            }

            // remove the old children nobody matched (forwards, so oldDom can skip past them)
            if (remaining > 0)
            {
                for (int k = 0; k < oldN; k++)
                {
                    var o = oldKids[k];
                    if (o == null || matched[k])
                        continue;
                    // oldDom may be ANY of the nodes this old child put into the parent (a component / fragment / list puts
                    // several): checking only its first left oldDom on a node the unmount then detached, and the next text
                    // insert threw NotFoundError (Basilisk: Discover → Compute, 2026-12-04)
                    if (oldDom != null && OwnsDom(o, oldDom))
                        oldDom = DomSiblingOldAt(parent, k);
                    UnmountEntry(o, false);
                    oldDoms[k] = null;
                }
            }

            // the new children array (the old one when nothing moved — the common re-render)
            object?[] final;
            bool same = n == oldN;
            for (int i = 0; same && i < n; i++)
            if (!ReferenceEquals(tmp[i], oldKids[i]))
                same = false;
            if (same)
                final = oldKids;
            else
            {
                final = n == 0 ? Fiber.Empty : new object?[n];
                if (n > 0)
                    Array.Copy(tmp, final, n);
            }

            // ── diff each child and place its DOM ──
            Node? firstChildDom = null;
            for (int i = 0; i < n; i++)
            {
                var e = final[i];
                if (e == null)
                    continue;
                int mi = match[i];
                byte fl = flags[i];
                var raw = src[i];
                if (e is Fiber f)
                {
                    f.Index = i;
                    var oldRef = f.Ref;
                    var result = Diff(parentDom, raw, f, (fl & F_NEW) != 0, ctx, ns, cq, oldDom, rq);
                    var newDom = f.Dom;

                    var newRef = raw is VNode rv ? rv._ref : null;
                    if (newRef != null && !ReferenceEquals(oldRef, newRef))
                    {
                        if (oldRef != null)
                            ApplyRef(oldRef, null, f);
                        rq.Add(newRef, f.Comp is { IsClass: true } cc ? cc : newDom, f);
                        f.Ref = newRef;
                        f.MarkUnmountWork();
                    }

                    if (firstChildDom == null && newDom != null)
                        firstChildDom = newDom;

                    if ((fl & F_INSERT) != 0)
                    {
                        // diffing f itself may have unmounted the node oldDom pointed at (a matched fragment drops old kids
                        // that were the reference): re-resolve before placing, or a text kid of f throws NotFoundError
                        // (Basilisk: Discover ⇄ Compute, 2026-12-04)
                        if (oldDom != null && !ReferenceEquals(oldDom.parentNode, parentDom))
                            oldDom = ResolveStale(final, i + 1, n, parent, parentDom);
                        oldDom = Insert(f, oldDom, parentDom);
                        if (mi != -1)
                            oldDoms[mi] = null;   // a moved node is no longer a positional reference (#5065)
                    }
                    else if (f.IsComponentLike)
                        oldDom = result;
                    else if (newDom != null)
                        oldDom = newDom.nextSibling;
                }
                else
                {
                    // a text child: create, or update in place (an unchanged string / number costs a comparison)
                    Text t;
                    if (e is Text et)
                    {
                        t = et;
                        UpdateText(t, raw!);
                    }
                    else
                    {
                        t = parentDom.OwnerDocOrSelf().createTextNode(TextOf(raw!));
                        final[i] = t;
                    }
                    firstChildDom ??= t;
                    if ((fl & F_INSERT) != 0)
                    {
                        // a text child can't re-resolve a stale reference through the tree as an element does (DomSiblingNew):
                        // if oldDom is no longer in this parent, insert before the next later sibling that is (or append)
                        if (oldDom != null && !ReferenceEquals(oldDom.parentNode, parentDom))
                            oldDom = ResolveStale(final, i + 1, n, parent, parentDom);
                        oldDom = InsertNode(t, oldDom, parentDom);
                        if (mi != -1)
                            oldDoms[mi] = null;
                    }
                    else
                        oldDom = t.nextSibling;
                }
            }

            parent.Kids = final;
            parent.KidN = n;
            if (parent.IsComponentLike)
                parent.Dom = firstChildDom;
            return oldDom;
        }
        finally
        {
            parent.Frame = savedFrame;
            DiffFrame.Return(frame, n);
        }
    }

    /// <summary>Set a text node to a child's value unless it already shows it (numbers compare without formatting a string).</summary>
    private static void UpdateText(Text t, object raw)
    {
        string cur = t.data;
        switch (raw)
        {
            case string s:
                if (!ReferenceEquals(s, cur) && !string.Equals(s, cur, StringComparison.Ordinal))
                    t.data = s;
                return;
            case int i:
                {
                    Span<char> b = stackalloc char[11];
                    i.TryFormat(b, out int w, default, System.Globalization.CultureInfo.InvariantCulture);
                    if (!cur.AsSpan().SequenceEqual(b[..w]))
                        t.data = new string(b[..w]);
                    return;
                }
            case long l:
                {
                    Span<char> b = stackalloc char[20];
                    l.TryFormat(b, out int w, default, System.Globalization.CultureInfo.InvariantCulture);
                    if (!cur.AsSpan().SequenceEqual(b[..w]))
                        t.data = new string(b[..w]);
                    return;
                }
            default:
                var str = TextOf(raw);
                if (!string.Equals(str, cur, StringComparison.Ordinal))
                    t.data = str;
                return;
        }
    }

    /// <summary>Whether <paramref name="d"/> is one of the top-level DOM nodes an (old) child put into its parent DOM: its own
    /// node, or — for a component / fragment — any of its children's, recursively.</summary>
    private static bool OwnsDom(object entry, Node d)
    {
        if (entry is Node n)
            return ReferenceEquals(n, d);
        if (entry is not Fiber f)
            return false;
        if (!f.IsComponentLike)
            return ReferenceEquals(f.Dom, d);
        for (int i = 0; i < f.KidN; i++)
        if (f.Kids[i] is { } k && OwnsDom(k, d))
            return true;
        return false;
    }

    /// <summary>A replacement for an insertion point that is no longer in <paramref name="parentDom"/>: the first later sibling
    /// (<paramref name="kids"/>[from..n)) whose DOM is already there; else, for a fragment / component, the node after it in its
    /// own parent (if still there); else null (append).</summary>
    private static Node? ResolveStale(object?[] kids, int from, int n, Fiber parent, Node parentDom)
    {
        for (int j = from; j < n; j++)
        {
            var d = Fiber.DomOf(kids[j]);
            if (d != null && ReferenceEquals(d.parentNode, parentDom))
                return d;
        }
        if (parent.IsComponentLike && parent.Kind != FKind.Root && DomSiblingOld(parent) is { } up && ReferenceEquals(up.parentNode, parentDom))
            return up;
        return null;
    }

    /// <summary>Preact's insert(): put a child's DOM (all of it, for components) before <paramref name="oldDom"/>.</summary>
    private static Node? Insert(Fiber f, Node? oldDom, Node parentDom)
    {
        if (f.IsComponentLike)
        {
            for (int i = 0; i < f.KidN; i++)
            {
                var k = f.Kids[i];
                if (k is Fiber kf)
                {
                    kf.Parent = f;
                    oldDom = Insert(kf, oldDom, parentDom);
                }
                else if (k is Node tn)
                    oldDom = InsertNode(tn, oldDom, parentDom);
            }
            return oldDom;
        }
        if (!ReferenceEquals(f.Dom, oldDom))
        {
            if (oldDom != null && f.Kind == FKind.Element && oldDom.parentNode == null)
                oldDom = DomSiblingNew(f);
            parentDom.insertBefore(f.Dom!, oldDom);
            oldDom = f.Dom;
        }
        do
        {
            oldDom = oldDom?.nextSibling;
        } while (oldDom != null && oldDom.nodeType == Node.COMMENT_NODE);
        return oldDom;
    }

    /// <summary>insert() for a text child (Preact: a text vnode never re-resolves a detached oldDom).</summary>
    private static Node? InsertNode(Node node, Node? oldDom, Node parentDom)
    {
        if (!ReferenceEquals(node, oldDom))
        {
            parentDom.insertBefore(node, oldDom);
            oldDom = node;
        }
        do
        {
            oldDom = oldDom?.nextSibling;
        } while (oldDom != null && oldDom.nodeType == Node.COMMENT_NODE);
        return oldDom;
    }

    // ── getDomSibling ──

    /// <summary>Preact's getDomSibling(oldVNode): the first DOM node after <paramref name="f"/> in the tree as it was
    /// before the diff in progress.</summary>
    internal static Node? DomSiblingOld(Fiber f)
    {
        var p = f.Parent;
        if (p == null)
            return null;
        return DomSiblingOldAt(p, p.Frame != null ? f.OldIdx : f.Index);
    }

    /// <summary>getDomSibling(parent, k + 1) over the parent's old children (or current ones when it is not being diffed).</summary>
    private static Node? DomSiblingOldAt(Fiber p, int k)
    {
        if (p.Frame is { } fr)
        {
            for (int j = k + 1; j < fr.OldN; j++)
            {
                var d = fr.OldDoms[j];
                if (d != null)
                    return d;
            }
        }
        else
        {
            for (int j = k + 1; j < p.KidN; j++)
            {
                var d = Fiber.DomOf(p.Kids[j]);
                if (d != null)
                    return d;
            }
        }
        return p.IsComponentLike && p.Kind != FKind.Root ? DomSiblingOld(p) : null;
    }

    /// <summary>Preact's getDomSibling(newVNode) during a diff: later siblings are not diffed yet (no DOM), so it climbs.</summary>
    private static Node? DomSiblingNew(Fiber f)
    {
        var p = f.Parent;
        if (p == null)
            return null;
        if (p.Frame == null)
            for (int k = f.Index + 1; k < p.KidN; k++)
            {
                var d = Fiber.DomOf(p.Kids[k]);
                if (d != null)
                    return d;
            }
        return p.IsComponentLike && p.Kind != FKind.Root ? DomSiblingNew(p) : null;
    }

    /// <summary>getDomSibling(vnode, 0): the first DOM node among a fiber's current children.</summary>
    private static Node? FirstChildDom(Fiber f)
    {
        for (int k = 0; k < f.KidN; k++)
        {
            var d = Fiber.DomOf(f.Kids[k]);
            if (d != null)
                return d;
        }
        return null;
    }

    // ───────────────────────────────────────────── diff

    /// <summary>Preact's diff(): morph <paramref name="f"/> into the new child. Returns the next insertion point (oldDom).</summary>
    internal static Node? Diff(Node parentDom, object? raw, Fiber f, bool isNew, ContextFrame? ctx, string? ns,
                               List<Component> cq, Node? oldDom, RefQueue rq, bool rerender = false)
    {
        switch (f.Kind)
        {
            case FKind.Element:
                DiffElement(f, (VNode)raw!, isNew, ctx, ns, cq, rq);
                return f.Dom;
            case FKind.Fragment:
                {
                    var v = raw as VNode;
                    if (!isNew && !rerender && v != null && ReferenceEquals(v, f.V))
                        return DomSiblingOld(f);   // same vnode: skip
                    var kids = v != null ? ChildList.FromArgs(v.Kids) : ChildList.FromEnumerable((IEnumerable)raw!);
                    try
                    {
                        oldDom = DiffChildren(parentDom, kids, f, ctx, ns, cq, oldDom, rq);
                    }
                    finally { kids.Release(); }
                    f.V = v;
                    return oldDom;
                }
            default:
                return DiffComponent(parentDom, (VNode)raw!, f, isNew, ctx, ns, cq, oldDom, rq, rerender);
        }
    }

    private static Node? DiffComponent(Node parentDom, VNode nv, Fiber f, bool isNew, ContextFrame? ctx, string? ns,
                                       List<Component> cq, Node? oldDom, RefQueue rq, bool rerender)
    {
        int cqLen = cq.Count;
        HookRuntime.BeginDiff();
        Component? c = f.Comp;
        try
        {
            var impl = nv.Impl!;
            object? newProps = nv.CProps;
            bool created = false;
            bool clearProcessingException = false;
            if (c == null)
            {
                c = impl.Create(nv.Type!, nv.CProps);
                c._type = nv.Type!;
                c._impl = impl;
                c._fiber = f;
                f.MarkUnmountWork();
                c._props = newProps;   // Preact: new Klass(props) sets this.props (componentWillMount sees it)
                f.Comp = c;
                created = true;
            }
            // contextType (class contextType, Consumer): the provider's value or the default
            var ctxType = impl.ContextType(c);
            IProvider? provider = ctxType != null ? ContextFrame.Find(ctx, ctxType) : null;
            object? componentContext = ctxType != null ? (provider != null ? provider.ValueObj : ctxType.DefaultObject) : null;
            if (created)
            {
                if (provider != null)
                    provider.Sub(c);
                c._globalContext = ctx;
                c._dirty = true;
            }
            else
            {
                c._processingException = c._pendingError;
                clearProcessingException = c._pendingError != null;
            }

            if (c.IsClass)
            {
                c.BeginNextState();
                c.ApplyDerivedStateFromProps(newProps);
            }

            object? oldProps = c._props;
            object? oldState = c.StateObj;
            c._vnode = nv;
            c._fiber = f;

            if (created)
            {
                if (c.IsClass && !c.Info!.DerivedStateFromProps && c.Info.WillMount)
                    c.CallWillMount();
                if (c.IsClass && c.Info!.DidMount)
                    c._renderCallbacks.Add((Action)c.CallDidMount);
            }
            else
            {
                if (c.IsClass && !c.Info!.DerivedStateFromProps && !ReferenceEquals(newProps, oldProps) && c.Info.WillReceiveProps)
                    c.CallWillReceiveProps(newProps);
                bool sameV = !rerender && ReferenceEquals(nv, f.V);
                if (sameV || (!c._force && c.HasScu && !c.CallShouldUpdate(newProps)))
                {
                    if (!sameV)
                    {
                        // a bail-out by shouldComponentUpdate still takes the new props and state
                        c._props = newProps;
                        c.CommitNextState();
                        c._dirty = false;
                    }
                    c._renderCallbacks.AddRange(c._stateCallbacks);
                    c._stateCallbacks.Clear();
                    if (c._renderCallbacks.Count > 0)
                        cq.Add(c);
                    oldDom = DomSiblingOld(f);
                    HookRuntime.Diffed(c);
                    f.V = nv;
                    return oldDom;
                }
                if (c.HasWillUpdate)
                    c.CallWillUpdate(newProps);
                if (c.IsClass && c.Info!.DidUpdate)
                {
                    var cc = c;
                    var op = oldProps;
                    var os = oldState;
                    var snap = new SnapshotBox();
                    c._renderCallbacks.Add(() => cc.CallDidUpdate(op, os, snap.Value));
                    c._snapshot = snap;
                }
            }

            c._context = componentContext;
            c._props = newProps;
            c._parentDom = parentDom;
            c._force = false;

            object? result;
            if (c.IsClass)
            {
                c.CommitNextState();
                c._dirty = false;
                HookRuntime.BeginRender(c);
                result = impl.Render(c);
                c._renderCallbacks.AddRange(c._stateCallbacks);
                c._stateCallbacks.Clear();
            }
            else
            {
                int count = 0;
                do
                {
                    c._dirty = false;
                    HookRuntime.BeginRender(c);
                    result = impl.Render(c);
                    c.CommitNextState();
                } while (c._dirty && ++count < 25);
                HookRuntime.EndRender(c);
            }
            c.CommitNextState();

            if (c is IChildContext pc)
                ctx = pc.ChildFrame(ctx);

            if (c.IsClass && !created && c.Info!.Snapshot && c._snapshot != null)
                c._snapshot.Value = c.CallGetSnapshot(oldProps, oldState);
            c._snapshot = null;

            var kids = result is VNode rv && rv.Kind == VKind.Fragment && rv._key == null ? ChildList.FromArgs(rv.Kids)
                     : result is object?[] ka ? ChildList.FromArgs(ka)   // a provider's children
                     : ChildList.FromResult(result);
            try
            {
                oldDom = DiffChildren(parentDom, kids, f, ctx, ns, cq, oldDom, rq);
            }
            finally { kids.Release(); }

            c._base = f.Dom;
            f.Flags &= ~Fiber.ERRORED;
            if (c._renderCallbacks.Count > 0)
                cq.Add(c);
            if (clearProcessingException)
                c._pendingError = c._processingException = null;
        }
        catch (Exception e)
        {
            // drop the callbacks of the failed subtree; the component keeps its last DOM and children
            if (cq.Count > cqLen)
                cq.RemoveRange(cqLen, cq.Count - cqLen);
            f.Flags |= Fiber.ERRORED;
            MarkAsForce(f);
            Scheduler.CatchError(e, f);
        }
        HookRuntime.Diffed(c);
        f.V = nv;
        return oldDom;
    }

    private static void MarkAsForce(Fiber f)
    {
        if (f.Comp != null)
            f.Comp._force = true;
        for (int i = 0; i < f.KidN; i++)
        if (f.Kids[i] is Fiber k)
            MarkAsForce(k);
    }

    // ───────────────────────────────────────────── elements

    private static void DiffElement(Fiber f, VNode nv, bool isNew, ContextFrame? ctx, string? ns, List<Component> cq, RefQueue rq)
    {
        string tag = nv.Tag!;
        if (tag == "svg" || nv.Svg)
            ns = SVG;
        else if (tag == "math")
            ns = MATH;
        else if (ns == null)
            ns = XHTML;

        Element dom;
        if (isNew)
        {
            var doc = DOM.document;
            dom = ns == XHTML ? doc.createElement(tag) : doc.createElementNS(ns, tag);
            f.Dom = dom;
            if (Html.DevTools.Track)
                Html.DevTools.Fibers.AddOrUpdate(dom, f);
        }
        else
            dom = (Element)f.Dom!;
        bool svg = ns == SVG;

        var oldP = isNew ? null : f.V?.Props;
        var newP = nv.Props;
        if (!ReferenceEquals(oldP, newP))
            DiffProps(dom, f, oldP, newP, svg);

        string? newHtml = newP?._html, oldHtml = oldP?._html;
        if (newHtml != null)
        {
            if (oldHtml == null || (newHtml != oldHtml && newHtml != dom.innerHTML))
            {
                for (int i = 0; i < f.KidN; i++)
                {
                    var k = f.Kids[i];
                    if (k != null)
                        UnmountEntry(k, true);
                }
                f.Kids = Fiber.Empty;
                f.KidN = 0;
                dom.innerHTML = newHtml;
            }
        }
        else
        {
            if (oldHtml != null)
                dom.innerHTML = "";
            var kids = ChildList.FromArgs(nv.Kids);
            try
            {
                Node parent = tag == "template" && dom is HTMLTemplateElement te ? te.content : dom;
                DiffChildren(parent, kids, f, ctx, tag == "foreignObject" ? XHTML : ns, cq, f.KidN > 0 ? FirstChildDom(f) : null, rq);
            }
            finally { kids.Release(); }
        }

        // controlled value / checked: compared with the live DOM property after the children (select options exist)
        if (newP != null || oldP != null)
        {
            var val = newP?.Get(PropDefs.Value);
            if (tag == "progress" && val == null)
            {
                if (dom.hasAttribute("value"))
                    dom.removeAttribute("value");
            }
            else if (val != null)
            {
                string sv = PropDef.Format(val);
                if (sv != DomValue(dom) || (tag == "progress" && !PropDef.Truthy(val)) || (tag == "option" && !Same.Eq(val, oldP?.Get(PropDefs.Value))))
                    SetDomValue(dom, sv);
            }
            if (newP?.Get(PropDefs.Checked) is bool chk && chk != DomChecked(dom))
                SetDomChecked(dom, chk);
        }
        f.V = nv;
    }

    private static void DiffProps(Element dom, Fiber f, Props? oldP, Props? newP, bool svg)
    {
        if (oldP != null)
        {
            if (oldP._class != null && newP?._class == null)
                dom.removeAttribute("class");
            if (oldP._style != null && newP?._style == null)
                SetStyle(dom, null, oldP._style);
            for (int i = 0; i < oldP._count; i++)
            {
                var d = oldP._items![i].Def;
                if (newP != null && newP.Get(d) != null)
                    continue;
                if (d == PropDefs.Value && newP?.Get(PropDefs.DefaultValue) != null)
                    continue;
                if (d == PropDefs.Checked && newP?.Get(PropDefs.DefaultChecked) != null)
                    continue;
                SetProperty(dom, f, d, null, oldP._items[i].Value, svg);
            }
        }
        if (newP == null)
            return;
        // [dom-fixes] in Preact's order: the props as the JSX wrote them, class and style at their place among the others
        int ca = newP._classAt < 0 ? 0 : newP._classAt, sa = newP._styleAt < 0 ? 0 : newP._styleAt;
        for (int i = 0; i <= newP._count; i++)
        {
            if (newP._styleFirst)
            {
                if (sa == i)
                    DiffStyle(dom, oldP, newP);
                if (ca == i)
                    DiffClass(dom, oldP, newP);
            }
            else
            {
                if (ca == i)
                    DiffClass(dom, oldP, newP);
                if (sa == i)
                    DiffStyle(dom, oldP, newP);
            }
            if (i == newP._count)
                break;
            var d = newP._items![i].Def;
            if (d == PropDefs.Value || d == PropDefs.Checked)
                continue;
            var v = newP._items[i].Value;
            var o = oldP?.Get(d);
            if (!Same.Eq(o, v))
                SetProperty(dom, f, d, v, o, svg);
        }
    }

    private static void DiffClass(Element dom, Props? oldP, Props newP)
    {
        if (newP._class != null && !string.Equals(newP._class, oldP?._class, StringComparison.Ordinal))
            dom.setAttribute("class", newP._class);
    }

    private static void DiffStyle(Element dom, Props? oldP, Props newP)
    {
        if (newP._style != null && !ReferenceEquals(newP._style, oldP?._style))
        {
            var os = oldP?._style;
            if (!(os != null && os._cssText != null && newP._style._cssText != null && os._cssText == newP._style._cssText))
                SetStyle(dom, newP._style, os);
        }
    }

    /// <summary>Preact's setProperty for one prop.</summary>
    private static void SetProperty(Element dom, Fiber f, PropDef d, object? value, object? old, bool svg)
    {
        switch (d.Kind)
        {
            case PropKind.Event:
                (f.Events ??= new EventBinding(dom, f)).Set(d, value as Delegate);
                return;
            case PropKind.Special:
                SetSpecial(dom, d, value);
                return;
        }
        string name = d.Name;
        if (svg)
        {
            if (name is "xlinkHref" or "xlink:href")
                name = "href";
            else if (name == "className")
                name = "class";
        }
        else if (d.IsDomProperty(dom))
        {
            switch (d.Kind)
            {
                case PropKind.Str:
                    dom.setAttribute(name, value == null ? "" : PropDef.Format(value));
                    return;
                case PropKind.Bool:
                    dom.toggleAttribute(name, PropDef.Truthy(value));
                    return;
                case PropKind.Enum:
                    dom.setAttribute(name, PropDef.Truthy(value) ? "true" : "false");
                    return;
            }
        }
        if (value is Delegate)
            return;
        if (value != null && (value is not false || (name.Length > 4 && name[4] == '-')))
            dom.setAttribute(name, PropDef.Format(value));
        else
            dom.removeAttribute(name);
    }

    private static void SetSpecial(Element dom, PropDef d, object? value)
    {
        switch (d.Name)
        {
            case "value":
                SetDomValue(dom, value == null ? "" : PropDef.Format(value));
                return;           // removed: dom.value = ''
            case "checked":
                SetDomChecked(dom, PropDef.Truthy(value));
                return;
            case "defaultValue":
                if (dom is HTMLInputElement di)
                    di.defaultValue = value == null ? "" : PropDef.Format(value);
                else if (dom is HTMLTextAreaElement dt)
                    dt.defaultValue = value == null ? "" : PropDef.Format(value);
                else if (value == null)
                    dom.removeAttribute("value");
                else
                    dom.setAttribute("value", PropDef.Format(value));
                return;
            case "defaultChecked":
                if (dom is HTMLInputElement dc)
                    dc.defaultChecked = PropDef.Truthy(value);
                return;
            case "contenteditable":
                if (value == null)
                    dom.removeAttribute("contenteditable");
                else
                    dom.setAttribute("contenteditable", PropDef.Format(value));
                return;
        }
    }

    private static string DomValue(Element dom) => dom switch
    {
        HTMLInputElement i => i.value,
        HTMLTextAreaElement t => t.value,
        HTMLSelectElement s => s.value,
        HTMLOptionElement o => o.value,
        HTMLButtonElement b => b.value,
        _ => dom.getAttribute("value") ?? "",
    };

    private static void SetDomValue(Element dom, string v)
    {
        switch (dom)
        {
            case HTMLInputElement i:
                i.value = v;
                break;
            case HTMLTextAreaElement t:
                t.value = v;
                break;
            case HTMLSelectElement s:
                s.value = v;
                break;
            case HTMLOptionElement o:
                o.value = v;
                break;
            case HTMLButtonElement b:
                b.value = v;
                break;
            default:
                dom.setAttribute("value", v);
                break;
        }
    }

    private static bool DomChecked(Element dom) => dom is HTMLInputElement i && i.@checked;
    private static void SetDomChecked(Element dom, bool v)
    {
        if (dom is HTMLInputElement i)
            i.@checked = v;
    }

    /// <summary>Preact's style handling: a string → cssText; an object → set the changed properties, clear the removed ones.</summary>
    private static void SetStyle(Element dom, StyleMap? value, StyleMap? old)
    {
        if (dom is not HTMLElement he)
            return;
        var st = he.style;
        if (value != null && value._cssText != null)
        {
            st.cssText = value._cssText;
            return;
        }
        if (old != null && old._cssText != null)
        {
            st.cssText = "";
            old = null;
        }
        if (old != null)
            for (int i = 0; i < old._count; i++)
            {
                var k = old._items![i].Key;
                if (value == null || value.Get(k) == null)
                    st.setProperty(k.Css, "");
            }
        if (value != null)
            for (int i = 0; i < value._count; i++)
            {
                var k = value._items![i].Key;
                var v = value._items[i].Value;
                if (old == null || !Same.Eq(v, old.Get(k)))
                    st.setProperty(k.Css, StyleMap.CssValue(k, v));
            }
    }

    // ───────────────────────────────────────────── commit, refs, unmount

    internal static void CommitRoot(List<Component> cq, RefQueue rq)
    {
        for (int i = 0; i < rq.Count; i++)
            ApplyRef(rq.Refs[i], rq.Values[i], rq.Fibers[i]);

        // hooks: layout effects (all cleanups of a component, then its effects), component by component
        for (int qi = 0; qi < cq.Count; qi++)
        {
            var c = cq[qi];
            try
            {
                var cbs = c._renderCallbacks;
                for (int i = 0; i < cbs.Count; i++)
                if (cbs[i] is EffectHook h)
                    HookRuntime.InvokeCleanup(h);
                int w = 0;
                for (int i = 0; i < cbs.Count; i++)
                {
                    var cb = cbs[i];
                    if (cb is EffectHook h)
                    {
                        if (h.Value != null)
                        {
                            HookRuntime.InvokeEffect(h);
                            continue;
                        }
                    }
                    cbs[w++] = cb;
                }
                cbs.RemoveRange(w, cbs.Count - w);
            }
            catch (Exception e)
            {
                foreach (var c2 in cq)
                    c2._renderCallbacks.Clear();
                cq.Clear();
                Scheduler.CatchError(e, c._fiber);
                break;
            }
        }

        // the rest: componentDidMount / didUpdate, setState and forceUpdate callbacks
        for (int qi = 0; qi < cq.Count; qi++)
        {
            var c = cq[qi];
            if (c._renderCallbacks.Count == 0)
                continue;
            var cbs = c._renderCallbacks.ToArray();
            c._renderCallbacks.Clear();
            try
            {
                foreach (var cb in cbs)
                    ((Action)cb)();
            }
            catch (Exception e) { Scheduler.CatchError(e, c._fiber); }
        }
    }

    internal static void ApplyRef(IRef r, object? value, Fiber? f)
    {
        try
        {
            r.SetCurrent(value);
        }
        catch (Exception e) { Scheduler.CatchError(e, f); }
    }

    /// <summary>Preact's unmount(): hooks cleanups, ref, componentWillUnmount (parents before children), then the DOM.</summary>
    internal static void Unmount(Fiber f, Fiber errorAt, bool skipRemove)
    {
        if (f.Kind == FKind.Element && (f.Flags & Fiber.UNMOUNT_WORK) == 0)
        {
            // nothing below needs a cleanup: the element's node takes its whole subtree with it
            if (!skipRemove)
                f.Dom?.parentNode?.removeChild(f.Dom);
            f.Dom = null;
            f.Parent = null;
            f.Events = null;
            return;
        }
        var c = f.Comp;
        if (c?._hooks != null)
        {
            Exception? err = null;
            foreach (var h in c._hooks.List)
                if (h is EffectHook eh)
                {
                    try
                    {
                        HookRuntime.InvokeCleanup(eh);
                    }
                    catch (Exception e) { err = e; }
                }
            c._hooks = null;
            if (err != null)
                Scheduler.CatchError(err, f);
        }
        if (f.Ref != null)
        {
            var cur = f.Ref.CurrentObject;
            if (cur == null || ReferenceEquals(cur, f.Dom) || ReferenceEquals(cur, c))
                ApplyRef(f.Ref, null, errorAt);
        }
        if (c != null)
        {
            if (c.IsClass && c.Info!.WillUnmount)
            {
                try
                {
                    c.CallWillUnmount();
                }
                catch (Exception e) { Scheduler.CatchError(e, errorAt); }
            }
            try
            {
                c._impl.WillUnmount(c);
            }
            catch (Exception e) { Scheduler.CatchError(e, errorAt); }
            if (c._providers != null)
            {
                foreach (var p in c._providers)
                    p.Unsub(c);
                c._providers = null;
            }
            c._base = null;
            c._parentDom = null;
            c._globalContext = null;
        }
        bool skipKids = skipRemove || f.Kind == FKind.Element;
        for (int i = 0; i < f.KidN; i++)
        {
            var k = f.Kids[i];
            if (k is Fiber kf)
                Unmount(kf, errorAt, skipKids);
            else if (k is Node tn && !skipKids)
                tn.parentNode?.removeChild(tn);
        }
        if (!skipRemove && f.Dom != null)
            f.Dom.parentNode?.removeChild(f.Dom);
        f.Dom = null;
        f.Parent = null;
        f.Events = null;
    }

    /// <summary>Unmount one child entry (a fiber, or a text node: just removed).</summary>
    private static void UnmountEntry(object entry, bool skipRemove)
    {
        if (entry is Fiber f)
            Unmount(f, f, skipRemove);
        else if (!skipRemove && entry is Node tn)
            tn.parentNode?.removeChild(tn);
    }
}

internal sealed class SnapshotBox
{
    public object? Value;
}

/// <summary>Components that change the context for their children (providers).</summary>
internal interface IChildContext
{
    ContextFrame ChildFrame(ContextFrame? parent);
}

/// <summary>Refs to apply after a commit (element / instance values).</summary>
internal sealed class RefQueue
{
    public readonly List<IRef> Refs = new();
    public readonly List<object?> Values = new();
    public readonly List<Fiber?> Fibers = new();
    public int Count => Refs.Count;
    public void Add(IRef r, object? v, Fiber? f)
    {
        Refs.Add(r);
        Values.Add(v);
        Fibers.Add(f);
    }
    public void Clear()
    {
        Refs.Clear();
        Values.Clear();
        Fibers.Clear();
    }
}

/// <summary>One listener per element and event type (+ capture flag) that calls the current handler — swapping the
/// handler on re-render touches no listener (Preact's eventProxy + dom._listeners).</summary>
internal sealed class EventBinding
{
    private readonly Element _el;
    private readonly Fiber _f;
    private struct H
    {
        public string Type; public bool Capture; public PropDef Def; public Delegate Fn; public long Attached;
    }
    private H[] _h = new H[2];
    private int _n;
    private Action<Event>? _bubble, _capture;

    public EventBinding(Element el, Fiber f)
    {
        _el = el;
        _f = f;
    }

    private int Find(string type, bool capture)
    {
        for (int i = 0; i < _n; i++)
        if (_h[i].Capture == capture && string.Equals(_h[i].Type, type, StringComparison.Ordinal))
            return i;
        return -1;
    }

    public void Set(PropDef d, Delegate? fn)
    {
        string type = d.EventType!;
        int i = Find(type, d.Capture);
        if (fn != null)
        {
            if (i >= 0)
            {
                _h[i].Fn = fn;
                _h[i].Def = d;
                return;
            }
            if (_n == _h.Length)
                Array.Resize(ref _h, _n * 2);
            _h[_n++] = new H { Type = type, Capture = d.Capture, Def = d, Fn = fn, Attached = EventClock.Now };
            if (d.Capture)
                _el.addEventListener(type, _capture ??= OnCapture, Boxes.True);
            else
                _el.addEventListener(type, _bubble ??= OnBubble);
        }
        else if (i >= 0)
        {
            if (d.Capture)
                _el.removeEventListener(type, _capture!, Boxes.True);
            else
                _el.removeEventListener(type, _bubble!);
            Array.Copy(_h, i + 1, _h, i, _n - i - 1);
            _h[--_n] = default;
        }
    }

    private void OnBubble(Event e) => Dispatch(e, false);
    private void OnCapture(Event e) => Dispatch(e, true);

    private void Dispatch(Event e, bool capture)
    {
        int i = Find(e.type, capture);
        if (i < 0)
            return;
        // a handler attached while this event was already being dispatched does not see it (Preact #3927)
        if (EventClock.TryGet(e, out long stamp))
        {
            if (stamp < _h[i].Attached)
                return;
        }
        else
            EventClock.Assign(e);
        Scheduler.RunHandler(_h[i].Def, _h[i].Fn, e, _f);
    }
}

/// <summary>Preact's logical event clock (dispatch stamps per event object, attach stamps per handler).</summary>
internal static class EventClock
{
    private static long _clock;
    private static readonly Event?[] _ev = new Event?[16];
    private static readonly long[] _st = new long[16];
    private static int _pos;
    public static long Now => _clock;
    public static bool TryGet(Event e, out long stamp)
    {
        for (int i = 0; i < _ev.Length; i++)
        if (ReferenceEquals(_ev[i], e))
        {
            stamp = _st[i];
            return true;
        }
        stamp = 0;
        return false;
    }
    public static void Assign(Event e)
    {
        _ev[_pos] = e;
        _st[_pos] = _clock++;
        _pos = (_pos + 1) % _ev.Length;
    }
}
