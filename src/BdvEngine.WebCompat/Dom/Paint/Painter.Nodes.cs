using BdvEngine.Dom.Css;
using BdvEngine.Dom.Layout;

namespace BdvEngine.Dom.Paint;

/// <summary>
/// [scroll] Composited scrolling — Chrome's scroll / sticky translation nodes (property trees).
///
/// A scroller that can scroll (overflow auto / scroll with scrollable overflow, under a unit-scale axis-aligned layer) and a
/// sticky box each own a translation node. Everything whose position follows the node's offset — the scroller's scrolled
/// content, the sticky box's subtree — is painted in the node's space: device px with the node's offset left out (the
/// boxes' POx / POy, clips and layer matrices are node-space; ComputeContext). An instance is emitted in node space and
/// moved to device space by adding the node's offset (whole device px) to its matrix translation; its node-space
/// translation and clip ride along (DisplayList.NInfo). So a scroll or a sticky move changes no box context and repaints
/// nothing: the next build copies the units and re-derives the device form of the node's instances (TranslateNodes), the
/// node's clip is damaged, and DomGpu composites the node's static runs from tiles rastered in node space (Chrome's
/// scrolling-contents layer) — moving the tiles instead of redrawing what the scroller shows.
///
/// Rules that keep it exact:
///  · a node instance's clip is either node-space + offset (cut by the node's clip only when its tiles are composited: the
///    instances DomGpu rasters into tiles) or, for what DomGpu draws directly (animating boxes, textures without upload
///    stamps), the node-space clip within the node's clip (<see cref="ScrollNode.Clip"/>);
///  · a box of a node whose clip comes from outside the node (an absolutely positioned box whose containing block is outside
///    the scroller, a fixed box clipped by the viewport, a web view, the node's content inside an enclosing layer) makes the
///    node bad: it stops compositing (retried later) and the frame is rebuilt without it;
///  · what a node's offset changes in a non-translating way — a layer's rect / clip / mask / filter region, a backdrop's
///    rect — registers its box as a dependent of the node: invalidated (repainted) when the node's offset or clip changes;
///  · a composited scroller's styled scrollbars (painted with the scroller's box, outside its node) are re-emitted in place
///    when only the scroll offset changed (<see cref="PatchScrollbars"/>);
///  · hit records of node boxes are node-space (HitTester adds the offset, tests the node clip).
/// Env BDV_DOM_NOSCROLLCOMP=1 (or <see cref="NoScrollComp"/> at run time): no nodes — scrolling repaints what it moves.
/// </summary>
internal static partial class Painter
{
    /// <summary>[scroll] Env BDV_DOM_NOSCROLLCOMP=1: no composited scrolling (A/B; settable at run time: everything is
    /// repainted at the next frame).</summary>
    internal static bool NoScrollComp
    {
        get => _noScrollComp;
        set
        {
            if (_noScrollComp != value)
            {
                _noScrollComp = value;
                _full = true;
                _dirty = true;
                _fullWhy = "scroll compositing switched";
            }
        }
    }
    private static bool _noScrollComp = Environment.GetEnvironmentVariable("BDV_DOM_NOSCROLLCOMP") == "1";
    /// <summary>[scroll] Env BDV_DOM_NODELOG=1: node changes (created, freed, bad) on the console.</summary>
    private static readonly bool _nodeLog = Environment.GetEnvironmentVariable("BDV_DOM_NODELOG") == "1";
    /// <summary>[scroll] Env BDV_DOM_NOOWNSTAMP=1: a positioned box that is not a stacking context walks whenever anything below
    /// it changed (A/B).</summary>
    private static readonly bool _noOwnStamp = Environment.GetEnvironmentVariable("BDV_DOM_NOOWNSTAMP") == "1";
    private static bool _dragPrep;
    private static bool NodesAllowed => !_noScrollComp && !DomGpu.Exact;
    private static bool NodesOn => NodesAllowed && !_dragPrep;
    /// <summary>The paint units being walked (innermost on top) and where their ranges start.</summary>
    private static readonly Stack<(SC unit, int start)> _unitStack = new();
    /// <summary>Debug (eval): after <see cref="TraceNext"/>, the box each instance was painted for (DomGpu.DescribeOps).</summary>
    internal static Dictionary<int, LayoutBox>? TraceSrc;
    internal static void TraceNext()
    {
        TraceSrc = new();
        _full = _dirty = true;
        _fullWhy = "trace";
    }
    // UpdateNodes / bad nodes invalidated boxes: the tree is prepared again
    private static bool _nodeInv;

