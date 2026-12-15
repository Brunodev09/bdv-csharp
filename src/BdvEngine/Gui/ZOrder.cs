namespace BdvEngine.Gui;

/// <summary>
/// CSS <c>z-index</c> stacking for styled boxes. A box with a z-index is a <b>stacking context</b>: it
/// paints (and hit-tests) as one unit at its z position among the other z-indexed boxes of the nearest
/// enclosing stacking context — a z-indexed ancestor box or the <see cref="UiLayer"/> it lives in —
/// regardless of how deep it sits under boxes without a z-index. Paint order inside a context: negative
/// z (most negative first), then the normal tree, then z ≥ 0 by z then tree order. Hit-testing walks
/// the exact reverse. Clipping (<c>overflow</c>) and scale transforms of the ancestors between the
/// context and a hoisted box still apply to it.
/// <para>Trees without any z-index take the original code path (no cost, identical output).</para>
/// </summary>
internal static class ZOrder
{
    internal struct Item
    {
        public Box Box;
        public int Z, Order;
    }

    /// <summary>Bumped per root render / hit test; boxes hoisted by a context are marked with it so the
    /// normal tree walk skips them.</summary>
    internal static int RenderPass = 1, HitPass = 1;
    /// <summary>&gt; 0 while a stacking context's normal walk is running (nested non-context boxes then
    /// leave their z-indexed descendants to it).</summary>
    internal static int ScopeDepth;

    private static readonly Stack<List<Item>> _pool = new();
    private static List<Item> Rent() => _pool.Count > 0 ? _pool.Pop() : new List<Item>(8);
    private static void Return(List<Item> l)
    {
        l.Clear();
        _pool.Push(l);
    }

    /// <summary>Does the subtree under <paramref name="e"/> (through boxes without a z-index) contain a
    /// z-indexed box?</summary>
    internal static bool HasZ(Element e)
    {
        for (int i = 0; i < e.Children.Count; i++)
        {
            var ch = e.Children[i];
            if (!Box.IsDisplayed(ch))
                continue;
            if (ch is Box b)
            {
                if (b.Computed.ZIndex.HasValue || (b.ZDesc && !b.CreatesStack))
                    return true;
            }
            else if (ch.Children.Count > 0 && HasZ(ch))
                return true;
        }
        return false;
    }

    private static void Collect(Element e, List<Item> into, ref int order, int mark, bool hit)
    {
        for (int i = 0; i < e.Children.Count; i++)
        {
            var ch = e.Children[i];
            if (!Box.IsDisplayed(ch))
                continue;
            if (hit && !ch.Interactable)
                continue;
            if (ch is Box b)
            {
                if (b.Computed.ZIndex is int z)
                {
                    into.Add(new Item { Box = b, Z = z, Order = order++ });
                    if (hit)
                        b.ZHitMark = mark;
                    else
                        b.ZMark = mark;
                    continue;
                }
                if (!b.ZDesc || b.CreatesStack)
                    continue;   // an isolated box stacks its own descendants
            }
            if (ch.Children.Count > 0)
                Collect(ch, into, ref order, mark, hit);
        }
    }

    private static void Sort(List<Item> l)
    {
        // stable insertion sort by z (lists are short)
        for (int i = 1; i < l.Count; i++)
        {
            var it = l[i];
            int j = i - 1;
            while (j >= 0 && l[j].Z > it.Z)
            {
                l[j + 1] = l[j];
                j--;
            }
            l[j + 1] = it;
        }
    }

    // ── painting ──────────────────────────────────────────────────────────────

    /// <summary>Render <paramref name="root"/>'s children as a stacking context. <paramref name="walk"/>
    /// draws the normal tree (it skips the collected boxes through <see cref="Element"/>'s child loop).</summary>
    internal static void RenderScope(Element root, Context ctx, Action<Context> walk)
    {
        var list = Rent();
        int order = 0;
        Collect(root, list, ref order, RenderPass, hit: false);
        Sort(list);
        for (int i = 0; i < list.Count; i++)
        if (list[i].Z < 0)
            RenderHoisted(list[i].Box, root, ctx);
        ScopeDepth++;
        try
        {
            walk(ctx);
        }
        finally { ScopeDepth--; }
        for (int i = 0; i < list.Count; i++)
        if (list[i].Z >= 0)
            RenderHoisted(list[i].Box, root, ctx);
        Return(list);
    }