    private static ScrollNode[] _nodes = new ScrollNode[16];
    private static LayoutBox?[] _nodeOwner = new LayoutBox?[16];
    private static LayoutBox?[] _nodeClipSrc = new LayoutBox?[16];
    private static HashSet<LayoutBox>?[] _nodeDeps = new HashSet<LayoutBox>?[16];
    private static int[] _nodeDone = new int[16];
    private static bool[] _nodeChg = new bool[16];
    private static int _nodeCount = 1;   // ids 1 .. _nodeCount − 1 ([0]: device space)
    private static int _nodeStamp;
    private static readonly List<(int id, int frame)> _freedNodes = new();
    private static readonly List<LayoutBox> _badOwners = new();
    private static readonly List<LayoutBox> _depScratch = new();
    private const float Inf = 1e9f;

    /// <summary>The node a scroller owns as a composited scroller (not a sticky node), else 0.</summary>
    private static int ScrollNodeOf(LayoutBox b) => NodesOn && b.NodeId != 0 && !_nodes[b.NodeId].Sticky ? b.NodeId : 0;

    private static void DropNode(LayoutBox b)
    {
        if (b.NodeId == 0)
            return;
        FreeNode(b.NodeId);
        b.NodeId = 0;
    }

    /// <summary>The nodes marked bad: freed, their owners prepared again without them. True when there were any.</summary>
    private static bool DropBadNodes()
    {
        if (_badOwners.Count == 0)
            return false;
        foreach (var o in _badOwners)
            if (o.NodeId != 0)
            {
                FreeNode(o.NodeId);
                o.NodeId = 0;
                Invalidate(o);
                _nodeInv = true;
            }
        _badOwners.Clear();
        return true;
    }

    private static int NewNode(LayoutBox owner, bool sticky)
    {
        int id = -1;
        for (int k = 0; k < _freedNodes.Count; k++)
            if (_frame - _freedNodes[k].frame >= 2)
            {
                id = _freedNodes[k].id;
                _freedNodes.RemoveAt(k);
                break;
            }   // (not reused while lists still name it)
        if (id < 0)
        {
            id = _nodeCount++;
            if (id >= ushort.MaxValue)
            {
                _nodeCount--;
                return 0;
            }
            if (id >= _nodes.Length)
            {
                int n = _nodes.Length * 2;
                Array.Resize(ref _nodes, n);
                Array.Resize(ref _nodeOwner, n);
                Array.Resize(ref _nodeClipSrc, n);
                Array.Resize(ref _nodeDeps, n);
                Array.Resize(ref _nodeDone, n);
                Array.Resize(ref _nodeChg, n);
            }
        }
        _nodes[id] = new ScrollNode { Sticky = sticky, Live = true, C0 = -Inf, C1 = -Inf, C2 = Inf, C3 = Inf, ClipBox = new Damage.Box(-1 << 28, -1 << 28, 1 << 28, 1 << 28) };
        _nodeOwner[id] = owner;
        _nodeClipSrc[id] = null;
        _nodeDeps[id]?.Clear();
        _nodeDone[id] = 0;
        _nodeChg[id] = true;
        if (_nodeLog)
            Console.WriteLine($"[nodes] +{id} {(sticky ? "sticky" : "scroll")} {owner}");
        return id;
    }

    private static void FreeNode(int id)
    {
        if (id <= 0 || id >= _nodeCount || !_nodes[id].Live)
            return;
        if (_nodeLog)
            Console.WriteLine($"[nodes] -{id} {_nodeOwner[id]}");
        if (_nodeDeps[id] is { } deps)
        {
            foreach (var d in deps)
            {
                if (d.Rendered)
                {
                    Invalidate(d);
                    _nodeInv = true;
                }
            }
            deps.Clear();
        }
        _nodes[id] = default;
        _nodeOwner[id] = null;
        _nodeClipSrc[id] = null;
        _freedNodes.Add((id, _frame));
    }

    private static bool NodeBadNow(LayoutBox b) => b.Nx is { NodeBadCount: > 0 } x && _frame - x.NodeBadFrame < (120 << Math.Min(x.NodeBadCount - 1, 6));

    /// <summary>Node <paramref name="id"/> cannot be composited this frame (a clip from outside it): rebuilt without it.</summary>
    private static void MarkBad(int id, string why)
    {
        if (id <= 0 || id >= _nodeCount || _nodeOwner[id] is not { } o)
            return;
        var x = o.Nx ??= new NodeExtra();
        if (x.NodeBadFrame == _frame)
            return;
        x.NodeBadFrame = _frame;
        x.NodeBadCount++;
        _badOwners.Add(o);
        if (_nodeLog)
            Console.WriteLine($"[nodes] bad {id} {o}: {why}");
        Prof.Count("paint.nodesBad");
    }

    /// <summary>[scroll] The scroll offset of <paramref name="b"/>'s element changed (Geometry.SetScroll): a composited scroller
    /// repaints nothing (its node's offset changes at the next build), any other is repainted.</summary>
    internal static void Scrolled(LayoutBox? b)
    {
        if (b == null)
            return;
        if (!_noScrollComp && ScrollNodeOf(b) != 0)
        {
            _dirty = true;
            return;
        }
        Invalidate(b);
    }

    /// <summary>[scroll] A sticky box's offset changed (Layout/Sticky.cs): a sticky node moves, any other box is repainted.</summary>
    internal static void StickyMoved(LayoutBox b)
    {
        if (!_noScrollComp && b.NodeId != 0 && _nodes[b.NodeId].Sticky)
        {
            _dirty = true;
            return;
        }
        Invalidate(b);
    }

    /// <summary>[scroll] Box <paramref name="b"/> painted something that depends on its node's offset other than by translation:
    /// repainted when the node's offset or clip changes.</summary>
    private static void NodeDependent(LayoutBox b)
    {
        int id = b.SNode;
        if (id <= 0 || id >= _nodeCount || !_nodes[id].Live)
            return;
        (_nodeDeps[id] ??= new HashSet<LayoutBox>()).Add(b);
    }

    /// <summary>[scroll] ComputeContext's node part for a non-root box: the node its context is in and its clip there.
    /// <paramref name="sn"/>: the node from the parent (the scroller's own node when it applies its scroll).</summary>
    private static void NodeClip(LayoutBox b, LayoutBox? src, int sn)
    {
        b.SNode = (ushort)sn;
        if (ReferenceEquals(src, _nodeClipSrc[sn]))
        {
            b.CX0 = -Inf;
            b.CY0 = -Inf;
            b.CX1 = Inf;
            b.CY1 = Inf;
            b.CR = 0;   // the node's own clip: applied in device space
        }
        else if (src != null && src.SNode == sn)
        {
            b.CX0 = src.IX0;
            b.CY0 = src.IY0;
            b.CX1 = src.IX1;
            b.CY1 = src.IY1;
            b.CR = src.IR;
        }
        else
        {
            MarkBad(sn, $"clip of {b} from {src?.ToString() ?? "the viewport"} outside the node");
            if (src == null)
            {
                b.CX0 = 0;
                b.CY0 = 0;
                b.CX1 = _fbW;
                b.CY1 = _fbH;
                b.CR = 0;
            }
            else
            {
                b.CX0 = src.IX0;
                b.CY0 = src.IY0;
                b.CX1 = src.IX1;
                b.CY1 = src.IY1;
                b.CR = src.IR;
            }
        }
    }

    /// <summary>[scroll] Should <paramref name="b"/> (its context computed, parent <paramref name="p"/>) own a composited scroll
    /// node: a scroller with scrollable overflow on an axis that scrolls (auto / scroll), under a unit-scale axis-aligned layer.</summary>
    private static bool WantsScrollNode(LayoutBox b, LayoutBox? p)
    {
        if (!NodesOn || p == null || !b.IsScroller || b.Element == null || b.Ortho != null || b.Kind is BoxKind.Inline or BoxKind.Text or BoxKind.Break or BoxKind.Replaced)
            return false;
        if (b.NodeId != 0 && _nodes[b.NodeId].Sticky)
            return false;
        var m = b.PL;
        if (m.A != 1 || m.B != 0 || m.C != 0 || m.D != 1)
            return false;
        // (form controls paint their own scrolled content: a text area's lines)
        if (b.Element is HTMLWebViewElement or HTMLTextAreaElement or HTMLInputElement or HTMLSelectElement)
            return false;
        var cs = b.Style;
        float cw = b.W - b.BorderL - b.BorderR, ch = b.H - b.BorderT - b.BorderB;
        bool y = cs.OverflowY is Overflow.Auto or Overflow.Scroll && b.ScrollH > ch + 0.5f;
        bool x = cs.OverflowX is Overflow.Auto or Overflow.Scroll && b.ScrollW > cw + 0.5f;
        if (!x && !y)
            return false;
        return !NodeBadNow(b);
    }