    private static readonly Element?[] _chain = new Element?[64];

    /// <summary>Render a hoisted box with the transforms and clips of its ancestors below the context.</summary>
    private static void RenderHoisted(Box b, Element root, Context ctx)
    {
        int n = 0;
        for (var a = b.Parent; a != null && a != root && n < _chain.Length; a = a.Parent)
            _chain[n++] = a;
        Span<int> tokens = stackalloc int[64];
        for (int i = n - 1; i >= 0; i--)
            tokens[i] = _chain[i] is Box a ? a.PushDescendantState() : 0;
        if (!b.IsNativeUi)
            UiDraw.BeforeLegacy();
        b.Render(ctx);
        for (int i = 0; i < n; i++)
            if (_chain[i] is Box a)
                a.PopDescendantState(tokens[i]);
        Array.Clear(_chain, 0, n);
    }

    // ── hit testing (the reverse of painting) ─────────────────────────────────

    /// <summary>Topmost pickable element at (x, y) under <paramref name="el"/>, honouring stacking
    /// contexts. <paramref name="inScope"/>: an enclosing context already collected the z-indexed
    /// descendants.</summary>
    internal static Element? Hit(Element el, float x, float y, bool inScope)
    {
        if (!Box.IsDisplayed(el) || !el.Interactable)
            return null;
        if (el is Box tb)
            tb.UntransformPoint(ref x, ref y);   // [malleus-hud] through its CSS transform
        if (el.ClipsHitTest && !el.ContainsScreenPoint(x, y))
            return null;
        bool isContext = el is Box eb && (eb.Computed.ZIndex.HasValue || eb.CreatesStack);
        bool scope = isContext ? (el is Box zb && zb.ZDesc) : (!inScope && (el is Box nb ? nb.ZDesc : HasZ(el)));
        if (scope)
        {
            int m = HitPass;
            var list = Rent();
            int order = 0;
            Collect(el, list, ref order, m, hit: true);
            Sort(list);
            try
            {
                for (int i = list.Count - 1; i >= 0; i--)
                    if (list[i].Z >= 0 && AncestorsAdmit(list[i].Box, el, x, y))
                    {
                        var h = Hit(list[i].Box, x, y, true);
                        if (h != null)
                            return h;
                    }
                for (int i = el.Children.Count - 1; i >= 0; i--)
                {
                    var ch = el.Children[i];
                    if (ch is Box cb && cb.ZHitMark == m)
                        continue;
                    var h = Hit(ch, x, y, true);
                    if (h != null)
                        return h;
                }
                for (int i = list.Count - 1; i >= 0; i--)
                    if (list[i].Z < 0 && AncestorsAdmit(list[i].Box, el, x, y))
                    {
                        var h = Hit(list[i].Box, x, y, true);
                        if (h != null)
                            return h;
                    }
            }
            finally { Return(list); }
            return el.Pickable && el.ContainsScreenPoint(x, y) ? el : null;
        }
        for (int i = el.Children.Count - 1; i >= 0; i--)
        {
            var ch = el.Children[i];
            if (ch is Box cb && cb.ZHitMark == HitPass && cb.Computed.ZIndex.HasValue)
                continue;
            var h = Hit(ch, x, y, inScope);
            if (h != null)
                return h;
        }
        return el.Pickable && el.ContainsScreenPoint(x, y) ? el : null;
    }

    /// <summary>A hoisted box is only reachable where every ancestor up to the context is interactable
    /// and (when it clips) contains the point.</summary>
    private static bool AncestorsAdmit(Box b, Element root, float x, float y)
    {
        for (var a = b.Parent; a != null && a != root; a = a.Parent)
        {
            if (!a.Interactable)
                return false;
            if (a.ClipsHitTest && !a.ContainsScreenPoint(x, y))
                return false;
        }
        return true;
    }
}