    /// <summary>[scroll] Should sticky box <paramref name="b"/> own a sticky node (its subtree moves with its sticky offset).</summary>
    private static bool WantsStickyNode(LayoutBox b, LayoutBox p)
    {
        if (!NodesOn || b.Style.Position != Position.Sticky || b.Kind is BoxKind.Inline or BoxKind.Text or BoxKind.Break || p.Ortho != null)
            return false;
        var m = p.PL;
        if (m.A != 1 || m.B != 0 || m.C != 0 || m.D != 1)
            return false;
        return !NodeBadNow(b);
    }

    // ── the node table ─────────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>Recompute every live node's offset and clip from its owner (scroll / sticky offsets, the clip source's content
    /// clip) — parents first; free the nodes whose owner is gone. The dependents of a node that changed are invalidated.
    /// True when anything changed.</summary>
    private static bool UpdateNodes()
    {
        _nodeStamp++;
        bool any = false;
        for (int id = 1; id < _nodeCount; id++)
        if (_nodes[id].Live && UpdateNode(id))
            any = true;
        return any;
    }

    private static bool UpdateNode(int id)
    {
        if (_nodeDone[id] == _nodeStamp)
            return _nodeChg[id];
        _nodeDone[id] = _nodeStamp;
        _nodeChg[id] = false;
        var owner = _nodeOwner[id];
        if (owner == null || owner.NodeId != id || !owner.Rendered || owner.Element is not { _connected: true } || !NodesAllowed)
        {
            if (owner != null && owner.NodeId == id)
            {
                owner.NodeId = 0;
                Invalidate(owner);
                _nodeInv = true;
            }
            FreeNode(id);
            return _nodeChg[id] = true;
        }
        ref var nd = ref _nodes[id];
        int par = nd.Parent;
        if (par != 0 && (par >= _nodeCount || !_nodes[par].Live))
        {
            Invalidate(owner);
            _nodeInv = true;
            par = 0;
        }
        else if (par != 0)
            UpdateNode(par);
        float pox = par != 0 ? _nodes[par].OffX : 0, poy = par != 0 ? _nodes[par].OffY : 0;
        float ox, oy;
        var el = owner.Element!;
        if (nd.Sticky)
        {
            ox = pox + MathF.Round(owner.StickyX * _dpr);
            oy = poy + MathF.Round(owner.StickyY * _dpr);
        }
        else
        {
            ox = pox - MathF.Round(el._scrollX * _dpr);
            oy = poy - MathF.Round(el._scrollY * _dpr);
        }
        // the clip: the clip source's content clip, from its node's space to device px
        float c0, c1, c2, c3, cr;
        var src = nd.Sticky ? _nodeClipSrc[id] : owner;
        if (src == null)
        {
            c0 = 0;
            c1 = 0;
            c2 = _fbW;
            c3 = _fbH;
            cr = 0;
        }
        else if (src.SNode == 0)
        {
            c0 = src.IX0;
            c1 = src.IY0;
            c2 = src.IX1;
            c3 = src.IY1;
            cr = src.IR;
        }
        else
        {
            int sn = src.SNode;
            if (sn < _nodeCount && _nodes[sn].Live && sn != id)
            {
                UpdateNode(sn);
                _nodes[sn].Clip(src.IX0, src.IY0, src.IX1, src.IY1, src.IR, out c0, out c1, out c2, out c3, out cr);
            }
            else
            {
                c0 = src.IX0;
                c1 = src.IY0;
                c2 = src.IX1;
                c3 = src.IY1;
                cr = src.IR;
            }
        }
        bool changed = nd.OffX != ox || nd.OffY != oy || nd.C0 != c0 || nd.C1 != c1 || nd.C2 != c2 || nd.C3 != c3 || nd.CR != cr;
        if (changed)
        {
            nd.OffX = ox;
            nd.OffY = oy;
            nd.C0 = c0;
            nd.C1 = c1;
            nd.C2 = c2;
            nd.C3 = c3;
            nd.CR = cr;
            const float Lim = 1 << 28;
            nd.ClipBox = new Damage.Box((int)MathF.Floor(Math.Clamp(c0, -Lim, Lim)), (int)MathF.Floor(Math.Clamp(c1, -Lim, Lim)),
                                        (int)MathF.Ceiling(Math.Clamp(c2, -Lim, Lim)), (int)MathF.Ceiling(Math.Clamp(c3, -Lim, Lim)));
            if (_nodeDeps[id] is { Count: > 0 } deps)
            {
                _depScratch.Clear();
                _depScratch.AddRange(deps);
                deps.Clear();
                foreach (var d in _depScratch)
                if (d.Rendered)
                {
                    Invalidate(d);
                    _nodeInv = true;
                }
            }
        }
        return _nodeChg[id] = changed;
    }

    /// <summary>[scroll] The device clip of box <paramref name="b"/> (its node-space clip within its node's clip).</summary>
    private static void DeviceClip(LayoutBox b, bool content, out float c0, out float c1, out float c2, out float c3, out float cr)
    {
        float k0 = content ? b.IX0 : b.CX0, k1 = content ? b.IY0 : b.CY0, k2 = content ? b.IX1 : b.CX1, k3 = content ? b.IY1 : b.CY1, r = content ? b.IR : b.CR;
        if (b.SNode == 0 || b.SNode >= _nodeCount || !_nodes[b.SNode].Live)
        {
            c0 = k0;
            c1 = k1;
            c2 = k2;
            c3 = k3;
            cr = r;
            return;
        }
        _nodes[b.SNode].Clip(k0, k1, k2, k3, r, out c0, out c1, out c2, out c3, out cr);
    }

    /// <summary>[scroll] Box <paramref name="b"/>'s node offset (0, 0 in device space).</summary>
    private static (float x, float y) NodeOffset(LayoutBox b)
        => b.SNode != 0 && b.SNode < _nodeCount && _nodes[b.SNode].Live ? (_nodes[b.SNode].OffX, _nodes[b.SNode].OffY) : (0, 0);

    // ── emission ───────────────────────────────────────────────────────────────────────────────────────────────────────

    // [scroll] the node of the outermost layer being painted (−1: none): node content painted inside a layer that is not
    // inside the node would be clipped by the node only when composited — such a node is bad
    private static int _layerNode = -1;

    /// <summary>[scroll] The instance just added for node box <paramref name="b"/>: keep its node-space translation / clip and
    /// move it to device space.</summary>
    private static void EmitNode(ref DomGpu.Inst i, LayoutBox b, Texture? tex)
    {
        int n = b.SNode;
        if (n >= _nodeCount || !_nodes[n].Live)
            return;   // (not expected: a stale context; device = node space)
        // inside a layer: the layer's box must be in the same node (its target holds the content as the node shows it; a layer
        // outside the node, or of an enclosing node, cannot take the node's clip and moves)
        if (_layerNode >= 0 && _layerNode != n)
            MarkBad(n, "content inside a layer outside the node");
        int idx = _cur.Count - 1;
        ref var nd = ref _nodes[n];
        _cur.Node[idx] = (ushort)n;
        ref var ni = ref _cur.NInfo[idx];
        ni.Tx = i.MTx;
        ni.Ty = i.MTy;
        ni.K0 = i.K0;
        ni.K1 = i.K1;
        ni.K2 = i.K2;
        ni.K3 = i.K3;
        ni.R = i.Extra;
        // drawn directly by DomGpu (never from the node's tiles): clipped by the node's clip in device space
        bool clipped = b.PAnim || tex != null && TextureCache.StampOf(tex) < 0;
        _cur.NFlag[idx] = clipped ? DisplayList.NClipped : (byte)0;
        i.MTx += nd.OffX;
        i.MTy += nd.OffY;
        if (clipped)
            nd.Clip(ni.K0, ni.K1, ni.K2, ni.K3, ni.R, out i.K0, out i.K1, out i.K2, out i.K3, out i.Extra);
        else
        {
            i.K0 += nd.OffX;
            i.K1 += nd.OffY;
            i.K2 += nd.OffX;
            i.K3 += nd.OffY;
        }
    }

    /// <summary>[scroll] The instance just added for node box <paramref name="b"/> stays in device space (a backdrop command:
    /// its device rect and clip are not node-space): the box repaints when the node moves.</summary>
    private static void UnNode(ref DomGpu.Inst i, LayoutBox b, out float ox, out float oy)
    {
        ox = 0;
        oy = 0;
        int idx = _cur.Count - 1;
        int n = _cur.Node[idx];
        if (n == 0)
            return;
        ref var ni = ref _cur.NInfo[idx];
        ref var nd = ref _nodes[n];
        ox = nd.OffX;
        oy = nd.OffY;
        nd.Clip(ni.K0, ni.K1, ni.K2, ni.K3, ni.R, out i.K0, out i.K1, out i.K2, out i.K3, out i.Extra);
        _cur.Node[idx] = 0;
        _cur.NFlag[idx] = 0;
        NodeDependent(b);
    }

    // ── after the walk ─────────────────────────────────────────────────────────────────────────────────────────────────

    private static readonly List<int> _changedNodes = new();
    /// <summary>The scroll bar instances <see cref="PatchScrollbars"/> painted again in place: index and bounds before.</summary>
    private static readonly List<(int At, Damage.Box Was)> _patchedBars = new();
    private static bool[] _nodeMoved = new bool[16];
    private static int[] _nodeLastInst = new int[16];

    /// <summary>[scroll] The list is walked: take the node table; the node instances copied from the previous list whose node
    /// moved / was re-clipped get their device form again (the GPU takes them). False: a scrollbar could not be re-emitted
    /// in place (its box was invalidated: build again).</summary>
    private static bool FinishNodes()
    {
        _cur.SetNodes(_nodes, _nodeCount);
        if (_nodeMoved.Length < _nodeCount)
        {
            _nodeMoved = new bool[Math.Max(_nodeCount, _nodeMoved.Length * 2)];
            _nodeLastInst = new int[_nodeMoved.Length];
        }
        _changedNodes.Clear();
        for (int id = 1; id < _nodeCount; id++)
        {
            ref var cn = ref _cur.Nodes[id];
            bool moved = id >= _prev.NodeCount ? cn.Live : !cn.SameAs(in _prev.Nodes[id]);
            _nodeMoved[id] = moved;
            _nodeLastInst[id] = -1;
            if (moved)
                _changedNodes.Add(id);
        }
        if (_changedNodes.Count > 0)
        {
            long t0 = Prof.T();
            int runA = -1, runB = -1, n = 0;
            var node = _cur.Node;
            for (int i = 0, c = _cur.Count; i < c; i++)
            {
                int nid = node[i];
                if (nid == 0 || nid >= _nodeCount || !_nodeMoved[nid])
                    continue;
                _nodeLastInst[nid] = i;
                if (!_cur.Nodes[nid].Live)
                    continue;
                _cur.ToDevice(i);
                n++;
                if (i == runB)
                    runB++;
                else
                {
                    if (runA >= 0)
                        _cur.MarkRangeChanged(runA, runB);
                    runA = i;
                    runB = i + 1;
                }
            }
            if (runA >= 0)
                _cur.MarkRangeChanged(runA, runB);
            Prof.Count("paint.nodeInstancesMoved", n);
            Prof.Add("paint.nodeMove", t0);
        }
        return PatchScrollbars();
    }

    /// <summary>[scroll] After the damage diff: the moved nodes' clips, as shown before and now (everything in them moved; their
    /// instances hash in node space, so the diff saw nothing).</summary>
    private static void NodeDamage()
    {
        if (_changedNodes.Count == 0 && _patchedBars.Count == 0)
            return;
        int cut = -1;
        // (a bar painted in place lies among copied instances, which the diff takes for unchanged)
        foreach (var (at, was) in _patchedBars)
        {
            if (cut < 0)
                cut = Damage.CutOf(_cur, (int)_fbW, (int)_fbH);
            Damage.AddMoved(was, _cur.Bounds[at], at >= cut);
        }
        foreach (int id in _changedNodes)
        {
            var was = id < _prev.NodeCount && _prev.Nodes[id].Live ? _prev.Nodes[id].ClipBox : default;
            var now = _cur.Nodes[id].Live ? _cur.Nodes[id].ClipBox : default;
            bool tail = false;
            if (_nodeLastInst[id] >= 0)
            {
                if (cut < 0)
                    cut = Damage.CutOf(_cur, (int)_fbW, (int)_fbH);
                tail = _nodeLastInst[id] >= cut;
            }
            Damage.AddMoved(was, now, tail);
        }
    }

    /// <summary>[scroll] Record where <paramref name="b"/>'s styled scrollbars were just painted (from list index
    /// <paramref name="at"/>): the unit walking, the offset in its range, their count and the box rect.</summary>
    private static void RecordScrollbars(LayoutBox b, int at, float x, float y, float w, float h)
    {
        // a composited scroller's scrollbars move at every scroll (Chrome: their own layers): drawn directly, out of the static
        // runs (a window's static-run raster was drawn again at every scroll step for its 10-px thumb)
        if (ScrollNodeOf(b) != 0)
        for (int k = at; k < _cur.Length; k++)
            _cur.Anim[k] = 1;
        if (HitTester.Suspended || _unitStack.Count == 0 || b.Element is not { } el)
        {
            if (b.Nx != null)
                b.Nx.SbCount = -1;
            return;
        }
        var (u, start) = _unitStack.Peek();
        var n = b.Nx ??= new NodeExtra();
        n.SbUnit = u;
        n.SbOff = at - start;
        n.SbCount = _cur.Length - at;
        n.SbFrame = _frame;
        n.SbRX = x;
        n.SbRY = y;
        n.SbRW = w;
        n.SbRH = h;
        n.SbScrollX = el._scrollX;
        n.SbScrollY = el._scrollY;
    }

    /// <summary>[scroll] Composited scrollers whose scroll offset changed while the unit that paints their styled scrollbars was
    /// copied: their scrollbar instances re-emitted in place (same count; <see cref="NodeDamage"/> adds them) — else the box is
    /// invalidated (false: build again).</summary>
    private static bool PatchScrollbars()
    {
        bool ok = true;
        _patchedBars.Clear();
        for (int id = 1; id < _nodeCount; id++)
        {
            if (!_nodes[id].Live || _nodes[id].Sticky || _nodeOwner[id] is not { } s || s.Element is not { } el)
                continue;
            var x = s.Nx;   // (none: no scrollbars recorded — scroll 0, count -1)
            if ((x?.SbScrollX ?? 0) == el._scrollX && (x?.SbScrollY ?? 0) == el._scrollY)
                continue;
            if (s.SbW <= 0 && s.SbH <= 0)
            {
                if (x != null)
                {
                    x.SbScrollX = el._scrollX;
                    x.SbScrollY = el._scrollY;
                }
                continue;
            }
            bool valid = x is { SbCount: >= 0, SbUnit: SC u } && u.CopyGen == _frame && u.CacheGen == _frame && u.WalkGen == x.SbFrame
                         && u.Start + x.SbOff + x.SbCount <= u.Start + u.Count;
            if (!valid)
            {
                Invalidate(s);
                ok = false;
                continue;
            }
            var su = (SC)x!.SbUnit!;
            int idx = su.Start + x.SbOff, cnt = x.SbCount;
            if (cnt > 0)
            {
                int at = _cur.Count, hat = _cur.HitCount;
                PaintScrollbars(s, x.SbRX, x.SbRY, x.SbRW, x.SbRH);
                int got = _cur.Count - at;
                if (got == cnt)
                {
                    for (int k = 0; k < cnt; k++)
                    {
                        int d = idx + k, f = at + k;
                        ulong oldHash = _cur.Hash[d];
                        var oldBounds = _cur.Bounds[d];
                        _cur.Items[d] = _cur.Items[f];
                        _cur.Tex[d] = _cur.Tex[f];
                        _cur.Filt[d] = _cur.Filt[f];
                        _cur.Aux[d] = _cur.Aux[f];
                        _cur.Anim[d] = 1;
                        _cur.Node[d] = _cur.Node[f];
                        _cur.NFlag[d] = _cur.NFlag[f];
                        _cur.NInfo[d] = _cur.NInfo[f];
                        _cur.Meta(d);
                        if (_cur.Hash[d] != oldHash)
                            _patchedBars.Add((d, oldBounds));
                    }
                    _cur.MarkRangeChanged(idx, idx + cnt);
                    Prof.Count("paint.scrollbarsPatched");
                }
                else
                {
                    Invalidate(s);
                    ok = false;
                }
                for (int k = at; k < _cur.Count; k++)
                {
                    _cur.Tex[k] = null;
                    _cur.Filt[k] = null;
                    _cur.Aux[k] = null;
                }
                _cur.Truncate(at, hat);
            }
            x.SbScrollX = el._scrollX;
            x.SbScrollY = el._scrollY;
        }
        return ok;
    }
}
